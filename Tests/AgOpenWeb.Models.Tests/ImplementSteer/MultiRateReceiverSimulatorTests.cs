// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class MultiRateReceiverSimulatorTests
{
    private const double Tolerance = 1e-4;

    [TestCase(10, 0.100, 100)]
    [TestCase(20, 0.050, 50)]
    [TestCase(50, 0.020, 20)]
    public void MultiRate_DeltaTimeAndEpoch_AccuratelyTrackRate(int rateHz, double expectedDtSec, long expectedEpochStepMs)
    {
        var config = new KinematicChainConfig();
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        sim.Reset(startEpochMs: 10000);

        Assert.That(sim.DeltaTimeSec, Is.EqualTo(expectedDtSec).Within(Tolerance));

        var (fix1T, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        var (fix2T, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);

        Assert.That(fix1T.UtcEpochMs, Is.EqualTo(10000 + expectedEpochStepMs));
        Assert.That(fix2T.UtcEpochMs, Is.EqualTo(10000 + 2 * expectedEpochStepMs));
    }

    [Test]
    public void ImplementRollSource_SensorMode_HasZeroLeanError()
    {
        var config = new KinematicChainConfig { ImplementAntennaHeight = 2.0 };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10)
        {
            ImplementRollMode = ImplementRollSource.Sensor
        };

        // 8 degree side hill
        var slopeSurf = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);

        var (_, implFix) = sim.GenerateFixes(chain, slopeSurf);

        Assert.That(implFix.HasValue, Is.True);
        Assert.That(implFix!.Value.RollSource, Is.EqualTo(ImplementRollSource.Sensor));
        Assert.That(implFix.Value.RollDeg, Is.EqualTo(8.0).Within(0.01));
        Assert.That(implFix.Value.AntennaLeanErrorM, Is.EqualTo(0.0));
    }

    [Test]
    public void ImplementRollSource_BorrowedRoll_MatchesGateSpecificationErrors()
    {
        // Specification requirement:
        // Antenna height = 2.0 m
        // 2 deg roll diff -> ~7 cm error (0.0698 m)
        // 5 deg roll diff -> ~17 cm error (0.1743 m)
        var config = new KinematicChainConfig
        {
            TractorHitchLength = 1.0,
            ImplementHitchLength = 4.0,
            ImplementAntennaHeight = 2.00
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0); // Facing North

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };

        // Case A: 2 degrees difference
        // Seed track buffer at implement's position (N = -5.0) with roll = 6 deg
        sim.TrackBuffer.AddFix(
            easting: 0.0,
            northing: -5.0,
            rollRad: 6.0 * (Math.PI / 180.0), // 6 deg borrowed
            pitchRad: 0.0,
            elevationM: 100.0,
            timestampMs: 1000);

        // Ground at implement position is currently 8 deg (2 deg difference)
        var terrain2DegDiff = new UniformSlopeSurface(8.0, 90.0);
        var (_, implFix2) = sim.GenerateFixes(chain, terrain2DegDiff);

        Assert.That(implFix2.HasValue, Is.True);
        Assert.That(implFix2!.Value.RollSource, Is.EqualTo(ImplementRollSource.BorrowedFromTractor));
        // Error = 2.0 * sin(2 deg) = 0.069798 m ~= 7 cm
        Assert.That(implFix2.Value.AntennaLeanErrorM, Is.EqualTo(0.0698).Within(0.001));

        // Case B: 5 degrees difference
        sim.Reset();
        sim.ImplementRollMode = ImplementRollSource.BorrowedFromTractor;
        sim.TrackBuffer.AddFix(
            easting: 0.0,
            northing: -5.0,
            rollRad: 3.0 * (Math.PI / 180.0), // 3 deg borrowed vs 8 deg true = 5 deg diff
            pitchRad: 0.0,
            elevationM: 100.0,
            timestampMs: 1000);

        var (_, implFix5) = sim.GenerateFixes(chain, terrain2DegDiff);
        // Error = 2.0 * sin(5 deg) = 0.17431 m ~= 17 cm
        Assert.That(implFix5!.Value.AntennaLeanErrorM, Is.EqualTo(0.1743).Within(0.001));
    }

    [Test]
    public void ImplementRollSource_None_IncursFullRollLeanError()
    {
        var config = new KinematicChainConfig { ImplementAntennaHeight = 2.00 };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10)
        {
            ImplementRollMode = ImplementRollSource.None
        };

        var slopeSurf = new UniformSlopeSurface(8.0, 90.0);
        var (_, implFix) = sim.GenerateFixes(chain, slopeSurf);

        Assert.That(implFix.HasValue, Is.True);
        Assert.That(implFix!.Value.RollRad, Is.EqualTo(0.0));
        double expectedError = 2.00 * Math.Sin(8.0 * (Math.PI / 180.0));
        Assert.That(implFix.Value.AntennaLeanErrorM, Is.EqualTo(expectedError).Within(Tolerance));
    }

    [Test]
    public void ImplementReceiverOutage_BridgesUpToSpecifiedDuration()
    {
        var config = new KinematicChainConfig();
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10)
        {
            SimulatedImplementFixDropSec = 0.30 // 300 ms outage = 3 fixes at 10 Hz
        };

        // Fix 1, 2, 3 should have null implement fix
        for (int i = 1; i <= 3; i++)
        {
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            Assert.That(tFix.IsRtkFixed, Is.True);
            Assert.That(iFix.HasValue, Is.False, $"Step {i} should be dropped");
        }

        // Fix 4: outage has passed, implement receiver resumes
        var (tFix4, iFix4) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        Assert.That(tFix4.IsRtkFixed, Is.True);
        Assert.That(iFix4.HasValue, Is.True, "Step 4 should be restored");
    }
}
