// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Pipeline;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// With no U-turn planned or driven, an end of the implement heading out across a hard outer
/// boundary takes AutoSteer off (<see cref="HardFenceGuard"/>): AutoSteer joining a line in a
/// corner of the field swung an 8 m front boom 0.9 m over the fence. Driving along the fence,
/// back into the field or standing still is not heading out.
/// </summary>
[TestFixture]
public class HardFenceGuardTests
{
    // A fence 100 x 100 m round the origin; an 8 m implement (4 m either side of its centre).
    private static readonly BoundaryPolygon Fence = new()
    {
        Points = new[] { (-50.0, -50.0), (50.0, -50.0), (50.0, 50.0), (-50.0, 50.0) }
            .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
        IsHard = true,
    };

    private const double Reach = 4.0;
    private static double Rad(double deg) => deg * Math.PI / 180;

    [Test]
    public void An_end_going_out_across_the_fence_counts()
    {
        // Heading north-east at 45° near the east fence: the right end is 0.8 m inside it now and
        // 1.8 m out after 4 m of travel.
        double h = Rad(45);
        var centre = new Vec3(50 - 0.8 - Reach * Math.Cos(h), 0, h);
        double outBy = HardFenceGuard.HeadingOut(Fence, centre, h, Reach, 4.0);
        Assert.That(outBy, Is.EqualTo(4.0 * Math.Sin(h) - 0.8).Within(0.05));
    }

    [Test]
    public void Driving_along_the_fence_a_little_over_it_does_not_count()
    {
        // Heading north along the east fence with the right end 0.3 m over it (a fence drawn on a
        // photo is a little off the ground) or 0.7 m over it: no further out ahead.
        foreach (double over in new[] { 0.3, 0.7 })
        {
            var centre = new Vec3(50 + over - Reach, 0, 0);
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, Reach, 4.0), Is.EqualTo(0), $"{over} m over");
        }
    }

    [Test]
    public void Going_back_into_the_field_does_not_count()
    {
        // The right end 2 m outside the east fence, heading north-west back in.
        double h = Rad(-45);
        var centre = new Vec3(52 - Reach * Math.Cos(h), 0, h);
        Assert.That(HardFenceGuard.HeadingOut(Fence, centre, h, Reach, 4.0), Is.EqualTo(0));
    }

    [Test]
    public void Less_than_the_margin_out_does_not_count()
    {
        // Heading at 10° to the east fence, the right end just inside: 4 m on it is 0.4 m out.
        double h = Rad(10);
        var centre = new Vec3(50 - 0.3 - Reach * Math.Cos(h), 0, h);
        Assert.That(HardFenceGuard.HeadingOut(Fence, centre, h, Reach, 4.0), Is.EqualTo(0));
    }

    [Test]
    public void Standing_still_or_creeping_nothing_is_looked_at()
    {
        // Heading straight at the east fence with the right end on it: below walking pace the
        // look-ahead is shorter than MinLookAhead.
        double h = Rad(90);
        var centre = new Vec3(49.9, 0, h);
        Assert.That(HardFenceGuard.HeadingOut(Fence, centre, h, Reach, 0.5), Is.EqualTo(0));
        Assert.That(HardFenceGuard.HeadingOut(Fence, centre, h, Reach, 2.0), Is.GreaterThan(HardFenceGuard.Margin));
    }

    [Test]
    public void Far_inside_the_field_nothing_counts()
    {
        double h = Rad(90);
        Assert.That(HardFenceGuard.HeadingOut(Fence, new Vec3(0, 0, h), h, Reach, 10.0), Is.EqualTo(0));
    }

    // A round fence of 40 m radius round the origin.
    private static readonly BoundaryPolygon RoundFence = new()
    {
        Points = Enumerable.Range(0, 360)
            .Select(i => new BoundaryPoint(40 * Math.Sin(Rad(i)), 40 * Math.Cos(Rad(i)), 0)).ToList(),
        IsHard = true,
    };

    [Test]
    public void Round_a_bend_the_ends_follow_the_curve_steered()
    {
        // The first lap of a boundary curve, turning right round the field with the fence on the left:
        // the pivot heads north 35.6 m west of the centre, a front boom 4.5 m ahead, its left end 0.1 m
        // inside the fence. 4.4 m straight ahead (2 s at 8 km/h) that end is 0.7 m out, but the tractor
        // steering round the bend keeps it where it is (a tester's field: AutoSteer on the line was
        // taken off at a bend).
        double rp = Math.Sqrt(39.9 * 39.9 - 4.5 * 4.5) - Reach;
        var pivot = new Vec3(-rp, 0, 0);
        var centre = new Vec3(-rp, 4.5, 0);
        Assume.That(HardFenceGuard.HeadingOut(RoundFence, centre, 0, Reach, 4.4), Is.GreaterThan(HardFenceGuard.Margin),
            "straight ahead leaves the bend");
        Assert.That(HardFenceGuard.HeadingOut(RoundFence, centre, 0, Reach, 4.4, pivot, 1 / rp), Is.EqualTo(0));
    }

    [Test]
    public void Steering_out_across_the_fence_counts_before_the_heading_does()
    {
        // Heading north along the east fence, a front boom 4.5 m ahead with its right end 0.6 m inside
        // it, the tractor steering 15° right: straight ahead stays inside, the curve steered takes the
        // end 1.8 m out.
        const double wheelbase = 2.9;
        var pivot = new Vec3(50 - 0.6 - Reach, 0, 0);
        var centre = new Vec3(pivot.Easting, 4.5, 0);
        double k = HardFenceGuard.Curvature(15, wheelbase, 35);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, Reach, 4.4), Is.EqualTo(0));
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, Reach, 4.4, pivot, k), Is.EqualTo(1.8).Within(0.1));
            Assert.That(HardFenceGuard.HeadingOut(Fence, centre, 0, Reach, 4.4, pivot, -k), Is.EqualTo(0), "steering away");
        });
    }

    [Test]
    public void The_curvature_is_the_steer_angle_over_the_wheelbase()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.Curvature(15, 2.9, 35), Is.EqualTo(Math.Tan(Rad(15)) / 2.9).Within(1e-12));
            Assert.That(HardFenceGuard.Curvature(-15, 2.9, 35), Is.EqualTo(-Math.Tan(Rad(15)) / 2.9).Within(1e-12), "left");
            Assert.That(HardFenceGuard.Curvature(80, 2.9, 35), Is.EqualTo(Math.Tan(Rad(35)) / 2.9).Within(1e-12), "within the maximum");
            Assert.That(HardFenceGuard.Curvature(15, 0, 35), Is.EqualTo(0), "no wheelbase");
            Assert.That(HardFenceGuard.Curvature(double.NaN, 2.9, 35), Is.EqualTo(0));
        });
    }

    // A tree 2 m square, 10 m north of the origin.
    private static BoundaryPolygon Tree(double e0, double n0, double e1, double n1) => new()
    {
        Points = new[] { (e0, n0), (e1, n0), (e1, n1), (e0, n1) }
            .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
        IsHard = true,
    };

    [Test]
    public void A_tree_narrower_than_the_implement_between_its_ends_counts()
    {
        // The ends go by 3 m either side of it; the middle of the implement is 1 m in after 5 m.
        var tree = Tree(-1, 10, 1, 12);
        Assert.That(HardFenceGuard.HeadingIn(tree, new Vec3(0, 6, 0), 0, Reach, 5.0, default, 0), Is.EqualTo(1.0).Within(0.05));
    }

    [Test]
    public void An_obstacle_a_drill_held_slid_runs_into_counts()
    {
        // The tractor straight north from the origin, the drill 5 m behind a pin 1.7 m behind the rear axle and slid 10°
        // to the right about it: held so, its right end (3 m out) runs 0.6 m into the tree beside the way; pulled back in
        // line behind the pin on the way there, it only brushes it.
        var tree = Tree(3.2, 3, 8, 5);
        var drill = new ToolGeometry(ToolMount.Trailing, Width: 6, Offset: 0, AttachX: -1.7, TrailingHitchLength: 5,
            TrailingToolToPivotLength: 0, TankTrailingHitchLength: 0);
        double h = Rad(-10);
        var centre = new Vec3(-Math.Sin(h) * 5, -1.7 - Math.Cos(h) * 5, h);
        double In(double slide) => HardFenceGuard.HeadingIn(tree, centre, h, 3, 12, default,
            HardFenceGuard.Steering.Constant(0), new HardFenceGuard.Trail(drill, SlideRad: slide));
        Assert.Multiple(() =>
        {
            Assert.That(In(h), Is.EqualTo(0.62).Within(0.1), "held");
            Assert.That(In(0), Is.EqualTo(0), "taken to come back in line");
        });
    }

    [Test]
    public void Going_by_beside_an_obstacle_or_brushing_it_does_not_count()
    {
        var tree = Tree(-1, 10, 1, 12);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingIn(tree, new Vec3(6, 6, 0), 0, Reach, 5.0, default, 0), Is.EqualTo(0), "1 m beside it");
            // The right end 0.2 m inside its west edge: less than the margin.
            Assert.That(HardFenceGuard.HeadingIn(tree, new Vec3(-0.8 - Reach, 6, 0), 0, Reach, 5.0, default, 0), Is.EqualTo(0), "brushing it");
        });
    }

    [Test]
    public void Already_in_an_obstacle_and_going_no_further_in_does_not_count()
    {
        // The middle of the implement at the tree's centre, driving out of it.
        var tree = Tree(-1, 10, 1, 12);
        Assert.That(HardFenceGuard.HeadingIn(tree, new Vec3(0, 11, 0), 0, Reach, 5.0, default, 0), Is.EqualTo(0));
    }

    [Test]
    public void Creeping_no_obstacle_is_looked_at()
    {
        // The middle of the implement 0.2 m inside the tree's south edge: half a metre on it would be
        // 0.7 m in, and a metre on 1 m. Creeping (a look under MinLookAhead) nothing is looked at; a
        // look of a metre sees it (Sourcery on fork #291: from outside the tree half a metre reached
        // only its edge, and the test passed with the minimum taken out).
        var tree = Tree(-1, 10, 1, 12);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingIn(tree, new Vec3(0, 10.2, 0), 0, Reach, 0.5, default, 0), Is.EqualTo(0), "creeping");
            Assert.That(HardFenceGuard.HeadingIn(tree, new Vec3(0, 10.2, 0), 0, Reach, HardFenceGuard.MinLookAhead, default, 0),
                Is.GreaterThan(0.9), "a metre ahead");
        });
    }

    // A 6 m seed drill on a pin 1.7 m behind the rear axle, its working centre 4.15 m behind the pin.
    private static readonly HardFenceGuard.Trail Drill = new(new ToolGeometry(ToolMount.Trailing, Width: 6, Offset: 0,
        AttachX: -1.7, TrailingHitchLength: 4.15, TrailingToolToPivotLength: 0, TankTrailingHitchLength: 0));

    [Test]
    public void A_trailed_implement_is_pulled_along_the_curve_not_turned_with_the_tractor()
    {
        // The drill straight behind a tractor that turns hard right (a 6 m radius), 2 s at 8 km/h. It goes
        // on nearly straight for those metres and its right side runs into a tree beside the tractor's track.
        // Turned with the tractor, as a rear implement is, it swung left, away from the tree, and the tree
        // was not seen (Sourcery on fork #291).
        var tree = Tree(1.5, -2, 2.5, -1);
        var pivot = new Vec3(0, 0, 0);
        var centre = new Vec3(0, -1.7 - 4.15, 0);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingIn(tree, centre, 0, 3, 4.4, pivot, 1 / 6.0), Is.EqualTo(0), "turned with the tractor");
            Assert.That(HardFenceGuard.HeadingIn(tree, centre, 0, 3, 4.4, pivot, 1 / 6.0, Drill),
                Is.GreaterThan(HardFenceGuard.ObstacleMargin), "pulled behind it");
            Assert.That(HardFenceGuard.HeadingIn(tree, centre, 0, 3, 4.4, pivot, 0, Drill),
                Is.EqualTo(HardFenceGuard.HeadingIn(tree, centre, 0, 3, 4.4, pivot, 0)).Within(1e-9), "going straight, as before");
        });
    }

    [Test]
    public void A_trailed_implement_heading_out_across_the_fence_is_pulled_along_the_curve_too()
    {
        // The same drill and turn, with a bay of the fence where the tree was: its right end goes 0.8 m out
        // across the fence; turned with the tractor it stayed inside.
        var outer = new BoundaryPolygon
        {
            Points = new[] { (-50.0, -50.0), (50.0, -50.0), (50.0, -3.0), (2.2, -3.0), (2.2, -0.5), (50.0, -0.5), (50.0, 50.0), (-50.0, 50.0) }
                .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
            IsHard = true,
        };
        var pivot = new Vec3(0, 0, 0);
        var centre = new Vec3(0, -1.7 - 4.15, 0);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingOut(outer, centre, 0, 3, 4.4, pivot, 1 / 6.0), Is.EqualTo(0), "turned with the tractor");
            Assert.That(HardFenceGuard.HeadingOut(outer, centre, 0, 3, 4.4, pivot, 1 / 6.0, Drill),
                Is.GreaterThan(HardFenceGuard.Margin), "pulled behind it");
        });
    }

    [Test]
    public void Steering_into_an_obstacle_counts_and_steering_away_does_not()
    {
        // A tree half a metre right of the implement's right end and 3 m on: straight ahead the end
        // goes by it; turning right on a 10 m radius the end runs through its middle, 1 m in, after 7 m.
        var tree = Tree(4.5, 3, 6.5, 5);
        var pivot = new Vec3(0, 0, 0);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.HeadingIn(tree, pivot, 0, Reach, 8.0, pivot, 0), Is.EqualTo(0), "straight");
            Assert.That(HardFenceGuard.HeadingIn(tree, pivot, 0, Reach, 8.0, pivot, 0.1), Is.EqualTo(0.98).Within(0.05), "right");
            Assert.That(HardFenceGuard.HeadingIn(tree, pivot, 0, Reach, 8.0, pivot, -0.1), Is.EqualTo(0), "left");
        });
    }

    [Test]
    public void In_is_how_deep_the_implement_is_in_an_obstacle_now()
    {
        // A strip along the passes, its east edge 2 m inside the implement's left end.
        var strip = Tree(-10, 0, 2 - Reach, 40);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.In(strip, new Vec3(0, 20, 0), 0, Reach), Is.EqualTo(2.0).Within(0.05), "going along it");
            Assert.That(HardFenceGuard.In(strip, new Vec3(0, -3, 0), 0, Reach), Is.EqualTo(0), "short of it");
            Assert.That(HardFenceGuard.In(strip, new Vec3(2.5, 20, 0), 0, Reach), Is.EqualTo(0), "half a metre beside it");
            // Turned square to the strip, the implement lies along the passes and its end is out of it.
            Assert.That(HardFenceGuard.In(strip, new Vec3(0, 20, Math.PI / 2), Math.PI / 2, Reach), Is.EqualTo(0), "turned away");
        });
    }

    [Test]
    public void In_sees_a_tree_between_the_implements_ends()
    {
        var tree = Tree(-1, 10, 1, 12);
        Assert.That(HardFenceGuard.In(tree, new Vec3(0, 11, 0), 0, Reach), Is.EqualTo(1.0).Within(0.05));
    }

    // A hard strip 1 m across along the passes, between two points of the implement a metre apart:
    // looked at every metre, neither point was in it, and the implement went on over it with AutoSteer
    // on (Sourcery on fork #317). Its middle is 0.5 m in.

    [Test]
    public void In_sees_a_narrow_strip_between_two_points_a_metre_apart()
    {
        var strip = Tree(1, 0, 2, 40);
        Assert.That(HardFenceGuard.In(strip, new Vec3(0, 20, 0), 0, Reach), Is.EqualTo(0.5).Within(0.05));
    }

    [Test]
    public void A_narrow_strip_ahead_between_two_points_a_metre_apart_counts()
    {
        var strip = Tree(1, 10, 2, 40);
        Assert.That(HardFenceGuard.HeadingIn(strip, new Vec3(0, 6, 0), 0, Reach, 5.0, default, 0), Is.EqualTo(0.5).Within(0.05));
    }

    [Test]
    public void Any_part_of_an_obstacle_over_0_43_m_in_is_seen_wherever_it_lies_across_the_implement()
    {
        // A strip 0.86 m across, its middle 0.43 m in, moved across the implement a centimetre at a time.
        for (double e = -Reach; e <= Reach - 0.86; e += 0.01)
        {
            var strip = Tree(e, 0, e + 0.86, 40);
            Assert.That(HardFenceGuard.In(strip, new Vec3(0, 20, 0), 0, Reach), Is.GreaterThan(HardFenceGuard.ObstacleMargin),
                $"the strip from E {e:F2}");
        }
    }

    // How far the implement is over the fence now, for the check while a U-turn is driven (fork only).

    [Test]
    public void Over_is_how_far_the_implement_is_over_the_fence_now()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(0, 0, 0), 0, Reach), Is.EqualTo(0), "in the middle of the field");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(50 - Reach, 0, 0), 0, Reach), Is.EqualTo(0).Within(1e-9), "the right end on the fence");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(50 - Reach + 1.3, 0, 0), 0, Reach), Is.EqualTo(1.3).Within(1e-9), "1.3 m over");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(-50 + Reach - 0.6, 0, 0), 0, Reach), Is.EqualTo(0.6).Within(1e-9), "the left end over the west fence");
            // Square to the east fence near it, the implement lies along it, its ends inside.
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(49, 0, Rad(90)), Rad(90), Reach), Is.EqualTo(0), "turned along the fence");
            // Over a corner, the furthest point is the end past both fences.
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(51 - Reach, 51, 0), 0, Reach), Is.EqualTo(Math.Sqrt(2)).Within(1e-9), "over a corner");
        });
    }

    [Test]
    public void Over_sees_a_bay_of_the_fence_between_the_implements_ends()
    {
        // The north fence comes down in a bay 2 m wide to 1 m south of the implement's line, at its
        // middle; the implement's two ends are well inside the field.
        var bay = new BoundaryPolygon
        {
            Points = new[] { (-50.0, -50.0), (50.0, -50.0), (50.0, 50.0), (1.0, 50.0), (1.0, 9.0), (-1.0, 9.0), (-1.0, 50.0), (-50.0, 50.0) }
                .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
            IsHard = true,
        };
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.Over(bay, new Vec3(0, 10, 0), 0, Reach), Is.EqualTo(1.0).Within(1e-9), "its middle on a point looked at");
            Assert.That(HardFenceGuard.Over(bay, new Vec3(0.125, 10, 0), 0, Reach), Is.EqualTo(0.875).Within(1e-9), "its middle between two");
        });
    }

    [Test]
    public void Over_with_a_reach_that_is_no_number_or_under_0_is_the_centre_alone()
    {
        // The centre is measured, inside and outside: 0 for every such reach would pass the first two alone (Sourcery
        // on fork #686).
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(50 - 2, 0, 0), 0, double.NaN), Is.EqualTo(0), "NaN, the centre inside");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(50 - 2, 0, 0), 0, -3), Is.EqualTo(0), "below 0, the centre inside");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(50 + 2, 0, 0), 0, double.NaN), Is.EqualTo(2).Within(1e-9), "NaN, the centre 2 m over");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(50 + 2, 0, 0), 0, -3), Is.EqualTo(2).Within(1e-9), "below 0, the centre 2 m over");
        });
    }

    [TestCase(double.PositiveInfinity, TestName = "An infinite reach is no number")]
    [TestCase(HardFenceGuard.MostReach + 0.01, TestName = "A reach wider than any implement is no number")]
    [TestCase(1e12, TestName = "A reach whose points can't be counted is no number")]
    public void A_reach_wider_than_any_implement_is_no_number_not_a_plausible_distance(double reach)
    {
        // A reach of a billion kilometres ran its count of points over: two points were looked at and a plausible
        // distance came back that missed the fence between them (Sourcery on fork #686).
        var over = new double[HardFenceGuard.PointsAcross(reach)];
        HardFenceGuard.OverEach(Fence, new Vec3(51, 0, 0), 0, reach, over);
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.PointsAcross(reach), Is.EqualTo(2), "counted as none");
            Assert.That(over, Has.All.NaN, "every point no number");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(51, 0, 0), 0, reach), Is.NaN, "nor the furthest over");
        });
    }

    [Test]
    public void The_widest_implement_the_settings_take_is_measured()
    {
        // 64 sections of 50 m, half of it either side: 12 801 points, the right end 1 599 m over the east fence.
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.MostReach, Is.EqualTo(1600));
            Assert.That(FenceInTurnWatch.MostReach, Is.EqualTo(HardFenceGuard.MostReach), "the in-turn check's bound is the guard's");
            Assert.That(HardFenceGuard.PointsAcross(HardFenceGuard.MostReach), Is.EqualTo(12801));
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(49, 0, 0), 0, HardFenceGuard.MostReach), Is.EqualTo(1599).Within(1e-9));
        });
    }

    // A detailed fence: 2 000 corners round the origin, 280 to 320 m from it, every one a different distance.
    private static BoundaryPolygon Jagged(int corners = 2000)
    {
        var random = new Random(686);
        var points = new System.Collections.Generic.List<BoundaryPoint>();
        for (int i = 0; i < corners; i++)
        {
            double a = 2 * Math.PI * i / corners, r = 280 + 40 * random.NextDouble();
            points.Add(new BoundaryPoint(r * Math.Sin(a), r * Math.Cos(a), 0));
        }
        return new BoundaryPolygon { Points = points, IsHard = true };
    }

    // A fence that runs back and forth within 4 m of easting, so every edge is in one strip of its inside test's index
    // (5 m of easting): its west side straight from N 0 to N height at E 0, its east side zigzagging between E 3 and E 4.
    private static BoundaryPolygon Comb(int teeth, double height)
    {
        var points = new System.Collections.Generic.List<BoundaryPoint> { new(0, 0, 0) };
        for (int k = 0; k <= teeth; k++) points.Add(new BoundaryPoint(k % 2 == 0 ? 3 : 4, height * k / teeth, 0));
        points.Add(new BoundaryPoint(0, height, 0));
        return new BoundaryPolygon { Points = points, IsHard = true };
    }

    // The edges the inside tests of OverEach's points walk, together.
    private static long InsideEdges(BoundaryPolygon fence, Vec3 centre, double heading, double reach)
    {
        var outline = FenceOutline.Copy(fence.Points)!;
        int points = HardFenceGuard.PointsAcross(reach);
        long edges = 0;
        for (int i = 0; i < points; i++)
        {
            double across = -reach + 2 * reach * i / (points - 1);
            edges += outline.InsideEdges(centre.Easting + across * Math.Cos(heading), centre.Northing - across * Math.Sin(heading));
        }
        return edges;
    }

    // Each point as the in-turn check places it, measured on its own against the whole outline.
    private static double[] OneByOne(BoundaryPolygon fence, Vec3 centre, double heading, double reach)
    {
        int points = HardFenceGuard.PointsAcross(reach);
        var each = new double[points];
        for (int i = 0; i < points; i++)
        {
            double across = -reach + 2 * reach * i / (points - 1);
            each[i] = HardFenceGuard.OutsideBy(fence, centre.Easting + across * Math.Cos(heading),
                centre.Northing - across * Math.Sin(heading));
        }
        return each;
    }

    // Each point measured here, by nothing of HardFenceGuard's: inside by a ray crossing the edges (even-odd), else
    // the shortest distance to an edge (the closing one too), the foot of the perpendicular kept on the edge. Sourcery
    // on fork #686: measured by OutsideBy alone, the reference shared the edge distance the blocks use, and a fault
    // in it would show in both alike.
    private static double[] ByHand(BoundaryPolygon fence, Vec3 centre, double heading, double reach)
    {
        var ring = fence.Points;
        int points = HardFenceGuard.PointsAcross(reach);
        var each = new double[points];
        for (int k = 0; k < points; k++)
        {
            double across = -reach + 2 * reach * k / (points - 1);
            double e = centre.Easting + across * Math.Cos(heading), n = centre.Northing - across * Math.Sin(heading);
            bool inside = false;
            double nearest = double.PositiveInfinity;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                double ax = ring[j].Easting, ay = ring[j].Northing, bx = ring[i].Easting, by = ring[i].Northing;
                if ((ay > n) != (by > n) && e < ax + (n - ay) * (bx - ax) / (by - ay)) inside = !inside;
                double dx = bx - ax, dy = by - ay, length2 = dx * dx + dy * dy;
                double t = length2 > 0 ? Math.Clamp(((e - ax) * dx + (n - ay) * dy) / length2, 0, 1) : 0;
                double fx = ax + t * dx - e, fy = ay + t * dy - n;
                nearest = Math.Min(nearest, Math.Sqrt(fx * fx + fy * fy));
            }
            each[k] = inside ? 0 : nearest;
        }
        return each;
    }

    [Test]
    public void OverEach_gives_each_point_the_distance_it_has_on_its_own()
    {
        // The outline is walked once a block of points, each point measured only against the edges that can be its
        // nearest (Sourcery on fork #686: 12 801 walks of a detailed fence in one cycle). Every distance is the one
        // the point has measured on its own against the whole outline, to the last bit, and the one measured by hand
        // here: inside, near the fence, across it, far outside, and an implement as wide as the settings take.
        var fence = Jagged();
        var random = new Random(1216);
        var scratch = new HardFenceGuard.OverScratch();
        for (int k = 0; k < 60; k++)
        {
            var centre = new Vec3(-700 + 1400 * random.NextDouble(), -700 + 1400 * random.NextDouble(), 0);
            double heading = 2 * Math.PI * random.NextDouble();
            double reach = k < 3 ? HardFenceGuard.MostReach : 60 * random.NextDouble();
            var over = new double[HardFenceGuard.PointsAcross(reach)];
            HardFenceGuard.OverEach(fence, centre, heading, reach, over, scratch);
            string look = $"look {k}: centre E {centre.Easting:F1} N {centre.Northing:F1}, heading {heading:F3}, reach {reach:F2}";
            Assert.That(over, Is.EqualTo(OneByOne(fence, centre, heading, reach)).AsCollection, look);
            Assert.That(over, Is.EqualTo(ByHand(fence, centre, heading, reach)).Within(1e-6), look + ", measured by hand");
        }
    }

    [Test]
    public void A_point_whose_nearest_edge_is_far_from_the_blocks_middle_is_measured_against_it()
    {
        // An implement across a bay of the fence, outside it: the block's middle is near the bay's west side, the
        // block's east end nearer the east side, which is further from the middle than the middle's nearest edge and
        // half the block together. A point is up to half the block from the middle, so its nearest edge can be up to
        // twice that further than the middle's: the edges kept for a block reach that far.
        double reach = 3.875;   // 32 points: one block, its middle the centre, half the block the reach
        Assert.That(HardFenceGuard.PointsAcross(reach), Is.EqualTo(HardFenceGuard.BlockPoints));
        var scratch = new HardFenceGuard.OverScratch();
        foreach (double toWest in new[] { 0.25, 0.5, 1.0, 1.5, 2.0, 3.0 })
            foreach (double share in new[] { 1.1, 1.5, 1.9 })
            {
                double width = toWest + toWest + share * reach;   // the east side toWest + share x half from the middle
                var bay = new BoundaryPolygon
                {
                    Points = new List<BoundaryPoint>
                    {
                        new(-50, -50, 0), new(width + 50, -50, 0), new(width + 50, 50, 0), new(width, 50, 0),
                        new(width, 0, 0), new(0, 0, 0), new(0, 50, 0), new(-50, 50, 0),
                    },
                    IsHard = true,
                };
                var centre = new Vec3(toWest, 25, 0);
                var over = new double[HardFenceGuard.PointsAcross(reach)];
                HardFenceGuard.OverEach(bay, centre, 0, reach, over, scratch);
                string where = $"the middle {toWest} m from the west side, the bay {width:F3} m wide";
                Assert.That(over, Is.EqualTo(OneByOne(bay, centre, 0, reach)).AsCollection, where);
                Assert.That(over, Is.EqualTo(ByHand(bay, centre, 0, reach)).Within(1e-6), where + ", measured by hand");
            }
    }

    [Test]
    public void OverEach_does_not_walk_the_whole_outline_for_every_point_outside()
    {
        // The widest implement across a detailed fence, most of it outside: walked for every point outside, that is
        // 2 000 edges for each of some 10 000 points; in blocks, a small part of it.
        var fence = Jagged();
        double reach = HardFenceGuard.MostReach;
        var over = new double[HardFenceGuard.PointsAcross(reach)];
        long before = HardFenceGuard.EdgesMeasured;
        HardFenceGuard.OverEach(fence, new Vec3(30, -20, 0), 0.3, reach, over);
        long measured = HardFenceGuard.EdgesMeasured - before;
        int outside = over.Count(o => o > 0);
        long oneByOne = (long)outside * fence.Points.Count;
        Assert.Multiple(() =>
        {
            Assert.That(outside, Is.GreaterThan(10000), "most of the implement outside");
            Assert.That(measured, Is.LessThan(oneByOne / 5), $"{measured} edges measured, {oneByOne} one point at a time");
            Assert.That(measured, Is.LessThan(HardFenceGuard.MostEdgesPerLook / 4),
                "the widest implement across a detailed fence is far from the most one look measures");
            Assert.That(over, Has.None.NaN, "every point measured");
        });
    }

    [Test]
    public void A_fence_of_more_corners_than_one_look_measures_leaves_the_points_it_did_not_measure_as_no_number()
    {
        // A boundary of 20 000 corners and the widest implement the settings take, most of it outside: measured
        // block by block it is some 400 walks of 20 000 edges, and a boundary of more corners still would hold up the
        // GPS cycle (Sourcery on fork #686). One look measures no more than MostEdgesPerLook edges; the points outside
        // left then are NaN, which the in-turn check says it can't read (AutoSteer off), and every point it did
        // measure has its own distance.
        var fence = Jagged(20000);
        double reach = HardFenceGuard.MostReach;
        var centre = new Vec3(30, -20, 0);
        var over = new double[HardFenceGuard.PointsAcross(reach)];
        long before = HardFenceGuard.EdgesMeasured;
        HardFenceGuard.OverEach(fence, centre, 0.3, reach, over);
        long measured = HardFenceGuard.EdgesMeasured - before;
        int notMeasured = over.Count(double.IsNaN), outside = over.Count(o => o > 0);
        double rightE = Math.Cos(0.3), rightN = -Math.Sin(0.3);
        bool nanInside = false, measuredWrong = false;
        for (int i = 0; i < over.Length; i++)
        {
            double across = -reach + 2 * reach * i / (over.Length - 1);
            double e = centre.Easting + across * rightE, n = centre.Northing + across * rightN;
            if (double.IsNaN(over[i])) nanInside |= fence.IsPointInside(e, n);
            else if (over[i] > 0 && i % 97 == 0) measuredWrong |= over[i] != HardFenceGuard.OutsideBy(fence, e, n);
        }
        Assert.Multiple(() =>
        {
            Assert.That(measured, Is.LessThanOrEqualTo(HardFenceGuard.MostEdgesPerLook), "the most one look measures");
            Assert.That(notMeasured, Is.GreaterThan(1000), "the points left are no number");
            Assert.That(outside, Is.GreaterThan(100), "the points before the limit are measured");
            Assert.That(nanInside, Is.False, "only a point outside is left unmeasured: one inside is 0");
            Assert.That(measuredWrong, Is.False, "a point measured has its own distance");
            Assert.That(HardFenceGuard.Over(fence, centre, 0.3, reach), Is.NaN, "the furthest over can't be read");
        });

        // The same boundary under an 8 m implement across it: measured whole, each point its own distance.
        var boom = new double[HardFenceGuard.PointsAcross(Reach)];
        var atFence = new Vec3(0, 300, 0);
        before = HardFenceGuard.EdgesMeasured;
        HardFenceGuard.OverEach(fence, atFence, 1.0, Reach, boom);
        measured = HardFenceGuard.EdgesMeasured - before;
        Assert.Multiple(() =>
        {
            Assert.That(boom, Is.EqualTo(OneByOne(fence, atFence, 1.0, Reach)).AsCollection, "an 8 m implement at the fence");
            Assert.That(boom.Count(o => o > 0), Is.GreaterThan(0), "some of it over the fence");
            Assert.That(measured, Is.LessThan(HardFenceGuard.MostEdgesPerLook / 100), $"{measured} edges measured");
        });
    }

    [Test]
    public void OverEach_gives_each_point_from_the_left_end_to_the_right_one()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HardFenceGuard.PointsAcross(Reach), Is.EqualTo(33), "a point every 0.25 m across 8 m, both ends");
            Assert.That(HardFenceGuard.PointsAcross(double.NaN), Is.EqualTo(2), "no number: the centre twice");
            Assert.That(HardFenceGuard.PointsAcross(0), Is.EqualTo(2), "0: the centre twice");
        });

        // Heading north, the right end 1.3 m over the east fence; turned round, the left end is.
        var over = new double[HardFenceGuard.PointsAcross(Reach)];
        HardFenceGuard.OverEach(Fence, new Vec3(50 - Reach + 1.3, 0, 0), 0, Reach, over);
        Assert.Multiple(() =>
        {
            Assert.That(over[0], Is.EqualTo(0), "the left end inside");
            Assert.That(over[^1], Is.EqualTo(1.3).Within(1e-9), "the right end over");
            Assert.That(over[^2], Is.EqualTo(1.05).Within(1e-9), "the point 0.25 m in from it");
        });
        // Turned round on the spot (heading south), the left end lies east: it is the one over now.
        HardFenceGuard.OverEach(Fence, new Vec3(50 - Reach + 1.3, 0, Math.PI), Math.PI, Reach, over);
        Assert.Multiple(() =>
        {
            Assert.That(over[0], Is.EqualTo(1.3).Within(1e-9), "turned round, the left end over");
            Assert.That(over[^1], Is.EqualTo(0), "turned round, the right end inside");
        });
    }

    [Test]
    public void OverEach_of_a_place_that_is_no_number_is_no_number_and_wants_room_for_every_point()
    {
        var over = new double[HardFenceGuard.PointsAcross(Reach)];
        HardFenceGuard.OverEach(Fence, new Vec3(double.NaN, 0, 0), 0, Reach, over);
        Assert.Multiple(() =>
        {
            Assert.That(over, Has.All.NaN, "a place that is no number is never read as inside");
            Assert.That(HardFenceGuard.Over(Fence, new Vec3(0, double.NaN, 0), 0, Reach), Is.NaN, "nor the furthest over");
            Assert.That(() => HardFenceGuard.OverEach(Fence, new Vec3(0, 0, 0), 0, Reach, new double[32]), Throws.ArgumentException);
        });
    }

    [Test]
    public void A_notch_of_the_fence_between_two_points_looked_at_takes_no_point_more_than_half_a_step_over()
    {
        // The implement is looked at a point every 0.25 m (Sourcery on fork #686: a narrow notch of the fence between
        // two points looked at is not seen). How far a place is outside changes by no more than the distance moved, so
        // no point of the implement is more than half a step further over than the points looked at: a notch narrower
        // than a step puts no point more than 0.125 m over, a quarter of the margin. Three notches 3 m deep, 0.10, 0.20
        // and 0.24 m wide, in the north fence; the 8 m implement slid across them in 7 mm steps, each place measured
        // also every 5 mm across, a point on its own against the whole outline.
        var points = new System.Collections.Generic.List<BoundaryPoint>
        {
            new(-50, -50, 0), new(50, -50, 0), new(50, 50, 0),
        };
        foreach (var (x0, w) in new[] { (30.005, 0.24), (20.04, 0.20), (10.03, 0.10) })
        {
            points.Add(new BoundaryPoint(x0 + w, 50, 0));
            points.Add(new BoundaryPoint(x0 + w, 47, 0));
            points.Add(new BoundaryPoint(x0, 47, 0));
            points.Add(new BoundaryPoint(x0, 50, 0));
        }
        points.Add(new BoundaryPoint(-50, 50, 0));
        var notched = new BoundaryPolygon { Points = points, IsHard = true };

        double worstMissed = 0, worstDense = 0, missedUnseen = 0;
        for (double x = 5; x <= 35; x += 0.007)
        {
            var centre = new Vec3(x, 48.5, 0);
            double looked = HardFenceGuard.Over(notched, centre, 0, Reach);
            double dense = 0;
            for (double a = -Reach; a <= Reach + 1e-9; a += 0.005)
                dense = Math.Max(dense, HardFenceGuard.OutsideBy(notched, x + a, 48.5));
            worstMissed = Math.Max(worstMissed, dense - looked);
            worstDense = Math.Max(worstDense, dense);
            if (looked == 0) missedUnseen = Math.Max(missedUnseen, dense);
        }
        Assert.Multiple(() =>
        {
            Assert.That(missedUnseen, Is.GreaterThan(0.04), "a notch between two points looked at is not seen");
            Assert.That(worstMissed, Is.LessThanOrEqualTo(HardFenceGuard.ObstacleStep / 2 + 1e-9),
                "no point is more than half a step further over than the points looked at");
            Assert.That(worstDense, Is.LessThanOrEqualTo(0.12 + 1e-9), "no point in a notch is more than half its width over");
            Assert.That(worstDense, Is.LessThan(HardFenceGuard.Margin), "a notch narrower than a step stops nothing");
        });
    }

    [Test]
    public void A_fence_of_more_corners_than_one_look_measures_is_not_walked_at_all()
    {
        // One walk of the outline from the first block's middle would already be past the limit, so the outline is not
        // walked and its room not made: each point outside is no number, each point inside 0 (Sourcery on fork #686:
        // the room for every corner was made and the outline walked before the limit was looked at). The limit is
        // given small here, so the fence needs no millions of corners.
        var fence = Jagged();
        var atFence = new Vec3(0, 300, 0);
        var scratch = new HardFenceGuard.OverScratch();
        var over = new double[HardFenceGuard.PointsAcross(Reach)];
        long before = HardFenceGuard.EdgesMeasured;
        HardFenceGuard.OverEach(fence, atFence, 1.0, Reach, over, scratch, mostEdges: fence.Points.Count - 1);
        long measured = HardFenceGuard.EdgesMeasured - before;
        var alone = OneByOne(fence, atFence, 1.0, Reach);
        bool outsideNaN = true, insideZero = true;
        for (int i = 0; i < over.Length; i++)
        {
            if (alone[i] > 0) outsideNaN &= double.IsNaN(over[i]);
            else insideZero &= over[i] == 0;
        }
        Assert.Multiple(() =>
        {
            Assert.That(alone.Count(o => o > 0), Is.GreaterThan(0), "some of the implement over the fence");
            Assert.That(alone.Count(o => o == 0), Is.GreaterThan(0), "some of it inside");
            Assert.That(measured, Is.EqualTo(0), "no edge measured");
            Assert.That(scratch.ToMiddle.Length, Is.EqualTo(0), "no room made for the corners");
            Assert.That(outsideNaN, Is.True, "each point outside is no number");
            Assert.That(insideZero, Is.True, "each point inside is 0");
        });
    }

    [Test]
    public void A_place_or_a_heading_that_is_no_number_is_no_number_on_a_fence_of_under_3_corners_too()
    {
        // A fence of under 3 corners has no inside, so every point was 0 before the place was looked at: an unread pose
        // read as inside (Sourcery on fork #686). The place and the heading are looked at first, whatever the fence.
        var two = new BoundaryPolygon { Points = { new BoundaryPoint(0, 0, 0), new BoundaryPoint(10, 0, 0) }, IsHard = true };
        var none = new BoundaryPolygon { IsHard = true };
        var over = new double[HardFenceGuard.PointsAcross(Reach)];
        Assert.Multiple(() =>
        {
            foreach (var (fence, name) in new[] { (two, "2 corners"), (none, "no corner") })
            {
                foreach (var (centre, heading, what) in new[]
                {
                    (new Vec3(double.NaN, 0, 0), 0.0, "easting"), (new Vec3(0, double.NaN, 0), 0.0, "northing"),
                    (new Vec3(0, 0, 0), double.NaN, "heading"), (new Vec3(double.PositiveInfinity, 0, 0), 0.0, "infinite easting"),
                })
                {
                    Array.Fill(over, 0.0);
                    HardFenceGuard.OverEach(fence, centre, heading, Reach, over);
                    Assert.That(over, Has.All.NaN, $"{name}, {what} no number");
                    Assert.That(HardFenceGuard.Over(fence, centre, heading, Reach), Is.NaN, $"{name}, {what} no number: the furthest over");
                }
                HardFenceGuard.OverEach(fence, new Vec3(3, 1, 0), 0.5, Reach, over);
                Assert.That(over, Has.All.EqualTo(0), $"{name}, a place that reads: no fence to be over");
            }
        });
    }

    [Test]
    public void A_fence_of_more_corners_than_the_room_holds_is_measured_the_same_with_no_room_made()
    {
        // OverEach's room holds the distance to every corner of the fence, kept for the next look: for a fence of
        // millions of corners it was made on the GPS cycle's thread in proportion to them (Sourcery on fork #686). Past
        // MostScratchEdges no room is made and each point outside is measured against the whole outline: the same
        // distance to the last bit. The most the room holds is given small here, so the fence needs no 65 536 corners.
        var fence = Jagged();
        var random = new Random(2026);
        var withRoom = new HardFenceGuard.OverScratch();
        var noRoom = new HardFenceGuard.OverScratch();
        Assert.Multiple(() =>
        {
            for (int k = 0; k < 20; k++)
            {
                var centre = k < 3 ? new Vec3(0, 300, 0) : new Vec3(-700 + 1400 * random.NextDouble(), -700 + 1400 * random.NextDouble(), 0);
                double heading = 2 * Math.PI * random.NextDouble();
                double reach = 60 * random.NextDouble();
                var over = new double[HardFenceGuard.PointsAcross(reach)];
                var room = new double[over.Length];
                long before = HardFenceGuard.EdgesMeasured;
                HardFenceGuard.OverEach(fence, centre, heading, reach, over, noRoom, HardFenceGuard.MostEdgesPerLook, mostScratchEdges: 100);
                long measured = HardFenceGuard.EdgesMeasured - before;
                HardFenceGuard.OverEach(fence, centre, heading, reach, room, withRoom);
                var alone = OneByOne(fence, centre, heading, reach);
                string look = $"look {k}: centre E {centre.Easting:F1} N {centre.Northing:F1}, heading {heading:F3}, reach {reach:F2}";
                Assert.That(over, Is.EqualTo(alone).AsCollection, look);
                Assert.That(over, Is.EqualTo(room).AsCollection, look + ", the same as with the room");
                Assert.That(over, Is.EqualTo(ByHand(fence, centre, heading, reach)).Within(1e-6), look + ", measured by hand");
                Assert.That(measured, Is.EqualTo((long)alone.Count(o => o > 0) * fence.Points.Count), look + ", the whole outline for each point outside");
            }
            Assert.That(noRoom.ToMiddle.Length, Is.EqualTo(0), "no room made for the corners");
            Assert.That(withRoom.ToMiddle.Length, Is.GreaterThanOrEqualTo(fence.Points.Count), "room made under the most it holds");
        });
    }

    [Test]
    public void A_fence_of_more_corners_than_the_room_holds_measures_no_more_edges_than_one_look_measures()
    {
        // With no room, as with it: past MostEdgesPerLook the points outside left are no number, the ones measured
        // before it as they are, a point inside 0. The most one look measures is given small here: three points' worth.
        var fence = Jagged();
        var atFence = new Vec3(0, 300, 0);
        var noRoom = new HardFenceGuard.OverScratch();
        var over = new double[HardFenceGuard.PointsAcross(Reach)];
        // The inside tests walk their strips' edges first, and count against the most too (Sourcery on fork #686).
        long insideEdges = InsideEdges(fence, atFence, 1.0, Reach);
        long most = 3L * fence.Points.Count + insideEdges;
        long before = HardFenceGuard.EdgesMeasured;
        HardFenceGuard.OverEach(fence, atFence, 1.0, Reach, over, noRoom, most, mostScratchEdges: 100);
        long measured = HardFenceGuard.EdgesMeasured - before;
        var alone = OneByOne(fence, atFence, 1.0, Reach);
        int outside = 0, measuredOutside = 0, nanOutside = 0;
        bool insideZero = true, firstMeasured = true;
        for (int i = 0; i < over.Length; i++)
        {
            if (alone[i] > 0)
            {
                outside++;
                if (double.IsNaN(over[i])) nanOutside++;
                else
                {
                    measuredOutside++;
                    firstMeasured &= nanOutside == 0 && over[i] == alone[i];
                }
            }
            else insideZero &= over[i] == 0;
        }
        Assert.Multiple(() =>
        {
            Assert.That(outside, Is.GreaterThan(3), "more points over the fence than the look measures");
            Assert.That(insideEdges, Is.GreaterThan(0), "the inside tests walk edges");
            Assert.That(measured, Is.EqualTo(most - insideEdges), "the most one look measures less the inside tests', and no more");
            Assert.That(measuredOutside, Is.EqualTo(3), "three points measured");
            Assert.That(firstMeasured, Is.True, "the first points outside measured, each as on its own");
            Assert.That(nanOutside, Is.EqualTo(outside - 3), "the rest no number");
            Assert.That(insideZero, Is.True, "each point inside is 0");
            Assert.That(noRoom.ToMiddle.Length, Is.EqualTo(0), "no room made");
        });
    }

    [Test]
    public void The_inside_tests_count_against_the_most_edges_one_look_walks()
    {
        // Every edge of this fence is in one strip of its inside test, so each point tested walks all of them: the
        // widest implement's 12 801 points on a fence of 65 536 corners run so would walk 839 million edges in one GPS
        // cycle (Sourcery on fork #686). They count against the most one look walks: past it the points not tested are
        // no number. The most is given small here: four points' worth.
        var fence = Comb(1000, 1000);
        int edges = fence.Points.Count;
        var outline = FenceOutline.Copy(fence.Points)!;
        var centre = new Vec3(1.6, 500, 0); // heading north: the implement east-west, from E 0.4 to E 2.8, all inside
        const double reach = 1.2;
        var all = new double[HardFenceGuard.PointsAcross(reach)];
        HardFenceGuard.OverEach(outline, centre, 0, reach, all);
        var held = new double[all.Length];
        HardFenceGuard.OverEach(outline, centre, 0, reach, held, null, mostEdges: 4L * edges);
        Assert.Multiple(() =>
        {
            Assert.That(outline.InsideEdges(1.6, 500), Is.EqualTo(edges), "every edge in the point's strip");
            Assert.That(outline.InsideEdges(10, 500), Is.EqualTo(0), "none outside the outline's box");
            Assert.That(all.Length, Is.GreaterThan(4));
            Assert.That(all, Is.All.EqualTo(0), "with room for every test, every point inside");
            Assert.That(held.Take(4), Is.All.EqualTo(0), "the four points tested");
            Assert.That(held.Skip(4), Is.All.NaN, "the points not tested are no number");
        });
    }

    [Test]
    public void The_edges_counted_for_an_inside_test_are_the_ones_it_walks()
    {
        // FenceOutline works out its strips as PolygonSlabIndex does; held to the edges the index itself walks for each
        // place (its own work counter), inside, outside, on a strip's edge and outside the box.
        var random = new Random(1111);
        foreach (var fence in new[] { Jagged(), Comb(400, 300), Square(-37.3, 12.9, 81.6, 55.2) })
        {
            var outline = FenceOutline.Copy(fence.Points)!;
            for (int k = 0; k < 2000; k++)
            {
                double e = k % 7 == 0 ? 5.0 * random.Next(-80, 80) : -400 + 800 * random.NextDouble();
                double n = -400 + 800 * random.NextDouble();
                long before = WorkCounters.PolygonEdges;
                outline.IsInside(e, n);
                long walked = WorkCounters.PolygonEdges - before;
                Assert.That(outline.InsideEdges(e, n), Is.EqualTo(walked), $"E {e:F3} N {n:F3}");
            }
        }
    }

    private static BoundaryPolygon Square(double west, double south, double east, double north) => new()
    {
        Points = { new BoundaryPoint(west, south, 0), new BoundaryPoint(east, south, 0), new BoundaryPoint(east, north, 0),
            new BoundaryPoint(west, north, 0) },
        IsHard = true,
    };

    [Test]
    public void A_fence_too_big_to_copy_is_no_number_on_the_polygon_too()
    {
        // The polygon's own OverEach copies the outline as the in-turn check does, held to the same most corners: a
        // bigger fence is not copied, nor an inside test built for it (Sourcery on fork #686: copied whatever its size).
        var big = Jagged(FenceOutline.MostCorners + 1);
        var fits = Jagged(FenceOutline.MostCorners);
        var centre = new Vec3(0, 0, 0);
        var over = new double[HardFenceGuard.PointsAcross(Reach)];
        HardFenceGuard.OverEach(big, centre, 0, Reach, over);
        var inside = new double[over.Length];
        HardFenceGuard.OverEach(fits, centre, 0, Reach, inside);
        Assert.Multiple(() =>
        {
            Assert.That(over, Is.All.NaN, "one corner more than the most: every point no number");
            Assert.That(HardFenceGuard.Over(big, centre, 0, Reach), Is.NaN, "nor the furthest over");
            Assert.That(inside, Is.All.EqualTo(0), "the most: copied and measured, every point inside");
        });
    }
}
