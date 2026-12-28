// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.YouTurn;
using AgOpenWeb.Services.YouTurn.Planner;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Planner;

/// <summary>
/// Two of the fork's AutoSteer guards with the search planner making the turns (fork only; Renato's choice, 13 Dec
/// 2026): the obstacle ahead with no turn before it, and the line joined in the headland that runs out of the field.
/// They stood aside with the planner, as they judged the method before it (its turns, its crop) and stopped the
/// planner's own tests. Now they read the planner's answer and stop only when it has no turn for the tractor:
/// before, the tractor engaged 7 m before a soft tree was told "take over manually" and steered on over it with
/// AutoSteer on, and engaged in the headland facing a hard fence it was steered to the fence until the fence guard
/// stopped it 3 m from it.
/// </summary>
[TestFixture]
public class PlannedGuardsTests
{
    private const double TreeE = 100, TreeN = 150, FenceN = 300;
    private const string ObstacleAhead = "AutoSteer off: Inner 1 ahead and no U-turn before it. Steer by hand.";

    // A 200 x 300 m field, a round tree of 2 m on the AB line, across pass 0 (half a pass east of it); or the obstacle given.
    private static CorpusCase Case(bool hardFence = false, IReadOnlyList<Vec2>? obstacle = null)
    {
        var fence = new List<Vec2> { new(0, 0), new(200, 0), new(200, FenceN), new(0, FenceN) };
        var tree = obstacle ?? Tree(TreeE);
        var field = new CorpusField("One tree", fence, new List<IReadOnlyList<Vec2>> { tree },
            new List<(string, IReadOnlyList<Vec3>)> { ("AB", new List<Vec3> { new(100, 10, 0), new(100, 290, 0) }) });
        return new CorpusCase(field, 0, PlannerCorpus.Rigs.Single(r => r.Name == "6m-r6"), hardFence, new TurnMode(TurnOrder.Normal), "normal");
    }

    // A round tree of 2 m with its centre here.
    private static IReadOnlyList<Vec2> Tree(double east, double north = TreeN) => Enumerable.Range(0, 16)
        .Select(i => new Vec2(east + 2 * Math.Sin(i * Math.PI / 8), north + 2 * Math.Cos(i * Math.PI / 8)))
        .ToList();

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

    // Drives until AutoSteer goes off or the fixes run out; the reason, and the nearest the tractor came to the tree.
    private static (string? Why, double Nearest) DriveToStop(PlannedTurnRig rig, int fixes, Func<bool>? until = null)
    {
        double nearest = double.MaxValue;
        for (int i = 0; i < fixes && until?.Invoke() != true; i++)
        {
            var r = rig.Fix();
            nearest = Math.Min(nearest, rig.ObstacleDistance);
            if (!rig.AutoSteerOn) return (r.DisengageReason, nearest);
        }
        return (null, nearest);
    }

    // Drives until AutoSteer goes off; the reason, and how far the tractor went from the fix where the stretch ahead of
    // it on pass 0, ending at an obstacle, first came within the guard's reach (where the guard starts to wait for the
    // planner's answer) to the fix where AutoSteer went off: NaN if it never came within it.
    private static (string? Why, double Waited) DriveToStopWaited(PlannedTurnRig rig, int fixes, Func<bool> until)
    {
        double speed = PlannedTurnRig.Ahead / SearchOptions.AnswerTime;
        double reach = GpsPipelineService.ObstacleStopDistance + GpsPipelineService.ObstacleStopSeconds * speed;
        Vec2? waitFrom = null;
        for (int i = 0; i < fixes && !until(); i++)
        {
            var at = rig.Position;
            if (waitFrom == null && rig.Planner!.Locate(at, 0, Along.WithTrack) is
                { Kind: PlaceKind.OnStretch or PlaceKind.BeforeStretch, EndAhead: EndCause.Obstacle } here && here.ToEnd <= reach)
                waitFrom = at;
            var r = rig.Fix();
            if (!rig.AutoSteerOn)
                return (r.DisengageReason, waitFrom is { } w ? GeometryMath.Distance(w, at) : double.NaN);
        }
        return (null, double.NaN);
    }

    // What the guard drives while it waits for the planner's answer: twice the answer time at the rig's speed, at least
    // PlannerAnswerMinWaitM (PlannerAnswerWait).
    private static double AnswerWaitM => Math.Max(GpsPipelineService.PlannerAnswerMinWaitM, 2 * PlannedTurnRig.Ahead);

    [TestCase(ObstacleAction.Turn, 7.0)]
    [TestCase(ObstacleAction.GoRound, 7.0)]
    [TestCase(ObstacleAction.Turn, 3.0)]
    public void A_soft_obstacle_with_no_turn_before_it_takes_autosteer_off_before_the_tractor_gets_to_it(ObstacleAction at, double gap)
    {
        // AutoSteer on a few metres before a soft tree: no way round fits, the planner says so and the pass is steered
        // on. No other guard watches a soft obstacle; before, the tractor drove past the tree 1 m from its edge, the
        // implement over it. The tree is within the guard's reach (10 m and 2 s) from the start, so it stops as soon as
        // the planner has answered (further back the planner has a way round it: 30 m before it, it drove round).
        using var rig = new PlannedTurnRig(Case());
        Choose(rig, at);
        rig.PutAt(0, new Vec3(PassEasting(rig), TreeN - 2 - gap, 0));
        var (why, nearest) = DriveToStop(rig, 200, () => rig.Position.Northing > TreeN + 10);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Notices.Select(n => n.Text), Has.Some.Contains("No turn fits"), "the planner says no way round fits");
            Assert.That(why, Is.EqualTo(ObstacleAhead));
            Assert.That(nearest, Is.GreaterThan(gap - 1), "stopped before the tractor got nearer the tree");
        });
    }

    [TestCase(ObstacleAction.Turn)]
    [TestCase(ObstacleAction.GoRound)]
    public void A_soft_obstacle_the_planner_turns_at_leaves_autosteer_on(ObstacleAction at)
    {
        // From the start of the pass the planner has a way round the tree: the guard says nothing.
        using var rig = new PlannedTurnRig(Case());
        Choose(rig, at);
        var on = rig.Planner!.Stretches(0)[0];
        rig.PutOn(0, on.Entry(Along.WithTrack) + 5, Along.WithTrack);
        for (int i = 0; i < 1500 && rig.Turns.Count < 1; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
        }
        Assert.That(rig.Turns, Is.Not.Empty, "the planner drove its way round");
        Assert.That(rig.Turns[0].From, Is.EqualTo(0), "the way round, from pass 0");
        Assert.That(rig.Turns[0].To, Is.EqualTo(0), "the way round, back onto pass 0");
    }

    [Test]
    public void A_soft_obstacle_ahead_while_the_planner_never_answers_takes_autosteer_off_after_its_answer_time()
    {
        // The planner never answers for the end of pass 0, which ends at the tree: with that end within the guard's
        // reach (10 m and 2 s) AutoSteer is left on for twice the planner's answer time, then goes off with the planner
        // still asking. Waited for with no end, it drove on into the tree (Sourcery's third review of fork #678).
        // The wait is held to its length too: a guard that stopped as soon as the end came within reach passed the
        // distances to the tree as well (Sourcery's tenth review of fork #678).
        using var rig = new PlannedTurnRig(Case(), fixesToAnswer: 100000);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), TreeN - 2 - 30, 0));
        var (why, waited) = DriveToStopWaited(rig, 400, () => rig.Position.Northing > TreeN + 10);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(ObstacleAhead));
            Assert.That(rig.Pipeline.PlannerDrive?.End, Is.EqualTo(EndOutcome.Asking), "off while the planner still asks");
            Assert.That(rig.ObstacleDistance, Is.GreaterThan(5), "off well before the tree");
            Assert.That(waited, Is.GreaterThanOrEqualTo(AnswerWaitM - 0.01), "its answer time driven first");
            Assert.That(waited, Is.LessThan(AnswerWaitM + 0.5), "and no longer");
        });
    }

    [Test]
    public void The_line_steered_is_looked_at_past_its_end_and_along_the_way_onto_it()
    {
        // A line 10 m long and a soft obstacle 3 m past its end, within the reach: met straight on past the end (the
        // walk stopped at it). A tractor 3 m beside a long line with an obstacle between the two that the line goes by:
        // met on the way onto the line (the walk started on the line). Sourcery's third review of fork #678.
        static Boundary With(params (double E, double N)[] centres) => new()
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-100, -100, 0), new(100, -100, 0), new(100, 100, 0), new(-100, 100, 0) },
            },
            InnerBoundaries = centres.Select(c => new BoundaryPolygon
            {
                Points = new List<BoundaryPoint>
                {
                    new(c.E - 0.2, c.N - 0.2, 0), new(c.E + 0.2, c.N - 0.2, 0), new(c.E + 0.2, c.N + 0.2, 0), new(c.E - 0.2, c.N + 0.2, 0),
                },
                AtObstacle = ObstacleAction.Turn, IsHard = false,
            }).ToList(),
        };
        const double hard = 3.95, soft = 1.25;
        var shortLine = new List<Vec3> { new(0, 0, 0), new(0, 10, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(With((0, 13)), shortLine, 0, 0, 0, 15, hard, soft, false), Is.EqualTo(0),
            "3 m past the line's end");
        Assert.That(GpsPipelineService.ObstacleAlongLine(With((0, 18)), shortLine, 0, 0, 0, 15, hard, soft, false), Is.EqualTo(-1),
            "past the reach");

        var longLine = new List<Vec3> { new(0, -10, 0), new(0, 50, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(With((2, 4)), longLine, 3, 0, 0, 15, hard, soft, false), Is.EqualTo(0),
            "between the tractor and the line");
        Assert.That(GpsPipelineService.ObstacleAlongLine(With((2, 4)), longLine, 0, 0, 0, 15, hard, soft, false), Is.EqualTo(-1),
            "on the line, the obstacle 1.8 m beside it is clear of the wheels");
    }

    [Test]
    public void With_u_turns_off_the_obstacle_ahead_is_judged_as_before_the_planner()
    {
        // The planner makes no turn with automatic U-turns off: an obstacle chosen U-turn ahead takes AutoSteer off with
        // the switch named, as with the method before it.
        using var rig = new PlannedTurnRig(Case());
        Choose(rig, ObstacleAction.Turn);
        rig.Pipeline.SetYouTurnEnabled(false);
        rig.PutAt(0, new Vec3(PassEasting(rig), TreeN - 2 - 30, 0));
        var (why, nearest) = DriveToStop(rig, 400);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo("AutoSteer off: Inner 1 ahead and automatic U-turns are switched off. Steer by hand."));
            Assert.That(nearest, Is.GreaterThan(2), "stopped before the tree");
        });
    }

    [Test]
    public void Engaged_in_the_headland_facing_a_hard_fence_with_no_turn_autosteer_goes_off_at_once()
    {
        // 10 m from the north fence, facing it: no turn fits, the planner says to take over at the end of the pass.
        // Before, AutoSteer drove on until the fence guard stopped it 3 m from the fence.
        using var rig = new PlannedTurnRig(Case(hardFence: true));
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), FenceN - 10, 0));
        var (why, _) = DriveToStop(rig, 300);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason));
            Assert.That(rig.FenceDistance, Is.GreaterThan(9), "off at once, where it was engaged");
        });
    }

    [Test]
    public void Facing_the_fence_while_the_planner_still_asks_autosteer_goes_off_when_it_has_no_turn_in_time()
    {
        // The planner on a slow worker: each of its searches answered a fix after it began, one at a time, so its
        // answer (no turn: the field ends at the fence) comes some fixes after AutoSteer went on, within the wait.
        // AutoSteer is left on while it asks, and goes off on its answer: left on it was steered on to the fence guard,
        // 3 m from the fence. With the answer later than the wait, AutoSteer goes off at the end of the wait (the
        // next test).
        using var rig = new PlannedTurnRig(Case(hardFence: true), fixesToAnswer: 1);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), FenceN - 10, 0));
        var first = rig.Fix();
        Assert.That(rig.Pipeline.PlannerDrive?.End, Is.EqualTo(EndOutcome.Asking), "the planner still asks at the first fix");
        Assert.That(rig.AutoSteerOn, Is.True, $"left on while it asks: {first.DisengageReason}");
        // Sourcery's twelfth review of fork #678: off on the planner's answer, not at the end of the wait (twice its
        // answer time, ten fixes at 9 km/h), which a guard that left the answer aside would also come to. The planner's
        // searches here end on the seventh fix with no turn.
        int fixes = 1;
        string? why = null;
        EndOutcome? endAtStop = null;
        while (fixes < 300 && rig.AutoSteerOn)
        {
            var r = rig.Fix();
            fixes++;
            if (!rig.AutoSteerOn) { why = r.DisengageReason; endAtStop = rig.Pipeline.PlannerDrive?.End; }
        }
        int fixesPerWait = (int)Math.Round(2 * SearchOptions.AnswerTime / 0.1);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason));
            Assert.That(endAtStop, Is.EqualTo(EndOutcome.NoTurn), "the planner had answered: no turn");
            Assert.That(fixes, Is.LessThan(fixesPerWait), "off on its answer, before the wait was over");
            Assert.That(rig.FenceDistance, Is.GreaterThan(6), "off well before the fence");
        });
    }

    [Test]
    public void Facing_the_fence_while_the_planner_never_answers_in_time_autosteer_goes_off_while_it_still_asks()
    {
        // Each answer thirty fixes after it was asked, three times the wait: AutoSteer goes off with the planner still
        // asking, at twice its answer time (ten fixes at 9 km/h), not at its answer (Sourcery on fork #678).
        using var rig = new PlannedTurnRig(Case(hardFence: true), fixesToAnswer: 30);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), FenceN - 10, 0));
        int fixes = 0;
        string? why = null;
        while (fixes < 300 && rig.AutoSteerOn) { why = rig.Fix().DisengageReason; fixes++; }
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason));
            Assert.That(rig.Pipeline.PlannerDrive?.End, Is.EqualTo(EndOutcome.Asking), "off while the planner still asks");
            Assert.That(fixes, Is.InRange(9, 13), "after twice the planner's answer time");
            Assert.That(rig.FenceDistance, Is.GreaterThan(6), "off well before the fence");
        });
    }

    [Test]
    public void Facing_the_fence_with_the_line_joined_again_at_every_fix_the_wait_still_ends()
    {
        // Sourcery's thirteenth review of fork #678: the line joined again on the same pass (a lateral move refused at
        // the field's edge, the line's points replaced by an edit) started the wait for the planner afresh, and joined
        // again at every fix it was never over: AutoSteer was left on to the fence guard. The watch running for that
        // pass is kept with its wait. Here the line's points are replaced at every fix (the planner is made again each
        // time, so each fix is a new question: its own answer time, the waits together held to three).
        using var rig = new PlannedTurnRig(Case(hardFence: true), fixesToAnswer: 30);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), FenceN - 14, 0));
        int fixes = 0;
        string? why = null;
        while (fixes < 300 && rig.AutoSteerOn)
        {
            var r = rig.Fix();
            fixes++;
            why = r.DisengageReason;
            if (r.Guidance?.ActiveTrack is { } track) track.Points = new List<Vec3>(track.Points);
        }
        int fixesPerWait = (int)Math.Round(2 * SearchOptions.AnswerTime / 0.1);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason), "off for the line facing the fence");
            Assert.That(fixes, Is.LessThanOrEqualTo(GpsPipelineService.PlannerAnswerMostWaits * fixesPerWait + 2),
                "within the waits a planner made again is given");
            Assert.That(rig.FenceDistance, Is.GreaterThan(5), "off before the fence");
        });
    }

    [Test]
    public void A_pass_in_the_headland_band_joined_again_at_every_fix_still_stops_before_the_fence()
    {
        // The same for the line along the headland (Sourcery's thirteenth review of fork #678): joined again at every fix,
        // its watch started again, and once the fence was within FaceFieldReach the line joined again faced out of the
        // field, whose wait started again too: AutoSteer was left on to the fence guard. The watches are kept; the line
        // facing out of the field takes AutoSteer off within the waits a planner made again is given. Joined again with the
        // fence within FaceFieldReach the line always faces out of the field, so it is that watch, not the one along the
        // headland, that stops it here (Sourcery's twentieth review: the test took either). The stop of the watch along the
        // headland is held by the tests of a pass in the headland band below.
        using var rig = new PlannedTurnRig(Case(hardFence: true), fixesToAnswer: 100000);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(-16, new Vec3(PassEasting(rig) - 16 * 6, FenceN - 70, 0));
        int fixes = 0;
        string? why = null;
        while (fixes < 600 && rig.AutoSteerOn)
        {
            var r = rig.Fix();
            fixes++;
            why = r.DisengageReason;
            if (r.Guidance?.ActiveTrack is { } track) track.Points = new List<Vec3>(track.Points);
        }
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason),
                "off for the line running out of the field, not by the fence guard");
            Assert.That(rig.Position.Northing, Is.LessThan(FenceN - 10), "room left to turn by hand before the north fence");
        });
    }

    [Test]
    public void Facing_the_fence_while_the_planner_asks_u_turns_switched_off_take_autosteer_off_as_before_the_planner()
    {
        // The watch for the planner's answer ended with the planner gone, and nothing looked at the line facing the
        // fence again: AutoSteer drove on to the fence guard (Sourcery on fork #678). Now the look before the planner
        // is made again.
        using var rig = new PlannedTurnRig(Case(hardFence: true), fixesToAnswer: 30);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), FenceN - 10, 0));
        for (int i = 0; i < 3; i++) rig.Fix();
        Assert.That(rig.AutoSteerOn, Is.True, "left on while the planner asks");
        rig.Pipeline.SetYouTurnEnabled(false);
        var (why, _) = DriveToStop(rig, 300);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason));
            Assert.That(rig.FenceDistance, Is.GreaterThan(8), "off as soon as U-turns went off");
        });
    }

    [Test]
    public void An_obstacle_beside_the_pass_the_wheels_run_into_with_no_turn_takes_autosteer_off()
    {
        // A soft tree in the north headland, its edge half a metre beside pass 0's line: the tractor's left wheels run
        // into it. Engaged with the front wheels 4 m before it, the planner has no turn there; points of the line alone
        // never met the tree and AutoSteer stayed on past it (Sourcery on fork #678). Off with the front left wheel
        // still short of the tree (its second review).
        double passE;
        using (var probe = new PlannedTurnRig(Case(hardFence: true))) passE = PassEasting(probe);
        const double treeN = FenceN - 8, wheelbase = 2.9, halfTrack = 1.9 / 2;
        double treeE = passE - 0.5 - 2;
        double leftWheelE = passE - halfTrack;
        double wheelMeetsTreeN = treeN - Math.Sqrt(4 - (leftWheelE - treeE) * (leftWheelE - treeE));
        using var rig = new PlannedTurnRig(Case(hardFence: true, obstacle: Tree(treeE, treeN)));
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(passE, wheelMeetsTreeN - wheelbase - 4, 0));
        var (why, _) = DriveToStop(rig, 200, () => rig.Position.Northing > FenceN - 3);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(ObstacleAhead));
            Assert.That(rig.Position.Northing + wheelbase, Is.LessThan(wheelMeetsTreeN), "off before the front left wheel gets to the tree");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_low_obstacle_beside_the_pass_the_implement_passes_over_leaves_autosteer_on(bool passesOverLow)
    {
        // A ditch (a low obstacle) 1.5 m beside pass 0's line in the middle of the field, under the 6 m implement and clear of
        // the wheels. The planner keeps the implement off every obstacle, so its stretch ends there and, engaged a few
        // metres before it, it has no way round. The implement passes over the ditch (its tool profile says so): the
        // wheels' way is clear and AutoSteer stays on past it; before, the stretch's end was taken for the obstacle met
        // (Sourcery's fifth review of fork #678). An implement that does not pass over it is stopped before it.
        double passE;
        using (var probe = new PlannedTurnRig(Case(hardFence: true))) passE = PassEasting(probe);
        const double ditchN = TreeN;
        var ditch = new List<Vec2> { new(passE - 6, ditchN), new(passE - 1.5, ditchN), new(passE - 1.5, ditchN + 4), new(passE - 6, ditchN + 4) };
        using var rig = new PlannedTurnRig(Case(hardFence: true, obstacle: ditch), configure: c => c.Tool.PassesOverLowObstacles = passesOverLow);
        var fence = rig.Case.Field.Fence;
        rig.Pipeline.SetBoundary(new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(), IsHard = true },
            InnerBoundaries = new List<BoundaryPolygon>
            {
                new() { Points = ditch.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(), AtObstacle = ObstacleAction.Turn, Level = ObstacleLevel.Low },
            },
        });
        rig.PutAt(0, new Vec3(passE, ditchN - 6, 0));
        var (why, _) = DriveToStop(rig, 200, () => rig.Position.Northing > ditchN + 6);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Notices.Select(n => n.Text), Has.Some.Contains("No turn fits"), "the planner has no way round");
            if (passesOverLow)
            {
                Assert.That(why, Is.Null, "AutoSteer on past the ditch");
                Assert.That(rig.Position.Northing, Is.GreaterThan(ditchN + 6), "driven on past it");
            }
            else
            {
                Assert.That(why, Is.EqualTo(ObstacleAhead));
                Assert.That(rig.Position.Northing, Is.LessThan(ditchN), "stopped before the ditch");
            }
        });
    }

    [Test]
    public void A_narrow_obstacle_across_the_pass_with_no_turn_takes_autosteer_off()
    {
        // A strip 10 cm wide across the pass in the north headland (a drain's edge): narrower than the step the line is
        // walked in, its points could miss it; the pieces between them are looked at (Sourcery on fork #678).
        double passE;
        using (var probe = new PlannedTurnRig(Case(hardFence: true))) passE = PassEasting(probe);
        const double stripN = FenceN - 8;
        var strip = new List<Vec2> { new(passE - 5, stripN), new(passE + 5, stripN), new(passE + 5, stripN + 0.1), new(passE - 5, stripN + 0.1) };
        using var rig = new PlannedTurnRig(Case(hardFence: true, obstacle: strip));
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(passE, stripN - 3, 0));
        var (why, _) = DriveToStop(rig, 200, () => rig.Position.Northing > FenceN - 3);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(ObstacleAhead));
            Assert.That(rig.Position.Northing, Is.LessThan(stripN), "stopped before the strip");
        });
    }

    [TestCase(FenceN - 15, 0.3)]
    [TestCase(15.0, Math.PI)]
    public void Engaged_in_the_headland_where_the_planner_has_a_turn_autosteer_stays_on(double north, double heading)
    {
        // Facing the fence at an angle, or out of the south end: the planner turns onto the next pass.
        using var rig = new PlannedTurnRig(Case(hardFence: true));
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(0, new Vec3(PassEasting(rig), north, heading));
        for (int i = 0; i < 300; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
        }
        Assert.That(rig.Turns, Has.Count.EqualTo(1), "the planner's turn onto the next pass");
    }

    [Test]
    public void With_u_turns_off_engaged_facing_the_fence_autosteer_goes_off_as_before_the_planner()
    {
        using var rig = new PlannedTurnRig(Case(hardFence: true));
        Choose(rig, ObstacleAction.Turn);
        rig.Pipeline.SetYouTurnEnabled(false);
        rig.PutAt(0, new Vec3(PassEasting(rig), FenceN - 10, 0));
        var (why, _) = DriveToStop(rig, 300);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.LineAheadLeavesFieldReason));
            Assert.That(rig.FenceDistance, Is.GreaterThan(9));
        });
    }

    [Test]
    public void A_pass_in_the_headland_band_the_planner_turns_at_is_not_stopped_before_the_fence()
    {
        // Pass -16 runs in the west headland band, 7 m from the side fence: no crop on it for the method before the
        // planner, which stopped AutoSteer with the north fence 20 m ahead; the planner has a stretch on it and turns
        // onto pass -15 at its end, so the stop stands aside.
        using var rig = new PlannedTurnRig(Case(hardFence: true));
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(-16, new Vec3(PassEasting(rig) - 16 * 6, 60, 0));
        for (int i = 0; i < 2000 && rig.Turns.Count < 1; i++)
        {
            var r = rig.Fix();
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer on at fix {i}: {r.DisengageReason}");
        }
        Assert.That(rig.Turns, Is.Not.Empty, "the planner turned at the end of the pass");
        Assert.That(rig.Turns[0].From, Is.EqualTo(-16), "from pass -16");
        Assert.That(rig.Turns[0].To, Is.EqualTo(-15), "turned onto the next pass");
    }

    [Test]
    public void With_u_turns_off_a_pass_in_the_headland_band_stops_before_the_fence_as_before_the_planner()
    {
        using var rig = new PlannedTurnRig(Case(hardFence: true));
        Choose(rig, ObstacleAction.Turn);
        rig.Pipeline.SetYouTurnEnabled(false);
        rig.PutAt(-16, new Vec3(PassEasting(rig) - 16 * 6, 60, 0));
        var (why, _) = DriveToStop(rig, 2000);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.HeadlandPassEndReason));
            Assert.That(rig.Position.Northing, Is.LessThan(FenceN - 15), "room left to turn by hand before the north fence");
        });
    }

    [Test]
    public void A_pass_in_the_headland_band_with_the_planner_still_asking_near_the_fence_stops_after_its_answer_time()
    {
        // The planner never answers for the end of pass -16: with the north fence 20 m ahead the stop waits twice its
        // answer time, then takes AutoSteer off with the planner still asking. Waited for with no end, it was left to
        // the fence guard (Sourcery on fork #678).
        // Where it stops at once (U-turns off: no planner to wait for), to measure the wait from.
        double stopsAtOnce;
        using (var off = new PlannedTurnRig(Case(hardFence: true)))
        {
            Choose(off, ObstacleAction.Turn);
            off.Pipeline.SetYouTurnEnabled(false);
            off.PutAt(-16, new Vec3(PassEasting(off) - 16 * 6, 60, 0));
            DriveToStop(off, 2000);
            stopsAtOnce = off.Position.Northing;
        }
        using var rig = new PlannedTurnRig(Case(hardFence: true), fixesToAnswer: 100000);
        Choose(rig, ObstacleAction.Turn);
        rig.PutAt(-16, new Vec3(PassEasting(rig) - 16 * 6, 60, 0));
        var (why, _) = DriveToStop(rig, 2000);
        double waited = rig.Position.Northing - stopsAtOnce;
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(GpsPipelineService.HeadlandPassEndReason));
            Assert.That(rig.Pipeline.PlannerDrive?.End, Is.EqualTo(EndOutcome.Asking), "off while the planner still asks");
            Assert.That(waited, Is.GreaterThanOrEqualTo(Math.Max(GpsPipelineService.PlannerAnswerMinWaitM, 2 * SearchOptions.AnswerTime * 9 / 3.6) - 0.3),
                "the planner's answer time waited for after the fence came near");
            Assert.That(rig.Position.Northing, Is.LessThan(FenceN - 15), "room left to turn by hand before the north fence");
        });
    }

    [Test]
    public void The_wait_for_the_planner_counts_no_way_while_the_tractor_stands_and_its_time_while_it_drives()
    {
        // A receiver's noise while the tractor stands (2 cm each way, fix after fix) is no way driven, however long it
        // stands (Sourcery's second review of fork #678); driving at 9 km/h the wait is over after twice the planner's
        // answer time, and at a crawl after the least way.
        var wait = new GpsPipelineService.PlannerAnswerWait();
        wait.Start(new Vec2(0, 0));
        for (int i = 0; i < 1000; i++)
            Assert.That(wait.Step(new Vec2(i % 2 == 0 ? 0.02 : -0.02, 0), 0.05), Is.False, $"over while standing, fix {i}");
        // Sourcery's fifteenth review of fork #678: with the speed read a little over HardFenceGuard.MovingSpeed while
        // the tractor stands (a noisy speed), every step of the receiver's noise was counted, and the wait ended with
        // the tractor standing. Its noise is counted only once it is half a metre from the last place counted.
        foreach (double noisySpeed in new[] { 0.15, 0.3, 1.0 })
        {
            wait.Start(new Vec2(0, 0));
            for (int i = 0; i < 1000; i++)
                Assert.That(wait.Step(new Vec2(i % 2 == 0 ? 0.05 : -0.05, i % 3 == 0 ? 0.04 : -0.04), noisySpeed), Is.False,
                    $"over while standing with the speed read as {noisySpeed} m/s, fix {i}");
        }

        double speed = 9 / 3.6, step = speed * 0.1, over = double.NaN;
        wait.Start(new Vec2(0, 0));
        for (int i = 1; i <= 100 && double.IsNaN(over); i++)
            if (wait.Step(new Vec2(0, i * step), speed)) over = i * step;
        Assert.That(over, Is.EqualTo(2 * SearchOptions.AnswerTime * speed).Within(step), "twice the answer time at 9 km/h");

        over = double.NaN;
        wait.Start(new Vec2(0, 0));
        for (int i = 1; i <= 1000 && double.IsNaN(over); i++)
            if (wait.Step(new Vec2(0, i * 0.015), 0.15)) over = i * 0.015;
        // Counted half a metre at a time (PlannerCreepCountM: here 0.51 m, 34 steps of 0.015 m), whatever the speed reads.
        Assert.That(over, Is.InRange(GpsPipelineService.PlannerAnswerMinWaitM - 1e-9, GpsPipelineService.PlannerAnswerMinWaitM + 0.03),
            "the least way at a crawl");
    }

    [Test]
    public void The_wait_for_the_planner_times_each_fix_at_its_own_speed()
    {
        // Sourcery's seventeenth review of fork #678: the half metre counted was timed at the speed of the fix that
        // completed it, so a tractor that slowed down or sped up within it was waited for too long or not long enough.
        // Each fix's own way is timed at its own speed now. Fixes 0.125 m apart, four to a half metre.
        // Three at 0.25 m/s and the fourth at 5 m/s: 1.525 s each half metre, over at the least way (1 m); timed by the
        // fourth alone (0.1 s a half metre) the wait went on to 5 m.
        Assert.That(DriveUntilOver(i => i % 4 == 0 ? 5.0 : 0.25), Is.EqualTo(GpsPipelineService.PlannerAnswerMinWaitM).Within(1e-9),
            "slow, then fast at the end of each half metre: over after the least way");
        // Three at 5 m/s and the fourth at 2 m/s: 0.1375 s each half metre, twice the answer time 1.0125 s in, with the
        // way not yet counted looked at too (3.75 m: Sourcery's eighteenth review); timed by the fourth alone (0.25 s)
        // it was over at 2 m, with half the planner's answer time gone.
        Assert.That(DriveUntilOver(i => i % 4 == 0 ? 2.0 : 5.0), Is.EqualTo(3.75).Within(1e-9),
            "fast, then slower at the end of each half metre: over after twice the answer time");

        static double DriveUntilOver(Func<int, double> speedAt)
        {
            var wait = new GpsPipelineService.PlannerAnswerWait();
            wait.Start(new Vec2(0, 0));
            for (int i = 1; i <= 400; i++)
                if (wait.Step(new Vec2(0, i * 0.125), speedAt(i))) return i * 0.125;
            return double.NaN;
        }
    }

    [Test]
    public void A_question_asked_or_a_turn_laid_out_part_way_through_a_half_metre_gets_its_whole_answer_time()
    {
        // Sourcery's eighteenth review of fork #678: the way is counted half a metre at a time, and a question asked
        // anew (Restart) or a turn laid out (Hold) part way through one kept the part driven before it in its own wait:
        // the new question was waited for up to half a metre less than its answer time. Fixes 0.125 m apart at 1 m/s,
        // so the least way (1 m) and twice the answer time (1 s) come together: over 1 m after the question.
        var wait = new GpsPipelineService.PlannerAnswerWait();
        wait.Start(new Vec2(0, 0));
        Assert.That(wait.Step(new Vec2(0, 0.125), 1.0), Is.False);
        Assert.That(wait.Restart(new Vec2(0, 0.25), 1.0), Is.False, "asked anew a quarter of a metre in");
        Assert.That(OverAfter(ref wait, 3), Is.EqualTo(1.25).Within(1e-9), "asked anew: its whole answer time from there (it was 1 m)");

        wait.Start(new Vec2(0, 0));
        Assert.That(wait.Step(new Vec2(0, 0.125), 1.0), Is.False);
        wait.Hold(new Vec2(0, 0.25));
        Assert.That(OverAfter(ref wait, 3), Is.EqualTo(1.25).Within(1e-9), "a turn laid out and dropped: its whole answer time from there (it was 1.125 m)");

        static double OverAfter(ref GpsPipelineService.PlannerAnswerWait wait, int fromFix)
        {
            for (int i = fromFix; i <= 100; i++)
                if (wait.Step(new Vec2(0, i * 0.125), 1.0)) return i * 0.125;
            return double.NaN;
        }
    }

    [Test]
    public void A_new_question_gets_its_own_answer_time_and_the_waits_together_stay_bounded()
    {
        // Sourcery's fourth review of fork #678: a planner made again (its inputs changed) while a guard waited for its
        // answer inherited the time already waited. Restarted, it gets the whole wait from where it was asked; asked
        // anew again and again, the waits together still end after PlannerAnswerMostWaits.
        double speed = 9 / 3.6, step = speed * 0.1;
        int fixesPerWait = (int)Math.Round(2 * SearchOptions.AnswerTime / 0.1);
        var wait = new GpsPipelineService.PlannerAnswerWait();
        wait.Start(new Vec2(0, 0));
        int fix = 0;
        for (int i = 0; i < fixesPerWait - 2; i++) Assert.That(wait.Step(new Vec2(0, ++fix * step), speed), Is.False);
        Assert.That(wait.Restart(new Vec2(0, ++fix * step), speed), Is.False, "asked anew");
        int after = 0;
        while (after < 100 && !wait.Step(new Vec2(0, ++fix * step), speed)) after++;
        Assert.That(after + 1, Is.EqualTo(fixesPerWait).Within(1), "the new question's whole answer time from where it was asked");

        wait.Start(new Vec2(0, 0));
        fix = 0;
        bool over = false;
        while (!over && fix < 1000)
        {
            ++fix;
            var at = new Vec2(0, fix * step);
            over = fix % (fixesPerWait / 2) == 0 ? wait.Restart(at, speed) : wait.Step(at, speed);
        }
        Assert.That(fix, Is.EqualTo(GpsPipelineService.PlannerAnswerMostWaits * fixesPerWait).Within(1),
            "asked anew every half wait: over after the most waits together");
    }

    [Test]
    public void A_turn_laid_out_holds_the_wait_and_keeps_what_was_waited_for_before_it()
    {
        // Sourcery's sixth review of fork #678: a turn laid out started the wait afresh, so a planner that kept laying
        // out turns and dropping them was never waited for to the end. Held, a turn dropped is waited for again no
        // longer than one answer time, and the time asked together no longer than the most waits.
        double speed = 9 / 3.6, step = speed * 0.1;
        int fixesPerWait = (int)Math.Round(2 * SearchOptions.AnswerTime / 0.1);
        var wait = new GpsPipelineService.PlannerAnswerWait();
        wait.Start(new Vec2(0, 0));
        int fix = 0;
        for (int i = 0; i < fixesPerWait - 2; i++) Assert.That(wait.Step(new Vec2(0, ++fix * step), speed), Is.False);
        for (int i = 0; i < 50; i++) wait.Hold(new Vec2(0, ++fix * step));
        int after = 0;
        while (after < 100 && !wait.Step(new Vec2(0, ++fix * step), speed)) after++;
        Assert.That(after + 1, Is.EqualTo(fixesPerWait).Within(1), "a turn dropped: one whole answer time again");

        // Asked for half a wait, a turn laid out for a while, dropped, again and again: over once the time asked adds
        // up to the most waits, however long the turns were held.
        wait.Start(new Vec2(0, 0));
        fix = 0;
        int asked = 0;
        bool over = false;
        while (!over && asked < 1000)
        {
            for (int i = 0; i < fixesPerWait / 2 && !over; i++, asked++) over = wait.Step(new Vec2(0, ++fix * step), speed);
            if (!over) for (int i = 0; i < 20; i++) wait.Hold(new Vec2(0, ++fix * step));
        }
        Assert.That(asked, Is.EqualTo(GpsPipelineService.PlannerAnswerMostWaits * fixesPerWait).Within(1),
            "turns laid out and dropped: over after the most waits asked together");

        // Sourcery's fifteenth review of fork #678: the way is counted half a metre at a time, so a turn laid out at
        // every other fix (a quarter of a metre at 9 km/h) must keep what was driven since the last place counted, or
        // the wait never ends. Only the fixes asked at count: over after twice the fixes of the most waits.
        wait.Start(new Vec2(0, 0));
        fix = 0;
        asked = 0;
        over = false;
        while (!over && fix < 1000)
        {
            ++fix;
            if (fix % 2 == 0) wait.Hold(new Vec2(0, fix * step));
            else { asked++; over = wait.Step(new Vec2(0, fix * step), speed); }
        }
        Assert.That(over, Is.True, "a turn laid out at every other fix: the wait still ends");
        Assert.That(asked, Is.EqualTo(GpsPipelineService.PlannerAnswerMostWaits * fixesPerWait).Within(2),
            "over after the most waits asked together");
    }

    [Test]
    public void A_tractor_creeping_is_waited_for_and_a_speed_read_wrong_ends_the_wait_too()
    {
        // Sourcery's sixth review of fork #678: every step under 0.1 m/s was left out, so a tractor creeping towards the
        // obstacle was never waited for to the end; a speed read far too high timed each step at next to nothing, and
        // one that is no number left the time no number. A receiver's noise standing still still counts nothing.
        var wait = new GpsPipelineService.PlannerAnswerWait();
        double over = double.NaN;
        wait.Start(new Vec2(0, 0));
        for (int i = 1; i <= 2000 && double.IsNaN(over); i++)
            if (wait.Step(new Vec2(0, i * 0.005), 0.05)) over = i * 0.005;
        // Sourcery's eleventh review of fork #678: held to its least way, not about it, so a wait over at the first
        // half metre counted fails (the creep's count is 0.5 m, a step 5 mm).
        Assert.That(over, Is.InRange(GpsPipelineService.PlannerAnswerMinWaitM - 1e-9, GpsPipelineService.PlannerAnswerMinWaitM + 0.011),
            "creeping at 0.05 m/s: over after the least way, not before it");

        // A speed read far too high is timed at the fastest speed, so the wait is over after the answer time at that
        // speed (15 m), never sooner; one that is no number counts as standing, its way counted a creep's half metre at
        // a time, over after the least way (ending sooner than at the speed driven only takes AutoSteer off sooner).
        foreach (var (wrong, expected) in new[]
                 {
                     (1e9, 2 * SearchOptions.AnswerTime * GpsPipelineService.PlannerAnswerFastestMps),
                     (double.NaN, GpsPipelineService.PlannerAnswerMinWaitM),
                     (double.PositiveInfinity, GpsPipelineService.PlannerAnswerMinWaitM),
                 })
        {
            over = double.NaN;
            wait.Start(new Vec2(0, 0));
            for (int i = 1; i <= 400 && double.IsNaN(over); i++)
                if (wait.Step(new Vec2(0, i * 0.25), wrong)) over = i * 0.25;
            Assert.That(over, Is.InRange(expected - 1e-9, expected + GpsPipelineService.PlannerCreepCountM + 1e-9),
                $"a speed read as {wrong}: the wait ends after {expected} m, not before (counted half a metre at a time)");
        }

        wait.Start(new Vec2(0, 0));
        for (int i = 0; i < 2000; i++)
            Assert.That(wait.Step(new Vec2(i % 2 == 0 ? 0.1 : -0.1, 0), 0.02), Is.False, $"over while standing, fix {i}");
    }

    [Test]
    public void A_position_that_is_no_number_counts_nothing_and_the_wait_still_ends()
    {
        // Sourcery's seventh review of fork #678: a fix whose position is no number made the way and the time waited
        // no number, and the wait was then never over: AutoSteer stayed on to the obstacle or the fence. Such a fix
        // counts nothing and leaves the last place as it was; a wait started at one starts from the next good fix.
        double speed = 9 / 3.6, step = speed * 0.1;
        int fixesPerWait = (int)Math.Round(2 * SearchOptions.AnswerTime / 0.1);
        var bad = new[] { new Vec2(double.NaN, 0), new Vec2(0, double.PositiveInfinity), new Vec2(double.NaN, double.NaN) };
        var wait = new GpsPipelineService.PlannerAnswerWait();
        wait.Start(new Vec2(0, 0));
        int fix = 0, good = 0, badSeen = 0;
        bool over = false;
        double lastGoodN = 0;
        while (!over && fix < 1000)
        {
            ++fix;
            // Each kind of bad position in turn, by a count of its own (Sourcery's fifteenth review of fork #678: by the
            // fix's number, every third fix, only the first was ever given).
            if (fix % 3 == 0) over = wait.Step(bad[badSeen++ % bad.Length], speed);
            else
            {
                ++good;
                lastGoodN = fix * step;
                over = wait.Step(new Vec2(0, lastGoodN), speed);
            }
        }
        Assert.That(over, Is.True, "the wait still ends with bad fixes among the good ones");
        // Sourcery's thirteenth review of fork #678: not before the good fixes alone give the wait, its way and its time
        // (a bad fix taken as a place, (0, 0) for one, would add a way back and forth and end it early).
        Assert.That(lastGoodN, Is.GreaterThanOrEqualTo(2 * SearchOptions.AnswerTime * speed - 1e-9),
            "over only once the good fixes have driven the wait's way");
        Assert.That(fix, Is.InRange(fixesPerWait, fixesPerWait + 1), "over when the good fixes give the wait, not before or long after");

        wait.Start(new Vec2(double.NaN, double.NaN));
        fix = 0;
        over = false;
        while (!over && fix < 1000) over = wait.Step(new Vec2(0, ++fix * step), speed);
        Assert.That(fix, Is.EqualTo(fixesPerWait + 1).Within(1), "a wait started at no number: its whole answer time from the next good fix");
    }

    [Test]
    public void The_same_planner_asked_for_another_end_is_a_new_question()
    {
        // Sourcery's seventh review of fork #678: the face-out and headland waits told a new question only by the
        // planner, so the same planner asked for another stretch end kept the time waited for the last one. A question
        // is the planner and the end it is asked for (PlannerQuestion), as the obstacle wait had it.
        var planner = Substitute.For<ITurnPlanner>();
        var other = Substitute.For<ITurnPlanner>();
        var asked = new GpsPipelineService.PlannerQuestion(planner, 120);
        Assert.That(asked.Is(planner, 120 + 1e-9), Is.True, "the same end, the place along the pass read again (rounded)");
        Assert.That(asked.Is(planner, 160), Is.False, "the same planner, another end");
        Assert.That(asked.Is(other, 120), Is.False, "the planner made again");
        Assert.That(asked.Is(planner, double.NaN), Is.False, "no stretch ahead any more");
        var none = new GpsPipelineService.PlannerQuestion(planner, double.NaN);
        Assert.That(none.Is(planner, double.NaN), Is.True, "no stretch ahead, still none");
        Assert.That(none.Is(planner, 120), Is.False, "a stretch ahead now");
        Assert.That(default(GpsPipelineService.PlannerQuestion).Is(planner, 120), Is.False, "nothing asked before");
    }

    [Test]
    public void The_walk_ahead_is_held_to_its_most_whatever_the_reach()
    {
        // Sourcery's sixth review of fork #678: the walk's pieces were counted from the reach (10 m and 2 s of travel),
        // so a speed read far too high held the GPS cycle in it.
        var planner = Substitute.For<ITurnPlanner>();
        planner.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>())
            .Returns(ci => new Vec3(0, ci.ArgAt<double>(1), 0));
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-100, -100, 0), new(100, -100, 0), new(100, 1000, 0), new(-100, 1000, 0) },
            },
            InnerBoundaries = new List<BoundaryPolygon>
            {
                new()
                {
                    Points = new List<BoundaryPoint> { new(50, 50, 0), new(51, 50, 0), new(51, 51, 0), new(50, 51, 0) },
                    AtObstacle = ObstacleAction.Turn,
                },
            },
        };
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(boundary, planner, 0, 0, Along.WithTrack, 0, 0, 1e12, 4, 1.25, false),
            Is.EqualTo(-1));
        // Sourcery's eleventh review of fork #678: the whole of the most reach is walked, a point a step (a walk left
        // out passed with no call at all), and no further.
        double pieces = GpsPipelineService.PlannerObstacleMostReachM / 0.5;
        Assert.That(planner.ReceivedCalls().Count(), Is.InRange(pieces + 1, pieces + 2), "pieces walked");

        // On the pass within the most reach an obstacle is met; past it, 10 m beyond its end, it is not.
        foreach (var (y, expected) in new[] { (95.0, 1), (110.0, -1) })
        {
            boundary.InnerBoundaries.Add(new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-0.5, y, 0), new(0.5, y, 0), new(0.5, y + 1, 0), new(-0.5, y + 1, 0) },
                AtObstacle = ObstacleAction.Turn,
            });
            Assert.That(GpsPipelineService.ObstacleOnPassAhead(boundary, planner, 0, 0, Along.WithTrack, 0, 0, 1e12, 4, 1.25, false),
                Is.EqualTo(expected), $"an obstacle on the pass {y} m ahead");
            boundary.InnerBoundaries.RemoveAt(1);
        }
    }

    [Test]
    public void A_point_of_the_pass_that_is_no_number_takes_autosteer_off()
    {
        // Sourcery's twelfth review of fork #678: a point of the planner's pass that is no number was walked as any
        // other, every box test with it false, so an obstacle on the pass was passed over as clear. The pass can't be
        // judged then: AutoSteer goes off, the first obstacle that counts named, as for a place that is no number.
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-100, -100, 0), new(100, -100, 0), new(100, 1000, 0), new(-100, 1000, 0) },
            },
            InnerBoundaries = new List<BoundaryPolygon>
            {
                new()
                {
                    Points = new List<BoundaryPoint> { new(50, 50, 0), new(51, 50, 0), new(51, 51, 0), new(50, 51, 0) },
                    AtObstacle = ObstacleAction.DriveThrough,
                },
                new()
                {
                    Points = new List<BoundaryPoint> { new(60, 60, 0), new(61, 60, 0), new(61, 61, 0), new(60, 61, 0) },
                    AtObstacle = ObstacleAction.Turn,
                },
                new()
                {
                    Points = new List<BoundaryPoint> { new(-0.5, 10, 0), new(0.5, 10, 0), new(0.5, 11, 0), new(-0.5, 11, 0) },
                    AtObstacle = ObstacleAction.Turn,
                },
            },
        };
        var good = Substitute.For<ITurnPlanner>();
        good.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>()).Returns(ci => new Vec3(0, ci.ArgAt<double>(1), 0));
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(boundary, good, 0, 0, Along.WithTrack, 0, 0, 15, 4, 1.25, false),
            Is.EqualTo(2), "every point a number: the obstacle on the pass met");
        foreach (var (name, bad) in new (string, Func<double, Vec3?>)[]
                 {
                     ("its first point", s => s < 0.25 ? new Vec3(double.NaN, 0, 0) : null),
                     ("a point ahead", s => s > 4 && s < 6 ? new Vec3(0, double.PositiveInfinity, 0) : null),
                     // The line ends at N 3: every point past 2.9 m along is that one, so the walk finds the end there
                     // and looks on along its heading, which is no number (the run to N 3 meets nothing: Sourcery's
                     // sixteenth review asked; with the heading's check undone the obstacle on the pass is never met).
                     ("its heading where the line ends", s => s > 2.9 ? new Vec3(0, 3, double.NaN) : null),
                 })
        {
            var planner = Substitute.For<ITurnPlanner>();
            planner.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>())
                .Returns(ci => bad(ci.ArgAt<double>(1)) ?? new Vec3(0, ci.ArgAt<double>(1), 0));
            Assert.That(GpsPipelineService.ObstacleOnPassAhead(boundary, planner, 0, 0, Along.WithTrack, 0, 0, 15, 4, 1.25, false),
                Is.EqualTo(1), $"{name} no number: the first obstacle that counts named");
        }
    }

    [Test]
    public void A_pass_that_ends_is_looked_at_on_past_its_end_no_further_than_the_reach()
    {
        // Sourcery's sixteenth review of fork #678: past the end of the pass's line the look went on along its last
        // heading for the reach less k - 2 steps, one step more than the way walked when the end lay on a point of the
        // walk, so an obstacle up to half a metre past the reach took AutoSteer off. The look now ends at the reach.
        // Reach 15 m (0.5 m steps), no keep-out; the pass north to its end, then on straight north.
        foreach (double end in new[] { 5.0, 5.2 })
        {
            var planner = Substitute.For<ITurnPlanner>();
            planner.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>())
                .Returns(ci => new Vec3(0, Math.Min(ci.ArgAt<double>(1), end), 0));
            Assert.That(GpsPipelineService.ObstacleOnPassAhead(Squares(new[] { (0.0, 15.3) }), planner, 0, 0, Along.WithTrack,
                0, 0, 15, 0, 0, false), Is.EqualTo(-1), $"ending at N {end}: an obstacle from N 15.1, past the reach, is not met");
            Assert.That(GpsPipelineService.ObstacleOnPassAhead(Squares(new[] { (0.0, 14.9) }), planner, 0, 0, Along.WithTrack,
                0, 0, 15, 0, 0, false), Is.EqualTo(0), $"ending at N {end}: an obstacle within the reach is met");
        }
    }

    [Test]
    public void A_pass_bent_sharply_is_walked_round_its_bend_not_taken_to_end_there()
    {
        // Sourcery's thirteenth review of fork #678: a chord under half a step was taken for the end of the pass's line,
        // and a pass bent sharply between two points of the walk was looked at straight on past the bend, so an obstacle
        // on the pass after the bend was not met. Only a point that does not move, with the walk's furthest point there
        // too, is the end now. The pass goes north to N 5.25, then turns back 170 degrees; an obstacle 8 m on after the
        // bend, far from the way north. The walk's points at N 5.0 and 0.25 m past the bend are 4 cm apart.
        var boundary = Squares(new[] { (8 * Math.Sin(170 * Math.PI / 180), 5.25 + 8 * Math.Cos(170 * Math.PI / 180)) });
        var bent = Substitute.For<ITurnPlanner>();
        bent.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>()).Returns(ci =>
        {
            double at = ci.ArgAt<double>(1);
            if (at <= 5.25) return new Vec3(0, at, 0);
            double past = Math.Min(at - 5.25, 20), back = 170 * Math.PI / 180;
            return new Vec3(past * Math.Sin(back), 5.25 + past * Math.Cos(back), back);
        });
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(boundary, bent, 0, 0, Along.WithTrack, 0, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "met on the pass after its bend");

        // A point that comes back to where the one before was (a hairpin) and moves on: walked on, not the end.
        var hairpin = Substitute.For<ITurnPlanner>();
        hairpin.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>()).Returns(ci =>
        {
            double at = ci.ArgAt<double>(1);
            if (at <= 5) return new Vec3(0, at, 0);
            if (at <= 5.6) return new Vec3(0, 5, Math.PI / 2);
            return new Vec3(at - 5.6, 5, Math.PI / 2);
        });
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(Squares(new[] { (6.0, 5.0) }), hairpin, 0, 0, Along.WithTrack, 0, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "met on the pass after the point that stayed");

        // The line's end, where every point after it is the same: the rest looked at straight on along its heading.
        var ends = Substitute.For<ITurnPlanner>();
        ends.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>()).Returns(ci => new Vec3(0, Math.Min(ci.ArgAt<double>(1), 5), 0));
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(Squares(new[] { (0.0, 12.0) }), ends, 0, 0, Along.WithTrack, 0, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "straight on past the line's end");
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(Squares(new[] { (6.0, 5.0) }), ends, 0, 0, Along.WithTrack, 0, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(-1), "beside the line's end, clear of the way on");
    }

    [Test]
    public void In_the_gap_before_a_stretch_ending_at_an_obstacle_the_planners_answer_is_waited_for_from_there()
    {
        // Sourcery's sixth review of fork #678: the wait for the planner's answer started only on the stretch, so
        // engaged in the gap beside one obstacle, before a short stretch ending at another, the tractor went on into
        // that stretch before its answer time began. Two trees: one beside pass 0 (its pass cut there, 1.5 m clear of
        // the wheels), one on it 15 m on; the planner never answers.
        var fence = new List<Vec2> { new(0, 0), new(200, 0), new(200, FenceN), new(0, FenceN) };
        var field = new CorpusField("Two trees", fence, new List<IReadOnlyList<Vec2>> { Tree(106.5, 100), Tree(TreeE, 115) },
            new List<(string, IReadOnlyList<Vec3>)> { ("AB", new List<Vec3> { new(100, 10, 0), new(100, 290, 0) }) });
        var c = new CorpusCase(field, 0, PlannerCorpus.Rigs.Single(r => r.Name == "6m-r6"), false, new TurnMode(TurnOrder.Normal), "normal");
        using var rig = new PlannedTurnRig(c, fixesToAnswer: 100000);
        Choose(rig, ObstacleAction.Turn);
        var stretches = rig.Planner!.Stretches(0);
        Assume.That(stretches.Count, Is.EqualTo(3), "pass 0 cut beside the first tree and at the second");
        double gapFrom = stretches[0].To, gapTo = stretches[1].From;
        var inGap = rig.Planner.PointOn(0, (gapFrom + gapTo) / 2, Along.WithTrack);
        var entry = rig.Planner.PointOn(0, gapTo, Along.WithTrack);
        rig.PutAt(0, new Vec3(inGap.Easting, inGap.Northing, 0));
        var (why, waited) = DriveToStopWaited(rig, 300, () => rig.Position.Northing > 120);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo("AutoSteer off: Inner 2 ahead and no U-turn before it. Steer by hand."));
            Assert.That(rig.Pipeline.PlannerDrive?.End, Is.EqualTo(EndOutcome.Asking), "off while the planner still asks");
            Assert.That(rig.Position.Northing, Is.LessThan(entry.Northing + 1), "its answer time counted from the gap");
            // Its answer time driven before it, from the gap: stopped at once, the distance above passed too (Sourcery's
            // tenth review of fork #678).
            Assert.That(waited, Is.GreaterThanOrEqualTo(AnswerWaitM - 0.01), "its answer time driven first");
        });
    }

    [Test]
    public void Before_or_past_a_stretch_the_way_onto_the_pass_is_looked_at_too()
    {
        // Sourcery's fourth review of fork #678: before or past a stretch the planner's pass was walked from the
        // tractor's place on it, and an obstacle between an off-line tractor and the pass was never looked at.
        static Boundary With(double e, double n) => new()
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-100, -100, 0), new(100, -100, 0), new(100, 100, 0), new(-100, 100, 0) },
            },
            InnerBoundaries = new List<BoundaryPolygon>
            {
                new()
                {
                    Points = new List<BoundaryPoint>
                    {
                        new(e - 0.2, n - 0.2, 0), new(e + 0.2, n - 0.2, 0), new(e + 0.2, n + 0.2, 0), new(e - 0.2, n + 0.2, 0),
                    },
                    AtObstacle = ObstacleAction.Turn, IsHard = false,
                },
            },
        };
        // The pass runs north along E 0, its line from N lo to N hi (the point stays at an end past it, as the
        // planner's table does).
        static ITurnPlanner Pass(double lo, double hi)
        {
            var planner = Substitute.For<ITurnPlanner>();
            planner.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>())
                .Returns(ci => new Vec3(0, Math.Clamp(ci.ArgAt<double>(1), lo, hi), 0));
            return planner;
        }
        const double hard = 3.95, soft = 1.25;
        var longPass = Pass(-10, 50);
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(With(2, 4), longPass, 0, 0, Along.WithTrack, 3, 0, 15, hard, soft, false),
            Is.EqualTo(0), "between the tractor and the pass");
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(With(2, 4), longPass, 0, 0, Along.WithTrack, 0, 0, 15, hard, soft, false),
            Is.EqualTo(-1), "on the pass, the obstacle 1.8 m beside it is clear of the wheels");

        // 3 m beside a pass whose line ends 2 m ahead: the way onto it goes on past the end, as the tractor does.
        var shortPass = Pass(0, 10);
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(With(1.8, 11.5), shortPass, 0, 8, Along.WithTrack, 3, 8, 15, hard, soft, false),
            Is.EqualTo(0), "on the way onto the pass past its end");
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(With(0, 13), shortPass, 0, 8, Along.WithTrack, 0, 8, 15, hard, soft, false),
            Is.EqualTo(0), "straight on past the line's end");
    }

    // Soft squares of 0.4 m, centred where given, in a field 200 m across; the outline given last, if any.
    private static Boundary Squares(IReadOnlyList<(double E, double N)> centres, List<BoundaryPoint>? outline = null)
    {
        var inner = centres.Select(c => new BoundaryPolygon
        {
            Points = new List<BoundaryPoint>
            {
                new(c.E - 0.2, c.N - 0.2, 0), new(c.E + 0.2, c.N - 0.2, 0), new(c.E + 0.2, c.N + 0.2, 0), new(c.E - 0.2, c.N + 0.2, 0),
            },
            AtObstacle = ObstacleAction.Turn, IsHard = false,
        }).ToList();
        if (outline != null) inner.Add(new BoundaryPolygon { Points = outline, AtObstacle = ObstacleAction.Turn, IsHard = false });
        return new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-100, -100, 0), new(100, -100, 0), new(100, 200, 0), new(-100, 200, 0) },
            },
            InnerBoundaries = inner,
        };
    }

    [Test]
    public void A_measure_that_is_no_number_still_keeps_the_rig_off_obstacles()
    {
        // Sourcery's eighth review of fork #678: a tool offset that was no number made every keep-out no number, and
        // no obstacle's box was ever near a piece, so the guard never stopped AutoSteer.
        var (hard, soft) = GpsPipelineService.PlannerKeepOuts(6, double.NaN, 1.9);
        Assert.That(hard, Is.EqualTo(3).Within(1e-9), "half the implement, its offset none");
        Assert.That(soft, Is.EqualTo(1.25).Within(1e-9), "half the track and 0.3 m");
        var (hardNone, softNone) = GpsPipelineService.PlannerKeepOuts(double.NaN, double.PositiveInfinity, double.NaN);
        // Sourcery's twelfth review of fork #678: every measure no number is none, and the wheels' 0.3 m is still kept
        // (half of no track and 0.3 m, wider than half of no implement): held to that, not only to a number, and an
        // obstacle beside the line within it, not on it, is met; one further out is not.
        Assert.That(hardNone, Is.EqualTo(0.3).Within(1e-9), "every measure no number: the wheels' 0.3 m from a hard one");
        Assert.That(softNone, Is.EqualTo(0.3).Within(1e-9), "and from a soft one");
        // Sourcery's thirteenth review of fork #678: a track width under 0 is none too; it made the hard keep-out less than
        // the wheels' own room (a narrow implement: half of it, 0.2 m, against 0.3 m), and a hard obstacle beside the pass
        // the wheels run into was not met.
        var (hardNeg, softNeg) = GpsPipelineService.PlannerKeepOuts(0.4, 0, -2);
        Assert.That(hardNeg, Is.EqualTo(0.3).Within(1e-9), "a track width under 0: the wheels' 0.3 m from a hard one");
        Assert.That(softNeg, Is.EqualTo(0.3).Within(1e-9), "and from a soft one");
        var straight = new List<Vec3> { new(0, 0, 0), new(0, 50, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.45, 5.0) }), straight, 0, 0, 0, 15, hardNone, softNone, false),
            Is.EqualTo(0), "0.25 m beside the line: within the keep-out");
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.6, 5.0) }), straight, 0, 0, 0, 15, hardNone, softNone, false),
            Is.EqualTo(-1), "0.4 m beside the line: clear");
        var line = new List<Vec3> { new(0, 0, 0), new(0, 50, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 5.0) }), line, 0, 0, 0, 15, double.NaN, double.NaN, false),
            Is.EqualTo(0), "keep-outs that are no number: an obstacle on the line is still met");
    }

    [Test]
    public void At_a_sharp_bend_the_line_steered_is_walked_the_way_the_tractor_faces()
    {
        // Sourcery's eighth review of fork #678: at a point of the line both pieces beside it are nearest the tractor,
        // and the first one alone decided the way: at a bend of 135 degrees, the piece behind it, and the walk went back
        // along the line. The line goes north to (0, 0), then south-east; the tractor just outside the bend, heading
        // south-east; an obstacle 5 m on along the second piece.
        var line = new List<Vec3> { new(0, -20, 0), new(0, 0, 0), new(10, -10, 0) };
        double southEast = 3 * Math.PI / 4;
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (3.5, -3.5) }), line, -0.1, 0.1, southEast, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "met on the piece ahead");
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, -8.0) }), line, -0.1, 0.1, southEast, 15, 3.95, 1.25, false),
            Is.EqualTo(-1), "the piece behind the bend is not walked");
    }

    [Test]
    public void A_tractor_past_the_lines_end_looks_ahead_from_where_it_is()
    {
        // Sourcery's eighth review of fork #678: past the end of the line steered the rest of the reach was looked at
        // from the line's end, behind the tractor: an obstacle it had passed stopped it, and the reach ahead of it was
        // short by as much. The line ends at N 10; the tractor at N 16 heading north, a reach of 15 m.
        var line = new List<Vec3> { new(0, 0, 0), new(0, 10, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 13.0) }), line, 0, 16, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(-1), "an obstacle the tractor has passed");
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 29.0) }), line, 0, 16, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "13 m ahead of the tractor, within its reach");
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (1.0, 21.0) }), line, 3, 16, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "3 m beside the line's run-on: on its way onto it");
    }

    [Test]
    public void A_line_with_its_points_at_one_place_is_never_taken_as_clear()
    {
        // Sourcery's seventeenth review of fork #678: a line steered whose points are all at one place had no way to look
        // along, and only that place was looked at; a point repeated at the line's end gave no way past it either, and
        // nothing was looked at straight on from there. The first takes AutoSteer off (the first obstacle that counts
        // named), the second is looked at past its end along the line's last piece.
        var far = Squares(new[] { (60.0, 150.0) });
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(0, 5, 0), new(0, 5, 0), new(0, 5, 0) },
            0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(0), "every point at one place: no clear way");
        var repeatedEnd = new List<Vec3> { new(0, 0, 0), new(0, 10, 0), new(0, 10, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 18.0) }), repeatedEnd, 0, 10, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "the line's end repeated, the tractor at it: 8 m on past it, within the reach");
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 30.0) }), repeatedEnd, 0, 10, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(-1), "20 m on past it, beyond the reach: clear");
    }

    [Test]
    public void Where_the_line_crosses_itself_the_branch_the_tractor_follows_is_walked()
    {
        // Sourcery's eighteenth review of fork #678: a line steered that crosses itself (a curve driven in a loop) has
        // two pieces at the crossing, and the nearest one, on the other branch, was walked. Here the tractor heads south
        // on the branch along E = 0, 0.2 m off it, 0.1 m off the branch along N = 0 it crosses: the obstacle on its own
        // branch 8 m ahead is named, not the one 8 m along the other branch.
        var loop = new List<Vec3> { new(-50, 0, 0), new(50, 0, 0), new(50, 30, 0), new(0, 30, 0), new(0, -50, 0) };
        var boundary = Squares(new[] { (0.0, -8.0), (8.0, 0.0) });
        Assert.That(GpsPipelineService.ObstacleAlongLine(boundary, loop, 0.2, 0.1, Math.PI, 15, 3.95, 1.25, false), Is.EqualTo(0),
            "heading south at the crossing: the south branch");
        Assert.That(GpsPipelineService.ObstacleAlongLine(boundary, loop, 0.1, 0.2, Math.PI / 2, 15, 3.95, 1.25, false), Is.EqualTo(1),
            "heading east at the crossing: the east branch");
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (8.0, 0.0) }), loop, 0.2, 0.1, Math.PI, 15, 3.95, 1.25, false),
            Is.EqualTo(-1), "heading south with an obstacle only on the other branch: clear");
    }

    [Test]
    public void A_straight_pass_is_looked_at_in_one_run_and_the_first_obstacle_along_it_is_named()
    {
        // Sourcery's eighth review of fork #678: every 0.5 m piece of the walk ahead walked the whole outline of an
        // obstacle near it, 200 times for a long obstacle beside a pass. A straight pass is one run now. An obstacle in
        // the shape of a U round the pass, its arms 2.5 m either side of it (clear of the wheels) and joined 5 m past the
        // reach, its box taking in every piece, so its edges are walked wherever the box test lets them be (a strip on
        // one side only was left out by its box: Sourcery's thirteenth review), each arm of 420 points a side.
        var planner = Substitute.For<ITurnPlanner>();
        planner.PointOn(Arg.Any<int>(), Arg.Any<double>(), Arg.Any<Along>())
            .Returns(ci => new Vec3(0, ci.ArgAt<double>(1), 0));
        var strip = Enumerable.Range(0, 420).Select(i => new BoundaryPoint(-2.5, i * 0.25, 0))
            .Concat(Enumerable.Range(0, 420).Select(i => new BoundaryPoint(2.5, 105 - i * 0.25, 0)))
            .Concat(Enumerable.Range(0, 424).Select(i => new BoundaryPoint(3.0, i * 0.25, 0)))
            .Concat(Enumerable.Range(0, 424).Select(i => new BoundaryPoint(-3.0, 106 - i * 0.25, 0))).ToList();
        var before = WorkCounters.Take();
        int hit = GpsPipelineService.ObstacleOnPassAhead(Squares(Array.Empty<(double, double)>(), strip), planner, 0, 0,
            Along.WithTrack, 0, 0, 100, 3.95, 1.25, false);
        long edges = (WorkCounters.Take() - before).PolygonEdges;
        Assert.That(hit, Is.EqualTo(-1), "clear of the wheels");
        Assert.That(edges, Is.GreaterThan(0), "its outline walked: the U's box takes in every piece (Sourcery's twentieth review)");
        Assert.That(edges, Is.LessThanOrEqualTo(3 * strip.Count), "the outline walked once (and its index built once), not for every piece");

        // Two obstacles on the pass, the second in the list nearer: the first met along the pass is the one named.
        Assert.That(GpsPipelineService.ObstacleOnPassAhead(Squares(new[] { (0.0, 12.0), (0.0, 5.0) }), planner, 0, 0,
            Along.WithTrack, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(1));
    }

    [Test]
    public void A_stretch_with_no_end_is_the_same_question_at_every_fix()
    {
        // Sourcery's ninth review of fork #678: a stretch with no end is asked for as an end at infinity, and infinity
        // less infinity is no number, so the face-out and headland waits asked it anew at every fix.
        var planner = Substitute.For<ITurnPlanner>();
        var endless = new GpsPipelineService.PlannerQuestion(planner, double.PositiveInfinity);
        Assert.That(endless.Is(planner, double.PositiveInfinity), Is.True, "the same stretch with no end");
        Assert.That(endless.Is(planner, double.NegativeInfinity), Is.False, "the other way along the pass");
        Assert.That(endless.Is(planner, 1e9), Is.False, "a stretch with an end");
        Assert.That(endless.Is(planner, double.NaN), Is.False, "no stretch ahead");
    }

    [Test]
    public void Of_two_obstacles_on_one_piece_of_the_line_the_nearer_is_named()
    {
        // Sourcery's ninth review of fork #678: the first in the inner boundaries that a piece met was named, and a piece
        // of the line steered can be metres long: the second in the list, 3 m ahead, is the one the tractor meets first.
        var line = new List<Vec3> { new(0, -20, 0), new(0, 20, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 8.0), (0.0, 3.0) }), line, 0, 0, 0, 15, 0.5, 0.5, false),
            Is.EqualTo(1));
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 3.0), (0.0, 8.0) }), line, 0, 0, 0, 15, 0.5, 0.5, false),
            Is.EqualTo(0), "listed the other way round, still the nearer");
    }

    [Test]
    public void With_a_position_that_is_no_number_the_first_obstacle_that_counts_is_named()
    {
        // Sourcery's ninth review of fork #678: a position that is no number passed every obstacle over as clear (each
        // box test with no number is false); the guard now takes AutoSteer off, naming the first obstacle not driven
        // through.
        var boundary = Squares(new[] { (0.0, 5.0), (0.0, 9.0) });
        boundary.InnerBoundaries[0].AtObstacle = ObstacleAction.DriveThrough;
        Assert.That(GpsPipelineService.FirstObstacleThatCounts(boundary), Is.EqualTo(1));
        boundary.InnerBoundaries[1].AtObstacle = ObstacleAction.DriveThrough;
        Assert.That(GpsPipelineService.FirstObstacleThatCounts(boundary), Is.EqualTo(-1), "none that counts");
    }

    [Test]
    public void Two_ends_half_a_metre_apart_are_two_questions()
    {
        // Sourcery's tenth review of fork #678: any end within the obstacle walk's step (0.5 m) was the same question,
        // so another stretch's end that near kept the time waited for the last one. The same end, rounded, still is.
        var planner = Substitute.For<ITurnPlanner>();
        var asked = new GpsPipelineService.PlannerQuestion(planner, 150.0);
        Assert.That(asked.Is(planner, 150.0 + 1e-9), Is.True, "the same end, rounded");
        Assert.That(asked.Is(planner, 150.3), Is.False, "an end 0.3 m on");
        Assert.That(asked.Is(planner, 149.7), Is.False, "an end 0.3 m back");
    }

    [Test]
    public void Of_two_obstacles_on_one_piece_the_one_met_first_is_named()
    {
        // Sourcery's tenth review of fork #678: ranked by their distance from the piece's start, an obstacle beside the
        // start that the piece comes within its keep-out of only 5 m on was named before a square across it 2.3 m on.
        var wedge = new List<BoundaryPoint> { new(-0.8, -1, 0), new(-0.75, -1, 0), new(-0.25, 9, 0), new(-0.3, 9, 0) };
        var line = new List<Vec3> { new(0, -20, 0), new(0, 20, 0) };
        Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 3.0) }, wedge), line, 0, 0, 0, 15, 0.5, 0.5, false),
            Is.EqualTo(0), "the square, met first");
        Assert.That(GpsPipelineService.CapsuleEntry(0, 0, 0, 10, -1, 5, 1, 5, 0.5), Is.EqualTo(0.45).Within(1e-9), "across an edge");
        Assert.That(GpsPipelineService.CapsuleEntry(0, 0, 0, 10, 0.3, 5, 3, 5, 0.5), Is.EqualTo(0.46).Within(1e-9), "round its end");
        Assert.That(GpsPipelineService.CapsuleEntry(0, 0, 0, 10, 2, 5, 3, 5, 0.5), Is.EqualTo(double.PositiveInfinity), "never near");
        Assert.That(GpsPipelineService.CapsuleEntry(0, 0, 0, 10, -1, 0.2, 1, 0.2, 0.5), Is.EqualTo(0), "near it at the start");
    }

    [Test]
    public void Backing_up_with_an_obstacle_in_front_leaves_autosteer_on()
    {
        // Sourcery's tenth review of fork #678: the look ahead along the way the tractor faces stopped a tractor backing
        // away from a soft tree the planner had no way round. Going forward again it stops as before.
        using var rig = new PlannedTurnRig(Case());
        Choose(rig, ObstacleAction.Turn);
        // Backed up 2 m first with AutoSteer off, so the app knows it is backing up (from the way the fixes go against
        // the heading), then engaged backing up, the tree 7 m in front, within the guard's reach.
        rig.PutAt(0, new Vec3(PassEasting(rig), TreeN - 2 - 5, 0));
        rig.Pipeline.SetAutoSteerEngaged(false);
        rig.Reverse(2);
        rig.Pipeline.SetAutoSteerEngaged(true);
        rig.Reverse(4);
        Assert.Multiple(() =>
        {
            Assert.That(rig.AutoSteerOn, Is.True, "AutoSteer on backing up");
            Assert.That(rig.Pipeline.PlannerDrive?.End, Is.EqualTo(EndOutcome.NoTurn), "with the planner's no turn before the tree");
        });
        var (why, _) = DriveToStop(rig, 200, () => rig.Position.Northing > TreeN + 10);
        Assert.That(why, Is.EqualTo(ObstacleAhead), "forward again, off before the tree");
    }

    [Test]
    public void On_a_pass_with_no_stretch_a_manual_turn_not_answered_leaves_the_line_looked_at()
    {
        // Sourcery's tenth review of fork #678: on a pass with no stretch (here the one beyond the last pass the planner
        // has, 1 m from the fence) a manual turn asked and not yet answered took the look to the wait for an end, which
        // such a pass never has, and AutoSteer stayed on into a soft obstacle on the line.
        const double e = 199, size = 0.4;
        var post = new List<Vec2> { new(e - size, TreeN - size), new(e + size, TreeN - size), new(e + size, TreeN + size), new(e - size, TreeN + size) };
        using var rig = new PlannedTurnRig(Case(obstacle: post), fixesToAnswer: 100000);
        Choose(rig, ObstacleAction.Turn);
        int pass = rig.Planner!.PassRange!.Value.Highest + 1;
        rig.PutAt(pass, new Vec3(e, TreeN - 25, 0));
        rig.Fix();
        Assume.That(rig.Pipeline.PlannerDrive?.State, Is.EqualTo(PlannedDriveState.OnNoStretch), "a pass with no stretch");
        rig.Manual(left: true);
        var (why, nearest) = DriveToStop(rig, 400, () => rig.Position.Northing > TreeN + 10);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.EqualTo(ObstacleAhead));
            Assert.That(nearest, Is.GreaterThan(5), "off well before the obstacle");
        });
    }

    [Test]
    public void Geometry_that_is_no_number_is_never_taken_as_clear()
    {
        // Sourcery's fourteenth review of fork #678: a line steered with no point that is a number, or one that is not a
        // number ahead within the reach, and an obstacle with a corner that is not a number, were all passed over as
        // clear. Each now takes AutoSteer off (the first obstacle that counts, or the outline that can't be judged named).
        var far = Squares(new[] { (60.0, 150.0) });
        double nan = double.NaN, inf = double.PositiveInfinity;
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(nan, nan, 0), new(nan, nan, 0) }, 0, 0, 0, 15, 3.95, 1.25, false),
            Is.EqualTo(0), "no point of the line a number");
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(0, -20, 0), new(0, 5, 0), new(nan, nan, 0), new(0, 40, 0) },
            0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(0), "a point that is no number 5 m ahead");
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(0, -20, 0), new(0, 5, 0), new(0, inf, 0) },
            0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(0), "a point at infinity ahead");
        // Its fifteenth review: a point that is no number anywhere on the line, past the reach or behind the tractor too.
        // Looked at only ahead within the reach, a gap behind the tractor let the nearest piece be one past it, and what
        // the gap hid was taken as clear.
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(0, -20, 0), new(0, 40, 0), new(nan, nan, 0) },
            0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(0), "a point that is no number past the reach");
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(0, -40, 0), new(nan, nan, 0), new(0, -2, 0), new(0, 40, 0) },
            0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(0), "a point that is no number behind the tractor, the nearest piece past it");
        Assert.That(GpsPipelineService.ObstacleAlongLine(far, new List<Vec3> { new(0, -40, 0), new(0, -2, 0), new(0, 40, 0) },
            0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(-1), "the same line with every point a number: clear");

        var line = new List<Vec3> { new(0, -20, 0), new(0, 40, 0) };
        foreach (double bad in new[] { nan, inf })
        {
            var outline = new List<BoundaryPoint> { new(50, 50, 0), new(51, 50, 0), new(51, bad, 0), new(50, 51, 0) };
            Assert.That(GpsPipelineService.ObstacleAlongLine(far, line, 0, 0, 0, 15, 3.95, 1.25, false), Is.EqualTo(-1), "clear");
            Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (60.0, 150.0) }, outline), line, 0, 0, 0, 15, 3.95, 1.25, false),
                Is.EqualTo(1), $"an obstacle 50 m away with a corner at {bad}: met");
            Assert.That(GpsPipelineService.ObstacleAlongLine(Squares(new[] { (0.0, 5.0) }, outline), line, 0, 0, 0, 15, 3.95, 1.25, false),
                Is.EqualTo(1), $"of it and one 5 m ahead, the one with a corner at {bad}, met at once, is named");
        }
    }

    [Test]
    public void On_a_pass_with_no_stretch_no_turn_is_laid_out_and_the_line_is_still_looked_at()
    {
        // Sourcery's fourteenth review of fork #678 asked whether a turn laid out on a pass with no stretch is stopped by
        // the line it leaves. None is laid out there: the planner asks an end only for a stretch (a turn planned before a
        // lateral move, a nudge or another track is dropped), and a pass with no stretch is one the rig does not fit, so
        // the manual turn asked there is refused ("no room") and the line is still looked at: the tenth review's pass and
        // post, the planner answering. A manual turn the planner does answer is driven at once (PlannedDrive.StartManual),
        // published as being driven in the same cycle, before the look, which leaves a turn being driven alone.
        const double e = 199, size = 0.4;
        var post = new List<Vec2> { new(e - size, TreeN - size), new(e + size, TreeN - size), new(e + size, TreeN + size), new(e - size, TreeN + size) };
        using var rig = new PlannedTurnRig(Case(obstacle: post));
        Choose(rig, ObstacleAction.Turn);
        int pass = rig.Planner!.PassRange!.Value.Highest + 1;
        rig.PutAt(pass, new Vec3(e, TreeN - 25, 0));
        rig.Fix();
        Assume.That(rig.Pipeline.PlannerDrive?.State, Is.EqualTo(PlannedDriveState.OnNoStretch), "a pass with no stretch");
        rig.Manual(left: true);
        string? why = null;
        bool laidOut = false;
        for (int i = 0; i < 400 && why == null && rig.Position.Northing < TreeN + 10; i++)
        {
            var r = rig.Fix();
            laidOut |= rig.Pipeline.YouTurnWorking.TurnPath != null;
            if (!rig.AutoSteerOn) why = r.DisengageReason;
        }
        Assert.Multiple(() =>
        {
            Assert.That(rig.Notices.Select(n => n.Text), Has.Some.Contains("no room to turn here"), "the manual turn refused");
            Assert.That(laidOut, Is.False, "no turn laid out on the pass with no stretch");
            Assert.That(why, Is.EqualTo(ObstacleAhead), "the line looked at, off before the post");
        });
    }
}
