// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Track;

/// <summary>
/// Optional AutoPath source-pass metadata attached to an individual finite row track
/// (<see cref="TrackType.Row"/>). Stored as additive properties on the track feature in
/// <c>field.geojson</c> (formatVersion 1 compatible).
/// </summary>
public sealed record RowMetadata(
    string RowSetId,
    string RowSetName,
    double RowSpacingMeters,
    int SourcePassIndex,
    int RowIndexInPass);
