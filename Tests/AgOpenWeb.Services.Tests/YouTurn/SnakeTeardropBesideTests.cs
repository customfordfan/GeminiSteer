// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The snake (skip worked passes) with the teardrop U-turn on (<see cref="GuidanceConfig.UTurnTeardrop"/>):
/// where an obstacle stops the pass, the pass still to do beside the tractor's, nearer than the order's
/// and within twice the radius, is looked at too, and its turn (a teardrop into the room on the free
/// side) is taken when it leaves less of the two passes to do. On a tester's field (Couto da Ribeira,
/// 27 Nov 2026, two rows skipped) the snake on 28R turned onto 24R, seated back 20 m for Inner 1's
/// tip, and never looked at 27R beside it. Here the obstacle's face comes towards the tractor on the
/// order's side, so the turn onto the order's pass, three over, is made early, and goes away from it on
/// the other side, where the teardrop onto the pass beside loops. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class SnakeTeardropBesideTests
{
    private const double ToolWidth = 6.0;
    private const double Radius = 6.0;

    // Pass k is x = 6k + 3.
    private static double PassX(int k) => 6 * k + 3;

    private YouTurnStateMachine _sm = null!;
    private Boundary _boundary = null!;
    private Models.Track.Track _track = null!;
    private List<Vec3> _turnLine = null!;
    private List<Vec3> _crop = null!;
    private ListLogger _log = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.5;
        c.Vehicle.MaxSteerAngle = 35;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(ToolWidth * 100));
        c.Tool.IsHeadlandSectionControl = true;
        c.Guidance.UTurnRadius = Radius;
        c.Guidance.UTurnDistanceFromBoundary = 1.0;
        c.Guidance.UTurnStyle = 0;
        c.Guidance.UTurnTeardrop = true;

        var offset = new PolygonOffsetService();
        _log = new ListLogger();
        _sm = new YouTurnStateMachine(
            new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, offset, c),
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, c), _log, c);
        _track = Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));

        // The field's east edge 37 m from pass 0, its headland 20 m wide: passes 1 and 2 are the last
        // on that side, and the order goes west from pass 0 (0, -3, -6, ...).
        var outer = new List<Vec2> { new(-100, -150), new(40, -150), new(40, 150), new(-100, 150) };
        _boundary = new Boundary { OuterBoundary = Ring(outer) };
        // A U-turn obstacle across the passes: its face square to them at y = 40 at x = 0, going away
        // at 45° to the east (y = 40 + x) and coming towards the tractor at 45° to the west, to y = 10.
        var obstacle = Ring(new List<Vec2> { new(-70, 10), new(-30, 10), new(0, 40), new(30, 70), new(30, 120), new(-70, 120) });
        obstacle.AtObstacle = ObstacleAction.Turn;
        _boundary.InnerBoundaries.Add(obstacle);
        _turnLine = offset.CalculatePointHeadings(offset.CreateInwardOffset(outer, 1.0)!);
        _crop = offset.CalculatePointHeadings(new List<Vec2> { new(-80, -130), new(20, -130), new(20, 130), new(-80, 130) });
    }

    private static BoundaryPolygon Ring(List<Vec2> points)
    {
        var p = new BoundaryPolygon { Points = points.Select(q => new BoundaryPoint(q.Easting, q.Northing, 0)).ToList() };
        p.UpdateBounds();
        return p;
    }

    // Pass 0 heading north, the passes east of it worked: pass -3 is the order's next.
    private (string? Said, YouTurnWorkingState Turn) Tick()
    {
        var (said, turn, _) = TickWithGuidance();
        return (said, turn);
    }

    private YouTurnStateMachine.TickContext Ctx(double north = 0, bool map = true)
    {
        Func<double, double, bool>? covered = map ? (e, n) => e > PassX(0) + ToolWidth / 2 : null;
        return new YouTurnStateMachine.TickContext(
            new Position { Easting = PassX(0), Northing = north, Heading = 0, Speed = 2.78 },
            _track, _boundary, _turnLine,
            UTurnSkipRows: 2, IsSkipWorkedMode: true,
            HeadlandCalculatedWidth: 20, HeadlandDistance: 20,
            IsPointCovered: covered, WorkHeadlandLine: _crop, PassEndLine: _crop);
    }

    private (string? Said, YouTurnWorkingState Turn, GuidanceWorkingState Guidance) TickWithGuidance(double north = 0, bool map = true)
    {
        var ctx = Ctx(north, map);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        var effects = _sm.Tick(ctx, guidance, turn);
        string? said = effects.StatusMessage;
        if (turn.TurnPath == null) effects = _sm.Tick(ctx, guidance, turn);
        return (effects.StatusMessage ?? said, turn, guidance);
    }

    [Test]
    public void The_pass_beside_with_a_teardrop_when_it_leaves_less_to_do_than_the_order_s_pass()
    {
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake") || l.Contains("teardrop"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-1), "the pass beside");
        Assert.That(turn.TurnPath!.Max(p => p.Easting), Is.GreaterThan(PassX(0) + 2 * Radius - 1),
            "a teardrop: its loop on the free side, to the east");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake: turning onto pass -1 beside")), Is.True);
    }

    [Test]
    public void With_the_setting_off_the_order_s_pass()
    {
        ConfigurationStore.Instance.Guidance.UTurnTeardrop = false;
        var (said, turn) = Tick();

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-3));
        Assert.That(turn.TurnPath!.Max(p => p.Easting), Is.LessThan(PassX(0) + 1), "no loop to the east");
    }

    [Test]
    public void With_the_order_s_turn_seated_far_back_the_pass_beside()
    {
        // A small U-turn obstacle on pass -3 south of the big one: the turn onto pass -3 is seated
        // back past it.
        _boundary.InnerBoundaries.Add(Obstacle((-19, 0), (-11, 8)));
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake") || l.Contains("teardrop"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-1), "the pass beside");
        Assert.That(turn.TurnPath!.Max(p => p.Easting), Is.GreaterThan(PassX(0) + 2 * Radius - 1), "a teardrop");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake: turning onto pass -1 beside") && l.Contains("rather than pass -3")), Is.True);
    }

    [Test]
    public void With_the_setting_off_and_the_order_s_turn_seated_back_for_an_obstacle_a_nearer_pass()
    {
        // The teardrop off, and the turn onto the order's pass -3 seated back past a small U-turn
        // obstacle on it: a pass still to do nearer than the order's is built too (an omega or a
        // sagitta turn, no teardrop) and taken, as it leaves less of the two passes to do. On a tester's
        // field (Casa, the farm job harness, 3 Dec 2026) the turn onto the order's pass was seated back
        // 41 m for an obstacle, 117 m of the pass left to do, with a pass between whose turn needed no
        // setback (fork #472 had made that seated-back turn possible).
        ConfigurationStore.Instance.Guidance.UTurnTeardrop = false;
        _boundary.InnerBoundaries.Add(Obstacle((-19, 0), (-11, 8)));
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-1).Or.EqualTo(-2), "a pass nearer than the order's");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake: turning onto pass") && l.Contains("rather than pass -3")
            && !l.Contains("teardrop")), Is.True, "taken for leaving less to do, and no teardrop");
    }

    [Test]
    public void A_pass_beside_where_a_turn_landed_before_is_not_taken_again_over_the_order_s_pass()
    {
        // The case above, the turn onto the pass beside driven to its end, then the same end again with
        // the ground as it was: a turn onto the pass beside lands where the last one did and leaves the same
        // ground to do, so the gain the weighing sees was not had. The order's pass is taken. On a tester's
        // field (Casa, the farm job harness, a 3 m drill, 5 Dec 2026) the snake went 40 -> 39 -> 40 -> 39,
        // each turn onto the pass beside landing where the one before had and leaving the same 67.5 m.
        ConfigurationStore.Instance.Guidance.UTurnTeardrop = false;
        _boundary.InnerBoundaries.Add(Obstacle((-19, 0), (-11, 8)));
        // 30 m before where the first test stands, so the turn onto pass -3, seated back for the small
        // obstacle on it, still starts ahead of the tractor.
        const double North = -30;
        var (said, turn, guidance) = TickWithGuidance(North);
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-1).Or.EqualTo(-2), $"the scenario: the pass beside, not \"{said}\"");
        int beside = turn.ReturnPassTargetPath!.Value;
        turn.IsExecuting = true;
        _sm.CompleteFromGuidance(Ctx(North), guidance, turn);
        Assert.That(guidance.HowManyPathsAway, Is.EqualTo(beside), "the scenario: the turn landed on the pass beside");
        _log.Lines.Clear();

        (said, turn, _) = TickWithGuidance(North);
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-3), "the order's pass, not the pass beside again");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake: turning onto pass") && l.Contains("beside")), Is.False);
    }

    [Test]
    public void With_no_map_a_landing_made_before_the_field_changed_does_not_count()
    {
        // The case above with no job's map: the turn onto the pass beside lands, then the field changes
        // (a corner of the outer boundary moved, far from these passes). What a turn reached in the field
        // before is not what it reaches now, so that landing is forgotten (Sourcery on fork #547: with a
        // map the forgetting is done by TurnRepeatsLanding first, which with no map returns before it)
        // and the pass beside is weighed again as on the first turn.
        ConfigurationStore.Instance.Guidance.UTurnTeardrop = false;
        _boundary.InnerBoundaries.Add(Obstacle((-19, 0), (-11, 8)));
        _track.MarkPathWorked(1);
        _track.MarkPathWorked(2);
        const double North = -30;
        var (said, turn, guidance) = TickWithGuidance(North, map: false);
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-1).Or.EqualTo(-2), $"the scenario: the pass beside, not \"{said}\"");
        int beside = turn.ReturnPassTargetPath!.Value;
        turn.IsExecuting = true;
        _sm.CompleteFromGuidance(Ctx(North, map: false), guidance, turn);
        Assert.That(guidance.HowManyPathsAway, Is.EqualTo(beside), "the scenario: the turn landed on the pass beside");

        var corner = _boundary.OuterBoundary!.Points[0];
        _boundary.OuterBoundary.Points[0] = new BoundaryPoint(corner.Easting, corner.Northing - 1, 0);
        _boundary.OuterBoundary.UpdateBounds();
        _log.Lines.Clear();

        (said, turn, _) = TickWithGuidance(North, map: false);
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(beside), "the pass beside again: the landing was in another field");
    }

    [Test]
    public void With_no_turn_onto_the_order_s_pass_the_pass_beside_is_looked_at_with_the_nearest_one()
    {
        // A long U-turn obstacle along pass -3: no turn onto it at this end. The nearest pass still to
        // do on that side is looked for, and the pass beside with it.
        _boundary.InnerBoundaries.Add(Obstacle((-19, -125), (-11, 8)));
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake") || l.Contains("teardrop"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-1), "the pass beside");
        Assert.That(turn.TurnPath!.Max(p => p.Easting), Is.GreaterThan(PassX(0) + 2 * Radius - 1), "a teardrop");
    }

    [Test]
    public void The_order_s_pass_when_the_teardrop_onto_the_pass_beside_leaves_no_less_to_do()
    {
        // The obstacle's face square to the passes all along: the turn onto pass -3 is made at its
        // turn line, and the teardrop onto pass -1 lands well behind it.
        var flat = Ring(new List<Vec2> { new(-70, 40), new(30, 40), new(30, 120), new(-70, 120) });
        flat.AtObstacle = ObstacleAction.Turn;
        _boundary.InnerBoundaries[0] = flat;
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake") || l.Contains("teardrop"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-3));
        Assert.That(turn.TurnPath!.Max(p => p.Easting), Is.LessThan(PassX(0) + 1), "no loop to the east");
    }

    [Test]
    public void A_pass_beside_with_no_room_at_this_end_is_passed_over_for_the_next_one()
    {
        // Sourcery on fork #413: the pass beside was the nearest one still to do, with room at this end or
        // not. Here the crop on pass -1 is a piece 15 m long below the obstacle (no room for a turn onto it),
        // and pass -2, within the teardrop's reach at this radius, has room: it is the pass beside looked at.
        ConfigurationStore.Instance.Guidance.UTurnRadius = 6.5;
        _crop = new PolygonOffsetService().CalculatePointHeadings(new List<Vec2>
        {
            new(-80, -130), new(-6, -130), new(-6, 25), new(0, 25), new(0, -130), new(20, -130), new(20, 130),
            new(0, 130), new(0, 40), new(-6, 40), new(-6, 130), new(-80, 130),
        });
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake") || l.Contains("teardrop") || l.Contains("pass"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-2), "the pass beside with room, by a teardrop");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake (the pass beside): path 0 -> -2 ")), Is.True, "pass -2 looked at");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake (the pass beside): path 0 -> -1 ")), Is.False, "pass -1 passed over");
    }

    [Test]
    public void A_pass_beside_whose_turn_is_dropped_gives_way_to_the_next_one_in_reach()
    {
        // Sourcery on fork #468: the first pass beside with room was the only one looked at. Its turn not
        // built, or dropped by the snake's rules, the turn onto the order's pass was kept, and a pass
        // further over within the teardrop's reach was never looked at. Here a U-turn obstacle runs along
        // pass -1 up to 18 m north: the teardrop onto it lands on a piece with no crop to drive to, and the
        // teardrop onto pass -2, within reach at this radius, leaves less to do than the turn onto pass -3.
        ConfigurationStore.Instance.Guidance.UTurnRadius = 6.5;
        _boundary.InnerBoundaries.Add(Obstacle((-4, -125), (-2, 18)));
        var (said, turn) = Tick();
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake"))));

        Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{said}\"");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake pass -1: the turn there lands on a piece of it with no crop")),
            Is.True, "the turn onto pass -1 dropped");
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-2), "the next pass in reach");
        Assert.That(_log.Lines.Any(l => l.StartsWith("[YouTurn] Snake: turning onto pass -2 beside") && l.Contains("rather than pass -3")),
            Is.True);
    }

    [Test]
    public void Over_cycles_the_look_for_the_pass_beside_stops_when_the_time_is_up_and_makes_the_same_turn()
    {
        // Sourcery on fork #468: the look tested every pass in reach for room in one GPS cycle. With no time
        // in a cycle the search stops after each build and goes on in the next, the passes found with no room
        // or whose turn was dropped kept: the same turn as in one cycle, onto pass -2.
        ConfigurationStore.Instance.Guidance.UTurnRadius = 6.5;
        _boundary.InnerBoundaries.Add(Obstacle((-4, -125), (-2, 18)));
        Func<double, double, bool> covered = (e, n) => e > PassX(0) + ToolWidth / 2;
        var ctx = new YouTurnStateMachine.TickContext(
            new Position { Easting = PassX(0), Northing = 0, Heading = 0, Speed = 2.78 },
            _track, _boundary, _turnLine,
            UTurnSkipRows: 2, IsSkipWorkedMode: true,
            HeadlandCalculatedWidth: 20, HeadlandDistance: 20,
            IsPointCovered: covered, WorkHeadlandLine: _crop, PassEndLine: _crop, PlanningBudget: TimeSpan.Zero);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        int cycles = 0;
        while (turn.TurnPath == null && cycles < 300)
        {
            _sm.Tick(ctx, guidance, turn);
            cycles++;
        }
        TestContext.Out.WriteLine($"{cycles} cycles");
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, _log.Lines.Where(l => l.Contains("Snake"))));

        Assert.That(cycles, Is.GreaterThan(3), "the search went on over the cycles");
        Assert.That(turn.TurnPath, Is.Not.Null);
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-2), "the turn made in one cycle");
        Assert.That(_log.Lines.Count(l => l.StartsWith("[YouTurn] Snake pass -1: the turn there lands on a piece of it with no crop")),
            Is.EqualTo(1), "the turn onto pass -1 dropped once, and not built again in the cycles after");
    }

    private static BoundaryPolygon Obstacle((double E, double N) southWest, (double E, double N) northEast)
    {
        var o = Ring(new List<Vec2>
        {
            new(southWest.E, southWest.N), new(northEast.E, southWest.N), new(northEast.E, northEast.N), new(southWest.E, northEast.N),
        });
        o.AtObstacle = ObstacleAction.Turn;
        return o;
    }

    private sealed class ListLogger : ILogger<YouTurnStateMachine>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
