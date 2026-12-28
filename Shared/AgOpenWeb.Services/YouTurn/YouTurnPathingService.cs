// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;

using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// Owns the pass / next-track book-keeping for the YouTurn state machine:
/// - choosing the offset to the next pass (normal / skip / snake modes),
/// - building the offset track that represents the next pass,
/// - validating that the next pass fits inside the cultivated area,
/// - building and advancing the pre-computed snake-pattern sequence,
/// - computing skip distances around already-worked passes.
///
/// The service mutates the provided <see cref="YouTurnState"/> and
/// <see cref="GuidanceState"/> but never touches UI services — map updates
/// stay on the ViewModel side.
/// </summary>
public sealed class YouTurnPathingService
{
    private readonly ILogger _logger; // holdable: see YouTurnLog
    private readonly ConfigurationStore _configStore;
    private readonly PolygonIndexCache _headlandIndex = new(); // the cultivated-area test of every offset point
    private readonly PolygonIndexCache _cropIndex = new(); // the operator's headland line, for CropCrossed

    public YouTurnPathingService(ILogger<YouTurnPathingService> logger, ConfigurationStore configStore)
    {
        _logger = YouTurnLog.Holdable(logger);
        _configStore = configStore;
    }

    /// <summary>
    /// Compute the next track offset perpendicular to the current line and stash
    /// it on <see cref="YouTurnState.NextTrack"/> / <see cref="YouTurnState.NextTrackTurnOffset"/>.
    /// </summary>
    public void ComputeNextTrack(
        Models.Track.Track referenceTrack,
        double abHeading,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        bool isSkipWorkedMode,
        Models.Track.Track? selectedTrack,
        Func<int, bool>? isWorked = null)
    {
        if (referenceTrack.Points.Count < 2) return;

        var refPointA = referenceTrack.Points[0];
        var refPointB = referenceTrack.Points[referenceTrack.Points.Count - 1];
        var config = _configStore;

        // Offset direction via XOR of turn direction and travel direction:
        //   turnLeft=true,  sameWay=true  -> negative
        //   turnLeft=true,  sameWay=false -> positive
        //   turnLeft=false, sameWay=true  -> positive
        //   turnLeft=false, sameWay=false -> negative
        int pathsToMove = uTurnSkipRows + 1; // skip=0 moves 1 pass, skip=1 moves 2, etc.
        bool positiveOffset = turn.IsTurnLeft ^ guidance.IsHeadingSameWay;

        // Skip-worked mode: find next unworked path instead of fixed skip.
        if (isSkipWorkedMode && selectedTrack != null)
        {
            pathsToMove = GetNextUnworkedPathSkip(selectedTrack, guidance.HowManyPathsAway, positiveOffset, pathsToMove, isWorked);
        }

        int offsetChange = positiveOffset ? pathsToMove : -pathsToMove;
        int nextPathsAway = guidance.HowManyPathsAway + offsetChange;

        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        // Include the nudge so the cyan next-track line matches the U-turn exit leg and the
        // line the tractor steers after completion exactly (all use PassGeometry.Offset).
        // The next pass is driven the other way, so its tool shift has the other sign (#446).
        double toolShift = PassGeometry.ToolShift(config.Tool.Offset, guidance.IsHeadingSameWay);
        double nextDistAway = PassGeometry.Offset(referenceTrack, nextPathsAway, widthMinusOverlap, guidance.NudgeOffset, -toolShift);
        double currentDistAway = PassGeometry.Offset(referenceTrack, guidance.HowManyPathsAway, widthMinusOverlap, guidance.NudgeOffset, toolShift);

        // Authoritative perpendicular width for the U-turn arc: from the line steered now to the
        // next, the passes apart ± twice the tool offset, signed in the turn direction as
        // AgOpenGPS's turnOffset. A tool offset over half the pass spacing makes it negative:
        // the tractor's next line is on the other side, and the arc goes round that way.
        turn.NextTrackTurnOffset = (nextDistAway - currentDistAway) * (positiveOffset ? 1 : -1);

        Models.Track.Track nextTrack;
        if (referenceTrack.Points.Count == 2)
        {
            double perpAngle = abHeading + Math.PI / 2;
            double offsetEasting = Math.Sin(perpAngle) * nextDistAway;
            double offsetNorthing = Math.Cos(perpAngle) * nextDistAway;

            nextTrack = Models.Track.Track.FromABLine(
                $"Path {nextPathsAway}",
                new Vec3(refPointA.Easting + offsetEasting, refPointA.Northing + offsetNorthing, abHeading),
                new Vec3(refPointB.Easting + offsetEasting, refPointB.Northing + offsetNorthing, abHeading));
        }
        else
        {
            // Offset then EXTEND the ends — same order as the U-turn exit leg
            // (BuildNewOffsetCurveList) and the post-turn active line — so the cyan
            // next-track curve reaches the exit leg's end (no gap) and is the same
            // length as the magenta line that replaces it after the turn completes.
            // ExtendCurveEnds is a no-op on closed loops.
            var offsetPoints = CurveProcessing.ExtendPass(CurveProcessing.CurvePass(referenceTrack.Points, nextDistAway));
            nextTrack = Models.Track.Track.FromCurve($"Path {nextPathsAway}", offsetPoints, referenceTrack.IsClosed);
        }
        nextTrack.IsActive = false;
        turn.NextTrack = nextTrack;
        turn.PlannedNextPath = nextPathsAway; // the turn lands here, whatever the skip is by then (#585)

        _logger.LogDebug("[YouTurn] Turn {Dir}, heading {Way} way",
            turn.IsTurnLeft ? "LEFT" : "RIGHT",
            guidance.IsHeadingSameWay ? "SAME" : "OPPOSITE");
        _logger.LogDebug("[YouTurn] Offset {Sign}: path {Cur} -> {Next} ({Dist:F1}m)",
            positiveOffset ? "positive" : "negative",
            guidance.HowManyPathsAway, nextPathsAway, nextDistAway);
    }

    /// <summary>
    /// True if *any portion* of the next pass line (as determined by the normal turn rule —
    /// turnLeft XOR sameWay — with no skip-worked adjustment) crosses the cultivated area.
    /// </summary>
    /// <remarks>
    /// Fixes #289 F1. The previous implementation tested only the midpoint of the AB segment
    /// offset perpendicular — for non-rectangular fields the AB midpoint is not the center of
    /// every offset pass's usable span, so a midpoint can fall outside the polygon even when
    /// the offset line still crosses the field somewhere along its 2000 m rendered extent.
    /// That false-negative stopped U-turns early, leaving unworked strips on the far side of
    /// non-rectangular fields. New implementation walks the full offset line at fixed spacing
    /// and returns true if any sample lies inside the cultivated area.
    /// </remarks>
    /// <summary>
    /// Check if the next pass line (in either direction) falls inside the cultivated area.
    /// Returns (isInside, positiveDirection) where positiveDirection indicates which
    /// offset direction has cultivated area. With both sides inside, <paramref name="keepPositive"/>
    /// (the way the last turn stepped) wins; without it, the side away from the reference line.
    /// Given the tractor's <paramref name="position"/> and its distance to the headland ahead, a
    /// side only counts when its pass can be landed on from here (<see cref="IsPathLandable"/>).
    /// Without the position, with <paramref name="minInside"/> a side counts only when its pass has
    /// that much inside the area in all (<see cref="InsideLength"/>): the pass along the edge the
    /// operator started beside has a sliver inside (15 m of pass -15 on Olival, J20), which made
    /// both sides count and the tie-break sent the first turn at the edge.
    /// </summary>
    public (bool isInside, bool positiveDirection) WouldNextLineBeInsideBoundary(
        Models.Track.Track currentTrack,
        double abHeading,
        GuidanceWorkingState guidance,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        int uTurnSkipRows,
        bool? keepPositive = null,
        Position? position = null,
        double headlandAhead = 0,
        double minInside = 0)
    {
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid)
            return (true, false);
        if (currentTrack.Points.Count < 2)
            return (true, false);

        var config = _configStore;
        int pathsToMove = uTurnSkipRows + 1;
        int nextPathsAwayNeg = guidance.HowManyPathsAway - pathsToMove;
        int nextPathsAwayPos = guidance.HowManyPathsAway + pathsToMove;

        // With the tractor's position, a pass must also be long enough inside at this end to
        // land a turn on (IsPathLandable); without it, inside anywhere.
        bool Inside(int pathsAway) => minInside > 0
            ? InsideLength(currentTrack, abHeading, pathsAway, boundary, headlandLine, stopAt: minInside) >= minInside
            : CheckOffsetLineInsideCultivated(currentTrack, abHeading, pathsAway, boundary, headlandLine, config);
        bool negInside = position is { } pn
            ? IsPathLandable(currentTrack, abHeading, nextPathsAwayNeg, boundary, headlandLine, pn, guidance.IsHeadingSameWay, headlandAhead, guidance.HowManyPathsAway)
            : Inside(nextPathsAwayNeg);
        bool posInside = position is { } pp
            ? IsPathLandable(currentTrack, abHeading, nextPathsAwayPos, boundary, headlandLine, pp, guidance.IsHeadingSameWay, headlandAhead, guidance.HowManyPathsAway)
            : Inside(nextPathsAwayPos);

        if (negInside && posInside)
        {
            // Both directions work: keep stepping the way the last turn went. The pass number's
            // sign says nothing about which side is worked: started from the field's edge on the
            // negative side, "away from 0" sent every turn back over worked passes (#523). Before
            // the first turn, away from the reference line (on pass 0, negative).
            return (true, keepPositive ?? guidance.HowManyPathsAway > 0);
        }
        if (negInside) return (true, false);
        if (posInside) return (true, true);
        return (false, false);
    }

    /// <summary>
    /// How much of pass <paramref name="pathsAway"/> lies inside the cultivated area, in metres,
    /// over its whole rendered length (a curve: its points' segments; an AB line: 5 m samples),
    /// counted up to <paramref name="stopAt"/>. Any part of a pass counts for whether the pass is
    /// in the field at all (<see cref="IsPathInsideCultivated"/>); this says whether there is a
    /// pass worth driving there, the landing length (<see cref="MinLandingLength"/>) or more.
    /// </summary>
    public double InsideLength(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, double stopAt = double.MaxValue)
    {
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid || track.Points.Count < 2) return stopAt;
        var config = _configStore;
        double distAway = PassGeometry.Offset(track, pathsAway, config.ActualToolWidth - config.Tool.Overlap);
        double length = 0;
        if (track.Points.Count > 2)
        {
            var curve = WalkedPass(track.Points, distAway);
            for (int i = 1; i < curve.Count && length < stopAt; i++)
                if (IsPointInsideCultivatedArea(curve[i].Easting, curve[i].Northing, boundary, headlandLine))
                    length += GeometryMath.Distance(curve[i - 1].Easting, curve[i - 1].Northing, curve[i].Easting, curve[i].Northing);
            return length;
        }
        var a = track.Points[0];
        var b = track.Points[track.Points.Count - 1];
        double dx = b.Easting - a.Easting, dy = b.Northing - a.Northing, len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.01) return 0;
        double nx = dx / len, ny = dy / len, perp = abHeading + Math.PI / 2;
        double midE = (a.Easting + b.Easting) / 2 + Math.Sin(perp) * distAway;
        double midN = (a.Northing + b.Northing) / 2 + Math.Cos(perp) * distAway;
        const double Spacing = 5.0, Extent = 2000.0;
        double total = len + 2 * Extent;
        for (double t = -total / 2; t <= total / 2 && length < stopAt; t += Spacing)
            if (IsPointInsideCultivatedArea(midE + nx * t, midN + ny * t, boundary, headlandLine))
                length += Spacing;
        return length;
    }

    /// <summary>Would pass <paramref name="pathsAway"/> lie inside the cultivated area?
    /// True when there's no usable boundary (nothing to check against).</summary>
    public bool IsPathInsideCultivated(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine)
    {
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid) return true;
        if (track.Points.Count < 2) return true;
        return CheckOffsetLineInsideCultivated(track, abHeading, pathsAway, boundary, headlandLine, _configStore);
    }

    /// <summary>
    /// The least of a pass, inside the cultivated area back from the end the turn is made at,
    /// that a U-turn may land on. A pass counts as inside when any point of it is (an L-shaped
    /// field's arm), but a turn onto a pass with only a few metres inside at THIS end drives out
    /// of the field: the tractor comes off the arc in the headland, where no turn can be made,
    /// and AutoSteer follows the line out through the boundary (an olive grove's 4 m corner
    /// pass; an hourglass field's pass clipping the far lobe's bay, 40 % of the field left; a
    /// pass entered at a corner the next pass leaves 15 m on). Twenty metres is room to settle
    /// on the line and plan the next turn (turns are created from 10 m before the headland).
    /// </summary>
    public const double MinLandingLength = 20.0;

    /// <summary>
    /// Can a U-turn made at the end the tractor is heading for (<paramref name="headlandAhead"/> m
    /// ahead of <paramref name="position"/>) land on pass <paramref name="pathsAway"/>: is it
    /// inside the cultivated area, with at least <see cref="MinLandingLength"/> of it to drive
    /// back on from there, or, given the pass the tractor is on (<paramref name="fromPath"/>), at
    /// least as much as that one has at this end? True when there is no usable boundary.
    /// </summary>
    /// <remarks>
    /// The second rule is for a field entered at a tapering corner: the first passes are short
    /// and each is longer than the last, so the next one has less than 20 m but more than the
    /// tractor is driving now. Twenty metres alone stopped the job at the first pass ("End of
    /// field reached") on an olive grove whose corner pass runs 11 m and the next 19 m. A pass
    /// shorter than both (the sliver at the far side) is still refused.
    /// </remarks>
    public bool IsPathLandable(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        int? fromPath = null)
    {
        if (!IsPathInsideCultivated(track, abHeading, pathsAway, boundary, headlandLine)) return false;
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid) return true;
        if (track.Points.Count < 2) return true;
        // Only whether there is enough: stop counting there (the walk is up to 2 km of
        // point-in-polygon tests, and an end of the field asks again every cycle).
        double landing = LandingLength(track, abHeading, pathsAway, boundary, headlandLine, position, headingSameWay, headlandAhead,
            stopAt: MinLandingLength, fromPath: fromPath);
        if (landing >= MinLandingLength) return true;
        // Widening, not narrowing: the pass driven now has no more at this end than the next.
        double current = fromPath is int from && from != pathsAway
            ? LandingLength(track, abHeading, from, boundary, headlandLine, position, headingSameWay, headlandAhead, stopAt: MinLandingLength)
            : double.MaxValue;
        if (landing > 0 && landing >= current) return true;
        _logger.LogDebug("[NextTrack] nextPath={Next} has only {Len:F1}m inside the field at this end (this pass {Cur:F1}m) - no turn onto it",
            pathsAway, landing, current);
        return false;
    }

    /// <summary>
    /// Metres of pass <paramref name="pathsAway"/> a turn made at the end the tractor is heading
    /// for lands on: from the point of that pass abreast of the end (<paramref name="headlandAhead"/>
    /// m ahead of the tractor), the run of it inside the cultivated area back the way the tractor
    /// came, which is the way it drives after the turn. Inside the headland line; obstacles are
    /// not counted. When that pass ends sooner, its first run back of the end, however far (a
    /// wide turn lands in the headland and drives to it). 0 when there is none. With
    /// <paramref name="stopAt"/> the run is measured no further than that. With
    /// <paramref name="landsAt"/> (where a turn that was built ends, on that pass) the run is
    /// measured from there, not from where a turn is taken to land.
    /// </summary>
    public double LandingLength(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        double stopAt = double.MaxValue, int? fromPath = null, Vec3? landsAt = null)
        => Landing(track, abHeading, pathsAway, boundary, headlandLine, position, headingSameWay, headlandAhead, stopAt, fromPath, landsAt).Length;

    /// <summary>
    /// The landing a turn at this end has on a pass (<see cref="LandingLength"/>), and why its run
    /// ended short of <paramref name="stopAt"/>: <see cref="LandingRun.FenceGap"/> when the pass
    /// leaves the cultivated area there but not the fence and comes back into the area further on
    /// (it runs along the fence nearer than the U-turn distance: J9 and J18 on Olival, the next
    /// pass 1.0 and 0.1 m from the fence 15 and 5 m after the turn), with how near it comes;
    /// null when the pass ends there.
    /// </summary>
    public readonly record struct LandingRun(double Length, double? FenceGap);

    /// <remarks>
    /// Measured from where the turn lands. A U-turn lands abreast of the end. A wide turn (the step
    /// from pass <paramref name="fromPath"/>, the one the tractor is on, more than twice the turn
    /// radius: <see cref="YouTurnCreationService"/>) runs along the turn line and comes into the
    /// next pass where that pass first leaves the turn area going on from abreast of the tractor
    /// (from the headland, after it comes into it), which can be short of the end: a slit in the
    /// fence (a track or ditch drawn into the boundary) cutting across the passes at a slant put
    /// the point of the next pass abreast of the end on its far side; measured from there, the
    /// walk back crossed the slit (0 m), and the turn was refused with the next pass on this side
    /// of it (field job J11 on Couto Ribeira, 2026-11-16, a 42 m step and a 10 m radius; 24 % of
    /// the field left).
    /// <para>
    /// Where a turn lands is taken from its kind before it is built, and the turn built can be
    /// another: a wide turn of no U-turn's shape is replaced by the omega, which lands abreast of
    /// the end. <paramref name="landsAt"/> is where a turn that was built ends: the run is measured
    /// from the point of the pass nearest it, whatever the turn's kind (fork only).
    /// </para>
    /// </remarks>
    public LandingRun Landing(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        double stopAt = double.MaxValue, int? fromPath = null, Vec3? landsAt = null)
    {
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        double distAway = PassGeometry.Offset(track, pathsAway, widthMinusOverlap);
        // The turn's own radius for passes this far apart: sized for a trailed implement, a turn is
        // made at the open radius only where that turn exists for them.
        double turnOffset = fromPath is int from && from != pathsAway
            ? Math.Abs(distAway - PassGeometry.Offset(track, from, widthMinusOverlap))
            : 0;
        bool wideTurn = landsAt == null && turnOffset > 0 && turnOffset > 2.0 * YouTurnCreationService.PlannedTurnRadius(config, turnOffset);
        const double Step = 1.0;
        const double RunBack = 2000.0;
        double runLimit = Math.Min(RunBack, stopAt);
        double ahead = Math.Clamp(double.IsFinite(headlandAhead) ? headlandAhead : 0, 0, 2000);

        if (track.Points.Count > 2)
        {
            var curve = WalkedPass(track.Points, distAway);
            if (curve.Count < 2) return default;
            int near = 0;
            double best = double.MaxValue;
            for (int i = 0; i < curve.Count; i++)
            {
                double de = curve[i].Easting - position.Easting, dn = curve[i].Northing - position.Northing;
                double d = de * de + dn * dn;
                if (d < best) { best = d; near = i; }
            }
            // Does the curve's point order run the way the tractor is heading?
            int i1 = Math.Min(near + 1, curve.Count - 1), i0 = Math.Max(near - 1, 0);
            double tdx = curve[i1].Easting - curve[i0].Easting, tdy = curve[i1].Northing - curve[i0].Northing;
            double travel = headingSameWay ? abHeading : abHeading + Math.PI;
            int fwd = tdx * Math.Sin(travel) + tdy * Math.Cos(travel) >= 0 ? 1 : -1;
            bool InsideAt(int i) => IsPointInsideCultivatedArea(curve[i].Easting, curve[i].Northing, boundary, headlandLine);
            double Dist(int a, int b)
            {
                double de = curve[a].Easting - curve[b].Easting, dn = curve[a].Northing - curve[b].Northing;
                return Math.Sqrt(de * de + dn * dn);
            }
            // The point abreast of the end ahead, or the one nearest where the turn built ends.
            int at = near;
            if (landsAt is { } builtEnd)
            {
                double nearestEnd = double.MaxValue;
                for (int i = 0; i < curve.Count; i++)
                {
                    double de = curve[i].Easting - builtEnd.Easting, dn = curve[i].Northing - builtEnd.Northing;
                    double d = de * de + dn * dn;
                    if (d < nearestEnd) { nearestEnd = d; at = i; }
                }
            }
            else
            {
                for (double walked = 0; at + fwd >= 0 && at + fwd < curve.Count && walked < ahead; at += fwd)
                    walked += Dist(at, at + fwd);
            }
            if (wideTurn)
            {
                // A wide turn lands where the pass first leaves the turn area ahead (remarks); from
                // the headland, after it comes into it.
                int first = near;
                while (first != at && !InsideAt(first)) first += fwd;
                if (first != at)
                {
                    while (first != at && InsideAt(first + fwd)) first += fwd;
                    at = first;
                }
            }
            if (!InsideAt(at))
            {
                // As for an AB line below: outside the fence at first, but not out of the field again.
                bool found = false, inField = false;
                for (double walked = 0; at - fwd >= 0 && at - fwd < curve.Count && walked <= RunBack; at -= fwd)
                {
                    walked += Dist(at, at - fwd);
                    if (InsideAt(at - fwd)) { at -= fwd; found = true; break; }
                    bool inFence = InsideFence(curve[at - fwd].Easting, curve[at - fwd].Northing, boundary);
                    if (inFence) inField = true;
                    else if (inField) return default;
                }
                if (!found) return default;
            }
            double length = 0;
            int stop = at - fwd;
            for (; stop >= 0 && stop < curve.Count && length <= runLimit && InsideAt(stop); stop -= fwd)
                length += Dist(stop, stop + fwd);
            if (length > runLimit || stop < 0 || stop >= curve.Count) return new LandingRun(length, null);
            // Why the run ended: along the fence nearer than the area allows, or the pass's end.
            double nearest = double.MaxValue;
            for (int i = stop; i >= 0 && i < curve.Count; i -= fwd)
            {
                if (InsideAt(i)) return new LandingRun(length, nearest);
                if (!InsideFence(curve[i].Easting, curve[i].Northing, boundary)) break;
                nearest = Math.Min(nearest, FenceDistance(curve[i].Easting, curve[i].Northing, boundary));
            }
            return new LandingRun(length, null);
        }

        var pointA = track.Points[0];
        var pointB = track.Points[track.Points.Count - 1];
        double abDx = pointB.Easting - pointA.Easting, abDy = pointB.Northing - pointA.Northing;
        double abLen = Math.Sqrt(abDx * abDx + abDy * abDy);
        if (abLen < 0.01) return default;
        double abNx = abDx / abLen, abNy = abDy / abLen;
        double perpAngle = abHeading + Math.PI / 2;
        double midE = (pointA.Easting + pointB.Easting) / 2 + Math.Sin(perpAngle) * distAway;
        double midN = (pointA.Northing + pointB.Northing) / 2 + Math.Cos(perpAngle) * distAway;
        // Along the line, + towards B; s is the tractor's way along it.
        double s = headingSameWay ? 1 : -1;
        double t0 = (position.Easting - midE) * abNx + (position.Northing - midN) * abNy;
        bool InsideAtT(double t) => IsPointInsideCultivatedArea(midE + abNx * t, midN + abNy * t, boundary, headlandLine);

        // The point abreast of the end ahead (or of where the turn built ends); when the pass ends
        // sooner, the first inside behind it.
        double tAt = landsAt is { } turnEnd
            ? (turnEnd.Easting - midE) * abNx + (turnEnd.Northing - midN) * abNy
            : t0 + s * ahead;
        double Edge(double tIn, double tOut)
        {
            // The inside point nearest tOut, to a few centimetres.
            for (int k = 0; k < 6; k++)
            {
                double m = (tIn + tOut) / 2;
                if (InsideAtT(m)) tIn = m; else tOut = m;
            }
            return tIn;
        }
        double tFront = tAt;
        if (wideTurn)
        {
            // A wide turn lands where the pass first leaves the turn area ahead (remarks); from
            // the headland, after it comes into it.
            double t = t0;
            while (s * (tAt - t) > Step && !InsideAtT(t)) t += s * Step;
            if (s * (tAt - t) > Step)
            {
                while (s * (tAt - t) > Step && InsideAtT(t + s * Step)) t += s * Step;
                if (s * (tAt - t) > Step) { tFront = Edge(t, t + s * Step); tAt = t; }
            }
        }
        if (!InsideAtT(tAt))
        {
            // Back from the end to the first of the pass in the cultivated area: the turn lands in
            // the headland and the tractor drives there. Outside the fence at first is the angled
            // end of a field; once inside, the pass must not leave the field again on the way
            // (a bay in the fence between, W1 on Baetas: AutoSteer drove out through it).
            bool found = false, inField = false;
            for (double d = Step; d <= RunBack; d += Step)
            {
                double t = tAt - s * d;
                if (InsideAtT(t)) { tAt = t; found = true; break; }
                bool inFence = InsideFence(midE + abNx * t, midN + abNy * t, boundary);
                if (inFence) inField = true;
                else if (inField) return default;
            }
            if (!found) return default;
            tFront = Edge(tAt, tAt + s * Step);
        }
        // The run back from there.
        double back = 0;
        for (double d = Step; d <= runLimit + Step && InsideAtT(tAt - s * d); d += Step) back = d;
        double tBack = Edge(tAt - s * back, tAt - s * (back + Step));
        double run = Math.Abs(tFront - tBack);
        if (back > runLimit) return new LandingRun(run, null);
        // Why the run ended: along the fence nearer than the area allows, or the pass's end.
        double closest = double.MaxValue;
        for (double d = back + Step; d <= RunBack; d += Step)
        {
            double t = tAt - s * d, e = midE + abNx * t, n = midN + abNy * t;
            if (InsideAtT(t)) return new LandingRun(run, closest);
            if (!InsideFence(e, n, boundary)) break;
            closest = Math.Min(closest, FenceDistance(e, n, boundary));
        }
        return new LandingRun(run, null);
    }

    /// <summary>
    /// Why no turn can land on pass <paramref name="pathsAway"/> at this end, in the operator's
    /// words, with what was needed and what was there, as the other refusals say it
    /// (<see cref="YouTurnStateMachine.NoTurnFitsMessage"/>); null when it can (<see cref="IsPathLandable"/>).
    /// The operator drives the pass to its end and takes over there.
    /// </summary>
    public string? NoLandingMessage(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        int? fromPath = null)
    {
        if (IsPathLandable(track, abHeading, pathsAway, boundary, headlandLine, position, headingSameWay, headlandAhead, fromPath))
            return null;
        var run = Landing(track, abHeading, pathsAway, boundary, headlandLine, position, headingSameWay, headlandAhead, MinLandingLength, fromPath);
        return NoLandingMessage(run, _configStore.Guidance.UTurnDistanceFromBoundary);
    }

    /// <summary>The operator's words for a landing too short (<see cref="NoLandingMessage(Models.Track.Track, double, int, Boundary?, IReadOnlyList{Vec3}?, Position, bool, double, int?)"/>).</summary>
    /// <remarks>Along the fence only when the pass comes nearer it than the U-turn distance: a gap
    /// in the area further in (a bay of the headland line) leaves a short piece, said as such.</remarks>
    public static string NoLandingMessage(LandingRun run, double distanceFromBoundary) => run.FenceGap is double gap && gap < distanceFromBoundary
        ? string.Format(CultureInfo.InvariantCulture,
            "No U-turn onto the next pass: {0:0} m in, it runs {1:0.0} m from the boundary, {2:0.0} m needed - take over manually at the end of this pass",
            run.Length, Math.Max(gap, 0), distanceFromBoundary)
        : run.Length < 0.5
            ? "No U-turn onto the next pass: none of it is in the field at this end - take over manually at the end of this pass"
            : string.Format(CultureInfo.InvariantCulture,
                "No U-turn onto the next pass: only {0:0} m of it at this end, {1:0} m needed - take over manually at the end of this pass",
                run.Length, MinLandingLength);

    /// <summary>How far a point is from the outer boundary.</summary>
    private static double FenceDistance(double e, double n, Boundary? boundary)
    {
        if (boundary?.OuterBoundary is not { IsValid: true } outer) return double.MaxValue;
        var pts = outer.Points;
        double best = double.MaxValue;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
            best = Math.Min(best, GeometryMath.PointToSegmentDistance(e, n, pts[j].Easting, pts[j].Northing, pts[i].Easting, pts[i].Northing));
        return best;
    }

    /// <summary>
    /// Metres of headland pass <paramref name="pathsAway"/> crosses from the end the tractor is
    /// heading for (<paramref name="headlandAhead"/> m ahead of <paramref name="position"/>)
    /// before it is inside the cultivated area again, all of it inside the outer boundary: a
    /// corner the headland clips off the pass, a gap across it, not the pass's end. Null when
    /// the pass ends there: it leaves the field before any more of it inside, or there is none
    /// within <see cref="MaxGapAhead"/>. Null too without a usable outer boundary.
    /// <para>
    /// Beside a hard fence the rig must fit all the way across (<paramref name="rigFits"/>,
    /// <see cref="PassEnds.RigFits"/>, asked for each metre walked; fork only): the pass's line
    /// can stay inside the fence where the implement does not, by the tip of a bay. There the
    /// pass ends (<see cref="PassEnds.Find"/> ends it for the same reason), and with the line
    /// alone looked at here, no turn at that end was "a gap to drive on across": AutoSteer was
    /// left on to the tip, where the fence guard took it off (Tapada da Casa, a 3 m no-till
    /// drill, the night of 27 Nov 2026: every job with the drill ended there). The 10 m the pass
    /// must run on in the field past the gap are held to the same test. The stretch before
    /// <paramref name="headlandAhead"/> is not: that is the pass up to its end, which
    /// <see cref="PassEnds.Find"/> already ends where the rig does not fit outside the turn line,
    /// and inside the turn line an implement's end over the fence is the fence guard's.
    /// </para>
    /// <para>
    /// <paramref name="nudge"/> moves the pass as the end of the pass was found with it (the
    /// guidance nudge): a pass nudged towards a tip can no longer fit by it, one nudged away can.
    /// </para>
    /// </summary>
    public double? GapAhead(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        Func<Vec3, Vec3, bool>? rigFits = null, double nudge = 0)
    {
        var outer = boundary?.OuterBoundary;
        if (outer == null || !outer.IsValid) return null;
        if (track.Points.Count < 2) return null;
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        double distAway = PassGeometry.Offset(track, pathsAway, widthMinusOverlap, nudge);
        const double Step = 1.0;
        double ahead = Math.Clamp(double.IsFinite(headlandAhead) ? headlandAhead : 0, 0, 2000);

        if (track.Points.Count > 2)
        {
            var curve = WalkedPass(track.Points, distAway);
            if (curve.Count < 2) return null;
            int near = 0;
            double best = double.MaxValue;
            for (int i = 0; i < curve.Count; i++)
            {
                double de = curve[i].Easting - position.Easting, dn = curve[i].Northing - position.Northing;
                double d = de * de + dn * dn;
                if (d < best) { best = d; near = i; }
            }
            int i1 = Math.Min(near + 1, curve.Count - 1), i0 = Math.Max(near - 1, 0);
            double tdx = curve[i1].Easting - curve[i0].Easting, tdy = curve[i1].Northing - curve[i0].Northing;
            double travel = headingSameWay ? abHeading : abHeading + Math.PI;
            int fwd = tdx * Math.Sin(travel) + tdy * Math.Cos(travel) >= 0 ? 1 : -1;
            double Dist(int a, int b)
            {
                double de = curve[a].Easting - curve[b].Easting, dn = curve[a].Northing - curve[b].Northing;
                return Math.Sqrt(de * de + dn * dn);
            }
            int at = near;
            for (double walked = 0; at + fwd >= 0 && at + fwd < curve.Count && walked < ahead; at += fwd)
                walked += Dist(at, at + fwd);
            // The rest of the run the ray measured short of (it runs along the tractor's heading),
            // then the headland until the pass is inside again, or out of the field.
            bool left = false;
            double gap = 0;
            // Inside again from point j on for at least MinRunAfterGap: the pass goes on in the field there.
            bool RunsOnInsideFrom(int j)
            {
                double run = 0;
                for (int k = j; run < MinRunAfterGap; k += fwd)
                {
                    if (k + fwd < 0 || k + fwd >= curve.Count) return false;
                    var q = curve[k + fwd];
                    if (!outer.IsPointInside(q.Easting, q.Northing) || !IsPointInsideCultivatedArea(q.Easting, q.Northing, boundary, headlandLine))
                        return false;
                    if (rigFits != null && !rigFits(curve[k], q)) return false;
                    run += Dist(k, k + fwd);
                }
                return true;
            }
            for (int i = at; i + fwd >= 0 && i + fwd < curve.Count && gap <= MaxGapAhead; i += fwd)
            {
                var p = curve[i + fwd];
                if (!outer.IsPointInside(p.Easting, p.Northing)) return null;
                if (rigFits != null && !rigFits(curve[i], p)) return null;
                bool inside = IsPointInsideCultivatedArea(p.Easting, p.Northing, boundary, headlandLine);
                if (left && inside && RunsOnInsideFrom(i + fwd)) return gap;
                if (!left && !inside) { left = true; gap = 0; }
                gap += Dist(i, i + fwd);
                if (!left && gap > RunOnLimit) return null;
            }
            return null;
        }

        var pointA = track.Points[0];
        var pointB = track.Points[track.Points.Count - 1];
        double abDx = pointB.Easting - pointA.Easting, abDy = pointB.Northing - pointA.Northing;
        double abLen = Math.Sqrt(abDx * abDx + abDy * abDy);
        if (abLen < 0.01) return null;
        double abNx = abDx / abLen, abNy = abDy / abLen;
        double perpAngle = abHeading + Math.PI / 2;
        double midE = (pointA.Easting + pointB.Easting) / 2 + Math.Sin(perpAngle) * distAway;
        double midN = (pointA.Northing + pointB.Northing) / 2 + Math.Cos(perpAngle) * distAway;
        double s = headingSameWay ? 1 : -1;
        double t0 = (position.Easting - midE) * abNx + (position.Northing - midN) * abNy;
        double tAt = t0 + s * ahead;

        // The rest of the run the ray measured short of (it runs along the tractor's heading, the
        // line can be inside a little further), then the headland until the pass is inside again.
        double crossedAt = double.NaN;
        // Inside again for at least MinRunAfterGap: the pass goes on in the field there.
        bool RunsOnInside(double t)
        {
            var from = new Vec3(midE + abNx * t, midN + abNy * t, 0);
            for (double k = Step; k <= MinRunAfterGap; k += Step)
            {
                double e = midE + abNx * (t + s * k), n = midN + abNy * (t + s * k);
                if (!outer.IsPointInside(e, n) || !IsPointInsideCultivatedArea(e, n, boundary, headlandLine)) return false;
                var to = new Vec3(e, n, 0);
                if (rigFits != null && !rigFits(from, to)) return false;
                from = to;
            }
            return true;
        }
        var before = new Vec3(midE + abNx * tAt, midN + abNy * tAt, 0);
        for (double d = Step; d <= RunOnLimit + MaxGapAhead; d += Step)
        {
            double t = tAt + s * d;
            double e = midE + abNx * t, n = midN + abNy * t;
            if (!outer.IsPointInside(e, n)) return null;
            var here = new Vec3(e, n, 0);
            if (rigFits != null && !rigFits(before, here)) return null;
            before = here;
            bool inside = IsPointInsideCultivatedArea(e, n, boundary, headlandLine);
            if (double.IsNaN(crossedAt))
            {
                if (!inside) crossedAt = d - Step;
                else if (d > RunOnLimit) return null;
            }
            else if (inside && RunsOnInside(t)) return d - crossedAt;
            else if (d - crossedAt > MaxGapAhead) return null;
        }
        return null;
    }

    /// <summary>The longest headland a pass is taken to go on past; further in is its end.</summary>
    public const double MaxGapAhead = 2000.0;
    /// <summary>
    /// How far a pass must run on inside the cultivated area past a gap for the gap to be one it
    /// crosses (as <c>MinPassAfterGap</c> for the headland gap setting). Less is a sliver of the
    /// headland line, not more field: on Tapada da Casa a spike of the line put half a metre of
    /// "field" on the pass 109 m on, and AutoSteer drove on 73 m into the headland with no turn.
    /// </summary>
    public const double MinRunAfterGap = 10.0;
    /// <summary>How far past the ray's headland distance the pass may still be inside before it is not the pass end at all.</summary>
    private const double RunOnLimit = 50.0;

    /// <summary>How far ahead <see cref="PassLeavesFieldAhead"/> walks the pass for the fence.</summary>
    public const double MaxWalkToFence = 300.0;

    /// <summary>
    /// AutoSteer joining a line in the headland is refused when the line runs out of the field
    /// within this many metres: the tractor faces the fence (the case it was made for had the
    /// fence 24 m ahead). Further, the line runs along the headland (a pass in the headland band,
    /// pass 13L on Tapada da Casa, 23 Nov 2026: the fence 155 m ahead), and AutoSteer drives it
    /// up to <see cref="HeadlandPassStopReach"/> before the fence. Fork only.
    /// </summary>
    public const double FaceFieldReach = 50.0;

    /// <summary>
    /// A line joined in the headland that runs out of the field with no crop on it: AutoSteer goes
    /// off with the alarm when the fence is this many metres ahead of the tractor on the line,
    /// so the operator has room to turn by hand. Fork only.
    /// </summary>
    public const double HeadlandPassStopReach = 20.0;

    /// <summary>The step of the walks along a pass ahead of the tractor.</summary>
    private const double WalkStep = 1.0;

    /// <summary>
    /// Does pass <paramref name="pathsAway"/>, walked from <paramref name="position"/> the way the
    /// tractor is heading, leave the outer boundary before it is inside the cultivated area again
    /// for <see cref="MinRunAfterGap"/>? So the tractor, in the headland, is at the end of its pass
    /// heading out, not heading into the field or across a gap with more field past it. False when
    /// the fence is not met within <paramref name="reach"/> (<see cref="MaxWalkToFence"/> unless
    /// given), the pass (a curve) ends first, or there is no usable outer boundary. With
    /// <paramref name="steeredLine"/> (the pass bent round Go around obstacles, the line the
    /// tractor follows) that line is walked instead, from its point nearest the tractor: the
    /// straight pass beside a bend can still be in the crop where the bend has left it. Fork only.
    /// <para>
    /// With <paramref name="rigFits"/> (<see cref="PassEnds.RigFits"/>: a hard fence), a metre of
    /// the walk the rig does not fit along counts as the fence: the line stays inside by the tip
    /// of a bay where the implement does not, and the pass ends there as it does where it leaves
    /// the field (<see cref="GapAhead"/>).
    /// </para>
    /// </summary>
    public bool PassLeavesFieldAhead(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay,
        IReadOnlyList<Vec3>? steeredLine = null, double nudge = 0, double toolShift = 0, double reach = MaxWalkToFence,
        Func<Vec3, Vec3, bool>? rigFits = null)
    {
        var outer = boundary?.OuterBoundary;
        if (outer == null || !outer.IsValid || track.Points.Count < 2) return false;

        double insideRun = 0;
        Vec3? walked = null;
        foreach (var p in PassPointsAhead(track, abHeading, pathsAway, position, headingSameWay, steeredLine, reach,
                     nudge, toolShift))
        {
            if (!outer.IsPointInside(p.Easting, p.Northing)) return true;
            var here = new Vec3(p.Easting, p.Northing, 0);
            if (rigFits != null && walked is { } before && !rigFits(before, here)) return true;
            walked = here;
            if (IsPointInsideCultivatedArea(p.Easting, p.Northing, boundary, headlandLine))
            {
                insideRun += WalkStep;
                if (insideRun >= MinRunAfterGap) return false;
            }
            else insideRun = 0;
        }
        return false;
    }

    /// <summary>How far ahead <see cref="PassComesIntoFieldAhead"/> looks for the field from a tractor outside it.</summary>
    public const double OutsideFenceReach = 30.0;

    /// <summary>
    /// Does pass <paramref name="pathsAway"/>, walked from abreast of <paramref name="position"/>
    /// the way the tractor is heading, come inside the outer boundary within
    /// <paramref name="reach"/> metres? Asked with the tractor outside a hard fence: AutoSteer
    /// steering it into the field from just outside (12 m before the fence, as the farm job
    /// harness starts) is the operator's choice, but one steering it on along a pass that stays
    /// outside is not. <paramref name="steeredLine"/> (a pass bent round Go around obstacles) is
    /// walked instead of the pass when given; <paramref name="nudge"/> and
    /// <paramref name="toolShift"/> move the pass as the line steered is moved. True with no
    /// usable outer boundary or track. Fork only.
    /// </summary>
    public bool PassComesIntoFieldAhead(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, Position position, bool headingSameWay, double reach,
        IReadOnlyList<Vec3>? steeredLine = null, double nudge = 0, double toolShift = 0)
    {
        var outer = boundary?.OuterBoundary;
        if (outer == null || !outer.IsValid || track.Points.Count < 2) return true;
        foreach (var p in PassPointsAhead(track, abHeading, pathsAway, position, headingSameWay, steeredLine, reach, nudge, toolShift))
            if (outer.IsPointInside(p.Easting, p.Northing)) return true;
        return false;
    }

    /// <summary>
    /// The points of pass <paramref name="pathsAway"/> (moved by <paramref name="nudge"/> and the
    /// implement's <paramref name="toolShift"/>, as the line steered is) ahead of
    /// <paramref name="position"/>, a metre apart, from abreast of the tractor, the way it travels,
    /// up to <paramref name="maxWalk"/> m (or <paramref name="steeredLine"/>'s, when given). A curve
    /// is walked a metre at a time too, not from point to point: a curve with long straight
    /// stretches went past <paramref name="maxWalk"/> by up to a stretch, and each point counted as
    /// a metre of it.
    /// </summary>
    private IEnumerable<Vec2> PassPointsAhead(Models.Track.Track track, double abHeading, int pathsAway,
        Position position, bool headingSameWay, IReadOnlyList<Vec3>? steeredLine, double maxWalk,
        double nudge = 0, double toolShift = 0)
    {
        double distAway = PassGeometry.Offset(track, pathsAway, _configStore.ActualToolWidth - _configStore.Tool.Overlap,
            nudge, toolShift);
        const double Step = WalkStep;
        double travel = headingSameWay ? abHeading : abHeading + Math.PI;
        if (steeredLine is { Count: >= 2 })
        {
            foreach (var p in WalkAhead(steeredLine, position, travel, Step, maxWalk))
                yield return p;
            yield break;
        }
        if (track.Points.Count > 2)
        {
            var curve = CurveProcessing.CreateOffsetCurve(track.Points, distAway);
            if (curve.Count < 2) yield break;
            foreach (var p in WalkAhead(curve, position, travel, Step, maxWalk))
                yield return p;
            yield break;
        }
        var a = track.Points[0];
        var b = track.Points[^1];
        double abDx = b.Easting - a.Easting, abDy = b.Northing - a.Northing;
        double abLen = Math.Sqrt(abDx * abDx + abDy * abDy);
        if (abLen < 0.01) yield break;
        double nx = abDx / abLen, ny = abDy / abLen;
        double perp = abHeading + Math.PI / 2;
        double midE = (a.Easting + b.Easting) / 2 + Math.Sin(perp) * distAway;
        double midN = (a.Northing + b.Northing) / 2 + Math.Cos(perp) * distAway;
        double s = headingSameWay ? 1 : -1;
        double t0 = (position.Easting - midE) * nx + (position.Northing - midN) * ny;
        for (double d = Step; d <= maxWalk; d += Step)
            yield return new Vec2(midE + nx * (t0 + s * d), midN + ny * (t0 + s * d));
    }

    /// <summary>
    /// Points of <paramref name="line"/> every <paramref name="step"/> m from its point nearest
    /// <paramref name="position"/>, the way that runs with <paramref name="travel"/> (compass
    /// radians), up to <paramref name="maxWalk"/> m or the line's end.
    /// </summary>
    private static IEnumerable<Vec2> WalkAhead(IReadOnlyList<Vec3> line, Position position, double travel,
        double step, double maxWalk)
    {
        int seg = 0;
        double bestT = 0, best = double.MaxValue;
        for (int i = 0; i < line.Count - 1; i++)
        {
            double ax = line[i].Easting, ay = line[i].Northing;
            double dx = line[i + 1].Easting - ax, dy = line[i + 1].Northing - ay;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-12) continue;
            double t = Math.Clamp(((position.Easting - ax) * dx + (position.Northing - ay) * dy) / len2, 0, 1);
            double ex = ax + dx * t - position.Easting, ey = ay + dy * t - position.Northing;
            double d = ex * ex + ey * ey;
            if (d < best) { best = d; seg = i; bestT = t; }
        }
        double sdx = line[seg + 1].Easting - line[seg].Easting, sdy = line[seg + 1].Northing - line[seg].Northing;
        int dir = sdx * Math.Sin(travel) + sdy * Math.Cos(travel) >= 0 ? 1 : -1;

        // Walk from the nearest point, vertex to vertex, putting out a point every step.
        double curE = line[seg].Easting + sdx * bestT, curN = line[seg].Northing + sdy * bestT;
        int next = dir > 0 ? seg + 1 : seg;
        double walked = 0, carry = 0;
        while (next >= 0 && next < line.Count && walked < maxWalk)
        {
            double ne = line[next].Easting, nn = line[next].Northing;
            double len = Math.Sqrt((ne - curE) * (ne - curE) + (nn - curN) * (nn - curN));
            double along = step - carry;
            while (along <= len && walked < maxWalk)
            {
                double f = along / len;
                walked += step;
                yield return new Vec2(curE + (ne - curE) * f, curN + (nn - curN) * f);
                along += step;
            }
            carry = len - (along - step);
            curE = ne; curN = nn;
            next += dir;
        }
    }

    /// <summary>
    /// Is any of pass <paramref name="pathsAway"/> in the cultivated area between
    /// <paramref name="from"/> and <paramref name="upTo"/> metres ahead of the tractor (abreast of
    /// <paramref name="position"/>, the way it is heading)? A pass that meets the headland line
    /// and comes back into the cultivated area further on (a corner of the headland cut across) has
    /// its end there; not when it leaves the field (outside the fence) on the way: the pass ends
    /// at the headland ahead. Sampled every 2 m.
    /// </summary>
    public bool CultivatedAhead(Models.Track.Track track, double abHeading, int pathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay,
        double from, double upTo = 2000)
    {
        const double Step = 2.0;
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        double distAway = PassGeometry.Offset(track, pathsAway, widthMinusOverlap);
        if (track.Points.Count < 2) return false;

        if (track.Points.Count > 2)
        {
            var curve = WalkedPass(track.Points, distAway);
            if (curve.Count < 2) return false;
            int near = 0;
            double best = double.MaxValue;
            for (int i = 0; i < curve.Count; i++)
            {
                double de = curve[i].Easting - position.Easting, dn = curve[i].Northing - position.Northing;
                double d = de * de + dn * dn;
                if (d < best) { best = d; near = i; }
            }
            int i1 = Math.Min(near + 1, curve.Count - 1), i0 = Math.Max(near - 1, 0);
            double tdx = curve[i1].Easting - curve[i0].Easting, tdy = curve[i1].Northing - curve[i0].Northing;
            double travel = headingSameWay ? abHeading : abHeading + Math.PI;
            int fwd = tdx * Math.Sin(travel) + tdy * Math.Cos(travel) >= 0 ? 1 : -1;
            double walked = 0, lastTested = double.MinValue;
            for (int i = near; i + fwd >= 0 && i + fwd < curve.Count && walked <= upTo; i += fwd)
            {
                double de = curve[i + fwd].Easting - curve[i].Easting, dn = curve[i + fwd].Northing - curve[i].Northing;
                walked += Math.Sqrt(de * de + dn * dn);
                if (walked < from || walked - lastTested < Step) continue;
                lastTested = walked;
                if (OutsideFence(curve[i + fwd].Easting, curve[i + fwd].Northing, boundary)) return false;
                if (IsPointInsideCultivatedArea(curve[i + fwd].Easting, curve[i + fwd].Northing, boundary, headlandLine)) return true;
            }
            return false;
        }

        var pointA = track.Points[0];
        var pointB = track.Points[track.Points.Count - 1];
        double abDx = pointB.Easting - pointA.Easting, abDy = pointB.Northing - pointA.Northing;
        double abLen = Math.Sqrt(abDx * abDx + abDy * abDy);
        if (abLen < 0.01) return false;
        double abNx = abDx / abLen, abNy = abDy / abLen;
        double perpAngle = abHeading + Math.PI / 2;
        double midE = (pointA.Easting + pointB.Easting) / 2 + Math.Sin(perpAngle) * distAway;
        double midN = (pointA.Northing + pointB.Northing) / 2 + Math.Cos(perpAngle) * distAway;
        double s = headingSameWay ? 1 : -1;
        double t0 = (position.Easting - midE) * abNx + (position.Northing - midN) * abNy;
        for (double d = Math.Max(from, 0); d <= upTo; d += Step)
        {
            double t = t0 + s * d;
            if (OutsideFence(midE + abNx * t, midN + abNy * t, boundary)) return false;
            if (IsPointInsideCultivatedArea(midE + abNx * t, midN + abNy * t, boundary, headlandLine)) return true;
        }
        return false;
    }

    // The pass leaves the field here: cultivated ground beyond is not the same pass going on, it
    // can't be driven to (field job J3, pass 8 across a bay in Baetas's fence, 2026-11-15 nightly).
    private static bool OutsideFence(double easting, double northing, Boundary? boundary) =>
        boundary?.OuterBoundary is { IsValid: true } outer && !outer.IsPointInside(easting, northing);

    private static bool InsideFence(double e, double n, Boundary? boundary)
        => boundary?.OuterBoundary is { IsValid: true } outer && outer.IsPointInside(e, n);

    /// <summary>
    /// A curve's pass at <paramref name="distAway"/> for the walks that ask each of its points
    /// whether it is in the cultivated area: with a point every <see cref="WalkStep"/> when the
    /// curve has stretches over twice that. A curve drawn by taps has a point every tenth of the
    /// way between two taps (20 m with taps 200 m apart), and asked at its points only, a pass
    /// with 22 m in the field at this end and one point in them had no landing (0 m), while one
    /// with two points in 21 m of crop had 20 m and one more in the headland.
    /// </summary>
    private static List<Vec3> WalkedPass(IReadOnlyList<Vec3> points, double distAway)
    {
        var curve = CurveProcessing.CreateOffsetCurve(points, distAway);
        for (int i = 1; i < curve.Count; i++)
            if (GeometryMath.DistanceSquared(curve[i - 1], curve[i]) > 4 * WalkStep * WalkStep)
                return CurveProcessing.Densify(curve, WalkStep);
        return curve;
    }

    private bool CheckOffsetLineInsideCultivated(
        Models.Track.Track currentTrack, double abHeading, int nextPathsAway,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine,
        ConfigurationStore config)
    {

        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        double nextDistAway = PassGeometry.Offset(currentTrack, nextPathsAway, widthMinusOverlap);

        // Curves: sample the ACTUAL offset curve, not the straight A→B chord. An irregular
        // boundary curve's chord can sit well off the real line, so the chord test picks the
        // wrong side (the outward one, outside the fence — the "return path outside boundary"
        // bug). Offsetting the real curve points is accurate for either direction.
        if (currentTrack.Points.Count > 2)
        {
            var offsetCurve = WalkedPass(currentTrack.Points, nextDistAway);
            foreach (var p in offsetCurve)
                if (IsPointInsideCultivatedArea(p.Easting, p.Northing, boundary, headlandLine))
                    return true;
            return false;
        }

        var pointA = currentTrack.Points[0];
        var pointB = currentTrack.Points[currentTrack.Points.Count - 1];
        double perpAngle = abHeading + Math.PI / 2;

        // Sample the offset pass line along the AB direction across the full rendered extent
        // (pass lines are drawn 2000 m beyond A and B in each direction). Spacing 5 m gives
        // ~800 samples across a 4 km line — trivial cost, and won't miss a field whose
        // narrowest usable span is > 5 m.
        const double SampleSpacing = 5.0;
        const double LineExtent = 2000.0;
        double abDx = pointB.Easting - pointA.Easting;
        double abDy = pointB.Northing - pointA.Northing;
        double abLen = Math.Sqrt(abDx * abDx + abDy * abDy);
        if (abLen < 0.01) return IsPointInsideCultivatedArea(
            (pointA.Easting + pointB.Easting) / 2 + Math.Sin(perpAngle) * nextDistAway,
            (pointA.Northing + pointB.Northing) / 2 + Math.Cos(perpAngle) * nextDistAway,
            boundary, headlandLine);

        double abNx = abDx / abLen;
        double abNy = abDy / abLen;

        double midEasting = (pointA.Easting + pointB.Easting) / 2 + Math.Sin(perpAngle) * nextDistAway;
        double midNorthing = (pointA.Northing + pointB.Northing) / 2 + Math.Cos(perpAngle) * nextDistAway;

        double totalLength = abLen + 2 * LineExtent;
        int sampleCount = (int)(totalLength / SampleSpacing);
        double startOffset = -(totalLength / 2.0);

        for (int i = 0; i <= sampleCount; i++)
        {
            double t = startOffset + i * SampleSpacing;
            double e = midEasting + abNx * t;
            double n = midNorthing + abNy * t;
            if (IsPointInsideCultivatedArea(e, n, boundary, headlandLine))
            {
                _logger.LogDebug("[NextTrack] nextPath={Next}, sample at t={T:F0}m hit cultivated area",
                    nextPathsAway, t);
                return true;
            }
        }

        _logger.LogDebug("[NextTrack] nextPath={Next}, no sample along {N} samples of offset line hit cultivated area",
            nextPathsAway, sampleCount + 1);
        return false;
    }

    /// <summary>
    /// Build the snake-pattern sequence for the cultivated area, starting on the tractor's
    /// current pass, with <paramref name="step"/> passes from one pass to the next (the rows the
    /// operator skips plus one, at least 2). Stored on the state object.
    /// </summary>
    public void BuildSnakeSequence(
        Models.Track.Track referenceTrack,
        double abHeading,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        int step = 2)
    {
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        if (widthMinusOverlap < 0.5) return;

        // Walk outwards perpendicular to the reference track to find the pass-number range
        // in the cultivated area: a pass counts when it is inside anywhere along its length, as
        // for the normal turn's next pass. Tested at one point abreast of the middle of A and B,
        // the passes of an L-shaped field's arm were left out, and on a curve the chord's
        // middle can be far from the curve.
        bool Inside(int pass) => IsPathInsideCultivated(referenceTrack, abHeading, pass, boundary, headlandLine);

        // Start from the nearest pass inside the area. A line drawn on the fence (All Edges,
        // a boundary edge) has pass 0 half a tool in, inside a headland wider than that: the
        // range used to stop there at once, so the snake planned no turns.
        // Twenty passes either way is far more than any headland; with none inside, the plan is
        // pass 0 alone, as before (planned once, not again on every cycle).
        int seed = 0;
        for (int k = 1; k <= 40 && !Inside(seed); k++)
            seed = (k % 2 == 1) ? (k + 1) / 2 : -(k / 2);
        if (!Inside(seed)) seed = 0;

        int minPath = seed, maxPath = seed;
        while (maxPath - seed < 200 && Inside(maxPath + 1)) maxPath++;
        while (seed - minPath < 200 && Inside(minPath - 1)) minPath--;

        // Started on the current pass: the tractor may start anywhere in the field. A pass outside
        // the order (its middle is outside the cultivated area) is put in front of it, so the plan
        // still starts from the pass the tractor is on and goes on to the first one; otherwise the
        // plan would be made again on every cycle. The step is the operator's: the order was the
        // fixed snake (one pass in two), so the row count did nothing in this mode and changing it
        // planned the same turn again (a tester's field, 25 Nov 2026).
        step = Math.Max(2, step);
        // After a turn the U-turn arrow sent to the other side, the way that turn went (fork only).
        int way = turn.SnakeOrderWay;
        turn.SnakeOrderWay = 0;
        turn.SnakeSequence = AgOpenWeb.Services.Track.SwathOrderingService.SkipAndFillFrom(
            minPath, maxPath, guidance.HowManyPathsAway, step, way);
        turn.SnakeIndex = 0;

        _logger.LogDebug("[YouTurn] Built snake sequence (every {Step} passes, from path {Cur}{Way}): [{Seq}]",
            step, guidance.HowManyPathsAway, way > 0 ? ", higher passes first as the arrow's turn went"
                : way < 0 ? ", lower passes first as the arrow's turn went" : "",
            string.Join(", ", turn.SnakeSequence));
    }

    /// <summary>
    /// True when the snake sequence was planned for the pass the tractor is on. False before the
    /// first turn, and after the operator moved to another pass midway or a swapped turn left
    /// the order: the sequence is then planned again from this pass.
    /// </summary>
    public static bool IsSnakeOnPass(YouTurnWorkingState turn, int pass) =>
        turn.SnakeSequence is { } seq && turn.SnakeIndex >= 0 && turn.SnakeIndex < seq.Count
        && seq[turn.SnakeIndex] == pass;

    /// <summary>
    /// The next pass of the snake sequence that isn't worked yet, or null when every pass left
    /// in it is worked (the field is done). Worked passes are passed over, never turned onto.
    /// </summary>
    public int? GetNextSnakePath(YouTurnWorkingState turn, Func<int, bool> isWorked)
    {
        if (turn.SnakeSequence is not { } seq) return null;
        for (int i = Math.Max(turn.SnakeIndex + 1, 0); i < seq.Count; i++)
            if (!isWorked(seq[i])) return seq[i];
        return null;
    }

    /// <summary>
    /// Move the snake sequence cursor to <paramref name="pass"/>, the pass a turn just landed on,
    /// when it is the one <see cref="GetNextSnakePath"/> planned (the passes before it in the
    /// sequence are worked). Any other pass, such as one a swapped turn went to, drops the
    /// sequence, and the next turn plans it again from there.
    /// </summary>
    public void AdvanceSnakeSequence(YouTurnWorkingState turn, int pass, Func<int, bool> isWorked)
    {
        if (turn.SnakeSequence is not { } seq) return;
        for (int i = Math.Max(turn.SnakeIndex + 1, 0); i < seq.Count; i++)
        {
            if (seq[i] == pass)
            {
                turn.SnakeIndex = i;
                _logger.LogDebug("[YouTurn] Snake advanced to index {Idx}: path {Path}", i, pass);
                return;
            }
            if (!isWorked(seq[i])) break;
        }
        _logger.LogDebug("[YouTurn] Path {Path} is off the snake sequence - planning it again at the next turn", pass);
        turn.SnakeSequence = null;
        turn.SnakeIndex = -1;
    }

    /// <summary>
    /// Is pass <paramref name="pass"/> worked? With the job's map, when it covers at least half of
    /// the pass inside the cultivated area: a pass worked before the field was reopened, or while
    /// guidance was on another pass, counts, and a U-turn painted across the end of a pass leaves
    /// it unworked. With no map, when sections were on while the tractor was on it
    /// (<see cref="Models.Track.Track.WorkedPaths"/>). With a map that mark is not asked: it is set
    /// by a section on anywhere along the pass, so a pass split by a bay into a short piece and the
    /// main one counted worked once its short piece was done, and the main piece was never turned
    /// onto (official #815, the job harness on Baetas: "End of field reached" with 53 % of the
    /// field undone). Fork only.
    /// </summary>
    public bool IsPassWorked(
        Models.Track.Track track,
        int pass,
        double nudgeOffset,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        Func<double, double, bool>? isPointCovered)
    {
        if (isPointCovered == null || track.Points.Count < 2) return track.IsPathWorked(pass);
        var (inside, covered) = PassCover(track, pass, nudgeOffset, boundary, headlandLine, isPointCovered);
        return inside > 0 && covered * 2 >= inside;
    }

    /// <summary>
    /// Has pass <paramref name="pass"/> crop still to work: it is not worked
    /// (<see cref="IsPassWorked"/>) and has crop at all. A pass with nothing inside the cultivated
    /// area is not worked either, and has nothing to do. With no map, a pass without its mark.
    /// Fork only.
    /// </summary>
    public bool HasCropLeft(
        Models.Track.Track track,
        int pass,
        double nudgeOffset,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        Func<double, double, bool>? isPointCovered)
    {
        if (isPointCovered == null || track.Points.Count < 2) return !track.IsPathWorked(pass);
        var (inside, covered) = PassCover(track, pass, nudgeOffset, boundary, headlandLine, isPointCovered);
        return inside > 0 && covered * 2 < inside;
    }

    // The samples of a pass inside the cultivated area, and how many of them the job's map covers.
    private (int Inside, int Covered) PassCover(
        Models.Track.Track track,
        int pass,
        double nudgeOffset,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        Func<double, double, bool> isPointCovered)
    {
        double widthMinusOverlap = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        double distAway = PassGeometry.Offset(track, pass, widthMinusOverlap, nudgeOffset);
        var area = CultivatedPolygon(boundary, headlandLine);
        int inside = 0, covered = 0;

        if (track.Points.Count > 2)
        {
            // The pass every 5 m or more. The curve is taken to 5 m before it is offset (the offset
            // compares every point with every other one), and each sample costs a point-in-polygon
            // test after a test against the area's bounding box, so the area's edge is taken to
            // 5 m as well: a curve or a headland line has a point every metre or so.
            const double CurveSampleSpacing = 5.0;
            const double SpacingSq = CurveSampleSpacing * CurveSampleSpacing;
            var reference = new List<Vec3>();
            foreach (var p in track.Points)
                if (reference.Count == 0 || GeometryMath.DistanceSquared(reference[^1], p) >= SpacingSq)
                    reference.Add(p);
            if (reference.Count < 2) reference = track.Points;

            double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
            if (area != null)
            {
                var coarse = new List<Vec2>();
                foreach (var p in area)
                {
                    minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
                    minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
                    if (coarse.Count == 0 || GeometryMath.DistanceSquared(coarse[^1], p) >= SpacingSq)
                        coarse.Add(p);
                }
                if (coarse.Count >= 3) area = coarse;
            }
            // Every point of the offset curve is tested: the area's strip index, built once here.
            var areaIndex = area != null ? PolygonSlabIndex.Build(area) : null;

            foreach (var p in CurveProcessing.CreateOffsetCurve(reference, distAway))
            {
                if (area != null
                    && (p.Easting < minE || p.Easting > maxE || p.Northing < minN || p.Northing > maxN
                        || !(areaIndex?.Contains(p.Easting, p.Northing) ?? false)))
                    continue;
                inside++;
                if (isPointCovered(p.Easting, p.Northing)) covered++;
            }
        }
        else
        {
            if (area == null) return default;
            var a = track.Points[0];
            var b = track.Points[1];
            double dx = b.Easting - a.Easting, dy = b.Northing - a.Northing;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.01) return default;
            double ux = dx / len, uy = dy / len;
            // Right of A→B is (uy, -ux): the side PassGeometry counts positive.
            double offE = a.Easting + uy * distAway, offN = a.Northing - ux * distAway;

            // Where the pass line crosses the area's edge, as distances along A→B: it is inside
            // between the 1st and 2nd crossing, the 3rd and 4th, and so on (the even-odd rule
            // of the point-in-polygon test). One pass over the edge instead of a point test per
            // sample; a sample is then only a coverage lookup.
            var crossings = new List<double>();
            for (int i = 0, j = area.Count - 1; i < area.Count; j = i++)
            {
                var p = area[j];
                var q = area[i];
                double sp = (p.Easting - offE) * uy - (p.Northing - offN) * ux; // side of the line
                double sq = (q.Easting - offE) * uy - (q.Northing - offN) * ux;
                if ((sp > 0) == (sq > 0)) continue;
                double tp = (p.Easting - offE) * ux + (p.Northing - offN) * uy;
                double tq = (q.Easting - offE) * ux + (q.Northing - offN) * uy;
                crossings.Add(tp + (tq - tp) * sp / (sp - sq));
            }
            crossings.Sort();

            // The pass line every 2 m inside the area.
            const double SampleSpacing = 2.0;
            for (int k = 0; k + 1 < crossings.Count; k += 2)
                for (double t = crossings[k] + SampleSpacing / 2; t < crossings[k + 1]; t += SampleSpacing)
                {
                    inside++;
                    if (isPointCovered(offE + ux * t, offN + uy * t)) covered++;
                }
        }

        return (inside, covered);
    }

    /// <summary>
    /// The stretch of a pass next to the end a turn lands on it at that <see cref="IsPassOpenAtThisEnd"/>
    /// looks at, m: as much as a turn needs to land (<see cref="MinLandingLength"/>).
    /// </summary>
    public const double OpenEndStretch = MinLandingLength;

    /// <summary>
    /// Is pass <paramref name="pathsAway"/>, worked on the whole (<see cref="IsPassWorked"/>), still
    /// to do at the end the tractor is heading for (<paramref name="headlandAhead"/> m ahead of
    /// <paramref name="position"/>)? It is when less than half of its first
    /// <see cref="OpenEndStretch"/> inside the cultivated area back from that end is covered on the
    /// job's map. A pass worked from the other end and left short of this one counted as worked,
    /// so the snake turned past it: on Tapada da Casa 27R was 71 % covered with its last 100 m at
    /// the north-east end left, and the turn from 29R at that end found no pass to go to. Sections
    /// that went off a metre or two early at the headland leave far less than half. False with no
    /// map. Fork only.
    /// </summary>
    public bool IsPassOpenAtThisEnd(Models.Track.Track track, double abHeading, int pathsAway, double nudgeOffset,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        Func<double, double, bool>? isPointCovered)
    {
        if (isPointCovered == null || track.Points.Count < 2) return false;
        var stretch = EndStretch(track, abHeading, pathsAway, nudgeOffset, boundary, headlandLine, position, headingSameWay, headlandAhead);
        return stretch.Count > 0 && CoveredCount(stretch, isPointCovered) * 2 < stretch.Count;
    }

    /// <summary>
    /// The longest piece of a pass <see cref="IsPieceDoneAtThisEnd"/> walks, m.
    /// </summary>
    private const double MaxPieceLength = 2000.0;

    /// <summary>
    /// Is pass <paramref name="pathsAway"/>, still to do on the whole (<see cref="IsPassWorked"/>),
    /// done at the end the tractor is heading for? It is when the piece of it a turn here lands on,
    /// from that end back the way the tractor came until the pass leaves the cultivated area, is at
    /// least half covered on the job's map: a bay or a headland band cuts the pass, and its piece on
    /// this side of it is worked. A turn onto it here would drive that piece again and stop at the
    /// band; the rest is done from the far end. A pass with no band across it is one piece, so the
    /// whole pass is judged, as <see cref="IsPassWorked"/> does. False with no map, or with no piece
    /// found near this end. Fork only (official #815).
    /// </summary>
    public bool IsPieceDoneAtThisEnd(Models.Track.Track track, double abHeading, int pathsAway, double nudgeOffset,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        Func<double, double, bool>? isPointCovered)
    {
        if (isPointCovered == null || track.Points.Count < 2) return false;
        var piece = EndStretch(track, abHeading, pathsAway, nudgeOffset, boundary, headlandLine, position, headingSameWay,
            headlandAhead, MaxPieceLength, step: 2.0);
        return piece.Count > 0 && CoveredCount(piece, isPointCovered) * 2 >= piece.Count;
    }

    private static int CoveredCount(List<Vec2> points, Func<double, double, bool> isPointCovered)
    {
        int covered = 0;
        foreach (var p in points)
            if (isPointCovered(p.Easting, p.Northing)) covered++;
        return covered;
    }

    /// <summary>
    /// The least unworked crop a turn onto a pass left to do at its end must drive over, m: less, and
    /// the turn lands short of what is left (<see cref="TurnReachesUnworkedGround"/>).
    /// </summary>
    public const double MinNewGround = 5.0;

    /// <summary>
    /// Does a turn onto a pass left to do at its end (<see cref="IsPassOpenAtThisEnd"/>) get there:
    /// at least <see cref="MinNewGround"/> of unworked crop, inside the cultivated area, along the
    /// turn's last <see cref="OpenEndStretch"/> (the exit leg, on the pass) and as much again on along
    /// its last heading. A turn lands abreast of where it leaves the tractor's pass; where the pass's
    /// own end lies beyond that (a slanting headland, a turn seated back from the fence or an
    /// obstacle) the end is out of its reach. True with no map, or with no crop to judge. Fork only.
    /// </summary>
    public bool TurnReachesUnworkedGround(IReadOnlyList<Vec3> turnPath, Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine, Func<double, double, bool>? isPointCovered) =>
        UnworkedGroundReached(turnPath, boundary, headlandLine, isPointCovered) >= MinNewGround;

    /// <summary>
    /// The unworked crop, m, that <see cref="TurnReachesUnworkedGround"/> finds along the turn's last
    /// <see cref="OpenEndStretch"/> and as much again on along its last heading; infinite with no
    /// map, or with no crop to judge. Fork only.
    /// </summary>
    public double UnworkedGroundReached(IReadOnlyList<Vec3> turnPath, Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine, Func<double, double, bool>? isPointCovered) =>
        UnworkedPointsReached(turnPath, boundary, headlandLine, isPointCovered) is { } points
            ? points.Count * GroundStep : double.PositiveInfinity;

    /// <summary>The spacing of the points <see cref="UnworkedPointsReached"/> looks at, m.</summary>
    public const double GroundStep = 1.0;

    /// <summary>
    /// Where the unworked crop is that <see cref="UnworkedGroundReached"/> counts: a point every
    /// <see cref="GroundStep"/> along the turn's last <see cref="OpenEndStretch"/> and as much again on
    /// along its last heading, those in the cultivated area and not covered. Null with no map, or with
    /// no crop to judge. Kept with a landing, so the next landing there can tell whether that same
    /// ground was worked since (YouTurnStateMachine.TurnRepeatsLanding). Fork only.
    /// </summary>
    public List<Vec2>? UnworkedPointsReached(IReadOnlyList<Vec3> turnPath, Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine, Func<double, double, bool>? isPointCovered)
    {
        const double Step = GroundStep;
        if (isPointCovered == null || turnPath.Count < 2) return null;
        var samples = new List<Vec2>();
        // Back along the path from its end.
        double walked = 0;
        for (int i = turnPath.Count - 1; i > 0 && walked < OpenEndStretch; i--)
        {
            var a = turnPath[i];
            var b = turnPath[i - 1];
            double d = GeometryMath.Distance(a, b);
            for (double t = 0; t < d && walked + t < OpenEndStretch; t += Step)
            {
                double f = d > 1e-9 ? t / d : 0;
                samples.Add(new Vec2(a.Easting + (b.Easting - a.Easting) * f, a.Northing + (b.Northing - a.Northing) * f));
            }
            walked += d;
        }
        // On past its end, the way it ends.
        var last = turnPath[^1];
        int k = turnPath.Count - 2;
        while (k > 0 && GeometryMath.Distance(turnPath[k], last) < 0.5) k--;
        double de = last.Easting - turnPath[k].Easting, dn = last.Northing - turnPath[k].Northing;
        double len = Math.Sqrt(de * de + dn * dn);
        if (len > 1e-6)
            for (double s = Step; s <= OpenEndStretch; s += Step)
                samples.Add(new Vec2(last.Easting + de / len * s, last.Northing + dn / len * s));

        int inside = 0;
        var unworked = new List<Vec2>();
        foreach (var p in samples)
        {
            if (!IsPointInsideCultivatedArea(p.Easting, p.Northing, boundary, headlandLine)) continue;
            inside++;
            if (!isPointCovered(p.Easting, p.Northing)) unworked.Add(p);
        }
        return inside == 0 ? null : unworked;
    }

    /// <summary>
    /// The crop a turn drives to: a point every <see cref="GroundStep"/> along
    /// <paramref name="pass"/> (the pass the turn ends on, as it is steered after the turn, its
    /// run-on past each end with it: <see cref="YouTurnCreationService.LastDestinationPass"/>) from
    /// where <paramref name="turnPath"/> ends, on the way it ends, as far as the tractor drives the
    /// pass before its next turn: until the pass leaves the fence, meets a U-turn obstacle's turn
    /// line (<see cref="TurnObstacleCuts"/>) or runs into a Go around obstacle it does not bend
    /// round (no room on that pass: turned at, at the turn line a U-turn obstacle has, so the crop
    /// between that line and the obstacle is left out and counted in
    /// <see cref="PieceCover.Setback"/>). How many of those points are in the cultivated area, and
    /// how many of them are covered on the job's map; the same for the end of the piece the turn
    /// lands at: its first <see cref="OpenEndStretch"/> of crop, as far as the pass stays in the
    /// crop, as <see cref="EndStretch"/>. The snake's end tests (<see cref="IsPieceDoneAtThisEnd"/>)
    /// judge a pass from its end at the headland and cut it at the obstacles chosen as U-turn only,
    /// so a piece of crop between the headland and a long Go around obstacle with no room to go
    /// round (a ditch across the passes) was judged with the rest of the pass beyond the ditch
    /// (YouTurnStateMachine.TurnLandsOnWorkedPiece). All 0 when the turn does not end on the pass.
    /// Fork only.
    /// </summary>
    public PieceCover PieceAheadOfTurn(IReadOnlyList<Vec3> turnPath, IReadOnlyList<Vec3> pass,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Func<double, double, bool> isPointCovered)
    {
        if (turnPath.Count < 2 || pass.Count < 2) return default;
        var last = turnPath[^1];
        int k = turnPath.Count - 2;
        while (k > 0 && GeometryMath.Distance(turnPath[k], last) < 0.5) k--;
        double he = last.Easting - turnPath[k].Easting, hn = last.Northing - turnPath[k].Northing;

        // Where the turn ends on the pass: the nearest point of its line.
        int seg = 0;
        double best = double.MaxValue, e = 0, n = 0;
        for (int i = 1; i < pass.Count; i++)
        {
            double ae = pass[i - 1].Easting, an = pass[i - 1].Northing;
            double de = pass[i].Easting - ae, dn = pass[i].Northing - an;
            double len2 = de * de + dn * dn;
            double t = len2 > 1e-12 ? Math.Clamp(((last.Easting - ae) * de + (last.Northing - an) * dn) / len2, 0, 1) : 0;
            double pe = ae + de * t, pn = an + dn * t;
            double d = (pe - last.Easting) * (pe - last.Easting) + (pn - last.Northing) * (pn - last.Northing);
            if (d < best) { best = d; seg = i; e = pe; n = pn; }
        }
        if (best > OffPassAtTurnEnd * OffPassAtTurnEnd) return default;
        double se = pass[seg].Easting - pass[seg - 1].Easting, sn = pass[seg].Northing - pass[seg - 1].Northing;
        int dir = se * he + sn * hn >= 0 ? 1 : -1;
        int next = dir > 0 ? seg : seg - 1; // the point of the pass ahead

        var cuts = TurnObstacleCuts(boundary);
        var inners = boundary?.InnerBoundaries;
        // The obstacle not driven through that the line is in: the line as steered bends round a
        // Go around obstacle it has room to go round, so in one it has none.
        BoundaryPolygon? blocked = null;
        // In an obstacle: 1 one the pass does not go on through, 2 one driven through.
        int InObstacle(double pe, double pn)
        {
            if (InTurnObstacleCut(pe, pn, cuts)) return 1;
            if (inners == null) return 0;
            foreach (var inner in inners)
                if (inner.IsValid && inner.IsPointInside(pe, pn))
                {
                    if (inner.AtObstacle == ObstacleAction.DriveThrough) return 2;
                    blocked = inner;
                    return 1;
                }
            return 0;
        }

        // The crop points of the piece in the order driven; AtLanding: in the end of the piece the
        // turn lands at.
        var points = new List<(double E, double N, bool Covered, bool AtLanding)>();
        const int EndPoints = (int)(OpenEndStretch / GroundStep);
        bool landingOpen = true;
        bool done = false;
        for (double walked = 0; walked <= MaxPieceLength && !done; walked += GroundStep)
        {
            if (OutsideFence(e, n, boundary)) break;
            int obstacle = InObstacle(e, n);
            if (obstacle == 1) break;
            if (obstacle == 0)
            {
                if (IsPointInsideCultivatedArea(e, n, boundary, headlandLine))
                {
                    points.Add((e, n, isPointCovered(e, n), landingOpen));
                    if (points.Count >= EndPoints) landingOpen = false;
                }
                else if (points.Count > 0) landingOpen = false; // the pass left the crop: the end of the piece stops here
            }
            // A step on along the pass.
            double left = GroundStep;
            while (left > 0)
            {
                if (next < 0 || next >= pass.Count) { done = true; break; }
                double de = pass[next].Easting - e, dn = pass[next].Northing - n;
                double d = Math.Sqrt(de * de + dn * dn);
                if (d > left)
                {
                    e += de / d * left;
                    n += dn / d * left;
                    left = 0;
                }
                else
                {
                    e = pass[next].Easting;
                    n = pass[next].Northing;
                    left -= d;
                    next += dir;
                }
            }
        }

        // Turned at before the obstacle, where a U-turn obstacle's turn line is: the crop from
        // there to the obstacle is not driven.
        int setback = 0;
        if (blocked != null)
        {
            double grow = Math.Max(0, _configStore.Guidance.UTurnDistanceFromBoundary)
                + (blocked.IsHardForImplement(_configStore.Tool.MayPassOverLowObstacles) ? YouTurnCreationService.HardReach(_configStore) : 0);
            var cut = new List<(BoundaryPolygon, double, double, double, double, double)> { CutOf(blocked, grow) };
            while (points.Count > 0 && InTurnObstacleCut(points[^1].E, points[^1].N, cut))
            {
                points.RemoveAt(points.Count - 1);
                setback++;
            }
        }

        int covered = 0, endCrop = 0, endCovered = 0;
        foreach (var point in points)
        {
            if (point.Covered) covered++;
            if (!point.AtLanding) continue;
            endCrop++;
            if (point.Covered) endCovered++;
        }
        return new PieceCover(points.Count, covered, endCrop, endCovered, setback);
    }

    /// <summary>
    /// The crop of the piece of a pass a turn drives to (<see cref="PieceAheadOfTurn"/>), a point a
    /// metre: all of it and how much of it is covered, the same for its first
    /// <see cref="OpenEndStretch"/> from where the turn lands, and the crop left out before an
    /// obstacle the pass is turned at (<paramref name="Setback"/>).
    /// </summary>
    public readonly record struct PieceCover(int Crop, int Covered, int EndCrop, int EndCovered, int Setback = 0)
    {
        /// <summary>
        /// Worked as a pass is (<see cref="IsPassWorked"/>): at least half of its crop covered. A piece
        /// with no crop but what lies before the obstacle the pass is turned at has nothing to work.
        /// </summary>
        public bool IsWorked => Crop + Setback > 0 && Covered * 2 >= Crop;

        /// <summary>Left to do where the turn lands, as <see cref="IsPassOpenAtThisEnd"/>: less than half of that stretch covered.</summary>
        public bool IsOpenAtLanding => EndCrop > 0 && EndCovered * 2 < EndCrop;
    }

    /// <summary>A turn's last point further than this from a pass does not end on it, m (<see cref="PieceAheadOfTurn"/>).</summary>
    private const double OffPassAtTurnEnd = 2.0;

    /// <summary>
    /// The most of the crop of the passes between the two it joins that a snake turn at the field's
    /// edge may drive over, m (<see cref="CropCrossed"/>). Fork only.
    /// </summary>
    public const double MaxCropCrossed = 10.0;

    /// <summary>
    /// Metres of <paramref name="turnPath"/> over the crop of the passes between the two it joins
    /// (<paramref name="fromPass"/> and <paramref name="toPass"/>): points every metre inside the
    /// operator's headland line (<paramref name="cropLine"/>), between the two passes and more than a
    /// pass from both. A turn keeps to the headland band, where the crop's passes end; its legs on
    /// the two passes and a loop out past them do not count, and two passes apart nothing does. 0
    /// with no headland line. The omega, one shape square to the passes touching the turn line at
    /// one point, runs into the crop where the turn line bends away beside it: out of a pocket under
    /// a spike of the fence, onto a pass far over, it crossed 40-57 m of worked crop beyond the
    /// spike's tip (the beta robot on a tester's field, simulator). Fork only.
    /// </summary>
    public double CropCrossed(IReadOnlyList<Vec3> turnPath, Models.Track.Track track, int fromPass, int toPass,
        double nudgeOffset, IReadOnlyList<Vec3>? cropLine)
    {
        const double Step = 1.0;
        if (cropLine is not { Count: >= 3 } || turnPath.Count < 2 || track.Points.Count < 2) return 0;
        double w = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        if (w <= 0) return 0;
        double uFrom = PassGeometry.Offset(track, fromPass, w, nudgeOffset);
        double uTo = PassGeometry.Offset(track, toPass, w, nudgeOffset);
        double apart = Math.Abs(uTo - uFrom);
        if (apart <= 2 * w) return 0;
        var crop = _cropIndex.For(cropLine);
        if (crop == null) return 0;

        // The point's distance from each of the two passes.
        Func<double, double, (double From, double To)> distances;
        if (track.Points.Count > 2)
        {
            var from = CurveProcessing.CreateOffsetCurveWithInfo(track.Points, uFrom, track.IsClosed).Points;
            var to = CurveProcessing.CreateOffsetCurveWithInfo(track.Points, uTo, track.IsClosed).Points;
            if (from.Count < 2 || to.Count < 2) return 0;
            distances = (e, n) => (DistanceToLine(from, e, n), DistanceToLine(to, e, n));
        }
        else
        {
            var a = track.Points[0];
            var b = track.Points[^1];
            double dx = b.Easting - a.Easting, dy = b.Northing - a.Northing, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.01) return 0;
            double rx = dy / len, ry = -dx / len; // right of A to B, the way PassGeometry counts
            distances = (e, n) =>
            {
                double u = (e - a.Easting) * rx + (n - a.Northing) * ry;
                return (Math.Abs(u - uFrom), Math.Abs(u - uTo));
            };
        }

        double crossed = 0;
        for (int i = 1; i < turnPath.Count; i++)
        {
            var p = turnPath[i - 1];
            var q = turnPath[i];
            double d = GeometryMath.Distance(p, q);
            for (double t = 0; t < d; t += Step)
            {
                double f = t / d;
                double e = p.Easting + (q.Easting - p.Easting) * f, n = p.Northing + (q.Northing - p.Northing) * f;
                var (dFrom, dTo) = distances(e, n);
                if (Math.Min(dFrom, dTo) <= w || dFrom + dTo > apart + w / 2) continue;
                if (crop.Contains(e, n)) crossed += Math.Min(Step, d - t);
            }
        }
        return crossed;
    }

    private static double DistanceToLine(IReadOnlyList<Vec3> line, double e, double n)
    {
        double best = double.MaxValue;
        for (int i = 1; i < line.Count; i++)
            best = Math.Min(best, GeometryMath.PointToSegmentDistance(e, n,
                line[i - 1].Easting, line[i - 1].Northing, line[i].Easting, line[i].Northing));
        return best;
    }

    /// <summary>
    /// Points every <paramref name="step"/> m along the first <paramref name="length"/> m
    /// (<see cref="OpenEndStretch"/> unless given) of pass <paramref name="pathsAway"/> inside the
    /// cultivated area back from the end the tractor is heading for: from where the pass leaves the
    /// area at that end (found from the point abreast of the end, forward to the edge when that
    /// point is inside, back to the area when it is past the pass's end, as
    /// <see cref="LandingLength"/>), back the way the tractor came, as far as the pass stays inside.
    /// A U-turn obstacle cuts the pass as the headland line does (<see cref="TurnObstacleCuts"/>): the
    /// pass is turned at it, so the piece on each side of it is worked from its own end.
    /// </summary>
    private List<Vec2> EndStretch(Models.Track.Track track, double abHeading, int pathsAway, double nudgeOffset,
        Boundary? boundary, IReadOnlyList<Vec3>? headlandLine, Position position, bool headingSameWay, double headlandAhead,
        double length = OpenEndStretch, double step = 1.0)
    {
        double Step = step;
        const double Search = 300.0;
        var points = new List<Vec2>();
        if (headlandLine is not { Count: >= 3 } && boundary?.OuterBoundary is not { IsValid: true }) return points;
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        double distAway = PassGeometry.Offset(track, pathsAway, widthMinusOverlap, nudgeOffset);
        double ahead = Math.Clamp(double.IsFinite(headlandAhead) ? headlandAhead : 0, 0, 2000);
        var cuts = TurnObstacleCuts(boundary);
        bool Inside(double e, double n) => IsPointInsideCultivatedArea(e, n, boundary, headlandLine) && !InTurnObstacleCut(e, n, cuts);

        if (track.Points.Count > 2)
        {
            var curve = CurveProcessing.CreateOffsetCurve(track.Points, distAway);
            if (curve.Count < 2) return points;
            // The walk below goes from point to point: a curve with long bare stretches (drawn with
            // a few taps, 10 points to a stretch whatever its length) gets a point every step, or
            // its end was looked for, and its cover sampled, only where it happens to have points.
            for (int i = 1; i < curve.Count; i++)
            {
                double de = curve[i].Easting - curve[i - 1].Easting, dn = curve[i].Northing - curve[i - 1].Northing;
                if (de * de + dn * dn <= 4 * Step * Step) continue;
                curve = CurveProcessing.Densify(curve, Step);
                break;
            }
            int near = 0;
            double best = double.MaxValue;
            for (int i = 0; i < curve.Count; i++)
            {
                double de = curve[i].Easting - position.Easting, dn = curve[i].Northing - position.Northing;
                double d = de * de + dn * dn;
                if (d < best) { best = d; near = i; }
            }
            int i1 = Math.Min(near + 1, curve.Count - 1), i0 = Math.Max(near - 1, 0);
            double tdx = curve[i1].Easting - curve[i0].Easting, tdy = curve[i1].Northing - curve[i0].Northing;
            double travel = headingSameWay ? abHeading : abHeading + Math.PI;
            int fwd = tdx * Math.Sin(travel) + tdy * Math.Cos(travel) >= 0 ? 1 : -1;
            bool InsideAt(int i) => Inside(curve[i].Easting, curve[i].Northing);
            bool InRange(int i) => i >= 0 && i < curve.Count;
            double Dist(int a, int b)
            {
                double de = curve[a].Easting - curve[b].Easting, dn = curve[a].Northing - curve[b].Northing;
                return Math.Sqrt(de * de + dn * dn);
            }
            int at = near;
            for (double walked = 0; InRange(at + fwd) && walked < ahead; at += fwd)
                walked += Dist(at, at + fwd);
            if (InsideAt(at))
            {
                for (double walked = 0; InRange(at + fwd) && walked < Search && InsideAt(at + fwd); at += fwd)
                    walked += Dist(at, at + fwd);
            }
            else
            {
                bool found = false;
                for (double walked = 0; InRange(at - fwd) && walked <= Search; at -= fwd)
                {
                    walked += Dist(at, at - fwd);
                    if (InsideAt(at - fwd)) { at -= fwd; found = true; break; }
                }
                if (!found) return points;
            }
            double sinceLast = Step;
            for (double back = 0; InRange(at) && back <= length && InsideAt(at); at -= fwd)
            {
                if (sinceLast >= Step) { points.Add(new Vec2(curve[at].Easting, curve[at].Northing)); sinceLast = 0; }
                if (!InRange(at - fwd)) break;
                double d = Dist(at, at - fwd);
                back += d;
                sinceLast += d;
            }
            return points;
        }

        var pointA = track.Points[0];
        var pointB = track.Points[track.Points.Count - 1];
        double abDx = pointB.Easting - pointA.Easting, abDy = pointB.Northing - pointA.Northing;
        double abLen = Math.Sqrt(abDx * abDx + abDy * abDy);
        if (abLen < 0.01) return points;
        double abNx = abDx / abLen, abNy = abDy / abLen;
        double perpAngle = abHeading + Math.PI / 2;
        double midE = (pointA.Easting + pointB.Easting) / 2 + Math.Sin(perpAngle) * distAway;
        double midN = (pointA.Northing + pointB.Northing) / 2 + Math.Cos(perpAngle) * distAway;
        double s = headingSameWay ? 1 : -1;
        double t0 = (position.Easting - midE) * abNx + (position.Northing - midN) * abNy;
        bool InsideAtT(double t) => Inside(midE + abNx * t, midN + abNy * t);

        double tAt = t0 + s * ahead;
        if (InsideAtT(tAt))
        {
            for (double d = Step; d <= Search && InsideAtT(tAt + s * Step); d += Step) tAt += s * Step;
        }
        else
        {
            bool found = false;
            for (double d = Step; d <= Search; d += Step)
                if (InsideAtT(tAt - s * d)) { tAt -= s * d; found = true; break; }
            if (!found) return points;
        }
        for (double d = Step / 2; d <= length; d += Step)
        {
            double t = tAt - s * d;
            if (!InsideAtT(t)) break;
            points.Add(new Vec2(midE + abNx * t, midN + abNy * t));
        }
        return points;
    }

    /// <summary>
    /// The U-turn obstacles (<see cref="ObstacleAction.Turn"/>), each with how far out from it a pass
    /// is turned (its turn line: the distance from boundary, and the implement's reach for one hard for the implement,
    /// as <see cref="YouTurnCreationService"/> builds it). A pass is cut there as at the headland line,
    /// so the snake's tests of the end of a pass judge the piece on this side of the obstacle. Judged
    /// through the obstacle, a pass whose piece between an obstacle and the headland was worked still
    /// looked to do at the obstacle, and the snake turned round and round six such pieces for the rest
    /// of the job (the beta robot on a tester's field, simulator: 13R-19R between two hard obstacles
    /// and the headland, about 150 turns painting nothing). Fork only.
    /// </summary>
    private List<(BoundaryPolygon Poly, double Grow, double MinE, double MinN, double MaxE, double MaxN)> TurnObstacleCuts(
        Boundary? boundary)
    {
        var cuts = new List<(BoundaryPolygon, double, double, double, double, double)>();
        if (boundary?.InnerBoundaries is not { Count: > 0 } inners) return cuts;
        double distance = _configStore.Guidance.UTurnDistanceFromBoundary;
        double hardReach = YouTurnCreationService.HardReach(_configStore);
        bool passesOverLow = _configStore.Tool.MayPassOverLowObstacles;
        foreach (var inner in inners)
        {
            if (inner.AtObstacle != ObstacleAction.Turn || !inner.IsValid) continue;
            cuts.Add(CutOf(inner, Math.Max(0, distance) + (inner.IsHardForImplement(passesOverLow) ? hardReach : 0)));
        }
        return cuts;
    }

    // An obstacle grown by <paramref name="grow"/>, with the box round it, for InTurnObstacleCut.
    private static (BoundaryPolygon Poly, double Grow, double MinE, double MinN, double MaxE, double MaxN) CutOf(
        BoundaryPolygon inner, double grow)
    {
        double minE = double.MaxValue, minN = double.MaxValue, maxE = double.MinValue, maxN = double.MinValue;
        foreach (var p in inner.Points)
        {
            minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
            minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
        }
        return (inner, grow, minE - grow, minN - grow, maxE + grow, maxN + grow);
    }

    /// <summary>Is the point inside a U-turn obstacle's turn line (<see cref="TurnObstacleCuts"/>)?</summary>
    private static bool InTurnObstacleCut(double e, double n,
        List<(BoundaryPolygon Poly, double Grow, double MinE, double MinN, double MaxE, double MaxN)> cuts)
    {
        foreach (var c in cuts)
        {
            if (e < c.MinE || e > c.MaxE || n < c.MinN || n > c.MaxN) continue;
            if (c.Poly.IsPointInside(e, n)) return true;
            var pts = c.Poly.Points;
            for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
                if (GeometryMath.PointToSegmentDistance(e, n, pts[j].Easting, pts[j].Northing, pts[i].Easting, pts[i].Northing) < c.Grow)
                    return true;
        }
        return false;
    }

    /// <summary>The cultivated area's edge: the headland line, else the outer boundary; null when there is neither.</summary>
    private static List<Vec2>? CultivatedPolygon(Boundary? boundary, IReadOnlyList<Vec3>? headlandLine)
    {
        if (headlandLine is { Count: >= 3 })
            return headlandLine.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
        if (boundary?.OuterBoundary is { IsValid: true } outer)
            return outer.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
        return null;
    }

    /// <summary>
    /// Mirrors AgOpenGPS's GetNextNotWorkedTrack: start at the normal goal lane and walk outward
    /// until an unworked pass is found. Returns the actual skip distance (always positive).
    /// </summary>
    public int GetNextUnworkedPathSkip(Models.Track.Track? selectedTrack, int currentPath, bool positiveDirection, int initialSkip,
        Func<int, bool>? isWorked = null)
    {
        if (selectedTrack == null) return initialSkip;
        isWorked ??= selectedTrack.IsPathWorked;

        int goalLane = currentPath + (positiveDirection ? initialSkip : -initialSkip);
        int iterations = 0;

        while (isWorked(goalLane) && iterations < 100)
        {
            if (positiveDirection) goalLane++; else goalLane--;
            iterations++;
        }

        int actualSkip = Math.Abs(goalLane - currentPath);
        if (actualSkip < 1) actualSkip = initialSkip;

        _logger.LogDebug("[YouTurn] SkipWorked: initial skip {Initial}, actual skip {Actual} (goal lane {Goal}, {It} iterations)",
            initialSkip, actualSkip, goalLane, iterations);
        return actualSkip;
    }

    // Headland line takes precedence; fall back to the outer boundary when no headland is defined.
    private bool IsPointInsideCultivatedArea(
        double easting, double northing,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine)
    {
        if (headlandLine != null && headlandLine.Count >= 3)
            return _headlandIndex.Contains(headlandLine, easting, northing);

        if (boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid)
            return boundary.OuterBoundary.IsPointInside(easting, northing);

        return true;
    }
}
