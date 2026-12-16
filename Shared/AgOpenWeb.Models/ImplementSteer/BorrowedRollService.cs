// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Diagnostic outcome when resolving roll correction for an implement.
/// </summary>
public enum BorrowedRollStatus
{
    /// <summary>Implement has a healthy dedicated IMU / dual-antenna roll sensor.</summary>
    UsingDedicatedSensor = 0,

    /// <summary>Roll successfully borrowed from tractor-track spatial memory within safety bounds.</summary>
    BorrowedOk = 1,

    /// <summary>Dedicated implement roll sensor is configured but invalid/lost (must disengage AutoSteer).</summary>
    DedicatedSensorLost = 2,

    /// <summary>No dedicated sensor and tractor-track memory has no recorded samples.</summary>
    TrackMemoryEmpty = 3,

    /// <summary>No dedicated sensor and matched tractor track exceeds the maximum buffer distance (default 50 m).</summary>
    OutOfBufferDistance = 4,

    /// <summary>No dedicated sensor and implement axle lies outside the lateral deviation bound from the tractor track.</summary>
    OffTractorTrack = 5,

    /// <summary>Measured or borrowed attitude exceeds physical plausibility limits.</summary>
    SafetyBoundExceeded = 6
}

/// <summary>
/// Configuration and safety bounds for <see cref="BorrowedRollService"/>.
/// </summary>
public sealed record BorrowedRollOptions
{
    /// <summary>Maximum trailing tractor track distance (m) from which roll can be borrowed (default 50.0 m).</summary>
    public double MaxBufferDistanceM { get; init; } = 50.0;

    /// <summary>Maximum 2D spatial distance (m) between implement axle and recorded tractor track (default 2.5 m).</summary>
    public double MaxSpatialDeviationM { get; init; } = 2.5;

    /// <summary>Maximum plausible roll or pitch angle in degrees before tripping safety bounds (default 35.0°).</summary>
    public double MaxPlausibleRollDeg { get; init; } = 35.0;

    /// <summary>Whether roll may be borrowed from an earlier pass when outside the active pass.</summary>
    public bool AllowCrossPassBorrow { get; init; } = false;
}

/// <summary>
/// Resolved implement roll/pitch attitude and safety flags for one guidance/estimation cycle.
/// </summary>
public readonly record struct BorrowedRollResult(
    ImplementRollSource Source,
    BorrowedRollStatus Status,
    double RollRad,
    double PitchRad,
    bool IsValid,
    bool ShouldDisengageAutoSteer,
    bool OperatorWarningRequired,
    double SpatialDistanceM,
    double TrailDistanceFromTractorM,
    string Reason)
{
    public double RollDeg => RollRad * (180.0 / Math.PI);
    public double PitchDeg => PitchRad * (180.0 / Math.PI);
}

/// <summary>
/// Resolves implement roll attitude from either a dedicated sensor or tractor-track spatial memory,
/// enforcing safety bounds, hardware failure non-masking, and 50 m buffer limits.
/// </summary>
public interface IBorrowedRollService
{
    BorrowedRollOptions Options { get; }

    /// <summary>
    /// Resolves implement roll and pitch at a known or estimated implement axle coordinate.
    /// </summary>
    BorrowedRollResult ResolveImplementRoll(
        ITractorTrackMemory? trackMemory,
        double implementAxleEasting,
        double implementAxleNorthing,
        double implementHeadingRad,
        bool hasDedicatedSensor = false,
        double sensorRollRad = 0.0,
        double sensorPitchRad = 0.0,
        bool sensorRollValid = false);

    /// <summary>
    /// De-projects a raw implement GNSS antenna fix down to the ground-level implement axle
    /// using resolved dedicated or borrowed roll.
    /// </summary>
    (double AxleEasting, double AxleNorthing, BorrowedRollResult RollResult) DeprojectAntennaToAxle(
        ITractorTrackMemory? trackMemory,
        double antennaEasting,
        double antennaNorthing,
        double implementHeadingRad,
        double antennaHeightM,
        double antennaBehindAxleM = 0.0,
        double antennaLateralOffsetM = 0.0,
        bool hasDedicatedSensor = false,
        double sensorRollRad = 0.0,
        double sensorPitchRad = 0.0,
        bool sensorRollValid = false);
}

/// <summary>
/// Production implementation of <see cref="IBorrowedRollService"/>.
/// Never masks a lost dedicated sensor, warns the operator of accuracy cost when borrowing roll,
/// and enforces 50 m trail distance and lateral off-track bounds.
/// </summary>
public sealed class BorrowedRollService : IBorrowedRollService
{
    private const string ReasonDedicatedOk = "Dedicated implement roll sensor healthy";
    private const string ReasonDedicatedLost = "Implement roll sensor lost — disengaging AutoSteer";
    private const string ReasonBorrowedOk = "Borrowing tractor roll from track buffer (reduced side-hill accuracy)";
    private const string ReasonMemoryEmpty = "Tractor track memory is empty — fallback to zero roll";
    private const string ReasonOutOfBuffer = "Implement position exceeds 50 m tractor track buffer — fallback to zero roll";
    private const string ReasonOffTrack = "Implement axle is off the recorded tractor track — fallback to zero roll";
    private const string ReasonSafetyBound = "Roll angle exceeds plausible safety bounds";

    private readonly BorrowedRollOptions _options;
    private readonly double _maxPlausibleRollRad;

    public BorrowedRollService(BorrowedRollOptions? options = null)
    {
        _options = options ?? new BorrowedRollOptions();
        _maxPlausibleRollRad = Math.Max(1.0, _options.MaxPlausibleRollDeg) * (Math.PI / 180.0);
    }

    public BorrowedRollOptions Options => _options;

    /// <summary>
    /// Computes lateral ground-projection error (m) caused by the discrepancy between true implement roll
    /// and applied (borrowed or zero) roll: Error = AntennaHeight * sin(|trueRoll - appliedRoll|).
    /// </summary>
    public static double CalculateAntennaLeanErrorM(double antennaHeightM, double trueRollRad, double appliedRollRad)
    {
        if (!double.IsFinite(antennaHeightM) || antennaHeightM <= 0.0 ||
            !double.IsFinite(trueRollRad) || !double.IsFinite(appliedRollRad))
        {
            return 0.0;
        }

        double rollDiff = Math.Abs(trueRollRad - appliedRollRad);
        return antennaHeightM * Math.Sin(Math.Min(rollDiff, Math.PI * 0.5));
    }

    public BorrowedRollResult ResolveImplementRoll(
        ITractorTrackMemory? trackMemory,
        double implementAxleEasting,
        double implementAxleNorthing,
        double implementHeadingRad,
        bool hasDedicatedSensor = false,
        double sensorRollRad = 0.0,
        double sensorPitchRad = 0.0,
        bool sensorRollValid = false)
    {
        // 1. Dedicated implement roll sensor path (Hard Rule: never mask hardware failure with borrowed roll)
        if (hasDedicatedSensor)
        {
            if (!sensorRollValid || !double.IsFinite(sensorRollRad) || !double.IsFinite(sensorPitchRad))
            {
                return new BorrowedRollResult(
                    ImplementRollSource.None,
                    BorrowedRollStatus.DedicatedSensorLost,
                    RollRad: 0.0,
                    PitchRad: 0.0,
                    IsValid: false,
                    ShouldDisengageAutoSteer: true,
                    OperatorWarningRequired: true,
                    SpatialDistanceM: 0.0,
                    TrailDistanceFromTractorM: 0.0,
                    ReasonDedicatedLost);
            }

            if (Math.Abs(sensorRollRad) > _maxPlausibleRollRad || Math.Abs(sensorPitchRad) > _maxPlausibleRollRad)
            {
                return new BorrowedRollResult(
                    ImplementRollSource.None,
                    BorrowedRollStatus.SafetyBoundExceeded,
                    RollRad: 0.0,
                    PitchRad: 0.0,
                    IsValid: false,
                    ShouldDisengageAutoSteer: true,
                    OperatorWarningRequired: true,
                    SpatialDistanceM: 0.0,
                    TrailDistanceFromTractorM: 0.0,
                    ReasonSafetyBound);
            }

            return new BorrowedRollResult(
                ImplementRollSource.Sensor,
                BorrowedRollStatus.UsingDedicatedSensor,
                sensorRollRad,
                sensorPitchRad,
                IsValid: true,
                ShouldDisengageAutoSteer: false,
                OperatorWarningRequired: false,
                SpatialDistanceM: 0.0,
                TrailDistanceFromTractorM: 0.0,
                ReasonDedicatedOk);
        }

        // 2. Borrowed roll path (no dedicated sensor fitted; operator is always warned of accuracy cost)
        if (trackMemory is null || trackMemory.Count == 0)
        {
            return new BorrowedRollResult(
                ImplementRollSource.None,
                BorrowedRollStatus.TrackMemoryEmpty,
                RollRad: 0.0,
                PitchRad: 0.0,
                IsValid: false,
                ShouldDisengageAutoSteer: false,
                OperatorWarningRequired: true,
                SpatialDistanceM: double.MaxValue,
                TrailDistanceFromTractorM: double.MaxValue,
                ReasonMemoryEmpty);
        }

        if (!double.IsFinite(implementAxleEasting) ||
            !double.IsFinite(implementAxleNorthing) ||
            !double.IsFinite(implementHeadingRad))
        {
            return new BorrowedRollResult(
                ImplementRollSource.None,
                BorrowedRollStatus.SafetyBoundExceeded,
                RollRad: 0.0,
                PitchRad: 0.0,
                IsValid: false,
                ShouldDisengageAutoSteer: true,
                OperatorWarningRequired: true,
                SpatialDistanceM: double.MaxValue,
                TrailDistanceFromTractorM: double.MaxValue,
                ReasonSafetyBound);
        }

        bool currentPassOnly = !_options.AllowCrossPassBorrow;

        // Primary query: look for tractor track within lateral spatial bound AND within 50 m trail buffer
        if (trackMemory.TryQueryAt(
            implementAxleEasting,
            implementAxleNorthing,
            implementHeadingRad,
            _options.MaxSpatialDeviationM,
            out var match,
            maxTrailDistanceM: _options.MaxBufferDistanceM,
            currentPassOnly: currentPassOnly))
        {
            double borrowedRoll = match.InterpolatedSlope.CrossSlopeRad;
            double borrowedPitch = match.InterpolatedSlope.GradeRad;

            if (!double.IsFinite(borrowedRoll) ||
                !double.IsFinite(borrowedPitch) ||
                Math.Abs(borrowedRoll) > _maxPlausibleRollRad ||
                Math.Abs(borrowedPitch) > _maxPlausibleRollRad)
            {
                return new BorrowedRollResult(
                    ImplementRollSource.None,
                    BorrowedRollStatus.SafetyBoundExceeded,
                    RollRad: 0.0,
                    PitchRad: 0.0,
                    IsValid: false,
                    ShouldDisengageAutoSteer: true,
                    OperatorWarningRequired: true,
                    match.SpatialDistanceM,
                    match.TrailDistanceFromTractorM,
                    ReasonSafetyBound);
            }

            return new BorrowedRollResult(
                ImplementRollSource.BorrowedFromTractor,
                BorrowedRollStatus.BorrowedOk,
                borrowedRoll,
                borrowedPitch,
                IsValid: true,
                ShouldDisengageAutoSteer: false,
                OperatorWarningRequired: true,
                match.SpatialDistanceM,
                match.TrailDistanceFromTractorM,
                ReasonBorrowedOk);
        }

        // Diagnostic fallback: check if the tractor DID pass within MaxSpatialDeviationM,
        // but the trail distance has exceeded MaxBufferDistanceM (e.g. > 50 m)
        if (trackMemory.TryQueryAt(
            implementAxleEasting,
            implementAxleNorthing,
            implementHeadingRad,
            _options.MaxSpatialDeviationM,
            out var staleMatch,
            maxTrailDistanceM: null,
            currentPassOnly: false) &&
            staleMatch.TrailDistanceFromTractorM > _options.MaxBufferDistanceM)
        {
            return new BorrowedRollResult(
                ImplementRollSource.None,
                BorrowedRollStatus.OutOfBufferDistance,
                RollRad: 0.0,
                PitchRad: 0.0,
                IsValid: false,
                ShouldDisengageAutoSteer: false,
                OperatorWarningRequired: true,
                staleMatch.SpatialDistanceM,
                staleMatch.TrailDistanceFromTractorM,
                ReasonOutOfBuffer);
        }

        // Otherwise, implement axle is laterally or longitudinally off the recorded tractor track
        double nearestOffTrackDist = double.MaxValue;
        double nearestOffTrackTrail = double.MaxValue;
        double diagnosticRadius = Math.Max(_options.MaxSpatialDeviationM * 6.0, 15.0);
        if (trackMemory.TryQueryAt(
            implementAxleEasting,
            implementAxleNorthing,
            implementHeadingRad,
            diagnosticRadius,
            out var offTrackMatch,
            maxTrailDistanceM: null,
            currentPassOnly: false))
        {
            nearestOffTrackDist = offTrackMatch.SpatialDistanceM;
            nearestOffTrackTrail = offTrackMatch.TrailDistanceFromTractorM;
        }

        return new BorrowedRollResult(
            ImplementRollSource.None,
            BorrowedRollStatus.OffTractorTrack,
            RollRad: 0.0,
            PitchRad: 0.0,
            IsValid: false,
            ShouldDisengageAutoSteer: false,
            OperatorWarningRequired: true,
            nearestOffTrackDist,
            nearestOffTrackTrail,
            ReasonOffTrack);
    }

    public (double AxleEasting, double AxleNorthing, BorrowedRollResult RollResult) DeprojectAntennaToAxle(
        ITractorTrackMemory? trackMemory,
        double antennaEasting,
        double antennaNorthing,
        double implementHeadingRad,
        double antennaHeightM,
        double antennaBehindAxleM = 0.0,
        double antennaLateralOffsetM = 0.0,
        bool hasDedicatedSensor = false,
        double sensorRollRad = 0.0,
        double sensorPitchRad = 0.0,
        bool sensorRollValid = false)
    {
        double sinH = Math.Sin(implementHeadingRad);
        double cosH = Math.Cos(implementHeadingRad);

        // Initial unrolled ground axle estimate
        double axleE0 = antennaEasting + sinH * antennaBehindAxleM - cosH * antennaLateralOffsetM;
        double axleN0 = antennaNorthing + cosH * antennaBehindAxleM + sinH * antennaLateralOffsetM;

        var rollResult = ResolveImplementRoll(
            trackMemory,
            axleE0,
            axleN0,
            implementHeadingRad,
            hasDedicatedSensor,
            sensorRollRad,
            sensorPitchRad,
            sensorRollValid);

        double rollDisp = antennaHeightM * Math.Sin(rollResult.RollRad);
        double totalOffset = antennaLateralOffsetM + rollDisp;
        double axleE = antennaEasting + sinH * antennaBehindAxleM - cosH * totalOffset;
        double axleN = antennaNorthing + cosH * antennaBehindAxleM + sinH * totalOffset;

        // Refine borrowed roll query at the roll-corrected ground axle coordinate
        if (!hasDedicatedSensor && rollResult.Source == ImplementRollSource.BorrowedFromTractor && Math.Abs(rollDisp) > 0.02)
        {
            var refined = ResolveImplementRoll(
                trackMemory,
                axleE,
                axleN,
                implementHeadingRad,
                hasDedicatedSensor: false);

            if (refined.IsValid)
            {
                rollResult = refined;
                double refinedOffset = antennaLateralOffsetM + antennaHeightM * Math.Sin(rollResult.RollRad);
                axleE = antennaEasting + sinH * antennaBehindAxleM - cosH * refinedOffset;
                axleN = antennaNorthing + cosH * antennaBehindAxleM + sinH * refinedOffset;
            }
        }

        return (axleE, axleN, rollResult);
    }
}
