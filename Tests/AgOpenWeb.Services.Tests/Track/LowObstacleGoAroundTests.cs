// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Track;

namespace AgOpenWeb.Services.Tests.Track;

/// <summary>
/// A low Go around obstacle (a ditch) the implement passes over (its tool profile says so, a mounted tool only):
/// the pass keeps the tractor's room from it alone, half its track, 0.3 m, how far its wheels leave the line on a bend
/// and the margin, where any other obstacle keeps half the implement and the margin. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class LowObstacleGoAroundTests
{
    private const double KeepOut = 7.0;    // a 12 m boom and 1 m margin
    private const double LowKeepOut = 3.0; // the tractor's room
    private const double Radius = 8.0;

    private static readonly ObstacleDetour Detour = new(new PolygonOffsetService());

    private static BoundaryPolygon Rect(double x0, double y0, double x1, double y1, ObstacleLevel level = ObstacleLevel.Hard)
    {
        var poly = new BoundaryPolygon { AtObstacle = ObstacleAction.GoRound };
        foreach (var (e, n) in new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) }) poly.Points.Add(new BoundaryPoint(e, n, 0));
        poly.UpdateBounds();
        poly.Level = level;
        return poly;
    }

    private static Boundary Field(params BoundaryPolygon[] obstacles)
    {
        var b = new Boundary { OuterBoundary = Rect(-100, -100, 100, 300) };
        b.InnerBoundaries.AddRange(obstacles);
        return b;
    }

    // A pass running north along easting 0.
    private static readonly List<Vec3> North = new() { new Vec3(0, 0, 0), new Vec3(0, 200, 0) };

    // A ditch 2 m wide across the pass, 1 m each side of it.
    private static BoundaryPolygon Ditch(ObstacleLevel level) => Rect(-1, 95, 1, 105, level);

    private static double MostOff(ObstacleDetour.Bend? bend) => bend == null ? 0 : bend.Points.Max(p => Math.Abs(p.Easting));

    [Test]
    public void A_low_obstacle_keeps_the_low_keep_out_and_a_hard_one_the_implement_s()
    {
        var low = Detour.Compute(North, Field(Ditch(ObstacleLevel.Low)), KeepOut, Radius, margin: 1, lowKeepOut: LowKeepOut);
        var hard = Detour.Compute(North, Field(Ditch(ObstacleLevel.Hard)), KeepOut, Radius, margin: 1, lowKeepOut: LowKeepOut);

        Assert.Multiple(() =>
        {
            Assert.That(MostOff(low), Is.EqualTo(1 + LowKeepOut).Within(0.1), "the ditch's edge and the tractor's room");
            Assert.That(MostOff(hard), Is.EqualTo(1 + KeepOut).Within(0.1), "the edge and half the boom and the margin");
        });
    }

    [Test]
    public void Without_a_low_keep_out_a_low_obstacle_keeps_what_every_other_one_does()
    {
        // The implement keeps out of low obstacles (its profile, or a trailed tool): NaN, the default.
        var low = Detour.Compute(North, Field(Ditch(ObstacleLevel.Low)), KeepOut, Radius, margin: 1);
        Assert.That(MostOff(low), Is.EqualTo(1 + KeepOut).Within(0.1));
    }

    [Test]
    public void A_low_keep_out_is_never_more_than_the_keep_out()
    {
        var low = Detour.Compute(North, Field(Ditch(ObstacleLevel.Low)), KeepOut, Radius, margin: 1, lowKeepOut: 20);
        Assert.That(MostOff(low), Is.EqualTo(1 + KeepOut).Within(0.1));
    }

    [Test]
    public void The_bend_is_made_again_when_the_low_keep_out_changes()
    {
        var track = new Models.Track.Track { Name = "AB", Points = North, Type = Models.Track.TrackType.ABLine };
        var field = Field(Ditch(ObstacleLevel.Low));
        var detour = new ObstacleDetour(new PolygonOffsetService());
        var keepsOut = detour.For(track, 0, North, field, KeepOut, Radius, 1);
        var passesOver = detour.For(track, 0, North, field, KeepOut, Radius, 1, lowKeepOut: LowKeepOut);
        Assert.That(MostOff(passesOver), Is.LessThan(MostOff(keepsOut) - 3), "not the cached bend");
        Assert.That(detour.For(track, 0, North, field, KeepOut, Radius, 1), Is.SameAs(keepsOut), "and back, from the cache");
    }

    [Test]
    public void The_bend_is_made_again_when_an_obstacle_is_made_low()
    {
        var track = new Models.Track.Track { Name = "AB", Points = North, Type = Models.Track.TrackType.ABLine };
        var ditch = Ditch(ObstacleLevel.Hard);
        var field = Field(ditch);
        var detour = new ObstacleDetour(new PolygonOffsetService());
        double hard = MostOff(detour.For(track, 0, North, field, KeepOut, Radius, 1, lowKeepOut: LowKeepOut));
        ditch.Level = ObstacleLevel.Low;
        double low = MostOff(detour.For(track, 0, North, field, KeepOut, Radius, 1, lowKeepOut: LowKeepOut));
        Assert.That(low, Is.LessThan(hard - 3));
    }

    private static GoAroundPasses Passes(Action<ConfigurationStore> set)
    {
        var c = new ConfigurationStore();
        c.Tool.Width = 12;
        c.Tool.Offset = 0;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, 1200);
        c.Vehicle.TrackWidth = 1.8;
        c.Vehicle.Wheelbase = 2.5;
        c.Guidance.GoAroundRadius = 6;
        c.Guidance.GoAroundMargin = 1;
        set(c);
        return new GoAroundPasses(c, new PolygonOffsetService());
    }

    [Test]
    public void The_low_keep_out_is_none_unless_the_implement_passes_over_low_obstacles()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Passes(c => { c.Tool.IsToolRearFixed = true; }).LowKeepOut, Is.NaN, "the profile keeps out");
            Assert.That(Passes(c =>
            {
                c.Tool.IsToolRearFixed = false; c.Tool.IsToolTrailing = true; c.Tool.PassesOverLowObstacles = true;
            }).LowKeepOut, Is.NaN, "a trailed tool never passes over");
        });
    }

    [Test]
    public void Behind_the_tractor_the_low_keep_out_is_its_track_its_front_wheels_on_a_bend_and_the_margin()
    {
        var p = Passes(c => { c.Tool.IsToolRearFixed = true; c.Tool.PassesOverLowObstacles = true; });
        double frontWheels = Math.Sqrt(36 + 2.5 * 2.5) - 6; // 0.5 m outside a 6 m bend
        Assert.That(p.TractorOffLineOnBend, Is.EqualTo(frontWheels).Within(1e-9));
        Assert.That(p.LowKeepOut, Is.EqualTo(0.9 + 0.3 + frontWheels + 1).Within(1e-9));
        Assert.That(p.LowKeepOut, Is.LessThan(p.KeepOut - 3), "half the 12 m boom and the margin: 7 m");
    }

    [Test]
    public void For_a_front_implement_the_low_keep_out_holds_the_pivot_inside_the_implement_s_bend()
    {
        // A front boom 4.5 m ahead: the line is the boom's and the pivot runs inside a bend of R by R - sqrt(R² - h²).
        var p = Passes(c =>
        {
            c.Tool.IsToolRearFixed = false; c.Tool.IsToolFrontFixed = true; c.Tool.PassesOverLowObstacles = true;
            c.Vehicle.FrontHitchLength = 4.5; c.Tool.WorkingPointFromHitch = 0;
        });
        double r = p.Radius;
        Assert.That(p.TractorOffLineOnBend, Is.EqualTo(r - Math.Sqrt(r * r - 4.5 * 4.5)).Within(1e-9));
        Assert.That(p.LowKeepOut, Is.EqualTo(0.9 + 0.3 + p.TractorOffLineOnBend + 1).Within(1e-9));
    }
}
