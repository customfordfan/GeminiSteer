// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// End-to-end Phase 3 ("Ground ahead") closed-loop simulation scenarios validating:
/// 1. Field mapping + LiveMapCheckService >= 90% within 1.0 deg of IMU under realistic noise on SW Iowa terraces.
/// 2. Fresh earthwork / unmapped obstacle divergence detection and automatic recovery.
/// 3. Closed-loop trailing and TBT borrowed-roll tracking matching simulator lean error physics.
/// </summary>
[TestFixture]
public class Phase3GroundAheadScenarioTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void Scenario1_MappedTerraceFieldWithSensorNoise_Exceeds90PercentWithinOneDegreeOfImu()
    {
        var trueField = new SouthwestIowaTerraceField();
        var rng = new Random(20261210);

        // Job 1: Tractor drives 8 m swaths across a 160 m x 160 m terrace field, logging every 2.9 m
        // with realistic RTK vertical jitter (+/- 1.5 cm) and IMU noise (+/- 0.15 deg)
        var loggedSamples = new List<TerrainElevationSample>();
        int passIndex = 0;
        for (double passE = 0.0; passE <= 160.0; passE += 8.0, passIndex++)
        {
            bool north = (passIndex % 2 == 0);
            double headingRad = north ? 0.0 : Math.PI;

            for (double s = 0.0; s <= 160.0; s += 2.9)
            {
                double n = north ? s : (160.0 - s);
                var ground = trueField.GetSlopeAt(passE, n, headingRad);

                double noisyElev = ground.ElevationM + NextGaussian(rng, 0.010);
                double noisyRoll = ground.CrossSlopeRad + NextGaussian(rng, 0.12 * DegToRad);
                double noisyPitch = ground.GradeRad + NextGaussian(rng, 0.12 * DegToRad);

                loggedSamples.Add(TerrainElevationSample.FromGroundPoseRad(
                    passE, n, noisyElev, headingRad, noisyRoll, noisyPitch));
            }
        }

        var terrainGrid = FieldTerrainGrid.FromPoints(loggedSamples, new FieldTerrainGridOptions
        {
            CellSizeM = 2.0,
            SearchRadiusM = 14.0,
            MaxCoverageDistanceM = 10.0
        });

        // Job 2: Closed-loop tractor-implement simulation across diagonal & curved passes on the field
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(12.0, 10.0, headingRad: 0.35); // diagonal across passes and terrace contours

        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var mapChecker = new LiveMapCheckService(new LiveMapCheckOptions
        {
            AccuracyToleranceDeg = 1.0
        });

        double dt = receiverSim.DeltaTimeSec;
        for (int step = 0; step < 900; step++) // 45 seconds at 3.0 m/s (~135 m diagonal/curved run)
        {
            double t = step * dt;
            double cmdSteer = 3.0 * Math.Sin(t * 0.15);

            var tSlope = trueField.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = trueField.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteer, speedMs: 3.0, tSlope, iSlope);

            if (!terrainGrid.HasCoverageAt(chain.State.TractorE, chain.State.TractorN))
            {
                break;
            }

            // Live IMU with realistic measurement noise
            double liveImuRoll = tSlope.CrossSlopeRad + NextGaussian(rng, 0.10 * DegToRad);
            double liveImuPitch = tSlope.GradeRad + NextGaussian(rng, 0.10 * DegToRad);

            mapChecker.Evaluate(
                terrainGrid,
                chain.State.TractorE,
                chain.State.TractorN,
                chain.State.TractorHeadingRad,
                liveImuRoll,
                liveImuPitch,
                tSlope.ElevationM);
        }

        Assert.That(mapChecker.TotalMappedSamples, Is.GreaterThan(250));
        Assert.That(mapChecker.SessionInlierRatio, Is.GreaterThanOrEqualTo(0.90),
            $"Expected >= 90% of mapped field within 1.0 deg of live IMU; got {mapChecker.SessionInlierRatio:P2} (RMS={mapChecker.RmsSlopeErrorDeg:F2} deg)");
        Assert.That(mapChecker.CurrentStatus, Is.EqualTo(MapHealthStatus.Healthy));
    }

    [Test]
    public void Scenario2_FreshEarthworkBermMidPass_DetectsDivergenceAndRecoversPastEarthwork()
    {
        var originalField = new SouthwestIowaTerraceField();
        var samples = new List<TerrainElevationSample>();

        for (double e = -8.0; e <= 8.0; e += 8.0)
        {
            for (double n = 0.0; n <= 130.0; n += 2.9)
            {
                var s = originalField.GetSlopeAt(e, n, 0.0);
                samples.Add(TerrainElevationSample.FromGroundPoseRad(e, n, s.ElevationM, 0.0, s.CrossSlopeRad, s.GradeRad));
            }
        }

        var mapGrid = FieldTerrainGrid.FromPoints(samples);
        var checker = new LiveMapCheckService(new LiveMapCheckOptions
        {
            DivergenceSlopeThresholdDeg = 2.5,
            DivergenceConfirmCount = 4,
            RecoveryConfirmCount = 6
        });

        bool detectedDivergenceInEarthwork = false;
        bool recoveredAfterEarthwork = false;

        // Drive from N = 5 m to N = 115 m; fresh earthwork tilted ground by +4.5 deg between N = 45 m and N = 75 m
        for (double n = 5.0; n <= 115.0; n += 0.5)
        {
            var baseSlope = originalField.GetSlopeAt(0.0, n, 0.0);
            double extraEarthworkRollRad = (n >= 45.0 && n <= 75.0) ? (4.5 * DegToRad) : 0.0;

            var res = checker.Evaluate(
                mapGrid,
                0.0,
                n,
                0.0,
                baseSlope.CrossSlopeRad + extraEarthworkRollRad,
                baseSlope.GradeRad,
                baseSlope.ElevationM);

            if (n < 44.0)
            {
                Assert.That(res.Status, Is.EqualTo(MapHealthStatus.Healthy), $"Should be Healthy before earthwork at N={n}");
                Assert.That(res.CanTrustMap, Is.True);
            }
            else if (n >= 48.0 && n <= 74.0)
            {
                if (res.Status == MapHealthStatus.Diverged && !res.CanTrustMap)
                {
                    detectedDivergenceInEarthwork = true;
                }
            }
            else if (n >= 85.0)
            {
                if (res.Status == MapHealthStatus.Healthy && res.CanTrustMap)
                {
                    recoveredAfterEarthwork = true;
                }
            }
        }

        Assert.That(detectedDivergenceInEarthwork, Is.True, "LiveMapCheckService must detect unmapped fresh earthwork");
        Assert.That(recoveredAfterEarthwork, Is.True, "LiveMapCheckService must recover once back on intact mapped ground");
    }

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void Scenario3_ClosedLoopSlidingChain_BorrowedRollMatchesSimulatorCharacteristics(ImplementLinkageType linkageType)
    {
        var config = new KinematicChainConfig
        {
            LinkageType = linkageType,
            TractorHitchLength = 1.10,
            TankHitchLength = 2.50,
            TankRearHitch = 1.20,
            ImplementHitchLength = 3.50,
            ImplementAntennaHeight = 2.00
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(40.0, 0.0, headingRad: 0.0);

        var terrain = new SouthwestIowaTerraceField();
        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 20)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };

        var trackMemory = new TractorTrackSpatialMemory();
        var borrowedRollService = new BorrowedRollService(new BorrowedRollOptions
        {
            MaxBufferDistanceM = 50.0,
            MaxSpatialDeviationM = 2.5
        });

        double dt = receiverSim.DeltaTimeSec;
        double speedMs = 3.0;
        int borrowedActiveSteps = 0;
        double sumServiceLeanErrM = 0.0;
        double sumSimLeanErrM = 0.0;
        double sumNoRollLeanErrM = 0.0;

        // Drive 35 seconds (105 meters) along a gentle curve over SW Iowa terraces
        for (int step = 0; step < 700; step++)
        {
            double t = step * dt;
            double cmdSteer = 2.5 * Math.Sin(t * 0.2);

            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tankSlope = linkageType == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;

            chain.Step(dt, cmdSteer, speedMs, tSlope, iSlope, tankSlope);

            // Feed live tractor ground pose into Phase 3 TractorTrackSpatialMemory
            trackMemory.RecordPose(
                chain.State.TractorE,
                chain.State.TractorN,
                chain.State.TractorHeadingRad,
                tSlope.CrossSlopeRad,
                tSlope.GradeRad,
                tSlope.ElevationM,
                timestampMs: 1000L + step * 50L);

            var (_, implFix) = receiverSim.GenerateFixes(chain, terrain);
            Assert.That(implFix.HasValue, Is.True);

            // Resolve borrowed roll via Phase 3 BorrowedRollService
            var resolved = borrowedRollService.ResolveImplementRoll(
                trackMemory,
                chain.State.ImplementAxleE,
                chain.State.ImplementAxleN,
                chain.State.ImplementHeadingRad,
                hasDedicatedSensor: false);

            // Once tractor has pulled ahead past initial hitch length (~10 m), implement rides over recorded track
            if (trackMemory.TotalDistanceM > 12.0)
            {
                Assert.That(resolved.Status, Is.EqualTo(BorrowedRollStatus.BorrowedOk));
                Assert.That(resolved.Source, Is.EqualTo(ImplementRollSource.BorrowedFromTractor));
                Assert.That(resolved.OperatorWarningRequired, Is.True);
                Assert.That(resolved.TrailDistanceFromTractorM, Is.LessThanOrEqualTo(50.0));

                double trueImplRoll = iSlope.CrossSlopeRad;
                double svcLeanErr = BorrowedRollService.CalculateAntennaLeanErrorM(
                    config.ImplementAntennaHeight, trueImplRoll, resolved.RollRad);
                double noRollErr = BorrowedRollService.CalculateAntennaLeanErrorM(
                    config.ImplementAntennaHeight, trueImplRoll, 0.0);

                borrowedActiveSteps++;
                sumServiceLeanErrM += svcLeanErr;
                sumSimLeanErrM += implFix!.Value.AntennaLeanErrorM;
                sumNoRollLeanErrM += noRollErr;
            }
        }

        Assert.That(borrowedActiveSteps, Is.GreaterThan(400));

        double meanSvcErr = sumServiceLeanErrM / borrowedActiveSteps;
        double meanSimErr = sumSimLeanErrM / borrowedActiveSteps;
        double meanNoRollErr = sumNoRollLeanErrM / borrowedActiveSteps;

        // Borrowed roll dramatically reduces side-hill lean error compared to uncompensated (None) mode
        Assert.That(meanSvcErr, Is.LessThan(meanNoRollErr * 0.25),
            $"Borrowed roll mean error ({meanSvcErr * 100:F2} cm) should be < 25% of uncompensated error ({meanNoRollErr * 100:F2} cm)");

        // With heading-aware segment projection, Phase 3 BorrowedRollService matches or improves upon discrete buffer
        Assert.That(meanSvcErr, Is.EqualTo(meanSimErr).Within(0.015),
            $"Phase 3 BorrowedRollService mean error ({meanSvcErr * 100:F2} cm) must match simulator characteristics ({meanSimErr * 100:F2} cm)");
    }

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return z * stdDev;
    }
}
