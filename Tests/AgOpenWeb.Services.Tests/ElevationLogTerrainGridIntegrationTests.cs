// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services;

namespace AgOpenWeb.Services.Tests;

[TestFixture]
public class ElevationLogTerrainGridIntegrationTests
{
    private string _fieldDir = null!;

    [SetUp]
    public void SetUp()
    {
        _fieldDir = Path.Combine(Path.GetTempPath(), "aow-phase3-elev-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fieldDir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_fieldDir, recursive: true); } catch { }
    }

    [Test]
    public void ElevationLogService_FlushToCsv_LoadsIntoFieldTerrainGridWithinOneDegreeOfImu()
    {
        var logService = new ElevationLogService { IsEnabled = true };
        var truthField = new SouthwestIowaTerraceField();
        const double tractorAntennaHeight = 3.10;
        const double degToRad = Math.PI / 180.0;

        // Log parallel 8 m swaths across 80 m x 80 m terrace field through real ElevationLogService
        int pass = 0;
        for (double e = 0.0; e <= 80.0; e += 8.0, pass++)
        {
            bool north = (pass % 2 == 0);
            double headingDeg = north ? 0.0 : 180.0;
            double headingRad = headingDeg * degToRad;

            for (double s = 0.0; s <= 80.0; s += 1.0) // 1 m ticks; ElevationLogService gates at > 2.9 m
            {
                double n = north ? s : (80.0 - s);
                var slope = truthField.GetSlopeAt(e, n, headingRad);
                double rollRad = slope.CrossSlopeRad;
                double pitchRad = slope.GradeRad;

                // Simulated GNSS antenna altitude above ground pivot
                double antennaAltitude = slope.ElevationM + tractorAntennaHeight * Math.Cos(rollRad) * Math.Cos(pitchRad);

                logService.LogPoint(
                    latitude: 41.2500000,
                    longitude: -95.1500000,
                    altitude: antennaAltitude,
                    antennaHeight: tractorAntennaHeight,
                    fixQuality: 4,
                    easting: e,
                    northing: n,
                    heading: headingDeg,
                    roll: slope.RollDeg,
                    pitch: slope.PitchDeg);
            }
        }

        logService.Flush(_fieldDir);

        var grid = FieldTerrainGrid.LoadFromFieldDirectory(_fieldDir);
        Assert.That(grid.SourcePointCount, Is.GreaterThan(200));

        var checker = new LiveMapCheckService(new LiveMapCheckOptions { AccuracyToleranceDeg = 1.0 });

        for (double e = 4.0; e <= 76.0; e += 4.0)
        {
            for (double n = 6.0; n <= 74.0; n += 4.0)
            {
                double testHeadingRad = 0.5;
                var liveTruth = truthField.GetSlopeAt(e, n, testHeadingRad);
                checker.Evaluate(
                    grid,
                    e,
                    n,
                    testHeadingRad,
                    liveTruth.CrossSlopeRad,
                    liveTruth.GradeRad,
                    liveTruth.ElevationM);
            }
        }

        Assert.That(checker.TotalMappedSamples, Is.GreaterThan(300));
        Assert.That(checker.SessionInlierRatio, Is.GreaterThanOrEqualTo(0.90),
            $"End-to-end ElevationLogService -> elevation.csv -> FieldTerrainGrid achieved {checker.SessionInlierRatio:P2} within 1.0 deg");
        Assert.That(checker.CurrentStatus, Is.EqualTo(MapHealthStatus.Healthy));
    }
}
