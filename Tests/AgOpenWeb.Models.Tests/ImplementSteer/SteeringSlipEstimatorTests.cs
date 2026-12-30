// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class SteeringSlipEstimatorTests
{
    private const double DegToRad = Math.PI / 180.0;

    [TestCase(10, 0.75)]
    [TestCase(20, 0.75)]
    [TestCase(50, 0.75)]
    [TestCase(20, 0.65)]
    [TestCase(50, 0.85)]
    [TestCase(10, 1.00)]
    public void SandyGroundTurn_MultiRateHeadingOnly_ConvergesWithinTwoPercentOfTrueEta(int rateHz, double trueEta)
    {
        var config = new KinematicChainConfig { Wheelbase = 2.88 };
        var chain = new SlidingKinematicChain(config) { SteeringEfficiencyEta = trueEta };
        // Start near 355 deg so turn crosses 0 / 360 North wraparound boundary
        chain.Reset(0.0, 0.0, 355.0 * DegToRad);

        var estimator = new SteeringSlipEstimator(config);
        double dt = 1.0 / rateHz;
        int steps = rateHz * 4; // 4 seconds

        for (int i = 0; i < steps; i++)
        {
            chain.Step(dt, commandedSteerAngleDeg: 12.0, speedMs: 3.0, GroundSlope.Flat, GroundSlope.Flat);
            estimator.Update(dt, speedMs: 3.0, chain.State.TractorHeadingRad, commandedSteerAngleDeg: 12.0);
        }

        Assert.That(estimator.Current.UpdateCount, Is.GreaterThanOrEqualTo(10));
        Assert.That(estimator.Eta, Is.EqualTo(trueEta).Within(0.02),
            $"At {rateHz} Hz, expected eta={trueEta:F3} within 2% (gate 5%), got {estimator.Eta:F4}");

        if (trueEta < 0.90)
        {
            Assert.That(estimator.Current.IsLooseGroundDetected, Is.True);
        }
    }

    [TestCase(10)]
    [TestCase(20)]
    [TestCase(50)]
    public void NoisyGpsHeadingAndWheelSensor_InDeepSand_StaysWellWithinFivePercentGate(int rateHz)
    {
        const double trueEta = 0.76;
        var rng = new Random(4200 + rateHz);
        var config = new KinematicChainConfig { Wheelbase = 2.95 };
        var chain = new SlidingKinematicChain(config) { SteeringEfficiencyEta = trueEta };
        chain.Reset(0.0, 0.0, 0.0);

        var estimator = new SteeringSlipEstimator(config);
        double dt = 1.0 / rateHz;
        int totalSteps = rateHz * 6;

        for (int i = 0; i < totalSteps; i++)
        {
            double cmdSteer = 10.0;
            chain.Step(dt, cmdSteer, speedMs: 3.2, GroundSlope.Flat, GroundSlope.Flat);

            double noisyHeading = ImplementJointGeometry.NormalizeAngle(
                chain.State.TractorHeadingRad + NextGaussian(rng, 0.10 * DegToRad));
            double noisyWasDeg = chain.State.SteerAngleDeg + NextGaussian(rng, 0.15);

            estimator.Update(
                dt,
                speedMs: 3.2,
                tractorHeadingRad: noisyHeading,
                commandedSteerAngleDeg: cmdSteer,
                wheelAngleSensorDeg: noisyWasDeg);
        }

        Assert.That(estimator.Eta, Is.EqualTo(trueEta).Within(0.03),
            $"Noisy {rateHz} Hz sand test: expected {trueEta:F2} within 5% gate, got {estimator.Eta:F4}");
        Assert.That(estimator.Current.IsLooseGroundDetected, Is.True);
    }

    [Test]
    public void DirectImuYawRatePath_ConvergesRapidlyAndFiltersGyroNoise()
    {
        const double trueEta = 0.80;
        var rng = new Random(99);
        var config = new KinematicChainConfig { Wheelbase = 2.88 };
        var chain = new SlidingKinematicChain(config) { SteeringEfficiencyEta = trueEta };
        chain.Reset(0.0, 0.0, 0.0);

        var estimator = new SteeringSlipEstimator(config);
        const double dt = 0.05; // 20 Hz

        for (int i = 0; i < 60; i++) // 3 seconds
        {
            chain.Step(dt, commandedSteerAngleDeg: 11.0, speedMs: 3.5, GroundSlope.Flat, GroundSlope.Flat);
            double noisyImuYaw = chain.State.TractorYawRateRadS + NextGaussian(rng, 0.20 * DegToRad);

            estimator.Update(
                dt,
                speedMs: 3.5,
                tractorHeadingRad: chain.State.TractorHeadingRad,
                commandedSteerAngleDeg: 11.0,
                wheelAngleSensorDeg: chain.State.SteerAngleDeg,
                measuredImuYawRateRadS: noisyImuYaw);
        }

        Assert.That(estimator.Eta, Is.EqualTo(trueEta).Within(0.02));
    }

    [Test]
    public void StraightDrivingAndActuatorSlewEntry_DoesNotFalselyTriggerWashout()
    {
        var config = new KinematicChainConfig
        {
            Wheelbase = 2.88,
            SteerRateLimitDegS = 35.0,
            SteerLagSeconds = 0.12
        };

        var chain = new SlidingKinematicChain(config) { SteeringEfficiencyEta = 1.0 };
        chain.Reset(0.0, 0.0, 0.0);

        var estimator = new SteeringSlipEstimator(config);
        const double dt = 0.05;

        // 1. Straight driving for 5 seconds with small heading jitter
        var rng = new Random(123);
        for (int i = 0; i < 100; i++)
        {
            chain.Step(dt, commandedSteerAngleDeg: 0.0, speedMs: 4.0, GroundSlope.Flat, GroundSlope.Flat);
            double noisyHeading = ImplementJointGeometry.NormalizeAngle(
                chain.State.TractorHeadingRad + NextGaussian(rng, 0.12 * DegToRad));
            estimator.Update(dt, 4.0, noisyHeading, commandedSteerAngleDeg: 0.0);
        }

        Assert.That(estimator.Current.UpdateCount, Is.EqualTo(0), "Zero steer on straight pass must not update eta");
        Assert.That(estimator.Eta, Is.EqualTo(1.0));

        // 2. Sudden step command to 25 deg on firm ground (eta = 1.0): actuator slew must not look like wheel slip
        for (int i = 0; i < 40; i++)
        {
            chain.Step(dt, commandedSteerAngleDeg: 25.0, speedMs: 3.0, GroundSlope.Flat, GroundSlope.Flat);
            estimator.Update(dt, 3.0, chain.State.TractorHeadingRad, commandedSteerAngleDeg: 25.0);
        }

        Assert.That(estimator.Eta, Is.EqualTo(1.0).Within(0.02));
        Assert.That(estimator.Current.IsLooseGroundDetected, Is.False);
    }

    [Test]
    public void SoilPatchTransition_FirmToSandAndBackToFirm_TracksBothTransitionsWithinFivePercent()
    {
        var config = new KinematicChainConfig { Wheelbase = 2.88 };
        var chain = new SlidingKinematicChain(config) { SteeringEfficiencyEta = 1.0 };
        chain.Reset(0.0, 0.0, 0.0);

        var estimator = new SteeringSlipEstimator(config);
        const double dt = 0.05; // 20 Hz

        // Phase A: Firm soil (eta = 1.0) for 3 s
        for (int i = 0; i < 60; i++)
        {
            chain.Step(dt, 12.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            estimator.Update(dt, 3.0, chain.State.TractorHeadingRad, 12.0);
        }
        Assert.That(estimator.Eta, Is.EqualTo(1.0).Within(0.02));

        // Phase B: Enter loose sand blow-out (eta = 0.72) for 4 s
        chain.SteeringEfficiencyEta = 0.72;
        for (int i = 0; i < 80; i++)
        {
            chain.Step(dt, -12.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            estimator.Update(dt, 3.0, chain.State.TractorHeadingRad, -12.0);
        }
        Assert.That(estimator.Eta, Is.EqualTo(0.72).Within(0.035));
        Assert.That(estimator.Current.IsLooseGroundDetected, Is.True);

        // Phase C: Re-enter firm loam (eta = 0.98) for 5 s
        chain.SteeringEfficiencyEta = 0.98;
        for (int i = 0; i < 100; i++)
        {
            chain.Step(dt, 12.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            estimator.Update(dt, 3.0, chain.State.TractorHeadingRad, 12.0);
        }
        Assert.That(estimator.Eta, Is.EqualTo(0.98).Within(0.035));
        Assert.That(estimator.Current.IsLooseGroundDetected, Is.False);
    }

    [Test]
    public void CornerExitSmallWheelAngleWithHitchYawDisturbance_DoesNotCorruptEtaAboveMaxBound()
    {
        var config = new KinematicChainConfig { Wheelbase = 3.05, MaxSteerAngleDeg = 38.0 };
        var estimator = new SteeringSlipEstimator(config);
        const double dt = 0.05;
        const double speedMs = 1.79; // 4 mph

        // Establish valid firm/average baseline during a steady right turn
        double heading = 0.0;
        for (int i = 0; i < 40; i++)
        {
            double kinRate = (speedMs / config.Wheelbase) * Math.Tan(18.0 * DegToRad);
            double measRate = 0.80 * kinRate;
            heading = ImplementJointGeometry.NormalizeAngle(heading + measRate * dt);
            estimator.Update(dt, speedMs, heading, commandedSteerAngleDeg: 18.0, wheelAngleSensorDeg: 18.0, measuredImuYawRateRadS: measRate);
        }
        double etaBeforeExit = estimator.Eta;
        Assert.That(etaBeforeExit, Is.InRange(0.70, 0.90));

        // Simulate corner exit: small wheel angle (<= 4 deg) perturbed by a large straightening hitch yaw moment
        for (int i = 0; i < 30; i++)
        {
            double smallWheelDeg = 3.0;
            double kinRate = (speedMs / config.Wheelbase) * Math.Tan(smallWheelDeg * DegToRad);
            double disturbedImuYaw = 1.9 * kinRate;
            heading = ImplementJointGeometry.NormalizeAngle(heading + disturbedImuYaw * dt);
            estimator.Update(dt, speedMs, heading, commandedSteerAngleDeg: smallWheelDeg, wheelAngleSensorDeg: smallWheelDeg, measuredImuYawRateRadS: disturbedImuYaw);
        }

        Assert.That(estimator.Eta, Is.EqualTo(etaBeforeExit).Within(1e-6),
            "Small corner-exit wheel angles (<= 4 deg) must not update eta under hitch yaw disturbances");
        Assert.That(estimator.Eta, Is.LessThanOrEqualTo(1.08));
        Assert.That(estimator.Options.MaxEta, Is.EqualTo(1.08));
    }

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2) * stdDev;
    }
}
