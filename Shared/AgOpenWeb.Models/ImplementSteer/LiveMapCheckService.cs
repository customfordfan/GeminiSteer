// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Real-time health state of the field terrain map relative to live tractor IMU measurements.
/// </summary>
public enum MapHealthStatus
{
    /// <summary>No terrain surface loaded or live tractor IMU is invalid.</summary>
    Unavailable = 0,

    /// <summary>Current vehicle position lies outside the mapped coverage region.</summary>
    Unmapped = 1,

    /// <summary>Map-derived slopes closely match live tractor IMU attitude.</summary>
    Healthy = 2,

    /// <summary>Rolling map slope accuracy has degraded below nominal confidence.</summary>
    Degraded = 3,

    /// <summary>Map slopes diverge significantly from live IMU (e.g. fresh earthwork, washout, or wrong map).</summary>
    Diverged = 4
}

/// <summary>
/// Configuration parameters for <see cref="LiveMapCheckService"/>.
/// </summary>
public sealed record LiveMapCheckOptions
{
    /// <summary>Slope tolerance in degrees for counting a mapped check as an accurate inlier (default 1.0°).</summary>
    public double AccuracyToleranceDeg { get; init; } = 1.0;

    /// <summary>Slope error threshold in degrees above which sustained mismatch triggers divergence (default 2.5°).</summary>
    public double DivergenceSlopeThresholdDeg { get; init; } = 2.5;

    /// <summary>Immediate gross slope discrepancy in degrees that triggers instant divergence (default 6.0°).</summary>
    public double GrossSpikeThresholdDeg { get; init; } = 6.0;

    /// <summary>Consecutive checks above DivergenceSlopeThresholdDeg required to latch Diverged state.</summary>
    public int DivergenceConfirmCount { get; init; } = 4;

    /// <summary>Consecutive accurate checks required to recover from Diverged back to Healthy.</summary>
    public int RecoveryConfirmCount { get; init; } = 6;

    /// <summary>Minimum distance moved (m) between statistical window samples so parked vehicles do not skew metrics.</summary>
    public double MinSpatialSampleStepM { get; init; } = 0.25;

    /// <summary>Number of spatially distinct samples retained in the rolling accuracy window.</summary>
    public int RollingWindowSize { get; init; } = 200;

    /// <summary>Minimum rolling samples before Degraded status can be asserted from rolling inlier ratio.</summary>
    public int MinSamplesForStatisticalCheck { get; init; } = 20;

    /// <summary>Minimum rolling inlier ratio (within AccuracyToleranceDeg) required to remain Healthy.</summary>
    public double MinHealthyInlierRatio { get; init; } = 0.80;
}

/// <summary>
/// Zero-allocation snapshot produced by each <see cref="ILiveMapCheckService.Evaluate"/> tick.
/// </summary>
public readonly record struct LiveMapCheckResult(
    MapHealthStatus Status,
    bool CanTrustMap,
    double TrustWeight,
    GroundSlope MapSlope,
    double RollErrorDeg,
    double PitchErrorDeg,
    double SlopeErrorMagnitudeDeg,
    double ElevationErrorM,
    double RollingInlierRatio,
    double SessionInlierRatio,
    int TotalMappedSamples,
    string Reason);

/// <summary>
/// Continuously compares live tractor IMU attitude (roll/pitch) against map-derived ground slopes
/// to validate map accuracy and detect unmapped obstacles or fresh earthwork.
/// </summary>
public interface ILiveMapCheckService
{
    LiveMapCheckOptions Options { get; }
    MapHealthStatus CurrentStatus { get; }
    LiveMapCheckResult LastResult { get; }

    int TotalMappedSamples { get; }
    int SamplesWithinTolerance { get; }
    double SessionInlierRatio { get; }
    double RollingInlierRatio { get; }
    double RmsRollErrorDeg { get; }
    double RmsPitchErrorDeg { get; }
    double RmsSlopeErrorDeg { get; }
    double MaxSlopeErrorDeg { get; }

    void Reset();

    /// <summary>
    /// Compares live tractor ground-level pose and IMU attitude against <paramref name="terrain"/>.
    /// </summary>
    LiveMapCheckResult Evaluate(
        ITerrainSurface? terrain,
        double easting,
        double northing,
        double headingRad,
        double liveRollRad,
        double livePitchRad = 0.0,
        double liveGroundElevationM = double.NaN,
        bool imuValid = true,
        bool hasLivePitch = true);
}

/// <summary>
/// Zero-allocation real-time map slope validator with rolling spatial statistics,
/// transient clod/bump filtering, immediate gross obstacle tripping, and recovery hysteresis.
/// </summary>
public sealed class LiveMapCheckService : ILiveMapCheckService
{
    private const string ReasonUnavailable = "Terrain map or live IMU unavailable";
    private const string ReasonUnmapped = "Outside mapped terrain coverage";
    private const string ReasonHealthy = "Map agrees with live IMU";
    private const string ReasonDegraded = "Rolling map slope accuracy below threshold";
    private const string ReasonDivergedSpike = "Acute terrain slope divergence detected";
    private const string ReasonDivergedSustained = "Sustained terrain slope divergence detected";

    private readonly LiveMapCheckOptions _options;
    private readonly double[] _rollingErrors;
    private readonly double _minStepSq;

    private int _rollingHead;
    private int _rollingCount;
    private int _rollingInliers;

    private int _totalMappedSamples;
    private int _sessionInliers;
    private double _sumSqRollErr;
    private double _sumSqPitchErr;
    private double _sumSqSlopeErr;
    private double _maxSlopeErrDeg;

    private double _lastSampleE = double.NaN;
    private double _lastSampleN = double.NaN;

    private int _consecutiveDivergent;
    private int _consecutiveHealthy;
    private bool _isLatchedDiverged;
    private string _divergedReason = ReasonDivergedSustained;

    private MapHealthStatus _currentStatus = MapHealthStatus.Unavailable;
    private LiveMapCheckResult _lastResult;

    public LiveMapCheckService(LiveMapCheckOptions? options = null)
    {
        _options = options ?? new LiveMapCheckOptions();
        int windowSize = Math.Max(4, _options.RollingWindowSize);
        _rollingErrors = new double[windowSize];
        _minStepSq = _options.MinSpatialSampleStepM * _options.MinSpatialSampleStepM;
        Reset();
    }

    public LiveMapCheckOptions Options => _options;
    public MapHealthStatus CurrentStatus => _currentStatus;
    public LiveMapCheckResult LastResult => _lastResult;

    public int TotalMappedSamples => _totalMappedSamples;
    public int SamplesWithinTolerance => _sessionInliers;
    public double SessionInlierRatio => _totalMappedSamples > 0 ? (double)_sessionInliers / _totalMappedSamples : 1.0;
    public double RollingInlierRatio => _rollingCount > 0 ? (double)_rollingInliers / _rollingCount : 1.0;
    public double RmsRollErrorDeg => _totalMappedSamples > 0 ? Math.Sqrt(_sumSqRollErr / _totalMappedSamples) : 0.0;
    public double RmsPitchErrorDeg => _totalMappedSamples > 0 ? Math.Sqrt(_sumSqPitchErr / _totalMappedSamples) : 0.0;
    public double RmsSlopeErrorDeg => _totalMappedSamples > 0 ? Math.Sqrt(_sumSqSlopeErr / _totalMappedSamples) : 0.0;
    public double MaxSlopeErrorDeg => _maxSlopeErrDeg;

    public void Reset()
    {
        Array.Clear(_rollingErrors, 0, _rollingErrors.Length);
        _rollingHead = 0;
        _rollingCount = 0;
        _rollingInliers = 0;

        _totalMappedSamples = 0;
        _sessionInliers = 0;
        _sumSqRollErr = 0.0;
        _sumSqPitchErr = 0.0;
        _sumSqSlopeErr = 0.0;
        _maxSlopeErrDeg = 0.0;

        _lastSampleE = double.NaN;
        _lastSampleN = double.NaN;

        _consecutiveDivergent = 0;
        _consecutiveHealthy = 0;
        _isLatchedDiverged = false;
        _divergedReason = ReasonDivergedSustained;

        _currentStatus = MapHealthStatus.Unavailable;
        _lastResult = new LiveMapCheckResult(
            MapHealthStatus.Unavailable,
            CanTrustMap: false,
            TrustWeight: 0.0,
            GroundSlope.Flat,
            0.0,
            0.0,
            0.0,
            0.0,
            1.0,
            1.0,
            0,
            ReasonUnavailable);
    }

    public LiveMapCheckResult Evaluate(
        ITerrainSurface? terrain,
        double easting,
        double northing,
        double headingRad,
        double liveRollRad,
        double livePitchRad = 0.0,
        double liveGroundElevationM = double.NaN,
        bool imuValid = true,
        bool hasLivePitch = true)
    {
        if (terrain is null ||
            !imuValid ||
            !double.IsFinite(easting) ||
            !double.IsFinite(northing) ||
            !double.IsFinite(headingRad) ||
            !double.IsFinite(liveRollRad) ||
            (hasLivePitch && !double.IsFinite(livePitchRad)))
        {
            _currentStatus = MapHealthStatus.Unavailable;
            _lastResult = new LiveMapCheckResult(
                MapHealthStatus.Unavailable,
                CanTrustMap: false,
                TrustWeight: 0.0,
                GroundSlope.Flat,
                0.0,
                0.0,
                0.0,
                0.0,
                RollingInlierRatio,
                SessionInlierRatio,
                _totalMappedSamples,
                ReasonUnavailable);
            return _lastResult;
        }

        GroundSlope mapSlope;
        if (terrain is ITerrainGridSurface gridSurface)
        {
            if (!gridSurface.TryGetSlopeAt(easting, northing, headingRad, out mapSlope))
            {
                _currentStatus = MapHealthStatus.Unmapped;
                _lastResult = new LiveMapCheckResult(
                    MapHealthStatus.Unmapped,
                    CanTrustMap: false,
                    TrustWeight: 0.0,
                    GroundSlope.Flat,
                    0.0,
                    0.0,
                    0.0,
                    0.0,
                    RollingInlierRatio,
                    SessionInlierRatio,
                    _totalMappedSamples,
                    ReasonUnmapped);
                return _lastResult;
            }
        }
        else
        {
            mapSlope = terrain.GetSlopeAt(easting, northing, headingRad);
        }

        const double radToDeg = 180.0 / Math.PI;
        double liveRollDeg = liveRollRad * radToDeg;
        double livePitchDeg = hasLivePitch ? (livePitchRad * radToDeg) : 0.0;

        double rollErrDeg = liveRollDeg - mapSlope.RollDeg;
        double pitchErrDeg = hasLivePitch ? (livePitchDeg - mapSlope.PitchDeg) : 0.0;
        double slopeErrMagDeg = hasLivePitch
            ? Math.Sqrt(rollErrDeg * rollErrDeg + pitchErrDeg * pitchErrDeg)
            : Math.Abs(rollErrDeg);

        double elevErrM = double.IsFinite(liveGroundElevationM)
            ? (liveGroundElevationM - mapSlope.ElevationM)
            : 0.0;

        // 1. Update spatially gated statistical window
        bool recordSpatialSample = double.IsNaN(_lastSampleE);
        if (!recordSpatialSample)
        {
            double de = easting - _lastSampleE;
            double dn = northing - _lastSampleN;
            recordSpatialSample = (de * de + dn * dn) >= _minStepSq;
        }

        if (recordSpatialSample)
        {
            _lastSampleE = easting;
            _lastSampleN = northing;
            RecordWindowSample(rollErrDeg, pitchErrDeg, slopeErrMagDeg);
        }

        // 2. Real-time divergence & recovery state machine
        if (slopeErrMagDeg >= _options.GrossSpikeThresholdDeg)
        {
            _isLatchedDiverged = true;
            _consecutiveDivergent = _options.DivergenceConfirmCount;
            _consecutiveHealthy = 0;
            _divergedReason = ReasonDivergedSpike;
        }
        else if (slopeErrMagDeg >= _options.DivergenceSlopeThresholdDeg)
        {
            _consecutiveDivergent++;
            _consecutiveHealthy = 0;
            if (_consecutiveDivergent >= _options.DivergenceConfirmCount)
            {
                _isLatchedDiverged = true;
                _divergedReason = ReasonDivergedSustained;
            }
        }
        else
        {
            _consecutiveDivergent = 0;
            if (_isLatchedDiverged)
            {
                // Require clean agreement to recover out of Diverged state
                double recoveryCeiling = Math.Max(_options.AccuracyToleranceDeg, _options.DivergenceSlopeThresholdDeg * 0.6);
                if (slopeErrMagDeg <= recoveryCeiling)
                {
                    _consecutiveHealthy++;
                    if (_consecutiveHealthy >= _options.RecoveryConfirmCount)
                    {
                        _isLatchedDiverged = false;
                        // Reset rolling baseline to the confirmed clean recovery streak so localized
                        // earthwork anomalies do not keep the intact map Degraded for 100 m afterward.
                        ResetRollingWindowWithCleanCount(_consecutiveHealthy);
                        _consecutiveHealthy = 0;
                    }
                }
                else
                {
                    _consecutiveHealthy = 0;
                }
            }
        }

        // 3. Determine composite status & preview trust weight
        MapHealthStatus status;
        bool canTrust;
        double trustWeight;
        string reason;

        double rollingRatio = RollingInlierRatio;

        if (_isLatchedDiverged)
        {
            status = MapHealthStatus.Diverged;
            canTrust = false;
            trustWeight = 0.0;
            reason = _divergedReason;
        }
        else if (_rollingCount >= _options.MinSamplesForStatisticalCheck && rollingRatio < _options.MinHealthyInlierRatio)
        {
            status = MapHealthStatus.Degraded;
            // Allow degraded map only partial weight if mildly noisy, or zero if severely inaccurate
            canTrust = false;
            trustWeight = 0.0;
            reason = ReasonDegraded;
        }
        else
        {
            status = MapHealthStatus.Healthy;
            canTrust = true;
            // Smoothly taper weight slightly only if momentary unconfirmed bump is happening
            trustWeight = _consecutiveDivergent > 0
                ? Math.Clamp(1.0 - (double)_consecutiveDivergent / _options.DivergenceConfirmCount, 0.25, 1.0)
                : 1.0;
            reason = ReasonHealthy;
        }

        _currentStatus = status;
        _lastResult = new LiveMapCheckResult(
            status,
            canTrust,
            trustWeight,
            mapSlope,
            rollErrDeg,
            pitchErrDeg,
            slopeErrMagDeg,
            elevErrM,
            rollingRatio,
            SessionInlierRatio,
            _totalMappedSamples,
            reason);

        return _lastResult;
    }

    private void RecordWindowSample(double rollErrDeg, double pitchErrDeg, double slopeErrMagDeg)
    {
        bool isInlier = slopeErrMagDeg <= _options.AccuracyToleranceDeg;

        if (_rollingCount == _rollingErrors.Length)
        {
            bool evictedWasInlier = _rollingErrors[_rollingHead] <= _options.AccuracyToleranceDeg;
            if (evictedWasInlier) _rollingInliers--;
        }
        else
        {
            _rollingCount++;
        }

        _rollingErrors[_rollingHead] = slopeErrMagDeg;
        _rollingHead = (_rollingHead + 1) % _rollingErrors.Length;
        if (isInlier) _rollingInliers++;

        _totalMappedSamples++;
        if (isInlier) _sessionInliers++;
        _sumSqRollErr += rollErrDeg * rollErrDeg;
        _sumSqPitchErr += pitchErrDeg * pitchErrDeg;
        _sumSqSlopeErr += slopeErrMagDeg * slopeErrMagDeg;
        if (slopeErrMagDeg > _maxSlopeErrDeg) _maxSlopeErrDeg = slopeErrMagDeg;
    }

    private void ResetRollingWindowWithCleanCount(int cleanSamples)
    {
        int count = Math.Clamp(cleanSamples, 0, _rollingErrors.Length);
        Array.Clear(_rollingErrors, 0, _rollingErrors.Length);
        _rollingHead = count % _rollingErrors.Length;
        _rollingCount = count;
        _rollingInliers = count;
    }
}
