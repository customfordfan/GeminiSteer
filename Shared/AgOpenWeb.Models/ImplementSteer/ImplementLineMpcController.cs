// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Diagnostic and control output from a single <see cref="ImplementLineMpcController"/> solve cycle.
/// </summary>
public readonly record struct ImplementMpcSolveResult(
    bool IsValid,
    bool ShouldDisengageAutoSteer,
    string SafetyReason,
    double CommandedSteerAngleDeg,
    double CurrentWorkingPointErrorM,
    double CurrentTractorCrossTrackM,
    double PredictedWorkingPointError1sM,
    double PredictedTerminalWorkingPointErrorM,
    double MaxPredictedTractorOffsetM,
    double OffsetIntegratorBiasM,
    double PreviewCurvatureNowInvM,
    double PreviewMaxAbsCurvatureInvM,
    bool UsedTractorTrackSlopePreview,
    bool IsAtEndOfTrack,
    int SqpIterations,
    double CostValue,
    double SolveTimeMs,
    bool UsedTerrainMapPreview = false,
    double MapPreviewTrustWeight = 0.0,
    MapHealthStatus MapHealth = MapHealthStatus.Unavailable,
    PassAcquisitionPhase AcquisitionPhase = PassAcquisitionPhase.OnPass,
    double LeadInReferenceOffsetM = 0.0);

/// <summary>
/// Phase 5–6 ("MPC on lines" &amp; "Map preview &amp; healing") Nonlinear Move-Blocked Model Predictive Controller
/// for passive implements on straight AB lines and curved guidance paths across all 4 linkage types
/// (front-mounted, rear-mounted, trailing, and tow-between-tractor).
/// <para>
/// Plans smooth front-wheel steering commands several seconds ahead using upcoming path curvature preview,
/// 3D field elevation grid slopes ahead of the tractor and off-tracking trailing axles, recorded tractor
/// wheel-track ground slopes behind the tractor, actuator lag and rate limits, Phase 4 front-tire steering
/// slip (<c>eta</c>), and hillside rear/implement crabbing in under 2 ms per solve with zero heap allocations.
/// </para>
/// </summary>
public sealed class ImplementLineMpcController
{
    private const int KnotCount = 8;
    private const int SubSteps = 2;
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double FdEpsilonRad = 1.0e-4;

    private readonly KinematicChainConfig _config;
    private readonly ImplementMpcOptions _options;
    private readonly int _nSteps;

    private SlipCoefficients _activeTractorSlip;
    private SlipCoefficients _activeTankSlip;
    private SlipCoefficients _activeImplementSlip;
    private SparseGpSlipModel? _activeTractorGp;
    private SparseGpSlipModel? _activeImplementGp;

    // Move-blocking piecewise-linear basis mapping KnotCount -> HorizonSteps
    private readonly int[] _knotStepIndices;
    private readonly double[] _uBasis; // [_nSteps * KnotCount]

    // Warm-start state (zero allocations across cycles)
    private readonly double[] _zKnotsRad;
    private readonly double[] _prevOptimalURad;
    private double _prevStepDtSec;
    private double _prevCommandRad;
    private bool _hasWarmStart;
    private bool _hasPrevCommand;

    // Offset-free anti-windup disturbance observer & regional slope / lateral velocity trackers
    private double _offsetDisturbanceM;
    private double _prevWorkingErrorM;
    private bool _hasPrevWorkingError;
    private double _prevPreviewMaxAbsKappa;
    private double _prevTerminalCurvatureInvM;

    private double _prevTractorEyM;
    private double _filteredTractorLatVelMs;
    private double _observedTractorSlipDeltaRad;
    private int _tractorEySampleCount;

    private double _regionalDzDe;
    private double _regionalDzDn;
    private bool _hasRegionalSlope;

    // Pre-allocated SQP rollout & Jacobian workspace (zero heap allocations in Solve)
    private readonly double[] _uScheduleRad;
    private readonly double[] _candKnotsRad;
    private readonly double[] _pertKnotsRad;

    private readonly double[] _nomWpErr;
    private readonly double[] _nomWpE;
    private readonly double[] _nomWpN;
    private int _nomWpCount;
    private readonly double[] _nomTractorErr;
    private readonly double[] _nomHitchExcess;
    private readonly double[] _nomCurveFfRad;
    private readonly int[] _nomSegTractor;
    private readonly int[] _nomSegWp;
    private readonly double[] _nomCloseTE;
    private readonly double[] _nomCloseTN;
    private readonly double[] _nomSinPathT;
    private readonly double[] _nomCosPathT;
    private readonly double[] _nomKappaT;
    private readonly double[] _nomCloseWE;
    private readonly double[] _nomCloseWN;
    private readonly double[] _nomSinPathW;
    private readonly double[] _nomCosPathW;
    private readonly double[] _nomKappaW;
    private readonly double[] _nomRefOffsetW;
    private readonly double[] _nomRefSlopeW;
    private readonly double[] _nomRefOffsetT;
    private readonly double[] _nomRefSlopeT;
    private readonly double[] _nomTractorDzDe;
    private readonly double[] _nomTractorDzDn;
    private readonly double[] _nomTankDzDe;
    private readonly double[] _nomTankDzDn;
    private readonly double[] _nomImplDzDe;
    private readonly double[] _nomImplDzDn;
    private readonly double[] _nomTractorGpRes;
    private readonly double[] _nomImplGpRes;
    private readonly LiveMapCheckService _internalMapCheck;

    private readonly double[] _pertWpErr;
    private readonly double[] _pertTractorErr;
    private readonly double[] _pertHitchExcess;

    private readonly double[] _jWp;      // [_nSteps * KnotCount]
    private readonly double[] _jTractor; // [_nSteps * KnotCount]
    private readonly double[] _jHitch;   // [_nSteps * KnotCount]
    private readonly double[] _hessian;  // [KnotCount * KnotCount]
    private readonly double[] _gradient; // [KnotCount]
    private readonly double[] _lowerDelta;
    private readonly double[] _upperDelta;
    private readonly double[] _deltaZ;

    private readonly PassLeadInPlanner _leadInPlanner;
    private bool _leadInInitializedForSession;
    private bool _wasInLowSpeedStandby;
    private double _activeMaxArticulationDeg;
    private int _lastTractorSegHint = -1;
    private int _lastWorkingSegHint = -1;
    private Track.Track? _cachedTrackRef;
    private int _cachedTrackPointCount;
    private GuidanceLinePreview? _cachedPreview;

    public ImplementLineMpcController(
        KinematicChainConfig config,
        ImplementMpcOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _options = options ?? new ImplementMpcOptions();
        _nSteps = Math.Clamp(_options.HorizonSteps, 8, 32);

        _knotStepIndices = BuildKnotIndices(_nSteps);
        _uBasis = BuildLinearKnotBasis(_nSteps, _knotStepIndices);

        _zKnotsRad = new double[KnotCount];
        _prevOptimalURad = new double[_nSteps];
        _uScheduleRad = new double[_nSteps];
        _candKnotsRad = new double[KnotCount];
        _pertKnotsRad = new double[KnotCount];

        _nomWpErr = new double[_nSteps];
        _nomWpE = new double[_nSteps];
        _nomWpN = new double[_nSteps];
        _nomTractorErr = new double[_nSteps];
        _nomHitchExcess = new double[_nSteps];
        _nomCurveFfRad = new double[_nSteps];
        _nomSegTractor = new int[_nSteps];
        _nomSegWp = new int[_nSteps];
        _nomCloseTE = new double[_nSteps];
        _nomCloseTN = new double[_nSteps];
        _nomSinPathT = new double[_nSteps];
        _nomCosPathT = new double[_nSteps];
        _nomKappaT = new double[_nSteps];
        _nomCloseWE = new double[_nSteps];
        _nomCloseWN = new double[_nSteps];
        _nomSinPathW = new double[_nSteps];
        _nomCosPathW = new double[_nSteps];
        _nomKappaW = new double[_nSteps];
        _nomRefOffsetW = new double[_nSteps];
        _nomRefSlopeW = new double[_nSteps];
        _nomRefOffsetT = new double[_nSteps];
        _nomRefSlopeT = new double[_nSteps];
        _leadInPlanner = new PassLeadInPlanner(_config, _options.LeadInOptions);

        int totalSubSteps = _nSteps * SubSteps;
        _nomTractorDzDe = new double[totalSubSteps];
        _nomTractorDzDn = new double[totalSubSteps];
        _nomTankDzDe = new double[totalSubSteps];
        _nomTankDzDn = new double[totalSubSteps];
        _nomImplDzDe = new double[totalSubSteps];
        _nomImplDzDn = new double[totalSubSteps];
        _nomTractorGpRes = new double[_nSteps];
        _nomImplGpRes = new double[_nSteps];
        _internalMapCheck = new LiveMapCheckService(_options.InternalMapCheckOptions);

        _pertWpErr = new double[_nSteps];
        _pertTractorErr = new double[_nSteps];
        _pertHitchExcess = new double[_nSteps];

        _jWp = new double[_nSteps * KnotCount];
        _jTractor = new double[_nSteps * KnotCount];
        _jHitch = new double[_nSteps * KnotCount];
        _hessian = new double[KnotCount * KnotCount];
        _gradient = new double[KnotCount];
        _lowerDelta = new double[KnotCount];
        _upperDelta = new double[KnotCount];
        _deltaZ = new double[KnotCount];

        _activeTractorSlip = SlipCoefficients.FromParameters(_options.TractorSlipParams);
        _activeTankSlip = SlipCoefficients.FromParameters(_options.TankSlipParams);
        _activeImplementSlip = SlipCoefficients.FromParameters(_options.ImplementSlipParams);
        _activeMaxArticulationDeg = _options.MaxHitchArticulationDeg;

        Reset();
    }

    public KinematicChainConfig ChainConfig => _config;
    public ImplementMpcOptions Options => _options;
    public double OffsetIntegratorBiasM => _offsetDisturbanceM;
    public SlipCoefficients ActiveTractorSlip => _activeTractorSlip;
    public SlipCoefficients ActiveTankSlip => _activeTankSlip;
    public SlipCoefficients ActiveImplementSlip => _activeImplementSlip;
    public PassAcquisitionPhase AcquisitionPhase => _leadInPlanner.Phase;
    public PassLeadInPlanner LeadInPlanner => _leadInPlanner;
    public int LastTractorSegmentHint => _lastTractorSegHint;

    /// <summary>
    /// Resets warm-start state and initializes an implement-aware lead-in reference trajectory onto
    /// <paramref name="path"/> from the current rig pose. Returns <see langword="true"/> when lead-in
    /// acquisition activates (off-line, angled, or articulated), or <see langword="false"/> if already on-pass.
    /// </summary>
    public bool BeginPassAcquisition(
        ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview path,
        double? maxArticulationDeg = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        Reset();
        path.AcquireDirectionFromHeading(
            snapshot.TractorAxleE,
            snapshot.TractorAxleN,
            snapshot.TractorHeadingRad);

        var tractorProj0 = path.Project(snapshot.TractorAxleE, snapshot.TractorAxleN, hintSegmentIndex: -1);
        var wpProj0 = path.Project(snapshot.WorkingPointE, snapshot.WorkingPointN, hintSegmentIndex: -1);
        _lastTractorSegHint = tractorProj0.SegmentIndex;
        _lastWorkingSegHint = wpProj0.SegmentIndex;

        _activeMaxArticulationDeg = maxArticulationDeg ?? _options.MaxHitchArticulationDeg;
        bool activated = _leadInPlanner.BeginAcquisition(
            in snapshot,
            tractorProj0,
            wpProj0,
            _activeMaxArticulationDeg);
        _leadInInitializedForSession = true;
        return activated;
    }

    /// <summary>
    /// Resets warm-start state and initializes monotonic heading-aware turn tracking along
    /// <paramref name="turnPath"/> without activating <see cref="PassLeadInPlanner"/>.
    /// </summary>
    public void BeginTurnTracking(
        ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview turnPath)
    {
        ArgumentNullException.ThrowIfNull(turnPath);
        Reset();
        turnPath.SetTravelDirection(forward: true, lockDirection: true);
        _lastTractorSegHint = turnPath.ProjectHeadingAware(
            snapshot.TractorAxleE,
            snapshot.TractorAxleN,
            snapshot.TractorHeadingRad).SegmentIndex;
        _lastWorkingSegHint = turnPath.ProjectHeadingAware(
            snapshot.WorkingPointE,
            snapshot.WorkingPointN,
            snapshot.WorkingPointHeadingRad).SegmentIndex;
        _leadInInitializedForSession = true;
    }

    /// <summary>
    /// Resets warm-start state and initializes monotonic heading-aware lead-in acquisition along a
    /// recorded route (with optional stitched Dubins approach).
    /// </summary>
    public bool BeginRecordedRouteAcquisition(
        ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview routePreview,
        int seedSegmentIndex = 0,
        double? maxArticulationDeg = null)
    {
        ArgumentNullException.ThrowIfNull(routePreview);
        Reset();
        routePreview.SetTravelDirection(forward: true, lockDirection: true);

        int maxSeg = Math.Max(0, routePreview.SegmentCount - 1);
        int clampedSeed = Math.Clamp(seedSegmentIndex, 0, maxSeg);

        var tractorProj0 = routePreview.ProjectMonotonicByDistance(
            snapshot.TractorAxleE,
            snapshot.TractorAxleN,
            clampedSeed,
            backMeters: 15.0,
            forwardMeters: 40.0,
            referenceHeadingRad: snapshot.TractorHeadingRad,
            maxHeadingDiffRad: 1.55);

        double dxSeed = snapshot.TractorAxleE - tractorProj0.ClosestEasting;
        double dySeed = snapshot.TractorAxleN - tractorProj0.ClosestNorthing;
        if (Math.Abs(tractorProj0.SignedCrossTrackM) > 12.0 || (dxSeed * dxSeed + dySeed * dySeed) > 144.0)
        {
            tractorProj0 = routePreview.ProjectHeadingAware(
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                snapshot.TractorHeadingRad,
                maxHeadingDiffRad: 1.55);
        }

        double rigTrailM = _config.LinkageType switch
        {
            ImplementLinkageType.Trailing =>
                _config.TractorHitchLength + _config.ImplementHitchLength + Math.Abs(_config.ToolToPivot),
            ImplementLinkageType.TowBetweenTractor =>
                _config.TractorHitchLength + _config.TankHitchLength + _config.TankRearHitch +
                _config.ImplementHitchLength + Math.Abs(_config.ToolToPivot),
            ImplementLinkageType.RearMounted =>
                _config.TractorHitchLength,
            _ => 0.0
        };

        var wpProj0 = routePreview.ProjectMonotonicByDistance(
            snapshot.WorkingPointE,
            snapshot.WorkingPointN,
            tractorProj0.SegmentIndex,
            backMeters: Math.Max(8.0, rigTrailM + 8.0),
            forwardMeters: Math.Max(6.0, _config.FrontHitchLength + 6.0),
            referenceHeadingRad: snapshot.WorkingPointHeadingRad,
            maxHeadingDiffRad: 1.55);

        _lastTractorSegHint = tractorProj0.SegmentIndex;
        _lastWorkingSegHint = wpProj0.SegmentIndex;

        _activeMaxArticulationDeg = maxArticulationDeg ?? _options.MaxHitchArticulationDeg;
        bool activated = _leadInPlanner.BeginAcquisition(
            in snapshot,
            tractorProj0,
            wpProj0,
            _activeMaxArticulationDeg);
        _leadInInitializedForSession = true;
        return activated;
    }

    /// <summary>
    /// Re-anchors cached path segment hints and active lead-in station origin when a sliding-window
    /// contour path is rebuilt along the same pass, preserving MPC warm-start, disturbance observer,
    /// and lead-in continuity. Zero heap allocations.
    /// </summary>
    public void RebaseSlidingPath(
        in ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview previousPath,
        GuidanceLinePreview newPath)
    {
        ArgumentNullException.ThrowIfNull(previousPath);
        ArgumentNullException.ThrowIfNull(newPath);

        if (_leadInPlanner.IsAcquiring)
        {
            double oldS = previousPath.Project(
                snapshot.WorkingPointE,
                snapshot.WorkingPointN,
                _lastWorkingSegHint).StationM;
            double newS = newPath.Project(
                snapshot.WorkingPointE,
                snapshot.WorkingPointN,
                hintSegmentIndex: -1).StationM;
            _leadInPlanner.ShiftStationOrigin(newS - oldS);
        }

        _lastTractorSegHint = -1;
        _lastWorkingSegHint = -1;
    }

    public void SetActiveSlipCoefficients(
        in SlipCoefficients tractorSlip,
        in SlipCoefficients implementSlip,
        SlipCoefficients? tankSlip = null,
        SparseGpSlipModel? tractorGp = null,
        SparseGpSlipModel? implementGp = null)
    {
        _activeTractorSlip = tractorSlip;
        _activeImplementSlip = implementSlip;
        if (tankSlip.HasValue)
        {
            _activeTankSlip = tankSlip.Value;
        }
        _activeTractorGp = tractorGp;
        _activeImplementGp = implementGp;
    }

    public void ResetLearnedModel()
    {
        _activeTractorSlip = SlipCoefficients.FromParameters(_options.TractorSlipParams);
        _activeTankSlip = SlipCoefficients.FromParameters(_options.TankSlipParams);
        _activeImplementSlip = SlipCoefficients.FromParameters(_options.ImplementSlipParams);
        _activeTractorGp = null;
        _activeImplementGp = null;
    }

    /// <summary>
    /// Resets warm-start steering schedules, segment search hints, and offset-free disturbance state.
    /// </summary>
    public void Reset()
    {
        Array.Clear(_zKnotsRad, 0, _zKnotsRad.Length);
        Array.Clear(_prevOptimalURad, 0, _prevOptimalURad.Length);
        _prevStepDtSec = 0.18;
        _prevCommandRad = 0.0;
        _hasWarmStart = false;
        _hasPrevCommand = false;
        _nomWpCount = 0;

        _offsetDisturbanceM = 0.0;
        _prevWorkingErrorM = 0.0;
        _hasPrevWorkingError = false;
        _prevPreviewMaxAbsKappa = 0.0;
        _prevTerminalCurvatureInvM = 0.0;

        _prevTractorEyM = 0.0;
        _filteredTractorLatVelMs = 0.0;
        _observedTractorSlipDeltaRad = 0.0;
        _tractorEySampleCount = 0;

        _regionalDzDe = 0.0;
        _regionalDzDn = 0.0;
        _hasRegionalSlope = false;
        _internalMapCheck.Reset();
        _leadInPlanner.Reset();
        _leadInInitializedForSession = false;
        _wasInLowSpeedStandby = false;

        _lastTractorSegHint = -1;
        _lastWorkingSegHint = -1;
    }

    /// <summary>
    /// Convenience overload solving directly against an AgOpenWeb <see cref="Track.Track"/>,
    /// caching the arc-length preview structure across consecutive cycles.
    /// </summary>
    public ImplementMpcSolveResult Solve(
        ImplementEstimatorSnapshot snapshot,
        Track.Track track,
        double dtCycleSec,
        ITractorTrackMemory? trackMemory = null,
        ITerrainSurface? terrainMap = null,
        LiveMapCheckResult? mapCheckResult = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (!ReferenceEquals(_cachedTrackRef, track) ||
            _cachedPreview is null ||
            _cachedTrackPointCount != track.Points.Count)
        {
            _cachedPreview = GuidanceLinePreview.FromTrack(track);
            _cachedTrackRef = track;
            _cachedTrackPointCount = track.Points.Count;
            _lastTractorSegHint = -1;
            _lastWorkingSegHint = -1;
        }

        return Solve(
            snapshot,
            _cachedPreview,
            dtCycleSec,
            trackMemory,
            terrainMap,
            mapCheckResult);
    }

    /// <summary>
    /// Computes the optimal front-wheel steering command for the current guidance cycle.
    /// </summary>
    public ImplementMpcSolveResult Solve(
        ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview path,
        double dtCycleSec,
        ITractorTrackMemory? trackMemory = null,
        ITerrainSurface? terrainMap = null,
        LiveMapCheckResult? mapCheckResult = null,
        bool isTurnPath = false,
        bool useMonotonicProjection = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        long startTicks = Stopwatch.GetTimestamp();

        // Hard safety rule: never mask estimator/sensor faults and NEVER fall back to plain line guidance
        if (!snapshot.IsValid || snapshot.ShouldDisengageAutoSteer)
        {
            Reset();
            return new ImplementMpcSolveResult(
                IsValid: false,
                ShouldDisengageAutoSteer: true,
                SafetyReason: string.IsNullOrEmpty(snapshot.SafetyReason)
                    ? "Estimator state invalid — disengaging AutoSteer"
                    : snapshot.SafetyReason,
                CommandedSteerAngleDeg: 0.0,
                CurrentWorkingPointErrorM: 0.0,
                CurrentTractorCrossTrackM: 0.0,
                PredictedWorkingPointError1sM: 0.0,
                PredictedTerminalWorkingPointErrorM: 0.0,
                MaxPredictedTractorOffsetM: 0.0,
                OffsetIntegratorBiasM: 0.0,
                PreviewCurvatureNowInvM: 0.0,
                PreviewMaxAbsCurvatureInvM: 0.0,
                UsedTractorTrackSlopePreview: false,
                IsAtEndOfTrack: false,
                SqpIterations: 0,
                CostValue: 0.0,
                SolveTimeMs: ElapsedMillisecondsSince(startTicks));
        }

        PathProjectionResult tractorProj0;
        PathProjectionResult wpProj0;
        if (isTurnPath)
        {
            if (!path.IsDirectionLocked)
            {
                path.SetTravelDirection(forward: true, lockDirection: true);
            }
            tractorProj0 = path.ProjectMonotonic(
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                _lastTractorSegHint,
                backWindowSegments: 2,
                forwardWindowSegments: 14,
                referenceHeadingRad: snapshot.TractorHeadingRad);
            wpProj0 = path.ProjectMonotonic(
                snapshot.WorkingPointE,
                snapshot.WorkingPointN,
                _lastWorkingSegHint,
                backWindowSegments: 2,
                forwardWindowSegments: 14,
                referenceHeadingRad: snapshot.WorkingPointHeadingRad);
        }
        else if (useMonotonicProjection)
        {
            if (!path.IsDirectionLocked)
            {
                path.SetTravelDirection(forward: true, lockDirection: true);
            }
            tractorProj0 = path.ProjectMonotonicByDistance(
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                _lastTractorSegHint,
                backMeters: 2.5,
                forwardMeters: 12.0,
                referenceHeadingRad: snapshot.TractorHeadingRad);
            wpProj0 = path.ProjectMonotonicByDistance(
                snapshot.WorkingPointE,
                snapshot.WorkingPointN,
                _lastWorkingSegHint,
                backMeters: 2.5,
                forwardMeters: 12.0,
                referenceHeadingRad: snapshot.WorkingPointHeadingRad);
        }
        else
        {
            path.AcquireDirectionFromHeading(
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                snapshot.TractorHeadingRad);
            tractorProj0 = path.Project(snapshot.TractorAxleE, snapshot.TractorAxleN, _lastTractorSegHint);
            wpProj0 = path.Project(snapshot.WorkingPointE, snapshot.WorkingPointN, _lastWorkingSegHint);
        }

        _lastTractorSegHint = tractorProj0.SegmentIndex;
        _lastWorkingSegHint = wpProj0.SegmentIndex;

        double currentWpErrM = wpProj0.SignedCrossTrackM;
        double currentTractorErrM = tractorProj0.SignedCrossTrackM;

        if (!isTurnPath && !_hasWarmStart && !_leadInInitializedForSession)
        {
            _leadInPlanner.BeginAcquisition(in snapshot, tractorProj0, wpProj0, _options.MaxHitchArticulationDeg);
            _leadInInitializedForSession = true;
        }

        if (snapshot.GroundSpeedMs < _options.MinOperatingSpeedMs)
        {
            var holdLeadIn = isTurnPath
                ? new PassLeadInSample(false, 0.0, 0.0, 0.0)
                : _leadInPlanner.Evaluate(wpProj0.StationM);
            double holdDeg = Math.Clamp(
                snapshot.EstimatedWheelAngleDeg,
                -_config.MaxSteerAngleDeg,
                _config.MaxSteerAngleDeg);
            _hasWarmStart = false;
            _hasPrevWorkingError = false;
            _tractorEySampleCount = 0;
            _filteredTractorLatVelMs = 0.0;
            _observedTractorSlipDeltaRad = 0.0;
            _prevCommandRad = holdDeg * DegToRad;
            _hasPrevCommand = true;
            double standbyDt = Math.Clamp(dtCycleSec > 1e-4 ? dtCycleSec : 0.10, 0.005, 0.50);
            _offsetDisturbanceM *= Math.Exp(-0.5 * standbyDt);
            _wasInLowSpeedStandby = true;
            return new ImplementMpcSolveResult(
                IsValid: true,
                ShouldDisengageAutoSteer: false,
                SafetyReason: "Standby below minimum speed",
                CommandedSteerAngleDeg: holdDeg,
                CurrentWorkingPointErrorM: currentWpErrM,
                CurrentTractorCrossTrackM: currentTractorErrM,
                PredictedWorkingPointError1sM: currentWpErrM - holdLeadIn.OffsetM,
                PredictedTerminalWorkingPointErrorM: currentWpErrM - holdLeadIn.OffsetM,
                MaxPredictedTractorOffsetM: Math.Abs(currentTractorErrM),
                OffsetIntegratorBiasM: _offsetDisturbanceM,
                PreviewCurvatureNowInvM: tractorProj0.CurvatureInvM,
                PreviewMaxAbsCurvatureInvM: Math.Abs(tractorProj0.CurvatureInvM),
                UsedTractorTrackSlopePreview: false,
                IsAtEndOfTrack: tractorProj0.IsPastOpenEnd,
                SqpIterations: 0,
                CostValue: 0.0,
                SolveTimeMs: ElapsedMillisecondsSince(startTicks),
                AcquisitionPhase: holdLeadIn.IsAcquiring ? PassAcquisitionPhase.Acquiring : PassAcquisitionPhase.OnPass,
                LeadInReferenceOffsetM: holdLeadIn.OffsetM);
        }

        if (_wasInLowSpeedStandby)
        {
            _wasInLowSpeedStandby = false;
            if (!isTurnPath)
            {
                _leadInPlanner.BeginAcquisition(in snapshot, tractorProj0, wpProj0, _activeMaxArticulationDeg);
                _leadInInitializedForSession = true;
            }
        }

        double dtCycle = Math.Clamp(dtCycleSec > 1e-4 ? dtCycleSec : 0.10, 0.005, 0.50);

        PassLeadInSample leadInNow;
        PassLeadInSample leadInT0;
        if (isTurnPath)
        {
            leadInNow = new PassLeadInSample(false, 0.0, 0.0, 0.0);
            leadInT0 = new PassLeadInSample(false, 0.0, 0.0, 0.0);
        }
        else
        {
            if (_leadInPlanner.IsAcquiring)
            {
                _leadInPlanner.AdvanceToProgress(wpProj0.StationM, currentWpErrM);
            }
            double tractorHeadingErrRad = ImplementJointGeometry.WrapPi(snapshot.TractorHeadingRad - tractorProj0.PathHeadingRad);
            double implHeadingErrRad = ImplementJointGeometry.WrapPi(snapshot.WorkingPointHeadingRad - wpProj0.PathHeadingRad);
            leadInNow = _leadInPlanner.UpdateCompletion(
                wpProj0.StationM,
                currentWpErrM,
                tractorHeadingErrRad,
                implHeadingErrRad);
            leadInT0 = _leadInPlanner.Evaluate(tractorProj0.StationM);
        }
        double currentWpTrackErrM = currentWpErrM - leadInNow.OffsetM;

        // Track measured tractor cross-track velocity (captures unmodeled initial sand crabbing before EKF settles)
        UpdateTractorLateralVelocity(currentTractorErrM, snapshot, tractorProj0, dtCycle, isTurnPath);

        // Update anti-windup offset-free disturbance observer (bleed on curvature transitions; gentler gain on steady curves)
        bool holdIntegrator = leadInNow.IsAcquiring || isTurnPath || (useMonotonicProjection && Math.Abs(tractorProj0.CurvatureInvM) > 0.05);
        bool onCurve = Math.Abs(tractorProj0.CurvatureInvM) > 0.01 || (_hasWarmStart && _prevPreviewMaxAbsKappa > 0.015);
        bool implementUnwinding = _config.LinkageType == ImplementLinkageType.Trailing &&
                                  Math.Abs(tractorProj0.CurvatureInvM) < 0.02 &&
                                  (Math.Abs(wpProj0.CurvatureInvM) > 0.015 || Math.Abs(snapshot.HitchJointAngleDeg) > 4.0);
        bool curvatureTransition = (_hasWarmStart && Math.Abs(tractorProj0.CurvatureInvM - _prevTerminalCurvatureInvM) > 0.012) ||
                                   implementUnwinding;
        UpdateOffsetFreeIntegrator(currentWpErrM, dtCycle, snapshot.GroundSpeedMs, holdIntegrator, onCurve, curvatureTransition);

        // Select physical horizon step size based on speed and kinematic chain trailing length
        double horizonSec = ComputeAdaptiveHorizonSec(snapshot.GroundSpeedMs, isTurnPath);
        double stepDt = horizonSec / _nSteps;

        double eta = Math.Clamp(snapshot.SteeringEfficiencyEta, 0.25, 1.35);
        double rawMaxSteerDeg = Math.Max(2.0, _config.MaxSteerAngleDeg);
        // Prevent plowing past peak Pacejka front-tire lateral grip on guidance lines (U-turns keep full lock)
        double capDeg;
        if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
        {
            capDeg = eta < 0.85 ? 22.5 : 24.5;
        }
        else
        {
            double gripFrac = Math.Clamp((eta - 0.50) / (0.72 - 0.50), 0.0, 1.0);
            capDeg = 22.5 + 7.5 * gripFrac; // 22.5 deg at eta<=0.50 -> 30.0 deg at eta>=0.72
        }
        double maxSteerDegForMode = isTurnPath
            ? rawMaxSteerDeg
            : Math.Min(rawMaxSteerDeg, capDeg);
        double maxSteerRad = maxSteerDegForMode * DegToRad;
        double wheelbase = Math.Max(0.20, _config.Wheelbase);
        bool suppressTrailingLeadInFf = _config.LinkageType == ImplementLinkageType.Trailing && leadInNow.IsAcquiring;
        double effKappaNow = suppressTrailingLeadInFf
            ? tractorProj0.CurvatureInvM
            : tractorProj0.CurvatureInvM + leadInT0.CurvatureInvM;
        double ffNowRad = Math.Clamp(
            Math.Atan((wheelbase * effKappaNow) / eta),
            -maxSteerRad,
            maxSteerRad);

        // Initialize or time-shift warm-start knot vector
        InitializeOrShiftWarmStart(snapshot, stepDt, dtCycle, ffNowRad, maxSteerRad);

        // Compute live world terrain gradients and maintain spatially smoothed regional hill slope
        var (tractorDzDe0, tractorDzDn0) = GroundSlope.ToWorldGradient(
            snapshot.TractorHeadingRad,
            snapshot.TractorRollRad,
            snapshot.TractorPitchRad);

        var (implDzDe0, implDzDn0) = GroundSlope.ToWorldGradient(
            snapshot.ImplementHeadingRad,
            snapshot.ImplementRollRad,
            snapshot.ImplementPitchRad);

        UpdateRegionalHillGradient(tractorDzDe0, tractorDzDn0, snapshot.GroundSpeedMs * dtCycle);

        // Phase 6: Evaluate live map health (or accept caller's evaluation) and build zero-allocation 3D slope preview context
        MapHealthStatus activeMapHealth = MapHealthStatus.Unavailable;
        MapPreviewCycleContext mapPreviewCtx;
        if (terrainMap is not null)
        {
            LiveMapCheckResult mapCheck = mapCheckResult ?? _internalMapCheck.Evaluate(
                terrainMap,
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                snapshot.TractorHeadingRad,
                snapshot.TractorRollRad,
                snapshot.TractorPitchRad);
            activeMapHealth = mapCheck.Status;
            mapPreviewCtx = MapSlopePreview.CreateCycleContext(
                terrainMap,
                in mapCheck,
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                snapshot.TractorHeadingRad,
                tractorDzDe0,
                tractorDzDn0,
                _regionalDzDe,
                _regionalDzDn,
                _options.MapPreviewOptions);
        }
        else
        {
            mapPreviewCtx = new MapPreviewCycleContext(
                EffectiveMapTrust: 0.0,
                AnchorDeltaGe: 0.0,
                AnchorDeltaGn: 0.0,
                snapshot.TractorAxleE,
                snapshot.TractorAxleN,
                Math.Sin(snapshot.TractorHeadingRad),
                Math.Cos(snapshot.TractorHeadingRad),
                tractorDzDe0,
                tractorDzDn0,
                _regionalDzDe,
                _regionalDzDn);
        }

        int baseIters = _hasWarmStart
            ? Math.Clamp(_options.WarmSqpIterations, 1, 4)
            : Math.Clamp(_options.ColdSqpIterations, 1, 5);
        int maxAllowedIters = _hasWarmStart
            ? Math.Max(baseIters, 2)
            : ((leadInNow.IsAcquiring || isTurnPath) ? Math.Max(baseIters, 3) : baseIters);
        if ((isTurnPath || leadInNow.IsAcquiring || curvatureTransition || (_hasWarmStart && _prevPreviewMaxAbsKappa > 0.012)) && baseIters < 2)
        {
            baseIters = 2;
        }

        bool usedTrackPreview = false;
        bool usedMapPreview = false;
        double currentMeritCost = 0.0;
        double previewMaxAbsKappa = Math.Abs(tractorProj0.CurvatureInvM);
        double curveKappaForBlend = Math.Max(
            previewMaxAbsKappa,
            _hasWarmStart ? _prevPreviewMaxAbsKappa : 0.0);
        double acqCurveGate = leadInNow.IsAcquiring
            ? Math.Clamp((0.50 - Math.Abs(leadInNow.OffsetM)) / 0.35, 0.0, 1.0)
            : 1.0;
        double tightCurveBlend = (!isTurnPath
            && _config.LinkageType != ImplementLinkageType.TowBetweenTractor)
            ? acqCurveGate * Math.Clamp((curveKappaForBlend - 0.028) / (0.055 - 0.028), 0.0, 1.0)
            : 0.0;
        int executedIters = 0;
        bool finalTrajectoryValid = false;

        for (int iter = 0; iter < maxAllowedIters; iter++)
        {
            executedIters++;
            ExpandKnotsToSchedule(_zKnotsRad, _uScheduleRad);

            // 1. Nominal nonlinear rollout (queries path, 3D field map & tractor-track memory and caches smooth sensitivities)
            RolloutTrajectory(
                snapshot,
                path,
                trackMemory,
                terrainMap,
                in mapPreviewCtx,
                _uScheduleRad,
                stepDt,
                dtCycle,
                eta,
                tractorDzDe0,
                tractorDzDn0,
                implDzDe0,
                implDzDn0,
                isNominal: true,
                isTurnPath,
                useMonotonicProjection,
                tightCurveBlend,
                _nomWpErr,
                _nomTractorErr,
                _nomHitchExcess,
                out bool iterUsedTrack,
                out bool iterUsedMap,
                out double iterMaxKappa);

            if (iterUsedTrack) usedTrackPreview = true;
            if (iterUsedMap) usedMapPreview = true;
            if (iterMaxKappa > previewMaxAbsKappa) previewMaxAbsKappa = iterMaxKappa;

            currentMeritCost = EvaluateNonlinearMeritCost(
                _uScheduleRad,
                _nomWpErr,
                _nomTractorErr,
                _nomHitchExcess,
                currentWpTrackErrM,
                stepDt,
                dtCycle,
                isTurnPath,
                tightCurveBlend);

            // 2. Sensitivity Jacobian rollouts across M move-blocked knots
            for (int j = 0; j < KnotCount; j++)
            {
                Array.Copy(_zKnotsRad, _pertKnotsRad, KnotCount);
                double stepEps = (_zKnotsRad[j] + FdEpsilonRad <= maxSteerRad) ? FdEpsilonRad : -FdEpsilonRad;
                _pertKnotsRad[j] += stepEps;
                double invEps = 1.0 / stepEps;

                ExpandKnotsToSchedule(_pertKnotsRad, _uScheduleRad);

                RolloutTrajectory(
                    snapshot,
                    path,
                    trackMemory: null, // uses nominal cached world gradients for C-infinity smooth derivatives
                    terrainMap: null,
                    in mapPreviewCtx,
                    _uScheduleRad,
                    stepDt,
                    dtCycle,
                    eta,
                    tractorDzDe0,
                    tractorDzDn0,
                    implDzDe0,
                    implDzDn0,
                    isNominal: false,
                    isTurnPath,
                    useMonotonicProjection,
                    tightCurveBlend,
                    _pertWpErr,
                    _pertTractorErr,
                    _pertHitchExcess,
                    out _,
                    out _,
                    out _);

                for (int k = 0; k < _nSteps; k++)
                {
                    int idx = k * KnotCount + j;
                    _jWp[idx] = (_pertWpErr[k] - _nomWpErr[k]) * invEps;
                    _jTractor[idx] = (_pertTractorErr[k] - _nomTractorErr[k]) * invEps;
                    _jHitch[idx] = (_pertHitchExcess[k] - _nomHitchExcess[k]) * invEps;
                }
            }

            // Restore nominal control schedule for Hessian assembly
            ExpandKnotsToSchedule(_zKnotsRad, _uScheduleRad);

            // 3. Assemble Gauss-Newton Hessian and gradient
            AssembleGaussNewtonSystem(currentWpTrackErrM, snapshot.GroundSpeedMs, stepDt, dtCycle, isTurnPath, tightCurveBlend);

            // 4. Box bounds on deltaZ (max steering angle + physical command slew rate)
            bool hasCommandAnchor = _hasWarmStart || _hasPrevCommand;
            double anchorRad = hasCommandAnchor
                ? _prevCommandRad
                : Math.Clamp(snapshot.EstimatedWheelAngleDeg * DegToRad, -maxSteerRad, maxSteerRad);
            double effRateDegS = snapshot.SteeringSlip.EffectiveSteerRateDegS > 5.0
                ? snapshot.SteeringSlip.EffectiveSteerRateDegS
                : _config.SteerRateLimitDegS;
            double maxImmediateDelta = hasCommandAnchor
                ? (0.85 * effRateDegS * DegToRad) * Math.Max(0.015, dtCycle)
                : Math.Min(6.0 * DegToRad, effRateDegS * DegToRad * Math.Max(0.05, dtCycle));

            for (int j = 0; j < KnotCount; j++)
            {
                double lo = -maxSteerRad - _zKnotsRad[j];
                double hi = maxSteerRad - _zKnotsRad[j];
                if (j == 0)
                {
                    lo = Math.Max(lo, (anchorRad - maxImmediateDelta) - _zKnotsRad[0]);
                    hi = Math.Min(hi, (anchorRad + maxImmediateDelta) - _zKnotsRad[0]);
                }
                _lowerDelta[j] = Math.Min(lo, hi);
                _upperDelta[j] = Math.Max(lo, hi);
            }

            // 5. Solve strictly convex box-constrained QP (tractor is free to step uphill/outside curves as physics requires)
            Array.Clear(_deltaZ, 0, KnotCount);
            SmallDenseQpSolver.SolveBoxConstrained(
                KnotCount,
                _hessian,
                _gradient,
                _lowerDelta,
                _upperDelta,
                _deltaZ);

            // 6. Merit-function check (1.0 full Gauss-Newton step, fallback 0.5 on steep nonlinearity)
            double stepNorm = 0.0;
            for (int j = 0; j < KnotCount; j++)
            {
                double d = Math.Abs(_deltaZ[j]);
                if (d > stepNorm) stepNorm = d;
                _candKnotsRad[j] = Math.Clamp(_zKnotsRad[j] + _deltaZ[j], -maxSteerRad, maxSteerRad);
            }

            if (stepNorm < 2e-5)
            {
                Array.Copy(_candKnotsRad, _zKnotsRad, KnotCount);
                finalTrajectoryValid = true;
                break;
            }

            ExpandKnotsToSchedule(_candKnotsRad, _uScheduleRad);
            RolloutTrajectory(
                snapshot,
                path,
                trackMemory: null,
                terrainMap: null,
                in mapPreviewCtx,
                _uScheduleRad,
                stepDt,
                dtCycle,
                eta,
                tractorDzDe0,
                tractorDzDn0,
                implDzDe0,
                implDzDn0,
                isNominal: false,
                isTurnPath,
                useMonotonicProjection,
                tightCurveBlend,
                _pertWpErr,
                _pertTractorErr,
                _pertHitchExcess,
                out _,
                out _,
                out _);

            double candMerit = EvaluateNonlinearMeritCost(
                _uScheduleRad,
                _pertWpErr,
                _pertTractorErr,
                _pertHitchExcess,
                currentWpTrackErrM,
                stepDt,
                dtCycle,
                isTurnPath,
                tightCurveBlend);

            if (candMerit <= currentMeritCost + 1e-4)
            {
                Array.Copy(_candKnotsRad, _zKnotsRad, KnotCount);
                Array.Copy(_pertWpErr, _nomWpErr, _nSteps);
                Array.Copy(_pertTractorErr, _nomTractorErr, _nSteps);
                currentMeritCost = candMerit;
                finalTrajectoryValid = true;
            }
            else
            {
                for (int j = 0; j < KnotCount; j++)
                {
                    _zKnotsRad[j] = Math.Clamp(_zKnotsRad[j] + 0.5 * _deltaZ[j], -maxSteerRad, maxSteerRad);
                }
                finalTrajectoryValid = false;
            }

            // On warm-started cycles, stop after baseIters unless a sharp nonlinear transient requires a second polish
            if (iter + 1 >= baseIters && stepNorm <= 0.045)
            {
                break;
            }
        }

        // Save optimal schedule for next cycle warm-start
        ExpandKnotsToSchedule(_zKnotsRad, _prevOptimalURad);
        _prevStepDtSec = stepDt;

        if (!finalTrajectoryValid)
        {
            RolloutTrajectory(
                snapshot,
                path,
                trackMemory: null,
                terrainMap: null,
                in mapPreviewCtx,
                _prevOptimalURad,
                stepDt,
                dtCycle,
                eta,
                tractorDzDe0,
                tractorDzDn0,
                implDzDe0,
                implDzDn0,
                isNominal: false,
                isTurnPath,
                useMonotonicProjection,
                tightCurveBlend,
                _nomWpErr,
                _nomTractorErr,
                _nomHitchExcess,
                out _,
                out _,
                out _);
        }

        double finalCmdRad = Math.Clamp(_zKnotsRad[0], -maxSteerRad, maxSteerRad);
        _prevCommandRad = finalCmdRad;
        _prevPreviewMaxAbsKappa = previewMaxAbsKappa;
        _prevTerminalCurvatureInvM = _nomKappaT[_nSteps - 1];
        _hasWarmStart = true;
        _hasPrevCommand = true;

        int idx1s = Math.Clamp((int)Math.Round(1.0 / stepDt) - 1, 0, _nSteps - 1);
        double predErr1sM = _nomWpErr[idx1s];
        double predTermErrM = _nomWpErr[_nSteps - 1];

        double maxPredTractorAbs = Math.Abs(currentTractorErrM);
        for (int k = 0; k < _nSteps; k++)
        {
            double absT = Math.Abs(_nomTractorErr[k]);
            if (absT > maxPredTractorAbs) maxPredTractorAbs = absT;
        }

        double cmdDeg = Math.Clamp(finalCmdRad * RadToDeg, -_config.MaxSteerAngleDeg, _config.MaxSteerAngleDeg);
        double solveMs = ElapsedMillisecondsSince(startTicks);

        return new ImplementMpcSolveResult(
            IsValid: true,
            ShouldDisengageAutoSteer: false,
            SafetyReason: "Active",
            CommandedSteerAngleDeg: cmdDeg,
            CurrentWorkingPointErrorM: currentWpErrM,
            CurrentTractorCrossTrackM: currentTractorErrM,
            PredictedWorkingPointError1sM: predErr1sM,
            PredictedTerminalWorkingPointErrorM: predTermErrM,
            MaxPredictedTractorOffsetM: maxPredTractorAbs,
            OffsetIntegratorBiasM: _offsetDisturbanceM,
            PreviewCurvatureNowInvM: tractorProj0.CurvatureInvM,
            PreviewMaxAbsCurvatureInvM: previewMaxAbsKappa,
            UsedTractorTrackSlopePreview: usedTrackPreview,
            IsAtEndOfTrack: tractorProj0.IsPastOpenEnd,
            SqpIterations: executedIters,
            CostValue: currentMeritCost,
            SolveTimeMs: solveMs,
            UsedTerrainMapPreview: usedMapPreview,
            MapPreviewTrustWeight: mapPreviewCtx.EffectiveMapTrust,
            MapHealth: activeMapHealth,
            AcquisitionPhase: leadInNow.IsAcquiring ? PassAcquisitionPhase.Acquiring : PassAcquisitionPhase.OnPass,
            LeadInReferenceOffsetM: leadInNow.OffsetM);
    }

    private double ComputeAdaptiveHorizonSec(double speedMs, bool isTurnPath)
    {
        double v = Math.Max(0.8, speedMs);
        double minH = Math.Max(1.6, _options.MinHorizonSec);
        double maxH = Math.Max(minH + 0.5, _options.MaxHorizonSec);

        switch (_config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
                return Math.Clamp(Math.Max(2.0, (_config.FrontHitchLength + 7.5) / v), 1.8, 3.6);

            case ImplementLinkageType.RearMounted:
                return Math.Clamp(Math.Max(2.4, (_config.TractorHitchLength + 9.5) / v), 2.2, 4.0);

            case ImplementLinkageType.Trailing:
            {
                double rigLen = _config.TractorHitchLength + _config.ImplementHitchLength + _config.ToolToPivot;
                double spatialTarget = rigLen + 2.2 * _config.ImplementHitchLength + 4.5;
                double h = Math.Clamp(Math.Max(minH, spatialTarget / v), minH, maxH);
                if (isTurnPath)
                {
                    double trailLen = _config.TractorHitchLength + _config.ImplementHitchLength;
                    h = Math.Max(h, Math.Clamp(1.8 * trailLen / v, 2.5, 6.5));
                }
                return h;
            }

            case ImplementLinkageType.TowBetweenTractor:
            default:
            {
                double rigLen = _config.TractorHitchLength + _config.TankHitchLength +
                                _config.TankRearHitch + _config.ImplementHitchLength + _config.ToolToPivot;
                double spatialTarget = rigLen + 1.65 * (_config.TankHitchLength + _config.ImplementHitchLength) + 2.0;
                double h = Math.Clamp(Math.Max(minH + 0.5, spatialTarget / v), minH + 0.4, maxH);
                if (isTurnPath)
                {
                    double trailLen = _config.TractorHitchLength + _config.TankHitchLength +
                                      _config.TankRearHitch + _config.ImplementHitchLength;
                    h = Math.Max(h, Math.Clamp(1.8 * trailLen / v, 2.5, 6.5));
                }
                return h;
            }
        }
    }

    private void UpdateTractorLateralVelocity(
        double currentTractorErrM,
        ImplementEstimatorSnapshot snapshot,
        PathProjectionResult tractorProj0,
        double dtSec,
        bool isTurnPath)
    {
        if (isTurnPath || Math.Abs(tractorProj0.CurvatureInvM) > 0.04)
        {
            _prevTractorEyM = currentTractorErrM;
            _observedTractorSlipDeltaRad *= Math.Exp(-2.0 * dtSec);
            return;
        }

        double chiKin = ImplementJointGeometry.WrapPi(
            snapshot.TractorHeadingRad + snapshot.TractorRearSlipRad - tractorProj0.PathHeadingRad);
        double kinVelMs = snapshot.GroundSpeedMs * Math.Sin(chiKin);

        if (_tractorEySampleCount == 0)
        {
            _prevTractorEyM = currentTractorErrM;
            _filteredTractorLatVelMs = kinVelMs;
            _tractorEySampleCount = 1;
            return;
        }

        double rawDiffVel = (currentTractorErrM - _prevTractorEyM) / dtSec;
        _prevTractorEyM = currentTractorErrM;
        _tractorEySampleCount++;

        if (Math.Abs(rawDiffVel) < snapshot.GroundSpeedMs * 1.2)
        {
            double alpha = 1.0 - Math.Exp(-dtSec / 0.08);
            _filteredTractorLatVelMs += alpha * (rawDiffVel - _filteredTractorLatVelMs);

            if (snapshot.GroundSpeedMs > 1.0)
            {
                if (Math.Abs(chiKin) < 0.45)
                {
                    double chiObs = Math.Asin(Math.Clamp(_filteredTractorLatVelMs / snapshot.GroundSpeedMs, -0.75, 0.75));
                    double slipGap = ImplementJointGeometry.WrapPi(chiObs - chiKin);
                    double alphaSlip = 1.0 - Math.Exp(-dtSec / 0.16);
                    _observedTractorSlipDeltaRad = Math.Clamp(
                        _observedTractorSlipDeltaRad + alphaSlip * (slipGap - _observedTractorSlipDeltaRad),
                        -0.08,
                        0.08);
                }
                else
                {
                    // Avoid corrupting slip delta when kinematics saturate arcsin at steep capture angles
                    _observedTractorSlipDeltaRad *= Math.Exp(-dtSec / 0.40);
                }
            }
        }
        else
        {
            _filteredTractorLatVelMs = kinVelMs;
        }
    }

    private void UpdateRegionalHillGradient(double tractorDzDe0, double tractorDzDn0, double stepDistM)
    {
        if (!_hasRegionalSlope)
        {
            _regionalDzDe = tractorDzDe0;
            _regionalDzDn = tractorDzDn0;
            _hasRegionalSlope = true;
            return;
        }

        // Spatial low-pass (~15 m length constant) tracks regional side-hill grade while filtering narrow berms
        double alpha = 1.0 - Math.Exp(-Math.Max(0.01, stepDistM) / 15.0);
        _regionalDzDe += alpha * (tractorDzDe0 - _regionalDzDe);
        _regionalDzDn += alpha * (tractorDzDn0 - _regionalDzDn);
    }

    private void UpdateOffsetFreeIntegrator(
        double currentWpErrM,
        double dtSec,
        double speedMs,
        bool isAcquiring,
        bool onCurve = false,
        bool curvatureTransition = false)
    {
        if (!_options.EnableOffsetFreeIntegrator)
        {
            _offsetDisturbanceM = 0.0;
            _prevWorkingErrorM = currentWpErrM;
            _hasPrevWorkingError = true;
            return;
        }

        double wpRateMs = _hasPrevWorkingError
            ? (currentWpErrM - _prevWorkingErrorM) / dtSec
            : 0.0;
        _prevWorkingErrorM = currentWpErrM;
        _hasPrevWorkingError = true;

        if (isAcquiring)
        {
            // Decay instead of integrating during lead-in acquisition so capture transients never wind up bias
            _offsetDisturbanceM *= Math.Exp(-2.0 * dtSec);
            return;
        }

        if (curvatureTransition)
        {
            // Gently bleed approaching curve entry, reversal, or exit so curve-specific bias cannot slingshot onto the exit straight
            _offsetDisturbanceM *= Math.Exp(-1.8 * dtSec);
            return;
        }

        if (Math.Abs(currentWpErrM) < 0.30)
        {
            double convergeThresh = Math.Clamp(0.014 * Math.Abs(speedMs), 0.020, 0.050);
            bool rapidlyConverging = (currentWpErrM > 0.015 && wpRateMs < -convergeThresh) ||
                                     (currentWpErrM < -0.015 && wpRateMs > convergeThresh);
            bool tractorSwinging = !onCurve && Math.Abs(currentWpErrM) > 0.03 && Math.Abs(_filteredTractorLatVelMs) > 0.035;
            if (!rapidlyConverging && !tractorSwinging)
            {
                double maxInt = Math.Max(0.01, _options.MaxOffsetIntegratorM);
                double gainScale = onCurve ? 0.65 : 1.0;
                _offsetDisturbanceM = Math.Clamp(
                    _offsetDisturbanceM + _options.OffsetIntegratorGainPerSec * gainScale * currentWpErrM * dtSec,
                    -maxInt,
                    maxInt);
            }
        }
        else
        {
            double decay = Math.Exp(-0.5 * dtSec);
            _offsetDisturbanceM *= decay;
        }
    }

    private void InitializeOrShiftWarmStart(
        ImplementEstimatorSnapshot snapshot,
        double stepDt,
        double dtCycle,
        double ffNowRad,
        double maxSteerRad)
    {
        double wheelRad0 = Math.Clamp(snapshot.EstimatedWheelAngleDeg * DegToRad, -maxSteerRad, maxSteerRad);
        double effRateDegS = snapshot.SteeringSlip.EffectiveSteerRateDegS > 5.0
            ? snapshot.SteeringSlip.EffectiveSteerRateDegS
            : _config.SteerRateLimitDegS;
        double effLagSec = snapshot.SteeringSlip.EffectiveSteerLagSec > 0.01
            ? snapshot.SteeringSlip.EffectiveSteerLagSec
            : _config.SteerLagSeconds;
        double maxActuatorReachRad = Math.Max(0.04, 0.90 * effRateDegS * DegToRad * Math.Max(0.05, effLagSec));

        if (!_hasWarmStart)
        {
            for (int j = 0; j < KnotCount; j++)
            {
                _zKnotsRad[j] = ffNowRad;
            }
            _zKnotsRad[0] = Math.Clamp(ffNowRad, wheelRad0 - maxActuatorReachRad, wheelRad0 + maxActuatorReachRad);
            if (!_hasPrevCommand)
            {
                _prevCommandRad = wheelRad0;
            }
            return;
        }

        double prevDt = Math.Max(1e-3, _prevStepDtSec);
        double prevTotalHorizon = (_nSteps - 1) * prevDt;
        double terminalFfRad = _nomCurveFfRad[_nSteps - 1];

        for (int j = 0; j < KnotCount; j++)
        {
            double queryTime = _knotStepIndices[j] * stepDt + dtCycle;
            if (queryTime >= prevTotalHorizon)
            {
                _zKnotsRad[j] = 0.7 * _prevOptimalURad[_nSteps - 1] + 0.3 * terminalFfRad;
            }
            else
            {
                double exactIdx = queryTime / prevDt;
                int idx0 = Math.Clamp((int)Math.Floor(exactIdx), 0, _nSteps - 2);
                double frac = exactIdx - idx0;
                _zKnotsRad[j] = (1.0 - frac) * _prevOptimalURad[idx0] + frac * _prevOptimalURad[idx0 + 1];
            }
            _zKnotsRad[j] = Math.Clamp(_zKnotsRad[j], -maxSteerRad, maxSteerRad);
        }

        _zKnotsRad[0] = Math.Clamp(
            _zKnotsRad[0],
            wheelRad0 - maxActuatorReachRad * 1.4,
            wheelRad0 + maxActuatorReachRad * 1.4);
    }

    private void RolloutTrajectory(
        ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview path,
        ITractorTrackMemory? trackMemory,
        ITerrainSurface? terrainMap,
        in MapPreviewCycleContext mapCtx,
        ReadOnlySpan<double> uScheduleRad,
        double stepDt,
        double dtCycle,
        double eta,
        double tractorDzDe0,
        double tractorDzDn0,
        double implDzDe0,
        double implDzDn0,
        bool isNominal,
        bool isTurnPath,
        bool useMonotonicProjection,
        double tightCurveBlend,
        Span<double> outWpErr,
        Span<double> outTractorErr,
        Span<double> outHitchExcess,
        out bool usedTrackMemory,
        out bool usedMapPreview,
        out double maxAbsCurvature)
    {
        usedTrackMemory = false;
        usedMapPreview = false;
        maxAbsCurvature = 0.0;

        double tractorE = snapshot.TractorAxleE;
        double tractorN = snapshot.TractorAxleN;
        double tractorHeading = snapshot.TractorHeadingRad;
        double speed = snapshot.GroundSpeedMs;
        double wheelRad = snapshot.EstimatedWheelAngleDeg * DegToRad;

        double psiTank = snapshot.TankHeadingRad;
        double psiImpl = _config.LinkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
            ? tractorHeading
            : snapshot.ImplementHeadingRad;

        double tankAxleE = snapshot.TankAxleE;
        double tankAxleN = snapshot.TankAxleN;
        double implAxleE = snapshot.ImplementAxleE;
        double implAxleN = snapshot.ImplementAxleN;
        double implYawRate = snapshot.ImplementYawRateRadS;

        double dBetaR = snapshot.TractorRearSlipResidualRad;
        double dBetaImpl = snapshot.ImplementSlipResidualRad;
        var effTractorSlip = _activeTractorSlip with
        {
            Kc = Math.Clamp(_activeTractorSlip.Kc + snapshot.TractorCentrifugalSlipDelta, 0.001, 0.065)
        };

        double wheelbase = Math.Max(0.20, _config.Wheelbase);
        double maxSteerRad = Math.Max(2.0, _config.MaxSteerAngleDeg) * DegToRad;
        double effRateDegS = snapshot.SteeringSlip.EffectiveSteerRateDegS > 5.0
            ? snapshot.SteeringSlip.EffectiveSteerRateDegS
            : _config.SteerRateLimitDegS;
        double effLagSec = snapshot.SteeringSlip.EffectiveSteerLagSec > 0.01
            ? snapshot.SteeringSlip.EffectiveSteerLagSec
            : _config.SteerLagSeconds;
        double lagTau = Math.Max(0.005, effLagSec);
        double maxWheelRateRadS = effRateDegS * DegToRad;
        double hardHitchDeg = Math.Max(15.0, _options.MaxHitchArticulationDeg);
        double softHitchRad = Math.Min(hardHitchDeg - 10.0, hardHitchDeg * 0.78) * DegToRad;

        double subDt = stepDt / SubSteps;
        double maxSubWheelStep = maxWheelRateRadS * subDt;
        double deadTimeSec = _hasPrevCommand ? Math.Max(0.0, _options.ActuatorDeadTimeSec) : 0.0;
        double absSubDistM = Math.Abs(speed) * subDt;
        bool hasMapTrust = mapCtx.EffectiveMapTrust > 1e-4 && terrainMap is not null;
        double halfLeadM = hasMapTrust ? (0.5 * speed * subDt) : 0.0;

        bool hasTrackMem = trackMemory is not null;
        double runTractorDzDe = tractorDzDe0;
        double runTractorDzDn = tractorDzDn0;
        double runTankDzDe = hasTrackMem ? tractorDzDe0 : implDzDe0;
        double runTankDzDn = hasTrackMem ? tractorDzDn0 : implDzDn0;
        double runImplDzDe = hasTrackMem ? tractorDzDe0 : implDzDe0;
        double runImplDzDn = hasTrackMem ? tractorDzDn0 : implDzDn0;

        int segHintT = _lastTractorSegHint;
        int segHintW = _lastWorkingSegHint;
        var mapOpts = _options.MapPreviewOptions;
        bool useTrGp = _activeTractorGp is { IsGateEligibleFast: true };
        bool useImGp = _activeImplementGp is { IsGateEligibleFast: true };
        double midAlpha = (isTurnPath || (_config.LinkageType == ImplementLinkageType.TowBetweenTractor && _prevPreviewMaxAbsKappa > 0.008))
            ? 0.5
            : 0.5 * tightCurveBlend;

        for (int k = 0; k < _nSteps; k++)
        {
            double cmdRad = Math.Clamp(uScheduleRad[k], -maxSteerRad, maxSteerRad);
            double dBetaRK = dBetaR * (0.55 + 0.45 * Math.Exp(-(k * stepDt) * 0.5));

            for (int sub = 0; sub < SubSteps; sub++)
            {
                int subIdx = k * SubSteps + sub;
                double predTractorDzDe, predTractorDzDn;
                double tankDzDe, tankDzDn;
                double implDzDe, implDzDn;

                if (isNominal)
                {
                    double trStepDist = (k == 0 && sub == 0 && !hasMapTrust) ? 0.0 : absSubDistM;
                    double qTrE = halfLeadM != 0.0 ? (tractorE + halfLeadM * Math.Sin(tractorHeading)) : tractorE;
                    double qTrN = halfLeadM != 0.0 ? (tractorN + halfLeadM * Math.Cos(tractorHeading)) : tractorN;

                    var (trDe, trDn, trUsedMap) = MapSlopePreview.ResolveTractorHorizonGradient(
                        terrainMap,
                        in mapCtx,
                        qTrE,
                        qTrN,
                        trStepDist,
                        ref runTractorDzDe,
                        ref runTractorDzDn,
                        mapOpts);
                    predTractorDzDe = trDe;
                    predTractorDzDn = trDn;
                    if (trUsedMap) usedMapPreview = true;

                    if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
                    {
                        double qTkE = halfLeadM != 0.0 ? (tankAxleE + halfLeadM * Math.Sin(psiTank)) : tankAxleE;
                        double qTkN = halfLeadM != 0.0 ? (tankAxleN + halfLeadM * Math.Cos(psiTank)) : tankAxleN;
                        var (tkDe, tkDn, tkUsedTrack, tkUsedMap) = MapSlopePreview.ResolveTrailingHorizonGradient(
                            trackMemory,
                            terrainMap,
                            in mapCtx,
                            qTkE,
                            qTkN,
                            psiTank,
                            absSubDistM,
                            ref runTankDzDe,
                            ref runTankDzDn,
                            hasTrackMem,
                            mapOpts);
                        tankDzDe = tkDe;
                        tankDzDn = tkDn;
                        if (tkUsedTrack) usedTrackMemory = true;
                        if (tkUsedMap) usedMapPreview = true;
                    }
                    else
                    {
                        tankDzDe = predTractorDzDe;
                        tankDzDn = predTractorDzDn;
                    }

                    if (_config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
                    {
                        double qImE = halfLeadM != 0.0 ? (implAxleE + halfLeadM * Math.Sin(psiImpl)) : implAxleE;
                        double qImN = halfLeadM != 0.0 ? (implAxleN + halfLeadM * Math.Cos(psiImpl)) : implAxleN;
                        var (imDe, imDn, imUsedTrack, imUsedMap) = MapSlopePreview.ResolveTrailingHorizonGradient(
                            trackMemory,
                            terrainMap,
                            in mapCtx,
                            qImE,
                            qImN,
                            psiImpl,
                            absSubDistM,
                            ref runImplDzDe,
                            ref runImplDzDn,
                            hasTrackMem,
                            mapOpts);
                        implDzDe = imDe;
                        implDzDn = imDn;
                        if (imUsedTrack) usedTrackMemory = true;
                        if (imUsedMap) usedMapPreview = true;
                    }
                    else
                    {
                        implDzDe = predTractorDzDe;
                        implDzDn = predTractorDzDn;
                    }

                    _nomTractorDzDe[subIdx] = predTractorDzDe;
                    _nomTractorDzDn[subIdx] = predTractorDzDn;
                    _nomTankDzDe[subIdx] = tankDzDe;
                    _nomTankDzDn[subIdx] = tankDzDn;
                    _nomImplDzDe[subIdx] = implDzDe;
                    _nomImplDzDn[subIdx] = implDzDn;
                }
                else
                {
                    predTractorDzDe = _nomTractorDzDe[subIdx];
                    predTractorDzDn = _nomTractorDzDn[subIdx];
                    tankDzDe = _nomTankDzDe[subIdx];
                    tankDzDn = _nomTankDzDn[subIdx];
                    implDzDe = _nomImplDzDe[subIdx];
                    implDzDn = _nomImplDzDn[subIdx];
                }

                double activeCmdRad = (deadTimeSec > 0.0 && (subIdx * subDt) < deadTimeSec)
                    ? Math.Clamp(_prevCommandRad, -maxSteerRad, maxSteerRad)
                    : cmdRad;
                double diff = activeCmdRad - wheelRad;
                double wantStep = diff * Math.Min(1.0, subDt / lagTau);
                double smoothStep = Math.Abs(wantStep) <= maxSubWheelStep * 0.92
                    ? wantStep
                    : maxSubWheelStep * Math.Tanh(wantStep / Math.Max(1e-6, maxSubWheelStep));
                wheelRad += smoothStep;

                double tanW = Math.Tan(wheelRad);
                double absTan = Math.Abs(tanW);
                double etaLin = Math.Max(eta, Math.Min(1.0, 0.72 + 0.28 * eta));
                // Strictly monotonic C-infinity Pacejka front-axle response matching etaLin at small angles
                // and converging accurately to measured eta at large curve angles (~20 deg, tan ~ 0.36)
                const double kneeTan = 0.14;
                const double refTan = 0.36;
                double washoutWeight = Math.Clamp((0.72 - eta) / 0.25, 0.0, 1.0); // 0 on firm ground (eta >= 0.72), 1 in washout (eta <= 0.47)
                double excessSlope = washoutWeight * Math.Min(eta * 0.65, (etaLin - eta) * (kneeTan / refTan));
                double effTan = Math.Sign(tanW) * ((eta - excessSlope) * absTan + (etaLin - eta) * kneeTan * Math.Tanh(absTan / kneeTan));
                double tractorYawRate = (speed / wheelbase) * effTan;
                double kappaT = Math.Abs(speed) > 0.05 ? (tractorYawRate / speed) : 0.0;

                var tSlope = GroundSlope.FromGradient(0.0, predTractorDzDe, predTractorDzDn, tractorHeading);
                double betaRLin = ImplementSlipPhysics.CalculateSlipAngle(
                    in effTractorSlip, tSlope.CrossSlopeRad, tSlope.GradeRad, speed, kappaT);
                double trGpRes = 0.0;
                if (useTrGp)
                {
                    if (isNominal && sub == 0)
                    {
                        var trBasis = ImplementSlipPhysics.ComputeBasisFeatures(tSlope.CrossSlopeRad, tSlope.GradeRad, speed, kappaT);
                        var trFeat = GpSlipFeatures.FromBasis(in trBasis, speed);
                        trGpRes = _activeTractorGp!.PredictGatedResidual(in trFeat, in trBasis, betaRLin);
                        _nomTractorGpRes[k] = trGpRes;
                    }
                    else
                    {
                        trGpRes = _nomTractorGpRes[k];
                    }
                }
                double betaR = Math.Clamp(betaRLin + trGpRes + dBetaRK, -0.785398, 0.785398);

                double travelHeading = midAlpha > 0.0
                    ? tractorHeading + midAlpha * tractorYawRate * subDt
                    : tractorHeading;
                double travelDir = travelHeading + betaR;
                (double sinTravel, double cosTravel) = Math.SinCos(travelDir);
                double vE = speed * sinTravel;
                double vN = speed * cosTravel;

                tractorE += vE * subDt;
                tractorN += vN * subDt;
                tractorHeading = ImplementJointGeometry.NormalizeAngle(tractorHeading + tractorYawRate * subDt);

                (double sinTh, double cosTh) = Math.SinCos(tractorHeading);
                double hitchE = tractorE - sinTh * _config.TractorHitchLength;
                double hitchN = tractorN - cosTh * _config.TractorHitchLength;

                double sinHitch, cosHitch;
                if (midAlpha > 0.0)
                {
                    (sinHitch, cosHitch) = Math.SinCos(travelHeading);
                }
                else
                {
                    sinHitch = sinTh;
                    cosHitch = cosTh;
                }
                double vHitchE = vE - _config.TractorHitchLength * tractorYawRate * cosHitch;
                double vHitchN = vN + _config.TractorHitchLength * tractorYawRate * sinHitch;
                double vHitch = Math.Sqrt(vHitchE * vHitchE + vHitchN * vHitchN);
                double thetaHitch = Math.Atan2(vHitchE, vHitchN);

                switch (_config.LinkageType)
                {
                    case ImplementLinkageType.FrontMounted:
                    case ImplementLinkageType.RearMounted:
                    {
                        psiImpl = tractorHeading;
                        implYawRate = tractorYawRate;
                        break;
                    }

                    case ImplementLinkageType.Trailing:
                    {
                        var iSlope = GroundSlope.FromGradient(0.0, implDzDe, implDzDn, psiImpl);
                        double implKappa = Math.Abs(speed) > 0.05 ? (implYawRate / speed) : 0.0;
                        double betaILin = ImplementSlipPhysics.CalculateSlipAngle(
                            in _activeImplementSlip, iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch, implKappa);
                        double imGpRes = 0.0;
                        if (useImGp)
                        {
                            if (isNominal && sub == 0)
                            {
                                var imBasis = ImplementSlipPhysics.ComputeBasisFeatures(iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch, implKappa);
                                var imFeat = GpSlipFeatures.FromBasis(in imBasis, vHitch);
                                imGpRes = _activeImplementGp!.PredictGatedResidual(in imFeat, in imBasis, betaILin);
                                _nomImplGpRes[k] = imGpRes;
                            }
                            else
                            {
                                imGpRes = _nomImplGpRes[k];
                            }
                        }
                        double betaI = Math.Clamp(betaILin + imGpRes + dBetaImpl, -0.785398, 0.785398);

                        double b = Math.Max(0.1, _config.ImplementHitchLength);
                        double dotPsi = (vHitch / b) * Math.Sin(thetaHitch - psiImpl - betaI);
                        if (midAlpha > 0.0)
                        {
                            dotPsi = (vHitch / b) * Math.Sin(thetaHitch - (psiImpl + midAlpha * dotPsi * subDt) - betaI);
                        }
                        implYawRate = dotPsi;
                        psiImpl = ImplementJointGeometry.NormalizeAngle(psiImpl + dotPsi * subDt);

                        implAxleE = hitchE - Math.Sin(psiImpl) * b;
                        implAxleN = hitchN - Math.Cos(psiImpl) * b;
                        break;
                    }

                    case ImplementLinkageType.TowBetweenTractor:
                    {
                        var tankSlope = GroundSlope.FromGradient(0.0, tankDzDe, tankDzDn, psiTank);
                        double tankKappa = Math.Abs(speed) > 0.05 ? (implYawRate / speed) : 0.0;
                        double betaTank = Math.Clamp(
                            ImplementSlipPhysics.CalculateSlipAngle(
                                in _activeTankSlip, tankSlope.CrossSlopeRad, tankSlope.GradeRad, vHitch, tankKappa),
                            -0.785398, 0.785398);

                        double bTank = Math.Max(0.1, _config.TankHitchLength);
                        double dotPsiTank = (vHitch / bTank) * Math.Sin(thetaHitch - psiTank - betaTank);
                        if (midAlpha > 0.0)
                        {
                            dotPsiTank = (vHitch / bTank) * Math.Sin(thetaHitch - (psiTank + midAlpha * dotPsiTank * subDt) - betaTank);
                        }
                        psiTank = ImplementJointGeometry.NormalizeAngle(psiTank + dotPsiTank * subDt);

                        (double sinTank, double cosTank) = Math.SinCos(psiTank);
                        tankAxleE = hitchE - sinTank * bTank;
                        tankAxleN = hitchN - cosTank * bTank;
                        double hitch2E = tankAxleE - sinTank * _config.TankRearHitch;
                        double hitch2N = tankAxleN - cosTank * _config.TankRearHitch;

                        double tankTotalLen = bTank + _config.TankRearHitch;
                        double vHitch2E = vHitchE - tankTotalLen * dotPsiTank * cosTank;
                        double vHitch2N = vHitchN + tankTotalLen * dotPsiTank * sinTank;
                        double vHitch2 = Math.Sqrt(vHitch2E * vHitch2E + vHitch2N * vHitch2N);
                        double thetaHitch2 = Math.Atan2(vHitch2E, vHitch2N);

                        var iSlope = GroundSlope.FromGradient(0.0, implDzDe, implDzDn, psiImpl);
                        double implKappa = Math.Abs(speed) > 0.05 ? (implYawRate / speed) : 0.0;
                        double betaILin = ImplementSlipPhysics.CalculateSlipAngle(
                            in _activeImplementSlip, iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch2, implKappa);
                        double imGpRes = 0.0;
                        if (useImGp)
                        {
                            if (isNominal && sub == 0)
                            {
                                var imBasis = ImplementSlipPhysics.ComputeBasisFeatures(iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch2, implKappa);
                                var imFeat = GpSlipFeatures.FromBasis(in imBasis, vHitch2);
                                imGpRes = _activeImplementGp!.PredictGatedResidual(in imFeat, in imBasis, betaILin);
                                _nomImplGpRes[k] = imGpRes;
                            }
                            else
                            {
                                imGpRes = _nomImplGpRes[k];
                            }
                        }
                        double betaI = Math.Clamp(betaILin + imGpRes + dBetaImpl, -0.785398, 0.785398);

                        double bImpl = Math.Max(0.1, _config.ImplementHitchLength);
                        double dotPsiImpl = (vHitch2 / bImpl) * Math.Sin(thetaHitch2 - psiImpl - betaI);
                        if (midAlpha > 0.0)
                        {
                            dotPsiImpl = (vHitch2 / bImpl) * Math.Sin(thetaHitch2 - (psiImpl + midAlpha * dotPsiImpl * subDt) - betaI);
                        }
                        implYawRate = dotPsiImpl;
                        psiImpl = ImplementJointGeometry.NormalizeAngle(psiImpl + dotPsiImpl * subDt);

                        implAxleE = hitch2E - Math.Sin(psiImpl) * bImpl;
                        implAxleN = hitch2N - Math.Cos(psiImpl) * bImpl;
                        break;
                    }
                }
            }

            var (wpE, wpN, _) = ImplementJointGeometry.ComputeWorkingPoint(
                _config, tractorE, tractorN, tractorHeading, implAxleE, implAxleN, psiImpl);

            double tSignedErr;
            double wSignedErr;

            if (isNominal)
            {
                PathProjectionResult tProj;
                PathProjectionResult wProj;
                if (isTurnPath)
                {
                    tProj = path.ProjectMonotonic(
                        tractorE, tractorN, segHintT,
                        backWindowSegments: 2, forwardWindowSegments: 14,
                        referenceHeadingRad: tractorHeading);
                    wProj = path.ProjectMonotonic(
                        wpE, wpN, segHintW,
                        backWindowSegments: 2, forwardWindowSegments: 14,
                        referenceHeadingRad: psiImpl);
                }
                else if (useMonotonicProjection)
                {
                    tProj = path.ProjectMonotonicByDistance(
                        tractorE, tractorN, segHintT,
                        backMeters: 2.0, forwardMeters: 10.0,
                        referenceHeadingRad: tractorHeading);
                    wProj = path.ProjectMonotonicByDistance(
                        wpE, wpN, segHintW,
                        backMeters: 2.0, forwardMeters: 10.0,
                        referenceHeadingRad: psiImpl);
                }
                else
                {
                    tProj = path.Project(tractorE, tractorN, segHintT, localWindowSegments: 16);
                    wProj = path.Project(wpE, wpN, segHintW, localWindowSegments: 16);
                }

                segHintT = tProj.SegmentIndex;
                segHintW = wProj.SegmentIndex;
                _nomSegTractor[k] = segHintT;
                _nomSegWp[k] = segHintW;

                _nomCloseTE[k] = tProj.ClosestEasting;
                _nomCloseTN[k] = tProj.ClosestNorthing;
                _nomSinPathT[k] = Math.Sin(tProj.PathHeadingRad);
                _nomCosPathT[k] = Math.Cos(tProj.PathHeadingRad);
                _nomKappaT[k] = tProj.CurvatureInvM;

                _nomCloseWE[k] = wProj.ClosestEasting;
                _nomCloseWN[k] = wProj.ClosestNorthing;
                _nomSinPathW[k] = Math.Sin(wProj.PathHeadingRad);
                _nomCosPathW[k] = Math.Cos(wProj.PathHeadingRad);
                _nomKappaW[k] = wProj.CurvatureInvM;

                double absK = Math.Abs(tProj.CurvatureInvM);
                if (absK > maxAbsCurvature) maxAbsCurvature = absK;

                double refOffT = 0.0;
                double refSlopeT = 0.0;
                double refKappaT = 0.0;
                double refOffW = 0.0;
                double refSlopeW = 0.0;
                if (!isTurnPath)
                {
                    bool isTrailingAcq = _config.LinkageType == ImplementLinkageType.Trailing &&
                                         _leadInPlanner.IsAcquiring;
                    var leadW = _leadInPlanner.Evaluate(wProj.StationM);
                    refOffW = leadW.OffsetM;
                    refSlopeW = leadW.Slope;

                    if (isTrailingAcq)
                    {
                        double speedTaperDirect = Math.Clamp((Math.Abs(speed) - 1.5) / (2.7 - 1.5), 0.0, 1.0);
                        double directBandM = 2.4 - 2.0 * speedTaperDirect;
                        double r = refOffW;
                        double r2 = r * r;
                        double r4 = r2 * r2;
                        double b2 = directBandM * directBandM;
                        double b4 = b2 * b2;
                        double denom = r4 + b4;
                        if (denom > 1e-12)
                        {
                            refOffW = (r * r4) / denom;
                            double gPrime = (r4 * (r4 + 5.0 * b4)) / (denom * denom);
                            refSlopeW *= gPrime;
                        }
                    }
                    else
                    {
                        var leadT = _leadInPlanner.Evaluate(tProj.StationM);
                        refOffT = leadT.OffsetM;
                        refSlopeT = leadT.Slope;
                        refKappaT = leadT.CurvatureInvM;
                    }
                }
                _nomRefOffsetT[k] = refOffT;
                _nomRefSlopeT[k] = refSlopeT;
                _nomRefOffsetW[k] = refOffW;
                _nomRefSlopeW[k] = refSlopeW;

                double effKappaT = tProj.CurvatureInvM + refKappaT;
                _nomCurveFfRad[k] = Math.Clamp(
                    Math.Atan((wheelbase * effKappaT) / eta),
                    -maxSteerRad,
                    maxSteerRad);

                tSignedErr = tProj.SignedCrossTrackM - refOffT;
                wSignedErr = wProj.SignedCrossTrackM - refOffW;
            }
            else
            {
                // Exact second-order osculating Frenet projection around the nominal closest point (O(1) arithmetic)
                double dte = tractorE - _nomCloseTE[k];
                double dtn = tractorN - _nomCloseTN[k];
                double dnT = dte * _nomCosPathT[k] - dtn * _nomSinPathT[k];
                double dsT = dte * _nomSinPathT[k] + dtn * _nomCosPathT[k];
                double kapT = _nomKappaT[k];
                tSignedErr = (dnT - (0.5 * kapT * dsT * dsT) / Math.Max(0.25, 1.0 - kapT * dnT))
                             - (_nomRefOffsetT[k] + _nomRefSlopeT[k] * dsT);

                double dwe = wpE - _nomCloseWE[k];
                double dwn = wpN - _nomCloseWN[k];
                double dnW = dwe * _nomCosPathW[k] - dwn * _nomSinPathW[k];
                double dsW = dwe * _nomSinPathW[k] + dwn * _nomCosPathW[k];
                double kapW = _nomKappaW[k];
                wSignedErr = (dnW - (0.5 * kapW * dsW * dsW) / Math.Max(0.25, 1.0 - kapW * dnW))
                             - (_nomRefOffsetW[k] + _nomRefSlopeW[k] * dsW);
            }

            outWpErr[k] = wSignedErr + _offsetDisturbanceM;
            outTractorErr[k] = tSignedErr;
            if (isNominal)
            {
                _nomWpE[k] = wpE;
                _nomWpN[k] = wpN;
            }

            double hitchExcess = 0.0;
            if (_config.LinkageType == ImplementLinkageType.Trailing)
            {
                double j1 = Math.Abs(ImplementJointGeometry.WrapPi(tractorHeading - psiImpl));
                hitchExcess = Math.Max(0.0, j1 - softHitchRad);
            }
            else if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
            {
                double j1 = Math.Abs(ImplementJointGeometry.WrapPi(tractorHeading - psiTank));
                double j2 = Math.Abs(ImplementJointGeometry.WrapPi(psiTank - psiImpl));
                hitchExcess = Math.Max(0.0, j1 - softHitchRad) + Math.Max(0.0, j2 - softHitchRad);
            }
            outHitchExcess[k] = hitchExcess;
        }
        if (isNominal)
        {
            _nomWpCount = _nSteps;
        }
    }

    /// <summary>Copies the latest nominal rollout working-point path (east, north metres) with zero allocations.</summary>
    public int CopyPredictedWorkingPath(Span<float> east, Span<float> north)
    {
        int n = Math.Min(_nomWpCount, Math.Min(east.Length, north.Length));
        for (int i = 0; i < n; i++)
        {
            east[i] = (float)_nomWpE[i];
            north[i] = (float)_nomWpN[i];
        }
        return n;
    }

    private void AssembleGaussNewtonSystem(
        double currentWpErrM,
        double speedMs,
        double stepDt,
        double dtCycle,
        bool isTurnPath,
        double tightCurveBlend)
    {
        Array.Clear(_hessian, 0, _hessian.Length);
        Array.Clear(_gradient, 0, _gradient.Length);

        double invDt = 1.0 / stepDt;
        double wpErrScale = 1.0 + 1.8 * tightCurveBlend;
        double wpRateScale = 1.0 + 0.35 * tightCurveBlend;
        double steerRateScale = 1.0 - 0.60 * tightCurveBlend;
        double ffRegScale = 1.0 - 0.65 * tightCurveBlend;
        double wWpBase = Math.Max(1.0, _options.WorkingPointErrorWeight) * wpErrScale * stepDt;
        double wWpRate = Math.Max(0.0, _options.WorkingPointLateralRateWeight) * wpRateScale * stepDt;
        double wTractorNom = isTurnPath ? 0.0 : Math.Max(0.0, _options.TractorNominalOffsetWeight) * stepDt;
        double wFfReg = Math.Max(1e-4, _options.SteerFeedforwardRegWeight) * ffRegScale * stepDt * (isTurnPath ? 0.35 : 1.0);
        double tbtRateScale = _config.LinkageType == ImplementLinkageType.TowBetweenTractor ? 0.12 : 1.0;
        double wRate = Math.Max(0.0, _options.SteerHorizonRateWeight) * steerRateScale / stepDt * (isTurnPath ? 0.5 : 1.0) * tbtRateScale;
        const double wHitchJackknife = 2500.0;

        Span<double> rowJ = stackalloc double[KnotCount];

        for (int k = 0; k < _nSteps; k++)
        {
            int baseIdx = k * KnotCount;

            double termMult = k >= _nSteps - 3
                ? 1.0 + (_options.TerminalErrorMultiplier - 1.0) * ((k - (_nSteps - 4)) / 3.0)
                : 1.0;

            // 1. Implement working-point cross-track error residual
            double wWpK = wWpBase * termMult;
            double rWp = _nomWpErr[k];
            for (int j = 0; j < KnotCount; j++) rowJ[j] = _jWp[baseIdx + j];
            AccumulateWeightedResidual(wWpK, rWp, rowJ);

            // 2. Working-point lateral velocity (skip k == 0 so raw RTK white noise isn't differentiated into chatter)
            if (k > 0 && wWpRate > 0.0)
            {
                double rRate = (_nomWpErr[k] - _nomWpErr[k - 1]) * invDt;
                int prevWpBase = (k - 1) * KnotCount;
                for (int j = 0; j < KnotCount; j++)
                {
                    rowJ[j] = (_jWp[baseIdx + j] - _jWp[prevWpBase + j]) * invDt;
                }
                AccumulateWeightedResidual(wWpRate, rRate, rowJ);
            }

            // 3. Small nominal tractor offset preference
            if (wTractorNom > 0.0)
            {
                for (int j = 0; j < KnotCount; j++) rowJ[j] = _jTractor[baseIdx + j];
                AccumulateWeightedResidual(wTractorNom, _nomTractorErr[k], rowJ);
            }

            // 4. Soft hitch jackknife guard
            if (_nomHitchExcess[k] > 0.0)
            {
                for (int j = 0; j < KnotCount; j++) rowJ[j] = _jHitch[baseIdx + j];
                AccumulateWeightedResidual(wHitchJackknife, _nomHitchExcess[k], rowJ);
            }

            // 5. Kinematic path-curvature feedforward steering regularization
            double rFf = _uScheduleRad[k] - _nomCurveFfRad[k];
            for (int j = 0; j < KnotCount; j++) rowJ[j] = _uBasis[baseIdx + j];
            AccumulateWeightedResidual(wFfReg, rFf, rowJ);

            // 6. Horizon steering smoothness (u[k] - u[k-1])
            if (k > 0 && wRate > 0.0)
            {
                double rDu = _uScheduleRad[k] - _uScheduleRad[k - 1];
                int prevBase = (k - 1) * KnotCount;
                for (int j = 0; j < KnotCount; j++)
                {
                    rowJ[j] = _uBasis[baseIdx + j] - _uBasis[prevBase + j];
                }
                AccumulateWeightedResidual(wRate, rDu, rowJ);
            }
        }

        // 7. Rate-invariant immediate command smoothness relative to previous cycle's command
        if ((_hasWarmStart || _hasPrevCommand) && _options.ImmediateCommandSmoothnessWeight > 0.0)
        {
            double immDtFloor = (isTurnPath || _config.LinkageType == ImplementLinkageType.TowBetweenTractor) ? 0.015 : 0.05;
            double wImm = _options.ImmediateCommandSmoothnessWeight * steerRateScale / Math.Max(immDtFloor, dtCycle) * (isTurnPath ? 0.5 : 1.0) * tbtRateScale;
            double rImm = _zKnotsRad[0] - _prevCommandRad;
            _gradient[0] += wImm * rImm;
            _hessian[0] += wImm;
        }

        // 8. Small Levenberg-Marquardt diagonal damping for rock-solid positive definiteness
        for (int j = 0; j < KnotCount; j++)
        {
            _hessian[j * KnotCount + j] += 1.0e-3;
        }
    }

    private void AccumulateWeightedResidual(double weight, double residual, ReadOnlySpan<double> jacobianRow)
    {
        for (int a = 0; a < KnotCount; a++)
        {
            double wJa = weight * jacobianRow[a];
            if (wJa == 0.0) continue;

            _gradient[a] += wJa * residual;
            int rowA = a * KnotCount;
            for (int b = 0; b <= a; b++)
            {
                double term = wJa * jacobianRow[b];
                _hessian[rowA + b] += term;
                if (a != b)
                {
                    _hessian[b * KnotCount + a] += term;
                }
            }
        }
    }

    private double EvaluateNonlinearMeritCost(
        ReadOnlySpan<double> uScheduleRad,
        ReadOnlySpan<double> wpErr,
        ReadOnlySpan<double> tractorErr,
        ReadOnlySpan<double> hitchExcess,
        double currentWpErrM,
        double stepDt,
        double dtCycle,
        bool isTurnPath,
        double tightCurveBlend)
    {
        double invDt = 1.0 / stepDt;
        double wpErrScale = 1.0 + 1.8 * tightCurveBlend;
        double wpRateScale = 1.0 + 0.35 * tightCurveBlend;
        double steerRateScale = 1.0 - 0.60 * tightCurveBlend;
        double ffRegScale = 1.0 - 0.65 * tightCurveBlend;
        double wWpBase = Math.Max(1.0, _options.WorkingPointErrorWeight) * wpErrScale * stepDt;
        double wWpRate = Math.Max(0.0, _options.WorkingPointLateralRateWeight) * wpRateScale * stepDt;
        double wTractorNom = isTurnPath ? 0.0 : Math.Max(0.0, _options.TractorNominalOffsetWeight) * stepDt;
        double wFfReg = Math.Max(1e-4, _options.SteerFeedforwardRegWeight) * ffRegScale * stepDt * (isTurnPath ? 0.35 : 1.0);
        double tbtRateScale = _config.LinkageType == ImplementLinkageType.TowBetweenTractor ? 0.12 : 1.0;
        double wRate = Math.Max(0.0, _options.SteerHorizonRateWeight) * steerRateScale / stepDt * (isTurnPath ? 0.5 : 1.0) * tbtRateScale;

        double cost = 0.0;
        for (int k = 0; k < _nSteps; k++)
        {
            double termMult = k >= _nSteps - 3
                ? 1.0 + (_options.TerminalErrorMultiplier - 1.0) * ((k - (_nSteps - 4)) / 3.0)
                : 1.0;

            double eW = wpErr[k];
            cost += 0.5 * (wWpBase * termMult) * eW * eW;

            if (k > 0 && wWpRate > 0.0)
            {
                double rateW = (eW - wpErr[k - 1]) * invDt;
                cost += 0.5 * wWpRate * rateW * rateW;
            }

            double eT = tractorErr[k];
            cost += 0.5 * wTractorNom * eT * eT;

            if (hitchExcess[k] > 0.0)
            {
                cost += 0.5 * 2500.0 * hitchExcess[k] * hitchExcess[k];
            }

            double rFf = uScheduleRad[k] - _nomCurveFfRad[k];
            cost += 0.5 * wFfReg * rFf * rFf;

            if (k > 0)
            {
                double du = uScheduleRad[k] - uScheduleRad[k - 1];
                cost += 0.5 * wRate * du * du;
            }
        }

        if ((_hasWarmStart || _hasPrevCommand) && _options.ImmediateCommandSmoothnessWeight > 0.0)
        {
            double immDtFloor = (isTurnPath || _config.LinkageType == ImplementLinkageType.TowBetweenTractor) ? 0.015 : 0.05;
            double wImm = _options.ImmediateCommandSmoothnessWeight * steerRateScale / Math.Max(immDtFloor, dtCycle) * (isTurnPath ? 0.5 : 1.0) * tbtRateScale;
            double dImm = uScheduleRad[0] - _prevCommandRad;
            cost += 0.5 * wImm * dImm * dImm;
        }

        return cost;
    }

    private void ExpandKnotsToSchedule(ReadOnlySpan<double> knots, Span<double> schedule)
    {
        for (int k = 0; k < _nSteps; k++)
        {
            int baseIdx = k * KnotCount;
            double sum = 0.0;
            for (int j = 0; j < KnotCount; j++)
            {
                double w = _uBasis[baseIdx + j];
                if (w != 0.0)
                {
                    sum += w * knots[j];
                }
            }
            schedule[k] = sum;
        }
    }

    private static int[] BuildKnotIndices(int nSteps)
    {
        var indices = new int[KnotCount];
        indices[0] = 0;
        indices[1] = 1;
        for (int j = 2; j < KnotCount; j++)
        {
            double frac = (double)(j - 1) / (KnotCount - 1);
            int idx = 1 + (int)Math.Round(frac * (nSteps - 2));
            indices[j] = Math.Max(indices[j - 1] + 1, Math.Min(nSteps - (KnotCount - 1 - j), idx));
        }
        indices[KnotCount - 1] = nSteps - 1;
        return indices;
    }

    private static double[] BuildLinearKnotBasis(int nSteps, int[] knotIndices)
    {
        var basis = new double[nSteps * KnotCount];
        int seg = 0;
        for (int k = 0; k < nSteps; k++)
        {
            while (seg + 1 < KnotCount - 1 && k > knotIndices[seg + 1])
            {
                seg++;
            }

            int k0 = knotIndices[seg];
            int k1 = knotIndices[seg + 1];
            if (k1 <= k0)
            {
                basis[k * KnotCount + seg] = 1.0;
            }
            else
            {
                double alpha = Math.Clamp((double)(k - k0) / (k1 - k0), 0.0, 1.0);
                basis[k * KnotCount + seg] = 1.0 - alpha;
                basis[k * KnotCount + seg + 1] = alpha;
            }
        }
        return basis;
    }

    private static double ElapsedMillisecondsSince(long startTimestamp)
    {
        long elapsedTicks = Stopwatch.GetTimestamp() - startTimestamp;
        return (elapsedTicks * 1000.0) / Stopwatch.Frequency;
    }
}
