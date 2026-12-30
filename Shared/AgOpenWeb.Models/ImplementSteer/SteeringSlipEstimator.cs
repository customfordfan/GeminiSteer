// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Configuration parameters for <see cref="SteeringSlipEstimator"/>.
/// </summary>
public sealed record SteeringSlipEstimatorOptions
{
    /// <summary>Nominal initial steering efficiency (1.0 = no front-tire washout).</summary>
    public double InitialEta { get; init; } = 1.0;

    /// <summary>Minimum allowed physical steering efficiency bound.</summary>
    public double MinEta { get; init; } = 0.25;

    /// <summary>Maximum allowed physical steering efficiency bound.</summary>
    public double MaxEta { get; init; } = 1.08;

    /// <summary>Minimum forward speed (m/s) required to observe steering slip.</summary>
    public double MinSpeedMs { get; init; } = 0.50;

    /// <summary>Minimum kinematic yaw rate (rad/s) required to excite steering slip estimation (~1.5 deg/s).</summary>
    public double MinKinematicYawRateRadS { get; init; } = 0.026;

    /// <summary>Time window (seconds) over which GPS heading turn is integrated when IMU yaw rate is unavailable.</summary>
    public double HeadingWindowSec { get; init; } = 0.20;

    /// <summary>Expected 1-sigma tractor heading noise in degrees for Kalman weighting (default 0.12 deg).</summary>
    public double HeadingNoiseStdDeg { get; init; } = 0.12;

    /// <summary>Expected 1-sigma IMU yaw rate noise in deg/s at 10 Hz reference (default 0.25 deg/s).</summary>
    public double YawRateNoiseStdDegS { get; init; } = 0.25;

    /// <summary>Initial standard deviation of steering efficiency estimate.</summary>
    public double InitialEtaStd { get; init; } = 0.22;

    /// <summary>Continuous-time process variance rate (1/s) allowing adaptation to changing soil patches.</summary>
    public double ProcessVariancePerSec { get; init; } = 0.0025;

    /// <summary>Minimum variance floor so the filter never locks out soil transitions.</summary>
    public double MinVarianceFloor { get; init; } = 0.0004;

    /// <summary>Maximum variance ceiling during long straight passes without turning excitation.</summary>
    public double MaxVarianceCeiling { get; init; } = 0.0625;

    /// <summary>Threshold below which loose ground / front-wheel washout is flagged.</summary>
    public double LooseGroundEtaThreshold { get; init; } = 0.92;
}

/// <summary>
/// Snapshot of the estimated front-axle steering efficiency eta and diagnostic metrics.
/// </summary>
public readonly record struct SteeringSlipEstimate(
    double Eta,
    double SlipRatio,
    double UncertaintyStd,
    double Confidence,
    double EstimatedWheelAngleDeg,
    double KinematicYawRateRadS,
    double EffectiveYawRateRadS,
    bool IsActivelyUpdating,
    bool IsLooseGroundDetected,
    int UpdateCount,
    double EffectiveSteerRateDegS = 45.0,
    double EffectiveSteerLagSec = 0.10)
{
    /// <summary>Front steering loss percentage: (1 - Eta) * 100% (+20% when Eta = 0.80).</summary>
    public double SlipPercent => SlipRatio * 100.0;
}

/// <summary>
/// Rate-invariant Kalman estimator for tractor front-axle steering slip efficiency
/// eta = r_measured / (v * tan(delta) / L).
/// Supports 10, 20, 50+ Hz updates, optional wheel-angle sensor or actuator-modeled steering command,
/// and optional IMU yaw rate or windowed GPS heading integration.
/// </summary>
public sealed class SteeringSlipEstimator
{
    private const double DegToRad = Math.PI / 180.0;

    private readonly KinematicChainConfig _chainConfig;
    private readonly SteeringSlipEstimatorOptions _options;
    private readonly double _headingMeasVarRad2;
    private readonly double _yawRateMeasVarRad2S2;
    private readonly double _initialVar;

    private double _eta;
    private double _variance;
    private double _estimatedWheelAngleDeg;
    private double _prevHeadingRad;
    private double _unwrappedHeadingRad;
    private double _cumulativeKinTurnRad;
    private double _cumulativeAbsKinTurnRad;

    private bool _hasAnchor;
    private double _anchorTimeSec;
    private double _anchorUnwrappedHeadingRad;
    private double _anchorKinTurnRad;
    private double _anchorAbsKinTurnRad;

    private double _elapsedTimeSec;
    private double _timeSinceLastEtaUpdateSec;
    private bool _initialized;
    private int _updateCount;
    private double _learnedBaselineEta = 1.0;
    private double _learnedBaselineConfidence = 0.0;
    private double _effectiveSteerRateDegS = 45.0;
    private double _effectiveSteerLagSec = 0.10;
    private double _prevCommandedSteerDeg;
    private SteeringSlipEstimate _lastEstimate;

    public SteeringSlipEstimator(
        KinematicChainConfig chainConfig,
        SteeringSlipEstimatorOptions? options = null)
    {
        _chainConfig = chainConfig ?? throw new ArgumentNullException(nameof(chainConfig));
        _options = options ?? new SteeringSlipEstimatorOptions();

        double sigmaHeadingRad = Math.Max(0.01, _options.HeadingNoiseStdDeg) * DegToRad;
        _headingMeasVarRad2 = 2.0 * sigmaHeadingRad * sigmaHeadingRad;

        double sigmaYawRadS = Math.Max(0.02, _options.YawRateNoiseStdDegS) * DegToRad;
        _yawRateMeasVarRad2S2 = sigmaYawRadS * sigmaYawRadS;

        double initStd = Math.Max(0.02, _options.InitialEtaStd);
        _initialVar = initStd * initStd;

        Reset(initialWheelAngleDeg: null, clearLearnedBaseline: true);
    }

    public SteeringSlipEstimatorOptions Options => _options;
    public SteeringSlipEstimate Current => _lastEstimate;
    public double Eta => _eta;
    public double EstimatedWheelAngleDeg => _estimatedWheelAngleDeg;
    public double LearnedBaselineEta => _learnedBaselineEta;
    public double LearnedBaselineConfidence => _learnedBaselineConfidence;

    public void SetLearnedBaseline(double baselineEta, double confidence)
    {
        if (!double.IsFinite(baselineEta) || !double.IsFinite(confidence))
        {
            return;
        }

        _learnedBaselineEta = Math.Clamp(baselineEta, _options.MinEta, _options.MaxEta);
        _learnedBaselineConfidence = Math.Clamp(confidence, 0.0, 1.0);

        if (_updateCount == 0)
        {
            _eta = _learnedBaselineConfidence > 0.0
                ? _learnedBaselineEta
                : Math.Clamp(_options.InitialEta, _options.MinEta, _options.MaxEta);
            _variance = _initialVar * (1.0 - 0.65 * _learnedBaselineConfidence);
            _lastEstimate = BuildEstimate(_lastEstimate.KinematicYawRateRadS, _lastEstimate.IsActivelyUpdating);
        }
    }

    public void Reset(double? initialWheelAngleDeg = null) =>
        Reset(initialWheelAngleDeg, clearLearnedBaseline: false);

    public void Reset(double? initialWheelAngleDeg, bool clearLearnedBaseline)
    {
        if (clearLearnedBaseline)
        {
            _learnedBaselineEta = Math.Clamp(_options.InitialEta, _options.MinEta, _options.MaxEta);
            _learnedBaselineConfidence = 0.0;
        }

        _eta = _learnedBaselineConfidence > 0.0
            ? _learnedBaselineEta
            : Math.Clamp(_options.InitialEta, _options.MinEta, _options.MaxEta);
        _variance = _initialVar * (1.0 - 0.65 * _learnedBaselineConfidence);
        _estimatedWheelAngleDeg = initialWheelAngleDeg ?? 0.0;
        _prevHeadingRad = 0.0;
        _unwrappedHeadingRad = 0.0;
        _cumulativeKinTurnRad = 0.0;
        _cumulativeAbsKinTurnRad = 0.0;
        _hasAnchor = false;
        _anchorTimeSec = 0.0;
        _anchorUnwrappedHeadingRad = 0.0;
        _anchorKinTurnRad = 0.0;
        _anchorAbsKinTurnRad = 0.0;
        _elapsedTimeSec = 0.0;
        _timeSinceLastEtaUpdateSec = 0.0;
        _initialized = false;
        _updateCount = 0;
        _effectiveSteerRateDegS = Math.Clamp(_chainConfig.SteerRateLimitDegS, 10.0, 60.0);
        _effectiveSteerLagSec = Math.Clamp(_chainConfig.SteerLagSeconds, 0.05, 0.25);
        _prevCommandedSteerDeg = _estimatedWheelAngleDeg;
        _lastEstimate = BuildEstimate(0.0, isUpdating: false);
    }

    /// <summary>
    /// Updates the steering slip estimate across inter-fix interval <paramref name="dtSec"/>.
    /// </summary>
    /// <param name="dtSec">Receiver inter-fix delta time in seconds.</param>
    /// <param name="speedMs">Tractor ground speed in m/s.</param>
    /// <param name="tractorHeadingRad">Tractor heading in radians clockwise from North.</param>
    /// <param name="commandedSteerAngleDeg">Commanded front wheel steering angle in degrees.</param>
    /// <param name="wheelAngleSensorDeg">Optional measured wheel angle sensor (WAS) reading in degrees.</param>
    /// <param name="measuredImuYawRateRadS">Optional direct IMU yaw rate in rad/s.</param>
    public SteeringSlipEstimate Update(
        double dtSec,
        double speedMs,
        double tractorHeadingRad,
        double commandedSteerAngleDeg,
        double? wheelAngleSensorDeg = null,
        double? measuredImuYawRateRadS = null)
    {
        if (!double.IsFinite(tractorHeadingRad) || !double.IsFinite(speedMs))
        {
            return _lastEstimate;
        }

        tractorHeadingRad = ImplementJointGeometry.NormalizeAngle(tractorHeadingRad);
        double wheelbase = Math.Max(0.2, _chainConfig.Wheelbase);

        if (!_initialized || dtSec <= 1e-6)
        {
            _initialized = true;
            _prevHeadingRad = tractorHeadingRad;
            _unwrappedHeadingRad = tractorHeadingRad;
            if (wheelAngleSensorDeg.HasValue && double.IsFinite(wheelAngleSensorDeg.Value))
            {
                _estimatedWheelAngleDeg = Math.Clamp(
                    wheelAngleSensorDeg.Value, -_chainConfig.MaxSteerAngleDeg, _chainConfig.MaxSteerAngleDeg);
            }
            _prevCommandedSteerDeg = Math.Clamp(commandedSteerAngleDeg, -_chainConfig.MaxSteerAngleDeg, _chainConfig.MaxSteerAngleDeg);

            double initKinRate = (speedMs / wheelbase) * Math.Tan(_estimatedWheelAngleDeg * DegToRad);
            _lastEstimate = BuildEstimate(initKinRate, isUpdating: false);
            return _lastEstimate;
        }

        dtSec = Math.Min(dtSec, 1.0);
        _elapsedTimeSec += dtSec;
        _timeSinceLastEtaUpdateSec += dtSec;

        // 1. Advance wheel angle and compute step kinematic turn integral dPhi_kin
        double prevWheelDeg = _estimatedWheelAngleDeg;
        double dPhiKin;
        double dAbsPhiKin;
        double endKinYawRate;

        if (wheelAngleSensorDeg.HasValue && double.IsFinite(wheelAngleSensorDeg.Value))
        {
            double currWheelDeg = Math.Clamp(
                wheelAngleSensorDeg.Value, -_chainConfig.MaxSteerAngleDeg, _chainConfig.MaxSteerAngleDeg);
            _estimatedWheelAngleDeg = currWheelDeg;

            double omegaPrev = (speedMs / wheelbase) * Math.Tan(prevWheelDeg * DegToRad);
            endKinYawRate = (speedMs / wheelbase) * Math.Tan(currWheelDeg * DegToRad);
            double avgOmega = 0.5 * (omegaPrev + endKinYawRate);
            dPhiKin = avgOmega * dtSec;
            dAbsPhiKin = 0.5 * (Math.Abs(omegaPrev) + Math.Abs(endKinYawRate)) * dtSec;
        }
        else
        {
            // Propagate hydraulic steering actuator slew rate and first-order lag with 10 sub-steps
            const int subSteps = 10;
            double subDt = dtSec / subSteps;
            double maxCmd = Math.Clamp(commandedSteerAngleDeg, -_chainConfig.MaxSteerAngleDeg, _chainConfig.MaxSteerAngleDeg);
            double lagTau = Math.Max(0.001, _chainConfig.SteerLagSeconds);
            double maxStep = _chainConfig.SteerRateLimitDegS * subDt;

            dPhiKin = 0.0;
            dAbsPhiKin = 0.0;
            for (int i = 0; i < subSteps; i++)
            {
                double diff = maxCmd - _estimatedWheelAngleDeg;
                double wantStep = diff * Math.Min(1.0, subDt / lagTau);
                _estimatedWheelAngleDeg += Math.Clamp(wantStep, -maxStep, maxStep);

                double omegaSub = (speedMs / wheelbase) * Math.Tan(_estimatedWheelAngleDeg * DegToRad);
                dPhiKin += omegaSub * subDt;
                dAbsPhiKin += Math.Abs(omegaSub) * subDt;
            }

            endKinYawRate = (speedMs / wheelbase) * Math.Tan(_estimatedWheelAngleDeg * DegToRad);
        }

        double wheelRateDegS = Math.Abs(_estimatedWheelAngleDeg - prevWheelDeg) / dtSec;

        // Online hydraulic steering actuator rate/lag identification when WAS feedback is available
        if (wheelAngleSensorDeg.HasValue && double.IsFinite(wheelAngleSensorDeg.Value) && dtSec >= 0.02 && dtSec <= 0.25)
        {
            double errDeg = _prevCommandedSteerDeg - prevWheelDeg;
            double movedDeg = _estimatedWheelAngleDeg - prevWheelDeg;
            if (Math.Abs(errDeg) >= 5.0 && movedDeg * errDeg > 0.0)
            {
                double obsRate = Math.Abs(movedDeg) / dtSec;
                if (obsRate >= 8.0 && obsRate <= 75.0)
                {
                    _effectiveSteerRateDegS = Math.Clamp(
                        _effectiveSteerRateDegS + 0.15 * (obsRate - _effectiveSteerRateDegS),
                        10.0,
                        60.0);
                }
            }
            else if (Math.Abs(errDeg) >= 1.5 && Math.Abs(errDeg) < 5.0 && movedDeg * errDeg > 0.0)
            {
                double frac = Math.Clamp(movedDeg / errDeg, 0.05, 0.92);
                double obsLag = -dtSec / Math.Log(1.0 - frac);
                if (obsLag >= 0.04 && obsLag <= 0.35)
                {
                    _effectiveSteerLagSec = Math.Clamp(
                        _effectiveSteerLagSec + 0.12 * (obsLag - _effectiveSteerLagSec),
                        0.05,
                        0.25);
                }
            }
        }
        _prevCommandedSteerDeg = Math.Clamp(commandedSteerAngleDeg, -_chainConfig.MaxSteerAngleDeg, _chainConfig.MaxSteerAngleDeg);

        // 2. Unwrap tractor heading increment
        double dHeading = ImplementJointGeometry.WrapPi(tractorHeadingRad - _prevHeadingRad);
        _prevHeadingRad = tractorHeadingRad;
        _unwrappedHeadingRad += dHeading;
        _cumulativeKinTurnRad += dPhiKin;
        _cumulativeAbsKinTurnRad += dAbsPhiKin;

        bool updatedThisStep = false;

        // 3. Direct IMU yaw-rate update path (when supplied and valid)
        if (measuredImuYawRateRadS.HasValue && double.IsFinite(measuredImuYawRateRadS.Value))
        {
            double rImu = measuredImuYawRateRadS.Value;
            double maxSteadyWheelRateDegS = Math.Min(12.0, _chainConfig.SteerRateLimitDegS * 0.35);
            if (speedMs >= _options.MinSpeedMs &&
                Math.Abs(_estimatedWheelAngleDeg) >= 5.0 &&
                Math.Abs(endKinYawRate) >= _options.MinKinematicYawRateRadS &&
                wheelRateDegS <= maxSteadyWheelRateDegS)
            {
                double impliedRatio = rImu / endKinYawRate;
                if (impliedRatio > -0.25 && impliedRatio < 2.25)
                {
                    _variance = Math.Min(
                        _options.MaxVarianceCeiling,
                        _variance + _options.ProcessVariancePerSec * _timeSinceLastEtaUpdateSec);
                    _timeSinceLastEtaUpdateSec = 0.0;

                    double rScaled = _yawRateMeasVarRad2S2 * (0.10 / Math.Clamp(dtSec, 0.005, 0.20));
                    double s = endKinYawRate * endKinYawRate * _variance + rScaled;
                    double k = (_variance * endKinYawRate) / s;
                    double innovation = rImu - _eta * endKinYawRate;
                    double maxEtaDelta = Math.Clamp(dtSec * 0.35, 0.015, 0.08);
                    double etaStep = Math.Clamp(k * innovation, -maxEtaDelta, maxEtaDelta);

                    _eta = Math.Clamp(_eta + etaStep, _options.MinEta, _options.MaxEta);
                    _variance = Math.Max(_options.MinVarianceFloor, (1.0 - k * endKinYawRate) * _variance);
                    _updateCount++;
                    updatedThisStep = true;
                }
            }

            _hasAnchor = false;
            _lastEstimate = BuildEstimate(endKinYawRate, updatedThisStep);
            return _lastEstimate;
        }

        // 4. Windowed GPS heading integration path (rate-invariant across 10, 20, 50+ Hz)
        double stepAvgKinYawRate = dPhiKin / dtSec;
        bool stepExcited = speedMs >= _options.MinSpeedMs &&
                           Math.Abs(stepAvgKinYawRate) >= 0.6 * _options.MinKinematicYawRateRadS;

        if (!stepExcited)
        {
            // Reset integration anchor whenever turning stops so the next turn window starts cleanly
            _hasAnchor = false;
            _lastEstimate = BuildEstimate(endKinYawRate, isUpdating: false);
            return _lastEstimate;
        }

        if (!_hasAnchor)
        {
            // Seed anchor at the start of this excited interval (including the step that just occurred)
            _hasAnchor = true;
            _anchorTimeSec = _elapsedTimeSec - dtSec;
            _anchorUnwrappedHeadingRad = _unwrappedHeadingRad - dHeading;
            _anchorKinTurnRad = _cumulativeKinTurnRad - dPhiKin;
            _anchorAbsKinTurnRad = _cumulativeAbsKinTurnRad - dAbsPhiKin;
        }

        double windowDt = _elapsedTimeSec - _anchorTimeSec;
        if (windowDt + 1e-9 >= _options.HeadingWindowSec)
        {
            double deltaThetaMeas = _unwrappedHeadingRad - _anchorUnwrappedHeadingRad;
            double deltaPhiKin = _cumulativeKinTurnRad - _anchorKinTurnRad;
            double deltaAbsPhiKin = _cumulativeAbsKinTurnRad - _anchorAbsKinTurnRad;
            double windowMeanKinRate = deltaPhiKin / windowDt;

            // Advance anchor for the next non-overlapping window
            _anchorTimeSec = _elapsedTimeSec;
            _anchorUnwrappedHeadingRad = _unwrappedHeadingRad;
            _anchorKinTurnRad = _cumulativeKinTurnRad;
            _anchorAbsKinTurnRad = _cumulativeAbsKinTurnRad;

            if (Math.Abs(windowMeanKinRate) >= _options.MinKinematicYawRateRadS &&
                deltaAbsPhiKin > 1e-6 &&
                Math.Abs(deltaPhiKin) >= 0.80 * deltaAbsPhiKin)
            {
                double impliedWindowEta = deltaThetaMeas / deltaPhiKin;
                if (impliedWindowEta > -0.25 && impliedWindowEta < 2.25)
                {
                    _variance = Math.Min(
                        _options.MaxVarianceCeiling,
                        _variance + _options.ProcessVariancePerSec * _timeSinceLastEtaUpdateSec);
                    _timeSinceLastEtaUpdateSec = 0.0;

                    double s = deltaPhiKin * deltaPhiKin * _variance + _headingMeasVarRad2;
                    double k = (_variance * deltaPhiKin) / s;
                    double innovation = deltaThetaMeas - _eta * deltaPhiKin;

                    _eta = Math.Clamp(_eta + k * innovation, _options.MinEta, _options.MaxEta);
                    _variance = Math.Max(_options.MinVarianceFloor, (1.0 - k * deltaPhiKin) * _variance);
                    _updateCount++;
                    updatedThisStep = true;
                }
            }
        }

        _lastEstimate = BuildEstimate(endKinYawRate, updatedThisStep);
        return _lastEstimate;
    }

    private SteeringSlipEstimate BuildEstimate(double kinematicYawRateRadS, bool isUpdating)
    {
        double std = Math.Sqrt(Math.Max(0.0, _variance));
        double initStd = Math.Max(1e-6, _options.InitialEtaStd);
        double conf = _updateCount == 0
            ? 0.0
            : Math.Clamp(1.0 - (std / initStd), 0.0, 1.0);

        return new SteeringSlipEstimate(
            Eta: _eta,
            SlipRatio: 1.0 - _eta,
            UncertaintyStd: std,
            Confidence: conf,
            EstimatedWheelAngleDeg: _estimatedWheelAngleDeg,
            KinematicYawRateRadS: kinematicYawRateRadS,
            EffectiveYawRateRadS: _eta * kinematicYawRateRadS,
            IsActivelyUpdating: isUpdating,
            IsLooseGroundDetected: _updateCount >= 2 && _eta < _options.LooseGroundEtaThreshold,
            UpdateCount: _updateCount,
            EffectiveSteerRateDegS: _effectiveSteerRateDegS,
            EffectiveSteerLagSec: _effectiveSteerLagSec);
    }
}
