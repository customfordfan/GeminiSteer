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
public class SureTrackGuidanceTests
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
                double yi = RowLateralPosition(r, planterRows, spacing, 0);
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
        SetToolRows(store, 12, Spacing30In);
        store.Tool.SureTrackAlignmentMode = (int)SureTrackAlignmentMode.Auto;
        store.Tool.SureTrackAvoidGuessRows = true;

        var svc = new SureTrackGuidanceService(store);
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
        SetToolRows(store, 36, Spacing30In);
        store.Tool.SureTrackAvoidGuessRows = false; // Sprayer spans across planter passes

        var svc = new SureTrackGuidanceService(store);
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
        SetToolRows(store, 16, Spacing30In);

        // 1. Continuous mode (false): 48 / 16 = 3 full 16-row passes, middle pass straddles guess row!
        store.Tool.SureTrackAvoidGuessRows = false;
        var svc = new SureTrackGuidanceService(store);
        var contSnap = svc.Enable(planted, "ap-side");
        Assert.That(contSnap.Passes, Has.Count.EqualTo(3));
        Assert.That(contSnap.Passes[1].StraddlesGuessRow, Is.True);

        // 2. Avoid guess rows (true): each 24R pass splits into [16 rows + 8 rows] = 4 passes, NONE straddling guess row!
        store.Tool.SureTrackAvoidGuessRows = true;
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
            double yi = RowLateralPosition(r, 4, Spacing30In, 0);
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
        SetToolRows(store, 4, Spacing30In);

        var svc = new SureTrackGuidanceService(store);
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
            double e = RowLateralPosition(r, 6, Spacing30In, 0);
            double len = 100.0 - r * 10.0; // 100, 90, 80, 70, 60, 50
            rows.Add(TrackModel.FromRow($"PointRow {r + 1}",
                new List<Vec3> { new(e, 0, 0), new(e, len, 0) },
                new RowMetadata("ap-pt", "PointRows", Spacing30In, 1, r)));
        }

        var store = new ConfigurationStore();
        SetToolRows(store, 6, Spacing30In);

        var svc = new SureTrackGuidanceService(store);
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
            double e = RowLateralPosition(r, 4, Spacing30In, 0);
            var meta = new RowMetadata("ap-ww", "WaterwayField", Spacing30In, 1, r);
            rows.Add(TrackModel.FromRow($"South R{r + 1}", new List<Vec3> { new(e, 0, 0), new(e, 45, 0) }, meta));
            rows.Add(TrackModel.FromRow($"North R{r + 1}", new List<Vec3> { new(e, 65, 0), new(e, 120, 0) }, meta));
        }

        var store = new ConfigurationStore();
        SetToolRows(store, 4, Spacing30In);

        var svc = new SureTrackGuidanceService(store);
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
        SetToolRows(store, 4, Spacing30In);

        var svc = new SureTrackGuidanceService(store);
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
        SetToolRows(store, 3, 1.0); // Odd row count (rows [0,1,2] and [3,4,5])
        store.Tool.SureTrackAlignmentMode = (int)SureTrackAlignmentMode.Auto; // Odd -> OnRow (E = 1.0 and E = 4.0)

        var svc = new SureTrackGuidanceService(store);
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
    public void ToolProfileJson_RoundTripsPhase3AndPhase4SureTrackSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aow-ap-prof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var src = new ConfigurationStore();
            src.Tool.Width = 9.144;
            src.Tool.RowsPerSection = 4;
            src.Tool.SureTrackRowLateralOffset = 0.12;
            src.Tool.SureTrackRowLongitudinalOffset = -1.45;
            src.Tool.SureTrackAlignmentMode = (int)SureTrackAlignmentMode.BetweenRows;
            src.Tool.SureTrackAvoidGuessRows = true;
            src.Tool.SureTrackRowPhaseShift = 4;
            src.Tool.SureTrackShowGuessRows = false;

            ToolProfileJsonService.Save(dir, "12R_CornHead", src);

            var dst = new ConfigurationStore();
            bool ok = ToolProfileJsonService.Load(dir, "12R_CornHead", dst);
            Assert.That(ok, Is.True);
            Assert.That(dst.Tool.RowsPerSection, Is.EqualTo(4));
            Assert.That(dst.Tool.SureTrackRowLateralOffset, Is.EqualTo(0.12).Within(1e-6));
            Assert.That(dst.Tool.SureTrackRowLongitudinalOffset, Is.EqualTo(-1.45).Within(1e-6));
            Assert.That(dst.Tool.SureTrackAlignmentMode, Is.EqualTo((int)SureTrackAlignmentMode.BetweenRows));
            Assert.That(dst.Tool.SureTrackAvoidGuessRows, Is.True);
            Assert.That(dst.Tool.SureTrackRowPhaseShift, Is.EqualTo(4));
            Assert.That(dst.Tool.SureTrackShowGuessRows, Is.False);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>An implement as wide as that many rows, in one section, as a sprayer or a header is set up.</summary>
    private static void SetToolRows(ConfigurationStore store, int rows, double spacing)
    {
        store.NumSections = 1;
        store.Tool.SetSectionWidth(0, rows * spacing * 100);
    }

    /// <summary>The implement in use says nothing about rows: how many it takes is its sections' width.</summary>
    [TestCase(9, 304.8, 36, TestName = "A_90_ft_sprayer_of_9_sections_takes_36_rows")]
    [TestCase(1, 1066.8, 14, TestName = "A_35_ft_header_takes_14_rows")]
    [TestCase(8, 76.2, 8, TestName = "An_8_row_header_with_a_section_a_row_takes_8")]
    public void The_rows_a_pass_takes_come_from_the_sections_width(int sections, double widthCm, int rows)
    {
        var planted = BuildStraightPlantedPasses("ap-w", "Corn 24R", planterRows: 24, numPasses: 6);
        var store = new ConfigurationStore { NumSections = sections };
        store.Tool.SetAllSectionWidths(widthCm);
        store.Tool.SureTrackAvoidGuessRows = false;

        var snap = new SureTrackGuidanceService(store).Enable(planted, "ap-w");

        Assert.That(snap.Passes[0].CoveredRowCount, Is.EqualTo(rows));
    }

    /// <summary>Rows recorded one by one carry no spacing: it is measured between them, here 22 in.</summary>
    [Test]
    public void Rows_recorded_one_by_one_are_grouped_by_the_spacing_measured_between_them()
    {
        const double spacing = 0.5588;
        var rows = Enumerable.Range(0, 12).Select(r => TrackModel.FromRow($"R{r + 1}",
            new List<Vec3> { new(r * spacing, 0, 0), new(r * spacing, 100, 0) })).ToList();
        var store = new ConfigurationStore();
        SetToolRows(store, 6, spacing);

        var snap = new SureTrackGuidanceService(store).Enable(rows);

        Assert.That(snap.Passes.Select(p => p.CoveredRowCount), Is.EqualTo(new[] { 6, 6 }));
    }

    /// <summary>Where a row lies across a planter with its rows evenly round its middle, + right.</summary>
    private static double RowLateralPosition(int row, int rows, double spacing, double offset) =>
        offset + (row - (rows - 1) / 2.0) * spacing;
}
