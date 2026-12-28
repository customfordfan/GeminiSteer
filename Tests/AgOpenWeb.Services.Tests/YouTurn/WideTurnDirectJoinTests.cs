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
/// The wide turn's two arcs nearest the same point of the turn line: there is no walk along the
/// line, the second arc follows the first straight away. That join was not measured (Sourcery on
/// fork #455), so where a Go around tree near the turn line stops the arcs short of it, the two arcs
/// met at a kink and the turn was made bending at 2.5 m with a 5.4 m U-turn radius. Measured as any
/// join, the wide turn is not made there and the omega is, at the radius.
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class WideTurnDirectJoinTests
{
    private const double Width = 6, Radius = 5.4, FromBoundary = 2;

    [Test]
    public void Two_arcs_that_meet_without_a_walk_are_measured_where_they_meet()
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
        var log = new ListLogger();
        var creation = new YouTurnCreationService(log, new PolygonOffsetService(), c);

        // A field square to the passes, its end at y = 100 (the turn line at 98), and a Go around tree
        // 0.8 m across at (18, 94), between pass 0 (x = 3) and the pass it turns onto, one row skipped (x = 15).
        var fence = new List<Vec2> { new(-100, -300), new(100, -300), new(100, 100), new(-100, 100) };
        var field = new Boundary
        {
            OuterBoundary = new BoundaryPolygon { Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList() },
        };
        var tree = ObstacleTestField.Circle(18, 94, 0.8);
        tree.AtObstacle = ObstacleAction.GoRound;
        field.InnerBoundaries.Add(tree);
        var turnLine = new PolygonOffsetService().CreateInwardOffset(fence, FromBoundary)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
        var track = AgOpenWeb.Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0));
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        const double x = Width / 2, y = 20, toEnd = 100 - FromBoundary - y;
        var turn = new YouTurnWorkingState { IsTurnLeft = false, DistanceToHeadland = toEnd };

        var made = creation.CreateTurnPath(new Position { Easting = x, Northing = y, Heading = 0 }, track,
            headingRadians: 0, abHeading: 0, field, turnLine, guidance, turn,
            uTurnSkipRows: 1, headlandCalculatedWidth: 20, headlandDistance: toEnd);

        Assert.That(made.Path, Is.Not.Null, "a turn");
        var path = made.Path!;
        double tightest = FrontToolLine.TightestBend(path);
        TestContext.Out.WriteLine($"{path.Count} points, tightest bend {tightest:F2} m, lands ({path[^1].Easting:F1},{path[^1].Northing:F1})");
        foreach (var l in log.Lines.Where(l => l.Contains("not built"))) TestContext.Out.WriteLine(l);
        Assert.Multiple(() =>
        {
            Assert.That(log.Lines.Any(l => l.Contains("joins the arcs bending")), Is.True, "the wide turn refused for where its arcs meet");
            Assert.That(path[^1].Easting, Is.EqualTo(15).Within(0.5), "onto the next pass but one");
            Assert.That(Math.Abs(Math.IEEERemainder(path[^1].Heading - Math.PI, 2 * Math.PI)), Is.LessThan(0.2), "it ends heading south, along the next pass");
            Assert.That(tightest, Is.GreaterThan(FrontToolLine.TightestBendShare * Radius), "no bend tighter than the U-turn radius");
        });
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
