// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;

using CommunityToolkit.Mvvm.Input;

namespace AgOpenWeb.ViewModels.Wizards.SteerWizard;

/// <summary>Where the wheel tuning step is; the web client picks its buttons from it.</summary>
public enum TuneStage
{
    /// <summary>Nothing running: Start.</summary>
    Idle = 0,
    /// <summary>The stop check or the measurements are running: Stop.</summary>
    Running = 1,
    /// <summary>The stop check passed: Continue (the wheels move by themselves from here).</summary>
    StopChecked = 2,
    /// <summary>Values found, not in use yet: Use these values / Keep the old values.</summary>
    Result = 3,
    /// <summary>The values found are in use: Run again.</summary>
    Accepted = 4,
}

/// <summary>How the operator can stop the steering at the wheel, for the stop check.</summary>
internal enum TuneStopKind { Screen, Switch, Sensor, SwitchOrSensor }

/// <summary>
/// Finds the three settings of the steer module's own loop (the wheels following the angle
/// asked for) by moving the wheels through Free Drive and measuring how they answer:
/// <list type="number">
/// <item><b>Stop check.</b> Before anything moves by itself, the operator stops the module
/// once at the wheel (kickout sensor, steer switch or button) and the step sees it stop. With
/// no stop at the wheel set up, the check is the Stop button on the page, and the page says
/// that this is the only stop.</item>
/// <item><b>Minimum To Move.</b> With the module's gain fixed and its minimum at 1, the set
/// point is moved slowly away from the wheels, so the module's PWM rises slowly; the PWM at
/// which the wheels first move is read from the module. Right and left: a quick rise, a
/// slow one, then the PWM just under what was read is held and must leave the wheels still
/// (a steering that answers late reads high on any rise). The lower side, less a small
/// margin, is the setting; the other side's extra goes to the module as its own (fork: PGN 251
/// byte 11, <see cref="AutoSteerConfig.SideMinExtra"/>).</item>
/// <item><b>Max Limit.</b> The wheels are driven a few degrees at a fixed PWM (the Max Limit
/// under test, with a gain that saturates it and the set point kept just ahead of the
/// wheels), then let go; the speed is the slope of the angle. The PWM rises level by level
/// until the wheels turn as fast as wanted, or more PWM turns them no faster. Each way is
/// measured on its own: a side that turns faster for each PWM above its first movement (a
/// single-rod cylinder) gets the left / right balance (fork: PGN 251 byte 10,
/// <see cref="AutoSteerConfig.SideBalance"/>), and the Max Limit is then judged by the slower side.</item>
/// <item><b>Left / right check</b> (fork, only when a side gets a value of its own). With the
/// values found, a run each way (the balance) or the module's PWM half a degree off (the extra
/// Minimum To Move) shows that the module takes them; a firmware that does not know them leaves
/// them at 0, and the result says to update it.</item>
/// <item><b>Proportional Gain.</b> Small steps of the set point at rising gain; the step
/// stops the module at once when the wheels swing. Of the gains that leave the wheels about
/// where they were asked (not past the target, not short of it), the setting is the lowest
/// that settles about as fast as the best one. A pair of larger steps checks it.</item>
/// </list>
/// The firmware's rule (Autosteer.ino / AutosteerPID.ino, the same for a valve, a Keya and a
/// motor on the steering wheel): <c>pwm = Kp × error ± minPWM</c>, limited to highPWM, and to
/// less within a few degrees of the set point.
/// <para>Safety: the operator's own three values are put back on every way out, and the
/// values found go into the settings only on <see cref="AcceptCommand"/>. Every sample
/// checks that the module is still steering, that the wheels are within
/// <see cref="WindowDeg"/> of where they started and turn the right way; any of those, Stop,
/// leaving the step, closing the wizard or losing the browser stops the module.</para>
/// </summary>
public class TuneSteeringStepViewModel : SwitchGatedWizardStep
{
    // ------------------------------------------------------------ limits that hold in every part

    /// <summary>The wheels must be about straight to start: the test swings them either way.</summary>
    internal const double MaxStartAngleDeg = 8.0;
    /// <summary>No faster than this to start (walking pace is the advice).</summary>
    internal const double MaxStartSpeedKmh = 6.0;
    /// <summary>Faster than this during the test stops it.</summary>
    internal const double MaxTestSpeedKmh = 10.0;
    /// <summary>The wheels never go further than this from where they started; past it the test stops.</summary>
    internal const double WindowDeg = 22.0;
    /// <summary>Wheels this far the wrong way stop the test: the motor direction is wrong.</summary>
    internal const double WrongWayDeg = 3.0;
    internal const int SampleMs = 20;
    /// <summary>After a settings change: the 150 ms debounce before PGN 252 goes out, and the module taking it.</summary>
    internal const int SettingsSettleMs = 400;
    internal const int StopCheckTimeoutMs = 30000;
    /// <summary>Stop check: wheels the module only holds may not move further than this by themselves.</summary>
    internal const double HoldDriftDeg = 3.0;
    /// <summary>Stop check with a kickout sensor: the operator turns the wheel by hand, up to this far.</summary>
    internal const double HoldByHandDeg = 12.0;

    // ------------------------------------------------------------ Minimum To Move

    /// <summary>The module's gain while looking for the first movement: PWM = 20 × error + 1.</summary>
    internal const int ProbeKp = 20;
    /// <summary>The search stops here (the setting itself can't be more than 200), or at the operator's
    /// Max Limit if that is lower: see <see cref="ProbeLimit"/>.</summary>
    internal const int ProbeLimitPwm = 200;
    internal const double CoarsePwmPerSec = 80;
    /// <summary>The setting is this share (2 PWM at least) under the PWM that moves the easier side, so
    /// that the Minimum To Move alone never moves the wheels.</summary>
    internal const double MinMarginShare = 0.04;
    /// <summary>How long a PWM is held to see that it leaves the wheels still.</summary>
    internal const int HoldMs = 1200;
    /// <summary>Times the PWM held is lowered while the wheels still move at it.</summary>
    internal const int HoldTries = 8;
    /// <summary>The quick rise on each side: this share of the first find per second (never under
    /// <see cref="QuickPwmPerSecMin"/>); the slow rises after it are a third of that.</summary>
    internal const double QuickRateShare = 0.4;
    /// <summary>The quick look at one side stops at this share of the PWM that moved the wheels before, plus 8.</summary>
    internal const double QuickLimitShare = 1.3;
    /// <summary>The slow look rises at this share of the quick one; holding a PWM then settles what a rise reads high.</summary>
    internal const double SlowRateShare = 0.7;
    /// <summary>Wheels that creep after the set point stay (their PWM - 1) / gain behind it, so the
    /// search goes this much PWM further to see them move <see cref="MoveDetectDeg"/>.</summary>
    internal static readonly int CreepPwm = (int)Math.Ceiling(ProbeKp * MoveDetectDeg) + 2;
    internal const double QuickPwmPerSecMin = 12;
    /// <summary>Below this the wheels count as not having moved yet (sensor noise).</summary>
    internal const double MoveNoiseDeg = 0.15;
    /// <summary>The wheels have moved: this far, two samples running.</summary>
    internal const double MoveDetectDeg = 0.4;

    // ------------------------------------------------------------ Max Limit

    /// <summary>The module's gain gives the whole PWM under test from this error up.</summary>
    internal const double SaturationDeg = 5.0;
    /// <summary>The set point is kept this far ahead of the wheels while they are driven.</summary>
    internal const double CarrotDeg = 7.0;
    /// <summary>
    /// Each run drives the wheels across where they started and lets go so that they stop about
    /// this far on the other side (their speed times the time they take to react is allowed for).
    /// </summary>
    internal const double DriveReachDeg = 4.0;
    /// <summary>A run that starts closer than this to where the wheels started is too short to measure.</summary>
    internal const double DriveShortStartDeg = 2.5;
    /// <summary>The speed of a run is its fastest stretch of this length.</summary>
    internal const double SpeedWindowSeconds = 0.15;
    internal const int DriveMaxMs = 1800;
    internal const double LevelRatio = 1.25;
    /// <summary>A level that turns the wheels less than this much faster than the one before adds nothing.</summary>
    internal const double WorthwhileGain = 1.05;
    /// <summary>
    /// When the wheels stop getting faster, Max Limit is the lowest PWM that gives this share of the
    /// fastest they turned: past the knee more PWM only heats a valve's coil or a motor (a tester's
    /// proportional valve: 15°/s at PWM 103, 17.6°/s at 162, which is 3.9 A on a 2.5 A coil).
    /// </summary>
    internal const double KneeShare = 0.9;

    // ------------------------------------------------------------ left / right (fork)

    /// <summary>A side that turns this much faster (for each PWM above its first movement) gets a balance.</summary>
    internal const double BalanceThreshold = 0.10;
    /// <summary>The first movements differ by at least this (and <see cref="SideMinShare"/> of the lower) for a side's extra.</summary>
    internal const int SideMinPwm = 3;
    internal const double SideMinShare = 0.05;
    /// <summary>
    /// The extra Minimum To Move check: the set point this far off the wheels, to the side with more, at
    /// gain <see cref="SideCheckKp"/>. Gain × error is 1.5, so the module asks that side's Minimum To
    /// Move plus 1: under the PWM that moves it (Minimum To Move is found a few PWM under each side's
    /// first movement), so the wheels stay where they are while it is read.
    /// </summary>
    internal const double SideCheckDeg = 0.75;
    internal const int SideCheckKp = 2;
    internal const int SideCheckMs = 600;
    /// <summary>
    /// An extra Minimum To Move not taken on its side is looked for on the other side (a firmware that reads the
    /// sides the other way round): the set point this far off the wheels there. That side moves at less than the
    /// extra adds, so the wheels go towards the set point; from this far off, the readings still have gain × error
    /// of 1 or more (<see cref="SteerTuneMath.MinToMoveSeen"/>) while they get there.
    /// </summary>
    internal const double SideCheckOtherSideDeg = 2.0;
    /// <summary>The extra Minimum To Move check reads the module from this long after the set point is sent.</summary>
    internal const int SideCheckSettleMs = 150;
    /// <summary>
    /// The fewest readings of the module (PGN 253, each one sent once) a run of the left / right check must
    /// have: with fewer its data stopped coming, and the check says it could not be made.
    /// </summary>
    internal const int SideCheckMinReadings = 3;
    /// <summary>
    /// How far a Danfoss valve's PWM display can be from the drive: the firmware sends 128 + the drive / 4
    /// (AutosteerPID.ino, the drive shifted right by 2), so the drive read back is within 3 of it.
    /// </summary>
    internal const int DanfossReadOffPwm = 3;
    internal const string OldFirmwareText =
        "The module did not take the left / right values (its firmware does not know them), so they stay at 0. " +
        "Update the steer module's firmware (AiO_WEB of 30 Nov 2026 or newer), then run this step again.";
    internal const string OtherFirmwareText =
        "The module drove with the left / right values differently from the firmware they are made for (AiO_WEB " +
        "of 30 Nov 2026), so they stay at 0. Check which firmware the steer module runs, then run this step again.";
    /// <summary>
    /// The left / right values kept without the check (<see cref="SideCheck.NotChecked"/>), and why; with a name,
    /// that one value, the other checked.
    /// </summary>
    internal static string NotCheckedText(string why, string? name = null) => (name == null
            ? $"The left / right values could not be checked ({why}), so they are kept as found. "
            : $"{char.ToUpperInvariant(name[0])}{name[1..]} could not be checked ({why}), so it is kept as found. ") +
        "A steer module with firmware older than AiO_WEB of 30 Nov 2026 leaves them out, which changes nothing.";

    /// <summary>
    /// One left / right value left out (<paramref name="name"/>: not taken, or driven otherwise) and the other kept
    /// (<paramref name="keptName"/>): each value is kept or left out by its own check (Sourcery on fork #652).
    /// </summary>
    internal static string PartlyTakenText(string name, SideCheck verdict, string keptName) =>
        (verdict == SideCheck.NotTaken
            ? $"The module did not take {name}, so it stays at 0; {keptName} is kept. "
            : $"The module drove with {name} differently from the firmware it is made for (AiO_WEB of 30 Nov 2026), so it stays at 0; {keptName} is kept. ") +
        "That firmware takes both: check which firmware the steer module runs.";

    /// <summary>What the left / right check found for the values (fork); kept in the calibration history by number.</summary>
    internal enum SideCheck
    {
        /// <summary>The module drives with them as the firmware they are made for does.</summary>
        Taken = 0,
        /// <summary>The module drives as if they were 0: its firmware does not know them.</summary>
        NotTaken = 1,
        /// <summary>The module drives with them, but not as that firmware does.</summary>
        Other = 2,
        /// <summary>What the module reported can't tell (too few readings, or a difference too small to show).</summary>
        NotChecked = 3,
    }

    // ------------------------------------------------------------ Proportional Gain

    internal static readonly int[] GainLadder = { 10, 14, 20, 27, 38, 54, 75, 105, 147, 200 };
    /// <summary>Tried only when the wheels already swing at the first gain of the ladder.</summary>
    internal static readonly int[] GainLadderDown = { 7, 5, 3 };
    internal const double SmallStepDeg = 4.0;
    internal const double BigStepDeg = 8.0;
    /// <summary>Past the target by more than this on a small step: the gain is too high.</summary>
    internal const double OvershootLimitDeg = 0.5;
    /// <summary>The gain picked goes past the target by no more than this, when one does.</summary>
    internal const double CleanOvershootDeg = 0.3;
    internal const double BigOvershootLimitDeg = 1.0;
    /// <summary>Wheels left further than this from a turn's target get a line in the result.</summary>
    internal const double ShortNoteDeg = 0.5;
    internal const int StepWindowMs = 2500;
    /// <summary>Wheels that have not moved this long after the start of a run are held.</summary>
    internal const double StepStartSeconds = 1.0;
    /// <summary>The same for a turn of the set point, once the steering's reaction time is known:
    /// twice that plus 0.3 s, between these two.</summary>
    internal const double StepStartMinSeconds = 0.5;
    internal const double StepStartMaxSeconds = 1.5;
    /// <summary>A turn this much longer than the wheels can stop short of it has to move them
    /// (or, at a low gain, long enough to ask for <see cref="MustMovePwm"/> more than moves them).</summary>
    internal const double MustMoveDeg = 0.8;
    internal const double MustMovePwm = 6;
    /// <summary>Wheels at rest this much further from the target than they can stop short of it are
    /// held (at a low gain: far enough to be asked for <see cref="HeldShortPwm"/> more than moves them).</summary>
    internal const double HeldShortDeg = 1.2;
    internal const double HeldShortPwm = 12;
    /// <summary>Wheels that were moving and stand still this long while still driven are held.</summary>
    internal const double StallSeconds = 0.4;
    /// <summary>The widest LOW_HIGH_DEGREES of the firmwares (3.0 in the AiO v4 firmware, 1.5 in
    /// others): assumed where the module's PWM is worked out, so the figure is never over the module's.</summary>
    internal const double WidestLowHighDeg = 5.0;

    internal const string WrongWayText =
        "The wheels turned the wrong way, so the test stopped and left them where they are. " +
        "Run the motor test first (Back): it finds the motor direction.";
    internal const string HoldMovedText =
        "The wheels moved while the module was only asked to hold them, so the test stopped. " +
        "Run the motor test first (Back): the motor direction may be wrong.";
    internal const string ModuleStoppedText =
        "The steer module stopped steering (steer switch off, or a kickout), so the test stopped.";
    internal const string StuckText =
        "The wheels stopped answering, so the test stopped. A hand on the wheel, or the wheels against a stop?";
    internal const string NothingChangedText = " Nothing was changed.";
    /// <summary>After this line of the result come the measurements, one a line (the page folds them away).</summary>
    internal const string MeasuredHeader = "\nMeasurements:\n";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private HardwareInstalledStepViewModel? _hardwareStep;
    private volatile bool _armed;
    private volatile bool _stopLatched;
    // While the module arms it only holds the wheels: watched from the control loop.
    private volatile bool _holdWatch;
    private volatile bool _holdTripped;
    private double _holdAt;
    // The PWM that moves each side (from the first part): a turn that asks for more has to move the wheels.
    private int _rightPwm, _leftPwm;
    /// <summary>Since when (ms) the module has been asking for clearly more than moves the wheels
    /// with the wheels still at <see cref="_pushAngle"/>; NaN when it is not.</summary>
    private double _pushSinceMs = double.NaN;
    private double _pushAngle;
    private bool _screenStop;
    private bool _inStopCheck;
    private TuneStopKind _stopKind;
    private double _anchor;
    private double _speedKmh;
    private int _origKp, _origMax, _origMin;
    // Fork: the operator's left / right values (put back on every way out), and the ones the gain search runs with.
    private int _origBalance, _origExtra;
    private int _runBalance, _runExtra;
    /// <summary>A run has the settings under test in the store (see <see cref="PutOperatorValuesBack"/>).</summary>
    private bool _runHoldsSettings;

    /// <summary>
    /// The most PWM any part of the run drives: the operator's own Max Limit, never more. The app
    /// can't know what a valve's coil or a motor takes, and the operator set that limit for it.
    /// </summary>
    private int PwmCap => Math.Clamp(_origMax, 1, 255);

    /// <summary>The lowest Max Limit the module is sent (PGN 252, <c>PgnBuilder</c>): a lower one is sent as this.</summary>
    internal const int ModuleLowestMaxPwm = 50;

    /// <summary>Where the search for the first movement stops: <see cref="ProbeLimitPwm"/>, or the Max Limit.</summary>
    private int ProbeLimit => Math.Min(ProbeLimitPwm, PwmCap);
    private readonly List<double> _reactionMs = new();
    private readonly List<string> _measured = new();

    /// <summary>
    /// What this run measured, for the vehicle's calibration history (fork only): every first movement, each PWM's
    /// wheel speed each way, the left / right check and each gain tried, kept whatever the run ends in (found,
    /// stopped); null between runs. <see cref="KeepRun"/> adds it.
    /// </summary>
    private CalibrationRecord? _record;
    private static readonly string[] WheelSpeedColumns = { "pwm", "rightDegS", "leftDegS" };
    private static readonly string[] GainColumns = { "kp", "stepDeg", "bad", "settleS", "overshootDeg", "shortDeg" };

    /// <summary>A test stopped for a reason the operator has to read.</summary>
    private sealed class TuneAbort(string message) : Exception(message);

    /// <summary>
    /// One look at the module: when (ms), the wheel angle and PWM it reported, and the PGN 253 they came in
    /// (<c>Stamp</c>, the same for every look until the next one comes; <c>DataT</c>, when it came).
    /// </summary>
    private readonly record struct Sample(double T, double Angle, int Pwm, long Stamp, double DataT);
    /// <summary>
    /// One gain tried. <c>ShortDeg</c>: how far short of the target the wheels came to rest (the
    /// PWM asked for so near the target no longer moves that side).
    /// </summary>
    private readonly record struct LevelResult(int Kp, bool Bad, double SettleSeconds, double OvershootDeg, double ShortDeg)
    {
        /// <summary>How far from where they were asked the wheels went or stayed: the worse of the two.</summary>
        public double OffDeg => Math.Max(OvershootDeg, ShortDeg);
    }

    /// <summary>Injectable feedback reader for tests. Production reads <see cref="IAutoSteerService.LastSteerData"/>.</summary>
    internal Func<SteerModuleData>? ReadModuleData { get; set; }

    /// <summary>
    /// Injectable for tests: a stamp that changes with each PGN 253 the module sends, and how long ago (ms) the
    /// last one came; null, not known. Production reads <see cref="IAutoSteerService.LastSteerDataUtc"/>.
    /// </summary>
    internal Func<(long Stamp, double AgeMs)?>? ReadModuleArrival { get; set; }

    /// <summary>Injectable clock (milliseconds) for tests; they advance it from <c>DelayFunc</c>.</summary>
    internal Func<double> NowMs { get; set; } = () => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    protected override SteerModuleData CurrentModuleData =>
        ReadModuleData != null ? ReadModuleData() : base.CurrentModuleData;

    public override string Title => "Tune the Wheel Response";

    public override string Description =>
        "Finds Minimum To Move, Max Limit and Proportional Gain by moving the wheels and measuring how they answer. " +
        "Engine at working speed, oil warm, wheels about straight, nobody near the front wheels; best while rolling " +
        "slowly on open ground. The wheels move by themselves for one to two minutes: small moves first, then swings " +
        $"of up to {WindowDeg - 2:F0}° from where they started (wheels that go on past {WindowDeg:F0}° stop the test). Nothing is kept until you press Use these values. You can also leave this step out with Next.";

    // Left out with GPS only, and with Fork Extras › Steering tests off (the official wizard has no such step).
    public override bool ShouldSkip => _hardwareStep?.HardwareLevel == 0 || !ConfigService.Store.ForkExtras.IsOn(ForkExtra.SteerTests);

    public void SetHardwareStep(HardwareInstalledStepViewModel step) => _hardwareStep = step;

    private AutoSteerConfig Config => ConfigService.Store.AutoSteer;

    // ------------------------------------------------------------ state the page shows

    private TuneStage _stage = TuneStage.Idle;
    public TuneStage Stage
    {
        get => _stage;
        private set
        {
            if (SetProperty(ref _stage, value))
            {
                OnPropertyChanged(nameof(TestStage));
                OnPropertyChanged(nameof(IsMeasuring));
            }
        }
    }

    /// <summary><see cref="Stage"/> as a number, for the Wizard frame.</summary>
    public int TestStage => (int)Stage;

    /// <summary>A part is running (the Wizard frame's test flag).</summary>
    public bool IsMeasuring => Stage == TuneStage.Running;

    private string _phaseDescription = "";
    /// <summary>What is being done now.</summary>
    public string PhaseDescription
    {
        get => _phaseDescription;
        private set => SetProperty(ref _phaseDescription, value);
    }

    private string _phaseResult = "";
    /// <summary>What the last part found, or why it stopped. Each new text also goes to the log.</summary>
    public string PhaseResult
    {
        get => _phaseResult;
        private set
        {
            if (SetProperty(ref _phaseResult, value))
                LogLines(value);
        }
    }

    private double _liveSteerAngle;
    public double LiveSteerAngle
    {
        get => _liveSteerAngle;
        set => SetProperty(ref _liveSteerAngle, value);
    }

    private double _targetWheelSpeed = 25;
    /// <summary>How fast the wheels should turn at the Max Limit, degrees per second (Gentle 15, Normal 25, Fast 35).</summary>
    public double TargetWheelSpeed
    {
        get => _targetWheelSpeed;
        set
        {
            if (IsMeasuring) return; // not in the middle of a run
            if (SetProperty(ref _targetWheelSpeed, Math.Clamp(value, 10, 60)))
                OnPropertyChanged(nameof(TestChoice));
        }
    }

    /// <summary><see cref="TargetWheelSpeed"/>, for the Wizard frame (the page marks the choice).</summary>
    public double TestChoice => TargetWheelSpeed;

    // ------------------------------------------------------------ what the last run found

    /// <summary>PWM at which the wheels first move to the right / to the left.</summary>
    public int MinRightPwm { get; private set; }
    public int MinLeftPwm { get; private set; }
    public int FoundMinPwm { get; private set; }
    public int FoundMaxPwm { get; private set; }
    public int FoundKp { get; private set; }
    /// <summary>Fork: the left / right balance found (+ the right side slowed, - the left; 0 both alike).</summary>
    public int FoundSideBalance { get; private set; }
    /// <summary>Fork: the extra Minimum To Move found (+ the right side's, - the left's).</summary>
    public int FoundSideMinExtra { get; private set; }
    /// <summary>Wheel speed at <see cref="FoundMaxPwm"/>, degrees per second; saved as <see cref="AutoSteerConfig.WheelSpeedDegS"/> by Use these values (fork).</summary>
    public double FoundWheelSpeed { get; private set; }
    /// <summary>A run went through to its values (they may not be in use: see <see cref="Stage"/>).</summary>
    public bool TuneCompleted { get; private set; }
    /// <summary>Settings changes sent to the module by the last run (each one is saved by the module).</summary>
    public int SettingsWrites { get; private set; }

    // ------------------------------------------------------------ commands

    public ICommand StartTestCommand { get; }
    public ICommand ContinueCommand { get; }
    public ICommand StopTestCommand { get; }
    public ICommand AcceptCommand { get; }
    public ICommand DiscardCommand { get; }

    public TuneSteeringStepViewModel(IConfigurationService configService,
        IUiDispatcher dispatcher, IAutoSteerService? autoSteerService = null)
        : base(configService, autoSteerService, dispatcher)
    {
        StartTestCommand = new AsyncRelayCommand(RunStopCheckAsync, () => CanStartTest);
        ContinueCommand = new AsyncRelayCommand(RunTuningAsync);
        StopTestCommand = new RelayCommand(StopTest);
        AcceptCommand = new RelayCommand(Accept);
        DiscardCommand = new RelayCommand(Discard);
    }

    // ============================================================ part 0: the stop check

    internal static TuneStopKind StopKindFor(AutoSteerConfig a)
    {
        // The module has one trip point for its sensors, PGN 251 byte 6 (PgnBuilder.SensorTripByte): the
        // pressure sensor's when it is on, else the current sensor's, else the turn sensor's counts. A
        // pressure or current trip point of 0 is no trip point: with the pressure sensor on at 0 a current
        // sensor set to trip is no stop either, as the module reads it against the pressure's (taken one by
        // one, the step waited for it and gave up: Sourcery on the review copy of official #765). It is
        // judged by the setting, not by the byte it is sent as (0 is sent as 255, 1 to 99 % as 3 to 252):
        // the module trips at a reading of 255 or more, which a sensor at full scale reaches (AiO_WEB
        // Autosteer.ino), so a byte of 255 is no sign of "no stop" (Sourcery on fork #642). A turn sensor
        // counts up to that trip point, 255 at most: a stop.
        int tripPercent = a.PressureSensorEnabled ? a.PressureTripPoint
                        : a.CurrentSensorEnabled ? a.CurrentTripPoint
                        : 0;
        bool kickSensor = tripPercent > 0;
        bool sensor = kickSensor || a.TurnSensorEnabled;
        bool sw = a.ExternalEnable != 0;
        return sensor && sw ? TuneStopKind.SwitchOrSensor
             : sensor ? TuneStopKind.Sensor
             : sw ? TuneStopKind.Switch
             : TuneStopKind.Screen;
    }

    private static string StopCheckText(TuneStopKind kind) => kind switch
    {
        TuneStopKind.Sensor =>
            "Stop check: take the steering wheel and turn it by hand until the module lets go.",
        TuneStopKind.Switch =>
            "Stop check: switch the steer switch off now (or press the steer button).",
        TuneStopKind.SwitchOrSensor =>
            "Stop check: turn the steering wheel by hand until the module lets go, or switch the steer switch off.",
        _ =>
            "No stop at the wheel is set up (no steer switch, button or kickout sensor): the only stop is the " +
            "Stop button on this page. Stop check: press Stop now.",
    };

    private static string AfterStopText(TuneStopKind kind) => kind switch
    {
        TuneStopKind.Sensor => "The stop works. Let go of the steering wheel, then press Continue.",
        TuneStopKind.Switch => "The stop works. Switch the steer switch back on, then press Continue.",
        TuneStopKind.SwitchOrSensor =>
            "The stop works. Let go of the steering wheel and leave the steer switch on, then press Continue.",
        _ => "The Stop button works: it is the only stop, keep a finger near it. Press Continue.",
    };

    /// <summary>
    /// Start: check the wheels are straight and the tractor slow, arm Free Drive holding the
    /// wheels where they are, and wait for the operator to stop the module at the wheel.
    /// Nothing is driven on purpose here and no setting changes.
    /// </summary>
    internal async Task RunStopCheckAsync()
    {
        if (Stage == TuneStage.Running)
            return;
        PhaseResult = "";
        double angle = CurrentWasAngle;
        if (Math.Abs(angle) > MaxStartAngleDeg)
        {
            Stage = TuneStage.Idle;
            PhaseResult = string.Create(Inv,
                $"Straighten the wheels first: they read {angle:F0}° and the test swings them either way.");
            return;
        }
        if (_speedKmh > MaxStartSpeedKmh)
        {
            Stage = TuneStage.Idle;
            PhaseResult = "Too fast: slow down to walking pace, then press Start.";
            return;
        }
        // A Max Limit under 50 is sent as 50 (PgnBuilder: the module's lowest), so the run would drive harder than the
        // limit it stays under (Sourcery on fork #275): asked to set it first, as the wizard's row takes any number.
        if (Config.MaxPwm < ModuleLowestMaxPwm)
        {
            Stage = TuneStage.Idle;
            PhaseResult = string.Create(Inv,
                $"Max Limit is {Config.MaxPwm}, and the module is sent at least {ModuleLowestMaxPwm} whatever it is set to. " +
                $"Set Max Limit to {ModuleLowestMaxPwm} or more (AutoSteer, Gain), then press Start.");
            return;
        }
        // A turn sensor that trips at 0 counts lets go at once (the module trips at count >= the
        // setting), so the module never holds the wheels: say so, not "the steer switch is off".
        // Only when the counts are what the module is sent: with a pressure or current sensor on
        // as well, its trip point goes in that byte (PgnBuilder.SensorTripByte).
        if (Config.TurnSensorEnabled && !Config.PressureSensorEnabled && !Config.CurrentSensorEnabled
            && Config.TurnSensorCounts <= 0)
        {
            Stage = TuneStage.Idle;
            PhaseResult = "The turn sensor is set to trip at 0 counts, so the module lets go of the wheels at once. " +
                          "Set its counts (Speed and Sensors, two steps on), then press Start.";
            return;
        }

        _stopKind = StopKindFor(Config);
        _screenStop = false;
        var token = NewTestToken();
        Stage = TuneStage.Running;
        _inStopCheck = true;
        LogLines(string.Create(Inv,
            $"Start: wheels at {angle:F1}°, {_speedKmh:F1} km/h. In use: {MinText(Config.MinPwm, Config.SideMinExtra)}, Max Limit {Config.MaxPwm}, " +
            $"Proportional Gain {Config.ProportionalGain}{BalanceText(Config.SideBalance)}. Wheel speed wanted {TargetWheelSpeed:F0}°/s. {StopCheckText(_stopKind)}"));
        try
        {
            PhaseDescription = "Stop check: getting the module to hold the wheels…";
            await ArmAsync(token);
            PhaseDescription = StopCheckText(_stopKind);
            // The module only holds the wheels here. With a kickout sensor the operator turns
            // them by hand (that is the check); otherwise wheels that move are moving by
            // themselves: the motor direction is wrong and holding drives them away.
            double held = CurrentWasAngle;
            double mayMove = _stopKind is TuneStopKind.Sensor or TuneStopKind.SwitchOrSensor ? HoldByHandDeg : HoldDriftDeg;
            double t0 = NowMs();
            while (true)
            {
                await WaitAsync(SampleMs, token);
                var d = CurrentModuleData;
                LiveSteerAngle = Math.Round(d.ActualSteerAngle, 1);
                bool stopped = _stopKind == TuneStopKind.Screen
                    ? _screenStop
                    : _stopLatched || d.SteerSwitchActive;
                if (stopped)
                    break;
                if (Math.Abs(d.ActualSteerAngle - held) > mayMove)
                    throw new TuneAbort(HoldMovedText);
                if (NowMs() - t0 > StopCheckTimeoutMs)
                    throw new TuneAbort(_stopKind == TuneStopKind.Screen
                        ? "Stop was not pressed within 30 seconds, so the wheels were not moved. Press Start to begin again."
                        : "The module was not seen to stop within 30 seconds, so the wheels were not " +
                          "moved. Check the steer switch or the kickout sensor (Speed and Sensors, two steps on), then press Start.");
            }
            Disarm();
            PhaseDescription = "";
            PhaseResult = AfterStopText(_stopKind);
            Stage = TuneStage.StopChecked;
        }
        catch (OperationCanceledException)
        {
            PhaseDescription = "";
            PhaseResult = "Stopped.";
            Stage = TuneStage.Idle;
        }
        catch (TuneAbort ex)
        {
            PhaseDescription = "";
            PhaseResult = ex.Message;
            Stage = TuneStage.Idle;
        }
        catch (Exception ex)
        {
            PhaseDescription = "";
            PhaseResult = "The test failed and stopped: " + ex.Message;
            Stage = TuneStage.Idle;
        }
        finally
        {
            _inStopCheck = false;
            Disarm();
        }
    }

    /// <summary>The Stop button: in the stop check with no stop at the wheel it is the check; otherwise it stops the run.</summary>
    private void StopTest()
    {
        if (_inStopCheck && _stopKind == TuneStopKind.Screen && _armed)
        {
            _screenStop = true;
            return;
        }
        if (Stage == TuneStage.StopChecked)
        {
            PhaseResult = "Stopped.";
            Stage = TuneStage.Idle;
            return;
        }
        StopFreeDriveTest();
    }

    // ============================================================ the run

    /// <summary>
    /// Continue: the three measurements and the check, then the values found are shown.
    /// The operator's own values are back in the settings when this returns, whatever happened.
    /// </summary>
    internal async Task RunTuningAsync()
    {
        if (Stage != TuneStage.StopChecked)
            return;
        var a = Config;
        _origKp = a.ProportionalGain;
        _origMax = a.MaxPwm;
        _origMin = a.MinPwm;
        _origBalance = a.SideBalance;
        _origExtra = a.SideMinExtra;
        _runBalance = _runExtra = 0;
        _runHoldsSettings = true;
        SettingsWrites = 0;
        TuneCompleted = false;
        _reactionMs.Clear();
        _measured.Clear();
        var record = new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Found, "")
            .Value("minPwmBefore", _origMin).Value("maxPwmBefore", _origMax).Value("kpBefore", _origKp)
            .Value("sideBalanceBefore", _origBalance).Value("sideMinExtraBefore", _origExtra)
            .Value("wheelSpeedBeforeDegS", a.WheelSpeedDegS)
            .Value("targetWheelSpeedDegS", TargetWheelSpeed).Value("speedKmh", _speedKmh)
            .Value("pwmCap", PwmCap).Value("danfoss", a.DanfossEnabled);
        _record = record;
        PhaseResult = "";
        var token = NewTestToken();
        Stage = TuneStage.Running;
        var next = TuneStage.Idle;
        try
        {
            _anchor = CurrentWasAngle;
            record.Value("startAngleDeg", _anchor);
            LogLines(string.Create(Inv, $"Measuring: wheels at {_anchor:F1}°, {_speedKmh:F1} km/h, the test stays at or under PWM {PwmCap}."));
            var (right, left, notes) = await MeasureMinToMoveAsync(token);
            int lower = Math.Min(right, left);
            _rightPwm = right;
            _leftPwm = left;
            int min = Math.Clamp(lower - Math.Max(2, (int)Math.Round(lower * MinMarginShare)), 1, 200);
            // Fork: each side its own (PGN 251 bytes 10 and 11). The side's extra Minimum To Move needs only the two
            // first movements: kept now with them, so a run stopped while the Max Limit is measured still says it
            // (Sourcery on fork #652). The balance is kept once the levels give it.
            int extra = SideExtraFor(right, left);
            int foundExtra = extra;
            record.Value("rightFirstMovementPwm", right).Value("leftFirstMovementPwm", left)
                .Value("sidesFound", foundExtra != 0).Value("sideMinExtraMeasured", foundExtra);

            var (measuredMax, speed, maxNote) = await MeasureMaxLimitAsync(lower, token);
            var maxNotes = new List<string>();
            int max;
            (max, speed) = HoldMaxLimit(measuredMax, speed, maxNote, min, lower, maxNotes);

            // Each side its own, used when the module shows it takes them.
            var (balance, ratio) = SteerTuneMath.Balance(_maxSides, right, left, BalanceThreshold);
            int foundBalance = balance;
            // Kept as soon as it is found, so a run stopped in the checks or the gain search after it still says
            // what was found (Sourcery on fork #652).
            record.Value("sidesFound", foundBalance != 0 || foundExtra != 0).Value("sideBalanceMeasured", foundBalance);
            (SideCheck Verdict, string Why)? balanceCheck = null, extraCheck = null;
            if (balance != 0 || extra != 0)
            {
                (balanceCheck, extraCheck) = await CheckSidesAsync(min, max, balance, extra, token);
                // Each value by its own check (Sourcery on fork #652): one the module does not take, or
                // drives otherwise, goes to 0 and the other is kept. Not checked (the module's readings
                // can't tell): kept as found, said below.
                if (balanceCheck is { Verdict: SideCheck.NotTaken or SideCheck.Other })
                {
                    // The levels were judged by the slower side for a balance the module does not
                    // take: without it both sides get the same Max Limit, so it is judged again by
                    // the mean of the two, as with no balance (Sourcery on fork #407).
                    (measuredMax, speed, maxNote) = MaxLimitWithoutBalance(measuredMax, maxNote, lower);
                    maxNotes.Clear();
                    (max, speed) = HoldMaxLimit(measuredMax, speed, maxNote, min, lower, maxNotes);
                    balance = 0;
                }
                if (extraCheck is { Verdict: SideCheck.NotTaken or SideCheck.Other })
                    extra = 0;
            }
            notes.AddRange(maxNotes);
            notes.AddRange(SidesNotes(foundBalance, balanceCheck, foundExtra, extraCheck));
            _runBalance = balance;
            _runExtra = extra;
            if (Math.Abs(right - left) > Math.Max(6, lower / 4) || extra != 0)
                notes.Add(extra != 0
                    ? string.Create(Inv,
                        $"The two sides differ ({right} right, {left} left): the {(extra > 0 ? "right" : "left")} side gets its own Minimum To Move, {Math.Abs(extra)} more.")
                    : string.Create(Inv,
                        $"The two sides differ ({right} right, {left} left): the module has one Minimum To Move, set from the lower side, so the {(right > left ? "right" : "left")} side answers small corrections later."));
            if (balance != 0)
            {
                // Capped at AutoSteerConfig.SideLimit, the balance can leave the faster side faster
                // still (Sourcery on fork #407): then the note says so, not that the sides answer alike.
                // How much faster is read at the Max Limit from the speeds measured, each side at the
                // PWM the module drives it at there (Sourcery on fork #464): the ratio is per PWM above
                // each side's own first movement, out when the two start at different PWMs.
                // A side too slow there to read (under 0.5 deg/s) says so, not an estimate in its place
                // (Sourcery on fork #513).
                notes.Add(BalanceNote(ratio, balance, max,
                    SteerTuneMath.FasterAtPwm(_maxSides, right, left, max, min, balance, extra)));
            }

            var (kp, check, gainNote) = await FindGainAsync(min, max, token);
            if (gainNote.Length > 0) notes.Add(gainNote);
            await CentreAsync(token);

            record.Value("maxLimitMeasuredPwm", measuredMax)
                .Value("checkSettleS", check.SettleSeconds).Value("checkOvershootDeg", check.OvershootDeg)
                .Value("checkShortDeg", check.ShortDeg).Value("checkBad", check.Bad);
            if (balance != 0 || ratio != 1) record.Value("rightToLeftSpeedRatio", ratio);
            // Taken when values were found and the module took each one, not taken when it did not take one of
            // them or drove it otherwise; with none found, or a check that could not tell (and none refused), it
            // is not written: unknown is not a refusal (Sourcery on fork #652). Each check's own verdict is its
            // sideCheck...Verdict.
            if (SidesTaken(balanceCheck, extraCheck) is { } sidesTaken)
                record.Value("sidesTaken", sidesTaken);
            MinRightPwm = right;
            MinLeftPwm = left;
            FoundMinPwm = min;
            FoundMaxPwm = max;
            FoundKp = kp;
            FoundSideBalance = balance;
            FoundSideMinExtra = extra;
            FoundWheelSpeed = speed;
            TuneCompleted = true;
            if (_reactionMs.Count > 0 && SteerTuneMath.Median(_reactionMs) >= 100)
                notes.Add(string.Create(Inv, $"The steering takes about {SteerTuneMath.Median(_reactionMs) / 1000:F2} s to react."));
            bool minSides = extra != 0 || _origExtra != 0, balanceShown = balance != 0 || _origBalance != 0;
            // Each side's Minimum To Move as the Gain tab shows it, when a side has one of its own
            string minLines = minSides
                ? string.Create(Inv,
                    $"Minimum To Move Right: {AutoSteerConfig.SideMinPwm(_origMin, _origExtra, right: true)} → {AutoSteerConfig.SideMinPwm(min, extra, right: true)}  (first movement at PWM {right})\n" +
                    $"Minimum To Move Left: {AutoSteerConfig.SideMinPwm(_origMin, _origExtra, right: false)} → {AutoSteerConfig.SideMinPwm(min, extra, right: false)}  (first movement at PWM {left})\n")
                : string.Create(Inv, $"Minimum To Move: {_origMin} → {min}  (first movement at PWM {right} to the right, {left} to the left)\n");
            PhaseResult = minLines + string.Create(Inv,
                $"Max Limit: {_origMax} → {max}  (the wheels turn about {speed:F0}°/s)\n" +
                $"Proportional Gain: {_origKp} → {kp}  (an {BigStepDeg:F0}° turn settles in {check.SettleSeconds:F1} s, {check.OvershootDeg:F1}° past the target)\n") +
                (balanceShown ? $"Slow the Faster Side: {SteerTuneMath.Side(_origBalance)} → {SteerTuneMath.Side(balance)}"
                    : minSides ? "Slow the Faster Side: 0"
                    : "Left / right: both sides alike") +
                (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "") +
                "\nNot in use yet: press Use these values, or Keep the old values." +
                MeasuredHeader + string.Join("\n", _measured);
            foreach (var n in notes) record.Note(n);
            KeepRun(CalibrationOutcomes.Found, string.Create(Inv,
                $"Found {MinText(min, extra)}, Max Limit {max} ({speed:F0}°/s), Proportional Gain {kp}{BalanceText(balance)}."));
            next = TuneStage.Result;
        }
        catch (OperationCanceledException)
        {
            PhaseResult = "Stopped." + NothingChangedText;
            LogMeasuredSoFar();
        }
        catch (TuneAbort ex)
        {
            PhaseResult = ex.Message + NothingChangedText + (_measured.Count > 0 ? MeasuredHeader + string.Join("\n", _measured) : "");
            // The module never armed (switch still off after the stop check): Continue again.
            if (ex.Message == NotArmedText)
                next = TuneStage.StopChecked;
        }
        catch (Exception ex)
        {
            PhaseResult = "The test failed and stopped: " + ex.Message + NothingChangedText;
            LogMeasuredSoFar();
        }
        finally
        {
            // The module off first (nothing drives while the settings change), then the
            // operator's own values back.
            Disarm();
            PutOperatorValuesBack();
            PhaseDescription = "";
            Stage = next;
            // A run that did not end with values found: what it measured until then, and why it stopped.
            if (_record != null)
                KeepRun(CalibrationOutcomes.Stopped, PhaseResult.Split('\n')[0]);
        }
    }

    /// <summary>
    /// The run's record in the vehicle's calibration history, with every measurement line the page shows (fork only).
    /// </summary>
    private void KeepRun(string outcome, string summary)
    {
        if (_record is not { } record)
            return;
        _record = null;
        record.Outcome = outcome;
        record.Summary = summary;
        // How late the steering answered, from every first movement timed: a run stopped keeps it too.
        record.Value("reactionS", _reactionMs.Count > 0 ? SteerTuneMath.Median(_reactionMs) / 1000 : double.NaN);
        foreach (var line in _measured)
            record.Note(line);
        ConfigService.Store.Calibrations.Add(record);
    }

    /// <summary>The operator's answer to the values found, in the calibration history: what was taken, or kept.</summary>
    private void KeepAnswer(string outcome, string summary) =>
        ConfigService.Store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, outcome, summary)
            .Value("minPwm", Config.MinPwm).Value("maxPwm", Config.MaxPwm).Value("kp", Config.ProportionalGain)
            .Value("sideBalance", Config.SideBalance).Value("sideMinExtra", Config.SideMinExtra)
            .Value("foundMinPwm", FoundMinPwm).Value("foundMaxPwm", FoundMaxPwm).Value("foundKp", FoundKp)
            .Value("foundSideBalance", FoundSideBalance).Value("foundSideMinExtra", FoundSideMinExtra)
            .Value("foundWheelSpeedDegS", FoundWheelSpeed));

    /// <summary>
    /// The operator's own values back in the settings, once per run: the run's finally does it,
    /// and leaving the step does it at once. A wizard closed in the middle of a run (Cancel, the
    /// screen in control gone) leaves the step and saves the profile straight away
    /// (MainViewModel.EndRemoteSteerWizard), while the run's finally only runs on the host loop's
    /// next turn: the values under test (gain 20, Minimum To Move 1) were saved with the vehicle,
    /// as the motor test's were (official #881).
    /// </summary>
    private void PutOperatorValuesBack()
    {
        if (!_runHoldsSettings)
            return;
        _runHoldsSettings = false;
        var a = Config;
        a.ProportionalGain = _origKp;
        a.MaxPwm = _origMax;
        a.MinPwm = _origMin;
        a.SideBalance = _origBalance;
        a.SideMinExtra = _origExtra;
    }

    /// <summary>
    /// A run that was stopped shows no measurements on the page; the log still gets what was
    /// measured up to there, so a bug report shows how far the run came.
    /// </summary>
    private void LogMeasuredSoFar()
    {
        if (_measured.Count > 0)
            LogLines("Measured before it stopped:\n" + string.Join("\n", _measured));
    }

    private void Accept()
    {
        if (Stage != TuneStage.Result || !TuneCompleted)
            return;
        var a = Config;
        a.MinPwm = FoundMinPwm;
        a.MaxPwm = FoundMaxPwm;
        a.ProportionalGain = FoundKp;
        a.SideBalance = FoundSideBalance;
        a.SideMinExtra = FoundSideMinExtra;
        // Fork: the wheel speed at that Max Limit, for the warning to slow down before a U-turn (UTurnSpeedWarning).
        // Kept to a tenth of a degree a second, and no more than the setting takes (a motor quicker than that).
        if (FoundWheelSpeed > 0) a.WheelSpeedDegS = Math.Min(Math.Round(FoundWheelSpeed, 1), AutoSteerConfig.MaxWheelSpeedDegS);
        ConfigService.Store.MarkChanged();
        KeepAnswer(CalibrationOutcomes.Taken, string.Create(Inv,
            $"Taken: {MinText(FoundMinPwm, FoundSideMinExtra)}, Max Limit {FoundMaxPwm}, Proportional Gain {FoundKp}{BalanceText(FoundSideBalance)}."));
        PhaseResult = string.Create(Inv,
            $"In use now: {MinText(FoundMinPwm, FoundSideMinExtra)}, Max Limit {FoundMaxPwm}, Proportional Gain {FoundKp}{BalanceText(FoundSideBalance)}, wheel speed {a.WheelSpeedDegS:F0}°/s. " +
            $"Finish saves them with the vehicle. Next, on a line with AutoSteer on, set Steer Response on the AutoSteer page.");
        Stage = TuneStage.Accepted;
    }

    /// <summary>Minimum To Move as the Gain tab shows it: "Minimum To Move 36", or with a side of its own
    /// "Minimum To Move Right 36, Left 39".</summary>
    internal static string MinText(int minPwm, int extra) => extra == 0
        ? string.Create(Inv, $"Minimum To Move {minPwm}")
        : string.Create(Inv, $"Minimum To Move Right {AutoSteerConfig.SideMinPwm(minPwm, extra, right: true)}, Left {AutoSteerConfig.SideMinPwm(minPwm, extra, right: false)}");

    /// <summary>The balance after the other values, when there is one: ", Slow the Faster Side right 20 %".</summary>
    internal static string BalanceText(int balance) => balance != 0
        ? $", Slow the Faster Side {SteerTuneMath.Side(balance)} %"
        : "";

    private void Discard()
    {
        if (Stage != TuneStage.Result)
            return;
        KeepAnswer(CalibrationOutcomes.KeptOld, string.Create(Inv,
            $"Kept the old values: {MinText(Config.MinPwm, Config.SideMinExtra)}, Max Limit {Config.MaxPwm}, Proportional Gain {Config.ProportionalGain}{BalanceText(Config.SideBalance)}."));
        PhaseResult = string.Create(Inv,
            $"The old values stay: {MinText(Config.MinPwm, Config.SideMinExtra)}, Max Limit {Config.MaxPwm}, Proportional Gain {Config.ProportionalGain}{BalanceText(Config.SideBalance)}.");
        Stage = TuneStage.Idle;
    }

    // ============================================================ part 1: Minimum To Move

    private async Task<(int Right, int Left, List<string> Notes)> MeasureMinToMoveAsync(CancellationToken token)
    {
        var notes = new List<string>();
        PhaseDescription = "Minimum To Move: looking for the first movement…";
        // Max Limit at the operator's own: the module never drives harder than that. Within a few
        // degrees of the set point the firmware limits the PWM to a share of it, and at any usual
        // Max Limit that share is above what the ramp asks for.
        await ApplyAsync(ProbeKp, PwmCap, 1, token);
        await ArmAsync(token);

        var coarse = await RampAsync(+1, 1, CoarsePwmPerSec, ProbeLimit, token);
        if (coarse.Pwm == null)
            throw new TuneAbort(string.Create(Inv,
                $"The wheels did not move up to PWM {ProbeLimit}{(ProbeLimit < ProbeLimitPwm ? " (your Max Limit)" : "")}. Hands on the wheel, the wheels against a stop, or the valve or motor not driving?"));
        int guess = coarse.Pwm.Value;

        // Each side: a quick rise to find about where the wheels move, a slow one to read it
        // (the module's PWM stays at what moves the wheels while they creep after the set
        // point), then that PWM less one is held: it must leave the wheels still. A steering
        // that answers late reads high on any rise; holding takes that out.
        var sides = new Dictionary<int, int>();
        // Left first: the search to the right just moved the wheels that way.
        foreach (int dir in new[] { -1, +1 })
        {
            string side = dir > 0 ? "right" : "left";
            PhaseDescription = string.Create(Inv, $"Minimum To Move: {side}, quick look…");
            double quickRate = Math.Max(QuickPwmPerSecMin, guess * QuickRateShare);
            // No further than well past where they moved before: wheels that do not move by
            // then are held, and the motor is not left pushing against a hand.
            int quickLimit = Math.Min(ProbeLimit, (int)(guess * QuickLimitShare) + 8);
            int? quick = await FindAsync(dir, (int)(guess * 0.6), quickRate, quickLimit + CreepPwm, quickLimit, token);
            if (quick == null)
                throw new TuneAbort(string.Create(Inv,
                    $"The wheels did not move to the {side} up to PWM {quickLimit}, though they moved at {guess} before. A hand on the wheel, or a valve that opens one way only?"));

            PhaseDescription = string.Create(Inv, $"Minimum To Move: {side}, slow look…");
            double slowRate = quickRate * SlowRateShare;
            // Slower, the wheels move no later than they did on the quick rise: still a little
            // past that PWM (creeping wheels take a moment to show), they are held.
            int? slow = await FindAsync(dir, (int)(quick.Value * 0.75), slowRate, (int)(quick.Value * 1.25) + 5 + CreepPwm,
                quick.Value + Math.Max(3, quick.Value / 20) + (int)Math.Ceiling(ProbeKp * MoveNoiseDeg), token);
            if (slow == null)
                throw new TuneAbort(StuckText);

            int still = Math.Max(1, slow.Value - 1);
            int holds = 0;
            for (; holds < HoldTries && still > 1; holds++)
            {
                PhaseDescription = string.Create(Inv, $"Minimum To Move: {side}, PWM {still} must leave the wheels still…");
                if (!await MovesAtAsync(dir, still, token))
                    break;
                still -= Math.Max(1, (int)Math.Round(still * 0.03));
            }
            sides[dir] = still + 1;
            _record?.Value(side + "QuickPwm", quick.Value).Value(side + "QuickRatePwmS", quickRate)
                .Value(side + "SlowPwm", slow.Value).Value(side + "SlowRatePwmS", slowRate)
                .Value(side + "StillPwm", still).Value(side + "StillChecked", holds < HoldTries);
            _measured.Add(string.Create(Inv,
                $"first movement {side}: PWM {quick.Value} rising {quickRate:F0}/s, {slow.Value} rising {slowRate:F0}/s, still when held at {still}{(holds >= HoldTries ? " (not checked further)" : "")}"));
            guess = sides[dir];
        }
        Disarm();

        int r = sides[+1], l = sides[-1];
        int lower = Math.Min(r, l);
        // (Sides that differ are said with the run's result: whether each gets its own depends on the module.)
        if (lower > 120)
            notes.Add(string.Create(Inv,
                $"A first movement at PWM {lower} is high: were the wheels free to turn (rolling, engine at working speed)?"));
        return (r, l, notes);
    }

    /// <summary>
    /// One search: hold the wheels, then move the set point away from them so that the module's
    /// PWM rises by <paramref name="pwmPerSec"/> from <paramref name="fromPwm"/>, until the wheels
    /// move. Returns the PWM just before they did (null: none up to <paramref name="limitPwm"/>),
    /// and whether they moved before the ramp had risen at all.
    /// </summary>
    private async Task<(int? Pwm, bool AtOnce)> RampAsync(int dir, int fromPwm, double pwmPerSec, int limitPwm, CancellationToken token,
        int stillLimitPwm = int.MaxValue)
    {
        double start = await RestAsync(token);
        bool danfoss = Config.DanfossEnabled;
        double t0 = NowMs();
        int before = 0, hits = 0;
        int? result = null;
        bool atOnce = false;
        // Wheels that begin to move reach MoveDetectDeg while the PWM rises by CreepPwm at
        // most (they follow the set point). Begun, and not there by then: they are held.
        double stallMs = Math.Max(600, (CreepPwm + 2) / pwmPerSec * 1000);
        double begunAt = double.NaN;
        int begun = 0, notBegun = 0;
        while (true)
        {
            double now = NowMs();
            double want = fromPwm + pwmPerSec * (now - t0) / 1000.0;
            if (want > limitPwm)
                break;
            AutoSteerService?.SetFreeDriveAngle(start + dir * (want - 1) / ProbeKp);
            var s = await SampleAsync(token);
            double moved = (s.Angle - start) * dir;
            if (moved <= -WrongWayDeg)
                throw new TuneAbort(WrongWayText);
            // A Danfoss valve's PWM display is its valve position, not the drive: use what the
            // firmware's rule gives for the set point sent.
            int pwm = danfoss ? (int)want : s.Pwm;
            if (moved < MoveNoiseDeg)
            {
                before = Math.Max(before, pwm);
                // Not moving at all past this PWM: no further (a hand on the wheel is not pushed harder).
                if (want > stillLimitPwm)
                    break;
                begun = 0;
                if (++notBegun >= 3) begunAt = double.NaN;
            }
            else
            {
                notBegun = 0;
                if (++begun >= 3 && double.IsNaN(begunAt)) begunAt = now;
                if (now - begunAt >= stallMs && moved < MoveDetectDeg)
                    throw new TuneAbort(StuckText);
            }
            hits = moved >= MoveDetectDeg ? hits + 1 : 0;
            if (hits >= 2)
            {
                result = Math.Max(before, 1);
                atOnce = before <= fromPwm + 1 && fromPwm > 1;
                break;
            }
        }
        // Let go where the wheels are, and let them come to rest.
        await RestAsync(token);
        return (result, atOnce);
    }

    /// <summary>
    /// <see cref="RampAsync"/>, begun again from half the PWM while the wheels move as soon as it begins
    /// (it began above what moves this side). The PWM just before the wheels moved; null: none up to the limit.
    /// </summary>
    private async Task<int?> FindAsync(int dir, int fromPwm, double pwmPerSec, int limitPwm, int stillLimitPwm, CancellationToken token)
    {
        int from = Math.Max(1, fromPwm);
        while (true)
        {
            var found = await RampAsync(dir, from, pwmPerSec, limitPwm, token, stillLimitPwm);
            if (!found.AtOnce || from <= 1)
                return found.Pwm;
            from = Math.Max(1, from / 2);
        }
    }

    /// <summary>
    /// The module's PWM held at <paramref name="pwm"/> for <see cref="HoldMs"/> (the set point kept
    /// that much ahead of the wheels, so the PWM does not fall as they move): do the wheels move?
    /// </summary>
    private async Task<bool> MovesAtAsync(int dir, int pwm, CancellationToken token)
    {
        double start = await RestAsync(token);
        double ahead = dir * (pwm - 1) / (double)ProbeKp;
        // The mean of the last few readings: sensor noise times the gain would shake the PWM.
        var recent = new Queue<double>();
        recent.Enqueue(start);
        double t0 = NowMs();
        int hits = 0;
        bool moves = false;
        while (NowMs() - t0 < HoldMs)
        {
            AutoSteerService?.SetFreeDriveAngle(recent.Average() + ahead);
            var s = await SampleAsync(token);
            recent.Enqueue(s.Angle);
            if (recent.Count > 4) recent.Dequeue();
            double moved = (s.Angle - start) * dir;
            if (moved <= -WrongWayDeg)
                throw new TuneAbort(WrongWayText);
            hits = moved >= MoveDetectDeg ? hits + 1 : 0;
            if (hits >= 2)
            {
                moves = true;
                break;
            }
        }
        await RestAsync(token);
        return moves;
    }

    /// <summary>Set point on the wheels until they are at rest; the angle they rest at.</summary>
    private async Task<double> RestAsync(CancellationToken token)
    {
        var last = new List<double>();
        double angle = CurrentWasAngle;
        for (int i = 0; i < 40; i++)
        {
            AutoSteerService?.SetFreeDriveAngle(angle);
            var s = await SampleAsync(token);
            angle = s.Angle;
            last.Add(angle);
            if (last.Count >= 6 && last.Skip(last.Count - 6).Max() - last.Skip(last.Count - 6).Min() < 0.15)
                break;
        }
        double rest = last.Skip(Math.Max(0, last.Count - 4)).Average();
        AutoSteerService?.SetFreeDriveAngle(rest);
        return rest;
    }

    // ============================================================ part 2: Max Limit

    /// <summary>The PWM levels the last Max Limit measurement ran, with the wheel speed at each.</summary>
    private List<(int Pwm, double Speed)> _maxLevels = new();
    /// <summary>The same levels, each way on its own (fork: the left / right balance).</summary>
    private List<(int Pwm, double Right, double Left)> _maxSides = new();

    /// <summary>
    /// The speed a level counts for: the mean of the two ways, or, when one side turns faster enough
    /// to get a balance (it is then slowed to the other), the slower way.
    /// </summary>
    private List<(int Pwm, double Speed)> LevelSpeeds()
    {
        bool balanced = SteerTuneMath.Balance(_maxSides, _rightPwm, _leftPwm, BalanceThreshold).Balance != 0;
        return _maxSides.Select(x => (x.Pwm, balanced ? Math.Min(x.Right, x.Left) : (x.Right + x.Left) / 2)).ToList();
    }

    /// <summary>
    /// Max Limit: the wheels' speed at rising PWM levels, never above the operator's Max Limit. The
    /// PWM that gives the wanted speed; when the wheels stop getting faster before that, the lowest
    /// PWM that gives <see cref="KneeShare"/> of the fastest they turned; at the operator's Max Limit
    /// with the wheels still getting faster, that Max Limit.
    /// </summary>
    private async Task<(int MaxPwm, double Speed, string Note)> MeasureMaxLimitAsync(int startsMovingPwm, CancellationToken token)
    {
        var levels = _maxLevels = new List<(int Pwm, double Speed)>();
        _maxSides = new List<(int Pwm, double Right, double Left)>();
        int cap = PwmCap;
        int pwm = Math.Min(cap, Math.Clamp((int)Math.Round(startsMovingPwm * 1.6), 50, 255));
        while (true)
        {
            PhaseDescription = string.Create(Inv, $"Max Limit: how fast the wheels turn at PWM {pwm}…");
            // The gain that gives the whole PWM from SaturationDeg of error up; minimum 1, so the
            // module holds still on sensor noise while it arms.
            int kp = Math.Clamp((int)Math.Ceiling((pwm - 1) / SaturationDeg), 1, 200);
            await ApplyAsync(kp, pwm, 1, token);
            // Each run goes across where the wheels started, so they stay around it. From
            // close to it the run is too short to measure: one run first, only to get away.
            int first = CurrentWasAngle > _anchor ? -1 : +1;
            if (Math.Abs(CurrentWasAngle - _anchor) < DriveShortStartDeg)
            {
                await DriveAsync(first, token);
                first = -first;
            }
            double s1 = await DriveAsync(first, token);
            double s2 = await DriveAsync(-first, token);
            _maxSides.Add((pwm, first > 0 ? s1 : s2, first > 0 ? s2 : s1));
            _record?.Row("wheelSpeed", WheelSpeedColumns, pwm, first > 0 ? s1 : s2, first > 0 ? s2 : s1);
            levels = _maxLevels = LevelSpeeds();
            _measured.Add(string.Create(Inv, $"PWM {pwm}: {s1:F1} and {s2:F1} deg/s ({(first > 0 ? "right first" : "left first")})"));
            PhaseDescription = string.Create(Inv, $"Max Limit: PWM {pwm} turns the wheels {levels[^1].Speed:F0}°/s");

            if (MaxLimitFrom(levels, startsMovingPwm, cap) is { } found)
                return found;
            pwm = Math.Min(cap, (int)Math.Ceiling(pwm * LevelRatio));
        }
    }

    /// <summary>
    /// The Max Limit from the levels measured so far (the last one the newest), by the rules of
    /// <see cref="MeasureMaxLimitAsync"/>; null while one more level is to be measured.
    /// </summary>
    private (int MaxPwm, double Speed, string Note)? MaxLimitFrom(List<(int Pwm, double Speed)> levels, int startsMovingPwm, int cap)
    {
        double wanted = TargetWheelSpeed;
        var (pwm, speed) = levels[^1];
        if (speed >= wanted)
            return (SteerTuneMath.PwmForSpeed(levels, wanted, startsMovingPwm), wanted, "");
        // Judged on a whole step only: the last step up to the operator's Max Limit can be a
        // few PWM, and a few PWM add little speed on any steering.
        bool wholeStep = levels.Count >= 2 && pwm >= (int)Math.Ceiling(levels[^2].Pwm * LevelRatio);
        bool flat = wholeStep && levels[^2].Speed > 1 && speed < levels[^2].Speed * WorthwhileGain;
        if (flat)
        {
            var (knee, kneeSpeed, top) = SteerTuneMath.Knee(levels, KneeShare, startsMovingPwm);
            return (knee, kneeSpeed, string.Create(Inv,
                $"Above PWM {knee} the wheels turn hardly any faster: {kneeSpeed:F0}°/s there, {top:F0}°/s at most ({wanted:F0}°/s was wanted). The valve is fully open or the motor at its top speed; more PWM only heats it."));
        }
        if (pwm >= cap)
        {
            if (speed < 1)
                throw new TuneAbort(string.Create(Inv,
                    $"The wheels hardly move even at PWM {cap}, your Max Limit. Hands on the wheel, the wheels against a stop, low oil pressure, or the motor slipping?"));
            return (cap, speed, string.Create(Inv,
                $"At your Max Limit {cap} the wheels turn {speed:F0}°/s, less than the {wanted:F0}°/s wanted. The test never goes above the Max Limit you set: raise it by hand only if the valve or motor takes more, then run the test again."));
        }
        return null;
    }

    /// <summary>
    /// The Max Limit judged again by the mean of the two ways (fork), when the levels were judged by
    /// the slower side for a balance the module turned out not to take: without the balance the
    /// module drives both sides at the same Max Limit, and the faster side went faster than wanted.
    /// The levels measured, the rules of the run, level by level as the run met them; when the mean
    /// settles nothing within them (the slower side stopped getting faster first), the Max Limit
    /// found stays, the lower, with the mean speed there.
    /// </summary>
    private (int MaxPwm, double Speed, string Note) MaxLimitWithoutBalance(int found, string note, int startsMovingPwm)
    {
        var mean = _maxLevels = _maxSides.Select(x => (x.Pwm, (x.Right + x.Left) / 2)).ToList();
        var again = (found, SteerTuneMath.SpeedAtPwm(mean, found, startsMovingPwm), note);
        for (int n = 1; n <= mean.Count; n++)
            if (MaxLimitFrom(mean.GetRange(0, n), startsMovingPwm, PwmCap) is { } atMean)
            {
                again = atMean;
                break;
            }
        _measured.Add(string.Create(Inv,
            $"Max Limit judged again by the mean of the two sides (the module does not take the balance): PWM {again.Item1}, {again.Item2:F1} deg/s (by the slower side PWM {found})"));
        return again;
    }

    /// <summary>
    /// The Max Limit found, at least 50 (the module's lowest) and well clear of Minimum To Move, but
    /// never above the operator's own Max Limit; with the speed at it and what the operator is told.
    /// </summary>
    private (int Max, double Speed) HoldMaxLimit(int found, double speed, string note, int min, int lower, List<string> notes)
    {
        if (note.Length > 0) notes.Add(note);
        int floor = Math.Max(50, (int)Math.Ceiling(min * 1.3) + 5);
        int max = Math.Min(Math.Max(found, floor), Math.Max(found, PwmCap));
        if (max < floor)
            notes.Add(string.Create(Inv,
                $"Max Limit stays at your {max}: {floor} would keep it well clear of Minimum To Move, but the test never goes above the Max Limit you set."));
        if (max > found)
        {
            // Raised to the lowest Max Limit the module takes, or clear of Minimum To Move: the
            // wheels turn faster than wanted, so the speed shown is the one at that PWM.
            speed = Math.Max(speed, SteerTuneMath.SpeedAtPwm(_maxLevels, max, lower));
            if (speed > TargetWheelSpeed + 1)
                notes.Add(string.Create(Inv,
                    $"Max Limit {max} is the lowest that works here (50 at least, and well above Minimum To Move): the wheels turn about {speed:F0}°/s, faster than the {TargetWheelSpeed:F0}°/s wanted."));
        }
        return (max, speed);
    }

    /// <summary>
    /// One run at the PWM in the settings: arm, keep the set point <see cref="CarrotDeg"/> ahead of
    /// the wheels (the module then drives at its Max Limit, and with the program gone it stops
    /// that far on), and let go so that the wheels stop <see cref="DriveReachDeg"/> past where they
    /// started. The wheels are sampled until they are still: a valve goes on turning for a moment
    /// after it is let go, and that is part of the run. Returns degrees per second; with
    /// <paramref name="pwms"/>, the module's PWM of every sample while it drove is added to it.
    /// </summary>
    private async Task<double> DriveAsync(int dir, CancellationToken token, List<int>? pwms = null)
    {
        await ArmAsync(token);
        double start = CurrentWasAngle, angle = start;
        double t0 = NowMs();
        var run = new List<(double X, double Y)>();
        double firstMoveMs = double.NaN;
        bool danfoss = Config.DanfossEnabled;
        long lastStamp = 0;
        bool anyRead = false;
        while (true)
        {
            double carrot = Math.Clamp(angle + dir * CarrotDeg, _anchor - (WindowDeg - 2), _anchor + (WindowDeg - 2));
            AutoSteerService?.SetFreeDriveAngle(carrot);
            var s = await SampleAsync(token);
            angle = s.Angle;
            // Each reading the module sent once, from after the run began: a look between two readings, or one
            // with the module silent, finds the last one again (Sourcery on fork #652).
            if (pwms != null && s.DataT > t0 && (!anyRead || s.Stamp != lastStamp))
            {
                pwms.Add(DrivenOf(s.Pwm, danfoss));
                lastStamp = s.Stamp;
                anyRead = true;
            }
            double t = s.T - t0, moved = (angle - start) * dir;
            if (moved <= -WrongWayDeg)
                throw new TuneAbort(WrongWayText);
            run.Add((t / 1000.0, moved));
            if (moved >= 0.3 && double.IsNaN(firstMoveMs))
                firstMoveMs = t;
            // Where the wheels stop if let go now: they go on for about as long as they took to start.
            double react = double.IsNaN(firstMoveMs) ? 0 : firstMoveMs / 1000.0;
            double stopsAt = (angle - _anchor) * dir + RecentSpeed(run) * react;
            // Every run is at more PWM than moved the wheels before. Wheels that have not started
            // after a second, or that started and now stand still, are held: stop pushing.
            if (double.IsNaN(firstMoveMs) ? t >= StepStartSeconds * 1000 : Stalled(run, StallSeconds))
                throw new TuneAbort(StuckText);
            if (stopsAt >= DriveReachDeg || t >= DriveMaxMs)
                break;
        }
        Disarm();
        // Still: less than 0.1° in the last 100 ms.
        for (int waited = 0; waited < 1500; waited += SampleMs)
        {
            var s = await SampleAsync(token);
            double t = (s.T - t0) / 1000.0, moved = (s.Angle - start) * dir;
            run.Add((t, moved));
            int back = run.FindLastIndex(r => r.X <= t - 0.1);
            if (back >= 0 && Math.Abs(moved - run[back].Y) < 0.1)
                break;
        }
        if (!double.IsNaN(firstMoveMs))
            _reactionMs.Add(firstMoveMs);
        return SteerTuneMath.TopSpeed(run, SpeedWindowSeconds);
    }

    /// <summary>The wheels moved less than 0.1° over the last <paramref name="seconds"/> of a run that is that long.</summary>
    private static bool Stalled(List<(double X, double Y)> run, double seconds)
    {
        double now = run[^1].X;
        int back = run.FindLastIndex(r => r.X <= now - seconds);
        if (back < 0) return false;
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = back; i < run.Count; i++)
        {
            lo = Math.Min(lo, run[i].Y);
            hi = Math.Max(hi, run[i].Y);
        }
        return hi - lo < 0.1;
    }

    /// <summary>Degrees per second over the last few samples of a run (0 until there are enough).</summary>
    private static double RecentSpeed(List<(double X, double Y)> run)
    {
        if (run.Count < 4) return 0;
        return Math.Max(0, SteerTuneMath.Slope(run.GetRange(run.Count - 4, 4)));
    }

    /// <summary>Module off: wait for the wheels to stop.</summary>
    private async Task CoastAsync(CancellationToken token)
    {
        double last = CurrentWasAngle;
        int still = 0;
        for (int waited = 0; waited < 1200 && still < 2; waited += 50)
        {
            var s = await SampleAsync(token, 50);
            still = Math.Abs(s.Angle - last) < 0.1 ? still + 1 : 0;
            last = s.Angle;
        }
    }

    // ============================================================ the left / right check (fork)

    /// <summary>
    /// What the result says of the left / right balance: how much faster the faster side turns for
    /// each PWM above where it starts (<paramref name="ratio"/>), how hard it is then driven, and how
    /// much faster it still turns at the Max Limit <paramref name="max"/> (<paramref name="still"/>,
    /// <see cref="SteerTuneMath.FasterAtPwm"/>; 0 when a side's speed there can't be read: then it
    /// says so, and no estimate stands in for it, Sourcery on fork #513).
    /// </summary>
    internal static string BalanceNote(double ratio, int balance, int max, double still)
    {
        bool capped = Math.Abs(balance) >= AutoSteerConfig.SideLimit;
        string head = string.Create(Inv,
            $"The {(balance > 0 ? "right" : "left")} side turns {(balance > 0 ? ratio : 1 / ratio):F2} times as fast as the other for each PWM above where it starts to move: it is driven at {100 - Math.Abs(balance)} % above its Minimum To Move");
        if (!(still > 0))
            return head + string.Create(Inv,
                $"{(capped ? ", the most the module takes" : "")}. How fast each side then turns at PWM {max} could not be read from the speeds measured.");
        return head + (still > 1 + BalanceThreshold
            ? string.Create(Inv, $"{(capped ? ", the most the module takes," : "")} and at PWM {max} still turns about {still:F2} times as fast as the other.")
            : ", so both sides answer alike.");
    }

    /// <summary>
    /// The extra Minimum To Move of the side that needs more to start (+ the right, - the left):
    /// the difference of the first movements, when it is at least <see cref="SideMinPwm"/> and
    /// <see cref="SideMinShare"/> of the lower (less is within what the search reads), at most
    /// <see cref="AutoSteerConfig.SideLimit"/>.
    /// </summary>
    internal static int SideExtraFor(int right, int left)
    {
        int lower = Math.Min(right, left), diff = Math.Abs(right - left);
        if (diff < Math.Max(SideMinPwm, (int)Math.Ceiling(lower * SideMinShare)))
            return 0;
        int extra = Math.Min(AutoSteerConfig.SideLimit, diff);
        return right > left ? extra : -extra;
    }

    /// <summary>
    /// Does the module take the left / right values? A firmware that does not know PGN 251 bytes
    /// 10 and 11 drives as if they were 0, and a gain search that counted on them would read the
    /// stiff side as held. Each is judged by the PWM the module reports driving at (PGN 253), which
    /// shows the value whatever the valve does with it. With a balance: a run each way at the Max
    /// Limit found, the faster side driven at its share above Minimum To Move, the slower side at
    /// the whole of it (<see cref="JudgeBalance"/>); with an extra Minimum To Move: the set point
    /// just off the wheels to that side, with no balance (<see cref="SideMinCheckAsync"/>). The
    /// wheels' speeds were the judge of the balance before (12-08): a valve that answers late reads
    /// a short run's speed low, the faster run's the most, and a module that took the balance was
    /// said not to on a tester's tractor and in four runs of five on the emulated module. Each
    /// value found is checked on its own, both when there are both (Sourcery on fork #407): a
    /// module that took one and not the other would be steered on a value it ignores. What the
    /// module reported can't always tell (too few readings, a module whose data stopped coming; a
    /// difference smaller than its PWM display shows, a Danfoss valve's in steps of 4): then the
    /// check says so and the values are kept, never that the firmware does not know them
    /// (Sourcery on fork #652). Returns each value's verdict and, when not checked or driven
    /// otherwise, why; null for a value that is 0 (not checked). The side's Minimum To Move is
    /// checked whatever the balance's verdict, and each value is kept or left out by its own
    /// (Sourcery on fork #652): a module that took one and not the other lost both.
    /// </summary>
    private async Task<((SideCheck Verdict, string Why)? Balance, (SideCheck Verdict, string Why)? Extra)> CheckSidesAsync(
        int min, int max, int balance, int extra, CancellationToken token)
    {
        PhaseDescription = "Left / right: does the module take each side's values?…";
        (SideCheck Verdict, string Why)? judged = balance == 0 ? null : await BalanceCheckAsync(min, max, balance, token);
        (SideCheck Verdict, string Why)? side = extra == 0 ? null : await SideMinCheckAsync(min, extra, token);
        return (judged, side);
    }

    /// <summary>The balance alone (<see cref="CheckSidesAsync"/>): a run each way at the Max Limit found.</summary>
    private async Task<(SideCheck Verdict, string Why)> BalanceCheckAsync(int min, int max, int balance, CancellationToken token)
    {
        // The balance alone: with the side's Minimum To Move on too, a module that takes that and
        // not the balance could show the change the balance should make (Sourcery on fork #464).
        int kp = Math.Clamp((int)Math.Ceiling((max - 1) / SaturationDeg), 1, 200);
        int first = +1; // the side driven first, set once the module has the values
        var p1 = new List<int>();
        var p2 = new List<int>();
        double s1 = double.NaN, s2 = double.NaN;
        try
        {
            await ApplyAsync(kp, max, min, token, balance, 0);
            first = CurrentWasAngle > _anchor ? -1 : +1;
            if (Math.Abs(CurrentWasAngle - _anchor) < DriveShortStartDeg)
            {
                await DriveAsync(first, token);
                first = -first;
            }
            s1 = await DriveAsync(first, token, p1);
            s2 = await DriveAsync(-first, token, p2);
        }
        catch
        {
            // Stopped part way (Stop, a kickout, the wheels held or the wrong way, the screen gone): what the drives
            // read until then is kept in the run's record and its measurements, as a check that ends keeps it
            // (every value a calibration measures is kept; Sourcery on fork #652).
            KeepBalanceReadingsSoFar(first, p1, p2, s1, balance, max);
            throw;
        }
        double right = first > 0 ? s1 : s2, left = first > 0 ? s2 : s1;
        int pwmRight = SteerTuneMath.DrivenPwm(first > 0 ? p1 : p2), pwmLeft = SteerTuneMath.DrivenPwm(first > 0 ? p2 : p1);
        bool fasterRight = balance > 0;
        int fast = fasterRight ? pwmRight : pwmLeft, slow = fasterRight ? pwmLeft : pwmRight;
        // What the firmware drives the faster side at with the carrot ahead (AutosteerPID.ino steerSideMax).
        int with = (int)SteerTuneMath.ModulePwm(fasterRight ? CarrotDeg : -CarrotDeg, kp, min, max, WidestLowHighDeg, balance, 0);
        (SideCheck Verdict, string Why) judged = Math.Min(p1.Count, p2.Count) < SideCheckMinReadings
            ? (SideCheck.NotChecked, string.Create(Inv, $"only {Math.Min(p1.Count, p2.Count)} readings of the module in a run: its data stopped coming"))
            : JudgeBalance(fast, slow, min, balance, Config.DanfossEnabled);
        double wasRight = SteerTuneMath.SpeedAtPwm(_maxSides.Select(x => (x.Pwm, x.Right)).ToList(), max, _rightPwm);
        double wasLeft = SteerTuneMath.SpeedAtPwm(_maxSides.Select(x => (x.Pwm, x.Left)).ToList(), max, _leftPwm);
        _record?.Value("sideCheckBalance", balance).Value("sideCheckPwm", max)
            .Value("sideCheckRightPwm", pwmRight).Value("sideCheckLeftPwm", pwmLeft).Value("sideCheckFasterPwmWith", with)
            .Value("sideCheckRightReadings", first > 0 ? p1.Count : p2.Count).Value("sideCheckLeftReadings", first > 0 ? p2.Count : p1.Count)
            .Value("sideCheckRightDegS", right).Value("sideCheckLeftDegS", left)
            .Value("sideCheckRightWithoutDegS", wasRight).Value("sideCheckLeftWithoutDegS", wasLeft)
            .Value("sideCheckBalanceVerdict", (int)judged.Verdict);
        // Taken or not only when the check could tell: not checked is no refusal (Sourcery on fork #652).
        if (judged.Verdict != SideCheck.NotChecked)
            _record?.Value("sideCheckTaken", judged.Verdict == SideCheck.Taken);
        string fasterSide = fasterRight ? "right" : "left", slowerSide = fasterRight ? "left" : "right";
        _measured.Add(string.Create(Inv,
            $"left / right check at PWM {max}, balance {SteerTuneMath.Side(balance)}: the module drove the {fasterSide} side at PWM {PwmRead(fast)} and the {slowerSide} at {PwmRead(slow)} ({with} with it, {max} without it){Verdict(judged)}; the wheels {right:F1} deg/s right, {left:F1} left (without it {wasRight:F1} and {wasLeft:F1})"));
        return judged;
    }

    /// <summary>
    /// The balance check's readings when the run was stopped part way through it (<see cref="BalanceCheckAsync"/>):
    /// the PWM the module drove each side at as far as read (-1 with none read twice), how many readings, and the
    /// first drive's speed when it ended, in the run's record (<c>sideCheckStopped</c>) and its measurements.
    /// </summary>
    private void KeepBalanceReadingsSoFar(int first, List<int> p1, List<int> p2, double s1, int balance, int max)
    {
        List<int> rightPwms = first > 0 ? p1 : p2, leftPwms = first > 0 ? p2 : p1;
        int pwmRight = SteerTuneMath.DrivenPwm(rightPwms), pwmLeft = SteerTuneMath.DrivenPwm(leftPwms);
        double right = first > 0 ? s1 : double.NaN, left = first > 0 ? double.NaN : s1;
        _record?.Value("sideCheckBalance", balance).Value("sideCheckPwm", max)
            .Value("sideCheckRightPwm", pwmRight).Value("sideCheckLeftPwm", pwmLeft)
            .Value("sideCheckRightReadings", rightPwms.Count).Value("sideCheckLeftReadings", leftPwms.Count)
            .Value("sideCheckRightDegS", right).Value("sideCheckLeftDegS", left)
            .Value("sideCheckStopped", true);
        _measured.Add(string.Create(Inv,
            $"left / right check at PWM {max}, balance {SteerTuneMath.Side(balance)}, stopped part way: the module drove the right side at PWM {DrivenSoFar(pwmRight, rightPwms.Count)} and the left at {DrivenSoFar(pwmLeft, leftPwms.Count)}"));
    }

    /// <summary>
    /// Whether the module took the left / right values found, from each one's check (null: the value was 0, so
    /// not checked): false when it did not take one or drove it otherwise, true when it took every one checked,
    /// null when none was found or a check could not tell and none was refused (unknown, not a refusal).
    /// </summary>
    internal static bool? SidesTaken((SideCheck Verdict, string Why)? balance, (SideCheck Verdict, string Why)? extra)
    {
        var verdicts = new[] { balance, extra }.Where(c => c is not null).Select(c => c!.Value.Verdict).ToList();
        if (verdicts.Count == 0) return null;
        if (verdicts.Any(v => v is SideCheck.NotTaken or SideCheck.Other)) return false;
        return verdicts.All(v => v == SideCheck.Taken) ? true : null;
    }

    /// <summary>A side's PWM in a check stopped part way: the PWM and how many readings it is from.</summary>
    private static string DrivenSoFar(int pwm, int readings) =>
        readings == 0 ? "(not read)" : string.Create(Inv, $"{PwmRead(pwm)} ({readings} readings)");

    /// <summary>A PWM from <see cref="SteerTuneMath.DrivenPwm"/> in words: -1 is no value read twice.</summary>
    private static string PwmRead(int pwm) => pwm >= 0 ? pwm.ToString(Inv) : "(no reading twice)";

    /// <summary>
    /// What the result says about the left / right values found, from each one's check: none when every value
    /// found was taken. Every value left out for the same reason: the firmware does not know them
    /// (<see cref="OldFirmwareText"/>) or drives otherwise (<see cref="OtherFirmwareText"/>); one left out and the
    /// other kept, which value and why (<see cref="PartlyTakenText"/>); a value not checked is kept as found
    /// (<see cref="NotCheckedText"/>).
    /// </summary>
    internal static List<string> SidesNotes(int balance, (SideCheck Verdict, string Why)? balanceCheck,
        int extra, (SideCheck Verdict, string Why)? extraCheck)
    {
        var found = new List<(string Name, SideCheck Verdict, string Why)>();
        if (balance != 0 && balanceCheck is { } b)
            found.Add(("Slow the Faster Side", b.Verdict, b.Why));
        if (extra != 0 && extraCheck is { } e)
            found.Add(($"the {(extra > 0 ? "right" : "left")} side's own Minimum To Move", e.Verdict, e.Why));
        var notes = new List<string>();
        var left = found.Where(f => f.Verdict is SideCheck.NotTaken or SideCheck.Other).ToList();
        var kept = found.Where(f => f.Verdict is not (SideCheck.NotTaken or SideCheck.Other)).ToList();
        if (left.Count > 0 && kept.Count == 0)
            notes.Add(left.All(f => f.Verdict == SideCheck.NotTaken) ? OldFirmwareText : OtherFirmwareText);
        else
            notes.AddRange(left.Select(f => PartlyTakenText(f.Name, f.Verdict, kept[0].Name)));
        var notChecked = found.Where(f => f.Verdict == SideCheck.NotChecked).ToList();
        if (notChecked.Count > 0 && notChecked.Count == found.Count)
            notes.Add(NotCheckedText(string.Join("; ", notChecked.Select(f => f.Why).Distinct())));
        else
            notes.AddRange(notChecked.Select(f => NotCheckedText(f.Why, f.Name)));
        return notes;
    }

    /// <summary>The end of a check's line in the measurements: nothing when taken.</summary>
    private static string Verdict((SideCheck Verdict, string Why) judged) => judged.Verdict switch
    {
        SideCheck.Taken => "",
        SideCheck.NotTaken => ": not taken",
        SideCheck.Other => ": not as the firmware it is made for drives (" + judged.Why + ")",
        _ => ": not checked (" + judged.Why + ")",
    };

    /// <summary>
    /// The balance from the PWM the module drove each side at, the slower side being the whole drive above
    /// Minimum To Move (<paramref name="slowPwm"/>) and the faster its share of it (<paramref name="fastPwm"/>):
    /// the balance lowers the faster side by the slower side's drive above Minimum To Move times the balance
    /// (in %), and a module that does not take it drives both alike. Taken when the faster side is lower by
    /// between half and one and a half times that; more is not the balance either (an undriven side, a
    /// firmware that reads it another way: <see cref="SideCheck.Other"/>; Sourcery on fork #652). Measured
    /// against the slower side, not the Max Limit, so anything that lowers both alike (the module's soft
    /// start) does not count as the balance. Not checked when the lowering is too small for the readings to
    /// show it: the firmware rounds the faster side's PWM to a whole number (half a PWM either way), and a
    /// Danfoss valve's display is the drive to within <see cref="DanfossReadOffPwm"/> on each side; nor with
    /// no drive above Minimum To Move read. The slower side lowered instead, by half as much or more, is a
    /// firmware that reads the sides the other way round (<see cref="SideCheck.Other"/>, not that the firmware
    /// does not know the balance; Sourcery on fork #652).
    /// </summary>
    internal static (SideCheck Verdict, string Why) JudgeBalance(int fastPwm, int slowPwm, int min, int balance, bool danfoss)
    {
        if (balance == 0 || fastPwm < 0 || slowPwm <= min + 1)
            return (SideCheck.NotChecked, "the module reported no drive above Minimum To Move");
        // The faster side read at 0 (twice) with the slower side driven: the module did not drive it, which no
        // balance does, however small (Sourcery on fork #652). Not "not checked": that keeps the balance found.
        if (fastPwm == 0)
            return (SideCheck.Other, string.Create(Inv, $"the faster side was not driven (PWM 0), the slower side at PWM {slowPwm}"));
        double drop = (slowPwm - min) * Math.Abs(balance) / 100.0;
        // How far the lowering read can be from the lowering driven: the rounding, and both readings' own.
        double off = 0.5 + (danfoss ? 2 * DanfossReadOffPwm : 0);
        if (drop / 2 <= off)
            return (SideCheck.NotChecked, string.Create(Inv,
                $"the balance lowers the faster side by about {drop:F1} PWM, too little for the module's PWM display to show{(danfoss ? " (a Danfoss valve's is in steps of 4)" : "")}"));
        double seen = slowPwm - fastPwm;
        if (seen <= -drop / 2)
            return (SideCheck.Other, string.Create(Inv, $"the slower side was driven {-seen:F0} PWM lower, where the balance lowers the faster side by {drop:F1}"));
        if (seen < drop / 2)
            return (SideCheck.NotTaken, "");
        if (fastPwm <= min || seen > drop * 1.5)
            return (SideCheck.Other, string.Create(Inv, $"the faster side was driven {seen:F0} PWM lower, where the balance lowers it by {drop:F1}"));
        return (SideCheck.Taken, "");
    }

    /// <summary>
    /// The extra Minimum To Move from the Minimum To Move the module drove that side with (<paramref name="minSeen"/>,
    /// null when too few readings): taken from halfway between the setting alone and the setting and the extra, up to
    /// one and a half times the extra above the setting; more is not the extra either (a firmware that reads it
    /// another way: <see cref="SideCheck.Other"/>, as for the balance; Sourcery on fork #652). The reading is within
    /// half a PWM of it (the whole part of gain × error, the firmware's and the one worked out here), a Danfoss
    /// valve's within <see cref="DanfossReadOffPwm"/> more: an extra not twice that is not checked, and the most
    /// taken is that much higher (Sourcery on fork #652). Half the extra or more under the setting is a firmware
    /// that takes it off that side (<see cref="SideCheck.Other"/>; Sourcery on fork #652); one that adds it to the
    /// other side reads as not taken here, and <see cref="SideMinCheckAsync"/> looks there.
    /// </summary>
    internal static (SideCheck Verdict, string Why) JudgeMinExtra(int? minSeen, int min, int extra, bool danfoss)
    {
        if (minSeen is not { } seen)
            return (SideCheck.NotChecked, "too few readings of the module to read it: its data stopped coming, or the wheels moved");
        double off = 0.5 + (danfoss ? DanfossReadOffPwm : 0);
        int more = Math.Abs(extra);
        if (more / 2.0 <= off)
            return (SideCheck.NotChecked, string.Create(Inv,
                $"{more} PWM more is too little for the module's PWM display to show{(danfoss ? " (a Danfoss valve's is in steps of 4)" : "")}"));
        int seenMore = seen - min;
        if (seenMore <= -more / 2.0)
            return (SideCheck.Other, string.Create(Inv, $"that side was driven with a Minimum To Move {-seenMore} under the setting, where the extra adds {more}"));
        if (seenMore < more / 2.0)
            return (SideCheck.NotTaken, "");
        if (seenMore > more * 1.5 + off)
            return (SideCheck.Other, string.Create(Inv, $"that side was driven with a Minimum To Move {seenMore} above the setting, where the extra adds {more}"));
        return (SideCheck.Taken, "");
    }

    /// <summary>
    /// The extra Minimum To Move only: the set point held <see cref="SideCheckDeg"/> off the wheels to
    /// that side at gain <see cref="SideCheckKp"/>, no balance, and the module's PWM read beside the
    /// wheel angle it reports. Gain × error is taken off each PWM, which leaves the Minimum To Move the
    /// module drove that side with (<see cref="SteerTuneMath.MinToMoveSeen"/>): the setting alone, or the
    /// setting and the extra. Before (12-08) the set point followed the wheels half a degree ahead at gain
    /// <see cref="ProbeKp"/> and the PWM alone was judged: with a late valve the wheels moved on towards
    /// it, the module asked less than the setting alone gives, and a module that took the extra was said
    /// not to. Now the PWM asked is under what moves that side, so the wheels stay still, and at gain 2 an
    /// error read a little off changes the reading by nothing. Each reading the module sent counts once,
    /// from <see cref="SideCheckSettleMs"/> after the set point was sent: a module whose data stopped
    /// coming gives no more (Sourcery on fork #652). Not taken there, the same is looked for on the other
    /// side, the set point <see cref="SideCheckOtherSideDeg"/> off the wheels: a firmware that adds the extra to
    /// the other side drives as if it did not know it on this one, and was said to (Sourcery on fork #652).
    /// </summary>
    private async Task<(SideCheck Verdict, string Why)> SideMinCheckAsync(int min, int extra, CancellationToken token)
    {
        int dir = extra > 0 ? +1 : -1;
        bool danfoss = Config.DanfossEnabled;
        await ApplyAsync(SideCheckKp, PwmCap, min, token, 0, extra);
        var own = new List<(double ErrDeg, int Pwm)>();
        int? minSeen;
        int samples;
        try
        {
            (minSeen, samples) = await HoldSideAsync(dir, SideCheckDeg, danfoss, own, token);
        }
        catch
        {
            // Stopped part way: what the hold read until then is kept, as for the balance (Sourcery on fork #652).
            KeepHoldReadingsSoFar("sideCheckMinSeen", "sideCheckSamples", own, SideCheckDeg, min, extra, "that side");
            throw;
        }
        int with = min + Math.Abs(extra);
        var judged = JudgeMinExtra(minSeen, min, extra, danfoss);
        _record?.Value("sideCheckMinExtra", extra).Value("sideCheckMinSeen", minSeen ?? -1)
            .Value("sideCheckMinWithout", min).Value("sideCheckSamples", samples);
        _measured.Add(string.Create(Inv,
            $"left / right check, Minimum To Move {SteerTuneMath.Side(extra)} more: the module drove that side with a Minimum To Move of {Read(minSeen)} ({min} without it, {with} with it){Verdict(judged)}"));
        if (judged.Verdict == SideCheck.NotTaken)
        {
            var other = new List<(double ErrDeg, int Pwm)>();
            int? otherSeen;
            int otherSamples;
            try
            {
                (otherSeen, otherSamples) = await HoldSideAsync(-dir, SideCheckOtherSideDeg, danfoss, other, token);
            }
            catch
            {
                KeepHoldReadingsSoFar("sideCheckMinOtherSideSeen", "sideCheckMinOtherSideSamples", other, SideCheckOtherSideDeg,
                    min, extra, "the " + (dir > 0 ? "left" : "right") + " side");
                throw;
            }
            // The extra on the other side: driven there as it is driven on its own side when taken, or more.
            var there = JudgeMinExtra(otherSeen, min, extra, danfoss);
            bool onTheOtherSide = there.Verdict is SideCheck.Taken || (there.Verdict == SideCheck.Other && otherSeen > min);
            string otherSide = dir > 0 ? "left" : "right";
            _record?.Value("sideCheckMinOtherSideSeen", otherSeen ?? -1).Value("sideCheckMinOtherSideSamples", otherSamples);
            _measured.Add(string.Create(Inv,
                $"left / right check, the same looked for on the {otherSide} side: the module drove it with a Minimum To Move of {Read(otherSeen)} ({min} without it){(onTheOtherSide ? ": the extra is there" : "")}"));
            if (onTheOtherSide)
                judged = (SideCheck.Other, string.Create(Inv,
                    $"the module added it to the {otherSide} side, a Minimum To Move {otherSeen - min} above the setting there"));
        }
        _record?.Value("sideCheckMinVerdict", (int)judged.Verdict);
        if (judged.Verdict != SideCheck.NotChecked)
            _record?.Value("sideCheckMinTaken", judged.Verdict == SideCheck.Taken);
        return judged;

        static string Read(int? v) => v is { } n ? n.ToString(Inv) : "(not read)";
    }

    /// <summary>
    /// A hold of the extra Minimum To Move check stopped part way (<see cref="SideMinCheckAsync"/>): the Minimum To
    /// Move read from the readings until then (-1 with too few) and how many, under the keys a hold that ends
    /// writes, with <c>sideCheckStopped</c>, in the run's record and its measurements.
    /// </summary>
    private void KeepHoldReadingsSoFar(string seenKey, string samplesKey, List<(double ErrDeg, int Pwm)> seen, double deg,
        int min, int extra, string side)
    {
        int? soFar = SteerTuneMath.MinToMoveSeen(seen, SideCheckKp, 2 * deg);
        _record?.Value("sideCheckMinExtra", extra).Value("sideCheckMinWithout", min)
            .Value(seenKey, soFar ?? -1).Value(samplesKey, seen.Count).Value("sideCheckStopped", true);
        _measured.Add(string.Create(Inv,
            $"left / right check, Minimum To Move {SteerTuneMath.Side(extra)} more, stopped part way through the hold on {side}: the module drove it with a Minimum To Move of {(soFar is { } n ? n.ToString(Inv) : "(not read)")} ({seen.Count} readings, {min} without it)"));
    }

    /// <summary>
    /// One hold of the extra Minimum To Move check: the set point <paramref name="deg"/> off the wheels to the side
    /// <paramref name="dir"/> (+ right), the module's PWM read beside the wheel angle it reports, each reading once
    /// from <see cref="SideCheckSettleMs"/> on, into <paramref name="seen"/> as it comes (a hold stopped part way
    /// keeps what it read); the Minimum To Move the module drove with (<see cref="SteerTuneMath.MinToMoveSeen"/>,
    /// null with too few readings) and how many readings.
    /// </summary>
    private async Task<(int? MinSeen, int Samples)> HoldSideAsync(int dir, double deg, bool danfoss,
        List<(double ErrDeg, int Pwm)> seen, CancellationToken token)
    {
        await ArmAsync(token);
        double start = await RestAsync(token);
        double target = start + dir * deg;
        long lastStamp = 0;
        double t0 = NowMs();
        while (NowMs() - t0 < SideCheckMs)
        {
            AutoSteerService?.SetFreeDriveAngle(target);
            var s = await SampleAsync(token);
            if ((s.Angle - start) * dir <= -WrongWayDeg)
                throw new TuneAbort(WrongWayText);
            // From when the module has the set point, each reading once.
            if (s.DataT - t0 >= SideCheckSettleMs && (seen.Count == 0 || s.Stamp != lastStamp))
            {
                seen.Add(((target - s.Angle) * dir, DrivenOf(s.Pwm, danfoss)));
                lastStamp = s.Stamp;
            }
        }
        await RestAsync(token);
        Disarm();
        return (SteerTuneMath.MinToMoveSeen(seen, SideCheckKp, 2 * deg), seen.Count);
    }

    // ============================================================ part 3: Proportional Gain

    private async Task<(int Kp, LevelResult Check, string Note)> FindGainAsync(int min, int max, CancellationToken token)
    {
        var tried = new List<LevelResult>();
        async Task<LevelResult> TryAsync(int kp)
        {
            PhaseDescription = string.Create(Inv, $"Proportional Gain: small turns at {kp}…");
            var r = await RunLevelAsync(kp, max, min, SmallStepDeg, OvershootLimitDeg, token);
            tried.Add(r);
            KeepGain(r, SmallStepDeg);
            _measured.Add(Describe(r, SmallStepDeg));
            return r;
        }
        static bool PastTheTarget(LevelResult r) => r.Bad || r.OvershootDeg > CleanOvershootDeg;

        var first = await TryAsync(GainLadder[0]);
        if (PastTheTarget(first))
        {
            // Already past the target at the bottom of the ladder (a steering that answers
            // late): look below it for a gain that is not.
            foreach (int kp in GainLadderDown)
                if (!PastTheTarget(await TryAsync(kp))) break;
        }
        else
        {
            // Up the ladder until the wheels go past the target, or two levels running are no
            // quicker than the best before them (the wheels already turn at the Max Limit for
            // most of the step: more gain adds nothing).
            foreach (int kp in GainLadder.Skip(1))
            {
                if (PastTheTarget(await TryAsync(kp)))
                    break;
                if (tried.Count >= 3)
                {
                    double before = tried.Take(tried.Count - 2).Min(g => g.SettleSeconds);
                    if (tried[^1].SettleSeconds > before * 0.95 && tried[^2].SettleSeconds > before * 0.95)
                        break;
                }
            }
        }

        string note = "";
        int pick;
        var calm = tried.Where(g => !g.Bad).ToList();
        if (calm.Count > 0)
        {
            // The gains that put the wheels about where they were asked: no further past the
            // target, and no further short of it, than the best gain does (a low gain leaves the
            // wheels short on a side that needs more PWM to move, a high one takes them past).
            // Of those, the lowest that settles about as fast as the best.
            double limit = Math.Max(CleanOvershootDeg, calm.Min(g => g.OffDeg) + 0.1);
            var good = calm.Where(g => g.OffDeg <= limit).ToList();
            double best = good.Min(g => g.SettleSeconds);
            pick = good.Where(g => g.SettleSeconds <= best * 1.15 + 0.03).Min(g => g.Kp);
        }
        else
        {
            pick = tried.Min(g => g.Kp);
            note = string.Create(Inv,
                $"The wheels swing even at Proportional Gain {pick}: the steering answers late, or there is play between the motor and the wheels. Check before using these values.");
        }

        // The check: a pair of larger turns with the values found; one level down while they swing.
        LevelResult check;
        for (int attempt = 0; ; attempt++)
        {
            PhaseDescription = string.Create(Inv, $"Checking: {BigStepDeg:F0}° turns with Proportional Gain {pick}…");
            check = await RunLevelAsync(pick, max, min, BigStepDeg, BigOvershootLimitDeg, token);
            KeepGain(check, BigStepDeg);
            _measured.Add(Describe(check, BigStepDeg));
            int lower = NextLowerGain(pick);
            if (!check.Bad || attempt >= 2 || lower == pick)
                break;
            pick = lower;
        }
        if (check.Bad && note.Length == 0)
            note = string.Create(Inv,
                $"The wheels still go past the target on an {BigStepDeg:F0}° turn at Proportional Gain {pick}. Check for play in the steering before using these values.");
        else if (check.ShortDeg > ShortNoteDeg && note.Length == 0)
            note = _runExtra != 0
                ? string.Create(Inv, $"On one side the wheels stop about {check.ShortDeg:F1}° short of a turn.")
                : string.Create(Inv,
                    $"On one side the wheels stop about {check.ShortDeg:F1}° short of a turn: that side needs more PWM to move than the Minimum To Move, which is set from the other side.");
        return (pick, check, note);
    }

    /// <summary>The PWM a degree of error adds on one side: the gain, cut to that side's share by the balance.</summary>
    private double SideGain(int kp, bool toRight) => kp * SteerTuneMath.SidePct(_runBalance, toRight) / 100.0;

    private void KeepGain(LevelResult r, double stepDeg) =>
        _record?.Row("gains", GainColumns, r.Kp, stepDeg, r.Bad ? 1 : 0, r.SettleSeconds, r.OvershootDeg, r.ShortDeg);

    private static string Describe(LevelResult r, double stepDeg) => string.Create(Inv,
        $"gain {r.Kp}, {stepDeg:F0} deg turns: {(r.Bad ? "swings or too far past" : "calm")}, {r.OvershootDeg:F2} past, {r.ShortDeg:F2} short, settles in {r.SettleSeconds:F2} s");

    internal static int NextLowerGain(int kp)
    {
        int lower = kp;
        foreach (int k in GainLadderDown.Concat(GainLadder))
            if (k < kp && (lower == kp || k > lower)) lower = k;
        return lower;
    }

    /// <summary>
    /// The settings under test, then turns of <paramref name="stepDeg"/> about where the wheels
    /// started: to the left of it (not measured, it only gets them there), to the right, back.
    /// </summary>
    private async Task<LevelResult> RunLevelAsync(int kp, int max, int min, double stepDeg, double overshootLimit, CancellationToken token)
    {
        await ApplyAsync(kp, max, min, token, _runBalance, _runExtra);
        if (!_armed)
            await ArmAsync(token);
        double half = stepDeg / 2;
        double hard = Math.Max(2.0, stepDeg / 2);

        // By the firmware's rule each side stops (its PWM - its Minimum To Move) / its gain short
        // of the target (the gain cut to the side's share by a balance). A turn longer than that
        // has to move the wheels, and wheels at rest further from the target than that are
        // held: a hand on the wheel.
        double shortRight = Math.Max(0, _rightPwm - SteerTuneMath.SideMin(min, _runExtra, true)) / SideGain(kp, true);
        double shortLeft = Math.Max(0, _leftPwm - SteerTuneMath.SideMin(min, _runExtra, false)) / SideGain(kp, false);

        var law = (kp, min, max);
        var (pre, preCut) = await StepAsync(_anchor - half, hard, law, shortRight, shortLeft, token, measured: false);
        if (preCut)
            return new LevelResult(kp, true, StepWindowMs / 1000.0, pre.OvershootDeg, 0);
        var (right, rightCut) = await StepAsync(_anchor + half, hard, law, shortRight, shortLeft, token);
        if (rightCut)
            return new LevelResult(kp, true, StepWindowMs / 1000.0, right.OvershootDeg, 0);
        var (left, leftCut) = await StepAsync(_anchor - half, hard, law, shortRight, shortLeft, token);

        double over = Math.Max(right.OvershootDeg, left.OvershootDeg);
        double shortOf = Math.Max(0, Math.Max(right.FinalErrorDeg, left.FinalErrorDeg));
        bool bad = leftCut || over > overshootLimit || right.Crossings >= 3 || left.Crossings >= 3;
        return new LevelResult(kp, bad, Math.Max(right.SettleSeconds, left.SettleSeconds), over, shortOf);
    }

    /// <summary>
    /// One step of the set point, sampled until the wheels are at rest or <see cref="StepWindowMs"/>.
    /// Wheels that swing across the target, or go <paramref name="hardOvershootDeg"/> past it,
    /// stop the module at once (Cut). <paramref name="shortRightDeg"/> and
    /// <paramref name="shortLeftDeg"/>: how far short of a target each side can stop by itself;
    /// wheels that do not start on a longer turn, or rest further from the target, are held by
    /// something and the test stops. So are wheels that stand still, in this turn or since an
    /// earlier one, while the module asks for clearly more than moves them
    /// (<paramref name="law"/>: the settings under test).
    /// </summary>
    private async Task<(StepResponse Response, bool Cut)> StepAsync(double target, double hardOvershootDeg,
        (int Kp, int Min, int Max) law, double shortRightDeg, double shortLeftDeg, CancellationToken token, bool measured = true)
    {
        int kp = law.Kp;
        double start = CurrentWasAngle;
        double step = Math.Abs(target - start);
        AutoSteerService?.SetFreeDriveAngle(target);
        if (step < 0.5)
        {
            await SampleAsync(token, 200);
            return (new StepResponse(0, 0, 0, 0, true), false);
        }
        int dir = target > start ? 1 : -1;
        double canStopShort = dir > 0 ? shortRightDeg : shortLeftDeg;
        double kpSide = SideGain(kp, dir > 0);
        double mustMove = canStopShort + Math.Max(MustMoveDeg, MustMovePwm / kpSide);
        double held = canStopShort + Math.Max(HeldShortDeg, HeldShortPwm / kpSide);
        double startBy = StepStartBySeconds();
        double startedAt = double.NaN;
        double t0 = NowMs();
        var samples = new List<(double T, double Moved)>();
        while (true)
        {
            var s = await SampleAsync(token);
            double t = (s.T - t0) / 1000.0, moved = (s.Angle - start) * dir;
            samples.Add((t, moved));
            if (moved <= -WrongWayDeg)
                throw new TuneAbort(WrongWayText);
            // The module asking for clearly more than moves this side, and the wheels still for
            // longer than they take to start: held. This clock runs on from turn to turn, so a
            // hand that stops the wheels near the end of one turn is not pushed for the next.
            double errNow = target - s.Angle;
            bool pushing = SteerTuneMath.ModulePwm(errNow, law.Kp, law.Min, law.Max, WidestLowHighDeg, _runBalance, _runExtra)
                           >= (errNow > 0 ? _rightPwm : _leftPwm) + HeldShortPwm;
            if (!pushing || double.IsNaN(_pushSinceMs) || Math.Abs(s.Angle - _pushAngle) > 0.35)
            {
                _pushSinceMs = pushing ? s.T : double.NaN;
                _pushAngle = s.Angle;
            }
            else if (s.T - _pushSinceMs >= (startBy + 0.2) * 1000)
                throw new TuneAbort(StuckText);
            // A turn longer than the wheels can stop short of asks for more PWM than moved this
            // side before: wheels that do not start, or that rest well short of where this gain
            // can take them, are held. (A shorter turn may not move a stiff side at all: that is
            // a poor gain, not a hand, and the level's result says so.)
            double most = samples.Max(x => Math.Abs(x.Moved));
            if (double.IsNaN(startedAt) && most >= 0.3)
                startedAt = t;
            if (t >= startBy && step > mustMove && double.IsNaN(startedAt))
                throw new TuneAbort(StuckText);
            // (At rest since they started, not before: a steering that answers late stands
            // still for its dead time first.)
            if (t - startedAt >= StallSeconds + 0.1 && step - moved > held && AtRest(samples, StallSeconds + 0.1))
                throw new TuneAbort(StuckText);
            if (moved - step > hardOvershootDeg || SteerTuneMath.Crossings(samples, step) >= 3)
            {
                Disarm();
                await CoastAsync(token);
                return (SteerTuneMath.StepResponse(samples, step), true);
            }
            if (t * 1000 >= StepWindowMs)
                break;
            // (A turn that only gets the wheels there is not waited for longer than they take to start.)
            if (AtRest(samples, 0.3) && (moved >= 0.8 * step || t >= startBy + (measured ? 0.5 : 0)))
                break;
        }
        return (SteerTuneMath.StepResponse(samples, step), false);
    }

    /// <summary>
    /// By when the wheels must have started after a turn of the set point: twice the time they
    /// took to start in the Max Limit runs (a turn asks for less PWM than those) plus 0.3 s.
    /// </summary>
    private double StepStartBySeconds() => _reactionMs.Count == 0
        ? StepStartSeconds
        : Math.Clamp(2 * SteerTuneMath.Median(_reactionMs) / 1000.0 + 0.3, StepStartMinSeconds, StepStartMaxSeconds);

    /// <summary>The wheels moved less than 0.35° over the last <paramref name="seconds"/>.</summary>
    private static bool AtRest(List<(double T, double Moved)> samples, double seconds)
    {
        double now = samples[^1].T;
        if (now < seconds) return false;
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = samples.Count - 1; i >= 0 && samples[i].T >= now - seconds; i--)
        {
            lo = Math.Min(lo, samples[i].Moved);
            hi = Math.Max(hi, samples[i].Moved);
        }
        return hi - lo <= 0.35;
    }

    /// <summary>Back to where the wheels started, with the values found (they are known to be calm), then the module off.</summary>
    private async Task CentreAsync(CancellationToken token)
    {
        PhaseDescription = "Putting the wheels back where they were…";
        if (!_armed)
            await ArmAsync(token);
        int startByLoops = (int)Math.Ceiling(StepStartBySeconds() * 1000 / 50);
        var seen = new List<double> { CurrentWasAngle };
        AutoSteerService?.SetFreeDriveAngle(_anchor);
        for (int waited = 0; waited < 2500; waited += 50)
        {
            var s = await SampleAsync(token, 50);
            if (Math.Abs(s.Angle - _anchor) <= 1.0)
                break;
            // Wheels that do not come, or no longer come, are held: let go, the values are found already.
            seen.Add(s.Angle);
            if (seen.Count > startByLoops && Math.Abs(s.Angle - seen[seen.Count - 1 - startByLoops]) < 0.2)
                break;
        }
        Disarm();
    }

    // ============================================================ the pieces every part uses

    private async Task WaitAsync(int ms, CancellationToken token)
    {
        await DelayFunc(ms, token);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Free Drive on, holding the wheels where they are; throws when the module does not arm.
    /// Arming takes half a second or more with the module only holding the wheels: wheels that
    /// move <see cref="HoldDriftDeg"/> in that time are running away (the motor direction is
    /// wrong, so holding drives them off), and the control loop lets the module go at once.
    /// </summary>
    private async Task ArmAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _pushSinceMs = double.NaN;
        _holdAt = CurrentWasAngle;
        _holdTripped = false;
        _holdWatch = true;
        bool armed;
        try
        {
            armed = await BeginFreeDriveAsync(token);
        }
        catch (OperationCanceledException) when (_holdTripped)
        {
            throw new TuneAbort(HoldMovedText);
        }
        finally
        {
            _holdWatch = false;
        }
        if (_holdTripped)
            throw new TuneAbort(HoldMovedText);
        if (!armed)
            throw new TuneAbort(NotArmedText);
        token.ThrowIfCancellationRequested();
        _stopLatched = false;
        _armed = true;
    }

    /// <summary>Module off now (PGN 254 status 0): the motor stops driving at once.</summary>
    private void Disarm()
    {
        bool was = _armed;
        _armed = false;
        if (was || AutoSteerService?.IsInFreeDriveMode == true)
            ReleaseFreeDrive();
    }

    /// <summary>
    /// The three settings of the module's loop and the left / right values (0: both sides alike,
    /// as every measurement runs), then the time they take to reach it.
    /// </summary>
    private async Task ApplyAsync(int kp, int maxPwm, int minPwm, CancellationToken token, int balance = 0, int extra = 0)
    {
        token.ThrowIfCancellationRequested();
        var a = Config;
        bool changed = a.ProportionalGain != kp || a.MaxPwm != maxPwm || a.MinPwm != minPwm
            || a.SideBalance != balance || a.SideMinExtra != extra;
        a.ProportionalGain = kp;
        a.MaxPwm = maxPwm;
        a.MinPwm = minPwm;
        a.SideBalance = balance;
        a.SideMinExtra = extra;
        if (!changed)
            return;
        SettingsWrites++;
        await WaitAsync(SettingsSettleMs, token);
    }

    /// <summary>
    /// Wait one sample, read the module, and stop the test when anything is not as it must be:
    /// the module no longer steering (switch, kickout), the wheels outside their window, the
    /// tractor too fast.
    /// </summary>
    private async Task<Sample> SampleAsync(CancellationToken token, int ms = SampleMs)
    {
        await WaitAsync(ms, token);
        var (d, stamp, ageMs) = ReadModule();
        LiveSteerAngle = Math.Round(d.ActualSteerAngle, 1);
        if (_armed && (_stopLatched || d.SteerSwitchActive))
            throw new TuneAbort(ModuleStoppedText);
        if (Math.Abs(d.ActualSteerAngle - _anchor) > WindowDeg)
            throw new TuneAbort(string.Create(Inv,
                $"The wheels went more than {WindowDeg:F0}° from where they started, so the test stopped. Check the wheel angle sensor and the motor direction; a valve that goes on turning long after it is let go does this too."));
        if (_speedKmh > MaxTestSpeedKmh)
            throw new TuneAbort("Too fast for this test, so it stopped: keep to walking pace.");
        double now = NowMs();
        return new Sample(now, d.ActualSteerAngle, d.PwmDisplay, stamp, now - ageMs);
    }

    private long _unknownArrivals;

    /// <summary>
    /// The module's last PGN 253 with a stamp of its own and its age (ms), read as one from the service
    /// (<see cref="IAutoSteerService.LastSteerReading"/>): the data and its time read one after the other paired
    /// one reading's PWM with the next one's stamp when a PGN 253 came between them, and that PWM was counted as
    /// the next reading (Sourcery on fork #652). When it is not known when the data came (no module data yet, a
    /// service that does not say), each look is taken as a new reading, just come, as before the left / right
    /// check counted readings. The tests give the data and its stamp themselves (<see cref="ReadModuleData"/>,
    /// <see cref="ReadModuleArrival"/>).
    /// </summary>
    internal (SteerModuleData Data, long Stamp, double AgeMs) ReadModule()
    {
        var service = AutoSteerService;
        if (ReadModuleData != null || ReadModuleArrival != null || service == null)
        {
            var data = CurrentModuleData;
            return ReadModuleArrival?.Invoke() is { } known
                ? (data, known.Stamp, known.AgeMs)
                : (data, long.MinValue + ++_unknownArrivals, 0);
        }
        // Its age by the monotonic clock it was stamped with when it came off its socket: by the time of day, a
        // clock set back after it came made an old reading look just come, and it was counted after the set
        // point (Sourcery on fork #652).
        var (d, at, received) = service.LastSteerReading;
        return at == DateTime.MinValue || received == long.MinValue
            ? (d, long.MinValue + ++_unknownArrivals, 0)
            : (d, received, Math.Max(0, Stopwatch.GetElapsedTime(received).TotalMilliseconds));
    }

    /// <summary>
    /// A PWM the module reported as the drive (PGN 253): a Danfoss valve's display is 128 + the drive / 4, the
    /// drive within <see cref="DanfossReadOffPwm"/> of it.
    /// </summary>
    private static int DrivenOf(int display, bool danfoss) => danfoss ? Math.Abs(display - 128) * 4 : display;

    // ============================================================ lifecycle

    protected override void OnEntering()
    {
        Stage = TuneStage.Idle;
        PhaseDescription = "";
        PhaseResult = "";
        SubscribeToSwitchGate();
        if (AutoSteerService != null)
            AutoSteerService.StateUpdated += OnStateUpdated;
    }

    protected override void OnLeaving()
    {
        // Cancel a running part and make sure Free Drive is off; its own clean-up puts the
        // operator's values back. Values found and not taken are dropped.
        StopFreeDriveTest();
        PutOperatorValuesBack();
        UnsubscribeFromSwitchGate();
        if (AutoSteerService != null)
            AutoSteerService.StateUpdated -= OnStateUpdated;
        if (Stage is TuneStage.StopChecked or TuneStage.Result)
            Stage = TuneStage.Idle;
    }

    private void OnStateUpdated(object? sender, VehicleStateSnapshot snapshot)
    {
        // Control-loop thread, 100 Hz: a kickout with a steer switch lasts one module loop
        // (25 ms) and would slip between two samples, so it is latched here.
        if (AutoSteerService == null)
            return;
        var d = CurrentModuleData;
        if (_armed && d.SteerSwitchActive)
            _stopLatched = true;
        if (_holdWatch && Math.Abs(d.ActualSteerAngle - _holdAt) > HoldDriftDeg)
        {
            // Module off from here, not a sample later: the wheels are running.
            _holdWatch = false;
            _holdTripped = true;
            StopFreeDriveTest();
        }
        _speedKmh = snapshot.SpeedKmh;
        if (!IsMeasuring)
            LiveSteerAngle = Math.Round(d.ActualSteerAngle, 1);
    }
}
