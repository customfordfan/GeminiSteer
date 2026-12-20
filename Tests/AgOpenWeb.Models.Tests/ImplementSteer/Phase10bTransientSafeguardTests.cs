// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;
using TrackType = AgOpenWeb.Models.Track.TrackType;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 10b model-layer unit tests verifying the four zero-allocation transient safeguards:
/// out-of-order/duplicate receiver packet rejection, mixed-rate/phase-skewed online learning
/// continuity, and bumpless stop-and-go / standstill pull-away recovery.
/// </summary>
[TestFixture]
public class Phase10bTransientSafeguardTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double Speed5MphMs = 2.2352;
    private const double Speed10MphMs = 4.4704;

    private static KinematicChainConfig TrailingConfig() => new()
    {
        LinkageType = ImplementLinkageType.Trailing,
        Wheelbase = 2.90,
        TractorHitchLength = 1.10,
        TractorAntennaPivot = 1.00,
        TractorAntennaHeight = 3.10,
        MaxSteerAngleDeg = 38.0,
        ImplementHitchLength = 3.60,
        ToolToPivot = 0.50,
        WorkingWidth = 8.0,
        ImplementAntennaHeight = 2.00
    };

    private static TrackModel NorthAbTrack() => new()
    {
        Name = "AB North",
        Type = TrackType.ABLine,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3> { new(0.0, -50.0, 0.0), new(0.0, 600.0, 0.0) }
    };

    [Test]
    public void ImplementStateEstimator_DuplicateAndOutOfOrderImplementPackets_IgnoredSafelyWithoutFalseStop()
    {
        var cfg = TrailingConfig();
        var terrain = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);
        var chain = new SlidingKinematicChain(cfg);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            MaxImplementFixDropoutSec = 0.30
        });

        SimulatedReceiverFix? staleImplFix = null;
        SimulatedReceiverFix lastImplFix = default;
        SimulatedReceiverFix lastTractorFix = default;

        // Warm up 2 s (40 steps @ 20 Hz)
        for (int i = 0; i < 40; i++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, 0.0, Speed10MphMs, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            lastTractorFix = tFix;
            lastImplFix = iFix!.Value;
            if (i == 36) staleImplFix = iFix.Value; // 150-200 ms behind final warmup step

            var snap = estimator.Update(tFix, iFix, commandedSteerAngleDeg: 0.0, terrainMap: terrain);
            Assert.That(snap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
        }

        long epochBeforeInjection = estimator.Current.TimestampEpochMs;

        // Inject duplicate timestamp implement fix (same epoch as lastImplFix)
        var dupSnap = estimator.UpdateImplementFix(lastImplFix, terrainMap: terrain);
        Assert.Multiple(() =>
        {
            Assert.That(dupSnap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
            Assert.That(dupSnap.ShouldDisengageAutoSteer, Is.False);
            Assert.That(Math.Abs(dupSnap.TongueLengthResidualM), Is.LessThan(0.05));
            Assert.That(dupSnap.TimestampEpochMs, Is.EqualTo(epochBeforeInjection));
        });

        // Inject out-of-order stale implement fix (t - 150 ms at old position) and stale tractor fix
        var staleImplSnap = estimator.UpdateImplementFix(staleImplFix!.Value, terrainMap: terrain);
        var staleTractorFix = lastTractorFix with { UtcEpochMs = lastTractorFix.UtcEpochMs - 150L, Northing = lastTractorFix.Northing - 0.7 };
        var staleTractorSnap = estimator.UpdateTractorFix(staleTractorFix, commandedSteerAngleDeg: 0.0, terrainMap: terrain);

        Assert.Multiple(() =>
        {
            Assert.That(staleImplSnap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
            Assert.That(staleImplSnap.ShouldDisengageAutoSteer, Is.False);
            Assert.That(Math.Abs(staleImplSnap.TongueLengthResidualM), Is.LessThan(0.05));
            Assert.That(staleImplSnap.TimestampEpochMs, Is.EqualTo(epochBeforeInjection));

            Assert.That(staleTractorSnap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.Healthy));
            Assert.That(staleTractorSnap.ShouldDisengageAutoSteer, Is.False);
            Assert.That(staleTractorSnap.TimestampEpochMs, Is.EqualTo(epochBeforeInjection));
        });

        // Frozen receiver repeating the exact same implement timestamp while tractor moves on MUST still trip ImplementFixLost after 0.30 s
        ImplementEstimatorSnapshot frozenSnap = estimator.Current;
        for (int i = 0; i < 8; i++) // 400 ms > 300 ms
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, 0.0, Speed10MphMs, tSlope, iSlope);

            var (tFix, _) = sim.GenerateFixes(chain, terrain);
            frozenSnap = estimator.Update(tFix, lastImplFix, commandedSteerAngleDeg: 0.0, terrainMap: terrain);
        }

        Assert.Multiple(() =>
        {
            Assert.That(frozenSnap.HealthStatus, Is.EqualTo(EstimatorHealthStatus.ImplementFixLost));
            Assert.That(frozenSnap.IsValid, Is.False);
            Assert.That(frozenSnap.ShouldDisengageAutoSteer, Is.True);
        });
    }

    [Test]
    public void RigSlipLearner_MixedRateAndPhaseSkewedBridging_LearnsCleanlyWhileRejectingTrueDropout()
    {
        var cfg = TrailingConfig();
        var terrain = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);
        var nominalImpl = SlipParameters.NominalTrailingTool;
        var hiddenImpl = nominalImpl with { Kg = nominalImpl.Kg * 1.35 };

        var chain = new SlidingKinematicChain(cfg)
        {
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = hiddenImpl
        };
        chain.Reset(0.0, 0.0, 0.0);

        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            MaxImplementFixDropoutSec = 0.30
        });
        var learner = new RigSlipLearner(cfg);
        var mpc = new ImplementLineMpcController(cfg);
        var preview = GuidanceLinePreview.FromTrack(NorthAbTrack());

        double priorKg = learner.ImplementModel.Prior.Kg;
        double tractorDt = 0.02; // 50 Hz tractor
        long epochMs = 1_770_000_000_000L;
        double cmdSteerDeg = 0.0;

        // Drive 10 s with 50 Hz tractor and 10 Hz implement (4 out of 5 cycles are BridgingImplementDropout at <= 0.08 s)
        for (int step = 0; step < 500; step++)
        {
            epochMs += 20L;
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(tractorDt, cmdSteerDeg, Speed10MphMs, tSlope, iSlope);

            var (tAntE, tAntN) = chain.GetTractorAntennaPosition(tSlope.CrossSlopeRad);
            var tFix = new SimulatedReceiverFix(
                epochMs, tAntE, tAntN, tSlope.ElevationM + cfg.TractorAntennaHeight, tSlope.ElevationM,
                chain.State.TractorHeadingRad, tSlope.CrossSlopeRad, tSlope.GradeRad, Speed10MphMs,
                IsRtkFixed: true, RollSource: ImplementRollSource.Sensor);

            SimulatedReceiverFix? iFix = null;
            if (step % 5 == 0)
            {
                var (iAntE, iAntN) = chain.GetImplementAntennaPosition(iSlope.CrossSlopeRad);
                iFix = new SimulatedReceiverFix(
                    epochMs, iAntE, iAntN, iSlope.ElevationM + cfg.ImplementAntennaHeight, iSlope.ElevationM,
                    chain.State.ImplementHeadingRad, iSlope.CrossSlopeRad, iSlope.GradeRad, Speed10MphMs,
                    IsRtkFixed: true, RollSource: ImplementRollSource.Sensor);
            }

            var snap = estimator.Update(tFix, iFix, cmdSteerDeg, terrainMap: terrain);
            learner.Observe(in snap, estimator, mpc);

            if (snap.IsValid)
            {
                var res = mpc.Solve(snap, preview, tractorDt, estimator.TrackMemory, terrain);
                cmdSteerDeg = res.CommandedSteerAngleDeg;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(learner.AcceptedWindows, Is.GreaterThan(3),
                "Mixed-rate 50 Hz tractor / 10 Hz implement stream must continue learning during brief bridging cycles");
            Assert.That(learner.ImplementModel.Effective.Kg, Is.GreaterThan(priorKg),
                "Learned implement gravity slip gain Kg should increase toward the +35% hidden slip truth");
        });

        // Inject a 0.22 s dropout (> MaxLearningImplementFixAgeSec = 0.15 s) -> Trust Gate MUST reject learning
        TrustGateStatus dropoutGate = TrustGateStatus.Accepted;
        for (int i = 0; i < 11; i++)
        {
            epochMs += 20L;
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(tractorDt, cmdSteerDeg, Speed10MphMs, tSlope, iSlope);

            var (tAntE, tAntN) = chain.GetTractorAntennaPosition(tSlope.CrossSlopeRad);
            var tFix = new SimulatedReceiverFix(
                epochMs, tAntE, tAntN, tSlope.ElevationM + cfg.TractorAntennaHeight, tSlope.ElevationM,
                chain.State.TractorHeadingRad, tSlope.CrossSlopeRad, tSlope.GradeRad, Speed10MphMs,
                IsRtkFixed: true, RollSource: ImplementRollSource.Sensor);

            var snap = estimator.Update(tFix, implementFix: null, cmdSteerDeg, terrainMap: terrain);
            dropoutGate = learner.Observe(in snap, estimator, mpc);
        }

        Assert.That(dropoutGate, Is.EqualTo(TrustGateStatus.EstimatorUnhealthy),
            "Implement fix outage exceeding MaxLearningImplementFixAgeSec (0.15 s) must be rejected by the Trust Gate");
    }

    [Test]
    public void ImplementLineMpcController_StopAndGoMidPassAndParkedOffLinePullAway_BumplessWithoutSteerSpike()
    {
        var cfg = TrailingConfig();
        var terrain = new UniformSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0);
        var chain = new SlidingKinematicChain(cfg);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(cfg, updateRateHz: 20);
        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            MaxImplementFixDropoutSec = 0.30
        });
        var mpc = new ImplementLineMpcController(cfg);
        var preview = GuidanceLinePreview.FromTrack(NorthAbTrack());

        double dt = 0.05;
        double cmdSteerDeg = 0.0;
        double lastPreStopSteerDeg = 0.0;
        double? firstResumeSteerDeg = null;
        var postSettleErrors = new List<double>();

        // 1. Steady pass at 10 mph for 6 s (120 steps)
        for (int i = 0; i < 120; i++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteerDeg, Speed10MphMs, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tFix, iFix, cmdSteerDeg, terrainMap: terrain);
            var res = mpc.Solve(snap, preview, dt, estimator.TrackMemory, terrain);
            Assert.That(res.IsValid && !res.ShouldDisengageAutoSteer, Is.True);
            Assert.That(double.IsFinite(res.CommandedSteerAngleDeg), Is.True);
            cmdSteerDeg = res.CommandedSteerAngleDeg;
            lastPreStopSteerDeg = cmdSteerDeg;
        }

        // 2. Full stop for 3 s (60 steps) with slight 0.45 m downhill drift injected while stationary
        chain.State.TractorE += 0.45;
        chain.State.ImplementAxleE += 0.45;
        chain.State.WorkingPointE += 0.45;
        for (int i = 0; i < 60; i++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteerDeg, 0.0, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tFix, iFix, cmdSteerDeg, terrainMap: terrain);
            var res = mpc.Solve(snap, preview, dt, estimator.TrackMemory, terrain);
            Assert.That(res.IsValid && !res.ShouldDisengageAutoSteer, Is.True);
            cmdSteerDeg = res.CommandedSteerAngleDeg;
        }

        // 3. Pull away: ramp 5 mph -> 10 mph over 10 s (200 steps)
        for (int i = 0; i < 200; i++)
        {
            double frac = Math.Clamp(i / 40.0, 0.0, 1.0);
            double speed = Speed5MphMs + (Speed10MphMs - Speed5MphMs) * frac;
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteerDeg, speed, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            var snap = estimator.Update(tFix, iFix, cmdSteerDeg, terrainMap: terrain);
            var res = mpc.Solve(snap, preview, dt, estimator.TrackMemory, terrain);
            Assert.That(res.IsValid && !res.ShouldDisengageAutoSteer, Is.True);
            Assert.That(double.IsFinite(res.CommandedSteerAngleDeg), Is.True);

            if (i == 0)
            {
                firstResumeSteerDeg = res.CommandedSteerAngleDeg;
                Assert.That(res.AcquisitionPhase, Is.EqualTo(PassAcquisitionPhase.Acquiring),
                    "Pulling away from 0.45 m downhill drift must re-anchor lead-in acquisition");
            }

            cmdSteerDeg = res.CommandedSteerAngleDeg;
            if (i >= 140)
            {
                var proj = preview.Project(chain.State.WorkingPointE, chain.State.WorkingPointN);
                postSettleErrors.Add(Math.Abs(proj.SignedCrossTrackM));
            }
        }

        postSettleErrors.Sort();
        double p95 = postSettleErrors[(int)Math.Ceiling(postSettleErrors.Count * 0.95) - 1];

        Assert.Multiple(() =>
        {
            Assert.That(firstResumeSteerDeg, Is.Not.Null);
            Assert.That(Math.Abs(firstResumeSteerDeg!.Value - lastPreStopSteerDeg), Is.LessThan(12.0),
                "Resume steer command should be bumpless without a violent step jump");
            Assert.That(p95, Is.LessThan(0.030),
                $"Post-resume settled working-point P95 ({p95 * 100:F2} cm) should recover within 3.0 cm");
        });
    }
}
