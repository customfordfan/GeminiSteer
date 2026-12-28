// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.YouTurn;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The headings of a turn's exit along the next pass as it is steered (fork only). The tests of a turn
/// that lands before a Go around bend checked where the exit leg's points are, not where they point:
/// points on the bent pass heading north, into the fence, passed them, and the implement's sweep is laid
/// along those headings (Sourcery on fork #518). Every point of the exit leg, and the exit the planner
/// looks at past the path's end (<see cref="YouTurnCreationService.OnAlong"/>, on past the end of the bent
/// pass too), must head along the pass the way the tractor drives it.
/// </summary>
internal static class ExitLegHeadings
{
    // How far a heading may be off the pass's stretch nearest it: the path is smoothed and lies up to
    // 0.3 m off the bend (its points then a little across the bend's stretches), the bend is at least
    // the Go around radius (6 m). A heading pointing off the pass is tens of degrees off.
    internal const double ToleranceDeg = 10.0;

    /// <summary>
    /// The angle (degrees, 0 to 180) between <paramref name="heading"/> and the heading of the stretch of
    /// <paramref name="line"/> nearest <paramref name="at"/>, that stretch taken the way
    /// <paramref name="way"/> points (radians, 0 north, clockwise). Past the line's end its last stretch
    /// is the nearest one.
    /// </summary>
    internal static double OffLineDeg(IReadOnlyList<Vec3> line, Vec3 at, double heading, double way)
    {
        double best = double.MaxValue, stretch = 0;
        for (int i = 1; i < line.Count; i++)
        {
            double de = line[i].Easting - line[i - 1].Easting, dn = line[i].Northing - line[i - 1].Northing;
            if (de * de + dn * dn < 1e-12) continue;
            double d = GeometryMath.PointToSegmentDistance(at.Easting, at.Northing,
                line[i - 1].Easting, line[i - 1].Northing, line[i].Easting, line[i].Northing);
            if (d >= best) continue;
            best = d;
            stretch = Math.Atan2(de, dn);
        }
        if (Math.Cos(stretch - way) < 0) stretch += Math.PI;
        return Math.Abs(Math.IEEERemainder(heading - stretch, 2 * Math.PI)) * 180 / Math.PI;
    }

    /// <summary>
    /// Every point of <paramref name="path"/> from <paramref name="from"/> on heads along
    /// <paramref name="line"/> the way the path goes (its stored heading and its way to the next
    /// point), and so does the exit the planner looks at past the path's end, walked along the line as
    /// the planner walks it (<see cref="YouTurnCreationService.ExitReach"/>), its points half a metre apart.
    /// </summary>
    internal static void AssertFollow(IReadOnlyList<Vec3> path, int from, IReadOnlyList<Vec3> line)
    {
        double worst = 0;
        for (int i = from; i < path.Count; i++)
        {
            // Its way to the next point (the last point: from the one before it). Not from the point
            // before it: at the landing that is the arc's.
            var a = i + 1 < path.Count ? path[i] : path[i - 1];
            var b = i + 1 < path.Count ? path[i + 1] : path[i];
            double way = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing);
            double stored = OffLineDeg(line, path[i], path[i].Heading, way);
            double drawn = OffLineDeg(line, path[i], way, way);
            worst = Math.Max(worst, Math.Max(stored, drawn));
            Assert.That(stored, Is.LessThan(ToleranceDeg),
                $"point {i} of the exit leg ({path[i].Easting:F1}, {path[i].Northing:F1}) heads {stored:F1}° off the next pass");
            Assert.That(drawn, Is.LessThan(ToleranceDeg),
                $"point {i} of the exit leg ({path[i].Easting:F1}, {path[i].Northing:F1}) goes on {drawn:F1}° off the next pass");
        }

        Vec3 p = path[^2], q = path[^1];
        double len = GeometryMath.Distance(p, q);
        var exit = YouTurnCreationService.OnAlong(line.ToList(), q,
            (q.Easting - p.Easting) / len, (q.Northing - p.Northing) / len, YouTurnCreationService.ExitReach).ToList();
        Assert.That(exit, Has.Count.EqualTo((int)(YouTurnCreationService.ExitReach / 0.5)), "the exit past the path's end");
        Vec3 before = q;
        for (int i = 0; i < exit.Count; i++)
        {
            double step = GeometryMath.Distance(before, exit[i]);
            Assert.That(step, Is.GreaterThan(0.3), $"exit point {i} is on top of the one before it");
            double way = Math.Atan2(exit[i].Easting - before.Easting, exit[i].Northing - before.Northing);
            double off = OffLineDeg(line, exit[i], exit[i].Heading, way);
            worst = Math.Max(worst, off);
            Assert.That(off, Is.LessThan(ToleranceDeg),
                $"exit point {i} past the path's end ({exit[i].Easting:F1}, {exit[i].Northing:F1}) heads {off:F1}° off the next pass");
            before = exit[i];
        }
        TestContext.Out.WriteLine($"exit headings: at most {worst:F1}° off the next pass");
    }
}

/// <summary>
/// The exit looked at past a turn's end along the next pass (<see cref="YouTurnCreationService.OnAlong"/>):
/// each point heads along the pass's stretch it lies on, and past the pass's end straight on along its
/// last stretch that has a length, never held at the end with a heading of north (fork only; the walk
/// from Sourcery's review of fork #472, its headings from the review of fork #518).
/// </summary>
[TestFixture]
public class TurnExitHeadingTests
{
    private static double Deg(double radians) => radians * 180 / Math.PI;

    // North 10 m, then north-east 7.07 m: the bend at (0, 10).
    private static readonly List<Vec3> Bent = new()
    {
        new(0, 0, 0), new(0, 5, 0), new(0, 10, 0), new(5, 15, Math.PI / 4),
    };

    [Test]
    public void On_the_pass_each_point_heads_along_its_stretch_and_on_past_the_end_along_the_last()
    {
        var exit = YouTurnCreationService.OnAlong(Bent, new Vec3(0, 8, 0), 0, 1, 20).ToList();

        Assert.That(exit, Has.Count.EqualTo(40));
        for (int i = 0; i < exit.Count; i++)
        {
            double along = 0.5 * (i + 1);
            double expected = along < 1.75 ? 0 : 45; // a point's heading is to the point half a metre on
            Assert.That(Deg(exit[i].Heading), Is.EqualTo(expected).Within(1e-6), $"point {i}, {along} m on");
        }
        // The end of the pass is 2 + 7.07 m on: the last point is straight on along the last stretch.
        double past = 20 - (2 + Math.Sqrt(50));
        Assert.That(exit[^1].Easting, Is.EqualTo(5 + past / Math.Sqrt(2)).Within(1e-6));
        Assert.That(exit[^1].Northing, Is.EqualTo(15 + past / Math.Sqrt(2)).Within(1e-6));
    }

    [Test]
    public void Past_an_end_whose_last_points_repeat_it_goes_on_along_the_last_stretch_with_a_length()
    {
        // The end point given three times: past it the walk was held there, every point on top of the
        // last, each heading north (atan2 of nothing).
        var repeated = Bent.Concat(new[] { new Vec3(5, 15, 0), new Vec3(5, 15, 0) }).ToList();

        var exit = YouTurnCreationService.OnAlong(repeated, new Vec3(3, 13, 0), 0.7071, 0.7071, 20).ToList();

        Vec3 before = new(3, 13, 0);
        foreach (var p in exit)
        {
            Assert.That(Deg(p.Heading), Is.EqualTo(45).Within(1e-6), $"({p.Easting:F2}, {p.Northing:F2})");
            Assert.That(GeometryMath.Distance(before, p), Is.EqualTo(0.5).Within(1e-6), "half a metre on each time");
            before = p;
        }
    }

    [Test]
    public void Driven_the_other_way_the_points_head_back_along_the_pass_and_on_past_its_start()
    {
        // 3 m up the north-east stretch, so the bend is on a point of the walk (a point just before it
        // heads to one past it, across the corner).
        double up = 3 / Math.Sqrt(2);
        var exit = YouTurnCreationService.OnAlong(Bent, new Vec3(up, 10 + up, 0), -0.7071, -0.7071, 20).ToList();

        Assert.That(exit, Has.Count.EqualTo(40));
        foreach (var p in exit)
            Assert.That(ExitLegHeadings.OffLineDeg(Bent, p, p.Heading, p.Heading), Is.LessThan(1e-6),
                $"({p.Easting:F2}, {p.Northing:F2}) heads {Deg(p.Heading):F1}°");
        Assert.That(Deg(exit[^1].Heading), Is.EqualTo(180).Within(1e-6), "past the pass's start: south, along its first stretch");
        Assert.That(exit[^1].Northing, Is.LessThan(0), "on past the pass's start");
    }

    [Test]
    public void A_heading_off_the_pass_is_seen()
    {
        // The check the turn tests make: a point on the bend heading north is 45° off it.
        var onBend = new Vec3(2, 12, 0);
        Assert.That(ExitLegHeadings.OffLineDeg(Bent, onBend, 0, Math.PI / 4), Is.EqualTo(45).Within(1e-6));
        Assert.That(ExitLegHeadings.OffLineDeg(Bent, onBend, Math.PI / 4, Math.PI / 4), Is.EqualTo(0).Within(1e-6));
        Assert.That(ExitLegHeadings.OffLineDeg(Bent, onBend, Math.PI / 4 + Math.PI, Math.PI / 4), Is.EqualTo(180).Within(1e-6),
            "a heading back along the pass, against the way driven");
    }
}
