// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Track;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Synthesizes centered finite downstream guidance passes across planted/recorded row sets
/// for implements of any row width (e.g., 12-row combine or 36-row sprayer over 24-row planting).
/// </summary>
public interface ISureTrackGuidanceService
{
    /// <summary>Whether cross-width SureTrack downstream guidance is currently enabled.</summary>
    bool IsEnabled { get; }

    /// <summary>Identifier of the active source row set when enabled, else null.</summary>
    string? ActiveRowSetId { get; }

    /// <summary>Latest immutable snapshot of synthesized passes and guess-row seams.</summary>
    SureTrackGuidanceSnapshot CurrentSnapshot { get; }

    /// <summary>Lists all available source row sets (plus ungrouped recorded rows if present) in <paramref name="fieldTracks"/>.</summary>
    IReadOnlyList<RowSetSummary> GetAvailableRowSets(IReadOnlyList<TrackModel> fieldTracks);

    /// <summary>Enables cross-width guidance on <paramref name="rowSetId"/> (or the first available row set when null/empty)
    /// and returns the synthesized pass snapshot.</summary>
    SureTrackGuidanceSnapshot Enable(IReadOnlyList<TrackModel> fieldTracks, string? rowSetId = null);

    /// <summary>Rebuilds synthesized passes if enabled and the field tracks or tool settings have changed.</summary>
    SureTrackGuidanceSnapshot Refresh(IReadOnlyList<TrackModel> fieldTracks);

    /// <summary>Turns off cross-width SureTrack guidance while keeping the field's source row sets intact.</summary>
    void Disable();

    /// <summary>Clears all cached state (called when closing a field).</summary>
    void Reset();

    /// <summary>Marks cached geometry dirty so the next <see cref="Refresh"/> rebuilds passes.</summary>
    void Invalidate();

    /// <summary>True when <paramref name="track"/> is one of the active snapshot's synthesized SureTrack passes.</summary>
    bool OwnsTrack(TrackModel? track);

    /// <summary>Returns the 1-based pass number of <paramref name="track"/> if owned by the active snapshot, else 0.</summary>
    int GetPassNumber(TrackModel? track);

    /// <summary>Finds the nearest synthesized SureTrack pass within capture distance and bidirectional heading window,
    /// looked for <paramref name="lookAheadMeters"/> ahead of the pivot (<see cref="IRowSelectionService.FindNearestRow"/>).</summary>
    RowCaptureResult? FindNearestPass(
        IReadOnlyList<TrackModel> fieldTracks,
        Vec2 pivot,
        double headingRadians,
        double maxCaptureDistanceMeters,
        double maxHeadingDiffDegrees,
        double lookAheadMeters = 0);

    /// <summary>Steps from <paramref name="currentTrack"/> by <paramref name="delta"/> passes (-1 left/previous, +1 right/next).</summary>
    SureTrackPass? StepPass(IReadOnlyList<TrackModel> fieldTracks, TrackModel? currentTrack, int delta);
}
