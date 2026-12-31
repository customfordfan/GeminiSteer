// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Result of a nearest finite-row acquisition query.
/// </summary>
public readonly record struct RowCaptureResult(
    TrackModel Track,
    double DistanceMeters,
    double HeadingDiffDegrees,
    bool IsSameDirection);

/// <summary>
/// Selects the nearest qualifying individual finite row path (<see cref="Models.Track.TrackType.Row"/>)
/// within a configured lateral capture distance and bidirectional heading window.
/// </summary>
public interface IRowSelectionService
{
    /// <summary>
    /// Find the closest visible finite row track within <paramref name="maxCaptureDistanceMeters"/>
    /// of <paramref name="pivot"/> whose local segment heading is within
    /// <paramref name="maxHeadingDiffDegrees"/> of <paramref name="headingRadians"/> (either direction).
    /// Returns null if no qualifying row is found.
    /// </summary>
    /// <param name="lookAheadMeters">How far ahead of the pivot to look, the way the tractor faces; 0 looks where the
    /// pivot is. With a look ahead, a row's distance is the nearer of two: from the point ahead to the row, and, where
    /// the row runs beside the pivot, how far beside it the tractor will be after driving that far on at its angle to
    /// it. So a row turned towards is found before the tractor is there, and one driven along keeps its place round a
    /// bend and to its end.</param>
    RowCaptureResult? FindNearestRow(
        IReadOnlyList<TrackModel> tracks,
        Vec2 pivot,
        double headingRadians,
        double maxCaptureDistanceMeters,
        double maxHeadingDiffDegrees,
        double lookAheadMeters = 0);

    /// <summary>Clear the cached spatial index (call on field close or track list mutation).</summary>
    void Invalidate();
}
