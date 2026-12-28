// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.YouTurn;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The teardrop U-turn (<see cref="TeardropTurnGeometry"/>): from the end of a pass it loops the
/// other way, into the room beside, crosses its own pass behind and lands on the pass beside heading
/// back. It reaches one radius past its start, where a sagitta turn reaches further. A tester's rig
/// (Couto da Ribeira, 27 Nov 2026): 8 m passes, a 5.4 m radius, and the 7.16 m his front boom turns
/// on when the turn is planned for it. A shape can first veer into the free side and run on along it
/// (<see cref="TeardropTurnGeometry.Shape"/>), so the loop is made further on and the turn lands
/// nearer the end of the next pass. Fork only.
/// </summary>
[TestFixture]
public class TeardropTurnGeometryTests
{
    private static double Deg(double rad) => GeometryMath.ToDegrees(rad);

    private static double Wrap(double a)
    {
        while (a > Math.PI) a -= 2 * Math.PI;
        while (a < -Math.PI) a += 2 * Math.PI;
        return a;
    }

    [TestCase(5.4, 8.0, true)]
    [TestCase(5.4, 8.0, false)]
    [TestCase(7.16, 8.0, true)]
    [TestCase(6.0, 3.0, false)]
    [TestCase(6.0, 11.0, true)]
    public void It_lands_on_the_pass_beside_heading_back_behind_where_it_starts(double radius, double lateral, bool right)
    {
        // North along x = 0 from the origin; the next pass `lateral` m to the right (east) or left.
        var path = TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, right, radius, lateral);
        var end = path[^1];

        Assert.That(end.Easting, Is.EqualTo(right ? lateral : -lateral).Within(0.05), "on the next pass");
        Assert.That(Math.Abs(Wrap(end.Heading - Math.PI)), Is.LessThan(0.01), "heading back");
        Assert.That(-end.Northing, Is.EqualTo(TeardropTurnGeometry.LandsBehind(radius, lateral)).Within(0.05),
            "behind the start by LandsBehind");
        Assert.That(path.Max(p => p.Northing), Is.EqualTo(radius).Within(0.05), "one radius past the start, no further");
        // The loop is on the other side of the pass from the next one: 2R out.
        double away = right ? -path.Min(p => p.Easting) : path.Max(p => p.Easting);
        Assert.That(away, Is.EqualTo(2 * radius).Within(0.05), "the loop is on the free side");
    }

    [Test]
    public void The_straight_between_the_loop_and_the_last_arc_is_half_a_radius()
    {
        double r = 5.4, d = 8.0;
        double angle = TeardropTurnGeometry.Angle(r, d);
        Assert.That(TeardropTurnGeometry.Straight(r, d, angle), Is.EqualTo(TeardropTurnGeometry.MinStraightShare * r).Within(1e-6));
        // The largest such angle: the turn lands as near the end of the next pass as it can with that straight.
        Assert.That(TeardropTurnGeometry.Straight(r, d, angle + 0.01), Is.LessThan(TeardropTurnGeometry.MinStraightShare * r));
        Assert.That(Deg(angle), Is.InRange(110, 130));
        Assert.That(Deg(TeardropTurnGeometry.TotalTurn(r, d)), Is.EqualTo(180 + 2 * Deg(angle)).Within(1e-6));
    }

    [Test]
    public void It_turns_the_whole_way_it_says_and_crosses_its_own_pass_behind_the_start()
    {
        double r = 5.4, d = 8.0;
        var path = TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, true, r, d);
        double total = 0;
        for (int i = 2; i < path.Count; i++)
        {
            double h0 = Math.Atan2(path[i - 1].Easting - path[i - 2].Easting, path[i - 1].Northing - path[i - 2].Northing);
            double h1 = Math.Atan2(path[i].Easting - path[i - 1].Easting, path[i].Northing - path[i - 1].Northing);
            total += Math.Abs(Wrap(h1 - h0));
        }
        Assert.That(Deg(total), Is.EqualTo(Deg(TeardropTurnGeometry.TotalTurn(r, d))).Within(8));

        // Where it crosses x = 0 on the way back: behind the start, R cot(angle / 2) back.
        double angle = TeardropTurnGeometry.Angle(r, d);
        int k = Enumerable.Range(1, path.Count - 1).First(i => path[i - 1].Easting < 0 && path[i].Easting >= 0);
        Assert.That(path[k].Northing, Is.EqualTo(-r / Math.Tan(angle / 2)).Within(0.3));
    }

    [Test]
    public void There_is_none_onto_a_pass_twice_the_radius_away_or_further()
    {
        Assert.That(TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, true, 5.0, 10.0), Is.Empty);
        Assert.That(TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, true, 5.0, 14.0), Is.Empty);
        Assert.That(double.IsNaN(TeardropTurnGeometry.Angle(0, 3)), Is.True);
    }

    [Test]
    public void It_starts_where_it_is_put_and_turns_with_the_pass()
    {
        // The same turn on a pass heading east from (100, 50): rotated and moved.
        var north = TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, true, 5.4, 8.0);
        var east = TeardropTurnGeometry.Build(new Vec3(100, 50, 0), Math.PI / 2, true, 5.4, 8.0);
        Assert.That(east.Count, Is.EqualTo(north.Count));
        for (int i = 0; i < north.Count; i++)
        {
            // Turned 90° clockwise: (e, n) -> (n, -e).
            Assert.That(east[i].Easting, Is.EqualTo(100 + north[i].Northing).Within(1e-6));
            Assert.That(east[i].Northing, Is.EqualTo(50 - north[i].Easting).Within(1e-6));
        }
    }

    [TestCase(5.4, 8.0, 60.0, 1.0, 120.0, true)]
    [TestCase(5.4, 8.0, 30.0, 0.5, 95.0, false)]
    [TestCase(7.16, 8.0, 60.0, 2.1, 100.0, false)]
    [TestCase(7.16, 8.0, 80.0, 2.0, 145.0, true)]
    [TestCase(6.0, 6.0, 55.0, 1.25, 120.0, true)]
    public void A_shape_that_veers_first_lands_on_the_pass_beside_where_it_says(double radius, double lateral,
        double veer, double runShare, double angle, bool right)
    {
        var shape = new TeardropTurnGeometry.Shape(GeometryMath.ToRadians(veer), runShare * radius, GeometryMath.ToRadians(angle));
        Assert.That(TeardropTurnGeometry.IsValid(radius, lateral, shape), Is.True);
        var path = TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, right, radius, lateral, shape);
        var end = path[^1];

        Assert.That(end.Easting, Is.EqualTo(right ? lateral : -lateral).Within(0.05), "on the next pass");
        Assert.That(Math.Abs(Wrap(end.Heading - Math.PI)), Is.LessThan(0.01), "heading back");
        Assert.That(-end.Northing, Is.EqualTo(TeardropTurnGeometry.LandsBehind(radius, lateral, shape)).Within(0.05),
            "behind the start by LandsBehind");
        // It veers away from the next pass first: the free side.
        var early = path.First(p => p.Northing > 1.0);
        Assert.That(right ? early.Easting < 0 : early.Easting > 0, Is.True, "veers away from the next pass");
        double total = 0;
        for (int i = 2; i < path.Count; i++)
        {
            double h0 = Math.Atan2(path[i - 1].Easting - path[i - 2].Easting, path[i - 1].Northing - path[i - 2].Northing);
            double h1 = Math.Atan2(path[i].Easting - path[i - 1].Easting, path[i].Northing - path[i - 1].Northing);
            total += Math.Abs(Wrap(h1 - h0));
        }
        Assert.That(Deg(total), Is.EqualTo(Deg(shape.TotalTurn)).Within(8));
    }

    [Test]
    public void The_plain_teardrop_is_the_shape_with_no_veer_and_no_run()
    {
        double r = 5.4, d = 8.0;
        var plain = TeardropTurnGeometry.Plain(r, d);
        Assert.That(plain.Veer, Is.EqualTo(0));
        Assert.That(plain.Run, Is.EqualTo(0));
        Assert.That(plain.Angle, Is.EqualTo(TeardropTurnGeometry.Angle(r, d)));
        Assert.That(TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, true, r, d, plain),
            Is.EqualTo(TeardropTurnGeometry.Build(new Vec3(0, 0, 0), 0, true, r, d)));
        Assert.That(TeardropTurnGeometry.LandsBehind(r, d, plain), Is.EqualTo(TeardropTurnGeometry.LandsBehind(r, d)));
        Assert.That(plain.TotalTurn, Is.EqualTo(TeardropTurnGeometry.TotalTurn(r, d)).Within(1e-12));
    }

    [Test]
    public void A_veer_and_a_run_land_it_nearer_the_end_of_the_next_pass()
    {
        // The tester's boom: 7.16 m, 8 m passes. The plain teardrop lands 12 m behind where it leaves
        // the pass; veered 60° and run on two radii, it lands ahead of it.
        double r = 7.16, d = 8.0;
        double plain = TeardropTurnGeometry.LandsBehind(r, d);
        var veered = new TeardropTurnGeometry.Shape(GeometryMath.ToRadians(60), 2 * r, GeometryMath.ToRadians(100));
        Assert.That(plain, Is.InRange(11, 13));
        Assert.That(TeardropTurnGeometry.LandsBehind(r, d, veered), Is.LessThan(plain - 8));
    }

    [Test]
    public void The_shapes_tried_start_with_the_plain_one_and_can_all_be_made()
    {
        double r = 7.16, d = 8.0;
        var shapes = TeardropTurnGeometry.Shapes(r, d);
        Assert.That(shapes[0], Is.EqualTo(TeardropTurnGeometry.Plain(r, d)));
        Assert.That(shapes.Count, Is.InRange(10, 28));
        Assert.That(shapes.All(s => TeardropTurnGeometry.IsValid(r, d, s)), Is.True);
        Assert.That(shapes.All(s => TeardropTurnGeometry.Straight(r, d, s) >= TeardropTurnGeometry.MinStraightShare * r - 1e-9), Is.True,
            "the straight back is at least half a radius: the steering goes from one lock to the other there");
        var landing = shapes.Skip(1).Select(s => TeardropTurnGeometry.LandsBehind(r, d, s)).ToList();
        Assert.That(landing, Is.Ordered, "the ones that land nearest where they leave the pass first");
        Assert.That(TeardropTurnGeometry.Shapes(5.0, 10.0), Is.Empty, "none onto a pass twice the radius away");

        // The refining has shapes to try beside one of them, each one setting a step away, and all can be made.
        // Each moves one setting by its own step (10° of veer, half a radius of run, 12° of angle back), times the
        // round's scale: a step of the wrong size was let through when only the settings moved were counted
        // (Sourcery on fork #459).
        var s3 = shapes[3];
        Assert.That(s3.Veer, Is.GreaterThan(GeometryMath.ToRadians(10)), "a veer a whole step can take off");
        foreach (double scale in new[] { 1.0, 0.5 })
        {
            var neighbours = TeardropTurnGeometry.Neighbours(r, d, s3, scale);
            Assert.That(neighbours, Is.Not.Empty, "the refining has shapes beside it to try");
            foreach (var n in neighbours)
            {
                Assert.That(TeardropTurnGeometry.IsValid(r, d, n), Is.True);
                Assert.That(n, Is.Not.EqualTo(s3), "each one a step away from the shape");
                var steps = new[]
                {
                    (Moved: n.Veer - s3.Veer, Step: GeometryMath.ToRadians(10) * scale, Name: "veer"),
                    (Moved: n.Run - s3.Run, Step: 0.5 * r * scale, Name: "run"),
                    (Moved: n.Angle - s3.Angle, Step: GeometryMath.ToRadians(12) * scale, Name: "angle back"),
                };
                var moved = steps.Where(x => Math.Abs(x.Moved) > 1e-9).ToList();
                Assert.That(moved, Has.Count.EqualTo(1), "one setting moved");
                Assert.That(Math.Abs(moved[0].Moved), Is.EqualTo(moved[0].Step).Within(1e-9),
                    $"the {moved[0].Name} moved by its step at scale {scale}");
            }
        }
        Assert.That(TeardropTurnGeometry.IsValid(r, d, new TeardropTurnGeometry.Shape(1.0, -1, 2.0)), Is.False, "no run back");
        Assert.That(TeardropTurnGeometry.IsValid(r, d, new TeardropTurnGeometry.Shape(1.0, 3, 3.1)), Is.False, "no straight back");
    }
}
