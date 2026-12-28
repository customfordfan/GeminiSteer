// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Track;

/// <summary>
/// Optional SureTrack source-pass metadata attached to an individual finite row track
/// (<see cref="TrackType.Row"/>). Stored as additive properties on the track feature in
/// <c>field.geojson</c> (formatVersion 1 compatible).
/// </summary>
/// <param name="SourcePassIndex">The pass the row was made on, from 1; 0 for a row recorded by itself.</param>
/// <param name="RowIndexInPass">The row's place on the implement that made it, 0 the left one.</param>
/// <param name="RowsInPass">How many rows that implement has, so a pass whose outer rows were off still says where its
/// middle ran; 0 when not known (a field saved before it was kept).</param>
public sealed record RowMetadata(
    string RowSetId,
    string RowSetName,
    double RowSpacingMeters,
    int SourcePassIndex,
    int RowIndexInPass,
    int RowsInPass = 0);
