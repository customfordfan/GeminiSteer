// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// The place a strip is recorded from, in field-local coordinates (metres, heading radians clockwise from North): the
/// implement's working point as its own receiver measures it, or with <paramref name="FromTractor"/> the tractor's pivot.
/// </summary>
public readonly record struct ImplementPose(
    double Easting,
    double Northing,
    double HeadingRadians,
    bool IsReady,
    bool FromTractor = false,
    bool SourceLost = false);

/// <summary>
/// Decoupled read-only source of the current implement pose for SureTrack source-pass recording.
/// The implement's own GPS receiver's place while that is followed, else the tractor's own, as contour strips were
/// recorded: never a place calculated for the implement.
/// </summary>
public interface IImplementPoseSource
{
    ImplementPose GetCurrentPose();
}
