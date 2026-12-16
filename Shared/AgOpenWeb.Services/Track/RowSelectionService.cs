// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Interfaces;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// Nearest finite-row acquisition service (Phase 2 of PR #292 / Issue #954).
///
/// Threading: owned by the host loop (MainViewModel / AutoSteer engage path) and
/// safe for concurrent reads via a lightweight lock around the AABB cache.
/// Zero allocations on the query path when the track list has not changed.
/// </summary>
public sealed class RowSelectionService : IRowSelectionService
{
    private readonly record struct IndexedRow(
        TrackModel Track,
        double MinE,
        double MaxE,
        double MinN,
        double MaxN);

    private readonly object _lock = new();
    private readonly List<IndexedRow> _index = new();
    private IReadOnlyList<TrackModel>? _cachedSource;
    private int _cachedTrackCount = -1;

    public void Invalidate()
    {
        lock (_lock)
        {
            _index.Clear();
            _cachedSource = null;
            _cachedTrackCount = -1;
        }
    }

    public RowCaptureResult? FindNearestRow(
        IReadOnlyList<TrackModel> tracks,
        Vec2 pivot,
        double headingRadians,
        double maxCaptureDistanceMeters,
        double maxHeadingDiffDegrees)
    {
        if (tracks == null || tracks.Count == 0
            || !double.IsFinite(maxCaptureDistanceMeters) || maxCaptureDistanceMeters <= 0
            || !double.IsFinite(maxHeadingDiffDegrees) || maxHeadingDiffDegrees <= 0)
            return null;

        double maxDistSq = maxCaptureDistanceMeters * maxCaptureDistanceMeters;
        double maxHeadingDiffRad = maxHeadingDiffDegrees * Math.PI / 180.0;

        lock (_lock)
        {
            EnsureIndex(tracks);

            TrackModel? bestTrack = null;
            double bestDistSq = maxDistSq;
            double bestHeadingDiffRad = double.MaxValue;
            bool bestSameWay = true;

            for (int i = 0; i < _index.Count; i++)
            {
                var entry = _index[i];
                var track = entry.Track;
                if (!track.IsVisible || !track.IsRow || track.Points.Count < 2)
                    continue;

                // Fast AABB rejection before scanning segments.
                if (pivot.Easting < entry.MinE - maxCaptureDistanceMeters
                    || pivot.Easting > entry.MaxE + maxCaptureDistanceMeters
                    || pivot.Northing < entry.MinN - maxCaptureDistanceMeters
                    || pivot.Northing > entry.MaxN + maxCaptureDistanceMeters)
                    continue;

                if (!TryFindClosestSegment(track.Points, pivot, bestDistSq,
                        out double segDistSq, out double segHeading))
                    continue;

                double diff = NormalizeAngleDiff(headingRadians, segHeading);
                bool sameWay = diff <= Math.PI / 2.0;
                double alignedDiff = sameWay ? diff : Math.PI - diff;
                if (alignedDiff > maxHeadingDiffRad)
                    continue;

                bestTrack = track;
                bestDistSq = segDistSq;
                bestHeadingDiffRad = alignedDiff;
                bestSameWay = sameWay;
            }

            if (bestTrack == null)
                return null;

            return new RowCaptureResult(
                bestTrack,
                Math.Sqrt(bestDistSq),
                bestHeadingDiffRad * 180.0 / Math.PI,
                bestSameWay);
        }
    }

    private void EnsureIndex(IReadOnlyList<TrackModel> tracks)
    {
        if (ReferenceEquals(_cachedSource, tracks) && _cachedTrackCount == tracks.Count)
            return;

        _index.Clear();
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            if (!t.IsRow || t.Points.Count < 2)
                continue;

            double minE = double.MaxValue, maxE = double.MinValue;
            double minN = double.MaxValue, maxN = double.MinValue;
            var pts = t.Points;
            for (int j = 0; j < pts.Count; j++)
            {
                var p = pts[j];
                if (p.Easting < minE) minE = p.Easting;
                if (p.Easting > maxE) maxE = p.Easting;
                if (p.Northing < minN) minN = p.Northing;
                if (p.Northing > maxN) maxN = p.Northing;
            }
            _index.Add(new IndexedRow(t, minE, maxE, minN, maxN));
        }

        _cachedSource = tracks;
        _cachedTrackCount = tracks.Count;
    }

    private static bool TryFindClosestSegment(
        List<Vec3> points,
        Vec2 pivot,
        double maxDistSq,
        out double bestDistSq,
        out double bestSegmentHeading)
    {
        bestDistSq = maxDistSq;
        bestSegmentHeading = 0;
        bool found = false;

        for (int i = 0; i < points.Count - 1; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-10)
                continue;

            double t = ((pivot.Easting - a.Easting) * dx + (pivot.Northing - a.Northing) * dy) / lenSq;
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;

            double cx = a.Easting + t * dx;
            double cy = a.Northing + t * dy;
            double ddx = pivot.Easting - cx;
            double ddy = pivot.Northing - cy;
            double distSq = ddx * ddx + ddy * ddy;

            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                bestSegmentHeading = Math.Atan2(dx, dy);
                found = true;
            }
        }

        return found;
    }

    private static double NormalizeAngleDiff(double a, double b)
    {
        double diff = Math.Abs(a - b) % (Math.PI * 2.0);
        return diff > Math.PI ? (Math.PI * 2.0) - diff : diff;
    }
}
