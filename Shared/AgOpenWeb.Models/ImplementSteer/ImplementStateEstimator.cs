// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Runtime.CompilerServices;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Real-time operational and safety status of <see cref="ImplementStateEstimator"/>.
/// </summary>
public enum EstimatorHealthStatus
{
    /// <summary>Waiting for initial valid tractor (and jointed implement) GNSS fixes.</summary>
    Uninitialized = 0,

    /// <summary>All required receivers and roll sources are healthy and fused.</summary>
    Healthy = 1,

    /// <summary>Implement fix temporarily absent within the safe bridging window (&lt;= 0.30 s).</summary>
    BridgingImplementDropout = 2,

    /// <summary>Implement fix or RTK lost beyond the 0.30 s safety limit (must disengage AutoSteer).</summary>
    ImplementFixLost = 3,

    /// <summary>Tractor fix or RTK lost (must disengage AutoSteer).</summary>
    TractorFixOrRtkLost = 4,

    /// <summary>Tractor roll invalid or dedicated implement roll sensor lost (must disengage AutoSteer).</summary>
    RollSensorFault = 5,

    /// <summary>Unphysical tongue distance residual or state divergence detected (must disengage AutoSteer).</summary>
    RunawayEstimationError = 6
}

/// <summary>
/// Predicted ground-level poses for tractor, tank, implement axle, and working point at a lookahead horizon.
/// </summary>
public readonly record struct ImplementLookaheadPose(
    double HorizonSec,
    double TractorAxleE,
    double TractorAxleN,
    double TractorHeadingRad,
    double TankAxleE,
    double TankAxleN,
    double TankHeadingRad,
    double ImplementAxleE,
    double ImplementAxleN,
    double ImplementHeadingRad,
    double WorkingPointE,
    double WorkingPointN,
    double WorkingPointHeadingRad)
{
    private const double RadToDeg = 180.0 / Math.PI;

    public double TractorHeadingDeg => TractorHeadingRad * RadToDeg;
    public double TankHeadingDeg => TankHeadingRad * RadToDeg;
    public double ImplementHeadingDeg => ImplementHeadingRad * RadToDeg;
    public double WorkingPointHeadingDeg => WorkingPointHeadingRad * RadToDeg;
}

/// <summary>
/// Complete zero-allocation state estimate emitted by <see cref="ImplementStateEstimator"/>,
/// including fused poses, joint angles, sideslip angles, steering slip eta, safety flags, and 1.0 s lookahead.
/// </summary>
public readonly record struct ImplementEstimatorSnapshot(
    long TimestampEpochMs,
    EstimatorHealthStatus HealthStatus,
    bool IsValid,
    bool ShouldDisengageAutoSteer,
    bool OperatorWarningRequired,
    string SafetyReason,
    double TractorAxleE,
    double TractorAxleN,
    double TractorHeadingRad,
    double GroundSpeedMs,
    double TractorYawRateRadS,
    double EstimatedWheelAngleDeg,
    double TractorRollRad,
    double TractorPitchRad,
    double TractorRearSlipRad,
    double TractorRearSlipResidualRad,
    double SteeringEfficiencyEta,
    SteeringSlipEstimate SteeringSlip,
    double TankAxleE,
    double TankAxleN,
    double TankHeadingRad,
    double TankSlipRad,
    double ImplementAxleE,
    double ImplementAxleN,
    double ImplementHeadingRad,
    double ImplementYawRateRadS,
    double ImplementSlipRad,
    double ImplementSlipResidualRad,
    double HitchJointAngleRad,
    double SecondHitchJointAngleRad,
    double CrabAngleRad,
    double WorkingPointE,
    double WorkingPointN,
    double WorkingPointHeadingRad,
    ImplementRollSource ActiveRollSource,
    double ImplementRollRad,
    double ImplementPitchRad,
    double ImplementFixAgeSec,
    double TongueLengthResidualM,
    ImplementLookaheadPose Lookahead1s,
    double TractorCentrifugalSlipDelta = 0.0)
{
    private const double RadToDeg = 180.0 / Math.PI;

    public double TractorHeadingDeg => TractorHeadingRad * RadToDeg;
    public double TankHeadingDeg => TankHeadingRad * RadToDeg;
    public double ImplementHeadingDeg => ImplementHeadingRad * RadToDeg;
    public double WorkingPointHeadingDeg => WorkingPointHeadingRad * RadToDeg;
    public double HitchJointAngleDeg => HitchJointAngleRad * RadToDeg;
    public double SecondHitchJointAngleDeg => SecondHitchJointAngleRad * RadToDeg;
    public double CrabAngleDeg => CrabAngleRad * RadToDeg;
    public double TractorRearSlipDeg => TractorRearSlipRad * RadToDeg;
    public double ImplementSlipDeg => ImplementSlipRad * RadToDeg;
    public double TractorRollDeg => TractorRollRad * RadToDeg;
    public double TractorPitchDeg => TractorPitchRad * RadToDeg;
    public double ImplementRollDeg => ImplementRollRad * RadToDeg;
    public double ImplementPitchDeg => ImplementPitchRad * RadToDeg;
}

/// <summary>
/// Configuration parameters for <see cref="ImplementStateEstimator"/>.
/// </summary>
public sealed record ImplementEstimatorOptions
{
    /// <summary>Default lookahead prediction horizon in seconds (1.0 s).</summary>
    public double LookaheadHorizonSec { get; init; } = 1.0;

    /// <summary>Maximum allowed implement fix dropout duration in seconds before disengaging AutoSteer (0.30 s).</summary>
    public double MaxImplementFixDropoutSec { get; init; } = 0.30;

    /// <summary>Maximum allowed tractor fix dropout duration in seconds before disengaging AutoSteer (0.30 s).</summary>
    public double MaxTractorFixDropoutSec { get; init; } = 0.30;

    /// <summary>Maximum plausible roll or pitch angle in degrees before tripping safety stop (35.0 deg).</summary>
    public double MaxPlausibleRollDeg { get; init; } = 35.0;

    /// <summary>Maximum plausible hitch-to-implement tongue distance error (m) before tripping runaway error.</summary>
    public double MaxPlausibleTongueErrorM { get; init; } = 1.50;

    /// <summary>Maximum bound on unmodeled sideslip residual in radians (~20 deg).</summary>
    public double MaxSlipResidualRad { get; init; } = 0.35;

    /// <summary>True when a dedicated IMU / dual-antenna roll sensor is fitted on the implement.</summary>
    public bool HasDedicatedImplementRoll { get; init; } = false;

    /// <summary>
    /// Whether an implement GNSS receiver is expected. Null defaults to required for jointed implements
    /// (Trailing, TowBetweenTractor) and optional for mounted implements (unless a fix is received).
    /// </summary>
    public bool? ExpectImplementReceiver { get; init; } = null;

    /// <summary>
    /// True only if the implement receiver provides dual-antenna true body heading.
    /// False (default) computes hitch and implement angles strictly from GPS positions and tongue geometry.
    /// </summary>
    public bool ImplementHasDualHeading { get; init; } = false;

    // Nominal physics parameters (used as baseline before/alongside real-time slip residual estimation)
    public SlipParameters TractorSlipParams { get; init; } = SlipParameters.NominalTractorRear;
    public SlipParameters TankSlipParams { get; init; } = SlipParameters.NominalTrailingTool;
    public SlipParameters ImplementSlipParams { get; init; } = SlipParameters.NominalTrailingTool;

    // 10 Hz reference measurement noise standard deviations (automatically rate-scaled across 10/20/50+ Hz)
    public double TractorPositionNoiseStdM { get; init; } = 0.015;
    public double ImplementPositionNoiseStdM { get; init; } = 0.018;
    public double TractorHeadingNoiseStdDeg { get; init; } = 0.12;
    public double SpeedNoiseStdMs { get; init; } = 0.03;

    // Continuous-time process noise spectral densities
    public double PositionProcessVarM2S { get; init; } = 0.0004;
    public double HeadingProcessVarRad2S { get; init; } = 0.00015;
    public double SpeedProcessVarM2S3 { get; init; } = 0.04;
    public double TractorSlipProcessVarRad2S { get; init; } = 0.00008;
    public double ImplementHeadingProcessVarRad2S { get; init; } = 0.00025;
    public double ImplementSlipProcessVarRad2S { get; init; } = 0.00012;

    public SteeringSlipEstimatorOptions? SteeringSlipOptions { get; init; }

    /// <summary>Enables automatic in-place healing of <see cref="FieldTerrainGrid"/> when sustained ground changes are observed (default true).</summary>
    public bool EnableAutoMapHealing { get; init; } = true;

    /// <summary>Optional configuration for <see cref="LiveMapCheckService"/>.</summary>
    public LiveMapCheckOptions? MapCheckOptions { get; init; }

    /// <summary>Optional configuration for <see cref="TerrainMapHealer"/>.</summary>
    public TerrainMapHealerOptions? MapHealerOptions { get; init; }
}

/// <summary>
/// Multi-rate Extended Kalman Filter (EKF) fusing tractor and implement GNSS receivers,
/// estimating real-time joint angles, rear-axle and implement sideslip, and front steering slip eta,
/// and predicting the short-term (1.0 s) implement trajectory ahead of time.
/// </summary>
public interface IImplementStateEstimator
{
    KinematicChainConfig ChainConfig { get; }
    ImplementEstimatorOptions Options { get; }
    ImplementEstimatorSnapshot Current { get; }
    ITractorTrackMemory TrackMemory { get; }
    ILiveMapCheckService MapCheckService { get; }
    ITerrainMapHealer MapHealer { get; }

    void Reset();
    void Reset(bool clearLearnedModel);
    void ResetLearnedModel();

    void ApplyLearnedSlipModel(
        in SlipCoefficients tractorSlip,
        in SlipCoefficients implementSlip,
        double? learnedSteeringEta = null,
        double learnedEtaConfidence = 0.0,
        SlipCoefficients? tankSlip = null,
        SparseGpSlipModel? tractorGp = null,
        SparseGpSlipModel? implementGp = null);

    /// <summary>Flushes any confirmed terrain map healing updates waiting in the end-of-pass lag buffer.</summary>
    int FlushMapHealing(FieldTerrainGrid? grid = null);

    ImplementEstimatorSnapshot Update(
        SimulatedReceiverFix tractorFix,
        SimulatedReceiverFix? implementFix,
        double? commandedSteerAngleDeg = 0.0,
        double? wheelAngleSensorDeg = null,
        double? tractorImuYawRateRadS = null,
        double? implementImuYawRateRadS = null,
        ITerrainSurface? terrainMap = null);

    ImplementEstimatorSnapshot UpdateTractorFix(
        SimulatedReceiverFix tractorFix,
        double? commandedSteerAngleDeg = 0.0,
        double? wheelAngleSensorDeg = null,
        double? tractorImuYawRateRadS = null,
        ITerrainSurface? terrainMap = null);

    ImplementEstimatorSnapshot UpdateImplementFix(
        SimulatedReceiverFix implementFix,
        double? implementImuYawRateRadS = null,
        ITerrainSurface? terrainMap = null);

    ImplementLookaheadPose PredictAhead(
        double horizonSec,
        double? commandedSteerAngleDeg = null,
        ITerrainSurface? terrainMap = null);

    ImplementEstimatorSnapshot UpdateFromGpsData(
        GpsData tractorData,
        GpsData? implementData = null,
        double? commandedSteerAngleDeg = 0.0,
        double? wheelAngleSensorDeg = null,
        ITerrainSurface? terrainMap = null);
}

/// <summary>
/// Zero-allocation 9-state continuous-discrete Extended Kalman Filter for predictive passive implement steering.
/// State vector x = [TractorE, TractorN, TractorHeading, Speed, dBetaR, TankHeading, dBetaTank, ImplHeading, dBetaI].
/// </summary>
public sealed class ImplementStateEstimator : IImplementStateEstimator
{
    private const int StateDim = 10;
    private const int IdxEt = 0;
    private const int IdxNt = 1;
    private const int IdxThetaT = 2;
    private const int IdxSpeed = 3;
    private const int IdxDBetaR = 4;
    private const int IdxPsiTank = 5;
    private const int IdxDBetaTank = 6;
    private const int IdxPsiImpl = 7;
    private const int IdxDBetaImpl = 8;
    private const int IdxDKcR = 9;

    private const double DegToRad = Math.PI / 180.0;

    private readonly KinematicChainConfig _config;
    private readonly ImplementEstimatorOptions _options;
    private readonly ITractorTrackMemory _trackMemory;
    private readonly IBorrowedRollService _borrowedRollService;
    private readonly ILiveMapCheckService _mapCheckService;
    private readonly ITerrainMapHealer _mapHealer;
    private readonly SteeringSlipEstimator _steeringSlipEstimator;
    private FieldTerrainGrid? _lastHealableGrid;

    private SlipCoefficients _activeTractorSlip;
    private SlipCoefficients _activeTankSlip;
    private SlipCoefficients _activeImplementSlip;
    private SparseGpSlipModel? _activeTractorGp;
    private SparseGpSlipModel? _activeImplementGp;
    private double _lastAppliedTractorGpResidualRad;
    private double _lastAppliedImplGpResidualRad;

    // Pre-allocated EKF arrays (zero heap allocations per update)
    private readonly double[] _x = new double[StateDim];
    private readonly double[] _P = new double[StateDim * StateDim];
    private readonly double[] _F = new double[StateDim * StateDim];
    private readonly double[] _FP = new double[StateDim * StateDim];
    private readonly double[] _PNext = new double[StateDim * StateDim];
    private readonly double[] _h = new double[StateDim];
    private readonly double[] _ph = new double[StateDim];
    private readonly double[] _k = new double[StateDim];
    private readonly double[] _M = new double[StateDim * StateDim];
    private readonly double[] _mh = new double[StateDim];

    private readonly double _maxPlausibleRollRad;
    private readonly double _tractorPosVar10Hz;
    private readonly double _implPosVar10Hz;
    private readonly double _tractorHeadingVar10Hz;
    private readonly double _speedVar10Hz;

    private bool _hasTractorFix;
    private bool _hasImplementFix;
    private bool _everReceivedImplementFix;
    private long _lastFilterEpochMs;
    private long _lastTractorEpochMs;
    private long _lastValidImplementEpochMs;

    private double _filteredTractorRollRad;
    private double _filteredTractorPitchRad;
    private double _resolvedImplementRollRad;
    private double _resolvedImplementPitchRad;
    private ImplementRollSource _activeRollSource = ImplementRollSource.None;
    private bool _rollOperatorWarning;
    private bool _rollDisengage;
    private string _rollReason = string.Empty;

    private double? _lastCommandedSteerDeg = 0.0;
    private double _derivedYawRateRadS;
    private bool _hasDerivedYawRate;
    private double _prevRawTractorHeadingRad;
    private double _activeTractorYawRateRadS;
    private double _activeImplementYawRateRadS;
    private double _lastTongueResidualM;
    private bool _tractorRtkHealthy;

    private ImplementEstimatorSnapshot _currentSnapshot;

    public ImplementStateEstimator(
        KinematicChainConfig config,
        ImplementEstimatorOptions? options = null,
        ITractorTrackMemory? trackMemory = null,
        IBorrowedRollService? borrowedRollService = null,
        ILiveMapCheckService? mapCheckService = null,
        ITerrainMapHealer? mapHealer = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _options = options ?? new ImplementEstimatorOptions();
        _trackMemory = trackMemory ?? new TractorTrackSpatialMemory();
        _borrowedRollService = borrowedRollService ?? new BorrowedRollService(new BorrowedRollOptions
        {
            MaxPlausibleRollDeg = _options.MaxPlausibleRollDeg
        });
        _mapCheckService = mapCheckService ?? new LiveMapCheckService(_options.MapCheckOptions);
        _mapHealer = mapHealer ?? new TerrainMapHealer(_options.MapHealerOptions);
        _steeringSlipEstimator = new SteeringSlipEstimator(_config, _options.SteeringSlipOptions);

        _maxPlausibleRollRad = Math.Max(5.0, _options.MaxPlausibleRollDeg) * DegToRad;
        _tractorPosVar10Hz = Math.Max(1e-6, _options.TractorPositionNoiseStdM * _options.TractorPositionNoiseStdM);
        _implPosVar10Hz = Math.Max(1e-6, _options.ImplementPositionNoiseStdM * _options.ImplementPositionNoiseStdM);
        double thStdRad = Math.Max(0.01, _options.TractorHeadingNoiseStdDeg) * DegToRad;
        _tractorHeadingVar10Hz = thStdRad * thStdRad;
        _speedVar10Hz = Math.Max(1e-5, _options.SpeedNoiseStdMs * _options.SpeedNoiseStdMs);

        Reset(clearLearnedModel: true);
    }

    public KinematicChainConfig ChainConfig => _config;
    public ImplementEstimatorOptions Options => _options;
    public ImplementEstimatorSnapshot Current => _currentSnapshot;
    public ITractorTrackMemory TrackMemory => _trackMemory;
    public ILiveMapCheckService MapCheckService => _mapCheckService;
    public ITerrainMapHealer MapHealer => _mapHealer;
    public SteeringSlipEstimator SteeringSlip => _steeringSlipEstimator;
    public SlipCoefficients ActiveTractorSlip => _activeTractorSlip;
    public SlipCoefficients ActiveTankSlip => _activeTankSlip;
    public SlipCoefficients ActiveImplementSlip => _activeImplementSlip;

    public int FlushMapHealing(FieldTerrainGrid? grid = null) =>
        _mapHealer.FlushPass(grid ?? _lastHealableGrid);

    public void Reset() => Reset(clearLearnedModel: false);

    public void ResetLearnedModel()
    {
        _activeTractorSlip = SlipCoefficients.FromParameters(_options.TractorSlipParams);
        _activeTankSlip = SlipCoefficients.FromParameters(_options.TankSlipParams);
        _activeImplementSlip = SlipCoefficients.FromParameters(_options.ImplementSlipParams);
        _activeTractorGp = null;
        _activeImplementGp = null;
        _lastAppliedTractorGpResidualRad = 0.0;
        _lastAppliedImplGpResidualRad = 0.0;
        _x[IdxDKcR] = 0.0;
        _steeringSlipEstimator.SetLearnedBaseline(_steeringSlipEstimator.Options.InitialEta, 0.0);
    }

    public void ApplyLearnedSlipModel(
        in SlipCoefficients tractorSlip,
        in SlipCoefficients implementSlip,
        double? learnedSteeringEta = null,
        double learnedEtaConfidence = 0.0,
        SlipCoefficients? tankSlip = null,
        SparseGpSlipModel? tractorGp = null,
        SparseGpSlipModel? implementGp = null)
    {
        var newTankSlip = tankSlip ?? _activeTankSlip;
        double prevTrGpRes = _lastAppliedTractorGpResidualRad;
        double prevImGpRes = _lastAppliedImplGpResidualRad;
        _activeTractorGp = tractorGp;
        _activeImplementGp = implementGp;

        if (_hasTractorFix)
        {
            double speed = _x[IdxSpeed];
            double maxRes = _options.MaxSlipResidualRad;
            double rT = _activeTractorYawRateRadS;
            double kappaT = Math.Abs(speed) > 0.05 ? (rT / speed) : 0.0;

            double newDKc = Math.Clamp(
                _x[IdxDKcR] - (tractorSlip.Kc - _activeTractorSlip.Kc),
                0.001 - tractorSlip.Kc,
                0.065 - tractorSlip.Kc);
            var oldEff = _activeTractorSlip with { Kc = Math.Clamp(_activeTractorSlip.Kc + _x[IdxDKcR], 0.001, 0.065) };
            var newEff = tractorSlip with { Kc = Math.Clamp(tractorSlip.Kc + newDKc, 0.001, 0.065) };

            double oldBetaR = ImplementSlipPhysics.CalculateSlipAngle(
                in oldEff, _filteredTractorRollRad, _filteredTractorPitchRad, speed, kappaT) + prevTrGpRes;
            double newBetaR = EvaluateTractorSlipModel(
                in newEff, _filteredTractorRollRad, _filteredTractorPitchRad, speed, kappaT, out double newTrGpRes);
            _x[IdxDBetaR] = Math.Clamp(_x[IdxDBetaR] - (newBetaR - oldBetaR), -maxRes, maxRes);
            _x[IdxDKcR] = newDKc;
            _lastAppliedTractorGpResidualRad = newTrGpRes;

            double sinTh = Math.Sin(_x[IdxThetaT]);
            double cosTh = Math.Cos(_x[IdxThetaT]);
            double betaRTotal = Math.Clamp(newBetaR + _x[IdxDBetaR], -0.785398, 0.785398);
            double vE = speed * Math.Sin(_x[IdxThetaT] + betaRTotal);
            double vN = speed * Math.Cos(_x[IdxThetaT] + betaRTotal);
            double vH1E = vE - _config.TractorHitchLength * rT * cosTh;
            double vH1N = vN + _config.TractorHitchLength * rT * sinTh;
            double vH1 = Math.Sqrt(vH1E * vH1E + vH1N * vH1N);

            if (_config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
            {
                double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
                double oldBetaI = ImplementSlipPhysics.CalculateSlipAngle(
                    _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH1, implKappa) + prevImGpRes;
                double newBetaI = EvaluateImplementSlipModel(
                    implementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH1, implKappa, out double newImGpRes);
                _x[IdxDBetaImpl] = Math.Clamp(_x[IdxDBetaImpl] - (newBetaI - oldBetaI), -maxRes, maxRes);
                _lastAppliedImplGpResidualRad = newImGpRes;

                if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor && tankSlip.HasValue)
                {
                    double oldBetaTank = ImplementSlipPhysics.CalculateSlipAngle(
                        _activeTankSlip, _filteredTractorRollRad, _filteredTractorPitchRad, vH1, implKappa);
                    double newBetaTank = ImplementSlipPhysics.CalculateSlipAngle(
                        newTankSlip, _filteredTractorRollRad, _filteredTractorPitchRad, vH1, implKappa);
                    _x[IdxDBetaTank] = Math.Clamp(_x[IdxDBetaTank] - (newBetaTank - oldBetaTank), -maxRes, maxRes);
                }
            }
            else
            {
                _lastAppliedImplGpResidualRad = 0.0;
            }
        }
        else
        {
            _lastAppliedTractorGpResidualRad = 0.0;
            _lastAppliedImplGpResidualRad = 0.0;
        }

        _activeTractorSlip = tractorSlip;
        _activeImplementSlip = implementSlip;
        _activeTankSlip = newTankSlip;

        if (learnedSteeringEta.HasValue)
        {
            _steeringSlipEstimator.SetLearnedBaseline(learnedSteeringEta.Value, learnedEtaConfidence);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double EvaluateTractorSlipModel(
        in SlipCoefficients coeffs,
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature,
        out double gpResidualRad)
    {
        double lin = ImplementSlipPhysics.CalculateSlipAngle(in coeffs, crossSlopeRad, gradeRad, speedMs, curvature);
        var gp = _activeTractorGp;
        if (gp is null || !gp.IsGateEligibleFast)
        {
            gpResidualRad = 0.0;
            return lin;
        }
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(crossSlopeRad, gradeRad, speedMs, curvature);
        var feat = GpSlipFeatures.FromBasis(in basis, speedMs);
        var gated = gp.PredictGated(in feat, in basis, lin);
        gpResidualRad = gated.GatedResidualRad;
        return gated.BoundedTotalSlipRad;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double EvaluateImplementSlipModel(
        in SlipCoefficients coeffs,
        double crossSlopeRad,
        double gradeRad,
        double speedMs,
        double curvature,
        out double gpResidualRad)
    {
        double lin = ImplementSlipPhysics.CalculateSlipAngle(in coeffs, crossSlopeRad, gradeRad, speedMs, curvature);
        var gp = _activeImplementGp;
        if (gp is null || !gp.IsGateEligibleFast)
        {
            gpResidualRad = 0.0;
            return lin;
        }
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(crossSlopeRad, gradeRad, speedMs, curvature);
        var feat = GpSlipFeatures.FromBasis(in basis, speedMs);
        var gated = gp.PredictGated(in feat, in basis, lin);
        gpResidualRad = gated.GatedResidualRad;
        return gated.BoundedTotalSlipRad;
    }

    public void Reset(bool clearLearnedModel)
    {
        if (clearLearnedModel)
        {
            _activeTractorSlip = SlipCoefficients.FromParameters(_options.TractorSlipParams);
            _activeTankSlip = SlipCoefficients.FromParameters(_options.TankSlipParams);
            _activeImplementSlip = SlipCoefficients.FromParameters(_options.ImplementSlipParams);
            _activeTractorGp = null;
            _activeImplementGp = null;
            _lastAppliedTractorGpResidualRad = 0.0;
            _lastAppliedImplGpResidualRad = 0.0;
        }

        Array.Clear(_x, 0, _x.Length);
        InitDefaultCovariance();

        _steeringSlipEstimator.Reset(initialWheelAngleDeg: null, clearLearnedBaseline: clearLearnedModel);
        _trackMemory.Reset();
        _mapCheckService.Reset();
        _mapHealer.Reset();
        _lastHealableGrid = null;

        _hasTractorFix = false;
        _hasImplementFix = false;
        _everReceivedImplementFix = false;
        _lastFilterEpochMs = 0;
        _lastTractorEpochMs = 0;
        _lastValidImplementEpochMs = 0;

        _filteredTractorRollRad = 0.0;
        _filteredTractorPitchRad = 0.0;
        _resolvedImplementRollRad = 0.0;
        _resolvedImplementPitchRad = 0.0;
        _activeRollSource = ImplementRollSource.None;
        _rollOperatorWarning = false;
        _rollDisengage = false;
        _rollReason = string.Empty;

        _lastCommandedSteerDeg = 0.0;
        _derivedYawRateRadS = 0.0;
        _hasDerivedYawRate = false;
        _prevRawTractorHeadingRad = 0.0;
        _activeTractorYawRateRadS = 0.0;
        _activeImplementYawRateRadS = 0.0;
        _lastTongueResidualM = 0.0;
        _tractorRtkHealthy = false;

        _currentSnapshot = new ImplementEstimatorSnapshot(
            TimestampEpochMs: 0,
            HealthStatus: EstimatorHealthStatus.Uninitialized,
            IsValid: false,
            ShouldDisengageAutoSteer: false,
            OperatorWarningRequired: false,
            SafetyReason: "Waiting for initial GNSS fixes",
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            _steeringSlipEstimator.Eta,
            _steeringSlipEstimator.Current,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0,
            ImplementRollSource.None,
            0, 0, 0, 0,
            default);
    }

    public ImplementEstimatorSnapshot Update(
        SimulatedReceiverFix tractorFix,
        SimulatedReceiverFix? implementFix,
        double? commandedSteerAngleDeg = 0.0,
        double? wheelAngleSensorDeg = null,
        double? tractorImuYawRateRadS = null,
        double? implementImuYawRateRadS = null,
        ITerrainSurface? terrainMap = null)
    {
        if (implementFix.HasValue && implementFix.Value.UtcEpochMs < tractorFix.UtcEpochMs)
        {
            // Process strictly in chronological receiver timestamp order
            ProcessImplementFixInternal(implementFix.Value, implementImuYawRateRadS);
            ProcessTractorFixInternal(tractorFix, commandedSteerAngleDeg, wheelAngleSensorDeg, tractorImuYawRateRadS, terrainMap);
        }
        else
        {
            ProcessTractorFixInternal(tractorFix, commandedSteerAngleDeg, wheelAngleSensorDeg, tractorImuYawRateRadS, terrainMap);
            if (implementFix.HasValue)
            {
                ProcessImplementFixInternal(implementFix.Value, implementImuYawRateRadS);
            }
        }

        _currentSnapshot = BuildSnapshot(_lastFilterEpochMs, terrainMap);
        return _currentSnapshot;
    }

    public ImplementEstimatorSnapshot UpdateTractorFix(
        SimulatedReceiverFix tractorFix,
        double? commandedSteerAngleDeg = 0.0,
        double? wheelAngleSensorDeg = null,
        double? tractorImuYawRateRadS = null,
        ITerrainSurface? terrainMap = null)
    {
        ProcessTractorFixInternal(tractorFix, commandedSteerAngleDeg, wheelAngleSensorDeg, tractorImuYawRateRadS, terrainMap);
        _currentSnapshot = BuildSnapshot(_lastFilterEpochMs, terrainMap);
        return _currentSnapshot;
    }

    public ImplementEstimatorSnapshot UpdateImplementFix(
        SimulatedReceiverFix implementFix,
        double? implementImuYawRateRadS = null,
        ITerrainSurface? terrainMap = null)
    {
        ProcessImplementFixInternal(implementFix, implementImuYawRateRadS);
        _currentSnapshot = BuildSnapshot(_lastFilterEpochMs, terrainMap);
        return _currentSnapshot;
    }

    /// <summary>
    /// Converts a live <see cref="GpsData"/> receiver packet into a <see cref="SimulatedReceiverFix"/>
    /// with 3D attitude-compensated ground elevation.
    /// </summary>
    public static SimulatedReceiverFix ToReceiverFix(
        GpsData data,
        double antennaHeightM,
        bool hasRollSensor = true)
    {
        ArgumentNullException.ThrowIfNull(data);

        long epochMs = data.UtcEpochMs > 0
            ? data.UtcEpochMs
            : new DateTimeOffset(data.Timestamp).ToUnixTimeMilliseconds();

        double headingRad = ImplementJointGeometry.NormalizeAngle(data.CurrentPosition.Heading * DegToRad);
        double rollRad = hasRollSensor ? data.ImuRoll * DegToRad : 0.0;
        double pitchRad = hasRollSensor ? data.ImuPitch * DegToRad : 0.0;
        double verticalHeight = antennaHeightM * Math.Cos(rollRad) * Math.Cos(pitchRad);
        double groundElevM = data.CurrentPosition.Altitude - verticalHeight;
        bool isRtkFixed = data.IsValid && data.FixQuality == 4;

        return new SimulatedReceiverFix(
            epochMs,
            data.CurrentPosition.Easting,
            data.CurrentPosition.Northing,
            data.CurrentPosition.Altitude,
            groundElevM,
            headingRad,
            rollRad,
            pitchRad,
            data.CurrentPosition.Speed,
            isRtkFixed,
            hasRollSensor ? ImplementRollSource.Sensor : ImplementRollSource.None,
            HasDualHeading: data.HasDualHeading);
    }

    /// <summary>
    /// Updates the estimator directly from live <see cref="GpsData"/> packets (e.g. $PANDA / $PAOGI / $KSXT).
    /// </summary>
    public ImplementEstimatorSnapshot UpdateFromGpsData(
        GpsData tractorData,
        GpsData? implementData = null,
        double? commandedSteerAngleDeg = 0.0,
        double? wheelAngleSensorDeg = null,
        ITerrainSurface? terrainMap = null)
    {
        var tFix = ToReceiverFix(tractorData, _config.TractorAntennaHeight, hasRollSensor: tractorData.RollValid);
        double? tractorYawRadS = (tractorData.ImuValid && Math.Abs(tractorData.ImuYawRate) < 360.0)
            ? tractorData.ImuYawRate * DegToRad
            : null;

        SimulatedReceiverFix? iFix = null;
        double? implYawRadS = null;
        if (implementData is not null)
        {
            bool implHasRoll = implementData.RollValid &&
                               (_options.HasDedicatedImplementRoll || implementData.ImuValid || implementData.HasDualHeading);
            iFix = ToReceiverFix(implementData, _config.ImplementAntennaHeight, hasRollSensor: implHasRoll);
            if (implementData.ImuValid && Math.Abs(implementData.ImuYawRate) < 360.0)
            {
                implYawRadS = implementData.ImuYawRate * DegToRad;
            }
        }

        return Update(
            tFix,
            iFix,
            commandedSteerAngleDeg,
            wheelAngleSensorDeg,
            tractorYawRadS,
            implYawRadS,
            terrainMap);
    }

    public ImplementLookaheadPose PredictAhead(
        double horizonSec,
        double? commandedSteerAngleDeg = null,
        ITerrainSurface? terrainMap = null)
    {
        if (!_hasTractorFix)
        {
            return default;
        }

        double clampedHorizon = Math.Clamp(horizonSec, 0.0, 5.0);
        double tractorE = _x[IdxEt];
        double tractorN = _x[IdxNt];
        double tractorHeading = _x[IdxThetaT];
        double speed = _x[IdxSpeed];
        double dBetaR = _x[IdxDBetaR];
        double psiTank = _x[IdxPsiTank];
        double dBetaTank = _x[IdxDBetaTank];
        double psiImpl = _x[IdxPsiImpl];
        double dBetaImpl = _x[IdxDBetaImpl];

        var (initTankE, initTankN, initImplE, initImplN) = ComputeChainAxlePositions(
            tractorE, tractorN, tractorHeading, psiTank, psiImpl);
        if (clampedHorizon <= 1e-6)
        {
            var (wp0E, wp0N, wp0H) = ImplementJointGeometry.ComputeWorkingPoint(
                _config, tractorE, tractorN, tractorHeading, initImplE, initImplN, psiImpl);
            return new ImplementLookaheadPose(
                0.0,
                tractorE, tractorN, tractorHeading,
                initTankE, initTankN, psiTank,
                initImplE, initImplN, psiImpl,
                wp0E, wp0N, wp0H);
        }

        double wheelDeg = _steeringSlipEstimator.EstimatedWheelAngleDeg;
        double? effectiveCmdSteer = commandedSteerAngleDeg ?? _lastCommandedSteerDeg;
        double eta = _steeringSlipEstimator.Eta;
        double wheelbase = Math.Max(0.2, _config.Wheelbase);
        double maxSteer = _config.MaxSteerAngleDeg;
        double lagTau = Math.Max(0.001, _config.SteerLagSeconds);

        double mapWeight = 0.0;
        if (terrainMap is not null)
        {
            mapWeight = _mapCheckService.TotalMappedSamples > 0
                ? MapSlopePreview.ComputeEffectiveTrust(_mapCheckService.LastResult)
                : 1.0;
        }
        bool trustMap = terrainMap is not null && mapWeight > 0.01;

        var currentTractorSlope = new GroundSlope(0.0, _filteredTractorRollRad, _filteredTractorPitchRad);
        var currentImplSlope = new GroundSlope(0.0, _resolvedImplementRollRad, _resolvedImplementPitchRad);

        int steps = Math.Max(1, (int)Math.Ceiling(clampedHorizon / 0.02));
        double subDt = clampedHorizon / steps;
        double maxWheelStep = _config.SteerRateLimitDegS * subDt;

        double tankAxleE = initTankE;
        double tankAxleN = initTankN;
        double implAxleE = initImplE;
        double implAxleN = initImplN;
        double implYawRate = _activeImplementYawRateRadS;
        bool useTrGp = _activeTractorGp is { IsGateEligibleFast: true };
        bool useImGp = _activeImplementGp is { IsGateEligibleFast: true };
        double cachedTrGpRes = 0.0;
        double cachedImGpRes = 0.0;

        for (int i = 0; i < steps; i++)
        {
            double tractorYawRate;
            if (effectiveCmdSteer.HasValue)
            {
                double cmdClamped = Math.Clamp(effectiveCmdSteer.Value, -maxSteer, maxSteer);
                double wantStep = (cmdClamped - wheelDeg) * Math.Min(1.0, subDt / lagTau);
                wheelDeg += Math.Clamp(wantStep, -maxWheelStep, maxWheelStep);
                tractorYawRate = eta * (speed / wheelbase) * Math.Tan(wheelDeg * DegToRad);
            }
            else
            {
                tractorYawRate = _activeTractorYawRateRadS;
            }

            GroundSlope tSlope = currentTractorSlope;
            if (trustMap && terrainMap is not null && mapWeight > 0.01)
            {
                if (terrainMap is ITerrainGridSurface tGrid)
                {
                    if (tGrid.TryGetSlopeAt(tractorE, tractorN, tractorHeading, out var mSlope))
                    {
                        tSlope = new GroundSlope(
                            mSlope.ElevationM,
                            currentTractorSlope.CrossSlopeRad * (1.0 - mapWeight) + mSlope.CrossSlopeRad * mapWeight,
                            currentTractorSlope.GradeRad * (1.0 - mapWeight) + mSlope.GradeRad * mapWeight);
                    }
                }
                else
                {
                    var mSlope = terrainMap.GetSlopeAt(tractorE, tractorN, tractorHeading);
                    tSlope = new GroundSlope(
                        mSlope.ElevationM,
                        currentTractorSlope.CrossSlopeRad * (1.0 - mapWeight) + mSlope.CrossSlopeRad * mapWeight,
                        currentTractorSlope.GradeRad * (1.0 - mapWeight) + mSlope.GradeRad * mapWeight);
                }
            }

            double kappaT = Math.Abs(speed) > 0.05 ? (tractorYawRate / speed) : 0.0;
            var effTractorSlip = _activeTractorSlip with { Kc = Math.Clamp(_activeTractorSlip.Kc + _x[IdxDKcR], 0.001, 0.065) };
            double betaRLin = ImplementSlipPhysics.CalculateSlipAngle(
                in effTractorSlip, tSlope.CrossSlopeRad, tSlope.GradeRad, speed, kappaT);
            if (useTrGp && i % 5 == 0)
            {
                var trBasis = ImplementSlipPhysics.ComputeBasisFeatures(tSlope.CrossSlopeRad, tSlope.GradeRad, speed, kappaT);
                var trFeat = GpSlipFeatures.FromBasis(in trBasis, speed);
                cachedTrGpRes = _activeTractorGp!.PredictGatedResidual(in trFeat, in trBasis, betaRLin);
            }
            double betaR = Math.Clamp(betaRLin + cachedTrGpRes + dBetaR, -0.785398, 0.785398);

            double travelDir = tractorHeading + betaR;
            double vE = speed * Math.Sin(travelDir);
            double vN = speed * Math.Cos(travelDir);

            tractorE += vE * subDt;
            tractorN += vN * subDt;
            tractorHeading = ImplementJointGeometry.NormalizeAngle(tractorHeading + tractorYawRate * subDt);

            double sinTh = Math.Sin(tractorHeading);
            double cosTh = Math.Cos(tractorHeading);
            double hitchE = tractorE - sinTh * _config.TractorHitchLength;
            double hitchN = tractorN - cosTh * _config.TractorHitchLength;

            double vHitchE = vE - _config.TractorHitchLength * tractorYawRate * cosTh;
            double vHitchN = vN + _config.TractorHitchLength * tractorYawRate * sinTh;
            double vHitch = Math.Sqrt(vHitchE * vHitchE + vHitchN * vHitchN);
            double thetaHitch = Math.Atan2(vHitchE, vHitchN);

            switch (_config.LinkageType)
            {
                case ImplementLinkageType.FrontMounted:
                case ImplementLinkageType.RearMounted:
                {
                    psiImpl = tractorHeading;
                    implYawRate = tractorYawRate;
                    var (mWpE, mWpN, _) = ImplementJointGeometry.ComputeWorkingPoint(
                        _config, tractorE, tractorN, tractorHeading, 0.0, 0.0, tractorHeading);
                    implAxleE = mWpE;
                    implAxleN = mWpN;
                    break;
                }

                case ImplementLinkageType.Trailing:
                {
                    GroundSlope iSlope = ResolvePreviewSlope(
                        implAxleE, implAxleN, psiImpl, currentImplSlope, terrainMap, trustMap, mapWeight);
                    double implKappa = Math.Abs(speed) > 0.05 ? (implYawRate / speed) : 0.0;
                    double betaILin = ImplementSlipPhysics.CalculateSlipAngle(
                        in _activeImplementSlip, iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch, implKappa);
                    if (useImGp && i % 5 == 0)
                    {
                        var imBasis = ImplementSlipPhysics.ComputeBasisFeatures(iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch, implKappa);
                        var imFeat = GpSlipFeatures.FromBasis(in imBasis, vHitch);
                        cachedImGpRes = _activeImplementGp!.PredictGatedResidual(in imFeat, in imBasis, betaILin);
                    }
                    double betaI = Math.Clamp(betaILin + cachedImGpRes + dBetaImpl, -0.785398, 0.785398);

                    double b = Math.Max(0.1, _config.ImplementHitchLength);
                    double dotPsi = (vHitch / b) * Math.Sin(thetaHitch - psiImpl - betaI);
                    implYawRate = dotPsi;
                    psiImpl = ImplementJointGeometry.NormalizeAngle(psiImpl + dotPsi * subDt);

                    implAxleE = hitchE - Math.Sin(psiImpl) * b;
                    implAxleN = hitchN - Math.Cos(psiImpl) * b;
                    break;
                }

                case ImplementLinkageType.TowBetweenTractor:
                {
                    GroundSlope tankSlope = ResolvePreviewSlope(
                        tankAxleE, tankAxleN, psiTank, currentTractorSlope, terrainMap, trustMap, mapWeight);
                    double tankKappa = Math.Abs(speed) > 0.05 ? (implYawRate / speed) : 0.0;
                    double betaTank = Math.Clamp(
                        ImplementSlipPhysics.CalculateSlipAngle(
                            in _activeTankSlip, tankSlope.CrossSlopeRad, tankSlope.GradeRad, vHitch, tankKappa) + dBetaTank,
                        -0.785398, 0.785398);

                    double bTank = Math.Max(0.1, _config.TankHitchLength);
                    double dotPsiTank = (vHitch / bTank) * Math.Sin(thetaHitch - psiTank - betaTank);
                    psiTank = ImplementJointGeometry.NormalizeAngle(psiTank + dotPsiTank * subDt);

                    double sinTank = Math.Sin(psiTank);
                    double cosTank = Math.Cos(psiTank);
                    tankAxleE = hitchE - sinTank * bTank;
                    tankAxleN = hitchN - cosTank * bTank;
                    double hitch2E = tankAxleE - sinTank * _config.TankRearHitch;
                    double hitch2N = tankAxleN - cosTank * _config.TankRearHitch;

                    double tankTotalLen = bTank + _config.TankRearHitch;
                    double vHitch2E = vHitchE - tankTotalLen * dotPsiTank * cosTank;
                    double vHitch2N = vHitchN + tankTotalLen * dotPsiTank * sinTank;
                    double vHitch2 = Math.Sqrt(vHitch2E * vHitch2E + vHitch2N * vHitch2N);
                    double thetaHitch2 = Math.Atan2(vHitch2E, vHitch2N);

                    GroundSlope iSlope = ResolvePreviewSlope(
                        implAxleE, implAxleN, psiImpl, currentImplSlope, terrainMap, trustMap, mapWeight);
                    double implKappa = Math.Abs(speed) > 0.05 ? (implYawRate / speed) : 0.0;
                    double betaILin = ImplementSlipPhysics.CalculateSlipAngle(
                        in _activeImplementSlip, iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch2, implKappa);
                    if (useImGp && i % 5 == 0)
                    {
                        var imBasis = ImplementSlipPhysics.ComputeBasisFeatures(iSlope.CrossSlopeRad, iSlope.GradeRad, vHitch2, implKappa);
                        var imFeat = GpSlipFeatures.FromBasis(in imBasis, vHitch2);
                        cachedImGpRes = _activeImplementGp!.PredictGatedResidual(in imFeat, in imBasis, betaILin);
                    }
                    double betaI = Math.Clamp(betaILin + cachedImGpRes + dBetaImpl, -0.785398, 0.785398);

                    double bImpl = Math.Max(0.1, _config.ImplementHitchLength);
                    double dotPsiImpl = (vHitch2 / bImpl) * Math.Sin(thetaHitch2 - psiImpl - betaI);
                    implYawRate = dotPsiImpl;
                    psiImpl = ImplementJointGeometry.NormalizeAngle(psiImpl + dotPsiImpl * subDt);

                    implAxleE = hitch2E - Math.Sin(psiImpl) * bImpl;
                    implAxleN = hitch2N - Math.Cos(psiImpl) * bImpl;
                    break;
                }
            }
        }

        var (wpE, wpN, wpHeading) = ImplementJointGeometry.ComputeWorkingPoint(
            _config, tractorE, tractorN, tractorHeading, implAxleE, implAxleN, psiImpl);

        return new ImplementLookaheadPose(
            clampedHorizon,
            tractorE, tractorN, tractorHeading,
            tankAxleE, tankAxleN, psiTank,
            implAxleE, implAxleN, psiImpl,
            wpE, wpN, wpHeading);
    }

    private void ProcessTractorFixInternal(
        SimulatedReceiverFix tractorFix,
        double? commandedSteerAngleDeg,
        double? wheelAngleSensorDeg,
        double? tractorImuYawRateRadS,
        ITerrainSurface? terrainMap)
    {
        _lastCommandedSteerDeg = commandedSteerAngleDeg ?? (wheelAngleSensorDeg.HasValue ? wheelAngleSensorDeg : null);
        if (_hasTractorFix && tractorFix.UtcEpochMs < _lastTractorEpochMs)
        {
            return;
        }
        _tractorRtkHealthy = tractorFix.IsRtkFixed &&
                             double.IsFinite(tractorFix.Easting) &&
                             double.IsFinite(tractorFix.Northing) &&
                             double.IsFinite(tractorFix.HeadingRad);

        bool rollPlausible = tractorFix.RollSource != ImplementRollSource.None &&
                             double.IsFinite(tractorFix.RollRad) &&
                             double.IsFinite(tractorFix.PitchRad) &&
                             Math.Abs(tractorFix.RollRad) <= _maxPlausibleRollRad &&
                             Math.Abs(tractorFix.PitchRad) <= _maxPlausibleRollRad;

        if (!rollPlausible)
        {
            _rollDisengage = true;
            _rollReason = "Tractor roll/pitch attitude lost or exceeds safety bounds";
            if (_tractorRtkHealthy)
            {
                _lastTractorEpochMs = Math.Max(_lastTractorEpochMs, tractorFix.UtcEpochMs);
            }
            _lastFilterEpochMs = Math.Max(_lastFilterEpochMs, tractorFix.UtcEpochMs);
            return;
        }

        // Clear any prior tractor-roll fault unless implement roll is currently faulting
        if (_rollDisengage && _rollReason.StartsWith("Tractor", StringComparison.Ordinal))
        {
            _rollDisengage = false;
            _rollReason = string.Empty;
        }

        if (!_tractorRtkHealthy)
        {
            _lastFilterEpochMs = Math.Max(_lastFilterEpochMs, tractorFix.UtcEpochMs);
            return;
        }

        double tractorDtSec = _hasTractorFix && tractorFix.UtcEpochMs > _lastTractorEpochMs
            ? (tractorFix.UtcEpochMs - _lastTractorEpochMs) * 0.001
            : 0.0;

        // Light attitude smoothing (tau = 0.06 s) to suppress high-frequency IMU vibration without phase lag
        if (!_hasTractorFix || tractorDtSec <= 0.0)
        {
            _filteredTractorRollRad = tractorFix.RollRad;
            _filteredTractorPitchRad = tractorFix.PitchRad;
        }
        else
        {
            double alphaAtt = 1.0 - Math.Exp(-Math.Min(tractorDtSec, 0.5) / 0.06);
            _filteredTractorRollRad += alphaAtt * (tractorFix.RollRad - _filteredTractorRollRad);
            _filteredTractorPitchRad += alphaAtt * (tractorFix.PitchRad - _filteredTractorPitchRad);
        }

        // Update front-wheel steering slip estimator
        if (commandedSteerAngleDeg.HasValue || wheelAngleSensorDeg.HasValue)
        {
            var slipEst = _steeringSlipEstimator.Update(
                tractorDtSec,
                tractorFix.SpeedMs,
                tractorFix.HeadingRad,
                commandedSteerAngleDeg ?? wheelAngleSensorDeg!.Value,
                wheelAngleSensorDeg,
                tractorImuYawRateRadS);

            _activeTractorYawRateRadS = tractorImuYawRateRadS ?? slipEst.EffectiveYawRateRadS;
            _hasDerivedYawRate = false;
        }
        else if (tractorImuYawRateRadS.HasValue && double.IsFinite(tractorImuYawRateRadS.Value))
        {
            _activeTractorYawRateRadS = tractorImuYawRateRadS.Value;
            _hasDerivedYawRate = false;
        }
        else if (_hasTractorFix && tractorDtSec > 1e-5)
        {
            double dH = ImplementJointGeometry.WrapPi(tractorFix.HeadingRad - _prevRawTractorHeadingRad);
            double rawYaw = dH / tractorDtSec;
            double alphaYaw = 1.0 - Math.Exp(-Math.Min(tractorDtSec, 0.5) / 0.15);
            _derivedYawRateRadS = _hasDerivedYawRate
                ? _derivedYawRateRadS + alphaYaw * (rawYaw - _derivedYawRateRadS)
                : rawYaw;
            _hasDerivedYawRate = true;
            _activeTractorYawRateRadS = _derivedYawRateRadS;
        }

        _prevRawTractorHeadingRad = tractorFix.HeadingRad;
        _lastTractorEpochMs = tractorFix.UtcEpochMs;

        // Cold-start initialization on first valid tractor fix
        if (!_hasTractorFix)
        {
            var (initAxleE, initAxleN) = ImplementJointGeometry.DeprojectTractorAntennaToAxle(
                _config, tractorFix.Easting, tractorFix.Northing, tractorFix.HeadingRad, tractorFix.RollRad);
            double h0 = ImplementJointGeometry.NormalizeAngle(tractorFix.HeadingRad);

            _x[IdxEt] = initAxleE;
            _x[IdxNt] = initAxleN;
            _x[IdxThetaT] = h0;
            _x[IdxSpeed] = tractorFix.SpeedMs;
            _x[IdxDBetaR] = 0.0;
            _x[IdxPsiTank] = h0;
            _x[IdxDBetaTank] = 0.0;
            _x[IdxPsiImpl] = h0;
            _x[IdxDBetaImpl] = 0.0;
            _x[IdxDKcR] = 0.0;

            _hasTractorFix = true;
            _lastFilterEpochMs = tractorFix.UtcEpochMs;

            _trackMemory.RecordPose(
                initAxleE, initAxleN, h0,
                _filteredTractorRollRad, _filteredTractorPitchRad,
                tractorFix.GroundElevationM, tractorFix.UtcEpochMs);

            if (terrainMap is not null)
            {
                _mapCheckService.Evaluate(
                    terrainMap, initAxleE, initAxleN, h0,
                    _filteredTractorRollRad, _filteredTractorPitchRad, tractorFix.GroundElevationM);

                if (_options.EnableAutoMapHealing && terrainMap is FieldTerrainGrid initGrid)
                {
                    _lastHealableGrid = initGrid;
                    _mapHealer.Observe(
                        initGrid, initAxleE, initAxleN, h0,
                        _filteredTractorRollRad, _filteredTractorPitchRad, tractorFix.GroundElevationM);
                }
            }

            return;
        }

        // 1. Advance EKF state and covariance to tractorFix.UtcEpochMs
        PredictFilterTo(tractorFix.UtcEpochMs);

        // 2. Apply tractor GNSS measurement updates (rate-scaled covariance)
        double rateScale = 0.10 / Math.Clamp(tractorDtSec > 1e-5 ? tractorDtSec : 0.10, 0.005, 0.15);
        double rPos = _tractorPosVar10Hz * rateScale;
        double rHeading = _tractorHeadingVar10Hz * rateScale;
        double rSpeed = _speedVar10Hz * rateScale;

        ApplyTractorMeasurements(tractorFix, rPos, rHeading, rSpeed);

        // 3. Record fused ground-level tractor rear-axle pose in spatial memory for borrowed implement roll & lookahead
        _trackMemory.RecordPose(
            _x[IdxEt],
            _x[IdxNt],
            _x[IdxThetaT],
            _filteredTractorRollRad,
            _filteredTractorPitchRad,
            tractorFix.GroundElevationM,
            tractorFix.UtcEpochMs);

        // 4. Evaluate live map accuracy first (against unhealed map at tractor axle), then run causal self-healer
        if (terrainMap is not null)
        {
            _mapCheckService.Evaluate(
                terrainMap,
                _x[IdxEt],
                _x[IdxNt],
                _x[IdxThetaT],
                _filteredTractorRollRad,
                _filteredTractorPitchRad,
                tractorFix.GroundElevationM);

            if (_options.EnableAutoMapHealing && terrainMap is FieldTerrainGrid healableGrid)
            {
                _lastHealableGrid = healableGrid;
                _mapHealer.Observe(
                    healableGrid,
                    _x[IdxEt],
                    _x[IdxNt],
                    _x[IdxThetaT],
                    _filteredTractorRollRad,
                    _filteredTractorPitchRad,
                    tractorFix.GroundElevationM);
            }
        }

        // For mounted implements without an implement receiver, sync implement heading & roll with tractor
        if (_config.LinkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted &&
            !_everReceivedImplementFix)
        {
            _x[IdxPsiImpl] = _x[IdxThetaT];
            _activeRollSource = ImplementRollSource.Sensor;
            _resolvedImplementRollRad = _filteredTractorRollRad;
            _resolvedImplementPitchRad = _filteredTractorPitchRad;
            _rollOperatorWarning = false;
        }
    }

    private void ProcessImplementFixInternal(
        SimulatedReceiverFix implementFix,
        double? implementImuYawRateRadS)
    {
        _everReceivedImplementFix = true;

        if (!_hasTractorFix)
        {
            return;
        }

        if (_hasImplementFix && implementFix.UtcEpochMs <= _lastValidImplementEpochMs)
        {
            return;
        }

        bool useDedicatedRoll = _options.HasDedicatedImplementRoll ||
                                implementFix.RollSource == ImplementRollSource.Sensor;
        bool useDualHeading = _options.ImplementHasDualHeading ||
                              implementFix.HasDualHeading;

        if (!implementFix.IsRtkFixed ||
            !double.IsFinite(implementFix.Easting) ||
            !double.IsFinite(implementFix.Northing))
        {
            _lastFilterEpochMs = Math.Max(_lastFilterEpochMs, implementFix.UtcEpochMs);
            return;
        }

        double implDtSec = _hasImplementFix && implementFix.UtcEpochMs > _lastValidImplementEpochMs
            ? (implementFix.UtcEpochMs - _lastValidImplementEpochMs) * 0.001
            : 0.10;

        // 1. Advance EKF state and covariance to implementFix.UtcEpochMs (if newer than current filter epoch)
        PredictFilterTo(implementFix.UtcEpochMs);

        // 2. Resolve implement roll (dedicated sensor vs borrowed from tractor track memory)
        var (_, _, estImplAxleE, estImplAxleN) = ComputeChainAxlePositions(
            _x[IdxEt], _x[IdxNt], _x[IdxThetaT], _x[IdxPsiTank], _x[IdxPsiImpl]);

        bool sensorRollValid = useDedicatedRoll &&
                               implementFix.RollSource == ImplementRollSource.Sensor &&
                               double.IsFinite(implementFix.RollRad) &&
                               Math.Abs(implementFix.RollRad) <= _maxPlausibleRollRad;

        var rollRes = _borrowedRollService.ResolveImplementRoll(
            _trackMemory,
            estImplAxleE,
            estImplAxleN,
            _x[IdxPsiImpl],
            hasDedicatedSensor: useDedicatedRoll,
            sensorRollRad: implementFix.RollRad,
            sensorPitchRad: implementFix.PitchRad,
            sensorRollValid: sensorRollValid);

        _activeRollSource = rollRes.Source;
        _resolvedImplementRollRad = rollRes.RollRad;
        _resolvedImplementPitchRad = rollRes.PitchRad;
        _rollOperatorWarning = rollRes.OperatorWarningRequired;

        if (rollRes.ShouldDisengageAutoSteer)
        {
            _rollDisengage = true;
            _rollReason = rollRes.Reason;
            return;
        }

        _rollDisengage = false;
        _rollReason = string.Empty;

        // 3. Cold-start implement joint initialization on first valid implement fix
        var synthTractorFix = new SimulatedReceiverFix(
            _lastFilterEpochMs,
            ImplementJointGeometry.ProjectTractorAxleToAntenna(_config, _x[IdxEt], _x[IdxNt], _x[IdxThetaT], _filteredTractorRollRad).AntennaE,
            ImplementJointGeometry.ProjectTractorAxleToAntenna(_config, _x[IdxEt], _x[IdxNt], _x[IdxThetaT], _filteredTractorRollRad).AntennaN,
            AltitudeM: 0.0,
            GroundElevationM: 0.0,
            HeadingRad: _x[IdxThetaT],
            RollRad: _filteredTractorRollRad,
            PitchRad: _filteredTractorPitchRad,
            SpeedMs: _x[IdxSpeed],
            IsRtkFixed: true,
            RollSource: ImplementRollSource.Sensor);

        var geom = ImplementJointGeometry.SolveFromReceivers(
            _config,
            synthTractorFix,
            implementFix,
            _borrowedRollService,
            _trackMemory,
            hasDedicatedImplementRoll: useDedicatedRoll,
            priorTankHeadingRad: _hasImplementFix ? _x[IdxPsiTank] : null,
            implementHasDualHeading: useDualHeading);

        _lastTongueResidualM = geom.TongueLengthResidualM;
        _activeRollSource = geom.RollResult.Source;
        _resolvedImplementRollRad = geom.RollResult.RollRad;
        _resolvedImplementPitchRad = geom.RollResult.PitchRad;
        _rollOperatorWarning = geom.RollResult.OperatorWarningRequired;

        if (!geom.IsValid || Math.Abs(_lastTongueResidualM) > _options.MaxPlausibleTongueErrorM)
        {
            _lastValidImplementEpochMs = implementFix.UtcEpochMs;
            return;
        }

        if (!_hasImplementFix)
        {
            _x[IdxPsiTank] = geom.TankHeadingRad;
            _x[IdxPsiImpl] = geom.ImplementHeadingRad;
            _hasImplementFix = true;
            _lastValidImplementEpochMs = implementFix.UtcEpochMs;
            return;
        }

        _lastValidImplementEpochMs = implementFix.UtcEpochMs;

        // 4. Determine rate-scaled implement measurement noise variance
        double rateScale = 0.10 / Math.Clamp(implDtSec > 1e-5 ? implDtSec : 0.10, 0.005, 0.20);
        double extraRollVar = _activeRollSource switch
        {
            ImplementRollSource.Sensor => 0.0,
            ImplementRollSource.BorrowedFromTractor => 0.025 * 0.025,
            _ => 0.075 * 0.075
        };
        double rImplPos = (_implPosVar10Hz + extraRollVar) * rateScale;

        // 5. Apply EKF implement antenna position update (with 2-pass re-linearization if innovation is large)
        ApplyImplementMeasurements(implementFix, rImplPos);

        if (implementImuYawRateRadS.HasValue && double.IsFinite(implementImuYawRateRadS.Value))
        {
            _activeImplementYawRateRadS = implementImuYawRateRadS.Value;
        }
    }

    private void PredictFilterTo(long targetEpochMs)
    {
        if (!_hasTractorFix || targetEpochMs <= _lastFilterEpochMs)
        {
            return;
        }

        double dt = (targetEpochMs - _lastFilterEpochMs) * 0.001;
        _lastFilterEpochMs = targetEpochMs;
        if (dt <= 1e-6)
        {
            return;
        }

        dt = Math.Min(dt, 1.0);

        double speed = _x[IdxSpeed];
        double rT = _activeTractorYawRateRadS;
        double kappaT = Math.Abs(speed) > 0.05 ? (rT / speed) : 0.0;
        double negV2KappaT = -(speed * speed) * kappaT;

        var effTractorSlip = _activeTractorSlip with { Kc = Math.Clamp(_activeTractorSlip.Kc + _x[IdxDKcR], 0.001, 0.065) };
        double betaRPhys = EvaluateTractorSlipModel(
            in effTractorSlip, _filteredTractorRollRad, _filteredTractorPitchRad, speed, kappaT, out _);
        double totalBetaR = Math.Clamp(betaRPhys + _x[IdxDBetaR], -0.785398, 0.785398);

        double thetaT0 = _x[IdxThetaT];
        double chiT0 = thetaT0 + totalBetaR;
        double sinChi0 = Math.Sin(chiT0);
        double cosChi0 = Math.Cos(chiT0);
        double sinTh0 = Math.Sin(thetaT0);
        double cosTh0 = Math.Cos(thetaT0);

        double vE0 = speed * sinChi0;
        double vN0 = speed * cosChi0;
        double vH1E0 = vE0 - _config.TractorHitchLength * rT * cosTh0;
        double vH1N0 = vN0 + _config.TractorHitchLength * rT * sinTh0;
        double vH1Sq = vH1E0 * vH1E0 + vH1N0 * vH1N0;
        double vH1 = Math.Sqrt(vH1Sq);
        double thetaH1 = Math.Atan2(vH1E0, vH1N0);

        double dThetaH1_dBetaR = vH1 > 0.05
            ? (speed * (vH1N0 * cosChi0 + vH1E0 * sinChi0)) / vH1Sq
            : 0.0;

        // Build 10x10 state transition Jacobian F(dt)
        Array.Clear(_F, 0, _F.Length);
        for (int i = 0; i < StateDim; i++)
        {
            _F[i * StateDim + i] = 1.0;
        }

        _F[IdxEt * StateDim + IdxThetaT] = speed * cosChi0 * dt;
        _F[IdxEt * StateDim + IdxSpeed] = sinChi0 * dt;
        _F[IdxEt * StateDim + IdxDBetaR] = speed * cosChi0 * dt;
        _F[IdxEt * StateDim + IdxDKcR] = speed * cosChi0 * negV2KappaT * dt;

        _F[IdxNt * StateDim + IdxThetaT] = -speed * sinChi0 * dt;
        _F[IdxNt * StateDim + IdxSpeed] = cosChi0 * dt;
        _F[IdxNt * StateDim + IdxDBetaR] = -speed * sinChi0 * dt;
        _F[IdxNt * StateDim + IdxDKcR] = -speed * sinChi0 * negV2KappaT * dt;

        double wheelbase = Math.Max(0.2, _config.Wheelbase);
        double tanDelta = Math.Tan(_steeringSlipEstimator.EstimatedWheelAngleDeg * DegToRad);
        _F[IdxThetaT * StateDim + IdxSpeed] = (_steeringSlipEstimator.Eta * tanDelta / wheelbase) * dt;

        if (_config.LinkageType == ImplementLinkageType.Trailing)
        {
            double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
            double betaIPhys = EvaluateImplementSlipModel(
                in _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH1, implKappa, out _);
            double totalBetaI = Math.Clamp(betaIPhys + _x[IdxDBetaImpl], -0.785398, 0.785398);

            double b = Math.Max(0.1, _config.ImplementHitchLength);
            double alpha = thetaH1 - _x[IdxPsiImpl] - totalBetaI;
            double lambdaI = (vH1 / b) * Math.Cos(alpha);
            double cI = ComputeDiscreteDecayCoupling(lambdaI, dt);

            _F[IdxPsiImpl * StateDim + IdxPsiImpl] = 1.0 - cI;
            _F[IdxPsiImpl * StateDim + IdxDBetaImpl] = -cI;
            _F[IdxPsiImpl * StateDim + IdxThetaT] = cI;
            _F[IdxPsiImpl * StateDim + IdxDBetaR] = cI * dThetaH1_dBetaR;
            _F[IdxPsiImpl * StateDim + IdxDKcR] = cI * dThetaH1_dBetaR * negV2KappaT;
        }
        else if (_config.LinkageType == ImplementLinkageType.TowBetweenTractor)
        {
            double tankKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
            double betaTankPhys = ImplementSlipPhysics.CalculateSlipAngle(
                in _activeTankSlip, _filteredTractorRollRad, _filteredTractorPitchRad, vH1, tankKappa);
            double totalBetaTank = Math.Clamp(betaTankPhys + _x[IdxDBetaTank], -0.785398, 0.785398);

            double bTank = Math.Max(0.1, _config.TankHitchLength);
            double alphaTank = thetaH1 - _x[IdxPsiTank] - totalBetaTank;
            double lambdaTank = (vH1 / bTank) * Math.Cos(alphaTank);
            double cTank = ComputeDiscreteDecayCoupling(lambdaTank, dt);

            _F[IdxPsiTank * StateDim + IdxPsiTank] = 1.0 - cTank;
            _F[IdxPsiTank * StateDim + IdxDBetaTank] = -cTank;
            _F[IdxPsiTank * StateDim + IdxThetaT] = cTank;
            _F[IdxPsiTank * StateDim + IdxDBetaR] = cTank * dThetaH1_dBetaR;
            _F[IdxPsiTank * StateDim + IdxDKcR] = cTank * dThetaH1_dBetaR * negV2KappaT;

            double dotPsiTank0 = (vH1 / bTank) * Math.Sin(alphaTank);
            double tankLen = bTank + _config.TankRearHitch;
            double vH2E = vH1E0 - tankLen * dotPsiTank0 * Math.Cos(_x[IdxPsiTank]);
            double vH2N = vH1N0 + tankLen * dotPsiTank0 * Math.Sin(_x[IdxPsiTank]);
            double vH2 = Math.Sqrt(vH2E * vH2E + vH2N * vH2N);
            double thetaH2 = Math.Atan2(vH2E, vH2N);

            double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
            double betaIPhys = EvaluateImplementSlipModel(
                in _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH2, implKappa, out _);
            double totalBetaI = Math.Clamp(betaIPhys + _x[IdxDBetaImpl], -0.785398, 0.785398);

            double bImpl = Math.Max(0.1, _config.ImplementHitchLength);
            double alphaImpl = thetaH2 - _x[IdxPsiImpl] - totalBetaI;
            double lambdaImpl = (vH2 / bImpl) * Math.Cos(alphaImpl);
            double cImpl = ComputeDiscreteDecayCoupling(lambdaImpl, dt);

            _F[IdxPsiImpl * StateDim + IdxPsiImpl] = 1.0 - cImpl;
            _F[IdxPsiImpl * StateDim + IdxDBetaImpl] = -cImpl;
            _F[IdxPsiImpl * StateDim + IdxPsiTank] = cImpl;
        }
        else
        {
            // Mounted implement tracks tractor heading directly
            _F[IdxPsiImpl * StateDim + IdxPsiImpl] = 0.0;
            _F[IdxPsiImpl * StateDim + IdxThetaT] = 1.0;
        }

        // Advance nonlinear state mean using sub-stepping
        int subSteps = Math.Max(1, (int)Math.Ceiling(dt / 0.02));
        double subDt = dt / subSteps;
        for (int s = 0; s < subSteps; s++)
        {
            StepStateMean(subDt);
        }

        // Propagate covariance P = F * P * F^T + Q(dt)
        for (int i = 0; i < StateDim; i++)
        {
            int rowI = i * StateDim;
            for (int j = 0; j < StateDim; j++)
            {
                double sum = 0.0;
                for (int m = 0; m < StateDim; m++)
                {
                    sum += _F[rowI + m] * _P[m * StateDim + j];
                }
                _FP[rowI + j] = sum;
            }
        }

        for (int i = 0; i < StateDim; i++)
        {
            int rowI = i * StateDim;
            for (int j = i; j < StateDim; j++)
            {
                int rowJ = j * StateDim;
                double sum = 0.0;
                for (int m = 0; m < StateDim; m++)
                {
                    sum += _FP[rowI + m] * _F[rowJ + m];
                }
                _PNext[rowI + j] = sum;
                _PNext[rowJ + i] = sum;
            }
        }

        // Add continuous-time scaled process noise Q(dt)
        double motionFactor = Math.Clamp((speed * speed) / (1.2 * 1.2), 0.0, 1.0);
        double turnCentrifugalFactor = Math.Clamp((negV2KappaT * negV2KappaT) / (1.5 * 1.5), 0.0, 1.0);
        _PNext[IdxEt * StateDim + IdxEt] += _options.PositionProcessVarM2S * dt;
        _PNext[IdxNt * StateDim + IdxNt] += _options.PositionProcessVarM2S * dt;
        _PNext[IdxThetaT * StateDim + IdxThetaT] += _options.HeadingProcessVarRad2S * dt;
        _PNext[IdxSpeed * StateDim + IdxSpeed] += _options.SpeedProcessVarM2S3 * dt;
        _PNext[IdxDBetaR * StateDim + IdxDBetaR] += _options.TractorSlipProcessVarRad2S * motionFactor * dt;
        _PNext[IdxPsiTank * StateDim + IdxPsiTank] += _options.ImplementHeadingProcessVarRad2S * motionFactor * dt;
        // Without a dedicated tank GPS antenna, keep tank slip residual tightly anchored to physics
        _PNext[IdxDBetaTank * StateDim + IdxDBetaTank] += 1e-7 * motionFactor * dt;
        _PNext[IdxPsiImpl * StateDim + IdxPsiImpl] += _options.ImplementHeadingProcessVarRad2S * motionFactor * dt;
        _PNext[IdxDBetaImpl * StateDim + IdxDBetaImpl] += _options.ImplementSlipProcessVarRad2S * motionFactor * dt;
        _PNext[IdxDKcR * StateDim + IdxDKcR] += 0.00010 * motionFactor * turnCentrifugalFactor * dt;

        Array.Copy(_PNext, _P, _P.Length);
    }

    private void StepStateMean(double subDt)
    {
        double speed = _x[IdxSpeed];
        double rT = _activeTractorYawRateRadS;
        double kappaT = Math.Abs(speed) > 0.05 ? (rT / speed) : 0.0;

        var effTractorSlip = _activeTractorSlip with { Kc = Math.Clamp(_activeTractorSlip.Kc + _x[IdxDKcR], 0.001, 0.065) };
        double betaRPhys = EvaluateTractorSlipModel(
            in effTractorSlip, _filteredTractorRollRad, _filteredTractorPitchRad, speed, kappaT, out _);
        double betaR = Math.Clamp(betaRPhys + _x[IdxDBetaR], -0.785398, 0.785398);

        double travelDir = _x[IdxThetaT] + betaR;
        double vE = speed * Math.Sin(travelDir);
        double vN = speed * Math.Cos(travelDir);

        _x[IdxEt] += vE * subDt;
        _x[IdxNt] += vN * subDt;
        _x[IdxThetaT] = ImplementJointGeometry.NormalizeAngle(_x[IdxThetaT] + rT * subDt);

        double sinTh = Math.Sin(_x[IdxThetaT]);
        double cosTh = Math.Cos(_x[IdxThetaT]);
        double vH1E = vE - _config.TractorHitchLength * rT * cosTh;
        double vH1N = vN + _config.TractorHitchLength * rT * sinTh;
        double vH1 = Math.Sqrt(vH1E * vH1E + vH1N * vH1N);
        double thetaH1 = Math.Atan2(vH1E, vH1N);

        switch (_config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
            case ImplementLinkageType.RearMounted:
                _x[IdxPsiImpl] = _x[IdxThetaT];
                _activeImplementYawRateRadS = rT;
                break;

            case ImplementLinkageType.Trailing:
            {
                double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
                double betaIPhys = EvaluateImplementSlipModel(
                    in _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH1, implKappa, out _);
                double betaI = Math.Clamp(betaIPhys + _x[IdxDBetaImpl], -0.785398, 0.785398);

                double b = Math.Max(0.1, _config.ImplementHitchLength);
                double dotPsi = (vH1 / b) * Math.Sin(thetaH1 - _x[IdxPsiImpl] - betaI);
                _activeImplementYawRateRadS = dotPsi;
                _x[IdxPsiImpl] = ImplementJointGeometry.NormalizeAngle(_x[IdxPsiImpl] + dotPsi * subDt);
                break;
            }

            case ImplementLinkageType.TowBetweenTractor:
            {
                double tankKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
                double betaTankPhys = ImplementSlipPhysics.CalculateSlipAngle(
                    in _activeTankSlip, _filteredTractorRollRad, _filteredTractorPitchRad, vH1, tankKappa);
                double betaTank = Math.Clamp(betaTankPhys + _x[IdxDBetaTank], -0.785398, 0.785398);

                double bTank = Math.Max(0.1, _config.TankHitchLength);
                double dotPsiTank = (vH1 / bTank) * Math.Sin(thetaH1 - _x[IdxPsiTank] - betaTank);
                _x[IdxPsiTank] = ImplementJointGeometry.NormalizeAngle(_x[IdxPsiTank] + dotPsiTank * subDt);

                double tankLen = bTank + _config.TankRearHitch;
                double vH2E = vH1E - tankLen * dotPsiTank * Math.Cos(_x[IdxPsiTank]);
                double vH2N = vH1N + tankLen * dotPsiTank * Math.Sin(_x[IdxPsiTank]);
                double vH2 = Math.Sqrt(vH2E * vH2E + vH2N * vH2N);
                double thetaH2 = Math.Atan2(vH2E, vH2N);

                double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
                double betaIPhys = EvaluateImplementSlipModel(
                    in _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH2, implKappa, out _);
                double betaI = Math.Clamp(betaIPhys + _x[IdxDBetaImpl], -0.785398, 0.785398);

                double bImpl = Math.Max(0.1, _config.ImplementHitchLength);
                double dotPsiImpl = (vH2 / bImpl) * Math.Sin(thetaH2 - _x[IdxPsiImpl] - betaI);
                _activeImplementYawRateRadS = dotPsiImpl;
                _x[IdxPsiImpl] = ImplementJointGeometry.NormalizeAngle(_x[IdxPsiImpl] + dotPsiImpl * subDt);
                break;
            }
        }
    }

    private void ApplyTractorMeasurements(SimulatedReceiverFix tractorFix, double rPos, double rHeading, double rSpeed)
    {
        // 1. Heading update first so antenna lever-arm derivatives use updated tractor heading
        Array.Clear(_h, 0, StateDim);
        _h[IdxThetaT] = 1.0;
        double headingInnov = ImplementJointGeometry.WrapPi(tractorFix.HeadingRad - _x[IdxThetaT]);
        ApplyScalarJosephUpdate(headingInnov, rHeading);

        // 2. Speed update
        Array.Clear(_h, 0, StateDim);
        _h[IdxSpeed] = 1.0;
        ApplyScalarJosephUpdate(tractorFix.SpeedMs - _x[IdxSpeed], rSpeed);

        // 3. Tractor antenna Easting update
        double sinTh = Math.Sin(_x[IdxThetaT]);
        double cosTh = Math.Cos(_x[IdxThetaT]);
        double oTot = _config.TractorAntennaOffset + _config.TractorAntennaHeight * Math.Sin(tractorFix.RollRad);
        double dPiv = _config.TractorAntennaPivot;

        double predAntE = _x[IdxEt] + sinTh * dPiv + cosTh * oTot;
        Array.Clear(_h, 0, StateDim);
        _h[IdxEt] = 1.0;
        _h[IdxThetaT] = cosTh * dPiv - sinTh * oTot;
        ApplyScalarJosephUpdate(tractorFix.Easting - predAntE, rPos);

        // 4. Tractor antenna Northing update (re-evaluating sin/cos at updated heading)
        sinTh = Math.Sin(_x[IdxThetaT]);
        cosTh = Math.Cos(_x[IdxThetaT]);
        double predAntN = _x[IdxNt] + cosTh * dPiv - sinTh * oTot;
        Array.Clear(_h, 0, StateDim);
        _h[IdxNt] = 1.0;
        _h[IdxThetaT] = -sinTh * dPiv - cosTh * oTot;
        ApplyScalarJosephUpdate(tractorFix.Northing - predAntN, rPos);
    }

    private void ApplyImplementMeasurements(SimulatedReceiverFix implementFix, double rImplPos)
    {
        double oImplTot = _config.ImplementAntennaOffset +
                          _config.ImplementAntennaHeight * Math.Sin(_resolvedImplementRollRad);

        // Perform up to 2 Gauss-Newton passes when innovation is large
        for (int pass = 0; pass < 2; pass++)
        {
            double rPass = pass == 0 ? rImplPos : rImplPos * 2.0;

            double sinTh = Math.Sin(_x[IdxThetaT]);
            double cosTh = Math.Cos(_x[IdxThetaT]);

            switch (_config.LinkageType)
            {
                case ImplementLinkageType.FrontMounted:
                {
                    double lFrontAnt = _config.FrontHitchLength - _config.ImplementAntennaBehindAxle;
                    double oFrontAnt = _config.ImplementOffset + oImplTot;

                    double predE = _x[IdxEt] + sinTh * lFrontAnt + cosTh * oFrontAnt;
                    Array.Clear(_h, 0, StateDim);
                    _h[IdxEt] = 1.0;
                    _h[IdxThetaT] = cosTh * lFrontAnt - sinTh * oFrontAnt;
                    ApplyScalarJosephUpdate(implementFix.Easting - predE, rPass);

                    sinTh = Math.Sin(_x[IdxThetaT]);
                    cosTh = Math.Cos(_x[IdxThetaT]);
                    double predN = _x[IdxNt] + cosTh * lFrontAnt - sinTh * oFrontAnt;
                    Array.Clear(_h, 0, StateDim);
                    _h[IdxNt] = 1.0;
                    _h[IdxThetaT] = -sinTh * lFrontAnt - cosTh * oFrontAnt;
                    ApplyScalarJosephUpdate(implementFix.Northing - predN, rPass);
                    return;
                }

                case ImplementLinkageType.RearMounted:
                {
                    double lRearAnt = _config.TractorHitchLength + _config.ImplementAntennaBehindAxle;
                    double oRearAnt = _config.ImplementOffset + oImplTot;

                    double predE = _x[IdxEt] - sinTh * lRearAnt + cosTh * oRearAnt;
                    Array.Clear(_h, 0, StateDim);
                    _h[IdxEt] = 1.0;
                    _h[IdxThetaT] = -cosTh * lRearAnt - sinTh * oRearAnt;
                    ApplyScalarJosephUpdate(implementFix.Easting - predE, rPass);

                    sinTh = Math.Sin(_x[IdxThetaT]);
                    cosTh = Math.Cos(_x[IdxThetaT]);
                    double predN = _x[IdxNt] - cosTh * lRearAnt - sinTh * oRearAnt;
                    Array.Clear(_h, 0, StateDim);
                    _h[IdxNt] = 1.0;
                    _h[IdxThetaT] = sinTh * lRearAnt - cosTh * oRearAnt;
                    ApplyScalarJosephUpdate(implementFix.Northing - predN, rPass);
                    return;
                }

                case ImplementLinkageType.Trailing:
                {
                    double lHitch = _config.TractorHitchLength;
                    double lImplAnt = _config.ImplementHitchLength + _config.ImplementAntennaBehindAxle;

                    double sinPsi = Math.Sin(_x[IdxPsiImpl]);
                    double cosPsi = Math.Cos(_x[IdxPsiImpl]);
                    double predE = _x[IdxEt] - sinTh * lHitch - sinPsi * lImplAnt + cosPsi * oImplTot;
                    double innovE = implementFix.Easting - predE;

                    Array.Clear(_h, 0, StateDim);
                    _h[IdxEt] = 1.0;
                    _h[IdxThetaT] = -cosTh * lHitch;
                    _h[IdxPsiImpl] = -cosPsi * lImplAnt - sinPsi * oImplTot;
                    ApplyScalarJosephUpdate(innovE, rPass);

                    sinTh = Math.Sin(_x[IdxThetaT]);
                    cosTh = Math.Cos(_x[IdxThetaT]);
                    sinPsi = Math.Sin(_x[IdxPsiImpl]);
                    cosPsi = Math.Cos(_x[IdxPsiImpl]);
                    double predN = _x[IdxNt] - cosTh * lHitch - cosPsi * lImplAnt - sinPsi * oImplTot;
                    double innovN = implementFix.Northing - predN;

                    Array.Clear(_h, 0, StateDim);
                    _h[IdxNt] = 1.0;
                    _h[IdxThetaT] = sinTh * lHitch;
                    _h[IdxPsiImpl] = sinPsi * lImplAnt - cosPsi * oImplTot;
                    ApplyScalarJosephUpdate(innovN, rPass);

                    if (Math.Abs(innovE) + Math.Abs(innovN) < 0.12)
                    {
                        pass = 2; // exit loop early when linear approximation is already exact
                    }
                    break;
                }

                case ImplementLinkageType.TowBetweenTractor:
                {
                    double lHitch = _config.TractorHitchLength;
                    double lTank = _config.TankHitchLength + _config.TankRearHitch;
                    double lImplAnt = _config.ImplementHitchLength + _config.ImplementAntennaBehindAxle;

                    double sinTank = Math.Sin(_x[IdxPsiTank]);
                    double cosTank = Math.Cos(_x[IdxPsiTank]);
                    double sinPsi = Math.Sin(_x[IdxPsiImpl]);
                    double cosPsi = Math.Cos(_x[IdxPsiImpl]);

                    double predE = _x[IdxEt] - sinTh * lHitch - sinTank * lTank - sinPsi * lImplAnt + cosPsi * oImplTot;
                    double innovE = implementFix.Easting - predE;

                    Array.Clear(_h, 0, StateDim);
                    _h[IdxEt] = 1.0;
                    _h[IdxThetaT] = -cosTh * lHitch;
                    _h[IdxPsiTank] = -cosTank * lTank;
                    _h[IdxPsiImpl] = -cosPsi * lImplAnt - sinPsi * oImplTot;
                    ApplyScalarJosephUpdate(innovE, rPass);

                    sinTh = Math.Sin(_x[IdxThetaT]);
                    cosTh = Math.Cos(_x[IdxThetaT]);
                    sinTank = Math.Sin(_x[IdxPsiTank]);
                    cosTank = Math.Cos(_x[IdxPsiTank]);
                    sinPsi = Math.Sin(_x[IdxPsiImpl]);
                    cosPsi = Math.Cos(_x[IdxPsiImpl]);

                    double predN = _x[IdxNt] - cosTh * lHitch - cosTank * lTank - cosPsi * lImplAnt - sinPsi * oImplTot;
                    double innovN = implementFix.Northing - predN;

                    Array.Clear(_h, 0, StateDim);
                    _h[IdxNt] = 1.0;
                    _h[IdxThetaT] = sinTh * lHitch;
                    _h[IdxPsiTank] = sinTank * lTank;
                    _h[IdxPsiImpl] = sinPsi * lImplAnt - cosPsi * oImplTot;
                    ApplyScalarJosephUpdate(innovN, rPass);

                    if (Math.Abs(innovE) + Math.Abs(innovN) < 0.12)
                    {
                        pass = 2;
                    }
                    break;
                }
            }
        }

        if ((_options.ImplementHasDualHeading || implementFix.HasDualHeading) &&
            double.IsFinite(implementFix.HeadingRad) &&
            _config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
        {
            Array.Clear(_h, 0, StateDim);
            _h[IdxPsiImpl] = 1.0;
            double innovH = ImplementJointGeometry.WrapPi(implementFix.HeadingRad - _x[IdxPsiImpl]);
            ApplyScalarJosephUpdate(innovH, _tractorHeadingVar10Hz);
        }
    }

    private void ApplyScalarJosephUpdate(double innovation, double rVar)
    {
        if (!double.IsFinite(innovation) || rVar <= 0.0)
        {
            return;
        }

        for (int i = 0; i < StateDim; i++)
        {
            int rowI = i * StateDim;
            double sum = 0.0;
            for (int j = 0; j < StateDim; j++)
            {
                sum += _P[rowI + j] * _h[j];
            }
            _ph[i] = sum;
        }

        double s = rVar;
        for (int i = 0; i < StateDim; i++)
        {
            s += _h[i] * _ph[i];
        }

        if (s <= 1e-14)
        {
            return;
        }

        double invS = 1.0 / s;
        for (int i = 0; i < StateDim; i++)
        {
            _k[i] = _ph[i] * invS;
            _x[i] += _k[i] * innovation;
        }

        // Normalize angles and enforce physical bounds on slip residuals
        _x[IdxThetaT] = ImplementJointGeometry.NormalizeAngle(_x[IdxThetaT]);
        _x[IdxPsiTank] = ImplementJointGeometry.NormalizeAngle(_x[IdxPsiTank]);
        _x[IdxPsiImpl] = ImplementJointGeometry.NormalizeAngle(_x[IdxPsiImpl]);

        double maxRes = _options.MaxSlipResidualRad;
        _x[IdxDBetaR] = Math.Clamp(_x[IdxDBetaR], -maxRes, maxRes);
        _x[IdxDBetaTank] = Math.Clamp(_x[IdxDBetaTank], -maxRes, maxRes);
        _x[IdxDBetaImpl] = Math.Clamp(_x[IdxDBetaImpl], -maxRes, maxRes);
        _x[IdxDKcR] = Math.Clamp(_x[IdxDKcR], 0.001 - _activeTractorSlip.Kc, 0.065 - _activeTractorSlip.Kc);

        // Joseph-form symmetric PSD covariance update: P' = (I - K h^T) P (I - h K^T) + r K K^T
        for (int i = 0; i < StateDim; i++)
        {
            int rowI = i * StateDim;
            double ki = _k[i];
            double mhSum = 0.0;
            for (int j = 0; j < StateDim; j++)
            {
                double mij = _P[rowI + j] - ki * _ph[j];
                _M[rowI + j] = mij;
                mhSum += mij * _h[j];
            }
            _mh[i] = mhSum;
        }

        for (int i = 0; i < StateDim; i++)
        {
            int rowI = i * StateDim;
            double ki = _k[i];
            double mhi = _mh[i];
            for (int j = i; j < StateDim; j++)
            {
                double val = _M[rowI + j] - mhi * _k[j] + rVar * ki * _k[j];
                _P[rowI + j] = val;
                _P[j * StateDim + i] = val;
            }
        }
    }

    private ImplementEstimatorSnapshot BuildSnapshot(long currentEpochMs, ITerrainSurface? terrainMap)
    {
        bool requiresImplReceiver = _options.ExpectImplementReceiver ??
            (_config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor ||
             _everReceivedImplementFix);

        if (!_hasTractorFix)
        {
            return _currentSnapshot;
        }

        if (requiresImplReceiver && !_hasImplementFix)
        {
            return CreateSnapshotWithHealth(
                currentEpochMs,
                EstimatorHealthStatus.Uninitialized,
                isValid: false,
                disengage: true,
                warn: true,
                reason: "Implement GPS fix missing — required for jointed implement",
                implFixAgeSec: double.PositiveInfinity,
                terrainMap);
        }

        double tractorFixAgeSec = currentEpochMs > _lastTractorEpochMs
            ? (currentEpochMs - _lastTractorEpochMs) * 0.001
            : 0.0;

        double implFixAgeSec = requiresImplReceiver
            ? Math.Max(0.0, (currentEpochMs - _lastValidImplementEpochMs) * 0.001)
            : 0.0;

        if (!_tractorRtkHealthy || tractorFixAgeSec > _options.MaxTractorFixDropoutSec + 1e-5)
        {
            return CreateSnapshotWithHealth(
                currentEpochMs,
                EstimatorHealthStatus.TractorFixOrRtkLost,
                isValid: false,
                disengage: true,
                warn: true,
                reason: "Tractor RTK GPS fix lost — disengaging AutoSteer",
                implFixAgeSec,
                terrainMap);
        }

        if (_rollDisengage)
        {
            return CreateSnapshotWithHealth(
                currentEpochMs,
                EstimatorHealthStatus.RollSensorFault,
                isValid: false,
                disengage: true,
                warn: true,
                reason: _rollReason,
                implFixAgeSec,
                terrainMap);
        }

        if (requiresImplReceiver && Math.Abs(_lastTongueResidualM) > _options.MaxPlausibleTongueErrorM)
        {
            return CreateSnapshotWithHealth(
                currentEpochMs,
                EstimatorHealthStatus.RunawayEstimationError,
                isValid: false,
                disengage: true,
                warn: true,
                reason: "Implement tongue geometry mismatch — disengaging AutoSteer",
                implFixAgeSec,
                terrainMap);
        }

        if (requiresImplReceiver && implFixAgeSec > _options.MaxImplementFixDropoutSec + 1e-5)
        {
            return CreateSnapshotWithHealth(
                currentEpochMs,
                EstimatorHealthStatus.ImplementFixLost,
                isValid: false,
                disengage: true,
                warn: true,
                reason: "Implement GPS fix lost (> 0.3 s) — disengaging AutoSteer",
                implFixAgeSec,
                terrainMap);
        }

        var health = (requiresImplReceiver && implFixAgeSec > 1e-4)
            ? EstimatorHealthStatus.BridgingImplementDropout
            : EstimatorHealthStatus.Healthy;

        string statusReason = health == EstimatorHealthStatus.BridgingImplementDropout
            ? "Bridging short implement fix gap"
            : (_rollOperatorWarning ? "Operating with borrowed tractor roll (accuracy warning)" : "Healthy");

        return CreateSnapshotWithHealth(
            currentEpochMs,
            health,
            isValid: true,
            disengage: false,
            warn: _rollOperatorWarning,
            reason: statusReason,
            implFixAgeSec,
            terrainMap);
    }

    private ImplementEstimatorSnapshot CreateSnapshotWithHealth(
        long epochMs,
        EstimatorHealthStatus health,
        bool isValid,
        bool disengage,
        bool warn,
        string reason,
        double implFixAgeSec,
        ITerrainSurface? terrainMap)
    {
        double tractorE = _x[IdxEt];
        double tractorN = _x[IdxNt];
        double thetaT = _x[IdxThetaT];
        double speed = _x[IdxSpeed];
        double psiTank = _x[IdxPsiTank];
        double psiImpl = _config.LinkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
            ? thetaT
            : _x[IdxPsiImpl];

        var (tankAxleE, tankAxleN, implAxleE, implAxleN) = ComputeChainAxlePositions(
            tractorE, tractorN, thetaT, psiTank, psiImpl);
        var (wpE, wpN, wpH) = ImplementJointGeometry.ComputeWorkingPoint(
            _config, tractorE, tractorN, thetaT, implAxleE, implAxleN, psiImpl);

        double kappaT = Math.Abs(speed) > 0.05 ? (_activeTractorYawRateRadS / speed) : 0.0;
        var effTractorSlip = _activeTractorSlip with { Kc = Math.Clamp(_activeTractorSlip.Kc + _x[IdxDKcR], 0.001, 0.065) };
        double betaRPhys = EvaluateTractorSlipModel(
            in effTractorSlip, _filteredTractorRollRad, _filteredTractorPitchRad, speed, kappaT, out _);
        double betaR = Math.Clamp(betaRPhys + _x[IdxDBetaR], -0.785398, 0.785398);

        double sinTh = Math.Sin(thetaT);
        double cosTh = Math.Cos(thetaT);
        double vE = speed * Math.Sin(thetaT + betaR);
        double vN = speed * Math.Cos(thetaT + betaR);
        double vH1E = vE - _config.TractorHitchLength * _activeTractorYawRateRadS * cosTh;
        double vH1N = vN + _config.TractorHitchLength * _activeTractorYawRateRadS * sinTh;
        double vH1 = Math.Sqrt(vH1E * vH1E + vH1N * vH1N);

        double betaTank = 0.0;
        double betaImpl;
        if (_config.LinkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted)
        {
            betaImpl = betaR;
        }
        else if (_config.LinkageType == ImplementLinkageType.Trailing)
        {
            double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
            double betaIPhys = EvaluateImplementSlipModel(
                in _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH1, implKappa, out _);
            betaImpl = Math.Clamp(betaIPhys + _x[IdxDBetaImpl], -0.785398, 0.785398);
        }
        else
        {
            double implKappa = Math.Abs(speed) > 0.05 ? (_activeImplementYawRateRadS / speed) : 0.0;
            double betaTankPhys = ImplementSlipPhysics.CalculateSlipAngle(
                in _activeTankSlip, _filteredTractorRollRad, _filteredTractorPitchRad, vH1, implKappa);
            betaTank = Math.Clamp(betaTankPhys + _x[IdxDBetaTank], -0.785398, 0.785398);

            double betaIPhys = EvaluateImplementSlipModel(
                in _activeImplementSlip, _resolvedImplementRollRad, _resolvedImplementPitchRad, vH1, implKappa, out _);
            betaImpl = Math.Clamp(betaIPhys + _x[IdxDBetaImpl], -0.785398, 0.785398);
        }

        double joint1 = _config.LinkageType switch
        {
            ImplementLinkageType.Trailing => ImplementJointGeometry.WrapPi(thetaT - psiImpl),
            ImplementLinkageType.TowBetweenTractor => ImplementJointGeometry.WrapPi(thetaT - psiTank),
            _ => 0.0
        };

        double joint2 = _config.LinkageType == ImplementLinkageType.TowBetweenTractor
            ? ImplementJointGeometry.WrapPi(psiTank - psiImpl)
            : 0.0;

        double crab = _config.LinkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor
            ? ImplementJointGeometry.WrapPi(psiImpl - thetaT)
            : 0.0;

        var lookahead1s = PredictAhead(_options.LookaheadHorizonSec, _lastCommandedSteerDeg, terrainMap);

        return new ImplementEstimatorSnapshot(
            epochMs,
            health,
            isValid,
            disengage,
            warn,
            reason,
            tractorE,
            tractorN,
            thetaT,
            speed,
            _activeTractorYawRateRadS,
            _steeringSlipEstimator.EstimatedWheelAngleDeg,
            _filteredTractorRollRad,
            _filteredTractorPitchRad,
            betaR,
            _x[IdxDBetaR],
            _steeringSlipEstimator.Eta,
            _steeringSlipEstimator.Current,
            tankAxleE,
            tankAxleN,
            psiTank,
            betaTank,
            implAxleE,
            implAxleN,
            psiImpl,
            _activeImplementYawRateRadS,
            betaImpl,
            _x[IdxDBetaImpl],
            joint1,
            joint2,
            crab,
            wpE,
            wpN,
            wpH,
            _activeRollSource,
            _resolvedImplementRollRad,
            _resolvedImplementPitchRad,
            implFixAgeSec,
            _lastTongueResidualM,
            lookahead1s,
            _x[IdxDKcR]);
    }

    private (double TankAxleE, double TankAxleN, double ImplAxleE, double ImplAxleN) ComputeChainAxlePositions(
        double tractorE,
        double tractorN,
        double thetaT,
        double psiTank,
        double psiImpl)
    {
        double sinTh = Math.Sin(thetaT);
        double cosTh = Math.Cos(thetaT);
        double hitchE = tractorE - sinTh * _config.TractorHitchLength;
        double hitchN = tractorN - cosTh * _config.TractorHitchLength;

        switch (_config.LinkageType)
        {
            case ImplementLinkageType.FrontMounted:
            case ImplementLinkageType.RearMounted:
            {
                var (wpE, wpN, _) = ImplementJointGeometry.ComputeWorkingPoint(
                    _config, tractorE, tractorN, thetaT, 0.0, 0.0, thetaT);
                return (0.0, 0.0, wpE, wpN);
            }

            case ImplementLinkageType.Trailing:
            {
                double b = Math.Max(0.1, _config.ImplementHitchLength);
                return (
                    0.0,
                    0.0,
                    hitchE - Math.Sin(psiImpl) * b,
                    hitchN - Math.Cos(psiImpl) * b);
            }

            case ImplementLinkageType.TowBetweenTractor:
            default:
            {
                double bTank = Math.Max(0.1, _config.TankHitchLength);
                double sinTank = Math.Sin(psiTank);
                double cosTank = Math.Cos(psiTank);
                double tankE = hitchE - sinTank * bTank;
                double tankN = hitchN - cosTank * bTank;

                double hitch2E = tankE - sinTank * _config.TankRearHitch;
                double hitch2N = tankN - cosTank * _config.TankRearHitch;
                double bImpl = Math.Max(0.1, _config.ImplementHitchLength);
                double implE = hitch2E - Math.Sin(psiImpl) * bImpl;
                double implN = hitch2N - Math.Cos(psiImpl) * bImpl;
                return (tankE, tankN, implE, implN);
            }
        }
    }

    private GroundSlope ResolvePreviewSlope(
        double easting,
        double northing,
        double headingRad,
        GroundSlope fallbackSlope,
        ITerrainSurface? terrainMap,
        bool trustMap,
        double mapWeight)
    {
        // Primary preview source for trailing bodies: the tractor's own recorded track ahead of the implement
        if (_trackMemory.Count > 0 &&
            _trackMemory.TryQueryAt(
                easting,
                northing,
                headingRad,
                maxSearchRadiusM: 2.5,
                out var trackMatch,
                maxTrailDistanceM: 50.0,
                currentPassOnly: true))
        {
            return trackMatch.InterpolatedSlope;
        }

        if (trustMap && terrainMap is not null && mapWeight > 0.01)
        {
            if (terrainMap is ITerrainGridSurface gridSurface)
            {
                if (gridSurface.TryGetSlopeAt(easting, northing, headingRad, out var gSlope))
                {
                    return new GroundSlope(
                        gSlope.ElevationM,
                        fallbackSlope.CrossSlopeRad * (1.0 - mapWeight) + gSlope.CrossSlopeRad * mapWeight,
                        fallbackSlope.GradeRad * (1.0 - mapWeight) + gSlope.GradeRad * mapWeight);
                }
            }
            else
            {
                var mSlope = terrainMap.GetSlopeAt(easting, northing, headingRad);
                return new GroundSlope(
                    mSlope.ElevationM,
                    fallbackSlope.CrossSlopeRad * (1.0 - mapWeight) + mSlope.CrossSlopeRad * mapWeight,
                    fallbackSlope.GradeRad * (1.0 - mapWeight) + mSlope.GradeRad * mapWeight);
            }
        }

        return fallbackSlope;
    }

    private void InitDefaultCovariance()
    {
        Array.Clear(_P, 0, _P.Length);
        _P[IdxEt * StateDim + IdxEt] = 0.04 * 0.04;
        _P[IdxNt * StateDim + IdxNt] = 0.04 * 0.04;
        _P[IdxThetaT * StateDim + IdxThetaT] = (0.5 * DegToRad) * (0.5 * DegToRad);
        _P[IdxSpeed * StateDim + IdxSpeed] = 0.10 * 0.10;
        _P[IdxDBetaR * StateDim + IdxDBetaR] = 0.08 * 0.08;
        _P[IdxPsiTank * StateDim + IdxPsiTank] = (1.5 * DegToRad) * (1.5 * DegToRad);
        _P[IdxDBetaTank * StateDim + IdxDBetaTank] = 0.01 * 0.01;
        _P[IdxPsiImpl * StateDim + IdxPsiImpl] = (1.5 * DegToRad) * (1.5 * DegToRad);
        _P[IdxDBetaImpl * StateDim + IdxDBetaImpl] = 0.08 * 0.08;
        _P[IdxDKcR * StateDim + IdxDKcR] = 0.025 * 0.025;
    }

    private static double ComputeDiscreteDecayCoupling(double lambda, double dt)
    {
        double x = lambda * dt;
        if (Math.Abs(x) < 1e-5)
        {
            return x;
        }

        x = Math.Clamp(x, -10.0, 20.0);
        return 1.0 - Math.Exp(-x);
    }
}
