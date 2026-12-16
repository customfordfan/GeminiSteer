// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class ImplementStateEstimatorTests
{
    private const double DegToRad = Math.PI / 180.0;

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    public void MountedImplements_WorkWithoutImplementReceiver_AndFuseOptionalReceiverWhenPresent(
        ImplementLinkageType linkageType)
    {
        var config = new KinematicChainConfig
        {
            LinkageType = linkageType,
            FrontHitchLength = 2.40,
            TractorHitchLength = 1.20,
            ImplementOffset = 0.15
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(10.0, 20.0, 15.0 * DegToRad);

        var terrain = new UniformSlopeSurface(6.0, fallDirectionDeg: 90.0);
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 20);

        // 1. Mounted without implement receiver
        var estNoImplRx = new ImplementStateEstimator(config);
        for (int i = 0; i < 40; i++)
        {
            var slope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(sim.DeltaTimeSec, 0.0, 3.0, slope, slope);
            var (tFix, _) = sim.GenerateFixes(chain, terrain);

            var snap = estNoImplRx.Update(tFix, implementFix: null, commandedSteerAngleDeg: 0.0);
            Assert.That(snap.IsValid, Is.True);
            Assert.That(snap.ShouldDisengageAutoSteer, Is.False);
            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
        }

        Assert.That(estNoImplRx.Current.WorkingPointE, Is.EqualTo(chain.State.WorkingPointE).Within(0.005));
        Assert.That(estNoImplRx.Current.WorkingPointN, Is.EqualTo(chain.State.WorkingPointN).Within(0.005));

        // 2. Mounted WITH optional implement receiver fitted
        chain.Reset(10.0, 20.0, 15.0 * DegToRad);
        sim.Reset();
        var estWithImplRx = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        for (int i = 0; i < 40; i++)
        {
            var slope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(sim.DeltaTimeSec, 0.0, 3.0, slope, slope);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            var snap = estWithImplRx.Update(tFix, iFix, commandedSteerAngleDeg: 0.0);
            Assert.That(snap.IsValid, Is.True);
        }

        Assert.That(estWithImplRx.Current.WorkingPointE, Is.EqualTo(chain.State.WorkingPointE).Within(0.005));
        Assert.That(estWithImplRx.Current.WorkingPointN, Is.EqualTo(chain.State.WorkingPointN).Within(0.005));
    }

    [Test]
    public void AsynchronousMultiRateFusion_50HzTractorAnd10HzImplement_StaysHealthyAndAccurate()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.10,
            ImplementHitchLength = 3.60,
            ToolToPivot = 0.50
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);
        var sim50 = new MultiRateReceiverSimulator(config, updateRateHz: 50);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        // Feed tractor every 20 ms (50 Hz), implement only every 5th tick = 100 ms (10 Hz)
        for (int step = 0; step < 300; step++) // 6 seconds
        {
            double cmdSteer = 3.0 * Math.Sin(step * 0.02 * 0.4);
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);

            chain.Step(0.02, cmdSteer, speedMs: 3.5, tSlope, iSlope);
            var (tFix, iFix) = sim50.GenerateFixes(chain, terrain);

            estimator.UpdateTractorFix(tFix, commandedSteerAngleDeg: cmdSteer);
            if (step % 5 == 0 && iFix.HasValue)
            {
                // Strip implement HeadingRad to confirm position-only implement fusion
                var posOnlyImplFix = iFix.Value with { HeadingRad = 0.0 };
                estimator.UpdateImplementFix(posOnlyImplFix);
            }

            if (step > 5)
            {
                // Between 10 Hz implement fixes, gap is at most 80 ms <= 300 ms limit -> never disengages!
                Assert.That(estimator.Current.ShouldDisengageAutoSteer, Is.False);
                Assert.That(estimator.Current.IsValid, Is.True);
            }
        }

        double wpErrE = estimator.Current.WorkingPointE - chain.State.WorkingPointE;
        double wpErrN = estimator.Current.WorkingPointN - chain.State.WorkingPointN;
        double wpDistErr = Math.Sqrt(wpErrE * wpErrE + wpErrN * wpErrN);

        Assert.That(wpDistErr, Is.LessThan(0.015),
            $"Async 50Hz/10Hz working point error ({wpDistErr * 100:F2} cm) should be < 1.5 cm");
        Assert.That(ImplementJointGeometry.WrapPi(estimator.Current.ImplementHeadingRad - chain.State.ImplementHeadingRad),
            Is.EqualTo(0.0).Within(0.3 * DegToRad));
    }

    [Test]
    public void HillsideWithUnmodeledSoilBiasAndSandyGround_EstimatesBothTractorAndImplementSideslipAngles()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.10,
            ImplementHitchLength = 3.50,
            ToolToPivot = 0.50
        };

        // Simulator runs on hidden loose sandy soil PLUS hidden draft asymmetry bias (unknown to estimator!)
        var chain = new SlidingKinematicChain(config)
        {
            TractorSlipParams = new SlipParameters { Kg = 0.30, Kc = 0.012, Kp = 0.30, SoilBias = 0.018 },
            ImplementSlipParams = new SlipParameters
            {
                Kg = 0.55,
                Kc = 0.025,
                Kp = 0.60,
                SoilStiffness = 0.70,
                SoilBias = 0.032 // ~1.8 deg extra draft bias on top of sandy sidehill slip
            }
        };
        chain.Reset(0.0, 0.0, 0.0);

        // 8 deg side hill + 4% downhill grade (heading South = pi, or fall South)
        var terrain = new SouthwestIowaTerraceField { RidgeHeightM = 0.0, BaseSideHillDeg = 8.0, DownhillGradeRatio = 0.04 };
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 20);

        // Estimator starts with default Nominal loam parameters (zero SoilBias, SoilStiffness = 1.0)
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        for (int step = 0; step < 300; step++) // 15 seconds at 3.5 m/s
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(sim.DeltaTimeSec, commandedSteerAngleDeg: 0.0, speedMs: 3.5, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            var posOnlyImpl = iFix!.Value with { HeadingRad = 0.0 };
            estimator.Update(tFix, posOnlyImpl, commandedSteerAngleDeg: 0.0);
        }

        var snap = estimator.Current;

        // Verify estimator learned both non-zero residuals and converged to true slip angles
        Assert.That(snap.TractorRearSlipDeg, Is.EqualTo(chain.State.TractorRearSlipRad * (180.0 / Math.PI)).Within(0.25),
            "Tractor rear-wheel slip estimate must converge to true hillside + bias slip");
        Assert.That(snap.ImplementSlipDeg, Is.EqualTo(chain.State.ImplementSlipRad * (180.0 / Math.PI)).Within(0.35),
            "Implement slide angle estimate must converge to true sandy + bias slip");
        Assert.That(snap.CrabAngleDeg,
            Is.EqualTo(ImplementJointGeometry.WrapPi(chain.State.ImplementHeadingRad - chain.State.TractorHeadingRad) * (180.0 / Math.PI)).Within(0.20));
    }

    [Test]
    public void ImplementDropoutSafety_BridgesUpTo300Ms_AndDisengagesPast300Ms()
    {
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new UniformSlopeSurface(6.0, fallDirectionDeg: 90.0);
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10); // 100 ms per step
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            MaxImplementFixDropoutSec = 0.30
        });

        // 2 seconds normal operation
        for (int i = 0; i < 20; i++)
        {
            var s = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(0.10, 0.0, 3.0, s, s);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            estimator.Update(tFix, iFix, 0.0);
        }

        Assert.That(estimator.Current.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
        Assert.That(estimator.Current.ShouldDisengageAutoSteer, Is.False);

        // Drop implement fixes for 3 steps (100 ms, 200 ms, 300 ms): must bridge without disengaging!
        for (int dropStep = 1; dropStep <= 3; dropStep++)
        {
            var s = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(0.10, 0.0, 3.0, s, s);
            var (tFix, _) = sim.GenerateFixes(chain, terrain);

            var snap = estimator.Update(tFix, implementFix: null, commandedSteerAngleDeg: 0.0);
            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.BridgingImplementDropout),
                $"At {dropStep * 100} ms dropout, estimator should bridge cleanly");
            Assert.That(snap.IsValid, Is.True);
            Assert.That(snap.ShouldDisengageAutoSteer, Is.False);
        }

        // 4th dropped step (400 ms > 300 ms safety limit): MUST disengage AutoSteer with reason!
        {
            var s = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(0.10, 0.0, 3.0, s, s);
            var (tFix, _) = sim.GenerateFixes(chain, terrain);

            var snap = estimator.Update(tFix, implementFix: null, commandedSteerAngleDeg: 0.0);
            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.ImplementFixLost));
            Assert.That(snap.IsValid, Is.False);
            Assert.That(snap.ShouldDisengageAutoSteer, Is.True);
            Assert.That(snap.SafetyReason, Does.Contain("Implement GPS fix lost"));
        }

        // Next step: implement fix returns -> recovers to Healthy
        {
            var s = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(0.10, 0.0, 3.0, s, s);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            var snap = estimator.Update(tFix, iFix, commandedSteerAngleDeg: 0.0);
            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
            Assert.That(snap.IsValid, Is.True);
            Assert.That(snap.ShouldDisengageAutoSteer, Is.False);
        }
    }

    [Test]
    public void HardwareFailureNonMasking_TractorRtkLost_DedicatedRollLost_AndTongueMismatch_AllDisengage()
    {
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 10);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        // Seed healthy state
        for (int i = 0; i < 10; i++)
        {
            chain.Step(0.1, 0.0, 2.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            estimator.Update(tFix, iFix, 0.0);
        }
        Assert.That(estimator.Current.ShouldDisengageAutoSteer, Is.False);

        // 1. Tractor loses RTK fix
        {
            chain.Step(0.1, 0.0, 2.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            var badTractorFix = tFix with { IsRtkFixed = false };
            var snap = estimator.Update(badTractorFix, iFix, 0.0);

            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.TractorFixOrRtkLost));
            Assert.That(snap.ShouldDisengageAutoSteer, Is.True);
        }

        // Restore healthy fix
        {
            chain.Step(0.1, 0.0, 2.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            Assert.That(estimator.Update(tFix, iFix, 0.0).ShouldDisengageAutoSteer, Is.False);
        }

        // 2. Dedicated implement roll sensor reports NaN / implausible angle (never masked by borrowed roll!)
        {
            chain.Step(0.1, 0.0, 2.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            var badRollImpl = iFix!.Value with { RollRad = double.NaN };
            var snap = estimator.Update(tFix, badRollImpl, 0.0);

            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.RollSensorFault));
            Assert.That(snap.ShouldDisengageAutoSteer, Is.True);
        }

        // Restore healthy fix
        {
            chain.Step(0.1, 0.0, 2.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            Assert.That(estimator.Update(tFix, iFix, 0.0).ShouldDisengageAutoSteer, Is.False);
        }

        // 3. Runaway tongue geometry mismatch (implement antenna jumps 5 m away from physical hitch length)
        {
            chain.Step(0.1, 0.0, 2.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            var detachedImpl = iFix!.Value with { Northing = iFix.Value.Northing - 5.0 };
            var snap = estimator.Update(tFix, detachedImpl, 0.0);

            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.RunawayEstimationError));
            Assert.That(snap.ShouldDisengageAutoSteer, Is.True);
        }
    }

    [Test]
    public void UpdateFromGpsData_LiveRtkPackets_FusesAndEnforcesRtkFixQuality()
    {
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var slope = GroundSlope.FromRollPitchDeg(100.0, rollDeg: 7.5, pitchDeg: -2.0);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        for (int i = 0; i < 20; i++)
        {
            chain.Step(0.05, 0.0, 3.0, slope, slope);
            var (tAntE, tAntN) = chain.GetTractorAntennaPosition(slope.CrossSlopeRad);
            var (iAntE, iAntN) = chain.GetImplementAntennaPosition(slope.CrossSlopeRad);

            var tData = new GpsData
            {
                UtcEpochMs = 10000L + i * 50L,
                FixQuality = 4,
                SatellitesInUse = 18,
                ImuValid = true,
                ImuRoll = slope.RollDeg,
                ImuPitch = slope.PitchDeg,
                ImuYawRate = chain.State.TractorYawRateRadS * (180.0 / Math.PI),
                CurrentPosition = new Position
                {
                    Easting = tAntE,
                    Northing = tAntN,
                    Altitude = 103.0,
                    Heading = chain.State.TractorHeadingRad * (180.0 / Math.PI),
                    Speed = 3.0
                }
            };

            var iData = new GpsData
            {
                UtcEpochMs = 10000L + i * 50L,
                FixQuality = 4,
                SatellitesInUse = 16,
                ImuValid = true,
                ImuRoll = slope.RollDeg,
                ImuPitch = slope.PitchDeg,
                CurrentPosition = new Position
                {
                    Easting = iAntE,
                    Northing = iAntN,
                    Altitude = 102.0,
                    Heading = 0.0,
                    Speed = 3.0
                }
            };

            var snap = estimator.UpdateFromGpsData(tData, iData, commandedSteerAngleDeg: 0.0);
            Assert.That(snap.IsValid, Is.True);
            Assert.That(snap.ShouldDisengageAutoSteer, Is.False);
        }

        Assert.That(estimator.Current.WorkingPointE, Is.EqualTo(chain.State.WorkingPointE).Within(0.005));
        Assert.That(estimator.Current.WorkingPointN, Is.EqualTo(chain.State.WorkingPointN).Within(0.005));

        // Degrade tractor FixQuality to RTK Float (5 != 4) -> must disengage!
        var floatTractor = new GpsData
        {
            UtcEpochMs = 12000L,
            FixQuality = 5,
            SatellitesInUse = 18,
            ImuValid = true,
            CurrentPosition = new Position { Easting = 0.0, Northing = 3.0, Speed = 3.0 }
        };
        var degradedSnap = estimator.UpdateFromGpsData(floatTractor, null, 0.0);
        Assert.That(degradedSnap.ShouldDisengageAutoSteer, Is.True);
        Assert.That(degradedSnap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.TractorFixOrRtkLost));
    }
}
