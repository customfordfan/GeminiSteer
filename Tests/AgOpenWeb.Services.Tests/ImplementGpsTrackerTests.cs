// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.Implement;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// A GPS on a trailed implement (fork only): each of its fixes put beside the tractor's fix of the same receiver time
/// (<see cref="ImplementGpsTracker"/>), the file of the day (<see cref="ImplementGpsLog"/>) and the datagrams read
/// (<see cref="ImplementGpsReceiver"/>).
/// </summary>
[TestFixture]
public class ImplementGpsTrackerTests
{
    private static readonly ImplementGpsFitting Fitting = new(2.55, 2.2, 0, false, 0, true);

    // the plane: a degree of longitude a metre east, of latitude a metre north (the numbers only have to be told apart)
    private static (double E, double N)? Plane(double lat, double lon) => (lon, lat);

    // the tractor driving north at 2 m/s: its pin at n = 2 * seconds of its time, the model's drill straight behind
    private static TractorEpoch Tractor(int timeCs)
    {
        double n = timeCs < 0 ? 0 : 2.0 * timeCs / 100.0;
        return new TractorEpoch(timeCs, 0, n, 0, n - 2.55, 0, 0, n + 1.54, 0, 7.2, 0.5, 1.5, 0.02, true, "3R", 0, 0, 4, 0);
    }

    // a $PAOGI of the implement at a time of day (hhmmss.ss) and a latitude's last digits, with its checksum
    private static string Sentence(string time, string latEnd = "5678", string? work = null)
    {
        string body = $"PAOGI,{time},3907.234{latEnd},N,00851.6789012,W,4,30,0.5,85.1,0.8,3.9,271.35,-1.72,0.4,0.0"
            + (work == null ? "" : "," + work);
        return Checked(body);
    }
    private static string Checked(string body)
    {
        byte sum = 0;
        foreach (char c in body) sum ^= (byte)c;
        return "$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n";
    }
    private static byte[] Datagram(string time, string latEnd = "5678", string? work = null) =>
        Encoding.ASCII.GetBytes(Sentence(time, latEnd, work));

    // the board's sentence while its receiver sees no satellites: no position in it, its WORK input at the end
    // ("W1", "W0", or nothing: an older firmware)
    private static byte[] NoPosition(string? work) =>
        Encoding.ASCII.GetBytes(Checked("PAOGI,,,,,,0,00,99.99,,,,,,,0" + (work == null ? "" : "," + work)));
    // the same from a receiver that has its time (it had the sky once): the sky lost in the field
    private static byte[] NoPositionAt(string time, string work) =>
        Encoding.ASCII.GetBytes(Checked($"PAOGI,{time},,N,,W,0,00,99.99,,,,,,,0,{work}"));

    // the implement's antenna 3.3 m behind where the pin is at that time, slideE to the right
    private static ImplementGpsFix Implement(int timeCs, double slideE = 0) =>
        new(timeCs, 2.0 * Math.Max(timeCs, 0) / 100.0 - 3.3, slideE, 4, 20, 0.6, 80, 1.0, 3.9, double.NaN, false, double.NaN, false);

    [Test]
    public void A_fix_is_put_beside_the_tractors_fix_of_the_same_time_not_the_latest()
    {
        var t = new ImplementGpsTracker();
        for (int cs = 1000; cs <= 1050; cs += 10) t.AddTractor(Tractor(cs), 0);
        t.AddImplement(Implement(1020), 0);
        var got = new List<ImplementGpsSample>();
        t.Drain(5, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(got[0].Paired, Is.True);
            Assert.That(got[0].Tractor.TimeCentiseconds, Is.EqualTo(1020));
            Assert.That(got[0].Pose!.Value.AcrossM, Is.EqualTo(0).Within(1e-9));
            // beside the latest fix (0.3 s on at 2 m/s) the drill would read 0.6 m behind the model's
            Assert.That(got[0].Pose!.Value.AlongM, Is.EqualTo(0).Within(1e-9));
        });
    }

    [Test]
    public void A_fix_that_comes_before_its_tractor_fix_waits_for_it()
    {
        var t = new ImplementGpsTracker();
        t.AddTractor(Tractor(1000), 100);
        t.AddImplement(Implement(1010), 100);
        var got = new List<ImplementGpsSample>();
        t.Drain(120, Fitting, Plane, got);
        Assert.That(got, Is.Empty, "the tractor's 10.10 is still on its way");
        t.AddTractor(Tractor(1010), 170);
        t.Drain(180, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.That(got[0].Paired, Is.True);
    }

    [Test]
    public void With_no_tractor_fix_of_its_time_the_nearest_is_used_and_said()
    {
        var t = new ImplementGpsTracker();
        t.AddTractor(Tractor(1000), 0);
        t.AddTractor(Tractor(1020), 0);   // the tractor's 10.10 was lost
        t.AddImplement(Implement(1010), 0);
        var got = new List<ImplementGpsSample>();
        t.Drain(10, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1), "the tractor is past that time: no use waiting");
        Assert.Multiple(() =>
        {
            Assert.That(got[0].Paired, Is.False);
            Assert.That(Math.Abs(got[0].TimeDiffCentiseconds), Is.EqualTo(10));
            Assert.That(got[0].Pose, Is.Not.Null, "a tenth of a second off is near enough to draw");
            Assert.That(got[0].NoPose, Is.EqualTo(ImplementGpsNoPose.None));
        });
    }

    [Test]
    public void Beside_a_tractor_fix_that_is_too_old_a_fix_is_written_and_not_drawn()
    {
        // the tractor's GPS went silent at 10.20; the implement's goes on (at 7 km/h a second is 2 m: beside the
        // tractor's last place the drill would be drawn where it is not)
        var t = new ImplementGpsTracker();
        t.AddTractor(Tractor(1000), 0);
        t.AddTractor(Tractor(1020), 200);
        t.AddImplement(Implement(1120), 1200);
        var got = new List<ImplementGpsSample>();
        t.Drain(1300, Fitting, Plane, got);
        Assert.That(got, Is.Empty, "its tractor fix may still come");
        t.Drain(1200 + ImplementGpsTracker.HoldMs + 1, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(got[0].Paired, Is.False);
            Assert.That(got[0].TimeDiffCentiseconds, Is.EqualTo(100));
            Assert.That(got[0].Pose, Is.Null);
            Assert.That(got[0].NoPose, Is.EqualTo(ImplementGpsNoPose.TractorStale));
            Assert.That(double.IsFinite(got[0].AntennaN), Is.True, "where the antenna is still goes to the file");
        });
        // just inside the limit: drawn
        t.AddImplement(Implement(1020 + ImplementGpsTracker.NearCs), 2000);
        got.Clear();
        t.Drain(2000 + ImplementGpsTracker.HoldMs + 1, Fitting, Plane, got);
        Assert.That(got[0].Pose, Is.Not.Null);
    }

    [Test]
    public void A_tractor_with_no_time_on_its_fix_gets_the_latest_unpaired_while_it_is_fresh()
    {
        // the simulator's fixes carry no time
        var t = new ImplementGpsTracker();
        t.AddTractor(Tractor(-1), 0);
        t.AddImplement(Implement(1010), 0);
        var got = new List<ImplementGpsSample>();
        t.Drain(1, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.That(got[0].Paired, Is.False);
        Assert.That(got[0].Pose, Is.Not.Null);

        // nothing from the tractor for more than a second: no times to compare, so its age decides
        t.AddImplement(Implement(1020), ImplementGpsTracker.StaleMs + 10);
        got.Clear();
        t.Drain(ImplementGpsTracker.StaleMs + 11, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.That(got[0].Pose, Is.Null);
        Assert.That(got[0].NoPose, Is.EqualTo(ImplementGpsNoPose.TractorStale));
    }

    [Test]
    public void With_no_tractor_fix_at_all_a_fix_is_still_written_after_the_wait()
    {
        var t = new ImplementGpsTracker();
        t.AddImplement(Implement(1010), 0);
        var got = new List<ImplementGpsSample>();
        t.Drain(100, Fitting, Plane, got);
        Assert.That(got, Is.Empty, "the tractor's first fix may be on its way");
        t.Drain(ImplementGpsTracker.HoldMs + 1, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.That(t.WithoutTractor, Is.EqualTo(1));
        Assert.That(got[0].Pose, Is.Null);
        Assert.That(got[0].NoPose, Is.EqualTo(ImplementGpsNoPose.NoTractor));

        string[] cols = ImplementGpsLog.Header.Split(','), vals = ImplementGpsLog.Row(DateTime.UtcNow, got[0], Fitting).Split(',');
        string V(string name) => vals[Array.IndexOf(cols, name)];
        Assert.Multiple(() =>
        {
            Assert.That(vals, Has.Length.EqualTo(cols.Length));
            Assert.That(V("implement_time"), Is.EqualTo("00:00:10.10"));
            Assert.That(V("impl_lat"), Is.Not.Empty);
            Assert.That(V("antenna_n"), Is.Not.Empty);
            Assert.That(V("tractor_time"), Is.Empty);
            Assert.That(V("time_diff_s"), Is.Empty);
            Assert.That(V("pin_e"), Is.Empty);
            Assert.That(V("autosteer"), Is.Empty);
            Assert.That(V("tractor_fix"), Is.Empty);
            Assert.That(V("no_pose"), Is.EqualTo("no_tractor_fix"));
        });
    }

    [Test]
    public void Another_plane_forgets_the_tractors_fixes_and_keeps_the_implements()
    {
        var t = new ImplementGpsTracker();
        t.AddTractor(Tractor(1000), 0);
        t.AddImplement(Implement(1010), 0);
        t.ClearTractor();   // a field opened: the kept fixes are in the old plane's metres
        var got = new List<ImplementGpsSample>();
        t.Drain(10, Fitting, Plane, got);
        Assert.That(got, Is.Empty);
        t.AddTractor(Tractor(1010), 20);
        t.Drain(30, Fitting, Plane, got);
        Assert.That(got, Has.Count.EqualTo(1));
        Assert.That(got[0].Paired, Is.True);
    }

    [Test]
    public void Fixes_nobody_takes_out_are_counted_as_lost()
    {
        var t = new ImplementGpsTracker();
        for (int i = 0; i < 53; i++) t.AddImplement(Implement(1000 + i), 0);
        Assert.That(t.Lost, Is.EqualTo(3));
    }

    [Test]
    public void A_receiver_with_no_fix_gives_no_place()
    {
        // quality 0: the numbers are its last ones, or zeros
        var noFix = Implement(1000) with { FixQuality = 0 };
        var s = ImplementGpsTracker.Solve(noFix, Tractor(1000), true, 0, Fitting, Plane);
        Assert.Multiple(() =>
        {
            Assert.That(s.Pose, Is.Null);
            Assert.That(s.NoPose, Is.EqualTo(ImplementGpsNoPose.NoFix));
            Assert.That(double.IsNaN(s.AntennaE), Is.True);
        });
        string[] cols = ImplementGpsLog.Header.Split(','), vals = ImplementGpsLog.Row(DateTime.UtcNow, s, Fitting).Split(',');
        Assert.That(vals[Array.IndexOf(cols, "impl_fix")], Is.EqualTo("0"));
        Assert.That(vals[Array.IndexOf(cols, "antenna_e")], Is.Empty);
        Assert.That(vals[Array.IndexOf(cols, "no_pose")], Is.EqualTo("no_fix"));
    }

    // A receiver that lost its corrections (the NTRIP link down after a restart) sends quality 1: its place is metres out,
    // and drawn by it a tester's drill was 1.5 m beside the model and turned 36° (Couto da Ribeira, 8 Dec 2026).
    [TestCase(1)]
    [TestCase(2)]
    public void A_receiver_with_no_RTK_gives_no_pose_and_its_fix_is_still_written(int quality)
    {
        var noRtk = Implement(1000, slideE: 1.5) with { FixQuality = quality };
        var s = ImplementGpsTracker.Solve(noRtk, Tractor(1000), true, 0, Fitting, Plane);
        Assert.Multiple(() =>
        {
            Assert.That(s.Pose, Is.Null);
            Assert.That(s.NoPose, Is.EqualTo(ImplementGpsNoPose.NotRtk));
            Assert.That(s.AntennaE, Is.EqualTo(1.5).Within(1e-9), "where its receiver says it is, for the file");
        });
        string[] cols = ImplementGpsLog.Header.Split(','), vals = ImplementGpsLog.Row(DateTime.UtcNow, s, Fitting).Split(',');
        Assert.Multiple(() =>
        {
            Assert.That(vals[Array.IndexOf(cols, "impl_fix")], Is.EqualTo(quality.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(vals[Array.IndexOf(cols, "antenna_e")], Is.EqualTo("1.500"), "where its receiver says it is");
            Assert.That(vals[Array.IndexOf(cols, "across_cm")], Is.Empty);
            Assert.That(vals[Array.IndexOf(cols, "no_pose")], Is.EqualTo("not_rtk"));
        });
    }

    [TestCase(4)]
    [TestCase(5)]
    public void A_receiver_on_RTK_fixed_or_float_gives_a_pose(int quality)
    {
        var s = ImplementGpsTracker.Solve(Implement(1000) with { FixQuality = quality }, Tractor(1000), true, 0, Fitting, Plane);
        Assert.Multiple(() =>
        {
            Assert.That(s.Pose, Is.Not.Null);
            Assert.That(s.NoPose, Is.EqualTo(ImplementGpsNoPose.None));
        });
    }

    [Test]
    public void A_tool_that_is_not_trailed_is_said_before_the_RTK()
    {
        var s = ImplementGpsTracker.Solve(Implement(1000) with { FixQuality = 1 }, Tractor(1000), true, 0,
            Fitting with { Trailed = false }, Plane);
        Assert.That(s.NoPose, Is.EqualTo(ImplementGpsNoPose.NotTrailed), "the setting that never changes by itself first");
    }

    // Sourcery on fork #655: with no field plane, or no tractor fix beside it, the row said that and not the receiver's
    // own state, and the day's file hid that the receiver had no RTK.
    [TestCase(ImplementGpsNoPose.None, false)]
    [TestCase(ImplementGpsNoPose.TractorStale, true)]
    [TestCase(ImplementGpsNoPose.NoTractor, true)]
    public void No_RTK_is_said_before_what_the_field_or_the_tractor_lack(ImplementGpsNoPose pairing, bool plane)
    {
        Func<double, double, (double E, double N)?> toPlane = plane ? Plane : (_, _) => null;
        var s = ImplementGpsTracker.Solve(Implement(1000) with { FixQuality = 1 }, Tractor(1000), false, 0, Fitting, toPlane, pairing);
        Assert.That(s.NoPose, Is.EqualTo(ImplementGpsNoPose.NotRtk));
        var rtk = ImplementGpsTracker.Solve(Implement(1000), Tractor(1000), false, 0, Fitting, toPlane, pairing);
        Assert.That(rtk.NoPose, Is.EqualTo(plane ? pairing : ImplementGpsNoPose.NoPlane), "on RTK, what they lack is said");
    }

    [Test]
    public void The_same_time_holds_across_midnight()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ImplementGpsTracker.DiffCs(5, 8_640_000 - 5), Is.EqualTo(10));
            Assert.That(ImplementGpsTracker.DiffCs(8_640_000 - 5, 5), Is.EqualTo(-10));
        });
    }

    [Test]
    public void The_slide_and_the_roll_setup_reach_the_pose()
    {
        var t = Tractor(1000);
        var slid = ImplementGpsTracker.Solve(Implement(1000, 0.30), t, true, 0, Fitting, Plane);
        Assert.That(slid.Pose!.Value.AcrossM, Is.EqualTo(0.231).Within(0.001));

        // the board turned round in its box and reading 1.5 on level ground: 3.5 as sent is 5 to the right
        var fit = Fitting with { RollInvert = true, RollZero = -8.5 };
        Assert.That(fit.RollUsed(3.5), Is.EqualTo(5).Within(1e-9));
        Assert.That(double.IsNaN(fit.RollUsed(double.NaN)), Is.True);

        // not a trailing tool: heard and written, no pose
        var rigid = ImplementGpsTracker.Solve(Implement(1000), t, true, 0, Fitting with { Trailed = false }, Plane);
        Assert.That(rigid.Pose, Is.Null);
        Assert.That(rigid.NoPose, Is.EqualTo(ImplementGpsNoPose.NotTrailed));
        // no plane yet
        var noPlane = ImplementGpsTracker.Solve(Implement(1000), t, true, 0, Fitting, (_, _) => null);
        Assert.That(noPlane.Pose, Is.Null);
        Assert.That(noPlane.NoPose, Is.EqualTo(ImplementGpsNoPose.NoPlane));
        // the antenna on the pin: no direction
        var onPin = ImplementGpsTracker.Solve(Implement(1000) with { Latitude = 20, Longitude = 0 }, t, true, 0,
            Fitting with { AntennaHeight = 0 }, Plane);
        Assert.That(onPin.Pose, Is.Null);
        Assert.That(onPin.NoPose, Is.EqualTo(ImplementGpsNoPose.AntennaOnPin));
    }

    [Test]
    public void The_Offset_Fix_moves_the_implements_position_as_the_tractors()
    {
        var t = Tractor(1000) with { DriftE = 0.4, DriftN = -0.2 };
        var s = ImplementGpsTracker.Solve(Implement(1000), t, true, 0, Fitting, Plane);
        Assert.That(s.AntennaE, Is.EqualTo(0.4).Within(1e-9));
        Assert.That(s.AntennaN, Is.EqualTo(20 - 3.3 - 0.2).Within(1e-9));

        // the RTK hold is the tractor receiver's own step taken out of the tractor's place: the implement's receiver
        // made none of it, so its place does not move with it (only written beside it)
        var held = ImplementGpsTracker.Solve(Implement(1000), Tractor(1000) with { RtkHoldM = 0.35 }, true, 0, Fitting, Plane);
        Assert.That(held.AntennaE, Is.EqualTo(0).Within(1e-9));
        Assert.That(held.AntennaN, Is.EqualTo(20 - 3.3).Within(1e-9));
    }

    [Test]
    public void A_row_has_a_value_for_every_column_with_a_point_whatever_the_language()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("pt-PT");   // a comma for the decimals
            var s = ImplementGpsTracker.Solve(Implement(1000, 0.30), Tractor(1000), true, 0, Fitting, Plane);
            string row = ImplementGpsLog.Row(new DateTime(2026, 11, 27, 10, 15, 30, 400, DateTimeKind.Utc), s, Fitting);
            string[] cols = ImplementGpsLog.Header.Split(','), vals = row.Split(',');
            Assert.That(vals, Has.Length.EqualTo(cols.Length), row);
            string V(string name) => vals[Array.IndexOf(cols, name)];
            Assert.Multiple(() =>
            {
                Assert.That(V("tablet_utc"), Is.EqualTo("2026-11-27T10:15:30.400Z"));
                Assert.That(V("tractor_time"), Is.EqualTo("00:00:10.00"));
                Assert.That(V("paired"), Is.EqualTo("1"));
                Assert.That(V("across_cm"), Is.EqualTo("23.1"));   // 2.55 m of the 0.30 m at 3.3 m
                Assert.That(V("pass"), Is.EqualTo("3R"));
                Assert.That(V("xte_cm"), Is.EqualTo("2.0"));
                Assert.That(V("behind_pin"), Is.EqualTo("2.550"));
                Assert.That(V("impl_roll_raw"), Is.Empty, "no roll sent: an empty cell, not NaN");
                Assert.That(V("autosteer"), Is.EqualTo("1"));
                Assert.That(V("tractor_fix"), Is.EqualTo("4"));
                Assert.That(V("tractor_rtk_hold_m"), Is.EqualTo("0.000"));
                Assert.That(V("no_pose"), Is.Empty);
                Assert.That(V("impl_work_input"), Is.Empty, "a firmware that does not send its WORK input: an empty cell");
                Assert.That(V("tractor_checks"), Is.EqualTo("ok"));
            });
            // the board's WORK input as sent: 1 closed to ground, 0 open
            string Work(ImplementWorkInput w) =>
                ImplementGpsLog.Row(DateTime.UtcNow, s with { Fix = s.Fix with { WorkInput = w } }, Fitting).Split(',')[Array.IndexOf(cols, "impl_work_input")];
            Assert.That(Work(ImplementWorkInput.Closed), Is.EqualTo("1"));
            Assert.That(Work(ImplementWorkInput.Open), Is.EqualTo("0"));
            Assert.That(cols[^15..], Is.EqualTo(new[] { "impl_work_input", "tow_between", "tank_to_hitch", "antenna_behind_hitch",
                "hitch_e", "hitch_n", "tank_heading", "impl_xte_cm", "impl_steer", "impl_steer_est_cm", "impl_steer_pred_cm",
                "profiles", "autosteer_off", "told", "tractor_checks" }), "a new column goes at the end: the ones before keep their place");
            Assert.That(V("tow_between"), Is.EqualTo("0"));
            Assert.That(V("hitch_e"), Is.Empty, "a single trailing tool: no cart's hitch");

            // no pose: the same columns, the solved ones empty
            var none = ImplementGpsTracker.Solve(Implement(1000), Tractor(1000), false, 0, Fitting with { Trailed = false }, Plane);
            string[] nv = ImplementGpsLog.Row(DateTime.UtcNow, none, Fitting).Split(',');
            Assert.That(nv, Has.Length.EqualTo(cols.Length));
            Assert.That(nv[Array.IndexOf(cols, "across_cm")], Is.Empty);
            Assert.That(nv[Array.IndexOf(cols, "model_work_n")], Is.Not.Empty);
            Assert.That(nv[Array.IndexOf(cols, "no_pose")], Is.EqualTo("not_trailing"));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Test]
    public void The_boards_WORK_input_is_work_as_the_tools_switch_is_set_and_never_when_it_is_not_known()
    {
        // WorkSwitchHigh is "the input is open", as the steer module's PGN 253 gives it; in work = it differs from Active low
        Assert.Multiple(() =>
        {
            // Active low (closed): closed to ground is work
            Assert.That(ImplementWorkSwitch.InWork(ImplementWorkInput.Closed, activeLow: true), Is.True);
            Assert.That(ImplementWorkSwitch.InWork(ImplementWorkInput.Open, activeLow: true), Is.False);
            Assert.That(ImplementWorkSwitch.High(ImplementWorkInput.Closed, activeLow: true), Is.False);
            Assert.That(ImplementWorkSwitch.High(ImplementWorkInput.Open, activeLow: true), Is.True);
            // Active high (open): open is work
            Assert.That(ImplementWorkSwitch.InWork(ImplementWorkInput.Open, activeLow: false), Is.True);
            Assert.That(ImplementWorkSwitch.InWork(ImplementWorkInput.Closed, activeLow: false), Is.False);
            // not known (the board silent, an older firmware): not work either way
            Assert.That(ImplementWorkSwitch.InWork(ImplementWorkInput.Unknown, activeLow: true), Is.False);
            Assert.That(ImplementWorkSwitch.InWork(ImplementWorkInput.Unknown, activeLow: false), Is.False);

            Assert.That(ImplementWorkSwitch.Use(false, true, ImplementWorkInput.Closed, true), Is.EqualTo(ImplementWorkUse.Off));
            Assert.That(ImplementWorkSwitch.Use(true, false, ImplementWorkInput.Closed, true), Is.EqualTo(ImplementWorkUse.ToolSwitchOff));
            Assert.That(ImplementWorkSwitch.Use(true, true, ImplementWorkInput.Closed, true), Is.EqualTo(ImplementWorkUse.InWork));
            Assert.That(ImplementWorkSwitch.Use(true, true, ImplementWorkInput.Open, true), Is.EqualTo(ImplementWorkUse.NotInWork));
            Assert.That(ImplementWorkSwitch.Use(true, true, ImplementWorkInput.Unknown, false), Is.EqualTo(ImplementWorkUse.NotKnown));
        });
    }

    // the rows flushed (counted once they are), then the file closed: the test reads it whatever the machine's speed,
    // not after Dispose's 2 s wait for a writer that may be slower than that
    private static void WrittenThenClosed(ImplementGpsLog log, long rows)
    {
        Assert.That(SpinWait.SpinUntil(() => log.Written >= rows, 30000), Is.True, $"{rows} rows written, {log.Written} are");
        log.Dispose();
    }

    [Test]
    public void A_days_file_begun_with_other_columns_is_left_alone_and_the_rows_go_to_a_second_one()
    {
        string root = Path.Combine(Path.GetTempPath(), "aow-implgps-" + Guid.NewGuid().ToString("N"));
        try
        {
            // a file of today from a build before the last column
            var day = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            string folder = Path.Combine(root, ImplementGpsLog.FolderName);
            Directory.CreateDirectory(folder);
            string name = "ImplementGps_" + day.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string old = Path.Combine(folder, name + ".csv");
            string[] oldLines = { ImplementGpsLog.Header[..ImplementGpsLog.Header.LastIndexOf(',')], "old,1" };
            File.WriteAllLines(old, oldLines);

            var log = new ImplementGpsLog(root);
            log.Add(day, "a,1");
            WrittenThenClosed(log, 1);
            Assert.That(log.CurrentName, Is.EqualTo(ImplementGpsLog.FolderName + "/" + name + "_2.csv"), "the page is told the file written to");
            var again = new ImplementGpsLog(root);   // the app started again: the same second file
            again.Add(day.AddSeconds(1), "b,2");
            WrittenThenClosed(again, 1);

            Assert.That(File.ReadAllLines(old), Is.EqualTo(oldLines), "the older build's file is as it was: no row under the wrong names");
            Assert.That(File.ReadAllLines(Path.Combine(folder, name + "_2.csv")), Is.EqualTo(new[] { ImplementGpsLog.Header, "a,1", "b,2" }));
            Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(2));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Test]
    public void Every_file_of_the_day_is_looked_at_and_none_begun_with_other_columns_is_written_to()
    {
        string root = Path.Combine(Path.GetTempPath(), "aow-implgps-" + Guid.NewGuid().ToString("N"));
        try
        {
            // nine files of today, each from a build with other columns (the second to the ninth one's too)
            var day = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            string folder = Path.Combine(root, ImplementGpsLog.FolderName);
            Directory.CreateDirectory(folder);
            string name = "ImplementGps_" + day.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var olds = new List<string> { Path.Combine(folder, name + ".csv") };
            for (int k = 2; k <= 9; k++) olds.Add(Path.Combine(folder, $"{name}_{k}.csv"));
            for (int k = 0; k < olds.Count; k++) File.WriteAllLines(olds[k], new[] { "time,build_" + k, "old," + k });

            var log = new ImplementGpsLog(root);
            log.Add(day, "a,1");
            WrittenThenClosed(log, 1);

            Assert.That(log.CurrentName, Is.EqualTo(ImplementGpsLog.FolderName + "/" + name + "_10.csv"));
            for (int k = 0; k < olds.Count; k++)
                Assert.That(File.ReadAllLines(olds[k]), Is.EqualTo(new[] { "time,build_" + k, "old," + k }), "no row under the wrong names: " + olds[k]);
            Assert.That(File.ReadAllLines(Path.Combine(folder, name + "_10.csv")), Is.EqualTo(new[] { ImplementGpsLog.Header, "a,1" }));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Test]
    public void The_file_of_the_day_gets_one_header_and_the_rows()
    {
        string root = Path.Combine(Path.GetTempPath(), "aow-implgps-" + Guid.NewGuid().ToString("N"));
        try
        {
            var day = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            var log = new ImplementGpsLog(root);
            log.Add(day, "a,1");
            log.Add(day.AddSeconds(1), "b,2");
            WrittenThenClosed(log, 2);
            var again = new ImplementGpsLog(root);   // the app started again
            again.Add(day.AddSeconds(2), "c,3");
            WrittenThenClosed(again, 1);
            string[] files = Directory.GetFiles(Path.Combine(root, ImplementGpsLog.FolderName));
            Assert.That(files, Has.Length.EqualTo(1));
            Assert.That(Path.GetFileName(files[0]), Does.StartWith("ImplementGps_2026-11-2").And.EndsWith(".csv"));
            Assert.That(File.ReadAllLines(files[0]), Is.EqualTo(new[] { ImplementGpsLog.Header, "a,1", "b,2", "c,3" }));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Test]
    public void Switched_off_the_file_is_let_go_and_the_next_row_goes_on_in_it()
    {
        string root = Path.Combine(Path.GetTempPath(), "aow-implgps-" + Guid.NewGuid().ToString("N"));
        try
        {
            var day = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            using var log = new ImplementGpsLog(root);
            log.Add(day, "a,1");
            log.CloseFile();   // does not wait: the host loop calls it
            Assert.That(SpinWait.SpinUntil(() => log.Written == 1, 5000), Is.True, "the row is written");
            string file = log.CurrentPath!;
            // let go: another program may now write to it
            Assert.That(SpinWait.SpinUntil(() =>
            {
                try { using var f = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
                catch (IOException) { return false; }
            }, 5000), Is.True, "the file is closed");
            Assert.That(log.CurrentName, Is.EqualTo(ImplementGpsLog.FolderName + "/" + Path.GetFileName(file)),
                "the screens get the name in the data folder, not the tablet's whole path");
            log.Add(day.AddSeconds(1), "b,2");
            WrittenThenClosed(log, 2);
            Assert.That(File.ReadAllLines(file), Is.EqualTo(new[] { ImplementGpsLog.Header, "a,1", "b,2" }));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Test]
    public void Every_row_is_either_written_or_counted_as_dropped()
    {
        string root = Path.Combine(Path.GetTempPath(), "aow-implgps-" + Guid.NewGuid().ToString("N"));
        try
        {
            // more rows at once than the queue holds: the ones that do not fit are counted, none vanish
            var day = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            const int rows = 20000;
            long written, dropped;
            using (var log = new ImplementGpsLog(root))
            {
                for (int i = 0; i < rows; i++) log.Add(day, "r," + i.ToString(CultureInfo.InvariantCulture));
                Assert.That(SpinWait.SpinUntil(() => log.Written + log.Dropped == rows, 10000), Is.True,
                    $"written {log.Written} + dropped {log.Dropped} of {rows}");
                written = log.Written; dropped = log.Dropped;
            }
            string file = Directory.GetFiles(Path.Combine(root, ImplementGpsLog.FolderName))[0];
            Assert.That(File.ReadAllLines(file), Has.Length.EqualTo(written + 1), "what is counted as written is in the file");
            Assert.That(written + dropped, Is.EqualTo(rows));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Test]
    public void The_days_file_stops_at_its_limit_and_says_so()
    {
        string root = Path.Combine(Path.GetTempPath(), "aow-implgps-" + Guid.NewGuid().ToString("N"));
        try
        {
            var day = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            string row = new string('x', 98);   // 100 bytes with its line end on Linux, 101 on Windows
            long limit = ImplementGpsLog.Header.Length + Environment.NewLine.Length + 3 * (98 + Environment.NewLine.Length);
            using (var log = new ImplementGpsLog(root, limit))
            {
                for (int i = 0; i < 5; i++) log.Add(day, row);
                Assert.That(SpinWait.SpinUntil(() => log.Written + log.Dropped == 5, 5000), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(log.Written, Is.EqualTo(3));
                    Assert.That(log.Dropped, Is.EqualTo(2));
                    Assert.That(log.Error, Does.Contain("full"));
                });
            }
            string file = Directory.GetFiles(Path.Combine(root, ImplementGpsLog.FolderName))[0];
            Assert.That(new FileInfo(file).Length, Is.EqualTo(limit));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Test]
    public void A_datagram_is_read_line_by_line_and_what_is_not_a_position_is_counted()
    {
        static string S(string body)
        {
            byte sum = 0;
            foreach (char c in body) sum ^= (byte)c;
            return "$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n";
        }
        using var r = new ImplementGpsReceiver();   // not started: no port opened
        string good = Sentence("101530.40"), next = Sentence("101530.50");
        r.Take(Encoding.ASCII.GetBytes(good + S("GNVTG,1.0,T,,M,3.9,N,7.2,K,D") + next), 42);
        Assert.Multiple(() =>
        {
            Assert.That(r.Sentences, Is.EqualTo(3));
            Assert.That(r.Refused, Is.EqualTo(1));
            Assert.That(r.LastType, Is.EqualTo("PAOGI"));
            Assert.That(r.TryTake(out var f, out long at), Is.True);
            Assert.That(at, Is.EqualTo(42));
            Assert.That(f.Roll, Is.EqualTo(-1.72).Within(1e-9));
            Assert.That(r.TryTake(out _, out _), Is.True);
            Assert.That(r.TryTake(out _, out _), Is.False);
        });
    }

    [Test]
    public void The_same_fix_twice_is_taken_once()
    {
        // a datagram that came by two links (the cable and the WiFi bridge), or a sender repeating itself
        using var r = new ImplementGpsReceiver();
        r.Take(Datagram("101530.40"), 0);
        r.Take(Datagram("101530.40"), 3);
        r.Take(Datagram("101530.50"), 100);
        // the same time and another place is another fix (two receivers would be two senders; see below)
        r.Take(Datagram("101530.50", "5699"), 101);
        int taken = 0;
        while (r.TryTake(out _, out _)) taken++;
        Assert.That(taken, Is.EqualTo(3));
        Assert.That(r.Repeated, Is.EqualTo(1));
    }

    [Test]
    public void One_sender_is_followed_and_a_second_is_counted_not_used()
    {
        // two boards left in the Implement role, or anything else on the network sending positions to the port:
        // mixed, they would be one implement jumping between two places
        using var r = new ImplementGpsReceiver();
        var board = IPAddress.Parse("192.168.5.126");
        var other = IPAddress.Parse("192.168.5.77");
        r.Take(Datagram("101530.40"), 0, board);
        r.Take(Datagram("101530.40", "9999"), 10, other);
        r.Take(Datagram("101530.50"), 100, board);
        r.Take(Datagram("101530.50", "9999"), 110, other);
        int taken = 0;
        while (r.TryTake(out var f, out _)) { taken++; Assert.That(f.Latitude, Is.EqualTo(39 + 7.2345678 / 60).Within(1e-9)); }
        Assert.Multiple(() =>
        {
            Assert.That(taken, Is.EqualTo(2));
            Assert.That(r.Sender, Is.EqualTo("192.168.5.126"));
            Assert.That(r.FromOthers, Is.EqualTo(2));
            Assert.That(r.OtherSenderAt(200), Is.EqualTo("192.168.5.77"));
            Assert.That(r.OtherSenderAt(110 + ImplementGpsReceiver.SenderHoldMs + 1), Is.Null, "it stopped: no longer said");
        });

        // the board followed is silent for 5 s (unplugged, swapped): the next one heard is followed
        long later = 100 + ImplementGpsReceiver.SenderHoldMs + 1;
        r.Take(Datagram("101540.00", "9999"), later, other);
        Assert.That(r.TryTake(out _, out _), Is.True);
        Assert.That(r.Sender, Is.EqualTo("192.168.5.77"));
    }

    [Test]
    public void The_WORK_input_is_kept_as_the_board_last_said_it_with_a_position_or_without()
    {
        const long silent = ImplementWorkSwitch.SilentMs;
        using var r = new ImplementGpsReceiver();
        var board = IPAddress.Parse("192.168.5.130");
        Assert.That(r.WorkInputAt(0, silent), Is.EqualTo(ImplementWorkInput.Unknown), "nothing heard yet");

        // no antenna on the bench: the board's sentences carry no position
        r.Take(NoPosition("W1"), 1000, board);
        Assert.Multiple(() =>
        {
            Assert.That(r.TryTake(out _, out _), Is.False, "no fix to draw or write");
            Assert.That(r.Refused, Is.EqualTo(1), "counted as not a position, as before");
            Assert.That(r.Sender, Is.EqualTo("192.168.5.130"), "the board is the one heard");
            Assert.That(r.WorkInputAt(1500, silent), Is.EqualTo(ImplementWorkInput.Closed));
            Assert.That(r.WorkInputAt(1000 + silent, silent), Is.EqualTo(ImplementWorkInput.Closed), "to the end of the 2 s");
            Assert.That(r.WorkInputAt(1000 + silent + 1, silent), Is.EqualTo(ImplementWorkInput.Unknown), "the board silent: not known");
        });
        r.Take(NoPosition("W0"), 1100, board);
        Assert.That(r.WorkInputAt(1150, silent), Is.EqualTo(ImplementWorkInput.Open));
        r.Take(NoPosition(null), 1200, board);
        Assert.That(r.WorkInputAt(1250, silent), Is.EqualTo(ImplementWorkInput.Unknown), "a firmware that does not send it");

        // with a position it is the same input, and the fix carries it too
        r.Take(Datagram("101530.40", work: "W1"), 1300, board);
        Assert.That(r.WorkInputAt(1350, silent), Is.EqualTo(ImplementWorkInput.Closed));
        Assert.That(r.TryTake(out var f, out _), Is.True);
        Assert.That(f.WorkInput, Is.EqualTo(ImplementWorkInput.Closed));
        // the same fix by a second link: taken once, its input the same
        r.Take(Datagram("101530.40", work: "W1"), 1303, board);
        Assert.That(r.Repeated, Is.EqualTo(1));
        Assert.That(r.WorkInputAt(1350, silent), Is.EqualTo(ImplementWorkInput.Closed));
        // the sky lost in the field: the sentences still come, with the receiver's time, and the input with them
        r.Take(NoPositionAt("101530.50", "W1"), 1400, board);
        r.Take(NoPositionAt("101530.60", "W0"), 1500, board);
        Assert.That(r.WorkInputAt(1550, silent), Is.EqualTo(ImplementWorkInput.Open));
    }

    [Test]
    public void A_copy_that_comes_late_by_a_second_link_does_not_change_the_WORK_input()
    {
        const long silent = ImplementWorkSwitch.SilentMs, hold = ImplementGpsReceiver.SenderHoldMs;
        using var r = new ImplementGpsReceiver();
        var board = IPAddress.Parse("192.168.5.130");
        static ImplementWorkInput Now(ImplementGpsReceiver r, long at) => r.WorkInputAt(at, silent);

        // the drill lowered at 10:15:31; its sentence of 10:15:30, lifted, comes again 1.6 s late by the Wi-Fi
        r.Take(Datagram("101530.00", work: "W0"), 1000, board);
        r.Take(Datagram("101531.00", "1111", "W1"), 2000, board);
        r.Take(Datagram("101530.00", work: "W0"), 2600, board);
        Assert.That(Now(r, 2650), Is.EqualTo(ImplementWorkInput.Closed), "what the drill does now, not a moment ago");
        // and late with no position in it (the receiver has its time, not its fix yet)
        r.Take(Encoding.ASCII.GetBytes(Checked("PAOGI,101530.50,,N,,W,0,0,,,,,,,,0,W0")), 2700, board);
        Assert.That(Now(r, 2750), Is.EqualTo(ImplementWorkInput.Closed));
        // the same sentence again is the same input; the next one is taken
        r.Take(Datagram("101531.00", "1111", "W1"), 2800, board);
        r.Take(Datagram("101531.10", "2222", "W0"), 2900, board);
        Assert.That(Now(r, 2950), Is.EqualTo(ImplementWorkInput.Open));
        // a sentence with no time just after one with a time: nothing to tell it by, so it is taken as a late copy
        r.Take(NoPosition("W1"), 3000, board);
        Assert.That(Now(r, 3050), Is.EqualTo(ImplementWorkInput.Open));

        // across midnight: 00:00:00.00 is after 23:59:59.90, and a copy of the one before is late
        r.Take(Datagram("235959.90", "3333", "W1"), 4000, board);
        r.Take(Datagram("000000.00", "4444", "W0"), 4100, board);
        r.Take(Datagram("235959.90", "3333", "W1"), 5700, board);
        Assert.That(Now(r, 5750), Is.EqualTo(ImplementWorkInput.Open));

        // more than 10 s back is not a copy (a receiver that set its clock): taken
        r.Take(Datagram("120000.00", "5555", "W1"), 6000, board);
        r.Take(Datagram("115900.00", "6666", "W0"), 6100, board);
        Assert.That(Now(r, 6150), Is.EqualTo(ImplementWorkInput.Open));

        // another board followed (the first silent for the hold): its own clock, not compared with the first's
        var other = IPAddress.Parse("192.168.5.131");
        long t = 6100 + hold + 100;
        r.Take(Datagram("115859.95", "7777", "W1"), t, other);
        Assert.That(r.Sender, Is.EqualTo("192.168.5.131"));
        Assert.That(Now(r, t + 50), Is.EqualTo(ImplementWorkInput.Closed));
    }

    [Test]
    public void A_sentence_with_no_time_is_not_taken_just_after_one_with_a_time_and_then_the_times_start_afresh()
    {
        const long silent = ImplementWorkSwitch.SilentMs, late = ImplementGpsReceiver.LateCopyMs;
        using var r = new ImplementGpsReceiver();
        var board = IPAddress.Parse("192.168.5.130");
        static ImplementWorkInput Now(ImplementGpsReceiver r, long at) => r.WorkInputAt(at, silent);

        // the board started with no sky: no time on its sentences, each taken as it comes
        r.Take(NoPosition("W0"), 0, board);
        r.Take(NoPosition("W1"), 500, board);
        Assert.That(Now(r, 550), Is.EqualTo(ImplementWorkInput.Closed), "the drill lowered");
        // the receiver has its time at 10:15:31; the drill still in work
        r.Take(NoPositionAt("101531.00", "W1"), 1000, board);
        r.Take(NoPositionAt("101531.10", "W1"), 1100, board);
        // the sentence of 0 ms, lifted, comes again 1.6 s late by the Wi-Fi: with no time on it, nothing but when it
        // came tells it from the sentences after it
        r.Take(NoPosition("W0"), 1600, board);
        Assert.That(Now(r, 1650), Is.EqualTo(ImplementWorkInput.Closed), "what the drill does now, not before the receiver had its time");

        // the receiver loses its time (started again): its sentences with none are not taken within the window, so the
        // input is not known once the last one taken is 2 s old (never in work), and they are taken after it
        r.Take(NoPosition("W0"), 1100 + late, board);
        Assert.That(Now(r, 1100 + late), Is.EqualTo(ImplementWorkInput.Unknown), "the safe side, for a second at most");
        long t = 1100 + late + 100;
        r.Take(NoPosition("W0"), t, board);
        Assert.That(Now(r, t + 50), Is.EqualTo(ImplementWorkInput.Open), "the drill lifted");
        // its time back a little behind the one it had (a clock set again): not compared with the time before the
        // sentences with none, so not taken for a late copy
        r.Take(NoPositionAt("101529.00", "W1"), t + 100, board);
        Assert.That(Now(r, t + 150), Is.EqualTo(ImplementWorkInput.Closed), "the drill lowered again");
        // and the copies of it that come late are told by their time again
        r.Take(NoPositionAt("101529.10", "W0"), t + 200, board);
        r.Take(NoPositionAt("101529.00", "W1"), t + 1800, board);
        Assert.That(Now(r, t + 1850), Is.EqualTo(ImplementWorkInput.Open));
    }

    [Test]
    public void A_board_with_no_position_never_hides_one_that_has_it_and_never_takes_its_place()
    {
        const long silent = ImplementWorkSwitch.SilentMs, hold = ImplementGpsReceiver.SenderHoldMs;
        using var r = new ImplementGpsReceiver();
        var bench = IPAddress.Parse("192.168.5.77");    // a second board left in the Implement role, no antenna on it
        var drill = IPAddress.Parse("192.168.5.130");
        r.Take(NoPosition("W1"), 0, bench);
        Assert.That(r.Sender, Is.EqualTo("192.168.5.77"), "alone, it is the one heard");
        Assert.That(r.WorkInputAt(10, silent), Is.EqualTo(ImplementWorkInput.Closed));

        // the drill's board, with its position: followed at once, not after the other's 5 s
        r.Take(Datagram("101530.40", work: "W0"), 50, drill);
        r.Take(NoPosition("W1"), 100, bench);
        Assert.Multiple(() =>
        {
            Assert.That(r.TryTake(out _, out _), Is.True, "the implement is drawn");
            Assert.That(r.Sender, Is.EqualTo("192.168.5.130"));
            Assert.That(r.WorkInputAt(150, silent), Is.EqualTo(ImplementWorkInput.Open), "the input is the followed board's, not the other's");
        });

        // the drill's receiver loses the sky for longer than the hold: its sentences keep it followed
        long t = 200;
        for (; t <= 200 + hold + 1000; t += 100)
        {
            r.Take(NoPosition("W1"), t, drill);
            r.Take(NoPosition("W0"), t + 5, bench);
        }
        Assert.That(r.Sender, Is.EqualTo("192.168.5.130"), "a sentence with no position never takes the place of a board that is heard");
        Assert.That(r.WorkInputAt(t, silent), Is.EqualTo(ImplementWorkInput.Closed));

        // a second sender WITH positions, while the one followed has given none for the hold: followed, as it always was
        var other = IPAddress.Parse("192.168.5.88");
        r.Take(Datagram("101545.00", "9999", "W0"), t, other);
        Assert.That(r.Sender, Is.EqualTo("192.168.5.88"));
        Assert.That(r.WorkInputAt(t + 10, silent), Is.EqualTo(ImplementWorkInput.Open));
        // and while that one gives positions, the first is the second sender: counted, not used
        r.Take(Datagram("101545.10", work: "W1"), t + 100, drill);
        Assert.That(r.FromOthers, Is.EqualTo(1));
        Assert.That(r.WorkInputAt(t + 110, silent), Is.EqualTo(ImplementWorkInput.Open));
    }

    [Test]
    public void More_fixes_a_second_than_any_receiver_sends_are_not_taken()
    {
        using var r = new ImplementGpsReceiver();
        // 200 different fixes inside one second
        for (int i = 0; i < 200; i++)
            r.Take(Datagram("1015" + (i / 100).ToString("00", CultureInfo.InvariantCulture) + "." + (i % 100).ToString("00", CultureInfo.InvariantCulture)), i * 4);
        int taken = 0;
        while (r.TryTake(out _, out _)) taken++;
        Assert.That(taken, Is.EqualTo(ImplementGpsReceiver.MaxPerSecond));
        Assert.That(r.Lost, Is.EqualTo(200 - ImplementGpsReceiver.MaxPerSecond));
        // the next second starts again
        r.Take(Datagram("101600.00"), 1000);
        Assert.That(r.TryTake(out _, out _), Is.True);
    }

    [Test]
    public void Fixes_the_app_never_takes_are_counted_as_lost_not_kept_for_ever()
    {
        using var r = new ImplementGpsReceiver();
        // 15 s at 10 a second with the host loop stopped
        for (int i = 0; i < 150; i++)
            r.Take(Datagram("10" + (15 + i / 600).ToString("00", CultureInfo.InvariantCulture) + (i / 10 % 60).ToString("00", CultureInfo.InvariantCulture) + "." + (i % 10 * 10).ToString("00", CultureInfo.InvariantCulture)), i * 100L);
        int taken = 0;
        while (r.TryTake(out _, out _)) taken++;
        Assert.That(taken, Is.EqualTo(100));
        Assert.That(r.Lost, Is.EqualTo(50));
    }

    [Test]
    public void The_port_is_heard_on_the_loopback()
    {
        using var r = new ImplementGpsReceiver();
        if (!r.Start()) Assert.Ignore("UDP 9990 is in use on this machine: " + r.Error);
        byte sum = 0;
        const string body = "PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0";
        foreach (char c in body) sum ^= (byte)c;
        byte[] d = Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n");
        using var send = new System.Net.Sockets.UdpClient();
        ImplementGpsFix fix = default;
        bool got = false;
        for (int i = 0; i < 50 && !got; i++)
        {
            send.Send(d, d.Length, "127.0.0.1", ImplementGpsReceiver.Port);
            Thread.Sleep(20);
            got = r.TryTake(out fix, out _);
        }
        Assert.That(got, Is.True);
        Assert.That(fix.Heading, Is.EqualTo(123.4).Within(1e-9));
        Assert.That(r.Sender, Is.EqualTo("127.0.0.1"));
    }

    [Test]
    public void A_tow_between_tool_is_solved_by_the_carts_length_and_the_antennas_place_behind_its_hitch()
    {
        // the cart 2.0 m from the pin to its rear hitch, the antenna 1.3 m behind that hitch: 3.3 m behind the pin, as the
        // trailing tool's; the discs 0.55 m behind the hitch, where the model has them
        var tbt = Fitting with { BehindPin = 0.55, Trailed = false, TowBetween = true, TankToHitch = 2.0, AntennaBehindHitch = 1.3 };
        var s = ImplementGpsTracker.Solve(Implement(1000), Tractor(1000), true, 0, tbt, Plane);
        Assert.That(s.NoPose, Is.EqualTo(ImplementGpsNoPose.None));
        var p = s.Pose!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(p.AcrossM, Is.EqualTo(0).Within(1e-3));
            Assert.That(p.AlongM, Is.EqualTo(0).Within(1e-3));
            Assert.That(p.HitchAlongM, Is.EqualTo(0.55).Within(1e-3), "the cart's hitch 0.55 m ahead of the discs");
        });
        string[] cols = ImplementGpsLog.Header.Split(','), vals = ImplementGpsLog.Row(DateTime.UtcNow, s, tbt).Split(',');
        Assert.That(vals, Has.Length.EqualTo(cols.Length));
        string V(string name) => vals[Array.IndexOf(cols, name)];
        Assert.Multiple(() =>
        {
            Assert.That(V("tow_between"), Is.EqualTo("1"));
            Assert.That(V("tank_to_hitch"), Is.EqualTo("2.000"));
            Assert.That(V("antenna_behind_hitch"), Is.EqualTo("1.300"));
            Assert.That(V("hitch_n"), Is.Not.Empty);
            Assert.That(V("no_pose"), Is.Empty);
        });

        var notPlaced = ImplementGpsTracker.Solve(Implement(1000), Tractor(1000), true, 0, tbt with { AntennaBehindHitch = 0 }, Plane);
        Assert.That(ImplementGpsLog.NoPoseName(notPlaced.NoPose), Is.EqualTo("antenna_not_placed"));
        var apart = ImplementGpsTracker.Solve(Implement(1000), Tractor(1000), true, 0, tbt with { TankToHitch = 0.5 }, Plane);
        Assert.That(ImplementGpsLog.NoPoseName(apart.NoPose), Is.EqualTo("chain_apart"), "1.8 m of chain for 3.3 m");
    }

    // a CSV line's fields, a quoted one with its doubled quotes
    private static List<string> CsvFields(string line)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    [Test]
    public void The_file_measures_the_implement_against_its_pass_and_says_how_it_was_steered()
    {
        // the pass the implement works runs north half a metre west of the tractor's line (phase 10: impl_xte_cm)
        var pass = new List<AgOpenWeb.Models.Base.Vec3> { new(-0.5, -100, 0), new(-0.5, 400, 0) };
        var s = ImplementGpsTracker.Solve(Implement(1000, slideE: 0.12), Tractor(1000) with { ToolPass = pass }, true, 0, Fitting, Plane);
        Assert.That(s.Pose, Is.Not.Null);
        var trial = new ImplementTrialColumns("steering", 0.031, -0.044, "Puma+Drill", "Implement fix lost", "Toast: AutoSteer off, a \"quote\"");
        string[] cols = ImplementGpsLog.Header.Split(',');
        var vals = CsvFields(ImplementGpsLog.Row(DateTime.UtcNow, s, Fitting, trial));
        string V(string name) => vals[Array.IndexOf(cols, name)];
        double expected = (s.Pose!.Value.WorkE + 0.5) * 100;
        Assert.Multiple(() =>
        {
            Assert.That(vals, Has.Count.EqualTo(cols.Length));
            Assert.That(double.Parse(V("impl_xte_cm"), CultureInfo.InvariantCulture), Is.EqualTo(expected).Within(0.05),
                "the working point east (right) of the pass, driven north");
            Assert.That(expected, Is.GreaterThan(0));
            Assert.That(V("impl_steer"), Is.EqualTo("steering"));
            Assert.That(V("impl_steer_est_cm"), Is.EqualTo("3.1"));
            Assert.That(V("impl_steer_pred_cm"), Is.EqualTo("-4.4"));
            Assert.That(V("profiles"), Is.EqualTo("Puma+Drill"));
            Assert.That(V("autosteer_off"), Is.EqualTo("Implement fix lost"));
            Assert.That(V("told"), Is.EqualTo("Toast: AutoSteer off, a \"quote\""));
        });

        // no line: no measure; no trial columns given: all empty
        string[] bare = ImplementGpsLog.Row(DateTime.UtcNow, ImplementGpsTracker.Solve(Implement(1000), Tractor(1000), true, 0, Fitting, Plane), Fitting).Split(',');
        Assert.Multiple(() =>
        {
            Assert.That(bare, Has.Length.EqualTo(cols.Length));
            foreach (var c in new[] { "impl_xte_cm", "impl_steer", "impl_steer_est_cm", "impl_steer_pred_cm", "profiles", "autosteer_off", "told" })
                Assert.That(bare[Array.IndexOf(cols, c)], Is.Empty, c);
        });
    }
}
