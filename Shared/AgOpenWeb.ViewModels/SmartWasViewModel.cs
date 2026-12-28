// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using AgOpenWeb.Models.Configuration;

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;


using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgOpenWeb.ViewModels;

/// <summary>
/// View-model for the Smart WAS calibration dialog. Subscribes to
/// the calibration service's SnapshotChanged event (which fires on
/// the UDP receive thread) and marshals each update onto the UI
/// thread before mutating INPC properties.
/// </summary>
public partial class SmartWasViewModel : ObservableObject
{
    private const int MIN_SAMPLES_FOR_VALID = 200;

    private readonly ISmartWasCalibrationService _smartWas;
    private readonly IConfigurationService _configService;
    private readonly IUdpCommunicationService _udpService;
    private readonly IAutoSteerService _autoSteerService;
    private readonly IUiDispatcher _dispatcher;

    public SmartWasViewModel(
        ISmartWasCalibrationService smartWas,
        IConfigurationService configService,
        IUdpCommunicationService udpService,
        IAutoSteerService autoSteerService,
        IUiDispatcher dispatcher)
    {
        _smartWas = smartWas;
        _configService = configService;
        _udpService = udpService;
        _autoSteerService = autoSteerService;
        _dispatcher = dispatcher;

        StartCommand = new RelayCommand(() => _smartWas.Start());
        StopCommand = new RelayCommand(() => _smartWas.Stop());
        ResetCommand = new RelayCommand(() => _smartWas.Reset());
        ApplyCommand = new RelayCommand(Apply, () => _hasValidCalibration); // the implement's angle only comes with it (fork)

        _smartWas.SnapshotChanged += OnSnapshotChanged;

        // Pull initial state in case samples have already accumulated.
        OnSnapshotChanged(this, _smartWas.GetSnapshot());
    }

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand ApplyCommand { get; }

    // ────────────────────────────────────────────────────────────────────
    // Display properties (set on the UI thread from OnSnapshotChanged)
    // ────────────────────────────────────────────────────────────────────

    private bool _isCollecting;
    public bool IsCollecting
    {
        get => _isCollecting;
        private set => SetProperty(ref _isCollecting, value);
    }

    private int _sampleCount;
    public int SampleCount
    {
        get => _sampleCount;
        private set
        {
            if (SetProperty(ref _sampleCount, value))
            {
                OnPropertyChanged(nameof(SampleCountText));
                OnPropertyChanged(nameof(StatusMessage));
            }
        }
    }

    public string SampleCountText =>
        string.Format(CultureInfo.InvariantCulture, "{0} / {1} min", _sampleCount, MIN_SAMPLES_FOR_VALID);

    private double _mean;
    public double Mean
    {
        get => _mean;
        private set => SetProperty(ref _mean, value);
    }

    private double _median;
    public double Median
    {
        get => _median;
        private set => SetProperty(ref _median, value);
    }

    private double _stdDev;
    public double StdDev
    {
        get => _stdDev;
        private set => SetProperty(ref _stdDev, value);
    }

    private double _recommendedOffsetDegrees;
    public double RecommendedOffsetDegrees
    {
        get => _recommendedOffsetDegrees;
        private set
        {
            if (SetProperty(ref _recommendedOffsetDegrees, value))
                OnPropertyChanged(nameof(RecommendedOffsetCounts));
        }
    }

    public int RecommendedOffsetCounts
    {
        get
        {
            var cpd = _configService.Store.AutoSteer.CountsPerDegree;
            return cpd > 0
                ? (int)Math.Round(_recommendedOffsetDegrees * cpd)
                : 0;
        }
    }

    private double _confidence;
    public double Confidence
    {
        get => _confidence;
        private set => SetProperty(ref _confidence, value);
    }

    private bool _hasValidCalibration;
    public bool HasValidCalibration
    {
        get => _hasValidCalibration;
        private set
        {
            if (SetProperty(ref _hasValidCalibration, value))
                ((RelayCommand)ApplyCommand).NotifyCanExecuteChanged();
        }
    }

    // The implement's own angle in work (fork, 9 Dec 2026): learned from the readings in work while they are told apart
    // from the tractor's by the work switch.
    private bool _splits;
    public bool Splits
    {
        get => _splits;
        private set => SetProperty(ref _splits, value);
    }

    private int _workSampleCount;
    public int WorkSampleCount
    {
        get => _workSampleCount;
        private set => SetProperty(ref _workSampleCount, value);
    }

    private double _recommendedTrim;
    public double RecommendedTrim
    {
        get => _recommendedTrim;
        private set => SetProperty(ref _recommendedTrim, value);
    }

    private double _trimConfidence;
    public double TrimConfidence
    {
        get => _trimConfidence;
        private set => SetProperty(ref _trimConfidence, value);
    }

    private bool _hasValidTrim;
    public bool HasValidTrim
    {
        get => _hasValidTrim;
        private set
        {
            if (SetProperty(ref _hasValidTrim, value))
                ((RelayCommand)ApplyCommand).NotifyCanExecuteChanged();
        }
    }

    public string StatusMessage
    {
        get
        {
            if (!_isCollecting)
                return _sampleCount > 0
                    ? string.Format(CultureInfo.InvariantCulture, "Stopped — {0} samples", _sampleCount)
                    : "Stopped";

            if (!_autoSteerService.IsEngaged)
                return "Waiting for autosteer engage...";

            if (_sampleCount < MIN_SAMPLES_FOR_VALID)
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Collecting — need {0} samples, have {1}",
                    MIN_SAMPLES_FOR_VALID, _sampleCount);

            return "Collecting";
        }
    }

    // ────────────────────────────────────────────────────────────────────
    // Snapshot subscription — marshalled to UI thread (PR #320 hazard)
    // ────────────────────────────────────────────────────────────────────

    private void OnSnapshotChanged(object? sender, SmartWasSnapshot snap)
    {
        if (_dispatcher.CheckAccess())
            ApplySnapshot(snap);
        else
            _dispatcher.Post(() => ApplySnapshot(snap));
    }

    // The version of the last snapshot shown (fork): an older one published late is left (Sourcery on fork #657).
    private long _snapshotVersion;

    private void ApplySnapshot(SmartWasSnapshot snap)
    {
        if (snap.Version < _snapshotVersion) return;
        _snapshotVersion = snap.Version;
        IsCollecting = snap.IsCollecting;
        SampleCount = snap.SampleCount;
        Mean = snap.Mean;
        Median = snap.Median;
        StdDev = snap.StdDev;
        RecommendedOffsetDegrees = snap.RecommendedOffset;
        Confidence = snap.Confidence;
        HasValidCalibration = snap.HasValidCalibration;
        Splits = snap.Splits;
        WorkSampleCount = snap.WorkSampleCount;
        RecommendedTrim = snap.RecommendedTrim;
        TrimConfidence = snap.TrimConfidence;
        HasValidTrim = snap.HasValidTrim;
        OnPropertyChanged(nameof(StatusMessage));
    }

    // ────────────────────────────────────────────────────────────────────
    // Apply: push offset into config + module + persist + start again with no samples
    // ────────────────────────────────────────────────────────────────────

    // Counts per degree a reading can be turned into counts by: a finite number above 0.
    private static bool UsableScale(double countsPerDegree) =>
        double.IsFinite(countsPerDegree) && countsPerDegree > 0;

    // A WAS zero the setting takes (SettingRules: the AutoSteer panel's range, inside the signed 16-bit number PGN 252
    // carries). The store refuses any other (#1098).
    private static bool FitsPgn(double wasOffset) =>
        SettingRules.Why(SettingRules.For(typeof(AutoSteerConfig), nameof(AutoSteerConfig.WasOffset))!, wasOffset) == null;

    private void Apply()
    {
        var autoSteer = _configService.Store.AutoSteer;
        // A scale that is no number, infinite, 0 or less is no scale (Sourcery on fork #657): refused before the
        // calibration is taken, so it is still there once the counts per degree are put right.
        double cpdInUse = autoSteer.CountsPerDegree;
        if (!UsableScale(cpdInUse)) return;
        int before = autoSteer.WasOffset;
        // The new zero must be one the setting takes (and so PGN 252 carries). Checked before the calibration is taken
        // with the largest correction a valid one gives, either way, so one refused is still there (Sourcery on fork
        // #657); the take refuses a set-up whose zero or scale changed since these were read.
        double reach = SmartWasCalibrationService.LargestOffsetDeg * PgnBuilder.SentCountsPerDegree(cpdInUse);
        if (!FitsPgn(before - reach) || !FitsPgn(before + reach)) return;
        // Taken and let go in one step (fork): a second press finds nothing, and one of another set-up is not applied.
        if (!_smartWas.TakeForApply(out var snap)) return;
        // Turned into counts by the set-up the samples were taken in, which the take checked is the one in use, not by
        // a value read before it (Sourcery on fork #657). Checked again as a guard: the checks above hold for it. The
        // module measured the angles with the counts per degree PGN 252 carries (a whole number, 1 to 255), not the
        // setting as it is, so they are turned back into counts by that one.
        double cpd = snap.CountsPerDegree;
        if (!UsableScale(cpd)) return;
        // The tractor's zero is valid in what was taken, and the implement's angle in work comes with it when that is valid
        // too (fork): never the angle alone, measured against a zero only assumed right (Sourcery on fork #662).
        bool zero = snap.HasValidCalibration;
        if (!zero) return;
        double after = before + Math.Round(snap.RecommendedOffset * PgnBuilder.SentCountsPerDegree(cpd));
        if (!FitsPgn(after)) return;
        var toolConfig = _configService.Store.Tool;
        double trimBefore = toolConfig.SteerTrimInWork;

        autoSteer.WasOffset = (int)after;
        // The implement's own angle in work, into the tool profile in use (fork, 9 Dec 2026): the readings were of it (a
        // tool profile loaded starts again). Rounded to what the setting shows.
        if (snap.HasValidTrim)
            toolConfig.SteerTrimInWork = Math.Round(snap.RecommendedTrim, 2);
        // What the samples were taken in goes with the record (fork): the angle the wheels need to go straight changes
        // with the implement's load (a seed drill lifted and sowing differed by 1.4° on a tester's tractor, 7-8 Dec 2026).
        string tool = _configService.Store.ActiveToolProfileName ?? "";
        var inv = CultureInfo.InvariantCulture;
        string conditions = string.Join(", ", new[]
        {
            double.IsFinite(snap.SectionOnShare) ? (snap.SectionOnShare * 100).ToString("F0", inv) + " % with a section on" : "",
            double.IsFinite(snap.MeanSpeedMps) ? (snap.MeanSpeedMps * 3.6).ToString("F1", inv) + " km/h" : "",
            snap.NotStraight.ToString(inv) + " left out where the path was not straight",
            snap.NoFix > 0 ? snap.NoFix.ToString(inv) + " left out for a poor GPS fix" : "",
            snap.Settling > 0 ? snap.Settling.ToString(inv) + " left out just after the implement went in or out of work" : "",
        }.Where(t => t.Length > 0));
        // The summary as before when only the WAS zero is applied; the implement's angle in work after it.
        string trimPart = string.Create(inv,
            $"steer angle in work {trimBefore:F2}° -> {toolConfig.SteerTrimInWork:F2}° from {snap.WorkSampleCount} samples in work");
        string what = string.Create(inv,
                $"Applied {snap.RecommendedOffset:F2}° from {snap.SampleCount} samples{(snap.Splits ? " lifted" : "")} ({conditions}): WAS offset {before} -> {autoSteer.WasOffset}")
              + (snap.HasValidTrim ? "; " + trimPart : "") + ".";
        _configService.Store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.SmartWas, CalibrationOutcomes.Set,
                what)
            .Value("samples", snap.SampleCount)
            .Value("meanDeg", snap.Mean)
            .Value("medianDeg", snap.Median)
            .Value("stdDevDeg", snap.StdDev)
            .Value("recommendedOffsetDeg", snap.RecommendedOffset)
            .Value("confidence", snap.Confidence)
            .Value("countsPerDegree", cpd)
            .Value("wasOffsetBefore", before)
            .Value("wasOffset", autoSteer.WasOffset)
            .Value("sectionOnShare", snap.SectionOnShare)
            .Value("meanSpeedKmh", snap.MeanSpeedMps * 3.6)
            .Value("leftOutNotStraight", snap.NotStraight)
            .Value("leftOutNoFix", snap.NoFix)
            .Value("wasZeroApplied", zero)
            .Value("splitByWork", snap.Splits)
            .Value("workSamples", snap.WorkSampleCount)
            .Value("workMedianDeg", snap.WorkMedian)
            .Value("workStdDevDeg", snap.WorkStdDev)
            .Value("recommendedTrimDeg", snap.RecommendedTrim)
            .Value("trimConfidence", snap.TrimConfidence)
            .Value("trimApplied", snap.HasValidTrim)
            .Value("trimBeforeDeg", trimBefore)
            .Value("trimDeg", toolConfig.SteerTrimInWork)
            .Value("leftOutSettling", snap.Settling)
            .Note(tool.Length > 0 ? "Tool profile: " + tool : ""));
        _configService.Store.MarkChanged();

        // Push PGN 252 with the new WasOffset
        var pgn = AgOpenWeb.Services.AutoSteer.PgnBuilder.BuildSteerSettingsPgn(autoSteer);
        _udpService.SendToModules(pgn);

        // Persist the active vehicle/tool pair so the WAS calibration
        // change lands in the right files when names diverge.
        var store = _configService.Store;
        if (!string.IsNullOrEmpty(store.ActiveVehicleProfileName))
            _configService.SaveProfiles(store.ActiveVehicleProfileName, store.ActiveToolProfileName);
    }
}
