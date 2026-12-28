// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Services.Track;
using TrackModel = AgOpenWeb.Models.Track.Track;
using TrackType = AgOpenWeb.Models.Track.TrackType;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Auto Track on a test field of about 160 acres (800 m east by 810 m north = 648,000 m²): five AB lines
/// running north across it and fifteen AB curves running east across it, all drawn on passes 6 m wide.
/// The tractor drives along each line and each curve through the middle of the field and the test checks
/// how soon Auto Track takes that track, and whether it ever takes another one on the way.
/// </summary>
[TestFixture]
public class AutoTrackFieldTests
{
    private const double W = 6.0;
    private const double FieldE = 800, FieldN = 810;
    private const int LineCount = 5, CurveCount = 15;
    /// <summary>Four vehicle lengths: a 2.7 m wheelbase.</summary>
    private const double LookAheadM = 4 * 2.7;

    /// <summary>The searches' clock (s), moved on one search at a time.</summary>
    private static double _clockS;

    /// <summary>The middle curve's centre line: a gentle wave across the field, 50 m between neighbours.</summary>
    private static double CurveY(int k, double x) => 60 + 50 * k + 20 * Math.Sin(2 * Math.PI * x / 500 + 0.7 * k);

    private static double CurveSlope(int k, double x) =>
        20 * 2 * Math.PI / 500 * Math.Cos(2 * Math.PI * x / 500 + 0.7 * k);

    /// <summary>The tracks in the order the field lists them: the five lines, then the fifteen curves.</summary>
    private static List<TrackModel> BuildField()
    {
        var tracks = new List<TrackModel>();
        for (int i = 0; i < LineCount; i++)
        {
            double e = 100 + i * 160;
            tracks.Add(new TrackModel
            {
                Name = $"Line {i + 1}", Type = TrackType.ABLine, IsVisible = true,
                Points = new List<Vec3> { new(e, 0, 0), new(e, FieldN, 0) },
            });
        }
        for (int k = 0; k < CurveCount; k++)
        {
            var pts = new List<Vec3>();
            for (double x = 0; x <= FieldE + 0.001; x += 10) pts.Add(new Vec3(x, CurveY(k, x), 0));
            tracks.Add(new TrackModel
            {
                Name = $"Curve {k + 1}", Type = TrackType.Curve, IsVisible = true, Points = pts,
            });
        }
        return tracks;
    }

    [Test]
    public void LookAhead_heading_15m_ahead_on_each_curve()
    {
        var tracks = BuildField();
        var curves = tracks.Skip(LineCount).ToList();
        int misses = 0;
        var report = new List<string>();
        for (int k = 0; k < CurveCount; k++)
        {
            var picker = new AutoTrackPicker(() => _clockS);
            var target = curves[k];
            var inUse = curves[(k + 1) % CurveCount];
            int switchedAt = -1;
            for (int m = 0; m <= 300; m++)
            {
                _clockS += AutoTrackPicker.SearchIntervalS;
                double x = 250 + m;
                var pivot = new Vec2(x, CurveY(k, x));
                double heading = Math.Atan2(1, CurveSlope(k, x));
                inUse = picker.Pick(tracks, inUse, pivot, heading, 8, false, W, 0, t => 0, LookAheadM);
                if (switchedAt < 0 && ReferenceEquals(inUse, target)) switchedAt = m;
            }
            report.Add($"{target.Name}: taken after {switchedAt} m");
            if (switchedAt < 0 || switchedAt > 30) misses++;
        }
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, report));
        Assert.That(misses, Is.Zero, $"{misses} of {CurveCount} curves not taken with look-ahead");
    }

    [Test]
    public void Driving_along_each_of_the_fifteen_curves_through_the_middle_Auto_Track_takes_it()
    {
        var tracks = BuildField();
        var curves = tracks.Skip(LineCount).ToList();
        var lines = tracks.Take(LineCount).ToList();
        var report = new List<string>();
        int misses = 0;

        for (int k = 0; k < CurveCount; k++)
        {
            var picker = new AutoTrackPicker(() => _clockS);
            var target = curves[k];
            var inUse = curves[(k + 1) % CurveCount]; // the next curve in use, parallel, 50 m off: the hard case
            int switchedAt = -1, wrongTracks = 0;

            for (int m = 0; m <= 300; m++) // 300 m, a fix a metre, from x = 250 m
            {
                _clockS += AutoTrackPicker.SearchIntervalS;
                double x = 250 + m;
                var pivot = new Vec2(x, CurveY(k, x));
                double heading = Math.Atan2(1, CurveSlope(k, x));
                inUse = picker.Pick(tracks, inUse, pivot, heading, 8, false, W, 0, t => 0, LookAheadM);
                if (switchedAt < 0 && ReferenceEquals(inUse, target)) switchedAt = m;
                if (switchedAt >= 0 && !ReferenceEquals(inUse, target)) wrongTracks++;
            }

            report.Add($"{target.Name}: taken after {switchedAt} m, then wrong {wrongTracks} fixes");
            if (switchedAt < 0 || switchedAt > 30 || wrongTracks > 0) misses++;
        }
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, report));
        Assert.That(misses, Is.Zero, $"{misses} of {CurveCount} curves not taken within 30 m");
    }

    [Test]
    public void Driving_north_along_each_of_the_five_lines_through_the_middle_Auto_Track_takes_it()
    {
        var tracks = BuildField();
        var curves = tracks.Skip(LineCount).ToList();
        var lines = tracks.Take(LineCount).ToList();
        var report = new List<string>();

        for (int i = 0; i < LineCount; i++)
        {
            var picker = new AutoTrackPicker(() => _clockS);
            var target = lines[i];
            var inUse = curves[7]; // a curve in use, not the line; the tractor is heading north
            double e = 100 + i * 160;
            int switchedAt = -1, wrongTracks = 0;

            for (int m = 0; m <= 200; m++) // 200 m north from y = 300 m
            {
                _clockS += AutoTrackPicker.SearchIntervalS;
                var pivot = new Vec2(e, 300 + m);
                inUse = picker.Pick(tracks, inUse, pivot, 0, 8, false, W, 0, t => 0, LookAheadM);
                if (switchedAt < 0 && ReferenceEquals(inUse, target)) switchedAt = m;
                if (switchedAt >= 0 && !ReferenceEquals(inUse, target)) wrongTracks++;
            }

            report.Add($"{target.Name}: taken after {switchedAt} m, then wrong {wrongTracks} fixes");
            Assert.That(switchedAt, Is.InRange(0, 30), $"{target.Name} not taken within 30 m");
            Assert.That(wrongTracks, Is.Zero, $"{target.Name} left again");
        }
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, report));
    }
}
