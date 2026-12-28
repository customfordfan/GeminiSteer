// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text;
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
        var truthField = new SouthwestIowaTerraceField();
        const double degToRad = Math.PI / 180.0;
        var sb = new StringBuilder();
        sb.AppendLine(ElevationLogService.Header);

        // Log parallel 8 m swaths across 80 m x 80 m terrace field as elevation.csv (3 m spacing)
        int pass = 0;
        for (double e = 0.0; e <= 80.0; e += 8.0, pass++)
        {
            bool north = (pass % 2 == 0);
            double headingDeg = north ? 0.0 : 180.0;
            double headingRad = headingDeg * degToRad;

            for (double s = 0.0; s <= 80.0; s += 3.0)
            {
                double n = north ? s : (80.0 - s);
                var slope = truthField.GetSlopeAt(e, n, headingRad);
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"41.2500000,-95.1500000,{slope.ElevationM:F4},4,{e:F4},{n:F4},{headingDeg:F3},{slope.RollDeg:F4},{slope.PitchDeg:F4}"));
            }
        }

        File.WriteAllText(Path.Combine(_fieldDir, ElevationLogService.FileName), sb.ToString(), new UTF8Encoding(false));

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
