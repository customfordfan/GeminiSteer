// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.Track;

/// <summary>
/// How the downstream machine's centreline aligns to crop rows in an SureTrack swath.
/// </summary>
public enum SureTrackAlignmentMode
{
    /// <summary>Even row counts straddle the centre row pair (<see cref="BetweenRows"/>);
    /// odd row counts run directly over the centre row (<see cref="OnRow"/>).</summary>
    Auto = 0,

    /// <summary>Machine centreline sits halfway between two adjacent crop rows (keeps tractor
    /// wheel tracks in inter-row spaces for standard straddle row-crop axles).</summary>
    BetweenRows = 1,

    /// <summary>Machine centreline runs directly on top of a crop row.</summary>
    OnRow = 2,
}

/// <summary>
/// Summary of an available planted/recorded row set in the open field.
/// </summary>
public sealed record RowSetSummary(
    string RowSetId,
    string RowSetName,
    int RowCount,
    int SourcePassCount,
    double NominalRowSpacingMeters);

/// <summary>
/// One synthesized finite downstream guidance pass across a slice of planted rows.
/// </summary>
public sealed record SureTrackPass(
    int PassIndex,
    int PassNumber,
    Track Track,
    int StartRowNumber,
    int EndRowNumber,
    int CoveredRowCount,
    bool StraddlesGuessRow);

/// <summary>
/// Seam between two adjacent source passes (guess row) with its measured spacing statistics.
/// </summary>
public sealed record GuessRowSeam(
    int LeftSourcePassIndex,
    int RightSourcePassIndex,
    IReadOnlyList<Vec2> Points,
    double MeanSpacingMeters,
    double MaxDeviationMeters);

/// <summary>
/// Immutable snapshot of the active cross-width SureTrack downstream guidance state, safe for
/// lock-free reads from the web scene broadcaster thread.
/// </summary>
public sealed record SureTrackGuidanceSnapshot(
    long Version,
    bool IsEnabled,
    string? ActiveRowSetId,
    string? ActiveRowSetName,
    int GuidanceRowCount,
    SureTrackAlignmentMode AlignmentMode,
    bool AvoidGuessRows,
    bool ShowGuessRows,
    int RowPhaseShift,
    IReadOnlyList<SureTrackPass> Passes,
    IReadOnlyList<GuessRowSeam> GuessRowSeams)
{
    public static readonly SureTrackGuidanceSnapshot Disabled = new(
        Version: 0,
        IsEnabled: false,
        ActiveRowSetId: null,
        ActiveRowSetName: null,
        GuidanceRowCount: 0,
        AlignmentMode: SureTrackAlignmentMode.Auto,
        AvoidGuessRows: false,
        ShowGuessRows: true,
        RowPhaseShift: 0,
        Passes: System.Array.Empty<SureTrackPass>(),
        GuessRowSeams: System.Array.Empty<GuessRowSeam>());
}
