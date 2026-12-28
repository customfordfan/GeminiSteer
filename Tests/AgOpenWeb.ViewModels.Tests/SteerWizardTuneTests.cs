// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.ViewModels.Wizards.SteerWizard;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The steer wizard's wheel tuning step against <see cref="FakeSteering"/>: a hydraulic valve,
/// a Keya on the steering wheel and a motor, each with its own break-away, speed, delay and
/// play. The values it finds must fit the steering it measured, the operator's own values
/// must be back whenever a run ends without Use these values, and everything that can go wrong
/// in the cab (switch off, hands on the wheel, motor the wrong way, Stop) must stop the wheels.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class SteerWizardTuneTests
{
    private ConfigurationStore _store = null!;
    private IConfigurationService _configService = null!;
    private IAutoSteerService _autoSteer = null!;
    private FakeSteering _fake = null!;
    /// <summary>What the step wrote to the log, a line an entry.</summary>
    private List<string> _log = null!;

    [SetUp]
    public void SetUp()
    {
        _log = new List<string>();
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);
        _configService = Substitute.For<IConfigurationService>();
        _configService.Store.Returns(_store);
        _fake = new FakeSteering(_store.AutoSteer);
        _autoSteer = Substitute.For<IAutoSteerService>();
        _autoSteer.When(x => x.EnableFreeDrive()).Do(_ => _fake.EnableFreeDrive());
        _autoSteer.When(x => x.DisableFreeDrive()).Do(_ => _fake.DisableFreeDrive());
        _autoSteer.When(x => x.SetFreeDriveAngle(Arg.Any<double>())).Do(c => _fake.SetFreeDriveAngle(c.Arg<double>()));
        _autoSteer.IsInFreeDriveMode.Returns(_ => _fake.FreeDriveOn);
        // The operator's values before the run, and a steer switch for the stop check.
        _store.AutoSteer.ProportionalGain = 50;
        _store.AutoSteer.MaxPwm = 180;
        _store.AutoSteer.MinPwm = 25;
        _store.AutoSteer.ExternalEnable = 1;
    }

    private TuneSteeringStepViewModel CreateStep()
    {
        var step = new TuneSteeringStepViewModel(_configService, new InlineUiDispatcher(), _autoSteer)
        {
            // As Task.Delay with a token: a cancelled test goes no further.
            DelayFunc = (ms, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                _fake.Advance(ms);
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            NowMs = () => _fake.NowMs,
            ReadModuleData = _fake.Read,
            Log = line => _log.Add(line),
        };
        return step;
    }

    /// <summary>The careful operator: switch off for the stop check, on again, Continue.</summary>
    private async Task RunAsync(TuneSteeringStepViewModel step)
    {
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.StartsWith("Stop check: switch", StringComparison.Ordinal)) f.SwitchOn = false; };
        await step.RunStopCheckAsync();
        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        _fake.Script = null;
        _fake.SwitchOn = true;
        _fake.WatchFrom = _fake.Angle;
        await step.RunTuningAsync();
    }

    /// <summary>With the values found in the module, an 8° step: how far past the target, and how long.</summary>
    private (double Overshoot, double SettleSeconds) StepWithFoundValues(TuneSteeringStepViewModel step, double stepDeg = 8)
    {
        _store.AutoSteer.ProportionalGain = step.FoundKp;
        _store.AutoSteer.MaxPwm = step.FoundMaxPwm;
        _store.AutoSteer.MinPwm = step.FoundMinPwm;
        _fake.EnableFreeDrive();
        _fake.SetFreeDriveAngle(_fake.Angle);
        _fake.Advance(600);
        double start = _fake.Angle, target = start + stepDeg, peak = start, settledAt = 0;
        _fake.SetFreeDriveAngle(target);
        for (int t = 0; t < 4000; t += 5)
        {
            _fake.Advance(5);
            peak = Math.Max(peak, _fake.Angle);
            if (Math.Abs(_fake.Angle - target) > 0.5) settledAt = t + 5;
        }
        _fake.DisableFreeDrive();
        return (Math.Max(0, peak - target), settledAt / 1000.0);
    }

    /// <summary>
    /// With the values found in the module (the left / right ones too), the wheels driven hard each
    /// way from where they are: their speed to the right and to the left, degrees per second.
    /// </summary>
    private (double Right, double Left) SpeedsWithFoundValues(TuneSteeringStepViewModel step)
    {
        _store.AutoSteer.ProportionalGain = 200;
        _store.AutoSteer.MaxPwm = step.FoundMaxPwm;
        _store.AutoSteer.MinPwm = step.FoundMinPwm;
        _store.AutoSteer.SideBalance = step.FoundSideBalance;
        _store.AutoSteer.SideMinExtra = step.FoundSideMinExtra;
        double Run(int dir)
        {
            _fake.EnableFreeDrive();
            _fake.SetFreeDriveAngle(_fake.Angle);
            _fake.Advance(600);
            double start = _fake.Angle;
            _fake.SetFreeDriveAngle(start + dir * 30);
            _fake.Advance(400);   // up to speed
            double from = _fake.Angle;
            _fake.Advance(300);
            double speed = Math.Abs(_fake.Angle - from) / 0.3;
            _fake.SetFreeDriveAngle(start);
            _fake.Advance(2500);
            _fake.DisableFreeDrive();
            return speed;
        }
        return (Run(+1), Run(-1));
    }

    /// <summary>With the values found, a turn of <paramref name="stepDeg"/> (+ right): how far short of it the wheels rest.</summary>
    private double ShortOfTurnWithFoundValues(TuneSteeringStepViewModel step, double stepDeg)
    {
        _store.AutoSteer.ProportionalGain = step.FoundKp;
        _store.AutoSteer.MaxPwm = step.FoundMaxPwm;
        _store.AutoSteer.MinPwm = step.FoundMinPwm;
        _store.AutoSteer.SideBalance = step.FoundSideBalance;
        _store.AutoSteer.SideMinExtra = step.FoundSideMinExtra;
        _fake.EnableFreeDrive();
        _fake.SetFreeDriveAngle(_fake.Angle);
        _fake.Advance(600);
        double target = _fake.Angle + stepDeg;
        _fake.SetFreeDriveAngle(target);
        _fake.Advance(3000);
        _fake.DisableFreeDrive();
        return (target - _fake.Angle) * Math.Sign(stepDeg);
    }

    // ------------------------------------------------------------ three kinds of steering

    [Test]
    public async Task Hydraulic_valve_values_fit_the_valve()
    {
        // A proportional valve: opens at PWM 62, 0.3°/s per PWM above it, answers 120 ms late.
        _fake.BreakawayRight = _fake.BreakawayLeft = 62;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.DeadTimeMs = 120;
        _fake.LagMs = 60;
        _fake.LowHighDeg = 1.5;
        _fake.NoiseDeg = 0.03;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.MinRightPwm, Is.InRange(60, 66), "first movement, right");
        Assert.That(step.MinLeftPwm, Is.InRange(60, 66), "first movement, left");
        Assert.That(step.FoundMinPwm, Is.InRange(55, 62), "just under the PWM that opens the valve");
        // 25°/s needs 62 + 25 / 0.3 = 145.
        Assert.That(step.FoundMaxPwm, Is.InRange(130, 160), "Max Limit for 25°/s");
        Assert.That((step.FoundSideBalance, step.FoundSideMinExtra), Is.EqualTo((0, 0)), "both sides alike: nothing of their own");
        Assert.That(step.PhaseResult, Does.Contain("Left / right: both sides alike"));
        var (over, settle) = StepWithFoundValues(step);
        Assert.That(over, Is.LessThan(1.0), $"Kp {step.FoundKp}: past the target on an 8° step");
        Assert.That(settle, Is.LessThan(1.5), $"Kp {step.FoundKp}: time to settle an 8° step");
        Assert.That(_fake.MaxExcursion, Is.LessThan(TuneSteeringStepViewModel.WindowDeg), "wheels stayed in their window");
    }

    [Test]
    public async Task Motor_on_the_steering_wheel_values_fit_the_motor()
    {
        // The scenario harness's motor: moves from PWM 28, quick to answer, AiO v4 firmware.
        _fake.BreakawayRight = _fake.BreakawayLeft = 28;
        _fake.DegPerSecPerPwm = 0.25;
        _fake.RateAtBreakaway = 1.0;
        _fake.LowHighDeg = 3.0;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundMinPwm, Is.InRange(23, 28));
        // 25°/s needs about 28 + 24 / 0.25 = 124.
        Assert.That(step.FoundMaxPwm, Is.InRange(108, 138));
        Assert.That(step.FoundKp, Is.InRange(10, 147));
        var (over, settle) = StepWithFoundValues(step);
        Assert.That(over, Is.LessThan(1.0));
        Assert.That(settle, Is.LessThan(1.5));
    }

    [Test]
    public async Task Keya_with_play_values_fit_it()
    {
        // A Keya on the steering wheel: turns from a low PWM, fast, 40 ms late, 0.3° of play.
        _fake.BreakawayRight = _fake.BreakawayLeft = 9;
        _fake.DegPerSecPerPwm = 0.5;
        _fake.DeadTimeMs = 40;
        _fake.BacklashDeg = 0.3;
        _fake.LowHighDeg = 1.5;
        _fake.NoiseDeg = 0.02;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundMinPwm, Is.InRange(5, 10));
        // The lowest Max Limit the module takes is 50, and that already turns the wheels 20°/s.
        Assert.That(step.FoundMaxPwm, Is.InRange(50, 75));
        var (over, settle) = StepWithFoundValues(step);
        Assert.That(over, Is.LessThan(1.2));
        Assert.That(settle, Is.LessThan(1.5));
    }

    [Test]
    public async Task Sides_that_differ_take_the_lower_side_and_say_so()
    {
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.MinRightPwm, Is.InRange(39, 43));
        Assert.That(step.MinLeftPwm, Is.InRange(57, 61));
        Assert.That(step.FoundMinPwm, Is.InRange(35, 40), "from the lower side");
        Assert.That(step.PhaseResult, Does.Contain("The two sides differ"));
        // Fork: the left side gets its own Minimum To Move (PGN 251 byte 11), the difference.
        Assert.That(step.FoundSideMinExtra, Is.EqualTo(-(step.MinLeftPwm - step.MinRightPwm)), step.PhaseResult);
        Assert.That(step.FoundSideBalance, Is.EqualTo(0), "the same speed for each PWM above each side's first movement");
        Assert.That(step.PhaseResult, Does.Contain("the left side gets its own Minimum To Move"));
    }

    // ------------------------------------------------------------ each side its own (fork)

    [Test]
    public async Task A_single_rod_cylinder_gets_a_balance_that_evens_the_two_sides()
    {
        // Travis's steering (official #954's tester): a single-rod cylinder, the wheels 1.5 times
        // as fast to the right at the same PWM. The faster side is driven at two thirds above its
        // Minimum To Move, and the Max Limit is the one that gives the slower side the speed wanted.
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.RightRateScale = 1.5;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(step.FoundSideBalance, Is.InRange(28, 38), step.PhaseResult);   // 100 × (1 - 1 / 1.5) = 33
            Assert.That(step.FoundSideMinExtra, Is.EqualTo(0), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain("Slow the Faster Side: 0 → right " + step.FoundSideBalance));
            Assert.That(step.PhaseResult, Does.Contain($"Minimum To Move: 25 → {step.FoundMinPwm}  ("), "no side its own: one Minimum To Move");
            Assert.That(step.PhaseResult, Does.Contain("The right side turns 1."));
            Assert.That(_log.Any(l => l.Contains("left / right check at PWM") && !l.Contains("not taken")), Is.True, "the check is in the log");
            // Not kept until Use these values.
            Assert.That((_store.AutoSteer.SideBalance, _store.AutoSteer.SideMinExtra), Is.EqualTo((0, 0)));
        });
        var (right, left) = SpeedsWithFoundValues(step);
        Assert.That(right / left, Is.InRange(0.88, 1.12), $"{right:F1} deg/s right, {left:F1} left");
        Assert.That(left, Is.InRange(21.0, 30.0), "the slower side turns about as fast as wanted (25)");
        var (over, settle) = StepWithFoundValues(step);
        Assert.That(over, Is.LessThan(1.0), step.PhaseResult);
        Assert.That(settle, Is.LessThan(1.5), step.PhaseResult);
    }

    [Test]
    public async Task A_faster_left_side_is_slowed_on_the_left()
    {
        // The cylinder mounted the other way round, and the motor wired the other way (Invert
        // Motor): the side is the way the wheels go, whatever the motor's wiring.
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.RightRateScale = 1 / 1.4;
        _fake.MotorReversed = true;
        _store.AutoSteer.InvertMotor = true;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundSideBalance, Is.InRange(-34, -24), step.PhaseResult);   // -100 × (1 - 1 / 1.4) = -29
        var (right, left) = SpeedsWithFoundValues(step);
        Assert.That(right / left, Is.InRange(0.88, 1.12), $"{right:F1} deg/s right, {left:F1} left");
    }

    [Test]
    public async Task A_side_that_starts_later_gets_its_own_minimum_to_move_and_small_turns_reach_it()
    {
        // A valve that needs 58 to open to the left and 40 to the right. With one Minimum To Move
        // (set from the right) a small turn to the left stops short by (58 - 38) / gain; with its own
        // it moves as the right side does.
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.DeadTimeMs = 100;
        _fake.LagMs = 60;
        _fake.LowHighDeg = 1.5;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundSideMinExtra, Is.InRange(-21, -15), step.PhaseResult);
        Assert.That(step.FoundSideBalance, Is.EqualTo(0), step.PhaseResult);
        Assert.That(_log.Any(l => l.Contains("left / right check, Minimum To Move left") && !l.Contains("not taken")), Is.True, "the check is in the log");
        double shortLeft = ShortOfTurnWithFoundValues(step, -2.0);
        double shortRight = ShortOfTurnWithFoundValues(step, 2.0);
        Assert.That(shortLeft, Is.LessThan(0.6), $"left: {shortLeft:F2}° short (Kp {step.FoundKp})");
        Assert.That(Math.Abs(shortLeft - shortRight), Is.LessThan(0.4), $"left {shortLeft:F2}°, right {shortRight:F2}° short");
    }

    [TestCase(1.5, 40, 40, TestName = "An_older_firmware_leaves_the_balance_at_0_and_says_to_update_it")]
    [TestCase(1.0, 40, 58, TestName = "An_older_firmware_leaves_a_sides_minimum_to_move_at_0_and_says_to_update_it")]
    public async Task An_older_firmware_leaves_the_sides_at_0(double rightScale, int rightPwm, int leftPwm)
    {
        // A module whose firmware does not read PGN 251 bytes 10 and 11 drives as if they were 0:
        // the step sees it, proposes nothing of the sort, and the gain search runs on as before
        // (a stiff side not read as a hand on the wheel).
        _fake.BreakawayRight = rightPwm;
        _fake.BreakawayLeft = leftPwm;
        _fake.RightRateScale = rightScale;
        _fake.TakesSides = false;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That((step.FoundSideBalance, step.FoundSideMinExtra), Is.EqualTo((0, 0)), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain(TuneSteeringStepViewModel.OldFirmwareText));
            Assert.That(_log.Any(l => l.Contains("left / right check") && l.Contains("not taken")), Is.True);
        });
    }

    // A tester's Maxxum (7 Dec 2026), the left side about 13 % faster, and the emulated module in
    // four runs of five (8 Dec 2026): a module with the firmware that takes the left / right values was
    // said not to ("its firmware does not know them"). With a valve that answers late, a short run's
    // speed is read low, the faster run's the most, so the drop the balance gave read as a fraction of
    // what it was; and the side's Minimum To Move was read while the wheels moved on towards the set
    // point, under what the setting alone gives. The PWM the module reports shows both, whatever the
    // valve does. Each case failed before (the balance, or the side's Minimum To Move, "not taken").
    [TestCase(1.25, 60, 100, 0.1, 50, 47, true, true, TestName = "A_late_valve_on_a_module_that_takes_the_values_keeps_them_balance_lag_100")]
    [TestCase(1.25, 100, 100, 0.1, 50, 47, true, true, TestName = "A_late_valve_on_a_module_that_takes_the_values_keeps_them_balance_dead_100")]
    [TestCase(1.13, 100, 100, 0.025, 50, 47, true, true, TestName = "A_late_valve_on_a_module_that_takes_the_values_keeps_them_minimum_dead_100")]
    [TestCase(1.25, 60, 60, 0.025, 50, 47, true, true, TestName = "A_late_valve_on_a_module_that_takes_the_values_keeps_them_minimum_dead_60")]
    [TestCase(1.0, 100, 100, 0.025, 50, 47, false, true, TestName = "A_late_valve_on_a_module_that_takes_the_values_keeps_them_minimum_alone_dead_100")]
    [TestCase(1.25, 100, 100, 0.1, 50, 47, true, true, false, TestName = "A_late_valve_on_an_older_firmware_still_leaves_the_sides_at_0")]
    [TestCase(1.0, 100, 100, 0.025, 52, 47, false, true, false, TestName = "A_late_valve_on_an_older_firmware_still_leaves_a_sides_minimum_at_0")]
    public async Task A_late_valve_is_judged_by_what_the_module_drives(double leftFaster, int deadMs, int lagMs, double noiseDeg,
        int rightPwm, int leftPwm, bool balanceFound, bool extraFound, bool takesSides = true)
    {
        _fake.BreakawayRight = rightPwm;
        _fake.BreakawayLeft = leftPwm;
        _fake.DegPerSecPerPwm = 0.45;
        _fake.RateAtBreakaway = 1.8;
        _fake.MaxRate = 40;
        _fake.RightRateScale = 1 / leftFaster;
        _fake.DeadTimeMs = deadMs;
        _fake.LagMs = lagMs;
        _fake.NoiseDeg = noiseDeg;
        _fake.TakesSides = takesSides;
        _store.AutoSteer.ProportionalGain = 14;
        _store.AutoSteer.MaxPwm = 89;
        _store.AutoSteer.MinPwm = 44;
        var step = CreateStep();

        await RunAsync(step);

        // Each value on its own (Sourcery on fork #652): one found and checked is not the other.
        string balanceLine = _log.FirstOrDefault(l => l.Contains("left / right check at PWM")) ?? "";
        string extraLine = _log.FirstOrDefault(l => l.Contains("left / right check, Minimum To Move")) ?? "";
        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(balanceLine, balanceFound ? Is.Not.Empty : Is.Empty, "a balance found is checked");
            if (takesSides)
            {
                Assert.That(step.FoundSideBalance != 0, Is.EqualTo(balanceFound), step.PhaseResult);
                Assert.That(step.FoundSideMinExtra != 0, Is.EqualTo(extraFound), step.PhaseResult);
                Assert.That(extraLine, extraFound ? Is.Not.Empty : Is.Empty, "a side's Minimum To Move found is checked");
                Assert.That(step.PhaseResult, Does.Not.Contain(TuneSteeringStepViewModel.OldFirmwareText));
                Assert.That(step.PhaseResult, Does.Not.Contain("could not be checked"));
                Assert.That(balanceLine + extraLine, Does.Not.Contain("not taken").And.Not.Contain("not checked"));
                // The faster side driven at what the firmware gives it, read as such.
                if (balanceFound)
                    Assert.That(balanceLine, Does.Match(@"side at PWM (\d+) .*\(\1 with it"), balanceLine);
            }
            else
            {
                Assert.That((step.FoundSideBalance, step.FoundSideMinExtra), Is.EqualTo((0, 0)), step.PhaseResult);
                Assert.That(step.PhaseResult, Does.Contain(TuneSteeringStepViewModel.OldFirmwareText));
                // Each value checked on its own, whatever the other's verdict (Sourcery on fork #652).
                if (balanceFound)
                    Assert.That(balanceLine, Does.Contain(": not taken"));
                if (extraFound)
                    Assert.That(extraLine, Does.Contain(": not taken"));
            }
        });
    }

    [Test]
    public async Task A_module_whose_data_stops_coming_in_the_check_is_not_judged_on_its_last_reading()
    {
        // PGN 253 no longer comes while a side's Minimum To Move is checked (a link lost, a module restarting): the
        // last reading stays in the app, and read again at every look it counted as many readings, here one with a
        // PWM high enough to pass for the extra on a module that does not take it (Sourcery on fork #652). Each
        // reading counts once: with too few the check says it could not be made, and the value found is kept, as
        // a value the firmware did or did not take is never read from a module that has gone quiet.
        _fake.BreakawayRight = 52;
        _fake.BreakawayLeft = 47;
        _fake.DegPerSecPerPwm = 0.45;
        _fake.RateAtBreakaway = 1.8;
        _fake.MaxRate = 40;
        _fake.TakesSides = false;
        _store.AutoSteer.ProportionalGain = 14;
        _store.AutoSteer.MaxPwm = 89;
        _store.AutoSteer.MinPwm = 44;
        var step = CreateStep();
        long stamp = 0;
        bool Silent() => step.PhaseDescription.StartsWith("Left / right", StringComparison.Ordinal)
            && _fake.SidesSent.Count > 0 && _fake.SidesSent[^1].Extra != 0 && _fake.Steering;
        AgOpenWeb.Models.SteerModuleData? last = null;
        step.ReadModuleArrival = () => Silent() ? (stamp, 0) : (++stamp, 0);
        step.ReadModuleData = () =>
        {
            if (!Silent()) { last = null; return _fake.Read(); }
            return last ??= _fake.Read() with { PwmDisplay = 60, SteerSwitchActive = false };
        };

        await RunAsync(step);

        string extraLine = _log.FirstOrDefault(l => l.Contains("left / right check, Minimum To Move")) ?? "";
        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(extraLine, Does.Contain(": not checked (too few readings of the module"), string.Join("\n", _log));
            Assert.That(step.PhaseResult, Does.Contain("could not be checked"));
            Assert.That(step.PhaseResult, Does.Not.Contain(TuneSteeringStepViewModel.OldFirmwareText));
            Assert.That(step.FoundSideMinExtra, Is.Not.EqualTo(0), "the value found is kept");
        });
        // The record says it could not be checked, not that the value was refused (Sourcery on fork #652).
        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.Multiple(() =>
        {
            Assert.That(r.Get("sidesFound"), Is.EqualTo(1));
            Assert.That(r.Get("sideMinExtraMeasured"), Is.EqualTo(step.FoundSideMinExtra));
            Assert.That(r.Get("sideCheckMinVerdict"), Is.EqualTo((int)TuneSteeringStepViewModel.SideCheck.NotChecked));
            Assert.That(r.Get("sideCheckMinTaken"), Is.Null, "unknown is not a refusal");
            Assert.That(r.Get("sidesTaken"), Is.Null);
        });
    }

    [Test]
    public async Task A_balance_the_module_does_not_take_leaves_a_max_limit_for_the_two_sides_together()
    {
        // The levels are judged by the slower side for a balance; when the module turns out not to
        // take it, both sides get the same Max Limit, so it is judged again by their mean, as with
        // no balance (Sourcery on fork #407): the faster side was left half as fast again as wanted.
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.RightRateScale = 1.5;
        _fake.TakesSides = false;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That((step.FoundSideBalance, step.FoundSideMinExtra), Is.EqualTo((0, 0)), step.PhaseResult);
        var (right, left) = SpeedsWithFoundValues(step);
        Assert.That((right + left) / 2, Is.InRange(21.0, 29.0), $"{right:F1} deg/s right, {left:F1} left: the two about as fast as wanted (25)");
        Assert.That(right, Is.LessThan(33.0), $"the faster side not left at 1.5 x 25 ({right:F1} deg/s)");
        Assert.That(step.FoundWheelSpeed, Is.InRange(21.0, 29.0), "the speed said is the two sides'");
        Assert.That(_log.Any(l => l.Contains("Max Limit judged again by the mean of the two sides")), Is.True, "in the log");
    }

    [Test]
    public async Task A_module_that_takes_the_balance_and_not_a_sides_minimum_to_move_keeps_only_the_balance()
    {
        // Each value found is checked on its own (Sourcery on fork #407): with both found, only the
        // balance was checked, and a side's Minimum To Move the module ignores was kept. Each is kept or
        // left out by its own check (Sourcery on fork #652): the balance the module takes was lost with it.
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        _fake.RightRateScale = 1.5;
        _fake.TakesSideMinExtra = false;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(step.FoundSideBalance, Is.Not.EqualTo(0), step.PhaseResult);
            Assert.That(step.FoundSideMinExtra, Is.EqualTo(0), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain("The module did not take the left side's own Minimum To Move, so it stays at 0; Slow the Faster Side is kept."));
            Assert.That(step.PhaseResult, Does.Not.Contain(TuneSteeringStepViewModel.OldFirmwareText));
            Assert.That(_log.Any(l => l.Contains("left / right check at PWM") && !l.Contains("not taken")), Is.True, "the balance taken");
            Assert.That(_log.Any(l => l.Contains("left / right check, Minimum To Move") && l.Contains("not taken")), Is.True, "the side's minimum not taken");
            Assert.That(_log.Any(l => l.Contains("Max Limit judged again")), Is.False, "the balance kept, the Max Limit as judged with it");
        });
    }

    [Test]
    public async Task A_module_that_takes_a_sides_minimum_to_move_and_not_the_balance_keeps_only_its_minimum()
    {
        // The other way round (Sourcery on fork #464): the balance is checked on its own too. The side's
        // Minimum To Move is checked after a balance not taken, and kept when taken (Sourcery on fork #652):
        // it was not checked, and left out with the balance.
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        _fake.RightRateScale = 1.5;
        _fake.TakesSideBalance = false;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(step.FoundSideBalance, Is.EqualTo(0), step.PhaseResult);
            Assert.That(step.FoundSideMinExtra, Is.Not.EqualTo(0), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain("The module did not take Slow the Faster Side, so it stays at 0; the left side's own Minimum To Move is kept."));
            Assert.That(step.PhaseResult, Does.Not.Contain(TuneSteeringStepViewModel.OldFirmwareText));
            Assert.That(_log.Any(l => l.Contains("left / right check at PWM") && l.Contains("not taken")), Is.True, "the balance not taken");
            Assert.That(_log.Any(l => l.Contains("left / right check, Minimum To Move") && !l.Contains("not taken")), Is.True, "the side's minimum taken");
            Assert.That(_log.Any(l => l.Contains("Max Limit judged again by the mean of the two sides")), Is.True, "no balance: the Max Limit of both");
        });
    }

    [Test]
    public async Task A_module_that_reads_the_left_right_values_the_other_way_round_is_not_said_to_lack_them()
    {
        // A firmware that lowers the slower side and adds the extra to the other side drove as if it did not know
        // the values, on the side they are for, and the result said to update the firmware (Sourcery on fork #652).
        // Both are still left out (steered on, they would make the sides further apart), as driven otherwise.
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        _fake.RightRateScale = 1.5;
        _fake.SidesReversed = true;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That((step.FoundSideBalance, step.FoundSideMinExtra), Is.EqualTo((0, 0)), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain(TuneSteeringStepViewModel.OtherFirmwareText));
            Assert.That(step.PhaseResult, Does.Not.Contain(TuneSteeringStepViewModel.OldFirmwareText));
            Assert.That(_log.Any(l => l.Contains("left / right check at PWM") && l.Contains("the slower side was driven")), Is.True, "the balance on the other side");
            Assert.That(_log.Any(l => l.Contains("the same looked for on the right side") && l.Contains("the extra is there")), Is.True,
                "the side's minimum found on the other side: " + string.Join(" | ", _log.Where(l => l.Contains("left / right check"))));
            var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
            Assert.That((r.Get("sideCheckBalanceVerdict"), r.Get("sideCheckMinVerdict")), Is.EqualTo(((double?)2, (double?)2)));
        });
    }

    [Test]
    public async Task An_older_firmware_is_looked_at_on_the_other_side_too_and_still_said_not_to_know_them()
    {
        // The look on the other side finds nothing there either: the firmware does not know the values.
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        _fake.RightRateScale = 1.5;
        _fake.TakesSides = false;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain(TuneSteeringStepViewModel.OldFirmwareText));
        Assert.That(_log.Any(l => l.Contains("the same looked for on the right side") && !l.Contains("the extra is there") && !l.Contains("(not read)")), Is.True,
            "read on the other side, and not there: " + string.Join(" | ", _log.Where(l => l.Contains("left / right check"))));
    }

    [Test]
    public async Task The_balance_and_a_sides_minimum_to_move_are_each_checked_with_the_other_at_0()
    {
        // With both found, the balance was driven with the side's Minimum To Move on too, so a module
        // that takes only that one could show the change the balance makes (Sourcery on fork #464).
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        _fake.RightRateScale = 1.5;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundSideBalance, Is.Not.EqualTo(0), step.PhaseResult);
        Assert.That(step.FoundSideMinExtra, Is.Not.EqualTo(0), step.PhaseResult);
        var sent = _fake.SidesSent;
        Assert.That(sent, Is.Not.Empty);
        Assert.That(sent.First(p => p.Balance != 0).Extra, Is.EqualTo(0), "the balance checked alone: " + string.Join(", ", sent));
        Assert.That(sent.First(p => p.Extra != 0).Balance, Is.EqualTo(0), "the side's minimum checked alone: " + string.Join(", ", sent));
        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.That((r.Get("sidesFound"), r.Get("sidesTaken")), Is.EqualTo(((double?)1, (double?)1)), "found, and each one taken");
        Assert.That((r.Get("sideCheckBalanceVerdict"), r.Get("sideCheckMinVerdict")), Is.EqualTo(((double?)0, (double?)0)));
    }

    [Test]
    public async Task The_operators_left_right_values_are_back_until_use_these_values()
    {
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.RightRateScale = 1.5;
        _store.AutoSteer.SideBalance = 7;
        _store.AutoSteer.SideMinExtra = -4;
        int origMin = _store.AutoSteer.MinPwm;
        var step = CreateStep();

        await RunAsync(step);

        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That((_store.AutoSteer.SideBalance, _store.AutoSteer.SideMinExtra), Is.EqualTo((7, -4)), "the operator's own, until taken");
        // Each side as the Gain tab shows it (Minimum To Move Right / Left), the balance by its name there
        Assert.That(step.PhaseResult, Does.Contain("Slow the Faster Side: right 7 → right " + step.FoundSideBalance));
        Assert.That(step.PhaseResult, Does.Contain($"Minimum To Move Right: {origMin} → {step.FoundMinPwm}"));
        Assert.That(step.PhaseResult, Does.Contain($"Minimum To Move Left: {origMin + 4} → {step.FoundMinPwm}"));
        Assert.That(_log[0], Does.Contain($"In use: Minimum To Move Right {origMin}, Left {origMin + 4}, Max Limit"), "the start line says what was in use");
        Assert.That(_log[0], Does.Contain("Slow the Faster Side right 7 %."));

        Assert.That(_store.AutoSteer.WheelSpeedDegS, Is.EqualTo(0), "the wheel speed too, until taken (fork)");

        step.AcceptCommand.Execute(null);

        Assert.That((_store.AutoSteer.SideBalance, _store.AutoSteer.SideMinExtra), Is.EqualTo((step.FoundSideBalance, step.FoundSideMinExtra)));
        // Fork: the wheel speed at that Max Limit is kept for the warning to slow down before a U-turn.
        Assert.That(step.FoundWheelSpeed, Is.GreaterThan(5));
        Assert.That(_store.AutoSteer.WheelSpeedDegS, Is.EqualTo(System.Math.Round(step.FoundWheelSpeed, 1)));
        Assert.That(_log[^1], Does.Contain($"In use now: Minimum To Move {step.FoundMinPwm}, Max Limit {step.FoundMaxPwm}, " +
            $"Proportional Gain {step.FoundKp}, Slow the Faster Side right {step.FoundSideBalance} %, wheel speed {_store.AutoSteer.WheelSpeedDegS:F0}°/s."));
    }

    [TestCase("Minimum To Move")]
    [TestCase("Max Limit")]
    [TestCase("Left / right")]
    [TestCase("Proportional Gain")]
    public async Task Leaving_the_step_puts_the_operators_values_back_at_once(string part)
    {
        // The wizard closed in the middle of a run (Cancel, the screen in control gone) saves the
        // profile at once, before the run's own clean-up has run: the values under test must not
        // be in the settings by then.
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.RightRateScale = 1.5;
        _store.AutoSteer.SideBalance = 7;
        _store.AutoSteer.SideMinExtra = -4;
        (int, int, int, int, int)? atLeaving = null;
        var step = CreateStep();
        typeof(AgOpenWeb.ViewModels.Wizards.WizardStepViewModel).GetProperty("IsActive")!.SetValue(step, true);
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.StartsWith("Stop check: switch", StringComparison.Ordinal)) f.SwitchOn = false; };
        await step.RunStopCheckAsync();
        Assume.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        _fake.SwitchOn = true;
        _fake.Script = f =>
        {
            if (atLeaving != null || !step.PhaseDescription.StartsWith(part, StringComparison.Ordinal) || !f.Steering) return;
            typeof(AgOpenWeb.ViewModels.Wizards.WizardStepViewModel).GetProperty("IsActive")!.SetValue(step, false);
            var a = _store.AutoSteer;
            atLeaving = (a.ProportionalGain, a.MaxPwm, a.MinPwm, a.SideBalance, a.SideMinExtra);
        };

        await step.RunTuningAsync();

        Assert.That(atLeaving, Is.EqualTo((50, 180, 25, 7, -4)), "the operator's values the moment the step was left");
        var b = _store.AutoSteer;
        Assert.That((b.ProportionalGain, b.MaxPwm, b.MinPwm, b.SideBalance, b.SideMinExtra), Is.EqualTo((50, 180, 25, 7, -4)));
        Assert.That(_fake.FreeDriveOn, Is.False);
    }

    [Test]
    public async Task A_valve_with_one_stiff_side_gets_a_gain_that_still_moves_that_side()
    {
        // A valve that answers late wants a low gain; with one Minimum To Move for both sides,
        // a low gain leaves the stiff side well short of small turns. The gain picked is the
        // one that keeps the wheels closest to where they are asked on both sides.
        _fake.BreakawayRight = 62;
        _fake.BreakawayLeft = 70;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.DeadTimeMs = 100;
        _fake.LagMs = 60;
        _fake.LowHighDeg = 1.5;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundMinPwm, Is.InRange(55, 62), "below the side that moves first");
        // The left side stops short by about (70 - Minimum To Move) / gain. A gain of 3 to 7,
        // which a late valve with even sides gets, would leave it 2° to 4° short.
        double shortLeft = (70.0 - step.FoundMinPwm) / step.FoundKp;
        Assert.That(shortLeft, Is.LessThan(1.5), step.PhaseResult);
        var (over, _) = StepWithFoundValues(step);
        Assert.That(over, Is.LessThan(1.2), step.PhaseResult);
    }

    [Test]
    public async Task A_very_late_valve_with_one_much_stiffer_side_ends_with_values()
    {
        // Late enough to swing at the first gain, so the lower ones are tried; at those a small
        // turn asks for less PWM than the stiff side needs, and the wheels do not move that
        // way. That is a poor gain (its result says so), not a hand on the wheel.
        _fake.BreakawayRight = 62;
        _fake.BreakawayLeft = 85;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.DeadTimeMs = 350;
        _fake.LagMs = 150;
        _fake.LowHighDeg = 1.5;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.FoundMinPwm, Is.InRange(55, 62));
        Assert.That(step.PhaseResult, Does.Contain("The two sides differ"));
    }

    [Test]
    public async Task A_valve_that_is_fully_open_sets_the_limit_there()
    {
        // No more than 18°/s whatever the PWM: the wanted 25°/s can't be had.
        _fake.BreakawayRight = _fake.BreakawayLeft = 50;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.MaxRate = 18;
        var step = CreateStep();

        await RunAsync(step);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        // 18°/s is reached at 50 + 18 / 0.3 = 110; 90 % of it, 16.2°/s, read between the levels measured (10.1°/s at 82,
        // 16.4°/s at 103, 18°/s at 129) is at 103. The levels above only heat the valve's coil, so the knee is taken, not
        // a PWM near the top, and never one under 90 % of the top: the level before the knee, or a PWM rounded down to
        // 102, turn the wheels slower (Sourcery on fork #275).
        Assert.That(step.FoundMaxPwm, Is.InRange(103, 110), step.PhaseResult);
        Assert.That(step.FoundWheelSpeed, Is.GreaterThanOrEqualTo(TuneSteeringStepViewModel.KneeShare * 18).And.LessThanOrEqualTo(18),
            step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain("the wheels turn hardly any faster"));
    }

    [Test]
    public async Task The_test_never_drives_above_the_operators_max_limit()
    {
        // The valve of the first test, which needs about 145 for 25°/s, on a tractor whose Max
        // Limit is 110: the app can't know what the coil takes, so neither the search nor the
        // result goes above the operator's own limit, and the result says so.
        _fake.BreakawayRight = _fake.BreakawayLeft = 62;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.DeadTimeMs = 120;
        _fake.LagMs = 60;
        _fake.LowHighDeg = 1.5;
        _store.AutoSteer.MaxPwm = 110;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(_fake.PeakPwm, Is.LessThanOrEqualTo(110), "the module never drove harder than the Max Limit");
            Assert.That(step.FoundMaxPwm, Is.EqualTo(110), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain("At your Max Limit 110 the wheels turn"));
            Assert.That(step.PhaseResult, Does.Contain("never goes above the Max Limit you set"));
            Assert.That(step.FoundMinPwm, Is.InRange(55, 62), "Minimum To Move is found the same way");
        });
    }

    [Test]
    public async Task A_short_last_step_up_to_the_max_limit_is_not_read_as_the_wheels_at_their_top()
    {
        // Levels 80, 100, then 110 (the Max Limit) instead of 125: 10 PWM add little speed on any
        // steering, so that is not the knee, and the operator's own limit is kept.
        _fake.BreakawayRight = _fake.BreakawayLeft = 50;
        _fake.DegPerSecPerPwm = 0.3;
        _fake.MaxRate = 16;
        _store.AutoSteer.MaxPwm = 110;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(step.FoundMaxPwm, Is.EqualTo(110), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain("At your Max Limit 110"));
            Assert.That(_fake.PeakPwm, Is.LessThanOrEqualTo(110));
        });
    }

    [Test]
    public async Task Wheels_that_do_not_move_up_to_the_max_limit_stop_the_search_there()
    {
        // A valve that opens only at PWM 120 on a tractor whose Max Limit is 100.
        _fake.BreakawayRight = _fake.BreakawayLeft = 120;
        _store.AutoSteer.MaxPwm = 100;
        var step = CreateStep();

        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.Not.EqualTo(TuneStage.Result), step.PhaseResult);
            Assert.That(step.PhaseResult, Does.Contain("did not move up to PWM 100 (your Max Limit)"));
            Assert.That(_fake.PeakPwm, Is.LessThanOrEqualTo(100));
            Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(100), "the operator's Max Limit back");
        });
    }

    [Test]
    public async Task Wanted_speed_changes_the_max_limit()
    {
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.DegPerSecPerPwm = 0.25;
        var gentle = CreateStep();
        gentle.TargetWheelSpeed = 15;
        await RunAsync(gentle);
        int low = gentle.FoundMaxPwm;

        SetUp();
        _fake.BreakawayRight = _fake.BreakawayLeft = 40;
        _fake.DegPerSecPerPwm = 0.25;
        _store.AutoSteer.MaxPwm = 255; // room above the 180 that 35°/s needs
        var fast = CreateStep();
        fast.TargetWheelSpeed = 35;
        await RunAsync(fast);

        // 15°/s needs about 100, 35°/s about 180.
        Assert.That(low, Is.InRange(85, 115));
        Assert.That(fast.FoundMaxPwm, Is.InRange(160, 200));
    }

    [Test]
    public async Task A_steering_too_quick_for_the_gentle_speed_says_how_fast_it_turns()
    {
        // A quick motor: at PWM 50, the lowest Max Limit, the wheels already turn about 20°/s. The
        // Max Limit is held at 50 and the result says 20°/s, not the 15°/s asked for.
        _fake.BreakawayRight = _fake.BreakawayLeft = 10;
        _fake.DegPerSecPerPwm = 0.5;
        var step = CreateStep();
        step.TargetWheelSpeed = 15;
        await RunAsync(step);

        Assert.Multiple(() =>
        {
            Assert.That(step.FoundMaxPwm, Is.EqualTo(50), step.PhaseResult);
            Assert.That(step.FoundWheelSpeed, Is.GreaterThan(17), "the speed at PWM 50");
            Assert.That(step.PhaseResult, Does.Contain("faster than the 15°/s wanted"));
        });
    }

    [Test]
    public async Task A_turn_sensor_at_0_counts_is_said_before_anything_moves()
    {
        _store.AutoSteer.TurnSensorEnabled = true;
        _store.AutoSteer.TurnSensorCounts = 0;
        var step = CreateStep();
        await step.RunStopCheckAsync();

        Assert.Multiple(() =>
        {
            Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle));
            Assert.That(step.PhaseResult, Does.Contain("trip at 0 counts"));
            Assert.That(_fake.FreeDriveOn, Is.False, "the module was never asked to hold the wheels");
        });
    }

    // A Max Limit under the module's lowest (50: PGN 252 sends 50 or more whatever it is set to, Sourcery on fork #275)
    // can no longer be in the settings: the store refuses it since official #1099 (Max PWM 50 to 255). The step's own
    // refusal stays as a guard.
    [Test]
    public void A_max_limit_under_the_modules_lowest_is_refused_by_the_store()
    {
        _store.AutoSteer.MaxPwm = 120;
        using (var sent = SettingSource.Command(_store, "test"))
        {
            _store.AutoSteer.MaxPwm = 40;
            Assert.That(sent.Refused, Has.Count.EqualTo(1));
        }
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(120));
    }

    [Test]
    public async Task Turn_counts_at_0_do_not_stop_the_test_when_a_pressure_sensor_sets_the_trip_point()
    {
        // The module is sent one trip byte: the pressure sensor's when it is on, whatever the turn
        // counts say. The counts are then not in use, and 0 there lets go of nothing.
        _store.AutoSteer.ExternalEnable = 0;
        _store.AutoSteer.TurnSensorEnabled = true;
        _store.AutoSteer.TurnSensorCounts = 0;
        _store.AutoSteer.PressureSensorEnabled = true;
        _store.AutoSteer.PressureTripPoint = 30;
        _fake.KickoutSensor = true;
        var step = CreateStep();
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.Contains("turn it by hand", StringComparison.Ordinal)) f.Hands = 4; };

        await step.RunStopCheckAsync();

        Assert.That(step.PhaseResult, Does.Not.Contain("trip at 0 counts"));
        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
    }

    // ------------------------------------------------------------ nothing kept unless taken

    [Test]
    public async Task The_operators_values_are_back_until_use_these_values()
    {
        var step = CreateStep();
        await RunAsync(step);
        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);

        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50));
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(180));
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(25));
        Assert.That(_fake.FreeDriveOn, Is.False, "module released");

        step.AcceptCommand.Execute(null);

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Accepted));
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(step.FoundKp));
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(step.FoundMaxPwm));
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(step.FoundMinPwm));
    }

    [Test]
    public async Task Keep_the_old_values_keeps_them()
    {
        var step = CreateStep();
        await RunAsync(step);
        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);

        step.DiscardCommand.Execute(null);
        step.AcceptCommand.Execute(null); // nothing left to take

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle));
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50));
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(180));
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(25));
    }

    [Test]
    public async Task The_module_is_not_asked_to_save_settings_more_than_a_few_dozen_times()
    {
        // Every settings packet is an EEPROM write on the module.
        var step = CreateStep();
        await RunAsync(step);
        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        Assert.That(step.SettingsWrites, Is.LessThanOrEqualTo(40));
    }

    // ------------------------------------------------------------ what the log gets

    [Test]
    public async Task A_run_writes_its_start_its_result_and_its_measurements_to_the_log()
    {
        // A bug report has the log and no screenshot: the numbers on the page must be in it.
        var step = CreateStep();
        await RunAsync(step);
        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
        step.AcceptCommand.Execute(null);

        string all = string.Join("\n", _log);
        Assert.That(_log, Has.All.StartsWith("Tune the Wheel Response: "), "each line names the step");
        Assert.That(_log, Has.None.Contains("\n"), "a line a call");
        Assert.That(all, Does.Contain("Start: wheels at 0.0°"));
        Assert.That(all, Does.Contain("In use: Minimum To Move 25, Max Limit 180, Proportional Gain 50."));
        Assert.That(all, Does.Contain("Wheel speed wanted 25°/s."));
        Assert.That(all, Does.Contain("The stop works."));
        Assert.That(all, Does.Contain("the test stays at or under PWM 180."));
        Assert.That(all, Does.Contain($"Minimum To Move: 25 → {step.FoundMinPwm}  (first movement at PWM {step.MinRightPwm} to the right, {step.MinLeftPwm} to the left)"));
        Assert.That(all, Does.Contain($"Max Limit: 180 → {step.FoundMaxPwm}"));
        Assert.That(all, Does.Contain($"Proportional Gain: 50 → {step.FoundKp}"));
        Assert.That(_log.Count(l => l.Contains("first movement right: PWM") || l.Contains("first movement left: PWM")), Is.EqualTo(2), "each side's first movement");
        Assert.That(_log.Count(l => l.Contains(" deg/s")), Is.GreaterThanOrEqualTo(2), "the wheel speed at each PWM tried");
        Assert.That(_log[^1], Does.Contain($"In use now: Minimum To Move {step.FoundMinPwm}, Max Limit {step.FoundMaxPwm}, Proportional Gain {step.FoundKp}, " +
            $"wheel speed {_store.AutoSteer.WheelSpeedDegS:F0}°/s."));
    }

    [Test]
    public async Task A_run_that_is_stopped_logs_what_it_had_measured()
    {
        // Stop shows no measurements on the page. The log says how far the run came.
        bool pressed = false;
        int loops = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (pressed || !s.PhaseDescription.StartsWith("Max Limit", StringComparison.Ordinal) || !f.Steering || ++loops < 40) return;
            pressed = true;
            s.StopTestCommand.Execute(null);
        });

        Assume.That(pressed, Is.True, "the run reached Max Limit");
        Assert.That(step.PhaseResult, Does.Not.Contain("first movement"), "the page stays as it was");
        int stopped = _log.FindIndex(l => l.EndsWith("Stopped. Nothing was changed.", StringComparison.Ordinal));
        Assert.That(stopped, Is.GreaterThanOrEqualTo(0), string.Join("\n", _log));
        Assert.That(_log[stopped + 1], Does.EndWith("Measured before it stopped:"));
        Assert.That(_log.Skip(stopped + 2).Count(l => l.Contains("first movement ")), Is.EqualTo(2), "both sides were measured by then");
    }

    [Test]
    public async Task A_run_stopped_while_the_Max_Limit_is_measured_keeps_the_sides_extra_minimum_to_move()
    {
        // Sourcery on fork #652: the side's extra Minimum To Move needs only the two first movements, and was kept
        // only after the Max Limit had been measured, the first movements at the run's end: a run stopped there lost
        // all three.
        _fake.BreakawayRight = 40;
        _fake.BreakawayLeft = 58;
        bool pressed = false;
        int loops = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (pressed || !s.PhaseDescription.StartsWith("Max Limit", StringComparison.Ordinal) || !f.Steering || ++loops < 40) return;
            pressed = true;
            s.StopTestCommand.Execute(null);
        });
        Assume.That(pressed, Is.True, "the run reached Max Limit");

        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        double? right = r.Get("rightFirstMovementPwm"), left = r.Get("leftFirstMovementPwm");
        Assert.That((right, left), Is.Not.EqualTo(((double?)null, (double?)null)), "each side's first movement kept");
        int extra = TuneSteeringStepViewModel.SideExtraFor((int)right!.Value, (int)left!.Value);
        Assume.That(extra, Is.Not.EqualTo(0), $"the sides start apart: {right} right, {left} left");
        Assert.Multiple(() =>
        {
            Assert.That(r.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(r.Get("sideMinExtraMeasured"), Is.EqualTo(extra));
            Assert.That(r.Get("sidesFound"), Is.EqualTo(1));
            Assert.That(r.Get("sideBalanceMeasured"), Is.Null, "the balance needs the Max Limit's levels");
        });
    }

    [Test]
    public async Task A_start_that_is_refused_is_logged_with_its_reason()
    {
        _fake.SetWheel(12);
        var step = CreateStep();

        await step.RunStopCheckAsync();

        Assert.That(_log, Has.Count.EqualTo(1));
        Assert.That(_log[0], Is.EqualTo("Tune the Wheel Response: " + step.PhaseResult));
        Assert.That(_log[0], Does.Contain("Straighten the wheels first"));
    }

    [Test]
    public void With_no_log_set_the_step_runs_as_before()
    {
        var step = new TuneSteeringStepViewModel(_configService, new InlineUiDispatcher(), _autoSteer)
        {
            ReadModuleData = _fake.Read,
        };
        _fake.SetWheel(12);

        Assert.DoesNotThrowAsync(step.RunStopCheckAsync);
        Assert.That(step.PhaseResult, Does.Contain("Straighten the wheels first"));
    }

    // ------------------------------------------------------------ the stop check

    [Test]
    public async Task Nothing_moves_by_itself_before_the_stop_was_seen()
    {
        // The operator does nothing: the check runs out, no setting changed, wheels where they were.
        var step = CreateStep();
        _fake.WatchFrom = _fake.Angle;

        await step.RunStopCheckAsync();
        await step.RunTuningAsync(); // Continue without a passed check does nothing

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle));
        Assert.That(step.PhaseResult, Does.Contain("not seen to stop"));
        Assert.That(_fake.MaxExcursion, Is.LessThan(0.2));
        Assert.That(_fake.FreeDriveOn, Is.False);
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50));
    }

    [Test]
    public async Task A_kickout_sensor_passes_the_stop_check_with_hands_on_the_wheel()
    {
        _store.AutoSteer.ExternalEnable = 0;
        _store.AutoSteer.PressureSensorEnabled = true;
        _store.AutoSteer.PressureTripPoint = 30;
        _fake.KickoutSensor = true;
        var step = CreateStep();
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.Contains("turn it by hand", StringComparison.Ordinal)) f.Hands = 4; };

        await step.RunStopCheckAsync();

        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain("Let go of the steering wheel"));
        Assert.That(_fake.FreeDriveOn, Is.False);
    }

    [Test]
    public async Task With_no_stop_at_the_wheel_the_page_says_so_and_takes_its_stop_button()
    {
        _store.AutoSteer.ExternalEnable = 0;
        var step = CreateStep();
        string said = "";
        _fake.Script = f =>
        {
            if (!f.Steering || !step.PhaseDescription.Contains("press Stop now", StringComparison.Ordinal)) return;
            said = step.PhaseDescription;
            step.StopTestCommand.Execute(null);
        };

        await step.RunStopCheckAsync();

        Assert.That(said, Does.Contain("the only stop is the Stop button"));
        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
    }

    [Test]
    public async Task Wheels_that_run_away_in_the_stop_check_stop_it_within_a_few_degrees()
    {
        // Motor wired the other way, motor test skipped, and a Minimum To Move that moves the
        // wheels: holding them drives them away from where they are held.
        _fake.MotorReversed = true;
        _fake.BreakawayRight = _fake.BreakawayLeft = 20;
        _fake.NoiseDeg = 0.05;
        var step = CreateStep();
        step.IsActive = true; // on the page: the step follows the control loop
        // The control loop's StateUpdated, every module loop.
        _fake.Script = _ => _autoSteer.StateUpdated += Raise.Event<EventHandler<VehicleStateSnapshot>>(_autoSteer, default(VehicleStateSnapshot));

        await step.RunStopCheckAsync();

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle), step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain("only asked to hold"));
        Assert.That(_fake.FreeDriveOn, Is.False, "module released");
        Assert.That(_fake.MaxExcursion, Is.LessThan(10.0), "the wheels were stopped soon after they began to run");
    }

    [Test]
    public async Task Wheels_not_straight_refuse_the_start()
    {
        _fake.SetWheel(15);
        var step = CreateStep();

        await step.RunStopCheckAsync();

        Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle));
        Assert.That(step.PhaseResult, Does.Contain("Straighten the wheels"));
        Assert.That(_fake.FreeDriveOn, Is.False);
    }

    [Test]
    public async Task Switch_still_off_at_continue_asks_for_it_and_can_continue_again()
    {
        var step = CreateStep();
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.StartsWith("Stop check: switch", StringComparison.Ordinal)) f.SwitchOn = false; };
        await step.RunStopCheckAsync();
        Assume.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        _fake.Script = null;

        await step.RunTuningAsync(); // switch still off

        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked));
        Assert.That(step.PhaseResult, Does.Contain("turn on the steer switch"));

        _fake.SwitchOn = true;
        await step.RunTuningAsync();
        Assert.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);
    }

    // ------------------------------------------------------------ what stops a run

    private async Task<TuneSteeringStepViewModel> RunWithAsync(Action<FakeSteering, TuneSteeringStepViewModel> during)
    {
        var step = CreateStep();
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.StartsWith("Stop check: switch", StringComparison.Ordinal)) f.SwitchOn = false; };
        await step.RunStopCheckAsync();
        Assume.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        _fake.SwitchOn = true;
        _fake.WatchFrom = _fake.Angle;
        _fake.Script = f => during(f, step);
        await step.RunTuningAsync();
        return step;
    }

    private void AssertStoppedClean(TuneSteeringStepViewModel step, string says)
    {
        Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle), step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain(says));
        Assert.That(step.PhaseResult, Does.Contain("Nothing was changed"));
        Assert.That(_fake.FreeDriveOn, Is.False, "module released");
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50), "Kp back");
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(180), "Max Limit back");
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(25), "Minimum To Move back");
    }

    [TestCase("Minimum To Move")]
    [TestCase("Max Limit")]
    [TestCase("Proportional Gain")]
    public async Task Stop_in_any_part_releases_the_module_and_puts_the_values_back(string part)
    {
        bool pressed = false;
        int loops = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (pressed || !s.PhaseDescription.StartsWith(part, StringComparison.Ordinal) || !f.Steering || ++loops < 40) return;
            pressed = true;
            s.StopTestCommand.Execute(null);
        });

        Assert.That(pressed, Is.True, "the run reached " + part);
        AssertStoppedClean(step, "Stopped.");
    }

    [TestCase("Minimum To Move")]
    [TestCase("Max Limit")]
    [TestCase("Proportional Gain")]
    public async Task Steer_switch_off_in_any_part_stops_the_run(string part)
    {
        // A second into the part (past its arming), with the module driving.
        int loops = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (s.PhaseDescription.StartsWith(part, StringComparison.Ordinal) && f.Steering && ++loops >= 40) f.SwitchOn = false;
        });

        Assert.That(loops, Is.GreaterThanOrEqualTo(40), "the run reached " + part);
        AssertStoppedClean(step, "stopped steering");
    }

    [Test]
    public async Task Steer_switch_off_while_a_part_arms_goes_back_to_continue()
    {
        var step = await RunWithAsync((f, s) =>
        {
            if (s.PhaseDescription.StartsWith("Max Limit", StringComparison.Ordinal) && f.FreeDriveOn) f.SwitchOn = false;
        });

        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain("turn on the steer switch"));
        Assert.That(_fake.FreeDriveOn, Is.False);
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50));
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(180));
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(25));
    }

    [Test]
    public async Task Motor_the_wrong_way_stops_within_a_few_degrees()
    {
        _fake.MotorReversed = true; // and Invert Motor not set: the motor test was skipped
        var step = await RunWithAsync((_, _) => { });

        AssertStoppedClean(step, "turned the wrong way");
        Assert.That(_fake.MaxExcursion, Is.LessThan(6.0), "wheels stopped soon after going the wrong way");
    }

    [Test]
    public async Task Hands_on_the_wheel_from_the_start_ends_the_search_at_its_limit()
    {
        var step = await RunWithAsync((f, _) => f.Hands ??= f.Angle);

        // The operator's Max Limit (180) is the search's limit: the module never drives harder.
        AssertStoppedClean(step, "did not move up to PWM 180 (your Max Limit)");
        Assert.That(_fake.PeakPwm, Is.LessThanOrEqualTo(180), "the search never drove harder than the Max Limit");
    }

    [TestCase("Minimum To Move: looking", 4)]
    [TestCase("Minimum To Move: left, quick", 4)]
    [TestCase("Minimum To Move: left, slow", 4)]
    [TestCase("Minimum To Move: left, slow", 40)]
    [TestCase("Minimum To Move: right, quick", 20)]
    [TestCase("Minimum To Move: right, slow", 4)]
    [TestCase("Max Limit", 40)]
    [TestCase("Proportional Gain", 40)]
    [TestCase("Proportional Gain", 400)]
    public async Task A_hand_on_the_wheel_in_any_part_stops_the_run_within_seconds(string part, int afterLoops)
    {
        // No kickout sensor: the step itself has to notice that the wheels no longer answer.
        double grabbedAt = -1;
        int loops = 0, pushedMs = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (grabbedAt < 0 && s.PhaseDescription.StartsWith(part, StringComparison.Ordinal) && f.Steering && ++loops >= afterLoops)
            {
                grabbedAt = f.NowMs;
                f.Hands = f.Angle;
            }
            // Pushing: with a PWM that would move the wheels were they free.
            if (f.Hands != null && f.Steering && Math.Abs(f.Pwm) >= f.BreakawayRight)
                pushedMs += f.LoopMs;
        });

        Assert.That(grabbedAt, Is.GreaterThan(0), "the run reached " + part);
        Assert.That(step.Stage, Is.EqualTo(TuneStage.Idle), step.PhaseResult);
        Assert.That(step.PhaseResult, Does.Contain("on the wheel"));
        Assert.That(step.PhaseResult, Does.Contain("Nothing was changed"));
        Assert.That(_fake.FreeDriveOn, Is.False, "module released");
        Assert.That(_fake.NowMs - grabbedAt, Is.LessThan(9000), "seconds between the grab and the module let go");
        Assert.That(pushedMs, Is.LessThan(2600), "milliseconds the motor pushed against the hand");
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50));
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(180));
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(25));
    }

    /// <summary>
    /// With no kickout sensor the step itself has to notice a hand on the wheel. The wheel is
    /// taken at every tenth of a second of a whole run, one run per moment, and the longest the
    /// motor then goes on pushing without a break (at the PWM that moves the wheels, or more)
    /// is held to a bound. A few chosen moments are no test of this: a first version passed
    /// those and pushed for 22 s at others.
    /// </summary>
    [TestCase("motor")]
    [TestCase("motor with play")]
    [TestCase("late valve, uneven sides")]
    public async Task A_hand_on_the_wheel_at_any_moment_is_let_go_within_2_5_seconds(string steering)
    {
        var rows = new List<(int Pushed, int Loops, string Phase, string Result)>();
        for (int after = 4; after < 2600; after += 4)
        {
            SetUp();
            switch (steering)
            {
                case "motor with play":
                    _fake.BreakawayRight = _fake.BreakawayLeft = 28; _fake.DeadTimeMs = 25; _fake.BacklashDeg = 0.6; _fake.NoiseDeg = 0.02;
                    break;
                case "late valve, uneven sides":
                    _fake.BreakawayRight = 62; _fake.BreakawayLeft = 68; _fake.DegPerSecPerPwm = 0.3; _fake.DeadTimeMs = 100;
                    _fake.LagMs = 80; _fake.MaxRate = 40; _fake.LowHighDeg = 1.5; _fake.NoiseDeg = 0.03;
                    break;
            }
            int loops = 0, run = 0, worstRun = 0;
            string phase = "";
            bool grabbed = false;
            var step = await RunWithAsync((f, st) =>
            {
                if (!grabbed && f.Steering && ++loops >= after)
                {
                    grabbed = true;
                    f.Hands = f.Angle;
                    phase = st.PhaseDescription;
                }
                if (f.Hands != null && f.Steering && Math.Abs(f.Pwm) >= Math.Min(f.BreakawayRight, f.BreakawayLeft))
                    worstRun = Math.Max(worstRun, run += f.LoopMs);
                else
                    run = 0;
            });
            if (grabbed)
                rows.Add((worstRun, after, phase, step.Stage + ": " + step.PhaseResult.Split('\n')[0]));
        }

        Console.WriteLine($"{steering}: {rows.Count} moments, longest push {rows.Max(r => r.Pushed)} ms");
        foreach (var g in rows.GroupBy(r => r.Phase.Split(':')[0]))
            Console.WriteLine($"   {g.Key}: {g.Count()} moments, longest push {g.Max(r => r.Pushed)} ms");
        Assert.That(rows, Has.Count.GreaterThan(250), "the wheel was taken all through the run");
        var worst = rows.MaxBy(r => r.Pushed);
        Assert.That(worst.Pushed, Is.LessThan(2500),
            $"taken after {worst.Loops} loops in '{worst.Phase}' the motor pushed on for {worst.Pushed} ms -> {worst.Result}");
    }

    [Test]
    public void A_pressure_or_current_sensor_with_no_trip_point_is_no_stop_at_the_wheel()
    {
        var a = new AutoSteerConfig { ExternalEnable = 0, PressureSensorEnabled = true, PressureTripPoint = 0 };
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.Screen));
        a.PressureTripPoint = 30;
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.Sensor));
        a.ExternalEnable = 1;
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.SwitchOrSensor));
        var b = new AutoSteerConfig { ExternalEnable = 2 };
        Assert.That(TuneSteeringStepViewModel.StopKindFor(b), Is.EqualTo(TuneStopKind.Switch));
    }

    // The module reads every sensor against one trip point, the pressure sensor's when it is on
    // (PgnBuilder.SensorTripByte): a current sensor set to trip beside a pressure sensor at 0 never
    // lets go, and the step waited for it until it gave up (Sourcery on the review copy of official #765).
    [Test]
    public void A_current_sensor_beside_a_pressure_sensor_with_no_trip_point_is_no_stop_at_the_wheel()
    {
        var a = new AutoSteerConfig { ExternalEnable = 0, PressureSensorEnabled = true, PressureTripPoint = 0,
            CurrentSensorEnabled = true, CurrentTripPoint = 40 };
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.Screen));
        a.PressureSensorEnabled = false;
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.Sensor), "the current sensor alone, at 40 %");
        a.PressureSensorEnabled = true;
        a.PressureTripPoint = 30;
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.Sensor), "both read against the pressure's 30 %");
        var t = new AutoSteerConfig { ExternalEnable = 0, TurnSensorEnabled = true, PressureSensorEnabled = true, PressureTripPoint = 0 };
        Assert.That(TuneSteeringStepViewModel.StopKindFor(t), Is.EqualTo(TuneStopKind.Sensor), "a turn sensor counts up to 255 at most");
    }

    // Judged by the trip point set, not by the byte it is sent as (Sourcery on fork #642): every trip point
    // from 1 to 99 % is a stop, whichever sensor it is.
    [TestCase(true, 1)]
    [TestCase(true, 99)]
    [TestCase(false, 1)]
    [TestCase(false, 99)]
    public void Every_trip_point_set_is_a_stop_at_the_wheel(bool pressure, int percent)
    {
        var a = new AutoSteerConfig { ExternalEnable = 0, PressureSensorEnabled = pressure, CurrentSensorEnabled = !pressure };
        if (pressure) a.PressureTripPoint = percent; else a.CurrentTripPoint = percent;
        Assert.That(TuneSteeringStepViewModel.StopKindFor(a), Is.EqualTo(TuneStopKind.Sensor));
    }

    [Test]
    public async Task Leaving_the_step_in_the_middle_stops_it()
    {
        bool left = false;
        var step = CreateStep();
        typeof(AgOpenWeb.ViewModels.Wizards.WizardStepViewModel).GetProperty("IsActive")!
            .SetValue(step, true);
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.StartsWith("Stop check: switch", StringComparison.Ordinal)) f.SwitchOn = false; };
        await step.RunStopCheckAsync();
        Assume.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
        _fake.SwitchOn = true;
        _fake.Script = f =>
        {
            if (left || !step.PhaseDescription.StartsWith("Max Limit", StringComparison.Ordinal) || !f.Steering) return;
            left = true;
            typeof(AgOpenWeb.ViewModels.Wizards.WizardStepViewModel).GetProperty("IsActive")!
                .SetValue(step, false); // Next / Back / the wizard closing
        };

        await step.RunTuningAsync();

        Assert.That(left, Is.True);
        Assert.That(_fake.FreeDriveOn, Is.False);
        Assert.That(_store.AutoSteer.ProportionalGain, Is.EqualTo(50));
        Assert.That(_store.AutoSteer.MaxPwm, Is.EqualTo(180));
        Assert.That(_store.AutoSteer.MinPwm, Is.EqualTo(25));
    }

    [Test]
    public async Task The_motor_never_drives_after_the_module_was_let_go()
    {
        var step = CreateStep();
        await RunAsync(step);
        Assert.That(_fake.FreeDriveOn, Is.False, "Free Drive released");
        // Once the valve's own lag has run out, the wheels stay where they are: measured at the
        // wheels, whatever the module says.
        _fake.Advance(_fake.DeadTimeMs + (int)(5 * _fake.LagMs) + 500);
        double rest = _fake.Angle;
        _fake.Advance(3000);
        Assert.Multiple(() =>
        {
            Assert.That(_fake.Steering, Is.False, "the module is not steering");
            Assert.That(Math.Abs(_fake.Angle - rest), Is.LessThan(0.05), "the wheels stay still");
        });
    }

    /// <summary>What the step finds on a range of steerings, and how long it takes (run by hand).</summary>
    [Test, Explicit]
    public async Task Report()
    {
        var plants = new (string Name, Action<FakeSteering> Make)[]
        {
            ("motor 28, quick, LHD 3", f => { f.BreakawayRight = f.BreakawayLeft = 28; f.RateAtBreakaway = 1; }),
            ("valve 62, 120 ms late", f => { f.BreakawayRight = f.BreakawayLeft = 62; f.DegPerSecPerPwm = 0.3; f.DeadTimeMs = 120; f.LagMs = 60; f.LowHighDeg = 1.5; f.NoiseDeg = 0.03; }),
            ("valve 90, 200 ms late, slow", f => { f.BreakawayRight = 88; f.BreakawayLeft = 95; f.DegPerSecPerPwm = 0.2; f.DeadTimeMs = 200; f.LagMs = 100; f.LowHighDeg = 1.5; f.NoiseDeg = 0.05; }),
            ("keya 9, play 0.3", f => { f.BreakawayRight = f.BreakawayLeft = 9; f.DegPerSecPerPwm = 0.5; f.DeadTimeMs = 40; f.BacklashDeg = 0.3; f.LowHighDeg = 1.5; f.NoiseDeg = 0.02; }),
            ("motor 35, play 1.0, 60 ms", f => { f.BreakawayRight = f.BreakawayLeft = 35; f.DegPerSecPerPwm = 0.35; f.DeadTimeMs = 60; f.BacklashDeg = 1.0; f.NoiseDeg = 0.05; }),
            ("valve capped 18 deg/s", f => { f.BreakawayRight = f.BreakawayLeft = 50; f.DegPerSecPerPwm = 0.3; f.MaxRate = 18; f.DeadTimeMs = 100; }),
            ("very late valve 350 ms", f => { f.BreakawayRight = f.BreakawayLeft = 70; f.DegPerSecPerPwm = 0.3; f.DeadTimeMs = 350; f.LagMs = 150; f.LowHighDeg = 1.5; }),
            ("valve 62 right, 68 left, 100 ms late", f => { f.BreakawayRight = 62; f.BreakawayLeft = 68; f.DegPerSecPerPwm = 0.3; f.DeadTimeMs = 100; f.LagMs = 80; f.MaxRate = 40; f.LowHighDeg = 1.5; f.NoiseDeg = 0.03; }),
            ("keya 9, slow, play 0.4", f => { f.BreakawayRight = f.BreakawayLeft = 9; f.DegPerSecPerPwm = 0.13; f.DeadTimeMs = 50; f.LagMs = 40; f.BacklashDeg = 0.4; f.LowHighDeg = 1.5; f.NoiseDeg = 0.02; }),
            ("very late valve, 62 right, 85 left", f => { f.BreakawayRight = 62; f.BreakawayLeft = 85; f.DegPerSecPerPwm = 0.3; f.DeadTimeMs = 350; f.LagMs = 150; f.LowHighDeg = 1.5; }),
            ("noisy sensor 0.12", f => { f.BreakawayRight = f.BreakawayLeft = 45; f.DegPerSecPerPwm = 0.3; f.DeadTimeMs = 80; f.NoiseDeg = 0.12; }),
        };
        foreach (var (name, make) in plants)
        {
            SetUp();
            make(_fake);
            var step = CreateStep();
            double t0 = _fake.NowMs;
            await RunAsync(step);
            double took = (_fake.NowMs - t0) / 1000;
            TestContext.Out.WriteLine($"== {name}: {step.Stage} in {took:F0} s, {step.SettingsWrites} settings writes, wheels up to {_fake.MaxExcursion:F1} deg from the start, peak PWM {_fake.PeakPwm}");
            TestContext.Out.WriteLine(step.PhaseResult);
            if (step.Stage == TuneStage.Result)
            {
                var (o4, s4) = StepWithFoundValues(step, 2);
                var (o8, s8) = StepWithFoundValues(step, 8);
                TestContext.Out.WriteLine($"   with these: 2 deg step {o4:F2} past, {s4:F2} s; 8 deg step {o8:F2} past, {s8:F2} s");
            }
        }
    }

    // ------------------------------------------------------------ the arithmetic

    [Test]
    public void Median_of_three_ignores_the_odd_one()
    {
        Assert.That(SteerTuneMath.Median(new[] { 31, 30, 58 }), Is.EqualTo(31));
        Assert.That(SteerTuneMath.Median(new[] { 30, 34 }), Is.EqualTo(32));
    }

    [Test]
    public void The_modules_pwm_follows_the_firmwares_rule()
    {
        // Gain × error + Minimum To Move, never over Max Limit; within LOW_HIGH_DEGREES of the
        // target never over a share of it that starts at 1.2 × Minimum To Move.
        Assert.That(SteerTuneMath.ModulePwm(10, 40, 25, 180, 3), Is.EqualTo(180));
        Assert.That(SteerTuneMath.ModulePwm(-4, 20, 25, 180, 3), Is.EqualTo(105));
        Assert.That(SteerTuneMath.ModulePwm(1, 40, 25, 180, 3), Is.EqualTo(65));
        Assert.That(SteerTuneMath.ModulePwm(1, 100, 25, 180, 3), Is.EqualTo(80));
        Assert.That(SteerTuneMath.ModulePwm(1, 100, 25, 180, 5), Is.EqualTo(60), "a wider band: less");
        Assert.That(SteerTuneMath.ModulePwm(0, 100, 25, 180, 3), Is.EqualTo(0));
    }

    [Test]
    public void The_modules_pwm_with_the_left_right_values_follows_the_firmwares_rule()
    {
        // AutosteerPID.ino (AiO_WEB): the side's Minimum To Move, then the drive above it cut to the
        // side's share. + error = to the right.
        Assert.That(SteerTuneMath.ModulePwm(10, 40, 25, 180, 1.5, 0, 0), Is.EqualTo(SteerTuneMath.ModulePwm(10, 40, 25, 180, 1.5)), "0, 0: as before");
        Assert.That(SteerTuneMath.ModulePwm(-2, 20, 25, 180, 1.5, 0, -10), Is.EqualTo(75), "the left side's own minimum: 40 + 35");
        Assert.That(SteerTuneMath.ModulePwm(2, 20, 25, 180, 1.5, 0, -10), Is.EqualTo(65), "the right side as before");
        Assert.That(SteerTuneMath.ModulePwm(10, 40, 25, 180, 1.5, 30, 0), Is.EqualTo(25 + Math.Round(155 * 0.7)), "the right side at 70 % of its drive");
        Assert.That(SteerTuneMath.ModulePwm(-10, 40, 25, 180, 1.5, 30, 0), Is.EqualTo(180), "the left side as before");
        Assert.That(SteerTuneMath.SideMin(25, 10, true), Is.EqualTo(35));
        Assert.That(SteerTuneMath.SideMin(25, 10, false), Is.EqualTo(25));
        Assert.That(SteerTuneMath.SidePct(-20, false), Is.EqualTo(80));
        Assert.That(SteerTuneMath.SidePct(-20, true), Is.EqualTo(100));
    }

    [Test]
    public void The_pwm_a_run_drove_at_is_its_limit_read_twice()
    {
        // A run: the module not yet driving, then at its limit (84) before the wheels get going, then less as
        // they catch up with the set point (most of the run), a lone 89 (a packet come late, from another
        // moment), and let go. Its median (66) and its upper quartile (70) are both under the limit.
        var run = new List<int> { 0, 12, 84, 84, 84, 70, 66, 66, 66, 66, 66, 66, 89, 66, 66, 30, 0 };
        Assert.That(SteerTuneMath.DrivenPwm(run), Is.EqualTo(84));
        Assert.That(SteerTuneMath.DrivenPwm(new List<int> { 50, 60, 70 }), Is.EqualTo(-1), "no value read twice: nothing read");
        Assert.That(SteerTuneMath.DrivenPwm(new List<int>()), Is.EqualTo(-1));
        Assert.That(SteerTuneMath.DrivenPwm(new List<int> { 0, 12, 0, 30 }), Is.EqualTo(0), "0 read twice: the side was not driven");
    }

    [Test]
    public void The_balance_is_taken_when_the_faster_side_is_driven_at_its_share()
    {
        static TuneSteeringStepViewModel.SideCheck Judge(int fast, int slow, int min, int balance, bool danfoss = false) =>
            TuneSteeringStepViewModel.JudgeBalance(fast, slow, min, balance, danfoss).Verdict;
        const TuneSteeringStepViewModel.SideCheck Taken = TuneSteeringStepViewModel.SideCheck.Taken,
            NotTaken = TuneSteeringStepViewModel.SideCheck.NotTaken, Other = TuneSteeringStepViewModel.SideCheck.Other,
            NotChecked = TuneSteeringStepViewModel.SideCheck.NotChecked;
        // Minimum To Move 46, Max Limit 89, balance left 11: the left side at 46 + 43 x 0.89 = 84.
        Assert.That(Judge(84, 89, 46, -11), Is.EqualTo(Taken), "the firmware takes it");
        Assert.That(Judge(89, 89, 46, -11), Is.EqualTo(NotTaken), "an older firmware drives both sides alike");
        Assert.That(Judge(88, 89, 46, -11), Is.EqualTo(NotTaken), "under halfway: not the balance");
        // Lowered much more than the balance lowers it, or not driven at all, is not the balance either
        // (Sourcery on fork #652): not said to be an older firmware.
        Assert.That(Judge(81, 89, 46, -11), Is.EqualTo(Other), "8 lower where the balance lowers it by 4.7");
        Assert.That(Judge(46, 89, 46, -11), Is.EqualTo(Other), "the faster side not driven above Minimum To Move");
        Assert.That(Judge(30, 89, 46, -11), Is.EqualTo(Other));
        // The slower side lowered instead: a firmware that reads the sides the other way round, not one that does
        // not know the balance (Sourcery on fork #652).
        Assert.That(Judge(89, 84, 46, -11), Is.EqualTo(Other), "the other side 5 lower, where the balance lowers this one by 4.2");
        Assert.That(TuneSteeringStepViewModel.JudgeBalance(89, 84, 46, -11, false).Why, Does.Contain("the slower side was driven 5 PWM lower"));
        Assert.That(Judge(90, 89, 46, -11), Is.EqualTo(NotTaken), "1 the other way is within what the readings read off");
        // A soft start in the module lowers both sides alike: judged against the slower side, not the Max Limit.
        Assert.That(Judge(70, 70, 46, -11), Is.EqualTo(NotTaken));
        Assert.That(Judge(67, 70, 46, -11), Is.EqualTo(Taken));
        Assert.That(Judge(0, 0, 46, -11), Is.EqualTo(NotChecked), "nothing read shows nothing");
        Assert.That(Judge(-1, 89, 46, -11), Is.EqualTo(NotChecked), "the faster side not read twice");
        // The faster side read at 0 with the slower side driven: not driven, which no balance does (Sourcery on
        // fork #652): the balance found is left out, not kept as one the readings could not tell about.
        Assert.That(Judge(0, 89, 46, -11), Is.EqualTo(Other), "the faster side read at 0");
        Assert.That(TuneSteeringStepViewModel.JudgeBalance(0, 89, 46, -11, false).Why, Does.Contain("not driven (PWM 0)"));
        Assert.That(Judge(0, 51, 46, -11), Is.EqualTo(Other), "however small the balance's lowering");
        // A Max Limit just above Minimum To Move: balance left 11 lowers the faster side by 0.5 PWM, which the
        // firmware rounds away. What the module drives can't show it either way.
        Assert.That(Judge(51, 51, 46, -11), Is.EqualTo(NotChecked));
        // A Danfoss valve's display is the drive to within 3 PWM: 4.7 lower can't be told from both alike, 14 can.
        Assert.That(Judge(84, 88, 46, -11, danfoss: true), Is.EqualTo(NotChecked));
        Assert.That(Judge(88, 88, 46, -11, danfoss: true), Is.EqualTo(NotChecked));
        Assert.That(Judge(162, 176, 46, -11, danfoss: true), Is.EqualTo(Taken), "130 above Minimum To Move: 14.3 lower");
        Assert.That(Judge(176, 176, 46, -11, danfoss: true), Is.EqualTo(NotTaken));
        Assert.That(TuneSteeringStepViewModel.JudgeBalance(84, 88, 46, -11, true).Why, Does.Contain("Danfoss"));
    }

    [Test]
    public void A_check_that_could_not_tell_is_not_recorded_as_a_value_refused()
    {
        // Sourcery on fork #652: a check not made (too few readings, a change the display can't show) keeps the value
        // found, so the history must not say it was refused: sidesTaken is left out then, unless another was refused.
        static (TuneSteeringStepViewModel.SideCheck, string)? V(TuneSteeringStepViewModel.SideCheck v) => (v, "");
        const TuneSteeringStepViewModel.SideCheck Taken = TuneSteeringStepViewModel.SideCheck.Taken,
            NotTaken = TuneSteeringStepViewModel.SideCheck.NotTaken, Other = TuneSteeringStepViewModel.SideCheck.Other,
            NotChecked = TuneSteeringStepViewModel.SideCheck.NotChecked;
        Assert.Multiple(() =>
        {
            Assert.That(TuneSteeringStepViewModel.SidesTaken(null, null), Is.Null, "nothing found, nothing checked");
            Assert.That(TuneSteeringStepViewModel.SidesTaken(V(Taken), null), Is.True);
            Assert.That(TuneSteeringStepViewModel.SidesTaken(V(Taken), V(Taken)), Is.True);
            Assert.That(TuneSteeringStepViewModel.SidesTaken(V(NotChecked), null), Is.Null, "unknown is not a refusal");
            Assert.That(TuneSteeringStepViewModel.SidesTaken(V(Taken), V(NotChecked)), Is.Null);
            Assert.That(TuneSteeringStepViewModel.SidesTaken(null, V(NotTaken)), Is.False);
            Assert.That(TuneSteeringStepViewModel.SidesTaken(V(NotChecked), V(Other)), Is.False, "one refused is a refusal");
            Assert.That(TuneSteeringStepViewModel.SidesTaken(V(Taken), V(NotTaken)), Is.False);
        });
    }

    [Test]
    public void The_extra_minimum_to_move_is_taken_from_halfway_and_not_checked_under_what_the_display_shows()
    {
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(49, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Taken));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(45, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.NotTaken));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(null, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.NotChecked),
            "too few readings: not said to be an older firmware");
        // A Danfoss valve's display: 4 more is within what it reads off, 10 more is not.
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(45, 45, 4, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.NotChecked));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(53, 45, 10, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Taken));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(48, 45, 10, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.NotTaken));
        // Driven with much more than the extra adds is not the extra either (Sourcery on fork #652): up to one and
        // a half times it and the reading's own error above the setting.
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(51, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Taken));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(52, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Other));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(60, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Other));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(60, 45, 4, false).Why, Does.Contain("15 above the setting, where the extra adds 4"));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(63, 45, 10, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Taken));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(64, 45, 10, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Other));
        // Taken off that side, half the extra or more under the setting: a firmware that reads the sides the other
        // way round (Sourcery on fork #652), not an older one.
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(41, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Other));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(41, 45, 4, false).Why, Does.Contain("4 under the setting, where the extra adds 4"));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(44, 45, 4, false).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.NotTaken));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(40, 45, 10, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.Other));
        Assert.That(TuneSteeringStepViewModel.JudgeMinExtra(41, 45, 10, true).Verdict, Is.EqualTo(TuneSteeringStepViewModel.SideCheck.NotTaken));
    }

    [Test]
    public void The_notes_say_which_left_right_value_is_left_out_and_which_kept()
    {
        const TuneSteeringStepViewModel.SideCheck Taken = TuneSteeringStepViewModel.SideCheck.Taken,
            NotTaken = TuneSteeringStepViewModel.SideCheck.NotTaken, Other = TuneSteeringStepViewModel.SideCheck.Other,
            NotChecked = TuneSteeringStepViewModel.SideCheck.NotChecked;
        static List<string> Notes(int balance, TuneSteeringStepViewModel.SideCheck? b, int extra, TuneSteeringStepViewModel.SideCheck? e) =>
            TuneSteeringStepViewModel.SidesNotes(balance, b is { } bv ? (bv, "why b") : null, extra, e is { } ev ? (ev, "why e") : null);

        Assert.That(Notes(0, null, 0, null), Is.Empty, "nothing found, nothing said");
        Assert.That(Notes(-11, Taken, 3, Taken), Is.Empty);
        Assert.That(Notes(-11, NotTaken, 3, NotTaken), Is.EqualTo(new[] { TuneSteeringStepViewModel.OldFirmwareText }));
        Assert.That(Notes(-11, NotTaken, 0, null), Is.EqualTo(new[] { TuneSteeringStepViewModel.OldFirmwareText }));
        Assert.That(Notes(-11, Other, 3, NotTaken), Is.EqualTo(new[] { TuneSteeringStepViewModel.OtherFirmwareText }));
        Assert.That(Notes(0, null, -3, Other), Is.EqualTo(new[] { TuneSteeringStepViewModel.OtherFirmwareText }));
        Assert.That(Notes(-11, Taken, -3, Other).Single(), Does.StartWith(
            "The module drove with the left side's own Minimum To Move differently from the firmware it is made for (AiO_WEB of 30 Nov 2026), so it stays at 0; Slow the Faster Side is kept."));
        Assert.That(Notes(-11, NotChecked, 3, NotTaken), Is.EqualTo(new[]
        {
            TuneSteeringStepViewModel.PartlyTakenText("the right side's own Minimum To Move", NotTaken, "Slow the Faster Side"),
            TuneSteeringStepViewModel.NotCheckedText("why b", "Slow the Faster Side"),
        }));
        Assert.That(Notes(-11, NotChecked, 3, NotChecked), Is.EqualTo(new[] { TuneSteeringStepViewModel.NotCheckedText("why b; why e") }));
        Assert.That(Notes(-11, Taken, 3, NotChecked).Single(), Does.StartWith("The right side's own Minimum To Move could not be checked (why e), so it is kept as found."));
    }

    [Test]
    public void A_sample_reads_the_modules_data_and_the_time_it_came_as_one()
    {
        // Read one after the other, a PGN 253 coming between the data and its time paired the last reading's PWM
        // with the next one's stamp, and the check counted that PWM as the next reading (Sourcery on fork #652).
        // The step reads them as one from the service.
        // Its age is by the monotonic stamp it came off its socket with, not the time of day: here the time of
        // day says it came an hour from now (a clock set back since), which read as just come (Sourcery on fork #652).
        var at = DateTime.UtcNow.AddHours(1);
        long received = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency / 5; // 200 ms ago
        var read = new AgOpenWeb.Models.SteerModuleData(1.5, 0, 0, false, false, false, false, 61);
        _autoSteer.LastSteerReading.Returns((read, at, received));
        _autoSteer.LastSteerData.Returns(read with { PwmDisplay = 62 });
        _autoSteer.LastSteerDataUtc.Returns(at.AddMilliseconds(10));
        var step = new TuneSteeringStepViewModel(_configService, new InlineUiDispatcher(), _autoSteer);

        var (data, stamp, ageMs) = step.ReadModule();

        Assert.Multiple(() =>
        {
            Assert.That((data.PwmDisplay, stamp), Is.EqualTo(((byte)61, received)));
            Assert.That(ageMs, Is.InRange(200.0, 2000.0), "200 ms old, whatever the time of day says");
        });
    }

    [Test]
    public void The_minimum_to_move_the_module_drove_with_is_its_pwm_less_gain_times_error()
    {
        // Gain 2: the PWM is the whole part of 2 x error plus the side's Minimum To Move (48 here).
        var held = new List<(double, int)> { (0.75, 49), (0.74, 49), (0.76, 49), (0.71, 49), (0.75, 49) };
        Assert.That(SteerTuneMath.MinToMoveSeen(held, 2, 1.5), Is.EqualTo(48));
        // Wheels that moved on towards the set point: the module drives less, the minimum is the same.
        var moving = new List<(double, int)> { (0.75, 49), (0.6, 49), (0.52, 49), (1.1, 50), (1.0, 50) };
        Assert.That(SteerTuneMath.MinToMoveSeen(moving, 2, 1.5), Is.EqualTo(48));
        // Under gain x error 1 the firmware asks nothing; past the set point, or no PWM, is not read.
        var none = new List<(double, int)> { (0.4, 0), (-0.2, 46), (0.3, 49), (0.75, 0) };
        Assert.That(SteerTuneMath.MinToMoveSeen(none, 2, 1.5), Is.Null);
    }

    [Test]
    public void The_balance_is_the_speed_for_each_pwm_above_each_sides_first_movement()
    {
        // Right 1.5 times as fast above its first movement: the right driven at 67 %.
        var levels = new List<(int Pwm, double Right, double Left)> { (80, 15, 10), (100, 22.5, 15), (125, 31.9, 21.3) };
        var (balance, ratio) = SteerTuneMath.Balance(levels, 40, 40, 0.10);
        Assert.That(balance, Is.EqualTo(33));
        Assert.That(ratio, Is.EqualTo(1.5).Within(0.01));
        // The same speed for each PWM above two different first movements: no balance.
        var even = new List<(int, double, double)> { (80, 10, 5.5), (100, 15, 10.5) };
        Assert.That(SteerTuneMath.Balance(even, 40, 58, 0.10).Balance, Is.EqualTo(0));
        // Within 10 %: none; the left faster: minus; never past 50.
        Assert.That(SteerTuneMath.Balance(new List<(int, double, double)> { (100, 16, 15) }, 40, 40, 0.10).Balance, Is.EqualTo(0));
        Assert.That(SteerTuneMath.Balance(new List<(int, double, double)> { (100, 10, 15) }, 40, 40, 0.10).Balance, Is.EqualTo(-33));
        Assert.That(SteerTuneMath.Balance(new List<(int, double, double)> { (100, 40, 10) }, 40, 40, 0.10).Balance, Is.EqualTo(50));
        // A level with a side that hardly moved says nothing.
        Assert.That(SteerTuneMath.Balance(new List<(int, double, double)> { (100, 0.5, 15) }, 40, 40, 0.10), Is.EqualTo((0, 1.0)));
    }

    [Test]
    public void A_balance_held_to_50_says_how_much_faster_the_faster_side_still_is()
    {
        // 4 times as fast, held to 50: still faster at the Max Limit, and the note says so (Sourcery
        // on fork #407: it said the sides answer alike). Evened: they answer alike.
        var (balance, ratio) = SteerTuneMath.Balance(new List<(int, double, double)> { (100, 40, 10) }, 40, 40, 0.10);
        Assert.That(balance, Is.EqualTo(50));
        string held = TuneSteeringStepViewModel.BalanceNote(ratio, balance, 125, 2.0);
        Assert.That(held, Does.Contain("the most the module takes").And.Contain("at PWM 125 still turns about 2.00 times as fast"));
        string evened = TuneSteeringStepViewModel.BalanceNote(1.5, 33, 125, 1.02);
        Assert.That(evened, Does.EndWith("so both sides answer alike."));
    }

    [Test]
    public void A_balance_whose_speeds_at_the_max_limit_cannot_be_read_says_so()
    {
        // Sourcery on fork #513: a side under 0.5 deg/s at the Max Limit gives FasterAtPwm 0, and the
        // note gave the balance's own estimate as the speed there. It says it could not be read.
        var levels = new List<(int Pwm, double Right, double Left)>
            { (80, 0.8 * 40, 0.2 * 22), (100, 0.8 * 60, 0.2 * 42), (125, 0.8 * 85, 0.2 * 67) };
        var (balance, ratio) = SteerTuneMath.Balance(levels, 40, 58, 0.10);
        double still = SteerTuneMath.FasterAtPwm(levels, 40, 130, 125, 36, balance, 0);
        Assert.That(still, Is.EqualTo(0), "the left does not move at PWM 125: nothing read");
        string note = TuneSteeringStepViewModel.BalanceNote(ratio, balance, 125, still);
        Assert.That(note, Does.Contain("could not be read"));
        Assert.That(note, Does.Not.Contain("still turns about").And.Not.Contain("answer alike"));
    }

    [Test]
    public void What_is_left_after_the_balance_is_read_at_the_max_limit_from_the_speeds_measured()
    {
        // Sourcery on fork #464: the right 0.8 deg/s for each PWM above 40, the left 0.2 above 58.
        // The balance is 4 times per PWM above each side's first movement, held to 50; scaled by the
        // balance that read twice as fast, but at the Max Limit 125 the module drives the right at
        // 36 + 50 % of 89 (80) and the left, its own Minimum To Move 54, at 125: 32 against 13.4.
        var levels = new List<(int Pwm, double Right, double Left)>
            { (80, 0.8 * 40, 0.2 * 22), (100, 0.8 * 60, 0.2 * 42), (125, 0.8 * 85, 0.2 * 67) };
        var (balance, ratio) = SteerTuneMath.Balance(levels, 40, 58, 0.10);
        Assert.That(balance, Is.EqualTo(50));
        Assert.That(ratio, Is.EqualTo(4.0).Within(0.01));
        int extra = TuneSteeringStepViewModel.SideExtraFor(40, 58);
        Assert.That(SteerTuneMath.FasterAtPwm(levels, 40, 58, 125, 36, balance, extra), Is.EqualTo(32 / 13.4).Within(0.01));
        // Even sides, evened by the balance: about 1. A side that does not move there: 0, nothing read.
        var even = new List<(int Pwm, double Right, double Left)> { (80, 15, 10), (100, 22.5, 15), (125, 31.9, 21.3) };
        Assert.That(SteerTuneMath.FasterAtPwm(even, 40, 40, 125, 37, 33, 0), Is.EqualTo(1.0).Within(0.05));
        Assert.That(SteerTuneMath.FasterAtPwm(levels, 40, 130, 125, 36, balance, 0), Is.EqualTo(0));
    }

    [Test]
    public void A_sides_extra_minimum_to_move_is_the_difference_of_the_first_movements()
    {
        Assert.That(TuneSteeringStepViewModel.SideExtraFor(40, 58), Is.EqualTo(-18), "the left needs more");
        Assert.That(TuneSteeringStepViewModel.SideExtraFor(36, 39), Is.EqualTo(-3), "a tester's Puma: 3 more to the left");
        Assert.That(TuneSteeringStepViewModel.SideExtraFor(62, 64), Is.EqualTo(0), "within what the search reads");
        Assert.That(TuneSteeringStepViewModel.SideExtraFor(100, 104), Is.EqualTo(0), "under 5 % of the lower");
        Assert.That(TuneSteeringStepViewModel.SideExtraFor(30, 110), Is.EqualTo(-50), "never past 50");
        Assert.That(SteerTuneMath.Side(12), Is.EqualTo("right 12"));
        Assert.That(SteerTuneMath.Side(-8), Is.EqualTo("left 8"));
        Assert.That(SteerTuneMath.Side(0), Is.EqualTo("0"));
    }

    [Test]
    public void Slope_is_the_speed_of_a_steady_turn()
    {
        var pts = Enumerable.Range(0, 10).Select(i => (X: i * 0.03, Y: 1.5 + i * 0.03 * 22.0)).ToList();
        Assert.That(SteerTuneMath.Slope(pts), Is.EqualTo(22.0).Within(1e-6));
    }

    [Test]
    public void Step_response_reads_overshoot_crossings_and_settling()
    {
        // 4° step: up in 0.2 s, 0.8° past, back to the target and still from 0.4 s.
        var s = new List<(double T, double Moved)>();
        for (int i = 0; i <= 10; i++) s.Add((i * 0.02, i * 0.48));          // 0 … 4.8 at 0.2 s
        for (int i = 1; i <= 10; i++) s.Add((0.2 + i * 0.02, 4.8 - i * 0.08)); // back to 4.0 at 0.4 s
        for (int i = 1; i <= 20; i++) s.Add((0.4 + i * 0.02, 4.0));

        var r = SteerTuneMath.StepResponse(s, 4.0);

        Assert.That(r.OvershootDeg, Is.EqualTo(0.8).Within(1e-6));
        Assert.That(r.Crossings, Is.EqualTo(1));
        Assert.That(r.Reached, Is.True);
        Assert.That(r.SettleSeconds, Is.EqualTo(0.34).Within(0.03));
        Assert.That(r.FinalErrorDeg, Is.EqualTo(0).Within(1e-6));
    }

    [Test]
    public void Swinging_across_the_target_counts_every_crossing()
    {
        var s = new List<(double T, double Moved)>();
        for (int i = 0; i < 60; i++) s.Add((i * 0.02, 4.0 + Math.Sin(i * 0.5) * 1.0));
        Assert.That(SteerTuneMath.Crossings(s, 4.0), Is.GreaterThanOrEqualTo(3));
    }

    [Test]
    public void Pwm_for_the_wanted_speed_lies_between_the_two_levels_around_it()
    {
        var levels = new List<(int Pwm, double Speed)> { (80, 10), (100, 20), (125, 30) };
        Assert.That(SteerTuneMath.PwmForSpeed(levels, 25, 60), Is.EqualTo(113));
        // First level already fast enough: on the line from the PWM that starts the wheels.
        Assert.That(SteerTuneMath.PwmForSpeed(new List<(int, double)> { (100, 40) }, 20, 60), Is.EqualTo(80));
        // The speed at a PWM, on the same lines: from the start of movement to each level.
        Assert.That(SteerTuneMath.SpeedAtPwm(new List<(int, double)> { (100, 40) }, 80, 60), Is.EqualTo(20).Within(1e-9));
        Assert.That(SteerTuneMath.SpeedAtPwm(new List<(int, double)> { (100, 40), (150, 60) }, 125, 60), Is.EqualTo(50).Within(1e-9));
        Assert.That(SteerTuneMath.SpeedAtPwm(new List<(int, double)> { (100, 40) }, 200, 60), Is.EqualTo(40), "not past the last level");
        Assert.That(SteerTuneMath.SpeedAtPwm(new List<(int, double)> { (100, 40) }, 50, 60), Is.EqualTo(0), "below the start");
    }

    [Test]
    public void The_knee_is_the_lowest_pwm_with_most_of_the_top_speed()
    {
        // A tester's proportional valve on a load-sensing block (17 Nov 2026), standing still:
        // first movement at 52, then 11.6, 15.0, 16.1, 17.7 and 17.7°/s. 90 % of 17.7 is 15.9,
        // between 103 and 129; the step took 162 (3.9 A on a 2.5 A coil) for 2°/s more.
        var levels = new List<(int Pwm, double Speed)> { (82, 11.6), (103, 14.95), (129, 16.05), (162, 17.65), (203, 17.65) };
        var (pwm, speed, top) = SteerTuneMath.Knee(levels, 0.9, 52);
        Assert.That(top, Is.EqualTo(17.65));
        Assert.That(pwm, Is.EqualTo(126));
        Assert.That(speed, Is.EqualTo(15.9).Within(0.05));
        // A hard limit: the knee is where the speed stops rising.
        var (hard, _, _) = SteerTuneMath.Knee(new List<(int, double)> { (80, 9), (100, 15), (125, 18), (157, 18) }, 0.9, 50);
        Assert.That(hard, Is.EqualTo(110));
        // Already fast at the first level: on the line from the start of movement.
        var (first, _, _) = SteerTuneMath.Knee(new List<(int, double)> { (100, 20), (125, 20.5) }, 0.9, 60);
        Assert.That(first, Is.EqualTo(97));
    }

    // ------------------------------------------------------------ the calibration history (fork only)

    [Test]
    public async Task Every_value_measured_is_kept_in_the_calibration_history_and_what_was_done_with_it()
    {
        // Renato's rule: the first movement each side, the wheel speed at each PWM and each gain tried are kept,
        // though only Minimum To Move, Max Limit and the gain become settings.
        var step = CreateStep();
        await RunAsync(step);
        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);

        var found = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.Multiple(() =>
        {
            Assert.That(found.Outcome, Is.EqualTo(CalibrationOutcomes.Found));
            Assert.That(found.Summary, Does.StartWith("Found Minimum To Move " + step.FoundMinPwm));
            Assert.That(found.Get("rightFirstMovementPwm"), Is.EqualTo(step.MinRightPwm));
            Assert.That(found.Get("leftFirstMovementPwm"), Is.EqualTo(step.MinLeftPwm));
            Assert.That(found.Get("rightQuickPwm"), Is.Not.Null);
            Assert.That(found.Get("leftStillPwm"), Is.Not.Null);
            Assert.That(found.Get("minPwmBefore"), Is.EqualTo(25));
            Assert.That(found.Get("maxPwmBefore"), Is.EqualTo(180));
            Assert.That(found.Get("kpBefore"), Is.EqualTo(50));
            Assert.That(found.Get("speedKmh"), Is.Not.Null);
            Assert.That(found.Tables["wheelSpeed"].Columns, Is.EqualTo(new[] { "pwm", "rightDegS", "leftDegS" }));
            Assert.That(found.Tables["wheelSpeed"].Rows, Is.Not.Empty);
            Assert.That(found.Tables["gains"].Rows.Select(r => r[0]), Does.Contain((double)step.FoundKp));
            Assert.That(found.Notes, Has.Some.StartsWith("first movement right: PWM"));
            // Both sides alike here: no left / right value found, so none checked or said taken (Sourcery on fork #652).
            Assert.That((step.FoundSideBalance, step.FoundSideMinExtra), Is.EqualTo((0, 0)));
            Assert.That(found.Get("sidesFound"), Is.EqualTo(0));
            Assert.That(found.Get("sidesTaken"), Is.Null);
        });

        step.AcceptCommand.Execute(null);

        var taken = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.That(taken.Outcome, Is.EqualTo(CalibrationOutcomes.Taken));
        Assert.That(taken.Get("kp"), Is.EqualTo(step.FoundKp));
        Assert.That(taken.Get("foundMaxPwm"), Is.EqualTo(step.FoundMaxPwm));
    }

    [Test]
    public async Task Keeping_the_old_values_is_kept_in_the_history_too()
    {
        var step = CreateStep();
        await RunAsync(step);
        Assume.That(step.Stage, Is.EqualTo(TuneStage.Result), step.PhaseResult);

        step.DiscardCommand.Execute(null);

        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.That(r.Outcome, Is.EqualTo(CalibrationOutcomes.KeptOld));
        Assert.That(r.Get("kp"), Is.EqualTo(50));
        Assert.That(r.Get("foundKp"), Is.EqualTo(step.FoundKp));
    }

    [Test]
    public async Task A_run_stopped_keeps_what_it_had_measured()
    {
        bool pressed = false;
        int loops = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (pressed || !s.PhaseDescription.StartsWith("Max Limit", StringComparison.Ordinal) || !f.Steering || ++loops < 40) return;
            pressed = true;
            s.StopTestCommand.Execute(null);
        });
        Assume.That(pressed, Is.True);

        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.That(r.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
        Assert.That(r.Summary, Does.StartWith("Stopped."));
        Assert.That(r.Get("rightQuickPwm"), Is.Not.Null, "the first movement was measured before the stop");
        Assert.That(r.Notes, Has.Some.StartsWith("first movement left"));
        Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(1), "one record a run");
    }

    [TestCase(true, TestName = "A_run_stopped_in_the_left_right_check_keeps_what_it_had_read(balance)")]
    [TestCase(false, TestName = "A_run_stopped_in_the_left_right_check_keeps_what_it_had_read(minimum to move)")]
    public async Task A_run_stopped_in_the_left_right_check_keeps_what_it_had_read(bool balance)
    {
        // Sourcery on fork #652: a check stopped part way (Stop, a kickout, the screen gone) kept nothing of the
        // module's PWM it had read; a check that ends keeps it, and every value a calibration measures is kept.
        if (balance)
        {
            _fake.BreakawayRight = _fake.BreakawayLeft = 40;
            _fake.RightRateScale = 1.5;
        }
        else
        {
            _fake.BreakawayRight = 40;
            _fake.BreakawayLeft = 58;
        }
        bool pressed = false;
        int loops = 0;
        var reported = new HashSet<int>(); // every PWM the module reported in the check
        var step = await RunWithAsync((f, s) =>
        {
            if (pressed || !s.PhaseDescription.StartsWith("Left / right", StringComparison.Ordinal) || !f.Steering
                || f.SidesSent.Count == 0 || (balance ? f.SidesSent[^1].Balance : f.SidesSent[^1].Extra) == 0) return;
            reported.Add(Math.Abs(f.Pwm)); // PGN 253 shows the size of the drive
            // The balance: well into its drives; the extra: into its hold, the set point held 0.75° off the wheels.
            if (!balance && Math.Abs(Math.Abs(f.SetPoint - f.Angle) - TuneSteeringStepViewModel.SideCheckDeg) > 0.25) return;
            if (++loops < (balance ? 60 : 14)) return;
            pressed = true;
            s.StopTestCommand.Execute(null);
        });
        Assume.That(pressed, Is.True, step.PhaseResult);

        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.Multiple(() =>
        {
            Assert.That(r.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(r.Get("sideCheckStopped"), Is.EqualTo(1));
            if (balance)
            {
                Assert.That(r.Get("sideCheckRightReadings")!.Value + r.Get("sideCheckLeftReadings")!.Value, Is.GreaterThan(0), "the module's readings counted");
                // What the module drove at, as it reported it: each side a PWM it reported (or -1, none read twice yet),
                // one of them read, never above the Max Limit checked at (Sourcery on fork #652: not a placeholder).
                double pr = r.Get("sideCheckRightPwm")!.Value, pl = r.Get("sideCheckLeftPwm")!.Value;
                Assert.That(Math.Max(pr, pl), Is.GreaterThan(0), "a PWM it drove at");
                foreach (double p in new[] { pr, pl })
                    Assert.That(p == -1 || (reported.Contains((int)p) && p <= r.Get("sideCheckPwm")), Is.True,
                        $"{p} is a PWM the module reported ({string.Join(", ", reported.Order())}), at most {r.Get("sideCheckPwm")}");
                Assert.That(r.Notes, Has.Some.Contains("left / right check at PWM").And.Contains("stopped part way"));
            }
            else
            {
                Assert.That(r.Get("sideCheckSamples"), Is.GreaterThan(0), "the module's readings counted");
                // The module takes the extra here, so the Minimum To Move it drove that side with is the setting and
                // the extra: worked out from its readings, not the -1 of none (Sourcery on fork #652).
                Assert.That(r.Get("sideCheckMinSeen"),
                    Is.EqualTo(r.Get("sideCheckMinWithout")!.Value + Math.Abs(r.Get("sideCheckMinExtra")!.Value)),
                    string.Join(" | ", r.Notes));
                Assert.That(r.Notes, Has.Some.Contains("left / right check, Minimum To Move").And.Contains("stopped part way"));
            }
            Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(1), "one record a run");
        });
    }

    [Test]
    public async Task A_run_stopped_after_its_drives_keeps_how_late_the_steering_answered()
    {
        // Sourcery on fork #422: reactionS was written only on the path that found the values. Sourcery on fork #492:
        // and it must be the steering's own: the wheels start 0.3 s after each drive here (its dead time), and move
        // the 0.3° that counts as moving a few hundredths of a second later.
        _fake.DeadTimeMs = 300;
        bool pressed = false;
        int loops = 0;
        var step = await RunWithAsync((f, s) =>
        {
            if (pressed || !s.PhaseDescription.StartsWith("Proportional Gain", StringComparison.Ordinal) || ++loops < 5) return;
            pressed = true;
            s.StopTestCommand.Execute(null);
        });
        Assume.That(pressed, Is.True);

        var r = _store.Calibrations.Latest(CalibrationKinds.TuneSteering)!;
        Assert.That(r.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
        Assert.That(r.Get("reactionS"), Is.Not.Null.And.InRange(0.30, 0.40), "the Max Limit drives timed the steering before the stop");
    }

    [Test]
    public async Task A_log_that_throws_never_leaves_the_stop_check_stuck()
    {
        // Sourcery on fork #287: the stop check's start is logged before its try, and a log that threw there left
        // the step running with the stop check set: Start did nothing after it.
        var step = CreateStep();
        step.Log = _ => throw new InvalidOperationException("the log is full");
        _fake.Script = f => { if (f.Steering && step.PhaseDescription.StartsWith("Stop check: switch", StringComparison.Ordinal)) f.SwitchOn = false; };

        await step.RunStopCheckAsync();

        Assert.That(step.Stage, Is.EqualTo(TuneStage.StopChecked), step.PhaseResult);
    }
}
