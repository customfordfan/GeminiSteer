// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Operational state of <see cref="TerrainMapHealer"/> during field work.
/// </summary>
public enum TerrainHealState
{
    /// <summary>No healable terrain grid or valid live attitude available.</summary>
    Inactive = 0,

    /// <summary>Live ground matches the stored 3D field map within tolerance.</summary>
    MonitoringClean = 1,

    /// <summary>Observing a potential ground change; waiting for sustained distance confirmation to rule out bumps/rocks.</summary>
    PendingConfirmation = 2,

    /// <summary>Confirmed sustained ground change (e.g., reshaped terrace, ditch, filled washout); actively healing grid.</summary>
    HealingActive = 3
}

/// <summary>
/// Configuration parameters for <see cref="TerrainMapHealer"/>.
/// </summary>
public sealed record TerrainMapHealerOptions
{
    /// <summary>Minimum tractor travel distance (m) between spatial healing evaluations (default 0.12 m).</summary>
    public double SampleIntervalM { get; init; } = 0.12;

    /// <summary>Short spatial low-pass length (m) suppressing white RTK vertical jitter and IMU vibration on stamped values (default 0.20 m).</summary>
    public double SensorSmoothingLengthM { get; init; } = 0.20;

    /// <summary>Slope error threshold in degrees that flags a spatial sample as divergent from the map (default 1.5°).</summary>
    public double HealSlopeTriggerDeg { get; init; } = 1.5;

    /// <summary>Ground elevation error threshold in meters that flags a spatial sample as divergent (default 0.10 m).</summary>
    public double HealElevationTriggerM { get; init; } = 0.10;

    /// <summary>
    /// Minimum sustained travel distance (m) of coherent divergence required before confirming real earthwork
    /// and updating the field map. Shorter anomalies strictly under this length (&lt; 1.0 m, such as rocks, clods,
    /// or small mounds) are ignored (default 1.0 m).
    /// </summary>
    public double MinSustainedDistanceM { get; init; } = 1.0;

    /// <summary>
    /// Minimum directional coherence [0..1] of slope/elevation residuals across the confirmation window so
    /// zero-mean washboard chatter does not overwrite smooth terrain (default 0.55).
    /// </summary>
    public double MinDirectionalCoherence { get; init; } = 0.55;

    /// <summary>
    /// Causal lag distance (m) behind the tractor rear axle at which confirmed healing stamps are committed
    /// into <see cref="FieldTerrainGrid"/>. Keeping CommitLagDistanceM &gt; ElevationHealRadiusM guarantees
    /// live map checks at the tractor axle always evaluate the unhealed map ahead (default 5.5 m).
    /// </summary>
    public double CommitLagDistanceM { get; init; } = 5.5;

    /// <summary>Smooth exit blend distance (m) stamped after leaving confirmed earthwork back onto intact map (default 1.5 m).</summary>
    public double ExitBlendTailDistanceM { get; init; } = 1.5;

    /// <summary>Radius in meters for Shepard-Hermite C2 elevation healing stamps (default 5.2 m).</summary>
    public double ElevationHealRadiusM { get; init; } = 5.2;

    /// <summary>Radius in meters for Shepard-Hermite C2 world-gradient healing stamps (default 4.8 m).</summary>
    public double GradientHealRadiusM { get; init; } = 4.8;

    /// <summary>Per-stamp blending gain in (0, 1] applied at the center of the kernel (default 0.65).</summary>
    public double HealGain { get; init; } = 0.65;

    /// <summary>Distance jump (m) treated as a pass break, flushing confirmed stamps from the finished pass (default 5.0 m).</summary>
    public double PassBreakDistanceM { get; init; } = 5.0;

    /// <summary>Maximum plausible terrain slope magnitude tan(angle) accepted for map healing (default 1.0 = 45°).</summary>
    public double MaxPlausibleSlopeTan { get; init; } = 1.0;

    /// <summary>Whether sustained driving across unmapped gaps inside the grid bounds populates those cells (default true).</summary>
    public bool FillUnmappedGridGaps { get; init; } = true;
}

/// <summary>
/// Zero-allocation result emitted by <see cref="ITerrainMapHealer.Observe"/>.
/// </summary>
public readonly record struct TerrainMapHealResult(
    TerrainHealState State,
    bool AppliedHealThisStep,
    int NodesUpdatedThisStep,
    int TotalHealedStamps,
    int TotalHealedNodes,
    int RejectedBumpSampleCount,
    double SustainedDivergenceDistanceM,
    string Reason);

/// <summary>
/// Continuously compares live tractor ground pose (elevation, roll, pitch) against a <see cref="FieldTerrainGrid"/>,
/// filters out brief rocks/bumps/noise, and automatically heals sustained ground changes in place with zero heap allocations.
/// </summary>
public interface ITerrainMapHealer
{
    TerrainMapHealerOptions Options { get; }
    TerrainHealState CurrentState { get; }
    TerrainMapHealResult LastResult { get; }

    int TotalHealedStamps { get; }
    int TotalHealedNodes { get; }
    int RejectedBumpSampleCount { get; }

    void Reset();

    /// <summary>
    /// Flushes any already-confirmed healing samples still waiting inside the causal commit lag window
    /// (for example when reaching the headland at the end of a pass) and clears unconfirmed bumps.
    /// </summary>
    int FlushPass(FieldTerrainGrid? grid);

    /// <summary>
    /// Observes a live ground-level tractor pose and updates <paramref name="grid"/> in place when sustained
    /// terrain changes are confirmed. Zero heap allocations.
    /// </summary>
    TerrainMapHealResult Observe(
        FieldTerrainGrid? grid,
        double easting,
        double northing,
        double headingRad,
        double liveRollRad,
        double livePitchRad,
        double liveGroundElevationM,
        bool imuValid = true,
        bool hasLivePitch = true);
}

/// <summary>
/// Zero-allocation real-time 3D field map self-healer with spatial bump rejection, coherence verification,
/// and causal-lag Wendland C2 Hermite stamping.
/// </summary>
public sealed class TerrainMapHealer : ITerrainMapHealer
{
    private const double RadToDeg = 180.0 / Math.PI;

    private const string ReasonInactive = "Healable terrain grid or live IMU unavailable";
    private const string ReasonClean = "Terrain agrees with stored 3D map";
    private const string ReasonPending = "Evaluating potential terrain change";
    private const string ReasonHealing = "Healing sustained terrain change into 3D map";
    private const string ReasonFlushed = "Flushed confirmed pass terrain updates";

    private struct PendingHealSample
    {
        public double Easting;
        public double Northing;
        public double ElevationM;
        public double DzDe;
        public double DzDn;
        public double DeltaGe;
        public double DeltaGn;
        public double DeltaZ;
        public double CumulativeDistM;
        public bool HasValidElevation;
        public bool IsDivergent;
        public bool IsConfirmed;
    }

    private readonly TerrainMapHealerOptions _options;
    private readonly PendingHealSample[] _queue;
    private readonly int _queueCapacity;
    private readonly double _sampleStepSq;

    private int _queueHead;
    private int _queueCount;

    private bool _hasAnchor;
    private double _lastSampleE;
    private double _lastSampleN;
    private double _cumulativeDistM;

    private bool _hasSmoothedObs;
    private double _smoothElevM;
    private double _smoothGe;
    private double _smoothGn;

    private bool _inConfirmedEarthwork;
    private bool _hasActiveDivergence;
    private double _divergenceStartDistM;
    private double _activeDivergentDistM;
    private double _cleanRecoveryDistM;
    private double _exitTailRemainingM;

    private int _totalHealedStamps;
    private int _totalHealedNodes;
    private int _rejectedBumpSamples;

    private TerrainHealState _currentState = TerrainHealState.Inactive;
    private TerrainMapHealResult _lastResult;

    public TerrainMapHealer(TerrainMapHealerOptions? options = null)
    {
        _options = options ?? new TerrainMapHealerOptions();
        double step = Math.Max(0.05, _options.SampleIntervalM);
        _sampleStepSq = step * step;

        double maxWindowDist = Math.Max(_options.CommitLagDistanceM, _options.MinSustainedDistanceM) + 6.0;
        _queueCapacity = Math.Clamp((int)Math.Ceiling(maxWindowDist / step) + 16, 32, 256);
        _queue = new PendingHealSample[_queueCapacity];

        Reset();
    }

    public TerrainMapHealerOptions Options => _options;
    public TerrainHealState CurrentState => _currentState;
    public TerrainMapHealResult LastResult => _lastResult;

    public int TotalHealedStamps => _totalHealedStamps;
    public int TotalHealedNodes => _totalHealedNodes;
    public int RejectedBumpSampleCount => _rejectedBumpSamples;

    public void Reset()
    {
        Array.Clear(_queue, 0, _queue.Length);
        _queueHead = 0;
        _queueCount = 0;

        _hasAnchor = false;
        _lastSampleE = 0.0;
        _lastSampleN = 0.0;
        _cumulativeDistM = 0.0;

        _hasSmoothedObs = false;
        _smoothElevM = 0.0;
        _smoothGe = 0.0;
        _smoothGn = 0.0;

        _inConfirmedEarthwork = false;
        _hasActiveDivergence = false;
        _divergenceStartDistM = 0.0;
        _activeDivergentDistM = 0.0;
        _cleanRecoveryDistM = 0.0;
        _exitTailRemainingM = 0.0;

        _totalHealedStamps = 0;
        _totalHealedNodes = 0;
        _rejectedBumpSamples = 0;

        _currentState = TerrainHealState.Inactive;
        _lastResult = new TerrainMapHealResult(
            TerrainHealState.Inactive,
            AppliedHealThisStep: false,
            NodesUpdatedThisStep: 0,
            TotalHealedStamps: 0,
            TotalHealedNodes: 0,
            RejectedBumpSampleCount: 0,
            SustainedDivergenceDistanceM: 0.0,
            ReasonInactive);
    }

    public int FlushPass(FieldTerrainGrid? grid)
    {
        int updatedNodes = 0;
        while (_queueCount > 0)
        {
            ref var slot = ref _queue[_queueHead];
            _queueHead = (_queueHead + 1) % _queueCapacity;
            _queueCount--;

            if (slot.IsConfirmed && grid is not null && grid.Cols >= 2)
            {
                updatedNodes += ApplyStamp(grid, in slot);
            }
            else if (slot.IsDivergent && !slot.IsConfirmed)
            {
                _rejectedBumpSamples++;
            }
        }

        _hasAnchor = false;
        _hasSmoothedObs = false;
        _inConfirmedEarthwork = false;
        _hasActiveDivergence = false;
        _divergenceStartDistM = 0.0;
        _activeDivergentDistM = 0.0;
        _cleanRecoveryDistM = 0.0;
        _exitTailRemainingM = 0.0;

        grid?.ResetHealPassWeights();

        if (updatedNodes > 0)
        {
            _lastResult = new TerrainMapHealResult(
                TerrainHealState.MonitoringClean,
                AppliedHealThisStep: true,
                NodesUpdatedThisStep: updatedNodes,
                _totalHealedStamps,
                _totalHealedNodes,
                _rejectedBumpSamples,
                0.0,
                ReasonFlushed);
        }

        return updatedNodes;
    }

    public TerrainMapHealResult Observe(
        FieldTerrainGrid? grid,
        double easting,
        double northing,
        double headingRad,
        double liveRollRad,
        double livePitchRad,
        double liveGroundElevationM,
        bool imuValid = true,
        bool hasLivePitch = true)
    {
        if (grid is null ||
            grid.Cols < 2 ||
            grid.Rows < 2 ||
            !imuValid ||
            !double.IsFinite(easting) ||
            !double.IsFinite(northing) ||
            !double.IsFinite(headingRad) ||
            !double.IsFinite(liveRollRad) ||
            (hasLivePitch && !double.IsFinite(livePitchRad)))
        {
            _currentState = TerrainHealState.Inactive;
            _lastResult = new TerrainMapHealResult(
                TerrainHealState.Inactive,
                AppliedHealThisStep: false,
                NodesUpdatedThisStep: 0,
                _totalHealedStamps,
                _totalHealedNodes,
                _rejectedBumpSamples,
                _activeDivergentDistM,
                ReasonInactive);
            return _lastResult;
        }

        double effPitchRad = hasLivePitch ? livePitchRad : 0.0;
        var (rawGe, rawGn) = GroundSlope.ToWorldGradient(headingRad, liveRollRad, effPitchRad);
        double maxSlope = Math.Max(0.10, _options.MaxPlausibleSlopeTan);
        if (Math.Abs(rawGe) > maxSlope || Math.Abs(rawGn) > maxSlope)
        {
            // Reject unphysical attitude spike without corrupting filter or map
            return _lastResult;
        }

        bool validElev = double.IsFinite(liveGroundElevationM);

        if (!_hasAnchor)
        {
            _hasAnchor = true;
            _lastSampleE = easting;
            _lastSampleN = northing;
            _smoothGe = rawGe;
            _smoothGn = rawGn;
            _smoothElevM = validElev ? liveGroundElevationM : 0.0;
            _hasSmoothedObs = true;

            _currentState = TerrainHealState.MonitoringClean;
            _lastResult = new TerrainMapHealResult(
                TerrainHealState.MonitoringClean,
                AppliedHealThisStep: false,
                NodesUpdatedThisStep: 0,
                _totalHealedStamps,
                _totalHealedNodes,
                _rejectedBumpSamples,
                0.0,
                ReasonClean);
            return _lastResult;
        }

        double deMove = easting - _lastSampleE;
        double dnMove = northing - _lastSampleN;
        double moveSq = deMove * deMove + dnMove * dnMove;
        if (moveSq < _sampleStepSq)
        {
            // Tractor moved less than spatial step threshold; hold state without heap/CPU churn
            return _lastResult;
        }

        double stepDistM = Math.Sqrt(moveSq);
        if (stepDistM > _options.PassBreakDistanceM)
        {
            // Pass jump detected (e.g. headland turn or teleport); commit confirmed work from prior pass cleanly
            int flushed = FlushPass(grid);
            _hasAnchor = true;
            _lastSampleE = easting;
            _lastSampleN = northing;
            _smoothGe = rawGe;
            _smoothGn = rawGn;
            _smoothElevM = validElev ? liveGroundElevationM : 0.0;
            _hasSmoothedObs = true;

            _currentState = TerrainHealState.MonitoringClean;
            _lastResult = new TerrainMapHealResult(
                TerrainHealState.MonitoringClean,
                AppliedHealThisStep: flushed > 0,
                NodesUpdatedThisStep: flushed,
                _totalHealedStamps,
                _totalHealedNodes,
                _rejectedBumpSamples,
                0.0,
                flushed > 0 ? ReasonFlushed : ReasonClean);
            return _lastResult;
        }

        _lastSampleE = easting;
        _lastSampleN = northing;
        _cumulativeDistM += stepDistM;

        // 1. Short-scale spatial smoothing for stamped values (while using un-smeared instantaneous observation
        //    for divergence gating so brief rocks/clods are never stretched past MinSustainedDistanceM!)
        double tauSpace = Math.Max(0.02, _options.SensorSmoothingLengthM);
        double alphaSmooth = !_hasSmoothedObs ? 1.0 : (1.0 - Math.Exp(-stepDistM / tauSpace));
        _smoothGe = !_hasSmoothedObs ? rawGe : (_smoothGe + alphaSmooth * (rawGe - _smoothGe));
        _smoothGn = !_hasSmoothedObs ? rawGn : (_smoothGn + alphaSmooth * (rawGn - _smoothGn));
        if (validElev)
        {
            _smoothElevM = !_hasSmoothedObs ? liveGroundElevationM : (_smoothElevM + alphaSmooth * (liveGroundElevationM - _smoothElevM));
        }
        _hasSmoothedObs = true;

        double obsGe = _smoothGe;
        double obsGn = _smoothGn;

        // 2. Compare instantaneous ground observation against stored 3D grid at (easting, northing) for crisp bump gating
        bool hasMapHere = grid.TryGetWorldGradient(
            easting,
            northing,
            out double mapElevM,
            out double mapGe,
            out double mapGn,
            out _);

        bool isDivergent = false;
        double deltaGe = 0.0;
        double deltaGn = 0.0;
        double deltaZ = 0.0;

        if (hasMapHere)
        {
            var mapSlope = GroundSlope.FromGradient(mapElevM, mapGe, mapGn, headingRad);
            var rawSlope = GroundSlope.FromGradient(validElev ? liveGroundElevationM : mapElevM, rawGe, rawGn, headingRad);
            var obsSlope = GroundSlope.FromGradient(validElev ? _smoothElevM : mapElevM, _smoothGe, _smoothGn, headingRad);

            if (!hasLivePitch)
            {
                (obsGe, obsGn) = GroundSlope.ToWorldGradient(headingRad, obsSlope.CrossSlopeRad, mapSlope.GradeRad);
            }

            double rollDiffDeg = rawSlope.RollDeg - mapSlope.RollDeg;
            double pitchDiffDeg = hasLivePitch ? (rawSlope.PitchDeg - mapSlope.PitchDeg) : 0.0;
            double slopeErrMagDeg = hasLivePitch
                ? Math.Sqrt(rollDiffDeg * rollDiffDeg + pitchDiffDeg * pitchDiffDeg)
                : Math.Abs(rollDiffDeg);

            deltaGe = rawGe - mapGe;
            deltaGn = rawGn - mapGn;
            deltaZ = validElev ? (liveGroundElevationM - mapElevM) : 0.0;

            bool slopeTriggered = slopeErrMagDeg >= _options.HealSlopeTriggerDeg;
            bool elevTriggered = validElev && Math.Abs(deltaZ) >= _options.HealElevationTriggerM;
            isDivergent = slopeTriggered || elevTriggered;

            // Reset smoothed state when transitioning out of a rejected sharp bump so rock tails never leak into clean terrain
            if (!isDivergent && !_inConfirmedEarthwork)
            {
                _smoothGe = rawGe;
                _smoothGn = rawGn;
                if (validElev) _smoothElevM = liveGroundElevationM;
            }
        }
        else if (_options.FillUnmappedGridGaps &&
                 validElev &&
                 easting >= grid.MinEasting && easting <= grid.MaxEasting &&
                 northing >= grid.MinNorthing && northing <= grid.MaxNorthing)
        {
            isDivergent = true;
            deltaGe = obsGe;
            deltaGn = obsGn;
            deltaZ = 0.0;
        }

        // 3. Confirmation state machine: require sustained coherent ground change (>= MinSustainedDistanceM; ignore bumps < MinSustainedDistanceM)
        if (isDivergent)
        {
            if (!_hasActiveDivergence)
            {
                _hasActiveDivergence = true;
                _divergenceStartDistM = _cumulativeDistM;
                _activeDivergentDistM = 0.0;
            }
            else
            {
                _activeDivergentDistM = _cumulativeDistM - _divergenceStartDistM;
            }
            _cleanRecoveryDistM = 0.0;

            PushSample(new PendingHealSample
            {
                Easting = easting,
                Northing = northing,
                ElevationM = _smoothElevM,
                DzDe = obsGe,
                DzDn = obsGn,
                DeltaGe = deltaGe,
                DeltaGn = deltaGn,
                DeltaZ = deltaZ,
                CumulativeDistM = _cumulativeDistM,
                HasValidElevation = validElev,
                IsDivergent = true,
                IsConfirmed = _inConfirmedEarthwork
            });

            if (!_inConfirmedEarthwork && _activeDivergentDistM >= _options.MinSustainedDistanceM - 1e-6)
            {
                if (IsRecentStreakCoherent())
                {
                    _inConfirmedEarthwork = true;
                    _exitTailRemainingM = _options.ExitBlendTailDistanceM;
                    ConfirmPendingDivergentStreak();
                }
            }
            else if (_inConfirmedEarthwork)
            {
                _exitTailRemainingM = _options.ExitBlendTailDistanceM;
            }
        }
        else
        {
            if (!_inConfirmedEarthwork)
            {
                // Divergence ended BEFORE reaching MinSustainedDistanceM -> reject buffered bump/rock samples!
                if (_hasActiveDivergence)
                {
                    RejectUnconfirmedDivergentStreak();
                    _hasActiveDivergence = false;
                    _divergenceStartDistM = 0.0;
                    _activeDivergentDistM = 0.0;
                }

                PushSample(new PendingHealSample
                {
                    Easting = easting,
                    Northing = northing,
                    ElevationM = _smoothElevM,
                    DzDe = obsGe,
                    DzDn = obsGn,
                    CumulativeDistM = _cumulativeDistM,
                    HasValidElevation = validElev,
                    IsDivergent = false,
                    IsConfirmed = false
                });
            }
            else
            {
                // Exiting confirmed earthwork back onto intact map: stamp a short transition tail for C2 continuity
                _cleanRecoveryDistM += stepDistM;
                bool stampExitTail = _exitTailRemainingM > 0.0;
                if (stampExitTail)
                {
                    _exitTailRemainingM = Math.Max(0.0, _exitTailRemainingM - stepDistM);
                }

                PushSample(new PendingHealSample
                {
                    Easting = easting,
                    Northing = northing,
                    ElevationM = _smoothElevM,
                    DzDe = obsGe,
                    DzDn = obsGn,
                    CumulativeDistM = _cumulativeDistM,
                    HasValidElevation = validElev,
                    IsDivergent = false,
                    IsConfirmed = stampExitTail
                });

                double recoveryRequiredM = Math.Max(1.0, _options.ExitBlendTailDistanceM);
                if (_cleanRecoveryDistM >= recoveryRequiredM)
                {
                    _inConfirmedEarthwork = false;
                    _hasActiveDivergence = false;
                    _divergenceStartDistM = 0.0;
                    _activeDivergentDistM = 0.0;
                    _cleanRecoveryDistM = 0.0;
                }
            }
        }

        // 4. Commit any confirmed samples that have passed behind the causal CommitLagDistanceM window
        int updatedNodes = DrainReadySamples(grid);

        TerrainHealState state;
        string reason;
        if (_inConfirmedEarthwork || updatedNodes > 0)
        {
            state = TerrainHealState.HealingActive;
            reason = ReasonHealing;
        }
        else if (_hasActiveDivergence)
        {
            state = TerrainHealState.PendingConfirmation;
            reason = ReasonPending;
        }
        else
        {
            state = TerrainHealState.MonitoringClean;
            reason = ReasonClean;
        }

        _currentState = state;
        _lastResult = new TerrainMapHealResult(
            state,
            AppliedHealThisStep: updatedNodes > 0,
            NodesUpdatedThisStep: updatedNodes,
            _totalHealedStamps,
            _totalHealedNodes,
            _rejectedBumpSamples,
            _activeDivergentDistM,
            reason);
        return _lastResult;
    }

    private void PushSample(in PendingHealSample sample)
    {
        if (_queueCount == _queueCapacity)
        {
            // Evict oldest if queue ever fills (e.g. extremely large CommitLagDistanceM)
            ref var oldest = ref _queue[_queueHead];
            if (oldest.IsDivergent && !oldest.IsConfirmed)
            {
                _rejectedBumpSamples++;
            }
            _queueHead = (_queueHead + 1) % _queueCapacity;
            _queueCount--;
        }

        int tail = (_queueHead + _queueCount) % _queueCapacity;
        _queue[tail] = sample;
        _queueCount++;
    }

    private bool IsRecentStreakCoherent()
    {
        double sumGe = 0.0, sumGn = 0.0, sumZ = 0.0;
        double sumSlopeMag = 0.0, sumAbsZ = 0.0;
        int count = 0;

        for (int i = _queueCount - 1; i >= 0; i--)
        {
            int idx = (_queueHead + i) % _queueCapacity;
            ref readonly var s = ref _queue[idx];
            if (!s.IsDivergent)
            {
                break;
            }

            sumGe += s.DeltaGe;
            sumGn += s.DeltaGn;
            sumZ += s.DeltaZ;
            sumSlopeMag += Math.Sqrt(s.DeltaGe * s.DeltaGe + s.DeltaGn * s.DeltaGn);
            sumAbsZ += Math.Abs(s.DeltaZ);
            count++;
        }

        if (count < 2)
        {
            return false;
        }

        double slopeCoherence = sumSlopeMag > 1e-4
            ? Math.Sqrt(sumGe * sumGe + sumGn * sumGn) / sumSlopeMag
            : 1.0;
        double elevCoherence = sumAbsZ > 1e-3
            ? Math.Abs(sumZ) / sumAbsZ
            : 0.0;

        double bestCoherence = Math.Max(slopeCoherence, elevCoherence);
        return bestCoherence >= _options.MinDirectionalCoherence;
    }

    private void ConfirmPendingDivergentStreak()
    {
        for (int i = _queueCount - 1; i >= 0; i--)
        {
            int idx = (_queueHead + i) % _queueCapacity;
            if (!_queue[idx].IsDivergent)
            {
                break;
            }
            _queue[idx].IsConfirmed = true;
        }
    }

    private void RejectUnconfirmedDivergentStreak()
    {
        for (int i = _queueCount - 1; i >= 0; i--)
        {
            int idx = (_queueHead + i) % _queueCapacity;
            if (!_queue[idx].IsDivergent)
            {
                break;
            }

            if (!_queue[idx].IsConfirmed)
            {
                _queue[idx].IsDivergent = false;
                _rejectedBumpSamples++;
            }
        }
    }

    private int DrainReadySamples(FieldTerrainGrid grid)
    {
        double lagM = Math.Max(0.0, _options.CommitLagDistanceM);
        int updatedNodes = 0;

        while (_queueCount > 0)
        {
            ref var oldest = ref _queue[_queueHead];
            double behindTractorM = _cumulativeDistM - oldest.CumulativeDistM;
            if (behindTractorM < lagM)
            {
                break;
            }

            // Do not drop an actively growing unconfirmed streak if CommitLagDistanceM < MinSustainedDistanceM
            if (oldest.IsDivergent && !oldest.IsConfirmed && _hasActiveDivergence &&
                behindTractorM < _options.MinSustainedDistanceM + 0.5)
            {
                break;
            }

            _queueHead = (_queueHead + 1) % _queueCapacity;
            _queueCount--;

            if (oldest.IsConfirmed)
            {
                updatedNodes += ApplyStamp(grid, in oldest);
            }
            else if (oldest.IsDivergent)
            {
                _rejectedBumpSamples++;
            }
        }

        return updatedNodes;
    }

    private int ApplyStamp(FieldTerrainGrid grid, in PendingHealSample sample)
    {
        int touched = grid.ApplyLocalHermiteHeal(
            sample.Easting,
            sample.Northing,
            sample.ElevationM,
            sample.DzDe,
            sample.DzDn,
            elevationRadiusM: _options.ElevationHealRadiusM,
            gradientRadiusM: _options.GradientHealRadiusM,
            gain: _options.HealGain,
            hasValidElevation: sample.HasValidElevation,
            fillUncoveredCells: _options.FillUnmappedGridGaps,
            maxPlausibleSlopeTan: _options.MaxPlausibleSlopeTan);

        if (touched > 0)
        {
            _totalHealedStamps++;
            _totalHealedNodes += touched;
        }

        return touched;
    }
}
