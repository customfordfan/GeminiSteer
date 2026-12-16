// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class ImplementSlipPhysicsTests
{
    private const double Tolerance = 1e-5;

    [Test]
    public void GroundSlope_FromGradient_NorthFacingEastSlope_ProducesPositiveCrossSlope()
    {
        // Ground falls to the East at 8 degrees (dz/dE = -tan(8 deg), dz/dN = 0)
        double tan8 = Math.Tan(8.0 * (Math.PI / 180.0));
        double dz_dE = -tan8;
        double dz_dN = 0.0;
        double headingNorth = 0.0; // Heading North

        var slope = GroundSlope.FromGradient(elevationM: 100.0, dz_dE: dz_dE, dz_dN: dz_dN, headingRad: headingNorth);

        // Facing North, East is to the right. Ground drops to the right -> CrossSlopeDeg should be +8.0
        Assert.That(slope.CrossSlopeDeg, Is.EqualTo(8.0).Within(0.01));
        Assert.That(slope.GradeDeg, Is.EqualTo(0.0).Within(0.01));
        Assert.That(slope.RollDeg, Is.EqualTo(slope.CrossSlopeDeg));
        Assert.That(slope.PitchDeg, Is.EqualTo(slope.GradeDeg));
    }

    [Test]
    public void GroundSlope_FromGradient_EastFacingEastSlope_ProducesNegativeGrade()
    {
        double tan8 = Math.Tan(8.0 * (Math.PI / 180.0));
        double dz_dE = -tan8;
        double dz_dN = 0.0;
        double headingEast = Math.PI / 2.0;

        var slope = GroundSlope.FromGradient(elevationM: 100.0, dz_dE: dz_dE, dz_dN: dz_dN, headingRad: headingEast);

        // Facing East, ground drops ahead -> GradeDeg is -8.0, CrossSlopeDeg is 0.0
        Assert.That(slope.GradeDeg, Is.EqualTo(-8.0).Within(0.01));
        Assert.That(slope.CrossSlopeDeg, Is.EqualTo(0.0).Within(0.01));
    }

    [Test]
    public void GroundSlope_FromRollPitchDeg_PreservesAngles()
    {
        var slope = GroundSlope.FromRollPitchDeg(50.0, rollDeg: 5.5, pitchDeg: -2.3);

        Assert.That(slope.RollDeg, Is.EqualTo(5.5).Within(Tolerance));
        Assert.That(slope.PitchDeg, Is.EqualTo(-2.3).Within(Tolerance));
        Assert.That(slope.CrossSlopeDeg, Is.EqualTo(5.5).Within(Tolerance));
        Assert.That(slope.GradeDeg, Is.EqualTo(-2.3).Within(Tolerance));
    }

    [Test]
    public void CalculateSlipAngle_FlatGround_ReturnsSoilBiasOnly()
    {
        var paramsWithBias = new SlipParameters { SoilBias = 0.025 };

        double slip = ImplementSlipPhysics.CalculateSlipAngle(
            paramsWithBias,
            crossSlopeRad: 0.0,
            gradeRad: 0.0,
            speedMs: 2.5,
            curvature: 0.0);

        Assert.That(slip, Is.EqualTo(0.025).Within(Tolerance));
    }

    [Test]
    public void CalculateSlipAngle_GravitySideHill_PullsDownhill()
    {
        var p = SlipParameters.NominalTrailingTool;
        double crossSlopeRad = 8.0 * (Math.PI / 180.0);

        double slip = ImplementSlipPhysics.CalculateSlipAngle(
            p,
            crossSlopeRad: crossSlopeRad,
            gradeRad: 0.0,
            speedMs: 2.0,
            curvature: 0.0);

        // beta = Kg * sin(8 deg) = 0.35 * sin(8 deg) = 0.0487 rad ~= 2.79 deg
        double expected = p.Kg * Math.Sin(crossSlopeRad);
        Assert.That(slip, Is.EqualTo(expected).Within(Tolerance));
        Assert.That(slip * (180.0 / Math.PI), Is.EqualTo(2.79).Within(0.05));
    }

    [Test]
    public void CalculateSlipAngle_NegativeSideHill_SlidesLeft()
    {
        var p = SlipParameters.NominalTrailingTool;
        double crossSlopeRad = -8.0 * (Math.PI / 180.0);

        double slip = ImplementSlipPhysics.CalculateSlipAngle(
            p,
            crossSlopeRad: crossSlopeRad,
            gradeRad: 0.0,
            speedMs: 2.0,
            curvature: 0.0);

        Assert.That(slip, Is.LessThan(0.0));
        Assert.That(Math.Abs(slip) * (180.0 / Math.PI), Is.EqualTo(2.79).Within(0.05));
    }

    [Test]
    public void CalculateSlipAngle_CentrifugalCurvature_PullsOutward()
    {
        var p = SlipParameters.NominalTrailingTool;
        double speed = 3.0; // m/s
        double radius = 40.0; // m
        double curvatureRight = 1.0 / radius; // right curve > 0

        double slipRightTurn = ImplementSlipPhysics.CalculateSlipAngle(
            p,
            crossSlopeRad: 0.0,
            gradeRad: 0.0,
            speedMs: speed,
            curvature: curvatureRight);

        // In a right turn, centrifugal force pushes outward (to the left, negative slip)
        Assert.That(slipRightTurn, Is.LessThan(0.0));
        double expected = -p.Kc * speed * speed * curvatureRight;
        Assert.That(slipRightTurn, Is.EqualTo(expected).Within(Tolerance));

        // In a left turn, centrifugal force pushes outward (to the right, positive slip)
        double slipLeftTurn = ImplementSlipPhysics.CalculateSlipAngle(
            p,
            crossSlopeRad: 0.0,
            gradeRad: 0.0,
            speedMs: speed,
            curvature: -curvatureRight);

        Assert.That(slipLeftTurn, Is.GreaterThan(0.0));
        Assert.That(slipLeftTurn, Is.EqualTo(-expected).Within(Tolerance));
    }

    [Test]
    public void CalculateSlipAngle_DownhillPush_AmplifiesSideHillSlipWhenDescending()
    {
        var p = SlipParameters.NominalTrailingTool;
        double crossSlopeRad = 8.0 * (Math.PI / 180.0);
        double downhillGradeRad = -4.0 * (Math.PI / 180.0); // 4% downhill

        double slipFlat = ImplementSlipPhysics.CalculateSlipAngle(
            p,
            crossSlopeRad: crossSlopeRad,
            gradeRad: 0.0,
            speedMs: 2.0,
            curvature: 0.0);

        double slipDescending = ImplementSlipPhysics.CalculateSlipAngle(
            p,
            crossSlopeRad: crossSlopeRad,
            gradeRad: downhillGradeRad,
            speedMs: 2.0,
            curvature: 0.0);

        // Downhill push must amplify side-hill slip
        Assert.That(slipDescending, Is.GreaterThan(slipFlat));
        double expectedDiff = p.Kp * Math.Abs(Math.Sin(downhillGradeRad)) * Math.Sin(crossSlopeRad);
        Assert.That(slipDescending - slipFlat, Is.EqualTo(expectedDiff).Within(Tolerance));
    }

    [Test]
    public void CalculateSlipAngle_LooseSoilStiffness_IncreasesSlip()
    {
        var firm = SlipParameters.NominalTrailingTool; // stiffness = 1.0
        var sandy = SlipParameters.SandyGround;         // stiffness = 0.65, Kg = 0.55

        double crossSlopeRad = 8.0 * (Math.PI / 180.0);

        double slipFirm = ImplementSlipPhysics.CalculateSlipAngle(firm, crossSlopeRad, 0.0, 2.0, 0.0);
        double slipSandy = ImplementSlipPhysics.CalculateSlipAngle(sandy, crossSlopeRad, 0.0, 2.0, 0.0);

        Assert.That(slipSandy, Is.GreaterThan(slipFirm * 1.5));
    }

    [Test]
    public void CalculateSteeringEfficiency_UndersteerOnLooseGround_CalculatesCorrectEta()
    {
        double speedMs = 2.5;
        double wheelbase = 2.88;
        double steerAngleRad = 15.0 * (Math.PI / 180.0);

        double kinematicYawRate = (speedMs / wheelbase) * Math.Tan(steerAngleRad);
        double measuredYawRate = 0.80 * kinematicYawRate; // 20% slip

        double eta = ImplementSlipPhysics.CalculateSteeringEfficiency(
            measuredYawRateRadS: measuredYawRate,
            speedMs: speedMs,
            wheelAngleRad: steerAngleRad,
            wheelbaseM: wheelbase);

        Assert.That(eta, Is.EqualTo(0.80).Within(0.001));
    }

    [Test]
    public void CalculateSteeringEfficiency_ZeroSteerOrSpeed_ReturnsOne()
    {
        double etaZeroSpeed = ImplementSlipPhysics.CalculateSteeringEfficiency(0.0, 0.0, 0.2, 2.88);
        double etaZeroSteer = ImplementSlipPhysics.CalculateSteeringEfficiency(0.0, 2.5, 0.0, 2.88);

        Assert.That(etaZeroSpeed, Is.EqualTo(1.0));
        Assert.That(etaZeroSteer, Is.EqualTo(1.0));
    }
}
