// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The room a U-turn has to be moved towards the crop (<see cref="CropEdgeRoom"/>, U-turns near the crop), on a
/// turn drawn here: north on the pass at x = 0 to y = 10, a half circle of 4 m to the left, south on the pass at
/// x = -8. Points raised by Sourcery on fork #431. Fork only.
/// </summary>
[TestFixture]
public class CropEdgeRoomTests
{
    private const double R = 4.0, Leg = 10.0, NextOffset = 2 * R;

    private static List<Vec3> UTurn(double r = R, int arcSteps = 40)
    {
        var path = new List<Vec3>();
        for (double y = 0; y < Leg; y += 0.5) path.Add(new Vec3(0, y, 0));
        for (int k = 0; k <= arcSteps; k++)
        {
            double a = Math.PI * k / arcSteps;   // from east of the centre round by north to its west
            double h = -a;                 // turning left from north
            path.Add(new Vec3(-r + r * Math.Cos(a), Leg + r * Math.Sin(a), (h + 2 * Math.PI) % (2 * Math.PI)));
        }
        for (double y = Leg - 0.5; y >= Leg - 6; y -= 0.5) path.Add(new Vec3(-2 * r, y, Math.PI));
        return path;
    }

    /// <summary>The crop: everything below y = <paramref name="edge"/>, with a tongue from it up to
    /// <paramref name="tongueTop"/> between x = <paramref name="tongueFrom"/> and <paramref name="tongueTo"/>.</summary>
    private static List<Vec2> Crop(double edge, double tongueFrom = double.NaN, double tongueTo = double.NaN, double tongueTop = double.NaN)
    {
        var ring = new List<Vec2> { new(-50, -100), new(50, -100), new(50, edge) };
        if (!double.IsNaN(tongueTop))
        {
            ring.Add(new Vec2(tongueTo, edge));
            ring.Add(new Vec2(tongueTo, tongueTop));
            ring.Add(new Vec2(tongueFrom, tongueTop));
            ring.Add(new Vec2(tongueFrom, edge));
        }
        ring.Add(new Vec2(-50, edge));
        return ring;
    }

    private static ToolGeometry RearBoom(double offset = 0) => new(ToolMount.RearFixed, 8.0, offset, -1.5, 0, 0, 0);

    [Test]
    public void An_implement_offset_to_one_side_is_straight_on_its_own_line_of_the_next_pass([Values(-1.0, 1.0)] double offset)
    {
        // Sourcery read the offset as the other way round on the next pass. The swept path puts it to the right of
        // the way the implement is driven, so driven back the other way it is on the other side of the pass.
        var path = UTurn();
        var swept = ImplementSweptPath.Compute(path, RearBoom(offset));
        Assert.That(swept.ToolCenter[0].Easting, Is.EqualTo(offset).Within(1e-6), "going north, to the east by its offset");
        Assert.That(swept.ToolCenter[^1].Easting, Is.EqualTo(-NextOffset - offset).Within(1e-6), "coming back south, to the west");

        var result = CropEdgeRoom.Measure(path, RearBoom(offset), Crop(edge: -30), NextOffset, straight: 3);
        var centred = CropEdgeRoom.Measure(path, RearBoom(), Crop(edge: -30), NextOffset, straight: 3);
        TestContext.Out.WriteLine($"offset {offset}: turning {result.TurnRoom:F2}, onto the pass {result.EnterRoom:F2}; centred {centred.TurnRoom:F2}, {centred.EnterRoom:F2}");
        Assert.That(result.Settled, Is.True, "straight on the next pass");
        Assert.That(result.Room, Is.GreaterThan(20));
        Assert.That(result.EnterRoom, Is.EqualTo(centred.EnterRoom).Within(0.6), "the same turn, beside it by the offset");
    }

    [Test]
    public void A_narrow_tongue_of_crop_between_two_points_of_the_width_is_seen()
    {
        // The width is looked at every 0.5 m (x = 0, 0.5, ...); a tongue 0.1 m wide at x 0.2 to 0.3 lies between two.
        var path = UTurn();
        var plain = CropEdgeRoom.Measure(path, RearBoom(), Crop(edge: -30), NextOffset, straight: 3);
        var below = CropEdgeRoom.Measure(path, RearBoom(), Crop(-30, 0.2, 0.3, tongueTop: 6), NextOffset, straight: 3);
        var into = CropEdgeRoom.Measure(path, RearBoom(), Crop(-30, 0.2, 0.3, tongueTop: 12), NextOffset, straight: 3);
        TestContext.Out.WriteLine($"no tongue: turning {plain.TurnRoom:F2}; tongue to y 6: {below.TurnRoom:F2}; tongue to y 12: {into.TurnRoom:F2}");
        Assert.That(plain.TurnRoom, Is.GreaterThan(30), "the crop's edge far below");
        Assert.That(below.TurnRoom, Is.LessThan(3.5), "the tongue's top, 2.5 m below the boom where it starts to turn");
        Assert.That(below.TurnRoom, Is.GreaterThan(2.0));
        Assert.That(into.TurnRoom, Is.LessThan(0), "the boom turning over the tongue");
    }

    [Test]
    public void Crop_the_width_sweeps_over_between_two_positions_of_the_path_is_seen()
    {
        // Sourcery on fork #466: only the widths at the path's own points were looked at, and a turn's points can be
        // far apart. Here the arc has a point every 45° (3.1 m): the boom's right end goes from (4, 8.5) to (2.7, 14.6)
        // between the first two, over a thin strip of crop at y = 11 from x = 2 east that neither width is over (the
        // first is 2.5 m below it, the second crosses y = 11 at x = -0.9).
        var strip = new List<Vec2>
        {
            new(-50, -100), new(50, -100), new(50, 11.05), new(2, 11.05), new(2, 10.95), new(49.9, 10.95),
            new(49.9, -30), new(-50, -30),
        };
        foreach (int steps in new[] { 40, 4 })
        {
            var plain = CropEdgeRoom.Measure(UTurn(arcSteps: steps), RearBoom(), Crop(edge: -30), NextOffset, straight: 3);
            var over = CropEdgeRoom.Measure(UTurn(arcSteps: steps), RearBoom(), strip, NextOffset, straight: 3);
            TestContext.Out.WriteLine($"arc in {steps} steps: no strip {plain.TurnRoom:F2}, the strip {over.TurnRoom:F2}");
            Assert.That(plain.TurnRoom, Is.GreaterThan(30), $"{steps} steps: the crop's edge far below");
            Assert.That(over.TurnRoom, Is.LessThan(0), $"{steps} steps: the boom's end sweeps over the strip");
        }
    }

    [Test]
    public void A_long_trailed_implement_is_followed_until_it_is_straight()
    {
        // Sourcery on fork #431: 40 m along the next pass was too short for an implement far behind its pin. A big
        // trailed sprayer, its wheels 12 m behind the pin, turned onto the pass 16 m over (8 m turns): with 40 m it
        // was never straight (nor at 10 m behind the pin), and no turn of it was moved. 60 m now.
        var longTrailer = new ToolGeometry(ToolMount.Trailing, 6.0, 0, -1.5, 12.0, 0, 0);
        Assert.That(CropEdgeRoom.TailFor(longTrailer), Is.EqualTo(60).Within(1e-9));
        Assert.That(CropEdgeRoom.TailFor(new ToolGeometry(ToolMount.Trailing, 3.0, 0, -1.54, 4.15, -1.6, 0)),
            Is.EqualTo(CropEdgeRoom.TailLength), "a drill: 40 m");
        Assert.That(CropEdgeRoom.TailFor(new ToolGeometry(ToolMount.TBT, 6.0, 0, -1.2, 6.0, 0, 6.0)), Is.EqualTo(60).Within(1e-9),
            "a TBT tool: the tank's length and the tool's");
        Assert.That(CropEdgeRoom.TailFor(RearBoom()), Is.EqualTo(CropEdgeRoom.TailLength));

        var result = CropEdgeRoom.Measure(UTurn(2 * R), longTrailer, Crop(edge: -60), 4 * R, straight: 3);
        TestContext.Out.WriteLine($"12 m behind its pin: settled {result.Settled}, turning {result.TurnRoom:F2}, onto the pass {result.EnterRoom:F2}");
        Assert.That(result.Settled, Is.True);
        Assert.That(result.Room, Is.GreaterThan(10));
    }

    [Test]
    public void The_ground_the_width_sweeps_on_the_outside_of_a_turn_between_two_points_is_looked_at()
    {
        // Sourcery on fork #514: the sweep from one position of the implement to the next was the four sided
        // figure of its two widths, its ends taken to move on straight lines. Turning, they move on arcs: an 8 m
        // implement turned 45° about a centre 6 m from its middle has its outer end 0.76 m outside that line half
        // way, and a tongue of crop there, swept by the implement, was not seen.
        var swept = new ImplementSweptPathResult();
        void At(double degreesRound)
        {
            double a = degreesRound * Math.PI / 180.0, h = -a;   // turning left about (-6, 0) from heading north
            double ce = -6 + 6 * Math.Cos(a), cn = 6 * Math.Sin(a);
            swept.ToolCenter.Add(new Vec3(ce, cn, h));
            swept.LeftEdge.Add(new Vec3(ce - 4 * Math.Cos(h), cn + 4 * Math.Sin(h), h));
            swept.RightEdge.Add(new Vec3(ce + 4 * Math.Cos(h), cn - 4 * Math.Sin(h), h));
        }
        At(0);
        At(45);
        // The crop behind, with a tongue reaching in from the east to x = 3 at y = 3.5 to 3.7: between the straight
        // line of the outer end, at x = 2.5 there, and its arc, at x = 3.3 to 3.4.
        var crop = new List<Vec2>
        {
            new(-30, -60), new(30, -60), new(30, 3.7), new(3.0, 3.7), new(3.0, 3.5), new(25, 3.5), new(25, -5), new(-30, -5),
        };
        var edges = new List<(Vec2 A, Vec2 B)>();
        for (int i = 0; i < crop.Count; i++) edges.Add((crop[i], crop[(i + 1) % crop.Count]));

        double room = CropEdgeRoom.SweepBetween(swept, 0, edges, ue: 0, un: 1, quad: new Vec3[4]);

        Assert.That(room, Is.LessThan(0), "the outer end sweeps over the tongue");
    }
}
