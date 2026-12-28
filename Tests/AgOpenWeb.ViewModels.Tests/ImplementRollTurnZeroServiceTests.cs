// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Calibration;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Network IO › Implement GPS › <i>Zero by turning round</i> through the service (fork only; a tester's seed drill with no
/// level ground, 8 Dec 2026): the board's sentences heard on its port, the first way measured, the implement turned
/// round, the second way, and the zero kept in the setting, saved, told and kept in the calibration history. The rule
/// itself is <c>ImplementRollTurnZeroTests</c> (Models).
/// </summary>
[TestFixture, NonParallelizable] // UDP 9990, the data folder
public class ImplementRollTurnZeroServiceTests
{
    private ConfigurationStore _config = null!;
    private IConfigurationService _configService = null!;
    private List<ManualUiTimer> _timers = null!;
    private ImplementGpsService _service = null!;
    private List<string> _notices = null!;
    private string _dataRoot = null!;
    private string? _dataRootBefore;
    private int _time;   // the receiver's time of the next sentence, tenths of a second

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-implturn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot);
        _config = new ConfigurationStore();
        _configService = Substitute.For<IConfigurationService>();
        _configService.TrySaveAppSettings().Returns(true);   // the file takes them
        _timers = new List<ManualUiTimer>();
        _service = new ImplementGpsService(_config, new InlineUiDispatcher(), new RecordingTimerFactory(_timers),
            NullLogger<ImplementGpsService>.Instance, _configService);
        _notices = new List<string>();
        _service.Notice += _notices.Add;
        _time = 0;
        _config.Connections.ImplementGpsEnabled = true;
        _config.Connections.ImplementGpsRollZero = 0.13;   // the zero left from before
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
    }

    [TearDown]
    public void TearDown()
    {
        _service.Dispose();
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch (IOException) { }
    }

    // The board standing still: 10 s and a tenth of $PAOGI at 10 Hz (or the first fixes of it), heard from fromMs, its
    // roll and heading as given, the service looking at them every second (its 5 Hz look; the receiver keeps 10 s of
    // fixes for it), or not at all (look false: a host loop held up). From the fix floatFrom on the receiver is RTK
    // float, and the dual's roll reads 0. From from (null: not looked at).
    private void Stand(long fromMs, double roll, double heading, int floatFrom = int.MaxValue, IPAddress? from = null,
        int fixes = 101, bool look = true)
    {
        for (int i = 0; i < fixes; i++)
        {
            int quality = i >= floatFrom ? 5 : 4;
            double r = i >= floatFrom ? 0 : roll + 0.05 * Math.Sin(i * 1.7);
            int t = 10 * 36000 + _time++;   // 10:00:00.0 on
            int h = t / 36000, m = t / 600 % 60;
            double s = t % 600 / 10.0;
            string body = string.Create(CultureInfo.InvariantCulture,
                $"PAOGI,{h:00}{m:00}{s:00.00},4000.0000000,N,00800.0000000,W,{quality},30,0.5,85.1,0.8,0.0,{heading:0.00},{r:0.000},0.0,0,W0");
            byte sum = 0;
            foreach (char ch in body) sum ^= (byte)ch;
            _service.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
                fromMs + i * 100L, from);
            if (look && i % 10 == 9) _service.StatusTick();
        }
    }

    [Test]
    public void Both_ways_measured_keep_their_mean_as_the_zero_saved_told_and_in_the_history()
    {
        _service.RollZeroTurn("start");
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.FirstWay));
        Assert.That(_service.View.TurnSecondsLeft, Is.EqualTo(10));

        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);   // the ground 2.5° right side down, the board 0.8° off
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));
            Assert.That(_service.View.TurnFirstDeg, Is.EqualTo(3.3).Within(0.01));
            Assert.That(_notices, Has.Count.EqualTo(1));
            Assert.That(_notices[0], Does.Contain("first way 3.3").And.Contain("Turn the implement round"));
            Assert.That(_config.Calibrations.Latest(CalibrationKinds.ImplementRollZero), Is.Null, "kept when it ends");
        });

        _service.RollZeroTurn("second");
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.SecondWay));
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        var c = _config.Connections;
        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(c.ImplementGpsRollZero, Is.EqualTo(0.8).Within(0.01));
            _configService.Received(1).TrySaveAppSettings();
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_service.View.RollZero, Is.EqualTo(0.8).Within(0.01), "the card's button shows it");
            Assert.That(_notices[^1], Does.Contain("Roll zero 0.80° kept (was 0.13°)").And.Contain("tilts 2.5°"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Get("zeroDeg"), Is.EqualTo(0.8).Within(0.01));
            Assert.That(rec.Get("zeroBeforeDeg"), Is.EqualTo(0.13));
            Assert.That(rec.Get("groundRollDeg"), Is.EqualTo(2.5).Within(0.01));
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01));
            Assert.That(rec.Get("secondWayRollDeg"), Is.EqualTo(-1.7).Within(0.01));
            Assert.That(rec.Get("firstWayCount"), Is.EqualTo(101));
            Assert.That(rec.Get("turnDeg"), Is.EqualTo(180).Within(0.01));
            Assert.That(rec.Get("apartAcrossM"), Is.EqualTo(0).Within(0.01));
        });
    }

    [Test]
    public void A_way_refused_is_told_and_kept_as_not_set_with_what_it_measured()
    {
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10, floatFrom: 40);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_notices[^1], Does.Contain("not RTK fixed").And.Contain("Press Zero by turning round again"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.NotSet));
            Assert.That(rec.Notes, Does.Contain("Refused: " + RollTurnZero.NotRtk));
            Assert.That(rec.Get("partialCount"), Is.EqualTo(40), "what the way had taken by then");
            Assert.That(rec.Get("partialRollDeg"), Is.EqualTo(3.3).Within(0.02));
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13), "the setting as it was");
            _configService.DidNotReceive().TrySaveAppSettings();
        });
    }

    [Test]
    public void Implement_GPS_switched_off_stops_it()
    {
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View, Is.SameAs(ImplementGpsView.Off));
            Assert.That(_notices[^1], Does.Contain("stopped: Implement GPS switched off"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01), "the way measured, kept");
        });

        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle), "switched on again: not started");
        _service.RollZeroTurn("second");
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle), "no first way to go on from");
    }

    [Test]
    public void Cancel_from_the_screen_and_a_start_with_the_port_closed()
    {
        _service.RollZeroTurn("start");
        _service.RollZeroTurn("cancel");
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_notices[^1], Is.EqualTo("Roll zero by turning round stopped. The zero is as it was."));
            Assert.That(_config.Calibrations.Latest(CalibrationKinds.ImplementRollZero), Is.Null, "nothing measured: nothing kept");
        });

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();
        _service.RollZeroTurn("start");
        Assert.That(_notices[^1], Does.Contain("Implement GPS is off"));
        _service.RollZeroTurn("nonsense");   // an unknown word does nothing
    }

    // Sourcery on fork #651 (8 Dec 2026): a second press or another screen's start, another board heard between the
    // ways, another vehicle loaded meanwhile, the port taken by another program.

    [Test]
    public void A_start_while_it_is_under_way_keeps_what_is_measured()
    {
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        _service.RollZeroTurn("start");
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), "the first way kept");
            Assert.That(_service.View.TurnFirstDeg, Is.EqualTo(3.3).Within(0.01));
            Assert.That(_notices[^1], Is.EqualTo("Roll zero by turning round is under way: Cancel it to start again."));
        });
    }

    [Test]
    public void Another_board_heard_between_the_ways_stops_it_with_the_zero_as_it_was()
    {
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10, from: IPAddress.Parse("192.168.5.130"));
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        _service.RollZeroTurn("second");
        // the first board silent 10 s: the receiver follows the one now heard (stopped by its first fix, whenever heard)
        Stand(base1 + 20_000, roll: -1.7, heading: 190, from: IPAddress.Parse("192.168.5.131"));
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_notices[^1], Does.Contain("stopped: another implement board is heard (192.168.5.131)"));
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13));
            _configService.DidNotReceive().TrySaveAppSettings();
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01));
        });
    }

    [Test]
    public void The_record_goes_to_the_vehicle_in_use_when_it_started()
    {
        var recorded = new List<CalibrationRecord>();
        _config.Calibrations.Recorded += recorded.Add;
        _config.ActiveVehicleProfileName = "Maxxum 135";
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();

        _config.ActiveVehicleProfileName = "Puma 180";   // another vehicle loaded between the ways
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        Assert.Multiple(() =>
        {
            Assert.That(recorded, Has.Count.EqualTo(1));
            Assert.That(recorded[0].Vehicle, Is.EqualTo("Maxxum 135"));
            Assert.That(_config.Calibrations.Latest(CalibrationKinds.ImplementRollZero), Is.Null, "not in the Puma's history");
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.8).Within(0.01),
                "the zero is the app's setting (AppSettings), not a vehicle profile's");
        });
    }

    [Test]
    public void AgOpenWeb_closed_between_the_ways_keeps_what_the_first_way_measured_in_the_history_file()
    {
        // the backend's stop as a head makes it: the calibration history stops first of the services, so the record of a
        // roll zero under way is made before it does (Sourcery on fork #651: it was never made)
        string folder = Path.Combine(_dataRoot, CalibrationHistoryService.FolderName);
        var history = new CalibrationHistoryService(_config, new InlineUiDispatcher(), folder: folder);
        _config.ActiveVehicleProfileName = "Maxxum 135";
        history.Start();
        var sp = new ServiceCollection()
            .AddSingleton(_service).AddSingleton(history)
            .AddSingleton(Substitute.For<IChartDataService>()).AddSingleton(Substitute.For<IGpsPipelineService>())
            .AddSingleton(Substitute.For<IAutoSteerService>()).AddSingleton(Substitute.For<IBatteryService>())
            .BuildServiceProvider();
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        AgOpenWeb.RemoteWiring.WebBackend.StopServices(sp, new MainViewModelBuilder().Build());

        string file = CalibrationHistoryService.FileFor(folder, "Maxxum 135");
        Assert.Multiple(() =>
        {
            Assert.That(_notices[^1], Does.Contain("stopped: AgOpenWeb closed"));
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13), "the zero as it was");
            Assert.That(File.Exists(file), Is.True, "written by the history before it stopped");
            Assert.That(File.ReadAllText(file), Does.Contain(CalibrationKinds.ImplementRollZero).And.Contain("firstWayRollDeg")
                .And.Contain(CalibrationOutcomes.Stopped));
        });
    }

    [Test]
    public void The_end_at_the_stop_runs_on_the_host_loop_from_another_thread()
    {
        // WebBackend.StopServices runs where the web server's stop ends, not on the host loop
        _service.Dispose();   // UDP 9990 for the one on a real host loop
        using var loop = new HostLoopDispatcher();
        _service = new ImplementGpsService(_config, loop, loop, NullLogger<ImplementGpsService>.Instance, _configService);
        _service.Notice += _notices.Add;
        loop.InvokeAsync(() =>
        {
            _service.StatusTick();
            _service.RollZeroTurn("start");
            Stand(Environment.TickCount64, roll: 3.3, heading: 10);
            _service.StatusTick();
        }).Wait(TimeSpan.FromSeconds(10));
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), _service.View.Error);
        Assert.That(loop.CheckAccess(), Is.False);

        bool ended = _service.EndRollZeroTurn(TimeSpan.FromSeconds(5));

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(ended, Is.True);
            Assert.That(_notices[^1], Does.Contain("stopped: AgOpenWeb closed"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01));
        });
        int told = _notices.Count;
        Assert.That(_service.EndRollZeroTurn(TimeSpan.FromSeconds(5)), Is.True, "nothing under way: nothing to end");
        Assert.That(_notices, Has.Count.EqualTo(told), "and nothing told");
        loop.Dispose();
        Assert.That(_service.EndRollZeroTurn(TimeSpan.FromSeconds(5)), Is.False, "the loop gone: nothing done, nothing thrown");
    }

    [Test]
    public void Two_boards_in_one_queue_taken_late_are_not_one_way()
    {
        // the host loop held up while the first board went silent and another was followed: each fix by the board it
        // came from, not by the one followed when the queue is taken (Sourcery on fork #651)
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10, from: IPAddress.Parse("192.168.5.130"), fixes: 30, look: false);
        Stand(base1 + 9_000, roll: -1.7, heading: 10, from: IPAddress.Parse("192.168.5.131"), fixes: 30, look: false);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_notices[^1], Does.Contain("stopped: another implement board is heard (192.168.5.131)"));
            Assert.That(rec!.Get("partialCount"), Is.EqualTo(30), "the first board's fixes only");
            Assert.That(rec.Get("partialRollDeg"), Is.EqualTo(3.3).Within(0.05));
        });
    }

    [Test]
    public void The_record_follows_the_vehicle_profile_renamed_before_it_ends()
    {
        var recorded = new List<CalibrationRecord>();
        _config.Calibrations.Recorded += recorded.Add;
        _config.ActiveVehicleProfileName = "Maxxum 135";
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();

        // the history's files go to the new name with the rename: the record goes there too (Sourcery on fork #651)
        _configService.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(new object(), new VehicleProfileRename("Maxxum 135", "Maxxum 135 duals"));
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        Assert.That(recorded.Select(r => r.Vehicle), Is.EqualTo(new[] { "Maxxum 135 duals" }));
    }

    [Test]
    public void A_way_refused_at_its_first_fix_is_in_the_history_too()
    {
        // not RTK fixed from the first fix: nothing measured, and the refusal is kept (Sourcery on fork #651)
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10, floatFrom: 0);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_notices[^1], Does.Contain("not RTK fixed"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.NotSet));
            Assert.That(rec.Get("partialCount"), Is.EqualTo(0));
            Assert.That(rec.Notes, Has.Some.EqualTo("Refused: " + RollTurnZero.NotRtk));
        });
    }

    [Test]
    public void The_wiring_takes_a_screen_s_command_and_refuses_the_settings_it_goes_by_while_it_is_under_way()
    {
        // what a screen's implGps.rollZeroTurn and config.set reach, before the wiring's switch (Sourcery on fork #651: the
        // switch's case was looked for in the file, never run; the page's own button waited, another screen did not)
        bool Send(string cmd, string arg, out string? note) =>
            AgOpenWeb.RemoteWiring.RemoteServerWiring.ApplyImplementGpsCommand(_service, cmd, arg, out note);

        Assert.That(Send("config.set", "conn.implementGpsRollZero:1.5", out _), Is.False, "nothing under way: the switch sets it");
        Assert.That(Send("implGps.rollZeroTurn", "start", out var started), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(started, Is.Null);
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.FirstWay));
            foreach (var set in new[] { "conn.implementGpsRollZero:1.5", "conn.implementGpsAntennaRight:0.3", "conn.implementGpsRollInvert:1" })
            {
                Assert.That(Send("config.set", set, out var refused), Is.True, set);
                Assert.That(refused, Does.StartWith("Roll zero by turning round is under way: Cancel it"), set);
            }
            Assert.That(Send("config.set", "conn.implementGpsAntennaHeight:2.4", out _), Is.False, "not a setting it goes by");
            Assert.That(Send("track.select", "0", out _), Is.False);
        });
        Assert.That(Send("implGps.rollZeroTurn", "cancel", out _), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_notices[^1], Does.StartWith("Roll zero by turning round stopped"));
            Assert.That(Send("config.set", "conn.implementGpsRollZero:1.5", out _), Is.False, "ended: the switch sets it again");
        });
    }

    [TestCase("conn.implementGpsRollInvert")]
    [TestCase("conn.implementGpsAntennaRight")]
    [TestCase("conn.implementGpsRollZero")]
    public void A_setting_it_goes_by_changed_under_it_stops_it_and_keeps_that_setting(string changed)
    {
        // a settings reset does not go by the wiring's refusal: the two ways put right with different measures are no
        // zero, and a zero set meanwhile is not put over (Sourcery on fork #651)
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        var c = _config.Connections;
        switch (changed)
        {
            case "conn.implementGpsRollInvert": c.ImplementGpsRollInvert = true; break;
            case "conn.implementGpsAntennaRight": c.ImplementGpsAntennaRight = 0.4; break;
            default: c.ImplementGpsRollZero = 0.5; break;
        }
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_notices[^1], Does.Contain("stopped: Antenna right of centre, Invert roll or the roll zero was changed"));
            Assert.That(c.ImplementGpsRollZero, Is.EqualTo(changed == "conn.implementGpsRollZero" ? 0.5 : 0.13),
                "the zero as it was, or as it was set meanwhile");
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Get("rollInvert"), Is.EqualTo(0), "measured with the settings at its start");
            Assert.That(rec.Get("antennaRightM"), Is.EqualTo(0));
            Assert.That(rec.Get("zeroBeforeDeg"), Is.EqualTo(0.13));
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01));
        });
    }

    [Test]
    public void A_fix_queued_before_the_press_from_the_board_followed_then_pins_nothing()
    {
        // the receiver followed another board just before the press, and the old board's last fixes are taken with the
        // first way's: the way is the new board's (Sourcery on fork #651: it was pinned to the old one and stopped)
        long base1 = Environment.TickCount64;
        Stand(base1 - 10_000, roll: 3.3, heading: 10, from: IPAddress.Parse("192.168.5.130"), fixes: 20, look: false);
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10, from: IPAddress.Parse("192.168.5.131"));
        _service.StatusTick();

        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), string.Join(" / ", _notices));
            Assert.That(_notices, Has.None.Contains("another implement board"));
        });
    }

    [Test]
    public void An_end_the_host_loop_had_not_begun_when_the_stop_s_wait_ran_out_never_runs()
    {
        // it would come after the calibration history stopped, its record in no file (Sourcery on fork #651)
        _service.Dispose();   // UDP 9990 for the one on a real host loop
        using var loop = new HostLoopDispatcher();
        _service = new ImplementGpsService(_config, loop, loop, NullLogger<ImplementGpsService>.Instance, _configService);
        _service.Notice += _notices.Add;
        loop.InvokeAsync(() =>
        {
            _service.StatusTick();
            _service.RollZeroTurn("start");
            Stand(Environment.TickCount64, roll: 3.3, heading: 10);
            _service.StatusTick();
        }).Wait(TimeSpan.FromSeconds(10));
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), _service.View.Error);
        int told = _notices.Count;

        using var held = new ManualResetEventSlim();
        _ = loop.InvokeAsync(() => held.Wait(TimeSpan.FromSeconds(10)));   // the host loop held up
        bool ended = _service.EndRollZeroTurn(TimeSpan.FromMilliseconds(200));
        held.Set();
        loop.InvokeAsync(() => { }).Wait(TimeSpan.FromSeconds(10));   // the loop free again: the end queued has its turn

        var stepAfterTheStop = _service.View.TurnStep;
        // the backend's stop goes on (the service stopped, then the history), and a tick queued behind it on the host
        // loop closes the port: switched off is a stop, but it tells and records nothing after the stop (Sourcery on fork #651)
        _service.Stop();
        loop.InvokeAsync(() => _service.StatusTick()).Wait(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(ended, Is.False);
            Assert.That(stepAfterTheStop, Is.EqualTo(RollTurnStep.TurnRound), "left as it was");
            Assert.That(_service.View.Listening, Is.False, "the tick after the stop ran");
            Assert.That(_notices, Has.Count.EqualTo(told), "nothing told late");
            Assert.That(_config.Calibrations.Latest(CalibrationKinds.ImplementRollZero), Is.Null, "nothing recorded late");
        });
    }

    [Test]
    public void An_end_begun_at_the_stop_and_held_up_is_waited_for_no_longer_than_as_long_again()
    {
        // the backend's stop is bounded whatever holds the end up (Sourcery on fork #651): here a screen told of it
        _service.Dispose();   // UDP 9990 for the one on a real host loop
        using var loop = new HostLoopDispatcher();
        using var held = new ManualResetEventSlim();
        using var begun = new ManualResetEventSlim();
        _service = new ImplementGpsService(_config, loop, loop, NullLogger<ImplementGpsService>.Instance, _configService);
        _service.Notice += msg =>
        {
            _notices.Add(msg);
            if (!msg.Contains("AgOpenWeb closed", StringComparison.Ordinal)) return;
            begun.Set();
            held.Wait(TimeSpan.FromSeconds(20));
        };
        loop.InvokeAsync(() =>
        {
            _service.StatusTick();
            _service.RollZeroTurn("start");
            Stand(Environment.TickCount64, roll: 3.3, heading: 10);
            _service.StatusTick();
        }).Wait(TimeSpan.FromSeconds(10));
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), _service.View.Error);

        // a second for the idle host loop to begin the end (a busy test machine too: Sourcery on fork #651), then held
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool ended = _service.EndRollZeroTurn(TimeSpan.FromSeconds(1));
        watch.Stop();
        bool wasBegun = begun.IsSet;
        held.Set();
        loop.InvokeAsync(() => { }).Wait(TimeSpan.FromSeconds(10));   // the end goes on to its end on the host loop

        Assert.Multiple(() =>
        {
            Assert.That(wasBegun, Is.True, "the end had begun on the host loop: this test is about one held up there");
            Assert.That(ended, Is.False, "not ended in time");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "the stop went on: twice the wait, not the 20 s held");
            Assert.That(_notices[^1], Does.Contain("stopped: AgOpenWeb closed"));
            Assert.That(_config.Calibrations.Latest(CalibrationKinds.ImplementRollZero), Is.Null,
                "the stop went on and closed the history: its record is not added after it (Sourcery on fork #651)");
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13), "a stop, never a zero kept");
        });
    }

    [Test]
    public void A_start_queued_behind_the_stop_s_end_is_refused()
    {
        // nothing would end or record a run begun after the stop's end (Sourcery on fork #651): a screen's start already
        // queued on the host loop behind the end the stop posts, the loop held up meanwhile
        _service.Dispose();   // UDP 9990 for the one on a real host loop
        using var hostLoop = new HostLoopDispatcher();
        var loop = new LoopTellingPosts(hostLoop);
        _service = new ImplementGpsService(_config, loop, hostLoop, NullLogger<ImplementGpsService>.Instance, _configService);
        _service.Notice += _notices.Add;
        hostLoop.InvokeAsync(_service.StatusTick).Wait(TimeSpan.FromSeconds(10));
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);

        using var held = new ManualResetEventSlim();
        hostLoop.Post(() => held.Wait(TimeSpan.FromSeconds(20)));
        var end = Task.Run(() => _service.EndRollZeroTurn(TimeSpan.FromSeconds(10)));
        Assert.That(loop.Posted.Wait(TimeSpan.FromSeconds(10)), Is.True, "the stop's end posted to the host loop");
        var start = hostLoop.InvokeAsync(() => _service.RollZeroTurn("start"));   // behind it
        held.Set();

        Assert.Multiple(() =>
        {
            Assert.That(end.Wait(TimeSpan.FromSeconds(10)) && end.Result, Is.True, "ended in time");
            Assert.That(start.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle), "not started");
            Assert.That(_notices[^1], Does.Contain("AgOpenWeb is closing"));
        });
    }

    // The host loop, telling when something was posted to it (InvokeAsync), so a test can queue its own work behind that.
    private sealed class LoopTellingPosts(HostLoopDispatcher loop) : IUiDispatcher
    {
        public ManualResetEventSlim Posted { get; } = new();
        public bool CheckAccess() => loop.CheckAccess();
        public void Post(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default) => loop.Post(action, priority);
        public Task InvokeAsync(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default)
        {
            var task = loop.InvokeAsync(action, priority);
            Posted.Set();
            return task;
        }
    }

    [Test]
    public void Implement_GPS_switched_off_with_a_whole_second_way_still_queued_keeps_no_zero()
    {
        // switched off is a stop, and a stop never keeps a zero: the run stops before the fixes still queued are
        // taken (Sourcery on fork #651)
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        _service.RollZeroTurn("second");
        long base2 = Environment.TickCount64;   // the second way's fixes heard from its press on
        Stand(base2, roll: -1.7, heading: 190, fixes: 91);                                // looked at to its 90th fix
        Stand(base2 + 9_100, roll: -1.7, heading: 190, fixes: 10, look: false);          // the rest of it still queued
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.SecondWay));

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13), "the zero as it was");
            _configService.DidNotReceive().TrySaveAppSettings();
            Assert.That(_notices[^1], Does.Contain("stopped: Implement GPS switched off"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
        });
    }

    [Test]
    public void A_zero_kept_that_can_t_be_saved_is_told_and_recorded_all_the_same()
    {
        // the save failing (Sourcery on fork #651): the zero is in force until AgOpenWeb closes, and the operator knows
        _configService.TrySaveAppSettings().Returns(_ => throw new IOException("The disk is full"));
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.8).Within(0.01));
            Assert.That(_notices[^1], Does.Contain("Roll zero 0.80° kept").And.Contain("could not be saved"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Summary, Does.Contain("could not be saved"));
        });
    }

    [Test]
    public void A_zero_kept_with_no_settings_service_to_save_it_is_told_so()
    {
        // a service made without one (Sourcery on fork #651): kept for now, and the operator is not told it is saved
        _service.Dispose();   // UDP 9990 for the one without
        _service = new ImplementGpsService(_config, new InlineUiDispatcher(), new RecordingTimerFactory(_timers),
            NullLogger<ImplementGpsService>.Instance);
        _service.Notice += _notices.Add;
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        Assert.Multiple(() =>
        {
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.8).Within(0.01));
            Assert.That(_notices[^1], Does.Contain("Roll zero 0.80° kept").And.Contain("could not be saved"));
        });
    }

    [Test]
    public void A_start_with_the_port_taken_by_another_program_says_so()
    {
        var other = new ImplementGpsService(_config, new InlineUiDispatcher(), new RecordingTimerFactory(new List<ManualUiTimer>()),
            NullLogger<ImplementGpsService>.Instance, _configService);
        var said = new List<string>();
        other.Notice += said.Add;
        try
        {
            other.StatusTick();   // UDP 9990 is held by this test's own service
            Assert.That(other.View.Listening, Is.False);
            other.RollZeroTurn("start");
            Assert.Multiple(() =>
            {
                Assert.That(said[^1], Does.Contain("could not be opened").And.EndWith("Nothing to measure the roll with."));
                Assert.That(other.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            });
        }
        finally { other.Dispose(); }
    }

    [Test]
    public void A_fix_queued_before_the_press_is_not_the_way_s_even_in_the_press_s_own_millisecond()
    {
        // a fix queued before the press, heard (by the receiver's clock) not before it: taken as heard before the press,
        // as it was (Sourcery on fork #651: one heard in the press's own millisecond was the way's)
        long base1 = Environment.TickCount64 + 1_000;
        Stand(base1, roll: 9.9, heading: 10, fixes: 5, look: false);
        _service.RollZeroTurn("start");
        Stand(base1 + 1_000, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), string.Join(" / ", _notices));
        _service.RollZeroTurn("cancel");

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(rec!.Get("firstWayCount"), Is.EqualTo(101), "the way's own fixes only");
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01));
        });
    }

    [Test]
    public void The_record_keeps_the_antenna_height_the_run_started_with()
    {
        // only its record reads it (the roll is the antenna's, the spot is on the ground), so it may change under it; the
        // record says what the run was measured with (Sourcery on fork #651)
        _config.Connections.ImplementGpsAntennaHeight = 2.5;
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        _config.Connections.ImplementGpsAntennaHeight = 3.1;
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set), "a change of height does not stop it");
            Assert.That(rec.Get("antennaHeightM"), Is.EqualTo(2.5));
        });
    }

    [Test]
    public void A_setting_it_goes_by_changed_while_no_fix_comes_stops_it_on_the_look()
    {
        // the board silent between the ways: a settings reset is seen on the 5 Hz look, so the wiring does not keep
        // refusing the screens' change until a fix comes or the 30 minutes run out (Sourcery on fork #651)
        _service.RollZeroTurn("start");
        Stand(Environment.TickCount64, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        _config.Connections.ImplementGpsRollInvert = true;
        _service.StatusTick();   // no fix queued
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_service.RollZeroTurnUnderWay, Is.False, "the screens may change the settings again");
            Assert.That(_notices[^1], Does.Contain("stopped: Antenna right of centre, Invert roll or the roll zero was changed"));
        });
    }

    [Test]
    public void A_zero_kept_the_settings_file_did_not_take_is_told_so()
    {
        // the save answers false (the disk or the file refused), with no throw (Sourcery on fork #651)
        _configService.TrySaveAppSettings().Returns(false);
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        _service.RollZeroTurn("second");
        Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            _configService.Received(1).TrySaveAppSettings();
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.8).Within(0.01), "in force until AgOpenWeb closes");
            Assert.That(_notices[^1], Does.Contain("Roll zero 0.80° kept").And.Contain("could not be saved"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Summary, Does.Contain("could not be saved"));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Another_tool_profile_in_use_between_the_ways_stops_it(bool fixesComing)
    {
        // the two ways may be two implements (Sourcery on fork #651): stopped, the zero as it was, with a fix coming or
        // on the 5 Hz look
        _config.ActiveToolProfileName = "Gaspardo Diretta";
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        _config.ActiveToolProfileName = "Barra pulverizador";
        if (fixesComing)
        {
            _service.RollZeroTurn("second");
            Stand(Environment.TickCount64, roll: -1.7, heading: 190);
        }
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13), "the zero as it was");
            _configService.DidNotReceive().TrySaveAppSettings();
            Assert.That(_notices[^1], Does.Contain("stopped: another tool profile is in use (Barra pulverizador, not Gaspardo Diretta)"));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Stopped));
            Assert.That(rec.Get("firstWayRollDeg"), Is.EqualTo(3.3).Within(0.01));
        });
    }

    [Test]
    public void A_fix_queued_before_the_second_press_is_not_the_second_way_s()
    {
        // each press marks the receiver's queue (Sourcery on fork #651): one queued before the second press, stamped at or
        // after it, is not the second way's
        _service.RollZeroTurn("start");
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10);
        _service.StatusTick();
        long base2 = Environment.TickCount64 + 1_000;
        Stand(base2, roll: 9.9, heading: 190, fixes: 5, look: false);
        _service.RollZeroTurn("second");
        Stand(base2 + 1_000, roll: -1.7, heading: 190);
        _service.StatusTick();

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set), string.Join(" / ", _notices));
            Assert.That(rec.Get("secondWayCount"), Is.EqualTo(101), "the way's own fixes only");
            Assert.That(rec.Get("secondWayRollDeg"), Is.EqualTo(-1.7).Within(0.01));
        });
    }

    [Test]
    public void A_record_held_up_past_the_stop_s_waits_is_not_added_after_the_history_closed()
    {
        // the zero kept and its save held up on the host loop while the stop's waits ran out: once the stop closed the
        // history, the record that save was going to add is not added (Sourcery on fork #651)
        _service.Dispose();   // UDP 9990 for the one on a real host loop
        using var loop = new HostLoopDispatcher();
        using var saving = new ManualResetEventSlim();
        using var letSave = new ManualResetEventSlim();
        _configService.TrySaveAppSettings().Returns(_ => { saving.Set(); letSave.Wait(TimeSpan.FromSeconds(20)); return true; });
        _service = new ImplementGpsService(_config, loop, loop, NullLogger<ImplementGpsService>.Instance, _configService);
        _service.Notice += _notices.Add;
        var run = loop.InvokeAsync(() =>
        {
            _service.StatusTick();
            _service.RollZeroTurn("start");
            Stand(Environment.TickCount64, roll: 3.3, heading: 10);
            _service.StatusTick();
            _service.RollZeroTurn("second");
            Stand(Environment.TickCount64, roll: -1.7, heading: 190);
            _service.StatusTick();   // kept, and held in its save
        });
        Assert.That(saving.Wait(TimeSpan.FromSeconds(10)), Is.True, "the zero kept is being saved: " + string.Join(" / ", _notices));

        bool ended = _service.EndRollZeroTurn(TimeSpan.FromMilliseconds(200));
        letSave.Set();
        Assert.That(run.Wait(TimeSpan.FromSeconds(10)), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(ended, Is.False, "the stop went on without the end");
            Assert.That(_config.Calibrations.Latest(CalibrationKinds.ImplementRollZero), Is.Null, "nothing added after the history closed");
        });
    }

    [Test]
    public void The_view_carries_the_card_s_checks_and_once_turned_round_the_turn_and_the_spot()
    {
        // the calibration card shows them as they are made (a tester with no marks on the ground asked how he would know
        // he was within 5°, 8 Dec 2026): on the last fix heard, not the paired one, which waits for the tractor's
        const RollTurnChecks ready = RollTurnChecks.Heard | RollTurnChecks.RtkFixed | RollTurnChecks.RollRead | RollTurnChecks.Heading
            | RollTurnChecks.Still;
        long base1 = Environment.TickCount64;
        Stand(base1, roll: 3.3, heading: 10, fixes: 20);
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnChecks, Is.EqualTo(ready), "before anything is pressed");
            Assert.That(_service.View.TurnOffRoundDeg, Is.NaN, "no first way to turn round from");
        });

        _service.RollZeroTurn("start");
        Stand(base1 + 2_000, roll: 3.3, heading: 10);   // its first fix within 2 s of the press
        _service.StatusTick();
        Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound));

        Stand(base1 + 20_000, roll: -1.7, heading: 187, fixes: 5);
        _service.StatusTick();
        var turned = _service.View;
        Stand(base1 + 21_000, roll: -1.7, heading: 197, fixes: 5);
        _service.StatusTick();
        var tooFar = _service.View;
        Stand(base1 + 22_000, roll: 0, heading: 190, floatFrom: 0, fixes: 5);
        _service.StatusTick();
        var floating = _service.View;
        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();

        Assert.Multiple(() =>
        {
            Assert.That(turned.TurnChecks, Is.EqualTo(ready | RollTurnChecks.TurnedRound | RollTurnChecks.SameSpot));
            Assert.That(turned.TurnOffRoundDeg, Is.EqualTo(-3).Within(0.01), "3° left of turned round");
            Assert.That(turned.TurnApartAcrossM, Is.EqualTo(0).Within(0.01));
            Assert.That(turned.TurnApartAlongM, Is.EqualTo(0).Within(0.01));
            Assert.That(tooFar.TurnChecks, Is.EqualTo(ready | RollTurnChecks.SameSpot));
            Assert.That(tooFar.TurnOffRoundDeg, Is.EqualTo(7).Within(0.01));
            Assert.That(floating.TurnChecks, Is.EqualTo(ready & ~RollTurnChecks.RtkFixed | RollTurnChecks.TurnedRound | RollTurnChecks.SameSpot));
            Assert.That(_service.View.TurnChecks, Is.EqualTo(RollTurnChecks.None), "Implement GPS off");
            Assert.That(_service.View.TurnOffRoundDeg, Is.NaN);
        });
    }

    // One antenna and an IMU (21 Dec 2026): the board sends $PANDA, the IMU's heading and roll in tenths of a degree (its
    // north its own: ImuNorth on from the true one), no antennas' heading. One sentence at (e, n) metres from the board's
    // place, heard at atMs.
    private const double ImuNorth = 52;

    private void Panda(long atMs, double e, double n, double heading, double roll, double knots)
    {
        int t = 10 * 36000 + _time++;
        int h = t / 36000, m = t / 600 % 60;
        double s = t % 600 / 10.0;
        double lat = 40 + n / 6_371_000 * 180 / Math.PI;
        double lon = 8 - e / (6_371_000 * Math.Cos(40 * Math.PI / 180)) * 180 / Math.PI;   // degrees west: east is less
        int latD = (int)lat, lonD = (int)lon;
        string body = string.Create(CultureInfo.InvariantCulture,
            $"PANDA,{h:00}{m:00}{s:00.00},{latD:00}{(lat - latD) * 60:00.0000000},N,{lonD:000}{(lon - lonD) * 60:00.0000000},W,4,30,0.5,85.1,0.8,{knots:0.000},{(int)Math.Round((heading + ImuNorth) % 360 * 10)},{(int)Math.Round(roll * 10)},0,0,W0");
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        _service.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
            atMs, null);
    }

    // Driven forwards along heading onto (e, n) for 5 m at 1 m/s, then standing still 2 s, the last fix heard about now:
    // the board's way onto the spot before the press.
    private void DriveOnto(double e, double n, double heading, double roll)
    {
        long t0 = Environment.TickCount64 - 7000;
        double hr = heading * Math.PI / 180;
        for (int i = 0; i < 70; i++)
        {
            double back = Math.Max(0, (50 - i) / 10.0);
            Panda(t0 + i * 100L, e - back * Math.Sin(hr), n - back * Math.Cos(hr), heading, roll, i < 50 ? 1.94 : 0.01);
            if (i % 10 == 9) _service.StatusTick();
        }
    }

    // The board standing: 10 s and a tenth of $PANDA at 10 Hz, heard from now.
    private void StandPanda(double e, double n, double heading, double roll)
    {
        long t0 = Environment.TickCount64;
        for (int i = 0; i < 101; i++)
        {
            Panda(t0 + i * 100L, e, n, heading, roll + 0.05 * Math.Sin(i * 1.7), 0.01);
            if (i % 10 == 9) _service.StatusTick();
        }
        _service.StatusTick();
    }

    [Test]
    public void With_one_antenna_and_an_IMU_each_way_takes_its_heading_from_the_drive_onto_the_spot()
    {
        DriveOnto(0, 0, 100, 3.3);
        _service.RollZeroTurn("start");
        StandPanda(0, 0, 100, 3.3);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.TurnRound), _notices.LastOrDefault());
            Assert.That(_notices[^1], Does.Contain("drive the last 3 m straight forwards onto the same spot"));
        });

        DriveOnto(0.05, -0.1, 280, -1.7);
        Assert.That(_service.View.TurnChecks.HasFlag(RollTurnChecks.ByDrive | RollTurnChecks.Heading
            | RollTurnChecks.TurnedRound | RollTurnChecks.SameSpot), Is.True, _service.View.TurnChecks.ToString());
        _service.RollZeroTurn("second");
        StandPanda(0.05, -0.1, 280, -1.7);

        var rec = _config.Calibrations.Latest(CalibrationKinds.ImplementRollZero);
        Assert.Multiple(() =>
        {
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.8).Within(0.05), "the mean of the two ways");
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(rec!.Outcome, Is.EqualTo(CalibrationOutcomes.Set));
            Assert.That(rec.Get("firstWayHeadingDeg"), Is.EqualTo(100).Within(0.5), "the drive's, not the IMU's north");
            Assert.That(rec.Get("secondWayHeadingDeg"), Is.EqualTo(280).Within(0.5));
            Assert.That(rec.Get("firstWayImuHeadingDeg"), Is.EqualTo(100 + ImuNorth).Within(0.06));
            Assert.That(rec.Get("firstWayDriveM"), Is.EqualTo(RollTurnZero.ApproachM).Within(0.15));
            Assert.That(rec.Get("turnDeg"), Is.EqualTo(180).Within(0.5));
        });
    }

    [Test]
    public void With_one_antenna_and_no_drive_onto_the_spot_the_first_way_is_refused_saying_what_to_do()
    {
        _service.RollZeroTurn("start");
        StandPanda(0, 0, 100, 3.3);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.TurnStep, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(_notices[^1], Does.Contain("must be driven forwards onto the spot just before"));
            Assert.That(_config.Connections.ImplementGpsRollZero, Is.EqualTo(0.13));
        });
    }
}
