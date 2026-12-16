// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Profile;
using AgOpenWeb.Services.Track;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.Track;

[TestFixture]
public class AutoPathGuidanceTests
{
    private const double Spacing30In = 0.762;

    private static List<TrackModel> BuildStraightPlantedPasses(
        string setId,
        string setName,
        int planterRows,
        int numPasses,
        double spacing = Spacing30In,
        double guessRowGap = Spacing30In,
        double lengthMeters = 100.0)
    {
        var rows = new List<TrackModel>();
        double passCenterE = 0.0;

        for (int p = 1; p <= numPasses; p++)
        {
            bool goingNorth = (p % 2 == 1);
            double heading = goingNorth ? 0.0 : Math.PI;

            for (int r = 0; r < planterRows; r++)
            {
                // From the driver's seat: yi = (r - (N-1)/2) * spacing (+ = right of travel).
                // Going North (H=0): right is +Easting. Going South (H=pi): right is -Easting.
                double yi = AutoPathRecorderService.RowLateralPosition(r, planterRows, spacing, 0);
                double worldE = goingNorth ? passCenterE + yi : passCenterE - yi;

                var pts = goingNorth
                    ? new List<Vec3> { new(worldE, 0, 0), new(worldE, lengthMeters, 0) }
                    : new List<Vec3> { new(worldE, lengthMeters, Math.PI), new(worldE, 0, Math.PI) };

                var meta = new RowMetadata(setId, setName, spacing, SourcePassIndex: p, RowIndexInPass: r);
                rows.Add(TrackModel.FromRow($"{setName} P{p} R{r + 1}", pts, meta));
            }

            // Advance passCenterE eastward by (planterRows - 1)*spacing + guessRowGap
            passCenterE += (planterRows - 1) * spacing + guessRowGap;
        }

        return rows;
    }

    [Test]
    public void Combine12Row_On24RowBackAndForthPlanting_Synthesizes4ExactCenteredPasses()
    {
        // 2 passes of a 24-row planter (Pass 1 North, Pass 2 South) = 48 rows total.
        var planted = BuildStraightPlantedPasses("ap-corn", "2026 Corn 24R", planterRows: 24, numPasses: 2);

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 12;
        store.Tool.AutoPathRowSpacing = Spacing30In;
        store.Tool.AutoPathAlignmentMode = (int)AutoPathAlignmentMode.Auto;
        store.Tool.AutoPathAvoidGuessRows = true;

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(planted, "ap-corn");

        Assert.That(snap.IsEnabled, Is.True);
        Assert.That(snap.Passes, Has.Count.EqualTo(4));
        Assert.That(snap.Passes.All(p => !p.StraddlesGuessRow), Is.True);

        // Pass 1 covers rows 1..12 of planter pass 1 (centered at -6 * 0.762 = -4.572 m)
        // Pass 2 covers rows 13..24 of planter pass 1 (centered at +6 * 0.762 = +4.572 m)
        // Pass 3 covers western 12 rows of planter pass 2 (centered at 18.288 - 4.572 = +13.716 m)
        // Pass 4 covers eastern 12 rows of planter pass 2 (centered at 18.288 + 4.572 = +22.860 m)
        Assert.That(snap.Passes[0].Track.Points[0].Easting, Is.EqualTo(-4.572).Within(1e-3));
        Assert.That(snap.Passes[1].Track.Points[0].Easting, Is.EqualTo(+4.572).Within(1e-3));
        Assert.That(snap.Passes[2].Track.Points[0].Easting, Is.EqualTo(13.716).Within(1e-3));
        Assert.That(snap.Passes[3].Track.Points[0].Easting, Is.EqualTo(22.860).Within(1e-3));

        // All synthesized passes are finite TrackType.Row oriented consistently North (0 -> 100 m)
        foreach (var pass in snap.Passes)
        {
            Assert.That(pass.Track.Type, Is.EqualTo(TrackType.Row));
            Assert.That(pass.Track.NoPassOffset, Is.True);
            Assert.That(pass.Track.IsClosed, Is.False);
            Assert.That(pass.Track.Points[0].Northing, Is.EqualTo(0.0).Within(1e-3));
            Assert.That(pass.Track.Points[^1].Northing, Is.EqualTo(100.0).Within(1e-3));
        }
    }

    [Test]
    public void Sprayer36Row_On24RowPlanting_SynthesizesCrossPassSwathsSpanningGuessRows()
    {
        // 3 passes of 24-row planter = 72 rows. A 36-row (90 ft) sprayer should get 2 passes of 36 rows each!
        var planted = BuildStraightPlantedPasses("ap-soy", "Soy 24R", planterRows: 24, numPasses: 3);

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 36;
        store.Tool.AutoPathRowSpacing = Spacing30In;
        store.Tool.AutoPathAvoidGuessRows = false; // Sprayer spans across planter passes

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(planted, "ap-soy");

        Assert.That(snap.Passes, Has.Count.EqualTo(2));
        Assert.That(snap.Passes[0].CoveredRowCount, Is.EqualTo(36));
        Assert.That(snap.Passes[1].CoveredRowCount, Is.EqualTo(36));
        Assert.That(snap.Passes[0].StraddlesGuessRow, Is.True);
        Assert.That(snap.Passes[1].StraddlesGuessRow, Is.True);

        // Row 0 is at -8.763 m; Row 35 is at -8.763 + 35*0.762 = +17.907 m.
        // Center of 36 rows (between row 17 and row 18) = -8.763 + 17.5*0.762 = +4.572 m.
        // Pass 2 center (rows 36..71, between row 53 and row 54) = -8.763 + 53.5*0.762 = +32.004 m.
        Assert.That(snap.Passes[0].Track.Points[0].Easting, Is.EqualTo(4.572).Within(1e-3));
        Assert.That(snap.Passes[1].Track.Points[0].Easting, Is.EqualTo(32.004).Within(1e-3));
    }

    [Test]
    public void AvoidGuessRows_VsContinuous_For16RowImplementOn24RowPlanting()
    {
        // 2 passes of 24R = 48 rows.
        var planted = BuildStraightPlantedPasses("ap-side", "Corn 24R", planterRows: 24, numPasses: 2);

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 16;
        store.Tool.AutoPathRowSpacing = Spacing30In;

        // 1. Continuous mode (false): 48 / 16 = 3 full 16-row passes, middle pass straddles guess row!
        store.Tool.AutoPathAvoidGuessRows = false;
        var svc = new AutoPathGuidanceService(store);
        var contSnap = svc.Enable(planted, "ap-side");
        Assert.That(contSnap.Passes, Has.Count.EqualTo(3));
        Assert.That(contSnap.Passes[1].StraddlesGuessRow, Is.True);

        // 2. Avoid guess rows (true): each 24R pass splits into [16 rows + 8 rows] = 4 passes, NONE straddling guess row!
        store.Tool.AutoPathAvoidGuessRows = true;
        svc.Invalidate();
        var safeSnap = svc.Refresh(planted);
        Assert.That(safeSnap.Passes, Has.Count.EqualTo(4));
        Assert.That(safeSnap.Passes.Select(p => p.CoveredRowCount), Is.EqualTo(new[] { 16, 8, 16, 8 }));
        Assert.That(safeSnap.Passes.Any(p => p.StraddlesGuessRow), Is.False);
    }

    [Test]
    public void Curved90DegreeContour_SpineProjectedMidpointMaintainsSubCentimeterRadialAccuracy()
    {
        // 4 concentric rows around a 90-degree curve of center radius R = 60.0 m.
        const double centerRadius = 60.0;
        var rows = new List<TrackModel>();
        for (int r = 0; r < 4; r++)
        {
            double yi = AutoPathRecorderService.RowLateralPosition(r, 4, Spacing30In, 0);
            // Travelling clockwise from (0, R) to (R, 0): radius decreases for rightward (+yi) rows -> R_r = R - yi
            double radius = centerRadius - yi;
            var pts = new List<Vec3>();
            const int steps = 45; // every 2 degrees
            for (int k = 0; k <= steps; k++)
            {
                double theta = (Math.PI / 2.0) * k / steps;
                pts.Add(new Vec3(radius * Math.Sin(theta), radius * Math.Cos(theta), theta + Math.PI / 2.0));
            }
            rows.Add(TrackModel.FromRow($"CurveRow {r + 1}", pts,
                new RowMetadata("ap-curve", "Contour 4R", Spacing30In, 1, r)));
        }

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 4;
        store.Tool.AutoPathRowSpacing = Spacing30In;

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(rows, "ap-curve");

        Assert.That(snap.Passes, Has.Count.EqualTo(1));
        var centerPts = snap.Passes[0].Track.Points;
        Assert.That(centerPts.Count, Is.GreaterThanOrEqualTo(10));

        // Every point on the synthesized centerline must sit at radius 60.0 m within 2 cm!
        foreach (var p in centerPts)
        {
            double rad = Math.Sqrt(p.Easting * p.Easting + p.Northing * p.Northing);
            Assert.That(rad, Is.EqualTo(centerRadius).Within(0.02));
        }
    }

    [Test]
    public void PointRows_WhenCenterRowsEndEarly_ContinuesSmoothlyWithoutLateralStepJump()
    {
        // 6-row pass where leftmost row 0 is 100 m long, tapering down by 10 m per row (row 5 is 50 m long).
        // Center pair (rows 2 & 3) end at 80 m and 70 m, while outer rows 0 & 1 continue to 100 m!
        var rows = new List<TrackModel>();
        for (int r = 0; r < 6; r++)
        {
            double e = AutoPathRecorderService.RowLateralPosition(r, 6, Spacing30In, 0);
            double len = 100.0 - r * 10.0; // 100, 90, 80, 70, 60, 50
            rows.Add(TrackModel.FromRow($"PointRow {r + 1}",
                new List<Vec3> { new(e, 0, 0), new(e, len, 0) },
                new RowMetadata("ap-pt", "PointRows", Spacing30In, 1, r)));
        }

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 6;
        store.Tool.AutoPathRowSpacing = Spacing30In;

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(rows, "ap-pt");

        Assert.That(snap.Passes, Has.Count.EqualTo(1));
        var passPts = snap.Passes[0].Track.Points;

        // Must run all the way from N = 0 to N = 100 m (where the last standing row ends) and stay at E = 0.0 m!
        Assert.That(passPts[0].Northing, Is.EqualTo(0.0).Within(1e-3));
        Assert.That(passPts[^1].Northing, Is.EqualTo(100.0).Within(1e-3));
        foreach (var p in passPts)
            Assert.That(p.Easting, Is.EqualTo(0.0).Within(1e-3));
    }

    [Test]
    public void WaterwayGap_SplitsSynthesizedPassesIntoSeparateFiniteSegments()
    {
        // 4 rows interrupted by a grassed waterway between N = 45 m and N = 65 m.
        var rows = new List<TrackModel>();
        for (int r = 0; r < 4; r++)
        {
            double e = AutoPathRecorderService.RowLateralPosition(r, 4, Spacing30In, 0);
            var meta = new RowMetadata("ap-ww", "WaterwayField", Spacing30In, 1, r);
            rows.Add(TrackModel.FromRow($"South R{r + 1}", new List<Vec3> { new(e, 0, 0), new(e, 45, 0) }, meta));
            rows.Add(TrackModel.FromRow($"North R{r + 1}", new List<Vec3> { new(e, 65, 0), new(e, 120, 0) }, meta));
        }

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 4;
        store.Tool.AutoPathRowSpacing = Spacing30In;

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(rows, "ap-ww");

        // Must produce TWO separate finite passes (never bridging across the 20 m unplanted waterway!)
        Assert.That(snap.Passes, Has.Count.EqualTo(2));
        var south = snap.Passes.First(p => p.Track.Points[0].Northing < 10);
        var north = snap.Passes.First(p => p.Track.Points[0].Northing > 50);

        Assert.That(south.Track.Points[^1].Northing, Is.EqualTo(45.0).Within(0.1));
        Assert.That(north.Track.Points[0].Northing, Is.EqualTo(65.0).Within(0.1));
        Assert.That(north.Track.Points[^1].Northing, Is.EqualTo(120.0).Within(0.1));
    }

    [Test]
    public void GuessRowSeams_ReportsDeviationWhenAdjacentPassesDriftWide()
    {
        // Two 4-row passes where guess-row gap is 0.92 m instead of 0.762 m (+0.158 m wide).
        var planted = BuildStraightPlantedPasses(
            "ap-guess", "GuessTest", planterRows: 4, numPasses: 2, spacing: Spacing30In, guessRowGap: 0.920);

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 4;
        store.Tool.AutoPathRowSpacing = Spacing30In;

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(planted, "ap-guess");

        Assert.That(snap.GuessRowSeams, Has.Count.EqualTo(1));
        Assert.That(snap.GuessRowSeams[0].MeanSpacingMeters, Is.EqualTo(0.920).Within(1e-2));
        Assert.That(snap.GuessRowSeams[0].MaxDeviationMeters, Is.EqualTo(0.920 - Spacing30In).Within(1e-2));
    }

    [Test]
    public void AlignmentModesAndNearestPassStepping_WorkBidirectionally()
    {
        // 6 planted rows at E = 0, 1, 2, 3, 4, 5 m (1.0 m spacing for easy mental math).
        var rows = new List<TrackModel>();
        for (int r = 0; r < 6; r++)
        {
            rows.Add(TrackModel.FromRow($"R{r + 1}",
                new List<Vec3> { new(r * 1.0, 0, 0), new(r * 1.0, 80, 0) },
                new RowMetadata("ap-align", "MetricRows", 1.0, 1, r)));
        }

        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 3; // Odd row count (rows [0,1,2] and [3,4,5])
        store.Tool.AutoPathRowSpacing = 1.0;
        store.Tool.AutoPathAlignmentMode = (int)AutoPathAlignmentMode.Auto; // Odd -> OnRow (E = 1.0 and E = 4.0)

        var svc = new AutoPathGuidanceService(store);
        var snap = svc.Enable(rows, "ap-align");
        Assert.That(snap.Passes, Has.Count.EqualTo(2));
        Assert.That(snap.Passes[0].Track.Points[0].Easting, Is.EqualTo(1.0).Within(1e-3));
        Assert.That(snap.Passes[1].Track.Points[0].Easting, Is.EqualTo(4.0).Within(1e-3));

        // Nearest pass acquisition when approaching Pass 2 heading South (180 deg) within 1.5 m
        var near = svc.FindNearestPass(rows, new Vec2(4.3, 75.0), headingRadians: Math.PI, maxCaptureDistanceMeters: 1.5, maxHeadingDiffDegrees: 30.0);
        Assert.That(near, Is.Not.Null);
        var found = near!.Value;
        Assert.That(found.Track, Is.SameAs(snap.Passes[1].Track));
        Assert.That(found.IsSameDirection, Is.False);

        // StepPass(-1) moves from Pass 2 -> Pass 1
        var stepped = svc.StepPass(rows, found.Track, delta: -1);
        Assert.That(stepped, Is.Not.Null);
        Assert.That(stepped!.PassNumber, Is.EqualTo(1));
        Assert.That(svc.OwnsTrack(stepped.Track), Is.True);
    }

    [Test]
    public void ToolProfileJson_RoundTripsPhase3AndPhase4AutoPathSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aow-ap-prof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var src = new ConfigurationStore();
            src.Tool.Width = 9.144;
            src.Tool.AutoPathRowCount = 12;
            src.Tool.AutoPathRowSpacing = 0.762;
            src.Tool.AutoPathRowLateralOffset = 0.12;
            src.Tool.AutoPathRowLongitudinalOffset = -1.45;
            src.Tool.AutoPathAlignmentMode = (int)AutoPathAlignmentMode.BetweenRows;
            src.Tool.AutoPathAvoidGuessRows = true;
            src.Tool.AutoPathRowPhaseShift = 4;
            src.Tool.AutoPathShowGuessRows = false;

            ToolProfileJsonService.Save(dir, "12R_CornHead", src);

            var dst = new ConfigurationStore();
            bool ok = ToolProfileJsonService.Load(dir, "12R_CornHead", dst);
            Assert.That(ok, Is.True);
            Assert.That(dst.Tool.AutoPathRowCount, Is.EqualTo(12));
            Assert.That(dst.Tool.AutoPathRowSpacing, Is.EqualTo(0.762).Within(1e-6));
            Assert.That(dst.Tool.AutoPathRowLateralOffset, Is.EqualTo(0.12).Within(1e-6));
            Assert.That(dst.Tool.AutoPathRowLongitudinalOffset, Is.EqualTo(-1.45).Within(1e-6));
            Assert.That(dst.Tool.AutoPathAlignmentMode, Is.EqualTo((int)AutoPathAlignmentMode.BetweenRows));
            Assert.That(dst.Tool.AutoPathAvoidGuessRows, Is.True);
            Assert.That(dst.Tool.AutoPathRowPhaseShift, Is.EqualTo(4));
            Assert.That(dst.Tool.AutoPathShowGuessRows, Is.False);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
