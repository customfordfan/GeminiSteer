// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.ViewModels.Wizards.SteerWizard;

/// <summary>
/// Roll/IMU calibration: inversion and zero offset. Fork only: with no level ground the zero is found by turning the
/// tractor round on the rear wheels' marks (<see cref="RollTurn"/>, <see cref="TractorRollTurnZeroService"/>).
/// </summary>
public class RollCalibrationStepViewModel : WizardStepViewModel
{
    private readonly IConfigurationService _configService;
    private readonly IAutoSteerService? _autoSteerService;
    private HardwareInstalledStepViewModel? _hardwareStep;

    public override string Title => "Roll Calibration";

    public override bool ShouldSkip => _hardwareStep?.HardwareLevel == 0;

    public void SetHardwareStep(HardwareInstalledStepViewModel step) => _hardwareStep = step;

    public override string Description =>
        "1. Tilt your vehicle slightly to the RIGHT\n" +
        "2. The gauge should move to the RIGHT (positive)\n" +
        "3. If it moves LEFT (negative), enable 'Invert Roll'\n" +
        "4. Park on LEVEL GROUND\n" +
        "5. Press 'Zero Roll' to calibrate the zero position\n" +
        "No level ground? 'Zero by turning round' measures it standing one way, then turned round with the rear wheels on the same marks (RTK fixed, a dual receiver)";

    public override bool CanSkip => true;

    private bool _isRollInvert;
    public bool IsRollInvert
    {
        get => _isRollInvert;
        set
        {
            // Push the new value into the store immediately so the next
            // NMEA parse uses it. NmeaParserServiceFast post-processes
            // roll with `if (IsRollInvert) roll = -roll; roll -= RollZero;`
            // — without the live store-write, the gauge keeps showing
            // raw uncalibrated roll until the operator advances past
            // the step and OnLeaving fires.
            if (SetProperty(ref _isRollInvert, value))
                _configService.Store.Ahrs.IsRollInvert = value;
        }
    }

    private double _rollZero;
    [SettingOf(typeof(AhrsConfig), nameof(AhrsConfig.RollZero))]
    public double RollZero
    {
        get => _rollZero;
        set
        {
            // Same live-feedback push as IsRollInvert. The Zero Roll
            // button captures LiveRoll into this setter; the next NMEA
            // parse subtracts it from raw roll so the gauge centres.
            if (SetProperty(ref _rollZero, value))
                _configService.Store.Ahrs.RollZero = value;
        }
    }

    private double _liveRoll;
    /// <summary>Live roll angle from IMU.</summary>
    public double LiveRoll
    {
        get => _liveRoll;
        set => SetProperty(ref _liveRoll, value);
    }

    /// <summary>Zero Roll was pressed in this wizard (the Finish page lists the tests not run).</summary>
    public bool ZeroDone => TouchedInWizard(nameof(RollZero));

    private bool _hasLiveData;
    public bool HasLiveData
    {
        get => _hasLiveData;
        set => SetProperty(ref _hasLiveData, value);
    }

    public ICommand ZeroRollCommand { get; }

    /// <summary>The tractor's roll zero by turning round (fork only), given by the backend as the wizard opens (before this
    /// step is shown); null: the step has only Zero Roll.</summary>
    public TractorRollTurnZeroService? RollTurn { get; set; }

    /// <summary>What the step's turn-round card shows; null without <see cref="RollTurn"/>.</summary>
    public TractorRollTurnView? TurnView => RollTurn?.View;

    /// <summary>Zero by turning round: the first way measured from now.</summary>
    public ICommand TurnRoundStartCommand { get; }
    /// <summary>Turned round with the rear wheels on the same marks: the second way measured from now.</summary>
    public ICommand TurnRoundSecondCommand { get; }
    /// <summary>Stops the zero by turning round.</summary>
    public ICommand TurnRoundCancelCommand { get; }

    /// <summary>What the last press of Zero Roll did, or why it did nothing, for the operator.</summary>
    public string TestResult
    {
        get => _testResult;
        private set => SetProperty(ref _testResult, value);
    }
    private string _testResult = "";

    /// <summary>After a zero, presses are ignored until the roll reads level again (or this long).</summary>
    public static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(1.5);
    /// <summary>A roll this large is more likely a slope than a crooked IMU: it needs a second press.</summary>
    public const double ConfirmDeg = 5;
    /// <summary>How long the second press has to come.</summary>
    public static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(15);

    private DateTime _zeroSentUtc;
    private bool _zeroPending;
    // The last state update that carried a roll since the step was shown: its roll and that roll as sent, put in whole
    // by the readings' thread, read whole by the host loop. Zero Roll without the turn-round service adds it only when it
    // was calibrated with the roll zero and Invert roll in force at the press (CalibratedWith): a roll read with the
    // settings before a change (any cause: this step, Zero Now, a zero kept by turning round, a profile loaded) is not
    // added, a state made before the change and handed over after it neither (Sourcery on fork #674: a count reset by the
    // change and set again by that state let its old roll in). The newest state is kept: the AutoSteer service makes
    // them on the GPS thread and on the PGN 253 receive threads, so one made first can be handed over after a later one,
    // and it is left out by its number (KeepRoll; Sourcery on fork #674). A newer state that carried no roll is kept too,
    // as none (NaN), and a reading is taken only within RollFreshMs of when it came (AtMs, TickClock): one kept from before
    // the GPS and the IMU went silent was added at any later press (Sourcery's nineteenth review on fork #674). When it came
    // is when its roll was measured, the state's age of it taken off (VehicleStateSnapshot.RollAgeMs): a state made with
    // the GPS silent carries a roll up to a second old, which was then taken for a second more (its twenty-first).
    private sealed record RollReading(double Roll, double Sent, long Number, long AtMs);
    private RollReading? _lastRoll;

    /// <summary>How long a roll read stays the tractor's for Zero Roll without the turn-round service: a second, as the
    /// AutoSteer service ages a roll (fork).</summary>
    public const long RollFreshMs = 1000;

    /// <summary>The monotonic clock a roll read is aged on; tests set it (fork).</summary>
    internal Func<long> TickClock { get; set; } = () => Environment.TickCount64;
    private DateTime _confirmUtc;
    private double _confirmRoll;

    /// <summary>The clock the timing above runs on; tests set it.</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public RollCalibrationStepViewModel(IConfigurationService configService,
        IAutoSteerService? autoSteerService = null)
    {
        _configService = configService;
        _autoSteerService = autoSteerService;

        ZeroRollCommand = new RelayCommand(ZeroRoll);
        TurnRoundStartCommand = new RelayCommand(() => { if (RollTurn != null) TestResult = RollTurn.Begin(); });
        TurnRoundSecondCommand = new RelayCommand(() => { if (RollTurn?.Second() is { } say) TestResult = say; });
        TurnRoundCancelCommand = new RelayCommand(() => RollTurn?.Cancel());
    }

    // What the zero by turning round came to (host loop): a zero kept is this step's zero, as Zero Roll's is (the service
    // has written it to the live setting already), and saved with the others when the wizard ends.
    private void OnTurnEnded(TractorRollTurnEnded e)
    {
        if (e.News.End == RollTurnEnd.Kept)
        {
            // a zero the same as the one before is still this step's zero done (the Finish page's tests run): set to the
            // same value, the property says nothing and the step did not count it (Sourcery on fork #656)
            if (RollZero == e.News.ZeroDeg) OnPropertyChanged(nameof(RollZero));
            else RollZero = e.News.ZeroDeg;
            _zeroPending = true;   // the next Zero Roll waits for the gauge to read the new zero
            _zeroSentUtc = Clock();
        }
        TestResult = e.Say;
    }

    // Tools › Roll Correction's Zero Roll or Vehicle › Roll's Zero Now set a zero while this step is shown (host loop): it
    // is this step's zero too, or leaving the step wrote the step's older one back over it (Sourcery on fork #674).
    private void OnZeroNowSet(double zero)
    {
        if (RollZero == zero) OnPropertyChanged(nameof(RollZero));
        else RollZero = zero;
        _zeroPending = true;   // the next Zero Roll waits for the gauge to read the new zero
        _zeroSentUtc = Clock();
        TestResult = "Level set by Zero Now: the roll now reads 0° here.";
    }

    private void ZeroRoll()
    {
        var now = Clock();
        // a zero by turning round found by its last fix and not yet told is told first, as the operator's last word
        bool kept = false;
        bool told = RollTurn?.Deliver(out kept) == true;
        // its end would put its own zero over this one; said also after its first way was just told, before what that
        // way says to do next (Sourcery on fork #674: Zero Roll did nothing and said nothing then)
        if (RollTurn?.UnderWay == true)
        {
            const string underWay = "Zero by turning round is under way: Cancel it first.";
            TestResult = told ? underWay + "\n" + TestResult : underWay;
            return;
        }
        if (kept) return;   // a zero kept by turning round, told by its own words: not put over
        // a refusal or a stop told just now keeps no zero: this press is answered, with what the run said under it
        // (Sourcery on fork #674: the press was dropped then)
        string? runSaid = told ? TestResult : null;
        ZeroLevel(now);
        if (runSaid != null) TestResult = TestResult + "\n" + runSaid;
    }

    // Zero Roll itself, the ground under the tractor taken as level (host loop): what it says is the step's TestResult.
    // Fork: with the turn-round service (every head's), the level is the roll the fixes carried as sent in the last second
    // (TractorRollTurnZeroService.TryLevelRoll) and the zero is worked out from it, so a second press, a roll the gauge read
    // with the settings before a change or a GPS gone silent never adds a roll twice or an old one (Sourcery on fork #674);
    // without it (a rig's own backend), official's: the roll the gauge shows added to the zero, after the waits below.
    private void ZeroLevel(DateTime now)
    {
        double roll;
        double sent = double.NaN;
        int readings = 0;
        if (RollTurn != null)
        {
            if (!RollTurn.TryLevelRoll(out sent, out readings))
            {
                TestResult = "No roll heard from the GPS or the IMU in the last second.";
                return;
            }
            var ahrs = _configService.Store.Ahrs;
            roll = TractorRollTurnZeroService.LevelZero(sent, ahrs.IsRollInvert) - ahrs.RollZero;   // as it reads now
        }
        else
        {
            if (!HasLiveData)
            {
                TestResult = "No roll reading yet: the IMU is not reporting.";
                return;
            }
            // A second press before the parser applies the new zero would add the same roll again; so would a roll read
            // with a zero or Invert roll set by anything else since, or before the step was shown (fork, Sourcery on fork
            // #674). With no AutoSteer service to hear the readings from (a test's step) the gauge's LiveRoll is all there is.
            var reading = Volatile.Read(ref _lastRoll);
            if (_autoSteerService != null
                && (reading == null || double.IsNaN(reading.Sent) || TickClock() - reading.AtMs > RollFreshMs))
            {   // a fix with no roll in it reads 0° and is not one (Sourcery on fork #674), nor a roll a second old
                TestResult = "No roll heard from the GPS or the IMU in the last second.";
                return;
            }
            if (_autoSteerService != null && !CalibratedWith(reading!, _configService.Store.Ahrs))
            {
                TestResult = "No roll read yet with the roll zero as it is: wait a moment for the GPS or the IMU, then press again.";
                return;
            }
            if (_zeroPending && now - _zeroSentUtc < SettleWindow)
            {
                TestResult = "Zeroing: wait for the roll to read 0° before pressing again.";
                return;
            }
            _zeroPending = false;
            roll = _autoSteerService != null ? reading!.Roll : LiveRoll;
        }
        // Level ground rarely reads this much: say what it reads and take it only on a second press.
        if (Math.Abs(roll) > ConfirmDeg
            && !(now - _confirmUtc <= ConfirmWindow && Math.Abs(roll - _confirmRoll) < WasCalibrationStepViewModel.ConfirmMatchDeg))
        {
            _confirmUtc = now;
            _confirmRoll = roll;
            TestResult = string.Create(CultureInfo.InvariantCulture,
                $"The roll reads {roll:F1}°. Is the ground level? Press Zero Roll again within {ConfirmWindow.TotalSeconds:F0} s to take this as level.");
            return;
        }
        _confirmUtc = default;

        // LiveRoll is the *post-calibration* angle: the NMEA parser
        // already applies IsRollInvert and subtracts the current
        // RollZero before publishing. Replacing the offset would
        // throw away the prior calibration on a second press —
        // matches the WAS Zero accumulator bug (#385 F/G). The
        // invert sign is already baked in upstream, so the Zero
        // formula here is plain addition.
        double before = _configService.Store.Ahrs.RollZero;
        double zero = RollTurn != null ? TractorRollTurnZeroService.LevelZero(sent, _configService.Store.Ahrs.IsRollInvert)
            : before + roll;
        // A zero no setting takes (an IMU mounted on its side) is refused by the store (#1098): say so here.
        if (SettingRules.For(typeof(AhrsConfig), nameof(AhrsConfig.RollZero)) is { } rule
            && SettingRules.Why(rule, zero) is { } why)
        {
            TestResult = why + ". Check that the IMU is mounted level.";
            return;
        }
        RollZero = zero;
        var record = new CalibrationRecord(CalibrationKinds.RollZero, CalibrationOutcomes.Set,
                string.Create(CultureInfo.InvariantCulture, $"Level set: the roll read {roll:F2}°, Roll zero {before:F2} -> {RollZero:F2}."))
            .Value("rollReadDeg", roll)
            .Value("rollZeroBefore", before)
            .Value("rollZero", RollZero)
            .Value("invertRoll", _configService.Store.Ahrs.IsRollInvert);
        if (RollTurn != null) record.Value("rollSentDeg", sent).Value("readings", readings);
        _configService.Store.Calibrations.Add(record);
        _zeroPending = true;
        _zeroSentUtc = now;
        TestResult = "Level set: the roll now reads 0° here.";
    }

    protected override void OnEntering()
    {
        var ahrs = _configService.Store.Ahrs;
        IsRollInvert = ahrs.IsRollInvert;
        RollZero = ahrs.RollZero;
        TestResult = "";
        _zeroPending = false;
        _confirmUtc = default;
        // a roll read before the step was shown again is not taken (fork, Sourcery on fork #674)
        Volatile.Write(ref _lastRoll, null);
        _ahrsWatched = ahrs;
        ahrs.PropertyChanged += OnAhrsChanged;

        if (_autoSteerService != null)
            _autoSteerService.StateUpdated += OnStateUpdated;
        if (RollTurn != null)
        {
            RollTurn.Ended += OnTurnEnded;
            RollTurn.ZeroNowSet += OnZeroNowSet;
            RollTurn.Watch(true);
        }
    }

    protected override void OnLeaving()
    {
        if (_autoSteerService != null)
            _autoSteerService.StateUpdated -= OnStateUpdated;
        if (_ahrsWatched != null)
        {
            _ahrsWatched.PropertyChanged -= OnAhrsChanged;
            _ahrsWatched = null;
        }
        if (RollTurn != null)
        {   // stops a run, a zero found before it taken first (into RollZero, written back below)
            RollTurn.Watch(false);
            RollTurn.Ended -= OnTurnEnded;
            RollTurn.ZeroNowSet -= OnZeroNowSet;
        }

        var ahrs = _configService.Store.Ahrs;
        if (Touched(nameof(IsRollInvert))) ahrs.IsRollInvert = IsRollInvert;
        if (Touched(nameof(RollZero))) ahrs.RollZero = RollZero;
    }

    // The roll zero or Invert roll set in the settings by anything but this step while it is shown (Zero Roll / Zero Now
    // with or without the turn-round service, a profile loaded, a screen's config.set): the step's copy follows, so leaving
    // the step never writes its older value back over it (Sourcery on fork #674: a backend without the service set the
    // zero with no ZeroNowSet, and the step's touched zero was written back). Not marked touched: it is not this step's
    // own (Zero Now's is, by ZeroNowSet). On the thread that set it, the host loop's.
    private AhrsConfig? _ahrsWatched;

    private void OnAhrsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not AhrsConfig ahrs) return;
        if (e.PropertyName == nameof(AhrsConfig.RollZero) && !ahrs.RollZero.Equals(_rollZero))
            SetUntouched(() => RollZero = ahrs.RollZero);
        else if (e.PropertyName == nameof(AhrsConfig.IsRollInvert) && ahrs.IsRollInvert != _isRollInvert)
            SetUntouched(() => IsRollInvert = ahrs.IsRollInvert);
    }

    private void OnStateUpdated(object? sender, VehicleStateSnapshot snapshot)
    {
        LiveRoll = Math.Round(snapshot.Roll, 2);
        HasLiveData = true;
        // only a roll read is one (fork): a fix that carried none reads 0° (Sourcery on fork #674), and is kept as none
        long at = TickClock();
        KeepRoll(snapshot.RollRead
            ? new RollReading(snapshot.Roll, snapshot.RollSent, snapshot.Number, at - Math.Max(0, snapshot.RollAgeMs))
            : new RollReading(double.NaN, double.NaN, snapshot.Number, at));
        // The new zero is applied: the next press is a new zero, not a repeat.
        if (_zeroPending && Math.Abs(snapshot.Roll) < 0.3)
            _zeroPending = false;
    }

    // Keeps a reading unless the one kept was made after it (a state not numbered, 0, is taken as it comes). The readings'
    // threads can hand theirs over at the same time, so the one kept is swapped only for the one it was compared with.
    private void KeepRoll(RollReading reading)
    {
        while (true)
        {
            var kept = Volatile.Read(ref _lastRoll);
            if (kept != null && reading.Number != 0 && reading.Number <= kept.Number) return;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _lastRoll, reading, kept), kept)) return;
        }
    }

    // Whether a roll was calibrated with these settings: the parser's (invert ? -sent : sent) - zero gives it from the
    // roll as sent (NmeaParserServiceFast.ApplyAhrsRollCalibration). One whose roll as sent is not known is not.
    private static bool CalibratedWith(RollReading r, AhrsConfig ahrs) =>
        !double.IsNaN(r.Sent) && Math.Abs((ahrs.IsRollInvert ? -r.Sent : r.Sent) - ahrs.RollZero - r.Roll) < 1e-9;

    public override Task<bool> ValidateAsync()
    {
        ClearValidation();
        return Task.FromResult(true);
    }
}
