// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Current pass-capture phase of <see cref="PassLeadInPlanner"/> and <see cref="ImplementLineMpcController"/>.
/// </summary>
public enum PassAcquisitionPhase
{
    /// <summary>Steady-state tracking directly on the target guidance line or curve.</summary>
    OnPass = 0,

    /// <summary>Smoothly converging from an off-line, angled, or articulated state onto the target pass.</summary>
    Acquiring = 1
}

/// <summary>
/// Critically-damped spatial lead-in reference offset, slope, and curvature sampled at an arc-length station.
/// </summary>
public readonly record struct PassLeadInSample(
    bool IsAcquiring,
    double OffsetM,
    double Slope,
    double CurvatureInvM);

/// <summary>
/// Configuration parameters governing implement-aware lead-in reference generation and pass capture completion.
/// </summary>
public sealed record PassLeadInOptions
{
    /// <summary>Enables smooth lead-in reference generation when engaging off-line or transitioning passes.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Minimum initial working-point cross-track offset (m) that triggers lead-in acquisition.</summary>
    public double ActivateCrossTrackM { get; init; } = 0.30;

    /// <summary>Minimum initial tractor or implement heading error (deg) that triggers lead-in acquisition.</summary>
    public double ActivateHeadingErrorDeg { get; init; } = 8.0;

    /// <summary>Minimum initial hitch articulation angle (deg) that triggers lead-in acquisition on jointed tools.</summary>
    public double ActivateArticulationDeg { get; init; } = 14.0;

    /// <summary>Working-point cross-track threshold (m) required to complete capture back to steady-state tracking.</summary>
    public double CaptureCompleteCrossTrackM { get; init; } = 0.12;

    /// <summary>Heading error threshold (deg) required on both tractor and implement to complete capture.</summary>
    public double CaptureCompleteHeadingErrorDeg { get; init; } = 4.5;

    /// <summary>Upper cap on the automatic pass-capture envelope (m), scaled with working width.</summary>
    public double MaxCaptureOffsetM { get; init; } = 24.0;

    /// <summary>Peak lead-in approach angle (deg) allowed for rigidly mounted implements.</summary>
    public double MaxApproachAngleMountedDeg { get; init; } = 26.0;

    /// <summary>Peak lead-in approach angle (deg) allowed for single-joint trailing implements.</summary>
    public double MaxApproachAngleTrailingDeg { get; init; } = 28.0;

    /// <summary>Peak lead-in approach angle (deg) allowed for two-joint tow-between-tractor implements.</summary>
    public double MaxApproachAngleTbtDeg { get; init; } = 16.0;

    /// <summary>Safety clamp on the initial blended approach angle magnitude (deg) when initializing slope m0.</summary>
    public double MaxInitialSlopeAngleDeg { get; init; } = 68.0;

    /// <summary>Minimum spatial decay length floor (m) for lead-in reference shaping.</summary>
    public double MinDecayLengthM { get; init; } = 2.5;

    /// <summary>Maximum spatial decay length (m) for lead-in reference shaping.</summary>
    public double MaxDecayLengthM { get; init; } = 22.0;
}

/// <summary>
/// Zero-allocation critically-damped spatial lead-in reference planner ("way onto a pass").
/// Generates a C-infinity lateral offset curve <c>e_ref(x) = (e0 + (m0 + lambda * e0) * x) * exp(-lambda * x)</c>
/// parameterized by arc-length station <c>x = max(0, s - s0)</c>, respecting linkage kinematics, ground speed,
/// existing path curvature, and hitch articulation headroom so passive implements converge smoothly onto
/// the target pass without jackknifing or tripping false runaway/articulation safety stops.
/// </summary>
public sealed class PassLeadInPlanner
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;

    private readonly KinematicChainConfig _config;
    private readonly PassLeadInOptions _options;

    private PassAcquisitionPhase _phase;
    private double _startStationM;
    private double _initOffsetM;
    private double _initSlope;
    private double _initTractorHeadingErrRad;
    private double _initImplementHeadingErrRad;
    private double _lambda;
    private double _maxArticulationDeg;

    public PassLeadInPlanner(
        KinematicChainConfig config,
        PassLeadInOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _options = options ?? new PassLeadInOptions();
        _maxArticulationDeg = 50.0;
        Reset();
    }

    public PassAcquisitionPhase Phase => _phase;
    public bool IsAcquiring => _phase == PassAcquisitionPhase.Acquiring;
    public double StartStationM => _startStationM;
    public double InitialOffsetM => _initOffsetM;
    public double InitialSlope => _initSlope;
    public double InitialTractorHeadingErrorRad => _initTractorHeadingErrRad;
    public double InitialImplementHeadingErrorRad => _initImplementHeadingErrRad;
    public double DecayRateInvM => _lambda;
    public PassLeadInOptions Options => _options;

    /// <summary>
    /// Clears any active lead-in trajectory and returns immediately to <see cref="PassAcquisitionPhase.OnPass"/>.
    /// </summary>
    public void Reset()
    {
        _phase = PassAcquisitionPhase.OnPass;
        _startStationM = 0.0;
        _initOffsetM = 0.0;
        _initSlope = 0.0;
        _initTractorHeadingErrRad = 0.0;
        _initImplementHeadingErrRad = 0.0;
        _lambda = 0.0;
    }

    /// <summary>
    /// Shifts the lead-in station origin by <paramref name="deltaStationM"/> when a sliding-window
    /// path (such as contour guidance) rebases its starting station along the same pass.
    /// Zero heap allocations.
    /// </summary>
    public void ShiftStationOrigin(double deltaStationM)
    {
        if (_phase == PassAcquisitionPhase.Acquiring && double.IsFinite(deltaStationM))
        {
            _startStationM += deltaStationM;
        }
    }

    /// <summary>
    /// Computes the maximum allowable initial pass-capture cross-track offset (m) for the configured tool width.
    /// </summary>
    public double ComputeEffectiveMaxCaptureOffsetM(double configuredMaxWpErrorM)
    {
        double baseLimit = Math.Max(0.10, configuredMaxWpErrorM);
        double widthEnvelope = Math.Clamp(0.75 * _config.WorkingWidth, 3.0, _options.MaxCaptureOffsetM);
        return Math.Max(baseLimit, widthEnvelope);
    }

    /// <summary>
    /// Computes the capture envelope (m) for engaging on the pass highlighted by free-drive lookahead,
    /// accounting for tractor heading toward the pass and the trailing reach of jointed implements.
    /// </summary>
    public double ComputeHighlightedPassCaptureOffsetM(
        double configuredMaxWpErrorM,
        double tractorCrossTrackM,
        double tractorHeadingErrRad,
        double groundSpeedMs,
        double nextGuidanceTimeSec)
    {
        double baseCaptureM = ComputeEffectiveMaxCaptureOffsetM(configuredMaxWpErrorM);
        double sinHeading = Math.Sin(tractorHeadingErrRad);
        double tractorCaptureM = baseCaptureM;
        if (tractorCrossTrackM * sinHeading < 0.0)
        {
            double lookDist = Math.Max(0.5 * _config.WorkingWidth, Math.Abs(groundSpeedMs) * Math.Max(0.0, nextGuidanceTimeSec));
            tractorCaptureM += lookDist * Math.Abs(sinHeading);
        }

        bool isJointed = _config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;
        if (isJointed && Math.Abs(tractorCrossTrackM) <= tractorCaptureM)
        {
            double rigTrailM = _config.TractorHitchLength +
                               _config.TankHitchLength +
                               _config.TankRearHitch +
                               _config.ImplementHitchLength +
                               _config.ToolToPivot;
            return Math.Max(tractorCaptureM, Math.Abs(tractorCrossTrackM) + rigTrailM + 0.5);
        }

        return tractorCaptureM;
    }

    /// <summary>
    /// Initializes a critically-damped lead-in capture trajectory from the current rig pose if offset,
    /// heading error, or hitch articulation exceeds the on-pass activation thresholds.
    /// Returns <see langword="true"/> when lead-in acquisition activates, or <see langword="false"/> if already on-pass.
    /// </summary>
    public bool BeginAcquisition(
        in ImplementEstimatorSnapshot snapshot,
        PathProjectionResult tractorProj,
        PathProjectionResult wpProj,
        double maxArticulationDeg)
    {
        _maxArticulationDeg = Math.Clamp(maxArticulationDeg, 15.0, 85.0);

        if (!_options.Enabled)
        {
            Reset();
            return false;
        }

        double e0 = wpProj.SignedCrossTrackM;
        double dThetaT = ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad - tractorProj.PathHeadingRad);
        double dPsiI = ImplementJointGeometry.WrapPi(snapshot.WorkingPointHeadingRad - wpProj.PathHeadingRad);

        bool isJointed = _config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor;
        double maxJointDeg = _config.LinkageType switch
        {
            ImplementLinkageType.Trailing => Math.Abs(snapshot.HitchJointAngleDeg),
            ImplementLinkageType.TowBetweenTractor => Math.Max(
                Math.Abs(snapshot.HitchJointAngleDeg),
                Math.Abs(snapshot.SecondHitchJointAngleDeg)),
            _ => 0.0
        };

        if (Math.Abs(e0) < _options.ActivateCrossTrackM &&
            Math.Abs(dThetaT * RadToDeg) < _options.ActivateHeadingErrorDeg &&
            Math.Abs(dPsiI * RadToDeg) < _options.ActivateHeadingErrorDeg &&
            maxJointDeg < _options.ActivateArticulationDeg)
        {
            Reset();
            return false;
        }

        _initTractorHeadingErrRad = dThetaT;
        _initImplementHeadingErrRad = dPsiI;

        // Initial blended approach angle including estimated sideslip so the reference starts tangent to motion
        double alpha0 = _config.LinkageType switch
        {
            ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted =>
                ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad + snapshot.TractorRearSlipRad - wpProj.PathHeadingRad),
            ImplementLinkageType.Trailing =>
                0.65 * ImplementJointGeometry.WrapPi(snapshot.ImplementHeadingRad + snapshot.ImplementSlipRad - wpProj.PathHeadingRad) +
                0.35 * ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad + snapshot.TractorRearSlipRad - wpProj.PathHeadingRad),
            _ =>
                0.55 * ImplementJointGeometry.WrapPi(snapshot.ImplementHeadingRad + snapshot.ImplementSlipRad - wpProj.PathHeadingRad) +
                0.25 * ImplementJointGeometry.WrapPi(snapshot.TankHeadingRad - wpProj.PathHeadingRad) +
                0.20 * ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad + snapshot.TractorRearSlipRad - wpProj.PathHeadingRad)
        };

        double maxSlopeRad = Math.Clamp(_options.MaxInitialSlopeAngleDeg, 10.0, 75.0) * DegToRad;
        double m0 = Math.Tan(Math.Clamp(alpha0, -maxSlopeRad, maxSlopeRad));

        // Linkage-aware, speed-aware, and articulation-aware curvature & approach-angle ceilings
        double artLimitDeg = _maxArticulationDeg;
        double artScale = Math.Clamp((artLimitDeg - 15.0) / 35.0, 0.45, 1.15);
        double artHeadroom = isJointed
            ? Math.Clamp(1.0 - maxJointDeg / Math.Max(20.0, artLimitDeg), 0.35, 1.0)
            : 1.0;

        double tractorKappaMax = Math.Tan(Math.Max(5.0, _config.MaxSteerAngleDeg) * DegToRad) /
                                 Math.Max(0.5, _config.Wheelbase);
        double vSq = Math.Max(4.0, snapshot.GroundSpeedMs * snapshot.GroundSpeedMs);

        double kappaBase;
        double mMax;
        double minDecayLen;

        switch (_config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
                kappaBase = Math.Min(0.45 * tractorKappaMax, Math.Min(0.085, 1.45 / vSq));
                mMax = Math.Tan(_options.MaxApproachAngleMountedDeg * DegToRad);
                minDecayLen = Math.Max(_options.MinDecayLengthM, 2.5);
                break;

            case ImplementLinkageType.RearMounted:
                kappaBase = Math.Min(0.40 * tractorKappaMax, Math.Min(0.070, 1.25 / vSq));
                mMax = Math.Tan(_options.MaxApproachAngleMountedDeg * 0.92 * DegToRad);
                minDecayLen = Math.Max(_options.MinDecayLengthM, 3.0);
                break;

            case ImplementLinkageType.Trailing:
            {
                double kappaArt = (0.45 * artLimitDeg * DegToRad) /
                                  Math.Max(1.5, _config.ImplementHitchLength + 0.5 * _config.TractorHitchLength);
                kappaBase = Math.Min(
                    Math.Min(0.45 * tractorKappaMax, kappaArt),
                    Math.Min(0.090 * artScale, 1.70 / vSq));
                mMax = Math.Tan(_options.MaxApproachAngleTrailingDeg * Math.Min(1.0, artScale) * DegToRad);
                double rigLen = _config.TractorHitchLength + _config.ImplementHitchLength + _config.ToolToPivot;
                minDecayLen = Math.Max(_options.MinDecayLengthM, Math.Max(2.8, 0.45 * rigLen));
                break;
            }

            default: // TowBetweenTractor
            {
                double chainArtLen = _config.TankHitchLength + _config.TankRearHitch + _config.ImplementHitchLength;
                double kappaArt = (0.35 * artLimitDeg * DegToRad) / Math.Max(2.0, chainArtLen);
                kappaBase = Math.Min(
                    Math.Min(0.30 * tractorKappaMax, kappaArt),
                    Math.Min(0.038 * artScale, 0.75 / vSq));
                mMax = Math.Tan(_options.MaxApproachAngleTbtDeg * Math.Min(1.0, artScale) * DegToRad);
                double rigLen = _config.TractorHitchLength + chainArtLen + _config.ToolToPivot;
                minDecayLen = Math.Max(_options.MinDecayLengthM, Math.Max(6.5, 0.80 * rigLen));
                break;
            }
        }

        double kappaMax = kappaBase * (0.55 + 0.45 * artHeadroom);
        if (Math.Abs(tractorProj.CurvatureInvM) > 0.01)
        {
            kappaMax *= 0.90;
        }
        kappaMax = Math.Max(0.012, kappaMax);

        // Solve critically-damped spatial decay rate lambda subject to slope and curvature ceilings
        double absE = Math.Abs(e0);
        double absM = Math.Abs(m0);
        double kMaxEff = kappaMax * Math.Pow(1.0 + m0 * m0, 1.5);

        double lambdaSlope = absE > 0.05 ? (Math.E * mMax / absE) : (1.0 / minDecayLen);
        double lambdaCurv;

        if (absE <= 1e-4)
        {
            lambdaCurv = absM > 1e-4 ? (kMaxEff / (2.0 * absM)) : (1.0 / minDecayLen);
        }
        else if (e0 * m0 >= 0.0)
        {
            // Parallel or pointing away from target pass
            lambdaCurv = (-absM + Math.Sqrt(absM * absM + absE * kMaxEff)) / absE;
        }
        else
        {
            // Pointing toward target pass
            double c = absM / absE;
            double sqrtRatio = Math.Sqrt(kMaxEff / absE);
            if (c <= sqrtRatio)
            {
                lambdaCurv = sqrtRatio;
            }
            else
            {
                lambdaCurv = (absM - Math.Sqrt(Math.Max(0.0, absM * absM - absE * kMaxEff))) / absE;
            }
        }

        double lambdaMax = 1.0 / Math.Max(1.0, minDecayLen);
        double lambdaMin = 1.0 / Math.Max(minDecayLen + 1.0, _options.MaxDecayLengthM);
        _lambda = Math.Clamp(Math.Min(lambdaSlope, lambdaCurv), lambdaMin, lambdaMax);

        _startStationM = wpProj.StationM;
        _initOffsetM = e0;
        _initSlope = m0;
        _phase = PassAcquisitionPhase.Acquiring;
        return true;
    }

    /// <summary>
    /// Evaluates the active lead-in reference offset, slope, and curvature at <paramref name="stationM"/>.
    /// Zero heap allocations.
    /// </summary>
    public PassLeadInSample Evaluate(double stationM)
    {
        if (_phase != PassAcquisitionPhase.Acquiring)
        {
            return new PassLeadInSample(false, 0.0, 0.0, 0.0);
        }

        double x = stationM - _startStationM;
        if (x <= 0.0)
        {
            double denom0 = Math.Pow(1.0 + _initSlope * _initSlope, 1.5);
            double curv0 = -(2.0 * _lambda * _initSlope + _lambda * _lambda * _initOffsetM) / denom0;
            return new PassLeadInSample(true, _initOffsetM, _initSlope, curv0);
        }

        double c1 = _initSlope + _lambda * _initOffsetM;
        double expTerm = Math.Exp(-_lambda * x);
        double offset = (_initOffsetM + c1 * x) * expTerm;
        double slope = (_initSlope - _lambda * c1 * x) * expTerm;
        double d2 = (-2.0 * _lambda * _initSlope - _lambda * _lambda * _initOffsetM + _lambda * _lambda * c1 * x) * expTerm;
        double denom = Math.Pow(1.0 + slope * slope, 1.5);
        double curv = d2 / denom;

        return new PassLeadInSample(true, offset, slope, curv);
    }

    /// <summary>
    /// Evaluates the lead-in reference and transitions cleanly back to <see cref="PassAcquisitionPhase.OnPass"/>
    /// once both the reference tail and actual rig tracking error settle within capture tolerances.
    /// Zero heap allocations.
    /// </summary>
    public PassLeadInSample UpdateCompletion(
        double wpStationM,
        double currentWpErrM,
        double tractorHeadingErrRad,
        double implHeadingErrRad)
    {
        if (_phase != PassAcquisitionPhase.Acquiring)
        {
            return new PassLeadInSample(false, 0.0, 0.0, 0.0);
        }

        var sample = Evaluate(wpStationM);
        double x = wpStationM - _startStationM;

        if (x > 0.0)
        {
            bool settledOnPass =
                Math.Abs(sample.OffsetM) <= 0.04 &&
                Math.Abs(sample.Slope) <= 0.03 &&
                Math.Abs(currentWpErrM) <= _options.CaptureCompleteCrossTrackM &&
                Math.Abs(tractorHeadingErrRad * RadToDeg) <= _options.CaptureCompleteHeadingErrorDeg &&
                Math.Abs(implHeadingErrRad * RadToDeg) <= _options.CaptureCompleteHeadingErrorDeg;

            bool tailCutoff =
                Math.Abs(sample.OffsetM) <= 0.003 &&
                Math.Abs(sample.Slope) <= 0.005 &&
                Math.Abs(currentWpErrM) <= Math.Max(0.50, _options.CaptureCompleteCrossTrackM * 4.0);

            if (settledOnPass || tailCutoff)
            {
                Reset();
                return new PassLeadInSample(false, 0.0, 0.0, 0.0);
            }
        }

        return sample;
    }
}
