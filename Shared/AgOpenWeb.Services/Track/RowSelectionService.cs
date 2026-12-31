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
        double maxHeadingDiffDegrees,
        double lookAheadMeters = 0)
    {
        if (tracks == null || tracks.Count == 0
            || !double.IsFinite(maxCaptureDistanceMeters) || maxCaptureDistanceMeters <= 0
            || !double.IsFinite(maxHeadingDiffDegrees) || maxHeadingDiffDegrees <= 0
            || !double.IsFinite(lookAheadMeters) || lookAheadMeters < 0)
            return null;

        double maxDistSq = maxCaptureDistanceMeters * maxCaptureDistanceMeters;
        double maxHeadingDiffRad = maxHeadingDiffDegrees * Math.PI / 180.0;
        var look = new Vec2(
            pivot.Easting + lookAheadMeters * Math.Sin(headingRadians),
            pivot.Northing + lookAheadMeters * Math.Cos(headingRadians));
        double reach = maxCaptureDistanceMeters + lookAheadMeters;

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
                if (pivot.Easting < entry.MinE - reach
                    || pivot.Easting > entry.MaxE + reach
                    || pivot.Northing < entry.MinN - reach
                    || pivot.Northing > entry.MaxN + reach)
                    continue;

                if (TryFindClosestSegment(track.Points, look, bestDistSq,
                        out double segDistSq, out double segHeading, out _, out _))
                    Take(track, segDistSq, segHeading);

                // The row the pivot is beside: where the tractor will be from it, following its shape.
                if (lookAheadMeters > 0
                    && TryFindClosestSegment(track.Points, pivot, reach * reach,
                        out _, out double besideHeading, out var nearest, out bool pastEnd)
                    && !pastEnd)
                {
                    double right = (pivot.Easting - nearest.Easting) * Math.Cos(besideHeading)
                        - (pivot.Northing - nearest.Northing) * Math.Sin(besideHeading);
                    double then = right + lookAheadMeters * Math.Sin(headingRadians - besideHeading);
                    if (then * then <= bestDistSq) Take(track, then * then, besideHeading);
                }
            }

            if (bestTrack == null)
                return null;

            return new RowCaptureResult(
                bestTrack,
                Math.Sqrt(bestDistSq),
                bestHeadingDiffRad * 180.0 / Math.PI,
                bestSameWay);

            void Take(TrackModel track, double distSq, double rowHeading)
            {
                double diff = NormalizeAngleDiff(headingRadians, rowHeading);
                bool sameWay = diff <= Math.PI / 2.0;
                double alignedDiff = sameWay ? diff : Math.PI - diff;
                if (alignedDiff > maxHeadingDiffRad)
                    return;

                bestTrack = track;
                bestDistSq = distSq;
                bestHeadingDiffRad = alignedDiff;
                bestSameWay = sameWay;
            }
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
        Vec2 from,
        double maxDistSq,
        out double bestDistSq,
        out double bestSegmentHeading,
        out Vec2 closest,
        out bool pastEnd)
    {
        bestDistSq = maxDistSq;
        bestSegmentHeading = 0;
        closest = default;
        pastEnd = false; // the nearest place is one of the row's ends, and it lies on beyond it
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

            double t = ((from.Easting - a.Easting) * dx + (from.Northing - a.Northing) * dy) / lenSq;
            bool beyond = (i == 0 && t < 0.0) || (i == points.Count - 2 && t > 1.0);
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;

            double cx = a.Easting + t * dx;
            double cy = a.Northing + t * dy;
            double ddx = from.Easting - cx;
            double ddy = from.Northing - cy;
            double distSq = ddx * ddx + ddy * ddy;

            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                bestSegmentHeading = Math.Atan2(dx, dy);
                closest = new Vec2(cx, cy);
                pastEnd = beyond;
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
