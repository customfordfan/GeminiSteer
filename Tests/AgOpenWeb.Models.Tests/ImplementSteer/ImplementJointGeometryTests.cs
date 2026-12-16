// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class ImplementJointGeometryTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double Tolerance = 1e-5;

    [TestCase(0.0, 0.0)]
    [TestCase(35.0, 8.0)]
    [TestCase(180.0, -7.5)]
    [TestCase(358.5, 9.0)]
    public void TractorAntennaProjectionAndDeprojection_RoundTripsExactly(double headingDeg, double rollDeg)
    {
        var config = new KinematicChainConfig
        {
            TractorAntennaPivot = 1.15,
            TractorAntennaOffset = -0.12,
            TractorAntennaHeight = 3.10
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(125.4, -48.7, headingDeg * DegToRad);

        double rollRad = rollDeg * DegToRad;
        var (antE, antN) = chain.GetTractorAntennaPosition(rollRad);

        var (axleE, axleN) = ImplementJointGeometry.DeprojectTractorAntennaToAxle(
            config, antE, antN, chain.State.TractorHeadingRad, rollRad);

        Assert.That(axleE, Is.EqualTo(chain.State.TractorE).Within(Tolerance));
        Assert.That(axleN, Is.EqualTo(chain.State.TractorN).Within(Tolerance));

        var (reAntE, reAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(
            config, axleE, axleN, chain.State.TractorHeadingRad, rollRad);
        Assert.That(reAntE, Is.EqualTo(antE).Within(Tolerance));
        Assert.That(reAntN, Is.EqualTo(antN).Within(Tolerance));
    }

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    public void MountedImplements_WithoutImplementReceiver_ResolveExactWorkingPointFromTractorPose(
        ImplementLinkageType linkageType)
    {
        var config = new KinematicChainConfig
        {
            LinkageType = linkageType,
            FrontHitchLength = 2.40,
            TractorHitchLength = 1.25,
            ImplementOffset = 0.25,
            TractorAntennaHeight = 3.00
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(10.0, 20.0, 42.0 * DegToRad);

        var terrain = new UniformSlopeSurface(7.0, fallDirectionDeg: 132.0);
        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var (tFix, _) = receiverSim.GenerateFixes(chain, terrain);

        var result = ImplementJointGeometry.SolveFromReceivers(config, tFix, implementFix: null);

        Assert.That(result.IsValid, Is.True);
        Assert.That(result.HitchJointAngleRad, Is.EqualTo(0.0).Within(Tolerance));
        Assert.That(result.WorkingPointE, Is.EqualTo(chain.State.WorkingPointE).Within(1e-4));
        Assert.That(result.WorkingPointN, Is.EqualTo(chain.State.WorkingPointN).Within(1e-4));
    }

    [TestCase(0.0, 0.0, 0.0)]
    [TestCase(0.0, -3.5, 8.0)]     // North pass, crabbing 3.5 deg West across 0/360 boundary on 8 deg side hill
    [TestCase(1.5, -4.0, 8.0)]     // Straddling 0 deg North boundary (tractor +1.5 deg, implement 357.5 deg)
    [TestCase(75.0, -18.5, -6.0)]  // Sharp right turn articulation with left side-hill roll
    [TestCase(245.0, 14.2, 5.5)]   // Left turn articulation
    public void TrailingImplement_SolvesExactHitchAngleAndWorkingPointFromGpsPositionsOnly(
        double tractorHeadingDeg,
        double crabAngleDeg,
        double implementRollDeg)
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.15,
            ImplementHitchLength = 3.80,
            ToolToPivot = 0.65,
            ImplementOffset = -0.10,
            ImplementAntennaBehindAxle = 0.45,
            ImplementAntennaOffset = 0.18,
            ImplementAntennaHeight = 2.15
        };

        double thRad = ImplementJointGeometry.NormalizeAngle(tractorHeadingDeg * DegToRad);
        double psiTrue = ImplementJointGeometry.NormalizeAngle((tractorHeadingDeg + crabAngleDeg) * DegToRad);
        double implRollRad = implementRollDeg * DegToRad;
        double tractorRollRad = (implementRollDeg * 0.9) * DegToRad;

        var chain = new SlidingKinematicChain(config);
        chain.Reset(50.0, 80.0, thRad);

        // Articulate implement to true psi
        double hitchE = chain.State.TractorE - Math.Sin(thRad) * config.TractorHitchLength;
        double hitchN = chain.State.TractorN - Math.Cos(thRad) * config.TractorHitchLength;
        chain.State.ImplementHeadingRad = psiTrue;
        chain.State.ImplementAxleE = hitchE - Math.Sin(psiTrue) * config.ImplementHitchLength;
        chain.State.ImplementAxleN = hitchN - Math.Cos(psiTrue) * config.ImplementHitchLength;
        chain.State.WorkingPointE = chain.State.ImplementAxleE - Math.Sin(psiTrue) * config.ToolToPivot + Math.Cos(psiTrue) * config.ImplementOffset;
        chain.State.WorkingPointN = chain.State.ImplementAxleN - Math.Cos(psiTrue) * config.ToolToPivot - Math.Sin(psiTrue) * config.ImplementOffset;

        var (tAntE, tAntN) = chain.GetTractorAntennaPosition(tractorRollRad);
        var (iAntE, iAntN) = chain.GetImplementAntennaPosition(implRollRad);

        var tFix = new SimulatedReceiverFix(
            1000, tAntE, tAntN, 103.0, 100.0, thRad, tractorRollRad, 0.0, 3.0, true, ImplementRollSource.Sensor);

        // Deliberately pass bogus HeadingRad = 0.0 on implement fix to prove geometry never cheats with implement heading
        var iFix = new SimulatedReceiverFix(
            1000, iAntE, iAntN, 102.0, 100.0, HeadingRad: 0.0, implRollRad, 0.0, 3.0, true, ImplementRollSource.Sensor);

        var solved = ImplementJointGeometry.SolveFromReceivers(
            config,
            tFix,
            iFix,
            hasDedicatedImplementRoll: true,
            implementHasDualHeading: false);

        Assert.That(solved.IsValid, Is.True);
        Assert.That(ImplementJointGeometry.WrapPi(solved.ImplementHeadingRad - psiTrue), Is.EqualTo(0.0).Within(1e-6));
        Assert.That(solved.CrabAngleDeg, Is.EqualTo(crabAngleDeg).Within(1e-4));
        Assert.That(solved.HitchJointAngleDeg, Is.EqualTo(-crabAngleDeg).Within(1e-4));
        Assert.That(solved.ImplementAxleE, Is.EqualTo(chain.State.ImplementAxleE).Within(1e-5));
        Assert.That(solved.ImplementAxleN, Is.EqualTo(chain.State.ImplementAxleN).Within(1e-5));
        Assert.That(solved.WorkingPointE, Is.EqualTo(chain.State.WorkingPointE).Within(1e-5));
        Assert.That(solved.WorkingPointN, Is.EqualTo(chain.State.WorkingPointN).Within(1e-5));
        Assert.That(solved.TongueLengthResidualM, Is.EqualTo(0.0).Within(1e-6));
    }

    [Test]
    public void TrailingImplement_WithBorrowedRoll_IterativelyResolvesRollAndJointAngle()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.10,
            ImplementHitchLength = 3.60,
            ImplementAntennaHeight = 2.10,
            ImplementAntennaBehindAxle = 0.30
        };

        var terrain = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var trackMemory = new TractorTrackSpatialMemory();
        var borrowedSvc = new BorrowedRollService();

        // Drive 20 m forward on 8 deg side hill so tractor track memory covers implement axle
        for (int i = 0; i < 80; i++)
        {
            var s = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(0.1, 0.0, 2.5, s, s);
            trackMemory.RecordPose(
                chain.State.TractorE,
                chain.State.TractorN,
                chain.State.TractorHeadingRad,
                s.CrossSlopeRad,
                s.GradeRad,
                s.ElevationM,
                1000 + i * 100);
        }

        var endSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
        var (tAntE, tAntN) = chain.GetTractorAntennaPosition(endSlope.CrossSlopeRad);
        var (iAntE, iAntN) = chain.GetImplementAntennaPosition(endSlope.CrossSlopeRad);

        var tFix = new SimulatedReceiverFix(
            9000, tAntE, tAntN, 103.0, 100.0, chain.State.TractorHeadingRad, endSlope.CrossSlopeRad, endSlope.GradeRad, 2.5, true, ImplementRollSource.Sensor);
        // Raw implement fix has NO roll sensor (RollRad = 0, RollSource = None), but physical antenna leaned by true 8 deg slope
        var iFix = new SimulatedReceiverFix(
            9000, iAntE, iAntN, 102.0, 100.0, 0.0, RollRad: 0.0, PitchRad: 0.0, 2.5, true, ImplementRollSource.None);

        var solved = ImplementJointGeometry.SolveFromReceivers(
            config,
            tFix,
            iFix,
            borrowedSvc,
            trackMemory,
            hasDedicatedImplementRoll: false);

        Assert.That(solved.IsValid, Is.True);
        Assert.That(solved.RollResult.Source, Is.EqualTo(ImplementRollSource.BorrowedFromTractor));
        Assert.That(solved.RollResult.OperatorWarningRequired, Is.True);
        Assert.That(solved.ImplementAxleE, Is.EqualTo(chain.State.ImplementAxleE).Within(0.002));
        Assert.That(solved.ImplementAxleN, Is.EqualTo(chain.State.ImplementAxleN).Within(0.002));
    }

    [Test]
    public void TowBetweenTractor_SolvesBothHitchJointAnglesAccurately()
    {
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.TowBetweenTractor,
            TractorHitchLength = 1.10,
            TankHitchLength = 2.50,
            TankRearHitch = 1.20,
            ImplementHitchLength = 3.40,
            ToolToPivot = 0.50
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        for (int i = 0; i < 40; i++)
        {
            chain.Step(0.1, commandedSteerAngleDeg: 10.0, speedMs: 2.5, GroundSlope.Flat, GroundSlope.Flat);
        }

        var (tAntE, tAntN) = chain.GetTractorAntennaPosition(0.0);
        var (iAntE, iAntN) = chain.GetImplementAntennaPosition(0.0);

        var tFix = new SimulatedReceiverFix(5000, tAntE, tAntN, 3.1, 0.0, chain.State.TractorHeadingRad, 0.0, 0.0, 2.5, true, ImplementRollSource.Sensor);
        var iFix = new SimulatedReceiverFix(5000, iAntE, iAntN, 2.0, 0.0, 0.0, 0.0, 0.0, 2.5, true, ImplementRollSource.Sensor);

        var solved = ImplementJointGeometry.SolveFromReceivers(
            config,
            tFix,
            iFix,
            hasDedicatedImplementRoll: true,
            priorTankHeadingRad: chain.State.TankHeadingRad);

        Assert.That(solved.IsValid, Is.True);
        Assert.That(ImplementJointGeometry.WrapPi(solved.TankHeadingRad - chain.State.TankHeadingRad), Is.EqualTo(0.0).Within(1e-5));
        Assert.That(ImplementJointGeometry.WrapPi(solved.ImplementHeadingRad - chain.State.ImplementHeadingRad), Is.EqualTo(0.0).Within(1e-5));
        Assert.That(solved.WorkingPointE, Is.EqualTo(chain.State.WorkingPointE).Within(1e-4));
        Assert.That(solved.WorkingPointN, Is.EqualTo(chain.State.WorkingPointN).Within(1e-4));
    }
}
