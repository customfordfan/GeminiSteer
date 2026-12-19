// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// A single spatially indexed tractor pose sample stored in <see cref="TractorTrackSpatialMemory"/>.
/// </summary>
public readonly record struct TractorTrackSample(
    long SampleId,
    double Easting,
    double Northing,
    double HeadingRad,
    double RollRad,
    double PitchRad,
    double ElevationM,
    double CumulativeDistanceM,
    long TimestampMs,
    int PassIndex)
{
    public double HeadingDeg => HeadingRad * (180.0 / Math.PI);
    public double RollDeg => RollRad * (180.0 / Math.PI);
    public double PitchDeg => PitchRad * (180.0 / Math.PI);
}

/// <summary>
/// Result of querying <see cref="ITractorTrackMemory"/> at an implement or preview coordinate.
/// </summary>
public readonly record struct TrackMemoryQueryResult(
    TractorTrackSample NearestSample,
    double ProjectedEasting,
    double ProjectedNorthing,
    GroundSlope InterpolatedSlope,
    double SpatialDistanceM,
    double TrailDistanceFromTractorM,
    bool IsCurrentPass);

/// <summary>
/// Configuration options for <see cref="TractorTrackSpatialMemory"/>.
/// </summary>
public sealed record TractorTrackMemoryOptions
{
    /// <summary>Minimum distance (m) between consecutive recorded spatial samples (default 0.25 m).</summary>
    public double SampleIntervalM { get; init; } = 0.25;

    /// <summary>Maximum number of samples retained across passes in ring buffer (default 32,768 ~= 8.2 km).</summary>
    public int MaxCapacityPoints { get; init; } = 32_768;

    /// <summary>2D spatial hash grid cell size in meters (default 2.0 m).</summary>
    public double SpatialCellSizeM { get; init; } = 2.0;

    /// <summary>Distance jump (m) that automatically breaks segment continuity into a new pass.</summary>
    public double PassJumpBreakDistanceM { get; init; } = 5.0;
}

/// <summary>
/// Spatial memory recording the tractor's driven track across passes and providing O(1)
/// attitude (roll/pitch/elevation) queries at the exact ground spot occupied by a trailing implement.
/// </summary>
public interface ITractorTrackMemory
{
    int Count { get; }
    int CurrentPassIndex { get; }
    double TotalDistanceM { get; }

    /// <summary>Clears all recorded track history across all passes.</summary>
    void Reset();

    /// <summary>Explicitly starts a new pass segment so interpolation does not bridge across turns or resets.</summary>
    void StartNewPass();

    /// <summary>Records a live tractor ground-level pose if valid and moved at least SampleIntervalM.</summary>
    void RecordPose(
        double easting,
        double northing,
        double headingRad,
        double rollRad,
        double pitchRad,
        double elevationM,
        long timestampMs,
        bool attitudeValid = true);

    /// <summary>
    /// Queries the spatially closest recorded tractor track segment within <paramref name="maxSearchRadiusM"/>
    /// and projects the ground attitude onto <paramref name="queryHeadingRad"/>.
    /// </summary>
    bool TryQueryAt(
        double easting,
        double northing,
        double queryHeadingRad,
        double maxSearchRadiusM,
        out TrackMemoryQueryResult result,
        double? maxTrailDistanceM = null,
        bool currentPassOnly = false);
}

/// <summary>
/// Ring-buffered, 2D spatially hashed tractor track memory supporting multi-pass storage,
/// continuous segment projection, and heading-invariant ground slope transformation.
/// </summary>
public sealed class TractorTrackSpatialMemory : ITractorTrackMemory
{
    private readonly double _sampleIntervalM;
    private readonly double _sampleIntervalSq;
    private readonly int _capacity;
    private readonly double _cellSizeM;
    private readonly double _invCellSizeM;
    private readonly double _passJumpBreakDistanceM;

    private readonly TractorTrackSample[] _ring;
    private readonly long[] _slotCellKeys;
    private readonly Dictionary<long, List<long>> _buckets;
    private readonly Stack<List<long>> _freeBuckets;

    private long _nextSampleId = 1;
    private int _count;
    private int _currentPassIndex;
    private double _lastStoredCumulativeDistM;
    private double _liveCumulativeDistM;
    private TractorTrackSample _lastSample;
    private bool _hasSample;
    private bool _pendingNewPass;

    public TractorTrackSpatialMemory(TractorTrackMemoryOptions? options = null)
    {
        options ??= new TractorTrackMemoryOptions();
        _sampleIntervalM = Math.Max(0.05, options.SampleIntervalM);
        _sampleIntervalSq = _sampleIntervalM * _sampleIntervalM;
        _capacity = Math.Max(16, options.MaxCapacityPoints);
        _cellSizeM = Math.Max(0.5, options.SpatialCellSizeM);
        _invCellSizeM = 1.0 / _cellSizeM;
        _passJumpBreakDistanceM = Math.Max(_sampleIntervalM * 2.0, options.PassJumpBreakDistanceM);

        _ring = new TractorTrackSample[_capacity];
        _slotCellKeys = new long[_capacity];
        int initialBuckets = Math.Min(2048, Math.Max(256, _capacity / 16));
        _buckets = new Dictionary<long, List<long>>(Math.Max(2048, initialBuckets * 2));
        _freeBuckets = new Stack<List<long>>(initialBuckets);
        for (int i = 0; i < initialBuckets; i++)
        {
            _freeBuckets.Push(new List<long>(32));
        }
    }

    public int Count => _count;
    public int CurrentPassIndex => _currentPassIndex;
    public double TotalDistanceM => _liveCumulativeDistM;

    public void Reset()
    {
        foreach (var list in _buckets.Values)
        {
            list.Clear();
            _freeBuckets.Push(list);
        }
        _buckets.Clear();
        _nextSampleId = 1;
        _count = 0;
        _currentPassIndex = 0;
        _lastStoredCumulativeDistM = 0.0;
        _liveCumulativeDistM = 0.0;
        _lastSample = default;
        _hasSample = false;
        _pendingNewPass = false;
    }

    public void StartNewPass()
    {
        if (_hasSample && !_pendingNewPass)
        {
            _currentPassIndex++;
            _pendingNewPass = true;
        }
    }

    public void RecordPose(
        double easting,
        double northing,
        double headingRad,
        double rollRad,
        double pitchRad,
        double elevationM,
        long timestampMs,
        bool attitudeValid = true)
    {
        if (!attitudeValid ||
            !double.IsFinite(easting) ||
            !double.IsFinite(northing) ||
            !double.IsFinite(headingRad) ||
            !double.IsFinite(rollRad) ||
            !double.IsFinite(pitchRad))
        {
            return;
        }

        if (!_hasSample)
        {
            AppendSample(easting, northing, headingRad, rollRad, pitchRad, elevationM, 0.0, timestampMs, _currentPassIndex);
            _hasSample = true;
            _pendingNewPass = false;
            return;
        }

        double de = easting - _lastSample.Easting;
        double dn = northing - _lastSample.Northing;
        double distSq = de * de + dn * dn;
        double dist = Math.Sqrt(distSq);

        // Keep live tractor travel distance accurate even between stored 0.25 m samples
        _liveCumulativeDistM = _lastStoredCumulativeDistM + dist;

        if (!_pendingNewPass && distSq < _sampleIntervalSq)
        {
            return;
        }

        if (!_pendingNewPass && dist > _passJumpBreakDistanceM)
        {
            _currentPassIndex++;
        }

        _lastStoredCumulativeDistM += dist;
        _liveCumulativeDistM = _lastStoredCumulativeDistM;
        AppendSample(
            easting,
            northing,
            headingRad,
            rollRad,
            pitchRad,
            elevationM,
            _lastStoredCumulativeDistM,
            timestampMs,
            _currentPassIndex);
        _pendingNewPass = false;
    }

    public bool TryQueryAt(
        double easting,
        double northing,
        double queryHeadingRad,
        double maxSearchRadiusM,
        out TrackMemoryQueryResult result,
        double? maxTrailDistanceM = null,
        bool currentPassOnly = false)
    {
        result = default;

        if (_count == 0 || maxSearchRadiusM <= 0.0 || !double.IsFinite(easting) || !double.IsFinite(northing))
        {
            return false;
        }

        double maxDistSq = maxSearchRadiusM * maxSearchRadiusM;
        // Pad cell lookup by one sample interval so segments spanning cell boundaries are never missed
        double lookupRadius = maxSearchRadiusM + _sampleIntervalM;
        int minCx = ToCellCoord(easting - lookupRadius);
        int maxCx = ToCellCoord(easting + lookupRadius);
        int minCy = ToCellCoord(northing - lookupRadius);
        int maxCy = ToCellCoord(northing + lookupRadius);

        long oldestId = _nextSampleId - _count;
        double bestDistSq = double.MaxValue;
        double bestTrailDist = double.MaxValue;
        double bestT = 0.0;
        double bestProjE = 0.0;
        double bestProjN = 0.0;
        TractorTrackSample bestS0 = default;
        TractorTrackSample bestS1 = default;
        bool found = false;

        for (int cy = minCy; cy <= maxCy; cy++)
        {
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                if (!_buckets.TryGetValue(PackKey(cx, cy), out var list)) continue;

                for (int i = 0; i < list.Count; i++)
                {
                    long id = list[i];
                    if (id < oldestId) continue;

                    ref readonly var s0 = ref GetSampleRef(id);
                    if (currentPassOnly && s0.PassIndex != _currentPassIndex)
                    {
                        continue;
                    }

                    // Check if s0 connects forward to s1 on the same pass
                    bool hasSegment = false;
                    TractorTrackSample s1 = s0;
                    if (id + 1 < _nextSampleId)
                    {
                        ref readonly var next = ref GetSampleRef(id + 1);
                        if (next.PassIndex == s0.PassIndex)
                        {
                            s1 = next;
                            hasSegment = true;
                        }
                    }

                    double projE, projN, t, matchedCumDist;
                    if (hasSegment)
                    {
                        double segE = s1.Easting - s0.Easting;
                        double segN = s1.Northing - s0.Northing;
                        double segLenSq = segE * segE + segN * segN;
                        t = segLenSq > 1e-9
                            ? Math.Clamp(((easting - s0.Easting) * segE + (northing - s0.Northing) * segN) / segLenSq, 0.0, 1.0)
                            : 0.0;
                        projE = s0.Easting + t * segE;
                        projN = s0.Northing + t * segN;
                        matchedCumDist = s0.CumulativeDistanceM + t * (s1.CumulativeDistanceM - s0.CumulativeDistanceM);
                    }
                    else
                    {
                        t = 0.0;
                        projE = s0.Easting;
                        projN = s0.Northing;
                        matchedCumDist = s0.CumulativeDistanceM;
                    }

                    double trailDist = Math.Max(0.0, _liveCumulativeDistM - matchedCumDist);
                    if (maxTrailDistanceM.HasValue && trailDist > maxTrailDistanceM.Value)
                    {
                        continue;
                    }

                    double de = easting - projE;
                    double dn = northing - projN;
                    double dSq = de * de + dn * dn;
                    if (dSq > maxDistSq)
                    {
                        continue;
                    }

                    // Tie-breaker: if practically identical spatial distance, prefer more recent pass
                    if (dSq + 1e-9 < bestDistSq || (Math.Abs(dSq - bestDistSq) <= 1e-9 && trailDist < bestTrailDist))
                    {
                        bestDistSq = dSq;
                        bestTrailDist = trailDist;
                        bestT = t;
                        bestProjE = projE;
                        bestProjN = projN;
                        bestS0 = s0;
                        bestS1 = s1;
                        found = true;
                    }
                }
            }
        }

        if (!found)
        {
            return false;
        }

        var (ge0, gn0) = GroundSlope.ToWorldGradient(bestS0.HeadingRad, bestS0.RollRad, bestS0.PitchRad);
        double elev;
        double ge, gn;

        if (bestT <= 1e-9)
        {
            elev = bestS0.ElevationM;
            ge = ge0;
            gn = gn0;
        }
        else
        {
            var (ge1, gn1) = GroundSlope.ToWorldGradient(bestS1.HeadingRad, bestS1.RollRad, bestS1.PitchRad);
            elev = bestS0.ElevationM + bestT * (bestS1.ElevationM - bestS0.ElevationM);
            ge = ge0 + bestT * (ge1 - ge0);
            gn = gn0 + bestT * (gn1 - gn0);
        }

        var slopeAtQueryHeading = GroundSlope.FromGradient(elev, ge, gn, queryHeadingRad);
        var nearestSample = bestT < 0.5 ? bestS0 : bestS1;

        result = new TrackMemoryQueryResult(
            nearestSample,
            bestProjE,
            bestProjN,
            slopeAtQueryHeading,
            Math.Sqrt(bestDistSq),
            bestTrailDist,
            bestS0.PassIndex == _currentPassIndex);

        return true;
    }

    private void AppendSample(
        double easting,
        double northing,
        double headingRad,
        double rollRad,
        double pitchRad,
        double elevationM,
        double cumulativeDistM,
        long timestampMs,
        int passIndex)
    {
        long id = _nextSampleId++;
        int slot = (int)((id - 1) % _capacity);

        // Evict overwritten ring slot from spatial bucket
        if (_count == _capacity)
        {
            long evictedId = _ring[slot].SampleId;
            long oldKey = _slotCellKeys[slot];
            if (_buckets.TryGetValue(oldKey, out var oldList) && oldList.Count > 0 && oldList[0] == evictedId)
            {
                oldList.RemoveAt(0);
                if (oldList.Count == 0)
                {
                    _buckets.Remove(oldKey);
                    _freeBuckets.Push(oldList);
                }
            }
        }
        else
        {
            _count++;
        }

        var sample = new TractorTrackSample(
            id,
            easting,
            northing,
            headingRad,
            rollRad,
            pitchRad,
            elevationM,
            cumulativeDistM,
            timestampMs,
            passIndex);

        long cellKey = PackKey(ToCellCoord(easting), ToCellCoord(northing));
        _ring[slot] = sample;
        _slotCellKeys[slot] = cellKey;
        _lastSample = sample;

        if (!_buckets.TryGetValue(cellKey, out var bucket))
        {
            bucket = _freeBuckets.Count > 0 ? _freeBuckets.Pop() : new List<long>(32);
            _buckets[cellKey] = bucket;
        }
        bucket.Add(id);
    }

    private ref readonly TractorTrackSample GetSampleRef(long sampleId) =>
        ref _ring[(int)((sampleId - 1) % _capacity)];

    private int ToCellCoord(double coordM) => (int)Math.Floor(coordM * _invCellSizeM);

    private static long PackKey(int cx, int cy) => ((long)cx << 32) | (uint)cy;
}
