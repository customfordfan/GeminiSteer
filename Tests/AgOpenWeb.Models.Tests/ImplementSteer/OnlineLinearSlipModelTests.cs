// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

[TestFixture]
public class OnlineLinearSlipModelTests
{
    private const double DegToRad = Math.PI / 180.0;

    [Test]
    public void OutOfTheBox_ZeroUpdates_MatchesPhysicsPriorIdentically()
    {
        var model = new OnlineLinearSlipModel();
        var features = ImplementSlipPhysics.ComputeBasisFeatures(
            8.0 * DegToRad, -0.04, 5.0, 1.0 / 40.0);

        double expected = ImplementSlipPhysics.CalculateSlipAngle(
            SlipParameters.NominalTrailingTool, 8.0 * DegToRad, -0.04, 5.0, 1.0 / 40.0);

        Assert.That(model.TrustedWindowCount, Is.EqualTo(0));
        Assert.That(model.TrustWeight, Is.EqualTo(0.0));
        Assert.That(model.Effective, Is.EqualTo(SlipCoefficients.NominalTrailingTool));
        Assert.That(model.Predict(in features), Is.EqualTo(expected).Within(1e-12));
        Assert.That(model.GetDirectionalConfidence(in features), Is.EqualTo(0.0));
    }

    [Test]
    public void PartialExcitation_FlatField_UpdatesOnlySoilBiasAndPreservesSlopePrior()
    {
        var model = new OnlineLinearSlipModel();
        var flatFeatures = ImplementSlipPhysics.ComputeBasisFeatures(0.0, 0.0, 4.5, 0.0);

        for (int i = 0; i < 16; i++)
        {
            model.Update(in flatFeatures, measuredBetaRad: 0.030, sampleWeight: 1.0);
        }

        var raw = model.RawLearned;
        Assert.That(raw.SoilBias, Is.EqualTo(0.030).Within(0.004));
        Assert.That(raw.Kg, Is.EqualTo(model.Prior.Kg).Within(1e-9), "Flat driving must never perturb Kg");
        Assert.That(raw.Kc, Is.EqualTo(model.Prior.Kc).Within(1e-9), "Flat driving must never perturb Kc");
        Assert.That(raw.Kp, Is.EqualTo(model.Prior.Kp).Within(1e-9), "Flat driving must never perturb Kp");
        Assert.That(model.GetDirectionalConfidence(in flatFeatures), Is.GreaterThan(0.85));

        var curveFeatures = ImplementSlipPhysics.ComputeBasisFeatures(0.0, 0.0, 5.0, 0.025);
        var pureCurveDir = new SlipBasisFeatures(0.0, -0.625, 0.0, 0.0);
        Assert.That(model.GetDirectionalConfidence(in pureCurveDir), Is.LessThan(0.05),
            "Unexcited curve direction must retain near-zero directional confidence");
        Assert.That(model.GetDirectionalConfidence(in curveFeatures), Is.LessThan(0.85),
            "Combined curve feature with excited bias must remain below full confidence");
    }

    [Test]
    public void FullExcitation_RecoversAllFourCoefficientsAndDirectionalConfidence()
    {
        var truth = new SlipCoefficients(Kg: 0.72, Kc: 0.032, Kp: 0.85, SoilBias: 0.024);
        var model = new OnlineLinearSlipModel();
        var rng = new Random(701);

        // Drive across varied side hills, flat passes, downhill grades, and right/left curves
        for (int i = 0; i < 120; i++)
        {
            double crossRad = ((i % 3) switch { 0 => 8.0, 1 => -8.0, _ => 2.0 }) * DegToRad;
            double gradeRad = ((i / 3) % 2 == 0 ? -0.05 : 0.02);
            double speed = 4.2 + (i % 4) * 0.4;
            double kappa = ((i / 6) % 3) switch { 0 => 0.025, 1 => -0.025, _ => 0.0 };

            var phi = ImplementSlipPhysics.ComputeBasisFeatures(crossRad, gradeRad, speed, kappa);
            double y = ImplementSlipPhysics.EvaluateUnclamped(in truth, in phi) + NextGaussian(rng, 0.0025);
            model.Update(in phi, y, sampleWeight: 1.0);
        }

        var eff = model.Effective;
        Assert.That(model.TrustWeight, Is.GreaterThan(0.95));
        Assert.That(model.SkillScore, Is.GreaterThan(0.75));
        Assert.That(eff.Kg, Is.EqualTo(truth.Kg).Within(0.05));
        Assert.That(eff.Kc, Is.EqualTo(truth.Kc).Within(0.005));
        Assert.That(eff.Kp, Is.EqualTo(truth.Kp).Within(0.15));
        Assert.That(eff.SoilBias, Is.EqualTo(truth.SoilBias).Within(0.004));
        Assert.That(model.Current.MeanDirectionalConfidence, Is.GreaterThan(0.70));
    }

    [Test]
    public void MidFieldSoilTransition_DirectionalForgettingAdaptsWithoutLosingUnexcitedAxes()
    {
        var model = new OnlineLinearSlipModel();
        var firm = new SlipCoefficients(0.35, 0.015, 0.40, 0.000);
        var sand = new SlipCoefficients(0.82, 0.034, 0.78, 0.030);

        // Phase A: Firm soil with hill + curve excitation
        for (int i = 0; i < 60; i++)
        {
            double cross = (i % 2 == 0 ? 8.0 : -6.0) * DegToRad;
            double kappa = (i % 3 == 0 ? 0.025 : -0.015);
            var phi = ImplementSlipPhysics.ComputeBasisFeatures(cross, -0.03, 5.0, kappa);
            model.Update(in phi, ImplementSlipPhysics.EvaluateUnclamped(in firm, in phi));
        }
        double learnedFirmKc = model.Effective.Kc;
        Assert.That(learnedFirmKc, Is.EqualTo(0.015).Within(0.004));

        // Phase B: Enter flat sandy patch (only SoilBias is excited; Kc must NOT be forgotten!)
        for (int i = 0; i < 40; i++)
        {
            var flatPhi = ImplementSlipPhysics.ComputeBasisFeatures(0.0, 0.0, 4.5, 0.0);
            model.Update(in flatPhi, sand.SoilBias);
        }
        Assert.That(model.Effective.SoilBias, Is.EqualTo(sand.SoilBias).Within(0.005));
        Assert.That(model.Effective.Kc, Is.EqualTo(learnedFirmKc).Within(0.003),
            "Directional forgetting must preserve Kc when driving straight on flat ground");

        // Phase C: Now hit a sandy side hill and curve -> directional forgetting adapts Kg & Kc smoothly
        for (int i = 0; i < 90; i++)
        {
            double cross = (i % 2 == 0 ? 8.0 : -8.0) * DegToRad;
            double kappa = (i % 3 == 0 ? 0.024 : -0.024);
            var phi = ImplementSlipPhysics.ComputeBasisFeatures(cross, -0.04, 5.0, kappa);
            model.Update(in phi, ImplementSlipPhysics.EvaluateUnclamped(in sand, in phi));
        }
        Assert.That(model.Effective.Kg, Is.GreaterThan(0.68));
        Assert.That(model.Effective.Kc, Is.GreaterThan(0.026));
    }

    [Test]
    public void AdversarialInputs_HardBoxBoundsEnforcedAndPrequentialScorerFallsBackToPhysics()
    {
        var model = new OnlineLinearSlipModel();
        var bounds = model.Options.Bounds;
        var phi = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.05, 5.5, 0.03);

        // Feed extreme unphysical slip values
        for (int i = 0; i < 20; i++)
        {
            model.Update(in phi, measuredBetaRad: 0.44, sampleWeight: 1.0);
        }

        var raw = model.RawLearned;
        Assert.That(raw.Kg, Is.InRange(bounds.MinKg, bounds.MaxKg));
        Assert.That(raw.Kc, Is.InRange(bounds.MinKc, bounds.MaxKc));
        Assert.That(raw.Kp, Is.InRange(bounds.MinKp, bounds.MaxKp));
        Assert.That(raw.SoilBias, Is.InRange(bounds.MinBiasRad, bounds.MaxBiasRad));

        // Now test prequential scorer fallback when seeded with an inverted/stale wrong model:
        // Build a poisoned state that predicts -0.10 rad bias, then feed observations that match nominal physics!
        var poisonedModel = new OnlineLinearSlipModel();
        var flat = ImplementSlipPhysics.ComputeBasisFeatures(0.0, 0.0, 4.5, 0.0);
        for (int i = 0; i < 15; i++)
        {
            poisonedModel.Update(in flat, -0.09);
        }
        var poisonedState = poisonedModel.ExportState();
        // Reset EWMA counters as if starting fresh on a contradictory field where nominal physics is exact
        poisonedState.ScoreSampleCount = 0;
        poisonedState.PrequentialLinearMseRad2 = 0.0;
        poisonedState.PrequentialPhysicsMseRad2 = 0.0;

        var testModel = new OnlineLinearSlipModel();
        Assert.That(testModel.LoadState(poisonedState), Is.True);
        var priorCoeffs = testModel.Prior;
        for (int i = 0; i < 8; i++)
        {
            var p = ImplementSlipPhysics.ComputeBasisFeatures(7.0 * DegToRad, 0.0, 4.5, 0.0);
            double yNominal = ImplementSlipPhysics.EvaluateUnclamped(in priorCoeffs, in p);
            testModel.Update(in p, yNominal);
        }

        Assert.That(testModel.SkillScore, Is.LessThan(0.0),
            "Contradictory learned model must score negative skill relative to nominal physics");
        Assert.That(testModel.TrustWeight, Is.LessThan(0.5),
            "Low prequential score must automatically pull TrustWeight down toward physics fallback");
    }

    [Test]
    public void ExportAndLoadState_RejectsCorruptOrNonPsdMatrices_AndUpdatesZeroAllocation()
    {
        var model = new OnlineLinearSlipModel();
        var phi = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.03, 5.0, 0.02);

        // Warm up JIT
        for (int i = 0; i < 65; i++)
        {
            model.Update(in phi, 0.075);
        }

        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            model.Update(in phi, 0.075);
            _ = model.Predict(in phi);
            _ = model.GetDirectionalConfidence(in phi);
        }
        long bytesAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.That(bytesAfter - bytesBefore, Is.EqualTo(0), "OnlineLinearSlipModel hot path must allocate 0 bytes");

        // Corrupt matrix (negative eigenvalue) must be rejected cleanly and reset to prior
        var badState = model.ExportState();
        badState.InfoMatrix[0] = -10.0;
        Assert.That(model.LoadState(badState), Is.False);
        Assert.That(model.Effective, Is.EqualTo(model.Prior));

        // NaN vector must be rejected
        var nanState = model.ExportState();
        nanState.InfoVector[2] = double.NaN;
        Assert.That(model.LoadState(nanState), Is.False);
        Assert.That(model.Effective, Is.EqualTo(model.Prior));
    }

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2) * stdDev;
    }
}
