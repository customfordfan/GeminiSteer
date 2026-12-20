// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgOpenWeb.Models.ImplementSteer;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 11b ("Stronger learning — Prequential out-scoring gate &amp; persistence") unit &amp; HotPath suite:
/// - Linear &amp; noisy linear fields keep the prequential gate closed and never degrade.
/// - Nonlinear fields (cubic breakaway, asymmetric slope/grade, speed-dependent) open the gate and cut RMSE >= 65%.
/// - Mixed-regime fields activate ONLY in nonlinear regimes and stay closed in linear &amp; unvisited regimes.
/// - Soil transitions (nonlinear -> linear) open then cleanly close the gate.
/// - JSON export/load round-trip preserves snapshot &amp; gate, supports sessionRetention &amp; length-scale rescaling,
///   and rejects corrupt / NaN / negative-MSE / bad-length payloads.
/// - RigSlipLearner, ImplementStateEstimator, and ImplementLineMpcController bumpless transfer &amp; Reset isolation.
/// - HotPath gate: 0 B allocations, &lt; 0.1 ms lookup, &lt; 2.0 ms MPC solve (both gated-off and gated-on).
/// </summary>
[TestFixture]
public class Phase11bPrequentialGateAndPersistenceTests
{
    private const double DegToRad = Math.PI / 180.0;

    private static readonly JsonSerializerOptions PairingJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Test]
    public void LinearField_NominalAndNonNominal_GateRemainsClosedAndMatchesLinearExactly()
    {
        var cases = new[]
        {
            SlipCoefficients.NominalTrailingTool,
            new SlipCoefficients(0.68, 0.032, 0.72, 0.024)
        };

        foreach (var trueCoeffs in cases)
        {
            var linModel = new OnlineLinearSlipModel(new OnlineSlipModelOptions
            {
                Prior = SlipCoefficients.NominalTrailingTool,
                Bounds = SlipParameterBounds.DefaultImplement
            });
            var gp = new SparseGpSlipModel(new SparseGpOptions
            {
                Bounds = SlipParameterBounds.DefaultImplement,
                MinTrainingSamples = 12,
                WarmupSamples = 20,
                NoiseStdRad = 0.008,
                SignalStdRad = 0.035
            });

            var rng = new Random(1150);
            for (int i = 0; i < 140; i++)
            {
                double cross = (rng.NextDouble() * 16.0 - 8.0) * DegToRad;
                double grade = rng.NextDouble() * 0.08 - 0.05;
                double speed = 3.0 + rng.NextDouble() * 2.5;
                double kappa = rng.NextDouble() * 0.04 - 0.02;
                var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
                var feat = GpSlipFeatures.FromBasis(in basis, speed);
                double y = ImplementSlipPhysics.EvaluateUnclamped(in trueCoeffs, in basis);

                double preLin = linModel.Predict(in basis);
                gp.ScorePrequential(in feat, in basis, preLin, y);
                linModel.Update(in basis, y);
                var baseline = linModel.Effective;
                gp.EnqueueObservation(in feat, in basis, y, in baseline);
                if ((i + 1) % 8 == 0)
                {
                    gp.ProcessPendingAndRefit();
                }
            }

            Assert.That(gp.HasAnyActiveRegime, Is.False, "Gate must stay closed on exact linear field");
            var evalBasis = ImplementSlipPhysics.ComputeBasisFeatures(7.0 * DegToRad, -0.04, 4.8, 0.015);
            var evalFeat = GpSlipFeatures.FromBasis(in evalBasis, 4.8);
            double evalLin = linModel.Predict(in evalBasis);
            var pred = gp.PredictGated(in evalFeat, in evalBasis, evalLin);

            Assert.That(pred.IsActive, Is.False);
            Assert.That(pred.GateWeight, Is.EqualTo(0.0));
            Assert.That(pred.GatedResidualRad, Is.EqualTo(0.0));
            Assert.That(pred.BoundedTotalSlipRad, Is.EqualTo(evalLin).Within(1e-12));
        }
    }

    [TestCase(0.005, 1160)]
    [TestCase(0.005, 1161)]
    [TestCase(0.015, 1162)]
    [TestCase(0.015, 1163)]
    public void NoisyLinearField_ModerateAndHeavyNoise_NeverActivatesOrDegrades(double noiseStd, int seed)
    {
        var trueCoeffs = new SlipCoefficients(0.55, 0.022, 0.50, 0.018);
        var linModel = new OnlineLinearSlipModel(new OnlineSlipModelOptions
        {
            Prior = SlipCoefficients.NominalTrailingTool,
            Bounds = SlipParameterBounds.DefaultImplement
        });
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 24,
            NoiseStdRad = 0.008,
            SignalStdRad = 0.035
        });

        var rng = new Random(seed);
        for (int i = 0; i < 160; i++)
        {
            double cross = (rng.NextDouble() * 16.0 - 8.0) * DegToRad;
            double grade = rng.NextDouble() * 0.08 - 0.05;
            double speed = 3.0 + rng.NextDouble() * 2.5;
            double kappa = rng.NextDouble() * 0.04 - 0.02;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double y = ImplementSlipPhysics.EvaluateUnclamped(in trueCoeffs, in basis) + NextGaussian(rng, noiseStd);

            double preLin = linModel.Predict(in basis);
            gp.ScorePrequential(in feat, in basis, preLin, y);
            linModel.Update(in basis, y);
            var baseline = linModel.Effective;
            gp.EnqueueObservation(in feat, in basis, y, in baseline);
            if ((i + 1) % 8 == 0)
            {
                gp.ProcessPendingAndRefit();
            }
        }

        double sumLinSq = 0.0;
        double sumGatedSq = 0.0;
        const int evalCount = 80;
        for (int i = 0; i < evalCount; i++)
        {
            double cross = (rng.NextDouble() * 16.0 - 8.0) * DegToRad;
            double grade = rng.NextDouble() * 0.08 - 0.05;
            double speed = 3.0 + rng.NextDouble() * 2.5;
            double kappa = rng.NextDouble() * 0.04 - 0.02;
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double yTrue = ImplementSlipPhysics.EvaluateUnclamped(in trueCoeffs, in basis);
            double linPred = linModel.Predict(in basis);
            var gated = gp.PredictGated(in feat, in basis, linPred);

            Assert.That(gated.GateWeight, Is.EqualTo(0.0), $"Noisy linear field (sigma={noiseStd}, seed={seed}) must not open GP gate");
            sumLinSq += (yTrue - linPred) * (yTrue - linPred);
            sumGatedSq += (yTrue - gated.BoundedTotalSlipRad) * (yTrue - gated.BoundedTotalSlipRad);
        }

        double linRmse = Math.Sqrt(sumLinSq / evalCount);
        double gatedRmse = Math.Sqrt(sumGatedSq / evalCount);
        Assert.That(gatedRmse, Is.LessThanOrEqualTo(linRmse + 1e-4));
    }

    [TestCase(0, TestName = "NonlinearGate_CubicSideHillBreakaway")]
    [TestCase(1, TestName = "NonlinearGate_AsymmetricSlopeAndDownhillPush")]
    [TestCase(2, TestName = "NonlinearGate_SpeedDependentSlip")]
    public void NonlinearFields_CubicAsymmetricAndSpeedDependent_GateActivatesAndCutsRmse(int mode)
    {
        var baseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MaxInducingPoints = 24,
            MaxTrainingSamples = 256,
            MinTrainingSamples = 12,
            WarmupSamples = 24,
            NoiseStdRad = 0.005,
            SignalStdRad = 0.05
        });

        var rng = new Random(1170 + mode);
        var train = SampleDomainInputs(rng, count: 160, mode);
        for (int i = 0; i < train.Count; i++)
        {
            var (cross, grade, speed, kappa) = train[i];
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            double y = lin + EvaluateNonlinearResidual(mode, cross, grade, speed, kappa) + NextGaussian(rng, 0.0015);

            gp.ScorePrequential(in feat, in basis, lin, y);
            gp.EnqueueObservation(in feat, in basis, y, in baseline);
            if ((i + 1) % 8 == 0)
            {
                gp.ProcessPendingAndRefit();
            }
        }
        gp.ProcessPendingAndRefit(forceRefit: true);

        // Score one more pass over the domain so regime cells evaluate the final refined GP snapshot
        var scorePass = SampleDomainInputs(new Random(1180 + mode), count: 160, mode);
        foreach (var (cross, grade, speed, kappa) in scorePass)
        {
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            double y = lin + EvaluateNonlinearResidual(mode, cross, grade, speed, kappa) + NextGaussian(rng, 0.0015);
            gp.ScorePrequential(in feat, in basis, lin, y);
        }

        Assert.That(gp.HasAnyActiveRegime, Is.True);

        var test = SampleDomainInputs(new Random(2190 + mode), count: 80, mode);
        double sumLinSq = 0.0;
        double sumGatedSq = 0.0;
        double sumNonlinearGateWeight = 0.0;
        int nonlinearCount = 0;

        foreach (var (cross, grade, speed, kappa) in test)
        {
            var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var feat = GpSlipFeatures.FromBasis(in basis, speed);
            double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
            double trueRes = EvaluateNonlinearResidual(mode, cross, grade, speed, kappa);
            double yTrue = lin + trueRes;
            var pred = gp.PredictGated(in feat, in basis, lin);

            if (Math.Abs(trueRes) >= 0.010)
            {
                sumNonlinearGateWeight += pred.GateWeight;
                nonlinearCount++;
            }
            sumLinSq += (yTrue - lin) * (yTrue - lin);
            sumGatedSq += (yTrue - pred.BoundedTotalSlipRad) * (yTrue - pred.BoundedTotalSlipRad);
        }

        double meanNonlinearGateWeight = nonlinearCount > 0 ? sumNonlinearGateWeight / nonlinearCount : 0.0;
        double linRmse = Math.Sqrt(sumLinSq / test.Count);
        double gatedRmse = Math.Sqrt(sumGatedSq / test.Count);
        double reduction = 1.0 - (gatedRmse / Math.Max(1e-9, linRmse));

        TestContext.Out.WriteLine($"Mode {mode}: nlGate={meanNonlinearGateWeight:F3} (n={nonlinearCount}), linRMSE={linRmse:F4}, gatedRMSE={gatedRmse:F4}, reduction={reduction:P1}");
        Assert.That(nonlinearCount, Is.GreaterThan(0));
        Assert.That(meanNonlinearGateWeight, Is.GreaterThan(0.80));
        Assert.That(reduction, Is.GreaterThanOrEqualTo(0.65));
    }

    [Test]
    public void MixedRegimeField_ActivatesOnlyInNonlinearRegime_StaysClosedInLinearAndUnvisitedRegimes()
    {
        var baseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 20,
            NoiseStdRad = 0.005,
            SignalStdRad = 0.045,
            RegimeKernelBandwidth = 0.35,
            RegimeCellMergeDistanceSq = 0.25
        });

        var rng = new Random(1200);
        // Regime A (linear, negative cross slope around -7 deg, speed ~4.0 m/s)
        // Regime B (strong nonlinear breakaway, positive cross slope around +8 deg, speed ~4.5 m/s)
        // Regime C (unvisited: cross slope +1 deg, speed 12 m/s / steep curve)
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 60; i++)
            {
                bool regimeB = (i % 2) == 1;
                double cross = regimeB
                    ? (8.0 + (rng.NextDouble() - 0.5) * 1.5) * DegToRad
                    : (-7.0 + (rng.NextDouble() - 0.5) * 1.5) * DegToRad;
                double grade = -0.04;
                double speed = regimeB ? 4.5 : 4.0;
                double kappa = 0.0;
                var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
                var feat = GpSlipFeatures.FromBasis(in basis, speed);
                double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
                double res = regimeB ? 0.045 : 0.0;
                double y = lin + res + NextGaussian(rng, 0.001);

                gp.ScorePrequential(in feat, in basis, lin, y);
                gp.EnqueueObservation(in feat, in basis, y, in baseline);
                if ((i + 1) % 8 == 0)
                {
                    gp.ProcessPendingAndRefit();
                }
            }
            gp.ProcessPendingAndRefit(forceRefit: true);
        }

        var basisA = ImplementSlipPhysics.ComputeBasisFeatures(-7.0 * DegToRad, -0.04, 4.0, 0.0);
        var featA = GpSlipFeatures.FromBasis(in basisA, 4.0);
        var predA = gp.PredictGated(in featA, in basisA, ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basisA));

        var basisB = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 4.5, 0.0);
        var featB = GpSlipFeatures.FromBasis(in basisB, 4.5);
        var predB = gp.PredictGated(in featB, in basisB, ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basisB));

        var basisC = ImplementSlipPhysics.ComputeBasisFeatures(1.0 * DegToRad, 0.05, 8.0, 0.06);
        var featC = GpSlipFeatures.FromBasis(in basisC, 8.0);
        var predC = gp.PredictGated(in featC, in basisC, ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basisC));

        TestContext.Out.WriteLine($"Gate A(linear)={predA.GateWeight:F3}, Gate B(nonlinear)={predB.GateWeight:F3}, Gate C(unvisited)={predC.GateWeight:F3}");
        Assert.That(predB.GateWeight, Is.GreaterThan(0.80));
        Assert.That(predA.GateWeight, Is.LessThan(0.05));
        Assert.That(predC.GateWeight, Is.EqualTo(0.0));
    }

    [Test]
    public void SoilTransition_NonlinearToLinear_GateOpensThenClosesCleanly()
    {
        var baseline = SlipCoefficients.NominalTrailingTool;
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 16,
            NoiseStdRad = 0.005,
            SignalStdRad = 0.045,
            RegimeEwmaWindowSamples = 10.0,
            MinPrequentialSamplesToActivate = 4.0,
            FullPrequentialSamples = 8.0
        });

        var basis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 4.8, 0.0);
        var feat = GpSlipFeatures.FromBasis(in basis, 4.8);
        double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);

        // Phase 1: strong nonlinear residual -> gate opens
        for (int i = 0; i < 40; i++)
        {
            double y = lin + 0.045;
            gp.ScorePrequential(in feat, in basis, lin, y);
            gp.EnqueueObservation(in feat, in basis, y, in baseline);
            if ((i + 1) % 6 == 0) gp.ProcessPendingAndRefit();
        }
        gp.ProcessPendingAndRefit(forceRefit: true);
        for (int i = 0; i < 16; i++)
        {
            gp.ScorePrequential(in feat, in basis, lin, lin + 0.045);
        }

        double gateWhenNonlinear = gp.PredictGated(in feat, in basis, lin).GateWeight;
        Assert.That(gateWhenNonlinear, Is.GreaterThan(0.80), "Gate must open during nonlinear regime");

        // Phase 2: transition back to exact linear field -> GP over-predicts and gate closes cleanly
        for (int i = 0; i < 60; i++)
        {
            gp.ScorePrequential(in feat, in basis, lin, lin);
            gp.EnqueueObservation(in feat, in basis, lin, in baseline);
            if ((i + 1) % 8 == 0) gp.ProcessPendingAndRefit();
        }

        double gateAfterLinear = gp.PredictGated(in feat, in basis, lin).GateWeight;
        TestContext.Out.WriteLine($"Transition gate: nonlinear={gateWhenNonlinear:F3} -> linear={gateAfterLinear:F3}");
        Assert.That(gateAfterLinear, Is.LessThan(0.05), "Gate must close after transition back to linear soil");
    }

    [Test]
    public void SerializationRoundTrip_JsonExportLoad_PreservesSnapshotGateAndContinuesTraining()
    {
        var baseline = SlipCoefficients.NominalTrailingTool;
        var opts = new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MinTrainingSamples = 12,
            WarmupSamples = 20,
            NoiseStdRad = 0.005,
            SignalStdRad = 0.045
        };
        var gp = new SparseGpSlipModel(opts);

        var rng = new Random(1210);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < 40; i++)
            {
                double cross = (6.0 + (rng.NextDouble() - 0.5) * 4.0) * DegToRad;
                var basis = ImplementSlipPhysics.ComputeBasisFeatures(cross, -0.04, 4.5, 0.0);
                var feat = GpSlipFeatures.FromBasis(in basis, 4.5);
                double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
                double y = lin + 0.038 * Math.Sin(cross * 8.0);
                gp.ScorePrequential(in feat, in basis, lin, y);
                gp.EnqueueObservation(in feat, in basis, y, in baseline);
                if ((i + 1) % 8 == 0) gp.ProcessPendingAndRefit();
            }
            gp.ProcessPendingAndRefit(forceRefit: true);
        }

        var queryBasis = ImplementSlipPhysics.ComputeBasisFeatures(6.5 * DegToRad, -0.04, 4.5, 0.0);
        var queryFeat = GpSlipFeatures.FromBasis(in queryBasis, 4.5);
        double queryLin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in queryBasis);
        var before = gp.PredictGated(in queryFeat, in queryBasis, queryLin);
        Assert.That(before.GateWeight, Is.GreaterThan(0.50));

        // JSON round-trip
        var exported = gp.ExportState();
        string json = JsonSerializer.Serialize(exported, PairingJsonOptions);
        var deserialized = JsonSerializer.Deserialize<LearnedSparseGpState>(json, PairingJsonOptions);
        Assert.That(SparseGpSlipModel.ValidateState(deserialized), Is.True);

        var reloaded = new SparseGpSlipModel(opts);
        Assert.That(reloaded.LoadState(deserialized, sessionRetention: 1.0), Is.True);
        var after = reloaded.PredictGated(in queryFeat, in queryBasis, queryLin);

        Assert.That(after.IsReady, Is.True);
        Assert.That(after.GateWeight, Is.EqualTo(before.GateWeight).Within(1e-6));
        Assert.That(after.GatedResidualRad, Is.EqualTo(before.GatedResidualRad).Within(1e-6));

        // Continued training works cleanly after reload
        for (int i = 0; i < 12; i++)
        {
            Assert.That(reloaded.EnqueueObservation(in queryFeat, in queryBasis, queryLin + 0.03, in baseline), Is.True);
        }
        Assert.That(reloaded.ProcessPendingAndRefit(forceRefit: true), Is.True);

        // sessionRetention scaling reduces effective samples & zero clears state
        var retained = new SparseGpSlipModel(opts);
        Assert.That(retained.LoadState(deserialized, sessionRetention: 0.25), Is.True);
        Assert.That(retained.PredictGated(in queryFeat, in queryBasis, queryLin).LocalEffectiveSamples,
            Is.LessThan(before.LocalEffectiveSamples));

        var cleared = new SparseGpSlipModel(opts);
        Assert.That(cleared.LoadState(deserialized, sessionRetention: 0.0), Is.True);
        Assert.That(cleared.IsReady, Is.False);
        Assert.That(cleared.HasAnyActiveRegime, Is.False);

        // Length-scale change rescales regime coordinates cleanly
        var rescaled = new SparseGpSlipModel(opts with { LengthScaleSinCross = 0.28 });
        Assert.That(rescaled.LoadState(deserialized, sessionRetention: 1.0), Is.True);
        Assert.That(rescaled.IsReady, Is.True);

        // Corrupt payloads are rejected cleanly
        Assert.That(SparseGpSlipModel.ValidateState(null), Is.False);

        var nanState = gp.ExportState();
        nanState.PackedSamples[0] = double.NaN;
        Assert.That(reloaded.LoadState(nanState), Is.False);
        Assert.That(reloaded.IsReady, Is.False);

        var negMseState = gp.ExportState();
        negMseState.PackedRegimeCells[4] = -0.01;
        Assert.That(SparseGpSlipModel.ValidateState(negMseState), Is.False);

        var badLenState = gp.ExportState();
        badLenState.PackedSamples = new double[3];
        Assert.That(SparseGpSlipModel.ValidateState(badLenState), Is.False);
    }

    [Test]
    public void RigSlipLearner_EstimatorAndMpc_BumplessTransferAndResetIsolation()
    {
        var cfg = CreateTrailingConfig();
        var learner = new RigSlipLearner(cfg, new RigSlipLearnerOptions
        {
            EnableSparseGpCandidate = true,
            EnableSparseGpActivation = true,
            ImplementGpOptions = new SparseGpOptions
            {
                Bounds = SlipParameterBounds.DefaultImplement,
                MinTrainingSamples = 8,
                WarmupSamples = 12,
                NoiseStdRad = 0.005,
                SignalStdRad = 0.045,
                MinPrequentialSamplesToActivate = 4.0,
                FullPrequentialSamples = 8.0
            }
        });
        var estimator = new ImplementStateEstimator(cfg, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });
        var mpc = new ImplementLineMpcController(cfg);

        // Drive SlidingKinematicChain on a straight 8 deg side-hill for 40 steps at 20 Hz
        // with roll-projected antennas so the estimator is in clean steady state (implKappa ~ 0).
        const double rollRad = 8.0 * DegToRad;
        const double pitchRad = -0.04;
        const double speedMs = 4.5;
        var slope = new GroundSlope(ElevationM: 297.0, CrossSlopeRad: rollRad, GradeRad: pitchRad);
        var chain = new SlidingKinematicChain(cfg)
        {
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = SlipParameters.NominalTrailingTool
        };
        chain.Reset(0.0, 10.0, 0.0);

        long epochMs = 1_000_000;
        for (int step = 0; step < 40; step++)
        {
            chain.Step(0.05, 0.0, speedMs, slope, slope);
            epochMs += 50;
            var st = chain.State;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, st.TractorE, st.TractorN, st.TractorHeadingRad, rollRad);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, st.ImplementAxleE, st.ImplementAxleN, st.ImplementHeadingRad, rollRad);
            var tFix = new SimulatedReceiverFix(epochMs, tAntE, tAntN, 300.1, 297.0, st.TractorHeadingRad, rollRad, pitchRad, speedMs, true, ImplementRollSource.Sensor);
            var iFix = new SimulatedReceiverFix(epochMs, iAntE, iAntN, 299.0, 297.0, st.ImplementHeadingRad, rollRad, pitchRad, speedMs, true, ImplementRollSource.Sensor);
            estimator.Update(tFix, iFix, commandedSteerAngleDeg: 0.0);
        }

        // Populate nonlinear GP residual & activate at the steady-state operating point
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(rollRad, pitchRad, speedMs, 0.0);
        var feat = GpSlipFeatures.FromBasis(in basis, speedMs);
        var baseline = learner.ImplementModel.Effective;
        double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);
        for (int i = 0; i < 24; i++)
        {
            learner.ImplementGpCandidate.EnqueueObservation(in feat, in basis, lin + 0.045, in baseline);
            if ((i + 1) % 6 == 0) learner.ProcessPendingGpTraining();
        }
        learner.ProcessPendingGpTraining(forceRefit: true);
        for (int i = 0; i < 16; i++)
        {
            learner.ImplementGpCandidate.ScorePrequential(in feat, in basis, lin, lin + 0.045);
        }

        Assert.That(learner.ImplementGpCandidate.IsGateEligibleFast, Is.True);
        double betaBefore = estimator.Current.ImplementSlipRad;
        double dBetaBefore = estimator.Current.ImplementSlipResidualRad;
        learner.SyncTargets(estimator, mpc);

        chain.Step(0.05, 0.0, speedMs, slope, slope);
        epochMs += 50;
        var stNext = chain.State;
        var (tAntE2, tAntN2) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, stNext.TractorE, stNext.TractorN, stNext.TractorHeadingRad, rollRad);
        var (iAntE2, iAntN2) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, stNext.ImplementAxleE, stNext.ImplementAxleN, stNext.ImplementHeadingRad, rollRad);
        var afterSync = estimator.Update(
            new SimulatedReceiverFix(epochMs, tAntE2, tAntN2, 300.1, 297.0, stNext.TractorHeadingRad, rollRad, pitchRad, speedMs, true, ImplementRollSource.Sensor),
            new SimulatedReceiverFix(epochMs, iAntE2, iAntN2, 299.0, 297.0, stNext.ImplementHeadingRad, rollRad, pitchRad, speedMs, true, ImplementRollSource.Sensor),
            commandedSteerAngleDeg: 0.0);

        // Bumpless transfer: total estimated slip stays continuous while residual shifts to cancel the GP step
        Assert.That(Math.Abs(afterSync.ImplementSlipRad - betaBefore), Is.LessThan(0.01));
        Assert.That(afterSync.ImplementSlipResidualRad, Is.LessThan(dBetaBefore - 0.02));
        Assert.That(learner.Current.ImplementGpActive, Is.True);

        // Reset clears learner, estimator, and MPC cleanly
        learner.Reset();
        estimator.ResetLearnedModel();
        mpc.ResetLearnedModel();
        Assert.That(learner.ImplementGpCandidate.IsReady, Is.False);
        Assert.That(learner.ImplementGpCandidate.HasAnyActiveRegime, Is.False);
        Assert.That(learner.Current.ImplementGpActive, Is.False);
    }

    [Test]
    [Category("HotPath")]
    public void HotPath_ScorePrequentialPredictGatedAndActiveMpc_ZeroAllocationsAndTimingGates()
    {
        var cfg = CreateTrailingConfig();
        var gp = new SparseGpSlipModel(new SparseGpOptions
        {
            Bounds = SlipParameterBounds.DefaultImplement,
            MaxInducingPoints = 24,
            MinTrainingSamples = 8,
            WarmupSamples = 16,
            MinPrequentialSamplesToActivate = 4.0,
            FullPrequentialSamples = 8.0
        });
        var estimator = new ImplementStateEstimator(cfg);
        var mpc = new ImplementLineMpcController(cfg);
        var preview = GuidanceLinePreview.FromABPoints(0.0, 0.0, 0.0, 400.0);

        var baseline = SlipCoefficients.NominalTrailingTool;
        var rng = new Random(1220);
        for (int i = 0; i < 160; i++)
        {
            double cross = (rng.NextDouble() * 18.0 - 9.0) * DegToRad;
            double grade = rng.NextDouble() * 0.08 - 0.05;
            double speed = 2.5 + rng.NextDouble() * 3.0;
            double kappa = rng.NextDouble() * 0.04 - 0.02;
            var b = ImplementSlipPhysics.ComputeBasisFeatures(cross, grade, speed, kappa);
            var f = GpSlipFeatures.FromBasis(in b, speed);
            double l = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in b);
            double y = l + 0.04 * Math.Sin(cross * 8.0);
            gp.ScorePrequential(in f, in b, l, y);
            gp.EnqueueObservation(in f, in b, y, in baseline);
            if ((i + 1) % 32 == 0) gp.ProcessPendingAndRefit();
        }
        gp.ProcessPendingAndRefit(forceRefit: true);

        var qBasis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 4.5, 0.0);
        var qFeat = GpSlipFeatures.FromBasis(in qBasis, 4.5);
        double qLin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in qBasis);
        double qY = qLin + 0.04 * Math.Sin(8.0 * DegToRad * 8.0);

        // 1. Measure gated-off fast path
        long bytesOffBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            _ = gp.PredictGated(in qFeat, in qBasis, qLin);
        }
        long bytesOffAfter = GC.GetAllocatedBytesForCurrentThread();

        // Activate regime around query point
        for (int i = 0; i < 20; i++)
        {
            gp.ScorePrequential(in qFeat, in qBasis, qLin, qY);
        }
        bool eligibleNow = gp.IsGateEligibleFast;

        mpc.SetActiveSlipCoefficients(SlipCoefficients.NominalTractorRear, baseline, null, null, gp);
        var snap = CreateValidSnapshot(50_000, 0.0, 20.0, 0.0, 4.5, 8.0 * DegToRad);
        mpc.BeginPassAcquisition(snap, preview);

        // JIT warmup
        for (int i = 0; i < 100; i++)
        {
            _ = gp.ScorePrequential(in qFeat, in qBasis, qLin, qY);
            _ = gp.PredictGated(in qFeat, in qBasis, qLin);
            _ = mpc.Solve(snap, preview, 0.05);
        }

        // 2. Measure gated-on ScorePrequential + PredictGated + Active MPC Solve
        var lookupMs = new double[500];
        var mpcMs = new double[200];
        long bytesOnBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            _ = gp.ScorePrequential(in qFeat, in qBasis, qLin, qY);
            long t0 = Stopwatch.GetTimestamp();
            _ = gp.PredictGated(in qFeat, in qBasis, qLin);
            long t1 = Stopwatch.GetTimestamp();
            lookupMs[i] = (t1 - t0) * (1000.0 / Stopwatch.Frequency);
        }
        for (int i = 0; i < 200; i++)
        {
            var r = mpc.Solve(snap, preview, 0.05);
            mpcMs[i] = r.SolveTimeMs;
        }
        long bytesOnAfter = GC.GetAllocatedBytesForCurrentThread();

        Array.Sort(lookupMs);
        Array.Sort(mpcMs);
        double lookupP95 = lookupMs[(int)(lookupMs.Length * 0.95)];
        double mpcMean = 0.0;
        for (int i = 0; i < mpcMs.Length; i++) mpcMean += mpcMs[i];
        mpcMean /= mpcMs.Length;
        double mpcP95 = mpcMs[(int)(mpcMs.Length * 0.95)];

        TestContext.Out.WriteLine($"Phase11b HotPath: gatedOffAlloc={bytesOffAfter - bytesOffBefore} B, gatedOnAlloc={bytesOnAfter - bytesOnBefore} B, lookupP95={lookupP95 * 1000.0:F2} us, mpcMean={mpcMean:F3} ms, mpcP95={mpcP95:F3} ms");

        Assert.That(eligibleNow, Is.True);
        Assert.That(bytesOffAfter - bytesOffBefore, Is.EqualTo(0));
        Assert.That(bytesOnAfter - bytesOnBefore, Is.EqualTo(0));
        Assert.That(lookupP95, Is.LessThan(0.1));
        Assert.That(mpcMean, Is.LessThan(2.0));
        Assert.That(mpcP95, Is.LessThan(2.0));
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
            0 => 0.045 * Math.Pow(Math.Sin(crossRad) / 0.15, 3.0),
            1 => crossRad > 0.0
                ? 0.035 * Math.Sin(crossRad) * 6.0 * (1.0 + Math.Max(0.0, -Math.Sin(gradeRad)) * 8.0)
                : -0.010 * Math.Sin(Math.Abs(crossRad)) * 6.0,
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
