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
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// A U-turn seated back from the end of a pass that runs beside a side fence (fork only). A turn
/// that does not fit at the end of its pass (the implement over a hard fence, an obstacle in its
/// exit) is tried again further back by moving every turn line in, the side fence's too: on a pass
/// nearer the side fence than the setback the line moved in took the whole pass, no turn was built
/// and the operator read "Too late for a U-turn at this end" with the end still 40 m ahead (a
/// tester's field, the farm job harness, 28 Nov 2026: a pass 10 m from the side fence, an obstacle
/// on the passes the turn lands on). Such a try is now made along the pass (<see cref="PassSeatWall"/>).
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class TurnSeatedBackBesideFenceTests
{
    private static bool Verbose;

    private sealed class OutLogger : Microsoft.Extensions.Logging.ILogger<YouTurnCreationService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => TestContext.Out.WriteLine("    " + formatter(state, exception));
    }

    // An 8 m boom 4.5 m ahead of the rear axle, as the tester's sprayer.
    private static YouTurnCreationService NewCreation()
    {
        Verbose = Environment.GetEnvironmentVariable("TURN_VERBOSE") == "1";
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
        return new YouTurnCreationService(Verbose ? new OutLogger() : NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), c);
    }

    // The side fence: 7 m east of the pass driven (x = 4), so its turn line is 5 m from the pass and
    // the boom's end 3 m from the fence.
    private const double EastFence = 11;
    // The pass the turn lands on, three passes over (two rows skipped): 24 m west.
    private const double NextPass = -20;
    // The obstacle: beside the pass the turn lands on, 28 m before the north fence. Its turn area (the
    // 2 m from boundary and half the implement more) takes that pass from y = 62 to 78.
    private const double ObstacleE = -24, ObstacleN = 70, ObstacleRadius = 3;
    private const double ObstacleTurnArea = ObstacleRadius + 2.0 + 4.0;

    // A field from x = -100 to the east fence, y = -150 to 100; a hard obstacle a U-turn is made at.
    private static Boundary Field(bool hardFence)
    {
        var fence = new List<Vec2> { new(-100, -150), new(EastFence, -150), new(EastFence, 100), new(-100, 100) };
        var b = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = hardFence,
            },
        };
        var obstacle = ObstacleTestField.Circle(ObstacleE, ObstacleN, ObstacleRadius);
        obstacle.AtObstacle = ObstacleAction.Turn;
        obstacle.IsHard = true;
        b.InnerBoundaries.Add(obstacle);
        return b;
    }

    private static List<Vec3> TurnLine(Boundary field) =>
        new PolygonOffsetService().CreateInwardOffset(
            field.OuterBoundary!.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList(), 2.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();

    // Pass 0 of a line at x = 0 with an 8 m implement is x = 4, driven north from y; the turn goes
    // left, two rows skipped, onto x = -20.
    private static YouTurnCreationService.TurnPathResult TurnLeft(YouTurnCreationService creation, Boundary field, double y, double x = 0)
    {
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true, DistanceToHeadland = 98 - y };
        return creation.CreateTurnPath(new Position { Easting = x, Northing = y, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, TurnLine(field), guidance, turn,
            uTurnSkipRows: 2, headlandCalculatedWidth: 12, headlandDistance: 98 - y);
    }

    private static double NearestToObstacle(IEnumerable<Vec3> path) =>
        path.Min(p => Math.Sqrt((p.Easting - ObstacleE) * (p.Easting - ObstacleE) + (p.Northing - ObstacleN) * (p.Northing - ObstacleN)));

    // A turn at the north fence would end 8 m before the obstacle, so it is made further back. With
    // the turn lines moved in 4 m the side fence's line is west of the pass: no turn was built, and it
    // read "Too late for a U-turn at this end" 200 m before the end. A hard fence (the boom's own
    // clearance from the north fence moves the lines in first) and a soft one.
    [TestCase(true)]
    [TestCase(false)]
    public void A_turn_seated_back_on_a_pass_beside_a_side_fence_is_made(bool hardFence)
    {
        var r = TurnLeft(NewCreation(), Field(hardFence), y: -120);

        Assert.That(r.Path, Is.Not.Null,
            $"no turn (blocked {r.ClearanceBlocked}, at an obstacle {r.AtObstacle}, failure {r.Failure}, fallback {r.UsedFallback})");
        Assert.That(r.UsedFallback, Is.False);
        Assert.That(r.ObstacleSetback, Is.GreaterThan(20).And.LessThanOrEqualTo(60), "seated back before the obstacle");
        Assert.That(r.SetbackObstacleIndex, Is.EqualTo(0), "the obstacle seated it back");
        // The tractor stays inside the turn lines where they are, the side fence's too, and out of
        // the obstacle's turn area.
        Assert.That(r.Path!.Max(p => p.Easting), Is.LessThan(EastFence - 2.0 + 0.05), "the turn leaves the turn line at the side fence");
        Assert.That(r.Path!.Max(p => p.Northing), Is.LessThan(ObstacleN), "the turn is made before the obstacle");
        Assert.That(NearestToObstacle(r.Path!), Is.GreaterThan(ObstacleTurnArea - 0.1), "the turn runs into the obstacle's turn area");
        // It lands on the next pass heading south, away from the obstacle.
        var a = r.Path![^2];
        var b = r.Path![^1];
        Assert.That(b.Easting, Is.EqualTo(NextPass).Within(0.3), "the turn ends beside the next pass");
        Assert.That(b.Northing, Is.LessThan(ObstacleN - ObstacleTurnArea), "the turn ends past the obstacle's turn area");
        Assert.That(Math.IEEERemainder(Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) - Math.PI, 2 * Math.PI) * 180 / Math.PI,
            Is.EqualTo(0).Within(3), "the turn ends at the next pass's heading");
        // And it starts ahead of the tractor.
        Assert.That(r.ArcStart!.Value.Northing, Is.GreaterThan(-118));
    }

    // The same pass with the tractor past where the turn before the obstacle would start: no turn, and
    // the reason is the obstacle, not "Too late for a U-turn at this end" 36 m before the end.
    [Test]
    public void No_turn_before_the_obstacle_is_told_as_the_obstacle()
    {
        var r = TurnLeft(NewCreation(), Field(hardFence: true), y: 62);

        Assert.That(r.Path, Is.Null);
        Assert.That(r.AtObstacle, Is.True, "the obstacle stops the turn");
        Assert.That(r.Failure, Is.Not.EqualTo(TurnFailure.TooLate), "not told as too late: the end of the pass is 36 m ahead");
    }

    // A 6 m implement behind the tractor, a 6 m radius, 1 m from boundary: the turn at the north fence
    // has the implement 3.2 m over the fence's margin and is seated back that far. The pass it lands on
    // is 4 m from the west fence, 3 m inside that fence's turn line, so with every line moved in 3.2 m
    // it was outside them: "No U-turn fits inside the boundary at this end". Along the pass the turn is
    // made, the implement's end the metre from the west fence.
    [Test]
    public void A_turn_onto_the_pass_beside_a_side_fence_is_made()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.5;
        c.Tool.Width = 6;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, 600);
        c.Guidance.UTurnRadius = 6;
        c.Guidance.UTurnDistanceFromBoundary = 1;
        var creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), c);
        var fence = new List<Vec2> { new(-100, -10), new(100, -10), new(100, 290), new(-100, 290) };
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = true,
            },
        };
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, 1.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        // Pass 0 of a line at x = -93 is x = -90; the turn goes left onto x = -96.
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(-93, -10, 0), new Vec3(-93, 290, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true, DistanceToHeadland = 189 };

        var r = creation.CreateTurnPath(new Position { Easting = -90, Northing = 100, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 0, headlandCalculatedWidth: 20, headlandDistance: 189);

        Assert.That(r.Path, Is.Not.Null,
            $"no turn (blocked {r.ClearanceBlocked}, no turn built {r.NoTurnBuilt}, failure {r.Failure}, fallback {r.UsedFallback})");
        Assert.That(r.Path!.Min(p => p.Easting), Is.GreaterThan(-99.05), "the tractor leaves the west turn line");
        Assert.That(r.Path!.Max(p => p.Northing), Is.LessThan(289.05), "the tractor leaves the north turn line");
        // The implement's ends, 3 m either side of the path, keep the metre from the fences.
        var swept = ImplementSweptPath.Compute(r.Path!, RigGeometry.Geometry(c.Vehicle, c.Tool, c.ActualToolWidth));
        var clearance = TurnClearance.Evaluate(swept, fence, TurnClearance.KeepSide.Inside, 1.0);
        Assert.That(clearance.IsClear, Is.True, $"the implement is {clearance.MaxIntrusion:F2} m inside the fences' margin");
        var a = r.Path![^2];
        var b = r.Path![^1];
        Assert.That(b.Easting, Is.EqualTo(-96).Within(0.3), "the turn ends beside the next pass");
        Assert.That(Math.IEEERemainder(Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) - Math.PI, 2 * Math.PI) * 180 / Math.PI,
            Is.EqualTo(0).Within(3), "the turn ends at the next pass's heading");
    }

    // The next pass half a metre nearer the west fence: its implement's end is half a metre inside the
    // fence's margin wherever the turn is made, so the second try along the pass is the last.
    [Test]
    public void A_fence_beside_the_pass_is_not_cleared_by_seating_the_turn_back()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.5;
        c.Tool.Width = 6;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, 600);
        c.Guidance.UTurnRadius = 6;
        c.Guidance.UTurnDistanceFromBoundary = 1;
        var log = new CountingLogger();
        var creation = new YouTurnCreationService(log, new PolygonOffsetService(), c);
        var fence = new List<Vec2> { new(-100, -10), new(100, -10), new(100, 290), new(-100, 290) };
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = true,
            },
        };
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, 1.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(-93.5, -10, 0), new Vec3(-93.5, 290, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true, DistanceToHeadland = 189 };

        var r = creation.CreateTurnPath(new Position { Easting = -90.5, Northing = 100, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 0, headlandCalculatedWidth: 20, headlandDistance: 189);

        Assert.That(r.Path, Is.Null);
        Assert.That(r.ClearanceBlocked, Is.True);
        Assert.That(log.Lines.Count(l => l.Contains("End of pass 0 ahead")), Is.LessThanOrEqualTo(5), "tries: " + string.Join(" | ", log.Lines.Where(l => l.Contains("ntrud") || l.Contains("along the pass"))));
    }

    private sealed class CountingLogger : Microsoft.Extensions.Logging.ILogger<YouTurnCreationService>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    [Test]
    public void The_wall_stands_the_setback_before_the_end_of_the_pass()
    {
        // A pass north along x = 4, a point every 2 m from y = -150; its end at point 124 (y = 98).
        var pass = Enumerable.Range(0, 130).Select(i => new Vec3(4, -150 + 2.0 * i, 0)).ToList();

        var wall = PassSeatWall.At(pass, endIndex: 124, step: 1, tractorIndex: 15, setback: 13.0, tractor: pass[15], minAhead: 2.0);
        Assert.That(wall, Is.Not.Null);
        Assert.That(wall!.Value.Easting, Is.EqualTo(4).Within(1e-9));
        Assert.That(wall.Value.Northing, Is.EqualTo(85).Within(1e-9));
        Assert.That((wall.Value.DirE, wall.Value.DirN), Is.EqualTo((0.0, 1.0)), "the way the tractor goes");

        // Driven the other way (the points run against the tractor), the end at point 1.
        var south = PassSeatWall.At(pass, endIndex: 1, step: -1, tractorIndex: 100, setback: 13.0, tractor: pass[100], minAhead: 2.0);
        Assert.That(south!.Value.Northing, Is.EqualTo(-135).Within(1e-9));
        Assert.That(south.Value.DirN, Is.EqualTo(-1.0));

        // At the tractor or behind it: no wall.
        Assert.That(PassSeatWall.At(pass, endIndex: 124, step: 1, tractorIndex: 120, setback: 13.0, tractor: pass[120], minAhead: 2.0), Is.Null);
    }

    // A curve drawn by taps has a point every 20 m: the stretch that starts at the tractor's point is
    // most of the way to the end. Judged by that point, a wall 13 m ahead of the tractor was "at the
    // tractor" and no turn was seated back there.
    [Test]
    public void On_the_stretch_from_the_tractor_s_point_the_wall_is_judged_by_where_the_tractor_is()
    {
        // A pass north along x = 4, a point every 20 m from y = -100; its end at point 6 (y = 20).
        var pass = Enumerable.Range(0, 9).Select(i => new Vec3(4, -100 + 20.0 * i, 0)).ToList();

        // The tractor at y = 2, nearest point 5 (y = 0); 5 m before the end is y = 15, 13 m ahead.
        var wall = PassSeatWall.At(pass, endIndex: 6, step: 1, tractorIndex: 5, setback: 5.0, tractor: new Vec3(4, 2, 0), minAhead: 2.0);
        Assert.That(wall, Is.Not.Null, "a wall 13 m ahead of the tractor");
        Assert.That(wall!.Value.Northing, Is.EqualTo(15).Within(1e-9));

        // 16.5 m before the end is y = 3.5: 1.5 m ahead of the tractor, where no turn can start 2 m ahead.
        Assert.That(PassSeatWall.At(pass, endIndex: 6, step: 1, tractorIndex: 5, setback: 16.5, tractor: new Vec3(4, 2, 0), minAhead: 2.0), Is.Null);
        // And one behind the tractor: the tractor at y = 8 (its nearest point still 5), the wall at y = 5.
        Assert.That(PassSeatWall.At(pass, endIndex: 6, step: 1, tractorIndex: 5, setback: 15.0, tractor: new Vec3(4, 8, 0), minAhead: 2.0), Is.Null);
        // Behind the tractor's point: none, as before.
        Assert.That(PassSeatWall.At(pass, endIndex: 6, step: 1, tractorIndex: 5, setback: 25.0, tractor: new Vec3(4, -8, 0), minAhead: 2.0), Is.Null);

        // Driven the other way: the end at point 2 (y = -60), the tractor at y = -42, nearest point 3.
        var south = PassSeatWall.At(pass, endIndex: 2, step: -1, tractorIndex: 3, setback: 5.0, tractor: new Vec3(4, -42, Math.PI), minAhead: 2.0);
        Assert.That(south, Is.Not.Null);
        Assert.That(south!.Value.Northing, Is.EqualTo(-55).Within(1e-9));
    }

    // A field with no fence beside the pass, and a long hard obstacle a U-turn is made at (a wall, a
    // ditch) beside the pass driven, from y = `south` to `north`: its turn line (the 2 m from boundary
    // and half the implement more) is `clear` m east of the pass.
    private static Boundary FieldWithWallBesideThePass(double clear, double north = 0, double south = -140)
    {
        var fence = new List<Vec2> { new(-100, -150), new(100, -150), new(100, 100), new(-100, 100) };
        var b = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = true,
            },
        };
        double west = 4 + clear + 2.0 + 4.0;
        var wall = ObstacleTestField.Box(west + 1, (south + north) / 2, length: north - south, width: 2, angleDeg: 0);
        wall.AtObstacle = ObstacleAction.Turn;
        wall.IsHard = true;
        b.InnerBoundaries.Add(wall);
        return b;
    }

    // The boom's clearance from the north fence seats the turn back by moving every turn line in, and
    // the turn line of the obstacle beside the pass moves out as far, over the pass: met first on
    // that try, it was named as the obstacle the turn is made at. The turn is made at the field's end.
    [Test]
    public void A_turn_seated_back_at_the_fence_is_not_told_as_one_at_an_obstacle_beside_the_pass()
    {
        var r = TurnLeft(NewCreation(), FieldWithWallBesideThePass(clear: 0.5), y: -120, x: 4);

        Assert.That(r.Path, Is.Not.Null,
            $"no turn (blocked {r.ClearanceBlocked}, at an obstacle {r.AtObstacle}, failure {r.Failure}, fallback {r.UsedFallback})");
        Assert.That(r.ArcStart!.Value.Northing, Is.GreaterThan(50), "the turn is made at the end of the pass");
        Assert.That(r.AtObstacle, Is.False, "the turn is at the field's end, not at the obstacle beside the pass");
        Assert.That(r.AtObstacleIndex, Is.EqualTo(-1));
    }

    // The pass runs into a hard obstacle across it (Inner 2), and the turn before it lands on the next
    // pass where that pass bends round a tree (Go around, Inner 3): it is seated further back. With
    // every turn line moved in, the line of the obstacle beside the pass driven (Inner 1, ending 100 m
    // before the turn) moved out over the pass and the tractor and was met first, and Inner 2 was held
    // to its whole turn area: the turn, laid along Inner 2's line, was seated back 4 m more on every
    // try, each moving that line out again, and was made 40 m back. The same with the obstacle beside
    // the pass starting 20 m ahead of the tractor: its line, moved out, crosses the pass ahead of the
    // tractor (the first tries) before it takes the tractor in.
    [TestCase(-140.0)]
    [TestCase(-100.0)]
    public void A_turn_seated_back_before_an_obstacle_is_told_as_the_one_the_pass_runs_into(double wallSouth)
    {
        var field = FieldWithWallBesideThePass(clear: 0.5, north: -60, south: wallSouth);
        var across = ObstacleTestField.Box(0, 40, length: 4, width: 24, angleDeg: 0);
        across.AtObstacle = ObstacleAction.Turn;
        across.IsHard = true;
        field.InnerBoundaries.Add(across);
        field.InnerBoundaries.Add(TreeOnTheNextPass());

        var r = TurnLeft(NewCreation(), field, y: -120, x: 4);

        Assert.That(r.Path, Is.Not.Null,
            $"no turn (blocked {r.ClearanceBlocked}, at an obstacle {r.AtObstacle}, failure {r.Failure}, fallback {r.UsedFallback})");
        Assert.That(r.ObstacleSetback, Is.GreaterThan(0), "seated back off the bend round the tree");
        Assert.That(r.ObstacleSetback, Is.LessThanOrEqualTo(16), "seated back as far as the bend asks, not 40 m");
        Assert.That(r.Path!.Max(p => p.Northing), Is.LessThan(34), "the turn is made before the obstacle across the pass");
        Assert.That(r.AtObstacle, Is.True);
        Assert.That(r.AtObstacleIndex, Is.EqualTo(1), "the turn is made at the obstacle across the pass");
    }

    // The pass runs into a hard obstacle across it (Inner 1) and the turn before it lands on the next
    // pass where that pass bends round a tree (Go around, Inner 2): it is seated back, 4 m without
    // Inner 3. Inner 3 is a hard U-turn obstacle 13 m beyond the next pass, its turn line 5 m from it.
    // With the turn lines moved in, Inner 3's moved out over the next pass for 20 to 40 m, and the
    // turn, walked back along the pass until it fitted, was made 63 m back from the end with a setback
    // of 16 m (from 15 m beyond Inner 3: 47 m). The setback is seated along the pass instead, the
    // lines where they are (a tester's field, the farm job harness, 29 Nov 2026: a turn made 90 m
    // before the end landed at the far end of the next pass and the job stopped).
    [TestCase(-5.0)]
    [TestCase(5.0)]
    public void A_turn_is_not_walked_back_past_an_obstacle_beside_the_next_pass(double besideNorthing)
    {
        var fence = new List<Vec2> { new(-100, -150), new(100, -150), new(100, 100), new(-100, 100) };
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = true,
            },
        };
        var across = ObstacleTestField.Box(0, 40, length: 4, width: 24, angleDeg: 0);
        across.AtObstacle = ObstacleAction.Turn;
        across.IsHard = true;
        field.InnerBoundaries.Add(across);
        field.InnerBoundaries.Add(TreeOnTheNextPass());
        const double BesideE = NextPass - 13, BesideRadius = 2;
        var beside = ObstacleTestField.Circle(BesideE, besideNorthing, BesideRadius);
        beside.AtObstacle = ObstacleAction.Turn;
        beside.IsHard = true;
        field.InnerBoundaries.Add(beside);

        var creation = NewCreation();
        var r = TurnLeft(creation, field, y: -120, x: 4);

        Assert.That(r.Path, Is.Not.Null,
            $"no turn (blocked {r.ClearanceBlocked}, at an obstacle {r.AtObstacle}, failure {r.Failure}, fallback {r.UsedFallback})");
        Assert.That(r.ObstacleSetback, Is.GreaterThan(0), "the scenario: seated back off the bend round the tree");
        Assert.That(r.AtObstacleIndex, Is.EqualTo(0), "the turn is made before the obstacle across the pass");
        Assert.That(r.ObstacleSetback, Is.LessThanOrEqualTo(16));
        // The pass ends at y = 33 (Inner 1's turn line): the turn leaves it at most the setback and
        // two radii and a step before that, not 47 to 63 m.
        Assert.That(r.ArcStart!.Value.Northing, Is.GreaterThan(33 - 16 - 2 * 8.0 - 4), "the turn is walked back along the pass");
        Assert.That(r.Path!.Max(p => p.Northing), Is.LessThan(34), "the turn is made before the obstacle across the pass");
        // Inner 3's turn area, the lines where they are: its 2 m, the 2 m from boundary and half the implement.
        double nearest = r.Path!.Min(p => Math.Sqrt((p.Easting - BesideE) * (p.Easting - BesideE)
            + (p.Northing - besideNorthing) * (p.Northing - besideNorthing)));
        Assert.That(nearest, Is.GreaterThan(BesideRadius + 2.0 + 4.0 - 0.1), "the turn runs into Inner 3's turn area");
        // Landed where the bend round the tree starts, the turn's exit leg follows it.
        Assert.That(DistanceToLine(creation.LastDestinationPass!, r.Path![^1]), Is.LessThan(0.3), "the turn ends on the next pass as it is steered");
    }

    // A hard Go around tree 1 m beside the next pass, 21 m before the obstacle across the pass: the
    // next pass bends round it from about where a turn before that obstacle lands, and the turn is
    // seated back off the bend. (A tree further from the turn, 8 m before the obstacle 3 m beside the
    // pass, seated it back too, until a turn was judged where its arc lands: it lands before that
    // bend, and its exit leg follows the bend.)
    private static BoundaryPolygon TreeOnTheNextPass()
    {
        var tree = ObstacleTestField.Circle(NextPass + 1, 12, 1.5);
        tree.AtObstacle = ObstacleAction.GoRound;
        tree.IsHard = true;
        return tree;
    }

    private static double DistanceToLine(IReadOnlyList<Vec3> line, Vec3 p)
    {
        double best = double.MaxValue;
        for (int i = 1; i < line.Count; i++)
            best = Math.Min(best, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                line[i - 1].Easting, line[i - 1].Northing, line[i].Easting, line[i].Northing));
        return best;
    }

    [Test]
    public void The_turn_area_is_cut_off_at_the_wall_and_keeps_its_sides()
    {
        // The turn line of a field 30 m wide, and a wall across the pass x = 4 at y = 60.
        var turnLine = new List<Vec2> { new(-12, -148), new(14, -148), new(14, 98), new(-12, 98) };
        var wall = new PassSeatWall.Wall(4, 60, 0, 1);

        var cut = PassSeatWall.Cut(turnLine, wall);

        Assert.That(cut, Is.Not.Null);
        Assert.That(cut!.Max(p => p.Northing), Is.EqualTo(60).Within(0.002), "nothing past the wall");
        Assert.That(cut.Min(p => p.Northing), Is.EqualTo(-148).Within(0.002));
        Assert.That(cut.Min(p => p.Easting), Is.EqualTo(-12).Within(0.002), "the sides are where they were");
        Assert.That(cut.Max(p => p.Easting), Is.EqualTo(14).Within(0.002));

        // The ring's points on the wall head along it.
        var ring = new PolygonOffsetService().CalculatePointHeadings(cut);
        PassSeatWall.HeadingsAlongWall(ring, wall);
        var onWall = Enumerable.Range(0, ring.Count)
            .Where(i => Math.Abs(ring[i].Northing - 60) < 0.01 && Math.Abs(ring[(i + 1) % ring.Count].Northing - 60) < 0.01)
            .Select(i => ring[i]).ToList();
        Assert.That(onWall, Is.Not.Empty);
        foreach (var p in onWall)
            Assert.That(Math.Abs(Math.Sin(p.Heading)), Is.EqualTo(1).Within(1e-6), "east or west, along the wall");

        // A pass outside the turn line just before the wall has no piece.
        Assert.That(PassSeatWall.Cut(turnLine, new PassSeatWall.Wall(20, 60, 0, 1)), Is.Null);
    }
}
