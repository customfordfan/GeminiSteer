// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The Tractor Roll Zero card's commands through the wiring (fork only; a tester asked for the roll zero by turning round
/// in Tools › Roll Correction and Vehicle › Roll too, 12 Dec 2026): <c>roll.turnRound|watch|close|start|second|cancel</c>
/// to the service, Roll Correction's <i>Zero Roll</i> and Vehicle's <i>Zero Now</i> waiting for a run under way, and their
/// calibration record, and what they tell when the zero was not saved. Every command goes in by the door the wiring's
/// handler sends the page's commands to (<c>RemoteServerWiring.ApplyRollCommand</c>, with the command's id as the page
/// sends it; Sourcery on fork #674: the tests called the helpers behind it); the handler itself is
/// <c>TractorRollZeroCommandHandlerTests</c>. The run itself is
/// <c>TractorRollTurnZeroTests</c> (Services), the page <c>TractorRollTurnCardTests</c> (RemoteServer).
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class TractorRollZeroCardWiringTests
{
    private const double Lat0 = 40.0, Lon0 = -8.0, R = 6_371_000, Mount = 1.1, Ground = 2.4;

    private ConfigurationStore _store = null!;
    private ApplicationState _state = null!;
    private IConfigurationService _config = null!;
    private IGpsService _gps = null!;
    private ServiceProvider _services = null!;
    private TractorRollTurnZeroService _service = null!;
    private long _now = 1_000_000;

    private sealed class OneTimerFactory : IUiTimerFactory
    {
        public IUiTimer Create() => new ManualUiTimer();
    }

    [SetUp]
    public void SetUp()
    {
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);
        _store.ActiveVehicleProfileName = "Maxxum 135";
        _store.ActiveToolProfileName = "Gaspardo Diretta";
        _state = new ApplicationState();
        _config = Substitute.For<IConfigurationService>();
        _config.Store.Returns(_store);
        AnswerSaves();
        _gps = Substitute.For<IGpsService>();
        _service = new TractorRollTurnZeroService(_gps, _store, new InlineUiDispatcher(),
            new OneTimerFactory(), NullLogger<TractorRollTurnZeroService>.Instance, _config);
        // the service's clock is internal to Services: set here as Services' own tests set it, so 10 s of fixes are 10 s
        typeof(TractorRollTurnZeroService).GetProperty("NowMs",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(_service, (Func<long>)(() => _now));
        _service.Start();
        _services = new ServiceCollection()
            .AddSingleton(_store).AddSingleton(_state).AddSingleton(_config).AddSingleton(_service)
            .BuildServiceProvider();
    }

    [TearDown]
    public void TearDown()
    {
        _service.Stop(TimeSpan.FromSeconds(1));
        _services.Dispose();
    }

    private string? Roll(string cmd, string arg = "") => RemoteServerWiring.ApplyRollCommand(_services, _service, cmd, arg);
    private string? Card(string arg) => Roll("roll.turnRound", arg);

    // The tractor standing 10 s and a tenth at 10 Hz, its rear axle's middle where the antenna is, RTK fixed with the
    // antennas' heading; the card open says so every second, as the page does.
    private void Stand(double sentRoll, double headingDeg)
    {
        for (int i = 0; i < 101; i++)
        {
            if (i % 10 == 0) Card("watch");
            var fix = new GpsData
            {
                CurrentPosition = new Position { Latitude = Lat0, Longitude = Lon0, Heading = headingDeg, Speed = 0.01 },
                FixQuality = 4,
                HasDualHeading = true,
                ImuRoll = sentRoll + 0.04 * Math.Sin(i * 1.7) - _store.Ahrs.RollZero,
                RollRead = true,
                RollSent = sentRoll + 0.04 * Math.Sin(i * 1.7),
            };
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps, fix);
            _now += 100;
        }
        _now -= 100;
    }

    // A second of the tractor's fixes at 10 Hz, its roll sent as sentRoll: Zero Now takes the level from the last second's
    // (TractorRollTurnZeroService.TryLevelRoll).
    private void Rolls(double sentRoll)
    {
        for (int i = 0; i < 10; i++)
        {
            _now += 100;
            _gps.GpsDataUpdated += Raise.Event<EventHandler<GpsData>>(_gps,
                new GpsData { RollRead = true, RollSent = sentRoll, ImuRoll = sentRoll - _store.Ahrs.RollZero });
        }
    }

    private void TurnRound()
    {
        for (int s = 0; s < 30; s++)
        {
            _now += 1000;
            Card("watch");
        }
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

    [Test]
    public void The_card_s_commands_reach_the_service_and_a_whole_run_on_them_saves_the_zero()
    {
        Assert.Multiple(() =>
        {
            Assert.That(RemoteServerWiring.ApplyRollCommand(_services, null, "roll.turnRound", "start"), Is.Null,
                "a backend without the service takes nothing");
            Assert.That(Roll("roll.somethingElse", "start"), Is.Null);
            Assert.That(_service.UnderWay, Is.False);
        });

        Assert.That(Card("start"), Is.EqualTo("Open the Tractor Roll Zero card to zero by turning round."),
            "not started with the card not open");
        Assert.That(Card("watch"), Is.Null);
        Assert.That(Card("start"), Does.StartWith("Measuring the first way"));
        Assert.Multiple(() =>
        {
            Assert.That(_service.UnderWay, Is.True);
            Assert.That(_service.View.Place, Is.EqualTo(TractorRollTurnPlace.RollCard), "started on the card");
            var dto = RemoteServerWiring.TractorRollTurnDtoOf(_service.View);
            Assert.That((dto.Place, dto.Step), Is.EqualTo(((byte)TractorRollTurnPlace.RollCard, (byte)RollTurnStep.FirstWay)));
        });

        Stand(Ground + Mount, 95);
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.TurnRound), "the first way measured: turn round");
        TurnRound();
        Assert.That(Card("second"), Does.StartWith("Measuring the second way"));
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.SecondWay), "the second way started by the command");
        Stand(-Ground + Mount, 275);
        Assert.Multiple(() =>
        {
            Assert.That(_service.UnderWay, Is.False);
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(Mount).Within(0.02), "the mean of the two ways");
            _config.Received(1).SaveProfiles("Maxxum 135", "Gaspardo Diretta", Arg.Any<ProfilesSaveOutcome>());
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZeroTurned)!.Values["onTheCard"], Is.EqualTo(1));
        });
    }

    [Test]
    public void The_card_s_cancel_and_close_stop_a_run_started_on_it_and_keep_no_zero()
    {
        Card("watch");
        Assert.That(Card("start"), Does.StartWith("Measuring the first way"));
        Assert.That(Card("second"), Is.Null, "not waiting for it: the first way not measured");
        Assert.That(_service.View.Step, Is.EqualTo(RollTurnStep.FirstWay), "and the first way goes on");
        Assert.That(Card("cancel"), Is.Null);
        Assert.That(_service.UnderWay, Is.False);

        Assert.That(Card("start"), Does.StartWith("Measuring the first way"));
        Assert.That(Card("close"), Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(_service.UnderWay, Is.False, "closing the card stops a run started on it");
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0), "and keeps no zero");
        });
    }

    [Test]
    public void Zero_Now_takes_the_roll_read_as_the_zero_records_every_value_and_saves()
    {
        _store.Ahrs.RollZero = -1.1;
        _store.Ahrs.IsRollInvert = true;
        Rolls(-0.134);   // sent: inverted it reads 0.134, less the zero 1.234
        Assert.That(Roll("roll.zeroCalibrate"), Is.Null, "saved: nothing more said, as before");
        var record = _store.Calibrations.Latest(CalibrationKinds.RollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.134).Within(1e-9));
            _config.Received(1).SaveProfiles("Maxxum 135", "Gaspardo Diretta", Arg.Any<ProfilesSaveOutcome>());
            Assert.That(record, Is.Not.Null, "the calibration history gets it");
            Assert.That(record!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(record.Summary, Is.EqualTo("Level set by Zero Now: the roll read 1.23°, Roll zero -1.10 -> 0.13."));
            Assert.That(record.Values["rollReadDeg"], Is.EqualTo(1.234).Within(1e-9));
            Assert.That(record.Values["rollZeroBefore"], Is.EqualTo(-1.1));
            Assert.That(record.Values["rollZero"], Is.EqualTo(0.134).Within(1e-9));
            Assert.That(record.Values["invertRoll"], Is.EqualTo(1), "Invert roll on");
            Assert.That(record.Values["rollSentDeg"], Is.EqualTo(-0.134).Within(1e-9), "the roll as sent");
            Assert.That(record.Values["readings"], Is.EqualTo(10), "the last second's fixes");
        });
    }

    [Test]
    public void Zero_Now_waits_while_a_run_is_under_way()
    {
        Rolls(0.8);
        Card("watch");
        Card("start");
        Assert.Multiple(() =>
        {
            Assert.That(Roll("roll.zeroCalibrate"), Is.EqualTo("Zero by turning round is under way: Cancel it first."));
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0), "not put over a run under way");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero), Is.Null);
            _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>());
        });
        Card("cancel");
        Assert.That(Roll("roll.zeroCalibrate"), Is.Null);
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.8).Within(1e-9));
    }

    [Test]
    public void Zero_Now_says_when_the_zero_was_not_saved()
    {
        // Sourcery on fork #674: a newer build's vehicle profile, or a save that threw, said nothing, and the zero was
        // gone at the next start
        Rolls(0.5);
        _saveNotSaved = true;
        Assert.That(Roll("roll.zeroCalibrate"), Is.EqualTo(
            "Roll zero set, not saved: the vehicle profile was written by a newer AgOpenWeb, which this one leaves as it is. It is in use until AgOpenWeb closes."));

        _saveThrows = new IOException("disk full");
        Rolls(0.4);
        Assert.That(Roll("roll.zeroCalibrate"), Is.EqualTo(
            "Roll zero set, not saved (the disk refused it): it is in use until AgOpenWeb closes; save the vehicle profile."),
            "the kind of failure, never the exception's text, which can name the data folder (every screen hears a toast)");

        _saveNotSaved = false;   // written, then the tool profile's save threw
        Rolls(0.6);
        Assert.That(Roll("roll.zeroCalibrate"), Is.EqualTo(
            "Roll zero saved with the vehicle profile (the tool profile or the AutoSteer settings could not be saved: the disk refused it)."));
        Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.6).Within(1e-9), "in use each time");
    }

    [Test]
    public void Without_the_service_Zero_Roll_says_so_and_changes_nothing()
    {
        // Sourcery on fork #674: a backend with no TractorRollTurnZeroService (a rig's own) zeroed with the roll the screen
        // showed, which could be one read with the zero before or a GPS gone silent; nothing there hears the roll as sent,
        // so it is refused (every head registers the service)
        _state.Vehicle.Roll = 0.5;
        _store.Ahrs.RollZero = 1.0;
        _store.HasUnsavedChanges = false;
        Assert.That(RemoteServerWiring.ApplyRollCommand(_services, null, "roll.zeroCalibrate", ""),
            Is.EqualTo(RemoteServerWiring.NoRollZeroService));
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(1.0), "not changed");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero), Is.Null, "nothing recorded");
            _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>());
            Assert.That(_store.HasUnsavedChanges, Is.False);
        });
    }

    [Test]
    public void Zero_Now_with_no_roll_heard_in_the_last_second_changes_nothing()
    {
        _store.Ahrs.RollZero = 0.3;
        Assert.That(Roll("roll.zeroCalibrate"), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard), "no fix yet");
        Rolls(0.9);
        _now += TractorRollTurnZeroService.LevelRollWindowMs;   // the GPS silent a second
        Assert.That(Roll("roll.zeroCalibrate"), Is.EqualTo(TractorRollTurnZeroService.NoRollHeard));
        Assert.Multiple(() =>
        {
            Assert.That(_store.Ahrs.RollZero, Is.EqualTo(0.3), "not changed");
            Assert.That(_store.Calibrations.Latest(CalibrationKinds.RollZero), Is.Null, "nothing recorded");
            _config.DidNotReceive().SaveProfiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ProfilesSaveOutcome>());
        });
    }
}
