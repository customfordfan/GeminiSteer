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
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The wide turn walks the turn line between its two arcs, corner to corner. Where the field ends
/// in a tip (the end of the passes and a side fence nearly along them meeting at a sharp angle),
/// the walk turned round the tip's corner on the spot: a 20 m spreader on a tester's field (the
/// farm job harness, 28 and 30 Nov 2026), its turn three passes over, had 135° of turn in 2 m of
/// path. At 10 km/h the tractor ran on past the corner, more than 4 m off the path, the turn was
/// taken as done ("Guidance reached end of turn path") with the next pass still 45 m across, and
/// AutoSteer, steering for it, went off at the hard fence. The walk now goes round the turn line
/// with its corners rounded to the U-turn radius, which a tractor can drive.
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class WideTurnRoundTipTests
{
    private const double FromBoundary = 2.0;
    private const double Width = 20.0;
    private const double Radius = 5.4;

    // Passes run north, 20 m apart, pass 0 along x = 10 (the line along x = 0). The end of the
    // field slants up to a tip at (20, 145), 25° to the passes, and the east side runs back down
    // from it at 20° to them: the pass three over to the east (x = 70) ends 120 m before pass 0.
    // With a neck: a second piece of field south of it, joined by a strip 8 m wide, where the turn
    // area is narrower than twice the U-turn radius.
    private static List<Vec2> Wedge(bool clockwise, bool neck = false)
    {
        var fence = new List<Vec2> { new(20, 145), new(80, -20), new(80, -200) };
        if (neck)
            fence.AddRange(new Vec2[] { new(4, -200), new(4, -260), new(80, -260), new(80, -400), new(-60, -400), new(-60, -260), new(-4, -260), new(-4, -200) });
        fence.AddRange(new Vec2[] { new(-60, -200), new(-60, 0) });
        if (!clockwise) fence.Reverse();
        return fence;
    }

    private static YouTurnCreationService NewCreation(ListLogger log)
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.9;
        c.Tool.Width = Width;
        c.Tool.Overlap = 0;
        c.Tool.Offset = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(Width * 100));
        c.Guidance.UTurnDistanceFromBoundary = FromBoundary;
        c.Guidance.UTurnRadius = Radius;
        c.Guidance.UTurnExtension = 20.0;
        c.Guidance.UTurnStyle = 0;
        return new YouTurnCreationService(log, new PolygonOffsetService(), c);
    }

    /// <summary>Pass 0 (x = 10) north from y = 40, two rows skipped to the right: the turn lands on x = 70.</summary>
    private static YouTurnCreationService.TurnPathResult TurnAtTheTip(ListLogger log, bool clockwise, bool neck = false)
    {
        const double x = Width / 2, y = 40;
        var creation = NewCreation(log);
        var fence = Wedge(clockwise, neck);
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList() },
        };
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, FromBoundary)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        double toEnd = 120 - y;
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = toEnd };
        return creation.CreateTurnPath(new Position { Easting = x, Northing = y, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 2, headlandCalculatedWidth: 20, headlandDistance: toEnd);
    }

    [TestCase(false, false, TestName = "Round the tip of a field the wide turn bends no tighter than the U-turn radius (fence anticlockwise)")]
    [TestCase(true, false, TestName = "Round the tip of a field the wide turn bends no tighter than the U-turn radius (fence clockwise)")]
    [TestCase(false, true, TestName = "Round the tip of a field with a narrow neck elsewhere the wide turn bends no tighter than the U-turn radius (fence anticlockwise)")]
    [TestCase(true, true, TestName = "Round the tip of a field with a narrow neck elsewhere the wide turn bends no tighter than the U-turn radius (fence clockwise)")]
    public void The_wide_turn_rounds_the_tip(bool clockwise, bool neck)
    {
        var log = new ListLogger();
        var turn = TurnAtTheTip(log, clockwise, neck);

        Assert.That(turn.Path, Is.Not.Null, "a turn");
        var path = turn.Path!;
        double tightest = FrontToolLine.TightestBend(path);
        double north = path.Max(p => p.Northing);
        TestContext.Out.WriteLine($"{path.Count} points, tightest bend {tightest:F2} m, furthest north {north:F1}, "
            + $"lands ({path[^1].Easting:F1},{path[^1].Northing:F1})");
        Assert.Multiple(() =>
        {
            // A real turn, not a chord: TightestBend reads no bend in two points (Sourcery on fork #417).
            Assert.That(path.Count, Is.GreaterThanOrEqualTo(20), "a turn of many points");
            Assert.That(Math.Abs(Math.IEEERemainder(path[0].Heading, 2 * Math.PI)), Is.LessThan(0.2), "it starts heading north, along the pass");
            Assert.That(Math.Abs(Math.IEEERemainder(path[^1].Heading - Math.PI, 2 * Math.PI)), Is.LessThan(0.2), "it ends heading south, along the next pass");
            Assert.That(path[^1].Easting, Is.EqualTo(70).Within(0.5), "the scenario: it lands three passes over");
            Assert.That(path.Max(p => p.Easting), Is.LessThan(75), "the scenario: the wide turn, not round the field");
            // Walked corner to corner, the turn bent round the tip's corner at under a metre.
            Assert.That(tightest, Is.GreaterThan(FrontToolLine.TightestBendShare * Radius),
                "no bend of the path tighter than the U-turn radius");
            Assert.That(path.All(p => InsideTurnLine(clockwise, neck, p)), Is.True, "inside the turn line all the way");
        });
    }

    // Two blocks, west (x -60..30) and east (50..80), joined by a strip 8 m wide across 30..50: along
    // their north fence (y = 128) with the strip there, the turn line runs straight past it; with the
    // strip at y = 60..68 the turn line goes down the west block's east side, across the strip and up
    // the east block's west side. The turn area in the strip (4 m) is narrower than twice the U-turn
    // radius, so the rounded turn line is two pieces, one per block: the arcs from pass 0 (x = 10) and
    // onto x = 70 are across from different pieces.
    private static List<Vec2> TwoBlocks(bool stripAtTheEnd) => stripAtTheEnd
        ? new List<Vec2> { new(-60, -200), new(30, -200), new(30, 120), new(50, 120), new(50, -200), new(80, -200), new(80, 128), new(-60, 128) }
        : new List<Vec2> { new(-60, -200), new(30, -200), new(30, 60), new(50, 60), new(50, -200), new(80, -200), new(80, 128), new(50, 128), new(50, 68), new(30, 68), new(30, 128), new(-60, 128) };

    private static YouTurnCreationService.TurnPathResult TurnAcrossTwoBlocks(ListLogger log, bool stripAtTheEnd)
    {
        const double x = Width / 2, y = 60;
        var creation = NewCreation(log);
        var fence = TwoBlocks(stripAtTheEnd);
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList() },
        };
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, FromBoundary)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        double toEnd = 128 - FromBoundary - y;
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = toEnd };
        return creation.CreateTurnPath(new Position { Easting = x, Northing = y, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 2, headlandCalculatedWidth: 20, headlandDistance: toEnd);
    }

    /// <summary>
    /// Arcs across from two pieces of the rounded turn line: the line is walked as it is, and a wide
    /// turn is made where that walk is drivable (a straight edge past the neck), not where it goes round
    /// the neck's corners (Sourcery on fork #417: walked as it is, the turn took them at a right angle).
    /// </summary>
    [TestCase(true, TestName = "Across a neck along a straight end of the field the wide turn is still made")]
    [TestCase(false, TestName = "Across a neck whose turn line goes round corners no turn bends tighter than the U-turn radius")]
    public void A_wide_turn_across_a_neck(bool stripAtTheEnd)
    {
        var log = new ListLogger();
        var turn = TurnAcrossTwoBlocks(log, stripAtTheEnd);
        TestContext.Out.WriteLine(turn.Path == null ? "no turn" : $"{turn.Path.Count} points, tightest bend {FrontToolLine.TightestBend(turn.Path):F2} m, max north {turn.Path.Max(p => p.Northing):F1}, lands ({turn.Path[^1].Easting:F1},{turn.Path[^1].Northing:F1})");
        foreach (var l in log.Lines.Where(l => l.Contains("neck") || l.Contains("not built") || l.Contains("omega"))) TestContext.Out.WriteLine(l);
        // Both cases make a turn: a wide turn along the straight end, the omega where the walk would go
        // round the neck's corners. Each is told by what the planner says it made, and checked as a
        // turn (Sourcery on fork #450: a turn missing, or an omega taken for the wide turn, passed).
        Assert.That(turn.Path, Is.Not.Null, "a turn");
        var path = turn.Path!;
        bool omega = log.Lines.Any(l => l.Contains("the omega turn instead"));
        Assert.Multiple(() =>
        {
            Assert.That(path.Count, Is.GreaterThanOrEqualTo(20), "a turn of many points");
            Assert.That(Math.Abs(Math.IEEERemainder(path[0].Heading, 2 * Math.PI)), Is.LessThan(0.2), "it starts heading north, along the pass");
            Assert.That(Math.Abs(Math.IEEERemainder(path[^1].Heading - Math.PI, 2 * Math.PI)), Is.LessThan(0.2), "it ends heading south, along the next pass");
            Assert.That(path[^1].Easting, Is.EqualTo(70).Within(0.5), "onto x = 70");
            Assert.That(path.Max(p => p.Easting), Is.LessThan(75), "across the end, not round the field");
            if (stripAtTheEnd)
            {
                Assert.That(omega, Is.False, "the wide turn, not the omega");
                Assert.That(log.Lines.Any(l => l.Contains("Turn not built: wide turn")), Is.False, "the wide turn built at the first try");
                Assert.That(path.Max(p => p.Northing), Is.EqualTo(128 - FromBoundary).Within(0.5), "along the turn line at the end of the field");
            }
            else
            {
                Assert.That(log.Lines.Any(l => l.Contains("walked through a neck narrower than twice the radius")), Is.True,
                    "the wide turn refused for the walk round the neck's corners");
                Assert.That(omega, Is.True, "the omega in its place");
                Assert.That(FrontToolLine.TightestBend(path), Is.GreaterThan(FrontToolLine.TightestBendShare * Radius),
                    "no bend of the path tighter than the U-turn radius");
            }
        });
    }

    /// <summary>
    /// A wide turn's walk along the turn line is judged as it is driven: the path is smoothed once it
    /// is made, which pulls a bend a little inward. A bend of 5.0 m sampled every 0.54 m (the
    /// generator's step at a 5.4 m radius) reads 4.92 m as built, just over 0.9 of the radius, and
    /// 4.80 m smoothed, under it (Sourcery on fork #450: the walk was judged as built only).
    /// </summary>
    [Test]
    public void A_bend_just_over_the_limit_as_built_is_under_it_once_smoothed()
    {
        const double r = 5.0, step = 0.54;
        var line = new List<Vec3>();
        for (double y = -10; y < 0; y += step) line.Add(new Vec3(0, y, 0));
        for (double a = 0; a < Math.PI / 2; a += step / r) line.Add(new Vec3(r - r * Math.Cos(a), r * Math.Sin(a), a));
        for (int k = 1; k < 25; k++) line.Add(new Vec3(r + k * step, r, Math.PI / 2));

        double asBuilt = FrontToolLine.TightestBend(line);
        double smoothed = YouTurnCreationService.TightestBendOnceSmoothed(line, 0, line.Count);
        TestContext.Out.WriteLine($"as built {asBuilt:F3} m, smoothed {smoothed:F3} m, limit {FrontToolLine.TightestBendShare * Radius:F3} m");
        Assert.Multiple(() =>
        {
            Assert.That(asBuilt, Is.GreaterThan(FrontToolLine.TightestBendShare * Radius), "as built, over the limit");
            Assert.That(smoothed, Is.LessThan(FrontToolLine.TightestBendShare * Radius), "smoothed, under it");
        });
    }

    /// <summary>
    /// A shared field's outline may be any finite coordinates, so a turn line can have a stretch
    /// kilometres long. Laid a point every metre or less all along, one of 10,000 km asked for 16
    /// million points before the bend was measured (Sourcery on fork #507). A long straight gets them
    /// at its two ends only, where the bends are, and reads the same bend as one of 200 m.
    /// </summary>
    [Test]
    public void A_stretch_thousands_of_kilometres_long_is_measured_without_millions_of_points()
    {
        static List<Vec3> Corner(double straight, double r = 5.0)
        {
            const double step = 0.54;
            var line = new List<Vec3> { new(0, -straight, 0), new(0, 0, 0) };
            for (double a = step / r; a < Math.PI / 2; a += step / r) line.Add(new Vec3(r - r * Math.Cos(a), r * Math.Sin(a), a));
            line.Add(new Vec3(r, r, Math.PI / 2));
            line.Add(new Vec3(r + straight, r, Math.PI / 2));
            return line;
        }

        var near = Corner(200);
        double short200 = YouTurnCreationService.TightestBendOnceSmoothed(near, 0, near.Count);
        var far = Corner(1e7);
        long before = GC.GetAllocatedBytesForCurrentThread();
        double long1e7 = YouTurnCreationService.TightestBendOnceSmoothed(far, 0, far.Count);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // A corner of another radius reads in proportion: the bend measured is the corner's, not a
        // number the method gives whatever the path (Sourcery on fork #540).
        var tight = Corner(1e7, 2.5);
        double tight1e7 = YouTurnCreationService.TightestBendOnceSmoothed(tight, 0, tight.Count);
        var tightNear = Corner(200, 2.5);
        double tight200 = YouTurnCreationService.TightestBendOnceSmoothed(tightNear, 0, tightNear.Count);
        TestContext.Out.WriteLine($"200 m straights {short200:F3} m, 10,000 km straights {long1e7:F3} m, {allocated / 1024} KiB; radius 2.5 m: {tight200:F3} m and {tight1e7:F3} m");
        Assert.Multiple(() =>
        {
            Assert.That(short200, Is.LessThan(5.0).And.GreaterThan(4.0), "the corner's bend is measured");
            Assert.That(long1e7, Is.EqualTo(short200).Within(1e-6), "the same bend however long the straights");
            Assert.That(tight200, Is.LessThan(3.0).And.GreaterThan(2.0), "a corner of 2.5 m reads about its radius");
            Assert.That(tight1e7, Is.EqualTo(tight200).Within(1e-6), "and the same however long its straights");
            Assert.That(tight1e7, Is.LessThan(long1e7 * 0.6), "half the radius, about half the bend");
            Assert.That(allocated, Is.LessThan(1 << 20), "bytes allocated");
        });
    }

    // A tip of 90°: the end of the field rises at 35° to the passes' square from the west, and falls at
    // 55° to the east fence. With the U-turn radius 5.4 m the rounded turn line keeps 2.2 m clear of
    // the turn line's corner; the first arc out of pass x = -30, seated against the turn line as it is,
    // reaches into that cut-off corner and ends outside the rounded line.
    private static List<Vec2> RightAngleTip(bool clockwise)
    {
        double toRad = Math.PI / 180;
        var fence = new List<Vec2>
        {
            new(25, 145), new(85, 145 - 60 * Math.Tan(55 * toRad)), new(85, -300), new(-100, -300), new(-100, 145 - 125 * Math.Tan(35 * toRad)),
        };
        if (!clockwise) fence.Reverse();
        return fence;
    }

    private static YouTurnCreationService.TurnPathResult TurnInto(ListLogger log, List<Vec2> fence, double x)
    {
        var creation = NewCreation(log);
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList() },
        };
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, FromBoundary)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        double end = -100;
        while (GeometryMath.IsPointInPolygon(turnLine, new Vec3(x, end, 0))) end += 0.5;
        double y = end - 40, toEnd = 40;
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -400, 0), new Vec3(0, 400, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = (int)Math.Round((x - Width / 2) / Width) };
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = toEnd };
        return creation.CreateTurnPath(new Position { Easting = x, Northing = y, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 2, headlandCalculatedWidth: 20, headlandDistance: toEnd);
    }

    /// <summary>
    /// The arcs are seated against the turn line as it is. One that reaches into a corner the rounding
    /// cuts off has its end outside the rounded line, so the line as it is was walked from there, round
    /// the corner: 1.75 m, smoothed, at a 5.4 m radius (Sourcery on fork #399). Such a walk makes no
    /// wide turn, and another turn is made in its place.
    /// </summary>
    [TestCase(false, TestName = "An arc into a corner the rounding cuts off makes no wide turn round that corner (fence anticlockwise)")]
    [TestCase(true, TestName = "An arc into a corner the rounding cuts off makes no wide turn round that corner (fence clockwise)")]
    public void An_arc_into_a_corner_the_rounding_cuts_off(bool clockwise)
    {
        var log = new ListLogger();
        var turn = TurnInto(log, RightAngleTip(clockwise), -30);
        foreach (var l in log.Lines.Where(l => l.Contains("bends") || l.Contains("omega"))) TestContext.Out.WriteLine(l);

        Assert.That(turn.Path, Is.Not.Null, "a turn is still made");
        var path = turn.Path!;
        double tightest = FrontToolLine.TightestBend(path);
        // The way the path runs over its first and last 2 m, degrees from north.
        double Way(Vec3 a, Vec3 b) => Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) * 180 / Math.PI;
        var near = path.First(p => GeometryMath.Distance(p, path[0]) >= 2);
        var back = path.Last(p => GeometryMath.Distance(p, path[^1]) >= 2);
        double length = 0;
        for (int i = 1; i < path.Count; i++) length += GeometryMath.Distance(path[i - 1], path[i]);
        TestContext.Out.WriteLine($"{path.Count} points, {length:F1} m, tightest bend {tightest:F2} m, "
            + $"leaves at {Way(path[0], near):F1}°, lands ({path[^1].Easting:F1},{path[^1].Northing:F1}) at {Way(back, path[^1]):F1}°");
        Assert.Multiple(() =>
        {
            Assert.That(log.Lines.Any(l => l.Contains("the walk along the turn line from the arcs bends")), Is.True,
                "the scenario: the wide turn walked round the corner, and was refused");
            // A turn, not a chord across to the pass (on which no bend is measured): it leaves going
            // north and lands going south, at least half a circle of the radius and the 30 m across long.
            Assert.That(path.Count, Is.GreaterThan(20), "a turn's points");
            Assert.That(length, Is.GreaterThan(Math.PI * Radius + 30 - 2 * Radius), "a turn's length, m");
            Assert.That(Way(path[0], near), Is.EqualTo(0).Within(10), "leaves the pass going north");
            Assert.That(Math.Abs(Way(back, path[^1])), Is.EqualTo(180).Within(10), "lands going south");
            Assert.That(path[^1].Easting, Is.EqualTo(30).Within(0.5), "onto the pass three over");
            // The smoothing pulls an arc a little tighter than the radius (to about 0.8 of it in these
            // fields, whatever the walk): the corner walked was a third of it.
            Assert.That(tightest, Is.GreaterThan(0.75 * Radius), "no bend of the path round the corner");
        });
    }

    /// <summary>
    /// An obstacle's turn line is walked as it is. A square obstacle turned on its corner, its lower
    /// corner between the two passes, has the wide turn's arcs seated against its two lower sides and
    /// the walk round that corner, 7 points: the joins were measured only on the outer turn line, and
    /// the turn driven bent at 2.4 m with a 5.4 m radius (Sourcery on fork #455), and the walk itself
    /// was not measured on an obstacle's line (Sourcery on fork #507). Such a turn is not made; the
    /// omega is, and lands on the next pass.
    /// </summary>
    [TestCase(40.0, TestName = "A wide turn walked round an obstacle's corner bends no tighter than the U-turn radius")]
    [TestCase(44.0, TestName = "A wide turn walked round an obstacle's corner off the middle bends no tighter than the U-turn radius")]
    public void A_wide_turn_round_an_obstacles_corner(double cornerX)
    {
        var log = new ListLogger();
        var creation = NewCreation(log);
        var fence = new List<Vec2> { new(-150, -300), new(250, -300), new(250, 400), new(-150, 400) };
        var obstacle = new List<Vec2> { new(cornerX, 10), new(cornerX + 70, 80), new(cornerX, 150), new(cornerX - 70, 80) };
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList() },
        };
        field.InnerBoundaries.Add(new BoundaryPolygon
        {
            Points = obstacle.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            AtObstacle = ObstacleAction.Turn,
        });
        field.OuterBoundary.UpdateBounds();
        foreach (var b in field.InnerBoundaries) b.UpdateBounds();
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, FromBoundary)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        const double toEnd = 30;
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = toEnd };
        var made = creation.CreateTurnPath(new Position { Easting = Width / 2, Northing = -20, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 2, headlandCalculatedWidth: 20, headlandDistance: toEnd);
        foreach (var l in log.Lines.Where(l => l.Contains("wide") || l.Contains("omega"))) TestContext.Out.WriteLine(l);

        Assert.That(made.Path, Is.Not.Null, "a turn is still made");
        var path = made.Path!;
        double tightest = FrontToolLine.TightestBend(path);
        TestContext.Out.WriteLine($"{path.Count} points, tightest bend {tightest:F2} m, lands ({path[^1].Easting:F1},{path[^1].Northing:F1})");
        Assert.Multiple(() =>
        {
            // The walk round the corner is measured itself now, smoothed (Sourcery on fork #507), and
            // refuses the turn before its joins are measured.
            Assert.That(log.Lines.Any(l => l.Contains("the walk along the turn line from the arcs bends")), Is.True,
                "the scenario: the wide turn walked round the obstacle's corner, and was refused");
            Assert.That(path[^1].Easting, Is.EqualTo(70).Within(0.5), "onto the pass three over");
            Assert.That(Math.Abs(Math.IEEERemainder(path[^1].Heading - Math.PI, 2 * Math.PI)), Is.LessThan(0.2), "it ends heading south, along the next pass");
            // The smoothing pulls an arc a little tighter than the radius (about 0.8 of it in these
            // fields): the walk round the corner was 0.45 of it.
            Assert.That(tightest, Is.GreaterThan(0.75 * Radius), "no bend of the path round the corner");
        });
    }

    private static bool InsideTurnLine(bool clockwise, bool neck, Vec3 p)
    {
        var line = new PolygonOffsetService().CreateInwardOffset(Wedge(clockwise, neck), FromBoundary - 0.05)!;
        return GeometryMath.IsPointInPolygon(line.Select(q => new Vec3(q.Easting, q.Northing, 0)).ToList(), p);
    }

    private sealed class ListLogger : ILogger<YouTurnCreationService>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
