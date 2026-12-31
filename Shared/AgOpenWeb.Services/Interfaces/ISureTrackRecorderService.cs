// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Follows every row unit of the implement while its section is on and gives each row's path
/// (a finite <see cref="Models.Track.TrackType.Row"/>) when it ends. <see cref="Track.JobStripsService"/> keeps them.
/// </summary>
public interface ISureTrackRecorderService
{
    bool IsRecording { get; }
    string? ActiveRowSetId { get; }
    string? ActiveRowSetName { get; }
    int CompletedRowCount { get; }
    int CurrentPassIndex { get; }

    /// <summary>Begin recording the rows of the implement as set in <see cref="Models.Configuration.ToolConfig"/>.</summary>
    void Start(string? rowSetName = null);

    /// <summary>
    /// Sample the current implement pose and section states. Returns any finite row tracks
    /// that were finalized on this sample (e.g. when a section turned off at a headland or point row).
    /// With <paramref name="placeIsGood"/> false (the receiver lost RTK) nothing is added and the rows under way end here.
    /// </summary>
    IReadOnlyList<TrackModel> Sample(bool placeIsGood = true);

    /// <summary>Stop recording and flush all currently active row polylines into finite row tracks.</summary>
    IReadOnlyList<TrackModel> Stop();

    /// <summary>Discard in-progress recording state (call on field close).</summary>
    void Reset();
}
