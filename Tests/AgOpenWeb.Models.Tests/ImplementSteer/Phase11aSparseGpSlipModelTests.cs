// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 11a ("Stronger learning — Background sparse GP candidate") unit &amp; HotPath gate suite:
/// - Cold-start safety before MinTrainingSamples.
/// - Nonlinear residual recovery across cubic side-hill breakaway, asymmetric slope/grade push,
///   and speed-dependent slip.
/// - Extrapolation uncertainty decay back to linear baseline.
/// - Linear field + noise preservation with updated baseline cancellation.
/// - Physics safety envelope clamping &amp; adversarial / NaN / collinear input robustness.
/// - Bounded sample/inducing memory with multi-regime diversity and soil-transition adaptation.
/// - RigSlipLearner Trust-Gate isolation and generation-safe Reset().
/// - Off-hot-path SparseGpBackgroundWorker execution and concurrency safety.
/// - HotPath gate: 0 B allocation and &lt; 0.1 ms lookup latency.
/// </summary>
[TestFixture]
public class Phase11aSparseGpSlipModelTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void ColdStart_BelowMinTrainingSamples_ReturnsZeroResidualAndClampedLinearBaseline()
    {
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 24
        });

        var basis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 5.0, 0.02);
        var feat = GpSlipFeatures.FromBasis(in basis, 5.0);
        var baseline = SlipCoefficients.NominalTrailingTool;
        double linearPred = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);

        // Enqueue fewer than MinTrainingSamples
        for (int i = 0; i < 8; i++)
        {
            Assert.That(gp.EnqueueObservation(in feat, in basis, linearPred + 0.03, in baseline), Is.True);
        }

        Assert.That(gp.ProcessPendingAndRefit(), Is.False);
        Assert.That(gp.IsReady, Is.False);

        var pred = gp.Predict(in feat, in basis, linearPred);
        Assert.That(pred.IsReady, Is.False);
        Assert.That(pred.RawMeanResidualRad, Is.EqualTo(0.0));
        Assert.That(pred.BoundedResidualRad, Is.EqualTo(0.0));
        Assert.That(pred.Confidence, Is.EqualTo(0.0));
        Assert.That(pred.BoundedTotalSlipRad, Is.EqualTo(linearPred).Within(1e-12));
    }

    [TestCase(0, TestName = "NonlinearRecovery_CubicSideHillBreakaway")]
    [TestCase(1, TestName = "NonlinearRecovery_AsymmetricSlopeAndDownhillPush")]
    [TestCase(2, TestName = "NonlinearRecovery_SpeedDependentSlip")]
    public void NonlinearResiduals_ReducesHeldOutRmseByAtLeast75Percent(int mode)
    {
        var baseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MaxInducingPoints = 24,
            MaxTrainingSamples = 256,
            MinTrainingSamples = 12,
            WarmupSamples = 24,
            NoiseStdRad = 0.004,
            SignalStdRad = 0.05
        });

        var rng = new Random(1110 + mode);
        var trainInputs = SampleDomainInputs(rng, count: 160, mode);
        int enqueued = 0;
        foreach (var (cross, grade, speed, kappa) in trainInputs)
        {
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            double trueRes = EvaluateNonlinearResidual(mode, cross, grade, speed, kappa);
            double noisyY = lin + trueRes + NextGaussian(rng, 0.0015);
            Assert.That(gp.EnqueueObservation(in feat, in basis, noisyY, in baseline), Is.True);
            enqueued++;
            if (enqueued % 32 == 0)
            {
                gp.ProcessPendingAndRefit();
            }
        }

        Assert.That(gp.ProcessPendingAndRefit(forceRefit: true), Is.True);
        Assert.That(gp.IsReady, Is.True);

        var testInputs = SampleDomainInputs(new Random(2220 + mode), count: 80, mode);
        double sumLinSq = 0.0;
        double sumGpSq = 0.0;

        foreach (var (cross, grade, speed, kappa) in testInputs)
        {
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            double trueRes = EvaluateNonlinearResidual(mode, cross, grade, speed, kappa);
            double trueTotal = lin + trueRes;

            var pred = gp.Predict(in feat, in basis, lin);
            double linErr = trueTotal - lin;
            double gpErr = trueTotal - pred.BoundedTotalSlipRad;
            sumLinSq += linErr * linErr;
            sumGpSq += gpErr * gpErr;
        }

        double linRmse = Math.Sqrt(sumLinSq / testInputs.Count);
        double gpRmse = Math.Sqrt(sumGpSq / testInputs.Count);
        double reduction = 1.0 - (gpRmse / Math.Max(1e-9, linRmse));

        Assert.That(reduction, Is.GreaterThanOrEqualTo(0.75),
            $"Mode {mode}: expected >= 75% RMSE reduction (lin={linRmse * 100:F2} cm-rad, gp={gpRmse * 100:F2}, reduction={reduction:P1})");
    }

    [Test]
    public void Extrapolation_FarOutsideObservedSupport_DecaysConfidenceAndResidualTowardZero()
    {
        var baseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 20,
            NoiseStdRad = 0.005,
            SignalStdRad = 0.04
        });

        var rng = new Random(1115);
        for (int i = 0; i < 60; i++)
        {
            double cross = (rng.NextDouble() * 4.0 - 2.0) * DegToRad;
            double grade = (rng.NextDouble() * 0.02 - 0.01);
            double speed = 2.5 + rng.NextDouble() * 0.5;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, curvature: 0.0);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            gp.EnqueueObservation(in feat, in basis, lin + 0.04, in baseline);
        }
        Assert.That(gp.ProcessPendingAndRefit(forceRefit: true), Is.True);

        // Query far outside training support (steep 15° hill, fast 12 mph, sharp curve)
        var farBasis = ImplementSlipPhysics.ComputeBasisFeatures(15.0 * DegToRad, -0.08, 6.0, 0.04);
        var farFeat = GpSlipFeatures.FromBasis(in farBasis, 6.0);
        double farLin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in farBasis);
        var farPred = gp.Predict(in farFeat, in farBasis, farLin);

        Assert.That(farPred.IsReady, Is.True);
        Assert.That(farPred.Confidence, Is.LessThan(0.15));
        Assert.That(Math.Abs(farPred.BoundedResidualRad), Is.LessThan(0.005));
    }

    [Test]
    public void LinearFieldWithNoise_DoesNotDistortAndCancelsEarlyWarmupResiduals()
    {
        var trueCoeffs = new SlipCoefficients(0.55, 0.022, 0.50, 0.018);
        var earlyBaseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 24,
            NoiseStdRad = 0.008,
            SignalStdRad = 0.035
        });

        var rng = new Random(1120);
        // Feed observations paired with an outdated baseline first, then updated true baseline
        for (int i = 0; i < 80; i++)
        {
            double cross = (rng.NextDouble() * 16.0 - 8.0) * DegToRad;
            double grade = rng.NextDouble() * 0.08 - 0.05;
            double speed = 3.0 + rng.NextDouble() * 2.5;
            double kappa = rng.NextDouble() * 0.04 - 0.02;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double y = ImplementSlipPhysics.EvaluateUnclamped(in trueCoeffs, in basis) + NextGaussian(rng, 0.004);
            var baselineUsed = i < 30 ? earlyBaseline : trueCoeffs;
            gp.EnqueueObservation(in feat, in basis, y, in baselineUsed);
        }

        Assert.That(gp.ProcessPendingAndRefit(forceRefit: true), Is.True);

        // Held-out evaluation against the updated true linear baseline
        double sumSq = 0.0;
        const int evalCount = 60;
        for (int i = 0; i < evalCount; i++)
        {
            double cross = (rng.NextDouble() * 16.0 - 8.0) * DegToRad;
            double grade = rng.NextDouble() * 0.08 - 0.05;
            double speed = 3.0 + rng.NextDouble() * 2.5;
            double kappa = rng.NextDouble() * 0.04 - 0.02;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in trueCoeffs, in basis);
            var pred = gp.Predict(in feat, in basis, lin);
            double diff = pred.BoundedTotalSlipRad - lin;
            sumSq += diff * diff;
        }

        double rmse = Math.Sqrt(sumSq / evalCount);
        Assert.That(rmse, Is.LessThan(0.005), $"Expected GP not to distort linear field (RMSE={rmse:F5} rad)");
    }

    [Test]
    public void PhysicsSafetyEnvelope_AndAdversarialInputs_AlwaysRemainBoundedAndFinite()
    {
        var bounds = SlipParameterBounds.DefaultImplement;
        var opts = new SparseGpOptions
        {
            Bounds = bounds,
            MinTrainingSamples = 8,
            WarmupSamples = 12,
            MaxResidualRad = 0.12,
            SignalStdRad = 0.10,
            NoiseStdRad = 0.005
        };
        var gp = new SparseGpSlipModel(opts);
        var baseline = SlipCoefficients.NominalTrailingTool;
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 5.0, 0.02);
        var feat = GpSlipFeatures.FromBasis(in basis, 5.0);
        double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);

        // NaN / Infinity inputs rejected safely
        Assert.That(gp.EnqueueObservation(new GpSlipFeatures(double.NaN, 0, 0, 4.0), in basis, 0.02, in baseline), Is.False);
        Assert.That(gp.EnqueueObservation(in feat, in basis, double.PositiveInfinity, in baseline), Is.False);
        Assert.That(gp.EnqueueObservation(in feat, in basis, 0.02, in baseline, sampleWeight: 0.0), Is.False);

        // Duplicate / collinear extreme residuals (+0.40 rad and -0.40 rad)
        for (int i = 0; i < 20; i++)
        {
            Assert.That(gp.EnqueueObservation(in feat, in basis, lin + 0.40, in baseline), Is.True);
        }
        Assert.That(gp.ProcessPendingAndRefit(forceRefit: true), Is.True);

        bounds.ComputeSlipEnvelope(in basis, out double envMin, out double envMax);
        var pred = gp.Predict(in feat, in basis, lin);
        Assert.That(double.IsFinite(pred.BoundedResidualRad), Is.True);
        Assert.That(double.IsFinite(pred.BoundedTotalSlipRad), Is.True);
        Assert.That(Math.Abs(pred.BoundedResidualRad), Is.LessThanOrEqualTo(opts.MaxResidualRad + 1e-12));
        Assert.That(pred.BoundedTotalSlipRad, Is.InRange(envMin - 1e-12, envMax + 1e-12));
        Assert.That(pred.BoundedTotalSlipRad, Is.InRange(-0.785398 - 1e-12, 0.785398 + 1e-12));
        Assert.That(pred.WasEnvelopeClamped, Is.True);

        // Also test envelope clamp when prediction query sits near extreme parameter bound
        var nearMaxLin = envMax - 0.01;
        var edgePred = gp.Predict(in feat, in basis, nearMaxLin);
        Assert.That(edgePred.BoundedTotalSlipRad, Is.LessThanOrEqualTo(envMax + 1e-12));
        Assert.That(edgePred.WasEnvelopeClamped, Is.True);

        // NaN query returns safe zero prediction
        var nanPred = gp.Predict(new GpSlipFeatures(0, double.NaN, 0, 4.0), in basis, lin);
        Assert.That(nanPred.IsReady, Is.False);
        Assert.That(nanPred.BoundedTotalSlipRad, Is.EqualTo(0.0));
        Assert.That(nanPred.BoundedResidualRad, Is.EqualTo(0.0));
    }

    [Test]
    public void BoundedMemory_MultiRegimeDiversity_AndSoilTransitionAdaptation()
    {
        const int maxSamples = 64;
        const int maxInducing = 16;
        var baseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MaxTrainingSamples = maxSamples,
            MaxInducingPoints = maxInducing,
            MinTrainingSamples = 12,
            WarmupSamples = 20,
            IngressCapacity = 128,
            NoiseStdRad = 0.005,
            SignalStdRad = 0.05
        });

        // 1. Seed hillside + curve regime with +0.05 rad residual
        var hillBasis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 5.0, 0.025);
        var hillFeat = GpSlipFeatures.FromBasis(in hillBasis, 5.0);
        double hillLin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in hillBasis);
        for (int i = 0; i < 24; i++)
        {
            gp.EnqueueObservation(in hillFeat, in hillBasis, hillLin + 0.05, in baseline);
            if ((i + 1) % 16 == 0) gp.ProcessPendingAndRefit();
        }
        gp.ProcessPendingAndRefit(forceRefit: true);

        // 2. Drive 2,000 flat samples with 0.0 rad residual (drain periodically so ring stays non-full)
        var flatBasis = ImplementSlipPhysics.ComputeBasisFeatures(0.0, 0.0, 4.5, 0.0);
        var flatFeat = GpSlipFeatures.FromBasis(in flatBasis, 4.5);
        double flatLin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in flatBasis);
        for (int i = 0; i < 2000; i++)
        {
            gp.EnqueueObservation(in flatFeat, in flatBasis, flatLin, in baseline);
            if ((i + 1) % 50 == 0)
            {
                gp.ProcessPendingAndRefit();
            }
        }
        gp.ProcessPendingAndRefit(forceRefit: true);

        var diag = gp.GetDiagnostics();
        Assert.That(diag.TrainingSampleCount, Is.LessThanOrEqualTo(maxSamples));
        Assert.That(diag.InducingPointCount, Is.LessThanOrEqualTo(maxInducing));

        // Hillside knowledge must survive long flat stretch via diversity-preserving eviction
        var hillPredAfterFlat = gp.Predict(in hillFeat, in hillBasis, hillLin);
        Assert.That(hillPredAfterFlat.Confidence, Is.GreaterThan(0.50));
        Assert.That(hillPredAfterFlat.BoundedResidualRad, Is.GreaterThan(0.02));

        // 3. Soil transition on the same hillside regime (+0.05 -> -0.04) adapts locally
        for (int i = 0; i < 40; i++)
        {
            gp.EnqueueObservation(in hillFeat, in hillBasis, hillLin - 0.04, in baseline);
            if ((i + 1) % 10 == 0) gp.ProcessPendingAndRefit();
        }
        gp.ProcessPendingAndRefit(forceRefit: true);

        var hillPredAfterShift = gp.Predict(in hillFeat, in hillBasis, hillLin);
        Assert.That(hillPredAfterShift.BoundedResidualRad, Is.LessThan(0.0),
            "Local adaptation must shift residual negative after soil transition on same hillside");
    }

    [Test]
    public void RigSlipLearner_TrustGateIsolation_AndResetUnderConcurrency()
    {
        var config = CreateTrailingConfig();
        var learner = new RigSlipLearner(config, new RigSlipLearnerOptions
        {
            EnableSparseGpCandidate = true,
            ImplementGpOptions = new SparseGpOptions { Bounds = SlipParameterBounds.DefaultImplement, MinTrainingSamples = 8 },
            TractorRearGpOptions = new SparseGpOptions { Bounds = SlipParameterBounds.DefaultTractorRear, MinTrainingSamples = 8 }
        });

        // 1. Feed rejected snapshots (unhealthy, low speed, excessive articulation, roll unavailable, hunting)
        var baseSnap = CreateValidSnapshot(epochMs: 1_000, east: 0, north: 0, headingRad: 0, speedMs: 4.5, rollRad: 8.0 * DegToRad);
        Assert.That(learner.Observe(baseSnap with { HealthStatus = EstimatorHealthStatus.ImplementFixLost }), Is.EqualTo(TrustGateStatus.EstimatorUnhealthy));
        Assert.That(learner.Observe(baseSnap with { GroundSpeedMs = 0.5 }), Is.EqualTo(TrustGateStatus.BelowMinSpeed));
        Assert.That(learner.Observe(baseSnap with { HitchJointAngleRad = 40.0 * DegToRad }), Is.EqualTo(TrustGateStatus.ExcessiveArticulation));
        Assert.That(learner.Observe(baseSnap with { TractorYawRateRadS = 1.2 }), Is.EqualTo(TrustGateStatus.UnsteadySteeringOrYawJerk));
        Assert.That(learner.ImplementGpCandidate.HasPendingObservations, Is.False);
        Assert.That(learner.TractorRearGpCandidate.HasPendingObservations, Is.False);

        // 2. Drive valid steady windows -> accepted and enqueued into both candidates
        double speed = 5.0;
        double dt = 0.1;
        long tMs = 10_000;
        for (int i = 0; i < 120; i++)
        {
            double north = i * speed * dt;
            var snap = CreateValidSnapshot(tMs, east: 0.0, north, headingRad: 0.0, speedMs: speed, rollRad: 8.0 * DegToRad);
            learner.Observe(in snap);
            tMs += 100;
        }

        Assert.That(learner.AcceptedWindows, Is.GreaterThan(10));
        Assert.That(learner.HasPendingGpTraining, Is.True);
        Assert.That(learner.ProcessPendingGpTraining(forceRefit: true), Is.True);
        Assert.That(learner.TractorRearGpCandidate.IsReady, Is.True);
        Assert.That(learner.ImplementGpCandidate.IsReady, Is.True);

        // 3. Reset under concurrent background worker activity must never resurrect stale state
        using var worker = new SparseGpBackgroundWorker(() => learner.ProcessPendingGpTraining());
        worker.Start();
        for (int round = 0; round < 20; round++)
        {
            var feat = GpSlipFeatures.FromRaw(8.0 * DegToRad, -0.04, 5.0, 0.02);
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 5.0, 0.02);
            var baseline = SlipCoefficients.NominalTrailingTool;
            for (int k = 0; k < 16; k++)
            {
                learner.ImplementGpCandidate.EnqueueObservation(in feat, in basis, 0.08, in baseline);
            }
            worker.NotifyWorkAvailable();
            learner.Reset();
        }
        worker.WaitForIdle();
        worker.Stop();

        Assert.That(learner.ImplementGpCandidate.IsReady, Is.False);
        Assert.That(learner.TractorRearGpCandidate.IsReady, Is.False);
    }

    [Test]
    public void SparseGpBackgroundWorker_RunsOffHotPathThread_AndHandlesConcurrentHotPathTraffic()
    {
        int callerThreadId = Environment.CurrentManagedThreadId;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 8,
            WarmupSamples = 16,
            RefitMinNewSamples = 4
        });

        using var worker = new SparseGpBackgroundWorker(() => gp.ProcessPendingAndRefit(), threadName: "Phase11aTestGp");
        worker.Start();

        var baseline = SlipCoefficients.NominalTrailingTool;
        var rng = new Random(1130);
        for (int i = 0; i < 120; i++)
        {
            double cross = (rng.NextDouble() * 14.0 - 7.0) * DegToRad;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, -0.03, 4.8, 0.015);
            var feat = GpSlipFeatures.FromBasis(in basis, 4.8);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            gp.EnqueueObservation(in feat, in basis, lin + 0.02 * Math.Sin(cross * 8.0), in baseline);
            if (i % 4 == 0)
            {
                worker.NotifyWorkAvailable();
            }
            var pred = gp.Predict(in feat, in basis, lin);
            Assert.That(double.IsFinite(pred.BoundedTotalSlipRad), Is.True);
        }

        Assert.That(worker.WaitForIdle(3000), Is.True);
        Assert.That(worker.WorkerThreadId, Is.Not.EqualTo(0));
        Assert.That(worker.WorkerThreadId, Is.Not.EqualTo(callerThreadId));
        Assert.That(worker.CompletedPasses, Is.GreaterThan(0));
        Assert.That(gp.IsReady, Is.True);
        Assert.That(gp.GetDiagnostics().FitCount, Is.GreaterThan(0));
    }

    [Test]
    [Category("HotPath")]
    public void HotPath_PredictEnqueueObserveAndNotify_ZeroAllocationsAndUnder01MsLookup()
    {
        var config = CreateTrailingConfig();
        var learner = new RigSlipLearner(config, new RigSlipLearnerOptions
        {
            EnableSparseGpCandidate = true,
            ImplementGpOptions = new SparseGpOptions
            {
                Bounds = SlipParameterBounds.DefaultImplement,
                MaxInducingPoints = 24,
                MinTrainingSamples = 8,
                WarmupSamples = 16
            }
        });
        var gp = learner.ImplementGpCandidate;
        var baseline = SlipCoefficients.NominalTrailingTool;
        var rng = new Random(1140);

        // Populate a full M = 24 inducing-point model
        for (int i = 0; i < 160; i++)
        {
            double cross = (rng.NextDouble() * 18.0 - 9.0) * DegToRad;
            double grade = rng.NextDouble() * 0.10 - 0.05;
            double speed = 2.0 + rng.NextDouble() * 4.0;
            double kappa = rng.NextDouble() * 0.06 - 0.03;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            gp.EnqueueObservation(in feat, in basis, lin + 0.025 * Math.Sin(cross * 10.0), in baseline);
            if ((i + 1) % 32 == 0) gp.ProcessPendingAndRefit();
        }
        Assert.That(gp.ProcessPendingAndRefit(forceRefit: true), Is.True);
        Assert.That(gp.GetDiagnostics().InducingPointCount, Is.GreaterThanOrEqualTo(16));

        // Do not run training in worker during allocation measurement so NotifyWorkAvailable runs cleanly
        using var worker = new SparseGpBackgroundWorker(() => { }, threadName: "Phase11aHotPath");
        worker.Start();

        var qBasis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 5.0, 0.02);
        var qFeat = GpSlipFeatures.FromBasis(in qBasis, 5.0);
        double qLin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in qBasis);
        var qSnap = CreateValidSnapshot(epochMs: 20_000, east: 0.0, north: 0.0, headingRad: 0.0, speedMs: 5.0, rollRad: 8.0 * DegToRad);

        // JIT warmup
        for (int i = 0; i < 200; i++)
        {
            _ = gp.Predict(in qFeat, in qBasis, qLin);
            _ = gp.PredictBoundedResidual(in qFeat, in qBasis, qLin);
            _ = gp.EnqueueObservation(in qFeat, in qBasis, qLin + 0.01, in baseline);
            var s = qSnap with { TimestampEpochMs = 20_000 + i * 20, TractorAxleN = i * 0.1, ImplementAxleN = i * 0.1 - 3.5, WorkingPointN = i * 0.1 - 3.5 };
            learner.Observe(in s);
            worker.NotifyWorkAvailable();
        }
        Assert.That(worker.WaitForIdle(2000), Is.True);
        gp.ProcessPendingAndRefit();
        learner.TractorRearGpCandidate.ProcessPendingAndRefit();

        var timingsMs = new double[1000];
        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            _ = gp.Predict(in qFeat, in qBasis, qLin);
            _ = gp.PredictBoundedResidual(in qFeat, in qBasis, qLin);
            long t1 = Stopwatch.GetTimestamp();
            timingsMs[i] = (t1 - t0) * (1000.0 / Stopwatch.Frequency) * 0.5; // per lookup

            var s = qSnap with { TimestampEpochMs = 50_000 + i * 20, TractorAxleN = i * 0.1, ImplementAxleN = i * 0.1 - 3.5, WorkingPointN = i * 0.1 - 3.5 };
            learner.Observe(in s);
            worker.NotifyWorkAvailable();
        }
        long bytesAfter = GC.GetAllocatedBytesForCurrentThread();

        Array.Sort(timingsMs);
        double meanMs = 0.0;
        for (int i = 0; i < timingsMs.Length; i++) meanMs += timingsMs[i];
        meanMs /= timingsMs.Length;
        double p95Ms = timingsMs[(int)(timingsMs.Length * 0.95)];

        TestContext.Out.WriteLine($"SparseGP lookup: mean={meanMs * 1000.0:F2} us, p95={p95Ms * 1000.0:F2} us, M={gp.GetDiagnostics().InducingPointCount}, alloc={bytesAfter - bytesBefore} B");
        Assert.That(bytesAfter - bytesBefore, Is.EqualTo(0), "SparseGP hot path (Predict, Enqueue, Observe, NotifyWorkAvailable) must allocate 0 bytes");
        Assert.That(meanMs, Is.LessThan(0.1), $"Expected mean lookup < 0.1 ms, got {meanMs:F4} ms");
        Assert.That(p95Ms, Is.LessThan(0.1), $"Expected P95 lookup < 0.1 ms, got {p95Ms:F4} ms");
    }

    private static List<(double CrossRad, double GradeRad, double SpeedMs, double Kappa)> SampleDomainInputs(
        Random rng,
        int count,
        int mode)
    {
        var list = new List<(double, double, double, double)>(count);
        for (int i = 0; i < count; i++)
        {
            double cross = mode == 2
                ? (4.0 + rng.NextDouble() * 4.0) * DegToRad
                : (rng.NextDouble() * 20.0 - 10.0) * DegToRad;
            double grade = mode == 1
                ? rng.NextDouble() * 0.10 - 0.06
                : rng.NextDouble() * 0.06 - 0.04;
            double speed = mode == 2
                ? 2.0 + rng.NextDouble() * 3.8
                : 3.5 + rng.NextDouble() * 2.0;
            double kappa = rng.NextDouble() * 0.04 - 0.02;
            list.Add((cross, grade, speed, kappa));
        }
        return list;
    }

    private static double EvaluateNonlinearResidual(int mode, double crossRad, double gradeRad, double speedMs, double kappa) =>
        mode switch
        {
            // (a) Cubic side-hill breakaway beyond ~5 deg
            0 => 0.045 * Math.Pow(Math.Sin(crossRad) / 0.15, 3.0),
            // (b) Asymmetric left/right slope + downhill push interaction
            1 => crossRad > 0.0
                ? 0.035 * Math.Sin(crossRad) * 6.0 * (1.0 + Math.Max(0.0, -Math.Sin(gradeRad)) * 8.0)
                : -0.010 * Math.Sin(Math.Abs(crossRad)) * 6.0,
            // (c) Speed-dependent nonlinear slip breakaway (5 mph vs 12 mph)
            _ => 0.042 * (1.0 / (1.0 + Math.Exp(-(speedMs - 3.6) * 2.2))) * Math.Sign(crossRad) * Math.Min(1.0, Math.Abs(crossRad) / 0.08)
        };

    private static KinematicChainConfig CreateTrailingConfig() => new()
    {
        LinkageType = ImplementLinkageType.Trailing,
        Wheelbase = 2.9,
        TractorHitchLength = 1.1,
        ImplementHitchLength = 3.5,
        ToolToPivot = 0.0,
        WorkingWidth = 8.0
    };

    private static ImplementEstimatorSnapshot CreateValidSnapshot(
        long epochMs,
        double east,
        double north,
        double headingRad,
        double speedMs,
        double rollRad) =>
        new(
            TimestampEpochMs: epochMs,
            HealthStatus: EstimatorHealthStatus.Healthy,
            IsValid: true,
            ShouldDisengageAutoSteer: false,
            OperatorWarningRequired: false,
            SafetyReason: string.Empty,
            TractorAxleE: east,
            TractorAxleN: north,
            TractorHeadingRad: headingRad,
            GroundSpeedMs: speedMs,
            TractorYawRateRadS: 0.0,
            EstimatedWheelAngleDeg: 0.0,
            TractorRollRad: rollRad,
            TractorPitchRad: -0.04,
            TractorRearSlipRad: 0.03,
            TractorRearSlipResidualRad: 0.0,
            SteeringEfficiencyEta: 1.0,
            SteeringSlip: default,
            TankAxleE: east,
            TankAxleN: north,
            TankHeadingRad: headingRad,
            TankSlipRad: 0.0,
            ImplementAxleE: east,
            ImplementAxleN: north - 4.6,
            ImplementHeadingRad: headingRad,
            ImplementYawRateRadS: 0.0,
            ImplementSlipRad: 0.05,
            ImplementSlipResidualRad: 0.0,
            HitchJointAngleRad: 0.0,
            SecondHitchJointAngleRad: 0.0,
            CrabAngleRad: 0.0,
            WorkingPointE: east,
            WorkingPointN: north - 4.6,
            WorkingPointHeadingRad: headingRad,
            ActiveRollSource: ImplementRollSource.Sensor,
            ImplementRollRad: rollRad,
            ImplementPitchRad: -0.04,
            ImplementFixAgeSec: 0.0,
            TongueLengthResidualM: 0.0,
            Lookahead1s: default);

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2) * stdDev;
    }
}
