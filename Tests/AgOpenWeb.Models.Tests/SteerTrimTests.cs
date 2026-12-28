// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// Each implement's own steer angle in work (fork only): the rule that says how much of it is added now. A tester's no-till
/// drill needed 1.4° in work and 0.15° lifted (Monte, 9 Dec 2026), and its work sensor dropped to lifted for a tenth of a
/// second five times in a few seconds at 5.5 km/h.
/// </summary>
public class SteerTrimTests
{
    private const double Dt = 0.1; // the service's 10 Hz step

    private static void Run(SteerTrim rule, double seconds, bool splits, bool inWork, double setting, bool heard = true)
    {
        for (double t = 0; t < seconds - 1e-9; t += Dt) rule.Step(splits, inWork, setting, Dt, heard);
    }

    [Test]
    public void In_work_the_angle_comes_in_after_the_hold_at_one_degree_a_second_and_goes_out_the_same_way()
    {
        var rule = new SteerTrim();
        Run(rule, 10, splits: true, inWork: false, setting: 1.4);
        Assert.That(rule.AppliedDeg, Is.EqualTo(0));
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Lifted));

        Run(rule, 0.4, true, true, 1.4);
        Assert.That(rule.InWork, Is.False, "not before the hold");
        Assert.That(rule.AppliedDeg, Is.EqualTo(0));
        Run(rule, 0.1, true, true, 1.4);
        Assert.That(rule.InWork, Is.True, "after half a second");
        Run(rule, 1.0, true, true, 1.4);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.0).Within(0.11), "one degree a second");
        Run(rule, 1.0, true, true, 1.4);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.4).Within(1e-9), "held at the setting");

        Run(rule, 0.5, true, false, 1.4);
        Assert.That(rule.InWork, Is.False);
        Run(rule, 2.0, true, false, 1.4);
        Assert.That(rule.AppliedDeg, Is.EqualTo(0).Within(1e-9));
    }

    [Test]
    public void Short_drops_of_the_work_sensor_change_nothing()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 1.4);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.4).Within(1e-9));
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork));

        for (int i = 0; i < 5; i++)
        {
            Run(rule, 0.1, true, false, 1.4); // the sensor drops to lifted for a tenth of a second
            Run(rule, 1.5, true, true, 1.4);
        }
        Assert.That(rule.InWork, Is.True);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.4).Within(1e-9), "the angle never moved");
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork), "nor did Smart WAS's state");
    }

    [Test]
    public void A_reading_just_after_a_change_is_neither_lifted_nor_in_work()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, false, 1.4);
        Run(rule, 0.5, true, true, 1.4);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling));
        Run(rule, SteerTrim.SettleSeconds - 0.2, true, true, 1.4);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling));
        Run(rule, 0.3, true, true, 1.4);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork));
    }

    [Test]
    public void Not_told_apart_eases_the_angle_out_and_tells_Smart_WAS_so()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 2);
        Assert.That(rule.AppliedDeg, Is.EqualTo(2).Within(1e-9));

        rule.Step(splits: false, inWorkInput: true, settingDeg: 2, dtSeconds: Dt);
        Assert.That(rule.InWork, Is.False, "at once");
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.9).Within(1e-9), "eased, not dropped");
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling), "the wheels still moving: no reading (Sourcery on fork #662)");
        Run(rule, 3, false, true, 2);
        Assert.That(rule.AppliedDeg, Is.EqualTo(0));
        Assert.That(rule.Work, Is.EqualTo(SteerWork.NotSplit));
    }

    [Test]
    public void While_the_work_switch_says_the_other_thing_and_is_held_a_reading_is_neither()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 1.4);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork));
        Run(rule, 0.3, true, false, 1.4); // being lifted: not yet after the hold
        Assert.That(rule.InWork, Is.True);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling), "not the state before it (Sourcery on fork #662)");
        Run(rule, 0.1, true, true, 1.4); // a drop, gone
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork));
    }

    [Test]
    public void While_the_angle_added_moves_to_another_setting_a_reading_is_neither()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 1.4);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork));
        Run(rule, 0.2, true, true, 1.0);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.2).Within(1e-9));
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling));
        Run(rule, 0.3, true, true, 1.0);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1.0), "put on the setting exactly");
        Assert.That(rule.Work, Is.EqualTo(SteerWork.InWork));
    }

    [Test]
    public void A_work_switch_not_heard_is_not_in_work_and_no_reading_is_either_until_heard_and_settled_again()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 1.4);
        Run(rule, 0.5, true, true, 1.4, heard: false); // its module or board silent, its last level in work
        Assert.That(rule.InWork, Is.False, "after the hold, as a change (Sourcery on fork #662)");
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling));
        Run(rule, 10, true, true, 1.4, heard: false);
        Assert.That(rule.AppliedDeg, Is.EqualTo(0), "eased out");
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling), "not lifted either: it may still be in work");

        Run(rule, 0.5, true, false, 1.4); // heard again, lifted
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Settling), "heard again settles as a change does");
        Run(rule, SteerTrim.SettleSeconds, true, false, 1.4);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.Lifted));
    }

    [Test]
    public void Reset_starts_from_nothing()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 1.4);
        rule.Reset();
        Assert.That(rule.AppliedDeg, Is.EqualTo(0));
        Assert.That(rule.InWork, Is.False);
        Assert.That(rule.Work, Is.EqualTo(SteerWork.NotSplit));
    }

    [Test]
    public void A_host_loop_held_up_moves_the_angle_no_more_than_half_a_second_does()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 0);
        rule.Step(true, true, 3, 30); // 30 s held up, the setting changed meanwhile
        Assert.That(rule.AppliedDeg, Is.EqualTo(SteerTrim.MaxStepSeconds * SteerTrim.RampDegPerSecond).Within(1e-9));
    }

    [Test]
    public void A_time_or_a_setting_that_is_no_number_moves_nothing()
    {
        var rule = new SteerTrim();
        Run(rule, 10, true, true, 1);
        rule.Step(true, true, 1, double.NaN);
        rule.Step(true, true, 1, -1);
        Assert.That(rule.AppliedDeg, Is.EqualTo(1).Within(1e-9));
        Run(rule, 2, true, true, double.NaN);
        Assert.That(rule.AppliedDeg, Is.EqualTo(0).Within(1e-9), "a setting that is no number is 0");
    }
}
