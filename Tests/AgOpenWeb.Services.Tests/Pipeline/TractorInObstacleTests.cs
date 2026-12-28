// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Services.Pipeline;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The guard that takes AutoSteer off with the tractor's pivot in an obstacle that is not driven through
/// (<see cref="GpsPipelineService.TractorInObstacle"/>, fork only): any level, any choice but Drive through, more than
/// <see cref="HardFenceGuard.ObstacleMargin"/> in. The cycle through the planner: <c>PlannedGoAroundTests</c>.
/// </summary>
[TestFixture]
public class TractorInObstacleTests
{
    private static BoundaryPolygon Square(double e0, double n0, ObstacleLevel level = ObstacleLevel.Soft,
        ObstacleAction at = ObstacleAction.GoRound) => new()
    {
        Points = new[] { (e0, n0), (e0 + 10, n0), (e0 + 10, n0 + 10), (e0, n0 + 10) }
            .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
        Level = level,
        AtObstacle = at,
    };

    private static Boundary With(params BoundaryPolygon[] obstacles)
    {
        var b = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new[] { (-100.0, -100.0), (100.0, -100.0), (100.0, 100.0), (-100.0, 100.0) }
                    .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
            },
        };
        foreach (var o in obstacles) b.InnerBoundaries.Add(o);
        return b;
    }

    private static int In(Boundary boundary, double e, double n) => GpsPipelineService.TractorInObstacle(boundary, e, n, out _);

    [TestCase(0.29, -1)]
    [TestCase(0.31, 0)]
    [TestCase(5.0, 0)]
    [TestCase(-1.0, -1)]
    public void The_pivot_counts_only_more_than_the_margin_in(double inBy, int expected)
    {
        // The square's south edge on N 0: a point inBy north of it, in the middle of the edge.
        Assert.That(In(With(Square(0, 0)), 5, inBy), Is.EqualTo(expected));
    }

    [TestCase(ObstacleLevel.Soft, ObstacleAction.GoRound, 0)]
    [TestCase(ObstacleLevel.Soft, ObstacleAction.Turn, 0)]
    [TestCase(ObstacleLevel.Hard, ObstacleAction.GoRound, 0)]
    [TestCase(ObstacleLevel.Hard, ObstacleAction.Turn, 0)]
    [TestCase(ObstacleLevel.Low, ObstacleAction.GoRound, 0)]
    [TestCase(ObstacleLevel.Soft, ObstacleAction.DriveThrough, -1)]
    [TestCase(ObstacleLevel.Hard, ObstacleAction.DriveThrough, -1)]
    public void Every_obstacle_counts_but_one_driven_through(ObstacleLevel level, ObstacleAction at, int expected)
    {
        Assert.That(In(With(Square(0, 0, level, at)), 5, 5), Is.EqualTo(expected));
    }

    [Test]
    public void The_obstacle_the_tractor_is_in_is_named()
    {
        var boundary = With(Square(-50, -50), Square(20, 20), Square(0, 0));
        Assert.Multiple(() =>
        {
            Assert.That(GpsPipelineService.TractorInObstacle(boundary, 5, 5, out bool unread), Is.EqualTo(2));
            Assert.That(unread, Is.False);
            Assert.That(GpsPipelineService.TractorInObstacleReason(2), Is.EqualTo("AutoSteer off: the tractor is in Inner 3. Steer by hand."));
        });
    }

    [Test]
    public void An_outline_of_fewer_than_three_corners_is_in_none()
    {
        var line = new BoundaryPolygon { Points = { new BoundaryPoint(0, 0, 0), new BoundaryPoint(10, 10, 0) } };
        Assert.That(In(With(line), 5, 5), Is.EqualTo(-1));
    }

    // A place that is no number can't be judged against an obstacle: it is counted as in the first obstacle that counts,
    // never as clear (Sourcery on fork #696), as the planner's obstacle guard counts a place that is no number.
    [TestCase(double.NaN, 5.0)]
    [TestCase(5.0, double.NaN)]
    [TestCase(double.PositiveInfinity, 5.0)]
    public void A_place_that_is_no_number_is_counted_as_in_the_first_obstacle_that_counts(double e, double n)
    {
        var boundary = With(Square(0, 0, at: ObstacleAction.DriveThrough), Square(-50, -50));
        Assert.Multiple(() =>
        {
            Assert.That(GpsPipelineService.TractorInObstacle(boundary, e, n, out bool unread), Is.EqualTo(1));
            Assert.That(unread, Is.True);
        });
    }

    // An outline with a corner that is no number has no box or inside to judge by (BoundaryPolygon.IsFinite): it is
    // counted as met wherever the tractor is, never as clear (Sourcery on fork #696: its box was no number, every test
    // against it false, and the tractor in it was in none). The app's own inputs never give one; a file written elsewhere.
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void An_outline_with_a_corner_that_is_no_number_is_counted_as_met(double corner)
    {
        var broken = Square(20, 20);
        broken.Points[2] = new BoundaryPoint(corner, 30, 0);
        var boundary = With(Square(-50, -50), broken);
        Assert.Multiple(() =>
        {
            Assert.That(GpsPipelineService.TractorInObstacle(boundary, 5, 5, out bool unread), Is.EqualTo(1));
            Assert.That(unread, Is.True);
            Assert.That(GpsPipelineService.TractorInObstacleUnreadReason(1),
                Is.EqualTo("AutoSteer off: the tractor's place against Inner 2 can't be read (a place or a corner that is not a number). Steer by hand."));
            broken.AtObstacle = ObstacleAction.DriveThrough;
            Assert.That(In(boundary, 5, 5), Is.EqualTo(-1), "driven through, it is not looked at");
        });
    }
}
