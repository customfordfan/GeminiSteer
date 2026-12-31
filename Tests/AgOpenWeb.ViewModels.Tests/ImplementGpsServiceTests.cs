// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The implement's GPS as a service of its own (fork only): it takes its settings and state by injection, the
/// backend starts and stops it, and its state is the host loop's. What it does with the board's sentences is in
/// <c>ImplementGpsTrackerTests</c> (Services) and <see cref="ImplementWorkSwitchTests"/>.
/// </summary>
[TestFixture, NonParallelizable] // UDP 9990, the data folder
public class ImplementGpsServiceTests
{
    private ConfigurationStore _config = null!;
    private List<ManualUiTimer> _timers = null!;
    private ImplementGpsService _service = null!;
    private string _dataRoot = null!;
    private string? _dataRootBefore;

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-implsvc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot);   // the day's file: not in the developer's own folder
        _config = new ConfigurationStore();   // its own: nothing here reads the static one
        _plane = null;   // one fixture for every test: each service starts with none
        _timers = new List<ManualUiTimer>();
        _service = new ImplementGpsService(_config, new InlineUiDispatcher(),
            new RecordingTimerFactory(_timers), NullLogger<ImplementGpsService>.Instance);
    }

    // The plane last pushed to the service, as the view model pushes the field's: the pipeline names the plane each
    // cycle's metres are in, and the service leaves out a cycle of another plane, one that names none too.
    private LocalPlane? _plane;

    private void SetPlane(LocalPlane? plane)
    {
        _plane = plane;
        _service.SetLocalPlane(plane);
    }

    // A tractor fix as the pipeline gives it: in the plane pushed last (the real cycle is held to naming it by
    // CycleInputsTests.A_cycles_result_names_the_plane_its_metres_are_in_a_plane_pushed_while_it_runs_too).
    private void Cycle(GpsCycleResult result) => _service.OnCycle(result with { Plane = _plane });

    [TearDown]
    public void TearDown()
    {
        _service.Dispose();
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch (IOException) { }
    }

    // nobody else holds the port
    private static bool PortIsFree()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Bind(new IPEndPoint(IPAddress.Any, ImplementGpsReceiver.Port));
            return true;
        }
        catch (SocketException) { return false; }
    }

    [Test]
    public void It_looks_at_its_setting_five_times_a_second_on_a_timer_the_backend_starts()
    {
        Assert.That(_timers, Has.Count.EqualTo(1));
        Assert.That(_timers[0].Interval, Is.EqualTo(TimeSpan.FromMilliseconds(200)));
        Assert.That(_timers[0].IsEnabled, Is.False, "made, not started: the backend starts the services");

        _service.Start();
        Assert.That(_timers[0].IsEnabled, Is.True);

        _config.Connections.ImplementGpsEnabled = true;
        _timers[0].Fire();
        Assert.That(_service.View.Enabled, Is.True);
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
    }

    [Test]
    public void With_the_setting_off_nothing_is_opened_and_the_work_switch_is_not_its_own()
    {
        _config.Connections.ImplementGpsWorkSwitch = true;   // the option alone, Implement GPS off: not in force
        _service.StatusTick();
        Cycle(new GpsCycleResult());

        Assert.That(_service.View, Is.SameAs(ImplementGpsView.Off));
        Assert.That(_service.OwnsWorkSwitch, Is.False);
        Assert.That(PortIsFree(), Is.True);
    }

    [Test]
    public void The_port_follows_the_setting()
    {
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
        Assert.That(PortIsFree(), Is.False);

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();
        Assert.That(_service.View, Is.SameAs(ImplementGpsView.Off));
        Assert.That(PortIsFree(), Is.True);
    }

    // the simulator's implement board (phase 7b): a $PANDA with no time, as RealisticSimulation writes it
    private static string SimulatedBoardSentence()
    {
        const string body = "PANDA,,3907.2345678,N,00851.6789012,W,4,14,0.7,85.1,1.0,3.9,65535,12,,,W1";
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        return "$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n";
    }

    [Test]
    public void The_simulators_implement_is_shown_without_the_setting_or_the_port_and_let_go_when_it_stops()
    {
        Assume.That(PortIsFree(), Is.True, "another program holds UDP 9990");
        Assume.That(_config.Connections.ImplementGpsEnabled, Is.False);

        _service.TakeSimulated(SimulatedBoardSentence());
        _service.StatusTick();
        Assert.That(_service.View.Enabled, Is.True, "the sim bar's tick box alone: the card shows the implement");
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
        Assert.That(_service.View.Heard, Is.True);
        Assert.That(_service.View.Sentence, Is.EqualTo("PANDA"));
        Assert.That(PortIsFree(), Is.True, "the simulator needs no network, and no real board is mixed with it");

        Thread.Sleep((int)ImplementGpsService.SimulatorHoldMs + 150);   // the simulator unticked: nothing more comes
        _service.StatusTick();
        Assert.That(_service.View, Is.SameAs(ImplementGpsView.Off));
        Assert.That(PortIsFree(), Is.True, "let go once the simulator's sentences stop");
    }

    [Test]
    public void The_simulators_implement_is_not_taken_after_the_backend_stopped()
    {
        _service.Start();
        _service.Stop();
        _service.TakeSimulated(SimulatedBoardSentence());
        Assert.That(PortIsFree(), Is.True);
        Assert.That(_service.View, Is.SameAs(ImplementGpsView.Off));
    }

    // ---- The simulator stays out of real driving ----

    // A service that knows whether the simulator is the GPS source, as the backend's does.
    private (ImplementGpsService Service, IGpsPipelineService Pipeline) WithPipeline(bool simulator)
    {
        var pipeline = Substitute.For<IGpsPipelineService>();
        pipeline.IsSimulatorEnabled.Returns(simulator);
        return (new ImplementGpsService(_config, new InlineUiDispatcher(), new RecordingTimerFactory(_timers),
            NullLogger<ImplementGpsService>.Instance, pipeline: pipeline), pipeline);
    }

    [Test]
    public void A_simulators_sentence_is_refused_while_a_receiver_is_the_GPS_source()
    {
        var (service, _) = WithPipeline(simulator: false);
        using var _1 = service;
        service.TakeSimulated(SimulatedBoardSentence());
        service.StatusTick();
        Assert.That(service.View, Is.SameAs(ImplementGpsView.Off));

        _config.Connections.ImplementGpsEnabled = true;
        service.TakeSimulated(SimulatedBoardSentence());
        service.StatusTick();
        Assert.That(service.View.Heard, Is.False, "the real board's listener takes none of it either");
    }

    [Test]
    public void The_simulator_switched_off_leaves_nothing_of_its_implement_and_the_real_board_is_heard_at_once()
    {
        Assume.That(PortIsFree(), Is.True, "another program holds UDP 9990");
        _config.Connections.ImplementGpsEnabled = true;
        var (service, pipeline) = WithPipeline(simulator: true);
        using var _1 = service;
        var link = new ImplementSteerLink();
        link.Settings = link.Settings with { On = true };   // fixes are kept only with the steering's setting on
        service.SteerLink = link;

        service.TakeSimulated(SimulatedBoardSentence());
        service.StatusTick();
        Assume.That(service.View.Heard, Is.True);
        Assert.That(link.TryTakeFix(out var simulated), Is.True);
        Assert.That(simulated.Simulated, Is.True, "the steering is told whose fix it is");
        service.Hear(RealBoardSentence(), Environment.TickCount64, IPAddress.Parse("192.168.5.77"));
        Assert.That(link.TryTakeFix(out _), Is.False, "a real board is not mixed with the simulator's implement");

        pipeline.IsSimulatorEnabled.Returns(false);   // the operator drives off with the real receiver
        service.StatusTick();
        Assert.That(service.View.Heard, Is.False, "the simulator's last position is not the real implement's");
        Assert.That(PortIsFree(), Is.False, "the port is the real board's again");
        service.Hear(RealBoardSentence(), Environment.TickCount64, IPAddress.Parse("192.168.5.77"));
        Assert.That(link.TryTakeFix(out var real), Is.True, "not refused as a second sender after the simulator's");
        Assert.That(real.Simulated, Is.False);
    }

    [Test]
    public void The_time_lapses_sentences_are_each_taken_at_the_instant_of_their_fix()
    {
        // At 10x the simulator drives its fixes in a burst and sends 100 sentences a real second. Each was stamped with the
        // moment it was heard (all later than their fixes, so the cycle held them back) and all but one a host tick were
        // left out by the 25 ms spacing: no implement fix for more than 0.3 s, "the implement's GPS fix was lost".
        _config.Connections.ImplementGpsEnabled = true;
        var (service, _) = WithPipeline(simulator: true);
        using var _1 = service;
        var link = new ImplementSteerLink();
        link.Settings = link.Settings with { On = true };
        service.SteerLink = link;

        long hz = AgOpenWeb.Models.Timing.Clock.Current.Frequency;
        long first = 5 * hz;
        for (int i = 0; i < 90; i++)   // nearly a real second of 10x: 90 sentences, microseconds apart in real time
            service.TakeSimulated(SimulatedBoardSentence(), motionInstant: first + i * (hz / 10));

        for (int i = 0; i < 90; i++)
        {
            Assert.That(link.TryTakeFix(out var heard), Is.True, "sentence " + i + " was taken: none left out for being close");
            Assert.That(heard.HeardS, Is.EqualTo((first + i * (hz / 10)) / (double)hz).Within(1e-9),
                "stamped with its fix's instant, not the time it was heard");
        }
    }

    [Test]
    public void The_work_switch_is_not_held_by_the_simulators_implement_once_it_is_off()
    {
        _config.Connections.ImplementGpsEnabled = true;
        _config.Connections.ImplementGpsWorkSwitch = true;
        var (service, pipeline) = WithPipeline(simulator: true);
        using var _1 = service;
        service.StatusTick();
        service.TakeSimulated(SimulatedBoardSentence());
        Assume.That(service.WorkInputHeard, Is.True);

        pipeline.IsSimulatorEnabled.Returns(false);
        Assert.That(service.WorkInputHeard, Is.False, "at the first look, before the 5 Hz one");
    }

    [Test]
    public void A_simulated_drive_is_written_to_a_file_of_its_own_not_to_the_fields_day()
    {
        var (service, pipeline) = WithPipeline(simulator: true);
        using var _1 = service;
        service.TakeSimulated(SimulatedBoardSentence());
        pipeline.IsSimulatorEnabled.Returns(false);
        service.StatusTick();   // the simulator's session ends: what still waited for its tractor fix is written
        Assert.That(service.StopAndWaitForTheFile(TimeSpan.FromSeconds(30)), Is.True);

        Assert.That(Directory.GetFiles(_dataRoot, "ImplementGps_*.csv", SearchOption.AllDirectories), Is.Empty,
            "the field trials and a report's day logs read these as real driving");
        string file = Directory.GetFiles(_dataRoot, "SimulatorImplementGps_*.csv", SearchOption.AllDirectories).Single();
        Assert.That(File.ReadAllLines(file), Has.Length.EqualTo(2), "the header and the one row");
    }

    private static byte[] RealBoardSentence()
    {
        const string body = "PANDA,101500.00,3907.2345678,N,00851.6789012,W,4,14,0.7,85.1,1.0,3.9,65535,12,,,W1";
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        return System.Text.Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n");
    }

    [Test]
    public void The_backend_stopping_closes_the_port_at_once_and_it_is_not_opened_again()
    {
        _service.Start();
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);

        _service.Stop();
        Assert.That(PortIsFree(), Is.True, "closed by the stop itself, whatever thread it came from: no host-loop turn waited for");

        _service.StatusTick();   // a look the host loop still had queued, the setting still on
        Assert.That(_service.View, Is.SameAs(ImplementGpsView.Off));
        Assert.That(_timers[0].IsEnabled, Is.False, "and its timer stopped, on the host loop");
        _service.StatusTick();
        Assert.That(PortIsFree(), Is.True, "not opened again: this backend is gone");

        Assert.DoesNotThrow(() => _service.Stop(), "a second stop (the container disposing it) does nothing more");
    }

    // where the board's sentences below say its antenna is: the planes of the tests start there
    private static LocalPlane PlaneAtTheAntenna() =>
        new(new Wgs84(39.0 + 7.2345678 / 60, -(8.0 + 51.6789012 / 60)), new SharedFieldProperties());

    // the tractor's fix of 10:15:00 + tenths, as a GPS cycle gives it: its pin 3 m north of the antenna, heading north
    private static GpsCycleResult TractorFix(int tenths) => new()
    {
        GpsValid = true, IsToolPositionReady = true, FixTimeCentiseconds = (10 * 3600 + 15 * 60) * 100 + tenths * 10,
        HitchEasting = 0, HitchNorthing = 3, ToolEasting = 0, ToolNorthing = 0, ToolHeadingRadians = 0,
        Easting = 0, Northing = 5, Heading = 0, Speed = 2, FixQuality = 4, SatelliteCount = 20,
    };

    // the board's fix of the same instant, heard agoMs ago
    private void BoardFix(int tenths, long agoMs = 0)
    {
        string body = string.Create(CultureInfo.InvariantCulture,
            $"PAOGI,1015{tenths / 10:00}.{tenths % 10}0,3907.2345678,N,00851.6789012,W,4,30,0.5,85.1,0.8,3.9,271.35,-1.72,0.4,0,W1");
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        _service.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
            Environment.TickCount64 - agoMs);
    }

    [Test]
    public void It_solves_on_the_plane_the_view_model_pushes_and_another_plane_forgets_the_tractors_fixes()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);

        // no plane pushed yet (no field, no first fix): heard, with nothing to draw
        Cycle(TractorFix(0));
        BoardFix(0);
        _service.StatusTick();
        Assert.That(_service.View.Heard, Is.True);
        Assert.That(_service.View.HasPose, Is.False);
        Assert.That(_service.View.Why, Is.EqualTo("no_plane"));

        // the view model pushes the field's plane: the next pair of fixes is solved on it
        SetPlane(PlaneAtTheAntenna());
        Cycle(TractorFix(1));
        BoardFix(1);
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.True, _service.View.Why);
        Assert.That(_service.View.Paired, Is.True, "beside the tractor's fix of the same receiver time");
        Assert.That(_service.View.AntennaAcrossM, Is.EqualTo(0).Within(0.01), "the antenna is on the model's centre line here");

        // another field: its plane is another one, and the tractor's fixes kept are in the old one's metres
        SetPlane(PlaneAtTheAntenna());
        BoardFix(2, agoMs: ImplementGpsTracker.HoldMs + 100);   // it has waited for its tractor fix long enough
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.False, "not put beside a tractor fix of the old plane");
        Assert.That(_service.View.Why, Is.EqualTo("no_tractor_fix"));

        // the same plane pushed again (a property raised twice) forgets nothing
        var plane = PlaneAtTheAntenna();
        SetPlane(plane);
        Cycle(TractorFix(3));
        SetPlane(plane);
        BoardFix(3);
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.True, _service.View.Why);
    }

    [Test]
    public void A_tractor_fix_with_late_corrections_is_still_put_beside_the_implement()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
        SetPlane(PlaneAtTheAntenna());

        // the fix checks turned it down (its corrections older than Max differential age), the app steers by it
        Cycle(TractorFix(0) with { GpsValid = false, DifferentialAge = 12.0 });
        BoardFix(0);
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.True, _service.View.Why);
        Assert.That(_service.View.Paired, Is.True, "beside the tractor's fix of the same receiver time");

        // a cycle with no position at all is still not a tractor fix: half a second on, the board's fix has only
        // the one above beside it, too far off for a pose
        Cycle(TractorFix(5) with { GpsValid = false, FixQuality = 0 });
        BoardFix(5, agoMs: ImplementGpsTracker.HoldMs + 100);
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.False);
        Assert.That(_service.View.Why, Is.EqualTo("tractor_fix_missing"));
    }

    // A tester's field day (3 Dec 2026): his bug reports carried the tractor's GPS log and not the drill's, so the
    // drill's real angle at full lock and its WORK input had to be asked for as a file of their own.
    [Test]
    public void A_bug_report_gets_the_rows_of_the_last_five_minutes_as_the_days_file_has_them()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        Assert.That(_service.RecentCsv(), Is.Null, "nothing made with the setting off: the report has no such file");

        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
        SetPlane(PlaneAtTheAntenna());
        for (int t = 0; t < 3; t++)
        {
            Cycle(TractorFix(t));
            BoardFix(t);
            _service.StatusTick();
        }

        string? csv = _service.RecentCsv();
        Assert.That(csv, Is.Not.Null);
        var lines = csv!.TrimEnd('\n').Split('\n');
        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Is.EqualTo(ImplementGpsLog.Header), "the file's own columns");
            Assert.That(lines, Has.Length.EqualTo(4), "a row for each fix of the board");
            Assert.That(lines[1].Split(',').Length, Is.EqualTo(ImplementGpsLog.Header.Split(',').Length));
            int work = Array.IndexOf(ImplementGpsLog.Header.Split(','), "impl_work_input");
            Assert.That(lines[3].Split(',')[work], Is.EqualTo("1"), "the WORK input with it");
        });

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();
        Assert.That(_service.RecentCsv(), Is.EqualTo(csv), "switched off just before the report: what was heard is still in it");
    }

    // A report made between two looks of the host loop: the fixes heard since the last one are taken first, as a look
    // takes them, so the report ends with the newest fix (Sourcery on fork #521: it ended with the last look's).
    [Test]
    public void A_bug_report_ends_with_the_fixes_heard_since_the_last_look()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
        SetPlane(PlaneAtTheAntenna());
        for (int t = 0; t < 2; t++)
        {
            Cycle(TractorFix(t));
            BoardFix(t);
            _service.StatusTick();
        }
        Cycle(TractorFix(2));
        BoardFix(2);   // heard, its tractor fix there, no look since

        var lines = _service.RecentCsv()!.TrimEnd('\n').Split('\n');
        int implementTime = Array.IndexOf(ImplementGpsLog.Header.Split(','), "implement_time");
        Assert.That(lines.Skip(1).Select(l => l.Split(',')[implementTime]),
            Is.EqualTo(new[] { "10:15:00.00", "10:15:00.10", "10:15:00.20" }), "a row for each fix, the newest last");
    }

    [Test]
    public void The_days_file_has_the_cross_track_and_the_pass_of_the_cycles_guidance()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
        SetPlane(PlaneAtTheAntenna());

        // on a line: the cycle says so with HasGuidance (the snapshot's IsGuidanceActive is never set by the cycle), and
        // the distance is to the pass; the pass as named, without the label's arrow (Sourcery on fork #477)
        Cycle(TractorFix(0) with
        {
            Guidance = new GuidanceSnapshot
            {
                HasGuidance = true, XteToPass = true, CrossTrackError = 0.123, HowManyPathsAway = 2, CurrentLineLabel = "↑3R",
            },
        });
        BoardFix(0);
        _service.StatusTick();
        // a U-turn (a way onto a line, contour, a recorded route): the distance is to its own path, so no pass beside it
        Cycle(TractorFix(5) with
        {
            Guidance = new GuidanceSnapshot { HasGuidance = true, CrossTrackError = 0.789, HowManyPathsAway = 3, CurrentLineLabel = "↓4R" },
        });
        BoardFix(5);
        _service.StatusTick();
        // AutoSteer off: the light bar's distance to the pass shown, and that pass
        Cycle(TractorFix(10) with
        {
            Guidance = new GuidanceSnapshot { HasGuidance = false, XteToPass = true, CrossTrackError = -0.5, HowManyPathsAway = -2 },
        });
        BoardFix(10);
        _service.StatusTick();
        // no line: both columns empty
        Cycle(TractorFix(15) with
        {
            Guidance = new GuidanceSnapshot { HasGuidance = false, CrossTrackError = 0.456, CurrentLineLabel = "↑4R" },
        });
        BoardFix(15);
        _service.StatusTick();
        Assert.That(_service.StopAndWaitForTheFile(TimeSpan.FromSeconds(30)), Is.True, "the file written and closed");

        string file = Directory.GetFiles(_dataRoot, "ImplementGps_*.csv", SearchOption.AllDirectories).Single();
        string[] lines = File.ReadAllLines(file);
        string[] header = lines[0].Split(',');
        int xte = Array.IndexOf(header, "xte_cm"), pass = Array.IndexOf(header, "pass");
        Assume.That(xte, Is.GreaterThan(0));
        Assume.That(pass, Is.GreaterThan(0));
        Assert.That(lines, Has.Length.EqualTo(5), "a row for each fix of the board");
        string[] onLine = lines[1].Split(','), turn = lines[2].Split(','), byHand = lines[3].Split(','), offLine = lines[4].Split(',');
        Assert.Multiple(() =>
        {
            Assert.That(onLine[xte], Is.EqualTo("12.3"));
            Assert.That(onLine[pass], Is.EqualTo("3R"));
            Assert.That(turn[xte], Is.EqualTo("78.9"));
            Assert.That(turn[pass], Is.Empty, "the distance is not to a pass");
            Assert.That(byHand[xte], Is.EqualTo("-50.0"));
            Assert.That(byHand[pass], Is.EqualTo("2L"));
            Assert.That(offLine[xte], Is.Empty);
            Assert.That(offLine[pass], Is.Empty);
        });
    }

    // Sourcery on fork #467: any tractor fix above quality 0 was kept and paired, one the fix checks turned down for its
    // HDOP or its fix quality too. Kept: one turned down for its corrections' age alone, and the file says so.
    [Test]
    public void Only_a_tractor_fix_turned_down_for_its_corrections_age_alone_is_kept_and_the_file_says_so()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Connections.MaxHdop = 2;
        _config.Connections.MaxDifferentialAge = 5;
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
        SetPlane(PlaneAtTheAntenna());

        Cycle(TractorFix(0));                                                        // taken
        BoardFix(0);
        _service.StatusTick();
        Cycle(TractorFix(10) with { GpsValid = false, Hdop = 0.8, DifferentialAge = 12 });  // old corrections
        BoardFix(10);
        _service.StatusTick();
        Cycle(TractorFix(20) with { GpsValid = false, Hdop = 9, DifferentialAge = 1 });     // its HDOP
        BoardFix(20, agoMs: 1000);   // past the wait for its own tractor fix
        _service.StatusTick();
        Cycle(TractorFix(30) with { GpsValid = false, Hdop = 9, DifferentialAge = 12 });    // both
        BoardFix(30, agoMs: 1000);
        _service.StatusTick();
        // old corrections with 3 satellites: no fix by GpsData's own rule (Sourcery on fork #660)
        Cycle(TractorFix(40) with { GpsValid = false, Hdop = 0.8, DifferentialAge = 12, SatelliteCount = 3 });
        BoardFix(40, agoMs: 1000);
        _service.StatusTick();
        Assert.That(_service.StopAndWaitForTheFile(TimeSpan.FromSeconds(30)), Is.True, "the file written and closed");

        string file = Directory.GetFiles(_dataRoot, "ImplementGps_*.csv", SearchOption.AllDirectories).Single();
        string[] lines = File.ReadAllLines(file);
        string[] header = lines[0].Split(',');
        int tractorTime = Array.IndexOf(header, "tractor_time"), checks = Array.IndexOf(header, "tractor_checks");
        Assert.That(lines, Has.Length.EqualTo(6), "a row for each fix of the board");
        string[] Row(int i) => lines[i].Split(',');
        Assert.Multiple(() =>
        {
            Assert.That(Row(1)[tractorTime], Is.EqualTo("10:15:00.00"));
            Assert.That(Row(1)[checks], Is.EqualTo("ok"));
            Assert.That(Row(2)[tractorTime], Is.EqualTo("10:15:01.00"), "kept beside its own implement fix");
            Assert.That(Row(2)[checks], Is.EqualTo("old_corrections"));
            Assert.That(Row(3)[tractorTime], Is.Not.EqualTo("10:15:02.00"), "turned down for its HDOP: not kept");
            Assert.That(Row(4)[tractorTime], Is.Not.EqualTo("10:15:03.00"), "turned down for its HDOP too: not kept");
            Assert.That(Row(5)[tractorTime], Is.Not.EqualTo("10:15:04.00"), "3 satellites, on old corrections: not kept");
        });
    }

    // ---- Another implement: the tractor fixes kept for pairing are forgotten ----

    private static readonly Models.Track.Track NorthLine = new()
    {
        Name = "AB", Type = Models.Track.TrackType.ABLine,
        Points = [new Vec3(0, -500, 0), new Vec3(0, 500, 0)],
    };

    // A trailed drill heard on its own GPS, the tractor on pass 0 of a north line, the work switch closed to ground.
    private void ADrillOnAPass()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Tool.TrailingHitchLength = 3;   // the model's working centre 3 m behind the pin
        _config.Tool.TrailingToolToPivotLength = 0;
        _config.Tool.IsWorkSwitchActiveLow = true;   // the board's W1, closed to ground, is in work
        _config.Connections.ImplementGpsAntennaHeight = 0;   // no roll term: the antenna is where the implement is
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
    }

    private readonly long _arrivedBase = Environment.TickCount64 - 10_000_000;

    // One tenth of a second at 7.2 km/h north on x = 0: the tractor's fix, then the board's of the same instant with its
    // antenna on the implement's working centre, slipM right of the model's (+ east), and both put beside each other.
    private void Drive(LocalPlane plane, int tenths, double slipM, Func<GpsCycleResult, GpsCycleResult>? cycle = null,
        string work = "W1")
    {
        var fix = OnThePass(tenths);
        Cycle(cycle == null ? fix : cycle(fix));
        HearTheBoard(plane, tenths, slipM, work);
        _service.StatusTick();
    }

    // The tractor's fix of that tenth of a second: the pivot on x = 0, on pass 0 of the north line, driven A to B.
    private static GpsCycleResult OnThePass(int tenths)
    {
        double n = tenths * 0.2;   // the pivot
        return new GpsCycleResult
        {
            GpsValid = true, IsToolPositionReady = true, FixTimeCentiseconds = (10 * 3600 + 15 * 60) * 100 + tenths * 10,
            Easting = 0, Northing = n, Heading = 0, Speed = 2, FixQuality = 4,
            HitchEasting = 0, HitchNorthing = n - 2, ToolEasting = 0, ToolNorthing = n - 5, ToolHeadingRadians = 0,
            Guidance = new GuidanceSnapshot { HasGuidance = true, ActiveTrack = NorthLine, HowManyPathsAway = 0, IsHeadingSameWay = true },
        };
    }

    // The board's fix of that tenth of a second, its antenna slipM right of the model's working centre.
    private void HearTheBoard(LocalPlane plane, int tenths, double slipM, string work = "W1", long? arrived = null)
    {
        double n = tenths * 0.2;
        var at = plane.ConvertGeoCoordToWgs84(new GeoCoord(n - 5, slipM));
        double secs = 15 * 60 + tenths / 10.0;
        int min = (int)(secs / 60);
        double sec = secs - min * 60, lat = at.Latitude, lon = -at.Longitude;
        string body = string.Create(CultureInfo.InvariantCulture,
            $"PAOGI,10{min:00}{sec:00.00},{(int)lat:00}{(lat - (int)lat) * 60:00.0000000},N,{(int)lon:000}{(lon - (int)lon) * 60:00.0000000},W,4,30,0.5,85.1,0.8,7.2,0.0,0.0,0.0,0,{work}");
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        _service.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
            arrived ?? _arrivedBase + tenths * 100L);   // 10 a second, as a board sends them (more than 50 are refused)
    }

    // The tractor fixes kept were made with the last tool profile's model of the implement: another profile in use
    // forgets them, so the next implement fix is not put beside the last implement's model.
    [Test]
    public void Another_tool_profile_forgets_the_tractor_fixes_kept_for_pairing()
    {
        ADrillOnAPass();
        var plane = PlaneAtTheAntenna();
        SetPlane(plane);
        for (int t = 0; t < 20; t++) Drive(plane, t, slipM: -0.08);
        Assume.That(_service.View.HasPose, Is.True, _service.View.Why);

        _config.ActiveToolProfileName = "Another trailed implement";
        _service.StatusTick();
        HearTheBoard(plane, 20, slipM: -0.08, arrived: Environment.TickCount64 - 1000);   // heard a second ago: not silent, its half second for a tractor fix over
        _service.StatusTick();
        Assert.That(_service.View.Why, Is.EqualTo("no_tractor_fix"), "no tractor fix of the last implement's kept");
    }

#if DEBUG
    [Test]
    public void A_call_from_another_thread_than_the_host_loop_fails_in_debug_builds()
    {
        var offLoop = Substitute.For<IUiDispatcher>();
        offLoop.CheckAccess().Returns(false);
        using var service = new ImplementGpsService(_config, offLoop,
            new ManualUiTimerFactory(), NullLogger<ImplementGpsService>.Instance);

        Assert.Throws<InvalidOperationException>(() => service.StatusTick());
        Assert.Throws<InvalidOperationException>(() => service.SetLocalPlane(null));
        Assert.Throws<InvalidOperationException>(() => service.OnCycle(new GpsCycleResult()));
        Assert.Throws<InvalidOperationException>(() => service.WorkSwitchHigh(_config.Tool));
        Assert.Throws<InvalidOperationException>(() => service.RecentCsv());
        Assert.DoesNotThrow(() => { _ = service.View; }, "the view is read from any thread");
        Assert.DoesNotThrow(() => service.Stop(), "and the stop may come from any thread");
    }
#endif

    // Phase 10's field trials judge a day by its file: how it was steered, and why AutoSteer went off whatever took it off.
    [Test]
    public void The_days_file_says_how_the_implement_was_steered_and_why_AutoSteer_went_off_once()
    {
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        var link = new ImplementSteerLink();
        _service.SteerLink = link;
        link.Settings = link.Settings with { On = true };
        link.View = ImplementSteerView.Off with { On = true, Steering = true, MeasuredErrorM = 0.021, PredictedErrorM = -0.03 };
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assume.That(_service.View.Listening, Is.True, _service.View.Error);
        SetPlane(PlaneAtTheAntenna());

        Cycle(TractorFix(0));
        BoardFix(0);
        _service.StatusTick();
        _service.Told("Toast: AutoSteer off: implement fix lost");
        Cycle(TractorFix(1) with { AutoSteerDisengagedThisCycle = true, DisengageReason = "Implement fix lost" });
        link.View = ImplementSteerView.Off with { On = true };
        BoardFix(1);
        _service.StatusTick();
        Cycle(TractorFix(2));
        link.Settings = link.Settings with { On = false };
        BoardFix(2);
        _service.StatusTick();

        var lines = _service.RecentCsv()!.TrimEnd('\n').Split('\n');
        var cols = ImplementGpsLog.Header.Split(',');
        string V(int row, string name) => lines[row].Split(',')[Array.IndexOf(cols, name)];
        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Length.EqualTo(4));
            Assert.That(V(1, "impl_steer"), Is.EqualTo("steering"));
            Assert.That(V(1, "impl_steer_est_cm"), Is.EqualTo("2.1"));
            Assert.That(V(1, "autosteer_off"), Is.Empty);
            Assert.That(V(2, "impl_steer"), Is.EqualTo("on"));
            Assert.That(V(2, "autosteer_off"), Is.EqualTo("Implement fix lost"), "the first row after");
            Assert.That(V(2, "told"), Is.EqualTo("Toast: AutoSteer off: implement fix lost"));
            Assert.That(V(3, "impl_steer"), Is.EqualTo("off"), "the setting off: tractor-only");
            Assert.That(V(3, "autosteer_off"), Is.Empty, "once");
            Assert.That(V(3, "told"), Is.Empty, "once");
            Assert.That(V(3, "profiles"), Is.EqualTo(_config.ActiveVehicleProfileName + "+" + _config.ActiveToolProfileName));
        });
    }
}
