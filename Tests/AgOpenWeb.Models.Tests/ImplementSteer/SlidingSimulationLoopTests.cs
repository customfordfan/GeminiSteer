// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class SlidingSimulationLoopTests
{
    [Test]
    public void Benchmark_RealtimeSpeedMultiplier_Exceeds100x()
    {
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new SouthwestIowaTerraceField();
        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 50); // 50 Hz = 3000 steps for 60s
        var loop = new SlidingSimulationLoop(chain, terrain, receiverSim);

        // Simple proportional line follower targeting line E = 0
        double SteerController(double t, KinematicChainState state)
        {
            double errorE = state.TractorE;
            return Math.Clamp(-errorE * 5.0, -30.0, 30.0);
        }

        // Run 60 simulated seconds at 50 Hz
        var (metrics, trace) = loop.Run(
            durationSec: 60.0,
            speedMs: 2.5,
            steerController: SteerController,
            referencePathDistance: (e, n) => e, // error from E = 0
            collectTrace: true);

        Assert.That(metrics.TotalSteps, Is.EqualTo(3000));
        Assert.That(metrics.SimulatedDurationSec, Is.EqualTo(60.0));
        Assert.That(trace, Is.Not.Null);
        Assert.That(trace!.Count, Is.EqualTo(3000));

        // Gate Criteria: Loop must run faster than real time (> 100x)
        Assert.That(metrics.RealtimeSpeedMultiplier, Is.GreaterThanOrEqualTo(100.0),
            $"Expected speed multiplier >= 100x, got {metrics.RealtimeSpeedMultiplier:F1}x (took {metrics.ElapsedWallClockSec * 1000:F1} ms for 60 simulated seconds)");
    }

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void Run_AllLinkageTypesOnTerraceField_ExecuteCleanlyWithValidMetrics(ImplementLinkageType linkageType)
    {
        var config = new KinematicChainConfig { LinkageType = linkageType };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(40.0, 0.0, 0.0); // Start at (40, 0) facing North

        var terrain = new SouthwestIowaTerraceField();
        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var loop = new SlidingSimulationLoop(chain, terrain, receiverSim);

        // Gentle steering along curve
        double SteerController(double t, KinematicChainState state) => 2.0 * Math.Sin(t * 0.2);

        var (metrics, trace) = loop.Run(
            durationSec: 20.0,
            speedMs: 2.2,
            steerController: SteerController,
            referencePathDistance: (e, n) => e - 40.0,
            collectTrace: true);

        Assert.That(metrics.TotalSteps, Is.EqualTo(400));
        Assert.That(double.IsNaN(metrics.MeanWorkingPointErrorM), Is.False);
        Assert.That(double.IsNaN(metrics.P95WorkingPointErrorM), Is.False);
        Assert.That(double.IsNaN(metrics.MeanImplementSlipDeg), Is.False);
        Assert.That(double.IsNaN(metrics.MeanTractorRearSlipDeg), Is.False);

        Assert.That(metrics.MaxImplementSlipDeg, Is.GreaterThan(0.0), "Implement should experience non-zero slip on rolling terrace");
        Assert.That(trace!.Count, Is.EqualTo(400));
    }

    [Test]
    public void TrailingImplement_SteadyStateSideHill_MatchesCariouDynamics()
    {
        // Cariou et al. (2010): "dot_psi = (vh / b) * sin(theta_h - psi - beta_I)"
        // In steady state on a constant side hill where tractor drives straight,
        // when tractor rear slip is isolated (e.g. tracks or firm front/rear with beta_R = 0),
        // hitch heading equals tractor heading (theta_h = theta), and dot_psi = 0.
        // Therefore: sin(theta - psi - beta_I) = 0 => (psi - theta) = -beta_I.
        // The implement articulates uphill by an angle equal in magnitude to the sideslip angle.
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.0,
            ImplementHitchLength = 3.5
        };

        var chain = new SlidingKinematicChain(config)
        {
            // Isolate implement slip to verify pure Cariou formula
            TractorSlipParams = new SlipParameters { Kg = 0.0, Kc = 0.0, Kp = 0.0 }
        };
        chain.Reset(0.0, 0.0, 0.0); // Facing North

        // Constant 8 deg side hill falling East
        var slopeSurf = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);
        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var loop = new SlidingSimulationLoop(chain, slopeSurf, receiverSim);

        // Drive straight North with zero steer
        var (metrics, trace) = loop.Run(
            durationSec: 40.0,
            speedMs: 2.0,
            steerController: (t, s) => 0.0,
            referencePathDistance: (e, n) => e,
            collectTrace: true);

        // Get final steady state step
        var lastStep = trace![^1];

        // Theoretical beta_I = 0.35 * sin(8 deg) = 0.0487 rad = 2.79 deg
        double expectedBetaDeg = 0.35 * Math.Sin(8.0 * Math.PI / 180.0) * (180.0 / Math.PI);

        Assert.That(lastStep.ImplementSlipDeg, Is.EqualTo(expectedBetaDeg).Within(0.05));

        // Crab angle: (ImplementHeading - TractorHeading) wrapped to [-180, 180] should equal -beta_I
        double rawDiffDeg = lastStep.ImplementHeadingDeg - lastStep.TractorHeadingDeg;
        double diffRad = rawDiffDeg * (Math.PI / 180.0);
        double crabAngleDeg = Math.Atan2(Math.Sin(diffRad), Math.Cos(diffRad)) * (180.0 / Math.PI);

        Assert.That(crabAngleDeg, Is.EqualTo(-lastStep.ImplementSlipDeg).Within(0.05),
            "Cariou dynamic equilibrium: steady-state crab angle must balance implement sideslip angle");
    }

    [Test]
    public void TrailingImplement_WithTractorSideslip_ArticulatesRelativeToHitchVelocity()
    {
        // When both tractor rear axle and implement experience side-slip:
        // dot_psi = 0 => theta_h - psi - beta_I = 0.
        // Since theta_h = theta_tractor + beta_R,
        // psi - theta_tractor = beta_R - beta_I.
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.0,
            ImplementHitchLength = 3.5
        };

        var chain = new SlidingKinematicChain(config)
        {
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = SlipParameters.NominalTrailingTool
        };
        chain.Reset(0.0, 0.0, 0.0);

        var slopeSurf = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);
        var receiverSim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var loop = new SlidingSimulationLoop(chain, slopeSurf, receiverSim);

        var (_, trace) = loop.Run(
            durationSec: 40.0,
            speedMs: 2.0,
            steerController: (t, s) => 0.0,
            referencePathDistance: (e, n) => e,
            collectTrace: true);

        var lastStep = trace![^1];
        double rawDiffDeg = lastStep.ImplementHeadingDeg - lastStep.TractorHeadingDeg;
        double diffRad = rawDiffDeg * (Math.PI / 180.0);
        double crabAngleDeg = Math.Atan2(Math.Sin(diffRad), Math.Cos(diffRad)) * (180.0 / Math.PI);

        double expectedCrabDeg = lastStep.TractorRearSlipDeg - lastStep.ImplementSlipDeg;
        Assert.That(crabAngleDeg, Is.EqualTo(expectedCrabDeg).Within(0.05),
            "Combined vehicle-implement crab angle must equal (beta_R - beta_I)");
    }
}
