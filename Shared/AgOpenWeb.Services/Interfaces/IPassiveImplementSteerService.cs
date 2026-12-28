// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.PathPlanning;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Active guidance mode executed by <see cref="IPassiveImplementSteerService"/>.
/// </summary>
public enum PassiveSteerGuidanceMode
{
    None = 0,
    TrackLine = 1,
    UTurn = 2,
    RecordedPath = 3,
    Contour = 4
}

/// <summary>
/// Recorded transition of the active implement roll correction source.
/// </summary>
public readonly record struct PassiveSteerRollTransition(
    long UtcEpochMs,
    ImplementRollSource FromSource,
    ImplementRollSource ToSource,
    EstimatorHealthStatus HealthStatus,
    double ImplementFixAgeSec);

/// <summary>
/// Recorded disengage event with full kinematic and sensor health context.
/// </summary>
public readonly record struct PassiveSteerDisengageEvent(
    long UtcEpochMs,
    PassiveSteerGuidanceMode Mode,
    string Reason,
    EstimatorHealthStatus HealthStatus,
    ImplementRollSource RollSource,
    double WorkingPointErrorM,
    double TractorCrossTrackM,
    double HitchJointAngleDeg,
    double SecondHitchJointAngleDeg,
    double ImplementFixAgeSec);

/// <summary>
/// Aggregated SQP MPC solver timing and iteration statistics.
/// </summary>
public readonly record struct PassiveSteerSolverTimingStats(
    long TotalSolves,
    long LineSolves,
    long TurnSolves,
    long ContourSolves,
    long RecordedPathSolves,
    double LastSolveTimeMs,
    double MeanSolveTimeMs,
    double P50SolveTimeMs,
    double P95SolveTimeMs,
    double MaxSolveTimeMs,
    long Over2MsCount,
    int LastSqpIterations,
    int MaxSqpIterations);

/// <summary>
/// Aggregated working-point cross-track residual statistics.
/// </summary>
public readonly record struct PassiveSteerResidualStats(
    long SampleCount,
    double RmsM,
    double MeanAbsM,
    double P50AbsM,
    double P95AbsM,
    double MaxAbsM);

/// <summary>
/// Comprehensive off-hot-path diagnostic snapshot for bug reports and field-trial replay audits.
/// </summary>
public sealed record PassiveImplementSteerDiagnostics(
    PassiveImplementSteerTelemetry Telemetry,
    string? ReceiverRemoteAddress,
    PassiveSteerGuidanceMode ActiveMode,
    long UpdateCycleCount,
    long CyclesRollSensor,
    long CyclesRollBorrowed,
    long CyclesRollNone,
    long RollTransitionCount,
    long TotalDisengageCount,
    PassiveSteerSolverTimingStats SolverTiming,
    PassiveSteerResidualStats AllWorkingPointResiduals,
    PassiveSteerResidualStats OnPassWorkingPointResiduals,
    IReadOnlyList<PassiveSteerRollTransition> RecentRollTransitions,
    IReadOnlyList<PassiveSteerDisengageEvent> RecentDisengages,
    SparseGpDiagnostics? ImplementGpDiagnostics = null,
    SparseGpDiagnostics? TractorGpDiagnostics = null);

/// <summary>
/// Per-cycle result of solving passive implement line/curve guidance.
/// </summary>
public readonly record struct PassiveImplementGuidanceOutcome(
    bool HasGuidance,
    bool HasLine,
    bool ShouldDisengage,
    bool IsAtEndOfTrack,
    double SteerAngleDeg,
    double WorkingPointCrossTrackM,
    double TractorCrossTrackM,
    string? DisengageReason,
    string? StatusMessage);

/// <summary>
/// Lock-free / immutable diagnostic &amp; HUD snapshot of passive implement steering state.
/// </summary>
public readonly record struct PassiveImplementSteerTelemetry(
    bool IsEnabled,
    ImplementLinkageType LinkageType,
    ImplementReceiverSourceMode ReceiverSourceMode,
    int ReceiverPort,
    bool ReceiverConnected,
    int ImplementFixQuality,
    double ImplementFixRateHz,
    double ImplementFixAgeSec,
    EstimatorHealthStatus HealthStatus,
    bool EstimatorValid,
    ImplementRollSource ActiveRollSource,
    bool BorrowedRollWarningActive,
    MapHealthStatus MapHealthStatus,
    int TerrainCoveredCells,
    int TerrainHealedStamps,
    double WorkingPointErrorM,
    double TractorCrossTrackM,
    double CommandedSteerAngleDeg,
    double HitchJointAngleDeg,
    double SecondHitchJointAngleDeg,
    double CrabAngleDeg,
    double TractorSlipDeg,
    double ImplementSlipDeg,
    double SteeringEfficiencyEta,
    double TongueResidualM,
    TrustGateStatus TrustGateStatus,
    int LearnedWindows,
    double LearnedDistanceM,
    double ImplementLearnedTrust,
    double TractorLearnedTrust,
    double LearnedSteeringEta,
    string ActivePairingKey,
    string LastDisengageReason,
    PassAcquisitionPhase AcquisitionPhase = PassAcquisitionPhase.OnPass,
    double LeadInReferenceOffsetM = 0.0);

/// <summary>
/// Supervisor service managing passive implement steering lifecycle (estimator, SQP MPC,
/// online slip learner, per-(Vehicle, Tool) pairing profile persistence, and field terrain
/// grid + map healing persistence) on AB lines and curves.
/// </summary>
public interface IPassiveImplementSteerService
{
    KinematicChainConfig ChainConfig { get; }
    ImplementEstimatorSnapshot CurrentEstimatorSnapshot { get; }
    ImplementMpcSolveResult LastMpcResult { get; }

    void Start();
    void Stop();

    /// <summary>
    /// Resets the active learned (Vehicle, Tool) pairing model back to nominal physics and deletes its persisted pairing file.
    /// </summary>
    void ResetLearnedModel();

    /// <summary>
    /// Flushes any pending terrain-map healing stamps and dirty learned pairing profiles to disk off the hot path.
    /// </summary>
    void FlushPersistence();

    /// <summary>
    /// Overrides or sets the active field terrain surface (used automatically on field open and by integration tests).
    /// </summary>
    void SetTerrainSurface(ITerrainSurface? surface);

    /// <summary>
    /// Updates the implement state estimator and online slip learner for the current GPS cycle.
    /// Runs on every GPS cycle when passive implement steering is enabled. Zero steady-state heap allocations.
    /// </summary>
    void UpdateCycle(
        GpsData tractorData,
        Position fusedTractorPos,
        LocalPlane? activePlane,
        double antennaE,
        double antennaN,
        double headingRad,
        double filteredTractorRollDeg,
        double driftE,
        double driftN,
        bool isReverse,
        bool autoSteerEngaged,
        bool isInYouTurn = false);

    /// <summary>
    /// Evaluates safety stops when AutoSteer is engaged without an active line branch (e.g., before track selection),
    /// ensuring hardware/estimator faults still disengage immediately without fallback.
    /// </summary>
    bool TryCheckEngagedSafetyFault(out string disengageReason);

    /// <summary>
    /// Solves passive implement MPC steering on the active AB line or curve pass.
    /// Enforces every hardware, RTK, roll, geometry, articulation, and runaway XTE safety guard
    /// and never falls back to tractor-only Pure Pursuit or Stanley. Zero steady-state heap allocations.
    /// </summary>
    PassiveImplementGuidanceOutcome SolveLineGuidance(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        bool isHeadingSameWay,
        bool isReverse,
        bool youTurnArmedWithPath);

    /// <summary>
    /// Solves passive implement MPC steering along an active U-turn or S-turn path.
    /// Enforces every hardware, RTK, roll, geometry, articulation, and runaway XTE safety guard
    /// and never falls back to tractor-only Pure Pursuit or Stanley. Zero steady-state heap allocations.
    /// </summary>
    PassiveImplementGuidanceOutcome SolveTurnGuidance(
        System.Collections.Generic.IReadOnlyList<Vec3> turnPath,
        bool isReverse,
        out bool turnCompleted);

    /// <summary>
    /// Solves passive implement MPC steering along an active recorded route (and optional Dubins approach).
    /// Enforces every hardware, RTK, roll, geometry, articulation, and runaway XTE safety guard
    /// and never falls back to tractor-only Pure Pursuit. Zero steady-state heap allocations.
    /// </summary>
    PassiveImplementGuidanceOutcome SolveRecordedPathGuidance(
        RecordedRouteGuide recordedPath,
        bool isReverse);

    /// <summary>
    /// Updates free-drive working-point cross-track error telemetry along an active recorded route
    /// when AutoSteer is disengaged. Zero steady-state heap allocations.
    /// </summary>
    bool UpdateRecordedPathFreeDrivePreview(
        RecordedRouteGuide recordedPath,
        out double workingPointCrossTrackM);

    /// <summary>
    /// Solves passive implement MPC steering along the active contour guidance line built from
    /// previous-pass strips. Enforces every hardware, RTK, roll, geometry, articulation, end-of-line,
    /// and runaway XTE safety guard and never falls back to tractor-only Pure Pursuit or Stanley.
    /// Zero steady-state heap allocations between sliding-window line rebuilds.
    /// </summary>
    PassiveImplementGuidanceOutcome SolveContourGuidance(
        System.Collections.Generic.IReadOnlyList<Vec3>? contourLine,
        int contourLineVersion,
        int contourStripNum,
        bool? contourLineSameWay,
        bool isReverse);

    /// <summary>
    /// Updates free-drive working-point cross-track error telemetry when AutoSteer is disengaged.
    /// Zero steady-state heap allocations.
    /// </summary>
    bool UpdateFreeDrivePreview(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        out double workingPointCrossTrackM);

    /// <summary>
    /// Updates free-drive working-point cross-track error telemetry along the active contour line
    /// when AutoSteer is disengaged. Zero steady-state heap allocations between line rebuilds.
    /// </summary>
    bool UpdateContourFreeDrivePreview(
        System.Collections.Generic.IReadOnlyList<Vec3>? contourLine,
        int contourLineVersion,
        int contourStripNum,
        bool? contourLineSameWay,
        out double workingPointCrossTrackM);

    /// <summary>
    /// Pure in-memory telemetry snapshot for HUD and settings UI projection (performs zero disk I/O).
    /// </summary>
    PassiveImplementSteerTelemetry GetTelemetrySnapshot();

    /// <summary>
    /// Off-hot-path diagnostic snapshot for <c>system_info.txt</c> dumps and replay audits.
    /// Copies fixed-size history rings and computes percentile summaries from pre-allocated histograms.
    /// </summary>
    PassiveImplementSteerDiagnostics GetDiagnosticsSnapshot();

    /// <summary>
    /// Copies the latest MPC predicted working-point path (east, north metres) into caller-provided spans.
    /// Zero heap allocations.
    /// </summary>
    int CopyPredictedWorkingPath(Span<float> east, Span<float> north) => 0;
}
