// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Track;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.Track;

[TestFixture]
public class FiniteRowPathTests
{
    private readonly TrackGuidanceService _guidance = new();

    private static TrackModel MakeNorthRow(string name, double easting, double startN = 0, double endN = 100)
    {
        var pts = new List<Vec3>();
        for (double n = startN; n <= endN; n += 2.0)
            pts.Add(new Vec3(easting, n, 0));
        return TrackModel.FromRow(name, pts);
    }

    [Test]
    public void FromRow_SetsExpectedFiniteRowInvariants()
    {
        var row = MakeNorthRow("Row 1", 0);

        Assert.That(row.Type, Is.EqualTo(TrackType.Row));
        Assert.That((int)row.Type, Is.EqualTo(512));
        Assert.That(row.IsRow, Is.True);
        Assert.That(row.IsCurve, Is.True);
        Assert.That(row.IsABLine, Is.False);
        Assert.That(row.IsGuidanceTrack, Is.True);
        Assert.That(row.IsClosed, Is.False);
        Assert.That(row.NoPassOffset, Is.True);
        Assert.That(row.NudgeDistance, Is.EqualTo(0.0));
        Assert.That(row.IsVisible, Is.True);
    }

    [Test]
    public void GeoJsonRoundTrip_PreservesRowTypeAndNeverClosesRow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aow-row-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var row = TrackModel.FromRow("Row 1", new List<Vec3>
            {
                new(0, 0, 0),
                new(0, 20, 0),
                new(0.2, 0.2, Math.PI),
            });

            var field = new Models.Field
            {
                Name = "RowField",
                DirectoryPath = dir,
                Origin = new Models.Position { Latitude = 41.5, Longitude = -93.5 },
            };
            GeoJsonFieldService.Save(field, new[] { row });
            var loaded = TrackFile.Load(dir, passWidth: 12.0);

            Assert.That(loaded, Has.Count.EqualTo(1));
            Assert.That(loaded[0].Type, Is.EqualTo(TrackType.Row));
            Assert.That(loaded[0].IsRow, Is.True);
            Assert.That(loaded[0].IsClosed, Is.False);
            Assert.That(loaded[0].NoPassOffset, Is.True);
            Assert.That(loaded[0].NudgeDistance, Is.EqualTo(0.0));
            Assert.That(loaded[0].Points, Has.Count.EqualTo(3));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [TestCase(false, 0.0, 50.0, false)]
    [TestCase(false, Math.PI, 50.0, false)]
    [TestCase(false, 0.0, 97.0, true)]
    [TestCase(false, Math.PI, 3.0, true)]
    [TestCase(true, 0.0, 50.0, false)]
    [TestCase(true, 0.0, 101.0, true)]
    [TestCase(true, Math.PI, -1.0, true)]
    public void Guidance_FollowsRowBidirectionallyAndDetectsEnds(bool stanley, double headingRad, double northing, bool expectedEnd)
    {
        var row = MakeNorthRow("Row 1", 0);
        var output = _guidance.CalculateGuidance(new TrackGuidanceInput
        {
            Track = row,
            PivotPosition = new Vec3(0.2, northing, headingRad),
            SteerPosition = new Vec3(0.2 + Math.Sin(headingRad) * 2.5, northing + Math.Cos(headingRad) * 2.5, headingRad),
            UseStanley = stanley,
            Wheelbase = 2.5,
            MaxSteerAngle = 35,
            GoalPointDistance = 5.0,
            FixHeading = headingRad,
            AvgSpeed = 10,
            IsAutoSteerOn = true,
            FindGlobalNearest = true,
        });

        Assert.That(output.IsAtEndOfTrack, Is.EqualTo(expectedEnd));
    }

    [Test]
    public void RowSelectionService_SelectsNearestRowWithinCaptureAndHeading()
    {
        var svc = new RowSelectionService();
        var row1 = MakeNorthRow("Row 1", 0.0);
        var row2 = MakeNorthRow("Row 2", 3.0);
        var ab = TrackModel.FromABLine("AB 1", new Vec3(0.1, 0, 0), new Vec3(0.1, 100, 0));
        var tracks = new List<TrackModel> { ab, row1, row2 };

        // Forward direction near Row 2
        var matchFwd = svc.FindNearestRow(tracks, new Vec2(2.6, 40.0), 10.0 * Math.PI / 180.0, 1.5, 30.0);
        Assert.That(matchFwd, Is.Not.Null);
        Assert.That(matchFwd!.Value.Track, Is.SameAs(row2));
        Assert.That(matchFwd.Value.DistanceMeters, Is.EqualTo(0.4).Within(0.01));
        Assert.That(matchFwd.Value.IsSameDirection, Is.True);

        // Opposite direction near Row 1
        var matchRev = svc.FindNearestRow(tracks, new Vec2(-0.5, 40.0), 170.0 * Math.PI / 180.0, 1.5, 30.0);
        Assert.That(matchRev, Is.Not.Null);
        Assert.That(matchRev!.Value.Track, Is.SameAs(row1));
        Assert.That(matchRev.Value.IsSameDirection, Is.False);

        // Perpendicular heading -> rejected
        var perp = svc.FindNearestRow(tracks, new Vec2(0.0, 40.0), Math.PI / 2.0, 1.5, 30.0);
        Assert.That(perp, Is.Null);

        // Outside capture distance -> rejected
        var tooFar = svc.FindNearestRow(tracks, new Vec2(10.0, 40.0), 0.0, 1.5, 30.0);
        Assert.That(tooFar, Is.Null);

        // Hidden row -> ignored
        row2.IsVisible = false;
        var hidden = svc.FindNearestRow(tracks, new Vec2(2.9, 40.0), 0.0, 1.0, 30.0);
        Assert.That(hidden, Is.Null);
    }

    [Test]
    public void A_look_ahead_finds_the_row_the_tractor_is_heading_for()
    {
        var svc = new RowSelectionService();
        var row1 = MakeNorthRow("Row 1", 0.0);
        var row2 = MakeNorthRow("Row 2", 6.0);
        var tracks = new List<TrackModel> { row1, row2 };
        double heading = 25.0 * Math.PI / 180.0;

        // 1 m over from row 1, turned towards row 2: 9 m on, 4.8 m over from row 1.
        Assert.Multiple(() =>
        {
            Assert.That(svc.FindNearestRow(tracks, new Vec2(1.0, 40.0), heading, 6, 30)!.Value.Track, Is.SameAs(row1));
            Assert.That(svc.FindNearestRow(tracks, new Vec2(1.0, 40.0), heading, 6, 30, 9)!.Value.Track, Is.SameAs(row2));
            // The same driving south: the look is the way the tractor faces.
            Assert.That(svc.FindNearestRow(tracks, new Vec2(1.0, 60.0), Math.PI - heading, 6, 30, 9)!.Value.Track, Is.SameAs(row2));
        });
    }

    [Test]
    public void A_look_ahead_finds_a_row_that_starts_ahead_and_keeps_the_one_driven_to_its_end()
    {
        var svc = new RowSelectionService();
        var row = MakeNorthRow("Row", 0.0);
        double start = row.Points[0].Northing, end = row.Points[^1].Northing;
        // The row beside it runs on past this one's end.
        var longer = TrackModel.FromRow("Longer", new List<Vec3>
        {
            new(6, start, 0), new(6, end, 0), new(6, end + 50, 0),
        });

        Assert.Multiple(() =>
        {
            Assert.That(svc.FindNearestRow([row], new Vec2(0.2, start - 9), 0, 1.5, 30), Is.Null, "not there yet");
            Assert.That(svc.FindNearestRow([row], new Vec2(0.2, start - 9), 0, 1.5, 30, 9)?.Track, Is.SameAs(row));
            Assert.That(svc.FindNearestRow([row, longer], new Vec2(0, end - 1), 0, 6, 30, 9)?.Track, Is.SameAs(row),
                "a metre before its end, it is still the row driven");
        });
    }

    [Test]
    public void A_look_ahead_keeps_the_row_driven_round_a_bend()
    {
        // Two rows 3 m apart round a tight bend, the tractor on the outer one: 9 m straight ahead is outside the bend,
        // and round the inner one it is nearest the outer.
        static TrackModel Arc(string name, double radius)
        {
            var pts = new List<Vec3>();
            for (int d = 0; d <= 90; d += 2)
            {
                double a = d * Math.PI / 180.0;
                pts.Add(new Vec3(-radius * Math.Cos(a), radius * Math.Sin(a), a));
            }
            return TrackModel.FromRow(name, pts);
        }
        var svc = new RowSelectionService();
        var inner = Arc("Inner", 12);
        var outer = Arc("Outer", 15);
        foreach (var (row, r) in new[] { (inner, 12.0), (outer, 15.0) })
            for (int d = 4; d <= 86; d += 4)
            {
                double a = d * Math.PI / 180.0;
                var at = new Vec2(-r * Math.Cos(a), r * Math.Sin(a));
                Assert.That(svc.FindNearestRow([outer, inner], at, a, 3, 30, 9)?.Track, Is.SameAs(row), $"{row.Name} at {d}");
            }
    }
}
