// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Implement working-point pose in field-local coordinates (metres, heading radians clockwise from North).
/// </summary>
public readonly record struct ImplementPose(
    double Easting,
    double Northing,
    double HeadingRadians,
    bool IsReady);

/// <summary>
/// Decoupled read-only source of the current implement pose for AutoPath source-pass recording.
/// Defaults to <see cref="IToolPositionService"/> (Torriem trailing kinematics); when passive
/// toolsteer or a dedicated implement GPS receiver is available, swap or back this seam with
/// zero changes to <see cref="IAutoPathRecorderService"/>.
/// </summary>
public interface IImplementPoseSource
{
    ImplementPose GetCurrentPose();
}
