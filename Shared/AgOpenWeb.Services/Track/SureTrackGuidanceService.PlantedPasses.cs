// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// The lines of an implement that takes each planted pass as it was made, or whole parts of it: every line is worked out
/// from the rows of its own pass (<see cref="SureTrackPassLines"/>), so none is a copy of the pass beside it.
/// <para><b>Thread.</b> The passes kept here are the service's and are read and written under its lock only: the host
/// loop makes them (a recording, a setting), and a web server's thread that asks for the lines first makes them the same;
/// what they read is the snapshot, replaced whole.</para>
/// </summary>
public sealed partial class SureTrackGuidanceService
{
    /// <summary>Every row shown on the field, whichever set it is in.</summary>
    public const string AllRowSetsId = "__all__";
    private const string AllRowSetsName = "All recorded rows";

    /// <summary>
    /// An implement this much of the planted pass's rows wide or more takes that pass (its width over the rows'
    /// spacing is rarely a whole number of rows); from <see cref="AcrossTwoPassesShare"/> on it reaches into the next.
    /// </summary>
    private const double WholePassShare = 0.9;
    private const double AcrossTwoPassesShare = 1.5;

    /// <summary>The rows of one set being guided.</summary>
    private sealed class RowSet
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public List<SourceRowEntry> Rows { get; } = new();
        public double Spacing { get; set; }
        /// <summary>How many of these rows the implement in use covers.</summary>
        public int ImplementRows { get; set; }
        /// <summary>How many rows the implement that made them has; 0 with a row of no pass among them.</summary>
        public int RowsInPass { get; set; }
        public SortedDictionary<int, SureTrackPassLines> Passes { get; } = new();
        /// <summary>The rows of each pass, in the order its lines were built from.</summary>
        public SortedDictionary<int, List<SourceRowEntry>> RowsOfPass { get; } = new();
    }

    /// <summary>A stretch of a planted pass, and where it lies among the others.</summary>
    /// <param name="IsReversed">Made the other way from the one the lines are given in.</param>
    /// <param name="LateralU">How far right of the others, metres.</param>
    private sealed record PlacedPass(RowSet Set, int Pass, SureTrackPassLines Lines, int Stretch, bool IsReversed, double LateralU);

    private readonly Dictionary<(string Set, int Pass), (long Hash, SureTrackPassLines? Lines)> _plantedPasses = new();

    /// <summary>
    /// What is guided when no set is named: the one set there is, or, with more, every row shown, so the nearest line
    /// is found whichever day it was planted on. Null with none shown.
    /// </summary>
    private static string? DefaultRowSetId(IReadOnlyList<TrackModel> fieldTracks)
    {
        string? only = null;
        for (int i = 0; i < fieldTracks.Count; i++)
        {
            var t = fieldTracks[i];
            if (!MatchesRowSet(t, AllRowSetsId)) continue;
            string id = SetIdOf(t);
            if (only != null && !string.Equals(only, id, StringComparison.Ordinal)) return AllRowSetsId;
            only = id;
        }
        return only;
    }

    private static string SetIdOf(TrackModel row) =>
        string.IsNullOrWhiteSpace(row.RowMeta?.RowSetId) ? UngroupedRowSetId : row.RowMeta.RowSetId;

    private List<RowSet> CollectRowSets(IReadOnlyList<TrackModel>? fieldTracks, string rowSetId)
    {
        var sets = new List<RowSet>();
        if (fieldTracks == null) return sets;
        var spacings = new Dictionary<RowSet, (double Sum, int Count)>();

        for (int i = 0; i < fieldTracks.Count; i++)
        {
            var t = fieldTracks[i];
            if (!MatchesRowSet(t, rowSetId)) continue;
            var points = EnsureHeadings(t.Points);
            if (points.Count < 2) continue;
            ComputeBoundsAndLength(points, out double minE, out double maxE, out double minN, out double maxN, out double len);
            if (len < 0.5) continue;

            string id = SetIdOf(t);
            var set = sets.Find(s => string.Equals(s.Id, id, StringComparison.Ordinal));
            if (set == null)
            {
                set = new RowSet { Id = id, Name = id == UngroupedRowSetId ? UngroupedRowSetName : id };
                sets.Add(set);
                spacings[set] = (0, 0);
            }
            if (t.RowMeta is { } meta)
            {
                if (!string.IsNullOrWhiteSpace(meta.RowSetName)) set.Name = meta.RowSetName;
                if (meta.RowSpacingMeters > 0 && double.IsFinite(meta.RowSpacingMeters))
                    spacings[set] = (spacings[set].Sum + meta.RowSpacingMeters, spacings[set].Count + 1);
            }
            set.Rows.Add(new SourceRowEntry(t, points, minE, maxE, minN, maxN, len,
                t.RowMeta?.SourcePassIndex ?? 0, t.RowMeta?.RowIndexInPass ?? 0));
        }

        foreach (var set in sets)
        {
            var (sum, count) = spacings[set];
            set.Spacing = count > 0 ? sum / count : MeasuredSpacing(set.Rows);
            // As many of these rows as the implement in use is wide: its sections say, whatever it recorded or not.
            set.ImplementRows = ImplementRows.Covered(_configStore.ActualToolWidth, set.Spacing);
            foreach (var row in set.Rows)
            {
                if (row.SourcePassIndex <= 0 || row.RowIndexInPass < 0) { set.RowsInPass = 0; break; }
                set.RowsInPass = Math.Max(set.RowsInPass, Math.Max(row.RowIndexInPass + 1, row.SourceTrack.RowMeta?.RowsInPass ?? 0));
            }
        }
        return sets;
    }

    /// <summary>Works out the planted passes of the sets, each kept until a row of it changes.</summary>
    private void BuildPlantedPassLines(List<RowSet> sets, IReadOnlyList<TrackModel> fieldTracks)
    {
        var used = new HashSet<(string, int)>();
        foreach (var set in sets)
        {
            if (set.RowsInPass == 0) continue;
            var byPass = set.RowsOfPass;
            foreach (var row in set.Rows)
            {
                if (!byPass.TryGetValue(row.SourcePassIndex, out var rows)) byPass[row.SourcePassIndex] = rows = new();
                rows.Add(row);
            }
            foreach (var (pass, rows) in byPass)
            {
                var key = (set.Id, pass);
                used.Add(key);
                long hash = HashOf(rows, set);
                if (!_plantedPasses.TryGetValue(key, out var kept) || kept.Hash != hash)
                {
                    var pieces = new List<SureTrackPassLines.RowPiece>(rows.Count);
                    foreach (var row in rows) pieces.Add(new(row.Points, row.RowIndexInPass));
                    kept = (hash, SureTrackPassLines.Build(pieces, set.RowsInPass, set.Spacing));
                    _plantedPasses[key] = kept;
                }
                if (kept.Lines != null) set.Passes[pass] = kept.Lines;
            }
        }
        if (_plantedPasses.Count > used.Count)
            foreach (var key in new List<(string, int)>(_plantedPasses.Keys))
                if (!used.Contains(key)) _plantedPasses.Remove(key);
    }

    private static long HashOf(List<SourceRowEntry> rows, RowSet set)
    {
        long h = 17 * 31 + set.RowsInPass;
        h = h * 31 + (long)Math.Round(set.Spacing * 1e6); // a mean over the set: its last digits change with each row
        foreach (var row in rows)
        {
            h = h * 31 + row.RowIndexInPass;
            foreach (var p in row.Points)
            {
                h = h * 31 + BitConverter.DoubleToInt64Bits(p.Easting);
                h = h * 31 + BitConverter.DoubleToInt64Bits(p.Northing);
            }
        }
        return h;
    }

    /// <summary>
    /// Whether the implement in use takes each planted pass on its own: it is as wide as the one that made them, or a
    /// whole number of times into it, or is kept off the guess rows.
    /// </summary>
    private static bool FollowsPlantedPasses(RowSet set, bool avoidGuessRows, int phaseShift)
    {
        if (set.Passes.Count == 0) return false;
        if (avoidGuessRows || TakesWholePass(set)) return true;
        return set.ImplementRows < set.RowsInPass
            && set.RowsInPass % set.ImplementRows == 0
            && phaseShift % set.ImplementRows == 0;
    }

    private static bool TakesWholePass(RowSet set) =>
        set.ImplementRows > WholePassShare * set.RowsInPass && set.ImplementRows < AcrossTwoPassesShare * set.RowsInPass;

    /// <summary>
    /// The passes of the sets left to right, all one way, a list for each part of the field where they lie beside each
    /// other: by where their middles run.
    /// </summary>
    private static List<List<PlacedPass>> PlacePasses(List<RowSet> sets)
    {
        var middles = new List<SourceRowEntry>();
        var of = new Dictionary<SourceRowEntry, PlacedPass>(ReferenceEqualityComparer.Instance);
        double reach = 8.0;
        foreach (var set in sets)
        {
            reach = Math.Max(reach, 1.5 * set.RowsInPass * set.Spacing);
            foreach (var (pass, lines) in set.Passes)
                for (int k = 0; k < lines.StretchCount; k++)
                {
                    var middle = new List<Vec3>();
                    foreach (var line in lines.LinesAt(k, 0, 0, lines.RowCount - 1)) middle.AddRange(line);
                    if (middle.Count < 2) continue;
                    middle = EnsureHeadings(SureTrackRecorderService.SimplifyDouglasPeucker(middle, 0.5));
                    ComputeBoundsAndLength(middle, out double minE, out double maxE, out double minN, out double maxN, out double len);
                    var entry = new SourceRowEntry(set.Rows[0].SourceTrack, middle, minE, maxE, minN, maxN, len, 0, 0);
                    middles.Add(entry);
                    of[entry] = new PlacedPass(set, pass, lines, k, false, 0);
                }
        }

        var placed = new List<List<PlacedPass>>();
        if (middles.Count == 0) return placed;
        foreach (var block in PartitionSwathBlocks(middles, reach))
        {
            var first = middles.Find(block.Contains); // before the block is ordered
            var ordered = OrientAndMeasureLateralOffsets(block);
            // The way the first of them was planted, whichever of them is the longest: the numbers stay as more are made.
            bool turn = ordered.Find(o => ReferenceEquals(o.Entry, first)) is { IsReversedFromSource: true };
            var passes = ordered.ConvertAll(o => of[o.Entry] with
            {
                IsReversed = o.IsReversedFromSource != turn,
                LateralU = turn ? -o.LateralU : o.LateralU,
            });
            passes.Sort((x, y) => x.LateralU.CompareTo(y.LateralU));
            placed.Add(passes);
        }
        return placed;
    }

    /// <summary>The recorded rows of passes lying beside each other, all one way and each at its place.</summary>
    private static List<OrientedRowSegment> RowsOf(List<PlacedPass> passes)
    {
        var rows = new List<OrientedRowSegment>();
        foreach (var p in passes)
        {
            var made = p.Set.RowsOfPass[p.Pass];
            for (int i = 0; i < made.Count; i++)
            {
                if (p.Lines.StretchOf(i) != p.Stretch) continue;
                double right = p.Lines.OffsetAt(made[i].RowIndexInPass, p.Set.Spacing);
                rows.Add(new OrientedRowSegment(made[i], p.IsReversed ? ReversePolyline(made[i].Points) : made[i].Points,
                    p.IsReversed, p.LateralU + (p.IsReversed ? -right : right)));
            }
        }
        return rows;
    }

    private void AddPlantedPasses(List<RowSet> sets, SureTrackAlignmentMode alignMode, List<SureTrackPass> passes, List<GuessRowSeam> seams)
    {
        foreach (var ordered in PlacePasses(sets))
        {
            int rowsBefore = 0;
            for (int i = 0; i < ordered.Count; i++)
            {
                var (set, pass, lines, stretch, reversed, _) = ordered[i];
                int count = lines.RowCount;
                bool whole = set.ImplementRows > WholePassShare * count;
                int take = whole ? count : set.ImplementRows;
                bool between = alignMode == SureTrackAlignmentMode.BetweenRows
                    || (alignMode != SureTrackAlignmentMode.OnRow && take % 2 == 0);
                for (int left = 0; left < count; left += take)
                {
                    int right = Math.Min(left + take, count) - 1;
                    // The implement as wide as the pass runs where the one that made it ran, whatever rows are under its middle.
                    double offset = whole ? 0 : lines.OffsetAt(PlaceInPass(left + ComputeTargetSlotPosition(right - left + 1, between,
                        i == 0 && left == 0, i == ordered.Count - 1 && right == count - 1)), set.Spacing);
                    int a = (int)PlaceInPass(left), b = (int)PlaceInPass(right);
                    foreach (var line in lines.LinesAt(stretch, offset, Math.Min(a, b), Math.Max(a, b)))
                    {
                        int number = passes.Count + 1;
                        string name = string.Create(CultureInfo.InvariantCulture,
                            $"{set.Name} Pass {number} (R{rowsBefore + left + 1}-{rowsBefore + right + 1})");
                        passes.Add(new SureTrackPass(passes.Count, number,
                            TrackModel.FromRow(name, reversed ? ReversePolyline(line) : line),
                            rowsBefore + left + 1, rowsBefore + right + 1, right - left + 1, StraddlesGuessRow: false));
                    }
                }
                rowsBefore += count;

                if (i + 1 < ordered.Count)
                {
                    var next = ordered[i + 1];
                    double apart = next.LateralU - ordered[i].LateralU;
                    double wide = 0.5 * (count * set.Spacing + next.Lines.RowCount * next.Set.Spacing);
                    if (ReferenceEquals(set, next.Set) && pass != next.Pass && apart < 1.5 * wide)
                        DetectGuessRowSeams(new List<CropRowSlot>
                        {
                            EdgeRow(lines, stretch, pass, reversed, rightEdge: true, ordered[i].LateralU),
                            EdgeRow(next.Lines, next.Stretch, next.Pass, next.IsReversed, rightEdge: false, next.LateralU),
                        }, set.Spacing, seams);
                }

                double PlaceInPass(double fromLeft) => reversed ? count - 1 - fromLeft : fromLeft;
            }
        }
    }

    /// <summary>The outer row of a pass on one side, seen along the passes' common way.</summary>
    private static CropRowSlot EdgeRow(SureTrackPassLines lines, int stretch, int pass, bool reversed, bool rightEdge, double lateral)
    {
        int row = rightEdge != reversed ? lines.RowCount - 1 : 0;
        return RowAsPlanted(lines, stretch, stretch, pass, row, reversed, lateral);
    }

    private static CropRowSlot RowAsPlanted(SureTrackPassLines lines, int firstStretch, int lastStretch, int pass, int row,
        bool reversed, double lateral)
    {
        var slot = new CropRowSlot { MeanU = lateral, PrimarySourcePassIndex = pass };
        for (int k = firstStretch; k <= lastStretch; k++)
            foreach (var line in lines.LinesAt(k, lines.OffsetAt(row, 0), 0, lines.RowCount - 1))
            {
                var points = reversed ? ReversePolyline(line) : line;
                ComputeBoundsAndLength(points, out double minE, out double maxE, out double minN, out double maxN, out double len);
                slot.Segments.Add(new OrientedRowSegment(
                    new SourceRowEntry(null!, points, minE, maxE, minN, maxN, len, pass, row), points, reversed, lateral));
            }
        return slot;
    }

    /// <summary>
    /// A row carried through where it was not recorded, as the rest of its own planted pass says it would have run, along
    /// <paramref name="spine"/>; empty for a row of no pass.
    /// </summary>
    private static List<ProjectedSegment> ProjectRowAsPlanted(CropRowSlot slot, RowSet set, SpineTable spine)
    {
        var row = slot.Segments[0];
        if (row.Entry.SourcePassIndex <= 0 || !set.Passes.TryGetValue(row.Entry.SourcePassIndex, out var lines))
            return new List<ProjectedSegment>();
        return ProjectSlotSegments(RowAsPlanted(lines, 0, lines.StretchCount - 1, row.Entry.SourcePassIndex,
            row.Entry.RowIndexInPass, row.IsReversedFromSource, slot.MeanU), spine);
    }

    /// <summary>
    /// A line that is the same as before stays the same track: another pass recorded, or a row put beside it, does not
    /// change the line under the tractor.
    /// </summary>
    private void KeepUnchangedTracks(List<SureTrackPass> passes)
    {
        if (_passTracks.Count == 0) return;
        for (int i = 0; i < passes.Count; i++)
        {
            var made = passes[i].Track;
            foreach (var before in _passTracks)
            {
                if (!SameLine(before.Points, made.Points)) continue;
                if (!string.Equals(before.Name, made.Name, StringComparison.Ordinal)) before.Name = made.Name;
                passes[i] = passes[i] with { Track = before };
                break;
            }
        }
    }

    /// <summary>The same points, either way round.</summary>
    private static bool SameLine(List<Vec3> a, List<Vec3> b)
    {
        if (a.Count != b.Count || a.Count == 0) return false;
        return Same(false) || Same(true);

        bool Same(bool turned)
        {
            for (int i = 0; i < a.Count; i++)
                if (DistanceSq(a[i], b[turned ? b.Count - 1 - i : i]) > 1e-12) return false;
            return true;
        }
    }
}
