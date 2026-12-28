// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// A trailed implement's largest angle to the tractor (<see cref="ToolConfig.TrailingMaxAngle"/>): where its drawbar
/// touches a rear tyre, the tyre pushes it round. On full lock the model went past it and drew a tester's drill
/// folded over the tractor (1 Dec 2026). Fork only.
/// </summary>
[TestFixture]
public class TrailedMaxAngleTests
{
    private const double Deg = Math.PI / 180;

    [Test]
    public void The_setting_is_0_for_no_limit_up_to_100_degrees_and_under_10_is_held_as_10()
    {
        var store = new ConfigurationStore();
        var t = store.Tool;
        Assert.That(t.TrailingMaxAngle, Is.EqualTo(0), "no limit by definition, as AgOpenGPS");
        Assert.That(RigGeometry.TrailedMaxAngle(t), Is.EqualTo(0));
        t.TrailingMaxAngle = 75; Assert.That(t.TrailingMaxAngle, Is.EqualTo(75));
        // Under 10° from a file (an edit is refused, below): the geometry holds the implement at 10°.
        t.TrailingMaxAngle = 5;
        Assert.That(RigGeometry.TrailedMaxAngle(t), Is.EqualTo(10 * Deg).Within(1e-12));
        // Over 100°, under 0 or no number: refused, the angle before kept (#1099's rule; it was held there before).
        t.TrailingMaxAngle = 60;
        using var sent = SettingSource.Command(store, "test");
        t.TrailingMaxAngle = 150; t.TrailingMaxAngle = -3; t.TrailingMaxAngle = double.NaN;
        Assert.That(t.TrailingMaxAngle, Is.EqualTo(60));
        Assert.That(sent.Refused, Has.Count.EqualTo(3));
    }

    [Test]
    public void A_value_typed_is_refused_under_10_degrees_and_over_100()
    {
        var store = new ConfigurationStore();
        Assert.Multiple(() =>
        {
            Assert.That(VehicleToolLimits.Check("tool.trailingMaxAngle", "0", store), Is.Null, "0 is no limit");
            Assert.That(VehicleToolLimits.Check("tool.trailingMaxAngle", "75", store), Is.Null);
            Assert.That(VehicleToolLimits.Check("tool.trailingMaxAngle", "5", store),
                Is.EqualTo("Largest angle to the tractor must be 0 (no limit) or 10 to 100°"));
            Assert.That(VehicleToolLimits.Check("tool.trailingMaxAngle", "120", store), Does.StartWith("Largest angle to the tractor must be 0 to 100°"));
            Assert.That(VehicleToolLimits.Check("tool.trailingMaxAngle", "-10", store), Is.Not.Null);
        });
    }

    [Test]
    public void The_heading_is_held_at_the_angle_either_side_and_across_north()
    {
        double max = 60 * Deg;
        Assert.Multiple(() =>
        {
            Assert.That(RigGeometry.HoldTrailedAngle(1.0, 0.5, max), Is.EqualTo(1.0), "within it: as it is");
            Assert.That(RigGeometry.HoldTrailedAngle(0.5 + 80 * Deg, 0.5, max), Is.EqualTo(0.5 + max).Within(1e-12), "to the right");
            Assert.That(RigGeometry.HoldTrailedAngle(3.0 - 80 * Deg, 3.0, max), Is.EqualTo(3.0 - max).Within(1e-12), "to the left");
            // The tractor heading 10° east of north, the implement 80° to its left: held 60° to the left, 310°.
            Assert.That(RigGeometry.HoldTrailedAngle(2 * Math.PI - 70 * Deg, 10 * Deg, max), Is.EqualTo(310 * Deg).Within(1e-12));
            // The tractor at 350°, the implement 80° to its right (70°): held at 50°, in 0..2π.
            Assert.That(RigGeometry.HoldTrailedAngle(70 * Deg, 350 * Deg, max), Is.EqualTo(50 * Deg).Within(1e-12));
            Assert.That(RigGeometry.HoldTrailedAngle(2.5, 0.2, 0), Is.EqualTo(2.5), "0 holds nothing");
        });
    }

    // The tester's drill on his tractor: the pin 1.70 m behind the rear axle, the wheels 4.15 m behind the pin; full
    // lock at 35° on a 2.7 m wheelbase turns the rear axle on 3.86 m.
    private static ToolGeometry Drill(double maxDeg) => new(ToolMount.Trailing, 3.0, 0, -1.70, 4.15, -1.6, 0, 2.6, maxDeg * Deg);

    private static List<Vec3> FullLockCircle()
    {
        double r = 2.7 / Math.Tan(35 * Deg);
        var path = new List<Vec3>();
        for (int i = 0; i < 40; i++) path.Add(new Vec3(0, i * 0.2, 0)); // straight north first
        double cy = 39 * 0.2;
        for (int i = 1; i <= 400; i++) // then right round the centre at (r, cy)
        {
            double a = i * 0.2 / r;
            path.Add(new Vec3(r - r * Math.Cos(a), cy + r * Math.Sin(a), a % (2 * Math.PI)));
        }
        return path;
    }

    private static double WorstAngle(ImplementSweptPathResult swept, IReadOnlyList<Vec3> path)
    {
        double worst = 0;
        for (int i = 40; i < path.Count - 1; i++)
        {
            // The model's tractor heading at a point: towards the next one.
            double h = Math.Atan2(path[i + 1].Easting - path[i].Easting, path[i + 1].Northing - path[i].Northing);
            worst = Math.Max(worst, Math.Abs(Math.IEEERemainder(swept.ToolCenter[i].Heading - h, 2 * Math.PI)));
        }
        return worst / Deg;
    }

    [Test]
    public void The_U_turn_model_holds_the_implement_where_the_map_does()
    {
        var path = FullLockCircle();
        double free = WorstAngle(ImplementSweptPath.Compute(path, Drill(0)), path);
        double held = WorstAngle(ImplementSweptPath.Compute(path, Drill(75)), path);
        Assert.Multiple(() =>
        {
            Assert.That(free, Is.GreaterThan(95), "on full lock the drill swings past the tyre");
            Assert.That(held, Is.EqualTo(75).Within(0.01), "held at the tyre");
        });
    }

    [Test]
    public void Under_its_largest_angle_the_U_turn_model_has_the_implement_where_it_has_it_with_none()
    {
        // Held only at the tyre: on the straight and in the turn until the free drill passes 75°, the same headings.
        var path = FullLockCircle();
        var free = ImplementSweptPath.Compute(path, Drill(0));
        var held = ImplementSweptPath.Compute(path, Drill(75));
        int passes = 0;
        while (passes < path.Count - 1 && Off(free.ToolCenter[passes].Heading, path, passes) <= 75) passes++;
        Assert.That(passes, Is.GreaterThan(45), "the free drill passes 75° in the turn, not on the straight");
        for (int i = 0; i < passes; i++)
            Assert.That(held.ToolCenter[i].Heading, Is.EqualTo(free.ToolCenter[i].Heading).Within(1e-12), $"step {i}");
        Assert.That(Off(held.ToolCenter[10].Heading, path, 10), Is.LessThan(1e-9), "straight behind on the straight");
    }

    // The angle between the implement and the tractor at a point of the path, degrees (the tractor towards the next point).
    private static double Off(double toolHeading, IReadOnlyList<Vec3> path, int i)
    {
        double h = Math.Atan2(path[i + 1].Easting - path[i].Easting, path[i + 1].Northing - path[i].Northing);
        return Math.Abs(Math.IEEERemainder(toolHeading - h, 2 * Math.PI)) / Deg;
    }

    [Test]
    public void The_angle_the_drill_settles_at_on_full_lock_is_the_one_the_model_reaches()
    {
        var path = FullLockCircle();
        var swept = ImplementSweptPath.Compute(path, Drill(0));
        double settled = Off(swept.ToolCenter[path.Count - 2].Heading, path, path.Count - 2);
        double r = 2.7 / Math.Tan(35 * Deg);
        Assert.That(TrailedOpenTurn.SteadyAngle(Drill(0), r) / Deg, Is.EqualTo(settled).Within(0.5));
        Assert.That(settled, Is.EqualTo(104).Within(1));
    }

    [Test]
    public void A_trailed_turn_opens_its_arc_where_the_drill_would_settle_past_its_largest_angle()
    {
        // A 4.3 m U-turn radius: the free drill's discs on it with the tractor on about 5.5 m, the drill at about 63°.
        const double radius = 4.3;
        double open = TrailedOpenTurn.OpenRadius(Drill(0), radius);
        double settles = TrailedOpenTurn.SteadyAngle(Drill(0), open) / Deg;
        double wider = TrailedOpenTurn.OpenRadius(Drill(settles - 5), radius);
        Assert.Multiple(() =>
        {
            Assert.That(open, Is.EqualTo(5.5).Within(0.05));
            Assert.That(settles, Is.EqualTo(63).Within(1));
            Assert.That(TrailedOpenTurn.OpenRadius(Drill(settles + 1), radius), Is.EqualTo(open), "a limit it does not reach changes nothing");
            Assert.That(wider, Is.GreaterThan(open + 0.25), "under it: a wider arc");
            Assert.That(TrailedOpenTurn.SteadyAngle(Drill(settles - 5), wider) / Deg, Is.EqualTo(settles - 5).Within(0.01),
                "the drill settles at its largest angle, the drawbar off the tyre");
            Assert.That(TrailedOpenTurn.OpenRadius(Drill(10), radius), Is.EqualTo(radius * TrailedOpenTurn.MaxOpenShare),
                "never wider than the most an arc is opened");
        });
    }

    [Test]
    public void The_stamp_of_the_rig_holds_the_angle()
    {
        var v = new VehicleConfig(); var t = new ToolConfig { IsToolTrailing = true, IsToolRearFixed = false };
        int before = RigGeometry.Stamp(v, t);
        t.TrailingMaxAngle = 75;
        Assert.That(RigGeometry.Stamp(v, t), Is.Not.EqualTo(before));
        Assert.That(RigGeometry.Geometry(v, t, 3).MaxAngle, Is.EqualTo(75 * Deg).Within(1e-12));
    }
}
