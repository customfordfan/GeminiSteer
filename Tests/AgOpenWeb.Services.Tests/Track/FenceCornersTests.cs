// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Track;

/// <summary>
/// A corner of a hard fence a pass runs past with no room for the rig, in the middle of the field
/// (<see cref="FenceCorners"/>), and the pass bent round it as round a Go around obstacle
/// (<see cref="GoAroundPasses"/>). Fork only. Made after a tester's report (Eucaliptal, 3 Dec 2026,
/// a 3 m trailed drill): pass 39L crosses a spike of the fence that comes 0.9 m over its line for
/// 14 m, with 150 m of the pass past it, and the U-turn was made at the spike. The field here is a
/// rectangle with a spike of the same size: x 0 to 100, y 0 to 300, the east fence coming in to
/// x 95.1 between y 145 and 155, and the pass at x 96.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class FenceCornersTests
{
    private const double PassEasting = 96;
    private const double SpikeTip = 95.1; // 0.9 m over the pass's line
    private const double Reach = 1.0;     // a 3 m implement less the hard fence guard's 0.5 m

    private static BoundaryPolygon Fence(bool hard = true, double westEasting = 0, IEnumerable<Vec2>? east = null)
    {
        var points = new List<Vec2> { new(westEasting, 0), new(100, 0) };
        points.AddRange(east ?? Spike(145, 155));
        points.Add(new Vec2(100, 300));
        points.Add(new Vec2(westEasting, 300));
        return new BoundaryPolygon
        {
            Points = points.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            IsHard = hard,
        };
    }

    // The east fence coming in to the tip from y `from` - 5 to `to` + 5.
    private static IEnumerable<Vec2> Spike(double from, double to, double tip = SpikeTip) => new[]
    {
        new Vec2(100, from - 5), new Vec2(tip, from), new Vec2(tip, to), new Vec2(100, to + 5),
    };

    private static List<Vec3> TwoPoints(double easting = PassEasting) => new() { new(easting, 0, 0), new(easting, 300, 0) };

    // The pass as the U-turn planner walks it: a point every 2 m, 10 m past the field each way.
    private static List<Vec3> EveryTwoMetres(double easting = PassEasting) =>
        Enumerable.Range(0, 161).Select(i => new Vec3(easting, -10 + 2 * i, 0)).ToList();

    [Test]
    public void A_spike_of_the_fence_across_the_pass_is_a_corner()
    {
        var fence = Fence();
        var corners = FenceCorners.Find(TwoPoints(), fence, Reach);

        Assert.That(corners, Has.Count.EqualTo(1));
        var corner = corners[0];
        Assert.That(corner.Min(p => p.Northing), Is.GreaterThan(140).And.LessThan(145), "from where the spike gets within the rig's reach");
        Assert.That(corner.Max(p => p.Northing), Is.GreaterThan(155).And.LessThan(160));
        Assert.That(corner.Min(p => p.Easting), Is.EqualTo(SpikeTip).Within(0.01), "to the tip");
        Assert.That(corner.Max(p => p.Easting), Is.EqualTo(PassEasting + Reach + 0.05).Within(0.01), "within the rig's reach");
        double e = corner.Average(p => p.Easting), n = corner.Average(p => p.Northing);
        Assert.That(fence.IsPointInside(e, n), Is.False, "ground outside the fence");
    }

    [Test]
    public void The_ends_of_the_pass_are_not_corners()
    {
        // No spike: the pass leaves the field at y 0 and y 300, and the ground outside it there reaches
        // the ends of the line.
        var fence = Fence(east: Array.Empty<Vec2>());
        Assert.That(FenceCorners.Find(TwoPoints(), fence, Reach), Is.Empty);
        Assert.That(FenceCorners.Find(EveryTwoMetres(), fence, Reach), Is.Empty);
    }

    [Test]
    public void A_spike_nearer_the_end_of_the_pass_than_a_landing_is_part_of_the_end()
    {
        // 12 m from where the pass leaves the field: the pass ends there, as before.
        var near = Fence(east: Spike(275, 283));
        Assert.That(FenceCorners.Find(TwoPoints(), near, Reach), Is.Empty);
        // 30 m from it: a corner.
        var further = Fence(east: Spike(255, 265));
        Assert.That(FenceCorners.Find(TwoPoints(), further, Reach), Has.Count.EqualTo(1));
    }

    [Test]
    public void A_fence_along_the_pass_is_not_a_corner()
    {
        // The east fence 0.5 m from the pass for 100 m: the pass runs along the fence, not past a corner.
        var fence = Fence(east: Spike(100, 200, tip: PassEasting + 0.5));
        Assert.That(FenceCorners.Find(TwoPoints(), fence, Reach), Is.Empty);
    }

    [Test]
    public void A_soft_fence_has_no_corners()
    {
        Assert.That(FenceCorners.Find(TwoPoints(), Fence(hard: false), Reach), Is.Empty);
    }

    [Test]
    public void A_spike_the_rig_clears_is_not_a_corner()
    {
        // The tip 1.2 m from the pass, the rig reaching 1.0 m.
        var fence = Fence(east: Spike(145, 155, tip: PassEasting + 1.2));
        Assert.That(FenceCorners.Find(TwoPoints(), fence, Reach), Is.Empty);
    }

    [Test]
    public void A_straight_pass_gets_the_same_corner_whatever_points_it_is_given_by()
    {
        // The pipeline steers an AB pass by its two points, the planner walks it a point every 2 m.
        var fence = Fence();
        var two = FenceCorners.Find(TwoPoints(), fence, Reach);
        var many = FenceCorners.Find(EveryTwoMetres(), fence, Reach);

        Assert.That(many, Has.Count.EqualTo(two.Count));
        for (int i = 0; i < two.Count; i++)
            Assert.That(many[i].Select(p => (p.Easting, p.Northing)), Is.EqualTo(two[i].Select(p => (p.Easting, p.Northing))));
    }

    // ── The pass bent round it ───────────────────────────────────────────

    private static (GoAroundPasses Passes, Models.Track.Track Track) Setup()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Tool.Width = 3;
        c.Tool.Offset = 0;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, 300);
        c.Tool.IsToolTrailing = false;
        c.Tool.IsToolRearFixed = true;
        c.Vehicle.TrackWidth = 1.9;
        c.Guidance.GoAroundRadius = 6;
        c.Guidance.GoAroundMargin = 1;
        var track = Models.Track.Track.FromABLine("AB", new Vec3(PassEasting, 0, 0), new Vec3(PassEasting, 300, 0));
        return (new GoAroundPasses(c, new PolygonOffsetService()), track);
    }

    private static Boundary Field(BoundaryPolygon fence, params BoundaryPolygon[] obstacles) =>
        new() { OuterBoundary = fence, InnerBoundaries = obstacles.ToList() };

    [Test]
    public void The_pass_is_bent_round_a_corner_of_a_hard_fence_with_the_rig_inside_the_fence()
    {
        var (passes, track) = Setup();
        var fence = Fence();
        var boundary = Field(fence);
        var bend = passes.For(track, 0, track.Points, boundary);

        Assert.That(bend, Is.Not.Null);
        Assert.That(bend!.GoneRound, Is.Not.Empty, "the corner is gone round");
        Assert.That(bend.Blocked, Is.Empty);
        Assert.That(bend.Rounds, Is.Empty, "nothing pins the side a corner is gone round");
        Assert.That(passes.FenceCornerReach, Is.EqualTo(Reach).Within(1e-9));

        // Bent into the field (west), as far as the Go around keep-out from the spike's ground, and back.
        var beside = bend.Points.Where(p => p.Northing > 147 && p.Northing < 153).ToList();
        Assert.That(beside, Is.Not.Empty);
        Assert.That(beside.Max(p => p.Easting), Is.LessThanOrEqualTo(SpikeTip - passes.KeepOut + 0.05));
        Assert.That(bend.Points.Where(p => p.Northing < 120 || p.Northing > 180).All(p => Math.Abs(p.Easting - PassEasting) < 1e-6),
            "on the pass away from the spike");

        // The rig fits beside the fence all along the bent pass inside the field (the test the end of a pass is found with).
        var fits = PassEnds.RigFits(fence, PassEnds.RigSides(ConfigurationStore.Instance, onToolLine: false))!;
        var inField = bend.Points.Where(p => p.Northing > 20 && p.Northing < 280).ToList();
        for (int i = 1; i < inField.Count; i++)
            Assert.That(fits(inField[i - 1], inField[i]), Is.True, $"the rig fits at y {inField[i].Northing:F1}");
        // And not along the straight pass: before, the pass ended at the spike.
        Assert.That(fits(new Vec3(PassEasting, 148, 0), new Vec3(PassEasting, 152, 0)), Is.False);
    }

    [Test]
    public void The_U_turn_state_machine_walks_the_bent_pass_and_a_pass_with_no_corner_as_it_is()
    {
        var (passes, track) = Setup();
        var straight = EveryTwoMetres();

        var bent = passes.BentAtFenceCorners(track, 0, straight, Field(Fence()));
        Assert.That(bent, Is.Not.SameAs(straight));
        Assert.That(bent.Min(p => p.Easting), Is.LessThan(SpikeTip - passes.KeepOut + 0.05));

        Assert.That(passes.BentAtFenceCorners(track, 0, straight, Field(Fence(east: Array.Empty<Vec2>()))), Is.SameAs(straight));
        Assert.That(passes.BentAtFenceCorners(track, 0, straight, Field(Fence(hard: false))), Is.SameAs(straight));
    }

    [Test]
    public void With_the_search_planner_a_corner_of_the_fence_is_not_gone_round()
    {
        // The planner turns where the pass ends at a spike of a hard fence the rig does not fit past (PassTable.Cut), and
        // the rest of the pass is a stretch of its own: no open pass is bent there either (GoAroundPasses.ByThePlanner).
        // The same spike as above, so a corner the pass would be bent round without the planner (Sourcery on fork #677).
        var (passes, track) = Setup();
        var straight = EveryTwoMetres();
        var boundary = Field(Fence());
        Assert.That(passes.BentAtFenceCorners(track, 0, straight, boundary), Is.Not.SameAs(straight), "bent without the planner");

        passes.ByThePlanner = true;
        Assert.Multiple(() =>
        {
            Assert.That(passes.For(track, 0, track.Points, boundary), Is.Null, "no bend round the corner");
            Assert.That(passes.BentAtFenceCorners(track, 0, straight, boundary), Is.SameAs(straight), "its end found on it as it is");
            Assert.That(passes.Bent(track, 0, straight, boundary), Is.SameAs(straight), "walked as it is");
        });
    }

    [Test]
    public void A_soft_fence_or_Go_around_switched_off_leaves_the_pass_as_it_is()
    {
        var (passes, track) = Setup();
        Assert.That(passes.For(track, 0, track.Points, Field(Fence(hard: false))), Is.Null, "a soft fence");

        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.Obstacles;
        Assert.That(passes.For(track, 0, track.Points, Field(Fence())), Is.Null, "Fork Extras: Go around switched off");
    }

    [Test]
    public void A_corner_with_no_room_to_go_round_is_not_told_and_leaves_the_pass_as_it_is()
    {
        // The west fence 4 m from the pass: bent 3.4 m west, the implement's end would be 0.9 m over it.
        var (passes, track) = Setup();
        var boundary = Field(Fence(westEasting: PassEasting - 4));
        var bend = passes.For(track, 0, track.Points, boundary);

        Assert.That(bend?.GoneRound ?? Array.Empty<int>(), Is.Empty, "not gone round");
        Assert.That(bend?.Blocked ?? Array.Empty<int>(), Is.Empty, "no notice and no U-turn before a corner of the fence: the pass ends there, as before");
        var pass = EveryTwoMetres();
        Assert.That(passes.Bent(track, 0, pass, boundary), Is.SameAs(pass));
    }

    [Test]
    public void A_pass_that_leaves_the_field_across_a_bay_still_ends_there()
    {
        // A bay of the east fence about 38 m along the pass, reaching 20 m past its line (to x 76): the pass leaves
        // the field across it, with field before and after. Its ground is a corner by FenceCorners' rule, but no bend
        // round it stays inside the field, so the pass is left as it is and ends at the bay, as before (Sourcery on
        // fork #475 took it for a field exit bent round).
        var (passes, track) = Setup();
        var bay = Fence(east: Spike(140, 170, tip: PassEasting - 20));
        var boundary = Field(bay);
        Assert.That(FenceCorners.Find(TwoPoints(), bay, Reach), Is.Not.Empty, "a corner by its ground alone");

        var bend = passes.For(track, 0, track.Points, boundary);
        Assert.That(bend?.GoneRound ?? Array.Empty<int>(), Is.Empty, "not gone round");
        Assert.That(bend?.Blocked ?? Array.Empty<int>(), Is.Empty, "not told");
        var pass = EveryTwoMetres();
        Assert.That(passes.Bent(track, 0, pass, boundary), Is.SameAs(pass));
        Assert.That(passes.BentAtFenceCorners(track, 0, pass, boundary, onToolLine: true), Is.SameAs(pass));
    }

    [Test]
    public void From_the_implements_own_line_corners_are_looked_for_as_far_as_the_tractors_wheels_reach()
    {
        // A 2 m implement shifted 1 m left of the tractor, the track 1.9 m. The U-turn state machine walks the
        // implement's line for the end of a pass, and from it the tractor's right wheels reach 1.95 m. A spike
        // coming in to 1.7 m right of that line is over the wheels' track, so the end of the pass is found there
        // (PassEnds.RigFits); the corners were looked for only as far as the rig reaches from the tractor's line
        // (1.5 m), so that line was not bent and the pass ended at the spike while the pipeline steered round it
        // (Sourcery on fork #475).
        var (passes, track) = Setup();
        var c = ConfigurationStore.Instance;
        c.Tool.Width = 2;
        c.Tool.SetSectionWidth(0, 200);
        c.Tool.Offset = -1;
        var fence = Fence(east: Spike(145, 155, tip: PassEasting + 1.7));
        var boundary = Field(fence);
        Assert.That(passes.FenceCornerReachFrom(onToolLine: true), Is.EqualTo(1.95).Within(1e-9));
        Assert.That(passes.FenceCornerReach, Is.EqualTo(1.5).Within(1e-9), "from the tractor's line");
        var fits = PassEnds.RigFits(fence, PassEnds.RigSides(c, onToolLine: true))!;
        Assert.That(fits(new Vec3(PassEasting, 148, 0), new Vec3(PassEasting, 152, 0)), Is.False, "the wheels do not fit past the spike");

        var toolLine = EveryTwoMetres();
        var walked = passes.BentAtFenceCorners(track, 0, toolLine, boundary, onToolLine: true);
        Assert.That(walked, Is.Not.SameAs(toolLine), "bent round the spike: the pass does not end there");
        Assert.That(walked.Where(p => p.Northing > 147 && p.Northing < 153).Max(p => p.Easting), Is.LessThan(PassEasting));
        // The rig fits past the spike on every stretch of the line bent round it, not only somewhere west of
        // the pass (Sourcery on fork #520: a bend too small to clear the wheels' track passed).
        int looked = 0;
        for (int i = 1; i < walked.Count; i++)
        {
            if (walked[i].Northing < 120 || walked[i - 1].Northing > 180) continue;
            looked++;
            Assert.That(fits(walked[i - 1], walked[i]), Is.True,
                $"the rig does not fit past the spike from ({walked[i - 1].Easting:F2}, {walked[i - 1].Northing:F1}) to ({walked[i].Easting:F2}, {walked[i].Northing:F1})");
        }
        Assert.That(looked, Is.GreaterThan(20), "the bend round the spike was looked at");

        // The tractor's line 1 m right, as the pipeline steers it: bent round the spike too.
        var tractorLine = EveryTwoMetres(PassEasting + 1);
        Assert.That(passes.Bent(track, 1, tractorLine, boundary), Is.Not.SameAs(tractorLine));
    }

    [Test]
    public void A_bend_round_a_corner_gets_the_warning_to_slow_down()
    {
        // The corners' rounds are kept out of Rounds (nothing pins them) and kept apart for the warning to slow down:
        // before, a bend round a corner of the fence had no warning however fast it was come to (Sourcery on fork #475).
        var (passes, track) = Setup();
        var c = ConfigurationStore.Instance;
        c.Guidance.GoAroundRadius = 5;
        c.Guidance.GoAroundMargin = 0.3;
        var bend = passes.For(track, 0, track.Points, Field(Fence()))!;
        Assert.That(bend.Rounds, Is.Empty, "nothing pins it");
        Assert.That(bend.FenceCornerRounds, Has.Count.EqualTo(1));

        var follower = new GoAroundSpeed.Follower(Wheelbase: 3, MaxSteerDeg: 35, Hold: 4, Mult: 1.5, MinLookAhead: 2);
        GoAroundSpeedWarning.Warning? Approach(double kmh)
        {
            var warning = new GoAroundSpeedWarning();
            for (double n = 30; n <= 160; n += kmh / 3.6 * 0.1)
            {
                var p = bend.Points.MinBy(v => Math.Abs(v.Northing - n));
                if (warning.Check(track, 0, bend, bend.Points, p.Easting, n, 0, kmh, follower, passes.SafetyMargin) is { } w)
                    return w;
            }
            return null;
        }

        var told = Approach(15);
        Assert.That(told, Is.Not.Null, "told before the bend");
        Assert.That(told!.Value.FenceCorner, Is.True);
        Assert.That(told.Value.Notice, Does.Contain("for the bend round a corner of the fence"));
        Assert.That(told.Value.LogLine, Does.StartWith("Bend round a corner of the fence "));
        if (told.Value.SafeKmh > 0)
            Assert.That(Approach(told.Value.SafeKmh), Is.Null, $"not at {told.Value.SafeKmh} km/h");
    }

    [Test]
    public void A_corner_that_takes_the_number_of_one_told_about_is_told_too()
    {
        // A corner of the fence is numbered by its place in the pass's list, so when the corners change (the fence
        // edited, the rig's reach) another corner can take the number of one already told about. It was never told:
        // the warning kept the number as told until the tractor had passed the bend it no longer had (Sourcery on
        // fork #520). The same corner on a new list of the same line stays told.
        var (passes, track) = Setup();
        var c = ConfigurationStore.Instance;
        c.Guidance.GoAroundRadius = 5;
        c.Guidance.GoAroundMargin = 0.3;
        var follower = new GoAroundSpeed.Follower(Wheelbase: 3, MaxSteerDeg: 35, Hold: 4, Mult: 1.5, MinLookAhead: 2);
        var warning = new GoAroundSpeedWarning();
        const double kmh = 15;
        double n = 30;
        GoAroundSpeedWarning.Warning? Drive(ObstacleDetour.Bend bend, IReadOnlyList<Vec3> line, double to)
        {
            for (; n <= to; n += kmh / 3.6 * 0.1)
            {
                var p = line.MinBy(v => Math.Abs(v.Northing - n));
                if (warning.Check(track, 0, bend, line, p.Easting, n, 0, kmh, follower, passes.SafetyMargin) is { } w)
                    return w;
            }
            return null;
        }

        var first = passes.For(track, 0, track.Points, Field(Fence()))!;
        var told = Drive(first, first.Points, 140);
        Assert.That(told, Is.Not.Null, "the first corner is told");
        Assert.That(told!.Value.FenceCorner, Is.True);
        Assert.That(n, Is.LessThan(140), "told before its bend");

        Assert.That(Drive(first, first.Points.ToList(), 140), Is.Null, "the same corner on a new list of the line is not told again");

        var moved = passes.For(track, 0, track.Points, Field(Fence(east: Spike(195, 205))))!;
        Assert.That(moved.FenceCornerRounds.Single().InnerIndex, Is.EqualTo(first.FenceCornerRounds.Single().InnerIndex),
            "the corner now on the pass has the number of the one told about");
        var again = Drive(moved, moved.Points, 260);
        Assert.That(again, Is.Not.Null, "the corner that took its number is told");
        Assert.That(again!.Value.Inner, Is.EqualTo(told.Value.Inner));
        Assert.That(n, Is.LessThan(190), "told before its bend");
    }

    [Test]
    public void A_Go_around_obstacle_of_the_field_keeps_its_place_beside_a_corner()
    {
        // A tree on the pass at y 60, chosen as Go around: gone round and pinned as before, the corner
        // gone round too, after it in the list.
        var (passes, track) = Setup();
        var tree = new BoundaryPolygon
        {
            Points = Enumerable.Range(0, 12).Select(k => new BoundaryPoint(
                PassEasting - 1 + Math.Cos(k * Math.PI / 6), 60 + Math.Sin(k * Math.PI / 6), 0)).ToList(),
            IsHard = true,
            AtObstacle = ObstacleAction.GoRound,
        };
        var boundary = Field(Fence(), tree);
        var bend = passes.For(track, 0, track.Points, boundary)!;

        Assert.That(bend.GoneRound, Has.Count.EqualTo(2), "the tree and the corner");
        Assert.That(bend.GoneRound, Does.Contain(0));
        Assert.That(bend.Rounds.Select(r => r.InnerIndex), Is.EquivalentTo(new[] { 0 }), "only the field's own obstacle is pinned");
        Assert.That(boundary.InnerBoundaries, Has.Count.EqualTo(1), "the field's list is left as it is");
        Assert.That(passes.For(track, 0, track.Points, boundary), Is.SameAs(bend), "the same bend while nothing changed");
    }
}
