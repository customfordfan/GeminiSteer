// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.DataQuality;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// A trailed implement's sections and painted area placed where its own GPS puts it (fork only; Network IO › Implement
/// GPS › <i>Sections and painting where it really is</i>): the heading <see cref="ImplementGpsService"/> hands the control
/// tick (<see cref="ImplementSectionHeading"/>), from the fixes it trusts, followed at once (17 Dec 2026: no limit against the model, no easing). Where the control
/// tick puts the sections with it: <c>ImplementSectionsControlTickTests</c> (Services); the rule itself:
/// <c>ImplementSectionPlacementTests</c> (Models).
/// </summary>
[TestFixture, NonParallelizable] // UDP 9990, the data folder
public class ImplementGpsSectionsTests
{
    private ConfigurationStore _config = null!;
    private ImplementGpsService _service = null!;
    private ImplementSectionHeading _heading = null!;
    private ISectionControlService _sectionControl = null!;
    private string _dataRoot = null!;
    private string? _dataRootBefore;
    private LocalPlane _plane = null!;
    private readonly long _arrivedBase = Environment.TickCount64 - 10_000_000;

    // the model's working centre 3 m behind the pin: a drill sliding 8 cm left is turned 1.53 degrees clockwise
    private const double Behind = 3.0;
    private static readonly double LeftEightCmDeg = Math.Atan2(0.08, Behind) * 180 / Math.PI;
    private static readonly Wgs84 FieldOrigin = new(39.0 + 7.2345678 / 60, -(8.0 + 51.6789012 / 60));

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-implsect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot);
        _config = new ConfigurationStore();
        _heading = new ImplementSectionHeading(_config);   // the one the control tick reads (registered once)
        _sectionControl = Substitute.For<ISectionControlService>();
        _service = new ImplementGpsService(_config, new InlineUiDispatcher(),
            new RecordingTimerFactory(new List<ManualUiTimer>()), NullLogger<ImplementGpsService>.Instance,
            sectionHeading: _heading, sectionControl: _sectionControl);
        _config.Tool.IsToolTrailing = true;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Tool.TrailingHitchLength = Behind;
        _config.Tool.TrailingToolToPivotLength = 0;
        _config.Connections.ImplementGpsAntennaHeight = 0;   // no roll term: the antenna is where the implement works
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
        _plane = new LocalPlane(FieldOrigin, new SharedFieldProperties());
        _service.SetLocalPlane(_plane);
    }

    [TearDown]
    public void TearDown()
    {
        _service.Dispose();
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch (IOException) { }
    }

    private double TurnDeg => _heading.DiffRadAt(Environment.TickCount64) * 180 / Math.PI;
    // The host loop's own turn (the follower's), as its view says it: with the option off the tick is handed the model's,
    // and this is the turn a switch back on starts from
    private double FollowerDeg => _service.SectionsView.DiffDeg;

    // One tenth of a second at 7.2 km/h north on x = 0: the tractor's fix, then the board's of the same instant with
    // its antenna on the implement's working centre, slipM right of the model's (NaN: not heard), and both drained.
    // Standing, the receivers' noise moves the fix noiseM one way and the other, and the speed read is 0.03 m/s.
    private void Drive(int tenths, double slipM, int boardQuality = 4, int tractorQuality = 4, bool moving = true,
        double noiseM = 0)
    {
        double n = moving ? tenths * 0.2 : tenths % 2 == 0 ? noiseM : -noiseM;   // the pivot
        TractorFix(tenths, n, moving ? 2 : 0.03, tractorQuality);
        if (!double.IsNaN(slipM)) HearTheBoard(tenths, n - 2 - Behind, slipM, boardQuality);
        _service.StatusTick();
    }

    // valid false: a fix the fix checks turned down (not for its corrections' age); plane: the plane the cycle's metres
    // are in (by definition the field's, as the pipeline names it: CycleInputsTests
    // .A_cycles_result_names_the_plane_its_metres_are_in_a_plane_pushed_while_it_runs_too; noPlane: a cycle that had none)
    private void TractorFix(int tenths, double north, double speed, int quality = 4, bool valid = true,
        LocalPlane? plane = null, bool noPlane = false) =>
        _service.OnCycle(new GpsCycleResult
        {
            GpsValid = valid, Plane = noPlane ? null : plane ?? _plane, IsToolPositionReady = true,
            FixTimeCentiseconds = (10 * 3600 + 15 * 60) * 100 + tenths * 10,
            Easting = 0, Northing = north, Heading = 0, Speed = speed, FixQuality = quality,
            HitchEasting = 0, HitchNorthing = north - 2, ToolEasting = 0, ToolNorthing = north - 2 - Behind,
            ToolHeadingRadians = 0,
        });

    private void HearTheBoard(int tenths, double north, double east, int quality, long? arrivedMs = null)
    {
        var at = _plane.ConvertGeoCoordToWgs84(new GeoCoord(north, east));
        double secs = 15 * 60 + tenths / 10.0;
        int min = (int)(secs / 60);
        double sec = secs - min * 60, lat = at.Latitude, lon = -at.Longitude;
        string body = string.Create(CultureInfo.InvariantCulture,
            $"PAOGI,10{min:00}{sec:00.00},{(int)lat:00}{(lat - (int)lat) * 60:00.0000000},N,{(int)lon:000}{(lon - (int)lon) * 60:00.0000000},W,{quality},30,0.5,85.1,0.8,7.2,0.0,0.0,0.0,0,W1");
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        _service.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
            arrivedMs ?? _arrivedBase + tenths * 100L);
    }

    [Test]
    public void A_drill_sliding_left_has_its_sections_turned_to_where_it_works_as_the_tractor_drives()
    {
        Drive(0, slipM: -0.08);
        Drive(1, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01), "followed at once, not eased in");

        for (int t = 2; t < 50; t++) Drive(t, slipM: -0.08);   // 10 m

        var v = _service.SectionsView;
        Assert.Multiple(() =>
        {
            Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01), "turned clockwise about the pin");
            Assert.That(v.On, Is.True);
            Assert.That(v.Following, Is.True);
            Assert.That(v.Why, Is.EqualTo(ImplementSectionsWhy.None), "followed: no reason");
            Assert.That(v.DiffDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));
            Assert.That(v.AcrossM, Is.EqualTo(-0.08).Within(0.001), "8 cm left of the model, as its GPS says");
        });
    }

    // T: "If the implement receiver drops out warn the user. Never silently accept a fault"
    [Test]
    public void The_implements_receiver_dropping_out_is_a_fault_the_monitor_tells()
    {
        var monitor = new DataQualityMonitor();
        foreach (var sensor in _service.DataSensors) monitor.Add(sensor);
        var told = new List<string>();
        monitor.Changed += (sensor, _, change) => { if (sensor.Name == "Implement receiver") told.Add($"{change}: {sensor.Describe()}"); };
        long At(double s) => (long)((100 + s) * System.Diagnostics.Stopwatch.Frequency);

        for (int t = 0; t < 10; t++) DriveNow(t, -0.08, 4);
        monitor.Judge(At(0));
        Assert.That(told, Is.Empty);

        for (int t = 10; t < 25; t++) DriveNow(t, -0.08, 1);   // the board on plain GPS
        monitor.Judge(At(1));

        Assert.That(told, Is.EqualTo(new[] { "FaultBegan: a receiver is not RTK fixed" }));
    }

    // T: "If the implement receiver is bad we should not be allowed to continue"; a mounted tool has no sections that
    // follow its receiver, so its own fix is what is asked for (ImplementReceiverHold goes by this look).
    [Test]
    public void The_receiver_of_a_mounted_tool_is_usable_only_while_it_is_RTK_fixed()
    {
        _config.Tool.IsToolTrailing = false;
        _config.Tool.IsToolRearFixed = true;
        HearTheBoard(0, 0, 0, 1, Environment.TickCount64); _service.StatusTick();
        Assert.That(_service.ReceiverLook().Usable, Is.False, "plain GPS");
        HearTheBoard(1, 0, 0, 4, Environment.TickCount64); _service.StatusTick();
        Assert.That(_service.ReceiverLook().Usable, Is.True, _service.ReceiverLook().Problem);
        _config.Connections.ImplementGpsEnabled = false;
        Assert.That(_service.ReceiverLook().Expected, Is.False);
    }

    [Test]
    public void With_Implement_GPS_off_the_sections_stay_the_models()
    {
        _config.Connections.ImplementGpsEnabled = false;
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.Multiple(() =>
        {
            Assert.That(TurnDeg, Is.EqualTo(0));
            Assert.That(_service.SectionsView.On, Is.False);
            Assert.That(_service.SectionsView.Following, Is.False);
        });
    }

    [TestCase(5, 4, TestName = "The_implements_receiver_not_RTK_fixed_gives_the_sections_back_to_the_model")]
    [TestCase(4, 5, TestName = "The_tractors_receiver_not_RTK_fixed_gives_the_sections_back_to_the_model")]
    [TestCase(1, 4, TestName = "The_implements_receiver_on_plain_GPS_gives_the_sections_back_to_the_model_and_says_so")]
    public void A_receiver_not_RTK_fixed_gives_the_sections_back_to_the_model(int boardQuality, int tractorQuality)
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));

        // a second with no fix trusted: still followed, then the model's at once
        for (int t = 50; t < 59; t++) Drive(t, slipM: -0.08, boardQuality, tractorQuality);
        Assert.That(_service.SectionsView.Following, Is.True, "0.9 s");
        for (int t = 59; t < 62; t++) Drive(t, slipM: -0.08, boardQuality, tractorQuality);
        Assert.That(_service.SectionsView.Following, Is.False, "1.1 s with nothing trusted");
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.NotRtkFixed), "Network IO says why");
        Assert.That(TurnDeg, Is.EqualTo(0), "back on the model at once");
    }

    // Couto da Ribeira, 8 Dec 2026: the NTRIP link down after a restart, the board on plain GPS (quality 1) for six
    // minutes, and the map drew the drill 1.5 m beside the model and turned 36°.
    // heard now (the other tests stamp the board's fixes long ago, so Network IO reads it as silent)
    private void DriveNow(int tenths, double slipM, int boardQuality)
    {
        double n = tenths * 0.2;
        TractorFix(tenths, n, 2);
        HearTheBoard(tenths, n - 2 - Behind, slipM, boardQuality, Environment.TickCount64);
        _service.StatusTick();
    }

    [Test]
    public void The_implement_is_drawn_only_with_RTK_and_pale_on_RTK_float()
    {
        for (int t = 0; t < 10; t++) DriveNow(t, -0.02, 4);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.HasPose, Is.True);
            Assert.That(_service.View.PoseReady, Is.EqualTo(1), "RTK fixed and paired: solid");
        });

        DriveNow(10, -0.02, 5);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.HasPose, Is.True, "RTK float is still drawn");
            Assert.That(_service.View.PoseReady, Is.EqualTo(2), "pale");
        });

        DriveNow(11, -1.5, 1);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.Heard, Is.True);
            Assert.That(_service.View.HasPose, Is.False, "plain GPS: not drawn, at once");
            Assert.That(_service.View.PoseReady, Is.EqualTo(0), "no pose is ready to be drawn, solid or pale");
            Assert.That(_service.View.Why, Is.EqualTo("not_rtk"), "Network IO says why");
            Assert.That(_service.View.FixQuality, Is.EqualTo(1));
            // and the service wrote it, with its quality and why it made no pose (Sourcery on fork #655)
            Assert.That(LastRow("impl_fix"), Is.EqualTo("1"));
            Assert.That(LastRow("no_pose"), Is.EqualTo("not_rtk"));
            Assert.That(LastRow("across_cm"), Is.Empty);
        });

        for (int t = 12; t < 15; t++) DriveNow(t, -0.02, 4);
        Assert.That(_service.View.HasPose, Is.True, "drawn again as soon as RTK is back");
    }

    // Sourcery on fork #655: a fix that comes after a newer one (a copy by a second link, up to 1.7 s late, which the
    // receiver takes again unless it is the last one heard) is written to the day's file, but the newest is what is shown.
    [Test]
    public void A_fix_that_comes_after_a_newer_one_is_written_but_not_shown()
    {
        for (int t = 0; t <= 10; t++) DriveNow(t, -0.02, 4);
        double across = _service.View.AcrossM;
        int rows = Rows();

        // an older fix of the board's, with no RTK, drained after the newest
        HearTheBoard(9, 9 * 0.2 - 2 - Behind, -1.5, 1, Environment.TickCount64);
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(Rows(), Is.EqualTo(rows + 1), "written");
            Assert.That(_service.View.HasPose, Is.True, "the newer pose still drawn");
            Assert.That(_service.View.Why, Is.Null, "and no reason of the older fix's");
            Assert.That(_service.View.AcrossM, Is.EqualTo(across).Within(1e-9));
        });

        // an older fix with RTK, 1.5 m aside: not drawn either, where the implement was a moment ago
        HearTheBoard(8, 8 * 0.2 - 2 - Behind, -1.5, 4, Environment.TickCount64);
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(Rows(), Is.EqualTo(rows + 2), "written");
            Assert.That(_service.View.AcrossM, Is.EqualTo(across).Within(1e-9), "the newest is shown");
        });

        DriveNow(11, -0.02, 1);
        Assert.That(_service.View.Why, Is.EqualTo("not_rtk"), "a newer fix with no RTK is shown, and says why");
    }

    private int Rows() => (_service.RecentCsv() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    private string LastRow(string column)
    {
        var lines = (_service.RecentCsv() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string[] cols = lines[0].TrimEnd('\r').Split(','), vals = lines[^1].TrimEnd('\r').Split(',');
        return vals[Array.IndexOf(cols, column)];
    }

    // Sourcery on fork #655: a fix more than 2 s older than the one shown is a copy come very late while the one shown is
    // fresh, not the receiver's clock set back; once nothing newer has come for 2 s (a clock set back, another board
    // followed after the first went silent), the next one is shown whatever its time.
    [Test]
    public void A_fix_far_older_than_the_one_shown_is_shown_only_once_that_one_is_2_s_old()
    {
        for (int t = 40; t <= 60; t++) DriveNow(t, -0.02, 4);
        double across = _service.View.AcrossM;
        Assume.That(_service.View.HasPose, Is.True);

        HearTheBoard(15, 15 * 0.2 - 2 - Behind, -0.5, 4, Environment.TickCount64);   // 4.5 s older
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.Why, Is.Null, "not shown: no reason of its own");
            Assert.That(_service.View.AcrossM, Is.EqualTo(across).Within(1e-9), "the newest still shown");
        });

        System.Threading.Thread.Sleep(2100);
        HearTheBoard(16, 16 * 0.2 - 2 - Behind, -0.5, 4, Environment.TickCount64);
        _service.StatusTick();
        Assert.That(_service.View.Why, Is.EqualTo("tractor_fix_missing"), "shown, and says why it has no pose (no tractor fix of its time)");
    }

    [Test]
    public void An_implement_not_heard_gives_the_sections_back_to_the_model()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        for (int t = 50; t < 61; t++) Drive(t, slipM: double.NaN);
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.NotRecent), "1.1 s: not followed, heard 1.1 s ago");
        for (int t = 61; t < 75; t++) Drive(t, slipM: double.NaN);
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.False);
            Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.NotHeard),
                "no position for 2 s of the receivers' own time");
            Assert.That(TurnDeg, Is.EqualTo(0));
        });
    }

    [Test]
    public void A_measure_far_from_the_model_is_followed_all_the_same_there_is_no_limit()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -1.0);   // 18 degrees off the model
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.HasPose, Is.True);
            Assert.That(_service.SectionsView.Following, Is.True);
            Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.None));
            Assert.That(TurnDeg, Is.EqualTo(Math.Atan2(1.0, Behind) * 180 / Math.PI).Within(0.01));
        });
    }

    [Test]
    public void Standing_still_the_sections_follow_the_implement_all_the_same()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08, moving: false);
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.True, "measured");
            Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01), "its GPS is where it is, standing or not");
        });
    }

    // Sourcery on fork #654: another field kept the last field's measure, fresh for up to a second, and its turn: made
    // against the last field's north, it was handed to the control tick in the new one.
    [Test]
    public void Another_field_puts_the_sections_on_the_model_at_once_with_every_measure_forgotten()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));

        _plane = new LocalPlane(new Wgs84(39.2, -8.9), new SharedFieldProperties());
        _service.SetLocalPlane(_plane);
        Assert.Multiple(() =>
        {
            Assert.That(TurnDeg, Is.EqualTo(0), "at once");
            Assert.That(_service.SectionsView.Following, Is.False);
        });
        TractorFix(50, 106.8, 2);
        TractorFix(51, 107.0, 2);
        Assert.Multiple(() =>
        {
            Assert.That(TurnDeg, Is.EqualTo(0), "nothing measured in this field yet");
            Assert.That(_service.SectionsView.Following, Is.False);
        });
    }

    // Sourcery on fork #654: a GPS cycle that started before another field's plane was pushed finishes in the last
    // plane's metres and reaches the service after the push; kept, it was paired with the board's fix of its instant,
    // solved in the new plane, and the sections followed that pose.
    [Test]
    public void A_tractor_fix_of_the_last_fields_plane_is_left_out()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        var last = _plane;
        _plane = new LocalPlane(new Wgs84(39.2, -8.9), new SharedFieldProperties());
        _service.SetLocalPlane(_plane);

        HearTheBoard(50, 10 - 2 - Behind, -0.08, 4);
        TractorFix(50, 10, 2, plane: last);   // finished in the last field's plane, after the push
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.HasPose, Is.False, "not paired with a tractor fix in the last field's metres");
            Assert.That(_service.SectionsView.Following, Is.False);
        });

        HearTheBoard(51, 10.2 - 2 - Behind, -0.08, 4);
        TractorFix(51, 10.2, 2, plane: _plane);   // the plane in use
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.True, "a fix of the plane in use is taken");
    }

    // Sourcery on fork #654: switched off and on again within the second, a measure of the last session was still fresh
    // by its receiver's time and was followed again before a fix of this one.
    [Test]
    public void Switched_off_and_on_again_the_last_sessions_measure_is_not_followed()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsView.Following, Is.True);

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();
        Assert.That(_service.SectionsView.Following, Is.False, "switched off");
        _config.Connections.ImplementGpsEnabled = true;
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);

        TractorFix(50, 10.0, 2);   // a tenth of a second after the last measure, and no fix of the board yet
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.False, "nothing measured in this session yet");
            Assert.That(TurnDeg, Is.LessThan(LeftEightCmDeg), "easing back to the model, not followed again");
        });
    }

    // Sourcery on fork #654: the measures a cycle's drain took beside the tractor fixes kept before another tool profile
    // came into use, not yet stepped, were left there when nothing had been measured before, and became the new
    // implement's at the next step.
    [Test]
    public void A_measure_taken_as_another_implement_comes_into_use_is_not_its_measure()
    {
        HearTheBoard(0, -2 - Behind, -0.08, 4);   // the board's fix first, its tractor fix still to come
        _config.ActiveToolProfileName = "Another drill";
        TractorFix(0, 0, 2);   // paired and taken in this cycle's drain, then the change is seen
        _service.StatusTick();
        Assert.That(_service.View.HasPose, Is.True, "the board's fix was paired");
        TractorFix(1, 0.2, 2);
        Assert.That(_service.SectionsView.Following, Is.False, "nothing measured on the implement now in use");
    }

    // Sourcery on fork #654: a fix of the board queued before another implement came into use, still waiting for its
    // tractor fix when the change was seen, was paired with the next one and followed by the new implement's sections.
    [Test]
    public void A_board_fix_queued_before_another_implement_is_written_and_not_followed()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsView.Following, Is.True);

        HearTheBoard(50, 10 - 2 - Behind, -0.08, 4, Environment.TickCount64);   // heard now: it waits for its tractor fix
        _config.ActiveToolProfileName = "Another drill";
        _service.StatusTick();   // the change seen; the board's fix waits for its tractor fix
        Assert.That(TurnDeg, Is.EqualTo(0));
        TractorFix(50, 10, 2);   // paired now
        Assert.That(_service.View.HasPose, Is.True, "solved and written as any");
        TractorFix(51, 10.2, 2);
        Assert.That(_service.SectionsView.Following, Is.False, "the last implement's fix is not this one's measure");

        for (int t = 52; t < 102; t++) Drive(t, slipM: -0.08);   // heard after the change: the new implement's own
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.True);
            Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));
        });
    }

    // Sourcery on fork #654: a fix of the board queued while the tool was not trailed, still waiting for its tractor fix
    // as the tool became trailed again, was paired after the change and followed: only another implement moved the mark.
    [Test]
    public void A_board_fix_queued_while_the_tool_was_not_trailed_is_written_and_not_followed()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsView.Following, Is.True);

        _config.Tool.IsToolTrailing = false;
        _config.Tool.IsToolRearFixed = true;
        _service.StatusTick();   // not trailed: seen
        HearTheBoard(50, 10 - 2 - Behind, -0.08, 4, Environment.TickCount64);   // heard now: it waits for its tractor fix
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolTrailing = true;   // trailed again before the host loop has looked
        TractorFix(50, 10, 2);   // paired now, the change seen first
        Assert.That(_service.View.HasPose, Is.True, "solved and written as any");
        TractorFix(51, 10.2, 2);
        Assert.That(_service.SectionsView.Following, Is.False, "queued while the tool was not trailed: not its measure");

        for (int t = 52; t < 102; t++) Drive(t, slipM: -0.08);   // heard while trailed
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.True);
            Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));
        });
    }

    // Sourcery on fork #654: a fix of the board drained long after it came (the host loop held up) was told as heard at
    // the tractor fix of the step that took it, so Network IO said "no fix of both at the same instant" for 2 s more.
    [Test]
    public void A_fix_drained_long_after_its_time_is_not_told_as_heard_now()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        for (int t = 50; t < 80; t++) Drive(t, slipM: double.NaN);   // 3 s with no position of the board's
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.NotHeard));
        HearTheBoard(55, 11 - 2 - Behind, -0.08, 4);   // its position of 2.5 s ago, only now
        TractorFix(80, 16, 2);
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.False);
            Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.NotHeard),
                "the newest position is 2.5 s old by its own time");
        });
        for (int t = 81; t < 95; t++) Drive(t, slipM: -0.08);   // heard again
        Assert.That(_service.SectionsView.Following, Is.True);
    }

    // Sourcery on fork #654: Network IO's box showed the option in use, so ticked with a fixed tool it read unticked.
    [Test]
    public void The_sections_are_not_in_use_with_a_tool_that_is_not_trailed()
    {
        _config.Tool.IsToolTrailing = false;
        _config.Tool.IsToolRearFixed = true;
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.SectionsSet, Is.True, "no setting to untick: always told as set");
            Assert.That(_service.SectionsView.On, Is.False, "and it is not in use");
        });
    }

    // Sourcery on fork #654: a fix of the board heard before another field's plane was pushed, still waiting for its
    // tractor fix, was paired with the next one and followed by the sections in the new field.
    [Test]
    public void A_board_fix_queued_before_another_field_is_written_and_not_followed()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsView.Following, Is.True);

        HearTheBoard(50, 10 - 2 - Behind, -0.08, 4, Environment.TickCount64);   // heard now: it waits for its tractor fix
        _plane = new LocalPlane(FieldOrigin, new SharedFieldProperties());   // a copy of the field: another plane, the same place
        _service.SetLocalPlane(_plane);
        TractorFix(50, 10, 2);   // paired now
        Assert.That(_service.View.HasPose, Is.True, "solved and written as any");
        TractorFix(51, 10.2, 2);
        Assert.That(_service.SectionsView.Following, Is.False, "heard in the last field: not a measure in this one");

        for (int t = 52; t < 102; t++) Drive(t, slipM: -0.08);   // heard in this field
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.True);
            Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));
        });
    }

    // Sourcery on fork #654: the line in Network IO left the tool's offset out.
    [Test]
    public void Where_the_sections_go_is_told_with_the_tools_offset()
    {
        _config.Tool.Offset = 1.0;   // the sections laid 1 m right of the working centre
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        var v = _service.SectionsView;
        double d = v.DiffDeg * Math.PI / 180;
        Assert.That(v.Following, Is.True);
        Assert.That(v.AcrossM, Is.EqualTo(1.0 * (Math.Cos(d) - 1) - Behind * Math.Sin(d)).Within(1e-9));
    }

    // Sourcery on fork #654 (its next review): the section control adds the shift to the side the implement works (a
    // semi-mounted plough, the mower conditioner's swing) to every section along the heading they are given, so it turns
    // about the pin with the offset; the line left it out.
    [Test]
    public void Where_the_sections_go_is_told_with_the_side_the_implement_works()
    {
        _config.Tool.Offset = 1.0;
        _sectionControl.WorkSideShift.Returns(0.6);   // the plough working to the right
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        var v = _service.SectionsView;
        double d = v.DiffDeg * Math.PI / 180;
        Assert.That(v.Following, Is.True);
        Assert.That(v.AcrossM, Is.EqualTo(1.6 * (Math.Cos(d) - 1) - Behind * Math.Sin(d)).Within(1e-9));
    }

    // Sourcery on fork #654 (its next review): a cycle that had no plane yet (no field, before the first fix's plane)
    // finishes after the view model pushed one; its metres are in no plane, and it was taken as a test's own.
    [Test]
    public void A_tractor_fix_in_no_plane_is_left_out_once_the_service_has_one()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        _plane = new LocalPlane(new Wgs84(39.2, -8.9), new SharedFieldProperties());
        _service.SetLocalPlane(_plane);

        HearTheBoard(50, 10 - 2 - Behind, -0.08, 4);
        TractorFix(50, 10, 2, noPlane: true);
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.HasPose, Is.False, "not paired with a tractor fix in no plane's metres");
            Assert.That(_service.SectionsView.Following, Is.False);
            Assert.That(TurnDeg, Is.EqualTo(0));
        });
    }

    // Sourcery on fork #654 (its eighth review): a cycle left out for its plane was left out without a word, and a caller
    // that gave no plane would have seen the implement's GPS stop with nothing in the log.
    [Test]
    public void GPS_cycles_left_out_for_their_plane_are_told_in_the_log()
    {
        var lines = new List<(LogLevel Level, string Text)>();
        _service.Dispose();
        _service = new ImplementGpsService(_config, new InlineUiDispatcher(),
            new RecordingTimerFactory(new List<ManualUiTimer>()), new ListLogger(lines),
            sectionHeading: _heading, sectionControl: _sectionControl);
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
        _service.SetLocalPlane(_plane);
        for (int t = 0; t < 10; t++) Drive(t, slipM: -0.08);
        int before = lines.Count;

        TractorFix(10, 2.0, 2, plane: new LocalPlane(new Wgs84(39.2, -8.9), new SharedFieldProperties()));
        TractorFix(11, 2.2, 2);
        var told = lines.Skip(before).Where(l => l.Text.Contains("left out", StringComparison.Ordinal)).ToList();
        Assert.That(told.Select(l => l.Level), Is.EqualTo(new[] { LogLevel.Information, LogLevel.Information }));
        Assert.That(told[0].Text, Does.Contain("another field's"));
        Assert.That(told[1].Text, Does.StartWith("[ImplementGps] 1 GPS cycle(s)"));

        before = lines.Count;
        for (int t = 12; t < 12 + ImplementGpsService.CyclesLeftOutWarnAt + 5; t++) TractorFix(t, t * 0.2, 2, noPlane: true);
        told = lines.Skip(before).Where(l => l.Text.Contains("left out", StringComparison.Ordinal)).ToList();
        Assert.That(told.Select(l => l.Level), Is.EqualTo(new[] { LogLevel.Information, LogLevel.Warning }),
            "the first, then one warning once it is every cycle: not a line a cycle");
        Assert.That(told[0].Text, Does.Contain("it names none"));
        Assert.That(told[1].Text, Does.Contain($"{ImplementGpsService.CyclesLeftOutWarnAt} GPS cycles in a row left out"));
    }

    private sealed class ListLogger(List<(LogLevel Level, string Text)> into) : ILogger<ImplementGpsService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => into.Add((logLevel, formatter(state, exception)));
    }

    // Sourcery on fork #654 (its next review): switched off with no tractor fix coming (the receiver silent), Network IO
    // went on saying the option was on and followed, from the host loop's last view and from a view gone stale.
    [Test]
    public void Switched_off_with_no_tractor_fix_Network_IO_says_so_at_the_next_look()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsView is { On: true, Following: true });

        _config.Connections.ImplementGpsEnabled = false;
        var held = _service.SectionsViewAt(Environment.TickCount64 + ImplementSectionHeading.StaleMs + 100);
        Assert.That(held is { On: false, Following: false }, Is.True, "the host loop held up: the settings as they are");

        _service.StatusTick();   // the 5 Hz look, no tractor fix
        Assert.That(_service.SectionsView is { On: false, Following: false }, Is.True);
        Assert.That(TurnDeg, Is.EqualTo(0), "the tick is handed the model's place");
    }

    // Sourcery on fork #654 (its eighth review): switched off with no tractor fix coming, the 5 Hz look published the view
    // only, and the control tick went on placing the sections by the last turn until it went stale, 2 s later.
    [Test]
    public void Switched_off_with_no_tractor_fix_the_tick_is_on_the_model_from_the_next_look()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        double turn = TurnDeg;
        Assert.That(turn, Is.EqualTo(LeftEightCmDeg).Within(0.01));
        // the control tick at the pin: 2 m behind the pivot's last fix, 9.8 m north
        double pin = 9.8 - 2;
        Tick(pin);
        Assert.That(PlacedDeg, Is.EqualTo(turn).Within(1e-9), "following: at once");

        _config.Connections.ImplementGpsEnabled = false;
        Tick(pin + 0.2);
        Assert.That(PlacedDeg, Is.EqualTo(turn).Within(1e-9), "before the host loop has looked");
        _service.StatusTick();   // the 5 Hz look, no tractor fix
        Tick(pin + 0.2);
        Assert.That(PlacedDeg, Is.EqualTo(0), "the model's place, at once");
        Assert.That(_service.SectionsViewAt(Environment.TickCount64).DiffDeg, Is.EqualTo(PlacedDeg).Within(1e-9),
            "Network IO says where the tick places them");

        _config.Connections.ImplementGpsEnabled = true;   // on again
        Assert.That(FollowerDeg, Is.EqualTo(turn).Within(1e-9), "its own turn kept: no fix came");
    }

    // Sourcery on fork #654 (its ninth review): in use and followed, Network IO told the host loop's turn, which the
    // control tick places the sections by, which is the same since the easing went (17 Dec 2026).
    [Test]
    public void Followed_Network_IO_tells_the_place_the_tick_gives_the_sections()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        double turn = TurnDeg;
        Assert.That(turn, Is.EqualTo(LeftEightCmDeg).Within(0.01));
        double pin = 9.8 - 2;
        Tick(pin);
        Tick(pin + 0.2);
        Assert.That(PlacedDeg, Is.EqualTo(turn).Within(1e-9), "at once");

        var v = _service.SectionsViewAt(Environment.TickCount64);
        Assert.Multiple(() =>
        {
            Assert.That(v is { On: true, Following: true, Why: ImplementSectionsWhy.None }, Is.True,
                "followed, as the host loop says");
            Assert.That(v.DiffDeg, Is.EqualTo(PlacedDeg).Within(1e-9), "the tick's turn, not the host loop's");
            Assert.That(v.AcrossM, Is.EqualTo(-Behind * Math.Sin(PlacedDeg * Math.PI / 180)).Within(1e-9),
                "how far across the tick puts the working centre");
            Assert.That(FollowerDeg, Is.EqualTo(turn).Within(1e-9), "the host loop's own view");
        });

        for (int i = 2; i <= 5; i++) Tick(pin + 0.2 * i);
        var there = _service.SectionsViewAt(Environment.TickCount64);
        Assert.That(there.DiffDeg, Is.EqualTo(turn).Within(1e-9), "there once the tick is");
        Assert.That(there.AcrossM, Is.EqualTo(-0.08).Within(0.001));
        Assert.That(_service.SectionsViewAt(Environment.TickCount64), Is.SameAs(there), "nothing allocated with nothing changed");
    }

    // Sourcery on fork #654 (its ninth review): the option switched off, or the tool made fixed, with the host loop not
    // yet looked (its view less than 2 s old), Network IO still said the sections were on and followed.
    [Test]
    public void Switched_off_before_the_host_loop_looks_Network_IO_says_so_at_once()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsView is { On: true, Following: true });

        _config.Connections.ImplementGpsEnabled = false;
        Assert.That(_service.SectionsViewAt(Environment.TickCount64) is { On: false, Following: false }, Is.True,
            "the option switched off");

        _config.Connections.ImplementGpsEnabled = true;
        Assert.That(_service.SectionsViewAt(Environment.TickCount64) is { On: true, Following: true }, Is.True,
            "on again, as the host loop last said");

        _config.Tool.IsToolTrailing = false;
        _config.Tool.IsToolRearFixed = true;
        Assert.That(_service.SectionsViewAt(Environment.TickCount64) is { On: false, Following: false }, Is.True,
            "the tool made a fixed one");
    }

    // Sourcery on fork #654 (its tenth review): another tool profile in use with the host loop not yet looked (its view
    // less than 2 s old), Network IO still said the sections followed the implement's GPS, while the control tick puts
    // them on the model's place for that profile.
    [Test]
    public void Another_tool_profile_before_the_host_loop_looks_Network_IO_says_they_do_not_follow()
    {
        string drill = _config.ActiveToolProfileName ?? "";
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(_service.SectionsViewAt(Environment.TickCount64) is { On: true, Following: true }, Is.True);

        _config.ActiveToolProfileName = "Another drill";
        Tick(9.8 - 2);
        var v = _service.SectionsViewAt(Environment.TickCount64);
        Assert.Multiple(() =>
        {
            Assert.That(v is { On: true, Following: false }, Is.True, "not followed: the tick places the model for it");
            Assert.That(PlacedDeg, Is.EqualTo(0), "the tick put them on the model's place");
            Assert.That(v.DiffDeg, Is.EqualTo(0), "and Network IO says so");
        });

        _config.ActiveToolProfileName = drill;
        Assert.That(_service.SectionsViewAt(Environment.TickCount64) is { On: true, Following: true }, Is.True,
            "the drill back in use: as the host loop last said");
    }

    // Sourcery on fork #654 (its ninth review): a fix of the board come late (a second network link), older than one
    // already looked at, gave its own reason for the newest position, in the same drain or a later one.
    [Test]
    public void A_copy_come_late_does_not_give_the_reason_for_the_newest_position()
    {
        for (int t = 0; t < 60; t++) Drive(t, slipM: -1.0);   // 18 degrees off the model
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.None), "followed, whatever the size");

        // the board's fixes of 6.0 and 6.1 s not heard on time; at 6.2 s its newest, then the one of 6.1 s late, its
        // receiver not RTK fixed
        Drive(60, slipM: double.NaN);
        Drive(61, slipM: double.NaN);
        TractorFix(62, 12.4, 2);
        HearTheBoard(62, 12.4 - 2 - Behind, -1.0, 4);
        HearTheBoard(61, 12.2 - 2 - Behind, -1.0, 5, _arrivedBase + 6250);
        _service.StatusTick();
        TractorFix(63, 12.6, 2);
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.None), "drained after the newest");

        // in a later drain too: the one of 6.0 s, its receiver not RTK fixed
        HearTheBoard(60, 12.0 - 2 - Behind, -1.0, 5, _arrivedBase + 6350);
        _service.StatusTick();
        TractorFix(64, 12.8, 2);
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.None), "drained after a step");

        // the newest not RTK fixed: that one says why. The last good measure stays fresh for a second of the tractor
        // receiver's time (no easing since 17 Dec 2026, but the second is kept), so the GPS is followed until it
        // is over: drive on past it, and the reason is the newest fix's.
        for (int t = 65; t <= 76; t++) Drive(t, slipM: -1.0, boardQuality: 5);
        TractorFix(77, 15.6, 2);
        Assert.That(_service.SectionsView.Why, Is.EqualTo(ImplementSectionsWhy.NotRtkFixed));
    }

    private double PlacedDeg => _heading.PlacedRad * 180 / Math.PI;

    // One control tick with the pin at north (on x = 0, heading north, 2 m/s), the working centre Behind it.
    private void Tick(double north) =>
        _heading.Place(new Vec3(0, north, 0), new Vec3(0, north - Behind, 0), 0, 2, Environment.TickCount64);

    // Sourcery on fork #654 (its next review): a service built without the holder the control tick reads made one of
    // its own, said the sections followed the implement's GPS, and the tick (given none) painted the model.
    [Test]
    public void Built_without_the_control_ticks_holder_it_never_says_the_sections_follow()
    {
        _service.Dispose();
        _service = new ImplementGpsService(_config, new InlineUiDispatcher(),
            new RecordingTimerFactory(new List<ManualUiTimer>()), NullLogger<ImplementGpsService>.Instance);
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.True, _service.View.Error);
        _service.SetLocalPlane(_plane);

        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.Multiple(() =>
        {
            Assert.That(_service.View.HasPose, Is.True, "the implement's GPS is still heard and solved");
            Assert.That(_service.SectionHeading, Is.Null);
            Assert.That(_service.SectionsView, Is.SameAs(ImplementSectionsView.Off));
        });
    }

    [Test]
    public void Switched_off_while_followed_the_sections_are_the_models_at_once()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));

        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();
        Assert.That(TurnDeg, Is.EqualTo(0), "the tick is handed the model's place");
        Drive(50, slipM: -0.08);
        Assert.That(FollowerDeg, Is.EqualTo(0), "no gentle move: the host loop's own turn too");
        Assert.That(TurnDeg, Is.EqualTo(0));

        // the implement's GPS switched off altogether: the listener stops
        _config.Connections.ImplementGpsEnabled = true;
        for (int t = 60; t < 110; t++) Drive(t, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));
        _config.Connections.ImplementGpsEnabled = false;
        _service.StatusTick();
        Assert.That(_service.View.Listening, Is.False);
        Assert.That(TurnDeg, Is.EqualTo(0), "handed the model's place");
        for (int t = 110; t < 120; t++) Drive(t, slipM: double.NaN);
        Assert.That(FollowerDeg, Is.EqualTo(0));
        Assert.That(TurnDeg, Is.EqualTo(0));
    }

    [Test]
    public void A_tool_that_is_not_trailed_or_another_implement_is_the_model_at_once()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));

        _config.Tool.IsToolTrailing = false;
        _config.Tool.IsToolRearFixed = true;
        _service.StatusTick();
        Assert.Multiple(() =>
        {
            Assert.That(TurnDeg, Is.EqualTo(0), "a fixed tool is not turned about a pin");
            Assert.That(_service.SectionsView.Following, Is.False);
            // Sourcery on fork #654: Network IO said the option was on and looking for fixes RTK fixed
            Assert.That(_service.SectionsView.On, Is.False, "the option is not in use with a tool that is not trailed");
        });

        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolTrailing = true;
        for (int t = 50; t < 100; t++) Drive(t, slipM: -0.08);
        Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.01));

        _config.ActiveToolProfileName = "Another drill";
        _service.StatusTick();
        Assert.That(TurnDeg, Is.EqualTo(0), "another implement does not take this one's measures");
    }

    // As the simulator sends it: no time in it.
    private static string SimulatedBoard(Wgs84 at)
    {
        double lat = at.Latitude, lon = -at.Longitude;
        string body = string.Create(CultureInfo.InvariantCulture,
            $"PANDA,,{(int)lat:00}{(lat - (int)lat) * 60:00.0000000},N,{(int)lon:000}{(lon - (int)lon) * 60:00.0000000},W,4,14,0.7,85.1,1.0,3.9,0,0,,,W1");
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        return "$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n";
    }

    // The simulator's board sends no time, so no fix of it was of the same instant as the tractor's: with Implement GPS on
    // the sections never followed it, nothing was painted in the simulator, and the work would be held for ever.
    [Test]
    public void The_simulators_implement_is_followed_and_its_receiver_is_usable()
    {
        const int start = (10 * 3600 + 15 * 60) * 100;
        void Step(int tenths, bool timed)
        {
            double n = tenths * 0.2;
            Thread.Sleep((int)ImplementGpsService.SimulatorSpacingMs + 20);
            // the simulator's order: the board's sentence is sent before the cycle's result of its step comes back
            var at = _plane.ConvertGeoCoordToWgs84(new GeoCoord(n - 2 - Behind, -0.08));
            _service.TakeSimulated(SimulatedBoard(at),
                timed ? start + tenths * 10 : -1);
            _service.StatusTick();   // the 5 Hz look between the two waits for the tractor's fix
            TractorFix(tenths, n, 2);
        }

        for (int t = 0; t < 4; t++) Step(t, timed: false);
        Assert.That(_service.SectionsView.Following, Is.False, "no time: never known to be of the same instant");

        for (int t = 4; t < 10; t++) Step(t, timed: true);
        Assert.Multiple(() =>
        {
            Assert.That(_service.SectionsView.Following, Is.True);
            Assert.That(TurnDeg, Is.EqualTo(LeftEightCmDeg).Within(0.02));
            Assert.That(_service.ReceiverLook().Usable, Is.True, _service.ReceiverLook().Problem);
        });
    }

    [Test]
    public void A_turn_not_set_again_for_two_seconds_is_not_used()
    {
        for (int t = 0; t < 50; t++) Drive(t, slipM: -0.08);
        long now = Environment.TickCount64;
        Assert.That(_heading.DiffRadAt(now), Is.Not.EqualTo(0));
        Assert.That(_heading.DiffRadAt(now + ImplementSectionHeading.StaleMs + 50), Is.EqualTo(0),
            "the host loop held up, the tractor's GPS silent: the control tick goes back to the model");
    }
}
