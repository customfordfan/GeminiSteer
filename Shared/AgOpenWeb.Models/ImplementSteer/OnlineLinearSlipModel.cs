// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Hard physical box constraints on learned sideslip parameters <c>[Kg, Kc, Kp, SoilBias]</c>.
/// </summary>
public readonly record struct SlipParameterBounds(
    double MinKg,
    double MaxKg,
    double MinKc,
    double MaxKc,
    double MinKp,
    double MaxKp,
    double MinBiasRad,
    double MaxBiasRad)
{
    public static readonly SlipParameterBounds DefaultImplement = new(
        MinKg: 0.05,
        MaxKg: 1.30,
        MinKc: 0.001,
        MaxKc: 0.085,
        MinKp: 0.00,
        MaxKp: 1.60,
        MinBiasRad: -0.16,
        MaxBiasRad: 0.16);

    public static readonly SlipParameterBounds DefaultTractorRear = new(
        MinKg: 0.02,
        MaxKg: 1.00,
        MinKc: 0.001,
        MaxKc: 0.065,
        MinKp: 0.00,
        MaxKp: 1.20,
        MinBiasRad: -0.12,
        MaxBiasRad: 0.12);

    public SlipCoefficients Clamp(in SlipCoefficients c) => new(
        Math.Clamp(c.Kg, MinKg, MaxKg),
        Math.Clamp(c.Kc, MinKc, MaxKc),
        Math.Clamp(c.Kp, MinKp, MaxKp),
        Math.Clamp(c.SoilBias, MinBiasRad, MaxBiasRad));

    /// <summary>
    /// Computes the exact linear physics safety envelope <c>[minSlipRad, maxSlipRad]</c> of
    /// <c>theta^T * phi</c> over these parameter box bounds, intersected with <c>[-0.785398, +0.785398]</c>
    /// (±45°). Zero heap allocations.
    /// </summary>
    public void ComputeSlipEnvelope(
        in SlipBasisFeatures features,
        out double minSlipRad,
        out double maxSlipRad)
    {
        const double maxPhysicalSlipRad = 0.785398;

        double a0 = MinKg * features.SinCross;
        double b0 = MaxKg * features.SinCross;
        double minSum = a0 < b0 ? a0 : b0;
        double maxSum = a0 > b0 ? a0 : b0;

        double a1 = MinKc * features.NegSpeedSqCurvature;
        double b1 = MaxKc * features.NegSpeedSqCurvature;
        minSum += a1 < b1 ? a1 : b1;
        maxSum += a1 > b1 ? a1 : b1;

        double a2 = MinKp * features.DownhillCrossPush;
        double b2 = MaxKp * features.DownhillCrossPush;
        minSum += a2 < b2 ? a2 : b2;
        maxSum += a2 > b2 ? a2 : b2;

        double a3 = MinBiasRad * features.BiasUnit;
        double b3 = MaxBiasRad * features.BiasUnit;
        minSum += a3 < b3 ? a3 : b3;
        maxSum += a3 > b3 ? a3 : b3;

        minSlipRad = Math.Clamp(minSum, -maxPhysicalSlipRad, maxPhysicalSlipRad);
        maxSlipRad = Math.Clamp(maxSum, -maxPhysicalSlipRad, maxPhysicalSlipRad);
        if (minSlipRad > maxSlipRad)
        {
            double mid = 0.5 * (minSlipRad + maxSlipRad);
            minSlipRad = mid;
            maxSlipRad = mid;
        }
    }
}

/// <summary>
/// Configuration parameters for <see cref="OnlineLinearSlipModel"/>.
/// </summary>
public sealed record OnlineSlipModelOptions
{
    public SlipCoefficients Prior { get; init; } = SlipCoefficients.NominalTrailingTool;
    public SlipParameterBounds Bounds { get; init; } = SlipParameterBounds.DefaultImplement;

    public double PriorStdKg { get; init; } = 0.40;
    public double PriorStdKc { get; init; } = 0.025;
    public double PriorStdKp { get; init; } = 0.65;
    public double PriorStdBiasRad { get; init; } = 0.025;
    public double ReferenceWindowNoiseStdRad { get; init; } = 0.006;

    /// <summary>
    /// Kulhavy-Karny directional information ceiling along excited feature directions.
    /// Allows soil transitions to adapt within ~20 m while preserving unexcited parameters indefinitely.
    /// </summary>
    public double MaxDirectionalInformation { get; init; } = 45.0;

    /// <summary>Huber soft-clipping threshold (radians) on single-window slip innovations.</summary>
    public double HuberThresholdRad { get; init; } = 0.035;

    /// <summary>Number of trusted windows before maturity trust weight reaches 1.0.</summary>
    public int WarmupWindows { get; init; } = 4;

    /// <summary>EWMA decay rate for prequential out-of-sample squared error comparison against nominal physics.</summary>
    public double ScoreEwmaAlpha { get; init; } = 0.08;

    /// <summary>Additive measurement noise variance allowance (rad^2) in prequential skill scoring.</summary>
    public double ScoreNoiseFloorVarRad2 { get; init; } = 1.5e-5;
}

/// <summary>
/// Diagnostic and control snapshot emitted by <see cref="OnlineLinearSlipModel"/>.
/// </summary>
public readonly record struct OnlineSlipModelSnapshot(
    SlipCoefficients PriorCoefficients,
    SlipCoefficients RawLearnedCoefficients,
    SlipCoefficients EffectiveCoefficients,
    double TrustWeight,
    double SkillScore,
    double PrequentialPhysicsRmseRad,
    double PrequentialLinearRmseRad,
    int TrustedWindowCount,
    double MeanDirectionalConfidence);

/// <summary>
/// Serializable state of an <see cref="OnlineLinearSlipModel"/> for pairing-profile persistence.
/// </summary>
public sealed class LearnedLinearModelState
{
    public double[] InfoMatrix { get; set; } = new double[16];
    public double[] InfoVector { get; set; } = new double[4];
    public int TrustedWindowCount { get; set; }
    public int ScoreSampleCount { get; set; }
    public double PrequentialPhysicsMseRad2 { get; set; }
    public double PrequentialLinearMseRad2 { get; set; }
    public SlipCoefficients RawLearned { get; set; }
    public SlipCoefficients Effective { get; set; }
    public double TrustWeight { get; set; }
    public double SkillScore { get; set; }
}

/// <summary>
/// Zero-allocation bounded Bayesian online linear regression model for implement or tractor sideslip:
/// <c>beta = Kg * sin(gamma_cross) + Kc * (-v^2 * kappa) + Kp * max(0, -sin(gamma_grade))*sin(gamma_cross) + SoilBias</c>.
/// Anchored to physics priors along unexcited feature axes, uses Kulhavy-Karny directional forgetting
/// for mid-field soil transitions, enforces physical box bounds via KKT QP solve, and validates
/// predictions prequentially against nominal physics before trusting learned adjustments.
/// </summary>
public sealed class OnlineLinearSlipModel
{
    private const int Dim = 4;

    private readonly OnlineSlipModelOptions _options;
    private readonly SlipCoefficients _prior;
    private readonly double[] _priorPrecision = new double[Dim];
    private readonly double[] _lower = new double[Dim];
    private readonly double[] _upper = new double[Dim];

    // Pre-allocated sufficient statistics: normal equations A = sum w_i phi_i phi_i^T, b = sum w_i phi_i y_i
    private readonly double[] _infoA = new double[Dim * Dim];
    private readonly double[] _infoB = new double[Dim];

    private SlipCoefficients _rawLearned;
    private SlipCoefficients _effective;
    private int _trustedCount;
    private int _scoreSampleCount;
    private double _physMse;
    private double _linMse;
    private double _trustWeight;
    private double _skillScore;
    private double _meanDirectionalConfidence;

    public OnlineLinearSlipModel(OnlineSlipModelOptions? options = null)
    {
        _options = options ?? new OnlineSlipModelOptions();
        _prior = _options.Bounds.Clamp(_options.Prior);

        double refNoise = Math.Max(1e-4, _options.ReferenceWindowNoiseStdRad);
        _priorPrecision[0] = Pow2(refNoise / Math.Max(1e-4, _options.PriorStdKg));
        _priorPrecision[1] = Pow2(refNoise / Math.Max(1e-5, _options.PriorStdKc));
        _priorPrecision[2] = Pow2(refNoise / Math.Max(1e-4, _options.PriorStdKp));
        _priorPrecision[3] = Pow2(refNoise / Math.Max(1e-4, _options.PriorStdBiasRad));

        _lower[0] = _options.Bounds.MinKg;
        _upper[0] = _options.Bounds.MaxKg;
        _lower[1] = _options.Bounds.MinKc;
        _upper[1] = _options.Bounds.MaxKc;
        _lower[2] = _options.Bounds.MinKp;
        _upper[2] = _options.Bounds.MaxKp;
        _lower[3] = _options.Bounds.MinBiasRad;
        _upper[3] = _options.Bounds.MaxBiasRad;

        Reset();
    }

    public OnlineSlipModelOptions Options => _options;
    public SlipCoefficients Prior => _prior;
    public SlipCoefficients RawLearned => _rawLearned;
    public SlipCoefficients Effective => _effective;
    public double TrustWeight => _trustWeight;
    public double SkillScore => _skillScore;
    public int TrustedWindowCount => _trustedCount;

    public OnlineSlipModelSnapshot Current => new(
        _prior,
        _rawLearned,
        _effective,
        _trustWeight,
        _skillScore,
        Math.Sqrt(Math.Max(0.0, _physMse)),
        Math.Sqrt(Math.Max(0.0, _linMse)),
        _trustedCount,
        _meanDirectionalConfidence);

    public void Reset()
    {
        Array.Clear(_infoA, 0, _infoA.Length);
        Array.Clear(_infoB, 0, _infoB.Length);
        _rawLearned = _prior;
        _effective = _prior;
        _trustedCount = 0;
        _scoreSampleCount = 0;
        _physMse = 0.0;
        _linMse = 0.0;
        _trustWeight = 0.0;
        _skillScore = 0.0;
        _meanDirectionalConfidence = 0.0;
    }

    /// <summary>
    /// Predicts sideslip angle in radians using current <see cref="Effective"/> coefficients. Zero allocations.
    /// </summary>
    public double Predict(in SlipBasisFeatures features) =>
        Math.Clamp(ImplementSlipPhysics.EvaluateUnclamped(in _effective, in features), -0.785398, 0.785398);

    /// <summary>
    /// Updates the model with one trusted kinematic observation window.
    /// Evaluates prequential out-of-sample error BEFORE updating parameters, applies Huber weighting
    /// and Kulhavy-Karny directional forgetting, solves the bounded MAP QP, and computes the
    /// score-gated blend between prior physics and learned coefficients. Zero heap allocations.
    /// </summary>
    public OnlineSlipModelSnapshot Update(
        in SlipBasisFeatures features,
        double measuredBetaRad,
        double sampleWeight = 1.0)
    {
        if (!double.IsFinite(measuredBetaRad) ||
            !double.IsFinite(sampleWeight) ||
            sampleWeight <= 1e-6 ||
            !IsFinite(in features))
        {
            return Current;
        }

        double w = Math.Clamp(sampleWeight, 1e-3, 4.0);

        // 1. Prequential out-of-sample scoring BEFORE seeing the update
        double predPhys = ImplementSlipPhysics.EvaluateUnclamped(in _prior, in features);
        double predLin = ImplementSlipPhysics.EvaluateUnclamped(in _rawLearned, in features);
        double errPhysSq = (measuredBetaRad - predPhys) * (measuredBetaRad - predPhys);
        double errLinSq = (measuredBetaRad - predLin) * (measuredBetaRad - predLin);

        double baseAlpha = Math.Clamp(_options.ScoreEwmaAlpha, 0.01, 0.50);
        double alpha = 1.0 - Math.Pow(1.0 - baseAlpha, Math.Clamp(w, 0.10, 2.0));
        if (_scoreSampleCount == 0)
        {
            _physMse = errPhysSq;
            _linMse = errLinSq;
        }
        else
        {
            _physMse += alpha * (errPhysSq - _physMse);
            _linMse += alpha * (errLinSq - _linMse);
        }
        _scoreSampleCount++;

        double floor = Math.Max(1e-9, _options.ScoreNoiseFloorVarRad2);
        _skillScore = 1.0 - (_linMse / Math.Max(1e-9, _physMse + floor));

        // 2. Huber robust weighting on single-window innovation
        double innov = measuredBetaRad - predLin;
        double huber = Math.Max(1e-3, _options.HuberThresholdRad);
        double absInnov = Math.Abs(innov);
        double effectiveW = absInnov > huber ? w * (huber / absInnov) : w;

        Span<double> phi = stackalloc double[Dim];
        phi[0] = features.SinCross;
        phi[1] = features.NegSpeedSqCurvature;
        phi[2] = features.DownhillCrossPush;
        phi[3] = features.BiasUnit;

        // 3. Kulhavy-Karny directional forgetting along excited subspace only (whitened by nominal basis energy)
        Span<double> wDir = stackalloc double[Dim];
        wDir[0] = phi[0] * (1.0 / (0.14 * 0.14));
        wDir[1] = phi[1] * (1.0 / (0.55 * 0.55));
        wDir[2] = phi[2] * (1.0 / (0.020 * 0.020));
        wDir[3] = phi[3];

        double psiSq =
            phi[0] * wDir[0] +
            phi[1] * wDir[1] +
            phi[2] * wDir[2] +
            phi[3] * wDir[3];

        Span<double> v = stackalloc double[Dim];
        double sA = 0.0;
        for (int i = 0; i < Dim; i++)
        {
            int row = i * Dim;
            double sum = 0.0;
            for (int j = 0; j < Dim; j++)
            {
                sum += _infoA[row + j] * wDir[j];
            }
            v[i] = sum;
            sA += wDir[i] * sum;
        }

        double maxInfo = Math.Max(1.0, _options.MaxDirectionalInformation);
        if (sA > 1e-12 && psiSq > 1e-12)
        {
            double effWindows = sA / psiSq;
            double forget = Math.Min(0.25, (effectiveW * effWindows) / (maxInfo + effectiveW * effWindows));
            double scale = forget / sA;
            double vDotTheta = v[0] * _rawLearned.Kg +
                               v[1] * _rawLearned.Kc +
                               v[2] * _rawLearned.Kp +
                               v[3] * _rawLearned.SoilBias;

            for (int i = 0; i < Dim; i++)
            {
                int row = i * Dim;
                _infoB[i] -= scale * vDotTheta * v[i];
                for (int j = i; j < Dim; j++)
                {
                    double next = _infoA[row + j] - scale * v[i] * v[j];
                    _infoA[row + j] = next;
                    _infoA[j * Dim + i] = next;
                }
            }
        }

        // 4. Rank-1 normal equation accumulation
        for (int i = 0; i < Dim; i++)
        {
            int row = i * Dim;
            double wiPhiI = effectiveW * phi[i];
            _infoB[i] += wiPhiI * measuredBetaRad;
            for (int j = i; j < Dim; j++)
            {
                double next = _infoA[row + j] + wiPhiI * phi[j];
                _infoA[row + j] = next;
                _infoA[j * Dim + i] = next;
            }
        }

        _trustedCount++;

        // 5. Solve bounded MAP QP & recompute trust-weighted effective coefficients
        SolvePosteriorAndUpdateTrust();

        return Current;
    }

    /// <summary>
    /// Computes directional posterior confidence in [0, 1] along feature direction <paramref name="features"/>
    /// (0 = completely unexcited / prior-only; 1 = strongly constrained by field observations). Zero allocations.
    /// </summary>
    public double GetDirectionalConfidence(in SlipBasisFeatures features)
    {
        Span<double> phi = stackalloc double[Dim];
        phi[0] = features.SinCross;
        phi[1] = features.NegSpeedSqCurvature;
        phi[2] = features.DownhillCrossPush;
        phi[3] = features.BiasUnit;

        double priorVar = 0.0;
        for (int i = 0; i < Dim; i++)
        {
            priorVar += (phi[i] * phi[i]) / _priorPrecision[i];
        }

        if (priorVar <= 1e-12)
        {
            return 0.0;
        }

        Span<double> hLower = stackalloc double[Dim * Dim];
        AssemblePosteriorHessian(hLower);

        Span<double> sol = stackalloc double[Dim];
        if (!TrySolveCholesky4x4(hLower, phi, sol))
        {
            return 0.0;
        }

        double postVar = 0.0;
        for (int i = 0; i < Dim; i++)
        {
            postVar += phi[i] * sol[i];
        }

        return Math.Clamp(1.0 - (postVar / priorVar), 0.0, 1.0);
    }

    /// <summary>
    /// Exports a serializable snapshot of the learned Bayesian state for pairing-profile storage.
    /// </summary>
    public LearnedLinearModelState ExportState()
    {
        var matrixCopy = new double[Dim * Dim];
        Array.Copy(_infoA, matrixCopy, matrixCopy.Length);
        var vectorCopy = new double[Dim];
        Array.Copy(_infoB, vectorCopy, vectorCopy.Length);

        return new LearnedLinearModelState
        {
            InfoMatrix = matrixCopy,
            InfoVector = vectorCopy,
            TrustedWindowCount = _trustedCount,
            ScoreSampleCount = _scoreSampleCount,
            PrequentialPhysicsMseRad2 = _physMse,
            PrequentialLinearMseRad2 = _linMse,
            RawLearned = _rawLearned,
            Effective = _effective,
            TrustWeight = _trustWeight,
            SkillScore = _skillScore
        };
    }

    /// <summary>
    /// Restores a previously persisted state after validating symmetry, finiteness, and positive semidefiniteness.
    /// Returns false (and resets cleanly to nominal physics) if the stored state is corrupt or invalid.
    /// </summary>
    public bool LoadState(LearnedLinearModelState? state, double sessionRetention = 1.0)
    {
        if (state is null ||
            state.InfoMatrix is null ||
            state.InfoVector is null ||
            state.InfoMatrix.Length != Dim * Dim ||
            state.InfoVector.Length != Dim ||
            state.TrustedWindowCount < 0 ||
            state.ScoreSampleCount < 0 ||
            !double.IsFinite(state.PrequentialPhysicsMseRad2) ||
            !double.IsFinite(state.PrequentialLinearMseRad2) ||
            state.PrequentialPhysicsMseRad2 < 0.0 ||
            state.PrequentialLinearMseRad2 < 0.0)
        {
            Reset();
            return false;
        }

        double retention = Math.Clamp(sessionRetention, 0.0, 1.0);
        Span<double> candA = stackalloc double[Dim * Dim];
        Span<double> candB = stackalloc double[Dim];

        for (int i = 0; i < Dim; i++)
        {
            if (!double.IsFinite(state.InfoVector[i]))
            {
                Reset();
                return false;
            }
            candB[i] = state.InfoVector[i] * retention;

            for (int j = 0; j < Dim; j++)
            {
                double val = state.InfoMatrix[i * Dim + j];
                if (!double.IsFinite(val))
                {
                    Reset();
                    return false;
                }
            }
        }

        // Symmetrize and verify PSD (A + 1e-9*I must factorize with Cholesky)
        Span<double> psdCheck = stackalloc double[Dim * Dim];
        for (int i = 0; i < Dim; i++)
        {
            for (int j = i; j < Dim; j++)
            {
                double sym = 0.5 * (state.InfoMatrix[i * Dim + j] + state.InfoMatrix[j * Dim + i]) * retention;
                candA[i * Dim + j] = sym;
                candA[j * Dim + i] = sym;
                psdCheck[i * Dim + j] = i == j ? sym + 1e-9 : sym;
                psdCheck[j * Dim + i] = psdCheck[i * Dim + j];
            }
        }

        if (!TryFactorCholesky4x4(psdCheck))
        {
            Reset();
            return false;
        }

        candA.CopyTo(_infoA);
        candB.CopyTo(_infoB);
        _trustedCount = state.TrustedWindowCount;
        _scoreSampleCount = state.ScoreSampleCount;
        _physMse = state.PrequentialPhysicsMseRad2;
        _linMse = state.PrequentialLinearMseRad2;

        double floor = Math.Max(1e-9, _options.ScoreNoiseFloorVarRad2);
        _skillScore = _scoreSampleCount > 0
            ? 1.0 - (_linMse / Math.Max(1e-9, _physMse + floor))
            : 0.0;

        SolvePosteriorAndUpdateTrust();
        return true;
    }

    private void SolvePosteriorAndUpdateTrust()
    {
        Span<double> H = stackalloc double[Dim * Dim];
        AssemblePosteriorHessian(H);

        Span<double> priorTheta = stackalloc double[Dim];
        priorTheta[0] = _prior.Kg;
        priorTheta[1] = _prior.Kc;
        priorTheta[2] = _prior.Kp;
        priorTheta[3] = _prior.SoilBias;

        Span<double> g = stackalloc double[Dim];
        for (int i = 0; i < Dim; i++)
        {
            g[i] = -(_priorPrecision[i] * priorTheta[i] + _infoB[i]);
        }

        Span<double> sol = stackalloc double[Dim];
        sol[0] = _rawLearned.Kg;
        sol[1] = _rawLearned.Kc;
        sol[2] = _rawLearned.Kp;
        sol[3] = _rawLearned.SoilBias;

        SmallDenseQpSolver.SolveBoxConstrained(Dim, H, g, _lower, _upper, sol);

        _rawLearned = _options.Bounds.Clamp(new SlipCoefficients(sol[0], sol[1], sol[2], sol[3]));

        int warmup = Math.Max(1, _options.WarmupWindows);
        double wMaturity = Math.Clamp(_trustedCount / (double)warmup, 0.0, 1.0);

        double floor = Math.Max(1e-9, _options.ScoreNoiseFloorVarRad2);
        double allowedMse = _physMse + floor;
        double wScore = 1.0;
        if (_scoreSampleCount >= 3 && _linMse > allowedMse)
        {
            double ratio = _linMse / Math.Max(1e-9, allowedMse);
            wScore = Math.Clamp(2.0 - ratio, 0.0, 1.0);
        }

        _trustWeight = wMaturity * wScore;
        _effective = SlipCoefficients.Lerp(in _prior, in _rawLearned, _trustWeight);
        _meanDirectionalConfidence = ComputeMeanDirectionalConfidence();
    }

    private double ComputeMeanDirectionalConfidence()
    {
        Span<double> hLower = stackalloc double[Dim * Dim];
        AssemblePosteriorHessian(hLower);
        if (!TryFactorCholesky4x4(hLower))
        {
            return 0.0;
        }

        Span<double> basis = stackalloc double[Dim];
        Span<double> sol = stackalloc double[Dim];
        double sumConf = 0.0;

        for (int axis = 0; axis < Dim; axis++)
        {
            basis.Clear();
            basis[axis] = 1.0;
            SolvePreFactoredCholesky4x4(hLower, basis, sol);
            double axisConf = Math.Clamp(1.0 - _priorPrecision[axis] * sol[axis], 0.0, 1.0);
            sumConf += axisConf;
        }

        return sumConf * 0.25;
    }

    private void AssemblePosteriorHessian(Span<double> dest)
    {
        for (int i = 0; i < Dim; i++)
        {
            int row = i * Dim;
            for (int j = 0; j < Dim; j++)
            {
                dest[row + j] = _infoA[row + j] + (i == j ? _priorPrecision[i] : 0.0);
            }
        }
    }

    private static bool TryFactorCholesky4x4(Span<double> aLower)
    {
        for (int i = 0; i < Dim; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double sum = aLower[i * Dim + j];
                for (int k = 0; k < j; k++)
                {
                    sum -= aLower[i * Dim + k] * aLower[j * Dim + k];
                }

                if (i == j)
                {
                    if (sum <= 1e-14 || !double.IsFinite(sum)) return false;
                    aLower[i * Dim + i] = Math.Sqrt(sum);
                }
                else
                {
                    aLower[i * Dim + j] = sum / aLower[j * Dim + j];
                }
            }
        }
        return true;
    }

    private static void SolvePreFactoredCholesky4x4(
        ReadOnlySpan<double> aLower,
        ReadOnlySpan<double> b,
        Span<double> x)
    {
        for (int i = 0; i < Dim; i++)
        {
            double sum = b[i];
            for (int k = 0; k < i; k++)
            {
                sum -= aLower[i * Dim + k] * x[k];
            }
            x[i] = sum / aLower[i * Dim + i];
        }

        for (int i = Dim - 1; i >= 0; i--)
        {
            double sum = x[i];
            for (int k = i + 1; k < Dim; k++)
            {
                sum -= aLower[k * Dim + i] * x[k];
            }
            x[i] = sum / aLower[i * Dim + i];
        }
    }

    private static bool TrySolveCholesky4x4(
        Span<double> aLower,
        ReadOnlySpan<double> b,
        Span<double> x)
    {
        if (!TryFactorCholesky4x4(aLower))
        {
            return false;
        }

        SolvePreFactoredCholesky4x4(aLower, b, x);
        return true;
    }

    private static bool IsFinite(in SlipBasisFeatures f) =>
        double.IsFinite(f.SinCross) &&
        double.IsFinite(f.NegSpeedSqCurvature) &&
        double.IsFinite(f.DownhillCrossPush) &&
        double.IsFinite(f.BiasUnit);

    private static double Pow2(double v) => v * v;
}
