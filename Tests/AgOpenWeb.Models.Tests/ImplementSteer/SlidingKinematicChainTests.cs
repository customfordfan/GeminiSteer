// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class SlidingKinematicChainTests
{
    private const double Tolerance = 1e-4;

    [Test]
    public void FrontMounted_Reset_PlacesWorkingPointAheadOfTractor()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.FrontMounted,
            FrontHitchLength = 2.50
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(tractorE: 100.0, tractorN: 200.0, headingRad: 0.0); // Facing North

        Assert.That(chain.State.TractorE, Is.EqualTo(100.0));
        Assert.That(chain.State.TractorN, Is.EqualTo(200.0));
        Assert.That(chain.State.WorkingPointE, Is.EqualTo(100.0).Within(Tolerance));
        Assert.That(chain.State.WorkingPointN, Is.EqualTo(202.5).Within(Tolerance));
        Assert.That(chain.State.ImplementHeadingRad, Is.EqualTo(0.0).Within(Tolerance));
    }

    [Test]
    public void FrontMounted_Step_RigidlyFollowsTractorHeading()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.FrontMounted,
            FrontHitchLength = 2.50
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(100.0, 200.0, 0.0);

        // Turn right at 15 degrees steer
        for (int i = 0; i < 20; i++)
        {
            chain.Step(0.1, commandedSteerAngleDeg: 15.0, speedMs: 2.0, GroundSlope.Flat, GroundSlope.Flat);
        }

        // Heading of implement must identically match tractor heading
        Assert.That(chain.State.ImplementHeadingRad, Is.EqualTo(chain.State.TractorHeadingRad).Within(Tolerance));
        Assert.That(chain.State.ImplementYawRateRadS, Is.EqualTo(chain.State.TractorYawRateRadS).Within(Tolerance));
    }

    [Test]
    public void RearMounted_Reset_PlacesWorkingPointBehindTractorHitch()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.RearMounted,
            TractorHitchLength = 1.10
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(100.0, 200.0, 0.0); // Facing North

        Assert.That(chain.State.WorkingPointE, Is.EqualTo(100.0).Within(Tolerance));
        Assert.That(chain.State.WorkingPointN, Is.EqualTo(198.9).Within(Tolerance)); // 200 - 1.10
        Assert.That(chain.State.ImplementHeadingRad, Is.EqualTo(0.0).Within(Tolerance));
    }

    [Test]
    public void RearMounted_SideHill_CrabsWithTractorRearAxle()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.RearMounted,
            TractorHitchLength = 1.20
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0); // North

        // Side-hill falling right (roll = 8 deg)
        var slope = GroundSlope.FromRollPitchDeg(0.0, rollDeg: 8.0, pitchDeg: 0.0);

        chain.Step(0.1, commandedSteerAngleDeg: 0.0, speedMs: 2.0, slope, slope);

        // Rear mounted implement shares tractor rear slip
        Assert.That(chain.State.TractorRearSlipRad, Is.GreaterThan(0.0));
        Assert.That(chain.State.ImplementSlipRad, Is.EqualTo(chain.State.TractorRearSlipRad).Within(Tolerance));
    }

    [Test]
    public void Trailing_StraightFlatDriving_TracksStraightBehind()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.0,
            ImplementHitchLength = 3.0,
            ToolToPivot = 0.5
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0); // Facing North at origin

        for (int i = 0; i < 50; i++)
        {
            chain.Step(0.1, commandedSteerAngleDeg: 0.0, speedMs: 2.5, GroundSlope.Flat, GroundSlope.Flat);
        }

        // On flat ground with zero steer, implement stays perfectly aligned on E = 0
        Assert.That(chain.State.TractorE, Is.EqualTo(0.0).Within(Tolerance));
        Assert.That(chain.State.ImplementAxleE, Is.EqualTo(0.0).Within(Tolerance));
        Assert.That(chain.State.WorkingPointE, Is.EqualTo(0.0).Within(Tolerance));
        Assert.That(chain.State.ImplementHeadingRad, Is.EqualTo(0.0).Within(Tolerance));
        Assert.That(chain.State.TractorN, Is.GreaterThan(12.0));
    }

    [Test]
    public void Trailing_SideHill_DevelopsCariouSlipAndCrabAngle()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.0,
            ImplementHitchLength = 3.5,
            ToolToPivot = 0.5
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0); // Facing North

        // Side hill of 8 degrees (falling to East / right)
        var slope = GroundSlope.FromRollPitchDeg(0.0, rollDeg: 8.0, pitchDeg: 0.0);

        // Drive straight ahead for 30 seconds to reach steady-state crab angle
        for (int i = 0; i < 300; i++)
        {
            chain.Step(0.1, commandedSteerAngleDeg: 0.0, speedMs: 2.0, slope, slope);
        }

        // Both tractor and implement slip to the right (> 0)
        Assert.That(chain.State.TractorRearSlipRad, Is.GreaterThan(0.0));
        Assert.That(chain.State.ImplementSlipRad, Is.GreaterThan(0.0));

        // Implement axle must slide downhill (to the East, E > 0) relative to tractor track
        Assert.That(chain.State.ImplementAxleE, Is.GreaterThan(0.0));

        // Cariou et al. (2010): In steady state on a side-hill, the implement articulates (crabs)
        // so that dot_psi = 0 => theta_h - psi - beta_I = 0.
        // Therefore, psi - theta = -(beta_I - beta_R) (crab angle opposes net slip).
        double rawDiff = chain.State.ImplementHeadingRad - chain.State.TractorHeadingRad;
        double crabAngleRad = Math.Atan2(Math.Sin(rawDiff), Math.Cos(rawDiff));
        Assert.That(crabAngleRad, Is.LessThan(0.0), "Implement should crab towards the uphill side to oppose side-slip");
    }

    [Test]
    public void TowBetweenTractor_Step_SimulatesBothJoints()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.TowBetweenTractor,
            TractorHitchLength = 1.0,
            TankHitchLength = 2.5,
            TankRearHitch = 1.2,
            ImplementHitchLength = 3.0,
            ToolToPivot = 0.5
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        // Drive in a turn: 10 degrees steer
        for (int i = 0; i < 50; i++)
        {
            chain.Step(0.1, commandedSteerAngleDeg: 10.0, speedMs: 2.0, GroundSlope.Flat, GroundSlope.Flat);
        }

        // Verify that tractor has turned, tank has lagged turn, and implement has lagged tank
        double tractorHeading = chain.State.TractorHeadingRad;
        double tankHeading = chain.State.TankHeadingRad;
        double implHeading = chain.State.ImplementHeadingRad;

        Assert.That(tractorHeading, Is.GreaterThan(tankHeading), "Tractor leads tank heading in turn");
        Assert.That(tankHeading, Is.GreaterThan(implHeading), "Tank leads implement heading in turn");

        // Verify distance between tractor hitch and tank axle is preserved (within integration sub-step accuracy)
        double sinTh = Math.Sin(tractorHeading);
        double cosTh = Math.Cos(tractorHeading);
        double hitch1E = chain.State.TractorE - sinTh * config.TractorHitchLength;
        double hitch1N = chain.State.TractorN - cosTh * config.TractorHitchLength;
        double distTankHitch = Math.Sqrt(Math.Pow(chain.State.TankAxleE - hitch1E, 2) + Math.Pow(chain.State.TankAxleN - hitch1N, 2));
        Assert.That(distTankHitch, Is.EqualTo(config.TankHitchLength).Within(0.05));
    }

    [Test]
    public void SteerActuator_RateLimitAndLag_PreventsInstantaneousSteerStep()
    {
        var config = new KinematicChainConfig
        {
            MaxSteerAngleDeg = 40.0,
            SteerRateLimitDegS = 30.0, // 30 deg/sec
            SteerLagSeconds = 0.10
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        // Request 40 deg steer immediately
        chain.Step(0.1, commandedSteerAngleDeg: 40.0, speedMs: 2.0, GroundSlope.Flat, GroundSlope.Flat);

        // After 0.1s, maximum possible change is 30 deg/s * 0.1s = 3.0 deg
        Assert.That(chain.State.SteerAngleDeg, Is.LessThanOrEqualTo(3.05));
        Assert.That(chain.State.SteerAngleDeg, Is.GreaterThan(0.5));
    }

    [Test]
    public void LooseGroundSteeringEfficiency_UndersteerReducesTractorYawRate()
    {
        var config = new KinematicChainConfig { Wheelbase = 2.88 };

        // Test normal soil (eta = 1.0)
        var chainNominal = new SlidingKinematicChain(config) { SteeringEfficiencyEta = 1.0 };
        chainNominal.Reset(0.0, 0.0, 0.0);
        chainNominal.State.SteerAngleDeg = 20.0; // pre-set steer
        chainNominal.Step(0.1, commandedSteerAngleDeg: 20.0, speedMs: 2.5, GroundSlope.Flat, GroundSlope.Flat);

        // Test sandy soil understeer (eta = 0.8)
        var chainLoose = new SlidingKinematicChain(config) { SteeringEfficiencyEta = 0.8 };
        chainLoose.Reset(0.0, 0.0, 0.0);
        chainLoose.State.SteerAngleDeg = 20.0;
        chainLoose.Step(0.1, commandedSteerAngleDeg: 20.0, speedMs: 2.5, GroundSlope.Flat, GroundSlope.Flat);

        Assert.That(chainLoose.State.TractorYawRateRadS, Is.EqualTo(chainNominal.State.TractorYawRateRadS * 0.8).Within(0.01));
    }

    [Test]
    public void Antenna3DPosition_RollLean_DisplacesAntennaToDownhillSide()
    {
        var config = new KinematicChainConfig
        {
            TractorAntennaHeight = 3.10,
            TractorAntennaPivot = 1.00,
            TractorAntennaOffset = 0.0,
            ImplementAntennaHeight = 2.00,
            ImplementAntennaBehindAxle = 0.50,
            ImplementAntennaOffset = 0.0
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0); // Facing North

        double rollRad = 5.0 * (Math.PI / 180.0); // 5 deg roll to right (+ East)

        var (tE, tN) = chain.GetTractorAntennaPosition(rollRad);
        var (iE, iN) = chain.GetImplementAntennaPosition(rollRad);

        // Facing North, + roll tilts antenna right (towards East, positive E)
        double expectedTractorLean = 3.10 * Math.Sin(rollRad);
        Assert.That(tE, Is.EqualTo(expectedTractorLean).Within(Tolerance));
        Assert.That(tN, Is.EqualTo(1.00).Within(Tolerance)); // Pivot is 1.0m ahead

        double expectedImplLean = 2.00 * Math.Sin(rollRad);
        Assert.That(iE, Is.EqualTo(chain.State.ImplementAxleE + expectedImplLean).Within(Tolerance));
        Assert.That(iN, Is.EqualTo(chain.State.ImplementAxleN - 0.50).Within(Tolerance));
    }
}
