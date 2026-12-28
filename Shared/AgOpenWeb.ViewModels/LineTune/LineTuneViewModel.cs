// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.Interfaces;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgOpenWeb.ViewModels.LineTune;

/// <summary>
/// The AutoSteer page's <em>Tune on the line</em> panel: runs a <see cref="LineTuneRun"/> on the
/// GPS cycles (<see cref="OnCycle"/>, host loop), moves the line through the same intent as the
/// nudge buttons, and steers the values it tries through the pipeline's gains override, so the
/// settings change only on <see cref="AcceptCommand"/>. With <see cref="StartBothCommand"/> it tunes
/// Pure Pursuit and Stanley one after the other and proposes the better (<see cref="LineTuneBothModes"/>);
/// taking it sets the way of steering too. Fork only.
/// </summary>
public sealed partial class LineTuneViewModel : ObservableObject, ILineTuneActions
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly IGpsPipelineService _pipeline;
    private readonly IPipelineIntents _intents;
    private readonly IConfigurationService _configService;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private ILineTuneSession? _run;
    private bool _settingByUs;

    /// <summary>Injectable clock (seconds) for tests.</summary>
    internal Func<double> NowS { get; set; }

    /// <summary>What each run does, one line each (<see cref="LineTuneRun.Log"/>): the app's log.</summary>
    public Action<string>? Log { get; set; }

    public LineTuneViewModel(IGpsPipelineService pipeline, IPipelineIntents intents, IConfigurationService configService)
    {
        _pipeline = pipeline;
        _intents = intents;
        _configService = configService;
        NowS = () => _clock.Elapsed.TotalSeconds;
        StartCommand = new RelayCommand(() => Start(both: false));
        StartBothCommand = new RelayCommand(() => Start(both: true));
        StopCommand = new RelayCommand(() => _run?.Stop("Stopped."));
        AcceptCommand = new RelayCommand(Accept);
        DiscardCommand = new RelayCommand(Discard);
        Guidance.PropertyChanged += OnGuidanceSettingChanged;
        _configService.Store.AutoSteer.PropertyChanged += OnSteeringSettingChanged;
        _configService.Store.Vehicle.PropertyChanged += OnSteeringSettingChanged;
        _configService.Store.Tool.PropertyChanged += OnToolSettingChanged;
        _configService.Store.PropertyChanged += OnStoreChanged;
        _passSpacing = PassSpacing();
    }

    private GuidanceConfig Guidance => _configService.Store.Guidance;

    public IRelayCommand StartCommand { get; }
    /// <summary>Start a run that tunes both ways of steering and proposes the better.</summary>
    public IRelayCommand StartBothCommand { get; }
    public IRelayCommand StopCommand { get; }
    public IRelayCommand AcceptCommand { get; }
    public IRelayCommand DiscardCommand { get; }

    public LineTuneStage Stage => _run?.Stage ?? LineTuneStage.Idle;
    public bool Active => _run?.Active == true;
    /// <summary>Stanley steers (else Pure Pursuit): what the run tunes now, or the way of the value found.</summary>
    public bool Stanley => _run?.Stanley ?? Guidance.IsStanley;
    /// <summary>The run tunes both ways and proposes the better.</summary>
    public bool BothModes => _run?.BothModes == true;
    public string Description => _run?.Description ?? "";
    public string ResultText => _run?.ResultText ?? "";
    public string Measurements => _run?.Measurements ?? "";
    /// <summary>Values tried so far.</summary>
    public int LevelsTried => _run?.Tried ?? 0;

    private void Start(bool both)
    {
        if (Active)
            return;
        var g = Guidance;
        var gains = new GuidanceGainsOverride(g.GoalPointLookAheadHold, g.StanleyDistanceErrorGain, g.StanleyHeadingErrorGain);
        double mult = g.GoalPointLookAheadMult, acquire = g.GoalPointAcquireFactor, minLookAhead = g.MinLookAheadDistance;
        string vehicle = _configService.Store.ActiveVehicleProfileName;
        LineTuneRun NewRun(bool stanley, bool ownMode, double atKmh)
        {
            var run = new LineTuneRun(this, gains, stanley, mult, acquire, minLookAhead, ownMode)
            {
                Log = Log,
                MeasureAtKmh = atKmh,
            };
            run.Ended = () => KeepRun(run, vehicle, both);
            return run;
        }
        var first = NewRun(g.IsStanley, ownMode: true, atKmh: 0);
        if (both)
        {
            var compare = new LineTuneBothModes(first, (stanley, atKmh) => NewRun(stanley, ownMode: false, atKmh), Log);
            compare.Ended = () => KeepComparison(compare, vehicle);
            _run = compare;
        }
        else
        {
            _run = first;
        }
        _run.Start();
    }

    private void Accept()
    {
        if (_run is not { Stage: LineTuneStage.Result, Found: { } f })
            return;
        var g = Guidance;
        bool stanley = f.Stanley ?? g.IsStanley;
        bool switching = stanley != g.IsStanley;
        _settingByUs = true;
        try
        {
            if (stanley)
            {
                g.StanleyDistanceErrorGain = f.StanleyDistanceGain;
                g.StanleyHeadingErrorGain = f.StanleyHeadingGain;
            }
            else
            {
                g.GoalPointLookAheadHold = f.LookAheadHold;
            }
            // A run that compared the two ways: the better one steers from now on.
            if (switching)
                g.IsPurePursuit = !stanley;
        }
        finally { _settingByUs = false; }
        var store = _configService.Store;
        store.MarkChanged();
        string vehicle = store.ActiveVehicleProfileName;
        string saved = "";
        if (!string.IsNullOrEmpty(vehicle))
        {
            // The values are in use whatever the disk says: a save that fails is told, not thrown
            // past the page with the result still asking to be taken.
            try
            {
                _configService.SaveProfiles(vehicle, store.ActiveToolProfileName);
                saved = " and saved with the vehicle " + vehicle;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                saved = ", but not saved with the vehicle " + vehicle + " (" + ex.Message + "): save the profile again";
            }
        }
        string values = stanley
            ? string.Create(Inv, $"Aggressiveness {f.StanleyDistanceGain:0.0#}, Overshoot Reduction {f.StanleyHeadingGain:0.0#}")
            : string.Create(Inv, $"Steer Response {f.LookAheadHold:0.0#}");
        if (_run.BothModes)
            values = LineTuneBothModes.ModeName(stanley) + ", " + values;
        KeepAnswer(_run, CalibrationOutcomes.Taken, $"Taken: {values}.");
        _run.MarkAccepted($"In use now{saved}: {values}.");
    }

    private void Discard()
    {
        if (_run is not { Stage: LineTuneStage.Result })
            return;
        KeepAnswer(_run, CalibrationOutcomes.KeptOld, "Kept the old values.");
        _run.MarkAccepted("The old values stay.");
    }

    private static readonly string[] LevelColumns =
    {
        "value", "headingTrial", "finished", "good",
        "outSizeM", "outRiseS", "outSettleS", "outOvershootM", "outSwings", "outOffsetM", "outSettled",
        "backSizeM", "backRiseS", "backSettleS", "backOvershootM", "backSwings", "backOffsetM", "backSettled",
    };

    /// <summary>
    /// A run that tried a value, in the vehicle's calibration history (fork only): each value tried with how the
    /// tractor came onto the line moved out and back, the gains it started with and the ones found, whatever it ended in.
    /// A value being tried when the run stopped is kept with the moves it made (finished 0). A run that never moved the
    /// line measured nothing, and keeps nothing.
    /// </summary>
    private void KeepRun(LineTuneRun run, string vehicle, bool both = false)
    {
        var levels = run.Levels.Select(l => (Level: l, Finished: true)).ToList();
        if (run.Unfinished is { Out: not null } unfinished)
            levels.Add((unfinished, false));
        if (levels.Count == 0)
            return;
        string outcome = run.Stage switch
        {
            LineTuneStage.Result => CalibrationOutcomes.Found,
            LineTuneStage.Failed => CalibrationOutcomes.NotSet,
            _ => CalibrationOutcomes.Stopped,
        };
        // The settings the run started with: a run ends as another vehicle profile is loaded, part way through it.
        var record = Gains(new CalibrationRecord(CalibrationKinds.LineTune, outcome, FirstSentence(run.ResultText)), run)
            .Value("bothModes", both)
            .Value("ownMode", run.OwnMode)
            .Value("speedKmh", run.RunSpeedKmh)
            .Value("stepM", LineTuneRun.StepM)
            .Value("lookAheadMult", run.SpeedFactor)
            .Value("acquireFactor", run.AcquireFactor)
            .Value("minLookAheadM", run.MinLookAhead);
        record.Vehicle = vehicle;
        foreach (var (l, finished) in levels)
        {
            var o = l.Out;
            var b = l.Back;
            record.Row("levels", LevelColumns, l.Value, l.HeadingTrial ? 1 : 0, finished ? 1 : 0, l.Good(LineTuneRun.StepM) ? 1 : 0,
                o?.SizeM ?? double.NaN, o?.RiseS ?? double.NaN, o?.SettleS ?? double.NaN, o?.OvershootM ?? double.NaN,
                o?.Swings ?? 0, o?.OffsetM ?? double.NaN, o is { Settled: true } ? 1 : 0,
                b?.SizeM ?? double.NaN, b?.RiseS ?? double.NaN, b?.SettleS ?? double.NaN, b?.OvershootM ?? double.NaN,
                b?.Swings ?? 0, b?.OffsetM ?? double.NaN, b is { Settled: true } ? 1 : 0);
        }
        record.Note(run.ResultText).Note(run.Measurements);
        _configService.Store.Calibrations.Add(record);
    }

    private static readonly string[] CompareColumns =
    {
        "stanley", "ownMode", "found", "good", "cameBack", "lookAheadHold", "stanleyDistanceGain", "stanleyHeadingGain",
        "settleS", "overshootM", "swings", "speedKmh", "valuesTried",
    };

    /// <summary>
    /// A run that compared the two ways, in the vehicle's calibration history (fork only): the best value of each way
    /// with what it did (one row each), the way chosen and why. Each way's own values tried are in its own record
    /// (<see cref="KeepRun"/>).
    /// </summary>
    private void KeepComparison(LineTuneBothModes compare, string vehicle)
    {
        // Nothing measured, nothing kept. A value being tried when the comparison stopped counts once it had moved
        // the line out (its run keeps it, finished 0): by the values finished alone, that run was in the history
        // with no comparison beside it (Sourcery on fork #541).
        static bool Measured(LineTuneRun? run) => run != null && (run.Levels.Count > 0 || run.Unfinished is { Out: not null });
        if (!Measured(compare.First) && !Measured(compare.Second))
            return;
        string outcome = compare.Stage switch
        {
            LineTuneStage.Result => CalibrationOutcomes.Found,
            LineTuneStage.Failed => CalibrationOutcomes.NotSet,
            _ => CalibrationOutcomes.Stopped,
        };
        var record = Gains(new CalibrationRecord(CalibrationKinds.LineTune, outcome, FirstSentence(compare.ResultText)), compare)
            .Value("bothModes", true);
        record.Vehicle = vehicle;
        foreach (var run in new[] { compare.First, compare.Second })
        {
            if (run == null)
                continue;
            var l = run.Stage is LineTuneStage.Result or LineTuneStage.Accepted ? run.FoundLevel : null;
            var g = l?.Gains ?? run.Operator;
            record.Row("bestOfEachMode", CompareColumns, run.Stanley ? 1 : 0, run.OwnMode ? 1 : 0, l != null ? 1 : 0,
                l?.Good(LineTuneRun.StepM) == true ? 1 : 0, l?.CameBack == true ? 1 : 0,
                g.LookAheadHold, g.StanleyDistanceGain, g.StanleyHeadingGain,
                l?.SettleS ?? double.NaN, l?.OvershootM ?? double.NaN, l?.Swings ?? 0, run.RunSpeedKmh, run.Levels.Count);
        }
        record.Note(compare.ResultText).Note(compare.Why.Length > 0 ? "Chosen: " + compare.Why : "").Note(compare.Measurements);
        _configService.Store.Calibrations.Add(record);
    }

    /// <summary>The operator's answer to the value found, in the calibration history.</summary>
    private void KeepAnswer(ILineTuneSession run, string outcome, string summary) =>
        _configService.Store.Calibrations.Add(
            Gains(new CalibrationRecord(CalibrationKinds.LineTune, outcome, summary), run));

    private CalibrationRecord Gains(CalibrationRecord record, ILineTuneSession run)
    {
        // The operator's own values and way: the first run's, as it started (a compare's first run is on his way).
        var first = run is LineTuneBothModes both ? both.First : (LineTuneRun)run;
        var o = first.Operator;
        bool ownStanley = first.OwnMode ? first.Stanley : !first.Stanley;
        record.Value("stanley", run.Stanley)
            .Value("stanleyBefore", ownStanley)
            .Value("lookAheadHoldBefore", o.LookAheadHold)
            .Value("stanleyDistanceGainBefore", o.StanleyDistanceGain)
            .Value("stanleyHeadingGainBefore", o.StanleyHeadingGain);
        if (run.Found is { } f)
            record.Value("lookAheadHold", f.LookAheadHold)
                .Value("stanleyDistanceGain", f.StanleyDistanceGain)
                .Value("stanleyHeadingGain", f.StanleyHeadingGain);
        return record;
    }

    private static string FirstSentence(string text)
    {
        int end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }

    /// <summary>The browser holding control went away: AutoSteer goes off, and the run ends.</summary>
    public void OnControlEnded() => _run?.Stop("The browser in control went away.");

    // A steering setting changed by hand while the run measures: what it measures is not
    // what the operator set any more. After the run, the value found was measured with the old ones.
    private void OnGuidanceSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_settingByUs || _run == null)
            return;
        switch (e.PropertyName)
        {
            case nameof(GuidanceConfig.IsPurePursuit):
            case nameof(GuidanceConfig.GoalPointLookAheadHold):
            case nameof(GuidanceConfig.GoalPointLookAheadMult):
            case nameof(GuidanceConfig.GoalPointAcquireFactor):
            case nameof(GuidanceConfig.MinLookAheadDistance):
            case nameof(GuidanceConfig.StanleyDistanceErrorGain):
            case nameof(GuidanceConfig.StanleyHeadingErrorGain):
            case nameof(GuidanceConfig.PurePursuitIntegralGain):
            case nameof(GuidanceConfig.StanleyIntegralGainAB):
                _run.Invalidate("A steering setting was changed.");
                break;
        }
    }

    // The same for what the steer module and the guidance take from the AutoSteer and vehicle
    // settings (the sliders beside this panel): the wheels answer another way after a change.
    private void OnSteeringSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_run == null)
            return;
        switch (e.PropertyName)
        {
            case nameof(AutoSteerConfig.WasOffset):
            case nameof(AutoSteerConfig.CountsPerDegree):
            case nameof(AutoSteerConfig.Ackermann):
            case nameof(AutoSteerConfig.ProportionalGain):
            case nameof(AutoSteerConfig.MaxPwm):
            case nameof(AutoSteerConfig.MinPwm):
            case nameof(AutoSteerConfig.InvertWas):
            case nameof(AutoSteerConfig.InvertMotor):
            case nameof(AutoSteerConfig.SideHillCompensation):
            // The dead zone holds the wheels still near the line (AutoSteerService): a value measured with
            // another one is not the one the operator steers with (Sourcery on the review copy of official #805).
            case nameof(AutoSteerConfig.DeadzoneHeading):
            case nameof(AutoSteerConfig.DeadzoneDelay):
            case nameof(VehicleConfig.Wheelbase):
            case nameof(VehicleConfig.MaxSteerAngle):
            case nameof(VehicleConfig.MaxAngularVelocity):
            case nameof(VehicleConfig.AntennaPivot):
            case nameof(VehicleConfig.AntennaOffset):
            // Where the implement hangs: a front implement's reach moves the line steered round a bend
            // (FrontToolLine), the drawbar the trailed implement's slip the line is moved by
            // (ImplementLineShift) (Sourcery on fork #642).
            case nameof(VehicleConfig.HitchLength):
            case nameof(VehicleConfig.FrontHitchLength):
                _run.Invalidate("A steering setting was changed.");
                break;
        }
    }

    // The implement's offset, width or overlap moves the line the run steers (the passes are laid with
    // them): what it measures after that is the line moving, not the steering (Sourcery on the review copy
    // of official #805). So do the sections' widths (the pass spacing is their sum less the overlap), the
    // way the implement is hung (a front implement's line round a bend, a trailed implement's line shift)
    // and its lengths (Sourcery on fork #642).
    private void OnToolSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The page and a profile set the sections' widths again whole, often to what they were: only a
        // change of the pass spacing moves the line.
        bool spacingMoved = PassSpacingMoved();
        if (_run == null)
            return;
        switch (e.PropertyName)
        {
            case nameof(ToolConfig.SectionWidths):
                if (spacingMoved)
                    _run.Invalidate("A tool setting that moves the line was changed.");
                break;
            case nameof(ToolConfig.Offset):
            case nameof(ToolConfig.Width):
            case nameof(ToolConfig.Overlap):
            case nameof(ToolConfig.IsToolTrailing):
            case nameof(ToolConfig.IsToolTBT):
            case nameof(ToolConfig.IsToolRearFixed):
            case nameof(ToolConfig.IsToolFrontFixed):
            case nameof(ToolConfig.WorkingPointFromHitch):
            case nameof(ToolConfig.TrailingHitchLength):
            case nameof(ToolConfig.TankTrailingHitchLength):
            case nameof(ToolConfig.TrailingToolToPivotLength):
                _run.Invalidate("A tool setting that moves the line was changed.");
                break;
        }
    }

    // The pass spacing as the pipeline lays the passes (GuidanceStep: ActualToolWidth less the overlap),
    // kept to tell a change of it from the same widths set again.
    private double _passSpacing;
    private double PassSpacing() => _configService.Store.ActualToolWidth - _configService.Store.Tool.Overlap;
    private bool PassSpacingMoved()
    {
        double now = PassSpacing();
        bool moved = !now.Equals(_passSpacing);
        _passSpacing = now;
        return moved;
    }

    // Another vehicle profile loaded (or the profile saved under another name): the run and a
    // value found belong to the vehicle they were measured on, whatever its guidance values are.
    // Another tool profile moves the line as its settings do.
    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool spacingMoved = PassSpacingMoved();
        if (_run == null)
            return;
        if (e.PropertyName == nameof(ConfigurationStore.NumSections) && spacingMoved)
            _run.Invalidate("A tool setting that moves the line was changed.");
        else if (e.PropertyName == nameof(ConfigurationStore.ActiveVehicleProfileName))
            _run.Invalidate("Another vehicle profile was loaded.");
        else if (e.PropertyName == nameof(ConfigurationStore.ActiveToolProfileName))
            _run.Invalidate("Another tool profile was loaded.");
    }

    /// <summary>One GPS cycle, on the host loop (MainViewModel.ApplyGpsCycleResult).</summary>
    public void OnCycle(GpsCycleResult r, object? selectedTrack)
    {
        if (!Active)
            return;
        var g = r.Guidance;
        var turn = r.YouTurn;
        double room = turn is { IsEnabled: true } && turn.DistanceToHeadland < 1e6 ? turn.DistanceToHeadland : double.PositiveInfinity;
        bool fixOk = r.GpsValid && (r.FixQuality == 4 || r.SentenceType == GpsSentenceType.Simulator);
        var s = new LineTuneSample(
            TimeS: NowS(),
            Engaged: r.IsAutoSteerEngaged,
            SpeedKmh: Math.Abs(r.Speed) * 3.6,
            Xte: g?.CrossTrackError ?? 0,
            NudgeOffset: g?.NudgeOffset ?? 0,
            HeadingSameWay: g?.IsHeadingSameWay ?? true,
            Track: selectedTrack,
            Pass: g?.HowManyPathsAway ?? 0,
            Turning: turn is { IsExecuting: true },
            RoomAheadM: room,
            FixOk: fixOk,
            Reverse: r.IsReverse,
            Contour: g?.IsContourMode == true);
        _run!.OnSample(s);
    }

    // ------------------------------------------------------------ ILineTuneActions

    void ILineTuneActions.Nudge(double meters) => _intents.RequestGuidanceNudge(meters);

    void ILineTuneActions.SetGains(GuidanceGainsOverride? gains) => _pipeline.SetGuidanceGainsOverride(gains);
}
