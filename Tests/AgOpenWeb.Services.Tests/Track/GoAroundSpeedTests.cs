// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Track;

namespace AgOpenWeb.Services.Tests.Track;

/// <summary>
/// <see cref="GoAroundSpeed"/>, the model of the app's own Pure Pursuit driving a Go around bend,
/// and <see cref="GoAroundSpeedWarning"/>, which tells the operator to slow down before one.
/// One hard tree 3 m across on the pass through E 0, an 8 m implement, a 5 m Curve radius. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class GoAroundSpeedTests
{
    private static readonly GoAroundSpeed.Follower Steering = new(Wheelbase: 3, MaxSteerDeg: 35, Hold: 3, Mult: 1.5, MinLookAhead: 2);
    // Steer Response 4: at 12 km/h it cuts this bend by more than the 0.39 m margin less its reserve.
    private static readonly GoAroundSpeed.Follower Steering4 = Steering with { Hold = 4 };

    // The pass bent round the tree, as the pipeline gets it.
    private static (ObstacleDetour.Bend Bend, Models.Track.Track Track, double Margin) Bend(double margin = 0.3, double radius = 5)
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 3;
        c.Vehicle.MaxSteerAngle = 35;
        c.Tool.Width = 8;
        c.Tool.Offset = 0;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, 800);
        c.Guidance.GoAroundRadius = radius;
        c.Guidance.GoAroundMargin = margin;
        var field = GoAroundSpeedRigTests.OneTree(0, 1.5);
        var track = Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0));
        var passes = new GoAroundPasses(c, new PolygonOffsetService());
        var bend = passes.For(track, 0, track.Points, field.Boundary);
        Assert.That(bend, Is.Not.Null);
        Assert.That(bend!.GoneRound, Is.EqualTo(new[] { 0 }), "the pass goes round the tree");
        return (bend, track, passes.SafetyMargin);
    }

    // The bend's stretch of line round the tree: the points within its reach.
    private static (int From, int To) Stretch(ObstacleDetour.Bend bend)
    {
        var r = bend.Rounds[0];
        int from = -1, to = -1;
        for (int i = 0; i < bend.Points.Count; i++)
            if (ObstacleDetour.DistanceToRing(r.Fence, bend.Points[i].Easting, bend.Points[i].Northing) <= r.Reach)
            {
                if (from < 0) from = i;
                to = i;
            }
        return (from, to);
    }

    private static double CutAt(ObstacleDetour.Bend bend, double kmh, GoAroundSpeed.Follower f, bool forward = true)
    {
        var (from, to) = Stretch(bend);
        return GoAroundSpeed.Cut(bend.Points, GoAroundSpeed.Stations(bend.Points), from, to, bend.Rounds[0].Fence, forward, kmh, f);
    }

    [Test]
    public void The_cut_grows_with_the_speed_and_the_look_ahead()
    {
        var (bend, _, _) = Bend();
        double at4 = CutAt(bend, 4, Steering), at8 = CutAt(bend, 8, Steering), at12 = CutAt(bend, 12, Steering);
        TestContext.Out.WriteLine($"cut 4 km/h {at4:F3} m, 8 km/h {at8:F3} m, 12 km/h {at12:F3} m");
        Assert.That(at8, Is.GreaterThan(at4 + 0.02));
        Assert.That(at12, Is.GreaterThan(at8 + 0.02));
        Assert.That(CutAt(bend, 8, Steering with { Hold = 4 }), Is.GreaterThan(at8 + 0.05), "Steer Response 4 cuts more than 3");
        // Driven the other way the bend is the same shape: about the same cut.
        Assert.That(CutAt(bend, 8, Steering, forward: false), Is.EqualTo(at8).Within(0.05));
    }

    [Test]
    public void A_straight_line_beside_an_obstacle_is_not_cut()
    {
        var line = Enumerable.Range(0, 401).Select(i => new Vec3(0, -100 + i * 0.5, 0)).ToList();
        // A ring 1 m east of the line.
        var ring = Enumerable.Range(0, 24).Select(i => 2 * Math.PI * i / 24)
            .Select(a => new Vec2(3 + 2 * Math.Cos(a), 2 * Math.Sin(a))).ToList();
        double cut = GoAroundSpeed.Cut(line, GoAroundSpeed.Stations(line), 180, 220, ring, true, 12, Steering);
        Assert.That(cut, Is.LessThanOrEqualTo(-0.9), "the tractor stays on the line, 1 m from the ring");
    }

    [Test]
    public void The_safe_speed_is_the_fastest_whole_km_h_within_what_is_allowed()
    {
        Func<double, double> cut = kmh => 0.02 * kmh; // 0.02 m per km/h
        Assert.That(GoAroundSpeed.SafeKmh(cut, 0.2, 14.5), Is.EqualTo(10));
        Assert.That(GoAroundSpeed.SafeKmh(cut, 0.2, 9.2), Is.EqualTo(9));
        Assert.That(GoAroundSpeed.SafeKmh(cut, 0.01, 14.5), Is.EqualTo(0), "none from 2 km/h");
        Assert.That(GoAroundSpeed.Allowed(0.3), Is.EqualTo(0.2).Within(1e-9), "the margin less 10 cm");
        Assert.That(GoAroundSpeed.Allowed(0.1), Is.EqualTo(GoAroundSpeed.MinAllowed));
    }

    [Test]
    public void The_look_ahead_is_the_pipelines_on_the_line()
    {
        // speed × 0.05 × mult × hold + hold, never under the least: 3 m standing, 5.25 m at 10 km/h.
        Assert.That(Steering.LookAhead(0), Is.EqualTo(3).Within(1e-9));
        Assert.That(Steering.LookAhead(10), Is.EqualTo(5.25).Within(1e-9));
        Assert.That((Steering with { Hold = 1 }).LookAhead(0), Is.EqualTo(2).Within(1e-9));
    }

    [Test]
    public void Off_the_line_the_look_ahead_is_the_pipelines_with_its_acquire_factor()
    {
        // The pipeline steers by the look-ahead of last cycle's distance off the line (GoalLookAheadDistance.Of): the
        // hold on the line, the hold times the acquire factor from 0.4 m off, blended between (Sourcery on fork #321).
        // A factor under 1 would shorten it and tell a faster speed: the model keeps the hold there, the safe side.
        foreach (double acquire in new[] { 0.5, 0.9, 1.0, 1.5, 3.0 })
            foreach (double kmh in new[] { 0.0, 6, 12 })
                foreach (double xte in new[] { 0.0, 0.05, 0.1, 0.2, 0.35, 0.4, 1.0, -0.3 })
                    Assert.That((Steering4 with { AcquireFactor = acquire }).LookAhead(kmh, xte),
                        Is.EqualTo(GoalLookAheadDistance.Of(4, Math.Max(1, acquire), 1.5, 2, kmh, xte)).Within(1e-9),
                        $"acquire {acquire}, {kmh} km/h, {xte} m off");
    }

    [Test]
    public void A_longer_look_ahead_off_the_line_cuts_the_bend_more()
    {
        // The model drives the bend with the look-ahead the pipeline would take at each step: once the tractor is off
        // the line in the bend, an acquire factor over 1 lengthens it and the bend is cut more. One under 1 would cut it
        // less, and is left out: the warning never tells a faster speed for it.
        var (bend, _, _) = Bend();
        double one = CutAt(bend, 10, Steering4);
        double longer = CutAt(bend, 10, Steering4 with { AcquireFactor = 2 });
        double shorter = CutAt(bend, 10, Steering4 with { AcquireFactor = 0.5 });
        TestContext.Out.WriteLine($"cut at 10 km/h: acquire 1 {one:F3} m, 2 {longer:F3} m, 0.5 {shorter:F3} m");
        Assert.That(longer, Is.GreaterThan(one + 0.01), "acquire factor 2");
        Assert.That(shorter, Is.EqualTo(one).Within(1e-9), "acquire factor 0.5: as 1");
    }

    [Test]
    public void The_safe_speed_is_looked_for_from_a_tractors_speed_at_most()
    {
        // A speed no tractor drives (a receiver's glitch, a sentence made up on the network) is looked at from
        // FastestKmh down, one model run a km/h (Sourcery on fork #321).
        int runs = 0;
        Func<double, double> cut = kmh => { runs++; return 1.0; }; // too much at every speed
        Assert.That(GoAroundSpeed.SafeKmh(cut, 0.2, 1e9), Is.EqualTo(0));
        Assert.That(runs, Is.LessThanOrEqualTo(GoAroundSpeed.FastestKmh), "never more runs than the fastest speed");
        runs = 0;
        Assert.That(GoAroundSpeed.SafeKmh(cut, 0.2, double.NaN), Is.EqualTo(0));
        Assert.That(GoAroundSpeed.SafeKmh(cut, 0.2, double.PositiveInfinity), Is.EqualTo(0));
        Assert.That(runs, Is.EqualTo(0), "no speed: nothing driven");
        Assert.That(GoAroundSpeed.SafeKmh(kmh => 0.02 * kmh, 0.2, 500), Is.EqualTo(10), "the answer below it is the same");
    }

    [Test]
    public void On_a_lap_the_place_along_it_goes_on_across_the_seam()
    {
        // A square lap 100 m a side, its last point its first. The tractor walked along it from the last segment
        // and past the seam is on the first segment, a few metres along it, not at the lap's whole length (Sourcery
        // on fork #321: the walk stopped at the end, and every bend after the seam read as passed).
        var corners = new[] { new Vec3(0, 0, 0), new Vec3(0, 100, 0), new Vec3(100, 100, 0), new Vec3(100, 0, 0) };
        var lap = new List<Vec3>();
        for (int c = 0; c < 4; c++)
        {
            var a = corners[c];
            var b = corners[(c + 1) % 4];
            for (int i = 0; i < 20; i++) lap.Add(new Vec3(a.Easting + (b.Easting - a.Easting) * i / 20.0, a.Northing + (b.Northing - a.Northing) * i / 20.0, 0));
        }
        lap.Add(lap[0]);
        var stations = GoAroundSpeed.Stations(lap);
        Assert.That(GoAroundSpeed.IsClosed(lap), Is.True);

        int seg = GoAroundSpeed.NearestSegment(lap, 3, 0.2);
        Assert.That(seg, Is.EqualTo(lap.Count - 2), "on the last segment, coming west along the south side");
        double s = 0;
        for (double n = 0.1; n <= 8; n += 0.3) (s, _) = GoAroundSpeed.Locate(lap, stations, ref seg, 0.1, n); // north up the west side
        Assert.That(seg, Is.LessThan(3), "on the lap's first segments");
        Assert.That(s, Is.InRange(7, 9), "the station after the seam");

        // Back across the seam the other way, and an open line is walked as before.
        for (double e = 0.5; e <= 4.5; e += 0.3) (s, _) = GoAroundSpeed.Locate(lap, stations, ref seg, e, 0.1);
        Assert.That(seg, Is.EqualTo(lap.Count - 2), "back on the last segment");
        Assert.That(s, Is.InRange(stations[^1] - 7, stations[^1]));
        var open = lap.Take(lap.Count - 1).ToList();
        Assert.That(GoAroundSpeed.IsClosed(open), Is.False);
        int openSeg = open.Count - 2;
        GoAroundSpeed.Locate(open, GoAroundSpeed.Stations(open), ref openSeg, 0.1, 5);
        Assert.That(openSeg, Is.EqualTo(open.Count - 2), "an open line's walk stops at its end");
    }

    // ── the warning ────────────────────────────────────────────────────────────────────────

    // Drives the warning along the bent pass north at kmh from N -150 to N 60, a step every 0.1 s;
    // returns each warning with the tractor's northing then.
    private static List<(GoAroundSpeedWarning.Warning W, double N)> Approach(GoAroundSpeedWarning warning,
        ObstacleDetour.Bend bend, Models.Track.Track track, double margin, double kmh, double from = -150, double to = 60,
        bool north = true)
    {
        var told = new List<(GoAroundSpeedWarning.Warning, double)>();
        double step = kmh / 3.6 * 0.1;
        for (double n = from; north ? n <= to : n >= to; n += north ? step : -step)
        {
            var p = bend.Points.MinBy(v => Math.Abs(v.Northing - n));
            if (warning.Check(track, 0, bend, bend.Points, p.Easting, n, north ? 0 : Math.PI, kmh, Steering4, margin) is { } w)
                told.Add((w, n));
        }
        return told;
    }

    [Test]
    public void Told_once_a_few_seconds_before_the_bend_and_again_the_next_time()
    {
        var (bend, track, margin) = Bend();
        var (from, _) = Stretch(bend);
        double bendStart = bend.Points[from].Northing;
        var warning = new GoAroundSpeedWarning();

        var told = Approach(warning, bend, track, margin, 12);
        Assert.That(told, Has.Count.EqualTo(1), "once");
        var (w, n) = told[0];
        Assert.That(w.Inner, Is.EqualTo(0));
        Assert.That(w.SafeKmh, Is.InRange(2, 11));
        Assert.That(w.Notice, Is.EqualTo($"Slow down to {w.SafeKmh} km/h for the bend round Inner 1"));
        Assert.That(w.Cut, Is.GreaterThan(w.Allowed));
        Assert.That(w.CutAtSafe, Is.LessThanOrEqualTo(w.Allowed));
        Assert.That(bendStart - n, Is.InRange(GoAroundSpeedWarning.LeadSeconds * 12 / 3.6 - 1, GoAroundSpeedWarning.LeadSeconds * 12 / 3.6 + 0.5),
            "told the lead's seconds before the bend starts");
        Assert.That(w.LogLine, Does.StartWith("Bend round Inner 1 ").And.Contain("km/h cuts it by"));

        // Back south past it on the same pass, then north again: told each time it is come to.
        Assert.That(Approach(warning, bend, track, margin, 12, 60, -150, north: false), Has.Count.EqualTo(1), "the other way");
        Assert.That(Approach(warning, bend, track, margin, 12), Has.Count.EqualTo(1), "the next time north");
    }

    [Test]
    public void A_bend_told_and_forgotten_is_told_again_before_it()
    {
        // AutoSteer off and on again before the bend: the step forgets what was told in every cycle with AutoSteer
        // off (GuidanceStep.TakeSlowDownNotice), and the bend is told again (Sourcery on fork #508).
        var (bend, track, margin) = Bend();
        var (from, _) = Stretch(bend);
        double toldAt = bend.Points[from].Northing - GoAroundSpeedWarning.LeadSeconds * 12 / 3.6;
        var warning = new GoAroundSpeedWarning();
        Assert.That(Approach(warning, bend, track, margin, 12, -150, toldAt + 3), Has.Count.EqualTo(1), "told");
        Assert.That(Approach(warning, bend, track, margin, 12, toldAt + 3, toldAt + 6), Is.Empty, "once");
        warning.ForgetTold();
        Assert.That(Approach(warning, bend, track, margin, 12, toldAt + 6, toldAt + 9), Has.Count.EqualTo(1), "told again");
    }

    [Test]
    public void Told_coming_to_it_and_passed_the_other_way_it_is_told_again()
    {
        // Told coming north, turned round before the bend and driven south away from it (past it that way), then north
        // again: told again. Only the way driven was forgotten, and the second time north said nothing (Sourcery on
        // fork #321).
        var (bend, track, margin) = Bend();
        var (from, _) = Stretch(bend);
        double toldAt = bend.Points[from].Northing - GoAroundSpeedWarning.LeadSeconds * 12 / 3.6;
        var warning = new GoAroundSpeedWarning();
        Assert.That(Approach(warning, bend, track, margin, 12, -150, toldAt + 3), Has.Count.EqualTo(1), "told");
        Assert.That(Approach(warning, bend, track, margin, 12, toldAt + 3, toldAt - 30, north: false), Is.Empty, "south");
        Assert.That(Approach(warning, bend, track, margin, 12, toldAt - 30, 60), Has.Count.EqualTo(1), "north again");
    }

    [Test]
    public void Not_told_within_the_tolerance_over_the_safe_speed()
    {
        // 0.4 km/h over the fastest whole km/h that keeps inside the margin: within the tolerance, nothing told. The
        // search started below the speed less the tolerance and found the next km/h down, and told that (Sourcery on
        // fork #321).
        var (bend, track, margin) = Bend();
        var w = Approach(new GoAroundSpeedWarning(), bend, track, margin, 12).Single().W;
        var told = Approach(new GoAroundSpeedWarning(), bend, track, margin, w.SafeKmh + 0.4);
        Assert.That(told, Is.Empty, $"{w.SafeKmh + 0.4} km/h");
    }

    [Test]
    public void Not_told_at_the_safe_speed_nor_with_room_to_spare()
    {
        var (bend, track, margin) = Bend();
        var w = Approach(new GoAroundSpeedWarning(), bend, track, margin, 12).Single().W;
        Assert.That(Approach(new GoAroundSpeedWarning(), bend, track, margin, w.SafeKmh), Is.Empty, $"{w.SafeKmh} km/h");
        Assert.That(Approach(new GoAroundSpeedWarning(), bend, track, margin, w.SafeKmh + GoAroundSpeedWarning.ToleranceKmh), Is.Empty,
            "within the tolerance");

        var (wide, wideTrack, wideMargin) = Bend(margin: 1.0);
        Assert.That(Approach(new GoAroundSpeedWarning(), wide, wideTrack, wideMargin, 12), Is.Empty, "a 1 m margin at 12 km/h");
    }

    [Test]
    public void Too_tight_even_slowly_says_so()
    {
        var w = new GoAroundSpeedWarning.Warning(2, 20, 9, 0.4, 0.2, 0, 0);
        Assert.That(w.Notice, Is.EqualTo(
            "Slow right down for the bend round Inner 3: the steering cuts it by more than the Safety margin even slowly (raise the margin)"));
        Assert.That(w.LogLine, Does.EndWith("no speed from 2 km/h keeps inside it"));
    }

    [Test]
    public void Each_speed_is_worked_out_once_for_the_line()
    {
        // The cycle at 10 Hz asks again and again: the model runs once per speed (half km/h) and way. Counted, through
        // the bend and past it, each time told again (Sourcery on fork #321: timed over the approach alone, before the
        // bend, a warning that kept no cut passed).
        var (bend, track, margin) = Bend();
        var warning = new GoAroundSpeedWarning();
        Assert.That(Approach(warning, bend, track, margin, 12), Has.Count.EqualTo(1));
        int runs = warning.ModelRuns;
        Assert.That(runs, Is.GreaterThan(1), "the speed and the slower ones looked at");
        for (int k = 0; k < 5; k++)
            Assert.That(Approach(warning, bend, track, margin, 12), Has.Count.EqualTo(1), "told again each time");
        Assert.That(warning.ModelRuns, Is.EqualTo(runs), "no speed driven in the model again");
        Approach(warning, bend, track, margin, 9);
        Assert.That(warning.ModelRuns, Is.LessThanOrEqualTo(runs + 1), "a slower speed already looked at is kept too");
    }
}
