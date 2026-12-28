// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;

namespace AgOpenWeb.Services.Extras;

/// <summary>
/// The field's obstacles as the official app reads them, for the GPS cycle while Fork Extras › *Go around, low obstacles
/// and the obstacle tools* is off (<see cref="ForkExtra.Obstacles"/>; fork only). The official app reads the fork's
/// <c>field.geojson</c> by <c>isDriveThrough</c> and <c>isHard</c>: an obstacle chosen as Go around is not driven
/// through, so it gets a U-turn before it, and a low one is hard. Every check of the cycle (the bend round an obstacle,
/// the U-turn's turn lines and clearances, the guards) then works on that, as it does for an obstacle chosen so.
/// <para>The field's own boundary is not changed, so the operator's choices are kept for when the extra is on again:
/// the view is a copy of the boundary whose Go around and low obstacles are copies sharing their outline (the same
/// <see cref="BoundaryPolygon.Points"/>), every other ring the field's own. It is made again only when the field's
/// boundary, its rings or an obstacle's choice, level, outline or circle changes, so between two changes each cycle
/// gets the same objects and nothing is allocated; a field with no such obstacle is given back as it is.</para>
/// Thread: the pipeline's worker owns it: one per <c>GpsPipelineService</c>, called once per cycle with the boundary
/// that cycle took under the pipeline's lock; nothing else reads it.
/// </summary>
public sealed class ObstaclesAsOfficial
{
    // The boundary the view was made from, and what each of its obstacles was then.
    private Boundary? _source;
    private Boundary? _view;
    private BoundaryPolygon? _outer, _headland;
    private bool _active;
    private readonly List<Seen> _seen = new();

    private readonly record struct Seen(BoundaryPolygon Inner, List<BoundaryPoint> Points, long Outline,
        ObstacleAction At, ObstacleLevel Level, ObstacleCircle? Circle);

    /// <summary>
    /// <paramref name="boundary"/> as the official app has it: itself when it has no obstacle chosen as Go around and
    /// none low, else the view (the same object until something in it changes).
    /// </summary>
    public Boundary? For(Boundary? boundary)
    {
        if (boundary == null || !HasAny(boundary)) return boundary;
        if (!Same(boundary)) Make(boundary);
        return _view;
    }

    /// <summary>Whether <paramref name="inner"/> is read otherwise by the official app.</summary>
    private static bool Differs(BoundaryPolygon inner) => inner.AtObstacle == ObstacleAction.GoRound || inner.IsLow;

    private static bool HasAny(Boundary boundary)
    {
        var inners = boundary.InnerBoundaries;
        for (int i = 0; i < inners.Count; i++)
            if (Differs(inners[i])) return true;
        return false;
    }

    private bool Same(Boundary boundary)
    {
        var inners = boundary.InnerBoundaries;
        if (!ReferenceEquals(boundary, _source) || !ReferenceEquals(boundary.OuterBoundary, _outer)
            || !ReferenceEquals(boundary.HeadlandPolygon, _headland) || boundary.IsActive != _active
            || inners.Count != _seen.Count)
            return false;
        for (int i = 0; i < inners.Count; i++)
        {
            var inner = inners[i];
            var seen = _seen[i];
            if (!ReferenceEquals(inner, seen.Inner) || !ReferenceEquals(inner.Points, seen.Points)
                || inner.AtObstacle != seen.At || inner.Level != seen.Level || inner.Circle != seen.Circle
                || inner.OutlineStamp != seen.Outline)
                return false;
        }
        return true;
    }

    private void Make(Boundary boundary)
    {
        var inners = boundary.InnerBoundaries;
        var view = new Boundary
        {
            OuterBoundary = boundary.OuterBoundary,
            HeadlandPolygon = boundary.HeadlandPolygon,
            IsActive = boundary.IsActive,
            ObstaclesNowUTurn = boundary.ObstaclesNowUTurn,
            InnerBoundaries = new List<BoundaryPolygon>(inners.Count),
        };
        _seen.Clear();
        for (int i = 0; i < inners.Count; i++)
        {
            var inner = inners[i];
            _seen.Add(new Seen(inner, inner.Points, inner.OutlineStamp, inner.AtObstacle, inner.Level, inner.Circle));
            view.InnerBoundaries.Add(Differs(inner) ? AsOfficial(inner) : inner);
        }
        _source = boundary;
        _outer = boundary.OuterBoundary;
        _headland = boundary.HeadlandPolygon;
        _active = boundary.IsActive;
        _view = view;
    }

    /// <summary>
    /// The obstacle as official reads it: not driven through is a U-turn obstacle, a low one hard. The outline is the
    /// field's own list (read only here), so the copy's indexes are built from the same corners.
    /// </summary>
    public static BoundaryPolygon AsOfficial(BoundaryPolygon inner) => new()
    {
        Points = inner.Points,
        UnknownProperties = inner.UnknownProperties,
        Circle = inner.Circle,
        AtObstacle = inner.AtObstacle == ObstacleAction.GoRound ? ObstacleAction.Turn : inner.AtObstacle,
        Level = inner.IsLow ? ObstacleLevel.Hard : inner.Level,
    };
}
