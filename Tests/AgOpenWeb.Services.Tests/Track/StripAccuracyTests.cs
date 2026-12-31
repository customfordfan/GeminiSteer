// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Track;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Track;

/// <summary>
/// A SureTrack line made from a job's strips is as near where the implement ran as an A/B curve recorded on the same
/// drive. Both are given the same fixes (a receiver's noise on them) and made as the app makes them: the strips through
/// the job's file and the lines' own service, the curve a point a metre and smoothed (StartCurveRecordingCommand).
/// </summary>
[TestFixture]
public class StripAccuracyTests
{
    private const double Fix = 0.1; // s

    private sealed class Source : IImplementPoseSource
    {
        public ImplementPose Current;
        public ImplementPose GetCurrentPose() => Current;
    }

    // name, bends in 1/m by the metre, km/h, rows, metres apart
    private static IEnumerable<TestCaseData> Drives()
    {
        foreach (var (name, bend) in new (string, Func<double, double>)[]
                 {
                     ("a straight pass", _ => 0),
                     ("a long bend of 150 m", _ => 1 / 150.0),
                     ("an S of 40 m bends", s => s < 60 ? 0 : s < 110 ? 1 / 40.0 : s < 160 ? -1 / 40.0 : s < 200 ? 0 : 1 / 40.0),
                     ("bends of 15 m", s => s % 80 < 50 ? 0 : (s % 160 < 80 ? 1 : -1) / 15.0),
                 })
            foreach (var (kmh, rows, apart) in new[] { (6.0, 4, 0.762), (12.0, 24, 0.762), (18.0, 12, 0.508) })
                yield return new TestCaseData(bend, kmh, rows, apart).SetArgDisplayNames(name, $"{kmh} km/h", $"{rows} rows");
    }

    [TestCaseSource(nameof(Drives))]
    public void A_line_from_the_strips_is_as_near_the_drive_as_an_A_B_curve(Func<double, double> bend, double kmh, int rows, double apart)
    {
        double sumStrip = 0, sumCurve = 0, mostStrip = 0, mostCurve = 0;
        const int drives = 6;
        for (int seed = 0; seed < drives; seed++)
        {
            var (way, fixes) = Drive(bend, kmh / 3.6 * Fix, seed);
            var (strip, stripMost) = Off(LineFromStrips(fixes, rows, apart), way);
            var (curve, curveMost) = Off(CurveFrom(fixes), way);
            sumStrip += strip * strip;
            sumCurve += curve * curve;
            mostStrip = Math.Max(mostStrip, stripMost);
            mostCurve = Math.Max(mostCurve, curveMost);
        }
        double rmsStrip = Math.Sqrt(sumStrip / drives), rmsCurve = Math.Sqrt(sumCurve / drives);
        TestContext.Out.WriteLine(FormattableString.Invariant(
            $"strips {rmsStrip * 1000:F1} mm (most {mostStrip * 1000:F1}), A/B curve {rmsCurve * 1000:F1} mm (most {mostCurve * 1000:F1})"));
        Assert.Multiple(() =>
        {
            Assert.That(rmsStrip, Is.LessThanOrEqualTo(rmsCurve + 0.0005));
            Assert.That(mostStrip, Is.LessThanOrEqualTo(mostCurve + 0.002));
        });
    }

    // Where the implement really went (steered with a wander of 2 cm) and what the receiver said of it.
    private static (List<Vec3> Way, List<Vec3> Fixes) Drive(Func<double, double> bend, double step, int seed)
    {
        var random = new Random(seed);
        double Noise(double sd) => sd * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        var way = new List<Vec3>();
        var fixes = new List<Vec3>();
        double e = 0, n = 0, heading = 0.4, slowE = 0, slowN = 0, nextFix = 0;
        const double fine = 0.02;
        for (double s = 0; s < 300; s += fine)
        {
            double wander = 0.02 * Math.Pow(2 * Math.PI / 30, 2) * Math.Sin(2 * Math.PI * s / 30);
            heading += (bend(s) + wander) * fine;
            e += Math.Sin(heading) * fine;
            n += Math.Cos(heading) * fine;
            way.Add(new Vec3(e, n, heading));
            if (s < nextFix) continue;
            nextFix += step;
            slowE = 0.9 * slowE + Noise(0.003); // the part of a receiver's noise that goes on from fix to fix
            slowN = 0.9 * slowN + Noise(0.003);
            fixes.Add(new Vec3(e + slowE + Noise(0.004), n + slowN + Noise(0.004), heading + Noise(0.0015)));
        }
        return (way, fixes);
    }

    private static List<Vec3> CurveFrom(List<Vec3> fixes)
    {
        var points = new List<Vec3>();
        foreach (var f in fixes)
            if (points.Count == 0 || Distance(points[^1], f) >= 1.0) points.Add(f);
        return CurveProcessing.SmoothMovingAverage(CurveProcessing.Densify(points, 1.6), 2);
    }

    private static List<Vec3> LineFromStrips(List<Vec3> fixes, int rows, double apart)
    {
        var store = new ConfigurationStore { NumSections = 1 };
        store.Tool.SetSectionWidth(0, rows * apart * 100);
        store.Tool.RowsPerSection = rows;
        double half = rows * apart / 2;
        var section = new SectionControlState { Index = 0, PositionLeft = -half, PositionRight = half, IsOn = true };
        var sections = Substitute.For<ISectionControlService>();
        sections.SectionStates.Returns(new[] { section });
        sections.NumSections.Returns(1);
        var source = new Source();
        var recorder = new SureTrackRecorderService(store, source, sections);
        recorder.Start();
        foreach (var f in fixes)
        {
            source.Current = new ImplementPose(f.Easting, f.Northing, f.Heading, IsReady: true);
            recorder.Sample();
        }

        var dir = Path.Combine(Path.GetTempPath(), "aow-strips-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Fields.JobJsonService.JobDirectory(dir, "Planting")));
        try
        {
            GeoJsonFieldService.Save(new Models.Field { Name = "Home", DirectoryPath = dir, Origin = new Models.Position { Latitude = 41.5, Longitude = -93.5 } }, tracks: null);
            GeoJsonFieldService.AppendJobStrips(dir, "Planting", recorder.Stop().Select(t => new JobStrip("run", 1,
                t.RowMeta!.RowIndexInPass, rows, apart, rows, 0, 0, t.Points)).ToArray());
            var lines = new SureTrackGuidanceService(store);
            lines.Enable(GeoJsonFieldService.LoadJobRows(dir, "Planting"));
            return lines.CurrentSnapshot.Passes.Single().Track.Points;
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>How far the line steered (its points and what is between them) is from the way, its ends left out.</summary>
    private static (double Rms, double Most) Off(List<Vec3> line, List<Vec3> way)
    {
        double sum = 0, most = 0;
        int looks = 0, at = 0;
        for (int i = 250; i < way.Count - 250; i += 10)
        {
            double best = double.MaxValue;
            int from = Math.Max(0, at - 3), found = at;
            for (int k = from; k + 1 < line.Count && k < at + 60; k++)
            {
                double d = DistanceToPiece(way[i], line[k], line[k + 1]);
                if (d < best) { best = d; found = k; }
            }
            at = found;
            sum += best * best;
            most = Math.Max(most, best);
            looks++;
        }
        return (Math.Sqrt(sum / looks), most);
    }

    private static double DistanceToPiece(Vec3 p, Vec3 a, Vec3 b)
    {
        double de = b.Easting - a.Easting, dn = b.Northing - a.Northing;
        double t = Math.Clamp(((p.Easting - a.Easting) * de + (p.Northing - a.Northing) * dn) / (de * de + dn * dn), 0, 1);
        return Distance(p, new Vec3(a.Easting + t * de, a.Northing + t * dn, 0));
    }

    private static double Distance(Vec3 a, Vec3 b) =>
        Math.Sqrt((a.Easting - b.Easting) * (a.Easting - b.Easting) + (a.Northing - b.Northing) * (a.Northing - b.Northing));
}
