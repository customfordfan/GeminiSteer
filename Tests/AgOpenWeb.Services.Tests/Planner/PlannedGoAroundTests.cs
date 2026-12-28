// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.YouTurn.Planner;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Planner;

/// <summary>
/// A tree chosen as Go around on a pass, with the search planner making the turns (fork only). The planner goes round
/// an obstacle on a pass itself, whatever its choice: the stretch that ends at it is followed by the rest of the pass,
/// the same way (<see cref="PassOrder"/>). The fork's own bend round a Go around obstacle was steered beside it: after
/// the planner's way round handed back, the guidance aimed at the bend on the tree's other side, 7.8 to 19.8 m off,
/// and the wheels went to full lock (40°); with a 12 m wide tree the bend had moved the tractor 0.41 m off the pass
/// before the way round began. With the planner no open pass is bent (<c>GoAroundPasses.ByThePlanner</c>).
/// </summary>
[TestFixture]
public class PlannedGoAroundTests
{
    private const double TreeE = 100, TreeN = 150;

    // A 200 x 300 m field, a round tree on the AB line, across pass 0 (half a pass east of it), a soft fence.
    private static CorpusCase Case(string rigName, double treeRadius)
    {
        var fence = new List<Vec2> { new(0, 0), new(200, 0), new(200, 300), new(0, 300) };
        var tree = Enumerable.Range(0, 16)
            .Select(i => new Vec2(TreeE + treeRadius * Math.Sin(i * Math.PI / 8), TreeN + treeRadius * Math.Cos(i * Math.PI / 8)))
            .ToList();
        var field = new CorpusField("One tree", fence, new List<IReadOnlyList<Vec2>> { tree },
            new List<(string, IReadOnlyList<Vec3>)> { ("AB", new List<Vec3> { new(100, 10, 0), new(100, 290, 0) }) });
        return new CorpusCase(field, 0, PlannerCorpus.Rigs.Single(r => r.Name == rigName), false, new TurnMode(TurnOrder.Normal), "normal");
    }

    // The field's obstacles given again with a choice: the host sends the boundary with every edit.
    private static void Choose(PlannedTurnRig rig, ObstacleAction at, bool hard = false)
    {
        var fence = rig.Case.Field.Fence;
        rig.Pipeline.SetBoundary(new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(), IsHard = rig.Case.Hard },
            InnerBoundaries = rig.Case.Field.Obstacles.Select(o => new BoundaryPolygon
            {
                Points = o.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(), AtObstacle = at, IsHard = hard,
            }).ToList(),
        });
    }

    // Pass 0's line: half a pass east of the AB line, so the tree reaches a metre over it.
    private static double PassEasting(PlannedTurnRig rig) =>
        rig.Planner!.PointOn(0, rig.Planner.Stretches(0)[0].Entry(Along.WithTrack), Along.WithTrack).Easting;

    private sealed record Drive(List<Vec2> Track, double SteerAfterWayRound, List<(int From, int To)> Turns, List<string> Notices);

    // From 5 m into pass 0 until the second turn ends: the way round the tree, then the U-turn at the north end.
    private static Drive DriveRound(string rigName, double treeRadius, ObstacleAction at)
    {
        using var rig = new PlannedTurnRig(Case(rigName, treeRadius));
        Choose(rig, at);
        var on = rig.Planner!.Stretches(0)[0];
        Assert.That(on.EndAhead(Along.WithTrack).Cause, Is.EqualTo(EndCause.Obstacle), "pass 0's first stretch ends at the tree");
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        var track = new List<Vec2>();
        double steer = 0;
        for (int i = 0; i < 1500; i++)
        {
            var r = rig.Fix();
            track.Add(rig.Position);
            bool turning = r.YouTurn?.IsExecuting == true;
            // Back on pass 0 after the way round, until the U-turn at its north end.
            if (rig.Turns.Count == 1 && !turning && rig.Position.Northing < 220)
                steer = Math.Max(steer, Math.Abs(rig.Pipeline.SimulatorSteerAngle));
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
            if (rig.Turns.Count >= 2 && !turning) break;
        }
        return new Drive(track, steer, rig.Turns.Select(t => (t.From, t.To)).ToList(), rig.Notices.Select(n => n.Text).ToList());
    }

    [TestCase("6m-r6", 2.0)]
    [TestCase("6m-r6", 6.0)]
    [TestCase("12m-r8", 6.0)]
    public void A_go_around_tree_is_driven_round_as_the_planner_drives_round_any_obstacle(string rigName, double treeRadius)
    {
        var uTurn = DriveRound(rigName, treeRadius, ObstacleAction.Turn);
        var goRound = DriveRound(rigName, treeRadius, ObstacleAction.GoRound);
        Assert.Multiple(() =>
        {
            Assert.That(uTurn.Turns, Has.Count.EqualTo(2), "the way round and the U-turn at the north end");
            Assert.That(uTurn.Turns[0], Is.EqualTo((0, 0)), "the way round: back onto pass 0");
            Assert.That(goRound.Turns, Is.EqualTo(uTurn.Turns), "the same turns with the tree chosen as Go around");
            Assert.That(goRound.Track.Count, Is.EqualTo(uTurn.Track.Count), "as many fixes");
            double apart = goRound.Track.Zip(uTurn.Track, (a, b) => Math.Sqrt(Math.Pow(a.Easting - b.Easting, 2) + Math.Pow(a.Northing - b.Northing, 2))).Max();
            Assert.That(apart, Is.LessThan(0.01), "the tractor's track is the same, fix for fix");
            // The bend steered after the way round took the wheels to the 40° lock.
            Assert.That(goRound.SteerAfterWayRound, Is.LessThan(25), "back on the pass the wheels stay well off the lock");
            Assert.That(goRound.Notices, Is.EqualTo(uTurn.Notices), "the operator is told the same");
        });
    }

    // Six round trees of 2 m on and beside the AB line, one after another along the passes (a tester's olive grove's
    // kind of field; the farm jobs on 13 Dec 2026).
    private static CorpusCase Trees(string rigName)
    {
        var fence = new List<Vec2> { new(0, 0), new(200, 0), new(200, 300), new(0, 300) };
        var centres = new[] { (103.0, 120.0), (103.0, 160.0), (109.0, 200.0), (97.0, 140.0), (115.0, 230.0), (91.0, 100.0) };
        var trees = centres.Select(c => (IReadOnlyList<Vec2>)Enumerable.Range(0, 16)
            .Select(i => new Vec2(c.Item1 + 2 * Math.Sin(i * Math.PI / 8), c.Item2 + 2 * Math.Cos(i * Math.PI / 8))).ToList()).ToList();
        var field = new CorpusField("Trees", fence, trees,
            new List<(string, IReadOnlyList<Vec3>)> { ("AB", new List<Vec3> { new(100, 10, 0), new(100, 290, 0) }) });
        return new CorpusCase(field, 0, PlannerCorpus.Rigs.Single(r => r.Name == rigName), false, new TurnMode(TurnOrder.Normal), "normal");
    }

    // From 5 m into pass 0 for as many turns, the tree's choice given: every fix's place, and whether a pass was
    // bent for it. AutoSteer stays on, but where the planner itself told the operator no turn fits at the tree ahead
    // and the obstacle ahead with no turn before it takes AutoSteer off there (the fork's guard doing its work): the
    // drive ends at that stop, which is returned.
    private static (List<Vec2> Track, int BentFixes, List<(int From, int To)> Turns, List<string> Notices, string? Stop) DriveTrees(
        string rigName, ObstacleAction at, int turns)
    {
        using var rig = new PlannedTurnRig(Trees(rigName));
        Choose(rig, at);
        rig.PutOn(0, rig.Planner!.Stretches(0)[0].Entry(Along.WithTrack) + 5, Along.WithTrack);
        var track = new List<Vec2>();
        int bent = 0;
        string? stop = null;
        for (int i = 0; i < 6000; i++)
        {
            var r = rig.Fix();
            track.Add(rig.Position);
            if (!rig.Pipeline.GoAround.ByThePlanner) bent++;
            if (!rig.AutoSteerOn)
            {
                stop = r.DisengageReason;
                Assert.That(stop, Does.EndWith("ahead and no U-turn before it. Steer by hand."), $"{at}: AutoSteer on at fix {i}: {stop}");
                Assert.That(rig.Notices.Select(n => n.Text), Has.Some.Contains("No turn fits"),
                    $"{at}: AutoSteer off at fix {i} only where the planner said no turn fits: {stop}");
                break;
            }
            if (rig.Turns.Count >= turns && r.YouTurn?.IsExecuting != true) break;
        }
        Assert.That(rig.Turns, Has.Count.GreaterThanOrEqualTo(stop == null ? turns : 1), $"{at}: {turns} turns driven, or the way round before a stop");
        return (track, bent, rig.Turns.Select(t => (t.From, t.To)).ToList(), rig.Notices.Select(n => n.Text).Distinct().ToList(), stop);
    }

    // Since official #1090 (16 Dec 2026: the way round an obstacle has no loop and works the pass up to it) the 12 m rig
    // goes round the first tree onto the rest of pass 0, where the planner finds no turn at the next tree and says so;
    // before, it turned onto pass -1 at the first tree. The drive is compared up to that stop.
    [TestCase("6m-r6", 8)]
    [TestCase("12m-r8", 6)]
    public void Each_planner_turn_s_last_fix_leaves_the_passes_unbent(string rigName, int turns)
    {
        // The fix one of the planner's turns ends on found no place for the planner (a turn was being driven as it
        // began), so it was taken for a fix with no planner: the pass was bent round the Go around trees for it, the
        // bend's pin round the next tree kept it bent until that tree was passed, and the net under the bend took
        // AutoSteer off just after a way round ("Inner 4 ahead and the tractor off the line round it", fix 554 with the
        // 6 m rig). On a tester's fields the bent line also passed the planner's next turn by. Now the turn's last fix is
        // the planner's, and the trees chosen Go around are driven as chosen U-turn, fix for fix (fork only).
        var uTurn = DriveTrees(rigName, ObstacleAction.Turn, turns);
        var goRound = DriveTrees(rigName, ObstacleAction.GoRound, turns);
        Assert.Multiple(() =>
        {
            Assert.That(goRound.BentFixes, Is.Zero, "no fix with the passes bent while the planner makes the turns");
            Assert.That(uTurn.BentFixes, Is.Zero, "nor with the trees chosen U-turn");
            Assert.That(goRound.Turns, Is.EqualTo(uTurn.Turns), "the same turns with the trees chosen Go around");
            Assert.That(goRound.Track.Count, Is.EqualTo(uTurn.Track.Count), "as many fixes");
            double apart = goRound.Track.Zip(uTurn.Track, (a, b) => Math.Sqrt(Math.Pow(a.Easting - b.Easting, 2) + Math.Pow(a.Northing - b.Northing, 2))).Max();
            Assert.That(apart, Is.LessThan(0.01), "the tractor's track is the same, fix for fix");
            Assert.That(goRound.Notices, Is.EqualTo(uTurn.Notices), "the operator is told the same");
            Assert.That(goRound.Stop, Is.EqualTo(uTurn.Stop), "and stopped at the same place for the same reason, if at all");
            Assert.That(goRound.Notices.Where(n => n.Contains("No room to go around")), Is.Empty,
                "no \"No room to go around\" with the planner going round the trees");
        });
    }

    [Test]
    public void A_planner_made_again_under_a_turn_keeps_the_turn_s_last_fix_unbent()
    {
        // An obstacle added far off while the planner drives its way round the first tree makes the planner again (on
        // the cycle's thread here, so made at once) under the turn. The fix the turn ends on still counts for the
        // planners, so the passes are not bent for it: one bent fix sets a pin round the next tree that keeps them bent
        // until it is passed (Sourcery's second review of fork #679).
        using var rig = new PlannedTurnRig(Trees("6m-r6"));
        Choose(rig, ObstacleAction.GoRound);
        rig.PutOn(0, rig.Planner!.Stretches(0)[0].Entry(Along.WithTrack) + 5, Along.WithTrack);
        var before = rig.Planner;
        int turningFixes = 0, bent = 0;
        bool remade = false;
        for (int i = 0; i < 6000 && rig.Turns.Count < 2; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
            if (r.YouTurn?.IsExecuting == true && ++turningFixes == 5)
            {
                AddHardObstacle(rig, ObstacleAction.GoRound, new Vec3(20, 20, 0), 2);
                remade = true;
            }
            if (remade && !rig.Pipeline.GoAround.ByThePlanner) bent++;
        }
        Assert.Multiple(() =>
        {
            Assert.That(remade, Is.True, "the obstacle was added during the planner's way round");
            Assert.That(rig.Planner, Is.Not.SameAs(before), "the planner was made again");
            Assert.That(rig.Turns, Has.Count.GreaterThanOrEqualTo(2), "the way round ended and the next turn was driven");
            Assert.That(bent, Is.Zero, "no fix with the passes bent after the planner was made again");
        });
    }

    [Test]
    public void With_u_turns_off_the_go_around_bend_steers_round_the_tree()
    {
        // The planner makes no turn with automatic U-turns off, so the pass is bent round the tree as with the method
        // before it (fork only).
        using var rig = new PlannedTurnRig(Case("6m-r6", 2.0));
        Choose(rig, ObstacleAction.GoRound, hard: true);
        rig.Pipeline.SetYouTurnEnabled(false);
        var on = rig.Planner!.Stretches(0)[0];
        double passE = PassEasting(rig);
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        double off = 0, nearest = double.MaxValue;
        for (int i = 0; i < 1500 && rig.Position.Northing < TreeN + 30; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
            off = Math.Max(off, Math.Abs(rig.Position.Easting - passE));
            nearest = Math.Min(nearest, rig.ObstacleDistance);
        }
        Assert.Multiple(() =>
        {
            Assert.That(rig.Position.Northing, Is.GreaterThan(TreeN + 30), "driven on past the tree");
            Assert.That(off, Is.GreaterThan(2), "the pass bent out round the tree");
            Assert.That(nearest, Is.GreaterThan(3), "the tractor kept off the tree");
            Assert.That(Math.Abs(rig.Position.Easting - passE), Is.LessThan(0.2), "back on the pass past it");
        });
    }

    [Test]
    public void U_turns_switched_on_beside_the_tree_keep_the_bend_until_it_is_passed()
    {
        // Switched to the planner with the tractor steered round the tree beside it, the pass is not made straight
        // under it: the line would jump back across the tree (fork only).
        using var rig = new PlannedTurnRig(Case("6m-r6", 2.0));
        Choose(rig, ObstacleAction.GoRound);
        rig.Pipeline.SetYouTurnEnabled(false);
        var on = rig.Planner!.Stretches(0)[0];
        double passE = PassEasting(rig);
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        for (int i = 0; i < 1500 && rig.Position.Northing < TreeN - 2; i++) rig.Fix();
        Assert.That(Math.Abs(rig.Position.Easting - passE), Is.GreaterThan(2), "beside the tree on the bend");
        rig.Pipeline.SetYouTurnEnabled(true);
        double nearest = double.MaxValue;
        for (int i = 0; i < 1500 && rig.Position.Northing < TreeN + 30; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
            if (rig.Position.Northing < TreeN + 4) nearest = Math.Min(nearest, rig.ObstacleDistance);
        }
        Assert.Multiple(() =>
        {
            Assert.That(nearest, Is.GreaterThan(3), "the tractor kept off the tree on the bend");
            Assert.That(Math.Abs(rig.Position.Easting - passE), Is.LessThan(0.2), "back on the pass past it");
        });
    }

    [Test]
    public void A_hard_go_around_tree_too_near_for_a_way_round_takes_autosteer_off_before_the_tractor_gets_to_it()
    {
        // AutoSteer on 7 m before the tree: no way round fits, the planner says so, and the tractor is steered straight
        // on along the pass. Bent round it before, the pass kept the implement off it; with the planner it is turned at
        // like any obstacle, so the obstacle ahead with no turn before it, read from the planner's answer, stops it, and
        // the hard obstacle guard looks ahead along the pass behind it (fork only). Before, nothing looked until the
        // implement was already in the tree, the tractor past it.
        using var rig = new PlannedTurnRig(Case("6m-r6", 2.0));
        Choose(rig, ObstacleAction.GoRound, hard: true);
        rig.PutAt(0, new Vec3(PassEasting(rig), TreeN - 2 - 7, 0));
        string? why = null;
        for (int i = 0; i < 200 && why == null; i++)
        {
            var r = rig.Fix();
            if (!rig.AutoSteerOn) why = r.DisengageReason;
        }
        Assert.Multiple(() =>
        {
            Assert.That(rig.Notices.Select(n => n.Text), Has.Some.Contains("No turn fits"), "the planner says no way round fits");
            Assert.That(why, Is.EqualTo("AutoSteer off: Inner 1 ahead and no U-turn before it. Steer by hand."));
            Assert.That(rig.Position.Northing, Is.LessThan(TreeN - 2), "stopped before the tree");
        });
    }

    [TestCase(ObstacleAction.Turn)]
    [TestCase(ObstacleAction.GoRound)]
    public void A_hard_tree_is_driven_round_by_the_planner_with_autosteer_left_on(ObstacleAction at)
    {
        // The planner's turns never set the stamp the fork's guard for an obstacle changed under a turn keeps, so the
        // first way round after the field opened was judged as one an obstacle had changed under, by the rules of the
        // method before the planner: AutoSteer off, "Inner 1 changed under the turn", as the way round a hard tree
        // began (fork only). The planner's turn is stamped as it is planned (YouTurnStateMachine.PlannerTurnPlanned).
        using var rig = new PlannedTurnRig(Case("12m-r8", 6.0));
        Choose(rig, at, hard: true);
        var on = rig.Planner!.Stretches(0)[0];
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        for (int i = 0; i < 1500 && rig.Turns.Count < 2; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
        }
        Assert.That(rig.Turns.Select(t => (t.From, t.To)).First(), Is.EqualTo((0, 0)), "the way round, back onto pass 0");
    }

    [Test]
    public void An_obstacle_changed_under_a_planner_turn_is_still_judged()
    {
        // The stamp is taken as the planner's turn is planned: a hard obstacle added under the way round, across the
        // rest of it, still takes AutoSteer off (fork only).
        using var rig = new PlannedTurnRig(Case("6m-r6", 6.0));
        Choose(rig, ObstacleAction.Turn, hard: true);
        var on = rig.Planner!.Stretches(0)[0];
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        string? why = null;
        bool added = false;
        for (int i = 0; i < 1500 && why == null && rig.Turns.Count < 1; i++)
        {
            var r = rig.Fix();
            if (!rig.AutoSteerOn) { why = r.DisengageReason; break; }
            if (!added && r.YouTurn?.IsExecuting == true && r.YouTurn.TurnPath is { Count: > 10 } path)
            {
                // A second hard obstacle, 4 m round, on the way round's last third.
                var p = path[path.Count * 2 / 3];
                var fence = rig.Case.Field.Fence;
                rig.Pipeline.SetBoundary(new Boundary
                {
                    OuterBoundary = new BoundaryPolygon { Points = fence.Select(q => new BoundaryPoint(q.Easting, q.Northing, 0)).ToList() },
                    InnerBoundaries = rig.Case.Field.Obstacles.Select(o => new BoundaryPolygon
                    {
                        Points = o.Select(q => new BoundaryPoint(q.Easting, q.Northing, 0)).ToList(), AtObstacle = ObstacleAction.Turn, IsHard = true,
                    }).Append(new BoundaryPolygon
                    {
                        Points = Enumerable.Range(0, 12).Select(k => new BoundaryPoint(p.Easting + 2 * Math.Sin(k * Math.PI / 6), p.Northing + 2 * Math.Cos(k * Math.PI / 6), 0)).ToList(),
                        AtObstacle = ObstacleAction.Turn, IsHard = true,
                    }).ToList(),
                });
                added = true;
            }
        }
        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True, "the way round was driven");
            Assert.That(why, Is.EqualTo("AutoSteer off: Inner 2 changed under the turn. Steer by hand."));
        });
    }

    // The field's boundary with the tree as chosen and one more hard obstacle, round, at the point given.
    private static void AddHardObstacle(PlannedTurnRig rig, ObstacleAction treeAt, Vec3 at, double radius)
    {
        var fence = rig.Case.Field.Fence;
        rig.Pipeline.SetBoundary(new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(q => new BoundaryPoint(q.Easting, q.Northing, 0)).ToList() },
            InnerBoundaries = rig.Case.Field.Obstacles.Select(o => new BoundaryPolygon
            {
                Points = o.Select(q => new BoundaryPoint(q.Easting, q.Northing, 0)).ToList(), AtObstacle = treeAt,
            }).Append(new BoundaryPolygon
            {
                Points = Enumerable.Range(0, 12).Select(k => new BoundaryPoint(at.Easting + radius * Math.Sin(k * Math.PI / 6), at.Northing + radius * Math.Cos(k * Math.PI / 6), 0)).ToList(),
                AtObstacle = ObstacleAction.Turn, IsHard = true,
            }).ToList(),
        });
    }

    [Test]
    public void An_obstacle_added_after_a_planner_turn_was_planned_and_before_it_starts_is_judged_as_it_starts()
    {
        // Stamped as it started, an obstacle edited between the turn being planned and its start was taken as one the
        // turn was made with, and the tractor was steered along the turn into it (Sourcery on fork #677). Stamped as it
        // is planned, the rest of the turn is held to the obstacles as they are when it starts (fork only).
        using var rig = new PlannedTurnRig(Case("6m-r6", 2.0));
        Choose(rig, ObstacleAction.GoRound);
        var on = rig.Planner!.Stretches(2)[^1];
        rig.PutOn(2, on.Exit(Along.WithTrack) - 60, Along.WithTrack);
        string? why = null;
        bool added = false, started = false;
        for (int i = 0; i < 1500 && rig.Turns.Count < 1; i++)
        {
            var r = rig.Fix();
            if (!rig.AutoSteerOn) { why = r.DisengageReason; break; }
            if (r.YouTurn?.IsExecuting == true) started = true;
            if (!added && !started && r.YouTurn?.TurnPath is { Count: > 10 } path)
            {
                // A hard obstacle, 2 m round, on the turn planned, half way along it.
                AddHardObstacle(rig, ObstacleAction.GoRound, path[path.Count / 2], 2);
                added = true;
            }
        }
        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True, "the turn was planned before it started");
            Assert.That(why, Is.EqualTo("AutoSteer off: Inner 2 changed under the turn. Steer by hand."));
            Assert.That(rig.Turns, Is.Empty, "the turn was not driven into it");
        });
    }

    [Test]
    public void While_the_planner_is_made_again_the_tree_keeps_its_bend()
    {
        // The planner made again (an obstacle edited) is none until it is made: it makes no turn then, and the pass was
        // left straight into the tree with nothing to steer round it (Sourcery on fork #677). It is bent as with U-turns
        // off until the planner is made, and straight again once it is, the tractor not yet beside the tree (fork only).
        using var rig = new PlannedTurnRig(Case("6m-r6", 2.0), inline: false);
        // The rig waits 10 s for the planner its worker makes; a loaded machine may take longer (WaitIdle: up to 30 s,
        // then a timeout that says so).
        rig.Service.WaitIdle();
        Assert.That(rig.Planner, Is.Not.Null, "the planner made on its worker");
        Choose(rig, ObstacleAction.GoRound);
        var on = rig.Planner!.Stretches(0)[0];
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        // The planner for the boundary just given is made on the worker, from the first fix after it.
        rig.Service.WaitIdle();
        for (int i = 0; i < 3; i++) rig.Fix();
        Assert.That(rig.Pipeline.GoAround.ByThePlanner, Is.True, "the planner goes round the tree");

        rig.Service.HoldWorker();
        try
        {
            Choose(rig, ObstacleAction.GoRound, hard: true);
            // The fix after the edit: its U-turn tick starts the planner again, and its guidance already bends the pass
            // (the flag was set before the tick only, and the pass was left straight for that fix: Sourcery's second
            // review of fork #677), and so do the fixes after it.
            for (int i = 0; i < 3; i++)
            {
                rig.Fix();
                Assert.Multiple(() =>
                {
                    Assert.That(rig.Planner, Is.Null, $"fix {i + 1}: the planner is being made again");
                    Assert.That(rig.Pipeline.GoAround.ByThePlanner, Is.False, $"fix {i + 1}: no planner to go round it");
                    Assert.That(rig.Pipeline.GoAround.Current?.GoneRound, Does.Contain(0),
                        $"fix {i + 1}: the pass bent round the tree");
                });
            }
        }
        finally { rig.Service.ReleaseWorker(); }
        rig.Service.WaitIdle();
        rig.Fix();
        Assert.That(rig.Pipeline.GoAround.ByThePlanner, Is.True, "the planner made, it goes round the tree again");
    }
    // The tractor beside the tree, west of pass 0, steered back onto the pass across the tree's side, as after a turn
    // lost far off its path (the beta robot on Couto da Ribeira, 17 Dec 2026: the official off-path net ended the turn
    // and the line took the tractor 1.7 m into a soft Go around obstacle). The planner's look watches the pass ahead and
    // stands aside once a turn is laid out at the end of the stretch; the hard obstacle guard watches hard obstacles
    // only. Without this guard the pivot went 3.22, 1.03 and 0.89 m in with AutoSteer on.
    [TestCase(-11.0, 4.0, 0.5)]
    [TestCase(-10.0, 0.0, 0.6)]
    [TestCase(-11.0, 2.0, 0.3)]
    public void A_tractor_steered_back_onto_its_pass_across_a_soft_tree_has_autosteer_taken_off_as_it_gets_in(
        double offE, double before, double heading)
    {
        var drive = DriveBackAcrossTree(offE, before, heading, ObstacleAction.GoRound);
        Assert.Multiple(() =>
        {
            Assert.That(drive.Why, Is.EqualTo(GpsPipelineService.TractorInObstacleReason(0)));
            // Off at the first fix more than 0.3 m in: none before it was (the rig drives 0.25 m a fix at 9 km/h, so
            // the pivot gets in by less than that a fix), and not before the margin.
            Assert.That(drive.DeepestBefore, Is.LessThanOrEqualTo(HardFenceGuard.ObstacleMargin), "no fix before the stop was past the margin");
            Assert.That(drive.AtStop, Is.GreaterThan(HardFenceGuard.ObstacleMargin)
                .And.LessThan(HardFenceGuard.ObstacleMargin + 0.25), "the fix that stopped it, just past the margin");
        });
    }

    [Test]
    public void An_alarm_that_cannot_be_played_does_not_keep_the_tractor_in_an_obstacle_stop_from_the_screens()
    {
        // The stop is told whatever the sound does: a sound that threw ended the cycle before its result was published,
        // so AutoSteer was off in the pipeline and still on on every screen (Sourcery on fork #696, as on #686).
        int alarms = 0;
        var drive = DriveBackAcrossTree(-11.0, 2.0, 0.3, ObstacleAction.GoRound, rig =>
            rig.Audio.When(a => a.Play(SoundEffect.UTurnTooClose)).Do(_ =>
            {
                alarms++;
                throw new InvalidOperationException("no sound");
            }));
        Assert.Multiple(() =>
        {
            Assert.That(alarms, Is.EqualTo(1), "the alarm tried for the stop");
            Assert.That(drive.Why, Is.EqualTo(GpsPipelineService.TractorInObstacleReason(0)), "the stop reached the result");
            Assert.That(drive.Errors, Is.Zero, "no cycle ended by the sound");
        });
    }

    [Test]
    public void Autosteer_switched_off_and_on_again_by_a_screen_during_the_cycle_is_not_undone_and_the_next_fix_stops_it()
    {
        // The cycle began with the operator's first time on; a screen switched AutoSteer off and on again while it ran.
        // The new time on is not undone by that cycle (Sourcery on fork #696); the next cycle finds the tractor in the
        // obstacle and takes it off.
        double toggledAt = double.NaN;
        var drive = DriveBackAcrossTree(-11.0, 2.0, 0.3, ObstacleAction.GoRound, rig =>
            rig.Pipeline.BeforeTractorInObstacleStop = () =>
            {
                toggledAt = Math.Max(0, -rig.ObstacleDistance);
                rig.Pipeline.SetAutoSteerEngaged(false);
                rig.Pipeline.SetAutoSteerEngaged(true);
                rig.Pipeline.BeforeTractorInObstacleStop = null;
            });
        Assert.Multiple(() =>
        {
            Assert.That(toggledAt, Is.GreaterThan(HardFenceGuard.ObstacleMargin), "the cycle that found it in the obstacle");
            Assert.That(drive.DeepestBefore, Is.EqualTo(toggledAt), "that cycle left the new time on");
            Assert.That(drive.AtStop, Is.GreaterThan(toggledAt), "the next fix took it off");
            Assert.That(drive.Why, Is.EqualTo(GpsPipelineService.TractorInObstacleReason(0)));
        });
    }

    [Test]
    public void Autosteer_switched_off_by_a_screen_during_the_cycle_is_the_operators_stop_told_nothing()
    {
        int alarms = 0;
        var drive = DriveBackAcrossTree(-11.0, 2.0, 0.3, ObstacleAction.GoRound, rig =>
        {
            rig.Audio.When(a => a.Play(SoundEffect.UTurnTooClose)).Do(_ => alarms++);
            rig.Pipeline.BeforeTractorInObstacleStop = () => rig.Pipeline.SetAutoSteerEngaged(false);
        });
        Assert.Multiple(() =>
        {
            Assert.That(drive.AtStop, Is.GreaterThan(HardFenceGuard.ObstacleMargin), "off at the cycle that found it in the obstacle");
            Assert.That(drive.Why, Is.Null, "no reason told for the operator's own stop");
            Assert.That(alarms, Is.Zero, "no alarm");
        });
    }

    [Test]
    public void A_drive_through_tree_is_driven_across_with_autosteer_left_on()
    {
        var drive = DriveBackAcrossTree(-11.0, 4.0, 0.5, ObstacleAction.DriveThrough);
        Assert.Multiple(() =>
        {
            Assert.That(drive.Why, Is.Null, "AutoSteer left on");
            Assert.That(drive.DeepestBefore, Is.GreaterThan(1), "the tractor drove across it");
        });
    }

    /// <param name="DeepestBefore">How far in the pivot was, at most, at the fixes before the one that took AutoSteer
    /// off (all of them when none did), metres; 0 outside.</param>
    /// <param name="AtStop">How far in it was at the fix that took AutoSteer off, NaN when none did.</param>
    private sealed record BackAcross(double DeepestBefore, double AtStop, string? Why, int Errors);

    private static BackAcross DriveBackAcrossTree(double offE, double before, double heading, ObstacleAction at,
        Action<PlannedTurnRig>? setUp = null)
    {
        using var rig = new PlannedTurnRig(Case("6m-r6", 6.0));
        setUp?.Invoke(rig);
        Choose(rig, at);
        rig.PutAt(0, new Vec3(PassEasting(rig) + offE, TreeN - before, heading));
        double deepest = 0, atStop = double.NaN;
        string? why = null;
        for (int i = 0; i < 300; i++)
        {
            // The pose this fix's cycle judges: the rig moves the tractor on after the cycle.
            double inNow = Math.Max(0, -rig.ObstacleDistance);
            var r = rig.Fix();
            if (!rig.AutoSteerOn) { why = r.DisengageReason; atStop = inNow; break; }
            deepest = Math.Max(deepest, inNow);
        }
        return new BackAcross(deepest, atStop, why, rig.CycleErrors.Count);
    }
}
