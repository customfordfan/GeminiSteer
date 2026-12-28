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
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// A U-turn build run a few tries at a time (<see cref="YouTurnCreationService.StartTurnBuild"/>,
/// <see cref="YouTurnCreationService.TurnBuild"/>). One turn is many tries: for a front implement's
/// centre and then the pivot, each seated back a few metres at a time, then the teardrop. On a tester's
/// field (Couto da Ribeira, 28R before Inner 1, the Puma's 8 m front boom planned for, the snake;
/// 1 Dec 2026) the first turn after AutoSteer went on took 1.7 s in one GPS cycle, and the 1 s guard
/// (#169) took AutoSteer off. The state machine now stops a build between two tries when the cycle's
/// time is up and goes on in the next cycle. Stopped after every try, and with another build run
/// between its tries, a build makes the turn it makes in one call. Fork only.
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class TurnBuildStepsTests
{
    private const double Radius = 6.0, Width = 6.0;

    private static YouTurnCreationService NewCreation(bool teardrop, double frontReach)
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        if (frontReach > 0)
        {
            c.Vehicle.Wheelbase = 2.9;
            c.Vehicle.FrontHitchLength = frontReach - 0.2;
            c.Tool.SetToolType("front");
            c.Tool.WorkingPointFromHitch = 0.2;
            c.Tool.Width = Width;
            c.Tool.Offset = 0;
            c.Guidance.UTurnForFrontTool = true;
        }
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(Width * 100));
        c.Guidance.UTurnDistanceFromBoundary = 1.0;
        c.Guidance.UTurnRadius = Radius;
        c.Guidance.UTurnStyle = 0;
        c.Guidance.UTurnTeardrop = teardrop;
        return new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), c);
    }

    [TearDown]
    public void TearDown() => ConfigurationStore.SetInstance(new ConfigurationStore());

    private static BoundaryPolygon Ring(params (double E, double N)[] points)
    {
        var p = new BoundaryPolygon();
        foreach (var (e, n) in points) p.Points.Add(new BoundaryPoint(e, n, 0));
        p.UpdateBounds();
        return p;
    }

    // A 200 x 300 m field with a hard fence and a hard U-turn obstacle across pass 0 and the pass beside
    // it to the west, its face square at y = 40 west of x = 0 and going away at 45° east of it: the turn
    // before it is seated back, tried for the implement and for the pivot, and the teardrop is tried.
    // With towards, the face comes towards the tractor at 45° west of x = 0 (to y = 10), so a turn onto a
    // pass to the west is seated back for it, try after try (SnakeTeardropBesideTests' obstacle).
    private static Boundary Field(bool obstacle = true, bool towards = false)
    {
        var outer = Ring((-100, -150), (100, -150), (100, 150), (-100, 150));
        outer.IsHard = true;
        var b = new Boundary { OuterBoundary = outer };
        if (!obstacle) return b;
        var inner = towards
            ? Ring((-70, 10), (-30, 10), (0, 40), (30, 70), (30, 120), (-70, 120))
            : Ring((-40, 40), (0, 40), (40, 80), (40, 120), (-40, 120));
        inner.AtObstacle = ObstacleAction.Turn;
        inner.IsHard = true;
        b.InnerBoundaries.Add(inner);
        return b;
    }

    private static List<Vec3> Headland() => new()
    {
        new(-80, -130, 0), new(80, -130, 0), new(80, 130, 0), new(-80, 130, 0),
    };

    private static readonly Models.Track.Track Line =
        Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));

    private static double PassX => Models.Track.PassGeometry.EdgeOffset(Line, Width);

    private static (Position Pos, GuidanceWorkingState Guidance, YouTurnWorkingState Turn) OnPass0(double north = 0) =>
        (new Position { Easting = PassX, Northing = north, Heading = 0 },
            new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 },
            new YouTurnWorkingState { IsTurnLeft = true });

    private static YouTurnCreationService.TurnPathResult InOneCall(YouTurnCreationService creation, Boundary field, int skip = 0)
    {
        var (pos, guidance, turn) = OnPass0();
        return creation.CreateTurnPath(pos, Line, 0, 0, field, Headland(), guidance, turn, skip, 20, 20);
    }

    private static YouTurnCreationService.TurnBuild Started(YouTurnCreationService creation, Boundary field, int skip = 0)
    {
        var (pos, guidance, turn) = OnPass0();
        return creation.StartTurnBuild(pos, Line, 0, 0, field, Headland(), guidance, turn, skip, 20, 20);
    }

    // Every try in a call of its own: the deadline has always passed.
    private static int RunATryAtATime(YouTurnCreationService.TurnBuild build)
    {
        int calls = 0;
        while (!build.RunUntil(deadline: 0))
        {
            calls++;
            Assert.That(calls, Is.LessThan(500), "a build ends");
        }
        return calls + 1;
    }

    private static void AssertSameTurn(YouTurnCreationService.TurnPathResult a, YouTurnCreationService.TurnPathResult b)
    {
        Assert.Multiple(() =>
        {
            Assert.That(a.Path == null, Is.EqualTo(b.Path == null), "a turn in both or in neither");
            Assert.That(a.Path?.Count, Is.EqualTo(b.Path?.Count), "as many points");
            if (a.Path != null && b.Path != null)
                for (int i = 0; i < a.Path.Count; i++)
                {
                    Assert.That(a.Path[i].Easting, Is.EqualTo(b.Path[i].Easting).Within(1e-9), $"point {i}");
                    Assert.That(a.Path[i].Northing, Is.EqualTo(b.Path[i].Northing).Within(1e-9), $"point {i}");
                }
            Assert.That(a.ArcStart, Is.EqualTo(b.ArcStart));
            Assert.That(a.ToolLeavesPassAt, Is.EqualTo(b.ToolLeavesPassAt));
            Assert.That(a.Teardrop, Is.EqualTo(b.Teardrop));
            Assert.That(a.AtObstacle, Is.EqualTo(b.AtObstacle));
            Assert.That(a.ObstacleSetback, Is.EqualTo(b.ObstacleSetback));
            Assert.That(a.UsedFallback, Is.EqualTo(b.UsedFallback));
            Assert.That(a.UnworkedAtEnds, Is.EqualTo(b.UnworkedAtEnds));
            Assert.That(a.Failure, Is.EqualTo(b.Failure));
            Assert.That(a.ClearanceBlocked, Is.EqualTo(b.ClearanceBlocked));
            Assert.That(a.NoTurnBuilt, Is.EqualTo(b.NoTurnBuilt));
        });
    }

    // stops: how many times at least the build stops, a try a call. Three make their turn in one try (the front
    // implement's turn onto a pass beside the face coming towards it fits at once): they hold that a build of one
    // try is the same too. Every case makes a turn, so a planner that makes none at once fails here (Sourcery on
    // fork #415: two builds with no turn and no stop passed).
    [TestCase(false, 0.0, false, 0, 1)]
    [TestCase(true, 0.0, false, 0, 1)]
    [TestCase(true, 4.7, false, 0, 1)]
    [TestCase(false, 0.0, true, 2, 1)]
    [TestCase(false, 4.7, true, 2, 0)]
    [TestCase(true, 4.7, true, 2, 0)]
    [TestCase(false, 4.7, true, 0, 0)]
    [TestCase(true, 4.7, true, 0, 1)]
    public void A_build_stopped_after_every_try_makes_the_turn_it_makes_in_one_call(bool teardrop, double frontReach,
        bool towards, int skip, int stops)
    {
        var creation = NewCreation(teardrop, frontReach);
        var field = Field(towards: towards);
        var whole = InOneCall(creation, field, skip);

        var build = Started(creation, field, skip);
        int calls = RunATryAtATime(build);
        TestContext.Out.WriteLine($"{calls} calls, {build.Stops} stops, {build.RunMs:F0} ms; turn: {whole.Path?.Count} points, "
            + $"teardrop {whole.Teardrop}, setback {whole.ObstacleSetback:F1} m, {whole.Failure}");

        Assert.That(whole.Path, Is.Not.Null, "the scenario: a turn is made");
        Assert.That(build.Stops, Is.GreaterThanOrEqualTo(stops), "the scenario: the build stops between its tries");
        Assert.That(build.Stops, Is.EqualTo(calls - 1), "one try a call");
        AssertSameTurn(build.Result!.Value, whole);
    }

    // TurnSeatedBackBesideFenceTests' rig and fields: an 8 m front boom 4.5 m ahead, an 8 m radius, two
    // rows skipped. Seated back from a side fence and before an obstacle, try after try (the turn lines
    // moved in, then along the pass, the slid try).
    private static YouTurnCreationService SeatedBackCreation(bool forTheBoom)
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        const double width = 8;
        c.Vehicle.Wheelbase = 2.9;
        c.Tool.Width = width;
        c.Tool.Overlap = 0;
        c.Tool.Offset = 0;
        c.Vehicle.ThreePointHitchLength = c.Vehicle.FrontHitchLength = 4.5;
        c.Tool.WorkingPointFromHitch = 0;
        c.Tool.IsToolFrontFixed = true;
        c.Tool.IsToolRearFixed = false;
        c.Tool.IsToolTrailing = false;
        c.Tool.IsToolTBT = false;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(width * 100));
        c.Guidance.UTurnDistanceFromBoundary = 2.0;
        c.Guidance.UTurnRadius = 8.0;
        c.Guidance.UTurnExtension = 20.0;
        c.Guidance.UTurnStyle = 0;
        c.Guidance.UTurnForFrontTool = forTheBoom;
        return new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), c);
    }

    private static Boundary SeatedBackField(string which)
    {
        bool sideFence = which == "side fence";
        var fence = new List<Vec2> { new(-100, -150), new(sideFence ? 11 : 100, -150), new(sideFence ? 11 : 100, 100), new(-100, 100) };
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(), IsHard = true },
        };
        void Add(BoundaryPolygon o, ObstacleAction at, bool hard)
        {
            o.AtObstacle = at;
            o.IsHard = hard;
            field.InnerBoundaries.Add(o);
        }
        if (sideFence)
        {
            Add(ObstacleTestField.Circle(-24, 70, 3), ObstacleAction.Turn, hard: true);
            return field;
        }
        // An obstacle across the pass, a tree on the next pass, a U-turn obstacle beside the next pass.
        Add(ObstacleTestField.Box(0, 40, length: 4, width: 24, angleDeg: 0), ObstacleAction.Turn, hard: true);
        Add(ObstacleTestField.Circle(-20, 12, 1.5), ObstacleAction.GoRound, hard: true);
        Add(ObstacleTestField.Circle(-33, which == "beside north" ? 5 : -5, 2), ObstacleAction.Turn, hard: true);
        return field;
    }

    private static List<Vec3> TurnLineOf(Boundary field) =>
        new PolygonOffsetService().CreateInwardOffset(
            field.OuterBoundary!.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList(), 2.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();

    private static YouTurnCreationService.TurnBuild SeatedBackBuild(YouTurnCreationService creation, Boundary field, double x)
    {
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true, DistanceToHeadland = 218 };
        return creation.StartTurnBuild(new Position { Easting = x, Northing = -120, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, TurnLineOf(field), guidance, turn,
            uTurnSkipRows: 2, headlandCalculatedWidth: 12, headlandDistance: 218);
    }

    [TestCase("side fence", 0.0, false)]
    [TestCase("side fence", 0.0, true)]
    [TestCase("beside north", 4.0, false)]
    [TestCase("beside south", 4.0, false)]
    [TestCase("beside south", 4.0, true)]
    public void A_turn_seated_back_try_after_try_is_the_same_stopped_after_every_try(string which, double x, bool forTheBoom)
    {
        var creation = SeatedBackCreation(forTheBoom);
        var field = SeatedBackField(which);
        var whole = SeatedBackBuild(creation, field, x).RunToEnd();
        var other = Field(obstacle: false);
        var otherTurn = InOneCall(creation, other);

        var build = SeatedBackBuild(creation, field, x);
        int calls = 0;
        while (!build.RunUntil(deadline: 0))
        {
            // Another build between two tries, as the next cycle's search can make.
            AssertSameTurn(InOneCall(creation, other), otherTurn);
            Assert.That(++calls, Is.LessThan(500));
        }
        TestContext.Out.WriteLine($"{build.Stops} stops, {build.RunMs:F0} ms; turn: {whole.Path?.Count} points, "
            + $"setback {whole.ObstacleSetback:F1} m, at obstacle {whole.AtObstacle}, {whole.Failure}");

        Assert.That(whole.ObstacleSetback, Is.GreaterThan(0), "the scenario: seated back");
        Assert.That(build.Stops, Is.GreaterThan(2), "the scenario: many tries");
        AssertSameTurn(build.Result!.Value, whole);
    }

    // ── Over GPS cycles, in the state machine ──────────────────────────
    // A live cycle's search stops a build between two tries when its time is up and goes on with it in
    // the next cycle; a budget of zero stops it after every try.

    private static YouTurnStateMachine Machine(YouTurnCreationService creation) => new(creation,
        new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
        NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);

    private static readonly Models.Track.Track Ab = Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));

    // On pass 0 (x = 4) going north, 218 m before the north fence, the normal mode, two rows skipped:
    // the side fence 7 m east, so the turn goes west and is seated back for the obstacle by the pass it
    // lands on.
    private static YouTurnStateMachine.TickContext NormalCtx(Boundary field, List<Vec3> turnLine, TimeSpan? budget,
        double heading = 0) => new(
        new Position { Easting = 4, Northing = -120, Heading = heading, Speed = 2.78 },
        Ab, field, turnLine, UTurnSkipRows: 2, IsSkipWorkedMode: false,
        HeadlandCalculatedWidth: 12, HeadlandDistance: 12, PlanningBudget: budget);

    private static (GuidanceWorkingState, YouTurnWorkingState) Start() =>
        (new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true }, new YouTurnWorkingState { IsEnabled = true });

    [Test]
    public void In_the_normal_mode_a_slow_build_goes_on_over_cycles_and_makes_the_same_turn()
    {
        var creation = SeatedBackCreation(forTheBoom: true);
        var field = SeatedBackField("side fence");
        var turnLine = TurnLineOf(field);
        var (refGuidance, refTurn) = Start();
        Machine(creation).Tick(NormalCtx(field, turnLine, budget: null), refGuidance, refTurn);
        Assert.That(refTurn.TurnPath, Is.Not.Null, "the scenario: a turn in one cycle");

        var sm = Machine(creation);
        var (guidance, turn) = Start();
        int builds = creation.TurnPathBuilds, cycles = 0;
        while (turn.TurnPath == null && cycles < 100)
        {
            var effects = sm.Tick(NormalCtx(field, turnLine, TimeSpan.Zero), guidance, turn);
            cycles++;
            if (turn.TurnPath != null) break;
            Assert.Multiple(() =>
            {
                Assert.That(effects.TurnCreationFailedSound, Is.False, $"cycle {cycles}: nothing sounded while the build goes on");
                Assert.That(effects.TellOperator, Is.False, $"cycle {cycles}: nothing told: {effects.StatusMessage}");
                Assert.That(turn.NextTrack, Is.Null, $"cycle {cycles}: no next line drawn before there is a turn to it");
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(cycles, Is.GreaterThan(2), "the build went on over the cycles");
            Assert.That(creation.TurnPathBuilds - builds, Is.EqualTo(1), "one build, gone on with");
            Assert.That(turn.TurnPath, Has.Count.EqualTo(refTurn.TurnPath!.Count), "the turn made in one cycle");
            Assert.That(turn.TurnPath!.Zip(refTurn.TurnPath!, (a, b) => GeometryMath.Distance(a, b)).Max(), Is.LessThan(1e-9));
            Assert.That(turn.NextTrack, Is.Not.Null, "the next line, once there is a turn to it");
        });
    }

    [Test]
    public void A_build_not_gone_on_with_in_the_next_cycle_starts_again()
    {
        var creation = SeatedBackCreation(forTheBoom: true);
        var field = SeatedBackField("side fence");
        var turnLine = TurnLineOf(field);
        var sm = Machine(creation);
        var (guidance, turn) = Start();
        int builds = creation.TurnPathBuilds;

        sm.Tick(NormalCtx(field, turnLine, TimeSpan.Zero), guidance, turn);
        sm.Tick(NormalCtx(field, turnLine, TimeSpan.Zero), guidance, turn);
        Assert.That(creation.TurnPathBuilds - builds, Is.EqualTo(1), "the scenario: one build, gone on with");
        Assert.That(turn.TurnPath, Is.Null, "the scenario: not done yet");

        // A cycle off the line's heading: no search, and the build stopped is not gone on with after it.
        sm.Tick(NormalCtx(field, turnLine, TimeSpan.Zero, heading: 60), guidance, turn);
        sm.Tick(NormalCtx(field, turnLine, TimeSpan.Zero), guidance, turn);
        Assert.That(creation.TurnPathBuilds - builds, Is.EqualTo(2), "built again from the start");
    }

    [Test]
    public void A_build_goes_on_as_it_was_after_other_builds_ran_between_its_tries()
    {
        var creation = NewCreation(teardrop: true, frontReach: 4.7);
        var field = Field();
        var whole = InOneCall(creation, field);
        var wholeDestination = creation.LastDestinationPass?.ToList();
        // Other turns, on other fields and passes, built between the tries.
        var open = Field(obstacle: false);
        var others = new[] { InOneCall(creation, open), InOneCall(creation, open, skip: 2) };

        var build = Started(creation, field);
        int calls = 0;
        while (!build.RunUntil(deadline: 0))
        {
            var between = InOneCall(creation, open, skip: calls % 2 == 0 ? 0 : 2);
            AssertSameTurn(between, others[calls % 2]);
            Assert.That(++calls, Is.LessThan(500));
        }

        Assert.That(whole.Path, Is.Not.Null, "the scenario: a turn is made");
        Assert.That(calls, Is.GreaterThan(0), "the scenario: the build stopped");
        AssertSameTurn(build.Result!.Value, whole);
        // The pass it lands on, as the snake's checks ask for it after the build, is the build's own.
        var destination = creation.LastDestinationPass?.ToList();
        Assert.That(destination?.Count, Is.EqualTo(wholeDestination?.Count));
        if (destination != null && wholeDestination != null)
            for (int i = 0; i < destination.Count; i++)
                Assert.That(GeometryMath.Distance(destination[i], wholeDestination[i]), Is.LessThan(1e-9), $"point {i}");
    }

    [Test]
    public void A_build_with_time_left_ends_in_one_call()
    {
        var creation = NewCreation(teardrop: true, frontReach: 4.7);
        var field = Field();
        var whole = InOneCall(creation, field);

        var build = Started(creation, field);
        Assert.That(whole.Path, Is.Not.Null, "the scenario: a turn is made");
        Assert.That(build.RunUntil(long.MaxValue), Is.True);
        Assert.That(build.Stops, Is.Zero);
        AssertSameTurn(build.Result!.Value, whole);
        Assert.That(build.RunUntil(0), Is.True, "an ended build stays ended");
    }

    [Test]
    public void Each_build_is_counted_once_however_many_calls_it_takes()
    {
        var creation = NewCreation(teardrop: false, frontReach: 4.7);
        var build = Started(creation, Field());
        Assert.That(creation.TurnPathBuilds, Is.EqualTo(1));
        RunATryAtATime(build);
        Assert.That(creation.TurnPathBuilds, Is.EqualTo(1));
    }
}
