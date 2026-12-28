// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Services.Interfaces;

using CommunityToolkit.Mvvm.Input;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.ViewModels.Wizards.SteerWizard;

/// <summary>
/// Phase progression for the max-steering-angle measurement step.
/// </summary>
public enum MaxSteeringAnglePhase
{
    /// <summary>Waiting for the operator to start the test.</summary>
    WaitingToStart,

    /// <summary>Driving the wheels to full right lock and reading the plateau.</summary>
    MeasuringRight,

    /// <summary>Driving the wheels to full left lock and reading the plateau.</summary>
    MeasuringLeft,

    /// <summary>Final results captured, awaiting operator confirmation.</summary>
    Complete
}

/// <summary>
/// Drives the steering to full lock both directions and captures the
/// natural plateau angle from the WAS feedback. Split out from the
/// motor-direction step so the operator gets a distinct page for the
/// stress-style test — full lock pulses the hydraulics harder than
/// the small Phase A discovery sweep and deserves its own warnings.
///
/// The plateau detector watches WAS deltas between samples; once the
/// magnitude of change drops below <see cref="PlateauThresholdDeg"/>
/// for <see cref="PlateauStableSamples"/> consecutive samples, we
/// snapshot the angle. This works with both real-world steering
/// (which plateaus on hydraulic stops) and the simulator (which clamps
/// the simulated wheel angle at a configurable max — see Issue L).
/// </summary>
public class MaxSteeringAngleStepViewModel : SwitchGatedWizardStep
{
    /// <summary>Past any lock, and the most the service lets a free drive command ask for.</summary>
    private const double CommandedFullLockDeg = IAutoSteerService.FreeDriveLimitDeg;
    private const double PlateauThresholdDeg = 0.2;
    private const int PlateauStableSamples = 5;
    private const int PollIntervalMs = 100;
    private const int PlateauTimeoutMs = 6000;
    /// <summary>
    /// The most the wheels may move across the <see cref="PlateauStableSamples"/> readings of a plateau: as slow as
    /// <see cref="StillTurningDeg"/> a second. Each reading within <see cref="PlateauThresholdDeg"/> of the one before
    /// is under 2°/s, and wheels crawling at 1 to 2°/s on their way to the lock read as stopped there (Sourcery on fork
    /// #285).
    /// </summary>
    private const double PlateauMostMoveDeg = StillTurningDeg * PlateauStableSamples * PollIntervalMs / 1000.0;
    /// <summary>Settle at centre between the two locks; the end of the test waits for centre.</summary>
    private const int CenterReturnSettleMs = 800;
    /// <summary>
    /// Each side must move at least this far from the start angle to count as a real lock
    /// reading (AgOpenGPS rejects max steer angles under 5°). Stationary wheels "plateau"
    /// immediately, so without this the current angle was saved for both sides (#170).
    /// </summary>
    internal const double MinLockMovementDeg = 5.0;

    /// <summary>
    /// Wheels moving this far AWAY from the commanded side stop the test at once: the motor
    /// direction is wrong (the motor test was skipped, or the motor was rewired), and going
    /// on drives them into the opposite lock and holds them there.
    /// </summary>
    internal const double WrongWayLimitDeg = 3.0;

    /// <summary>
    /// A lock reading under this on either side is not taken as the lock: most steering turns
    /// 30° or more each way, and wheels that stop this short ran out of push (a hydraulic block's
    /// relief valve set low: a tester's tractor read 12° standing, 36° by hand) or turned too
    /// slowly for the plateau test. Saved, 90 % of it would be the Max Steer Angle that every
    /// line is steered with.
    /// </summary>
    internal const double ShortLockDeg = 20.0;

    /// <summary>
    /// A push that ran out of time with the wheels still moving at its last reading, and this
    /// much further on than a second before, was cut off on the way, not stopped: its last
    /// reading is no lock.
    /// </summary>
    internal const double StillTurningDeg = 1.0;

    /// <summary>Where a push ended, and whether its time ran out with the wheels still turning, it turned the wheels the
    /// wrong way (the reading that stopped it), or the run was stopped part way through it (its last reading).</summary>
    private readonly record struct Push(double Angle, bool StillTurning, bool WrongWay = false, bool PartWay = false);

    // The push being made: its last reading, so a run stopped part way keeps where the wheels had got to (fork only).
    private Push? _pushNow;

    /// <summary>The line that starts the result's "what to check" part; the page folds it away.</summary>
    internal const string WhatToCheckHeader = "\nWhat to check:\n";

    /// <summary>
    /// What to check when the wheels don't reach a lock: the steering pushes too weakly (stops) or
    /// gets too little oil or power (creeps), for each kind of steering. One line per point: the
    /// page sets "• " (a case), "– " (a kind of steering), "1. " (a step) and "· " (a point) out
    /// as a list (`wzHowTo`).
    /// </summary>
    internal const string WeakSteeringChecks =
        "Run the test again and watch the wheels.\n" +
        "• They stop before the lock and stay there: the steering pushes too weakly.\n" +
        "– Hydraulic valve block: its relief valve is set too low.\n" +
        "1. Engine running, oil warm.\n" +
        "2. Loosen the lock nut of the relief valve on the AutoSteer block, never the tractor's own.\n" +
        "3. Turn its screw a quarter turn in (clockwise), tighten the nut and run this test.\n" +
        "4. Repeat until the wheels reach both locks. Never go past the pressure on the block's plate or " +
        "the steering pressure in the tractor's manual (a gauge on the block's test port shows it).\n" +
        "5. Nothing changes: check the hoses. Pressure to P, return to T, a cylinder line to each of A and B; " +
        "on a load-sensing block, its LS line to the steering's own LS line.\n" +
        "– Motor on the steering wheel (a Keya):\n" +
        "· Run the engine: the tractor's own steering does the pushing.\n" +
        "· The module lets go as the wheels stop (its page shows a current kickout): raise the current trip " +
        "(AutoSteer, Turn Sensors) a little. Standing still, the steering wheel is at its heaviest.\n" +
        "· The motor turns but the steering wheel doesn't: its mount or adapter slips.\n" +
        "· The module restarts: its power supply drops when the motor pulls.\n" +
        "• They keep turning, slowly: too little oil or power reaches them.\n" +
        "– Hydraulic valve block:\n" +
        "· Check that the lock valves click when the test starts.\n" +
        "· Raise Max Limit (AutoSteer, Gain / PWM) a little, never past what the valve coil takes (its data sheet).\n" +
        "– Motor on the steering wheel (a Keya):\n" +
        "· Raise Max Limit (AutoSteer, Gain / PWM) a little: for a Keya it is the motor's speed.";

    internal const string WrongWayText = WarningMark +
        "The wheels turned the wrong way, so the test stopped and left them where they are. " +
        "Run the motor test first (Back): it finds the motor direction.";

    private HardwareInstalledStepViewModel? _hardwareStep;

    /// <summary>
    /// Injectable WAS reader. Production reads from
    /// <see cref="IAutoSteerService.LastSteerData"/>.
    /// </summary>
    internal Func<double>? ReadWasAngle { get; set; }

    public override string Title => "Maximum Steering Angle";

    public override string Description =>
        "Find the physical limits of the steering by briefly driving the " +
        "wheels to full lock in both directions. If your vehicle has " +
        "power steering that resists stationary turning, do this on level " +
        "ground at idle. Keep hands clear of the steering wheel.";

    public override bool ShouldSkip => _hardwareStep?.HardwareLevel == 0;

    public void SetHardwareStep(HardwareInstalledStepViewModel step) => _hardwareStep = step;

    public MaxSteeringAngleStepViewModel(IConfigurationService configService,
        IUiDispatcher dispatcher, IAutoSteerService? autoSteerService = null)
        : base(configService, autoSteerService, dispatcher)
    {
        StartTestCommand = new AsyncRelayCommand(RunMaxAngleMeasurementAsync, () => CanStartTest);
        RedoCommand = new AsyncRelayCommand(Redo);
    }

    private MaxSteeringAnglePhase _phase = MaxSteeringAnglePhase.WaitingToStart;
    public MaxSteeringAnglePhase Phase
    {
        get => _phase;
        set
        {
            if (SetProperty(ref _phase, value))
            {
                OnPropertyChanged(nameof(IsWaiting));
                OnPropertyChanged(nameof(IsMeasuring));
                OnPropertyChanged(nameof(IsComplete));
                OnPropertyChanged(nameof(PhaseDescription));
            }
        }
    }

    public bool IsWaiting => Phase == MaxSteeringAnglePhase.WaitingToStart;
    public bool IsMeasuring => Phase == MaxSteeringAnglePhase.MeasuringRight
                            || Phase == MaxSteeringAnglePhase.MeasuringLeft;
    public bool IsComplete => Phase == MaxSteeringAnglePhase.Complete;

    public string PhaseDescription => Phase switch
    {
        MaxSteeringAnglePhase.WaitingToStart =>
            "When you press Start, the wheels will turn fully right then " +
            "fully left. Each direction holds for a moment so the angle " +
            "can settle, then we capture the steady-state reading.",
        MaxSteeringAnglePhase.MeasuringRight =>
            "Measuring right lock... Keep hands clear.",
        MaxSteeringAnglePhase.MeasuringLeft =>
            "Measuring left lock... Keep hands clear.",
        MaxSteeringAnglePhase.Complete =>
            "Maximum steering angle captured.",
        _ => ""
    };

    private double _progress;
    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    private string _phaseResult = "";
    /// <summary>What the test found, or why it stopped. Each new text also goes to the log.</summary>
    public string PhaseResult
    {
        get => _phaseResult;
        set
        {
            if (SetProperty(ref _phaseResult, value))
                LogLines(value);
        }
    }

    private double _detectedMaxAngleRight;
    public double DetectedMaxAngleRight
    {
        get => _detectedMaxAngleRight;
        set => SetProperty(ref _detectedMaxAngleRight, value);
    }

    private double _detectedMaxAngleLeft;
    public double DetectedMaxAngleLeft
    {
        get => _detectedMaxAngleLeft;
        set => SetProperty(ref _detectedMaxAngleLeft, value);
    }

    private int _maxSteerAngle;
    /// <summary>
    /// Final max steer angle as a raw WAS value. Conservative:
    /// <c>min(left, right) * 0.9</c>.
    /// </summary>
    [SettingOf(typeof(VehicleConfig), nameof(VehicleConfig.MaxSteerAngle))]
    public int MaxSteerAngle
    {
        get => _maxSteerAngle;
        set => SetProperty(ref _maxSteerAngle, value);
    }

    private bool _calibrationCompleted;
    public bool CalibrationCompleted
    {
        get => _calibrationCompleted;
        set => SetProperty(ref _calibrationCompleted, value);
    }

    /// <summary>The max angle test ran to its end in this wizard (the Finish page lists the tests not run).</summary>
    public bool TestDone { get; internal set; }

    private double _liveSteerAngle;
    public double LiveSteerAngle
    {
        get => _liveSteerAngle;
        set => SetProperty(ref _liveSteerAngle, value);
    }

    public ICommand StartTestCommand { get; }
    public ICommand RedoCommand { get; }

    /// <summary>
    /// Run a full-lock pulse in both directions, capturing each side's
    /// natural plateau. Stops before moving anything if the module isn't
    /// armed; on every exit path returns to centre and hands PGN 254 back
    /// with AutoSteer off (#154).
    /// </summary>
    internal async Task RunMaxAngleMeasurementAsync()
    {
        var token = NewTestToken();

        double startAngle = CurrentWasAngle;
        Progress = 0;
        PhaseResult = "";
        // A run starts with nothing found: run again after one that set the angle, a run that sets nothing said "Max
        // steer angle not changed" and the first run's angle was still saved when the step was left (Sourcery on fork
        // #285).
        CalibrationCompleted = false;
        TestDone = false;
        DetectedMaxAngleRight = 0;
        DetectedMaxAngleLeft = 0;
        MaxSteerAngle = (int)Math.Round(ConfigService.Store.Vehicle.MaxSteerAngle);
        bool wrongWay = false;
        // The pushes read so far, kept in the history however the run ends (fork only).
        Push? rightRead = null, leftRead = null;
        bool kept = false;
        _pushNow = null;

        try
        {
            if (!await BeginFreeDriveAsync(token))
            {
                // Back to the start text: a "captured" line left from an earlier run
                // sat above this error (#240).
                Phase = MaxSteeringAnglePhase.WaitingToStart;
                PhaseResult = NotArmedText;
                return;
            }

            Phase = MaxSteeringAnglePhase.MeasuringRight;
            var rightPush = await DriveToPlateauAsync(+CommandedFullLockDeg, token);
            _pushNow = null;
            if (rightPush.WrongWay)
            {
                // The reading that stopped it, in the log as well as the history (Sourcery on fork #287).
                LogLines(FormattableString.Invariant(
                    $"Readings: start {startAngle:F1}°, pushed right the wheels went the wrong way, to {rightPush.Angle:F1}°."));
                wrongWay = true;
                Phase = MaxSteeringAnglePhase.WaitingToStart;
                Progress = 0;
                PhaseResult = WrongWayText;
                kept = true;
                Keep(CalibrationOutcomes.NotSet, "The wheels turned the wrong way on the push to the right.", startAngle, rightPush, null, null);
                return;
            }
            rightRead = rightPush;
            Progress = 0.5;

            // Return through center with a short settle so the next
            // direction starts from a stable anchor.
            AutoSteerService?.SetFreeDriveAngle(0);
            await DelayFunc(CenterReturnSettleMs, token);

            Phase = MaxSteeringAnglePhase.MeasuringLeft;
            var leftPush = await DriveToPlateauAsync(-CommandedFullLockDeg, token);
            _pushNow = null;
            if (leftPush.WrongWay)
            {
                LogLines(FormattableString.Invariant(
                    $"Readings: start {startAngle:F1}°, pushed right to {rightPush.Angle:F1}°, pushed left the wheels went the wrong way, to {leftPush.Angle:F1}°."));
                wrongWay = true;
                Phase = MaxSteeringAnglePhase.WaitingToStart;
                Progress = 0;
                PhaseResult = WrongWayText;
                kept = true;
                Keep(CalibrationOutcomes.NotSet, "The wheels turned the wrong way on the push to the left.", startAngle, rightPush, leftPush, null);
                return;
            }
            leftRead = leftPush;
            Progress = 1.0;

            await EndFreeDriveAsync();

            double right = rightPush.Angle, left = leftPush.Angle;
            // A push cut off by its time with the wheels still on their way read no lock.
            string cutOff = StillTurningNote(rightPush.StillTurning, leftPush.StillTurning);
            // The page's result leaves the start out when the test passes: the log has all three.
            LogLines(FormattableString.Invariant(
                $"Readings: start {startAngle:F1}°, pushed right to {right:F1}°, pushed left to {left:F1}°.{cutOff}"));

            if (LockMovementError(startAngle, right, left) is { } error)
            {
                // Nothing measured — don't complete and don't save (#170). Wheels that turned
                // the wrong way both times are the sensor or the motor wiring, not the push.
                bool opposite = right - startAngle <= -MinLockMovementDeg && startAngle - left <= -MinLockMovementDeg;
                Phase = MaxSteeringAnglePhase.WaitingToStart;
                Progress = 0;
                PhaseResult = WarningMark + error + cutOff + " Max steer angle not changed." + (opposite ? "" : WhatToCheckHeader + WeakSteeringChecks);
                kept = true;
                Keep(CalibrationOutcomes.NotSet, error + cutOff, startAngle, rightPush, leftPush, null);
                return;
            }

            if (cutOff.Length > 0 || Math.Min(Math.Abs(right), Math.Abs(left)) < ShortLockDeg)
            {
                // Short of any lock, or cut off on the way to one: say so and what to check, and
                // keep the setting. A steering that needs more than the test's time from one lock
                // to the other read the far side short (36° right, 25° left at 10°/s), and 90 % of
                // that was saved.
                Phase = MaxSteeringAnglePhase.WaitingToStart;
                Progress = 0;
                PhaseResult =
                    string.Create(CultureInfo.InvariantCulture, $"Right max: {Math.Abs(right):F1}\nLeft max: {Math.Abs(left):F1}\n") +
                    WarningMark + (cutOff.Length > 0
                        ? "The wheels did not reach the lock in the test's time." + cutOff + " Max steer angle not changed.\n" +
                          "The angle can be typed in AutoSteer, Steering Sensor, Max Steer Angle."
                        : "The wheels stopped short of the lock: most steering turns 30° or more each way. " +
                          "Max steer angle not changed.\n" +
                          "If yours really stops there, type it in AutoSteer, Steering Sensor, Max Steer Angle.") +
                    WhatToCheckHeader + WeakSteeringChecks;
                kept = true;
                Keep(CalibrationOutcomes.NotSet, cutOff.Length > 0
                        ? "The wheels did not reach the lock in the test's time." + cutOff
                        : "The wheels stopped short of the lock (under 20° one way).",
                    startAngle, rightPush, leftPush, null);
                return;
            }
            DetectedMaxAngleRight = Math.Abs(right);
            DetectedMaxAngleLeft = Math.Abs(left);

            // Conservative: 90 % of the smaller side. Treating asymmetric
            // mechanical limits as if they were symmetric would push past
            // the tighter stop on every guidance correction.
            MaxSteerAngle = (int)(Math.Min(DetectedMaxAngleRight, DetectedMaxAngleLeft) * 0.9);

            CalibrationCompleted = true;
            TestDone = true;
            Phase = MaxSteeringAnglePhase.Complete;
            // With a point whatever the computer's language: it is in the log too, and a bug report's numbers are read
            // with a point (Sourcery on fork #287).
            PhaseResult = FormattableString.Invariant(
                $"Right max: {DetectedMaxAngleRight:F1}\nLeft max: {DetectedMaxAngleLeft:F1}\nMax steer angle (raw WAS): {MaxSteerAngle}");
            kept = true;
            Keep(CalibrationOutcomes.Set, string.Create(CultureInfo.InvariantCulture,
                    $"Right lock {DetectedMaxAngleRight:F1}°, left lock {DetectedMaxAngleLeft:F1}°: Max Steer Angle {MaxSteerAngle} (90 % of the smaller) when the step is left."),
                startAngle, rightPush, leftPush, MaxSteerAngle);
        }
        catch (OperationCanceledException)
        {
            // finally restores free-drive state. What the pushes read before the stop is kept, a push stopped part
            // way with where the wheels had got to (fork only).
            if (!kept)
            {
                Push? right = rightRead ?? _pushNow;
                Push? left = rightRead is null ? null : leftRead ?? _pushNow;
                string summary = rightRead is null ? "Stopped during the push to the right."
                    : leftRead is not null ? "Stopped after both pushes."
                    : _pushNow is not null ? "Stopped during the push to the left."
                    : "Stopped after the push to the right.";
                if (right is not null)
                    Keep(CalibrationOutcomes.Stopped, summary, startAngle, right, left, null);
            }
            _pushNow = null;
        }
        finally
        {
            await EndFreeDriveAsync(centre: !wrongWay);
        }
    }

    /// <summary>
    /// What the test measured, in the vehicle's calibration history whatever became of it: both locks as read (only 90 %
    /// of the smaller one becomes the setting), where the wheels started, and whether a push ran out of time still
    /// turning, went the wrong way or was stopped part way (fork only). A push not made has no values.
    /// </summary>
    private void Keep(string outcome, string summary, double start, Push? right, Push? left, int? maxSteerAngle)
    {
        var record = new CalibrationRecord(CalibrationKinds.MaxSteeringAngle, outcome, summary)
            .Value("startDeg", start)
            .Value("maxSteerAngleBefore", ConfigService.Store.Vehicle.MaxSteerAngle);
        if (right is { } r)
            Side(record, "right", r);
        if (left is { } l)
            Side(record, "left", l);
        if (maxSteerAngle is { } set)
            record.Value("maxSteerAngle", set);
        ConfigService.Store.Calibrations.Add(record);

        static void Side(CalibrationRecord record, string side, Push push)
        {
            record.Value(side + "Deg", push.Angle).Value(side + "StillTurning", push.StillTurning);
            if (push.WrongWay)
                record.Value(side + "WrongWay", true);
            if (push.PartWay)
                record.Value(side + "PartWay", true);
        }
    }

    /// <summary>
    /// Command full lock in the requested direction and poll the WAS
    /// at <see cref="PollIntervalMs"/> until the angle change between
    /// successive samples stays below <see cref="PlateauThresholdDeg"/>
    /// for <see cref="PlateauStableSamples"/> consecutive samples. If
    /// no plateau materialises within <see cref="PlateauTimeoutMs"/>
    /// the last sample is returned, marked as still turning when the wheels were still moving
    /// at it and moved on <see cref="StillTurningDeg"/> or more in the last second. Returns
    /// at once, marked <see cref="Push.WrongWay"/> with the reading, when the wheels move
    /// <see cref="WrongWayLimitDeg"/> the other way. Each reading is kept in <see cref="_pushNow"/> meanwhile.
    /// </summary>
    private async Task<Push> DriveToPlateauAsync(double commandedAngleDeg, CancellationToken token)
    {
        double start = CurrentWasAngle;
        AutoSteerService?.SetFreeDriveAngle(commandedAngleDeg);

        double previous = start, beforePrevious = start;
        int stableCount = 0;
        int elapsed = 0;
        var lastSecond = new Queue<double>();
        var readings = new List<double>(PlateauTimeoutMs / PollIntervalMs);

        while (elapsed < PlateauTimeoutMs)
        {
            token.ThrowIfCancellationRequested();
            await DelayFunc(PollIntervalMs, token);
            elapsed += PollIntervalMs;

            double sample = CurrentWasAngle;
            LiveSteerAngle = Math.Round(sample, 1);
            _pushNow = new Push(sample, StillTurning: false, PartWay: true);

            if (Math.Sign(commandedAngleDeg) * (sample - start) < -WrongWayLimitDeg)
                return new Push(sample, StillTurning: false, WrongWay: true);

            readings.Add(sample);
            if (Math.Abs(sample - previous) < PlateauThresholdDeg)
            {
                // ...and across those readings no faster than StillTurningDeg a second (PlateauMostMoveDeg).
                double plateauFrom = readings.Count > PlateauStableSamples ? readings[^(PlateauStableSamples + 1)] : start;
                if (++stableCount >= PlateauStableSamples && Math.Abs(sample - plateauFrom) < PlateauMostMoveDeg)
                    return new Push(sample, StillTurning: false);
            }
            else
            {
                stableCount = 0;
            }
            beforePrevious = previous;
            previous = sample;

            lastSecond.Enqueue(sample);
            if (lastSecond.Count > 1000 / PollIntervalMs + 1)
                lastSecond.Dequeue();
        }

        // Wheels that stopped just before the time ran out (their last readings still, too few to make a plateau) read
        // their lock: the approach is still in the last second, so that alone is no sign of wheels on their way. Still
        // turning is the last reading moved as fast as StillTurningDeg a second too: under the plateau threshold, the
        // readings of wheels crawling to the lock at 1 to 2°/s read as stopped (Sourcery on fork #285).
        bool stillTurning = lastSecond.Count > 0
            && Math.Abs(previous - beforePrevious) >= StillTurningDeg * PollIntervalMs / 1000.0
            && Math.Sign(commandedAngleDeg) * (previous - lastSecond.Peek()) >= StillTurningDeg;
        return new Push(previous, stillTurning);
    }

    /// <summary>
    /// The sentence (with its leading space) saying which push ran out of time with the wheels
    /// still turning, or "" when both ended with the wheels stopped.
    /// </summary>
    internal static string StillTurningNote(bool right, bool left)
    {
        if (!right && !left)
            return "";
        int seconds = PlateauTimeoutMs / 1000;
        return right && left
            ? string.Create(CultureInfo.InvariantCulture, $" They were still turning when the {seconds} s for each side ran out.")
            : string.Create(CultureInfo.InvariantCulture, $" They were still turning {(right ? "right" : "left")} when the {seconds} s for that side ran out.");
    }

    /// <summary>
    /// Why the readings don't show the wheels reaching a lock each way, or null when they do.
    /// The left reading is taken after the right one, so each is judged against the start.
    /// </summary>
    internal static string? LockMovementError(double start, double right, double left)
    {
        double movedRight = right - start, movedLeft = start - left;
        if (movedRight >= MinLockMovementDeg && movedLeft >= MinLockMovementDeg)
            return null;
        if (movedRight <= -MinLockMovementDeg && movedLeft <= -MinLockMovementDeg)
            return FormattableString.Invariant($"The wheels moved the opposite way (right {right:F1}°, left {left:F1}°) — check the WAS and motor direction.");
        // One side only when the other reached a real angle. Wheels with too little push turn a
        // few degrees either way of where the tyres rest, and the start is anywhere in that
        // band, so one reading lands beside it: a tester's block read start 1.9°, right 7.7°,
        // left 0.7° (18 Nov 2026) and "turned right but hardly left" sent the tester looking for a
        // fault on one side, with the wheels 7° from one stop to the other.
        if (Math.Max(movedRight, movedLeft) >= ShortLockDeg)
        {
            string went = movedRight >= movedLeft ? "right" : "left", stuck = went == "right" ? "left" : "right";
            return FormattableString.Invariant($"The wheels turned {went} but hardly {stuck} (start {start:F1}°, right {right:F1}°, left {left:F1}°).");
        }
        double span = Math.Max(start, Math.Max(right, left)) - Math.Min(start, Math.Min(right, left));
        if (span >= MinLockMovementDeg)
            return FormattableString.Invariant($"The wheels moved only {span:F1}° in all: steered right they stopped at {right:F1}°, steered left at {left:F1}° (start {start:F1}°).");
        // Arming was checked before the test started, so the switch isn't the cause here.
        // The numbers with a point whatever the culture: the text goes to the vehicle's calibration history on the disk
        // too (Sourcery on fork #285).
        return FormattableString.Invariant($"The wheels didn't move (start {start:F1}°, right {right:F1}°, left {left:F1}°). ") +
               "The module was steering: check the valve or motor, its power, and the WAS.";
    }

    private Task Redo()
    {
        Phase = MaxSteeringAnglePhase.WaitingToStart;
        Progress = 0;
        DetectedMaxAngleRight = 0;
        DetectedMaxAngleLeft = 0;
        MaxSteerAngle = 0;
        PhaseResult = "";
        CalibrationCompleted = false;
        return Task.CompletedTask;
    }

    protected override double CurrentWasAngle => ReadWasAngle?.Invoke() ?? base.CurrentWasAngle;

    protected override void OnEntering()
    {
        Phase = MaxSteeringAnglePhase.WaitingToStart;
        Progress = 0;
        PhaseResult = "";
        CalibrationCompleted = false;

        MaxSteerAngle = (int)Math.Round(ConfigService.Store.Vehicle.MaxSteerAngle);

        if (AutoSteerService != null)
            AutoSteerService.StateUpdated += OnStateUpdated;

        SubscribeToSwitchGate();
    }

    protected override void OnLeaving()
    {
        StopFreeDriveTest();

        if (AutoSteerService != null)
            AutoSteerService.StateUpdated -= OnStateUpdated;

        UnsubscribeFromSwitchGate();

        if (CalibrationCompleted)
            ConfigService.Store.Vehicle.MaxSteerAngle = MaxSteerAngle; // what guidance clamps with (#106)
    }

    private void OnStateUpdated(object? sender, VehicleStateSnapshot snapshot)
    {
        if (AutoSteerService != null)
            LiveSteerAngle = Math.Round(AutoSteerService.LastSteerData.ActualSteerAngle, 1);
    }

    public override Task<bool> ValidateAsync()
    {
        ClearValidation();
        return Task.FromResult(true);
    }
}
