// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Normalized input feature vector for <see cref="SparseGpSlipModel"/>, augmenting the linear physics
/// basis with ground speed so nonlinear speed-dependent tire/opener slip can be modeled in residual space.
/// </summary>
public readonly record struct GpSlipFeatures(
    double SinCross,
    double NegSpeedSqCurvature,
    double DownhillCrossPush,
    double SpeedMs)
{
    public bool IsFinite =>
        double.IsFinite(SinCross) &&
        double.IsFinite(NegSpeedSqCurvature) &&
        double.IsFinite(DownhillCrossPush) &&
        double.IsFinite(SpeedMs);

    public static GpSlipFeatures FromBasis(in SlipBasisFeatures basis, double speedMs) =>
        new(basis.SinCross, basis.NegSpeedSqCurvature, basis.DownhillCrossPush, speedMs);

    public static GpSlipFeatures FromRaw(
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature)
    {
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(crossSlopeRad, gradeRad, speedMs, curvature);
        return FromBasis(in basis, speedMs);
    }
}

/// <summary>
/// Configuration parameters for <see cref="SparseGpSlipModel"/>.
/// </summary>
public sealed record SparseGpOptions
{
    public SlipParameterBounds Bounds { get; init; } = SlipParameterBounds.DefaultImplement;

    /// <summary>Maximum number of inducing points (clamped to [4, 48]).</summary>
    public int MaxInducingPoints { get; init; } = 24;

    /// <summary>Maximum retained training samples in the bounded working buffer (clamped to [16, 512]).</summary>
    public int MaxTrainingSamples { get; init; } = 256;

    /// <summary>Capacity of the lock-free SPSC ingress ring (rounded to power of two in [16, 512]).</summary>
    public int IngressCapacity { get; init; } = 128;

    /// <summary>Minimum buffered training samples before first GP snapshot is published.</summary>
    public int MinTrainingSamples { get; init; } = 12;

    /// <summary>Number of training samples at which the warmup maturity multiplier reaches 1.0.</summary>
    public int WarmupSamples { get; init; } = 24;

    /// <summary>Minimum new trusted samples before triggering another background refit.</summary>
    public int RefitMinNewSamples { get; init; } = 4;

    /// <summary>Prior signal standard deviation of the residual GP (radians).</summary>
    public double SignalStdRad { get; init; } = 0.035;

    /// <summary>Observation noise standard deviation for residual windows (radians).</summary>
    public double NoiseStdRad { get; init; } = 0.008;

    /// <summary>ARD length scale for <c>sin(gamma_cross)</c>.</summary>
    public double LengthScaleSinCross { get; init; } = 0.14;

    /// <summary>ARD length scale for <c>-v^2 * kappa</c>.</summary>
    public double LengthScaleNegSpeedSqCurvature { get; init; } = 0.55;

    /// <summary>ARD length scale for <c>max(0, -sin(gamma_grade)) * sin(gamma_cross)</c>.</summary>
    public double LengthScaleDownhillCrossPush { get; init; } = 0.025;

    /// <summary>ARD length scale for forward speed (m/s).</summary>
    public double LengthScaleSpeedMs { get; init; } = 2.5;

    /// <summary>Minimum squared ARD distance required to add another inducing point.</summary>
    public double InducingMergeDistanceSq { get; init; } = 0.04;

    /// <summary>Relative diagonal jitter added to K_MM for numerical stability.</summary>
    public double JitterRatio { get; init; } = 1.0e-5;

    /// <summary>Huber robust down-weighting threshold (radians) on residual training targets.</summary>
    public double HuberThresholdRad { get; init; } = 0.04;

    /// <summary>Hard clamp (radians) on residual targets admitted to training.</summary>
    public double MaxTrainingResidualRad { get; init; } = 0.25;

    /// <summary>Hard magnitude cap (radians) on the bounded GP residual prediction.</summary>
    public double MaxResidualRad { get; init; } = 0.12;

    /// <summary>Maximum number of regime-local prequential scoring cells (clamped to [4, 48]).</summary>
    public int MaxRegimeCells { get; init; } = 24;

    /// <summary>Squared ARD distance threshold beyond which a new prequential regime cell is created.</summary>
    public double RegimeCellMergeDistanceSq { get; init; } = 0.36;

    /// <summary>ARD Gaussian kernel bandwidth used to smoothly interpolate prequential skill across regime cells.</summary>
    public double RegimeKernelBandwidth { get; init; } = 0.45;

    /// <summary>Effective EWMA sample window per regime cell and globally for prequential skill tracking.</summary>
    public double RegimeEwmaWindowSamples { get; init; } = 12.0;

    /// <summary>Minimum local effective prequential samples required before the GP gate begins opening.</summary>
    public double MinPrequentialSamplesToActivate { get; init; } = 6.0;

    /// <summary>One-sided lower-confidence-bound multiplier (z) on paired loss difference (0 = disabled, default 2.0).</summary>
    public double PrequentialLcbZ { get; init; } = 2.0;

    /// <summary>Local effective prequential samples at which sample maturity reaches 1.0.</summary>
    public double FullPrequentialSamples { get; init; } = 12.0;

    /// <summary>Additive variance noise floor (rad^2) preventing spurious activation on linear/noisy fields.</summary>
    public double PrequentialNoiseFloorVarRad2 { get; init; } = 2.0e-5;

    /// <summary>Minimum positive local prequential skill score required before the GP gate begins opening.</summary>
    public double MinSkillToActivate { get; init; } = 0.15;

    /// <summary>Local prequential skill score at which the skill weight reaches 1.0.</summary>
    public double FullActivationSkill { get; init; } = 0.40;

    /// <summary>Minimum GP predictive confidence required to score an observation prequentially.</summary>
    public double MinConfidenceToScore { get; init; } = 0.15;

    public static readonly SparseGpOptions DefaultImplement = new()
    {
        Bounds = SlipParameterBounds.DefaultImplement,
        MaxResidualRad = 0.12
    };

    public static readonly SparseGpOptions DefaultTractorRear = new()
    {
        Bounds = SlipParameterBounds.DefaultTractorRear,
        MaxResidualRad = 0.08
    };
}

/// <summary>
/// Zero-allocation prediction output emitted by <see cref="SparseGpSlipModel"/>.
/// </summary>
public readonly record struct SparseGpPrediction(
    double RawMeanResidualRad,
    double BoundedResidualRad,
    double BoundedTotalSlipRad,
    double PredictiveStdRad,
    double Confidence,
    bool IsReady,
    bool WasEnvelopeClamped);

/// <summary>
/// Zero-allocation gated prediction output emitted by <see cref="SparseGpSlipModel.PredictGated"/>.
/// </summary>
public readonly record struct SparseGpGatedPrediction(
    double CandidateResidualRad,
    double GatedResidualRad,
    double BoundedTotalSlipRad,
    double GateWeight,
    double LocalSkillScore,
    double LocalEffectiveSamples,
    double Confidence,
    bool IsActive,
    bool IsReady);

/// <summary>
/// Serializable state of a <see cref="SparseGpSlipModel"/> and its prequential regime gate
/// for per-(Vehicle, Tool) pairing-profile persistence.
/// </summary>
public sealed class LearnedSparseGpState
{
    public SlipCoefficients LatestLinearBaseline { get; set; }
    public double LengthScaleSinCross { get; set; } = 0.14;
    public double LengthScaleNegSpeedSqCurvature { get; set; } = 0.55;
    public double LengthScaleDownhillCrossPush { get; set; } = 0.025;
    public double LengthScaleSpeedMs { get; set; } = 2.5;
    public int SampleCount { get; set; }
    public double[] PackedSamples { get; set; } = Array.Empty<double>();
    public int RegimeCellCount { get; set; }
    public double[] PackedRegimeCells { get; set; } = Array.Empty<double>();
    public int GlobalScoreSampleCount { get; set; }
    public double GlobalLinearMseRad2 { get; set; }
    public double GlobalGpMseRad2 { get; set; }
}

/// <summary>
/// Diagnostic summary of <see cref="SparseGpSlipModel"/> state, background fitting metrics,
/// and Phase 11b prequential out-scoring gate state.
/// </summary>
public readonly record struct SparseGpDiagnostics(
    int TrainingSampleCount,
    int InducingPointCount,
    int FitCount,
    int PendingIngressCount,
    long DroppedIngressCount,
    double LastFitDurationMs,
    int SnapshotGeneration,
    bool IsReady,
    int RegimeCellCount = 0,
    int ActiveRegimeCellCount = 0,
    int GlobalScoreSampleCount = 0,
    double GlobalSkillScore = 0.0,
    double GlobalLinearRmseRad = 0.0,
    double GlobalGpRmseRad = 0.0,
    double LastGateWeight = 0.0,
    double LastLocalSkillScore = 0.0,
    bool HasAnyActiveRegime = false);

/// <summary>
/// Bounded off-hot-path sparse Gaussian process residual slip learner (DTC/VFE inducing-point formulation)
/// trained on Trust-Gate-accepted kinematic windows.
///
/// <para><b>Thread:</b> <see cref="EnqueueObservation"/>, <see cref="EnqueueResidualObservation"/>,
/// <see cref="Predict(in GpSlipFeatures, in SlipBasisFeatures, double)"/>, and
/// <see cref="PredictBoundedResidual"/> are lock-free and zero-allocation on the single-writer GPS/MPC
/// hot path. <see cref="ProcessPendingAndRefit"/> executes exclusively off the hot path (serialized by
/// <c>_trainerLock</c>) and publishes immutable snapshots atomically via <see cref="Volatile.Write{T}"/>
/// guarded by a generation counter so <see cref="Reset"/> can never be overwritten by an in-flight fit.</para>
/// </summary>
public sealed class SparseGpSlipModel
{
    private const int FeatureDim = 4;
    private const int MinAllowedInducing = 4;
    private const int MaxAllowedInducing = 48;
    private const int MinAllowedTrainingSamples = 16;
    private const int MaxAllowedTrainingSamples = 512;
    private const int MinAllowedIngress = 16;
    private const int MaxAllowedIngress = 512;
    private const int MinAllowedRegimeCells = 4;
    private const int MaxAllowedRegimeCells = 48;
    private const int SamplePackStride = 6;
    private const int RegimeCellPackStride = 9;
    private const double LocalAdaptationDistSq = 0.25;

    private struct PrequentialRegimeCell
    {
        public double Nx0;
        public double Nx1;
        public double Nx2;
        public double Nx3;
        public double LinMse;
        public double GpMse;
        public double SkillMeanEma;
        public double SkillSqEma;
        public double EffectiveSamples;
        public long LastUpdateSeq;
    }

    private struct GpIngressRecord
    {
        public int Generation;
        public GpSlipFeatures Features;
        public SlipBasisFeatures Basis;
        public double MeasuredBetaRad;
        public SlipCoefficients LinearBaseline;
        public double SampleWeight;
    }

    private struct TrainingSample
    {
        public GpSlipFeatures Features;
        public SlipBasisFeatures Basis;
        public double Nx0;
        public double Nx1;
        public double Nx2;
        public double Nx3;
        public double MeasuredBetaRad;
        public double SampleWeight;
    }

    private sealed class SparseGpSnapshot
    {
        public static readonly SparseGpSnapshot Empty = new();

        public readonly bool IsReady;
        public readonly int Generation;
        public readonly int TrainingSampleCount;
        public readonly int InducingCount;
        public readonly double WarmupWeight;
        public readonly double SigmaF2;
        public readonly double InvL0;
        public readonly double InvL1;
        public readonly double InvL2;
        public readonly double InvL3;
        public readonly double[] NormalizedInducingX;
        public readonly double[] Alpha;
        public readonly double[] CholLm;
        public readonly double[] CholLb;

        private SparseGpSnapshot()
        {
            IsReady = false;
            NormalizedInducingX = Array.Empty<double>();
            Alpha = Array.Empty<double>();
            CholLm = Array.Empty<double>();
            CholLb = Array.Empty<double>();
        }

        public SparseGpSnapshot(
            int generation,
            int trainingSampleCount,
            int inducingCount,
            double warmupWeight,
            double sigmaF2,
            double invL0,
            double invL1,
            double invL2,
            double invL3,
            double[] normalizedInducingX,
            double[] alpha,
            double[] cholLm,
            double[] cholLb)
        {
            IsReady = inducingCount > 0;
            Generation = generation;
            TrainingSampleCount = trainingSampleCount;
            InducingCount = inducingCount;
            WarmupWeight = warmupWeight;
            SigmaF2 = sigmaF2;
            InvL0 = invL0;
            InvL1 = invL1;
            InvL2 = invL2;
            InvL3 = invL3;
            NormalizedInducingX = normalizedInducingX;
            Alpha = alpha;
            CholLm = cholLm;
            CholLb = cholLb;
        }
    }

    private readonly SparseGpOptions _options;
    private readonly int _maxInducing;
    private readonly int _maxSamples;
    private readonly int _minTrainingSamples;
    private readonly int _warmupSamples;
    private readonly int _refitMinNewSamples;
    private readonly double _signalStd;
    private readonly double _sigmaF2;
    private readonly double _noiseVar;
    private readonly double _invL0;
    private readonly double _invL1;
    private readonly double _invL2;
    private readonly double _invL3;
    private readonly double _maxResidualRad;
    private readonly double _maxTrainingResidualRad;
    private readonly double _huberThresholdRad;
    private readonly double _mergeDistSq;
    private readonly double _jitterRatio;

    // Prequential out-scoring gate configuration
    private readonly int _maxRegimeCells;
    private readonly double _regimeMergeDistSq;
    private readonly double _invRegimeSigmaSq;
    private readonly double _regimeEwmaWindow;
    private readonly double _minPrequentialSamples;
    private readonly double _fullPrequentialSamples;
    private readonly double _preqNoiseFloor;
    private readonly double _minSkillToActivate;
    private readonly double _fullActivationSkill;
    private readonly double _minConfidenceToScore;
    private readonly double _preqLcbZ;

    // Pre-allocated regime-local prequential scoring cells (zero allocations)
    private readonly PrequentialRegimeCell[] _regimeCells;
    private int _regimeCellCount;
    private long _regimeUpdateSeq;
    private bool _hasAnyActiveRegime;
    private int _globalScoreSamples;
    private double _globalLinMse;
    private double _globalGpMse;
    private double _lastGateWeight;
    private double _lastLocalSkillScore;

    // Lock-free power-of-two SPSC ingress ring
    private readonly GpIngressRecord[] _ingressRing;
    private readonly int _ingressCapacity;
    private readonly int _ingressMask;
    private long _ingressHead;
    private long _ingressTail;
    private long _droppedIngressCount;

    // Snapshot publication & generation guard (lock held only for nanosecond swap / Reset)
    private readonly object _publishLock = new();
    private SparseGpSnapshot _snapshot = SparseGpSnapshot.Empty;
    private int _generation;

    // Off-hot-path trainer state (protected exclusively by _trainerLock)
    private readonly object _trainerLock = new();
    private readonly TrainingSample[] _samples;
    private readonly int[] _inducingIndices;
    private readonly double[] _inducingX;
    private readonly double[] _residuals;
    private readonly double[] _lambdas;
    private readonly double[] _minDistSq;
    private readonly double[] _kMm;
    private readonly double[] _lM;
    private readonly double[] _kMi;
    private readonly double[] _vI;
    private readonly double[] _bMat;
    private readonly double[] _lB;
    private readonly double[] _rhs;
    private readonly double[] _uVec;
    private readonly double[] _alphaVec;

    private int _trainerGeneration;
    private int _trainingCount;
    private int _samplesSinceLastFit;
    private bool _hasFittedSinceReset;
    private SlipCoefficients _latestLinearBaseline;
    private int _fitCount;
    private double _lastFitDurationMs;

    public SparseGpSlipModel(SparseGpOptions? options = null)
    {
        _options = options ?? SparseGpOptions.DefaultImplement;

        _maxInducing = Math.Clamp(_options.MaxInducingPoints, MinAllowedInducing, MaxAllowedInducing);
        _maxSamples = Math.Clamp(_options.MaxTrainingSamples, MinAllowedTrainingSamples, MaxAllowedTrainingSamples);
        _minTrainingSamples = Math.Clamp(_options.MinTrainingSamples, 2, _maxSamples);
        _warmupSamples = Math.Clamp(_options.WarmupSamples, _minTrainingSamples, _maxSamples);
        _refitMinNewSamples = Math.Max(1, _options.RefitMinNewSamples);

        _signalStd = Math.Max(1e-4, _options.SignalStdRad);
        _sigmaF2 = _signalStd * _signalStd;
        double noiseStd = Math.Max(1e-4, _options.NoiseStdRad);
        _noiseVar = noiseStd * noiseStd;

        _invL0 = 1.0 / Math.Max(1e-3, _options.LengthScaleSinCross);
        _invL1 = 1.0 / Math.Max(1e-3, _options.LengthScaleNegSpeedSqCurvature);
        _invL2 = 1.0 / Math.Max(1e-3, _options.LengthScaleDownhillCrossPush);
        _invL3 = 1.0 / Math.Max(1e-2, _options.LengthScaleSpeedMs);

        _maxResidualRad = Math.Clamp(_options.MaxResidualRad, 0.0, 0.785398);
        _maxTrainingResidualRad = Math.Clamp(_options.MaxTrainingResidualRad, 0.005, 0.785398);
        _huberThresholdRad = Math.Max(1e-3, _options.HuberThresholdRad);
        _mergeDistSq = Math.Max(1e-5, _options.InducingMergeDistanceSq);
        _jitterRatio = Math.Clamp(_options.JitterRatio, 1e-8, 1e-2);

        _maxRegimeCells = Math.Clamp(_options.MaxRegimeCells, MinAllowedRegimeCells, MaxAllowedRegimeCells);
        _regimeMergeDistSq = Math.Max(1e-4, _options.RegimeCellMergeDistanceSq);
        double regimeBw = Math.Max(0.05, _options.RegimeKernelBandwidth);
        _invRegimeSigmaSq = 1.0 / (regimeBw * regimeBw);
        _regimeEwmaWindow = Math.Max(2.0, _options.RegimeEwmaWindowSamples);
        _minPrequentialSamples = Math.Max(1.0, _options.MinPrequentialSamplesToActivate);
        _fullPrequentialSamples = Math.Max(_minPrequentialSamples, _options.FullPrequentialSamples);
        _preqNoiseFloor = Math.Max(1e-9, _options.PrequentialNoiseFloorVarRad2);
        _minSkillToActivate = Math.Clamp(_options.MinSkillToActivate, 0.0, 0.99);
        _fullActivationSkill = Math.Clamp(Math.Max(_minSkillToActivate + 1e-3, _options.FullActivationSkill), 0.01, 1.0);
        _minConfidenceToScore = Math.Clamp(_options.MinConfidenceToScore, 0.0, 0.99);
        _preqLcbZ = Math.Clamp(_options.PrequentialLcbZ, 0.0, 4.0);
        _regimeCells = new PrequentialRegimeCell[_maxRegimeCells];

        _ingressCapacity = RoundUpPowerOfTwo(Math.Clamp(_options.IngressCapacity, MinAllowedIngress, MaxAllowedIngress));
        _ingressMask = _ingressCapacity - 1;
        _ingressRing = new GpIngressRecord[_ingressCapacity];

        _samples = new TrainingSample[_maxSamples];
        _inducingIndices = new int[_maxInducing];
        _inducingX = new double[_maxInducing * FeatureDim];
        _residuals = new double[_maxSamples];
        _lambdas = new double[_maxSamples];
        _minDistSq = new double[_maxSamples];
        _kMm = new double[_maxInducing * _maxInducing];
        _lM = new double[_maxInducing * _maxInducing];
        _kMi = new double[_maxInducing];
        _vI = new double[_maxInducing];
        _bMat = new double[_maxInducing * _maxInducing];
        _lB = new double[_maxInducing * _maxInducing];
        _rhs = new double[_maxInducing];
        _uVec = new double[_maxInducing];
        _alphaVec = new double[_maxInducing];
    }

    public SparseGpOptions Options => _options;

    public bool IsReady => Volatile.Read(ref _snapshot).IsReady;

    public bool IsGateEligibleFast =>
        Volatile.Read(ref _snapshot).IsReady && Volatile.Read(ref _hasAnyActiveRegime);

    public bool HasAnyActiveRegime => Volatile.Read(ref _hasAnyActiveRegime);

    public double LastGateWeight => Volatile.Read(ref _lastGateWeight);

    public double LastLocalSkillScore => Volatile.Read(ref _lastLocalSkillScore);

    public int FitCount => Volatile.Read(ref _fitCount);

    public bool HasLearnedState =>
        Volatile.Read(ref _trainingCount) > 0 ||
        Volatile.Read(ref _regimeCellCount) > 0 ||
        HasPendingObservations;

    public bool HasPendingObservations =>
        Volatile.Read(ref _ingressHead) > Volatile.Read(ref _ingressTail);

    public SparseGpDiagnostics GetDiagnostics()
    {
        var snap = Volatile.Read(ref _snapshot);
        long head = Volatile.Read(ref _ingressHead);
        long tail = Volatile.Read(ref _ingressTail);
        int pending = (int)Math.Clamp(head - tail, 0, _ingressCapacity);

        int cellCount = Math.Clamp(Volatile.Read(ref _regimeCellCount), 0, _maxRegimeCells);
        int activeCells = 0;
        for (int i = 0; i < cellCount; i++)
        {
            ref readonly var c = ref _regimeCells[i];
            if (c.EffectiveSamples >= _minPrequentialSamples)
            {
                double s = ComputeCellLcbSkill(in c);
                if (s > _minSkillToActivate)
                {
                    activeCells++;
                }
            }
        }

        int globalSamples = Volatile.Read(ref _globalScoreSamples);
        double globalLinMse = Volatile.Read(ref _globalLinMse);
        double globalGpMse = Volatile.Read(ref _globalGpMse);
        double globalSkill = globalSamples > 0
            ? Math.Clamp((globalLinMse - globalGpMse) / Math.Max(1e-9, globalLinMse + _preqNoiseFloor), -1.0, 1.0)
            : 0.0;

        return new SparseGpDiagnostics(
            TrainingSampleCount: snap.IsReady ? snap.TrainingSampleCount : Volatile.Read(ref _trainingCount),
            InducingPointCount: snap.InducingCount,
            FitCount: Volatile.Read(ref _fitCount),
            PendingIngressCount: pending,
            DroppedIngressCount: Volatile.Read(ref _droppedIngressCount),
            LastFitDurationMs: Volatile.Read(ref _lastFitDurationMs),
            SnapshotGeneration: snap.Generation,
            IsReady: snap.IsReady,
            RegimeCellCount: cellCount,
            ActiveRegimeCellCount: activeCells,
            GlobalScoreSampleCount: globalSamples,
            GlobalSkillScore: globalSkill,
            GlobalLinearRmseRad: Math.Sqrt(Math.Max(0.0, globalLinMse)),
            GlobalGpRmseRad: Math.Sqrt(Math.Max(0.0, globalGpMse)),
            LastGateWeight: Volatile.Read(ref _lastGateWeight),
            LastLocalSkillScore: Volatile.Read(ref _lastLocalSkillScore),
            HasAnyActiveRegime: Volatile.Read(ref _hasAnyActiveRegime));
    }

    /// <summary>
    /// Atomically clears the published GP snapshot, prequential regime cells, and advances the
    /// generation counter so any in-flight background fit cannot resurrect stale observations.
    /// Safe to call from any thread.
    /// </summary>
    public void Reset()
    {
        lock (_publishLock)
        {
            _generation++;
            Volatile.Write(ref _snapshot, SparseGpSnapshot.Empty);
            Volatile.Write(ref _trainingCount, 0);
            Volatile.Write(ref _fitCount, 0);
            Volatile.Write(ref _lastFitDurationMs, 0.0);
            Volatile.Write(ref _droppedIngressCount, 0);
            ClearRegimeGateLocked();
        }
    }

    private void ClearRegimeGateLocked()
    {
        Volatile.Write(ref _regimeCellCount, 0);
        Volatile.Write(ref _hasAnyActiveRegime, false);
        _regimeUpdateSeq = 0;
        Volatile.Write(ref _globalScoreSamples, 0);
        Volatile.Write(ref _globalLinMse, 0.0);
        Volatile.Write(ref _globalGpMse, 0.0);
        Volatile.Write(ref _lastGateWeight, 0.0);
        Volatile.Write(ref _lastLocalSkillScore, 0.0);
    }

    /// <summary>
    /// Lock-free, zero-allocation hot-path submission of a Trust-Gate-accepted slip observation.
    /// Returns <see langword="false"/> if inputs are invalid or the bounded ingress ring is full.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool EnqueueObservation(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double measuredBetaRad,
        in SlipCoefficients linearBaselineCoeffs,
        double sampleWeight = 1.0)
    {
        if (!features.IsFinite ||
            !IsFinite(in basis) ||
            !IsFinite(in linearBaselineCoeffs) ||
            !double.IsFinite(measuredBetaRad) ||
            !double.IsFinite(sampleWeight) ||
            sampleWeight <= 1e-6)
        {
            return false;
        }

        long head = Volatile.Read(ref _ingressHead);
        long tail = Volatile.Read(ref _ingressTail);
        if (head - tail >= _ingressCapacity)
        {
            Interlocked.Increment(ref _droppedIngressCount);
            return false;
        }

        int slot = (int)(head & _ingressMask);
        _ingressRing[slot] = new GpIngressRecord
        {
            Generation = Volatile.Read(ref _generation),
            Features = features,
            Basis = basis,
            MeasuredBetaRad = measuredBetaRad,
            LinearBaseline = linearBaselineCoeffs,
            SampleWeight = Math.Clamp(sampleWeight, 1e-3, 4.0)
        };
        Volatile.Write(ref _ingressHead, head + 1);
        return true;
    }

    /// <summary>
    /// Convenience overload submitting a direct residual observation (relative to a zero linear baseline).
    /// Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool EnqueueResidualObservation(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double residualRad,
        double sampleWeight = 1.0)
    {
        SlipCoefficients zero = default;
        return EnqueueObservation(in features, in basis, residualRad, in zero, sampleWeight);
    }

    /// <summary>
    /// Evaluates the latest immutable sparse GP snapshot at <paramref name="features"/> and enforces
    /// both the maximum residual cap and the physics safety envelope. Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SparseGpPrediction Predict(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double linearPredictionRad)
    {
        if (!features.IsFinite || !IsFinite(in basis) || !double.IsFinite(linearPredictionRad))
        {
            return new SparseGpPrediction(
                RawMeanResidualRad: 0.0,
                BoundedResidualRad: 0.0,
                BoundedTotalSlipRad: 0.0,
                PredictiveStdRad: _signalStd,
                Confidence: 0.0,
                IsReady: false,
                WasEnvelopeClamped: false);
        }

        _options.Bounds.ComputeSlipEnvelope(in basis, out double envMin, out double envMax);

        var snap = Volatile.Read(ref _snapshot);
        if (!snap.IsReady)
        {
            double clampedLin = Math.Clamp(linearPredictionRad, envMin, envMax);
            return new SparseGpPrediction(
                RawMeanResidualRad: 0.0,
                BoundedResidualRad: 0.0,
                BoundedTotalSlipRad: clampedLin,
                PredictiveStdRad: _signalStd,
                Confidence: 0.0,
                IsReady: false,
                WasEnvelopeClamped: Math.Abs(clampedLin - linearPredictionRad) > 1e-12);
        }

        int m = snap.InducingCount;
        double sigmaF2 = snap.SigmaF2;

        double nx0 = features.SinCross * snap.InvL0;
        double nx1 = features.NegSpeedSqCurvature * snap.InvL1;
        double nx2 = features.DownhillCrossPush * snap.InvL2;
        double nx3 = features.SpeedMs * snap.InvL3;

        Span<double> kStar = stackalloc double[MaxAllowedInducing];
        Span<double> a = stackalloc double[MaxAllowedInducing];
        Span<double> b = stackalloc double[MaxAllowedInducing];

        double[] indX = snap.NormalizedInducingX;
        double[] alpha = snap.Alpha;
        double rawMean = 0.0;

        for (int i = 0; i < m; i++)
        {
            int o = i * FeatureDim;
            double d0 = nx0 - indX[o];
            double d1 = nx1 - indX[o + 1];
            double d2 = nx2 - indX[o + 2];
            double d3 = nx3 - indX[o + 3];
            double sqDist = d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;
            double kVal = sigmaF2 * Math.Exp(-0.5 * sqDist);
            kStar[i] = kVal;
            rawMean += kVal * alpha[i];
        }

        // Exact DTC/VFE predictive variance: sigma_f^2 - ||L_M^{-1} k_*||^2 + ||L_B^{-1} L_M^{-1} k_*||^2
        double[] lM = snap.CholLm;
        double[] lB = snap.CholLb;
        double dotAA = 0.0;
        double dotBB = 0.0;

        for (int i = 0; i < m; i++)
        {
            int row = i * m;
            double sumA = kStar[i];
            for (int k = 0; k < i; k++)
            {
                sumA -= lM[row + k] * a[k];
            }
            double ai = sumA / lM[row + i];
            a[i] = ai;
            dotAA += ai * ai;

            double sumB = ai;
            for (int k = 0; k < i; k++)
            {
                sumB -= lB[row + k] * b[k];
            }
            double bi = sumB / lB[row + i];
            b[i] = bi;
            dotBB += bi * bi;
        }

        if (!double.IsFinite(rawMean) || !double.IsFinite(dotAA) || !double.IsFinite(dotBB))
        {
            double clampedLin = Math.Clamp(linearPredictionRad, envMin, envMax);
            return new SparseGpPrediction(
                RawMeanResidualRad: 0.0,
                BoundedResidualRad: 0.0,
                BoundedTotalSlipRad: clampedLin,
                PredictiveStdRad: _signalStd,
                Confidence: 0.0,
                IsReady: false,
                WasEnvelopeClamped: Math.Abs(clampedLin - linearPredictionRad) > 1e-12);
        }

        double predVar = Math.Clamp(sigmaF2 - dotAA + dotBB, 0.0, sigmaF2);
        double predStd = Math.Sqrt(predVar);
        double confidence = Math.Clamp(1.0 - (predVar / sigmaF2), 0.0, 1.0);

        double shrunkResidual = snap.WarmupWeight * confidence * rawMean;
        double cappedResidual = Math.Clamp(shrunkResidual, -_maxResidualRad, _maxResidualRad);
        double boundedTotal = Math.Clamp(linearPredictionRad + cappedResidual, envMin, envMax);
        double boundedResidual = Math.Clamp(boundedTotal - linearPredictionRad, -_maxResidualRad, _maxResidualRad);

        bool wasClamped = Math.Abs(boundedResidual - shrunkResidual) > 1e-12 ||
                          Math.Abs(boundedTotal - (linearPredictionRad + shrunkResidual)) > 1e-12;

        return new SparseGpPrediction(
            RawMeanResidualRad: rawMean,
            BoundedResidualRad: boundedResidual,
            BoundedTotalSlipRad: boundedTotal,
            PredictiveStdRad: predStd,
            Confidence: confidence,
            IsReady: true,
            WasEnvelopeClamped: wasClamped);
    }

    /// <summary>
    /// Convenience overload computing basis features and linear baseline slip from raw kinematics.
    /// Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SparseGpPrediction Predict(
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature,
        in SlipCoefficients linearCoeffs)
    {
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(crossSlopeRad, gradeRad, speedMs, curvature);
        var features = GpSlipFeatures.FromBasis(in basis, speedMs);
        double linearPred = ImplementSlipPhysics.EvaluateUnclamped(in linearCoeffs, in basis);
        return Predict(in features, in basis, linearPred);
    }

    /// <summary>
    /// Returns only the bounded residual adjustment in radians. Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public double PredictBoundedResidual(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double linearPredictionRad) =>
        Predict(in features, in basis, linearPredictionRad).BoundedResidualRad;

    /// <summary>
    /// Evaluates the candidate sparse GP out-of-sample against the linear baseline BEFORE ingesting
    /// the observation, updating the Voronoi regime-local prequential skill gate. Zero-allocation, lock-free.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool ScorePrequential(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double linearPredictionRad,
        double measuredBetaRad,
        double sampleWeight = 1.0)
    {
        if (!features.IsFinite ||
            !IsFinite(in basis) ||
            !double.IsFinite(linearPredictionRad) ||
            !double.IsFinite(measuredBetaRad) ||
            !double.IsFinite(sampleWeight) ||
            sampleWeight <= 1e-6)
        {
            return false;
        }

        var snap = Volatile.Read(ref _snapshot);
        if (!snap.IsReady)
        {
            return false;
        }

        var cand = Predict(in features, in basis, linearPredictionRad);
        if (!cand.IsReady || cand.Confidence < _minConfidenceToScore)
        {
            return false;
        }

        double clampedLin = Math.Clamp(linearPredictionRad, -0.785398, 0.785398);
        double errLin = measuredBetaRad - clampedLin;
        double errLinSq = errLin * errLin;
        double errGp = measuredBetaRad - cand.BoundedTotalSlipRad;
        double errGpSq = errGp * errGp;

        double nx0 = features.SinCross * _invL0;
        double nx1 = features.NegSpeedSqCurvature * _invL1;
        double nx2 = features.DownhillCrossPush * _invL2;
        double nx3 = features.SpeedMs * _invL3;

        int count = _regimeCellCount;
        int bestIdx = -1;
        double bestDistSq = double.MaxValue;
        for (int i = 0; i < count; i++)
        {
            ref readonly var c = ref _regimeCells[i];
            double d0 = nx0 - c.Nx0;
            double d1 = nx1 - c.Nx1;
            double d2 = nx2 - c.Nx2;
            double d3 = nx3 - c.Nx3;
            double dSq = d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestIdx = i;
            }
        }

        int targetIdx;
        if (count == 0 || bestDistSq > _regimeMergeDistSq)
        {
            if (count < _maxRegimeCells)
            {
                targetIdx = count;
                _regimeCells[targetIdx] = new PrequentialRegimeCell
                {
                    Nx0 = nx0,
                    Nx1 = nx1,
                    Nx2 = nx2,
                    Nx3 = nx3
                };
                count++;
                Volatile.Write(ref _regimeCellCount, count);
            }
            else
            {
                // LRU eviction of oldest regime cell
                targetIdx = 0;
                long oldestSeq = _regimeCells[0].LastUpdateSeq;
                for (int i = 1; i < count; i++)
                {
                    if (_regimeCells[i].LastUpdateSeq < oldestSeq)
                    {
                        oldestSeq = _regimeCells[i].LastUpdateSeq;
                        targetIdx = i;
                    }
                }
                _regimeCells[targetIdx] = new PrequentialRegimeCell
                {
                    Nx0 = nx0,
                    Nx1 = nx1,
                    Nx2 = nx2,
                    Nx3 = nx3
                };
            }
        }
        else
        {
            targetIdx = bestIdx;
        }

        double effW = Math.Clamp(sampleWeight, 0.05, 2.0);
        ref var cell = ref _regimeCells[targetIdx];
        double prevEff = cell.EffectiveSamples;
        double nextEff = prevEff + effW;
        double alpha = nextEff <= _regimeEwmaWindow
            ? (effW / nextEff)
            : Math.Clamp(effW / _regimeEwmaWindow, 0.01, 0.50);

        double sampleSkill = Math.Clamp(
            (errLinSq - errGpSq) / Math.Max(1e-9, Math.Max(errLinSq, errGpSq) + _preqNoiseFloor),
            -1.0,
            1.0);
        double sampleSkillSq = sampleSkill * sampleSkill;
        if (prevEff <= 1e-9)
        {
            cell.LinMse = errLinSq;
            cell.GpMse = errGpSq;
            cell.SkillMeanEma = sampleSkill;
            cell.SkillSqEma = sampleSkillSq;
        }
        else
        {
            cell.LinMse += alpha * (errLinSq - cell.LinMse);
            cell.GpMse += alpha * (errGpSq - cell.GpMse);
            cell.SkillMeanEma += alpha * (sampleSkill - cell.SkillMeanEma);
            cell.SkillSqEma += alpha * (sampleSkillSq - cell.SkillSqEma);
        }
        cell.EffectiveSamples = Math.Min(nextEff, _regimeEwmaWindow * 2.0);
        cell.LastUpdateSeq = ++_regimeUpdateSeq;

        // Global MSE EWMA for diagnostics
        int prevGlobal = _globalScoreSamples;
        int nextGlobal = prevGlobal + 1;
        double globalAlpha = nextGlobal <= _regimeEwmaWindow
            ? (effW / Math.Max(effW, prevGlobal + effW))
            : Math.Clamp(effW / _regimeEwmaWindow, 0.01, 0.50);
        double nextGlobalLin = prevGlobal == 0
            ? errLinSq
            : _globalLinMse + globalAlpha * (errLinSq - _globalLinMse);
        double nextGlobalGp = prevGlobal == 0
            ? errGpSq
            : _globalGpMse + globalAlpha * (errGpSq - _globalGpMse);
        Volatile.Write(ref _globalLinMse, nextGlobalLin);
        Volatile.Write(ref _globalGpMse, nextGlobalGp);
        Volatile.Write(ref _globalScoreSamples, nextGlobal);

        // Recompute exact necessary condition for any active regime (zero false negatives)
        UpdateActiveRegimeFlag(count);

        EvaluateLocalGate(nx0, nx1, nx2, nx3, out double gw, out double localSkill, out _);
        Volatile.Write(ref _lastGateWeight, gw);
        Volatile.Write(ref _lastLocalSkillScore, localSkill);
        return true;
    }

    /// <summary>
    /// Evaluates the sparse GP gated smoothly by local prequential out-scoring skill,
    /// sample maturity, and proximity to observed regime cells. Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SparseGpGatedPrediction PredictGated(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double linearPredictionRad)
    {
        if (!features.IsFinite || !IsFinite(in basis) || !double.IsFinite(linearPredictionRad))
        {
            return new SparseGpGatedPrediction(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, false, false);
        }

        _options.Bounds.ComputeSlipEnvelope(in basis, out double envMin, out double envMax);
        double clampedLin = Math.Clamp(linearPredictionRad, envMin, envMax);

        if (!IsGateEligibleFast)
        {
            return new SparseGpGatedPrediction(
                CandidateResidualRad: 0.0,
                GatedResidualRad: 0.0,
                BoundedTotalSlipRad: clampedLin,
                GateWeight: 0.0,
                LocalSkillScore: 0.0,
                LocalEffectiveSamples: 0.0,
                Confidence: 0.0,
                IsActive: false,
                IsReady: Volatile.Read(ref _snapshot).IsReady);
        }

        double nx0 = features.SinCross * _invL0;
        double nx1 = features.NegSpeedSqCurvature * _invL1;
        double nx2 = features.DownhillCrossPush * _invL2;
        double nx3 = features.SpeedMs * _invL3;

        EvaluateLocalGate(nx0, nx1, nx2, nx3, out double gateWeight, out double localSkill, out double localEff);
        if (gateWeight <= 1e-5)
        {
            return new SparseGpGatedPrediction(
                CandidateResidualRad: 0.0,
                GatedResidualRad: 0.0,
                BoundedTotalSlipRad: clampedLin,
                GateWeight: 0.0,
                LocalSkillScore: localSkill,
                LocalEffectiveSamples: localEff,
                Confidence: 0.0,
                IsActive: false,
                IsReady: true);
        }

        var cand = Predict(in features, in basis, linearPredictionRad);
        if (!cand.IsReady)
        {
            return new SparseGpGatedPrediction(
                CandidateResidualRad: 0.0,
                GatedResidualRad: 0.0,
                BoundedTotalSlipRad: clampedLin,
                GateWeight: 0.0,
                LocalSkillScore: localSkill,
                LocalEffectiveSamples: localEff,
                Confidence: 0.0,
                IsActive: false,
                IsReady: false);
        }

        double gatedRaw = gateWeight * cand.BoundedResidualRad;
        double capped = Math.Clamp(gatedRaw, -_maxResidualRad, _maxResidualRad);
        double boundedTotal = Math.Clamp(linearPredictionRad + capped, envMin, envMax);
        double boundedRes = Math.Clamp(boundedTotal - linearPredictionRad, -_maxResidualRad, _maxResidualRad);

        return new SparseGpGatedPrediction(
            CandidateResidualRad: cand.BoundedResidualRad,
            GatedResidualRad: boundedRes,
            BoundedTotalSlipRad: boundedTotal,
            GateWeight: gateWeight,
            LocalSkillScore: localSkill,
            LocalEffectiveSamples: localEff,
            Confidence: cand.Confidence,
            IsActive: gateWeight > 1e-5 && Math.Abs(boundedRes) > 1e-12,
            IsReady: true);
    }

    /// <summary>
    /// Convenience overload computing basis features and linear baseline slip from raw kinematics.
    /// Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SparseGpGatedPrediction PredictGated(
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature,
        in SlipCoefficients linearCoeffs)
    {
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(crossSlopeRad, gradeRad, speedMs, curvature);
        var features = GpSlipFeatures.FromBasis(in basis, speedMs);
        double linearPred = ImplementSlipPhysics.EvaluateUnclamped(in linearCoeffs, in basis);
        return PredictGated(in features, in basis, linearPred);
    }

    /// <summary>
    /// Returns only the prequentially gated bounded residual adjustment in radians.
    /// Lock-free and zero-allocation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public double PredictGatedResidual(
        in GpSlipFeatures features,
        in SlipBasisFeatures basis,
        double linearPredictionRad) =>
        PredictGated(in features, in basis, linearPredictionRad).GatedResidualRad;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double ComputeCellLcbSkill(in PrequentialRegimeCell c)
    {
        double n = Math.Min(c.EffectiveSamples, _regimeEwmaWindow);
        if (n < 3.0)
        {
            return Math.Clamp(Math.Min(0.0, c.SkillMeanEma), -1.0, 0.0);
        }

        double varSkill = Math.Max(0.0, c.SkillSqEma - c.SkillMeanEma * c.SkillMeanEma);
        double se = Math.Sqrt(varSkill / Math.Max(1.0, n - 1.0));
        return Math.Clamp(c.SkillMeanEma - _preqLcbZ * se, -1.0, 1.0);
    }

    private void UpdateActiveRegimeFlag(int count)
    {
        double maxSkill = double.NegativeInfinity;
        double totalSamples = 0.0;
        for (int i = 0; i < count; i++)
        {
            ref readonly var c = ref _regimeCells[i];
            double s = ComputeCellLcbSkill(in c);
            if (s > maxSkill)
            {
                maxSkill = s;
            }
            totalSamples += Math.Min(c.EffectiveSamples, _regimeEwmaWindow);
        }

        bool anyActive = count > 0 && maxSkill > _minSkillToActivate && totalSamples >= _minPrequentialSamples;
        Volatile.Write(ref _hasAnyActiveRegime, anyActive);
    }

    private void EvaluateLocalGate(
        double nx0,
        double nx1,
        double nx2,
        double nx3,
        out double gateWeight,
        out double localSkill,
        out double localEffSamples)
    {
        int count = Math.Clamp(Volatile.Read(ref _regimeCellCount), 0, _maxRegimeCells);
        double sumW = 0.0;
        double sumWSkill = 0.0;
        double maxK = 0.0;

        for (int i = 0; i < count; i++)
        {
            ref readonly var c = ref _regimeCells[i];
            double d0 = nx0 - c.Nx0;
            double d1 = nx1 - c.Nx1;
            double d2 = nx2 - c.Nx2;
            double d3 = nx3 - c.Nx3;
            double dSq = d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;
            double k = Math.Exp(-0.5 * dSq * _invRegimeSigmaSq);
            double n = Math.Min(c.EffectiveSamples, _regimeEwmaWindow);

            // Compute per-cell paired LCB skill BEFORE kernel weighting so high-variance nonlinear cells
            // cannot bleed positive skill into neighboring low-error linear cells.
            double s = ComputeCellLcbSkill(in c);
            double w = k * n;
            sumW += w;
            sumWSkill += w * s;
            if (k > maxK)
            {
                maxK = k;
            }
        }

        localEffSamples = sumW;
        localSkill = sumW > 1e-9 ? Math.Clamp(sumWSkill / sumW, -1.0, 1.0) : 0.0;

        double sampleMaturity = SmoothStep(_minPrequentialSamples, _fullPrequentialSamples, sumW);
        double proximityWeight = SmoothStep(0.10, 0.45, maxK);
        double skillWeight = SmoothStep(_minSkillToActivate, _fullActivationSkill, localSkill);
        gateWeight = Math.Clamp(sampleMaturity * proximityWeight * skillWeight, 0.0, 1.0);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0)
        {
            return x >= edge1 ? 1.0 : 0.0;
        }
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>
    /// Validates a serialized <see cref="LearnedSparseGpState"/> for finiteness, array lengths,
    /// and physical bounds. Returns <see langword="false"/> on any corrupt or out-of-range value.
    /// </summary>
    public static bool ValidateState(LearnedSparseGpState? state)
    {
        if (state is null ||
            !IsFinite(state.LatestLinearBaseline) ||
            !double.IsFinite(state.LengthScaleSinCross) || state.LengthScaleSinCross <= 0.0 ||
            !double.IsFinite(state.LengthScaleNegSpeedSqCurvature) || state.LengthScaleNegSpeedSqCurvature <= 0.0 ||
            !double.IsFinite(state.LengthScaleDownhillCrossPush) || state.LengthScaleDownhillCrossPush <= 0.0 ||
            !double.IsFinite(state.LengthScaleSpeedMs) || state.LengthScaleSpeedMs <= 0.0 ||
            state.SampleCount < 0 || state.SampleCount > MaxAllowedTrainingSamples ||
            state.PackedSamples is null || state.PackedSamples.Length != state.SampleCount * SamplePackStride ||
            state.RegimeCellCount < 0 || state.RegimeCellCount > MaxAllowedRegimeCells ||
            state.PackedRegimeCells is null || state.PackedRegimeCells.Length != state.RegimeCellCount * RegimeCellPackStride ||
            state.GlobalScoreSampleCount < 0 ||
            !double.IsFinite(state.GlobalLinearMseRad2) || state.GlobalLinearMseRad2 < 0.0 ||
            !double.IsFinite(state.GlobalGpMseRad2) || state.GlobalGpMseRad2 < 0.0)
        {
            return false;
        }

        for (int i = 0; i < state.SampleCount; i++)
        {
            int o = i * SamplePackStride;
            double s0 = state.PackedSamples[o];
            double s1 = state.PackedSamples[o + 1];
            double s2 = state.PackedSamples[o + 2];
            double s3 = state.PackedSamples[o + 3];
            double beta = state.PackedSamples[o + 4];
            double weight = state.PackedSamples[o + 5];
            if (!double.IsFinite(s0) || !double.IsFinite(s1) || !double.IsFinite(s2) || !double.IsFinite(s3) ||
                !double.IsFinite(beta) || Math.Abs(beta) > 1.0 ||
                !double.IsFinite(weight) || weight <= 0.0 || weight > 10.0)
            {
                return false;
            }
        }

        for (int i = 0; i < state.RegimeCellCount; i++)
        {
            int o = i * RegimeCellPackStride;
            double nx0 = state.PackedRegimeCells[o];
            double nx1 = state.PackedRegimeCells[o + 1];
            double nx2 = state.PackedRegimeCells[o + 2];
            double nx3 = state.PackedRegimeCells[o + 3];
            double linMse = state.PackedRegimeCells[o + 4];
            double gpMse = state.PackedRegimeCells[o + 5];
            double skillMean = state.PackedRegimeCells[o + 6];
            double skillSq = state.PackedRegimeCells[o + 7];
            double effSamples = state.PackedRegimeCells[o + 8];
            if (!double.IsFinite(nx0) || !double.IsFinite(nx1) || !double.IsFinite(nx2) || !double.IsFinite(nx3) ||
                !double.IsFinite(linMse) || linMse < 0.0 ||
                !double.IsFinite(gpMse) || gpMse < 0.0 ||
                !double.IsFinite(skillMean) || skillMean < -1.0 || skillMean > 1.0 ||
                !double.IsFinite(skillSq) || skillSq < 0.0 || skillSq > 1.0001 ||
                !double.IsFinite(effSamples) || effSamples < 0.0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Exports buffered training samples and prequential regime-gate statistics for persistence.
    /// Lock order strictly <c>_trainerLock</c> then <c>_publishLock</c>.
    /// </summary>
    public LearnedSparseGpState ExportState()
    {
        lock (_trainerLock)
        {
            int genNow = Volatile.Read(ref _generation);
            if (genNow != _trainerGeneration)
            {
                _trainingCount = 0;
                _samplesSinceLastFit = 0;
                _hasFittedSinceReset = false;
                _latestLinearBaseline = default;
                _trainerGeneration = genNow;
            }

            // Drain any pending ingress records matching current generation without forcing a refit
            long tail = Volatile.Read(ref _ingressTail);
            long head = Volatile.Read(ref _ingressHead);
            while (tail < head)
            {
                GpIngressRecord rec = _ingressRing[tail & _ingressMask];
                tail++;
                if (rec.Generation != genNow)
                {
                    continue;
                }
                InsertSample(in rec);
                _latestLinearBaseline = rec.LinearBaseline;
            }
            Volatile.Write(ref _ingressTail, tail);

            int sampleCount = _trainingCount;
            var packedSamples = sampleCount > 0 ? new double[sampleCount * SamplePackStride] : Array.Empty<double>();
            for (int i = 0; i < sampleCount; i++)
            {
                int o = i * SamplePackStride;
                ref readonly var s = ref _samples[i];
                packedSamples[o] = s.Features.SinCross;
                packedSamples[o + 1] = s.Features.NegSpeedSqCurvature;
                packedSamples[o + 2] = s.Features.DownhillCrossPush;
                packedSamples[o + 3] = s.Features.SpeedMs;
                packedSamples[o + 4] = s.MeasuredBetaRad;
                packedSamples[o + 5] = s.SampleWeight;
            }

            SlipCoefficients baseline = _latestLinearBaseline;

            int cellCount;
            double[] packedCells;
            int globalSamples;
            double globalLinMse;
            double globalGpMse;

            lock (_publishLock)
            {
                cellCount = Math.Clamp(_regimeCellCount, 0, _maxRegimeCells);
                packedCells = cellCount > 0 ? new double[cellCount * RegimeCellPackStride] : Array.Empty<double>();
                for (int i = 0; i < cellCount; i++)
                {
                    int o = i * RegimeCellPackStride;
                    ref readonly var c = ref _regimeCells[i];
                    packedCells[o] = c.Nx0;
                    packedCells[o + 1] = c.Nx1;
                    packedCells[o + 2] = c.Nx2;
                    packedCells[o + 3] = c.Nx3;
                    packedCells[o + 4] = c.LinMse;
                    packedCells[o + 5] = c.GpMse;
                    packedCells[o + 6] = c.SkillMeanEma;
                    packedCells[o + 7] = c.SkillSqEma;
                    packedCells[o + 8] = c.EffectiveSamples;
                }

                globalSamples = _globalScoreSamples;
                globalLinMse = _globalLinMse;
                globalGpMse = _globalGpMse;
            }

            return new LearnedSparseGpState
            {
                LatestLinearBaseline = baseline,
                LengthScaleSinCross = 1.0 / _invL0,
                LengthScaleNegSpeedSqCurvature = 1.0 / _invL1,
                LengthScaleDownhillCrossPush = 1.0 / _invL2,
                LengthScaleSpeedMs = 1.0 / _invL3,
                SampleCount = sampleCount,
                PackedSamples = packedSamples,
                RegimeCellCount = cellCount,
                PackedRegimeCells = packedCells,
                GlobalScoreSampleCount = globalSamples,
                GlobalLinearMseRad2 = globalLinMse,
                GlobalGpMseRad2 = globalGpMse
            };
        }
    }

    /// <summary>
    /// Restores a previously exported <see cref="LearnedSparseGpState"/>, validates all values,
    /// rescales regime coordinates if ARD length scales changed, refits the sparse GP snapshot
    /// synchronously when sufficient samples are present, and restores the prequential gate.
    /// Returns <see langword="false"/> (and resets cleanly) if the state is corrupt or invalid.
    /// </summary>
    public bool LoadState(LearnedSparseGpState? state, double sessionRetention = 1.0)
    {
        if (!ValidateState(state) || !double.IsFinite(sessionRetention))
        {
            Reset();
            return false;
        }

        double retention = Math.Clamp(sessionRetention, 0.0, 1.0);
        lock (_trainerLock)
        {
            int newGen;
            lock (_publishLock)
            {
                _generation++;
                newGen = _generation;
                Volatile.Write(ref _snapshot, SparseGpSnapshot.Empty);
                Volatile.Write(ref _trainingCount, 0);
                Volatile.Write(ref _fitCount, 0);
                Volatile.Write(ref _lastFitDurationMs, 0.0);
                Volatile.Write(ref _droppedIngressCount, 0);
                ClearRegimeGateLocked();
            }

            // Discard any stale pending ingress entries queued before load
            Volatile.Write(ref _ingressTail, Volatile.Read(ref _ingressHead));
            _trainerGeneration = newGen;
            _trainingCount = 0;
            _samplesSinceLastFit = 0;
            _hasFittedSinceReset = false;
            _latestLinearBaseline = state!.LatestLinearBaseline;

            if (retention <= 0.0)
            {
                return true;
            }

            int startIdx = Math.Max(0, state.SampleCount - _maxSamples);
            int loadCount = state.SampleCount - startIdx;
            for (int i = 0; i < loadCount; i++)
            {
                int o = (startIdx + i) * SamplePackStride;
                double s0 = state.PackedSamples[o];
                double s1 = state.PackedSamples[o + 1];
                double s2 = state.PackedSamples[o + 2];
                double s3 = state.PackedSamples[o + 3];
                double beta = state.PackedSamples[o + 4];
                double weight = Math.Clamp(state.PackedSamples[o + 5] * retention, 1e-3, 4.0);

                var feat = new GpSlipFeatures(s0, s1, s2, s3);
                var basis = new SlipBasisFeatures(s0, s1, s2, 1.0);
                _samples[i] = new TrainingSample
                {
                    Features = feat,
                    Basis = basis,
                    Nx0 = s0 * _invL0,
                    Nx1 = s1 * _invL1,
                    Nx2 = s2 * _invL2,
                    Nx3 = s3 * _invL3,
                    MeasuredBetaRad = beta,
                    SampleWeight = weight
                };
            }
            Volatile.Write(ref _trainingCount, loadCount);

            SparseGpSnapshot? fittedSnap = null;
            double elapsedMs = 0.0;
            if (loadCount >= _minTrainingSamples)
            {
                long startTicks = Stopwatch.GetTimestamp();
                fittedSnap = FitSnapshot(newGen);
                elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * (1000.0 / Stopwatch.Frequency);
                if (fittedSnap is null)
                {
                    Reset();
                    return false;
                }
            }

            double scale0 = state.LengthScaleSinCross * _invL0;
            double scale1 = state.LengthScaleNegSpeedSqCurvature * _invL1;
            double scale2 = state.LengthScaleDownhillCrossPush * _invL2;
            double scale3 = state.LengthScaleSpeedMs * _invL3;

            int cellStart = Math.Max(0, state.RegimeCellCount - _maxRegimeCells);
            int cellLoadCount = state.RegimeCellCount - cellStart;

            lock (_publishLock)
            {
                if (_generation != newGen)
                {
                    return false;
                }

                if (fittedSnap is not null)
                {
                    Volatile.Write(ref _snapshot, fittedSnap);
                    Volatile.Write(ref _lastFitDurationMs, elapsedMs);
                    Volatile.Write(ref _fitCount, 1);
                    _hasFittedSinceReset = true;
                }

                long seq = 0;
                for (int i = 0; i < cellLoadCount; i++)
                {
                    int o = (cellStart + i) * RegimeCellPackStride;
                    double nx0 = state.PackedRegimeCells[o] * scale0;
                    double nx1 = state.PackedRegimeCells[o + 1] * scale1;
                    double nx2 = state.PackedRegimeCells[o + 2] * scale2;
                    double nx3 = state.PackedRegimeCells[o + 3] * scale3;
                    if (!double.IsFinite(nx0) || !double.IsFinite(nx1) || !double.IsFinite(nx2) || !double.IsFinite(nx3))
                    {
                        ClearRegimeGateLocked();
                        return false;
                    }

                    _regimeCells[i] = new PrequentialRegimeCell
                    {
                        Nx0 = nx0,
                        Nx1 = nx1,
                        Nx2 = nx2,
                        Nx3 = nx3,
                        LinMse = state.PackedRegimeCells[o + 4],
                        GpMse = state.PackedRegimeCells[o + 5],
                        SkillMeanEma = state.PackedRegimeCells[o + 6],
                        SkillSqEma = state.PackedRegimeCells[o + 7],
                        EffectiveSamples = state.PackedRegimeCells[o + 8] * retention,
                        LastUpdateSeq = ++seq
                    };
                }

                _regimeUpdateSeq = seq;
                Volatile.Write(ref _regimeCellCount, cellLoadCount);
                Volatile.Write(ref _globalScoreSamples, state.GlobalScoreSampleCount);
                Volatile.Write(ref _globalLinMse, state.GlobalLinearMseRad2);
                Volatile.Write(ref _globalGpMse, state.GlobalGpMseRad2);

                UpdateActiveRegimeFlag(cellLoadCount);
                if (cellLoadCount > 0)
                {
                    ref readonly var last = ref _regimeCells[cellLoadCount - 1];
                    EvaluateLocalGate(last.Nx0, last.Nx1, last.Nx2, last.Nx3, out double gw, out double lSkill, out _);
                    Volatile.Write(ref _lastGateWeight, gw);
                    Volatile.Write(ref _lastLocalSkillScore, lSkill);
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Off-hot-path drain and sparse GP refit. Drains pending ingress records, performs bounded
    /// diversity-preserving eviction, refits the inducing-point DTC/VFE model when enough new
    /// samples have arrived (or when <paramref name="forceRefit"/> is true), and atomically
    /// publishes a new immutable snapshot if no <see cref="Reset"/> occurred concurrently.
    /// </summary>
    public bool ProcessPendingAndRefit(bool forceRefit = false)
    {
        lock (_trainerLock)
        {
            int genBefore = Volatile.Read(ref _generation);
            if (genBefore != _trainerGeneration)
            {
                _trainingCount = 0;
                _samplesSinceLastFit = 0;
                _hasFittedSinceReset = false;
                _latestLinearBaseline = default;
                _trainerGeneration = genBefore;
            }

            // Drain SPSC ingress ring
            long tail = Volatile.Read(ref _ingressTail);
            long head = Volatile.Read(ref _ingressHead);
            int ingested = 0;

            while (tail < head)
            {
                GpIngressRecord rec = _ingressRing[tail & _ingressMask];
                tail++;

                if (rec.Generation != genBefore)
                {
                    continue;
                }

                InsertSample(in rec);
                _latestLinearBaseline = rec.LinearBaseline;
                ingested++;
            }

            Volatile.Write(ref _ingressTail, tail);
            _samplesSinceLastFit += ingested;

            // If Reset() raced while draining, bail out cleanly so next cycle resets trainer state
            if (Volatile.Read(ref _generation) != genBefore)
            {
                return false;
            }

            bool shouldFit = _trainingCount >= _minTrainingSamples &&
                             (forceRefit || _samplesSinceLastFit >= _refitMinNewSamples || !_hasFittedSinceReset);
            if (!shouldFit)
            {
                return false;
            }

            long startTicks = Stopwatch.GetTimestamp();
            var nextSnap = FitSnapshot(genBefore);
            double elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * (1000.0 / Stopwatch.Frequency);

            if (nextSnap is null)
            {
                return false;
            }

            lock (_publishLock)
            {
                if (_generation != genBefore)
                {
                    return false;
                }

                Volatile.Write(ref _snapshot, nextSnap);
                Volatile.Write(ref _lastFitDurationMs, elapsedMs);
                Volatile.Write(ref _fitCount, _fitCount + 1);
            }

            _samplesSinceLastFit = 0;
            _hasFittedSinceReset = true;
            return true;
        }
    }

    private void InsertSample(in GpIngressRecord rec)
    {
        double nx0 = rec.Features.SinCross * _invL0;
        double nx1 = rec.Features.NegSpeedSqCurvature * _invL1;
        double nx2 = rec.Features.DownhillCrossPush * _invL2;
        double nx3 = rec.Features.SpeedMs * _invL3;

        var sample = new TrainingSample
        {
            Features = rec.Features,
            Basis = rec.Basis,
            Nx0 = nx0,
            Nx1 = nx1,
            Nx2 = nx2,
            Nx3 = nx3,
            MeasuredBetaRad = rec.MeasuredBetaRad,
            SampleWeight = rec.SampleWeight
        };

        if (_trainingCount < _maxSamples)
        {
            _samples[_trainingCount++] = sample;
            return;
        }

        // Bounded eviction preserving the newest recencyKeep samples while retaining multi-regime diversity
        int recencyKeep = Math.Min(32, _maxSamples / 4);
        int evictableEnd = _maxSamples - recencyKeep;
        if (evictableEnd <= 0)
        {
            evictableEnd = _maxSamples;
        }

        int nearestOldIdx = -1;
        double nearestOldDistSq = double.MaxValue;
        for (int i = 0; i < evictableEnd; i++)
        {
            double dSq = SquaredDistance(in sample, in _samples[i]);
            if (dSq < nearestOldDistSq)
            {
                nearestOldDistSq = dSq;
                nearestOldIdx = i;
            }
        }

        int replaceIdx;
        if (nearestOldIdx >= 0 && nearestOldDistSq < LocalAdaptationDistSq)
        {
            // Local soil/regime adaptation: overwrite the closest older sample in the same feature neighborhood
            replaceIdx = nearestOldIdx;
        }
        else
        {
            // Diversity preservation: evict the older sample with the smallest nearest-neighbor spacing
            replaceIdx = 0;
            double smallestSpacing = double.MaxValue;
            for (int i = 0; i < evictableEnd; i++)
            {
                double minD = double.MaxValue;
                for (int j = 0; j < _trainingCount; j++)
                {
                    if (i == j) continue;
                    double dSq = SquaredDistance(in _samples[i], in _samples[j]);
                    if (dSq < minD) minD = dSq;
                }
                if (minD < smallestSpacing)
                {
                    smallestSpacing = minD;
                    replaceIdx = i;
                }
            }
        }

        // Shift tail left to maintain chronological recency order at the end of _samples
        for (int i = replaceIdx; i < _trainingCount - 1; i++)
        {
            _samples[i] = _samples[i + 1];
        }
        _samples[_trainingCount - 1] = sample;
    }

    private SparseGpSnapshot? FitSnapshot(int generation)
    {
        int n = _trainingCount;
        if (n < _minTrainingSamples)
        {
            return null;
        }

        // 1. Compute residuals relative to the latest linear baseline with Huber robust weights
        for (int i = 0; i < n; i++)
        {
            double predLin = ImplementSlipPhysics.EvaluateUnclamped(in _latestLinearBaseline, in _samples[i].Basis);
            double rawRes = _samples[i].MeasuredBetaRad - predLin;
            if (!double.IsFinite(rawRes))
            {
                _residuals[i] = 0.0;
                _lambdas[i] = 0.0;
                continue;
            }

            double clampedRes = Math.Clamp(rawRes, -_maxTrainingResidualRad, _maxTrainingResidualRad);
            double absRes = Math.Abs(clampedRes);
            double effW = absRes > _huberThresholdRad
                ? _samples[i].SampleWeight * (_huberThresholdRad / absRes)
                : _samples[i].SampleWeight;

            _residuals[i] = clampedRes;
            _lambdas[i] = effW / _noiseVar;
        }

        // 2. Deterministic greedy farthest-point inducing selection (seed with newest sample)
        int m = 1;
        _inducingIndices[0] = n - 1;
        CopyNormalizedToInducing(n - 1, 0);

        for (int i = 0; i < n; i++)
        {
            _minDistSq[i] = SquaredDistance(in _samples[i], in _samples[n - 1]);
        }

        while (m < _maxInducing)
        {
            int bestIdx = -1;
            double bestDistSq = _mergeDistSq;
            for (int i = 0; i < n; i++)
            {
                if (_minDistSq[i] > bestDistSq)
                {
                    bestDistSq = _minDistSq[i];
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
            {
                break;
            }

            _inducingIndices[m] = bestIdx;
            CopyNormalizedToInducing(bestIdx, m);
            for (int i = 0; i < n; i++)
            {
                double dSq = SquaredDistance(in _samples[i], in _samples[bestIdx]);
                if (dSq < _minDistSq[i])
                {
                    _minDistSq[i] = dSq;
                }
            }
            m++;
        }

        // 3. Assemble K_MM and factorize L_M with progressive jitter retry
        for (int i = 0; i < m; i++)
        {
            int oi = i * FeatureDim;
            double xi0 = _inducingX[oi];
            double xi1 = _inducingX[oi + 1];
            double xi2 = _inducingX[oi + 2];
            double xi3 = _inducingX[oi + 3];

            for (int j = 0; j <= i; j++)
            {
                int oj = j * FeatureDim;
                double d0 = xi0 - _inducingX[oj];
                double d1 = xi1 - _inducingX[oj + 1];
                double d2 = xi2 - _inducingX[oj + 2];
                double d3 = xi3 - _inducingX[oj + 3];
                double kVal = _sigmaF2 * Math.Exp(-0.5 * (d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3));
                _kMm[i * m + j] = kVal;
                _kMm[j * m + i] = kVal;
            }
        }

        bool factoredM = false;
        double baseJitter = Math.Max(1e-9, _sigmaF2 * _jitterRatio);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            double jitter = baseJitter * (attempt switch { 0 => 1.0, 1 => 10.0, _ => 100.0 });
            for (int i = 0; i < m; i++)
            {
                int row = i * m;
                for (int j = 0; j <= i; j++)
                {
                    _lM[row + j] = i == j ? _kMm[row + j] + jitter : _kMm[row + j];
                }
            }

            if (TryFactorCholesky(m, _lM))
            {
                factoredM = true;
                break;
            }
        }

        if (!factoredM)
        {
            return null;
        }

        // 4. Accumulate B = I_m + Q Lambda Q^T and rhs = Q Lambda r
        Array.Clear(_bMat, 0, m * m);
        Array.Clear(_rhs, 0, m);
        for (int i = 0; i < m; i++)
        {
            _bMat[i * m + i] = 1.0;
        }

        for (int s = 0; s < n; s++)
        {
            double lam = _lambdas[s];
            if (lam <= 0.0) continue;

            double sx0 = _samples[s].Nx0;
            double sx1 = _samples[s].Nx1;
            double sx2 = _samples[s].Nx2;
            double sx3 = _samples[s].Nx3;

            for (int i = 0; i < m; i++)
            {
                int o = i * FeatureDim;
                double d0 = sx0 - _inducingX[o];
                double d1 = sx1 - _inducingX[o + 1];
                double d2 = sx2 - _inducingX[o + 2];
                double d3 = sx3 - _inducingX[o + 3];
                _kMi[i] = _sigmaF2 * Math.Exp(-0.5 * (d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3));
            }

            ForwardSolveCholesky(m, _lM, _kMi, _vI);

            double lamR = lam * _residuals[s];
            for (int i = 0; i < m; i++)
            {
                double vi = _vI[i];
                double lamVi = lam * vi;
                _rhs[i] += lamR * vi;
                int row = i * m;
                for (int j = 0; j <= i; j++)
                {
                    _bMat[row + j] += lamVi * _vI[j];
                }
            }
        }

        // 5. Factorize L_B, solve L_B L_B^T u = rhs, then L_M^T alpha = u
        for (int i = 0; i < m; i++)
        {
            int row = i * m;
            for (int j = 0; j <= i; j++)
            {
                _lB[row + j] = _bMat[row + j];
            }
        }

        if (!TryFactorCholesky(m, _lB))
        {
            return null;
        }

        ForwardSolveCholesky(m, _lB, _rhs, _uVec);
        BackwardSolveCholeskyTranspose(m, _lB, _uVec, _uVec);
        BackwardSolveCholeskyTranspose(m, _lM, _uVec, _alphaVec);

        for (int i = 0; i < m; i++)
        {
            if (!double.IsFinite(_alphaVec[i]))
            {
                return null;
            }
        }

        // 6. Copy compact immutable snapshot arrays
        var indXCopy = new double[m * FeatureDim];
        Array.Copy(_inducingX, indXCopy, indXCopy.Length);

        var alphaCopy = new double[m];
        Array.Copy(_alphaVec, alphaCopy, m);

        var lMCopy = new double[m * m];
        Array.Copy(_lM, lMCopy, lMCopy.Length);

        var lBCopy = new double[m * m];
        Array.Copy(_lB, lBCopy, lBCopy.Length);

        double warmupWeight = Math.Clamp((double)n / Math.Max(_minTrainingSamples, _warmupSamples), 0.0, 1.0);

        return new SparseGpSnapshot(
            generation: generation,
            trainingSampleCount: n,
            inducingCount: m,
            warmupWeight: warmupWeight,
            sigmaF2: _sigmaF2,
            invL0: _invL0,
            invL1: _invL1,
            invL2: _invL2,
            invL3: _invL3,
            normalizedInducingX: indXCopy,
            alpha: alphaCopy,
            cholLm: lMCopy,
            cholLb: lBCopy);
    }

    private void CopyNormalizedToInducing(int sampleIdx, int inducingIdx)
    {
        int o = inducingIdx * FeatureDim;
        _inducingX[o] = _samples[sampleIdx].Nx0;
        _inducingX[o + 1] = _samples[sampleIdx].Nx1;
        _inducingX[o + 2] = _samples[sampleIdx].Nx2;
        _inducingX[o + 3] = _samples[sampleIdx].Nx3;
    }

    private static double SquaredDistance(in TrainingSample a, in TrainingSample b)
    {
        double d0 = a.Nx0 - b.Nx0;
        double d1 = a.Nx1 - b.Nx1;
        double d2 = a.Nx2 - b.Nx2;
        double d3 = a.Nx3 - b.Nx3;
        return d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;
    }

    private static bool TryFactorCholesky(int m, double[] lower)
    {
        for (int i = 0; i < m; i++)
        {
            int rowI = i * m;
            for (int j = 0; j <= i; j++)
            {
                int rowJ = j * m;
                double sum = lower[rowI + j];
                for (int k = 0; k < j; k++)
                {
                    sum -= lower[rowI + k] * lower[rowJ + k];
                }

                if (i == j)
                {
                    if (sum <= 1e-16 || !double.IsFinite(sum))
                    {
                        return false;
                    }
                    lower[rowI + i] = Math.Sqrt(sum);
                }
                else
                {
                    lower[rowI + j] = sum / lower[rowJ + j];
                }
            }
        }
        return true;
    }

    private static void ForwardSolveCholesky(int m, double[] lower, double[] rhs, double[] dest)
    {
        for (int i = 0; i < m; i++)
        {
            int row = i * m;
            double sum = rhs[i];
            for (int k = 0; k < i; k++)
            {
                sum -= lower[row + k] * dest[k];
            }
            dest[i] = sum / lower[row + i];
        }
    }

    private static void BackwardSolveCholeskyTranspose(int m, double[] lower, double[] rhs, double[] dest)
    {
        for (int i = m - 1; i >= 0; i--)
        {
            double sum = rhs[i];
            for (int k = i + 1; k < m; k++)
            {
                sum -= lower[k * m + i] * dest[k];
            }
            dest[i] = sum / lower[i * m + i];
        }
    }

    private static bool IsFinite(in SlipBasisFeatures b) =>
        double.IsFinite(b.SinCross) &&
        double.IsFinite(b.NegSpeedSqCurvature) &&
        double.IsFinite(b.DownhillCrossPush) &&
        double.IsFinite(b.BiasUnit);

    private static bool IsFinite(in SlipCoefficients c) =>
        double.IsFinite(c.Kg) &&
        double.IsFinite(c.Kc) &&
        double.IsFinite(c.Kp) &&
        double.IsFinite(c.SoilBias);

    private static int RoundUpPowerOfTwo(int value)
    {
        int p = 1;
        while (p < value && p < MaxAllowedIngress)
        {
            p <<= 1;
        }
        return p;
    }
}
