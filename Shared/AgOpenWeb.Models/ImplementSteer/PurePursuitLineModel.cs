// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Tuning options for the tractor-only Pure Pursuit baseline model, matching AgOpenWeb's
/// standard <c>GuidanceConfig</c> and <c>TrackGuidanceService</c> defaults.
/// </summary>
public sealed record PurePursuitLineOptions
{
    /// <summary>Base hold look-ahead factor on the line (default 3.0).</summary>
    public double GoalPointLookAheadHold { get; init; } = 3.0;

    /// <summary>Speed look-ahead multiplier (default 1.5).</summary>
    public double GoalPointLookAheadMult { get; init; } = 1.5;

    /// <summary>Acquire factor applied when off the line &gt;= 0.4 m (default 0.9).</summary>
    public double GoalPointAcquireFactor { get; init; } = 0.9;

    /// <summary>Minimum look-ahead distance in meters (default 2.0 m).</summary>
    public double MinLookAheadDistanceM { get; init; } = 2.0;

    /// <summary>Pure Pursuit pivot integral gain (default 0.0).</summary>
    public double PurePursuitIntegralGain { get; init; } = 0.0;

    /// <summary>Optional tractor IMU roll side-hill compensation factor (deg steer per deg roll, default 0.0).</summary>
    public double SideHillCompFactor { get; init; } = 0.0;
}

/// <summary>
/// Output from one cycle of tractor-only <see cref="PurePursuitLineModel"/> guidance.
/// </summary>
public readonly record struct PurePursuitGuidanceResult(
    double CommandedSteerAngleDeg,
    double TractorCrossTrackM,
    double WorkingPointCrossTrackM,
    double LookAheadDistanceM,
    double GoalPointEasting,
    double GoalPointNorthing,
    double PurePursuitRadiusM,
    double HeadingErrorDeg,
    bool IsAtEndOfTrack);

/// <summary>
/// Standalone tractor-only Pure Pursuit line and curve guidance model in <c>AgOpenWeb.Models</c>,
/// faithfully replicating AgOpenWeb's standard Pure Pursuit geometry, speed-scaled lookahead,
/// integral accumulation, and tractor roll compensation for clean side-by-side baseline evaluation
/// against <see cref="ImplementLineMpcController"/>.
/// </summary>
public sealed class PurePursuitLineModel
{
    private const double RadToDeg = 180.0 / Math.PI;

    private readonly KinematicChainConfig _config;
    private readonly PurePursuitLineOptions _options;

    private double _lastTractorXteM;
    private double _filteredPivotErrM;
    private double _lastSampledPivotErrM;
    private double _pivotDerivMs;
    private double _elapsedDerivSec;
    private double _integralRad;
    private int _lastTractorSegHint = -1;
    private int _lastWpSegHint = -1;

    private Track.Track? _cachedTrackRef;
    private int _cachedTrackPointCount;
    private GuidanceLinePreview? _cachedPreview;

    public PurePursuitLineModel(
        KinematicChainConfig config,
        PurePursuitLineOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _options = options ?? new PurePursuitLineOptions();
    }

    public KinematicChainConfig ChainConfig => _config;
    public PurePursuitLineOptions Options => _options;

    public void Reset()
    {
        _lastTractorXteM = 0.0;
        _filteredPivotErrM = 0.0;
        _lastSampledPivotErrM = 0.0;
        _pivotDerivMs = 0.0;
        _elapsedDerivSec = 0.0;
        _integralRad = 0.0;
        _lastTractorSegHint = -1;
        _lastWpSegHint = -1;
    }

    /// <summary>
    /// Computes tractor-only Pure Pursuit steering from an <see cref="ImplementEstimatorSnapshot"/> on a <see cref="Track.Track"/>.
    /// </summary>
    public PurePursuitGuidanceResult Compute(
        ImplementEstimatorSnapshot snapshot,
        Track.Track track,
        double dtSec)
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
            _lastWpSegHint = -1;
        }

        return Compute(
            snapshot.TractorAxleE,
            snapshot.TractorAxleN,
            snapshot.TractorHeadingRad,
            snapshot.GroundSpeedMs,
            snapshot.TractorRollDeg,
            snapshot.WorkingPointE,
            snapshot.WorkingPointN,
            _cachedPreview,
            dtSec);
    }

    /// <summary>
    /// Computes tractor-only Pure Pursuit steering from an <see cref="ImplementEstimatorSnapshot"/> on a <see cref="GuidanceLinePreview"/>.
    /// </summary>
    public PurePursuitGuidanceResult Compute(
        ImplementEstimatorSnapshot snapshot,
        GuidanceLinePreview path,
        double dtSec)
    {
        return Compute(
            snapshot.TractorAxleE,
            snapshot.TractorAxleN,
            snapshot.TractorHeadingRad,
            snapshot.GroundSpeedMs,
            snapshot.TractorRollDeg,
            snapshot.WorkingPointE,
            snapshot.WorkingPointN,
            path,
            dtSec);
    }

    /// <summary>
    /// Computes tractor-only Pure Pursuit steering directly from tractor rear-axle pose and speed.
    /// Accounts for static rigid <c>ImplementOffset</c> (just as standard AgOpenWeb pass geometry shifts
    /// the tractor line for an offset-hitched tool), while remaining purely tractor-guided.
    /// </summary>
    public PurePursuitGuidanceResult Compute(
        double tractorAxleE,
        double tractorAxleN,
        double tractorHeadingRad,
        double speedMs,
        double tractorRollDeg,
        double workingPointE,
        double workingPointN,
        GuidanceLinePreview path,
        double dtSec)
    {
        ArgumentNullException.ThrowIfNull(path);

        path.AcquireDirectionFromHeading(tractorAxleE, tractorAxleN, tractorHeadingRad);

        var tProj = path.Project(tractorAxleE, tractorAxleN, _lastTractorSegHint);
        var wProj = path.Project(workingPointE, workingPointN, _lastWpSegHint);
        _lastTractorSegHint = tProj.SegmentIndex;
        _lastWpSegHint = wProj.SegmentIndex;

        // Tractor target line is shifted by -ImplementOffset so a rigid laterally offset tool centers on the path
        double tractorTargetXteM = tProj.SignedCrossTrackM + _config.ImplementOffset;

        double dt = dtSec > 1e-4 ? Math.Clamp(dtSec, 0.005, 0.50) : 0.10;
        double speedKmh = Math.Abs(speedMs) * 3.6;

        // 1. Speed- and error-scaled lookahead distance (matches AgOpenGPS CVehicle.UpdateGoalPointDistance)
        double absLastXte = Math.Abs(_lastTractorXteM);
        double acquireBlend = Math.Clamp((absLastXte - 0.10) / 0.30, 0.0, 1.0);
        double holdFactor = _options.GoalPointLookAheadHold *
                            ((1.0 - acquireBlend) + _options.GoalPointAcquireFactor * acquireBlend);
        double lookAheadM = Math.Max(
            _options.MinLookAheadDistanceM,
            holdFactor + speedKmh * 0.05 * _options.GoalPointLookAheadMult * holdFactor);

        _lastTractorXteM = tractorTargetXteM;

        // 2. Pure Pursuit integral term (matches TrackGuidanceService.CalculateIntegralTerm)
        UpdateIntegral(tractorTargetXteM, speedKmh, dt);

        // 3. Goal point lookahead along the reference path (with static lateral implement offset shift)
        var goalSample = path.SampleAtTravelStation(tProj.StationM + lookAheadM, tProj.SegmentIndex);
        double goalRightShift = -_config.ImplementOffset;
        double goalE = goalSample.Easting + Math.Cos(goalSample.HeadingRad) * goalRightShift;
        double goalN = goalSample.Northing - Math.Sin(goalSample.HeadingRad) * goalRightShift;

        // 4. Pure Pursuit circular arc curvature and front-wheel steering formula
        double dE = goalE - tractorAxleE;
        double dN = goalN - tractorAxleN;
        double goalDistSq = Math.Max(0.25, dE * dE + dN * dN);

        // Effective heading with integral adjustment
        double effHeading = tractorHeadingRad - _integralRad;
        // Lateral offset of goal point in tractor frame (+ right of tractor heading, - left)
        double lateralOffsetRight = dE * Math.Cos(effHeading) - dN * Math.Sin(effHeading);

        double ppRadiusM = Math.Abs(lateralOffsetRight) > 1e-6
            ? Math.Clamp(goalDistSq / (2.0 * lateralOffsetRight), -500.0, 500.0)
            : 500.0;

        double steerDeg = Math.Atan(2.0 * lateralOffsetRight * _config.Wheelbase / goalDistSq) * RadToDeg;

        // Optional tractor roll side-hill compensation (matches TrackGuidanceService: steer += roll * -factor)
        if (double.IsFinite(tractorRollDeg) && Math.Abs(_options.SideHillCompFactor) > 1e-6)
        {
            steerDeg += tractorRollDeg * (-_options.SideHillCompFactor);
        }

        steerDeg = Math.Clamp(steerDeg, -_config.MaxSteerAngleDeg, _config.MaxSteerAngleDeg);
        double headingErrDeg = ImplementJointGeometry.WrapPi(tractorHeadingRad - tProj.PathHeadingRad) * RadToDeg;

        return new PurePursuitGuidanceResult(
            steerDeg,
            tProj.SignedCrossTrackM,
            wProj.SignedCrossTrackM,
            lookAheadM,
            goalE,
            goalN,
            ppRadiusM,
            headingErrDeg,
            IsAtEndOfTrack: goalSample.IsPastOpenEnd || tProj.IsPastOpenEnd);
    }

    private void UpdateIntegral(double pivotErrM, double speedKmh, double dt)
    {
        if (_options.PurePursuitIntegralGain == 0.0)
        {
            _integralRad = 0.0;
            return;
        }

        double dtScale = dt / 0.10;
        double alpha = 1.0 - Math.Pow(0.80, dtScale);
        _filteredPivotErrM = pivotErrM * alpha + _filteredPivotErrM * (1.0 - alpha);
        _elapsedDerivSec += dt;

        if (_elapsedDerivSec >= 0.499)
        {
            _pivotDerivMs = (_filteredPivotErrM - _lastSampledPivotErrM) / _elapsedDerivSec;
            _lastSampledPivotErrM = _filteredPivotErrM;
            _elapsedDerivSec = 0.0;
        }

        if (speedKmh > 2.5 && Math.Abs(_pivotDerivMs) < 0.10)
        {
            if ((_integralRad < 0.0 && pivotErrM < 0.0) || (_integralRad > 0.0 && pivotErrM > 0.0))
            {
                _integralRad += _filteredPivotErrM * _options.PurePursuitIntegralGain * -0.04 * dtScale;
            }
            else if (Math.Abs(pivotErrM) > 0.02)
            {
                _integralRad = Math.Clamp(
                    _integralRad + _filteredPivotErrM * _options.PurePursuitIntegralGain * -0.02 * dtScale,
                    -0.20,
                    0.20);
            }
        }
        else
        {
            _integralRad *= Math.Pow(0.95, dtScale);
        }
    }
}
