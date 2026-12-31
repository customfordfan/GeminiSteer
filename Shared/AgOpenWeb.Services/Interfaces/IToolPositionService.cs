// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>The tool's position (<see cref="IToolPositionService.ToolPosition"/>), heading (radians,
/// <see cref="IToolPositionService.ToolHeading"/>) and <see cref="IToolPositionService.HasPosition"/> of one update
/// (<see cref="IToolPositionService.Pose"/>). Fork only.</summary>
public readonly record struct ToolPose(Vec3 Position, double Heading, bool HasPosition)
{
    /// <summary>A stamp of the settings that placed the implement on the tractor in that update
    /// (<c>RigGeometry.Stamp</c>, read before and after it worked the place out): another one is a place worked out
    /// with other settings, so a change of the settings shows with the place it moves, however late the 100 Hz
    /// update that takes it comes (Sourcery on fork #686). 0 from a service that does not stamp.</summary>
    public int Rig { get; init; }

    /// <summary>The tractor's pivot and heading the update was given (fork only).</summary>
    public Vec3 Pivot { get; init; }
}

/// <summary>
/// Service for calculating tool/implement position relative to vehicle pivot point.
/// Handles fixed (front/rear), trailing, and TBT (Tow-Between-Tractor) configurations.
/// </summary>
public interface IToolPositionService
{
    /// <summary>
    /// Current tool center position in world coordinates
    /// </summary>
    Vec3 ToolPosition { get; }

    /// <summary>
    /// Tool pivot/hitch position in world coordinates
    /// </summary>
    Vec3 ToolPivotPosition { get; }

    /// <summary>
    /// Current tool heading in radians
    /// </summary>
    double ToolHeading { get; }

    /// <summary>
    /// True once the service has been updated: the tool has a position. Unlike
    /// <c>IsToolPositionReady</c> it is true for a fixed tool too.
    /// </summary>
    bool HasPosition { get; }

    /// <summary>
    /// The tool's position, heading and <see cref="HasPosition"/> read together, from one update, with the stamp of
    /// the settings it was worked out with (<see cref="ToolPose.Rig"/>): read one after the other, the 100 Hz control
    /// loop can publish an update between them, and a check of where the implement's points are (the in-turn fence
    /// check) took one update's centre turned by the next update's heading (Sourcery on fork #686). The GPS cycle reads
    /// it once and every check of the cycle goes by that one read. Fork only.
    /// </summary>
    ToolPose Pose { get; }

    /// <summary>
    /// Tank trailer position for TBT mode (zero if not TBT)
    /// </summary>
    Vec3 TankPosition { get; }

    /// <summary>
    /// Hitch point position on vehicle
    /// </summary>
    Vec3 HitchPosition { get; }

    /// <summary>
    /// True when tool heading is based on actual GPS movement, not startup default.
    /// </summary>
    bool IsToolPositionReady { get; }

    /// <summary>
    /// Update tool position based on vehicle position.
    /// Should be called every GPS update for smooth trailing behavior.
    /// </summary>
    /// <param name="vehiclePivot">Vehicle pivot point position</param>
    /// <param name="vehicleHeading">Vehicle heading in radians</param>
    void Update(Vec3 vehiclePivot, double vehicleHeading);

    /// <summary>
    /// Get tool edge positions in world coordinates
    /// </summary>
    /// <returns>Left and right edge positions</returns>
    (Vec3 left, Vec3 right) GetToolEdgePositions();

    /// <summary>
    /// Get a specific section's center position in world coordinates
    /// </summary>
    /// <param name="sectionIndex">Section index (0-based)</param>
    /// <param name="sectionLeft">Section left edge offset from tool center (negative)</param>
    /// <param name="sectionRight">Section right edge offset from tool center (positive)</param>
    /// <returns>Section center position</returns>
    Vec3 GetSectionPosition(int sectionIndex, double sectionLeft, double sectionRight);

    /// <summary>
    /// Get section edge positions in world coordinates
    /// </summary>
    /// <param name="sectionLeft">Section left edge offset from tool center</param>
    /// <param name="sectionRight">Section right edge offset from tool center</param>
    /// <returns>Left and right edge positions</returns>
    (Vec3 left, Vec3 right) GetSectionEdgePositions(double sectionLeft, double sectionRight);

    /// <summary>
    /// Reset trailing state (e.g., when starting new field or after pause).
    /// Snaps tool directly behind vehicle to prevent jackknife on startup.
    /// </summary>
    /// <param name="vehiclePivot">Vehicle pivot point position</param>
    /// <param name="vehicleHeading">Vehicle heading in radians</param>
    void ResetTrailingState(Vec3 vehiclePivot, double vehicleHeading);

    /// <summary>Applies a measured passive-implement pose from the state estimator onto the tool state.</summary>
    void ApplyMeasuredImplementPose(Vec3 toolCenter, Vec3 toolPivot, double toolHeading, Vec3 tankPosition, Vec3 hitchPosition) { }
}
