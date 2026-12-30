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

    /// <summary>Peak lead-in approach angle (deg) allowed for single-joint trailing implements at high speed (12 mph); at slow speeds the implement's max articulation angle setting governs.</summary>
    public double MaxApproachAngleTrailingDeg { get; init; } = 28.0;

    /// <summary>Peak lead-in approach angle (deg) allowed for two-joint tow-between-tractor implements.</summary>
    public double MaxApproachAngleTbtDeg { get; init; } = 16.0;

    /// <summary>Safety clamp on the initial blended approach angle magnitude (deg) when initializing slope m0 and capping slow-speed trailing approach angles.</summary>
    public double MaxInitialSlopeAngleDeg { get; init; } = 72.0;

    /// <summary>Minimum spatial decay length floor (m) for lead-in reference shaping.</summary>
    public double MinDecayLengthM { get; init; } = 2.5;

    /// <summary>Maximum spatial decay length (m) for lead-in reference shaping.</summary>
    public double MaxDecayLengthM { get; init; } = 22.0;
}

/// <summary>
/// Zero-allocation curvature-bounded, slope-saturated spatial lead-in reference planner ("way onto a pass").
/// Integrates the C-infinity spatial ODE
/// <c>m'(x) = c_lim * tanh((k_m * (m_des(e) - m) + dm_des(e, m)) / c_lim)</c>
/// with <c>m_des(e) = -m_max * tanh(lambda * e / m_max)</c> and <c>c_lim = kappa_max * (1 + m^2)^(3/2)</c>
/// into a pre-allocated arc-length lookup table (0..100 m) with a smooth exponential tail beyond 100 m,
/// respecting linkage kinematics, ground speed, existing path curvature, and hitch articulation headroom
/// so passive implements grab the pass quickly without jackknifing or tripping false safety stops.
/// </summary>
public sealed class PassLeadInPlanner
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const int TablePoints = 201;
    private const double TableStepM = 0.5;
    private const double TableMaxM = (TablePoints - 1) * TableStepM;

    private readonly KinematicChainConfig _config;
    private readonly PassLeadInOptions _options;
    private readonly double[] _tableOffset = new double[TablePoints];
    private readonly double[] _tableSlope = new double[TablePoints];
    private readonly double[] _tableCurv = new double[TablePoints];

    private PassAcquisitionPhase _phase;
    private double _startStationM;
    private double _initOffsetM;
    private double _initSlope;
    private double _initTractorHeadingErrRad;
    private double _initImplementHeadingErrRad;
    private double _lambda;
    private double _odeMMax;
    private double _odeAppRad;
    private double _odeLambda;
    private double _odeKappaMax;
    private double _odeKm;
    private double _odeRampLenM;
    private double _odeLagEndM;
    private bool _useAnalyticExponential;
    private double _tailOffset;
    private double _tailSlope;
    private double _tailLambda;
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
        _odeMMax = 0.0;
        _odeAppRad = 0.0;
        _odeLambda = 0.0;
        _odeKappaMax = 0.0;
        _odeKm = 0.0;
        _odeRampLenM = 0.0;
        _odeLagEndM = 0.0;
        _useAnalyticExponential = false;
        _tailOffset = 0.0;
        _tailSlope = 0.0;
        _tailLambda = 0.0;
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
                0.50 * ImplementJointGeometry.WrapPi(snapshot.ImplementHeadingRad + snapshot.ImplementSlipRad - wpProj.PathHeadingRad) +
                0.50 * ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad + snapshot.TractorRearSlipRad - wpProj.PathHeadingRad),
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
        double vAbs = Math.Abs(snapshot.GroundSpeedMs);
        double vSq = Math.Max(4.0, snapshot.GroundSpeedMs * snapshot.GroundSpeedMs);

        double kappaBase;
        double mMaxBase;
        double mMax;
        double minDecayLen;
        double artHeadroomFactor = 0.55 + 0.45 * artHeadroom;

        switch (_config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
                kappaBase = Math.Min(0.45 * tractorKappaMax, Math.Min(0.085, 1.45 / vSq));
                mMaxBase = Math.Tan(_options.MaxApproachAngleMountedDeg * DegToRad);
                mMax = mMaxBase;
                minDecayLen = Math.Max(_options.MinDecayLengthM, 2.5);
                break;

            case ImplementLinkageType.RearMounted:
                kappaBase = Math.Min(0.40 * tractorKappaMax, Math.Min(0.070, 1.25 / vSq));
                mMaxBase = Math.Tan(_options.MaxApproachAngleMountedDeg * 0.92 * DegToRad);
                mMax = mMaxBase;
                minDecayLen = Math.Max(_options.MinDecayLengthM, 3.0);
                break;

            case ImplementLinkageType.Trailing:
            {
                double maxChartAngleDeg = Math.Clamp(_options.MaxInitialSlopeAngleDeg, 10.0, 75.0);
                double slowApproachDeg = Math.Min(artLimitDeg, maxChartAngleDeg);
                double highApproachDeg = Math.Min(_options.MaxApproachAngleTrailingDeg * Math.Min(1.0, artScale), slowApproachDeg);
                double speedTaper = Math.Clamp((vAbs - 2.8) / (5.36448 - 2.8), 0.0, 1.0);
                double approachDeg = slowApproachDeg - speedTaper * Math.Max(0.0, slowApproachDeg - highApproachDeg);

                double kappaTractorCap = 0.55 * tractorKappaMax;
                double kappaArt = (0.70 * Math.Sin(Math.Min(artLimitDeg, 80.0) * DegToRad)) /
                                  Math.Max(1.5, _config.ImplementHitchLength);
                kappaBase = Math.Min(
                    Math.Min(kappaTractorCap, kappaArt),
                    1.70 / vSq);

                mMax = Math.Tan(approachDeg * DegToRad);
                mMaxBase = mMax; // unused for Trailing lambda override below
                double rigLen = _config.TractorHitchLength + _config.ImplementHitchLength + _config.ToolToPivot;
                minDecayLen = Math.Max(1.5, 0.22 * rigLen);
                artHeadroomFactor = 0.80 + 0.20 * artHeadroom;
                break;
            }

            default: // TowBetweenTractor
            {
                double chainArtLen = _config.TankHitchLength + _config.TankRearHitch + _config.ImplementHitchLength;
                double kappaArt = (0.35 * artLimitDeg * DegToRad) / Math.Max(2.0, chainArtLen);
                kappaBase = Math.Min(
                    Math.Min(0.30 * tractorKappaMax, kappaArt),
                    Math.Min(0.038 * artScale, 0.75 / vSq));
                mMaxBase = Math.Tan(_options.MaxApproachAngleTbtDeg * DegToRad);
                mMax = Math.Tan(_options.MaxApproachAngleTbtDeg * Math.Min(1.0, artScale) * DegToRad);
                double rigLen = _config.TractorHitchLength + chainArtLen + _config.ToolToPivot;
                minDecayLen = Math.Max(_options.MinDecayLengthM, Math.Max(6.5, 0.80 * rigLen));
                break;
            }
        }

        double kappaMax = kappaBase * artHeadroomFactor;
        if (Math.Abs(tractorProj.CurvatureInvM) > 0.01)
        {
            kappaMax *= 0.90;
        }
        kappaMax = Math.Max(0.012, kappaMax);

        double lambdaMax = 1.0 / Math.Max(1.0, minDecayLen);
        double lambdaMin = 1.0 / Math.Max(minDecayLen + 1.0, _options.MaxDecayLengthM);
        _odeMMax = Math.Max(0.05, mMax);
        _odeKappaMax = kappaMax;

        if (_config.LinkageType == ImplementLinkageType.Trailing)
        {
            double speedTaperTrailed = Math.Clamp((vAbs - 2.8) / (5.36448 - 2.8), 0.0, 1.0);
            double refAppRad = (45.0 - speedTaperTrailed * Math.Max(0.0, 45.0 - _options.MaxApproachAngleTrailingDeg)) * DegToRad;
            double peakRef = 0.355 * Math.Sin(refAppRad);
            double lambdaTarget = (0.88 * kappaMax) / Math.Max(0.12, peakRef);
            _lambda = Math.Clamp(Math.Min(lambdaMax, lambdaTarget), lambdaMin, lambdaMax);

            _odeAppRad = Math.Atan(_odeMMax);
            _odeLambda = Math.Min(_lambda, (0.88 * kappaMax) / Math.Max(0.12, 0.385 * Math.Sin(Math.Min(_odeAppRad, 1.30))));
            _odeKm = Math.Max(1.0, 4.0 * _odeLambda);
            _odeRampLenM = Math.Clamp(1.50 * _config.ImplementHitchLength + 0.50 * _config.TractorHitchLength, 0.0, 8.2);
            _odeLagEndM = Math.Clamp(0.25 * _config.ImplementHitchLength, 0.4, 2.0);
        }
        else
        {
            // Compute spatial decay rate lambda from kappaMax and unscaled mMaxBase so tighter
            // articulation limits strictly produce gentler decay rates without collapsing on wide offsets.
            const double lamMult = 2.15;
            double lambdaTarget = (lamMult * kappaMax) / Math.Max(0.05, mMaxBase);
            _lambda = Math.Clamp(Math.Min(lambdaMax, lambdaTarget), lambdaMin, lambdaMax);

            _odeAppRad = Math.Atan(_odeMMax);
            _odeLambda = _lambda;
            _odeKm = Math.Max(0.60, 3.0 * _lambda);
            _odeRampLenM = _config.LinkageType == ImplementLinkageType.TowBetweenTractor
                ? Math.Clamp(0.55 * (_config.TankHitchLength + _config.ImplementHitchLength), 0.0, 5.0)
                : 0.0;
            _odeLagEndM = 0.0;
        }

        _startStationM = wpProj.StationM;
        _initOffsetM = e0;
        _initSlope = m0;

        if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
        {
            // Keep TBT on the original conservative critically-damped analytic exponential
            _useAnalyticExponential = true;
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
                lambdaCurv = (-absM + Math.Sqrt(absM * absM + absE * kMaxEff)) / absE;
            }
            else
            {
                double c = absM / absE;
                double sqrtRatio = Math.Sqrt(kMaxEff / absE);
                lambdaCurv = c <= sqrtRatio
                    ? sqrtRatio
                    : (absM - Math.Sqrt(Math.Max(0.0, absM * absM - absE * kMaxEff))) / absE;
            }
            _lambda = Math.Clamp(Math.Min(lambdaSlope, lambdaCurv), lambdaMin, lambdaMax);
        }
        else
        {
            _useAnalyticExponential = false;
            BuildOdeTable(e0, m0);
        }

        _phase = PassAcquisitionPhase.Acquiring;
        return true;
    }

    private static double SoftClamp(double raw, double limit)
    {
        double r = raw / limit;
        double r2 = r * r;
        double r4 = r2 * r2;
        return raw / Math.Pow(1.0 + r4, 0.25);
    }

    private static double SoftClampDeriv(double raw, double limit)
    {
        double r = raw / limit;
        double r2 = r * r;
        double r4 = r2 * r2;
        return 1.0 / Math.Pow(1.0 + r4, 1.25);
    }

    private void EvaluateTractorOdeRhs(double eTr, double mTr, out double deTr, out double dmTr, out double curvTr)
    {
        double invApp = 1.0 / Math.Max(0.05, _odeAppRad);
        double u = (_odeLambda * eTr) * invApp;
        double th = Math.Tanh(u);
        double alphaDes = -_odeAppRad * th;
        double cosA = Math.Max(0.20, Math.Cos(alphaDes));
        double mDes = Math.Tan(alphaDes);
        double sech2 = 1.0 - th * th;
        double dmDes = -(_odeLambda * sech2 * mTr) / (cosA * cosA);
        double uRaw = _odeKm * (mDes - mTr) + dmDes;
        double scale = Math.Pow(1.0 + mTr * mTr, 1.5);
        double cLim = _odeKappaMax * scale;
        dmTr = cLim * Math.Tanh(uRaw / Math.Max(1e-9, cLim));
        deTr = mTr;
        curvTr = dmTr / scale;
    }

    private void BuildOdeTable(double e0, double m0)
    {
        const double h = TableStepM;
        const int rkSubSteps = 4;
        const double subH = h / rkSubSteps;

        if (_odeRampLenM <= 1e-6)
        {
            // Rigidly mounted implement: track the curvature-bounded tractor ODE directly
            double e = e0;
            double m = m0;
            for (int i = 0; i < TablePoints; i++)
            {
                EvaluateTractorOdeRhs(e, m, out _, out _, out double curv);
                _tableOffset[i] = e;
                _tableSlope[i] = m;
                _tableCurv[i] = curv;
                if (i == TablePoints - 1) break;

                for (int s = 0; s < rkSubSteps; s++)
                {
                    EvaluateTractorOdeRhs(e, m, out double k1e, out double k1m, out _);
                    EvaluateTractorOdeRhs(e + 0.5 * subH * k1e, m + 0.5 * subH * k1m, out double k2e, out double k2m, out _);
                    EvaluateTractorOdeRhs(e + 0.5 * subH * k2e, m + 0.5 * subH * k2m, out double k3e, out double k3m, out _);
                    EvaluateTractorOdeRhs(e + subH * k3e, m + subH * k3m, out double k4e, out double k4m, out _);

                    e += (subH / 6.0) * (k1e + 2.0 * k2e + 2.0 * k3e + k4e);
                    m += (subH / 6.0) * (k1m + 2.0 * k2m + 2.0 * k3m + k4m);
                }
            }
        }
        else
        {
            // Jointed implement: filter the tractor ODE through a flat-topped rational-sigmoid
            // spatial hitch lag with path-foreshortening factor sqrt(1 + m_tr^2) and smooth p-norm
            // slope clamping so startup matches zero-articulation turn-in inertia before tightening.
            static double EvalBLag(double xx, double bEndVal, double bSpanVal, double invMid)
            {
                double u = xx * invMid;
                double u2 = u * u;
                return bEndVal + bSpanVal / (1.0 + u2 * u2);
            }

            double bStart = _odeRampLenM;
            double bEnd = _odeLagEndM > 0.0 ? Math.Min(_odeLagEndM, bStart) : bStart;
            double bSpan = bStart - bEnd;
            double xMid = Math.Max(7.0, 1.65 * bStart);
            double invXMid = 1.0 / xMid;
            double invBLag0 = 1.0 / bStart;
            double r0Init = Math.Sqrt(1.0 + m0 * m0) * invBLag0;
            double eTr = e0 + Math.Clamp(m0 / r0Init, -bStart, bStart);
            double mTr = m0;
            double eIm = e0;

            for (int i = 0; i < TablePoints; i++)
            {
                double x = i * h;
                double uLag = x * invXMid;
                double uLag2 = uLag * uLag;
                double denomLag = 1.0 + uLag2 * uLag2;
                double bl = bEnd + bSpan / denomLag;
                double dbDx = -bSpan * (4.0 * uLag2 * uLag * invXMid) / (denomLag * denomLag);

                EvaluateTractorOdeRhs(eTr, mTr, out double deTr0, out double dmTr0, out _);
                double secStep = Math.Sqrt(1.0 + mTr * mTr);
                double rStep = secStep / bl;
                double rawM = (eTr - eIm) * rStep;
                double mIm = SoftClamp(rawM, _odeMMax);
                double dr = (mTr * dmTr0 / secStep) / bl - secStep * dbDx / (bl * bl);
                double dRaw = (deTr0 - mIm) * rStep + (eTr - eIm) * dr;
                double d2Im = SoftClampDeriv(rawM, _odeMMax) * dRaw;
                double curvIm = Math.Clamp(
                    d2Im / Math.Pow(1.0 + mIm * mIm, 1.5),
                    -_odeKappaMax,
                    _odeKappaMax);

                _tableOffset[i] = eIm;
                _tableSlope[i] = mIm;
                _tableCurv[i] = curvIm;
                if (i == TablePoints - 1) break;

                for (int s = 0; s < rkSubSteps; s++)
                {
                    double subX = x + s * subH;
                    double bl1 = EvalBLag(subX, bEnd, bSpan, invXMid);
                    double blMid = EvalBLag(subX + 0.5 * subH, bEnd, bSpan, invXMid);
                    double bl4 = EvalBLag(subX + subH, bEnd, bSpan, invXMid);

                    EvaluateTractorOdeRhs(eTr, mTr, out double k1eT, out double k1mT, out _);
                    double k1eI = SoftClamp((eTr - eIm) * Math.Sqrt(1.0 + mTr * mTr) / bl1, _odeMMax);

                    double eT2 = eTr + 0.5 * subH * k1eT;
                    double mT2 = mTr + 0.5 * subH * k1mT;
                    double eI2 = eIm + 0.5 * subH * k1eI;
                    EvaluateTractorOdeRhs(eT2, mT2, out double k2eT, out double k2mT, out _);
                    double k2eI = SoftClamp((eT2 - eI2) * Math.Sqrt(1.0 + mT2 * mT2) / blMid, _odeMMax);

                    double eT3 = eTr + 0.5 * subH * k2eT;
                    double mT3 = mTr + 0.5 * subH * k2mT;
                    double eI3 = eIm + 0.5 * subH * k2eI;
                    EvaluateTractorOdeRhs(eT3, mT3, out double k3eT, out double k3mT, out _);
                    double k3eI = SoftClamp((eT3 - eI3) * Math.Sqrt(1.0 + mT3 * mT3) / blMid, _odeMMax);

                    double eT4 = eTr + subH * k3eT;
                    double mT4 = mTr + subH * k3mT;
                    double eI4 = eIm + subH * k3eI;
                    EvaluateTractorOdeRhs(eT4, mT4, out double k4eT, out double k4mT, out _);
                    double k4eI = SoftClamp((eT4 - eI4) * Math.Sqrt(1.0 + mT4 * mT4) / bl4, _odeMMax);

                    eTr += (subH / 6.0) * (k1eT + 2.0 * k2eT + 2.0 * k3eT + k4eT);
                    mTr += (subH / 6.0) * (k1mT + 2.0 * k2mT + 2.0 * k3mT + k4mT);
                    eIm += (subH / 6.0) * (k1eI + 2.0 * k2eI + 2.0 * k3eI + k4eI);
                }
            }
        }

        _tailOffset = _tableOffset[TablePoints - 1];
        _tailSlope = _tableSlope[TablePoints - 1];
        _tailLambda = Math.Clamp(_lambda, 0.05, 0.50);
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
        if (_useAnalyticExponential)
        {
            if (x <= 0.0)
            {
                double denom0 = Math.Pow(1.0 + _initSlope * _initSlope, 1.5);
                double curv0 = -(2.0 * _lambda * _initSlope + _lambda * _lambda * _initOffsetM) / denom0;
                return new PassLeadInSample(true, _initOffsetM, _initSlope, curv0);
            }

            double c1Exp = _initSlope + _lambda * _initOffsetM;
            double expVal = Math.Exp(-_lambda * x);
            double offExp = (_initOffsetM + c1Exp * x) * expVal;
            double slpExp = (_initSlope - _lambda * c1Exp * x) * expVal;
            double d2Exp = (-2.0 * _lambda * _initSlope - _lambda * _lambda * _initOffsetM + _lambda * _lambda * c1Exp * x) * expVal;
            double denomExp = Math.Pow(1.0 + slpExp * slpExp, 1.5);
            return new PassLeadInSample(true, offExp, slpExp, d2Exp / denomExp);
        }

        if (x <= 0.0)
        {
            return new PassLeadInSample(true, _tableOffset[0], _tableSlope[0], _tableCurv[0]);
        }

        if (x < TableMaxM)
        {
            double f = x / TableStepM;
            int i = Math.Min(TablePoints - 2, (int)f);
            double t = f - i;
            double t2 = t * t;
            double t3 = t2 * t;

            double e0 = _tableOffset[i];
            double m0 = _tableSlope[i];
            double e1 = _tableOffset[i + 1];
            double m1 = _tableSlope[i + 1];

            // Cubic Hermite interpolation guarantees exact derivative consistency d(offset)/dx == slope
            double h00 = 2.0 * t3 - 3.0 * t2 + 1.0;
            double h10 = t3 - 2.0 * t2 + t;
            double h01 = -2.0 * t3 + 3.0 * t2;
            double h11 = t3 - t2;
            double offset = h00 * e0 + h10 * TableStepM * m0 + h01 * e1 + h11 * TableStepM * m1;

            double dh00 = 6.0 * t2 - 6.0 * t;
            double dh10 = 3.0 * t2 - 4.0 * t + 1.0;
            double dh01 = -6.0 * t2 + 6.0 * t;
            double dh11 = 3.0 * t2 - 2.0 * t;
            double slope = (dh00 * e0 + dh10 * TableStepM * m0 + dh01 * e1 + dh11 * TableStepM * m1) / TableStepM;

            double curv = _tableCurv[i] + (_tableCurv[i + 1] - _tableCurv[i]) * t;
            return new PassLeadInSample(true, offset, slope, curv);
        }

        double u = x - TableMaxM;
        double c1 = _tailSlope + _tailLambda * _tailOffset;
        double expTerm = Math.Exp(-_tailLambda * u);
        double tailOff = (_tailOffset + c1 * u) * expTerm;
        double tailSlp = (_tailSlope - _tailLambda * c1 * u) * expTerm;
        double d2 = (-2.0 * _tailLambda * _tailSlope - _tailLambda * _tailLambda * _tailOffset + _tailLambda * _tailLambda * c1 * u) * expTerm;
        double denom = Math.Pow(1.0 + tailSlp * tailSlp, 1.5);
        double tailCurv = d2 / denom;

        return new PassLeadInSample(true, tailOff, tailSlp, tailCurv);
    }

    /// <summary>
    /// Advances the spatial lookup table origin forward when the actual implement is already on the
    /// same side of zero and closer to the line than the lead-in reference (e.g., on inside curves or
    /// steep approaches), preventing the controller from steering away from the target pass.
    /// Zero heap allocations.
    /// </summary>
    public void AdvanceToProgress(double wpStationM, double currentWpErrM)
    {
        if (_phase != PassAcquisitionPhase.Acquiring || _useAnalyticExponential)
        {
            return;
        }

        var cur = Evaluate(wpStationM);
        if (currentWpErrM * cur.OffsetM <= 0.0 || Math.Abs(currentWpErrM) >= Math.Abs(cur.OffsetM) - 0.05)
        {
            return;
        }

        double refSign = cur.OffsetM >= 0.0 ? 1.0 : -1.0;
        double targetAbs = Math.Abs(currentWpErrM);
        double xNow = Math.Max(0.0, wpStationM - _startStationM);
        int startIdx = Math.Clamp((int)(xNow / TableStepM), 0, TablePoints - 2);

        double xMatch = TableMaxM;
        for (int i = startIdx + 1; i < TablePoints; i++)
        {
            double offI = _tableOffset[i];
            if (offI * refSign <= 0.0 || Math.Abs(offI) <= targetAbs)
            {
                double offPrev = _tableOffset[i - 1];
                double signedPrev = offPrev * refSign;
                double signedCurr = offI * refSign;
                double denom = signedPrev - signedCurr;
                double frac = denom > 1e-9
                    ? Math.Clamp((signedPrev - targetAbs) / denom, 0.0, 1.0)
                    : 1.0;
                xMatch = (i - 1 + frac) * TableStepM;
                break;
            }
        }

        _startStationM = wpStationM - xMatch;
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

            double tailOffTol = _useAnalyticExponential ? 0.003 : 0.015;
            double tailSlpTol = _useAnalyticExponential ? 0.005 : 0.015;
            bool tailCutoff =
                Math.Abs(sample.OffsetM) <= tailOffTol &&
                Math.Abs(sample.Slope) <= tailSlpTol &&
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
