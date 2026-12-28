// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.Implement;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The heading a trailed implement's sections and painted area are given against the model's, followed fix by fix
/// (fork only; <see cref="ImplementSectionFollower"/>, by the rule of <see cref="ImplementSectionPlacement"/>). Fixes every
/// 0.1 m and 100 ms: 10 Hz at 3.6 km/h. Moved from the Models tests with the class (Sourcery on fork #654: state is a
/// service's, CONTRIBUTING.md).
/// </summary>
[TestFixture]
public class ImplementSectionFollowerTests
{
    private const double Step = 0.1;

    // Drives `metres`, a fix every 0.1 m and 100 ms from `startMs`, each with `diffDeg` measured (NaN: none); the time after.
    private static long Drive(ImplementSectionFollower p, double metres, double diffDeg, bool enabled, long startMs = 1000)
    {
        long t = startMs;
        int steps = (int)Math.Round(metres / Step);
        for (int i = 0; i < steps; i++)
        {
            t += 100;
            if (!double.IsNaN(diffDeg)) p.Take(diffDeg, t);
            p.Step(Step, enabled, t);
        }
        return t;
    }

    [Test]
    public void A_drill_measured_two_degrees_off_is_followed_at_once()
    {
        var p = new ImplementSectionFollower();
        Drive(p, 0.1, 2.0, enabled: true);
        Assert.Multiple(() =>
        {
            Assert.That(p.Following, Is.True);
            Assert.That(p.DiffDeg, Is.EqualTo(2.0).Within(1e-9), "the first fix: the 2 degrees whole, no easing");
        });
        Drive(p, 1, 2.0, enabled: true, startMs: 1500);
        Assert.That(p.DiffDeg, Is.EqualTo(2.0).Within(1e-9));
        Assert.That(p.MeasuredDeg, Is.EqualTo(2.0).Within(1e-9));
    }

    [Test]
    public void Standing_still_it_is_followed_all_the_same()
    {
        var p = new ImplementSectionFollower();
        for (long t = 1100; t < 5000; t += 100)
        {
            p.Take(3.0, t);
            p.Step(0, true, t);
        }
        Assert.Multiple(() =>
        {
            Assert.That(p.Following, Is.True);
            Assert.That(p.DiffDeg, Is.EqualTo(3.0), "the implement's own GPS is where it is, moving or not");
        });
    }

    [Test]
    public void One_fix_after_a_gap_is_followed_whole()
    {
        var p = new ImplementSectionFollower();
        p.Take(10, 1100);
        p.Step(25, true, 1100);
        Assert.That(p.DiffDeg, Is.EqualTo(10).Within(1e-9));
    }

    [Test]
    public void The_mean_of_the_fixes_between_two_steps_is_followed()
    {
        var p = new ImplementSectionFollower();
        p.Take(1.0, 1100);
        p.Take(2.0, 1150);
        p.Take(3.0, 1190);
        p.Step(Step, true, 1200);
        Assert.That(p.MeasuredDeg, Is.EqualTo(2.0).Within(1e-9));
    }

    [TestCase(15.5)]
    [TestCase(-20)]
    [TestCase(40)]
    public void A_measure_is_taken_whatever_its_size_there_is_no_limit_against_the_model(double diffDeg)
    {
        var p = new ImplementSectionFollower();
        Assert.That(p.Take(diffDeg, 1100), Is.True);
        p.Step(Step, true, 1100);
        Assert.Multiple(() =>
        {
            Assert.That(p.Following, Is.True);
            Assert.That(p.DiffDeg, Is.EqualTo(diffDeg).Within(1e-9));
        });
    }

    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void A_measure_that_is_no_number_is_not_taken(double diffDeg)
    {
        var p = new ImplementSectionFollower();
        Assert.That(p.Take(diffDeg, 1100), Is.False);
        p.Step(Step, true, 1100);
        Assert.Multiple(() =>
        {
            Assert.That(p.Following, Is.False);
            Assert.That(p.MeasuredDeg, Is.NaN);
            Assert.That(p.DiffDeg, Is.EqualTo(0));
        });
    }

    [Test]
    public void With_no_measure_for_a_second_it_goes_back_to_the_model_at_once()
    {
        var p = new ImplementSectionFollower();
        long t = Drive(p, 2, 2.0, enabled: true);
        Assert.That(p.DiffDeg, Is.EqualTo(2.0).Within(1e-9));

        // the implement's receiver drops out of RTK fixed: nothing taken, still followed for a second
        t = Drive(p, 0.9, double.NaN, enabled: true, startMs: t);
        Assert.That(p.Following, Is.True, "0.9 s after the last measure");
        Assert.That(p.DiffDeg, Is.EqualTo(2.0).Within(1e-9));
        t = Drive(p, 0.2, double.NaN, enabled: true, startMs: t);
        Assert.That(p.Following, Is.False, "1.1 s after the last measure");
        Assert.That(p.DiffDeg, Is.EqualTo(0), "the model's at once, no gentle move");
    }

    [Test]
    public void Switched_off_it_is_the_model_at_once()
    {
        var p = new ImplementSectionFollower();
        long t = Drive(p, 2, -2.4, enabled: true);
        Assert.That(p.DiffDeg, Is.EqualTo(-2.4).Within(1e-9));
        Drive(p, 0.1, -2.4, enabled: false, startMs: t);
        Assert.Multiple(() =>
        {
            Assert.That(p.Following, Is.False);
            Assert.That(p.DiffDeg, Is.EqualTo(0));
        });
    }

    [Test]
    public void A_fix_with_no_receiver_time_is_not_taken_and_follows_nothing()
    {
        var p = new ImplementSectionFollower();
        Assert.That(p.Take(2.0, -10), Is.False, "no time: not paired by the receiver's time");
        Drive(p, 1, 2.0, enabled: true);
        Assert.That(p.DiffDeg, Is.EqualTo(2.0).Within(1e-9), "followed before the fix with no time");
        p.Step(Step, true, -10);
        Assert.That(p.Following, Is.False, "a tractor fix with no time: no measure is fresh");
        Assert.That(p.DiffDeg, Is.EqualTo(0), "back to the model at once");
    }

    [Test]
    public void The_days_end_between_a_measure_and_the_next_fix_is_taken_across()
    {
        const long day = 24L * 3600 * 1000;
        var p = new ImplementSectionFollower();
        p.Take(2.0, day - 200);
        p.Step(Step, true, 300);   // 0.5 s later, past midnight
        Assert.That(p.Following, Is.True);
        p.Step(Step, true, 900);   // 1.1 s later
        Assert.That(p.Following, Is.False);
    }

    [Test]
    public void A_reset_is_the_model_at_once_with_every_measure_forgotten()
    {
        var p = new ImplementSectionFollower();
        Drive(p, 2, 2.0, enabled: true);
        p.Take(2.0, 3100);
        p.Reset();
        p.Step(Step, true, 3200);
        Assert.Multiple(() =>
        {
            Assert.That(p.DiffDeg, Is.EqualTo(0));
            Assert.That(p.Following, Is.False);
            Assert.That(p.MeasuredDeg, Is.NaN);
        });
    }

    // Sourcery on fork #654: a fix that came late was taken after a newer one and made the measure older, and its GPS
    // stopped being followed with a measure of the last second there.
    [Test]
    public void A_fix_that_came_late_does_not_make_the_measure_older()
    {
        var p = new ImplementSectionFollower();
        p.Take(1.0, 10_000);
        p.Take(1.0, 9_400);   // heard late, after the newer one
        p.Step(0.1, enabled: true, 10_900);
        Assert.That(p.Following, Is.True, "the newest measure is 0.9 s old");
        p.Step(0.1, enabled: true, 11_100);
        Assert.That(p.Following, Is.False, "1.1 s");
    }

    // Sourcery on fork #654: a copy of a fix by a second link, more than a second late, was taken as the receiver's clock
    // set back and made the measure that old: the implement's GPS was let go with a measure of the last tenth of a second.
    [Test]
    public void A_copy_more_than_a_second_late_is_not_taken_and_the_implement_is_still_followed()
    {
        var p = new ImplementSectionFollower();
        p.Take(1.0, 10_000);
        p.Step(0.1, enabled: true, 10_000);
        p.Take(1.0, 10_100);
        p.Step(0.1, enabled: true, 10_100);
        Assert.That(p.Take(5.0, 8_500), Is.False, "a copy 1.6 s late, after the newer fixes");
        p.Step(0.1, enabled: true, 10_200);
        Assert.Multiple(() =>
        {
            Assert.That(p.Following, Is.True, "the measure of 10.1 s is 0.1 s old");
            Assert.That(p.MeasuredDeg, Is.EqualTo(1.0), "and the late copy is not in it");
        });
    }

    [Test]
    public void A_receivers_clock_set_back_is_followed_again_from_its_next_fix()
    {
        var p = new ImplementSectionFollower();
        p.Take(1.0, 60_000);
        p.Step(0.1, enabled: true, 60_000);
        Assert.That(p.Following, Is.True);
        Assert.That(p.Take(1.0, 50_000), Is.False, "ten seconds back: told by the tractor's fix, not by this one");
        p.Step(0.1, enabled: true, 50_000);   // the tractor's own fix ten seconds back: its clock was set back
        Assert.That(p.Following, Is.False, "one fix");
        Assert.That(p.Take(1.0, 50_100), Is.True);
        p.Step(0.1, enabled: true, 50_100);
        Assert.That(p.Following, Is.True);
    }

    // Sourcery on fork #654 (its tenth review): a fix heard twice (a copy by a second network link) within the second the
    // receiver's own check of the fix before it does not reach was taken twice, and weighed twice in the mean.
    [Test]
    public void A_copy_of_a_fix_taken_is_not_counted_again_in_the_mean()
    {
        var p = new ImplementSectionFollower();
        Assert.That(p.Take(1.0, 1100), Is.True);
        Assert.That(p.Take(3.0, 1200), Is.True);
        Assert.That(p.Take(3.0, 1200), Is.True, "the same instant again: in the measure already");
        p.Step(0.1, enabled: true, 1200);
        Assert.That(p.MeasuredDeg, Is.EqualTo(2.0).Within(1e-9), "each instant once: (1 + 3) / 2, not (1 + 3 + 3) / 3");

        // the copy of a fix stepped before, come late within the second
        Assert.That(p.Take(5.0, 1300), Is.True);
        Assert.That(p.Take(1.0, 1100), Is.True, "the fix of 1.1 s again");
        p.Step(0.1, enabled: true, 1300);
        Assert.That(p.MeasuredDeg, Is.EqualTo(5.0).Within(1e-9), "not in this measure either");
    }

    // The instants taken are forgotten with a receiver's clock set back: its fixes from then on are new, whatever their time.
    [Test]
    public void After_a_receivers_clock_set_back_a_fix_at_a_time_taken_before_is_a_new_one()
    {
        var p = new ImplementSectionFollower();
        p.Take(2.0, 60_000);
        p.Step(0.1, enabled: true, 60_000);
        p.Step(0.1, enabled: true, 58_000);   // the tractor's fix two seconds back: its clock was set back
        for (long t = 58_100; t < 60_000; t += 100)
        {
            p.Take(2.0, t);
            p.Step(0.1, enabled: true, t);
        }
        Assert.That(p.Take(4.0, 60_000), Is.True);
        p.Step(0.1, enabled: true, 60_000);
        Assert.That(p.MeasuredDeg, Is.EqualTo(4.0).Within(1e-9), "the clock's 60 s again is not a copy of the fix before it was set back");
    }

    [Test]
    public void Taken_says_whether_a_measure_waits_for_the_next_step()
    {
        var p = new ImplementSectionFollower();
        Assert.That(p.HasTaken, Is.False);
        p.Take(1.0, 1000);
        Assert.That(p.HasTaken, Is.True);
        p.Step(0.1, enabled: true, 1000);
        Assert.That(p.HasTaken, Is.False, "the step takes the mean and starts again");
    }
}
