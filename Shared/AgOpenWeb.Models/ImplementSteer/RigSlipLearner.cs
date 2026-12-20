// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Outcome of the Phase 7 Trust Gate for an individual observation or accumulation window.
/// </summary>
public enum TrustGateStatus
{
    Accepted = 0,
    WaitingForWindow = 1,
    EstimatorUnhealthy = 2,
    BelowMinSpeed = 3,
    SpeedTransient = 4,
    ExcessiveArticulation = 5,
    UnsteadySteeringOrYawJerk = 6,
    RollSourceUnavailable = 7,
    OutlierSlipAngle = 8
}

/// <summary>
/// Configuration parameters for <see cref="RigSlipLearner"/> and its Trust Gate.
/// </summary>
public sealed record RigSlipLearnerOptions
{
    public double WindowDurationSec { get; init; } = 0.40;
    public double MinWindowDistanceM { get; init; } = 0.70;
    public double MinOperatingSpeedMs { get; init; } = 1.20;
    public double MaxWindowSpeedChangeMs { get; init; } = 0.65;
    public double MaxArticulationDeg { get; init; } = 30.0;
    public double MaxTractorYawRateRadS { get; init; } = 0.40;
    public double MaxTractorYawAccelRadS2 { get; init; } = 0.60;
    public double UnsteadySteerCooldownSec { get; init; } = 0.80;
    public double MaxSteeringTurnReversalExcessRad { get; init; } = 0.035;
    public double MaxPlausibleMeasuredSlipRad { get; init; } = 0.45;
    public double MaxTongueResidualM { get; init; } = 0.15;
    public double BorrowedRollSampleWeight { get; init; } = 0.35;

    /// <summary>Maximum implement fix age (s) still accepted for online learning on mixed-rate or phase-skewed receivers (default 0.15 s).</summary>
    public double MaxLearningImplementFixAgeSec { get; init; } = 0.15;

    /// <summary>Enables enqueueing Trust-Gate-accepted windows into background sparse GP residual candidates (default true).</summary>
    public bool EnableSparseGpCandidate { get; init; } = true;

    /// <summary>Enables live activation of sparse GP predictions gated by prequential out-scoring skill (default true).</summary>
    public bool EnableSparseGpActivation { get; init; } = true;

    public OnlineSlipModelOptions? ImplementModelOptions { get; init; }
    public OnlineSlipModelOptions? TractorRearModelOptions { get; init; }
    public SparseGpOptions? ImplementGpOptions { get; init; }
    public SparseGpOptions? TractorRearGpOptions { get; init; }
}

/// <summary>
/// Diagnostic snapshot of <see cref="RigSlipLearner"/> across implement, tractor-rear, and steering models.
/// </summary>
public readonly record struct RigSlipLearnerSnapshot(
    TrustGateStatus LastGateStatus,
    OnlineSlipModelSnapshot ImplementModel,
    OnlineSlipModelSnapshot TractorRearModel,
    double LearnedSteeringEta,
    double LearnedEtaConfidence,
    int EtaSampleCount,
    int AcceptedWindows,
    int RejectedWindows,
    double TotalLearnedDistanceM,
    double ImplementGpGateWeight = 0.0,
    double ImplementGpSkillScore = 0.0,
    bool ImplementGpActive = false,
    double TractorGpGateWeight = 0.0,
    double TractorGpSkillScore = 0.0,
    bool TractorGpActive = false);

/// <summary>
/// Phase 7 ("Learning on the job") orchestrator for a specific tractor + implement rig.
/// Uses a steering-decoupled windowed kinematic observer and strict Trust Gate so tractor
/// steering mistakes (hunting, WAS bias, sluggish actuators, front-tire washout) are NEVER
/// learned as implement slip. Updates bounded Bayesian linear slip models zero-allocation
/// and syncs bumplessly into <see cref="ImplementStateEstimator"/> and <see cref="ImplementLineMpcController"/>.
/// </summary>
public sealed class RigSlipLearner
{
    private const double DegToRad = Math.PI / 180.0;
    private const double PriorEtaPrecision = 2.0;
    private const double MaxEtaDataPrecision = 25.0;
    private const double MinLearnedEta = 0.45;
    private const double MaxLearnedEta = 1.15;

    private readonly KinematicChainConfig _config;
    private readonly RigSlipLearnerOptions _options;
    private readonly OnlineLinearSlipModel _implementModel;
    private readonly OnlineLinearSlipModel _tractorRearModel;
    private readonly SparseGpSlipModel _implementGpCandidate;
    private readonly SparseGpSlipModel _tractorRearGpCandidate;

    private readonly double _maxArticulationRad;

    // Scalar baseline steering efficiency RLS state
    private double _learnedEta = 1.0;
    private double _etaDataPrecision;
    private double _etaInfoSum;
    private int _etaSampleCount;
    private int _lastEtaUpdateCountSeen;

    // Running window accumulators (zero allocations)
    private bool _hasPrevSample;
    private long _prevEpochMs;
    private double _prevTractorE;
    private double _prevTractorN;
    private double _prevTractorHeadingRad;
    private double _prevTractorYawRateRadS;
    private double _prevTractorRollRad;
    private double _prevTractorPitchRad;
    private double _prevSpeedMs;
    private double _prevHitchE;
    private double _prevHitchN;
    private double _prevImplHeadingRad;
    private double _prevImplRollRad;
    private double _prevImplPitchRad;

    private double _winDurationSec;
    private double _winTractorDistM;
    private double _winHitchDistM;
    private double _winMinSpeedMs;
    private double _winMaxSpeedMs;
    private double _winSumAbsDThetaT;
    private double _winNetDThetaT;
    private double _winSumSinBetaR;
    private double _winSumCosBetaR;
    private double _winSumSinAlphaI;
    private double _winSumCosAlphaI;
    private double _winNetDPsiI;

    private double _winTrSinCross;
    private double _winTrNegV2K;
    private double _winTrDownPush;
    private double _winImSinCross;
    private double _winImNegV2K;
    private double _winImDownPush;
    private double _winImplBorrowedDistM;
    private double _winImplSensorDistM;
    private bool _winSawRollNoneOnSlope;

    private TrustGateStatus _lastGateStatus = TrustGateStatus.WaitingForWindow;
    private int _acceptedWindows;
    private int _rejectedWindows;
    private double _totalLearnedDistanceM;
    private long _unsteadyCooldownUntilMs;

    public RigSlipLearner(
        KinematicChainConfig config,
        RigSlipLearnerOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _options = options ?? new RigSlipLearnerOptions();
        _maxArticulationRad = Math.Max(5.0, _options.MaxArticulationDeg) * DegToRad;

        var implOpts = _options.ImplementModelOptions ?? new OnlineSlipModelOptions
        {
            Prior = SlipCoefficients.NominalTrailingTool,
            Bounds = SlipParameterBounds.DefaultImplement
        };
        var tractorOpts = _options.TractorRearModelOptions ?? new OnlineSlipModelOptions
        {
            Prior = SlipCoefficients.NominalTractorRear,
            Bounds = SlipParameterBounds.DefaultTractorRear
        };

        _implementModel = new OnlineLinearSlipModel(implOpts);
        _tractorRearModel = new OnlineLinearSlipModel(tractorOpts);

        var implGpOpts = _options.ImplementGpOptions ?? SparseGpOptions.DefaultImplement;
        var tractorGpOpts = _options.TractorRearGpOptions ?? SparseGpOptions.DefaultTractorRear;
        _implementGpCandidate = new SparseGpSlipModel(implGpOpts);
        _tractorRearGpCandidate = new SparseGpSlipModel(tractorGpOpts);

        Reset();
    }

    public KinematicChainConfig ChainConfig => _config;
    public RigSlipLearnerOptions Options => _options;
    public OnlineLinearSlipModel ImplementModel => _implementModel;
    public OnlineLinearSlipModel TractorRearModel => _tractorRearModel;
    public SparseGpSlipModel ImplementGpCandidate => _implementGpCandidate;
    public SparseGpSlipModel TractorRearGpCandidate => _tractorRearGpCandidate;
    public bool HasPendingGpTraining =>
        _implementGpCandidate.HasPendingObservations || _tractorRearGpCandidate.HasPendingObservations;

    /// <summary>
    /// Drains pending Trust-Gate-accepted observations and refits the sparse GP residual candidates
    /// off the hot path. Returns <see langword="true"/> if either candidate published a new snapshot.
    /// </summary>
    public bool ProcessPendingGpTraining(bool forceRefit = false)
    {
        bool trUpdated = _tractorRearGpCandidate.ProcessPendingAndRefit(forceRefit);
        bool imUpdated = _implementGpCandidate.ProcessPendingAndRefit(forceRefit);
        return trUpdated || imUpdated;
    }
    public double LearnedSteeringEta => _learnedEta;
    public double LearnedEtaConfidence => Math.Clamp(_etaDataPrecision / (_etaDataPrecision + PriorEtaPrecision), 0.0, 1.0);
    public int EtaSampleCount => _etaSampleCount;
    public TrustGateStatus LastGateStatus => _lastGateStatus;
    public int AcceptedWindows => _acceptedWindows;
    public int RejectedWindows => _rejectedWindows;
    public double TotalLearnedDistanceM => _totalLearnedDistanceM;

    public RigSlipLearnerSnapshot Current => new(
        _lastGateStatus,
        _implementModel.Current,
        _tractorRearModel.Current,
        _learnedEta,
        LearnedEtaConfidence,
        _etaSampleCount,
        _acceptedWindows,
        _rejectedWindows,
        _totalLearnedDistanceM,
        _implementGpCandidate.LastGateWeight,
        _implementGpCandidate.LastLocalSkillScore,
        _options.EnableSparseGpCandidate && _options.EnableSparseGpActivation && _implementGpCandidate.HasAnyActiveRegime,
        _tractorRearGpCandidate.LastGateWeight,
        _tractorRearGpCandidate.LastLocalSkillScore,
        _options.EnableSparseGpCandidate && _options.EnableSparseGpActivation && _tractorRearGpCandidate.HasAnyActiveRegime);

    public void Reset()
    {
        _implementModel.Reset();
        _tractorRearModel.Reset();
        _implementGpCandidate.Reset();
        _tractorRearGpCandidate.Reset();
        _learnedEta = 1.0;
        _etaDataPrecision = 0.0;
        _etaInfoSum = 0.0;
        _etaSampleCount = 0;
        _lastEtaUpdateCountSeen = 0;
        _acceptedWindows = 0;
        _rejectedWindows = 0;
        _totalLearnedDistanceM = 0.0;
        _unsteadyCooldownUntilMs = 0;
        _lastGateStatus = TrustGateStatus.WaitingForWindow;
        ResetWindow();
    }

    /// <summary>
    /// Clears only the current partial observation window (e.g., on U-turn start or pass transition)
    /// while preserving all learned parameters.
    /// </summary>
    public void ResetWindow()
    {
        _hasPrevSample = false;
        _prevEpochMs = 0;
        _unsteadyCooldownUntilMs = 0;
        ClearAccumulators();
    }

    /// <summary>
    /// Restores learned state from a persisted <see cref="ImplementPairingProfile"/> and optionally
    /// syncs it immediately into the estimator and MPC controller. Resets cleanly to nominal physics
    /// if <paramref name="profile"/> is null or belongs to a different linkage type.
    /// </summary>
    public bool LoadFromProfile(
        ImplementPairingProfile? profile,
        ImplementStateEstimator? estimator = null,
        ImplementLineMpcController? controller = null,
        double sessionRetention = 1.0)
    {
        if (profile is null || profile.LinkageType != _config.LinkageType)
        {
            Reset();
            SyncTargets(estimator, controller);
            return false;
        }

        bool implOk = profile.ImplementSlipModel is null ||
                      _implementModel.LoadState(profile.ImplementSlipModel, sessionRetention);
        bool tracOk = profile.TractorRearSlipModel is null ||
                      _tractorRearModel.LoadState(profile.TractorRearSlipModel, sessionRetention);

        if (!implOk || !tracOk)
        {
            Reset();
            SyncTargets(estimator, controller);
            return false;
        }

        double retention = Math.Clamp(sessionRetention, 0.0, 1.0);
        if (profile.SteeringEfficiency is { } etaState &&
            double.IsFinite(etaState.DataPrecision) &&
            double.IsFinite(etaState.InfoSum) &&
            etaState.DataPrecision >= 0.0 &&
            etaState.SampleCount >= 0)
        {
            double scaledPrec = etaState.DataPrecision * retention;
            double scaledInfo = etaState.InfoSum * retention;
            if (scaledPrec > MaxEtaDataPrecision)
            {
                double capFactor = MaxEtaDataPrecision / scaledPrec;
                scaledPrec = MaxEtaDataPrecision;
                scaledInfo *= capFactor;
            }
            _etaDataPrecision = scaledPrec;
            _etaInfoSum = scaledInfo;
            _etaSampleCount = etaState.SampleCount;
            _learnedEta = Math.Clamp(
                (PriorEtaPrecision * 1.0 + _etaInfoSum) / (PriorEtaPrecision + _etaDataPrecision),
                MinLearnedEta,
                MaxLearnedEta);
        }
        else
        {
            _learnedEta = 1.0;
            _etaDataPrecision = 0.0;
            _etaInfoSum = 0.0;
            _etaSampleCount = 0;
        }

        _acceptedWindows = Math.Max(0, profile.TrustedSampleCount);
        _totalLearnedDistanceM = Math.Max(0.0, profile.TotalLearnedDistanceM);
        _lastEtaUpdateCountSeen = 0;

        bool implGpOk = profile.ImplementSparseGpModel is null;
        if (implGpOk)
        {
            _implementGpCandidate.Reset();
        }
        else
        {
            implGpOk = _implementGpCandidate.LoadState(profile.ImplementSparseGpModel, sessionRetention);
        }

        bool tracGpOk = profile.TractorRearSparseGpModel is null;
        if (tracGpOk)
        {
            _tractorRearGpCandidate.Reset();
        }
        else
        {
            tracGpOk = _tractorRearGpCandidate.LoadState(profile.TractorRearSparseGpModel, sessionRetention);
        }

        if (!implGpOk || !tracGpOk)
        {
            Reset();
            SyncTargets(estimator, controller);
            return false;
        }

        ResetWindow();

        SyncTargets(estimator, controller);
        return true;
    }

    /// <summary>
    /// Exports current learned models into an <see cref="ImplementPairingProfile"/> for persistence.
    /// </summary>
    public ImplementPairingProfile SaveToProfile(
        string vehicleProfileName,
        string toolProfileName,
        ImplementPairingProfile? existing = null)
    {
        var profile = existing ?? ImplementPairingProfile.CreateDefault(
            vehicleProfileName,
            toolProfileName,
            _config.LinkageType);

        profile.FormatVersion = ImplementPairingProfile.CurrentFormatVersion;
        profile.VehicleProfileName = ImplementPairingKey.NormalizeName(vehicleProfileName);
        profile.ToolProfileName = ImplementPairingKey.NormalizeName(toolProfileName);
        profile.LinkageType = _config.LinkageType;
        profile.LastUpdatedUtc = DateTimeOffset.UtcNow;
        profile.TrustedSampleCount = _acceptedWindows;
        profile.TotalLearnedDistanceM = _totalLearnedDistanceM;
        profile.ImplementSlipModel = _implementModel.ExportState();
        profile.TractorRearSlipModel = _tractorRearModel.ExportState();
        profile.ImplementSparseGpModel = _implementGpCandidate.HasLearnedState
            ? _implementGpCandidate.ExportState()
            : null;
        profile.TractorRearSparseGpModel = _tractorRearGpCandidate.HasLearnedState
            ? _tractorRearGpCandidate.ExportState()
            : null;
        profile.SteeringEfficiency = new LearnedScalarState
        {
            Value = _learnedEta,
            DataPrecision = _etaDataPrecision,
            InfoSum = _etaInfoSum,
            SampleCount = _etaSampleCount
        };
        return profile;
    }

    /// <summary>
    /// Pushes current effective learned coefficients and steering efficiency into the live estimator and MPC controller.
    /// Zero heap allocations.
    /// </summary>
    public void SyncTargets(
        ImplementStateEstimator? estimator,
        ImplementLineMpcController? controller)
    {
        var tractorEff = _tractorRearModel.Effective;
        var implEff = _implementModel.Effective;

        SlipCoefficients? tankSlip = null;
        if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
        {
            // Tank shares sandy/loose terrain physics (Kg, Kc, Kp) with the towed implement without inheriting
            // asymmetric implement-only draft bias (SoilBias).
            var prior = _implementModel.Prior;
            const double tankShare = 0.75;
            tankSlip = new SlipCoefficients(
                prior.Kg + tankShare * (implEff.Kg - prior.Kg),
                prior.Kc + tankShare * (implEff.Kc - prior.Kc),
                prior.Kp + tankShare * (implEff.Kp - prior.Kp),
                SoilBias: 0.0);
        }

        bool activateGp = _options.EnableSparseGpCandidate && _options.EnableSparseGpActivation;
        var tractorGp = activateGp ? _tractorRearGpCandidate : null;
        var implGp = activateGp ? _implementGpCandidate : null;

        if (estimator is not null)
        {
            estimator.ApplyLearnedSlipModel(
                in tractorEff,
                in implEff,
                _learnedEta,
                LearnedEtaConfidence,
                tankSlip,
                tractorGp,
                implGp);
        }

        if (controller is not null)
        {
            controller.SetActiveSlipCoefficients(in tractorEff, in implEff, tankSlip, tractorGp, implGp);
        }
    }

    /// <summary>
    /// Processes one estimator snapshot through the Trust Gate and kinematic window observer,
    /// updating the Bayesian linear slip models upon completion of each valid window. Zero heap allocations.
    /// </summary>
    public TrustGateStatus Observe(
        in ImplementEstimatorSnapshot snapshot,
        ImplementStateEstimator? estimator = null,
        ImplementLineMpcController? controller = null)
    {
        bool healthOk = snapshot.HealthStatus == EstimatorHealthStatus.Healthy ||
                        (snapshot.HealthStatus == EstimatorHealthStatus.BridgingImplementDropout &&
                         double.IsFinite(snapshot.ImplementFixAgeSec) &&
                         snapshot.ImplementFixAgeSec <= _options.MaxLearningImplementFixAgeSec);
        if (!snapshot.IsValid ||
            snapshot.ShouldDisengageAutoSteer ||
            !healthOk ||
            Math.Abs(snapshot.TongueLengthResidualM) > _options.MaxTongueResidualM)
        {
            return RejectAndResetWindow(TrustGateStatus.EstimatorUnhealthy);
        }

        if (snapshot.GroundSpeedMs < _options.MinOperatingSpeedMs)
        {
            return RejectAndResetWindow(TrustGateStatus.BelowMinSpeed);
        }

        double j1 = Math.Abs(snapshot.HitchJointAngleRad);
        double j2 = Math.Abs(snapshot.SecondHitchJointAngleRad);
        if (j1 > _maxArticulationRad || j2 > _maxArticulationRad)
        {
            return RejectAndResetWindow(TrustGateStatus.ExcessiveArticulation);
        }

        if (Math.Abs(snapshot.TractorYawRateRadS) > _options.MaxTractorYawRateRadS)
        {
            return RejectAndResetWindow(TrustGateStatus.UnsteadySteeringOrYawJerk, snapshot.TimestampEpochMs);
        }

        ComputePullingPin(in snapshot, out double hitchE, out double hitchN);

        if (!_hasPrevSample || snapshot.TimestampEpochMs <= _prevEpochMs)
        {
            SeedPreviousSample(in snapshot, hitchE, hitchN);
            _lastGateStatus = TrustGateStatus.WaitingForWindow;
            return _lastGateStatus;
        }

        double dt = (snapshot.TimestampEpochMs - _prevEpochMs) * 0.001;
        if (dt > 0.60)
        {
            SeedPreviousSample(in snapshot, hitchE, hitchN);
            return RejectAndResetWindow(TrustGateStatus.EstimatorUnhealthy);
        }

        // Yaw acceleration gate (guards against violent steering hunting / bang-bang reversals)
        double yawAccel = Math.Abs(snapshot.TractorYawRateRadS - _prevTractorYawRateRadS) / Math.Max(0.04, dt);
        if (yawAccel > _options.MaxTractorYawAccelRadS2)
        {
            SeedPreviousSample(in snapshot, hitchE, hitchN);
            return RejectAndResetWindow(TrustGateStatus.UnsteadySteeringOrYawJerk, snapshot.TimestampEpochMs);
        }

        if (snapshot.TimestampEpochMs < _unsteadyCooldownUntilMs)
        {
            SeedPreviousSample(in snapshot, hitchE, hitchN);
            return RejectAndResetWindow(TrustGateStatus.UnsteadySteeringOrYawJerk);
        }

        // Accumulate step tractor rear kinematics
        double dEt = snapshot.TractorAxleE - _prevTractorE;
        double dNt = snapshot.TractorAxleN - _prevTractorN;
        double dsT = Math.Sqrt(dEt * dEt + dNt * dNt);
        double dThetaT = ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad - _prevTractorHeadingRad);
        double avgSpeed = 0.5 * (_prevSpeedMs + snapshot.GroundSpeedMs);

        if (dsT > 0.005)
        {
            double chiT = Math.Atan2(dEt, dNt);
            double midThetaT = ImplementJointGeometry.NormalizeAngle(_prevTractorHeadingRad + 0.5 * dThetaT);
            double stepBetaR = ImplementJointGeometry.WrapPi(chiT - midThetaT);

            _winSumSinBetaR += dsT * Math.Sin(stepBetaR);
            _winSumCosBetaR += dsT * Math.Cos(stepBetaR);
            _winTractorDistM += dsT;

            double midTrRoll = 0.5 * (_prevTractorRollRad + snapshot.TractorRollRad);
            double midTrPitch = 0.5 * (_prevTractorPitchRad + snapshot.TractorPitchRad);
            double kappaTStep = dThetaT / dsT;
            var trPhi = ImplementSlipPhysics.ComputeBasisFeatures(midTrRoll, midTrPitch, avgSpeed, kappaTStep);

            _winTrSinCross += dsT * trPhi.SinCross;
            _winTrNegV2K += dsT * trPhi.NegSpeedSqCurvature;
            _winTrDownPush += dsT * trPhi.DownhillCrossPush;
        }

        _winDurationSec += dt;
        _winSumAbsDThetaT += Math.Abs(dThetaT);
        _winNetDThetaT += dThetaT;
        if (snapshot.GroundSpeedMs < _winMinSpeedMs) _winMinSpeedMs = snapshot.GroundSpeedMs;
        if (snapshot.GroundSpeedMs > _winMaxSpeedMs) _winMaxSpeedMs = snapshot.GroundSpeedMs;

        // Accumulate step jointed implement kinematics
        if (_config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
        {
            double dEh = hitchE - _prevHitchE;
            double dNh = hitchN - _prevHitchN;
            double dsH = Math.Sqrt(dEh * dEh + dNh * dNh);
            double dPsiI = ImplementJointGeometry.WrapPi(snapshot.ImplementHeadingRad - _prevImplHeadingRad);
            _winNetDPsiI += dPsiI;

            if (dsH > 0.005)
            {
                double thetaH = Math.Atan2(dEh, dNh);
                double midPsiI = ImplementJointGeometry.NormalizeAngle(_prevImplHeadingRad + 0.5 * dPsiI);
                double alphaStep = ImplementJointGeometry.WrapPi(thetaH - midPsiI);

                _winSumSinAlphaI += dsH * Math.Sin(alphaStep);
                _winSumCosAlphaI += dsH * Math.Cos(alphaStep);
                _winHitchDistM += dsH;

                double midImRoll = 0.5 * (_prevImplRollRad + snapshot.ImplementRollRad);
                double midImPitch = 0.5 * (_prevImplPitchRad + snapshot.ImplementPitchRad);
                double vHStep = dsH / dt;
                double implKappaStep = dPsiI / dsH;
                var imPhi = ImplementSlipPhysics.ComputeBasisFeatures(midImRoll, midImPitch, vHStep, implKappaStep);

                _winImSinCross += dsH * imPhi.SinCross;
                _winImNegV2K += dsH * imPhi.NegSpeedSqCurvature;
                _winImDownPush += dsH * imPhi.DownhillCrossPush;

                if (snapshot.ActiveRollSource == ImplementRollSource.Sensor)
                {
                    _winImplSensorDistM += dsH;
                }
                else if (snapshot.ActiveRollSource == ImplementRollSource.BorrowedFromTractor)
                {
                    _winImplBorrowedDistM += dsH;
                }
                else
                {
                    _winSawRollNoneOnSlope = true;
                }
            }
        }

        SeedPreviousSample(in snapshot, hitchE, hitchN);

        // Wait until window reaches target duration and travel distance
        if (_winDurationSec + 1e-6 < _options.WindowDurationSec ||
            _winTractorDistM < _options.MinWindowDistanceM)
        {
            _lastGateStatus = TrustGateStatus.WaitingForWindow;
            return _lastGateStatus;
        }

        // Window-level checks (speed transient & mid-window steering oscillation reversals)
        if (_winMaxSpeedMs - _winMinSpeedMs > _options.MaxWindowSpeedChangeMs)
        {
            return RejectAndResetWindow(TrustGateStatus.SpeedTransient);
        }

        double reversalExcess = _winSumAbsDThetaT - Math.Abs(_winNetDThetaT);
        if (reversalExcess > _options.MaxSteeringTurnReversalExcessRad)
        {
            return RejectAndResetWindow(TrustGateStatus.UnsteadySteeringOrYawJerk, snapshot.TimestampEpochMs);
        }

        // Evaluate and commit tractor rear slip observation
        bool anyModelUpdated = false;
        double invTrDist = 1.0 / _winTractorDistM;
        double obsBetaR = Math.Atan2(_winSumSinBetaR, _winSumCosBetaR);
        if (Math.Abs(obsBetaR) > _options.MaxPlausibleMeasuredSlipRad)
        {
            return RejectAndResetWindow(TrustGateStatus.OutlierSlipAngle);
        }

        var trWindowFeatures = new SlipBasisFeatures(
            _winTrSinCross * invTrDist,
            _winTrNegV2K * invTrDist,
            _winTrDownPush * invTrDist,
            1.0);
        double meanTrSpeed = _winTractorDistM / Math.Max(1e-3, _winDurationSec);
        var trGpFeatures = GpSlipFeatures.FromBasis(in trWindowFeatures, meanTrSpeed);
        if (_options.EnableSparseGpCandidate)
        {
            double preUpdateTrLin = _tractorRearModel.Predict(in trWindowFeatures);
            _tractorRearGpCandidate.ScorePrequential(in trGpFeatures, in trWindowFeatures, preUpdateTrLin, obsBetaR, sampleWeight: 1.0);
        }
        _tractorRearModel.Update(in trWindowFeatures, obsBetaR, sampleWeight: 1.0);
        if (_options.EnableSparseGpCandidate)
        {
            var trBaseline = _tractorRearModel.Effective;
            _tractorRearGpCandidate.EnqueueObservation(in trGpFeatures, in trWindowFeatures, obsBetaR, in trBaseline, sampleWeight: 1.0);
        }
        anyModelUpdated = true;

        // Evaluate and commit jointed implement slip observation
        if (_config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
        {
            if (_winSawRollNoneOnSlope)
            {
                return RejectAndResetWindow(TrustGateStatus.RollSourceUnavailable);
            }

            double rAlpha = Math.Sqrt(_winSumSinAlphaI * _winSumSinAlphaI + _winSumCosAlphaI * _winSumCosAlphaI);
            double bImpl = Math.Max(0.10, _config.ImplementHitchLength);
            double sinArg = (bImpl * _winNetDPsiI) / Math.Max(1e-6, rAlpha);

            if (rAlpha >= 0.45 && Math.Abs(sinArg) <= 0.85 && _winHitchDistM > 0.45)
            {
                double meanAlpha = Math.Atan2(_winSumSinAlphaI, _winSumCosAlphaI);
                double obsBetaI = ImplementJointGeometry.WrapPi(meanAlpha - Math.Asin(sinArg));
                if (Math.Abs(obsBetaI) > _options.MaxPlausibleMeasuredSlipRad)
                {
                    return RejectAndResetWindow(TrustGateStatus.OutlierSlipAngle);
                }

                double invHDist = 1.0 / _winHitchDistM;
                var imWindowFeatures = new SlipBasisFeatures(
                    _winImSinCross * invHDist,
                    _winImNegV2K * invHDist,
                    _winImDownPush * invHDist,
                    1.0);

                double implWeight = _winImplBorrowedDistM > _winImplSensorDistM
                    ? Math.Clamp(_options.BorrowedRollSampleWeight, 0.05, 1.0)
                    : 1.0;

                double meanImSpeed = _winHitchDistM / Math.Max(1e-3, _winDurationSec);
                var imGpFeatures = GpSlipFeatures.FromBasis(in imWindowFeatures, meanImSpeed);
                if (_options.EnableSparseGpCandidate)
                {
                    double preUpdateImLin = _implementModel.Predict(in imWindowFeatures);
                    _implementGpCandidate.ScorePrequential(in imGpFeatures, in imWindowFeatures, preUpdateImLin, obsBetaI, implWeight);
                }
                _implementModel.Update(in imWindowFeatures, obsBetaI, implWeight);
                if (_options.EnableSparseGpCandidate)
                {
                    var imBaseline = _implementModel.Effective;
                    _implementGpCandidate.EnqueueObservation(in imGpFeatures, in imWindowFeatures, obsBetaI, in imBaseline, implWeight);
                }
            }
        }

        // Update learned baseline steering efficiency eta when turn excitation was valid and steady
        if (snapshot.SteeringSlip.UpdateCount > _lastEtaUpdateCountSeen &&
            snapshot.SteeringSlip.Confidence >= 0.25)
        {
            _lastEtaUpdateCountSeen = snapshot.SteeringSlip.UpdateCount;
            UpdateLearnedSteeringEta(
                snapshot.SteeringSlip.Eta,
                snapshot.SteeringSlip.UncertaintyStd);
        }

        _totalLearnedDistanceM += _winTractorDistM;
        _acceptedWindows++;
        _lastGateStatus = TrustGateStatus.Accepted;
        ClearAccumulators();

        if (anyModelUpdated)
        {
            SyncTargets(estimator, controller);
        }

        return TrustGateStatus.Accepted;
    }

    private void UpdateLearnedSteeringEta(double etaEstimate, double uncertaintyStd)
    {
        if (!double.IsFinite(etaEstimate) || !double.IsFinite(uncertaintyStd))
        {
            return;
        }

        double clampedEta = Math.Clamp(etaEstimate, MinLearnedEta, MaxLearnedEta);
        double var = Math.Max(0.0004, uncertaintyStd * uncertaintyStd);
        double samplePrec = Math.Clamp(0.01 / var, 0.25, 4.0);

        _etaDataPrecision += samplePrec;
        _etaInfoSum += samplePrec * clampedEta;
        if (_etaDataPrecision > MaxEtaDataPrecision)
        {
            double capFactor = MaxEtaDataPrecision / _etaDataPrecision;
            _etaDataPrecision = MaxEtaDataPrecision;
            _etaInfoSum *= capFactor;
        }
        _etaSampleCount++;
        _learnedEta = Math.Clamp(
            (PriorEtaPrecision * 1.0 + _etaInfoSum) / (PriorEtaPrecision + _etaDataPrecision),
            MinLearnedEta,
            MaxLearnedEta);
    }

    private void ComputePullingPin(in ImplementEstimatorSnapshot snapshot, out double hitchE, out double hitchN)
    {
        if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
        {
            double sinTk = Math.Sin(snapshot.TankHeadingRad);
            double cosTk = Math.Cos(snapshot.TankHeadingRad);
            hitchE = snapshot.TankAxleE - sinTk * _config.TankRearHitch;
            hitchN = snapshot.TankAxleN - cosTk * _config.TankRearHitch;
            return;
        }

        double sinTh = Math.Sin(snapshot.TractorHeadingRad);
        double cosTh = Math.Cos(snapshot.TractorHeadingRad);
        hitchE = snapshot.TractorAxleE - sinTh * _config.TractorHitchLength;
        hitchN = snapshot.TractorAxleN - cosTh * _config.TractorHitchLength;
    }

    private void SeedPreviousSample(in ImplementEstimatorSnapshot snapshot, double hitchE, double hitchN)
    {
        _hasPrevSample = true;
        _prevEpochMs = snapshot.TimestampEpochMs;
        _prevTractorE = snapshot.TractorAxleE;
        _prevTractorN = snapshot.TractorAxleN;
        _prevTractorHeadingRad = snapshot.TractorHeadingRad;
        _prevTractorYawRateRadS = snapshot.TractorYawRateRadS;
        _prevTractorRollRad = snapshot.TractorRollRad;
        _prevTractorPitchRad = snapshot.TractorPitchRad;
        _prevSpeedMs = snapshot.GroundSpeedMs;
        _prevHitchE = hitchE;
        _prevHitchN = hitchN;
        _prevImplHeadingRad = snapshot.ImplementHeadingRad;
        _prevImplRollRad = snapshot.ImplementRollRad;
        _prevImplPitchRad = snapshot.ImplementPitchRad;
    }

    private TrustGateStatus RejectAndResetWindow(TrustGateStatus reason, long timestampEpochMs = 0)
    {
        if (reason == TrustGateStatus.UnsteadySteeringOrYawJerk &&
            timestampEpochMs > 0 &&
            _options.UnsteadySteerCooldownSec > 0.0)
        {
            long cooldownUntil = timestampEpochMs + (long)Math.Round(_options.UnsteadySteerCooldownSec * 1000.0);
            if (cooldownUntil > _unsteadyCooldownUntilMs)
            {
                _unsteadyCooldownUntilMs = cooldownUntil;
            }
        }

        if (_winDurationSec > 0.05 ||
            (reason != TrustGateStatus.BelowMinSpeed && _lastGateStatus != reason))
        {
            _rejectedWindows++;
        }
        _lastGateStatus = reason;
        ClearAccumulators();
        return reason;
    }

    private void ClearAccumulators()
    {
        _winDurationSec = 0.0;
        _winTractorDistM = 0.0;
        _winHitchDistM = 0.0;
        _winMinSpeedMs = double.MaxValue;
        _winMaxSpeedMs = 0.0;
        _winSumAbsDThetaT = 0.0;
        _winNetDThetaT = 0.0;
        _winSumSinBetaR = 0.0;
        _winSumCosBetaR = 0.0;
        _winSumSinAlphaI = 0.0;
        _winSumCosAlphaI = 0.0;
        _winNetDPsiI = 0.0;
        _winTrSinCross = 0.0;
        _winTrNegV2K = 0.0;
        _winTrDownPush = 0.0;
        _winImSinCross = 0.0;
        _winImNegV2K = 0.0;
        _winImDownPush = 0.0;
        _winImplBorrowedDistM = 0.0;
        _winImplSensorDistM = 0.0;
        _winSawRollNoneOnSlope = false;
    }
}
