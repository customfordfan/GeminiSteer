// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Interfaces;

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
    string LastDisengageReason);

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
        bool autoSteerEngaged);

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
    /// Updates free-drive working-point cross-track error telemetry when AutoSteer is disengaged.
    /// Zero steady-state heap allocations.
    /// </summary>
    bool UpdateFreeDrivePreview(
        TrackModel track,
        int passNumber,
        double nudgeOffset,
        out double workingPointCrossTrackM);

    /// <summary>
    /// Pure in-memory telemetry snapshot for HUD and settings UI projection (performs zero disk I/O).
    /// </summary>
    PassiveImplementSteerTelemetry GetTelemetrySnapshot();
}
