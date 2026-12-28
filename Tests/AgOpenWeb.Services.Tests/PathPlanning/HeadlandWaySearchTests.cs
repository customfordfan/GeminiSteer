// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.PathPlanning;
using AgOpenWeb.Services.YouTurn;

namespace AgOpenWeb.Services.Tests.PathPlanning;

/// <summary>
/// The pieces of the way through the headland at a dead end (fork only): the Dubins lengths and
/// poses, the free-ground grid, and the hybrid A* search on a rectangle of a field.
/// </summary>
[TestFixture]
public class HeadlandWaySearchTests
{
    private static Vec2 P(double e, double n) => new(e, n);

    private static List<Vec2> Rect(double e0, double n0, double e1, double n1) =>
        new() { P(e0, n0), P(e1, n0), P(e1, n1), P(e0, n1) };

    [Test]
    public void Every_Dubins_word_ends_on_the_goal()
    {
        var rng = new Random(7);
        Span<DubinsWord> words = stackalloc DubinsWord[DubinsCurve.WordCount];
        for (int trial = 0; trial < 200; trial++)
        {
            var a = new Vec3(rng.NextDouble() * 40, rng.NextDouble() * 40, rng.NextDouble() * 2 * Math.PI);
            var b = new Vec3(rng.NextDouble() * 40, rng.NextDouble() * 40, rng.NextDouble() * 2 * Math.PI);
            double r = 3 + rng.NextDouble() * 8;
            int n = DubinsCurve.Words(a, b, r, words);
            Assert.That(n, Is.GreaterThan(0));
            for (int i = 0; i < n; i++)
            {
                var end = DubinsCurve.PoseAt(in words[i], a, words[i].Length);
                Assert.That(end.Easting, Is.EqualTo(b.Easting).Within(1e-6), $"{words[i].Type} trial {trial}");
                Assert.That(end.Northing, Is.EqualTo(b.Northing).Within(1e-6), $"{words[i].Type} trial {trial}");
                double dh = Math.IEEERemainder(end.Heading - b.Heading, 2 * Math.PI);
                Assert.That(Math.Abs(dh), Is.LessThan(1e-6), $"{words[i].Type} trial {trial}");
            }
        }
    }

    [Test]
    public void The_shortest_Dubins_path_is_as_the_turn_planner_finds_it()
    {
        var a = new Vec3(0, 0, 0);
        var b = new Vec3(10, 0, Math.PI); // a U-turn onto the pass 10 m right, radius 5: a half circle
        Assert.That(DubinsCurve.ShortestLength(a, b, 5), Is.EqualTo(Math.PI * 5).Within(1e-6));
        var c = new Vec3(0, 30, 0); // straight ahead
        Assert.That(DubinsCurve.ShortestLength(a, c, 5), Is.EqualTo(30).Within(1e-6));
    }

    [Test]
    public void A_pose_along_a_right_turn_is_on_its_circle()
    {
        var a = new Vec3(0, 0, 0);
        var b = new Vec3(10, 0, Math.PI);
        var words = new DubinsWord[DubinsCurve.WordCount];
        int n = DubinsCurve.Words(a, b, 5, words);
        var shortest = words.Take(n).OrderBy(w => w.Length).First();
        var mid = DubinsCurve.PoseAt(in shortest, a, shortest.Length / 2);
        Assert.That(mid.Easting, Is.EqualTo(5).Within(1e-6));
        Assert.That(mid.Northing, Is.EqualTo(5).Within(1e-6));
        Assert.That(mid.Heading, Is.EqualTo(Math.PI / 2).Within(1e-6)); // facing east at the top
    }

    [Test]
    public void The_grid_knows_the_fence_the_crop_and_a_hard_obstacle()
    {
        var fence = Rect(0, 0, 100, 100);
        var crop = Rect(10, 10, 90, 90);
        var tree = Rect(40, 94, 42, 96);
        var grid = FreeSpaceGrid.Build(-5, -5, 105, 105, 0.5, fence, crop,
            new[] { new GridObstacle(tree, 1.5, true) }, 5);

        Assert.That(grid.PivotFree(5, 50), Is.True, "the headland");
        Assert.That(grid.PivotFree(50, 50), Is.False, "the crop");
        Assert.That(grid.PivotFree(-2, 50), Is.False, "outside the fence");
        Assert.That(grid.FenceClear(5, 50), Is.EqualTo(5).Within(0.5));
        Assert.That(grid.FenceClear(1, 50), Is.EqualTo(1).Within(0.5));
        Assert.That(grid.FenceClear(-2, 50), Is.EqualTo(0));
        Assert.That(grid.HardClear(41, 90), Is.EqualTo(4).Within(0.5));
        Assert.That(grid.HardClear(41, 95), Is.EqualTo(0));
        Assert.That(grid.HardClear(41, 80), Is.EqualTo(double.PositiveInfinity), "further than asked for");
        Assert.That(grid.PivotFree(41, 92.8), Is.False, "within the tree's room");
        Assert.That(grid.PivotFree(41, 92), Is.True, "past its room");
        Assert.That(grid.InCrop(50, 50), Is.True);
    }

    [Test]
    public void A_point_in_the_crop_in_a_cell_whose_centre_is_outside_is_near_the_crop()
    {
        // The crop's edge at E 10.4, the crop east of it: the cell from E 10 to 10.5 has its centre
        // (10.25) outside, so a point at E 10.45, in the crop, is not in a crop cell. The implement and
        // the rear wheels are kept off the crop by the four cells round them (Sourcery on fork #412).
        var grid = FreeSpaceGrid.Build(-5, -5, 105, 105, 0.5, Rect(0, 0, 100, 100), Rect(10.4, 10, 90, 90),
            Array.Empty<GridObstacle>(), 5);

        Assert.That(grid.InCrop(10.45, 50), Is.False, "its own cell's centre is outside");
        Assert.That(grid.NearCrop(10.45, 50), Is.True, "in the crop");
        Assert.That(grid.NearCrop(10.3, 50), Is.True, "0.1 m outside, a centre round it in the crop");
        Assert.That(grid.NearCrop(9.9, 50), Is.False, "every centre round it outside");
        Assert.That(grid.NearCrop(-10, 50), Is.False, "off the grid");
    }

    [Test]
    public void A_soft_obstacle_keeps_the_pivot_out_and_not_the_implement()
    {
        var fence = Rect(0, 0, 50, 50);
        var stone = Rect(24, 24, 26, 26);
        var grid = FreeSpaceGrid.Build(0, 0, 50, 50, 0.5, fence, null, new[] { new GridObstacle(stone, 2, false) }, 5);
        Assert.That(grid.PivotFree(25, 25), Is.False);
        Assert.That(grid.PivotFree(25, 27.6), Is.False);
        Assert.That(grid.PivotFree(25, 29), Is.True);
        Assert.That(grid.HardClear(25, 25), Is.EqualTo(double.PositiveInfinity));
    }

    [Test]
    public void Worked_crop_is_free_ground_and_a_sliver_painted_is_not()
    {
        // Phase 2: the passes from E 50 to 90 worked, and a strip 0.2 m wide painted at E 30 (a pass's
        // overlap onto the one beside it): that is no pass worked, wherever it lies across the cells.
        var fence = Rect(0, 0, 100, 100);
        var crop = Rect(10, 10, 90, 90);
        static bool Covered(double e, double n) => n >= 10 && n < 90 && ((e >= 50 && e < 90) || (e >= 30 && e < 30.2) || (e >= 35.4 && e < 35.6));
        var grid = FreeSpaceGrid.Build(-5, -5, 105, 105, 0.5, fence, crop, Array.Empty<GridObstacle>(), 5,
            cropRoom: 0.4, covered: Covered);

        Assert.That(grid.PivotFree(70, 50), Is.True, "a pass worked");
        Assert.That(grid.OnWorked(70, 50), Is.True);
        Assert.That(grid.InCrop(70, 50), Is.False, "not crop still to do");
        Assert.That(grid.PivotFree(30.1, 50), Is.False, "a sliver painted is still crop to do");
        Assert.That(grid.InCrop(30.1, 50), Is.True);
        Assert.That(grid.InCrop(35.45, 50) && grid.InCrop(35.55, 50), Is.True, "nor across two cells");
        Assert.That(grid.PivotFree(49.8, 50), Is.False, "the crop still to do beside the passes worked");
        Assert.That(grid.OnWorked(5, 50), Is.False, "the headland is not worked crop");
        Assert.That(grid.WorkedCells, Is.EqualTo(40 * 80 * 4).Within(400), "40 by 80 m of 0.5 m cells");

        // Without the map the whole crop is still to do, as in phase 1.
        var phase1 = FreeSpaceGrid.Build(-5, -5, 105, 105, 0.5, fence, crop, Array.Empty<GridObstacle>(), 5, cropRoom: 0.4);
        Assert.That(phase1.PivotFree(70, 50), Is.False);
        Assert.That(phase1.WorkedCells, Is.Zero);
    }

    // ── The search ──────────────────────────────────────────────────────────

    private static readonly ToolGeometry RearDrill = new(ToolMount.RearFixed, 3, 0, -1.5, 0, 0, 0, 0.5);

    private static HybridAStar.Goal GoalInto(double e, double n, double heading, double runOn = 6)
    {
        var tail = new List<Vec3>();
        for (double d = 0.5; d <= runOn; d += 0.5)
            tail.Add(new Vec3(e + Math.Sin(heading) * d, n + Math.Cos(heading) * d, heading));
        return new HybridAStar.Goal(new Vec3(e, n, heading), 0, tail);
    }

    private static HybridAStar.Request Request(Vec3 start, IReadOnlyList<HybridAStar.Goal> goals, FreeSpaceGrid grid,
        ToolGeometry tool, double radius = 6, double fenceMargin = 1.0) =>
        new(start, goals, radius, grid, new RigFootprint(tool, 2.0, 2.6), fenceMargin, true, 1.0, 1.0, 600);

    /// <summary>The field: 100 by 200 m, a narrow headland at the north end (12 m: the rear implement out of the crop, a 6 m turn, half the implement and its 1 m from the fence), wide ones at the
    /// east (30 m) and south (30 m) sides.</summary>
    private static FreeSpaceGrid DeadEndField(out List<Vec2> fence, out List<Vec2> crop)
    {
        fence = Rect(0, 0, 100, 200);
        crop = Rect(10, 30, 70, 188);
        return FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, fence, crop, Array.Empty<GridObstacle>(), 0);
    }

    [Test]
    public void The_next_pass_beside_in_a_wide_headland_is_reached_by_a_turn()
    {
        var fence = Rect(0, 0, 100, 200);
        var crop = Rect(10, 10, 90, 170);
        var grid = FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, fence, crop, Array.Empty<GridObstacle>(), 0);
        var start = new Vec3(50, 172.5, 0); // the rear implement just out of the crop
        var goal = GoalInto(56, 172, Math.PI);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);

        Assert.That(result, Is.Not.Null, why);
        AssertDrivable(result!, grid, 6);
        Assert.That(result!.Length, Is.LessThan(60), why);
    }

    [Test]
    public void At_a_dead_end_the_way_goes_round_by_the_wide_headlands()
    {
        var grid = DeadEndField(out _, out _);
        var start = new Vec3(63, 190.5, 0); // the pass at E 63 has just left the crop at its north end
        // The next pass, 3 m over, entered from the south end going north.
        var goal = GoalInto(66, 24, 0);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);

        Assert.That(result, Is.Not.Null, why);
        AssertDrivable(result!, grid, 6);
        // It went east into the wide headland and back along the south one.
        Assert.That(result!.Path.Max(p => p.Easting), Is.GreaterThan(70));
        Assert.That(result.Path.Min(p => p.Northing), Is.LessThan(30));
        TestContext.Out.WriteLine($"{why}, {result.Length:F0} m, {result.Milliseconds} ms");
        Assert.That(result.Milliseconds, Is.LessThan(3000));
    }

    [Test]
    public void The_cheaper_goal_is_taken()
    {
        var grid = DeadEndField(out _, out _);
        var start = new Vec3(63, 190.5, 0);
        var far = GoalInto(66, 24, 0);
        var near = GoalInto(20, 24, 0) with { Bias = 0 };
        var biased = far with { Bias = 200 };
        var result = HybridAStar.Search(Request(start, new[] { biased, near }, grid, RearDrill), CancellationToken.None, out string why);
        Assert.That(result, Is.Not.Null, why);
        TestContext.Out.WriteLine($"{why}, {result!.Length:F0} m, {result.Milliseconds} ms");
        Assert.That(result.GoalIndex, Is.EqualTo(1), "the far pass with 200 m added costs more than the near one: " + why);
    }

    /// <summary>The field of phase 2: 88 by 200 m, the crop from E 10 to 94 and N 30 to 188, 2 m of
    /// headland east and west (no room for the rig), 12 m north and 30 m south. The passes from E 66
    /// to 94 are worked when <paramref name="worked"/>.</summary>
    private static FreeSpaceGrid WorkedPassesField(bool worked)
    {
        var fence = Rect(8, 0, 96, 200);
        var crop = Rect(10, 30, 94, 188);
        Func<double, double, bool>? covered = worked ? (e, n) => e >= 66 && e < 94 && n >= 30 && n < 188 : null;
        return FreeSpaceGrid.Build(6, -2, 98, 202, 0.5, fence, crop, Array.Empty<GridObstacle>(), 0,
            cropRoom: 0.4, covered: covered);
    }

    [Test]
    public void With_no_way_in_the_headland_the_way_goes_over_the_passes_worked()
    {
        // The tractor's pass at E 64.5 has left the crop at its north end; the pass still to do beside it
        // (E 61.5) is entered from the south going north. The headlands east and west are too narrow.
        var start = new Vec3(64.5, 190.5, 0);
        var goal = GoalInto(61.5, 24, 0);

        var phase1 = HybridAStar.Search(Request(start, new[] { goal }, WorkedPassesField(false), RearDrill),
            CancellationToken.None, out string why1);
        Assert.That(phase1, Is.Null, "no way in the headland: " + why1);

        var grid = WorkedPassesField(true);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);
        Assert.That(result, Is.Not.Null, why);
        TestContext.Out.WriteLine($"{why}, {result!.Length:F0} m, {result.Worked:F0} m worked, {result.Milliseconds} ms");
        AssertDrivable(result, grid, 6);
        Assert.That(result.Worked, Is.GreaterThan(100), "down the passes worked");
        Assert.That(why, Does.Contain("over passes already worked"));
        // The pivot and the rear wheels (1 m either side) never on the crop still to do before the goal.
        for (int i = 0; i <= result.OnGoalAt; i++)
        {
            var p = result.Path[i];
            double ae = Math.Cos(p.Heading), an = -Math.Sin(p.Heading);
            foreach (double side in new[] { -1.0, 0.0, 1.0 })
                Assert.That(grid.InCrop(p.Easting + side * ae, p.Northing + side * an), Is.False,
                    $"on the crop still to do at {p.Easting + side * ae:F1},{p.Northing + side * an:F1}");
        }
        // The implement over the passes worked is free too: the drill behind the pivot is swept there.
        var swept = ImplementSweptPath.Compute(result.Path.Take(result.OnGoalAt + 1).ToList(), RearDrill);
        Assert.That(swept.RearLeft.Concat(swept.RearRight).Any(c => grid.OnWorked(c.Easting, c.Northing)), Is.True);
    }

    [Test]
    public void The_front_wheels_keep_off_the_crop_still_to_do_but_on_the_pass_the_way_leads_onto()
    {
        // The front wheels are a wheelbase ahead of the pivot and swing out further than the rear ones in
        // a turn (1.5 m outside the pivot's track at a 6 m radius and a 2.6 m wheelbase): only the rear
        // ones were kept off the crop still to do, so a way that weaves between passes still to do over
        // those already worked, or turns towards the crop, could run it down with them (Sourcery on fork
        // #461). Kept off it but on the pass the way leads onto, which they come onto a wheelbase before
        // the pivot does. Over the passes worked, round by the headlands, and onto the pass beside.
        var rig = new RigFootprint(RearDrill, 2.0, 2.6);
        var cases = new (string Name, FreeSpaceGrid Grid, Vec3 Start, HybridAStar.Goal Goal)[]
        {
            ("over the passes worked", WorkedPassesField(true), new Vec3(64.5, 190.5, 0), GoalInto(61.5, 24, 0)),
            ("round by the headlands", DeadEndField(out _, out _), new Vec3(63, 190.5, 0), GoalInto(66, 24, 0)),
            ("onto the pass beside", FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, Rect(0, 0, 100, 200), Rect(10, 10, 90, 170),
                Array.Empty<GridObstacle>(), 0), new Vec3(50, 172.5, 0), GoalInto(56, 172, Math.PI)),
        };
        foreach (var (name, grid, start, goal) in cases)
        {
            var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);
            Assert.That(result, Is.Not.Null, name + ": " + why);
            for (int i = 0; i < result!.OnGoalAt; i++)
            {
                var (rr, rl, fr, fl) = rig.Wheels(result.Path[i]);
                foreach (var (w, front) in new[] { (rr, false), (rl, false), (fr, true), (fl, true) })
                {
                    if (!grid.InCrop(w.Easting, w.Northing)) continue;
                    Assert.That(front && rig.OnPassOf(goal.Pose, w.Easting, w.Northing, RigFootprint.GoalPassSlack), Is.True,
                        $"{name}: a {(front ? "front" : "rear")} wheel on the crop still to do at {w.Easting:F1},{w.Northing:F1} ({why})");
                }
            }
        }
    }

    [Test]
    public void A_front_wheel_on_the_crop_still_to_do_stops_the_way()
    {
        // The tractor in the north headland of the dead end, heading south-west at the crop's corner: the
        // pivot and the rear wheels off the crop, the left front wheel on it.
        var grid = DeadEndField(out _, out _);
        var start = new Vec3(71.0, 190.0, 1.25 * Math.PI);
        var rig = new RigFootprint(RearDrill, 2.0, 2.6);
        var (rr, rl, fr, fl) = rig.Wheels(start);
        Assume.That(grid.PivotFree(start.Easting, start.Northing) && !grid.NearCrop(rr.Easting, rr.Northing)
            && !grid.NearCrop(rl.Easting, rl.Northing), Is.True, "the pivot and the rear wheels off the crop");
        Assume.That(grid.NearCrop(fr.Easting, fr.Northing) || grid.NearCrop(fl.Easting, fl.Northing), Is.True, "a front wheel on it");

        var result = HybridAStar.Search(Request(start, new[] { GoalInto(66, 24, 0) }, grid, RearDrill), CancellationToken.None, out string why);
        TestContext.Out.WriteLine(why);
        Assert.That(result, Is.Null);
        Assert.That(why, Does.Contain("already there, a front wheel on the crop still to do"));
    }

    [Test]
    public void A_way_over_the_passes_worked_a_little_shorter_is_not_taken_for_the_headland()
    {
        // The wide headlands of the dead end, and the passes west of the tractor's (E 46 to 61.5) worked:
        // down them is about 20 m shorter than round by the east headland, but it is 160 m over worked
        // crop, which counts twice. The headland is taken.
        var fence = Rect(0, 0, 100, 200);
        var crop = Rect(10, 30, 70, 188);
        var grid = FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, fence, crop, Array.Empty<GridObstacle>(), 0,
            cropRoom: 0.4, covered: (e, n) => e >= 46 && e < 61.5 && n >= 30 && n < 188);
        var start = new Vec3(63, 190.5, 0);
        var goal = GoalInto(66, 24, 0);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);

        Assert.That(result, Is.Not.Null, why);
        TestContext.Out.WriteLine($"{why}, {result!.Length:F0} m, {result.Milliseconds} ms");
        Assert.That(result.Worked, Is.Zero, why);
        Assert.That(result.Path.Max(p => p.Easting), Is.GreaterThan(70), "round by the east headland");
    }

    [Test]
    public void With_no_room_anywhere_there_is_no_way()
    {
        var fence = Rect(0, 0, 100, 200);
        var crop = Rect(3, 3, 97, 197); // 3 m all round: the tractor turns no tighter than 6 m
        var grid = FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, fence, crop, Array.Empty<GridObstacle>(), 0);
        var start = new Vec3(50, 198, 0);
        var goal = GoalInto(53, 4, 0);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);
        Assert.That(result, Is.Null);
        TestContext.Out.WriteLine(why);
    }

    [Test]
    public void A_wide_front_boom_keeps_its_distance_from_the_fence()
    {
        var grid = DeadEndField(out _, out _);
        var boom = new ToolGeometry(ToolMount.FrontFixed, 8, 0, 4.5, 0, 0, 0, 0.5);
        var start = new Vec3(63, 190.5, 0);
        var goal = GoalInto(66, 24, 0);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, boom, radius: 8), CancellationToken.None, out string why);

        // The boom 4.5 m ahead and 4 m each side can't turn east in a 12 m headland: no way.
        Assert.That(result, Is.Null, why);
    }

    [Test]
    public void A_trailed_drill_is_followed_round_the_way()
    {
        // A 20 m headland at the north end: the drill is 7 m behind the pivot, out of the crop first.
        var fence = Rect(0, 0, 100, 200);
        var grid = FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, fence, Rect(10, 30, 70, 180), Array.Empty<GridObstacle>(), 0);
        var drill = new ToolGeometry(ToolMount.Trailing, 3, 0, -1.5, 4.15, 1.6, 0, 1.0);
        var start = new Vec3(63, 187.5, 0);
        var goal = GoalInto(66, 24, 0);
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, drill), CancellationToken.None, out string why);
        Assert.That(result, Is.Not.Null, why);
        AssertDrivable(result!, grid, 6);

        // The drill swept along the way stays inside the fence.
        var swept = ImplementSweptPath.Compute(result!.Path, drill);
        foreach (var c in swept.RearLeft.Concat(swept.RearRight).Concat(swept.FrontLeft).Concat(swept.FrontRight))
            Assert.That(grid.FenceClear(c.Easting, c.Northing), Is.GreaterThan(0.4));
    }

    [TestCase(ToolMount.Trailing, 60, 95)] // on full lock the drill settles near 104°, a TBT tank near 60°
    [TestCase(ToolMount.TBT, 45, 55)]
    public void The_way_s_rig_holds_a_trailed_implement_at_its_largest_angle_as_the_map_does(ToolMount mount, double limitDeg, double freeAbove)
    {
        // Sourcery on fork #439: the way's rig followed the implement past the angle where its drawbar touches the tyre.
        double deg = Math.PI / 180, r = 2.7 / Math.Tan(35 * deg);
        var path = new List<Vec3>();
        for (int i = 0; i < 40; i++) path.Add(new Vec3(0, i * 0.2, 0));
        for (int i = 1; i <= 400; i++) { double a = i * 0.2 / r; path.Add(new Vec3(r - r * Math.Cos(a), 7.8 + r * Math.Sin(a), a % (2 * Math.PI))); }
        for (int i = 0; i < path.Count - 1; i++) // each pose heading to the next point, as the swept path reads it
            path[i] = new Vec3(path[i].Easting, path[i].Northing, Norm(Math.Atan2(path[i + 1].Easting - path[i].Easting, path[i + 1].Northing - path[i].Northing)));
        path[^1] = new Vec3(path[^1].Easting, path[^1].Northing, path[^2].Heading);

        double worst = 0, worstFree = 0, apart = 0;
        foreach (double maxDeg in new[] { 0.0, limitDeg })
        {
            var tool = new ToolGeometry(mount, 3.0, 0, -1.70, 4.15, -1.6, 2.5, 2.6, maxDeg * deg);
            var rig = new RigFootprint(tool, 1.8, 2.7);
            var swept = ImplementSweptPath.Compute(path, tool);
            var s = rig.Seed(path[0]);
            for (int i = 0; i < path.Count; i++)
            {
                if (i > 0) s = rig.Advance(in s, path[i]);
                var front = new Vec2((swept.FrontLeft[i].Easting + swept.FrontRight[i].Easting) / 2, (swept.FrontLeft[i].Northing + swept.FrontRight[i].Northing) / 2);
                apart = Math.Max(apart, Math.Abs(front.Easting - s.ToolE) + Math.Abs(front.Northing - s.ToolN));
                // What pulls the held part: the pin, from the tractor; its angle to the tractor.
                double pinE = path[i].Easting - Math.Sin(path[i].Heading) * 1.70, pinN = path[i].Northing - Math.Cos(path[i].Heading) * 1.70;
                double partE = mount == ToolMount.TBT ? s.TankE : s.ToolE, partN = mount == ToolMount.TBT ? s.TankN : s.ToolN;
                double off = Math.Abs(Math.IEEERemainder(Math.Atan2(pinE - partE, pinN - partN) - path[i].Heading, 2 * Math.PI)) / deg;
                if (maxDeg > 0) worst = Math.Max(worst, off); else worstFree = Math.Max(worstFree, off);
            }
        }
        Assert.Multiple(() =>
        {
            Assert.That(apart, Is.LessThan(1e-6), "the way's rig puts the implement where the U-turn model and the map do");
            Assert.That(worstFree, Is.GreaterThan(freeAbove), "free, it swings past the limit on full lock");
            Assert.That(worst, Is.EqualTo(limitDeg).Within(0.01), "held at it");
        });
    }

    private static double Norm(double h) => h < 0 ? h + 2 * Math.PI : h;

    [Test]
    public void A_pass_with_no_room_for_the_rig_is_not_searched_for()
    {
        // The pass still to do runs 2 m from the west fence: the 3 m implement on it is 0.5 m from the
        // fence, where it keeps 1 m. No way can end on it, and the search said so at once instead of
        // looking until its time ran out (3 s a try on Tapada da Casa, the farm job harness, 1 Dec 2026).
        var grid = DeadEndField(out _, out _);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = HybridAStar.Search(Request(new Vec3(63, 190.5, 0), new[] { GoalInto(2, 24, 0) }, grid, RearDrill),
            CancellationToken.None, out string why);
        clock.Stop();
        TestContext.Out.WriteLine($"{why}, {clock.ElapsedMilliseconds} ms");
        Assert.That(result, Is.Null);
        Assert.That(why, Is.EqualTo("no room for the rig on any pass still to do near"));
        Assert.That(clock.ElapsedMilliseconds, Is.LessThan(500));
    }

    /// <summary>Two rooms joined by a neck <paramref name="neck"/> m wide, N 90 to 100, and no crop: the tractor in the
    /// north room (E 20-60, N 100-130) on the neck's line going south, the goal a pass along the south room's west fence (E 2
    /// going south: the 3 m implement 0.5 m from the fence, where the way keeps 1 m).</summary>
    private static FreeSpaceGrid NeckField(double neck)
    {
        var fence = new List<Vec2>
        {
            P(0, 0), P(60, 0), P(60, 90), P(30 + neck, 90), P(30 + neck, 100), P(60, 100), P(60, 130), P(20, 130),
            P(20, 100), P(30, 100), P(30, 90), P(0, 90),
        };
        return FreeSpaceGrid.Build(-2, -2, 62, 132, 0.25, fence, null, Array.Empty<GridObstacle>(), 0);
    }

    /// <summary>The clearance a goal's pass keeps from a hard fence (a pass done driven back along, nearer the fence
    /// than the way keeps) holds on that pass alone (Sourcery on fork #511): through a neck elsewhere that leaves the
    /// implement 0.7 m each side the way keeps the request's 1 m, so there is none; given to the whole request, as the
    /// search did, the way went through it.</summary>
    [Test]
    public void A_goal_s_own_fence_clearance_holds_on_its_pass_and_not_in_a_neck_elsewhere()
    {
        var grid = NeckField(4.4);
        var start = new Vec3(32.2, 115, Math.PI);
        var goal = GoalInto(2, 50, Math.PI) with { NearFenceMargin = 0.3 };

        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);
        TestContext.Out.WriteLine(why);
        Assert.That(result, Is.Null, "no way through the neck at 1 m");
        Assert.That(HeadlandWaySearch.TimedOut(why), Is.False, "none at all, not out of time: " + why);

        var wholeWay = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill, fenceMargin: 0.3),
            CancellationToken.None, out string whyWhole);
        Assert.That(wholeWay, Is.Not.Null, "with 0.3 m kept all along the way goes through the neck: " + whyWhole);
    }

    /// <summary>With room in the neck the way leads onto the pass along the fence, and keeps 1 m from the fence
    /// everywhere but on that pass; without the pass's own clearance no way could end on it.</summary>
    [Test]
    public void A_goal_s_own_fence_clearance_lets_the_way_onto_its_pass()
    {
        var grid = NeckField(6.0);
        var start = new Vec3(33, 115, Math.PI);
        var plain = GoalInto(2, 50, Math.PI);

        Assert.That(HybridAStar.Search(Request(start, new[] { plain }, grid, RearDrill), CancellationToken.None, out string whyPlain),
            Is.Null);
        Assert.That(whyPlain, Is.EqualTo("no room for the rig on any pass still to do near"));

        var goal = plain with { NearFenceMargin = 0.3 };
        var result = HybridAStar.Search(Request(start, new[] { goal }, grid, RearDrill), CancellationToken.None, out string why);
        Assert.That(result, Is.Not.Null, why);
        AssertDrivable(result!, grid, 6);
        var rig = new RigFootprint(RearDrill, 2.0, 2.6);
        var pts = new Vec2[rig.MaxImplementPoints];
        var state = rig.Seed(result!.Path[0]);
        double tailAlong = goal.Pose.Northing - goal.Tail[^1].Northing; // going south
        double nearestOff = double.PositiveInfinity, nearestOn = double.PositiveInfinity;
        for (int i = 0; i < result.Path.Count; i++)
        {
            if (i > 0) state = rig.Advance(in state, result.Path[i]);
            int k = rig.ImplementPoints(in state, result.Path[i], pts);
            for (int j = 0; j < k; j++)
            {
                double fc = grid.FenceClear(pts[j].Easting, pts[j].Northing);
                if (rig.InPassBand(goal.Pose, tailAlong, pts[j].Easting, pts[j].Northing, RigFootprint.GoalPassSlack))
                    nearestOn = Math.Min(nearestOn, fc);
                else
                    nearestOff = Math.Min(nearestOff, fc);
            }
        }
        TestContext.Out.WriteLine($"{why}: {result.Length:F0} m, nearest the fence {nearestOff:F2} m off the pass, {nearestOn:F2} m on it");
        // The search looks at its poses every 0.5 m and gives the path every 0.25 m: a point between can be a little nearer.
        Assert.That(nearestOff, Is.GreaterThanOrEqualTo(1.0 - 0.05), "the request's clearance off the pass");
        Assert.That(nearestOn, Is.LessThan(1.0).And.GreaterThanOrEqualTo(0.3), "the pass's own on it");
    }

    [Test]
    public void A_way_that_cannot_leave_its_start_says_what_stops_it()
    {
        // The tractor 4.5 m from the north fence, facing it: a step on in any direction takes its front
        // wheels nearer the fence than they keep. The log said only "no way through (1 poses)" (every
        // dead end of the farm job harness on Tapada da Casa, 1 Dec 2026).
        var grid = DeadEndField(out _, out _);
        var result = HybridAStar.Search(Request(new Vec3(63, 195.5, 0), new[] { GoalInto(66, 24, 0) }, grid, RearDrill),
            CancellationToken.None, out string why);
        TestContext.Out.WriteLine(why);
        Assert.That(result, Is.Null);
        Assert.That(why, Does.StartWith("no way on from where it starts: "));
        Assert.That(why, Does.Contain("straight on, the front wheels"));
    }

    [Test]
    public void A_cancelled_search_stops()
    {
        var grid = DeadEndField(out _, out _);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = HybridAStar.Search(Request(new Vec3(63, 190.5, 0), new[] { GoalInto(66, 24, 0) }, grid, RearDrill),
            cts.Token, out string why);
        Assert.That(result, Is.Null);
        Assert.That(why, Is.EqualTo("cancelled"));
    }

    /// <summary>Points about 0.25 m apart, never bent tighter than the radius (a little slack for the
    /// joins), the pivot on free ground up to the goal.</summary>
    private static void AssertDrivable(HybridAStar.Result result, FreeSpaceGrid grid, double radius)
    {
        var path = result.Path;
        for (int i = 1; i < path.Count; i++)
        {
            double step = Math.Sqrt(Math.Pow(path[i].Easting - path[i - 1].Easting, 2) + Math.Pow(path[i].Northing - path[i - 1].Northing, 2));
            Assert.That(step, Is.LessThan(0.6), $"gap at {i}");
        }
        for (int i = 2; i < path.Count; i++)
        {
            double h1 = Math.Atan2(path[i - 1].Easting - path[i - 2].Easting, path[i - 1].Northing - path[i - 2].Northing);
            double h2 = Math.Atan2(path[i].Easting - path[i - 1].Easting, path[i].Northing - path[i - 1].Northing);
            double dh = Math.Abs(Math.IEEERemainder(h2 - h1, 2 * Math.PI));
            double ds1 = Math.Sqrt(Math.Pow(path[i - 1].Easting - path[i - 2].Easting, 2) + Math.Pow(path[i - 1].Northing - path[i - 2].Northing, 2));
            double ds2 = Math.Sqrt(Math.Pow(path[i].Easting - path[i - 1].Easting, 2) + Math.Pow(path[i].Northing - path[i - 1].Northing, 2));
            if (ds1 < 0.05 || ds2 < 0.05) continue;
            Assert.That(dh / ((ds1 + ds2) / 2), Is.LessThan(1.05 / radius), $"too tight at {i}");
        }
        for (int i = 0; i <= result.OnGoalAt; i++)
            Assert.That(grid.PivotFree(path[i].Easting, path[i].Northing), Is.True, $"pivot in the crop at {i}");
    }

    [Test]
    public void A_narrow_tongue_of_crop_between_the_implement_s_points_is_found()
    {
        // The search and the cycle's check look at a 4 m implement a metre apart across it (E -2, -1, 0, 1, 2 here):
        // a tongue of crop 0.3 m wide between two of those points was swept over unseen (Sourcery on fork #486).
        var rig = new RigFootprint(new ToolGeometry(ToolMount.RearFixed, 4, 0, -1.5, 0, 0, 0, 0.5), 2.0, 2.6);
        var path = Enumerable.Range(0, 81).Select(i => new Vec3(0, i * 0.25, 0)).ToList();
        var tongue = Rect(0.35, 5, 0.65, 15);
        var pts = new Vec2[rig.MaxImplementPoints];
        var index = PolygonSlabIndex.Build(tongue)!;
        var state = rig.Seed(path[0]);
        bool sparseSeesIt = false;
        for (int i = 0; i < path.Count; i++)
        {
            if (i > 0) state = rig.Advance(in state, path[i]);
            int k = rig.ImplementPoints(in state, path[i], pts);
            for (int j = 0; j < k; j++) sparseSeesIt |= index.Contains(pts[j].Easting, pts[j].Northing);
        }
        Assert.That(sparseSeesIt, Is.False, "the points a metre apart miss it");

        string? over = HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, tongue, covered: null);

        Assert.That(over, Does.StartWith("the implement over the crop at 0.5,"));
        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, tongue, covered: (_, _) => true),
            Is.Null, "worked crop is free to cross");
        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, Rect(2.2, 5, 4, 15), covered: null),
            Is.Null, "crop beside the implement");
        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, Rect(1.95, 5, 4, 15), covered: null),
            Is.Null, "the implement's edge 5 cm over the crop's: within the slack, as the cycle's check");
    }
    [Test]
    public void Crop_the_body_s_side_swings_over_is_found()
    {
        // A 4 m implement with a body 2 m long behind the tractor (E -2 to 2, N -3.5 to -1.5), swung round to the
        // left about the pivot, as in a tight turn: its right side comes over a patch of crop beside it. The front
        // edge's points turn within 2.5 m of the pivot and the rear edge's from 3.5 m out, and the patch lies between:
        // only the body's side comes over it, which was not followed (Sourcery on fork #525).
        var rig = new RigFootprint(new ToolGeometry(ToolMount.RearFixed, 4, 0, -1.5, 0, 0, 0, 2.0), 2.0, 2.6);
        var path = Enumerable.Range(0, 16).Select(i => new Vec3(0, 0, -0.01 * i)).ToList();
        var patch = Rect(2.1, -2.45, 2.45, -1.95);
        var pts = new Vec2[rig.MaxImplementPoints];
        var index = PolygonSlabIndex.Build(patch)!;
        bool edgesSeeIt = false;
        foreach (var pose in path)
        {
            int k = rig.ImplementPoints(rig.Seed(pose), pose, pts);
            for (int j = 0; j < k; j++)
            {
                double r = Math.Sqrt(pts[j].Easting * pts[j].Easting + pts[j].Northing * pts[j].Northing);
                Assert.That(r, Is.LessThan(2.51).Or.GreaterThan(3.49), "an edge's point turns nearer the pivot or further out than the patch");
                edgesSeeIt |= index.Contains(pts[j].Easting, pts[j].Northing);
            }
        }
        Assert.That(edgesSeeIt, Is.False, "the edges' own points miss it");

        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, patch, covered: null),
            Does.StartWith("the implement over the crop at 2."));
        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, Rect(2.6, -2.45, 2.95, -1.95), covered: null),
            Is.Null, "crop the side does not reach");
    }

    [Test]
    public void Crop_under_the_body_where_the_way_starts_is_found()
    {
        // The same implement driven 1 m straight on: a patch of crop under its body, between the front edge (N -1.5
        // to -0.5 on the way) and the rear one (N -3.5 to -2.5), and between two of the points across it. Neither
        // edge comes to it in that metre (Sourcery on fork #525: the ground between the edges was not looked at).
        var rig = new RigFootprint(new ToolGeometry(ToolMount.RearFixed, 4, 0, -1.5, 0, 0, 0, 2.0), 2.0, 2.6);
        var path = Enumerable.Range(0, 5).Select(i => new Vec3(0, i * 0.25, 0)).ToList();

        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, Rect(0.35, -2.3, 0.65, -1.8), covered: null),
            Does.StartWith("the implement over the crop at 0.5,"));
        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, Rect(0.35, -4.4, 0.65, -3.9), covered: null),
            Is.Null, "crop behind the body");
        var line = new RigFootprint(new ToolGeometry(ToolMount.RearFixed, 4, 0, -1.5, 0, 0, 0, 0.0), 2.0, 2.6);
        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, line, Rect(0.35, -2.3, 0.65, -1.8), covered: null),
            Is.Null, "an implement with no length is its working line: nothing under a body");
    }

    [Test]
    public void The_goal_s_pose_is_looked_at_and_the_run_into_the_crop_after_it_is_not()
    {
        // A way straight north, a point every 0.5 m, its goal's pose at N 10 (the 21st point) and 4 m of the pass it
        // leads onto after it. The implement's front edge is 1.5 m behind the pivot: at N 8 one point before the goal
        // and at N 8.5 at the goal. A tongue of crop from N 8.15 is touched at the goal's pose only, and the pose
        // was left out (Sourcery on fork #525).
        var rig = new RigFootprint(new ToolGeometry(ToolMount.RearFixed, 4, 0, -1.5, 0, 0, 0, 0.5), 2.0, 2.6);
        var path = Enumerable.Range(0, 29).Select(i => new Vec3(0, i * 0.5, 0)).ToList();
        const int goalAt = 20;

        Assert.That(HeadlandWaySearch.ImplementOverCrop(path, 0, goalAt, rig, Rect(0.35, 8.15, 0.65, 9.2), covered: null),
            Is.Null, "to the point before the goal's pose, the tongue is not touched");
        Assert.That(HeadlandWaySearch.WayOverCrop(path, 0, goalAt, rig, Rect(0.35, 8.15, 0.65, 9.2), covered: null),
            Does.StartWith("the implement over the crop at 0.5,"), "at the goal's pose it is");
        Assert.That(HeadlandWaySearch.WayOverCrop(path, 0, goalAt, rig, Rect(0.35, 8.75, 0.65, 14), covered: null),
            Is.Null, "the pass the way leads onto, after the goal's pose, is its own crop");
    }

    [Test]
    public void The_close_look_at_the_implement_s_ground_stops_when_the_search_is_cancelled()
    {
        var rig = new RigFootprint(new ToolGeometry(ToolMount.RearFixed, 4, 0, -1.5, 0, 0, 0, 2.0), 2.0, 2.6);
        var path = Enumerable.Range(0, 81).Select(i => new Vec3(0, i * 0.25, 0)).ToList();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            HeadlandWaySearch.ImplementOverCrop(path, 0, path.Count, rig, Rect(30, 5, 34, 15), covered: null, cts.Token));
    }
}

[TestFixture, Explicit("prints how the search does")]
public class HeadlandWaySearchBench
{
    [Test]
    public void Bench()
    {
        var fence = new List<Vec2> { new(0, 0), new(100, 0), new(100, 200), new(0, 200) };
        var crop = new List<Vec2> { new(10, 30), new(70, 30), new(70, 189), new(10, 189) };
        var grid = FreeSpaceGrid.Build(-2, -2, 102, 202, 0.5, fence, crop, Array.Empty<GridObstacle>(), 0);
        var tool = new ToolGeometry(ToolMount.RearFixed, 3, 0, -1.5, 0, 0, 0, 0.5);
        foreach (var (e, n, h) in new[] { (20.0, 24.0, 0.0), (66.0, 24.0, 0.0), (40.0, 24.0, 0.0), (13.0, 188.0, Math.PI) })
        {
            var tail = new List<Vec3>();
            var goal = new HybridAStar.Goal(new Vec3(e, n, h), 0, tail);
            var q = new HybridAStar.Request(new Vec3(63, 190.5, 0), new[] { goal }, 6, grid, new RigFootprint(tool, 2, 2.6), 1, true, 1, 1, 600);
            var res = HybridAStar.Search(q, CancellationToken.None, out string why);
            TestContext.Out.WriteLine($"goal {e},{n}: {why}; {res?.Length:F0} m in {res?.Milliseconds} ms");
        }
    }

}
