// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class TerrainMapHealerTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void WendlandHermiteHeal_ReshapedPlanarSection_UpdatesElevationAndGradientWithoutBrushEdgeSlopeArtifact()
    {
        // Build an initially flat 60 m x 60 m mapped grid
        var samples = new List<TerrainElevationSample>();
        for (double e = -20.0; e <= 20.0; e += 4.0)
        {
            for (double n = 0.0; n <= 60.0; n += 3.0)
            {
                samples.Add(TerrainElevationSample.FromGroundPoseDeg(e, n, 100.0, 0.0, 0.0, 0.0));
            }
        }

        var grid = FieldTerrainGrid.FromPoints(samples);

        // Suppose ground elevation dropped uniformly by -0.60 m along E = 0, while cross-slope stayed 0.0 deg!
        // Naive elevation-only stamping would create a fake ~7 deg East/West cliff at the brush edge (E = +/- 2.5 m).
        // Wendland C2 Hermite healing updates _dzDe and _dzDn directly so cross-slope stays strictly 0.0 deg everywhere!
        for (double n = 10.0; n <= 50.0; n += 0.5)
        {
            grid.ApplyLocalHermiteHeal(
                easting: 0.0,
                northing: n,
                elevationM: 99.40,
                dzDe: 0.0,
                dzDn: 0.0,
                elevationRadiusM: 4.5,
                gradientRadiusM: 3.8,
                gain: 0.50);
        }

        Assert.That(grid.HealedStampCount, Is.GreaterThan(70));
        Assert.That(grid.TryGetElevation(0.0, 30.0, out double centerElev), Is.True);
        Assert.That(centerElev, Is.EqualTo(99.40).Within(0.01));

        // Probe across the brush boundary from E = -6 m to +6 m: cross-slope must remain 0.0 deg everywhere!
        for (double e = -6.0; e <= 6.0; e += 0.5)
        {
            Assert.That(grid.TryGetSlopeAt(e, 30.0, headingRad: 0.0, out var slope), Is.True);
            Assert.That(slope.RollDeg, Is.EqualTo(0.0).Within(1e-6),
                $"Expected zero brush-edge slope artifact at E={e:F1} m, got {slope.RollDeg:F4} deg");
            Assert.That(slope.PitchDeg, Is.EqualTo(0.0).Within(1e-6));
        }
    }

    [Test]
    public void TransientRockAndClodBumps_UnderSustainedThreshold_AreRejectedWithZeroGridModification()
    {
        var baseField = new UniformSlopeSurface(slopeAngleDeg: 6.0, fallDirectionDeg: 90.0);
        var grid = BuildGridFromSurface(baseField, minE: -12, maxE: 12, minN: 0, maxN: 80);
        var healer = new TerrainMapHealer(new TerrainMapHealerOptions
        {
            CommitLagDistanceM = 5.0
        });

        // Drive from N = 5 m to N = 70 m with two brief sharp rocks strictly < 1.0 m long (0.50 m and 0.75 m long, +5.5 deg tilt + 18 cm bump)
        for (double n = 5.0; n <= 70.0; n += 0.125)
        {
            var truth = baseField.GetSlopeAt(0.0, n, 0.0);
            bool onRock1 = n >= 20.0 && n <= 20.50; // 0.50 m rock
            bool onRock2 = n >= 45.0 && n <= 45.75; // 0.75 m gopher mound
            double extraRoll = (onRock1 || onRock2) ? (5.5 * DegToRad) : 0.0;
            double extraElev = (onRock1 || onRock2) ? 0.18 : 0.0;

            healer.Observe(
                grid,
                easting: 0.0,
                northing: n,
                headingRad: 0.0,
                liveRollRad: truth.CrossSlopeRad + extraRoll,
                livePitchRad: truth.GradeRad,
                liveGroundElevationM: truth.ElevationM + extraElev);
        }

        healer.FlushPass(grid);

        Assert.That(healer.TotalHealedStamps, Is.EqualTo(0), "Transient rocks/mounds < 1.0 m must NEVER modify the 3D field map");
        Assert.That(grid.HealedStampCount, Is.EqualTo(0));
        Assert.That(healer.RejectedBumpSampleCount, Is.GreaterThanOrEqualTo(8));

        // Verify map at rock locations is 100% untouched
        var afterRock1 = grid.GetSlopeAt(0.0, 20.25, 0.0);
        Assert.That(afterRock1.RollDeg, Is.EqualTo(6.0).Within(0.05));
    }

    [Test]
    public void SustainedNarrowFeature_OneMeterOrLonger_IsConfirmedAndHealedIntoMap()
    {
        var baseField = new UniformSlopeSurface(slopeAngleDeg: 6.0, fallDirectionDeg: 90.0);
        var grid = BuildGridFromSurface(baseField, minE: -12, maxE: 12, minN: 0, maxN: 60);
        var healer = new TerrainMapHealer();

        // Drive from N = 5 m to N = 50 m with a sustained 1.25 m ground reshape (>= 1.0 m threshold)
        for (double n = 5.0; n <= 50.0; n += 0.125)
        {
            var truth = baseField.GetSlopeAt(0.0, n, 0.0);
            bool inReshapedGround = n >= 25.0 && n <= 26.25;
            double extraRoll = inReshapedGround ? (4.5 * DegToRad) : 0.0;
            double extraElev = inReshapedGround ? 0.18 : 0.0;

            healer.Observe(
                grid,
                easting: 0.0,
                northing: n,
                headingRad: 0.0,
                liveRollRad: truth.CrossSlopeRad + extraRoll,
                livePitchRad: truth.GradeRad,
                liveGroundElevationM: truth.ElevationM + extraElev);
        }

        healer.FlushPass(grid);

        Assert.That(healer.TotalHealedStamps, Is.GreaterThan(0), "Sustained ground changes >= 1.0 m must confirm and heal into the 3D field map");
        Assert.That(grid.HealedStampCount, Is.GreaterThan(0));
        Assert.That(grid.GetSlopeAt(0.0, 25.6, 0.0).RollDeg, Is.GreaterThan(7.0));
    }

    [Test]
    public void WashboardAlternatingChatter_FailsDirectionalCoherence_DoesNotCorruptSmoothFieldMap()
    {
        var baseField = new UniformSlopeSurface(slopeAngleDeg: 5.0, fallDirectionDeg: 90.0);
        var grid = BuildGridFromSurface(baseField, minE: -10, maxE: 10, minN: 0, maxN: 60);
        var healer = new TerrainMapHealer(new TerrainMapHealerOptions
        {
            SensorSmoothingLengthM = 0.05, // minimal smoothing so alternating +/- 4 deg chatter hits detector raw
            MinDirectionalCoherence = 0.55
        });

        int stepIdx = 0;
        for (double n = 5.0; n <= 50.0; n += 0.125, stepIdx++)
        {
            var truth = baseField.GetSlopeAt(0.0, n, 0.0);
            bool inWashboard = n >= 15.0 && n <= 30.0;
            double chatterRad = inWashboard ? ((stepIdx % 2 == 0 ? 4.0 : -4.0) * DegToRad) : 0.0;

            healer.Observe(
                grid,
                0.0,
                n,
                0.0,
                truth.CrossSlopeRad + chatterRad,
                truth.GradeRad,
                truth.ElevationM);
        }

        healer.FlushPass(grid);

        Assert.That(healer.TotalHealedStamps, Is.EqualTo(0),
            "Zero-mean alternating washboard roughness should fail directional coherence and leave smooth map intact");
    }

    [Test]
    public void SustainedEarthwork_NewlyCutTerraceAndDirectoryRoundTrip_HealsAccuratelyForSubsequentPasses()
    {
        // Initial field map is a simple inclined plane (before farmer cut a new contour terrace ridge at N = 50 m)
        var oldSurface = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };
        var reshapedSurface = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.85,
            TerraceSpacingM = 34.0,
            TerraceCenterE = 40.0,
            TerraceCenterN = 0.0
        };

        var grid = BuildGridFromSurface(oldSurface, minE: -12, maxE: 12, minN: 0, maxN: 100);
        var healer = new TerrainMapHealer();

        // Pass 1 drives North along E = 0 across the newly terraced field
        for (double n = 2.0; n <= 96.0; n += 0.25)
        {
            var live = reshapedSurface.GetSlopeAt(0.0, n, 0.0);
            healer.Observe(grid, 0.0, n, 0.0, live.CrossSlopeRad, live.GradeRad, live.ElevationM);
        }
        healer.FlushPass(grid);

        Assert.That(healer.TotalHealedStamps, Is.GreaterThan(100));

        // Verify in-memory healed grid now matches reshaped terrace slopes within 1.0 deg on Pass 2!
        var checker = new LiveMapCheckService(new LiveMapCheckOptions { AccuracyToleranceDeg = 1.0 });
        for (double n = 8.0; n <= 90.0; n += 1.0)
        {
            var live = reshapedSurface.GetSlopeAt(0.0, n, 0.0);
            var check = checker.Evaluate(grid, 0.0, n, 0.0, live.CrossSlopeRad, live.GradeRad, live.ElevationM);
            Assert.That(check.Status, Is.EqualTo(MapHealthStatus.Healthy),
                $"Pass 2 should see Healthy healed map at N={n:F1} m (slope err = {check.SlopeErrorMagnitudeDeg:F2} deg)");
        }
        Assert.That(checker.SessionInlierRatio, Is.GreaterThanOrEqualTo(0.92));

        // Save healed map to field directory and reload for future field operation (e.g. planting -> spraying)
        string tempDir = Path.Combine(Path.GetTempPath(), "aow-phase6-heal-" + Guid.NewGuid().ToString("N"));
        try
        {
            grid.SaveToFieldDirectory(tempDir, referenceLatitude: 41.25, referenceLongitude: -95.15);
            var reloaded = FieldTerrainGrid.LoadFromFieldDirectory(tempDir);

            var reloadChecker = new LiveMapCheckService(new LiveMapCheckOptions { AccuracyToleranceDeg = 1.0 });
            for (double n = 10.0; n <= 88.0; n += 1.5)
            {
                var live = reshapedSurface.GetSlopeAt(0.0, n, 0.0);
                var res = reloadChecker.Evaluate(reloaded, 0.0, n, 0.0, live.CrossSlopeRad, live.GradeRad, live.ElevationM);
                Assert.That(res.CanTrustMap, Is.True);
            }
            Assert.That(reloadChecker.SessionInlierRatio, Is.GreaterThanOrEqualTo(0.90),
                $"Reloaded elevation.csv after map healing achieved {reloadChecker.SessionInlierRatio:P1} within 1.0 deg");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Test]
    public void CausalCommitLag_NeverContaminatesLiveMapCheckAtTractorAxle_WrongMapStaysDivergedEveryTick()
    {
        // Load a completely wrong map (-8 deg opposite hillside) while driving on +8 deg hillside!
        // Even while TerrainMapHealer heals 5.0 m behind the tractor, LiveMapCheckService at the tractor rear axle (0.0 m)
        // must ALWAYS see the unhealed wrong map ahead and keep CanTrustMap == false at EVERY meter of Pass 1!
        var wrongSurface = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 270.0); // falls West (-8 deg roll Northbound)
        var trueSurface = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);   // falls East (+8 deg roll Northbound)

        var grid = BuildGridFromSurface(wrongSurface, minE: -12, maxE: 12, minN: 0, maxN: 100);
        var checker = new LiveMapCheckService();
        var healer = new TerrainMapHealer(); // CommitLagDistanceM = 5.0 m > ElevationHealRadiusM = 4.5 m

        for (double n = 4.0; n <= 92.0; n += 0.25)
        {
            var live = trueSurface.GetSlopeAt(0.0, n, 0.0);
            var checkRes = checker.Evaluate(grid, 0.0, n, 0.0, live.CrossSlopeRad, live.GradeRad, live.ElevationM);
            healer.Observe(grid, 0.0, n, 0.0, live.CrossSlopeRad, live.GradeRad, live.ElevationM);

            Assert.That(checkRes.Status, Is.EqualTo(MapHealthStatus.Diverged),
                $"Wrong map must stay Diverged at N={n:F2} m during Pass 1 despite causal healing behind tractor");
            Assert.That(checkRes.CanTrustMap, Is.False);
            Assert.That(MapSlopePreview.ComputeEffectiveTrust(in checkRes), Is.EqualTo(0.0));
        }

        healer.FlushPass(grid);
        Assert.That(healer.TotalHealedStamps, Is.GreaterThan(200));
    }

    [Test]
    public void UnmappedGapInsideGrid_SustainedDrivingPopulatesMissingCellsAndSmoothlyBlendsBoundaries()
    {
        // Build grid with a deliberate 24 m unmapped gap between N = 35 m and N = 65 m
        var truth = new UniformSlopeSurface(slopeAngleDeg: 7.0, fallDirectionDeg: 90.0);
        var samples = new List<TerrainElevationSample>();
        for (double e = -8.0; e <= 8.0; e += 8.0)
        {
            for (double n = 0.0; n <= 100.0; n += 3.0)
            {
                if (n > 25.0 && n < 75.0) continue; // large unmapped hole in middle (MaxCoverageDistanceM = 10 -> hole 35..65)
                var s = truth.GetSlopeAt(e, n, 0.0);
                samples.Add(TerrainElevationSample.FromGroundPoseRad(e, n, s.ElevationM, 0.0, s.CrossSlopeRad, s.GradeRad));
            }
        }

        var grid = FieldTerrainGrid.FromPoints(samples, new FieldTerrainGridOptions { MaxCoverageDistanceM = 10.0 });
        Assert.That(grid.HasCoverageAt(0.0, 50.0), Is.False, "Center of gap should start unmapped");

        var healer = new TerrainMapHealer(new TerrainMapHealerOptions { FillUnmappedGridGaps = true });
        for (double n = 10.0; n <= 90.0; n += 0.25)
        {
            var s = truth.GetSlopeAt(0.0, n, 0.0);
            healer.Observe(grid, 0.0, n, 0.0, s.CrossSlopeRad, s.GradeRad, s.ElevationM);
        }
        healer.FlushPass(grid);

        Assert.That(grid.HasCoverageAt(0.0, 50.0), Is.True, "Healer should populate sustained unmapped corridor");
        Assert.That(grid.TryGetSlopeAt(0.0, 50.0, 0.0, out var healedGapSlope), Is.True);
        Assert.That(healedGapSlope.RollDeg, Is.EqualTo(7.0).Within(0.15));
    }

    [Test]
    public void TerrainMapHealer_Observe_AllocatesZeroHeapBytesDuringActiveHealing()
    {
        var oldField = FlatTerrainSurface.Instance;
        var newField = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);
        var grid = BuildGridFromSurface(oldField, minE: -10, maxE: 10, minN: 0, maxN: 160);
        var healer = new TerrainMapHealer();

        // Warm up JIT
        for (int i = 0; i < 80; i++)
        {
            double n = 2.0 + i * 0.25;
            var s = newField.GetSlopeAt(0.0, n, 0.0);
            healer.Observe(grid, 0.0, n, 0.0, s.CrossSlopeRad, s.GradeRad, s.ElevationM);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 80; i < 400; i++)
        {
            double n = 2.0 + i * 0.25;
            var s = newField.GetSlopeAt(0.0, n, 0.0);
            healer.Observe(grid, 0.0, n, 0.0, s.CrossSlopeRad, s.GradeRad, s.ElevationM);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(after - before, Is.EqualTo(0), "TerrainMapHealer.Observe must allocate 0 bytes on the real-time path");
    }

    [Test]
    public void MapSlopePreview_SmoothlyBlendsAcrossCoverageBoundaryAndZeroesTrustOnWrongMap()
    {
        var surface = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);
        var grid = BuildGridFromSurface(surface, minE: -8, maxE: 8, minN: 0, maxN: 30);
        var checker = new LiveMapCheckService();

        // 1. Healthy map check yields full trust = 1.0
        var s0 = surface.GetSlopeAt(0.0, 10.0, 0.0);
        var healthyCheck = checker.Evaluate(grid, 0.0, 10.0, 0.0, s0.CrossSlopeRad, s0.GradeRad, s0.ElevationM);
        Assert.That(MapSlopePreview.ComputeEffectiveTrust(in healthyCheck), Is.EqualTo(1.0).Within(1e-6));

        var (liveGe, liveGn) = s0.ToWorldGradient(0.0);
        var ctx = MapSlopePreview.CreateCycleContext(
            grid, in healthyCheck, 0.0, 10.0, 0.0, liveGe, liveGn, regionalDzDe: -0.05, regionalDzDn: 0.0);

        // Walk North from mapped (N = 12 m) smoothly across coverage boundary (N = 40 m) into unmapped (N = 55 m)
        double runGe = liveGe;
        double runGn = liveGn;
        double prevGe = runGe;
        bool usedInside = false;
        bool usedOutside = false;

        for (double n = 12.0; n <= 55.0; n += 1.0)
        {
            var (ge, _, usedMap) = MapSlopePreview.ResolveTractorHorizonGradient(
                grid, in ctx, 0.0, n, stepDistanceM: 1.0, ref runGe, ref runGn);

            if (n <= 28.0 && usedMap) usedInside = true;
            if (n >= 45.0 && usedMap) usedOutside = true;

            // Verify no sudden discontinuity step (> 0.025 gradient jump per 1 m step) across map edge
            Assert.That(Math.Abs(ge - prevGe), Is.LessThan(0.025), $"Discontinuous slope jump at N={n} m");
            prevGe = ge;
        }

        Assert.That(usedInside, Is.True);
        Assert.That(usedOutside, Is.False);

        // 2. Wrong map (> 2.5 deg error on very first sample) immediately drops effective trust to 0.0
        var freshChecker = new LiveMapCheckService();
        var wrongCheck = freshChecker.Evaluate(grid, 0.0, 10.0, 0.0, liveRollRad: -4.0 * DegToRad, livePitchRad: 0.0);
        Assert.That(MapSlopePreview.ComputeEffectiveTrust(in wrongCheck), Is.EqualTo(0.0));
    }

    private static FieldTerrainGrid BuildGridFromSurface(
        ITerrainSurface surface,
        double minE,
        double maxE,
        double minN,
        double maxN)
    {
        var samples = new List<TerrainElevationSample>();
        int pass = 0;
        for (double e = minE; e <= maxE + 1e-6; e += 8.0, pass++)
        {
            double h = (pass % 2 == 0) ? 0.0 : Math.PI;
            for (double n = minN; n <= maxN + 1e-6; n += 2.9)
            {
                var s = surface.GetSlopeAt(e, n, h);
                samples.Add(TerrainElevationSample.FromGroundPoseRad(
                    e, n, s.ElevationM, h, s.CrossSlopeRad, s.GradeRad));
            }
        }

        return FieldTerrainGrid.FromPoints(samples);
    }
}
