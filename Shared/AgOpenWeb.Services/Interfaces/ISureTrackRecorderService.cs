// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// SureTrack source-pass recorder (Phase 3 of PR #292 / Issue #954).
/// Records individual finite <see cref="Models.Track.TrackType.Row"/> paths for every active
/// row unit on the implement during a planting or strip-till source pass.
/// </summary>
public interface ISureTrackRecorderService
{
    bool IsRecording { get; }
    string? ActiveRowSetId { get; }
    string? ActiveRowSetName { get; }
    int CompletedRowCount { get; }
    int CurrentPassIndex { get; }

    /// <summary>Begin recording an SureTrack source pass using the current <see cref="Models.Configuration.ToolConfig"/>.</summary>
    void Start(string? rowSetName = null);

    /// <summary>
    /// Sample the current implement pose and section states. Returns any finite row tracks
    /// that were finalized on this sample (e.g. when a section turned off at a headland or point row).
    /// </summary>
    IReadOnlyList<TrackModel> Sample();

    /// <summary>Stop recording and flush all currently active row polylines into finite row tracks.</summary>
    IReadOnlyList<TrackModel> Stop();

    /// <summary>Discard in-progress recording state (call on field close).</summary>
    void Reset();
}
