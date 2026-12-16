// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class LiveMapCheckServiceTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void NullTerrainOrInvalidImu_ReturnsUnavailableAndZeroTrust()
    {
        var svc = new LiveMapCheckService();
        var terrain = new UniformSlopeSurface(8.0, 90.0);

        var resNull = svc.Evaluate(null, 0.0, 0.0, 0.0, 0.0);
        Assert.That(resNull.Status, Is.EqualTo(MapHealthStatus.Unavailable));
        Assert.That(resNull.CanTrustMap, Is.False);
        Assert.That(resNull.TrustWeight, Is.EqualTo(0.0));

        var resBadImu = svc.Evaluate(terrain, 0.0, 0.0, 0.0, 8.0 * DegToRad, imuValid: false);
        Assert.That(resBadImu.Status, Is.EqualTo(MapHealthStatus.Unavailable));
        Assert.That(resBadImu.CanTrustMap, Is.False);
    }

    [Test]
    public void OutsideMappedCoverage_ReturnsUnmappedWithoutPollutingSessionAccuracy()
    {
        var samples = new[]
        {
            TerrainElevationSample.FromGroundPoseDeg(0.0, 0.0, 100.0, 0.0, 5.0, 0.0),
            TerrainElevationSample.FromGroundPoseDeg(0.0, 3.0, 100.0, 0.0, 5.0, 0.0),
        };
        var grid = FieldTerrainGrid.FromPoints(samples, new FieldTerrainGridOptions { MaxCoverageDistanceM = 5.0 });
        var svc = new LiveMapCheckService();

        // Check inside mapped region
        var mappedRes = svc.Evaluate(grid, 0.0, 1.5, 0.0, 5.0 * DegToRad, 0.0);
        Assert.That(mappedRes.Status, Is.EqualTo(MapHealthStatus.Healthy));
        Assert.That(svc.TotalMappedSamples, Is.EqualTo(1));

        // Check far outside mapped region
        var unmappedRes = svc.Evaluate(grid, 50.0, 50.0, 0.0, 12.0 * DegToRad, 0.0);
        Assert.That(unmappedRes.Status, Is.EqualTo(MapHealthStatus.Unmapped));
        Assert.That(unmappedRes.CanTrustMap, Is.False);
        Assert.That(unmappedRes.TrustWeight, Is.EqualTo(0.0));
        Assert.That(svc.TotalMappedSamples, Is.EqualTo(1), "Unmapped points must not corrupt mapped accuracy statistics");
        Assert.That(svc.SessionInlierRatio, Is.EqualTo(1.0));
    }

    [Test]
    public void SingleTransientBump_DoesNotLatchDivergence()
    {
        var terrain = new UniformSlopeSurface(8.0, 90.0);
        var svc = new LiveMapCheckService(new LiveMapCheckOptions
        {
            DivergenceSlopeThresholdDeg = 2.5,
            GrossSpikeThresholdDeg = 6.0,
            DivergenceConfirmCount = 4
        });

        // Normal driving
        for (int i = 0; i < 10; i++)
        {
            var ok = svc.Evaluate(terrain, 0.0, i * 0.5, 0.0, 8.0 * DegToRad, 0.0);
            Assert.That(ok.Status, Is.EqualTo(MapHealthStatus.Healthy));
            Assert.That(ok.TrustWeight, Is.EqualTo(1.0));
        }

        // Two transient ticks hitting a clod (+3.2 deg bump, below 6 deg gross spike and < 4 confirm count)
        var bump1 = svc.Evaluate(terrain, 0.0, 5.5, 0.0, 11.2 * DegToRad, 0.0);
        var bump2 = svc.Evaluate(terrain, 0.0, 6.0, 0.0, 11.1 * DegToRad, 0.0);
        Assert.That(bump1.Status, Is.EqualTo(MapHealthStatus.Healthy));
        Assert.That(bump2.Status, Is.EqualTo(MapHealthStatus.Healthy));
        Assert.That(bump2.TrustWeight, Is.LessThan(1.0)); // tapered during bump

        // Next tick back on smooth ground restores full weight immediately
        var recovered = svc.Evaluate(terrain, 0.0, 6.5, 0.0, 8.0 * DegToRad, 0.0);
        Assert.That(recovered.Status, Is.EqualTo(MapHealthStatus.Healthy));
        Assert.That(recovered.TrustWeight, Is.EqualTo(1.0));
    }

    [Test]
    public void SustainedEarthworkDivergence_LatchesDivergedAndRecoversAfterHysteresis()
    {
        var terrain = new UniformSlopeSurface(8.0, 90.0);
        var svc = new LiveMapCheckService(new LiveMapCheckOptions
        {
            DivergenceSlopeThresholdDeg = 2.5,
            DivergenceConfirmCount = 4,
            RecoveryConfirmCount = 5
        });

        // 4 consecutive ticks with 3.5 deg mismatch (fresh terrace rebuild)
        LiveMapCheckResult res = default;
        for (int i = 0; i < 4; i++)
        {
            res = svc.Evaluate(terrain, 0.0, i * 0.5, 0.0, 4.5 * DegToRad, 0.0);
        }

        Assert.That(res.Status, Is.EqualTo(MapHealthStatus.Diverged));
        Assert.That(res.CanTrustMap, Is.False);
        Assert.That(res.TrustWeight, Is.EqualTo(0.0));

        // First 4 accurate ticks stay latched in Diverged (recovery hysteresis)
        for (int i = 0; i < 4; i++)
        {
            var hold = svc.Evaluate(terrain, 0.0, 10.0 + i * 0.5, 0.0, 8.0 * DegToRad, 0.0);
            Assert.That(hold.Status, Is.EqualTo(MapHealthStatus.Diverged));
        }

        // 5th accurate tick recovers back to Healthy
        var healthyAgain = svc.Evaluate(terrain, 0.0, 12.5, 0.0, 8.0 * DegToRad, 0.0);
        Assert.That(healthyAgain.Status, Is.EqualTo(MapHealthStatus.Healthy));
        Assert.That(healthyAgain.CanTrustMap, Is.True);
        Assert.That(healthyAgain.TrustWeight, Is.EqualTo(1.0));
    }

    [Test]
    public void GrossObstacleSpike_TripsImmediateDivergenceOnFirstSample()
    {
        var terrain = FlatTerrainSurface.Instance;
        var svc = new LiveMapCheckService(new LiveMapCheckOptions { GrossSpikeThresholdDeg = 6.0 });

        // Unmapped steep ditch/berm of 7.5 deg on flat map
        var spike = svc.Evaluate(terrain, 0.0, 0.0, 0.0, 7.5 * DegToRad, 0.0);

        Assert.That(spike.Status, Is.EqualTo(MapHealthStatus.Diverged));
        Assert.That(spike.CanTrustMap, Is.False);
        Assert.That(spike.TrustWeight, Is.EqualTo(0.0));
    }

    [Test]
    public void DegradedRollingWindow_FlagsDegradedWhenInlierRatioFallsBelowThreshold()
    {
        var terrain = FlatTerrainSurface.Instance;
        var svc = new LiveMapCheckService(new LiveMapCheckOptions
        {
            AccuracyToleranceDeg = 1.0,
            DivergenceSlopeThresholdDeg = 3.0,
            MinSamplesForStatisticalCheck = 10,
            MinHealthyInlierRatio = 0.80
        });

        // Feed 12 samples with 1.8 deg error (> 1.0 deg tolerance, < 3.0 deg acute divergence)
        LiveMapCheckResult last = default;
        for (int i = 0; i < 12; i++)
        {
            last = svc.Evaluate(terrain, 0.0, i * 0.5, 0.0, 1.8 * DegToRad, 0.0);
        }

        Assert.That(last.Status, Is.EqualTo(MapHealthStatus.Degraded));
        Assert.That(last.CanTrustMap, Is.False);
        Assert.That(svc.RollingInlierRatio, Is.EqualTo(0.0));
    }
}
