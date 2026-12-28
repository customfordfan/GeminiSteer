// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using AgOpenWeb.ViewModels.Wizards.SteerWizard;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The steer wizard's Roll step: the tractor's roll zero by turning round (fork only; a tester's yard that looks level and
/// is not, 8 Dec 2026). The tractor's fixes as the GPS service gives them (the roll already calibrated by the parser:
/// invert, then less the zero), the first way measured standing still, the tractor turned round with its rear wheels on
/// the same marks, the second way, and the zero kept in the step and the live setting, told and kept in the calibration
/// history. The rule itself is <c>ImplementRollTurnZeroTests</c> (Models). The Tractor Roll Zero card (12 Dec 2026, opened
/// from Tools › Roll Correction and Vehicle › Roll) runs the same: its zero saved with the vehicle profile at once, its run
/// stopped when the card closes, not when the wizard's step does.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class TractorRollTurnZeroTests
{
    // a place of no one's
    private const double Lat0 = 40.0, Lon0 = -8.0, R = 6_371_000;
    // the receiver mounted 1.1° off, on ground that tilts 2.4° right side down the first way; its antenna 1.5 m ahead of
    // the rear axle and 0.3 m right of the centre
    private const double Mount = 1.1, Ground = 2.4, Ahead = 1.5, Right = 0.3;

    private ConfigurationStore _store = null!;
    private IGpsService _gps = null!;
    private ManualUiTimer _timer = null!;
    private TractorRollTurnZeroService _service = null!;
    private RollCalibrationStepViewModel _step = null!;
    private IConfigurationService _config = null!;
    private long _now;

    private sealed class OneTimerFactory(ManualUiTimer timer) : IUiTimerFactory
    {
        public IUiTimer Create() => timer;
    }

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);
        _store.ActiveVehicleProfileName = "Maxxum 135";
        _store.Ahrs.RollZero = -0.4;   // the zero from before, on ground that looked level
        _store.Vehicle.AntennaPivot = Ahead;
        _store.Vehicle.AntennaOffset = Right;
        _gps = Substitute.For<IGpsService>();
        _timer = new ManualUiTimer();
        _now = 1_000_000;
        _oneAntenna = false;   // the fixture is one object for every test
        _imuHeading = true;
        Build(new InlineUiDispatcher());
    }

    private void Build(IUiDispatcher host, ILogger<TractorRollTurnZeroService>? logger = null)
    {
        _config = Substitute.For<IConfigurationService>();
        _config.Store.Returns(_store);
        AnswerSaves();
        _service = new TractorRollTurnZeroService(_gps, _store, host, new OneTimerFactory(_timer),
            logger ?? NullLogger<TractorRollTurnZeroService>.Instance, _config) { NowMs = () => _now };
        _service.Start();
        _step = new RollCalibrationStepViewModel(_config) { RollTurn = _service };
        _step.IsActive = true;
    }

    // What the save tells this save's caller (IConfigurationService.SaveProfiles with a ProfilesSaveOutcome): the vehicle
    // profile not written, every save done, and a throw after that; set by a test, a save that worked by definition.
    private bool _saveNotSaved, _saveWritten;
    private Exception? _saveThrows;

    private void AnswerSaves()
    {
        _saveNotSaved = false;
        _saveWritten = false;
        _saveThrows = null;
        _config.When(c => c.SaveProfiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>())).Do(ci =>
        {
            var outcome = ci.Arg<ProfilesSaveOutcome>();
            outcome.VehicleProfileNotSaved = _saveNotSaved;
            outcome.ProfilesWritten = _saveWritten;
            if (_saveThrows != null) throw _saveThrows;
        });
    }

    // One fix of the tractor's: its rear axle's middle at (e, n) metres, its roll as sent, as the GPS service gives it
    // (calibrated with the settings in use, as the parser does).
    private GpsData Fix(double e, double n, double headingDeg, double sentRoll, int quality = 4, double speedMps = 0.01,
        bool dual = true, bool rollRead = true)
    {
        double h = headingDeg * Math.PI / 180;
        double ae = e + Right * Math.Cos(h) + Ahead * Math.Sin(h);
        double an = n - Right * Math.Sin(h) + Ahead * Math.Cos(h);
        double r = _store.Ahrs.IsRollInvert ? -sentRoll : sentRoll;
        bool one = _oneAntenna && dual;   // one antenna: no antennas' heading, the IMU's own (north its own) when it has one
        return new GpsData
        {
            CurrentPosition = new Position
            {
                Latitude = Lat0 + an / R * 180 / Math.PI,
                Longitude = Lon0 + ae / (R * Math.Cos(Lat0 * Math.PI / 180)) * 180 / Math.PI,
                Heading = headingDeg - _store.Connections.DualHeadingOffset,   // as the receiver sends it
                Speed = speedMps,
            },
            FixQuality = quality,
            HasDualHeading = dual && !one,
            ImuValid = one && _imuHeading,
            ImuHeading = one && _imuHeading ? (headingDeg + ImuNorth) % 360 : 99999,
            ImuRoll = rollRead ? r - _store.Ahrs.RollZero : 0,
            RollRead = rollRead,
            RollSent = rollRead ? sentRoll : double.NaN,
        };
    }

    // One antenna and an IMU (21 Dec 2026): the fixes carry no antennas' heading, only the IMU's, whose north is its own
    // (ImuNorth on from the true one); with no IMU heading, none.
    private bool _oneAntenna, _imuHeading = true;
    private const double ImuNorth = 37;

    // The tractor driven forwards onto (e, n), its rear axle's middle, along headingDeg: the last metres at 1 m/s, fixes
    // at 10 Hz, as the tractor is driven onto the marks before the press.
    private void DriveOnto(double e, double n, double headingDeg, double metres = 5, double sentRoll = Ground + Mount)
    {
        double h = headingDeg * Math.PI / 180;
        for (int i = (int)Math.Round(metres * 10); i > 0; i--)
        {
            double back = i / 10.0;
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps,
                Fix(e - back * Math.Sin(h), n - back * Math.Cos(h), headingDeg, sentRoll, speedMps: 1));
            _now += 100;
        }
    }

    // The tractor standing: fixes at 10 Hz for 10 s and a tenth, heard as the GPS service raises them.
    // With card, the Tractor Roll Zero card open says so every second, as the page does.
    private void Stand(double sentRoll, double headingDeg, double e = 0, double n = 0, int fixes = 101,
        Func<int, GpsData, GpsData>? spoil = null, double noise = 0.04, bool card = false)
    {
        for (int i = 0; i < fixes; i++)
        {
            if (card && i % 10 == 0) _service.WatchCard();
            var fix = Fix(e, n, headingDeg, sentRoll + noise * Math.Sin(i * 1.7));
            if (spoil != null) fix = spoil(i, fix);
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, fix);
            _now += 100;
        }
        _now -= 100;
    }

    // The tractor standing a second longer, its roll sent as sentRoll: fixes at 10 Hz heard as the GPS service raises
    // them, the last second's all of them (Zero Now and Zero Roll take the level from those).
    private void Rolls(double sentRoll, int count = 10)
    {
        for (int i = 0; i < count; i++)
        {
            _now += 100;
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, sentRoll));
        }
    }

    private void Press(string command)
    {
        var c = (System.Windows.Input.ICommand)_step.GetType().GetProperty(command + "Command")!.GetValue(_step)!;
        c.Execute(null);
        _now += 50;
    }

    [Test]
    public void Turned_round_on_the_rear_wheels_marks_the_zero_is_the_mean_of_the_two_ways_and_the_step_s()
    {
        Press("TurnRoundStart");
        Assert.That(_step.TestResult, Does.StartWith("Measuring the first way"));
        Stand(Ground + Mount, 95);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.TurnRound));
            Assert.That(_service.View.FirstDeg, Is.EqualTo(Ground + Mount).Within(0.02), "the roll as sent, not as shown");
            Assert.That(_step.TestResult, Does.StartWith("First way"));
        });

        // turned round, the rear wheels on the marks swapped: the antenna 3 m along and 0.6 m across from where it was
        _now += 30_000;
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0.05, -0.1, 275, -Ground + Mount));
        _timer.Fire();
        var v = _service.View;
        Assert.Multiple(() =>
        {
            Assert.That(v.Checks.HasFlag(RollTurnChecks.TurnedRound | RollTurnChecks.SameSpot), Is.True, v.Checks.ToString());
            Assert.That(v.OffRoundDeg, Is.EqualTo(0).Within(1e-6));
            Assert.That(Math.Abs(v.AcrossM), Is.LessThan(0.15), "the rear axle, not the antenna");
            Assert.That(Math.Abs(v.AlongM), Is.LessThan(0.15));
        });

        Press("TurnRoundSecond");
        Assert.That(_step.TestResult, Does.StartWith("Measuring the second way"));
        Stand(-Ground + Mount, 275, 0.05, -0.1);

        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "the live setting the parser takes off");
            Assert.That(_step.RollZero, Is.EqualTo(_store.Ahrs.RollZero), "the step's own zero");
            Assert.That(_step.ZeroDone, Is.True, "the Finish page counts it");
            Assert.That(_step.TestResult, Does.Contain("kept").And.Contain("was -0.40"));
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(rec, Is.Not.Null);
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Vehicle, Is.EqualTo("Maxxum 135"));
            Assert.That(rec.Values["zeroDeg"], Is.EqualTo(Mount).Within(0.02));
            Assert.That(rec.Values["groundRollDeg"], Is.EqualTo(Ground).Within(0.02));
            Assert.That(rec.Values["zeroBeforeDeg"], Is.EqualTo(-0.4).Within(1e-9));
            Assert.That(rec.Values["antennaAheadM"], Is.EqualTo(Ahead));
            Assert.That(rec.Values["firstWayRollDeg"], Is.EqualTo(Ground + Mount).Within(0.02));
            Assert.That(rec.Values["secondWayRollDeg"], Is.EqualTo(-Ground + Mount).Within(0.02));
            Assert.That(rec.Values.Keys, Has.None.Contains("Lat").And.None.Contains("Lon"), "never the place");
        });
    }

    [Test]
    public void With_invert_roll_the_zero_is_the_inverted_mean_and_the_dual_heading_offset_is_taken()
    {
        _store.Ahrs.IsRollInvert = true;
        _step.IsActive = false;
        _step.IsActive = true;   // the step reads the settings as it opens
        _store.Connections.DualHeadingOffset = 90;   // antennas side by side: the receiver's heading is 90° less
        Press("TurnRoundStart");
        Stand(Ground + Mount, 10);
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 190);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-Mount).Within(0.02), "(invert: -sent) less the zero reads 0 when level");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Values["groundRollDeg"],
                Is.EqualTo(-Ground).Within(0.02));
        });
    }

    [Test]
    public void The_run_takes_each_fix_s_roll_as_sent_whatever_settings_it_was_calibrated_with()
    {
        // Sourcery on fork #674: the run took the roll back to as sent from the calibrated one with its own settings, so
        // a fix calibrated with the settings before a change (made on the GPS thread, heard after the run started) was
        // counted as another roll. Here every fix's calibrated roll is off what its settings give (3° the first way, 1° the
        // second): the zero and the ground's roll are the same.
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95, spoil: (_, f) => { f.ImuRoll += 3; return f; });
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 275, 0.05, -0.1, spoil: (_, f) => { f.ImuRoll += 1; return f; });
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "from the rolls as sent");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Values["groundRollDeg"],
                Is.EqualTo(Ground).Within(0.02));
        });
    }

    [Test]
    public void Invert_roll_or_the_zero_changed_under_it_stops_it_with_what_it_measured()
    {
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95, fixes: 40);
        _step.IsRollInvert = true;   // the step's own switch: the fixes now come back inverted
        Stand(Ground + Mount, 95, fixes: 5);
        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_step.TestResult, Does.Contain("stopped").And.Contain("Invert roll or the roll zero was changed"));
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "the zero as it was");
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Values["partialCount"], Is.EqualTo(40), "the fixes taken by then");
        });
    }

    [Test]
    public void Zero_Roll_waits_while_it_is_under_way()
    {
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 2));
        Press("TurnRoundStart");
        _step.HasLiveData = true;
        _step.LiveRoll = 3;
        Press("ZeroRoll");
        Assert.Multiple(() =>
        {
            Assert.That(_step.TestResult, Does.Contain("under way"));
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4));
        });
        Press("TurnRoundCancel");
        Assert.That(_service.UnderWay, Is.False);
    }

    [Test]
    public void A_fix_with_no_roll_read_refuses_the_way_and_the_card_says_so()
    {
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 2, rollRead: false));
        _timer.Fire();
        var c = _service.View.Checks;
        Assert.That(c.HasFlag(RollTurnChecks.Heard | RollTurnChecks.RtkFixed | RollTurnChecks.Heading | RollTurnChecks.Still),
            Is.True, c.ToString());
        Assert.That(c.HasFlag(RollTurnChecks.RollRead), Is.False, "the 0 a fix with no roll carries is no roll");

        Press("TurnRoundStart");
        Stand(2, 95, fixes: 3, spoil: (_, f) => { f.RollRead = false; return f; });
        Assert.Multiple(() =>
        {
            Assert.That(_step.TestResult, Does.Contain("sends no roll"));
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle));
        });
    }

    [Test]
    public void The_rear_wheels_off_their_marks_keep_the_first_way_and_say_where()
    {
        Press("TurnRoundStart");
        Stand(Ground + Mount, 0);
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 180, n: 1.4);   // the rear axle 1.4 m ahead of where it stood
        Assert.Multiple(() =>
        {
            Assert.That(_step.TestResult, Does.Contain("not on the same marks").And.Contain("The first way is kept"));
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.TurnRound));
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4));
        });
    }

    [Test]
    public void Leaving_the_step_stops_it_but_a_zero_found_before_is_taken_first()
    {
        // the host loop held up: what the receive thread found waits for it
        var held = new HeldDispatcher();
        _step.IsActive = false;
        _service.Stop(TimeSpan.Zero);
        Build(held);
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95);
        held.RunAll();
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 275);
        Assert.That(held.Waiting, Is.GreaterThan(0), "the end found, not told yet");
        _step.IsActive = false;   // Next, before the host loop told it
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "kept, and written back by the step");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(_service.View, Is.EqualTo(TractorRollTurnView.None));
        });
    }

    [Test]
    public void Nothing_is_looked_at_while_the_step_is_not_shown_and_AgOpenWeb_closing_records_a_run_under_way()
    {
        _step.IsActive = false;
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 2));
        _timer.Fire();
        Assert.That(_service.View, Is.EqualTo(TractorRollTurnView.None));

        _step.IsActive = true;
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95);
        _service.Stop(TimeSpan.FromSeconds(1));
        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Summary, Does.Contain("AgOpenWeb closed"));
            Assert.That(rec.Values["firstWayRollDeg"], Is.EqualTo(Ground + Mount).Within(0.02), "the first way kept");
        });
        int records = _store.Calibrations.Records.Count;
        Press("TurnRoundStart");
        Assert.Multiple(() =>
        {
            Assert.That(_step.TestResult, Does.Contain("closing"));
            Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(records));
        });
    }

    // After Sourcery's review of fork #656: the run's last fix finds its zero on the receive thread, and the host loop
    // tells it after.

    // The first way measured and the tractor turned round, the second way's fixes heard, and its zero not told yet.
    private HeldDispatcher FoundNotTold()
    {
        var held = new HeldDispatcher();
        _step.IsActive = false;
        _service.Stop(TimeSpan.Zero);
        Build(held);
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95);
        held.RunAll();
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 275);
        Assert.That(held.Waiting, Is.GreaterThan(0), "the end found, not told yet");
        return held;
    }

    [Test]
    public void A_zero_found_and_told_after_another_vehicle_profile_was_loaded_is_not_kept()
    {
        var held = FoundNotTold();
        CalibrationRecord? rec = null;   // filed under the Maxxum, not kept in the Puma's history shown
        _store.Calibrations.Recorded += r => rec = r;
        _store.ActiveVehicleProfileName = "Puma 180";
        held.RunAll();
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "the zero as it was: the Puma's is not the Maxxum's");
            Assert.That(_step.RollZero, Is.EqualTo(-0.4));
            Assert.That(_step.TestResult, Does.Contain("stopped").And.Contain("another vehicle profile is in use (Puma 180)"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Vehicle, Is.EqualTo("Maxxum 135"));
            Assert.That(rec.Values["zeroDeg"], Is.EqualTo(Mount).Within(0.02), "what it measured, recorded all the same");
        });
    }

    [Test]
    public void A_zero_found_and_told_after_the_zero_was_changed_is_not_kept()
    {
        var held = FoundNotTold();
        _store.Ahrs.RollZero = 0.7;   // a settings reset, another screen
        held.RunAll();
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.7));
            Assert.That(_step.TestResult, Does.Contain("Invert roll or the roll zero was changed"));
        });
    }

    [Test]
    public void Zero_Roll_pressed_before_a_zero_found_is_told_tells_it_first_and_takes_no_roll()
    {
        FoundNotTold();
        Assert.That(_service.UnderWay, Is.True, "what it came to waits: still under way for Zero Roll");
        _step.HasLiveData = true;
        _step.LiveRoll = 3;
        Press("ZeroRoll");
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "the zero by turning round, not 3° more");
            Assert.That(_step.TestResult, Does.Contain("kept"));
            Assert.That(_service.UnderWay, Is.False);
        });
    }

    [Test]
    public void Zero_pressed_as_the_first_way_is_told_says_it_is_under_way_and_takes_no_roll()
    {
        // Sourcery on fork #674: the first way told first left the run under way, and Zero Now / Zero Roll did nothing and
        // said nothing
        foreach (bool card in new[] { true, false })
        {
            var held = new HeldDispatcher();
            _step.IsActive = false;
            _service.Stop(TimeSpan.Zero);
            Build(held);
            var ended = new List<TractorRollTurnEnded>();
            _service.Ended += ended.Add;
            if (card)
            {
                _step.IsActive = false;
                _service.WatchCard();
                held.RunAll();
                Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"));
            }
            else Press("TurnRoundStart");
            Stand(Ground + Mount, 95, card: card);
            Assert.That(held.Waiting, Is.GreaterThan(0), "the first way found, not told yet");
            double zero = _store.Ahrs.RollZero;
            if (card)
                Assert.That(_service.ZeroNow(), Is.EqualTo("Zero by turning round is under way: Cancel it first."));
            else
            {
                _step.HasLiveData = true;
                _step.LiveRoll = 3;
                Press("ZeroRoll");
                Assert.That(_step.TestResult, Does.StartWith("Zero by turning round is under way: Cancel it first.\nFirst way:"),
                    "said, with what the first way says to do next");
            }
            Assert.Multiple(() =>
            {
                Assert.That(ended.Select(e => e.News.End), Is.EqualTo(new[] { RollTurnEnd.FirstWayDone }), "the first way told first");
                Assert.That(_store.Ahrs.RollZero, Is.EqualTo(zero), "no roll taken");
                Assert.That(_service.UnderWay, Is.True);
            });
        }
    }

    [Test]
    public void A_zero_the_same_as_the_one_before_still_counts_as_done()
    {
        // numbers a double holds exactly, with no noise: the mean of the two ways is 1.0, the zero already in use
        _store.Ahrs.RollZero = 1.0;
        _step.IsActive = false;
        _step.IsActive = true;
        Assert.That(_step.RollZero, Is.EqualTo(1.0));
        Press("TurnRoundStart");
        Stand(3.5, 95, noise: 0);
        Press("TurnRoundSecond");
        Stand(-1.5, 275, noise: 0);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Values["zeroDeg"], Is.EqualTo(1.0));
            Assert.That(_step.TestResult, Does.Contain("kept"));
            Assert.That(_step.ZeroDone, Is.True, "the Finish page counts it");
        });
    }

    [Test]
    public void A_stop_whose_end_the_host_loop_never_began_records_nothing_after_it_and_logs_what_was_measured()
    {
        var host = new StuckDispatcher();
        var log = new Lines();
        _step.IsActive = false;
        _service.Stop(TimeSpan.Zero);
        Build(host, log);
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95);
        int records = _store.Calibrations.Records.Count;

        host.Access = false;   // the stop, from another thread, with the host loop held up
        _service.Stop(TimeSpan.FromMilliseconds(20));
        host.Access = true;
        host.RunAll();         // the host loop free again: the end it was handed comes after the stop went on
        Assert.Multiple(() =>
        {
            Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(records), "nothing after the history stopped");
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4));
            Assert.That(log.All, Has.Some.Contains("not ended within").And.Contains($"first way {(Ground + Mount).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}"));
        });
    }

    // ---- The Tractor Roll Zero card (fork, 12 Dec 2026: the tester asked for the wizard's button in Tools › Roll
    // Correction and in Vehicle › Roll too). The page tells the host the card is open about every second (WatchCard). ----

    // A whole run on the card: the first way, the tractor turned round on the rear wheels' marks, the second way; the card
    // says it is open before each look and each press.
    private void CardRun(List<TractorRollTurnEnded>? ended = null)
    {
        if (ended != null) _service.Ended += ended.Add;
        _service.WatchCard();
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"));
        Stand(Ground + Mount, 95, card: true);
        TurnRoundWithTheCardOpen();
        Assert.That(_service.Second(), Does.StartWith("Measuring the second way"));
        Stand(-Ground + Mount, 275, 0.05, -0.1, card: true);
    }

    // 30 s to turn round, the card open saying so every second.
    private void TurnRoundWithTheCardOpen()
    {
        for (int s = 0; s < 30; s++)
        {
            _now += 1000;
            _service.WatchCard();
        }
    }

    [Test]
    public void On_the_card_the_zero_kept_is_saved_with_the_vehicle_profile_at_once_and_told_as_the_card_s()
    {
        _step.IsActive = false;   // the wizard not open
        var ended = new List<TractorRollTurnEnded>();
        CardRun(ended);
        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "the mean of the two ways");
            _config.Received(1).SaveProfiles("Maxxum 135", Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>());
            Assert.That(ended.Select(e => e.Place), Is.All.EqualTo(TractorRollTurnPlace.RollCard), "toasts, not the wizard's words");
            Assert.That(ended.Select(e => e.News.End), Is.EqualTo(new[] { RollTurnEnd.FirstWayDone, RollTurnEnd.Kept }));
            Assert.That(ended[^1].Say, Does.Contain("kept (was -0.40").And.EndWith("Saved with the vehicle profile."));
            Assert.That(ended[^1].Say, Does.Not.Contain("wizard"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Values["onTheCard"], Is.EqualTo(1), "the record says where it was found");
            Assert.That(rec.Values["zeroDeg"], Is.EqualTo(Mount).Within(0.02));
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_service.View.Place, Is.EqualTo(TractorRollTurnPlace.None));
        });
    }

    [Test]
    public void In_the_wizard_nothing_is_saved_before_it_ends_and_the_record_says_so()
    {
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95);
        _now += 30_000;
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 275, 0.05, -0.1);
        Assert.Multiple(() =>
        {
            _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>());
            Assert.That(_step.TestResult, Does.EndWith("It is saved when the wizard ends."));
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Values["onTheCard"], Is.EqualTo(0));
        });
    }

    [Test]
    public void The_card_shows_the_checks_and_the_turn_while_it_is_open_and_nothing_once_closed()
    {
        _step.IsActive = false;
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 2));
        _timer.Fire();
        Assert.That(_service.View, Is.EqualTo(TractorRollTurnView.None), "neither open: no fix looked at");

        _service.WatchCard();
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 2));
        _timer.Fire();
        var c = _service.View.Checks;
        Assert.That(c.HasFlag(RollTurnChecks.Heard | RollTurnChecks.RtkFixed | RollTurnChecks.Heading | RollTurnChecks.Still
            | RollTurnChecks.RollRead), Is.True, c.ToString());

        _service.CloseCard();
        Assert.That(_service.View, Is.EqualTo(TractorRollTurnView.None));
    }

    [Test]
    public void The_card_closed_or_not_heard_from_stops_a_run_started_on_it_with_what_it_measured()
    {
        _step.IsActive = false;
        _service.WatchCard();
        _service.Begin(TractorRollTurnPlace.RollCard);
        Stand(Ground + Mount, 95, fixes: 30);
        _service.CloseCard();   // its Back, its ✕, another panel
        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Summary, Does.Contain("the roll zero card was closed"));
            Assert.That(rec.Values["partialCount"], Is.EqualTo(30), "the fixes taken by then");
        });

        // the screen gone without closing it (its link lost, the tablet asleep): taken as closed 5 s after it last said so
        _service.WatchCard();
        _service.Begin(TractorRollTurnPlace.RollCard);
        Stand(Ground + Mount, 95, fixes: 20);
        _timer.Fire();
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.FirstWay), "2 s: still open");
        _now += TractorRollTurnZeroService.CardWatchMs;
        _timer.Fire();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View, Is.EqualTo(TractorRollTurnView.None));
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Summary, Does.Contain("card was closed"));
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "the zero as it was");
        });
    }

    [Test]
    public void Each_place_stops_only_the_run_started_there_and_the_wizard_s_step_takes_the_card_s_zero()
    {
        // the wizard's run: the card closing does not stop it
        _service.WatchCard();
        Press("TurnRoundStart");
        Assert.That(_service.View.Place, Is.EqualTo(TractorRollTurnPlace.SteerWizard));
        _service.CloseCard();
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.FirstWay));
        Press("TurnRoundCancel");

        // the card's run: the wizard's step left does not stop it, and shown again it takes the zero kept (its end would
        // otherwise put its own back)
        _service.WatchCard();
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring"));
        _step.IsActive = false;
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.FirstWay), "started on the card");
        Stand(Ground + Mount, 95, card: true);   // the card still open: it says so every second
        _step.IsActive = true;
        TurnRoundWithTheCardOpen();
        _service.Second();
        Stand(-Ground + Mount, 275, 0.05, -0.1, card: true);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
            Assert.That(_step.RollZero, Is.EqualTo(_store.Ahrs.RollZero), "the step's own zero");
            Assert.That(_step.TestResult, Does.EndWith("Saved with the vehicle profile."));
        });
        _step.IsActive = false;   // its end writes the step's zero back: the card's
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
    }

    [Test]
    public void A_zero_kept_on_the_card_is_the_wizard_step_s_zero_also_after_the_step_set_its_own()
    {
        // Sourcery on fork #674: the step's Zero Roll pressed first, a zero kept on the card while the step is shown must
        // still be the one its end writes back (the step takes every zero kept by turning round, wherever started)
        Rolls(0.4);
        Press("ZeroRoll");
        Assert.That(_step.RollZero, Is.EqualTo(0.4).Within(1e-9), "the step's own zero");

        _service.WatchCard();
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring"));
        Stand(Ground + Mount, 95, card: true);
        TurnRoundWithTheCardOpen();
        _service.Second();
        Stand(-Ground + Mount, 275, 0.05, -0.1, card: true);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
            Assert.That(_step.RollZero, Is.EqualTo(_store.Ahrs.RollZero), "the card's zero taken over the step's own");
        });
        _step.IsActive = false;   // its end writes the step's zero back: the card's, not 0.4
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
    }

    [Test]
    public void The_card_starts_nothing_while_it_is_not_open_or_a_run_is_under_way_in_the_wizard()
    {
        _step.IsActive = false;
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Is.EqualTo("Open the Tractor Roll Zero card to zero by turning round."));
        _step.IsActive = true;
        Press("TurnRoundStart");
        _service.WatchCard();
        Assert.Multiple(() =>
        {
            Assert.That(_service.Begin(TractorRollTurnPlace.RollCard),
                Is.EqualTo("Zero by turning round is under way in the steer wizard: Cancel it to start again."));
            Assert.That(_service.View.Place, Is.EqualTo(TractorRollTurnPlace.SteerWizard), "the card shows it as the wizard's");
        });
        _service.Cancel();   // the card's Cancel stops it wherever it was started
        Assert.That(_service.UnderWay, Is.False);
    }

    [Test]
    public void A_place_that_is_neither_the_wizard_nor_the_card_starts_no_run()
    {
        // Sourcery on fork #674: every place but the card was taken for the wizard's, so None started a run that neither
        // place let go (leaving the step stops the wizard's, closing the card the card's)
        _step.IsActive = true;
        _service.WatchCard();
        Assert.Multiple(() =>
        {
            Assert.That(() => _service.Begin(TractorRollTurnPlace.None), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => _service.Begin((TractorRollTurnPlace)7), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(_service.UnderWay, Is.False);
            Assert.That(_service.View.Place, Is.EqualTo(TractorRollTurnPlace.None));
            Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"),
                "the card's start still works");
        });
        _service.Cancel();
    }

    [Test]
    public void A_watch_that_comes_after_the_card_went_unheard_stops_the_run_before_it_opens_the_card_again()
    {
        // Sourcery on fork #674: a watch held up past CardWatchMs, handled before the timer's look, renewed the lease and
        // the run went on though the card had not been heard from for more than 5 s
        _step.IsActive = false;
        _service.WatchCard();
        _service.Begin(TractorRollTurnPlace.RollCard);
        Stand(Ground + Mount, 95, fixes: 20);
        _now += TractorRollTurnZeroService.CardWatchMs;
        _service.WatchCard();   // before the timer looked
        Assert.Multiple(() =>
        {
            Assert.That(_service.UnderWay, Is.False, "the run started on the card stopped");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Summary, Does.Contain("card was closed"));
            Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"),
                "the card open again: a new run may start");
        });

        // a watch within the 5 s keeps it going (the fixes coming meanwhile)
        Stand(Ground + Mount, 95, fixes: 49);
        _service.WatchCard();
        _timer.Fire();
        Assert.That(_service.UnderWay, Is.True);
    }

    [Test]
    public void A_save_that_fails_leaves_the_zero_in_use_and_says_so()
    {
        _step.IsActive = false;
        _saveThrows = new IOException("Disk full writing '/home/farm/AgOpenWeb/VehicleProfiles/Maxxum 135.json'");
        _saveNotSaved = true;   // the vehicle profile not written (its save threw)
        var ended = new List<TractorRollTurnEnded>();
        CardRun(ended);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "in use until AgOpenWeb closes");
            Assert.That(ended[^1].Say, Does.Contain("could not be saved (the disk refused it)").And.Contain("save the vehicle profile"));
            // Sourcery on fork #674: every screen hears it, an observer too, and the exception's text names the folder
            Assert.That(ended[^1].Say, Does.Not.Contain("/home/farm"));
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
        });
    }

    [Test]
    public void A_save_that_fails_after_the_vehicle_profile_was_written_says_the_zero_is_saved()
    {
        // Sourcery on fork #674: the tool profile's or the AutoSteer settings' save threw after the vehicle profile was
        // written, and the operator was told the zero was lost
        _step.IsActive = false;
        _saveThrows = new UnauthorizedAccessException("Access to the path '/home/farm/AgOpenWeb' is denied.");
        _saveNotSaved = false;
        var ended = new List<TractorRollTurnEnded>();
        CardRun(ended);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
            Assert.That(ended[^1].Say, Does.EndWith(
                "Saved with the vehicle profile (the tool profile or the AutoSteer settings could not be saved: no permission to write to the data folder)."));
            Assert.That(ended[^1].Say, Does.Not.Contain("could not be saved (").And.Not.Contain("save the vehicle profile"));
        });
    }

    [Test]
    public void A_subscriber_of_the_save_that_throws_after_every_save_is_told_as_a_save()
    {
        // Sourcery on fork #674: something told of the save threw after the vehicle profile, the tool profile and the
        // AutoSteer settings were all written, and the operator read that the tool profile or the AutoSteer settings
        // were not saved
        _step.IsActive = false;
        _saveThrows = new InvalidOperationException("a listener failed");
        _saveNotSaved = false;
        _saveWritten = true;
        var ended = new List<TractorRollTurnEnded>();
        CardRun(ended);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
            Assert.That(ended[^1].Say, Does.EndWith("Saved with the vehicle profile."));
            Assert.That(ended[^1].Say, Does.Not.Contain("could not be saved"));
        });
        // Zero Now: nothing more said, as a save
        Rolls(Mount + 3);
        Assert.That(_service.ZeroNow(), Is.Null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount + 3).Within(1e-9), "the roll as sent read as level");

        // a newer build's vehicle profile left as it is, then the subscriber's throw: told as not saved
        _saveNotSaved = true;
        Rolls(Mount - 2);
        Assert.That(_service.ZeroNow(), Does.Contain("newer AgOpenWeb"));
    }

    [Test]
    public void A_zero_pressed_as_a_refused_way_is_told_sets_its_own_zero_after_it()
    {
        // Sourcery on fork #674: a refusal or a stop told first was taken for a zero kept, and Zero Now / Zero Roll
        // dropped the press with nothing said
        foreach (bool card in new[] { true, false })
        {
            var held = new HeldDispatcher();
            _step.IsActive = false;
            _service.Stop(TimeSpan.Zero);
            _store.Ahrs.RollZero = -0.4;
            Build(held);
            var ended = new List<TractorRollTurnEnded>();
            _service.Ended += ended.Add;
            if (card)
            {
                _step.IsActive = false;
                _service.WatchCard();
                held.RunAll();
                Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"));
            }
            else Press("TurnRoundStart");
            Stand(Ground + Mount, 95, fixes: 20, card: card);
            // the tractor moved: the first way refused on the receive thread, not told yet
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, Ground + Mount, speedMps: 1));
            Assert.That(held.Waiting, Is.GreaterThan(0), "the refusal found, not told yet");
            // the level: the rolls the last second's fixes carried as sent, standing where the run was refused
            if (card) Assert.That(_service.ZeroNow(), Is.Null, "set and saved: nothing more said, as before");
            else
            {
                Press("ZeroRoll");
                Assert.That(_step.TestResult, Does.StartWith("Level set").And.Contain("\nRoll zero by turning round: "),
                    "the press answered, with what the run said under it");
            }
            Assert.Multiple(() =>
            {
                Assert.That(ended.Select(e => e.News.End), Is.EqualTo(new[] { RollTurnEnd.Refused }), "the refusal told first");
                Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Ground + Mount).Within(0.05), "the zero asked for, set");
                Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero)!.Values["rollReadDeg"],
                    Is.EqualTo(Ground + Mount + 0.4).Within(0.05));
                Assert.That(_service.UnderWay, Is.False);
            });
        }
    }

    [Test]
    public void A_card_not_heard_from_takes_no_more_fixes_before_the_look_stops_its_run()
    {
        // Sourcery on fork #674: the card's lease over and the host loop's look not yet run, the second way's fixes still
        // went to the rule, and its last one kept a zero and saved the vehicle profile with the card gone
        _step.IsActive = false;
        var ended = new List<TractorRollTurnEnded>();
        _service.Ended += ended.Add;
        _service.WatchCard();
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"));
        Stand(Ground + Mount, 95, card: true);
        TurnRoundWithTheCardOpen();
        Assert.That(_service.Second(), Does.StartWith("Measuring the second way"));
        Stand(-Ground + Mount, 275, 0.05, -0.1, card: false);   // the screen gone: the card says nothing for 10 s, no look
        Assert.Multiple(() =>
        {
            Assert.That(ended.Select(e => e.News.End), Is.EqualTo(new[] { RollTurnEnd.FirstWayDone }), "no zero kept");
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "the zero as it was");
            _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>());
        });
        _timer.Fire();   // the look: the card closed, its run stopped with what it measured
        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(_service.UnderWay, Is.False);
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Summary, Does.Contain("card was closed"));
            Assert.That(rec.Values["firstWayRollDeg"], Is.EqualTo(Ground + Mount).Within(0.02), "the first way kept");
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4));
        });
    }

    [Test]
    public void A_save_that_fails_is_told_by_its_kind()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TractorRollTurnZeroService.WhyNotSaved(new UnauthorizedAccessException("Access to '/x' is denied.")),
                Is.EqualTo("no permission to write to the data folder"));
            Assert.That(TractorRollTurnZeroService.WhyNotSaved(new IOException("Disk full '/x'")), Is.EqualTo("the disk refused it"));
            Assert.That(TractorRollTurnZeroService.WhyNotSaved(new InvalidOperationException("'/x' in use")),
                Is.EqualTo("an error, written to the log"));
        });
    }

    [Test]
    public void A_vehicle_profile_of_a_newer_build_left_as_it_is_is_not_told_as_saved()
    {
        _step.IsActive = false;
        _saveNotSaved = true;
        var ended = new List<TractorRollTurnEnded>();
        CardRun(ended);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "in use until AgOpenWeb closes");
            Assert.That(ended[^1].Say, Does.Contain("It was not saved").And.Contain("newer AgOpenWeb")
                .And.Not.Contain("Saved with the vehicle profile"));
        });
    }

    [Test]
    public void A_fix_heard_before_the_card_was_opened_again_is_not_shown_as_the_tractor_s_now()
    {
        // Sourcery on fork #674: a fix that passed the look before the card closed, its thread held up until the card was
        // open again, was taken under the gate as the tractor's last fix
        _step.IsActive = false;
        _service.WatchCard();
        long heard = _now;
        _now += 100;
        _service.CloseCard();
        _now += 100;
        _service.WatchCard();
        _service.OnFix(Fix(0, 0, 95, 2), heard);   // its thread goes on now
        _timer.Fire();
        Assert.That(_service.View.Checks.HasFlag(RollTurnChecks.Heard), Is.False, "a fix from before is not the tractor's now");

        // nor is it measured by a run started since (the rule takes none heard before its press)
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring"));
        _service.OnFix(Fix(0, 0, 95, 2), heard);
        Assert.That(_service.View.Checks.HasFlag(RollTurnChecks.Heard), Is.False);
        _service.OnFix(Fix(0, 0, 95, 2), _now);
        _timer.Fire();
        Assert.That(_service.View.Checks.HasFlag(RollTurnChecks.Heard), Is.True, "a fix heard now is");
    }

    [Test]
    public void A_zero_set_marks_the_settings_changed_so_one_not_written_still_shows_unsaved()
    {
        // Sourcery on fork #674: the zero changed with the settings marked clean, and a save that did not write the vehicle
        // profile left nothing saying so
        _step.IsActive = false;
        _saveNotSaved = true;   // a newer build's vehicle profile: not written
        _store.HasUnsavedChanges = false;
        Rolls(0.1);
        Assert.That(_service.ZeroNow(), Does.Contain("not saved"));
        Assert.That(_store.HasUnsavedChanges, Is.True, "Zero Now");

        _store.HasUnsavedChanges = false;
        CardRun(new List<TractorRollTurnEnded>());
        Assert.That(_store.HasUnsavedChanges, Is.True, "a zero kept on the card");
    }

    [Test]
    public void Zero_Now_while_the_Roll_step_is_shown_is_the_step_s_zero_and_leaving_the_step_keeps_it()
    {
        // Sourcery on fork #674: the step's own zero, touched before, was written back over Zero Now's as it was left
        Rolls(-0.1);
        Press("ZeroRoll");   // the step's zero touched: the roll as sent read as level
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.1).Within(1e-9));
        Rolls(0.15);
        Assert.That(_service.ZeroNow(), Is.Null, "Tools › Roll Correction's Zero Roll, saved");
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.15).Within(1e-9));
            Assert.That(_step.RollZero, Is.EqualTo(0.15).Within(1e-9), "the step's own zero");
            Assert.That(_step.TestResult, Does.StartWith("Level set by Zero Now"));
        });
        _step.IsActive = false;
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.15).Within(1e-9), "leaving the step keeps Zero Now's zero");

        // the step not shown: not told
        Rolls(0.25);
        Assert.That(_service.ZeroNow(), Is.Null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.25).Within(1e-9));
        Assert.That(_step.RollZero, Is.EqualTo(0.15).Within(1e-9));
    }

    [Test]
    public void Zero_Now_takes_every_fix_of_the_last_second_at_50_Hz()
    {
        // Sourcery on fork #674: 32 rolls were kept, so at more than 32 Hz the newest overwrote the second's first ones and
        // the level was taken from part of the second. A second at 50 Hz: 18 fixes at 2° then 32 at 0°.
        _step.IsActive = false;
        for (int i = 0; i < 50; i++)
        {
            _now += 20;
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, i < 18 ? 2 : 0));
        }
        Assert.That(_service.TryLevelRoll(out double sent, out int readings), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(readings, Is.EqualTo(50), "every fix of the second");
            Assert.That(sent, Is.EqualTo(18 * 2.0 / 50).Within(1e-9), "their mean, not the newest 32's (0)");
        });
        Assert.That(_service.ZeroNow(), Is.Null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.72).Within(1e-9));
    }

    [Test]
    public void Zero_Now_takes_every_fix_of_the_last_second_however_many_come()
    {
        // Sourcery on fork #674: 128 rolls were kept, so above 128 fixes a second the level was taken from the newest part
        // of the second. They are added up by when they were measured now: 200 fixes 4 ms apart, 60 at 2° then 140 at 0°.
        _step.IsActive = false;
        for (int i = 0; i < 200; i++)
        {
            _now += 4;
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, i < 60 ? 2 : 0));
        }
        Assert.That(_service.TryLevelRoll(out double sent, out int readings), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(readings, Is.EqualTo(200), "every fix of the second");
            Assert.That(sent, Is.EqualTo(60 * 2.0 / 200).Within(1e-9), "their mean, not the newest 128's (0)");
        });

        // a second on, none of them is in it
        _now += TractorRollTurnZeroService.LevelRollWindowMs;
        Assert.That(_service.TryLevelRoll(out _, out _), Is.False);
    }

    [Test]
    public void Zero_Now_takes_the_level_from_the_rolls_the_last_second_s_fixes_carried_as_sent()
    {
        // Sourcery on fork #674: Zero Now added the roll the screen showed to the zero, so a double tap, a command sent
        // again, a roll the screen read with the zero or Invert roll before a change, or a fix calibrated with the settings
        // before it added a roll twice or an old one, and a GPS gone silent left an old roll to be taken. It now sets the
        // zero that makes the roll as sent read 0°, from the fixes heard in the last second.
        _step.IsActive = false;
        Assert.That(_service.ZeroNow(), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard), "no roll heard yet");
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "not changed");
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 2, rollRead: false));
        Assert.That(_service.ZeroNow(), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard), "a fix with no roll read");
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero), Is.Null, "nothing recorded");

        Rolls(0.6);
        Assert.That(_service.ZeroNow(), Is.Null);
        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZero)!;
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.6).Within(1e-9));
            Assert.That(rec.Values["rollReadDeg"], Is.EqualTo(1.0).Within(1e-9), "as it read with the zero before");
            Assert.That(rec.Values["rollSentDeg"], Is.EqualTo(0.6).Within(1e-9));
            Assert.That(rec.Values["readings"], Is.EqualTo(10));
        });

        Assert.That(_service.ZeroNow(), Is.Null, "a double tap");
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.6).Within(1e-9), "the same zero: nothing added twice");

        // Invert roll or the zero set by anything else (a profile loaded, a screen's setting): the zero from the same
        // rolls as sent, whatever the zero before
        _store.Ahrs.IsRollInvert = true;
        Assert.That(_service.ZeroNow(), Is.Null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.6).Within(1e-9), "(invert: -sent) less the zero reads 0");
        _store.Ahrs.RollZero = 1;
        Assert.That(_service.ZeroNow(), Is.Null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.6).Within(1e-9));

        // the GPS silent: the last second has no roll, whatever was heard before
        int records = _store.Calibrations.Records.Count;
        _now += TractorRollTurnZeroService.LevelRollWindowMs;
        Assert.That(_service.ZeroNow(), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard));
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.6).Within(1e-9), "not changed");
            Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(records), "nothing recorded");
        });

        // the level is the mean of the last second's rolls: older ones are left out
        Rolls(0.2, count: 5);
        Rolls(0.4, count: 10);
        Assert.That(_service.TryLevelRoll(out double sent, out int readings), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(0.4).Within(1e-9));
            Assert.That(readings, Is.EqualTo(10));
        });
    }

    [Test]
    public void The_last_second_goes_by_when_each_roll_was_measured_not_when_its_fix_came()
    {
        // Sourcery on fork #674: a steer module's or an IMU module's roll is carried by every fix for up to a second
        // (AutoSteerService.ImuRollStaleMs), and was stamped as the fix was heard, so a roll almost two seconds old was in
        // the last second; and the look stopped at the first roll out of the second, leaving out the ones measured later
        // but carried by a fix that came before.
        _step.IsActive = false;
        var old = Fix(0, 0, 95, 3);
        old.RollSentAgeMs = 990;   // the module's last roll, carried by a fix 0.99 s after it came
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, old);
        _now += 500;
        Assert.That(_service.TryLevelRoll(out _, out _), Is.False, "measured 1.49 s ago");
        Assert.That(_service.ZeroNow(), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard));
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "not changed");

        // a sentence's own roll, then a fix carrying a module's roll measured long before it: the newest kept is out of
        // the second, the one before it in
        _now += 2_000;
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, Fix(0, 0, 95, 1.0));
        _now += 100;
        var carried = Fix(0, 0, 95, 5);
        carried.RollSentAgeMs = 950;
        _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, carried);
        _now += 100;
        Assert.That(_service.TryLevelRoll(out double sent, out int readings), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(readings, Is.EqualTo(1), "the sentence's roll, 0.2 s old; the module's 1.05 s");
            Assert.That(sent, Is.EqualTo(1.0).Within(1e-9));
        });
    }

    [Test]
    public void No_roll_a_second_old_or_more_is_in_the_level_wherever_the_look_falls_in_a_stretch()
    {
        // Sourcery's twenty-second review on fork #674 took a stretch that starts under a second before the look to hold
        // rolls over a second old. A roll goes into the stretch it was measured in (KeepRollSent), so every roll in a
        // stretch was measured at or after its start, under a second before the look; the stretch costs the other way:
        // at most a stretch of rolls under a second old left out at the second's old end. A roll every millisecond over
        // 1.1 s, those a second old or more at the look at 50, the others at 0; the look at each millisecond of a stretch.
        _step.IsActive = false;
        long stretch = TractorRollTurnZeroService.LevelRollStretchMs;
        for (int lookAfter = 0; lookAfter < stretch; lookAfter++)
        {
            _now += 3_001;   // the rolls before out of the second, and these a millisecond further on in their stretches
            for (int age = 0; age < 1_100; age++)
            {
                var fix = Fix(0, 0, 95, age + lookAfter >= TractorRollTurnZeroService.LevelRollWindowMs ? 50 : 0);
                fix.RollSentAgeMs = age;
                _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, fix);
            }
            _now += lookAfter;
            Assert.That(_service.TryLevelRoll(out double sent, out int readings), Is.True);
            long underASecond = TractorRollTurnZeroService.LevelRollWindowMs - lookAfter;
            Assert.Multiple(() =>
            {
                Assert.That(sent, Is.Zero, $"no roll a second old or more, {lookAfter} ms after the rolls");
                Assert.That(readings, Is.InRange(underASecond - (stretch - 1), underASecond),
                    "every roll under a second old but at most a stretch's at the old end");
            });
        }
    }

    [Test]
    public void Zero_Roll_in_the_steer_wizard_takes_the_level_from_the_rolls_as_sent_too()
    {
        // Sourcery on fork #674: the step's Zero Roll added the roll the gauge showed, as Zero Now did
        Press("ZeroRoll");
        Assert.That(_step.TestResult, Is.EqualTo("No roll heard from the GPS or the IMU in the last second."));
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4));

        Rolls(1.2);
        Press("ZeroRoll");
        Assert.That(_step.TestResult, Is.EqualTo("Level set: the roll now reads 0° here."));
        Assert.That(_step.RollZero, Is.EqualTo(1.2).Within(1e-9));
        Press("ZeroRoll");
        Assert.That(_step.RollZero, Is.EqualTo(1.2).Within(1e-9), "a second press: the same zero");
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero)!.Values["rollSentDeg"], Is.EqualTo(1.2).Within(1e-9));

        // a roll that reads more than 5° is asked about first, as before
        Rolls(7.2);
        Press("ZeroRoll");
        Assert.That(_step.TestResult, Does.StartWith("The roll reads 6.0°. Is the ground level?"));
        Assert.That(_step.RollZero, Is.EqualTo(1.2).Within(1e-9));
        Press("ZeroRoll");
        Assert.That(_step.RollZero, Is.EqualTo(7.2).Within(1e-9), "taken on the second press");
    }

    [Test]
    public void A_Zero_Now_just_after_a_zero_kept_by_turning_round_takes_the_roll_as_sent_not_one_read_with_the_zero_before()
    {
        // Sourcery on fork #674: the roll the screen showed right after a zero was kept could still be one read with the
        // zero before it; Zero Now takes the rolls as sent, so the ground where the tractor stands is read as level
        _step.IsActive = false;
        CardRun(new List<TractorRollTurnEnded>());
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02));
        Assert.That(_service.ZeroNow(), Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-Ground + Mount).Within(0.05), "the second way's spot taken as level");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero)!.Values["rollReadDeg"], Is.EqualTo(-Ground).Within(0.05));
        });
        _now += 10_000;   // no fix since: nothing to take
        Assert.That(_service.ZeroNow(), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard));
    }

    [Test]
    public void The_Roll_step_follows_a_zero_set_in_the_settings_by_anything_else_and_leaving_it_keeps_that_zero()
    {
        // Sourcery on fork #674: a backend without the turn-round service set the zero with no ZeroNowSet, and the step's
        // touched zero was written back over it as the step was left
        _step.IsActive = false;
        _step = new RollCalibrationStepViewModel(_config);   // no service, as such a backend's wizard
        _step.IsActive = true;
        _step.LiveRoll = 0.3; _step.HasLiveData = true;
        Press("ZeroRoll");   // the step's zero touched: -0.4 + 0.3
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.1).Within(1e-9));

        _store.Ahrs.RollZero = 0.15;                                                           // a profile loaded
        _store.Ahrs.IsRollInvert = true;                                                       // a screen's Invert roll
        Assert.Multiple(() =>
        {
            Assert.That(_step.RollZero, Is.EqualTo(0.15).Within(1e-9), "the step's copy follows");
            Assert.That(_step.IsRollInvert, Is.True);
        });
        _step.IsActive = false;
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.15).Within(1e-9), "leaving the step keeps it");
            Assert.That(_store.Ahrs.IsRollInvert, Is.True);
        });

        _store.Ahrs.RollZero = 2;   // the step not shown: no longer followed
        Assert.That(_step.RollZero, Is.EqualTo(0.15).Within(1e-9));
    }

    // A host loop that is not this thread while Access is off; what it is handed waits until run.
    private sealed class StuckDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _waiting = new();
        public bool Access { get; set; } = true;
        public bool CheckAccess() => Access;
        public void Post(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default) => _waiting.Enqueue(action);
        public Task InvokeAsync(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default)
        {
            var done = new TaskCompletionSource();
            _waiting.Enqueue(() => { action(); done.SetResult(); });
            return done.Task;
        }
        public void RunAll()
        {
            while (_waiting.TryDequeue(out var a)) a();
        }
    }

    [Test]
    public void With_one_antenna_and_an_IMU_each_way_takes_its_heading_from_the_drive_onto_the_marks()
    {
        _oneAntenna = true;
        DriveOnto(0, 0, 95);
        Stand(Ground + Mount, 95, fixes: 20);   // stopped on the marks, then the press
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95);
        Assert.That(_step.TestResult, Does.Contain("drive the last 3 m straight forwards onto the marks"),
            "the second way's words say how, with one antenna");

        // turned round, driven forwards onto the marks the other way with the rear wheels swapped
        _now += 25_000;
        DriveOnto(0.05, -0.1, 275, sentRoll: -Ground + Mount);
        Stand(-Ground + Mount, 275, 0.05, -0.1, fixes: 20);
        _timer.Fire();
        var v = _service.View;
        Assert.That(v.Checks.HasFlag(RollTurnChecks.ByDrive | RollTurnChecks.Heading | RollTurnChecks.TurnedRound
            | RollTurnChecks.SameSpot), Is.True, v.Checks.ToString());
        Press("TurnRoundSecond");
        Stand(-Ground + Mount, 275, 0.05, -0.1);

        var rec = _store.Calibrations.Latest(CalibrationKinds.RollZeroTurned);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "the mean of the two ways");
            Assert.That(_step.ZeroDone, Is.True);
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Values["groundRollDeg"], Is.EqualTo(Ground).Within(0.02));
            Assert.That(rec.Values["firstWayHeadingDeg"], Is.EqualTo(95).Within(0.5), "the drive's, not the IMU's north");
            Assert.That(rec.Values["secondWayHeadingDeg"], Is.EqualTo(275).Within(0.5));
            Assert.That(rec.Values["firstWayImuHeadingDeg"], Is.EqualTo(95 + ImuNorth).Within(0.01), "the IMU's, kept too");
            Assert.That(rec.Values["firstWayDriveM"], Is.EqualTo(RollTurnZero.ApproachM).Within(0.15));
            Assert.That(rec.Values["firstWayDriveImuStrayDeg"], Is.EqualTo(0).Within(0.01));
            Assert.That(rec.Values.ContainsKey("secondWayDriveM"), Is.True);
        });
    }

    [Test]
    public void With_one_antenna_the_drive_heard_before_the_card_was_opened_counts()
    {
        _oneAntenna = true;
        _step.IsActive = false;   // neither the wizard's step nor the card shown while the tractor is driven onto the marks
        DriveOnto(0, 0, 95);
        Stand(Ground + Mount, 95, fixes: 20);
        var ended = new List<TractorRollTurnEnded>();
        _service.Ended += ended.Add;
        _service.WatchCard();
        Assert.That(_service.Begin(TractorRollTurnPlace.RollCard), Does.StartWith("Measuring the first way"));
        Stand(Ground + Mount, 95, card: true);
        Assert.That(ended.Select(e => e.News.End), Is.EqualTo(new[] { RollTurnEnd.FirstWayDone }));
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.TurnRound));
    }

    [Test]
    public void With_one_antenna_and_no_drive_onto_the_marks_the_way_is_refused_at_once_saying_what_to_do()
    {
        _oneAntenna = true;
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95, fixes: 3);
        Assert.Multiple(() =>
        {
            Assert.That(_step.TestResult, Does.Contain("must be driven forwards onto the marks just before"));
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle), "pressed again once driven onto the marks");
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4), "nothing kept");
        });
    }

    [Test]
    public void With_one_antenna_and_no_IMU_heading_the_way_is_refused_as_no_heading()
    {
        _oneAntenna = true;
        _imuHeading = false;
        DriveOnto(0, 0, 95);
        Press("TurnRoundStart");
        Stand(Ground + Mount, 95, fixes: 3);
        Assert.That(_step.TestResult, Does.Contain("neither the antennas' heading nor an IMU heading"));
    }

    [Test]
    public void With_one_antenna_a_tractor_that_turned_on_the_spot_after_the_drive_is_refused_as_not_straight()
    {
        _oneAntenna = true;
        DriveOnto(0, 0, 95);
        Press("TurnRoundStart");
        // standing, but the IMU says it turned 4° since the drive ended (the place and the roll as before)
        Stand(Ground + Mount, 95, spoil: (_, f) => { f.ImuHeading = (95 + 4 + ImuNorth) % 360; return f; });
        Assert.Multiple(() =>
        {
            Assert.That(_step.TestResult, Does.Contain("were not straight, or the tractor turned after them"));
            Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(-0.4));
        });
    }

    private sealed class Lines : ILogger<TractorRollTurnZeroService>
    {
        public List<string> All { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => All.Add(formatter(state, exception));
    }

    // The host loop's posts held until run, as when it is busy; the commands still run on it (CheckAccess).
    private sealed class HeldDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _posted = new();
        public int Waiting => _posted.Count;
        public bool CheckAccess() => true;
        public void Post(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default) => _posted.Enqueue(action);
        public Task InvokeAsync(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default)
        {
            action();
            return Task.CompletedTask;
        }
        public void RunAll()
        {
            while (_posted.TryDequeue(out var a)) a();
        }
    }
}
