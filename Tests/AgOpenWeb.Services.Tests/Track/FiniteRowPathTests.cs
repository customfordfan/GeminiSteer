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
}
