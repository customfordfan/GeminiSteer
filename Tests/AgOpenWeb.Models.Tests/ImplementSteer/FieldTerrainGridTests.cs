// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class FieldTerrainGridTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void EmptyGrid_ReturnsNoCoverageAndFlatSlope()
    {
        var grid = FieldTerrainGrid.Empty;

        Assert.That(grid.SourcePointCount, Is.EqualTo(0));
        Assert.That(grid.CoveredCellCount, Is.EqualTo(0));
        Assert.That(grid.HasCoverageAt(10.0, 20.0), Is.False);
        Assert.That(grid.TryGetElevation(10.0, 20.0, out double elev), Is.False);
        Assert.That(elev, Is.EqualTo(0.0));
        Assert.That(grid.TryGetSlopeAt(10.0, 20.0, 0.5, out var slope), Is.False);
        Assert.That(slope, Is.EqualTo(GroundSlope.Flat));
    }

    [TestCase(0.0, 8.0, -2.5)]
    [TestCase(45.0, -6.5, 4.0)]
    [TestCase(90.0, 10.0, 0.0)]
    [TestCase(180.0, -8.0, 3.2)]
    [TestCase(235.0, 5.5, -5.5)]
    public void GroundSlope_ToWorldGradient_IsExactInverseOfFromGradient(
        double headingDeg,
        double rollDeg,
        double pitchDeg)
    {
        double headingRad = headingDeg * DegToRad;
        var original = GroundSlope.FromRollPitchDeg(125.4, rollDeg, pitchDeg);

        var (dzDe, dzDn) = original.ToWorldGradient(headingRad);
        var roundTrip = GroundSlope.FromGradient(125.4, dzDe, dzDn, headingRad);

        Assert.That(roundTrip.ElevationM, Is.EqualTo(125.4).Within(1e-9));
        Assert.That(roundTrip.RollDeg, Is.EqualTo(rollDeg).Within(1e-9));
        Assert.That(roundTrip.PitchDeg, Is.EqualTo(pitchDeg).Within(1e-9));
    }

    [Test]
    public void UniformPlanarSlope_ReconstructsExactElevationAndSlopeBetweenSwaths()
    {
        // 8 deg side-hill falling East + 4% grade falling South (arbitrary oblique plane)
        var truth = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = 0.04,
            RidgeHeightM = 0.0 // pure inclined plane
        };

        var samples = SampleFieldSwaths(truth, minE: 0, maxE: 80, minN: 0, maxN: 80, swathWidthM: 8.0, logIntervalM: 2.9);
        var grid = FieldTerrainGrid.FromPoints(samples);

        Assert.That(grid.SourcePointCount, Is.EqualTo(samples.Count));
        Assert.That(grid.CoveredCellCount, Is.GreaterThan(0));

        // Probe midpoints between passes (E = 4, 12, 20, ...) at multiple headings
        double[] headingsDeg = { 0.0, 37.0, 90.0, 145.0, 180.0, 270.0 };
        foreach (double hDeg in headingsDeg)
        {
            double hRad = hDeg * DegToRad;
            for (double e = 4.0; e <= 76.0; e += 8.0)
            {
                for (double n = 10.0; n <= 70.0; n += 15.0)
                {
                    Assert.That(grid.TryGetSlopeAt(e, n, hRad, out var mapSlope), Is.True);
                    var trueSlope = truth.GetSlopeAt(e, n, hRad);

                    Assert.That(mapSlope.ElevationM, Is.EqualTo(trueSlope.ElevationM).Within(1e-3));
                    Assert.That(mapSlope.RollDeg, Is.EqualTo(trueSlope.RollDeg).Within(0.02));
                    Assert.That(mapSlope.PitchDeg, Is.EqualTo(trueSlope.PitchDeg).Within(0.02));
                }
            }
        }
    }

    [Test]
    public void SouthwestIowaTerraceField_FullPoseSamples_MatchesImuWithinOneDegreeOnOver90PercentOfField()
    {
        var truth = new SouthwestIowaTerraceField();
        var samples = SampleFieldSwaths(truth, minE: 0, maxE: 160, minN: 0, maxN: 160, swathWidthM: 8.0, logIntervalM: 2.9);
        var grid = FieldTerrainGrid.FromPoints(samples, new FieldTerrainGridOptions { CellSizeM = 2.0 });

        int totalChecks = 0;
        int withinOneDeg = 0;

        for (double e = 4.0; e <= 156.0; e += 3.5)
        {
            for (double n = 4.0; n <= 156.0; n += 3.5)
            {
                double headingRad = ((e * 0.03 + n * 0.05) % (2.0 * Math.PI));
                Assert.That(grid.TryGetSlopeAt(e, n, headingRad, out var mapSlope), Is.True);

                var trueSlope = truth.GetSlopeAt(e, n, headingRad);
                double rollDiff = Math.Abs(mapSlope.RollDeg - trueSlope.RollDeg);
                double pitchDiff = Math.Abs(mapSlope.PitchDeg - trueSlope.PitchDeg);
                double magErr = Math.Sqrt(rollDiff * rollDiff + pitchDiff * pitchDiff);

                totalChecks++;
                if (magErr <= 1.0)
                {
                    withinOneDeg++;
                }
            }
        }

        double inlierRatio = (double)withinOneDeg / totalChecks;
        Assert.That(totalChecks, Is.GreaterThan(1500));
        Assert.That(inlierRatio, Is.GreaterThanOrEqualTo(0.90),
            $"Phase 3 gate requires >= 90% of mapped field within 1.0 deg of IMU; achieved {inlierRatio:P2} ({withinOneDeg}/{totalChecks})");
    }

    [Test]
    public void FromElevationCsv_EightColumnFormatWithoutPitch_ReconstructsSlopesWithinOneDegreeGate()
    {
        var truth = new SouthwestIowaTerraceField();
        var sb = new StringBuilder();
        sb.AppendLine("latitude,longitude,elevation,fixQuality,easting,northing,heading,roll");

        // Alternating North/South passes every 8.0 m, logged every 2.9 m
        int passIdx = 0;
        for (double e = 0.0; e <= 120.0; e += 8.0, passIdx++)
        {
            bool northBound = (passIdx % 2 == 0);
            double headingDeg = northBound ? 0.0 : 180.0;
            double headingRad = headingDeg * DegToRad;

            for (double step = 0.0; step <= 120.0; step += 2.9)
            {
                double n = northBound ? step : (120.0 - step);
                var slope = truth.GetSlopeAt(e, n, headingRad);
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "41.2000000,-95.1000000,{0:F3},4,{1:F3},{2:F3},{3:F3},{4:F3}",
                    slope.ElevationM, e, n, headingDeg, slope.RollDeg));
            }
        }

        // Also append an invalid fixQuality=0 row that must be ignored
        sb.AppendLine("41.2000000,-95.1000000,9999.000,0,60.000,60.000,0.000,45.000");

        var grid = FieldTerrainGrid.FromElevationCsv(sb.ToString());

        int total = 0;
        int inliers = 0;
        for (double e = 4.0; e <= 116.0; e += 4.0)
        {
            for (double n = 6.0; n <= 114.0; n += 4.0)
            {
                double headingRad = 0.4; // oblique query heading
                Assert.That(grid.TryGetSlopeAt(e, n, headingRad, out var mapSlope), Is.True);
                var trueSlope = truth.GetSlopeAt(e, n, headingRad);

                double err = Math.Sqrt(
                    Math.Pow(mapSlope.RollDeg - trueSlope.RollDeg, 2) +
                    Math.Pow(mapSlope.PitchDeg - trueSlope.PitchDeg, 2));

                total++;
                if (err <= 1.0) inliers++;
            }
        }

        double ratio = (double)inliers / total;
        Assert.That(ratio, Is.GreaterThanOrEqualTo(0.90),
            $"8-column elevation.csv reconstruction achieved {ratio:P2} within 1.0 deg (expected >= 90%)");
    }

    [Test]
    public void PointOnlySamples_LocalPlaneFit_ReconstructsSlopesAccurately()
    {
        var truth = new UniformSlopeSurface(slopeAngleDeg: 7.5, fallDirectionDeg: 120.0);
        var samples = new List<TerrainElevationSample>();

        for (double e = 0.0; e <= 60.0; e += 4.0)
        {
            for (double n = 0.0; n <= 60.0; n += 4.0)
            {
                samples.Add(TerrainElevationSample.FromPointOnly(e, n, truth.GetElevation(e, n)));
            }
        }

        var grid = FieldTerrainGrid.FromPoints(samples);
        var mapSlope = grid.GetSlopeAt(30.0, 30.0, headingRad: 0.6);
        var trueSlope = truth.GetSlopeAt(30.0, 30.0, headingRad: 0.6);

        Assert.That(mapSlope.RollDeg, Is.EqualTo(trueSlope.RollDeg).Within(0.25));
        Assert.That(mapSlope.PitchDeg, Is.EqualTo(trueSlope.PitchDeg).Within(0.25));
    }

    [Test]
    public void UnmappedCoordinates_AndFieldDirectoryLoad_HandleBoundariesCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "aow-grid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Missing file returns Empty
            var missing = FieldTerrainGrid.LoadFromFieldDirectory(tempDir);
            Assert.That(missing.SourcePointCount, Is.EqualTo(0));

            string csvPath = Path.Combine(tempDir, "elevation.csv");
            File.WriteAllText(csvPath,
                "latitude,longitude,elevation,fixQuality,easting,northing,heading,roll\n" +
                "41.0,-95.0,100.000,4,10.000,10.000,0.000,5.000\n" +
                "41.0,-95.0,100.000,4,10.000,13.000,0.000,5.000\n" +
                "41.0,-95.0,100.000,4,10.000,16.000,0.000,5.000\n");

            var loaded = FieldTerrainGrid.LoadFromFieldDirectory(
                tempDir,
                new FieldTerrainGridOptions { MaxCoverageDistanceM = 6.0 });

            Assert.That(loaded.SourcePointCount, Is.EqualTo(3));
            Assert.That(loaded.HasCoverageAt(10.0, 13.0), Is.True);
            Assert.That(loaded.HasCoverageAt(100.0, 100.0), Is.False);
            Assert.That(loaded.GetSlopeAt(100.0, 100.0, 0.0), Is.EqualTo(GroundSlope.Flat));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static List<TerrainElevationSample> SampleFieldSwaths(
        ITerrainSurface surface,
        double minE,
        double maxE,
        double minN,
        double maxN,
        double swathWidthM,
        double logIntervalM)
    {
        var list = new List<TerrainElevationSample>();
        int pass = 0;
        for (double e = minE; e <= maxE + 1e-6; e += swathWidthM, pass++)
        {
            bool northBound = (pass % 2 == 0);
            double headingRad = northBound ? 0.0 : Math.PI;

            for (double s = minN; s <= maxN + 1e-6; s += logIntervalM)
            {
                double n = northBound ? s : (maxN - (s - minN));
                var slope = surface.GetSlopeAt(e, n, headingRad);
                list.Add(TerrainElevationSample.FromGroundPoseRad(
                    e, n, slope.ElevationM, headingRad, slope.CrossSlopeRad, slope.GradeRad));
            }
        }

        return list;
    }
}
