// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Track;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.Track;

/// <summary>
/// Every planted pass has its own line, where the implement really ran on it, whatever the pass beside it did. T's
/// field (23 Dec 2026, a 16 row planter): the pass he was on was given a line in the shape of the one to his left.
/// </summary>
[TestFixture]
public class SureTrackOwnPassLineTests
{
    private const double Spacing = 0.762;
    private const int Rows = 16;
    private const double Width = Rows * Spacing;

    /// <summary>The middle of a pass, N along it.</summary>
    private delegate double Middle(double northing);

    private static double SShape(double n) => 1.6 * Math.Sin(n / 18.0) + 0.5 * Math.Sin(n / 7.0);
    private static double Smooth(double n) => Width - 0.6 + 0.0004 * (n - 60) * (n - 60);

    /// <summary>The rows of a pass as the recorder leaves them: a point every 0.75 m, thinned to 2 cm.</summary>
    private static List<TrackModel> Plant(string set, int pass, Middle middle, double from, double to,
        Func<int, double, bool>? on = null, bool south = false, int rows = Rows, int rowsInPass = Rows, Func<int, double>? place = null)
    {
        var made = new List<TrackModel>();
        for (int r = 0; r < rows; r++)
        {
            double across = place?.Invoke(r) ?? (r - (rows - 1) / 2.0) * Spacing;
            var run = new List<Vec3>();
            for (int i = 0; i <= (int)((to - from) / 0.75); i++)
            {
                double n = south ? to - i * 0.75 : from + i * 0.75;
                double slope = (middle(n + 0.01) - middle(n - 0.01)) / 0.02;
                double e = slope, no = 1, len = Math.Sqrt(e * e + no * no);
                if (south) { e = -e; no = -no; }
                var p = new Vec3(middle(n) + across * no / len, n - across * e / len, Math.Atan2(e, no));
                if (on == null || on(r, n)) run.Add(p);
                else Finish();
            }
            Finish();

            void Finish()
            {
                if (run.Count > 6)
                    made.Add(TrackModel.FromRow($"P{pass} R{r + 1}", SureTrackRecorderService.SimplifyDouglasPeucker(run, 0.02),
                        new RowMetadata(set, set, Spacing, pass, r, rowsInPass)));
                run = new List<Vec3>();
            }
        }
        return made;
    }

    private static ConfigurationStore Tool(int rows, SureTrackAlignmentMode align = SureTrackAlignmentMode.OnRow, bool avoidGuess = false)
    {
        var store = new ConfigurationStore { NumSections = rows };
        for (int i = 0; i < rows; i++) store.Tool.SetSectionWidth(i, Spacing * 100.0);
        store.Tool.SureTrackAlignmentMode = (int)align;
        store.Tool.SureTrackAvoidGuessRows = avoidGuess;
        return store;
    }

    private static TrackModel? Nearest(SureTrackGuidanceService svc, List<TrackModel> field, double e, double n) =>
        svc.FindNearestPass(field, new Vec2(e, n), 0, 20, 45)?.Track;

    /// <summary>The most a line is from the middle of a pass, between two places along it.</summary>
    private static double MostOff(TrackModel line, Middle middle, double from, double to)
    {
        double most = 0;
        for (int i = 0; i < line.Points.Count - 1; i++)
            for (int k = 0; k <= 10; k++)
            {
                double t = k / 10.0;
                double e = line.Points[i].Easting + t * (line.Points[i + 1].Easting - line.Points[i].Easting);
                double n = line.Points[i].Northing + t * (line.Points[i + 1].Northing - line.Points[i].Northing);
                if (n < from || n > to) continue;
                double near = double.MaxValue;
                for (double m = n - 6; m <= n + 6; m += 0.05)
                    near = Math.Min(near, Math.Sqrt((middle(m) - e) * (middle(m) - e) + (m - n) * (m - n)));
                most = Math.Max(most, near);
            }
        return most;
    }

    [TestCase(SureTrackAlignmentMode.OnRow)]
    [TestCase(SureTrackAlignmentMode.BetweenRows)]
    [TestCase(SureTrackAlignmentMode.Auto)]
    public void The_pass_the_tractor_is_on_is_its_own_path_not_a_copy_of_the_one_to_its_left(SureTrackAlignmentMode align)
    {
        // The left pass an S; the right one smoother, its first rows off where it ran over the left one's ground, and
        // going on past the end of it.
        var field = Plant("corn", 1, SShape, 0, 130);
        field.AddRange(Plant("corn", 2, Smooth, -30, 130,
            on: (r, n) => Smooth(n) + (r - 7.5) * Spacing > SShape(n) + Width / 2 || n < -4));
        var svc = new SureTrackGuidanceService(Tool(Rows, align));
        svc.Enable(field, null);

        var line = Nearest(svc, field, Smooth(70), 70);

        Assert.That(line, Is.Not.Null);
        Assert.That(MostOff(line!, Smooth, -30, 130), Is.LessThan(0.03), "the line is where the implement ran");
        Assert.That(line!.Points[0].Northing, Is.EqualTo(-30).Within(0.1));
        Assert.That(line.Points[^1].Northing, Is.EqualTo(130).Within(1.0));
        var left = Nearest(svc, field, SShape(70), 70);
        Assert.That(MostOff(left!, SShape, 0, 130), Is.LessThan(0.03), "and so is the left pass's");
        Assert.That(svc.CurrentSnapshot.Passes, Has.Count.EqualTo(2));
    }

    [TestCase(0.0)] // dead straight: thinned to its ends and a point on the way
    [TestCase(0.0005)] // and with a gentle bend in its second half
    public void A_line_runs_to_the_end_of_rows_with_long_straight_pieces(double bend)
    {
        double E(double n) => n <= 100 ? 0 : bend * (n - 100) * (n - 100);
        var field = new List<TrackModel>();
        for (int r = 0; r < Rows; r++)
        {
            double across = (r - (Rows - 1) / 2.0) * Spacing;
            var points = new[] { 0, 100, 150, 200, 300 }.Select(n => new Vec3(E(n) + across, n, 0)).ToList();
            field.Add(TrackModel.FromRow($"P1 R{r + 1}", points, new RowMetadata("corn", "corn", Spacing, 1, r, Rows)));
        }
        var svc = new SureTrackGuidanceService(Tool(Rows));
        var passes = svc.Enable(field, null).Passes;

        Assert.That(passes, Has.Count.EqualTo(1));
        Assert.That(passes[0].Track.Points.Min(p => p.Northing), Is.EqualTo(0).Within(0.5));
        // The bent rows end side by side across the field, not square to the pass: 11 degrees over half the implement.
        Assert.That(passes[0].Track.Points.Max(p => p.Northing), Is.EqualTo(300).Within(bend == 0 ? 0.5 : 1.2));
    }

    [Test]
    public void A_field_saved_before_the_rows_in_a_pass_were_kept_has_its_own_paths_too()
    {
        var field = Plant("corn", 1, SShape, 0, 130, rowsInPass: 0);
        field.AddRange(Plant("corn", 2, Smooth, 0, 130, on: (r, _) => r > 4, rowsInPass: 0));
        var svc = new SureTrackGuidanceService(Tool(Rows));
        svc.Enable(field, null);

        Assert.That(MostOff(Nearest(svc, field, Smooth(70), 70)!, Smooth, 0, 130), Is.LessThan(0.03));
    }

    [Test]
    public void A_pass_with_its_outer_rows_off_all_along_still_runs_where_the_middle_of_the_implement_ran()
    {
        var field = Plant("corn", 1, SShape, 0, 130, on: (r, _) => r is > 9);
        var svc = new SureTrackGuidanceService(Tool(Rows));
        svc.Enable(field, null);

        Assert.That(MostOff(svc.CurrentSnapshot.Passes.Single().Track, SShape, 0, 130), Is.LessThan(0.03));
    }

    [Test]
    public void Passes_driven_back_and_forth_all_run_one_way_and_each_on_its_own_path()
    {
        Middle[] middles = { n => 0.9 * Math.Sin(n / 15), n => Width + 0.7 * Math.Sin(n / 11 + 1), n => 2 * Width + 1.1 * Math.Sin(n / 21 + 2) };
        var field = new List<TrackModel>();
        for (int i = 0; i < middles.Length; i++) field.AddRange(Plant("corn", i + 1, middles[i], 0, 150, south: i % 2 == 1));
        var svc = new SureTrackGuidanceService(Tool(Rows));
        var passes = svc.Enable(field, null).Passes;

        Assert.That(passes, Has.Count.EqualTo(3));
        for (int i = 0; i < 3; i++)
        {
            Assert.That(MostOff(passes[i].Track, middles[i], 0, 150), Is.LessThan(0.03), $"pass {i + 1}");
            Assert.That(passes[i].Track.Points[0].Northing, Is.LessThan(passes[i].Track.Points[^1].Northing));
            Assert.That((passes[i].StartRowNumber, passes[i].EndRowNumber), Is.EqualTo((16 * i + 1, 16 * i + 16)));
        }
    }

    [Test]
    public void A_half_as_wide_implement_gets_two_lines_of_each_pass_in_that_passes_own_shape()
    {
        var field = Plant("corn", 1, SShape, 0, 130);
        field.AddRange(Plant("corn", 2, Smooth, 0, 130, on: (r, n) => Smooth(n) + (r - 7.5) * Spacing > SShape(n) + Width / 2, south: false));
        var svc = new SureTrackGuidanceService(Tool(8, SureTrackAlignmentMode.BetweenRows));
        var passes = svc.Enable(field, null).Passes;

        Assert.That(passes, Has.Count.EqualTo(4));
        foreach (var (pass, middle, right) in new[] { (0, (Middle)SShape, -4), (1, SShape, 4), (2, Smooth, -4), (3, Smooth, 4) })
        {
            Assert.That(MostOff(passes[pass].Track, Beside(middle, right * Spacing), 10, 120), Is.LessThan(0.04), $"line {pass + 1}");
            Assert.That(passes[pass].CoveredRowCount, Is.EqualTo(8));
        }
    }

    [Test]
    public void An_implement_twice_as_wide_takes_its_middle_from_the_passes_it_reaches_over_not_from_a_shape_beside_them()
    {
        // The rows right of the middle were off for a stretch: there the line goes on as their own pass did.
        Middle left = n => 0.3 * Math.Sin(n / 15), right = n => Width + 0.5 * Math.Sin(n / 12 + 2);
        var field = Plant("corn", 1, left, 0, 150);
        field.AddRange(Plant("corn", 2, right, 0, 150, on: (r, n) => r > 3 || n is < 50 or > 80));
        var svc = new SureTrackGuidanceService(Tool(2 * Rows, SureTrackAlignmentMode.BetweenRows));
        var pass = svc.Enable(field, null).Passes.Single();

        Assert.That(MostOff(pass.Track, n => 0.5 * (left(n) + right(n)), 5, 145), Is.LessThan(0.05));
    }

    [Test]
    public void Sections_of_different_widths_put_the_line_where_the_middle_of_the_rows_ran()
    {
        double Place(int r) => (r < 8 ? r * 0.6 : 4.8 + (r - 8) * 0.9) - 5.4;
        double mean = Enumerable.Range(0, Rows).Average(Place);
        var field = Plant("corn", 1, SShape, 0, 130, on: (r, n) => r > 5 || n < 60, place: Place);
        var svc = new SureTrackGuidanceService(Tool(Rows));
        svc.Enable(field, null);

        Assert.That(MostOff(svc.CurrentSnapshot.Passes.Single().Track, Beside(SShape, mean), 0, 130), Is.LessThan(0.04));
    }

    [Test]
    public void With_every_row_shown_guided_the_nearest_line_is_found_whichever_set_it_is_in()
    {
        var field = Plant("monday", 1, SShape, 0, 130);
        field.AddRange(Plant("tuesday", 1, Smooth, 0, 130));
        var svc = new SureTrackGuidanceService(Tool(Rows));
        var snap = svc.Enable(field, null);

        Assert.That(snap.ActiveRowSetId, Is.EqualTo(SureTrackGuidanceService.AllRowSetsId));
        Assert.That(MostOff(Nearest(svc, field, SShape(70), 70)!, SShape, 0, 130), Is.LessThan(0.03));
        Assert.That(MostOff(Nearest(svc, field, Smooth(70), 70)!, Smooth, 0, 130), Is.LessThan(0.03));

        foreach (var row in field.Where(t => t.RowMeta!.RowSetId == "tuesday")) row.IsVisible = false;
        Assert.That(svc.Refresh(field).Passes, Has.Count.EqualTo(1), "a set hidden is not guided");
        Assert.That(svc.Enable(field, "tuesday").Passes, Has.Count.EqualTo(1), "unless it is asked for by name");
    }

    [Test]
    public void Another_pass_recorded_does_not_change_the_line_under_the_tractor()
    {
        var field = Plant("corn", 1, SShape, 0, 130);
        var svc = new SureTrackGuidanceService(Tool(Rows));
        var before = svc.Enable(field, null).Passes.Single().Track;

        field.InsertRange(0, Plant("corn", 2, n => SShape(n) - Width, 0, 130, south: true));
        var after = svc.Refresh(field);

        Assert.That(after.Passes, Has.Count.EqualTo(2));
        Assert.That(Nearest(svc, field, SShape(70), 70), Is.SameAs(before));
        Assert.That(before.Name, Does.Contain("R17-32"));
    }

    [Test]
    public void A_round_of_the_headland_and_a_second_inside_it_keep_to_their_own_paths()
    {
        // Two laps in one go, never lifted: a spiral, the second lap beside the first.
        var middle = new List<Vec2>();
        for (double a = 0; a < 4 * Math.PI - 0.3; a += 0.01)
        {
            double radius = 80 - Width * a / (2 * Math.PI);
            middle.Add(new Vec2(radius * Math.Cos(a), radius * Math.Sin(a)));
        }
        var field = new List<TrackModel>();
        for (int r = 0; r < Rows; r++)
        {
            var points = new List<Vec3>();
            for (int i = 1; i < middle.Count - 1; i++)
            {
                double e = middle[i + 1].Easting - middle[i - 1].Easting, n = middle[i + 1].Northing - middle[i - 1].Northing;
                double len = Math.Sqrt(e * e + n * n), across = (r - 7.5) * Spacing;
                points.Add(new Vec3(middle[i].Easting + across * n / len, middle[i].Northing - across * e / len, Math.Atan2(e, n)));
            }
            field.Add(TrackModel.FromRow($"R{r}", SureTrackRecorderService.SimplifyDouglasPeucker(points, 0.02), new RowMetadata("h", "h", Spacing, 1, r, Rows)));
        }
        var svc = new SureTrackGuidanceService(Tool(Rows));
        var line = svc.Enable(field, null).Passes.Single().Track;

        double length = line.Points.Zip(line.Points.Skip(1), (a, b) => Math.Sqrt((a.Easting - b.Easting) * (a.Easting - b.Easting) + (a.Northing - b.Northing) * (a.Northing - b.Northing))).Sum();
        double driven = middle.Zip(middle.Skip(1), (a, b) => Math.Sqrt((a.Easting - b.Easting) * (a.Easting - b.Easting) + (a.Northing - b.Northing) * (a.Northing - b.Northing))).Sum();
        Assert.That(length, Is.EqualTo(driven).Within(3));
        foreach (var p in line.Points)
            Assert.That(middle.Min(m => Math.Sqrt((m.Easting - p.Easting) * (m.Easting - p.Easting) + (m.Northing - p.Northing) * (m.Northing - p.Northing))),
                Is.LessThan(0.45), "a point of the middle is every 0.8 m");
    }

    [TestCase(1, 61)]
    [TestCase(2, 31)]
    public void Working_out_a_large_field_again_takes_a_moment_not_the_tractor_s_time(int passesWide, int lines)
    {
        var field = new List<TrackModel>();
        for (int i = 0; i < 60; i++) { int k = i; field.AddRange(Plant("corn", i + 1, n => k * Width + Math.Sin(n / 20 + k), 0, 800, south: i % 2 == 1)); }
        var svc = new SureTrackGuidanceService(Tool(passesWide * Rows, SureTrackAlignmentMode.BetweenRows));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        svc.Enable(field, null);
        long first = clock.ElapsedMilliseconds;
        field.AddRange(Plant("corn", 61, n => 60 * Width + Math.Sin(n / 20), 0, 800));
        clock.Restart();
        Assert.That(svc.Refresh(field).Passes, Has.Count.EqualTo(lines));
        long again = clock.ElapsedMilliseconds;
        TestContext.Out.WriteLine($"960 rows of 800 m: {first} ms, one pass more {again} ms");
        Assert.That(again, Is.LessThan(Math.Max(first / 2, 200)));
    }

    /// <summary>The line some metres right of a middle, as the implement's row there ran.</summary>
    private static Middle Beside(Middle middle, double right) => n =>
    {
        // The place on it at this northing: a step or two puts the slope at the right one.
        double at = n;
        for (int i = 0; i < 8; i++)
        {
            double s = (middle(at + 0.01) - middle(at - 0.01)) / 0.02;
            at = n + right * s / Math.Sqrt(1 + s * s);
        }
        double slope = (middle(at + 0.01) - middle(at - 0.01)) / 0.02;
        return middle(at) + right / Math.Sqrt(1 + slope * slope);
    };
}
