// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Adapts a recorded route and optional Dubins approach path into a continuous, kink-free
/// <see cref="GuidanceLinePreview"/> with forward travel direction locked for passive implement MPC.
/// </summary>
public sealed class RecordedRoutePreviewAdapter
{
    private const double MinPointSpacingSq = 0.05 * 0.05; // 5 cm GPS hover/jitter filter
    private const double FallbackMinPointSpacingSq = 1e-4; // 1 cm fallback so valid >= 2-point paths never collapse
    private const double SeamTrimCloseDistM = 0.15;
    private const double SeamTrimMaxDistM = 2.0;
    private const double SeamTrimAlongToleranceM = 0.05;

    private RecordedRoutePreviewAdapter(
        GuidanceLinePreview preview,
        int startSegmentIndex,
        bool hasApproach,
        double approachEndStationM,
        double routeStartStationM,
        int stitchedPointCount)
    {
        Preview = preview;
        StartSegmentIndex = startSegmentIndex;
        HasApproach = hasApproach;
        ApproachEndStationM = approachEndStationM;
        RouteStartStationM = routeStartStationM;
        StitchedPointCount = stitchedPointCount;
    }

    public GuidanceLinePreview Preview { get; }
    public int StartSegmentIndex { get; }
    public bool HasApproach { get; }
    public double ApproachEndStationM { get; }
    public double RouteStartStationM { get; }
    public double TotalLengthM => Preview.TotalLengthM;
    public int StitchedPointCount { get; }

    /// <summary>
    /// Attempts to build a continuous preview from an optional Dubins approach and recorded route.
    /// Returns <see langword="null"/> when the route is invalid or has nothing left ahead to steer to.
    /// </summary>
    public static RecordedRoutePreviewAdapter? TryCreate(
        IReadOnlyList<Vec3>? approach,
        IReadOnlyList<Vec3> route,
        int routeStartIndex,
        double preStartTailMeters = 18.0)
    {
        if (route is null || route.Count < 2)
        {
            return null;
        }

        int clampedStart = Math.Clamp(routeStartIndex, 0, route.Count - 1);
        bool hasApproach = approach is { Count: >= 2 };
        if (!hasApproach && clampedStart >= route.Count - 1)
        {
            return null;
        }

        if (hasApproach)
        {
            var stitchedApproach = new List<Vec3>(approach!.Count + (route.Count - clampedStart));
            double approachLenM = AppendDeduplicated(approach, 0, approach.Count - 1, stitchedApproach, MinPointSpacingSq, out _);
            if (stitchedApproach.Count < 2)
            {
                stitchedApproach.Clear();
                approachLenM = AppendDeduplicated(approach, 0, approach.Count - 1, stitchedApproach, FallbackMinPointSpacingSq, out _);
            }

            if (stitchedApproach.Count >= 2)
            {
                var prevPt = stitchedApproach[^2];
                var endPt = stitchedApproach[^1];
                double tanE = endPt.Easting - prevPt.Easting;
                double tanN = endPt.Northing - prevPt.Northing;
                double tanLen = Math.Sqrt(tanE * tanE + tanN * tanN);
                double dirE = tanLen > 1e-6 ? tanE / tanLen : 0.0;
                double dirN = tanLen > 1e-6 ? tanN / tanLen : 1.0;

                int rIdx = clampedStart;
                while (rIdx < route.Count - 1)
                {
                    var rp = route[rIdx];
                    double de = rp.Easting - endPt.Easting;
                    double dn = rp.Northing - endPt.Northing;
                    double dist = Math.Sqrt(de * de + dn * dn);
                    double along = de * dirE + dn * dirN;

                    if (dist < SeamTrimCloseDistM || (dist < SeamTrimMaxDistM && along <= SeamTrimAlongToleranceM))
                    {
                        rIdx++;
                        continue;
                    }

                    break;
                }

                int beforeRouteCount = stitchedApproach.Count;
                AppendDeduplicated(route, rIdx, route.Count - 1, stitchedApproach, MinPointSpacingSq, out _);
                if (stitchedApproach.Count == beforeRouteCount && rIdx < route.Count)
                {
                    AppendDeduplicated(route, rIdx, route.Count - 1, stitchedApproach, FallbackMinPointSpacingSq, out _);
                }

                if (stitchedApproach.Count < 2)
                {
                    return null;
                }

                var approachPreview = GuidanceLinePreview.FromCurve(stitchedApproach, isClosed: false);
                approachPreview.SetTravelDirection(forward: true, lockDirection: true);

                return new RecordedRoutePreviewAdapter(
                    approachPreview,
                    startSegmentIndex: 0,
                    hasApproach: true,
                    approachEndStationM: approachLenM,
                    routeStartStationM: approachLenM,
                    stitchedPointCount: stitchedApproach.Count);
            }
        }

        // No usable approach: include a pre-start curve tail so trailing/TBT working points retain geometry.
        double tailTarget = Math.Max(0.0, preStartTailMeters);
        int tailStartIdx = clampedStart;
        double accumTail = 0.0;
        while (tailStartIdx > 0 && accumTail < tailTarget)
        {
            var a = route[tailStartIdx - 1];
            var b = route[tailStartIdx];
            double de = b.Easting - a.Easting;
            double dn = b.Northing - a.Northing;
            accumTail += Math.Sqrt(de * de + dn * dn);
            tailStartIdx--;
        }

        var stitched = new List<Vec3>(route.Count - tailStartIdx);
        AppendDeduplicatedWithMarker(
            route,
            tailStartIdx,
            route.Count - 1,
            clampedStart,
            stitched,
            MinPointSpacingSq,
            out int startVertexIdx);

        if (stitched.Count < 2)
        {
            stitched.Clear();
            AppendDeduplicatedWithMarker(
                route,
                tailStartIdx,
                route.Count - 1,
                clampedStart,
                stitched,
                FallbackMinPointSpacingSq,
                out startVertexIdx);
        }

        if (stitched.Count < 2)
        {
            return null;
        }

        var preview = GuidanceLinePreview.FromCurve(stitched, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);
        int startSegIdx = Math.Clamp(startVertexIdx, 0, preview.SegmentCount - 1);
        double routeStartStationM = preview.GetSegmentStartStationM(startSegIdx);

        return new RecordedRoutePreviewAdapter(
            preview,
            startSegmentIndex: startSegIdx,
            hasApproach: false,
            approachEndStationM: 0.0,
            routeStartStationM: routeStartStationM,
            stitchedPointCount: stitched.Count);
    }

    private static double AppendDeduplicated(
        IReadOnlyList<Vec3> source,
        int startIdx,
        int endIdx,
        List<Vec3> destination,
        double minSpacingSq,
        out int addedCount)
    {
        addedCount = 0;
        double addedLengthM = 0.0;
        for (int i = startIdx; i <= endIdx; i++)
        {
            var pt = source[i];
            if (destination.Count == 0)
            {
                destination.Add(pt);
                addedCount++;
                continue;
            }

            var prev = destination[^1];
            double de = pt.Easting - prev.Easting;
            double dn = pt.Northing - prev.Northing;
            double distSq = de * de + dn * dn;
            if (distSq >= minSpacingSq)
            {
                destination.Add(pt);
                addedLengthM += Math.Sqrt(distSq);
                addedCount++;
            }
        }

        return addedLengthM;
    }

    private static void AppendDeduplicatedWithMarker(
        IReadOnlyList<Vec3> source,
        int startIdx,
        int endIdx,
        int markerSourceIdx,
        List<Vec3> destination,
        double minSpacingSq,
        out int markerDestIdx)
    {
        markerDestIdx = 0;
        bool markerCaptured = false;

        for (int i = startIdx; i <= endIdx; i++)
        {
            var pt = source[i];
            if (destination.Count == 0)
            {
                destination.Add(pt);
                if (!markerCaptured && i >= markerSourceIdx)
                {
                    markerDestIdx = 0;
                    markerCaptured = true;
                }
                continue;
            }

            var prev = destination[^1];
            double de = pt.Easting - prev.Easting;
            double dn = pt.Northing - prev.Northing;
            if (de * de + dn * dn >= minSpacingSq)
            {
                destination.Add(pt);
                if (!markerCaptured && i >= markerSourceIdx)
                {
                    markerDestIdx = destination.Count - 1;
                    markerCaptured = true;
                }
            }
            else if (!markerCaptured && i >= markerSourceIdx)
            {
                markerDestIdx = destination.Count - 1;
                markerCaptured = true;
            }
        }
    }
}
