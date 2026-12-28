// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.AutoSteer;

/// <summary>
/// Statistical WAS zero analyzer ported from upstream CSmartWAS.cs.
/// Accumulates steer-angle samples while autosteer is engaged and
/// driving conditions are stable, then recommends a WAS offset
/// based on the median of the distribution. Confidence scoring
/// combines normal-fit, magnitude penalty, and sample-size factor.
/// <para><b>Only where the tractor drives straight</b> (fork only; a tester's Smart WAS, 7 Dec 2026): the wheels are
/// at their true straight when the tractor's own path is straight, whatever the guidance asks, and nowhere else. A
/// reading counts only when the pivot's path from <see cref="StraightHalfM"/> before it to as far after it stays within
/// <see cref="StraightToleranceM"/> of the chord between the two ends (a bend of a radius over 1 km): curves, Go around
/// bends, U-turns, the way back onto a line after a nudge, Tune on Line's moves and AutoSteer joining a line are left
/// out. A reading is judged once the tractor is that far past it (the wheels at its moment make the path after it), so
/// it waits about 10 m before it counts, and one with no path known before it (just after Start or Apply, a jump of
/// the position, a second with no fix) is left out. Upstream took every reading on a line within 0.5 m: on a slope with short runs, and
/// pressed four more times in 44 s, it moved a tester's zero 1.5° and the tractor then ran 10 cm beside its line on
/// both ways while sowing.</para>
/// <para><b>After Apply it starts again</b>: <see cref="TakeForApply"/> hands the calibration over and lets the readings
/// go in one step (they were taken with the zero before, and a second Apply finds nothing), so Apply is offered again
/// only with <see cref="MIN_SAMPLES"/> new ones. Upstream shifted the old ones by the offset applied and offered Apply
/// again at once, and each press took in the tractor's own way back to its line. The path starts again too, so a
/// reading in the first <see cref="StraightHalfM"/> after it, which the module may still have measured with the zero
/// before, is never kept.</para>
/// <para><b>One steering set-up</b> (Sourcery on fork #657): the readings are of the vehicle and tool profiles (their
/// names and files), the WAS offset, counts per degree, Ackermann and Invert WAS they were taken with
/// (<see cref="Setup"/>). Another one in use (a profile loaded, another file under the same name, the WAS zero set by
/// hand or by the wizard) starts again with nothing at once, on the thread that made the change (the store's and the
/// AutoSteer settings' PropertyChanged, <see cref="SetupChanged"/>), and again at the next reading, the next fix and at
/// Apply, so a zero is never worked out from readings of two set-ups nor applied to another one. Every change of one of
/// them is counted as it is made (<c>_setupChanges</c>), so one changed and put back between two looks starts again
/// too: the readings taken while it was changed are let go with the rest.</para>
/// <para><b>Only fixes it may measure by</b> (Sourcery on fork #657): the GPS cycle goes on with a fix its fix checks
/// turned down (quality, HDOP) and with one the RTK hold moves, and steers by them; neither is where the receiver puts
/// the tractor, so each is a gap in the path, as a fix lost is. A fix turned down only for its corrections' age is
/// measured by (the GPS cycle's <c>measuredBy</c>, 9 Dec 2026: a tester's NTRIP link lost just before AutoSteer went on
/// left out every reading, the receiver RTK fixed). The readings left out for a fix turned down itself are counted apart
/// from those of a path not straight (<see cref="SmartWasSnapshot.NoFix"/>), so the panel says which; those left out at
/// a place the RTK hold or the Offset Fix moved are not straight (Sourcery on fork #660).</para>
/// <para><b>The tractor's readings apart from the implement's in work</b> (fork only, 9 Dec 2026; Fork Extras ›
/// <c>steerTrim</c> on and Tool › Switches › Work switch on): a no-till drill in work pulls the tractor to one side, and
/// on a tester's Maxxum the wheels went straight at 0.15° lifted and at 1.4° sowing. Each reading is kept with what the
/// work switch said at its moment (<see cref="ISteerTrimState.Work"/>): lifted, it is the tractor's and goes to the WAS
/// zero (<see cref="SmartWasSnapshot.RecommendedOffset"/>); in work, it is the implement's and goes to its own angle in
/// work (<see cref="SmartWasSnapshot.RecommendedTrim"/>: the median in work less the median lifted); for a few seconds
/// after the implement went in or out, while the work switch says the other thing and is held, while the angle added is
/// moving and while the work switch is not heard it is neither and is left out (<see cref="SmartWasSnapshot.Settling"/>).
/// The implement's angle is valid only with the tractor's zero valid from the same readings (Sourcery on fork #662): a
/// difference of two medians taken with one WAS zero, which no later zero changes; taken against a zero assumed right, a
/// later Apply of the zero left it off by as much. So Apply puts in the zero, and the implement's angle with it when that
/// is valid too. With the extra off or no work switch every reading is the tractor's, as before. Whether they are told
/// apart, and by which work switch read which way (its source and active low), is part of the steering set-up: changed,
/// it starts again.</para>
/// <para><b>Threads</b>: <see cref="AddSample"/> on the PGN 253 receive thread (under AutoSteerService's steer data
/// lock), <see cref="AddPosition"/> on the GPS cycle's thread (AutoSteerService.ProcessSimulatedPosition), the commands
/// on the host loop, a change of the steering set-up on the thread that makes it (the host loop); all of the state is
/// under <c>_dataLock</c>, but for the count of set-up changes, added to (Interlocked) before the lock is taken. Whether it collects is written under it too, and also
/// read without it (a volatile field) as a quick look on the two receive threads, looked at again under the lock before
/// anything is changed (Sourcery on fork #657). Whether a section is on is read from section control
/// without its owner's thread (the 100 Hz control tick): a reading a tick late is a share of a statistic. The steering
/// set-up is read from the configuration store on the two receive threads and the host loop (single fields, written by
/// the host loop). A snapshot carries a version that only grows (<see cref="SmartWasSnapshot.Version"/>): one published
/// after a newer one (each is published outside the lock) is older, and the view model leaves it. Each subscriber is
/// told on its own, and one that throws is written to the log and never reaches the thread that published
/// (<see cref="Publish"/>): the GPS cycle, the PGN 253 receive thread and a setting's change publish too. The list
/// of subscribers is changed on any thread under a lock of its own, as a new array, and read without it.</para>
/// </summary>
public sealed class SmartWasCalibrationService : ISmartWasCalibrationService
{
    // Buffer sizing
    private const int MAX_SAMPLES = 2000;
    private const int MIN_SAMPLES = 200;

    // Gating thresholds — converted from upstream's km/h and mm to AgOpenWeb's m/s and m.
    private const double MIN_SPEED_MPS = 2.0 / 3.6;   // 2 km/h ≈ 0.5556 m/s
    private const double MAX_DIST_OFF_M = 0.5;        // 500 mm
    private const double MAX_ANGLE_DEG = 15.0;

    /// <summary>How far the path is looked at before a reading and after it (fork).</summary>
    public const double StraightHalfM = 10.0;

    /// <summary>How far the path may be from the chord of those 20 m (fork): 5 cm is a bend of a radius over 1 km, a
    /// wheel angle under 0.15° on a 2.7 m wheelbase, and well over an RTK fix's noise.</summary>
    public const double StraightToleranceM = 0.05;

    // The chord of the 20 m must be at least this share of them: a path that turned back (reversing) is not straight.
    // One that backed up less than that on its own line is seen by its points going back along the chord.
    private const double MinChordShare = 0.9;

    // A point of the path every 0.25 m at least (a tractor at its tightest turn leaves the chord of 0.25 m by 2 mm).
    private const double PathStepM = 0.25;

    /// <summary>A step between two fixes longer than this is a gap (fork; Sourcery on fork #657): the path between them
    /// is not seen, so it is not taken for straight, and the readings waiting are left out. Fixes lost for a moment, or
    /// a jump (another field's plane, the simulator moved). At 10 fixes a second a step is 1 m at 36 km/h. Between two
    /// fixes no further apart, a tractor at its tightest turn (5 m) that left their chord and came back onto it with the
    /// same heading was at most k L² / 16 off it, 1.25 cm (with 2 m it was 5 cm, the whole tolerance).</summary>
    public const double PathGapM = 1.0;

    /// <summary>A time between two fixes longer than this is a gap too (fork; Sourcery on fork #657): fixes lost while
    /// the tractor turned and came back near where the last one was are not a straight chord. The same second without
    /// a GPS update that takes AutoSteer off (#169); fixes held back and then come in a burst (a Wi-Fi link) are a gap
    /// as well, which leaves readings out, never takes one in.</summary>
    public const double PathGapS = 1.0;
    private const int PathCapacity = 512;     // 128 m at least: a reading needs 20 m of it.
    private const int PendingCapacity = 1024; // 10 m at 2 km/h and 10 readings a second is 180.

    // Confidence scoring weights (sum to 1.0)
    private const double NORMAL_FIT_1SIGMA_WEIGHT = 0.3;
    private const double NORMAL_FIT_2SIGMA_WEIGHT = 0.3;
    private const double MAGNITUDE_WEIGHT = 0.2;
    private const double SIZE_WEIGHT = 0.2;

    private const double EXPECTED_PCT_1SIGMA = 0.68;
    private const double EXPECTED_PCT_2SIGMA = 0.95;
    /// <summary>The largest correction a calibration is valid with (its magnitude is under this): Apply checks before it
    /// takes the calibration that a correction this large either way still leaves a WAS zero PGN 252 can carry, so one
    /// it refuses is still there (fork; Sourcery on fork #657).</summary>
    public const double LargestOffsetDeg = 10.0;
    private const double MAX_OFFSET_DEG = LargestOffsetDeg;

    // Validity gates
    private const double MIN_VALID_CONFIDENCE = 40.0;

    private readonly IAutoSteerService _autoSteerService;
    private readonly ConfigurationStore _configStore;
    private readonly ISectionControlService? _sections;
    private readonly IClock? _clock;
    private readonly ILogger? _logger;
    private readonly ISteerTrimState? _trim;

    // A reading kept, with what it was taken in (for the calibration record).
    private readonly record struct Sample(double Angle, double SpeedMps, bool SectionOn);

    // A reading waiting for the path after it; D is the distance driven when it came. InWork: the implement's (fork).
    private readonly record struct Pending(double Angle, double SpeedMps, bool SectionOn, double D, bool InWork);

    // The tractor's readings (lifted, or all of them when not told apart), and the implement's in work (fork).
    private readonly List<Sample> _history = new(MAX_SAMPLES + 1);
    private readonly List<Sample> _workHistory = new(MAX_SAMPLES + 1);
    private readonly Queue<Pending> _pending = new(PendingCapacity);
    private readonly object _dataLock = new();

    // The pivot's path: a ring of points at least PathStepM apart, with the distance driven to each.
    private readonly double[] _pathE = new double[PathCapacity];
    private readonly double[] _pathN = new double[PathCapacity];
    private readonly double[] _pathD = new double[PathCapacity];
    private int _pathStart;
    private int _pathCount;
    // The last position heard (not kept as a point until PathStepM from the last point).
    private double _lastE, _lastN;
    private long _lastAt;
    private bool _hasLast;

    private double _meanAngle;
    private double _medianAngle;
    private double _stdDeviation;
    private double _recommendedOffset;
    private double _confidenceLevel;
    private bool _hasValidCalibration;
    // The implement's angle in work (fork): the median of its readings, the angle to add, how sure.
    private double _workMedian;
    private double _workStdDev;
    private double _recommendedTrim;
    private double _trimConfidence;
    private bool _hasValidTrim;
    private volatile bool _isCollecting;
    private int _notStraight;
    // Readings left out because the implement had just gone in or out of work (fork).
    private int _settling;
    private int _settlingTold;
    // Readings left out because the fixes were poor ones, turned down by the fix checks (fork, 9 Dec 2026): told apart
    // from a path that was not straight, so the panel says why. _poorFix: the last fix heard while collecting was one.
    private int _noFix;
    private bool _poorFix;
    // The readings left out as the last snapshot published told them: more left out since are told at the next fix.
    private int _notStraightTold;
    private int _noFixTold;
    private long _version;

    /// <summary>The steering set-up a reading is of (fork): the readings kept are all of one. <c>Changes</c> is the count
    /// of changes made to it when it was read, so one changed and put back is another set-up too. The profiles' files
    /// with their names: another file loaded under the same name is another set-up.</summary>
    private readonly record struct Setup(long Changes, string Vehicle, string VehicleFile, string Tool, string ToolFile,
        int WasOffset, double CountsPerDegree, int Ackermann, bool InvertWas, bool Splits, bool WorkActiveLow,
        bool WorkFromBoard);

    // The set-up the readings kept are of; none until the first reading or fix after a start again.
    private Setup? _setup;

    // Every change of the set-up, counted as it is made (Sourcery on fork #657: a change put back before the next fix was
    // never seen, and the readings taken while it was changed were kept with the others).
    private long _setupChanges;

    public SmartWasCalibrationService(IAutoSteerService autoSteerService, ConfigurationStore configStore,
        ISectionControlService? sections = null, IClock? clock = null,
        ILogger<SmartWasCalibrationService>? logger = null, ISteerTrimState? trim = null)
    {
        _autoSteerService = autoSteerService;
        _configStore = configStore;
        _sections = sections;
        _clock = clock;
        _logger = logger;
        _trim = trim;
        // The store and its AutoSteer settings live as long as this service (one of each per backend).
        _configStore.PropertyChanged += OnStoreChanged;
        _configStore.AutoSteer.PropertyChanged += OnAutoSteerChanged;
    }

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(ConfigurationStore.ActiveVehicleProfileName)
            || e.PropertyName == nameof(ConfigurationStore.ActiveVehicleProfilePath)
            || e.PropertyName == nameof(ConfigurationStore.ActiveToolProfileName)
            || e.PropertyName == nameof(ConfigurationStore.ActiveToolProfilePath))
            SetupChanged();
    }

    private void OnAutoSteerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(AutoSteerConfig.WasOffset)
            || e.PropertyName == nameof(AutoSteerConfig.CountsPerDegree)
            || e.PropertyName == nameof(AutoSteerConfig.Ackermann)
            || e.PropertyName == nameof(AutoSteerConfig.InvertWas))
            SetupChanged();
    }

    /// <summary>A change of the steering set-up, on the thread that made it (fork; Sourcery on fork #657): counted, and the
    /// readings and the calibration of the set-up before are let go at once and the screens told, so Apply is not offered
    /// for them while no fix the cycle measures by or no reading that passes its gates comes (the receiver silent, the
    /// tractor standing). The look at each reading, fix and Apply stays: it sees a change made between this look and the
    /// count.</summary>
    private void SetupChanged()
    {
        Interlocked.Increment(ref _setupChanges);
        SmartWasSnapshot snap;
        lock (_dataLock)
        {
            // Nothing kept of any set-up (just started, or started again): the next reading or fix takes the one in use.
            if (_setup is null || !SetupChangedLocked()) return;
            snap = BuildSnapshotLocked();
        }
        Publish(snap);
    }

    /// <summary>Tells each subscriber on its own (fork; Sourcery on fork #657): one that throws is written to the log and
    /// never reaches the thread that published, the GPS cycle's or the PGN 253 receive thread among them, nor keeps the
    /// others from being told.</summary>
    private void Publish(SmartWasSnapshot snap)
    {
        // The list as it is now: one added or taken off meanwhile makes a new list, and this one is not changed.
        foreach (var handler in Volatile.Read(ref _subscribers))
        {
            try
            {
                handler(this, snap);
            }
            catch (Exception ex)
            {
                try
                {
                    _logger?.LogWarning(ex, "[SmartWas] A screen was not told the calibration's state: {Message}",
                        ex.Message);
                }
                catch
                {
                    // Best-effort: the log itself failing never stops the GPS cycle either.
                }
            }
        }
    }

    // The time between two fixes (a monotonic clock; a test's own when given).
    private IClock Time => _clock ?? Clock.Current;

    public bool IsCollecting => _isCollecting;

    // The subscribers, a new array at each one added or taken off (the screens, a few times a run), so a publish on the
    // GPS cycle's thread allocates nothing: GetInvocationList would copy the list at each one.
    private EventHandler<SmartWasSnapshot>[] _subscribers = [];
    private readonly object _subscribersLock = new();

    public event EventHandler<SmartWasSnapshot>? SnapshotChanged
    {
        add
        {
            if (value == null) return;
            lock (_subscribersLock)
                Volatile.Write(ref _subscribers, [.. _subscribers, value]);
        }
        remove
        {
            if (value == null) return;
            lock (_subscribersLock)
            {
                // The last one added goes first, as an event's own remove does.
                int i = Array.LastIndexOf(_subscribers, value);
                if (i < 0) return;
                Volatile.Write(ref _subscribers, [.. _subscribers[..i], .. _subscribers[(i + 1)..]]);
            }
        }
    }

    public void Start()
    {
        SmartWasSnapshot snap;
        lock (_dataLock)
        {
            // Already collecting: nothing changes (Sourcery on fork #657: a second Start let the readings waiting go and
            // the path with them).
            if (_isCollecting) return;
            // The path while it was stopped is not known, nor the fixes.
            ForgetPathLocked();
            _poorFix = false;
            _isCollecting = true;
            // Told at once (Sourcery on fork #657): the panel said Stopped until a reading was judged, 10 m on.
            snap = BuildSnapshotLocked();
        }
        Publish(snap);
    }

    public void Stop()
    {
        SmartWasSnapshot snap;
        lock (_dataLock)
        {
            _isCollecting = false;
            ForgetPathLocked();
            // Told at once, with the readings waiting counted as left out.
            snap = BuildSnapshotLocked();
        }
        Publish(snap);
    }

    public void Reset()
    {
        SmartWasSnapshot snap;
        lock (_dataLock)
        {
            ClearLocked();
            snap = BuildSnapshotLocked();
        }
        Publish(snap);
    }

    public void AddPosition(double easting, double northing, bool measuredBy, bool poorFix = false)
    {
        if (!_isCollecting) return;
        SmartWasSnapshot snap;
        if (!measuredBy || !double.IsFinite(easting) || !double.IsFinite(northing))
        {
            // Not where the receiver puts the tractor (Sourcery on fork #657): the path through it is not seen, the
            // readings waiting are left out, and none is taken (AddSample wants a path) until a fix that is.
            lock (_dataLock)
            {
                if (!_isCollecting) return;
                // The readings waiting, and those that come until a fix it may measure by, are left out: for the fix
                // when the fix itself was turned down, else as not straight (a place moved by the RTK hold or the Offset
                // Fix, or no number, is no poor GPS fix: Sourcery on fork #660).
                ForgetPathLocked(noFix: poorFix);
                _poorFix = poorFix;
                // Told, as at any gap, when readings were left out since the panel was last told: the ones waiting, and
                // those that came while no path was seen.
                if (!UntoldLocked()) return;
                snap = BuildSnapshotLocked();
            }
            Publish(snap);
            return;
        }

        long at = Time.GetTimestamp();
        lock (_dataLock)
        {
            if (!_isCollecting) return;
            _poorFix = false;
            // Another steering set-up in use: the readings kept are of the one before.
            bool startedAgain = SetupChangedLocked();
            if (_hasLast && (GeometryMath.Distance(easting, northing, _lastE, _lastN) > PathGapM
                             || Time.ElapsedSeconds(_lastAt, at) > PathGapS))
            {
                // Fixes lost, another plane, the simulator put elsewhere: the path between is not seen.
                ForgetPathLocked();
            }
            _lastE = easting;
            _lastN = northing;
            _lastAt = at;
            _hasLast = true;
            bool judged = false;
            if (_pathCount == 0)
                PushPointLocked(easting, northing, 0);
            else
            {
                int newest = Index(_pathCount - 1);
                double step = GeometryMath.Distance(easting, northing, _pathE[newest], _pathN[newest]);
                if (step >= PathStepM)
                {
                    PushPointLocked(easting, northing, _pathD[newest] + step);
                    judged = JudgePendingLocked();
                }
            }
            // Told when a reading was judged, the set-up started again or readings were left out since the panel was
            // last told (the ones waiting at a gap, those that came while no path was seen).
            if (!judged && !startedAgain && !UntoldLocked()) return;
            snap = BuildSnapshotLocked();
        }
        Publish(snap);
    }

    public void AddSample(double steerAngleDegrees, double speedMps, double crossTrackErrorMeters)
    {
        // Outside-lock fast checks. Speed and cross-track error are the caller's
        // own receive-thread values; IsCollecting / IsEngaged are single-field
        // reads that can race by one sample, which is harmless in a 200-sample average.
        if (!_isCollecting) return;
        if (!_autoSteerService.IsEngaged) return;
        if (!(speedMps >= MIN_SPEED_MPS)) return;
        if (!(Math.Abs(crossTrackErrorMeters) <= MAX_DIST_OFF_M)) return;
        if (!(Math.Abs(steerAngleDegrees) <= MAX_ANGLE_DEG)) return;

        // No Invert WAS flip here: the module has already applied the inversion to the
        // reported angle, and the zeroing formula (offset -= angle * cpd) is the same either
        // way (#103, see WasCalibration). Flipping made Smart WAS push the offset the wrong
        // way on inverted sensors.

        bool sectionOn = _sections?.IsAnySectionOn ?? false;
        // What the work switch says at its moment (fork): read here, as the section's state, by one field.
        var work = _trim?.Work ?? SteerWork.NotSplit;
        SmartWasSnapshot snap;
        lock (_dataLock)
        {
            if (!_isCollecting) return;
            // Another steering set-up in use since the last look (Sourcery on fork #657): the readings kept are of the one
            // before, and are let go with the path, so this one has no path to be placed on. Told at once.
            bool startedAgain = SetupChangedLocked();
            // Told apart in this set-up, and the implement just in or out of work: neither the tractor's nor its own
            // (fork). Left out, told at the next fix as the others.
            bool inWork = _setup is { Splits: true } && work == SteerWork.InWork;
            // Settling is left out whether they are told apart or not: the angle added easing out after the trim was
            // switched off moves the wheels too (Sourcery on fork #662).
            if (work == SteerWork.Settling || (_setup is { Splits: true } && work == SteerWork.NotSplit))
            {
                _settling++;
                if (!startedAgain) return;
                snap = BuildSnapshotLocked();
            }
            else if (!_hasLast || _pathCount == 0)
            {
                // No path seen to place it on (just started, a gap, a fix it may not measure by, the set-up changed):
                // left out, and told at the next fix (Sourcery on fork #657: it was not counted). Not told here, on each
                // reading, unless the set-up started again. Counted for the fix when the last fix was one it may not
                // measure by (fork, 9 Dec 2026).
                if (_poorFix) _noFix++;
                else _notStraight++;
                if (!startedAgain) return;
                snap = BuildSnapshotLocked();
            }
            else
            {
                // Waits for the path after it: the distance driven at its moment.
                int newest = Index(_pathCount - 1);
                double d = _pathD[newest] + GeometryMath.Distance(_lastE, _lastN, _pathE[newest], _pathN[newest]);
                bool full = _pending.Count >= PendingCapacity;
                if (full)
                {
                    _pending.Dequeue();
                    _notStraight++; // left out: never judged
                }
                _pending.Enqueue(new Pending(steerAngleDegrees, speedMps, sectionOn, d, inWork));
                // Only a full queue (no path coming on: the fixes stopped) changes what the panel shows here.
                if (!full) return;
                snap = BuildSnapshotLocked();
            }
        }
        Publish(snap);
    }

    public bool TakeForApply(out SmartWasSnapshot taken)
    {
        SmartWasSnapshot snap;
        bool ok;
        taken = default;
        lock (_dataLock)
        {
            // Of another set-up (not seen yet at a fix): let go, nothing to apply.
            bool startedAgain = SetupChangedLocked();
            // The implement's angle is valid only with the zero (AnalyzeDataLocked), so the zero decides.
            ok = !startedAgain && _hasValidCalibration;
            if (!ok && !startedAgain)
                return false;
            if (ok)
            {
                // The readings still waiting for the path after them are let go with the rest: left out, and counted in
                // what is handed over, which the calibration record says (Sourcery on fork #657).
                ForgetPathLocked();
                taken = BuildSnapshotLocked(published: false);
                // The readings kept were taken with the zero before, and the tractor now comes back to its line: start
                // with nothing, and offer Apply again only with MIN_SAMPLES readings taken with the new zero.
                ClearLocked();
            }
            snap = BuildSnapshotLocked();
        }
        Publish(snap);
        return ok;
    }

    public SmartWasSnapshot GetSnapshot()
    {
        lock (_dataLock)
        {
            return BuildSnapshotLocked(published: false);
        }
    }

    private void ClearLocked()
    {
        _history.Clear();
        _workHistory.Clear();
        ForgetPathLocked();
        _notStraight = 0;
        _noFix = 0;
        _settling = 0;
        _setup = null;
        _meanAngle = 0;
        _medianAngle = 0;
        _stdDeviation = 0;
        _recommendedOffset = 0;
        _confidenceLevel = 0;
        _hasValidCalibration = false;
        _workMedian = 0;
        _workStdDev = 0;
        _recommendedTrim = 0;
        _trimConfidence = 0;
        _hasValidTrim = false;
    }

    // noFix: forgotten at a fix it may not measure by, so the readings waiting are left out for the fix.
    private void ForgetPathLocked(bool noFix = false)
    {
        _pathStart = 0;
        _pathCount = 0;
        _hasLast = false;
        // The readings waiting are left out: the path after them is not seen.
        if (noFix) _noFix += _pending.Count;
        else _notStraight += _pending.Count;
        _pending.Clear();
    }

    // Readings were left out since the last snapshot published told them.
    private bool UntoldLocked() =>
        _notStraight != _notStraightTold || _noFix != _noFixTold || _settling != _settlingTold;

    private Setup SetupNow()
    {
        // The count first: a change made while the values are read counts after them, and the next look starts again.
        long changes = Interlocked.Read(ref _setupChanges);
        var a = _configStore.AutoSteer;
        bool splits = SplitsNow();
        // How the work switch is read, when it tells the readings apart (Sourcery on fork #662): read the other way or
        // from the other source, the readings kept would be on the wrong side.
        var c = _configStore.Connections;
        return new Setup(changes, _configStore.ActiveVehicleProfileName ?? "", _configStore.ActiveVehicleProfilePath ?? "",
            _configStore.ActiveToolProfileName ?? "", _configStore.ActiveToolProfilePath ?? "",
            a.WasOffset, a.CountsPerDegree, a.Ackermann, a.InvertWas, splits,
            splits && _configStore.Tool.IsWorkSwitchActiveLow,
            splits && c.ImplementGpsEnabled && c.ImplementGpsWorkSwitch);
    }

    /// <summary>The readings are told apart by the work switch (fork): the steer trim on in Fork Extras and the tool's
    /// work switch on. Without a work state to read (a test's own service, a rig without it) they never are.</summary>
    private bool SplitsNow() =>
        _trim != null && _configStore.ForkExtras.IsOn(ForkExtra.SteerTrim) && _configStore.Tool.IsWorkSwitchEnabled;

    // True when the readings kept were of another set-up than the one in use: they are let go (start again).
    private bool SetupChangedLocked()
    {
        var now = SetupNow();
        if (_setup is not { } was)
        {
            _setup = now;
            return false;
        }
        if (was == now) return false;
        ClearLocked();
        _setup = now;
        return true;
    }

    private int Index(int logical) => (_pathStart + logical) % PathCapacity;

    private void PushPointLocked(double e, double n, double d)
    {
        int i;
        if (_pathCount < PathCapacity)
            i = Index(_pathCount++);
        else
        {
            i = _pathStart;
            _pathStart = (_pathStart + 1) % PathCapacity;
        }
        _pathE[i] = e;
        _pathN[i] = n;
        _pathD[i] = d;
    }

    // Judges the readings the tractor is now StraightHalfM past; true when any was judged.
    private bool JudgePendingLocked()
    {
        double travelled = _pathD[Index(_pathCount - 1)];
        bool judged = false, kept = false;
        while (_pending.Count > 0 && _pending.Peek().D + StraightHalfM <= travelled)
        {
            var p = _pending.Dequeue();
            judged = true;
            if (IsStraightAroundLocked(p.D))
            {
                var into = p.InWork ? _workHistory : _history;
                into.Add(new Sample(p.Angle, p.SpeedMps, p.SectionOn));
                if (into.Count > MAX_SAMPLES)
                    into.RemoveAt(0);
                kept = true;
            }
            else
            {
                _notStraight++;
            }
        }
        if (kept && (_history.Count >= MIN_SAMPLES || _workHistory.Count >= MIN_SAMPLES))
            AnalyzeDataLocked();
        return judged;
    }

    /// <summary>The path from <see cref="StraightHalfM"/> before the distance <paramref name="d"/> to as far after it
    /// stays within <see cref="StraightToleranceM"/> of its chord, and the path is known that far back.</summary>
    private bool IsStraightAroundLocked(double d)
    {
        if (_pathCount < 2 || _pathD[Index(0)] > d - StraightHalfM)
            return false;
        int lo = FirstAtOrPastLocked(d - StraightHalfM);
        int hi = FirstAtOrPastLocked(d + StraightHalfM);
        if (lo < 0 || hi < 0 || hi <= lo)
            return false;
        int a = Index(lo), b = Index(hi);
        double ax = _pathE[b] - _pathE[a], ay = _pathN[b] - _pathN[a];
        double chord = GeometryMath.Distance(_pathE[b], _pathN[b], _pathE[a], _pathN[a]);
        if (chord < 2 * StraightHalfM * MinChordShare)
            return false;
        // The furthest the path has gone along the chord so far: a point back behind it by more than the tolerance is
        // the tractor reversing, which a short way back on its own line hides from the chord and from the distance
        // off it.
        double furthest = 0;
        for (int k = lo + 1; k < hi; k++)
        {
            int i = Index(k);
            double de = _pathE[i] - _pathE[a], dn = _pathN[i] - _pathN[a];
            double off = Math.Abs(de * ay - dn * ax) / chord;
            if (off > StraightToleranceM)
                return false;
            double along = (de * ax + dn * ay) / chord;
            if (along < furthest - StraightToleranceM)
                return false;
            if (along > furthest)
                furthest = along;
        }
        return true;
    }

    // The first point of the path at or past the distance d (the distances only grow), -1 for none.
    private int FirstAtOrPastLocked(double d)
    {
        int lo = 0, hi = _pathCount - 1;
        if (_pathD[Index(hi)] < d) return -1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_pathD[Index(mid)] >= d) hi = mid;
            else lo = mid + 1;
        }
        return lo;
    }

    // published: the snapshot goes to SnapshotChanged, so the readings left out it counts are told.
    private SmartWasSnapshot BuildSnapshotLocked(bool published = true)
    {
        if (published)
        {
            _notStraightTold = _notStraight;
            _noFixTold = _noFix;
            _settlingTold = _settling;
        }
        int count = _history.Count;
        int workCount = _workHistory.Count;
        int sectionOn = 0;
        double speed = 0;
        // Both lists added up one after the other, with no array of them: a snapshot is published on the GPS cycle's
        // thread, which takes no garbage while a calibration runs.
        AddUp(_history, ref sectionOn, ref speed);
        AddUp(_workHistory, ref sectionOn, ref speed);
        int kept = count + workCount;
        return new SmartWasSnapshot
        {
            Version = ++_version,
            IsCollecting = _isCollecting,
            SampleCount = count,
            Mean = _meanAngle,
            Median = _medianAngle,
            StdDev = _stdDeviation,
            RecommendedOffset = _recommendedOffset,
            Confidence = _confidenceLevel,
            HasValidCalibration = _hasValidCalibration,
            NotStraight = _notStraight,
            NoFix = _noFix,
            SectionOnShare = kept > 0 && _sections != null ? (double)sectionOn / kept : double.NaN,
            MeanSpeedMps = kept > 0 ? speed / kept : double.NaN,
            CountsPerDegree = _setup?.CountsPerDegree ?? 0,
            Splits = _setup?.Splits ?? SplitsNow(),
            WorkSampleCount = workCount,
            WorkMedian = _workMedian,
            WorkStdDev = _workStdDev,
            RecommendedTrim = _recommendedTrim,
            TrimConfidence = _trimConfidence,
            HasValidTrim = _hasValidTrim,
            Settling = _settling,
        };
    }

    private static void AddUp(List<Sample> list, ref int sectionOn, ref double speed)
    {
        foreach (var x in list)
        {
            if (x.SectionOn) sectionOn++;
            speed += x.SpeedMps;
        }
    }

    private void AnalyzeDataLocked()
    {
        // The tractor's readings: the WAS zero (upstream's analysis).
        if (_history.Count >= MIN_SAMPLES)
        {
            (_meanAngle, _medianAngle, _stdDeviation) = StatisticsOf(_history);

            // Recommended offset is the negative of the median: if the operator's
            // wheels-straight zero-point lies at -2.3°, applying +2.3° corrects it.
            _recommendedOffset = -_medianAngle;

            _confidenceLevel = ConfidenceOf(_history, _medianAngle, _stdDeviation, _recommendedOffset, MAX_OFFSET_DEG);

            _hasValidCalibration =
                _confidenceLevel > MIN_VALID_CONFIDENCE &&
                Math.Abs(_recommendedOffset) < MAX_OFFSET_DEG;
        }
        else
        {
            _hasValidCalibration = false;
        }

        // The implement's in work (fork): its straight less the tractor's. Shown against the WAS zero in use until the
        // tractor's readings give one, but valid only once they do (Sourcery on fork #662): taken against a zero assumed
        // right, a later Apply of the zero left it off by as much. The same tests of the readings, the angle's own size
        // against what the tool's setting takes in place of the offset's against the WAS zero's.
        if (_workHistory.Count >= MIN_SAMPLES)
        {
            (_, _workMedian, _workStdDev) = StatisticsOf(_workHistory);
            _recommendedTrim = _workMedian - (_hasValidCalibration ? _medianAngle : 0);
            _trimConfidence = ConfidenceOf(_workHistory, _workMedian, _workStdDev, _recommendedTrim,
                ToolConfig.MaxSteerTrimInWork);
            _hasValidTrim = _hasValidCalibration &&
                _trimConfidence > MIN_VALID_CONFIDENCE &&
                Math.Abs(_recommendedTrim) < ToolConfig.MaxSteerTrimInWork;
        }
        else
        {
            _hasValidTrim = false;
        }
    }

    private static (double Mean, double Median, double StdDev) StatisticsOf(List<Sample> list)
    {
        int count = list.Count;

        // Mean
        double sum = 0;
        for (int i = 0; i < count; i++) sum += list[i].Angle;
        double mean = sum / count;

        // Median (sort a copy of the angles; the buffer stays in the order the readings came)
        var sorted = new double[count];
        for (int i = 0; i < count; i++) sorted[i] = list[i].Angle;
        Array.Sort(sorted);
        double median = (count % 2 == 0)
            ? (sorted[count / 2 - 1] + sorted[count / 2]) * 0.5
            : sorted[count / 2];

        // Sample standard deviation
        double sd = 0;
        if (count > 1)
        {
            double sumSquares = 0;
            for (int i = 0; i < count; i++)
            {
                double d = list[i].Angle - mean;
                sumSquares += d * d;
            }
            sd = Math.Sqrt(sumSquares / (count - 1));
        }
        return (mean, median, sd);
    }

    // magnitude: the correction the readings recommend, penalised the larger it is against the largest one taken (limit).
    private static double ConfidenceOf(List<Sample> list, double median, double sd, double magnitude, double limit)
    {
        int count = list.Count;
        if (count < MIN_SAMPLES) return 0;

        int within1Std = 0;
        int within2Std = 0;
        for (int i = 0; i < count; i++)
        {
            double deviation = Math.Abs(list[i].Angle - median);
            if (deviation <= sd) within1Std++;
            if (deviation <= 2 * sd) within2Std++;
        }

        double pct1 = (double)within1Std / count;
        double pct2 = (double)within2Std / count;

        double score1 = 1 - Math.Abs(pct1 - EXPECTED_PCT_1SIGMA) / EXPECTED_PCT_1SIGMA;
        double score2 = 1 - Math.Abs(pct2 - EXPECTED_PCT_2SIGMA) / EXPECTED_PCT_2SIGMA;
        double magnitudeScore = Math.Max(0, 1 - Math.Abs(magnitude) / limit);
        double sizeFactor = Math.Min(1.0, (double)count / (MIN_SAMPLES * 3));

        double confidence =
            (score1 * NORMAL_FIT_1SIGMA_WEIGHT +
             score2 * NORMAL_FIT_2SIGMA_WEIGHT +
             magnitudeScore * MAGNITUDE_WEIGHT +
             sizeFactor * SIZE_WEIGHT) * 100.0;

        return Math.Max(0, Math.Min(100, confidence));
    }
}
