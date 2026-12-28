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
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// A U-turn onto a pass that a Go around tree bends just after where the turn lands (fork only).
/// A tester's bug report (Eucaliptal, 3 Dec 2026: a 3 m trailed drill, U-turn radius 8 m, four rows
/// skipped): a tree on the next pass, 20 to 32 m before the turn line. The turn landed where the
/// bend round the tree only starts, but its 20 m exit leg, laid straight along the pass, ended
/// beside the bend, and every turn was judged as landing on the bend (LandsOnBend) and seated back
/// 4 m at a time until its end was clear of it: the turn started 8.5 m back, and 20 m of the pass
/// the tractor was on were left to do at that end, the headland strip included. The turn is now
/// judged where its arc lands: landed before the bend, its exit leg follows the bent pass round the
/// tree, as the line is steered after the turn, and the turn is made at the turn line.
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class TurnLandsBeforeGoAroundBendTests
{
    private const double Width = 3.0;
    private const double PassX = Width / 2;   // pass 0 of an AB line along x = 0
    private const int Skip = 4;
    private const double NextX = PassX - (Skip + 1) * Width; // the next pass, to the left
    private const double TurnLineN = 98;      // the fence at y = 100, the U-turn distance 2 m
    private const double TreeRadius = 5.8;

    // The tester's drill and turn settings.
    private static YouTurnCreationService NewCreation()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.7;
        c.Vehicle.TrackWidth = 1.81;
        c.Vehicle.HitchLength = 1.7;
        c.Tool.SetToolType("trailing");
        c.Tool.TrailingHitchLength = 4.15;
        c.Tool.TrailingToolToPivotLength = -1.6;
        c.Tool.Width = Width;
        c.Tool.Overlap = 0;
        c.Tool.Offset = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(Width * 100));
        c.Guidance.UTurnDistanceFromBoundary = 2.0;
        c.Guidance.UTurnRadius = 8.0;
        c.Guidance.UTurnExtension = 20.0;
        c.Guidance.UTurnStyle = 0;
        c.Guidance.GoAroundRadius = 6.0;
        c.Guidance.GoAroundMargin = 1.0;
        return new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), c);
    }

    // A field 200 m wide with a hard fence; a tree whose near edge is `gap` m before the turn line,
    // its centre 3.5 m beyond the next pass (as on the tester's field: the pass runs through it and
    // is bent towards the pass the tractor is on). No tree with `gap` null.
    private static Boundary Field(double? gap)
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
        if (gap is { } g)
        {
            var tree = ObstacleTestField.Circle(NextX - 3.5, TurnLineN - g - TreeRadius, TreeRadius);
            tree.AtObstacle = ObstacleAction.GoRound;
            tree.IsHard = true;
            b.InnerBoundaries.Add(tree);
        }
        return b;
    }

    private static List<Vec3> TurnLine(Boundary field) =>
        new PolygonOffsetService().CreateInwardOffset(
            field.OuterBoundary!.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList(), 2.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();

    // Pass 0 north from y = -60, the turn to the left onto the pass five over.
    private static YouTurnCreationService.TurnPathResult Turn(YouTurnCreationService creation, Boundary field)
    {
        const double y = -60;
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true, DistanceToHeadland = TurnLineN - y };
        return creation.CreateTurnPath(new Position { Easting = PassX, Northing = y, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, TurnLine(field), guidance, turn,
            uTurnSkipRows: Skip, headlandCalculatedWidth: 12, headlandDistance: TurnLineN - y);
    }

    private static double DistanceToTree(Vec3 p, Boundary field)
    {
        var pts = field.InnerBoundaries[0].Points;
        double best = double.MaxValue;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            best = Math.Min(best, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing, a.Easting, a.Northing, b.Easting, b.Northing));
        }
        return best;
    }

    private static double DistanceToLine(IReadOnlyList<Vec3> line, Vec3 p)
    {
        double best = double.MaxValue;
        for (int i = 1; i < line.Count; i++)
            best = Math.Min(best, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                line[i - 1].Easting, line[i - 1].Northing, line[i].Easting, line[i].Northing));
        return best;
    }

    // The exit leg's length at least: the UTurnExtension (20 m) less what the smoothing and the arc's
    // seat take off it.
    private const double ExitLegAtLeast = 15.0;

    private static double Length(IReadOnlyList<Vec3> path, int from)
    {
        double len = 0;
        for (int i = from + 1; i < path.Count; i++) len += GeometryMath.Distance(path[i - 1], path[i]);
        return len;
    }

    private static int NearestIndex(IReadOnlyList<Vec3> path, Vec3 at)
    {
        int k = 0;
        double best = double.MaxValue;
        for (int i = 0; i < path.Count; i++)
        {
            double d = GeometryMath.Distance(path[i], at);
            if (d < best) { best = d; k = i; }
        }
        return k;
    }

    [TestCase(20.0)] // the tester's field
    [TestCase(17.0)]
    [TestCase(24.0)]
    public void A_turn_landing_before_the_bend_round_a_tree_is_made_at_the_turn_line(double gap)
    {
        var plain = Turn(NewCreation(), Field(null));
        Assert.That(plain.Path, Is.Not.Null, "no turn without the tree");
        Assert.That(plain.ArcStart, Is.Not.Null);

        var creation = NewCreation();
        var field = Field(gap);
        var r = Turn(creation, field);

        Assert.That(r.Path, Is.Not.Null, $"no turn (blocked {r.ClearanceBlocked}, at an obstacle {r.AtObstacle})");
        Assert.That(r.SetbackObstacleIndex, Is.EqualTo(-1), "the tree seated the turn back");
        Assert.That(r.ArcStart!.Value.Northing, Is.EqualTo(plain.ArcStart!.Value.Northing).Within(1.0),
            "the turn starts where it does without the tree");

        // The exit leg follows the next pass as it is steered, bent round the tree, to its end.
        var next = creation.LastDestinationPass;
        Assert.That(next, Is.Not.Null);
        var path = r.Path!;
        Assert.That(path[^1].Easting, Is.GreaterThan(NextX + 0.5), "the path ends on the bend round the tree");
        Assert.That(DistanceToLine(next!, path[^1]), Is.LessThan(0.3), "the path ends on the bent pass");

        // The turn keeps the tree's room in a turn (half the track plus the larger of the Go around
        // margin and the U-turn distance) up to the landing; the exit leg after it keeps what the
        // bend keeps (half the implement and the margin), less how far the path may be off the bend.
        double room = creation.GoAroundRoom(ConfigurationStore.Instance);
        // Split where the planner says the arc lands, not where the path first comes near the next pass:
        // an arc coming in nearly along that pass is near it before it ends (Sourcery on fork #472).
        Assert.That(r.ExitOnBendFrom, Is.Not.Null, "the turn's exit leg is the bent pass");
        int arc = NearestIndex(path, r.ArcStart!.Value);
        int landing = NearestIndex(path, r.ExitOnBendFrom!.Value);
        Assert.That(landing, Is.GreaterThan(arc));
        Assert.That(Math.Abs(path[landing].Easting - NextX), Is.LessThan(0.3), "the arc lands on the straight next pass");
        // The whole exit leg, along the bent pass from the landing: not a path cut short at the landing
        // or just past it (Sourcery on fork #472).
        double exitLeg = Length(path, landing);
        TestContext.Out.WriteLine($"exit leg {exitLeg:F1} m");
        Assert.That(exitLeg, Is.GreaterThan(ExitLegAtLeast), "the exit leg follows the bent pass");
        Assert.That(path.Skip(landing).All(p => DistanceToLine(next!, p) < 0.3), "the exit leg runs along the bent pass");
        // And heads along it, round the tree, the exit looked at past the path's end too (Sourcery on fork
        // #518: the checks above are of places only).
        ExitLegHeadings.AssertFollow(path, landing, next!);
        for (int i = arc; i < path.Count; i++)
        {
            double d = DistanceToTree(path[i], field);
            double need = i <= landing ? room : Width / 2 + 1.0 - 0.3;
            Assert.That(d, Is.GreaterThan(need - 0.1), $"point {i} of the path ({path[i].Easting:F1}, {path[i].Northing:F1}) is {d:F2} m from the tree");
        }
    }
}
