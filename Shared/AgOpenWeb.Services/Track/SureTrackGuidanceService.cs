// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// Cross-width SureTrack downstream guidance service (Phase 4 of PR #292 / Issue #954).
/// Where the implement in use takes a planted pass as it was made, or a whole part of it, its line is that pass's own
/// recorded middle and nothing of the pass beside it (<see cref="SureTrackPassLines"/>, the PlantedPasses part). Where it
/// reaches across two of them, the service indexes planted/recorded <see cref="TrackType.Row"/> sets laterally across the field,
/// detects guess-row seams between source passes, and synthesizes centered finite guidance
/// passes for downstream implements of any row count (e.g., 12-row combine or 36-row sprayer
/// operating over 24-row planted corn).
///
/// <para><b>Thread.</b> Owned and mutated on the host loop (<c>MainViewModel</c> /
/// <c>RemoteServerWiring</c>) under an internal lock. Publishes an immutable
/// <see cref="SureTrackGuidanceSnapshot"/> via <see cref="Volatile"/> so the web broadcaster
/// (<c>SceneProjector</c>) reads <see cref="CurrentSnapshot"/> lock-free with zero allocations
/// on the GPS cycle hot path.</para>
/// </summary>
public sealed partial class SureTrackGuidanceService : ISureTrackGuidanceService
{
    public const string UngroupedRowSetId = "__ungrouped__";
    public const string UngroupedRowSetName = "Recorded Rows";

    private const double SampleStepMeters = 1.0;
    private const double MinPassLengthMeters = 5.0;
    private const double SimplifyToleranceMeters = SureTrackRecorderService.SimplifyToleranceMeters;
    private const double MaxStationGapMeters = 3.5;

    private readonly ConfigurationStore _configStore;
    private readonly RowSelectionService _passSelector = new();
    private readonly object _lock = new();

    private SureTrackGuidanceSnapshot _snapshot = SureTrackGuidanceSnapshot.Disabled;
    private List<TrackModel> _passTracks = new();
    private HashSet<TrackModel> _ownedTrackSet = new(ReferenceEqualityComparer.Instance);
    private Dictionary<TrackModel, int> _passNumberByTrack = new(ReferenceEqualityComparer.Instance);

    private bool _isEnabled;
    private string? _activeRowSetId;
    private bool _guidesWhatIsShown; // no set was named: every row shown on the field
    private long _nextVersion = 1;
    private long _cachedFingerprint = -1;

    public SureTrackGuidanceService(ConfigurationStore configStore)
    {
        _configStore = configStore;
    }

    public bool IsEnabled => Volatile.Read(ref _snapshot).IsEnabled;
    public string? ActiveRowSetId => Volatile.Read(ref _snapshot).ActiveRowSetId;
    public SureTrackGuidanceSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    public IReadOnlyList<RowSetSummary> GetAvailableRowSets(IReadOnlyList<TrackModel> fieldTracks)
    {
        if (fieldTracks == null || fieldTracks.Count == 0)
            return Array.Empty<RowSetSummary>();

        var byId = new Dictionary<string, (string Name, int Count, HashSet<int> Passes, double SpacingSum, int SpacingCount)>(StringComparer.Ordinal);
        var order = new List<string>();
        int ungroupedCount = 0;

        for (int i = 0; i < fieldTracks.Count; i++)
        {
            var t = fieldTracks[i];
            if (!t.IsRow || t.Points.Count < 2)
                continue;

            if (t.RowMeta is { } meta && !string.IsNullOrWhiteSpace(meta.RowSetId))
            {
                if (!byId.TryGetValue(meta.RowSetId, out var acc))
                {
                    acc = (string.IsNullOrWhiteSpace(meta.RowSetName) ? meta.RowSetId : meta.RowSetName,
                        0, new HashSet<int>(), 0.0, 0);
                    order.Add(meta.RowSetId);
                }
                acc.Count++;
                if (meta.SourcePassIndex > 0)
                    acc.Passes.Add(meta.SourcePassIndex);
                if (meta.RowSpacingMeters > 0 && double.IsFinite(meta.RowSpacingMeters))
                {
                    acc.SpacingSum += meta.RowSpacingMeters;
                    acc.SpacingCount++;
                }
                byId[meta.RowSetId] = acc;
            }
            else
            {
                ungroupedCount++;
            }
        }

        var result = new List<RowSetSummary>(order.Count + (ungroupedCount > 0 ? 1 : 0));
        double fallbackSpacing = UnknownRowSpacing;
        for (int i = 0; i < order.Count; i++)
        {
            string id = order[i];
            var acc = byId[id];
            double spacing = acc.SpacingCount > 0 ? acc.SpacingSum / acc.SpacingCount : fallbackSpacing;
            result.Add(new RowSetSummary(id, acc.Name, acc.Count, Math.Max(1, acc.Passes.Count), spacing));
        }

        if (ungroupedCount > 0)
        {
            result.Add(new RowSetSummary(
                UngroupedRowSetId,
                UngroupedRowSetName,
                ungroupedCount,
                SourcePassCount: 1,
                fallbackSpacing));
        }

        return result;
    }

    public SureTrackGuidanceSnapshot Enable(IReadOnlyList<TrackModel> fieldTracks, string? rowSetId = null)
    {
        lock (_lock)
        {
            var sets = GetAvailableRowSets(fieldTracks);
            if (sets.Count == 0)
            {
                DisableCore();
                return _snapshot;
            }

            string? chosenId = null;
            if (!string.IsNullOrWhiteSpace(rowSetId))
            {
                for (int i = 0; i < sets.Count; i++)
                {
                    if (string.Equals(sets[i].RowSetId, rowSetId, StringComparison.Ordinal))
                    {
                        chosenId = sets[i].RowSetId;
                        break;
                    }
                }
            }
            _guidesWhatIsShown = chosenId == null;
            chosenId ??= DefaultRowSetId(fieldTracks) ?? sets[0].RowSetId;

            _isEnabled = true;
            _activeRowSetId = chosenId;
            _cachedFingerprint = -1;
            return RebuildLocked(fieldTracks);
        }
    }

    public SureTrackGuidanceSnapshot Refresh(IReadOnlyList<TrackModel> fieldTracks)
    {
        lock (_lock)
        {
            if (!_isEnabled || string.IsNullOrEmpty(_activeRowSetId))
                return _snapshot;

            // Rows of another set shown, or recorded since: they are guided too.
            if (_guidesWhatIsShown && DefaultRowSetId(fieldTracks) is { } shown) _activeRowSetId = shown;

            long fp = ComputeInputFingerprint(fieldTracks, _activeRowSetId);
            if (fp == _cachedFingerprint && _snapshot.IsEnabled)
                return _snapshot;

            return RebuildLocked(fieldTracks, fp);
        }
    }

    public void Disable()
    {
        lock (_lock)
        {
            DisableCore();
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            DisableCore();
        }
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _cachedFingerprint = -1;
            _passSelector.Invalidate();
        }
    }

    public bool OwnsTrack(TrackModel? track)
    {
        if (track == null) return false;
        lock (_lock)
        {
            return _isEnabled && _ownedTrackSet.Contains(track);
        }
    }

    public int GetPassNumber(TrackModel? track)
    {
        if (track == null) return 0;
        lock (_lock)
        {
            return _isEnabled && _passNumberByTrack.TryGetValue(track, out int num) ? num : 0;
        }
    }

    public RowCaptureResult? FindNearestPass(
        IReadOnlyList<TrackModel> fieldTracks,
        Vec2 pivot,
        double headingRadians,
        double maxCaptureDistanceMeters,
        double maxHeadingDiffDegrees,
        double lookAheadMeters = 0)
    {
        lock (_lock)
        {
            if (!_isEnabled)
                return null;

            Refresh(fieldTracks);
            if (_passTracks.Count == 0)
                return null;

            return _passSelector.FindNearestRow(
                _passTracks,
                pivot,
                headingRadians,
                maxCaptureDistanceMeters,
                maxHeadingDiffDegrees,
                lookAheadMeters);
        }
    }

    public SureTrackPass? StepPass(IReadOnlyList<TrackModel> fieldTracks, TrackModel? currentTrack, int delta)
    {
        if (delta == 0) return null;
        lock (_lock)
        {
            if (!_isEnabled)
                return null;

            var snap = Refresh(fieldTracks);
            var passes = snap.Passes;
            if (passes.Count == 0)
                return null;

            int curIdx = -1;
            if (currentTrack != null)
            {
                for (int i = 0; i < passes.Count; i++)
                {
                    if (ReferenceEquals(passes[i].Track, currentTrack))
                    {
                        curIdx = i;
                        break;
                    }
                }
            }

            int nextIdx = curIdx < 0
                ? (delta > 0 ? 0 : passes.Count - 1)
                : Math.Clamp(curIdx + delta, 0, passes.Count - 1);

            return passes[nextIdx];
        }
    }

    private void DisableCore()
    {
        _isEnabled = false;
        _activeRowSetId = null;
        _cachedFingerprint = -1;
        _passTracks = new List<TrackModel>();
        _ownedTrackSet.Clear();
        _passNumberByTrack.Clear();
        _passSelector.Invalidate();
        var disabled = SureTrackGuidanceSnapshot.Disabled with { Version = _nextVersion++ };
        Volatile.Write(ref _snapshot, disabled);
    }

    /// <summary>The spacing taken for rows that say none and have no other beside them, metres (30 in).</summary>
    private const double UnknownRowSpacing = 0.762;

    /// <summary>
    /// How far apart rows recorded one by one lie (they carry no spacing): the median, over the rows, of the distance
    /// from a row's middle to the nearest other row beside it.
    /// </summary>
    private static double MeasuredSpacing(List<SourceRowEntry> rows)
    {
        const double samePlace = 0.1, mostApart = 5.0; // nearer is the same row again; further is no neighbour
        var gaps = new List<double>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var mid = SampleAtFraction(rows[i].Points, rows[i].Length * 0.5);
            double nearest = double.MaxValue;
            for (int j = 0; j < rows.Count; j++)
            {
                if (j == i || !TryProjectInterior(rows[j].Points, rows[j].Length, mid.Easting, mid.Northing,
                        mostApart * mostApart, out double s)) continue;
                var beside = SampleAtFraction(rows[j].Points, s);
                double gap = Math.Sqrt((beside.Easting - mid.Easting) * (beside.Easting - mid.Easting)
                    + (beside.Northing - mid.Northing) * (beside.Northing - mid.Northing));
                if (gap > samePlace && gap < nearest) nearest = gap;
            }
            if (nearest < double.MaxValue) gaps.Add(nearest);
        }
        if (gaps.Count == 0) return UnknownRowSpacing;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }

    private long ComputeInputFingerprint(IReadOnlyList<TrackModel> fieldTracks, string rowSetId)
    {
        var tool = _configStore.Tool;
        long h = 17;
        h = h * 31 + rowSetId.GetHashCode(StringComparison.Ordinal);
        h = h * 31 + tool.SureTrackAlignmentMode;
        h = h * 31 + (tool.SureTrackAvoidGuessRows ? 1 : 0);
        h = h * 31 + (tool.SureTrackShowGuessRows ? 1 : 0);
        h = h * 31 + tool.SureTrackRowPhaseShift;
        h = h * 31 + BitConverter.DoubleToInt64Bits(_configStore.ActualToolWidth);

        if (fieldTracks != null)
        {
            for (int i = 0; i < fieldTracks.Count; i++)
            {
                var t = fieldTracks[i];
                if (!MatchesRowSet(t, rowSetId)) continue;
                h = h * 31 + t.Points.Count;
                if (t.Points.Count > 0)
                {
                    var p0 = t.Points[0];
                    var pN = t.Points[^1];
                    h = h * 31 + (long)Math.Round(p0.Easting * 100.0);
                    h = h * 31 + (long)Math.Round(p0.Northing * 100.0);
                    h = h * 31 + (long)Math.Round(pN.Easting * 100.0);
                    h = h * 31 + (long)Math.Round(pN.Northing * 100.0);
                }
            }
        }
        return h;
    }

    private static bool MatchesRowSet(TrackModel t, string rowSetId)
    {
        if (!t.IsRow || t.Points.Count < 2)
            return false;
        if (string.Equals(rowSetId, AllRowSetsId, StringComparison.Ordinal))
            return t.IsVisible;
        if (string.Equals(rowSetId, UngroupedRowSetId, StringComparison.Ordinal))
            return string.IsNullOrWhiteSpace(t.RowMeta?.RowSetId);
        return string.Equals(t.RowMeta?.RowSetId, rowSetId, StringComparison.Ordinal);
    }

    private SureTrackGuidanceSnapshot RebuildLocked(IReadOnlyList<TrackModel> fieldTracks, long? precomputedFp = null)
    {
        string rowSetId = _activeRowSetId!;
        var rowSets = CollectRowSets(fieldTracks, rowSetId);
        if (rowSets.Count == 0)
        {
            DisableCore();
            return _snapshot;
        }

        var tool = _configStore.Tool;
        var alignMode = Enum.IsDefined(typeof(SureTrackAlignmentMode), tool.SureTrackAlignmentMode)
            ? (SureTrackAlignmentMode)tool.SureTrackAlignmentMode
            : SureTrackAlignmentMode.Auto;
        bool avoidGuessRows = tool.SureTrackAvoidGuessRows;
        bool showGuessRows = tool.SureTrackShowGuessRows;
        int phaseShift = Math.Clamp(tool.SureTrackRowPhaseShift, 0, 95);

        var allPasses = new List<SureTrackPass>();
        var allGuessSeams = new List<GuessRowSeam>();

        // Sets of rows are never mixed: each was made by an implement of its own.
        BuildPlantedPassLines(rowSets, fieldTracks);
        var asPlanted = new List<RowSet>(rowSets.Count);
        var across = new List<RowSet>();
        foreach (var set in rowSets)
            (FollowsPlantedPasses(set, avoidGuessRows, phaseShift) ? asPlanted : across).Add(set);
        AddPlantedPasses(asPlanted, alignMode, allPasses, allGuessSeams);
        foreach (var set in across)
            AddPassesAcross(set, alignMode, avoidGuessRows, phaseShift, allPasses, allGuessSeams);
        KeepUnchangedTracks(allPasses);

        _passTracks = new List<TrackModel>(allPasses.Count);
        _ownedTrackSet.Clear();
        _passNumberByTrack.Clear();
        for (int i = 0; i < allPasses.Count; i++)
        {
            var p = allPasses[i];
            _passTracks.Add(p.Track);
            _ownedTrackSet.Add(p.Track);
            _passNumberByTrack[p.Track] = p.PassNumber;
        }
        _passSelector.Invalidate();

        _cachedFingerprint = precomputedFp ?? ComputeInputFingerprint(fieldTracks!, rowSetId);
        var built = new SureTrackGuidanceSnapshot(
            Version: _nextVersion++,
            IsEnabled: true,
            ActiveRowSetId: rowSetId,
            ActiveRowSetName: rowSets.Count == 1 ? rowSets[0].Name : AllRowSetsName,
            GuidanceRowCount: rowSets[0].ImplementRows,
            AlignmentMode: alignMode,
            AvoidGuessRows: avoidGuessRows,
            ShowGuessRows: showGuessRows,
            RowPhaseShift: phaseShift,
            Passes: allPasses,
            GuessRowSeams: allGuessSeams);

        Volatile.Write(ref _snapshot, built);
        return built;
    }

    /// <summary>
    /// The rows of one set taken as one field of rows, whoever planted them: for an implement that reaches across two
    /// planted passes.
    /// </summary>
    private static void AddPassesAcross(RowSet set, SureTrackAlignmentMode alignMode, bool avoidGuessRows, int phaseShift,
        List<SureTrackPass> allPasses, List<GuessRowSeam> allGuessSeams)
    {
        double nominalSpacing = set.Spacing;
        int mRows = set.ImplementRows;
        // 1. Partition into longitudinal swath blocks so mid-field waterways keep separate finite passes, and
        // 2. orient all rows in a block to one canonical forward direction with their cumulative rightward U: by the
        //    passes they were planted on, or row by row where the rows are of no pass.
        var blocks = set.Passes.Count > 0
            ? PlacePasses(new List<RowSet> { set }).ConvertAll(RowsOf)
            : PartitionSwathBlocks(set.Rows, Math.Max(8.0, 6.0 * nominalSpacing)).ConvertAll(OrientAndMeasureLateralOffsets);

        foreach (var oriented in blocks)
        {
            // 3. Merge collinear longitudinal split segments into ordered CropRowSlots (Left -> Right).
            var slots = BuildOrderedRowSlots(oriented, nominalSpacing);
            if (slots.Count == 0)
                continue;

            // 4. Detect guess-row seams between adjacent source planter passes.
            DetectGuessRowSeams(slots, nominalSpacing, allGuessSeams);

            // 5. Partition slots into downstream swaths and synthesize centered finite passes.
            var slices = PartitionSlotsIntoSwaths(slots, mRows, avoidGuessRows, phaseShift);
            for (int s = 0; s < slices.Count; s++)
                SynthesizeSwathPasses(slices[s], mRows, alignMode, set, allPasses);
        }
    }

    // ── Data structures for synthesis ──────────────────────────────────────────

    private sealed record SourceRowEntry(
        TrackModel SourceTrack,
        List<Vec3> Points,
        double MinE,
        double MaxE,
        double MinN,
        double MaxN,
        double Length,
        int SourcePassIndex,
        int RowIndexInPass);

    private sealed record OrientedRowSegment(
        SourceRowEntry Entry,
        List<Vec3> Points,
        bool IsReversedFromSource,
        double LateralU);

    private sealed class CropRowSlot
    {
        public List<OrientedRowSegment> Segments { get; } = new();
        public double MeanU { get; set; }
        public int PrimarySourcePassIndex { get; set; }
    }

    private sealed record SwathSlice(
        List<CropRowSlot> Slots,
        int StartSlotIndex,
        int EndSlotIndex,
        bool IsLeftFieldEdge,
        bool IsRightFieldEdge);

    // ── Step 1: Longitudinal Swath Block Partitioning ──────────────────────────

    private static List<List<SourceRowEntry>> PartitionSwathBlocks(List<SourceRowEntry> rows, double maxNeighborReach)
    {
        int n = rows.Count;
        if (n <= 1)
            return new List<List<SourceRowEntry>> { rows };

        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        for (int i = 0; i < n; i++)
        {
            var a = rows[i];
            for (int j = i + 1; j < n; j++)
            {
                if (Find(i) == Find(j)) continue;
                var b = rows[j];

                if (a.MaxE + maxNeighborReach < b.MinE || b.MaxE + maxNeighborReach < a.MinE
                    || a.MaxN + maxNeighborReach < b.MinN || b.MaxN + maxNeighborReach < a.MinN)
                    continue;

                if (AreSideBySideNeighbors(a, b, maxNeighborReach))
                    Union(i, j);
            }
        }

        var groups = new Dictionary<int, List<SourceRowEntry>>();
        var groupOrder = new List<int>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!groups.TryGetValue(root, out var list))
            {
                list = new List<SourceRowEntry>();
                groups[root] = list;
                groupOrder.Add(root);
            }
            list.Add(rows[i]);
        }

        var result = new List<List<SourceRowEntry>>(groupOrder.Count);
        for (int i = 0; i < groupOrder.Count; i++)
            result.Add(groups[groupOrder[i]]);
        return result;
    }

    private static bool AreSideBySideNeighbors(SourceRowEntry a, SourceRowEntry b, double maxLateralDistance)
    {
        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length <= b.Length ? b : a;

        double maxDistSq = maxLateralDistance * maxLateralDistance;
        const int samples = 7;
        int interiorHits = 0;
        double minHitS = double.MaxValue;
        double maxHitS = double.MinValue;

        for (int k = 0; k < samples; k++)
        {
            double frac = k / (double)(samples - 1);
            var q = SampleAtFraction(shorter.Points, shorter.Length * frac);
            if (TryProjectInterior(longer.Points, longer.Length, q.Easting, q.Northing, maxDistSq, out double hitS))
            {
                interiorHits++;
                if (hitS < minHitS) minHitS = hitS;
                if (hitS > maxHitS) maxHitS = hitS;
            }
        }

        double minSpan = Math.Min(2.5, 0.2 * shorter.Length);
        return interiorHits >= 2 && (maxHitS - minHitS) >= minSpan;
    }

    private static bool TryProjectInterior(
        List<Vec3> poly,
        double polyLen,
        double e,
        double n,
        double maxDistSq,
        out double bestS)
    {
        bestS = 0;
        double bestDistSq = maxDistSq;
        bool found = false;
        double cumS = 0;

        for (int i = 0; i < poly.Count - 1; i++)
        {
            var a = poly[i];
            var b = poly[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double segLenSq = dx * dx + dy * dy;
            if (segLenSq < 1e-10) continue;

            double segLen = Math.Sqrt(segLenSq);
            double u = ((e - a.Easting) * dx + (n - a.Northing) * dy) / segLenSq;

            // Reject points extending more than 0.5 m past the open ends of `poly` (e.g. across a waterway).
            if (i == 0 && u * segLen < -0.5) { cumS += segLen; continue; }
            if (i == poly.Count - 2 && (u - 1.0) * segLen > 0.5) { cumS += segLen; continue; }

            double t = Math.Clamp(u, 0.0, 1.0);
            double px = a.Easting + t * dx;
            double py = a.Northing + t * dy;
            double dSq = (e - px) * (e - px) + (n - py) * (n - py);
            if (dSq <= bestDistSq)
            {
                bestDistSq = dSq;
                bestS = cumS + t * segLen;
                found = true;
            }
            cumS += segLen;
        }

        return found && bestS >= -0.5 && bestS <= polyLen + 0.5;
    }

    // ── Step 2: Spanning-Tree Orientation & Cumulative Rightward U ─────────────

    private static List<OrientedRowSegment> OrientAndMeasureLateralOffsets(List<SourceRowEntry> block)
    {
        int n = block.Count;
        var result = new OrientedRowSegment[n];
        var visited = new bool[n];

        // Seed with the longest row in the block.
        int seedIdx = 0;
        for (int i = 1; i < n; i++)
        {
            if (block[i].Length > block[seedIdx].Length)
                seedIdx = i;
        }

        result[seedIdx] = new OrientedRowSegment(block[seedIdx], block[seedIdx].Points, IsReversedFromSource: false, LateralU: 0.0);
        visited[seedIdx] = true;

        // The nearest visited row of each row not visited yet, looked at again only against the row visited last.
        var nearest = new (double DistSq, int V, Vec2 Pv, double Hv, Vec2 Pu, double Hu)[n];
        for (int i = 0; i < n; i++) nearest[i].DistSq = double.MaxValue;
        int visitedLast = seedIdx;

        for (int step = 1; step < n; step++)
        {
            int bestU = -1;
            var ev = block[visitedLast];
            for (int u = 0; u < n; u++)
            {
                if (visited[u]) continue;
                var eu = block[u];
                double aabbGapE = Math.Max(0.0, Math.Max(ev.MinE - eu.MaxE, eu.MinE - ev.MaxE));
                double aabbGapN = Math.Max(0.0, Math.Max(ev.MinN - eu.MaxN, eu.MinN - ev.MaxN));
                if (aabbGapE * aabbGapE + aabbGapN * aabbGapN < nearest[u].DistSq)
                {
                    FindClosestApproach(result[visitedLast].Points, eu.Points,
                        out double distSq, out Vec2 pv, out double hv, out Vec2 pu, out double hu);
                    if (distSq < nearest[u].DistSq)
                        nearest[u] = (distSq, visitedLast, pv, hv, pu, hu);
                }
                if (nearest[u].DistSq < double.MaxValue && (bestU < 0 || nearest[u].DistSq < nearest[bestU].DistSq))
                    bestU = u;
            }

            if (bestU < 0)
                break;
            int bestV = nearest[bestU].V;
            var (_, _, bestPv, bestApproachHv, bestPu, bestApproachHu) = nearest[bestU];
            visitedLast = bestU;

            double dot = Math.Sin(bestApproachHv) * Math.Sin(bestApproachHu)
                       + Math.Cos(bestApproachHv) * Math.Cos(bestApproachHu);
            bool reverse = dot < 0;
            var orientedPts = reverse ? ReversePolyline(block[bestU].Points) : block[bestU].Points;

            double fallbackDy = (bestPu.Easting - bestPv.Easting) * Math.Cos(bestApproachHv)
                              - (bestPu.Northing - bestPv.Northing) * Math.Sin(bestApproachHv);
            double dy = MedianSignedRightOffset(result[bestV].Points, block[bestV].Length, orientedPts, block[bestU].Length, fallbackDy);

            result[bestU] = new OrientedRowSegment(
                block[bestU],
                orientedPts,
                IsReversedFromSource: reverse,
                LateralU: result[bestV].LateralU + dy);
            visited[bestU] = true;
        }

        var list = new List<OrientedRowSegment>(n);
        for (int i = 0; i < n; i++)
            if (result[i] != null) list.Add(result[i]);
        return list;
    }

    private static void FindClosestApproach(
        List<Vec3> polyA,
        List<Vec3> polyB,
        out double bestDistSq,
        out Vec2 bestPa,
        out double bestHa,
        out Vec2 bestPb,
        out double bestHb)
    {
        bestDistSq = double.MaxValue;
        bestPa = new Vec2(polyA[0].Easting, polyA[0].Northing);
        bestPb = new Vec2(polyB[0].Easting, polyB[0].Northing);
        bestHa = SegmentHeading(polyA, 0);
        bestHb = SegmentHeading(polyB, 0);

        // Project sample vertices of B onto A and vertices of A onto B.
        for (int j = 0; j < polyB.Count; j++)
        {
            var pb = polyB[j];
            double hb = VertexTangentHeading(polyB, j);
            ProjectOntoPolyline(polyA, pb.Easting, pb.Northing, out Vec2 pa, out double ha, out double dSq);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestPa = pa;
                bestHa = ha;
                bestPb = new Vec2(pb.Easting, pb.Northing);
                bestHb = hb;
            }
        }

        for (int i = 0; i < polyA.Count; i++)
        {
            var pa = polyA[i];
            double ha = VertexTangentHeading(polyA, i);
            ProjectOntoPolyline(polyB, pa.Easting, pa.Northing, out Vec2 pb, out double hb, out double dSq);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestPa = new Vec2(pa.Easting, pa.Northing);
                bestHa = ha;
                bestPb = pb;
                bestHb = hb;
            }
        }
    }

    private static double MedianSignedRightOffset(
        List<Vec3> refPoly,
        double refLen,
        List<Vec3> targetPoly,
        double targetLen,
        double fallbackDy)
    {
        const int sampleCount = 9;
        Span<double> samples = stackalloc double[sampleCount];
        int count = 0;

        for (int k = 0; k < sampleCount; k++)
        {
            double frac = k / (double)(sampleCount - 1);
            var q = SampleAtFraction(targetPoly, targetLen * frac);
            if (TryProjectInteriorWithHeading(refPoly, refLen, q.Easting, q.Northing, out Vec2 p, out double h))
            {
                samples[count++] = (q.Easting - p.Easting) * Math.Cos(h) - (q.Northing - p.Northing) * Math.Sin(h);
            }
        }

        if (count == 0)
            return fallbackDy;

        var slice = samples[..count];
        slice.Sort();
        return count % 2 == 1
            ? slice[count / 2]
            : 0.5 * (slice[count / 2 - 1] + slice[count / 2]);
    }

    private static bool TryProjectInteriorWithHeading(
        List<Vec3> poly,
        double polyLen,
        double e,
        double n,
        out Vec2 bestPt,
        out double bestHeading)
    {
        bestPt = default;
        bestHeading = 0;
        double bestDistSq = double.MaxValue;
        double bestS = -1;
        bool found = false;
        double cumS = 0;

        for (int i = 0; i < poly.Count - 1; i++)
        {
            var a = poly[i];
            var b = poly[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double segLenSq = dx * dx + dy * dy;
            if (segLenSq < 1e-10) continue;

            double segLen = Math.Sqrt(segLenSq);
            double u = ((e - a.Easting) * dx + (n - a.Northing) * dy) / segLenSq;
            if (i == 0 && u * segLen < -0.5) { cumS += segLen; continue; }
            if (i == poly.Count - 2 && (u - 1.0) * segLen > 0.5) { cumS += segLen; continue; }

            double t = Math.Clamp(u, 0.0, 1.0);
            double px = a.Easting + t * dx;
            double py = a.Northing + t * dy;
            double dSq = (e - px) * (e - px) + (n - py) * (n - py);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestPt = new Vec2(px, py);
                bestHeading = Math.Atan2(dx, dy);
                bestS = cumS + t * segLen;
                found = true;
            }
            cumS += segLen;
        }

        return found && bestS >= -0.5 && bestS <= polyLen + 0.5;
    }

    // ── Step 3: Merge Split Collinear Segments into Ordered CropRowSlots ───────

    private static List<CropRowSlot> BuildOrderedRowSlots(List<OrientedRowSegment> oriented, double nominalSpacing)
    {
        oriented.Sort((a, b) =>
        {
            // Within the same recorded planter pass, mechanical toolbar order is exact when lateral U is close.
            if (a.Entry.SourcePassIndex > 0
                && a.Entry.SourcePassIndex == b.Entry.SourcePassIndex
                && a.Entry.RowIndexInPass != b.Entry.RowIndexInPass
                && Math.Abs(a.LateralU - b.LateralU) < 0.25 * nominalSpacing)
            {
                int keyA = a.IsReversedFromSource ? -a.Entry.RowIndexInPass : a.Entry.RowIndexInPass;
                int keyB = b.IsReversedFromSource ? -b.Entry.RowIndexInPass : b.Entry.RowIndexInPass;
                return keyA.CompareTo(keyB);
            }
            return a.LateralU.CompareTo(b.LateralU);
        });

        double mergeTol = 0.40 * nominalSpacing;
        var slots = new List<CropRowSlot>(oriented.Count);

        for (int i = 0; i < oriented.Count; i++)
        {
            var seg = oriented[i];
            CropRowSlot? targetSlot = null;

            for (int s = slots.Count - 1; s >= 0; s--)
            {
                var candidate = slots[s];
                if (seg.LateralU - candidate.MeanU > mergeTol)
                    break;

                if (Math.Abs(seg.LateralU - candidate.MeanU) <= mergeTol
                    && !HasLongitudinalOverlap(candidate.Segments, seg))
                {
                    targetSlot = candidate;
                    break;
                }
            }

            if (targetSlot == null)
            {
                targetSlot = new CropRowSlot
                {
                    MeanU = seg.LateralU,
                    PrimarySourcePassIndex = seg.Entry.SourcePassIndex,
                };
                targetSlot.Segments.Add(seg);
                slots.Add(targetSlot);
            }
            else
            {
                int count = targetSlot.Segments.Count;
                targetSlot.MeanU = (targetSlot.MeanU * count + seg.LateralU) / (count + 1);
                if (targetSlot.PrimarySourcePassIndex <= 0 && seg.Entry.SourcePassIndex > 0)
                    targetSlot.PrimarySourcePassIndex = seg.Entry.SourcePassIndex;
                targetSlot.Segments.Add(seg);
            }
        }

        slots.Sort((a, b) => a.MeanU.CompareTo(b.MeanU));
        return slots;
    }

    private static bool HasLongitudinalOverlap(List<OrientedRowSegment> existing, OrientedRowSegment candidate)
    {
        for (int i = 0; i < existing.Count; i++)
        {
            var ex = existing[i];
            var shorter = ex.Entry.Length <= candidate.Entry.Length ? ex : candidate;
            var longer = ex.Entry.Length <= candidate.Entry.Length ? candidate : ex;
            var mid = SampleAtFraction(shorter.Points, shorter.Entry.Length * 0.5);
            if (TryProjectInterior(longer.Points, longer.Entry.Length, mid.Easting, mid.Northing, 25.0, out _))
                return true;
        }
        return false;
    }

    // ── Step 4: Guess-Row Seam Detection ───────────────────────────────────────

    private static void DetectGuessRowSeams(
        List<CropRowSlot> slots,
        double nominalSpacing,
        List<GuessRowSeam> output)
    {
        for (int i = 0; i < slots.Count - 1; i++)
        {
            int leftPass = slots[i].PrimarySourcePassIndex;
            int rightPass = slots[i + 1].PrimarySourcePassIndex;
            if (leftPass <= 0 || rightPass <= 0 || leftPass == rightPass)
                continue;

            var pairSlots = new List<CropRowSlot>(2) { slots[i], slots[i + 1] };
            var spine = SelectLongestSegment(pairSlots);
            if (spine == null) continue;

            var spineTable = BuildSpineTable(spine);
            var projectedLeft = ProjectSlotSegments(slots[i], spineTable);
            var projectedRight = ProjectSlotSegments(slots[i + 1], spineTable);

            double minS = Math.Max(MinStartS(projectedLeft), MinStartS(projectedRight));
            double maxS = Math.Min(MaxEndS(projectedLeft), MaxEndS(projectedRight));
            if (maxS - minS < MinPassLengthMeters)
                continue;

            var seamPts = new List<Vec3>();
            double spacingSum = 0;
            double maxDev = 0;
            int count = 0;

            var stations = BuildStations(minS, maxS, null);
            for (int k = 0; k < stations.Count; k++)
            {
                double s = stations[k];
                if (TryEvalProjectedSlot(projectedLeft, s, out Vec3 pl)
                    && TryEvalProjectedSlot(projectedRight, s, out Vec3 pr))
                {
                    double gap = Math.Sqrt((pr.Easting - pl.Easting) * (pr.Easting - pl.Easting)
                                         + (pr.Northing - pl.Northing) * (pr.Northing - pl.Northing));
                    spacingSum += gap;
                    double dev = Math.Abs(gap - nominalSpacing);
                    if (dev > maxDev) maxDev = dev;
                    count++;
                    seamPts.Add(new Vec3(0.5 * (pl.Easting + pr.Easting), 0.5 * (pl.Northing + pr.Northing), 0));
                }
            }

            if (count >= 2)
            {
                var simplified = SureTrackRecorderService.SimplifyDouglasPeucker(seamPts, SimplifyToleranceMeters);
                var vec2Pts = new List<Vec2>(simplified.Count);
                for (int k = 0; k < simplified.Count; k++)
                    vec2Pts.Add(new Vec2(simplified[k].Easting, simplified[k].Northing));

                output.Add(new GuessRowSeam(
                    leftPass,
                    rightPass,
                    vec2Pts,
                    spacingSum / count,
                    maxDev));
            }
        }
    }

    // ── Step 5: Partition Slots into Downstream Swaths ─────────────────────────

    private static List<SwathSlice> PartitionSlotsIntoSwaths(
        List<CropRowSlot> slots,
        int mRows,
        bool avoidGuessRows,
        int phaseShift)
    {
        var slices = new List<SwathSlice>();
        int total = slots.Count;
        if (total == 0) return slices;

        bool hasMultiPassMetadata = false;
        int firstPass = slots[0].PrimarySourcePassIndex;
        for (int i = 1; i < total; i++)
        {
            if (slots[i].PrimarySourcePassIndex > 0 && slots[i].PrimarySourcePassIndex != firstPass)
            {
                hasMultiPassMetadata = true;
                break;
            }
        }

        if (avoidGuessRows && hasMultiPassMetadata)
        {
            int bandStart = 0;
            while (bandStart < total)
            {
                int bandPass = slots[bandStart].PrimarySourcePassIndex;
                int bandEnd = bandStart;
                while (bandEnd + 1 < total && slots[bandEnd + 1].PrimarySourcePassIndex == bandPass)
                    bandEnd++;

                int idx = bandStart;
                while (idx <= bandEnd)
                {
                    int take = Math.Min(mRows, bandEnd - idx + 1);
                    int endIdx = idx + take - 1;
                    slices.Add(new SwathSlice(
                        slots.GetRange(idx, take),
                        idx,
                        endIdx,
                        IsLeftFieldEdge: idx == 0,
                        IsRightFieldEdge: endIdx == total - 1));
                    idx += take;
                }

                bandStart = bandEnd + 1;
            }
            return slices;
        }

        int shift = ((phaseShift % mRows) + mRows) % mRows;
        int cursor = 0;
        if (shift > 0 && shift < total)
        {
            slices.Add(new SwathSlice(
                slots.GetRange(0, shift),
                0,
                shift - 1,
                IsLeftFieldEdge: true,
                IsRightFieldEdge: shift == total));
            cursor = shift;
        }

        while (cursor < total)
        {
            int take = Math.Min(mRows, total - cursor);
            int endIdx = cursor + take - 1;
            slices.Add(new SwathSlice(
                slots.GetRange(cursor, take),
                cursor,
                endIdx,
                IsLeftFieldEdge: cursor == 0,
                IsRightFieldEdge: endIdx == total - 1));
            cursor += take;
        }

        return slices;
    }

    // ── Step 6: Spine-Projected Centerline Synthesis ───────────────────────────

    private static void SynthesizeSwathPasses(
        SwathSlice slice,
        int mRows,
        SureTrackAlignmentMode alignMode,
        RowSet set,
        List<SureTrackPass> output)
    {
        double nominalSpacing = set.Spacing;
        string rowSetName = set.Name;
        var swathSlots = slice.Slots;
        int count = swathSlots.Count;
        if (count == 0) return;

        bool betweenRows = alignMode switch
        {
            SureTrackAlignmentMode.BetweenRows => true,
            SureTrackAlignmentMode.OnRow => false,
            _ => (mRows % 2 == 0),
        };

        double targetPos = ComputeTargetSlotPosition(count, betweenRows, slice.IsLeftFieldEdge, slice.IsRightFieldEdge);

        var spineSeg = SelectLongestSegment(swathSlots);
        if (spineSeg == null) return;

        var spine = BuildSpineTable(spineSeg);
        var projectedSlots = new List<ProjectedSegment>[count];
        var breakStations = new List<double>();
        double globalMinS = double.MaxValue;
        double globalMaxS = double.MinValue;

        for (int j = 0; j < count; j++)
        {
            projectedSlots[j] = ProjectSlotSegments(swathSlots[j], spine);
            for (int segIdx = 0; segIdx < projectedSlots[j].Count; segIdx++)
            {
                var pseg = projectedSlots[j][segIdx];
                if (pseg.StartS < globalMinS) globalMinS = pseg.StartS;
                if (pseg.EndS > globalMaxS) globalMaxS = pseg.EndS;
                breakStations.Add(pseg.StartS);
                breakStations.Add(pseg.EndS);
            }
        }

        if (globalMaxS - globalMinS < MinPassLengthMeters)
            return;

        var stations = BuildStations(globalMinS, globalMaxS, breakStations);
        int stCount = stations.Count;

        // Pass 1 over stations: evaluate primary center wherever inner row(s) are directly present,
        // and record each row's actual measured lateral offset from the centerline for C0-continuous
        // point-row entry/exit continuation.
        var primaryCenters = new Vec3?[stCount];
        var evalCache = new Vec3?[count, stCount];

        // The rows the line is taken from, where they were not recorded: where they would have run, as the rest of their
        // own planted pass says. Taken from the nearest row there was instead, the line ran as the pass beside it.
        int firstCenter = betweenRows
            ? Math.Clamp((int)Math.Floor(targetPos), 0, Math.Max(0, count - 2))
            : Math.Clamp((int)Math.Round(targetPos), 0, count - 1);
        int lastCenter = betweenRows ? Math.Min(firstCenter + 1, count - 1) : firstCenter;
        var asPlanted = new List<ProjectedSegment>[lastCenter - firstCenter + 1];
        for (int j = firstCenter; j <= lastCenter; j++)
            asPlanted[j - firstCenter] = ProjectRowAsPlanted(swathSlots[j], set, spine);

        for (int si = 0; si < stCount; si++)
        {
            double s = stations[si];
            bool anyRow = false;
            for (int j = 0; j < count; j++)
            {
                if (TryEvalProjectedSlot(projectedSlots[j], s, out Vec3 pt))
                {
                    evalCache[j, si] = pt;
                    anyRow = true;
                }
            }
            Vec3? Center(int j) => evalCache[j, si] is { } there ? there
                : anyRow && TryEvalProjectedSlot(asPlanted[j - firstCenter], s, out Vec3 planted) ? planted : null;

            if (!betweenRows)
            {
                if (Center(firstCenter) is { } cp)
                    primaryCenters[si] = cp;
            }
            else if (count >= 2)
            {
                if (Center(firstCenter) is { } lp && Center(lastCenter) is { } rp)
                {
                    double h = AverageHeading(lp.Heading, rp.Heading);
                    primaryCenters[si] = new Vec3(
                        0.5 * (lp.Easting + rp.Easting),
                        0.5 * (lp.Northing + rp.Northing),
                        h);
                }
            }
        }

        // Precompute per-station lateral offset delta[j, si] (positive = row j is right of centerline).
        var delta = new double[count, stCount];
        for (int j = 0; j < count; j++)
        {
            double nominalDelta = (j - targetPos) * nominalSpacing;
            double firstKnown = double.NaN;
            double running = double.NaN;

            for (int si = 0; si < stCount; si++)
            {
                if (primaryCenters[si] is { } pc && evalCache[j, si] is { } rj)
                {
                    double measured = (rj.Easting - pc.Easting) * Math.Cos(pc.Heading)
                                    - (rj.Northing - pc.Northing) * Math.Sin(pc.Heading);
                    running = measured;
                    if (double.IsNaN(firstKnown))
                        firstKnown = measured;
                }
                delta[j, si] = running;
            }

            double fillStart = double.IsNaN(firstKnown) ? nominalDelta : firstKnown;
            for (int si = 0; si < stCount; si++)
            {
                if (double.IsNaN(delta[j, si]))
                    delta[j, si] = fillStart;
                else
                    break;
            }
        }

        bool straddlesGuessRow = CheckStraddlesGuessRow(swathSlots);

        // Pass 2 over stations: emit continuous centerline runs, splitting across unplanted gaps.
        var activeRun = new List<Vec3>(stCount);
        double lastActiveS = double.NaN;

        void FlushRun()
        {
            if (activeRun.Count >= 2 && PolylineLength(activeRun) >= MinPassLengthMeters)
            {
                var simplified = SureTrackRecorderService.SimplifyDouglasPeucker(activeRun, SimplifyToleranceMeters);
                var withHeadings = CurveProcessing.CalculateHeadings(simplified);
                int passIndex = output.Count;
                int passNum = passIndex + 1;
                int startRowNum = slice.StartSlotIndex + 1;
                int endRowNum = slice.EndSlotIndex + 1;
                string trackName = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{rowSetName} Pass {passNum} (R{startRowNum}-{endRowNum})");
                var track = TrackModel.FromRow(trackName, withHeadings);
                output.Add(new SureTrackPass(
                    passIndex,
                    passNum,
                    track,
                    startRowNum,
                    endRowNum,
                    count,
                    straddlesGuessRow));
            }
            activeRun.Clear();
        }

        for (int si = 0; si < stCount; si++)
        {
            double s = stations[si];
            Vec3? centerAtS = primaryCenters[si];

            if (centerAtS == null)
            {
                // Point-row taper or 1-row edge pass: project inward from the active row nearest targetPos.
                int bestJ = -1;
                double bestSlotDist = double.MaxValue;
                for (int j = 0; j < count; j++)
                {
                    if (evalCache[j, si] == null) continue;
                    double dSlot = Math.Abs(j - targetPos);
                    if (dSlot < bestSlotDist)
                    {
                        bestSlotDist = dSlot;
                        bestJ = j;
                    }
                }

                if (bestJ >= 0)
                {
                    var rj = evalCache[bestJ, si]!.Value;
                    double dj = delta[bestJ, si];
                    centerAtS = new Vec3(
                        rj.Easting - dj * Math.Cos(rj.Heading),
                        rj.Northing + dj * Math.Sin(rj.Heading),
                        rj.Heading);
                }
            }

            if (centerAtS is { } pt)
            {
                if (activeRun.Count > 0 && (!double.IsNaN(lastActiveS) && s - lastActiveS > MaxStationGapMeters))
                {
                    FlushRun();
                }

                if (activeRun.Count == 0
                    || DistanceSq(activeRun[^1], pt) >= 1e-6)
                {
                    activeRun.Add(pt);
                }
                lastActiveS = s;
            }
            else if (activeRun.Count > 0)
            {
                FlushRun();
                lastActiveS = double.NaN;
            }
        }

        if (activeRun.Count > 0)
            FlushRun();
    }

    private static double ComputeTargetSlotPosition(int count, bool betweenRows, bool isLeftEdge, bool isRightEdge)
    {
        double rawCenter = (count - 1) / 2.0;
        if (!betweenRows)
            return Math.Clamp(Math.Round(rawCenter, MidpointRounding.AwayFromZero), 0, count - 1);

        // BetweenRows: targetPos must lie on a half-integer (k + 0.5) so even-row headers/booms never split crop rows.
        if (count % 2 == 0)
            return rawCenter;

        if (count >= 3)
        {
            return (isRightEdge && !isLeftEdge) ? rawCenter - 0.5 : rawCenter + 0.5;
        }

        // count == 1 single leftover edge row: shift 0.5 row inward toward field interior.
        return (isRightEdge && !isLeftEdge) ? -0.5 : +0.5;
    }

    private static bool CheckStraddlesGuessRow(List<CropRowSlot> swathSlots)
    {
        int seenPass = 0;
        for (int i = 0; i < swathSlots.Count; i++)
        {
            int p = swathSlots[i].PrimarySourcePassIndex;
            if (p <= 0) continue;
            if (seenPass == 0) seenPass = p;
            else if (seenPass != p) return true;
        }
        return false;
    }

    // ── Spine table & station projection helpers ───────────────────────────────

    private sealed record SpineTable(
        List<Vec3> Points,
        double[] CumS,
        double TotalLength,
        Vec2 StartDir,
        Vec2 EndDir);

    private sealed record ProjectedSegment(
        List<Vec3> Points,
        double[] VertexS,
        double StartS,
        double EndS);

    private static List<Vec3>? SelectLongestSegment(List<CropRowSlot> slots)
    {
        List<Vec3>? best = null;
        double bestLen = -1;
        for (int i = 0; i < slots.Count; i++)
        {
            var segs = slots[i].Segments;
            for (int j = 0; j < segs.Count; j++)
            {
                if (segs[j].Entry.Length > bestLen)
                {
                    bestLen = segs[j].Entry.Length;
                    best = segs[j].Points;
                }
            }
        }
        return best;
    }

    private static SpineTable BuildSpineTable(List<Vec3> pts)
    {
        int n = pts.Count;
        var cum = new double[n];
        double acc = 0;
        for (int i = 1; i < n; i++)
        {
            double dx = pts[i].Easting - pts[i - 1].Easting;
            double dy = pts[i].Northing - pts[i - 1].Northing;
            acc += Math.Sqrt(dx * dx + dy * dy);
            cum[i] = acc;
        }

        double sH = SegmentHeading(pts, 0);
        double eH = SegmentHeading(pts, n - 2);
        return new SpineTable(
            pts,
            cum,
            acc,
            new Vec2(Math.Sin(sH), Math.Cos(sH)),
            new Vec2(Math.Sin(eH), Math.Cos(eH)));
    }

    private static double ProjectPointOntoSpine(SpineTable spine, double e, double n)
    {
        var pts = spine.Points;
        double bestDistSq = double.MaxValue;
        double bestS = 0;

        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-12) continue;

            double segLen = spine.CumS[i + 1] - spine.CumS[i];
            double t = Math.Clamp(((e - a.Easting) * dx + (n - a.Northing) * dy) / lenSq, 0.0, 1.0);
            double px = a.Easting + t * dx;
            double py = a.Northing + t * dy;
            double dSq = (e - px) * (e - px) + (n - py) * (n - py);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestS = spine.CumS[i] + t * segLen;
            }
        }

        // Smooth linear extension before spine start.
        var p0 = pts[0];
        double preAlong = (e - p0.Easting) * spine.StartDir.Easting + (n - p0.Northing) * spine.StartDir.Northing;
        if (preAlong < 0)
        {
            double px = p0.Easting + preAlong * spine.StartDir.Easting;
            double py = p0.Northing + preAlong * spine.StartDir.Northing;
            double dSq = (e - px) * (e - px) + (n - py) * (n - py);
            if (dSq <= bestDistSq + 1e-6)
            {
                bestDistSq = dSq;
                bestS = preAlong;
            }
        }

        // Smooth linear extension past spine end.
        var pEnd = pts[^1];
        double postAlong = (e - pEnd.Easting) * spine.EndDir.Easting + (n - pEnd.Northing) * spine.EndDir.Northing;
        if (postAlong > 0)
        {
            double px = pEnd.Easting + postAlong * spine.EndDir.Easting;
            double py = pEnd.Northing + postAlong * spine.EndDir.Northing;
            double dSq = (e - px) * (e - px) + (n - py) * (n - py);
            if (dSq <= bestDistSq + 1e-6)
            {
                bestS = spine.TotalLength + postAlong;
            }
        }

        return bestS;
    }

    private static List<ProjectedSegment> ProjectSlotSegments(CropRowSlot slot, SpineTable spine)
    {
        var list = new List<ProjectedSegment>(slot.Segments.Count);
        for (int i = 0; i < slot.Segments.Count; i++)
        {
            var pts = slot.Segments[i].Points;
            var vs = new double[pts.Count];
            for (int k = 0; k < pts.Count; k++)
            {
                double s = ProjectPointOntoSpine(spine, pts[k].Easting, pts[k].Northing);
                if (k > 0 && s < vs[k - 1])
                    s = vs[k - 1];
                vs[k] = s;
            }
            if (vs[^1] - vs[0] >= 0.5)
                list.Add(new ProjectedSegment(pts, vs, vs[0], vs[^1]));
        }
        list.Sort((a, b) => a.StartS.CompareTo(b.StartS));
        return list;
    }

    private static double MinStartS(List<ProjectedSegment> segs) =>
        segs.Count == 0 ? double.MaxValue : segs[0].StartS;

    private static double MaxEndS(List<ProjectedSegment> segs)
    {
        double max = double.MinValue;
        for (int i = 0; i < segs.Count; i++)
            if (segs[i].EndS > max) max = segs[i].EndS;
        return max;
    }

    private static List<double> BuildStations(double minS, double maxS, List<double>? extraStations)
    {
        int est = (int)Math.Ceiling((maxS - minS) / SampleStepMeters) + 4 + (extraStations?.Count ?? 0);
        var raw = new List<double>(est) { minS, maxS };
        for (double s = minS + SampleStepMeters; s < maxS - 1e-4; s += SampleStepMeters)
            raw.Add(s);

        if (extraStations != null)
        {
            for (int i = 0; i < extraStations.Count; i++)
            {
                double es = extraStations[i];
                if (es >= minS && es <= maxS)
                {
                    raw.Add(es);
                    // Probe just after/before segment transitions so gaps split crisply.
                    if (es - 0.05 > minS) raw.Add(es - 0.05);
                    if (es + 0.05 < maxS) raw.Add(es + 0.05);
                }
            }
        }

        raw.Sort();
        var dedup = new List<double>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            if (dedup.Count == 0 || raw[i] - dedup[^1] > 1e-3)
                dedup.Add(raw[i]);
        }
        return dedup;
    }

    private static bool TryEvalProjectedSlot(List<ProjectedSegment> segs, double s, out Vec3 result)
    {
        const double eps = 1e-3;
        for (int i = 0; i < segs.Count; i++)
        {
            var seg = segs[i];
            if (s < seg.StartS - eps || s > seg.EndS + eps)
                continue;

            var vs = seg.VertexS;
            var pts = seg.Points;
            if (s <= vs[0])
            {
                result = new Vec3(pts[0].Easting, pts[0].Northing, SegmentHeading(pts, 0));
                return true;
            }
            if (s >= vs[^1])
            {
                result = new Vec3(pts[^1].Easting, pts[^1].Northing, SegmentHeading(pts, pts.Count - 2));
                return true;
            }

            int lo = 0, hi = vs.Length - 2;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (vs[mid] <= s) lo = mid;
                else hi = mid - 1;
            }
            while (lo < vs.Length - 2 && vs[lo + 1] <= vs[lo] + 1e-9)
                lo++;

            double span = vs[lo + 1] - vs[lo];
            double t = span > 1e-9 ? Math.Clamp((s - vs[lo]) / span, 0.0, 1.0) : 0.0;
            var a = pts[lo];
            var b = pts[lo + 1];
            double h = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing);
            result = new Vec3(
                a.Easting + t * (b.Easting - a.Easting),
                a.Northing + t * (b.Northing - a.Northing),
                h);
            return true;
        }

        result = default;
        return false;
    }

    // ── Low-level geometry helpers ─────────────────────────────────────────────

    private static List<Vec3> EnsureHeadings(List<Vec3> pts)
    {
        var filtered = new List<Vec3>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            if (filtered.Count == 0 || DistanceSq(filtered[^1], pts[i]) > 1e-8)
                filtered.Add(pts[i]);
        }
        return filtered.Count >= 2 ? CurveProcessing.CalculateHeadings(filtered) : filtered;
    }

    private static List<Vec3> ReversePolyline(List<Vec3> pts)
    {
        var rev = new List<Vec3>(pts.Count);
        for (int i = pts.Count - 1; i >= 0; i--)
            rev.Add(pts[i]);
        return CurveProcessing.CalculateHeadings(rev);
    }

    private static void ComputeBoundsAndLength(
        List<Vec3> pts,
        out double minE,
        out double maxE,
        out double minN,
        out double maxN,
        out double length)
    {
        minE = maxE = pts[0].Easting;
        minN = maxN = pts[0].Northing;
        length = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            var p = pts[i];
            if (p.Easting < minE) minE = p.Easting;
            if (p.Easting > maxE) maxE = p.Easting;
            if (p.Northing < minN) minN = p.Northing;
            if (p.Northing > maxN) maxN = p.Northing;
            double dx = p.Easting - pts[i - 1].Easting;
            double dy = p.Northing - pts[i - 1].Northing;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
    }

    private static double PolylineLength(List<Vec3> pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            double dx = pts[i].Easting - pts[i - 1].Easting;
            double dy = pts[i].Northing - pts[i - 1].Northing;
            len += Math.Sqrt(dx * dx + dy * dy);
        }
        return len;
    }

    private static Vec2 SampleAtFraction(List<Vec3> pts, double targetS)
    {
        if (targetS <= 0 || pts.Count == 1)
            return new Vec2(pts[0].Easting, pts[0].Northing);

        double acc = 0;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double segLen = Math.Sqrt(dx * dx + dy * dy);
            if (acc + segLen >= targetS && segLen > 1e-9)
            {
                double t = (targetS - acc) / segLen;
                return new Vec2(a.Easting + t * dx, a.Northing + t * dy);
            }
            acc += segLen;
        }
        return new Vec2(pts[^1].Easting, pts[^1].Northing);
    }

    private static void ProjectOntoPolyline(
        List<Vec3> poly,
        double e,
        double n,
        out Vec2 closestPt,
        out double segHeading,
        out double bestDistSq)
    {
        bestDistSq = double.MaxValue;
        closestPt = new Vec2(poly[0].Easting, poly[0].Northing);
        segHeading = SegmentHeading(poly, 0);

        for (int i = 0; i < poly.Count - 1; i++)
        {
            var a = poly[i];
            var b = poly[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-12) continue;

            double t = Math.Clamp(((e - a.Easting) * dx + (n - a.Northing) * dy) / lenSq, 0.0, 1.0);
            double px = a.Easting + t * dx;
            double py = a.Northing + t * dy;
            double dSq = (e - px) * (e - px) + (n - py) * (n - py);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                closestPt = new Vec2(px, py);
                segHeading = Math.Atan2(dx, dy);
            }
        }
    }

    private static double SegmentHeading(List<Vec3> poly, int segIndex)
    {
        int i = Math.Clamp(segIndex, 0, Math.Max(0, poly.Count - 2));
        if (poly.Count < 2) return 0;
        return Math.Atan2(poly[i + 1].Easting - poly[i].Easting, poly[i + 1].Northing - poly[i].Northing);
    }

    private static double VertexTangentHeading(List<Vec3> poly, int vertexIndex) =>
        SegmentHeading(poly, Math.Min(vertexIndex, poly.Count - 2));

    private static double AverageHeading(double h1, double h2) =>
        Math.Atan2(0.5 * (Math.Sin(h1) + Math.Sin(h2)), 0.5 * (Math.Cos(h1) + Math.Cos(h2)));

    private static double DistanceSq(Vec3 a, Vec3 b)
    {
        double dx = a.Easting - b.Easting;
        double dy = a.Northing - b.Northing;
        return dx * dx + dy * dy;
    }
}
