// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Pipeline;

namespace AgOpenWeb.Models.State;

/// <summary>
/// Immutable snapshot of one GPS processing cycle's results.
/// Produced by the service pipeline on a background thread.
/// Consumed by the ViewModel on the UI thread to update bound properties.
/// </summary>
public record GpsCycleResult
{
    // GPS position
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double Altitude { get; init; }
    public double Easting { get; init; }
    public double Northing { get; init; }
    public double Heading { get; init; }
    public double Speed { get; init; }
    public double RollDegrees { get; init; }
    public int SatelliteCount { get; init; }
    public double Hdop { get; init; }
    public double DifferentialAge { get; init; }
    public int FixQuality { get; init; }

    // Heading inputs, for the bug-report GPS log (#157): which sentence the fix came from,
    // the heading it carried before fusion, and what the fusion made of it.
    public GpsSentenceType SentenceType { get; init; }
    /// <summary>Heading field of the sentence, degrees: the dual-antenna heading on
    /// $PAOGI, the IMU heading (0 when invalid) on $PANDA.</summary>
    public double SentenceHeading { get; init; }
    public bool ImuValid { get; init; }
    public bool IsReverse { get; init; }
    public bool IsDualHeadingMissing { get; init; }
    /// <summary>The dual heading runs across the direction of travel (its offset doesn't match
    /// how the antennas are mounted): AutoSteer won't engage, and disengages.</summary>
    public bool IsDualHeadingOffTravel { get; init; }
    /// <summary>How far the dual heading was from the direction of travel at the last check,
    /// degrees 0–90; NaN until measured, and while the heading isn't from the dual antenna.</summary>
    public double DualHeadingOffTravelDeg { get; init; } = double.NaN;
    public bool GpsValid { get; init; }

    // Tool position
    public double ToolEasting { get; init; }
    public double ToolNorthing { get; init; }
    public double ToolHeadingRadians { get; init; }
    public double ToolWidth { get; init; }
    public double HitchEasting { get; init; }
    public double HitchNorthing { get; init; }
    public bool IsToolPositionReady { get; init; }

    // Autosteer
    public bool IsAutoSteerEngaged { get; init; }
    public bool AutoSteerDisengagedThisCycle { get; init; }
    /// <summary>PGN 239 hydraulic lift: 0 off, 1 down (working), 2 up (headland).</summary>
    public byte HydLiftState { get; init; }
    /// <summary>The pivot is outside the field (#494): the boundary is drawn red, PGN 239 geoStop.</summary>
    public bool IsOutOfBounds { get; init; }

    /// <summary>Contour (#110): the reference strip being followed (AgOpenGPS draws its
    /// points), null when none. Same instance while unchanged.</summary>
    public IReadOnlyList<Models.Base.Vec3>? ContourRef { get; init; }
    /// <summary>Contour lock state (lock button image).</summary>
    public bool IsContourLocked { get; init; }
    /// <summary>A contour strip finished this cycle: the VM saves it with the field.</summary>
    public bool HasContoursToSave { get; init; }
    public string? DisengageReason { get; init; }

    // Per-cycle snapshots emitted by the cycle worker. Consumed on the UI
    // thread by ApplyGpsCycleResult to mirror onto State.* (PropertyChanged
    // boundary). YouTurn is non-null every cycle; Guidance is only emitted
    // when the YouTurn tick ran (otherwise the cycle's HowManyPathsAway
    // seed would fight the UI's NearestPassNumber auto-detect writer).
    public YouTurnSnapshot? YouTurn { get; init; }
    public GuidanceSnapshot? Guidance { get; init; }

    // Section states (compact — individual section properties updated from this)
    public bool[]? SectionStates { get; init; }
    public int[]? SectionColorCodes { get; init; }

    // Headland proximity
    public double? HeadlandProximityDistance { get; init; }
    public bool HeadlandProximityWarning { get; init; }

    /// <summary>Contour: what the line ahead holds (AgOpenWeb.Services.Contour.ContourAhead:
    /// 0 clear, 1 turns back, 2 runs over sprayed ground, 3 ends), and how far ahead along the line (m).</summary>
    public byte ContourAhead { get; init; }
    public double ContourAheadM { get; init; }

    /// <summary>
    /// Phase E: non-null on the single cycle where the cycle worker auto-creates
    /// a <see cref="LocalPlane"/> from the first GPS fix (no field open yet).
    /// <see cref="MainViewModel.ApplyGpsCycleResult"/> mirrors it onto
    /// <c>State.Field.LocalPlane</c> on the UI thread — the cycle keeps its own
    /// reference for coord conversion in the meantime. Null on every other cycle.
    /// </summary>
    public LocalPlane? FirstFixLocalPlane { get; init; }

    /// <summary>
    /// The plane this fix's metres are in (the one committed, the first fix's or the re-anchored one; null with none).
    /// A cycle that started before another field's plane was pushed finishes in the last one's metres, and its result
    /// reaches the host loop after the push: a reader that keeps positions across fixes leaves out a result of another
    /// plane than its own (fork only: the implement's GPS, Sourcery on fork #654).
    /// </summary>
    public LocalPlane? Plane { get; init; }

    /// <summary>
    /// Non-null on the single cycle where the cycle worker re-anchors the
    /// temporary local plane because the live GPS source has moved beyond
    /// the configured threshold from the existing origin (no field loaded).
    /// The UI thread overwrites <c>State.Field.LocalPlane</c> and surfaces
    /// a status toast describing how far the source jumped.
    /// </summary>
    public LocalPlane? ReplacementLocalPlane { get; init; }

    /// <summary>
    /// Distance in kilometres between the previous origin and the live GPS
    /// position on the cycle that triggered <see cref="ReplacementLocalPlane"/>.
    /// </summary>
    public double ReplacementDistanceKm { get; init; }

    /// <summary>
    /// Non-null on the single cycle where the cycle worker first detects
    /// that the live GPS position is far from the loaded field origin.
    /// The UI thread disables autosteer and prompts the operator.
    /// </summary>
    public FarFromFieldWarning? FarFromFieldWarning { get; init; }

    // Status
    public string? StatusMessage { get; init; }

    /// <summary>
    /// Non-null on the cycle where the pass steered first runs into obstacles chosen as Go
    /// around with no room to go round them (a U-turn is made before them): shown to the operator.
    /// </summary>
    public string? ObstacleNotice { get; init; }

    /// <summary>
    /// Non-null on the cycle where a manual U-turn was refused, or a turn could not be made or
    /// was missed (once, with its sound): why, shown to the operator. And with the approach alarm, when
    /// the tractor comes to the turn faster than it is comfortable to sit through: the speed to slow to.
    /// </summary>
    public string? YouTurnNotice { get; init; }

    /// <summary>
    /// Non-null on the cycle where RTK fixed was lost and the position's step taken out, the hold
    /// reached its limit, or RTK fixed came back with an offset to let go (fork only): shown to the
    /// operator.
    /// </summary>
    public string? RtkHoldNotice { get; init; }

    /// <summary>
    /// Non-null on the cycle where a bend round a Go around obstacle, or an automatic U-turn,
    /// comes within a few seconds ahead with AutoSteer on and the tractor faster than it can be
    /// followed at (fork only): the speed to slow down to, shown to the operator with a sound.
    /// </summary>
    public string? SlowDownNotice { get; init; }

    /// <summary>How far the position is held off the receiver's, m (0 when not held; fork only).</summary>
    public double RtkHoldM { get; init; }

    /// <summary>The receiver's time of day on this fix (UTC, hundredths of a second; -1 none): pairs a GPS on the
    /// implement with the tractor's fix of the same instant (fork only, <c>ImplementGpsService</c>). On the simulator its
    /// own clock.</summary>
    public int FixTimeCentiseconds { get; init; } = -1;

    /// <summary>The Offset Fix added to this fix's plane position (m): another GPS's position is moved by the same
    /// to sit on this one's map (fork only).</summary>
    public double DriftEasting { get; init; }
    public double DriftNorthing { get; init; }

    /// <summary>The fix is the simulator's, not a receiver's: its ground is made up, and the field's own ground map
    /// is never written from it (fork only). The app's simulator, not the label on a fix:
    /// a receiver's fixes fed under the simulator's sentence name with the simulator off are a receiver's.</summary>
    public bool Simulated { get; init; }

    /// <summary>The tractor's antenna on the field's plane, the Offset Fix added (as <see cref="Easting"/> has it): the
    /// terrain map takes the ground under it from here (fork only).</summary>
    public double AntennaEasting { get; init; } = double.NaN;
    public double AntennaNorthing { get; init; } = double.NaN;

    /// <summary>Whether <see cref="RollDegrees"/> is a reading (an IMU's, or a dual receiver's), not the 0 of a receiver
    /// that sends none (fork only).</summary>
    public bool RollValid { get; init; }

    /// <summary>The tractor's pitch, degrees, + nose up; NaN with no IMU reading (fork only).</summary>
    public double PitchDegrees { get; init; } = double.NaN;

    /// <summary>
    /// The way to the start of the pass through the headland (GuidanceConfig.LineEntryMode; fork
    /// only): being driven, or offered to the operator when <see cref="LineEntryOfferPass"/> is set.
    /// Null without one.
    /// </summary>
    public IReadOnlyList<Models.Base.Vec3>? LineEntryPath { get; init; }

    /// <summary>While <see cref="LineEntryPath"/> is offered and not driven: the pass it leads to
    /// ("26R"); null otherwise.</summary>
    public string? LineEntryOfferPass { get; init; }

    /// <summary>
    /// Non-null on the cycle where AutoSteer joined a line at the nearest point because no way to
    /// the start of the pass fits through the headland (fork only): shown to the operator.
    /// </summary>
    public string? LineEntryNotice { get; init; }

    /// <summary>
    /// Non-null on the cycle of a lateral move (fork only): the pass the line moved to, or why it
    /// stayed (the pass lies wholly outside the hard outer boundary, a U-turn is being driven).
    /// Shown to the operator.
    /// </summary>
    public string? PassNotice { get; init; }
}

/// <summary>
/// Payload for the "GPS far from field" warning: how far the live position
/// is from the loaded field's local-plane origin, plus the offending lat/lon.
/// </summary>
public sealed record FarFromFieldWarning(
    double DistanceMeters, double Latitude, double Longitude);
