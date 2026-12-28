// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Models.Tests;

/// <summary>The fork's extras that the Fork Extras page switches off, and how the choice is saved (fork only).</summary>
[TestFixture]
public class ForkExtrasTests
{
    [Test]
    public void Every_extra_is_on_the_page_once_with_a_key_of_its_own()
    {
        var bits = Enum.GetValues<ForkExtra>().Where(x => x != ForkExtra.None).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(ForkExtras.All.Select(x => x.Extra), Is.EquivalentTo(bits), "one row per extra");
            Assert.That(ForkExtras.All.Select(x => x.Key), Is.Unique);
            Assert.That(bits.All(b => ((uint)b & ((uint)b - 1)) == 0), Is.True, "one bit each");
        });
    }

    [Test]
    public void The_extras_the_official_app_took_have_no_switch_and_their_saved_keys_are_left_out()
    {
        // The background behind the light bar's number and the Android app's full screen button: official since #1107 and
        // #1110 (20 Dec 2026), always on there, so their switches went at that sync. A settings file that named them off
        // reads as nothing switched off.
        Assert.Multiple(() =>
        {
            Assert.That(ForkExtras.Find("xteBackground"), Is.Null);
            Assert.That(ForkExtras.Find("androidBars"), Is.Null);
            Assert.That(ForkExtras.FromKeys(new[] { "xteBackground", "androidBars" }), Is.EqualTo(ForkExtra.None));
            Assert.That(Enum.GetValues<ForkExtra>().Select(x => (uint)x), Does.Not.Contain(536870912u).And.Not.Contain(1073741824u),
                "their bits are free");
        });
    }

    [Test]
    public void Every_extra_is_on_by_default_but_the_diagnostics_line_the_XTE_filter_the_Steer_Response_colours_and_the_day_logs()
    {
        var c = new ForkExtrasConfig();
        Assert.Multiple(() =>
        {
            Assert.That(ForkExtras.OffByDefault, Is.EqualTo(ForkExtra.DiagnosticsLine | ForkExtra.XteDisplayFilter | ForkExtra.SteerResponseColours
                    | ForkExtra.DayLogs),
                "the official app shows the line only with its marker file, the real distance on the light bar and the slider alone, and keeps "
                + "5 minutes of GPS positions; its U-turns are the search planner's, as here");
            Assert.That(c.Off, Is.EqualTo(ForkExtras.OffByDefault));
            foreach (var x in ForkExtras.All) Assert.That(c.IsOn(x.Extra), Is.EqualTo(!x.OffByDefault), x.Key);
            Assert.That(new AppSettings().ForkExtrasOff, Is.Empty);
            Assert.That(new AppSettings().ForkExtrasOn, Is.Empty);
            Assert.That(ForkExtras.FromSaved(new AppSettings().ForkExtrasOff, new AppSettings().ForkExtrasOn), Is.EqualTo(ForkExtras.OffByDefault),
                "a new settings file");
        });
    }

    [Test]
    public void A_settings_file_names_only_what_was_switched_away_from_its_default()
    {
        // Speeds in kph (on by default, switched off) and the diagnostics line shown (off by default, switched on); the
        // XTE filter, the Steer Response colours and the day logs left off, as by default.
        var off = ForkExtra.KmPerHour | ForkExtra.XteDisplayFilter | ForkExtra.SteerResponseColours | ForkExtra.DayLogs;
        Assert.Multiple(() =>
        {
            Assert.That(ForkExtras.ToSavedOff(off), Is.EqualTo(new[] { "kmh" }));
            Assert.That(ForkExtras.ToSavedOn(off), Is.EqualTo(new[] { "diagLine" }));
            Assert.That(ForkExtras.FromSaved(new[] { "kmh" }, new[] { "diagLine" }), Is.EqualTo(off));
            Assert.That(ForkExtras.ToSavedOff(off | ForkExtra.UTurnPlanner | ForkExtra.DiagnosticsLine),
                Is.EqualTo(new[] { "uTurnPlanner", "kmh" }), "the planner switched off too, in the page's order");
            // As by default: nothing named either way.
            Assert.That(ForkExtras.ToSavedOff(ForkExtras.OffByDefault), Is.Empty);
            Assert.That(ForkExtras.ToSavedOn(ForkExtras.OffByDefault), Is.Empty);
            // A settings file from before the diagnostics line and the XTE filter had a switch: they are off, as the
            // official app is.
            Assert.That(ForkExtras.FromSaved(new[] { "rate" }, null),
                Is.EqualTo(ForkExtra.RateBySectionsOn | ForkExtra.DiagnosticsLine | ForkExtra.XteDisplayFilter | ForkExtra.SteerResponseColours
                    | ForkExtra.DayLogs));
            // One from before the day logs were off by definition, which did not name them: off now, as a new one
            // (Renato, 19 Dec 2026: the operator's choice). One that named them off keeps them off.
            Assert.That(ForkExtras.FromSaved(null, null) & ForkExtra.DayLogs, Is.EqualTo(ForkExtra.DayLogs));
            Assert.That(ForkExtras.FromSaved(new[] { "dayLogs" }, null) & ForkExtra.DayLogs, Is.EqualTo(ForkExtra.DayLogs));
            Assert.That(ForkExtras.FromSaved(null, new[] { "dayLogs" }) & ForkExtra.DayLogs, Is.EqualTo(ForkExtra.None), "switched on");
            // All switched on, in the page's order.
            Assert.That(ForkExtras.ToSavedOn(ForkExtra.None), Is.EqualTo(new[] { "steerResponseColours", "xteFilter", "dayLogs", "diagLine" }));
            // One from when the planner was off by default: on now, whether it named the planner on or not (the fork
            // follows the official app, Renato 12 Dec 2026).
            Assert.That(ForkExtras.FromSaved(null, new[] { "uTurnPlanner" }), Is.EqualTo(ForkExtras.OffByDefault));
            Assert.That(ForkExtras.FromSaved(null, null), Is.EqualTo(ForkExtras.OffByDefault));
            // An extra off by default named off, or one on by default named on, is as by default.
            Assert.That(ForkExtras.FromSaved(new[] { "diagLine" }, new[] { "kmh" }), Is.EqualTo(ForkExtras.OffByDefault));
        });
    }

    [Test]
    public void Only_the_extras_switched_off_are_saved_by_key_and_read_back()
    {
        var off = ForkExtra.KmPerHour | ForkExtra.WebCards;
        var keys = ForkExtras.ToKeys(off);
        Assert.That(keys, Is.EqualTo(new[] { "kmh", "webCards" }));
        Assert.That(ForkExtras.FromKeys(keys), Is.EqualTo(off));
    }

    [Test]
    public void A_saved_key_no_extra_has_is_left_out()
    {
        // An extra taken out later (official took it): its key in an old settings file switches nothing off.
        Assert.That(ForkExtras.FromKeys(new[] { "rate", "gone", "" }), Is.EqualTo(ForkExtra.RateBySectionsOn));
        Assert.That(ForkExtras.FromKeys(null), Is.EqualTo(ForkExtra.None));
    }

    [Test]
    public void The_official_switched_features_are_the_same_bits()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ForkExtras.FeaturesOff(ForkExtra.VirtualTerminal), Is.EqualTo(SwitchedFeature.VirtualTerminal));
            Assert.That(ForkExtras.FeaturesOff(ForkExtra.WebCards), Is.EqualTo(SwitchedFeature.WebCards));
            Assert.That(ForkExtras.FeaturesOff(ForkExtra.AgShare), Is.EqualTo(SwitchedFeature.AgShare));
            Assert.That(ForkExtras.FeaturesOff(ForkExtra.KmPerHour | ForkExtra.RateBySectionsOn), Is.EqualTo(SwitchedFeature.None));
        });
    }

    [Test]
    public void The_log_and_the_bug_report_name_the_extras_switched_away_from_their_default()
    {
        Assert.That(ForkExtras.Describe(ForkExtras.OffByDefault), Is.EqualTo("as by default"));
        Assert.That(ForkExtras.Describe(ForkExtra.GoAroundSlowDownWarning | ForkExtra.FieldCardBesideButtons | ForkExtras.OffByDefault),
            Is.EqualTo("off: Slow down before a Go around bend, Field card beside the buttons"), "in the page's order");
        Assert.That(ForkExtras.Describe(ForkExtra.KmPerHour | ForkExtra.XteDisplayFilter | ForkExtra.SteerResponseColours | ForkExtra.DayLogs),
            Is.EqualTo("off: Speeds in km/h; on: Diagnostics line (FPS, LINK, CTRL)"));
        Assert.That(ForkExtras.Describe(ForkExtra.UTurnPlanner | ForkExtras.OffByDefault),
            Is.EqualTo("off: U-turns by the search planner"));
        Assert.That(ForkExtras.Describe(ForkExtra.None),
            Is.EqualTo("on: Colours on the Steer Response slider, XTE display filter, Whole day's logs kept, and sent with a report to Renato, "
                + "Diagnostics line (FPS, LINK, CTRL)"));
    }

    [Test]
    public void The_field_tools_commands_are_not_taken_with_their_extra_off()
    {
        foreach (var cmd in new[] { "field.move", "headland.alongPasses", "area.select" })
        {
            Assert.That(ForkExtras.OwnerOf(cmd), Is.EqualTo(ForkExtra.FieldTools), cmd);
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.None), Is.True, cmd + ", on");
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.FieldTools), Is.False, cmd + ", off");
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.Obstacles), Is.True, cmd + ", another extra off");
        }
        // Clearing an area, the field's own headland widths and the offset itself are still taken.
        foreach (var cmd in new[] { "area.clear", "headland.setOffset", "headland.setSides", "offset.set", "track.select" })
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.FieldTools | ForkExtra.Obstacles | ForkExtra.UTurnExtras), Is.True, cmd);
    }

    [Test]
    public void The_obstacle_tools_and_the_forks_choices_are_not_taken_with_their_extra_off_and_the_official_ones_are()
    {
        // The obstacle list's commands carry the official choices too (Sourcery on #424): with the extra off a stale
        // page could still make an obstacle Go around or Low, or round, move or draw one with the hidden tools.
        var forks = new (string Cmd, string Arg)[]
        {
            ("boundary.atObstacle", "3:goRound"), ("boundary.atObstacleAll", "goRound"), ("boundary.level", "2:low"),
            ("boundary.circle.add", "1,2,3"), ("boundary.circle.diameter", "1:4"), ("boundary.circle.diameterAll", "4"),
            ("boundary.circle.move", "1:5,6"), ("boundary.circle.round", "1"), ("boundary.circle.roundAll", ""),
            ("boundary.obstacle.fromMapPoints", "0,0;10,0;10,10"),
        };
        foreach (var (cmd, arg) in forks)
        {
            Assert.That(ForkExtras.OwnerOf(cmd, arg), Is.EqualTo(ForkExtra.Obstacles), cmd + "|" + arg);
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.None, arg), Is.True, cmd + "|" + arg + ", on");
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.Obstacles, arg), Is.False, cmd + "|" + arg + ", off");
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.FieldTools, arg), Is.True, cmd + "|" + arg + ", another extra off");
        }
        // U-turn, drive through, hard, soft, deleting and driving round an obstacle are the official app's.
        var officials = new (string Cmd, string Arg)[]
        {
            ("boundary.atObstacle", "3:turn"), ("boundary.atObstacle", "3:driveThrough"), ("boundary.atObstacleAll", "turn"),
            ("boundary.atObstacleAll", "driveThrough"), ("boundary.level", "2:hard"), ("boundary.level", "2:soft"),
            ("boundary.deleteObstacles", "4:1,2"), ("boundary.driveAroundInner", ""), ("boundary.select", "1"),
        };
        foreach (var (cmd, arg) in officials)
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.Obstacles, arg), Is.True, cmd + "|" + arg);
    }

    [Test]
    public void The_steering_tests_are_not_started_with_their_extra_off_and_can_still_be_stopped()
    {
        foreach (var cmd in new[] { "linetune.start", "linetune.accept", "sim.driveSteering" })
        {
            Assert.That(ForkExtras.OwnerOf(cmd), Is.EqualTo(ForkExtra.SteerTests), cmd);
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.SteerTests), Is.False, cmd);
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.FieldTools), Is.True, cmd + ", another extra off");
        }
        foreach (var cmd in new[] { "linetune.stop", "linetune.discard", "sim.toggle10x", "wizard.next" })
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.SteerTests), Is.True, cmd);
    }

    [Test]
    public void A_report_goes_to_Renatos_service_with_the_bug_report_extra_on_or_off()
    {   // The official maintainers' service takes reports only from builds of the official repository (Chris,
        // 17 Dec 2026), so with the extra off Send Report still goes to Renato's version's own service: no report
        // command belongs to the extra (the host refuses the official one itself, BugReportRemote.NotForOfficial).
        foreach (var cmd in new[] { "app.bugReport", "app.bugReport.send", "app.bugReport.sendFork" })
        {
            Assert.That(ForkExtras.OwnerOf(cmd), Is.EqualTo(ForkExtra.None), cmd);
            Assert.That(ForkExtras.Takes(cmd, ForkExtra.BugReport), Is.True, cmd);
        }
    }

    [Test]
    public void Only_the_U_turn_planner_and_the_virtual_terminal_wait_for_the_next_start()
    {
        Assert.That(ForkExtras.All.Where(x => x.AtNextStart).Select(x => x.Extra),
            Is.EqualTo(new[] { ForkExtra.UTurnPlanner, ForkExtra.VirtualTerminal }));
    }

    [TestCase(false, null, true, TestName = "On, nothing set: the planner, as official")]
    [TestCase(true, null, false, TestName = "Switched off on the page: the method before it")]
    [TestCase(false, "oldturn", false, TestName = "AGOPENWEB_FEATURES=oldturn: the method before it, the page's switch on")]
    [TestCase(false, "vt, OldTurn", false, TestName = "AGOPENWEB_FEATURES names oldturn among others, any case")]
    [TestCase(false, "all", true, TestName = "AGOPENWEB_FEATURES=all leaves the planner on, as official")]
    [TestCase(false, "planner", true, TestName = "AGOPENWEB_FEATURES=planner is a name no longer read, as official")]
    [TestCase(true, "planner", false, TestName = "AGOPENWEB_FEATURES=planner does not turn it on any more")]
    public void The_planner_runs_with_its_extra_on_and_no_oldturn_in_AGOPENWEB_FEATURES(bool extraOff, string? features, bool runs)
    {
        var off = ForkExtras.OffByDefault | (extraOff ? ForkExtra.UTurnPlanner : ForkExtra.None);
        Assert.That(ForkExtras.PlannerAtStart(off, features), Is.EqualTo(runs));
    }

    [Test]
    public void The_extras_that_change_the_steering_are_switched_only_with_AutoSteer_off()
    {
        Assert.That(ForkExtras.All.Where(x => x.OnlyWithAutoSteerOff).Select(x => x.Extra),
            Is.EquivalentTo(new[] { ForkExtra.FrontImplementBends, ForkExtra.SideStepBesideHardFence, ForkExtra.Obstacles,
                ForkExtra.UTurnExtras, ForkExtra.SteerTests, ForkExtra.SteerTrim }));
    }

    [Test]
    public void Only_the_simulators_time_lapse_is_switched_only_with_the_10x_off()
    {
        Assert.That(ForkExtras.All.Where(x => x.OnlyWithSimulator10xOff).Select(x => x.Extra),
            Is.EqualTo(new[] { ForkExtra.SimulatorTimeLapse }));
    }
}
