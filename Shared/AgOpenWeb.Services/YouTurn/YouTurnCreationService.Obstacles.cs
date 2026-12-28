// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// The obstacles the automatic U-turn is made at: every valid inner boundary whose choice is
/// <see cref="ObstacleAction.Turn"/> gets a turn line, the obstacle offset outward by the U-turn
/// distance from boundary, as AgOpenGPS builds a turn line round every inner boundary that is
/// not drive-through (CTurn.BuildTurnLines). A pass that runs into one turns there, before the
/// obstacle, the same way it turns at the outer boundary's turn line. An obstacle chosen as Go
/// around that the pass steered now has no room to go round (<see cref="Track.GoAroundPasses"/>)
/// is promoted: it gets a turn line too, on this pass. A turn keeps out of the other Go around
/// obstacles as well: the tractor off them by its half track and the margin, the implement off a
/// hard one, since the pass goes round them and a turn through one would not.
/// </summary>
public partial class YouTurnCreationService
{
    /// <param name="InnerIndex">The obstacle's index in <see cref="Boundary.InnerBoundaries"/>.</param>
    /// <param name="TurnLine">The turn line, with headings (the generator walks it).</param>
    /// <param name="Area">Inside the turn line: no part of a turn may be there.</param>
    /// <param name="Fence">The obstacle itself, for the hard-boundary clearance.</param>
    /// <param name="IsHard">Hard for the implement loaded (<see cref="BoundaryPolygon.IsHardForImplement"/>): a low
    /// obstacle, a ditch, the implement passes over is not (fork only).</param>
    /// <param name="Tight">Inside the turn line less <see cref="ArcTolerance"/>: what the turn made
    /// at this obstacle is held to, since the generator lays its arc along the turn line and the
    /// smoothing moves it a few centimetres either way.</param>
    private sealed record TurnObstacle(int InnerIndex, List<Vec3> TurnLine, PolygonSlabIndex Area,
        List<Vec2> Fence, bool IsHard, PolygonSlabIndex Tight);

    private const double ArcTolerance = 0.3;

    // Built once per boundary, choice, distances and promoted set: a turn is planned again every
    // cycle while it fails, and a field may have dozens of obstacles.
    private (Boundary? Boundary, double Distance, double HardExtra, long Key, long Promoted, int[] Grown, double GrownBy, List<TurnObstacle> List) _turnObstacles =
        (null, 0, 0, 0, 0, Array.Empty<int>(), 0, new List<TurnObstacle>());

    /// <summary>
    /// How much further a hard obstacle's turn line stands off the obstacle than a soft one's: the
    /// implement's reach beyond the pivot's line, half its width and its offset. The pass itself then
    /// keeps the implement, not only the tractor, the U-turn distance from a wall or a ditch; with a
    /// turn line laid for the tractor alone, a pass beside a ditch ran an 8 m boom a metre into it
    /// with no turn and no alarm. An obstacle the implement may pass over (soft, or low with an implement
    /// whose tool profile passes over low obstacles: <see cref="BoundaryPolygon.IsHardForImplement"/>) keeps the
    /// tractor's distance alone, as the field's edge does. The width is the sections' total
    /// (<see cref="ConfigurationStore.ActualToolWidth"/>), the implement the passes are laid for and
    /// the clearance checks sweep: <c>Tool.Width</c> is a stored fallback, often the 6 m default, and
    /// with it an 8 m sprayer's turn line stood a metre short and the pass ran its boom within half a
    /// metre of a hard obstacle beside it.
    /// </summary>
    internal static double HardReach(ConfigurationStore config) => config.ActualToolWidth / 2 + Math.Abs(config.Tool.Offset);

    /// <summary>
    /// How far a turn keeps the tractor's pivot from a Go around obstacle: half its track and the
    /// larger of the Go around margin (with 0.3 m for the rounding of the room) and the distance
    /// from boundary, the room it keeps from a ditch's fence. A turn is driven with a metre or
    /// more of tracking error in a loop (the scenario rig saw 1.3 m beside a tree in the
    /// headland), so the pass's own margin is not enough there.
    /// </summary>
    internal double GoAroundRoom(ConfigurationStore config) =>
        config.Vehicle.TrackWidth / 2 + Math.Max(0.3 + _goAround.SafetyMargin, Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary));

    /// <param name="promoted">Go around obstacles (inner indices) with no room on the pass steered
    /// now: they get a turn line on this pass.</param>
    /// <param name="hardExtra">Added to <paramref name="distance"/> for a hard obstacle (<see cref="HardReach"/>).</param>
    /// <param name="grownBy">Added to <paramref name="distance"/> for every obstacle but <paramref name="notGrown"/>
    /// (inner indices): the extra setback of a turn tried again further back.</param>
    private List<TurnObstacle> TurnObstacles(Boundary boundary, double distance, IReadOnlyList<int>? promoted = null, double hardExtra = 0,
        double grownBy = 0, IReadOnlyCollection<int>? notGrown = null)
    {
        if (grownBy == 0) notGrown = null;
        if (boundary.InnerBoundaries.Count == 0) return EmptyObstacles;
        bool passesOverLow = _configStore.Tool.MayPassOverLowObstacles;
        long key = ObstacleStamp(boundary) * 2 + (passesOverLow ? 1 : 0);
        long promotedKey = 0;
        if (promoted != null) foreach (int p in promoted) promotedKey = promotedKey * 31 + p + 1;
        // The obstacles left as they are, compared one by one: two such sets on the same boundary and
        // setback are two tractor positions, and the cache must not take one for the other.
        int[] grown = notGrown?.Order().ToArray() ?? Array.Empty<int>();
        var cached = _turnObstacles;
        if (ReferenceEquals(cached.Boundary, boundary) && cached.Distance == distance && cached.HardExtra == hardExtra && cached.Key == key
            && cached.Promoted == promotedKey && cached.Grown.AsSpan().SequenceEqual(grown) && cached.GrownBy == grownBy)
            return cached.List;

        var list = new List<TurnObstacle>();
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
        {
            var inner = boundary.InnerBoundaries[i];
            if (!inner.IsValid) continue;
            if (inner.AtObstacle != ObstacleAction.Turn && !(promoted != null && promoted.Contains(i))) continue;

            var fence = inner.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
            // > 0: the turn stays that far from the obstacle; < 0: it may reach that far into it.
            // A low obstacle (a ditch) the implement passes over keeps the tractor's distance alone, as a soft one (fork only).
            bool hardForImplement = inner.IsHardForImplement(passesOverLow);
            double off = distance + (hardForImplement ? hardExtra : 0) + (notGrown != null && notGrown.Contains(i) ? 0 : grownBy);
            List<Vec2>? line = off > 0.1 ? _polygonOffsetService.CreateOutwardOffset(fence, off)
                : off < -0.1 ? _polygonOffsetService.CreateInwardOffset(fence, -off)
                : fence;
            if (line == null || line.Count < 3)
            {
                if (off <= 0.1) continue; // shrunk away: nothing left to turn at
                // Could not be grown (an outline the offset gives up on: no area, crossing itself):
                // the box round it, grown by the same distance, is the turn line. Never nearer the
                // obstacle than the line asked for, so the clearance holds. Left out, the pass ran
                // on through the obstacle with no turn and no alarm.
                line = GrownBox(fence, off);
            }

            var withHeadings = _polygonOffsetService.CalculatePointHeadings(line);
            if (withHeadings == null || withHeadings.Count < 3) continue;
            var area = PolygonSlabIndex.Build(withHeadings);
            if (area == null) continue;
            double tightDistance = off - ArcTolerance;
            List<Vec2>? tightLine = tightDistance > 0.1 ? _polygonOffsetService.CreateOutwardOffset(fence, tightDistance)
                : tightDistance < -0.1 ? _polygonOffsetService.CreateInwardOffset(fence, -tightDistance)
                : fence;
            var tight = (tightLine != null && tightLine.Count >= 3
                ? PolygonSlabIndex.Build(_polygonOffsetService.CalculatePointHeadings(tightLine)) : null) ?? area;
            list.Add(new TurnObstacle(i, withHeadings, area, fence, hardForImplement, tight));
        }

        _turnObstacles = (boundary, distance, hardExtra, key, promotedKey, grown, grownBy, list);
        return list;
    }

    /// <summary>A Go around obstacle a turn must keep out of: the tractor outside the obstacle grown
    /// by half its track and the margin (<see cref="Clear"/>), the implement off a hard one (<c>IsHard</c>: hard for
    /// the implement loaded, so not a low one it passes over).</summary>
    private sealed record RoundObstacle(int InnerIndex, List<Vec2> Fence, bool IsHard, PolygonSlabIndex Clear);

    private (Boundary? Boundary, double Grow, long Key, List<RoundObstacle> List) _roundObstacles = (null, 0, 0, new());

    private List<RoundObstacle> RoundObstacles(Boundary boundary, double grow)
    {
        if (boundary.InnerBoundaries.Count == 0) return EmptyRound;
        bool passesOverLow = _configStore.Tool.MayPassOverLowObstacles;
        long key = ObstacleStamp(boundary) * 2 + (passesOverLow ? 1 : 0);
        var cached = _roundObstacles;
        if (ReferenceEquals(cached.Boundary, boundary) && cached.Grow == grow && cached.Key == key) return cached.List;
        var list = new List<RoundObstacle>();
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
        {
            var inner = boundary.InnerBoundaries[i];
            if (!inner.IsValid || inner.AtObstacle != ObstacleAction.GoRound) continue;
            var fence = inner.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
            var grown = grow > 0.05 ? _polygonOffsetService.CreateOutwardOffset(fence, grow) : fence;
            if (grown == null || grown.Count < 3) continue;
            var area = PolygonSlabIndex.Build(_polygonOffsetService.CalculatePointHeadings(grown));
            if (area == null) continue;
            list.Add(new RoundObstacle(i, fence, inner.IsHardForImplement(passesOverLow), area));
        }
        _roundObstacles = (boundary, grow, key, list);
        return list;
    }

    private static readonly List<RoundObstacle> EmptyRound = new();

    private static readonly List<TurnObstacle> EmptyObstacles = new();

    /// <summary>
    /// A fingerprint of the field's obstacles as a turn sees them: how many there are, each one's
    /// choice, level (soft, low or hard) and whole outline (every corner, <see cref="BoundaryPolygon.OutlineStamp"/>).
    /// A planned turn is planned again when it changes, and the obstacle turn lines are built
    /// again. Every cycle while a turn is planned, so it reads one number per obstacle, worked out
    /// with the obstacle's index when its points change. Two of its points were read before: a
    /// corner moved anywhere else kept the turn planned for the old outline.
    /// </summary>
    public static long ObstacleStamp(Boundary? boundary)
    {
        if (boundary == null) return 0;
        long h = boundary.InnerBoundaries.Count;
        foreach (var inner in boundary.InnerBoundaries)
            h = ((h * 31 + inner.OutlineStamp) * 31 + (int)inner.AtObstacle) * 31 + (int)inner.Level; // soft, low or hard
        return h;
    }

    /// <summary>
    /// Each obstacle's own fingerprint (its whole outline, choice and level, as <see cref="ObstacleStamp"/> reads them),
    /// in the order of the inner boundaries: kept with a planned turn, so an obstacle changed under it is told from the
    /// ones it was made with (<see cref="ChangedObstacles"/>). Fork only.
    /// </summary>
    public static long[] ObstacleStamps(Boundary? boundary)
    {
        if (boundary == null || boundary.InnerBoundaries.Count == 0) return Array.Empty<long>();
        var stamps = new long[boundary.InnerBoundaries.Count];
        for (int i = 0; i < stamps.Length; i++)
        {
            var inner = boundary.InnerBoundaries[i];
            stamps[i] = (inner.OutlineStamp * 31 + (int)inner.AtObstacle) * 31 + (int)inner.Level;
        }
        return stamps;
    }

    /// <summary>
    /// The obstacles (their inner indices) that are not among <paramref name="before"/>, the fingerprints a turn was made
    /// with (<see cref="ObstacleStamps"/>): added, moved, drawn again, or given another choice or level. One deleted, or
    /// another moved up the list by it, is none of them; two the same are counted as two. Fork only.
    /// </summary>
    public static List<int> ChangedObstacles(Boundary boundary, IReadOnlyList<long> before)
    {
        var left = new Dictionary<long, int>();
        foreach (long b in before) left[b] = left.TryGetValue(b, out int n) ? n + 1 : 1;
        var now = ObstacleStamps(boundary);
        var changed = new List<int>();
        for (int i = 0; i < now.Length; i++)
        {
            if (left.TryGetValue(now[i], out int n) && n > 0) left[now[i]] = n - 1;
            else changed.Add(i);
        }
        return changed;
    }

    /// <summary>
    /// The turn area test with the obstacles, AgOpenGPS's IsPointInsideTurnArea: -1 outside the
    /// outer turn line, 0 in the workable area, k inside obstacle <paramref name="obstacles"/>[k - 1]'s
    /// turn line (turn line k of the input, the outer one being 0).
    /// </summary>
    private static Func<Vec3, int> TurnAreaTest(PolygonSlabIndex? outerArea, List<TurnObstacle> obstacles)
    {
        if (obstacles.Count == 0)
            return point => outerArea != null && outerArea.Contains(point.Easting, point.Northing) ? 0 : -1;
        return point =>
        {
            if (outerArea == null || !outerArea.Contains(point.Easting, point.Northing)) return -1;
            for (int k = 0; k < obstacles.Count; k++)
                if (obstacles[k].Area.Contains(point.Easting, point.Northing)) return k + 1;
            return 0;
        };
    }

    /// <summary>
    /// The box round <paramref name="outline"/> grown by <paramref name="grow"/> metres, a point at
    /// least every 2 m as a turn line has them, going round the way the outline does.
    /// </summary>
    internal static List<Vec2> GrownBox(IReadOnlyList<Vec2> outline, double grow)
    {
        double minE = double.MaxValue, minN = double.MaxValue, maxE = double.MinValue, maxN = double.MinValue, twiceArea = 0;
        for (int i = 0; i < outline.Count; i++)
        {
            var p = outline[i];
            var q = outline[(i + 1) % outline.Count];
            minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
            minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
            twiceArea += p.Easting * q.Northing - q.Easting * p.Northing;
        }
        minE -= grow; minN -= grow; maxE += grow; maxN += grow;
        var corners = new List<Vec2> { new(minE, minN), new(maxE, minN), new(maxE, maxN), new(minE, maxN) };
        if (twiceArea < 0) corners.Reverse(); // clockwise, as the outline
        var box = new List<Vec2>();
        for (int i = 0; i < corners.Count; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Count];
            int steps = Math.Max(1, (int)Math.Ceiling(GeometryMath.Distance(a, b) / 2.0));
            for (int k = 0; k < steps; k++)
                box.Add(new Vec2(a.Easting + (b.Easting - a.Easting) * k / steps, a.Northing + (b.Northing - a.Northing) * k / steps));
        }
        return box;
    }

    /// <summary>
    /// The first obstacle chosen as U-turn (its index in <see cref="Boundary.InnerBoundaries"/>)
    /// whose turn line is within <paramref name="distance"/> straight ahead of the tractor, or
    /// -1. When the tractor is already inside a turn line, that obstacle counts only if the
    /// obstacle itself is ahead. With <paramref name="insideOnly"/>, only that: the tractor inside
    /// an obstacle's turn line and heading at the obstacle.
    /// </summary>
    public int TurnObstacleAhead(Boundary? boundary, double easting, double northing, double heading, double distance,
        IReadOnlyList<int>? promoted = null, bool insideOnly = false)
    {
        if (boundary == null || boundary.InnerBoundaries.Count == 0) return -1;
        var obstacles = TurnObstacles(boundary, _configStore.Guidance.UTurnDistanceFromBoundary, promoted, HardReach(_configStore));
        if (obstacles.Count == 0) return -1;
        if (insideOnly)
        {
            // Asked every cycle with a turn planned: nothing to walk with the tractor in no turn area.
            bool inside = false;
            foreach (var o in obstacles)
                if (o.Area.Contains(easting, northing)) { inside = true; break; }
            if (!inside) return -1;
        }
        double se = Math.Sin(heading), ce = Math.Cos(heading);
        int steps = Math.Max(1, (int)Math.Ceiling(distance / 0.5));
        for (int k = 0; k <= steps; k++)
        {
            double t = distance * k / steps, e = easting + se * t, n = northing + ce * t;
            foreach (var o in obstacles)
            {
                if (!o.Area.Contains(e, n)) continue;
                if (!o.Area.Contains(easting, northing))
                {
                    if (insideOnly) continue;
                    return o.InnerIndex;
                }
                if (GeometryMath.IsPointInPolygon(o.Fence, new Vec2(e, n))) return o.InnerIndex;
            }
        }
        return -1;
    }

    /// <summary>
    /// How far past the end of an automatic turn the next pass must be clear of every turn line
    /// (<see cref="ClearsTurnObstacles"/>): the pipeline takes AutoSteer off with an obstacle
    /// 10 m plus 2 s of travel ahead and no turn before it, 18 m at 15 km/h, so a turn whose
    /// exit lands closer than that to the next obstacle ends in that alarm with no room to stop.
    /// </summary>
    internal const double ExitReach = 20.0;

    /// <summary>
    /// Whether a turn path keeps out of every obstacle chosen as U-turn: the tractor outside its
    /// turn line, and on a hard one the implement outside it by the distance from boundary. With
    /// <paramref name="exitReach"/>, the tractor also stays outside every turn line for that far
    /// past the end of the path, straight on along the next pass, and the implement keeps the
    /// Go around safety margin off every hard fence there: how close the next pass itself runs
    /// to a fence is the pass's business, but a turn never comes out with the implement in a
    /// hard obstacle (an 8 m sprayer turning at a tree beside a ditch did, 0.8 m, on a real field).
    /// The obstacle the turn is made at
    /// (<paramref name="turnedAt"/>, its inner index) is tested with <see cref="ArcTolerance"/>: the
    /// generator lays the arc along its turn line and the smoothing moves it a few centimetres;
    /// the exit leg it does not test, and a pass that grazes the turn line of a tree can have its
    /// neighbour run through the tree. The path also keeps out of every Go around obstacle: the
    /// tractor off it by <see cref="GoAroundRoom"/>, the implement off a hard one by the distance
    /// from boundary; and so does the exit while the rig settles on the next pass (8 m, plus twice
    /// a trailed implement's hitch), the implement by the safety margin: the next pass is bent
    /// round those obstacles, but the tractor comes out of the arc metres off that line, and a
    /// trailed implement swept 0.5 to 1.7 m into trees at the landing on two real fields.
    /// <paramref name="obstacles"/> are the turn obstacles of the plan (with its promoted ones);
    /// without them they are built from <paramref name="promoted"/>.
    /// </summary>
    /// <param name="arcFrom">The path's first point that is not the current pass (the arc's start): the
    /// entry leg before it is the pass, bent round its Go around obstacles with the Go around margin
    /// as the pipeline steers it, and is not held to a turn's room from them. Held to it, a turn
    /// whose entry leg ran on a bend round a tree near the end of the pass was refused on every
    /// try (fork only: a tester's field, the farm job harness).</param>
    private bool ClearsTurnObstacles(IReadOnlyList<Vec3> path, Boundary boundary, ConfigurationStore config,
        out int innerIndex, double exitReach = 0, int turnedAt = -1, List<TurnObstacle>? obstacles = null,
        IReadOnlyList<int>? promoted = null, int arcFrom = 0, List<Vec3>? exitAlong = null, IReadOnlyCollection<int>? only = null)
    {
        innerIndex = -1;
        obstacles ??= TurnObstacles(boundary, config.Guidance.UTurnDistanceFromBoundary, promoted, HardReach(config));
        double goAroundMargin = _goAround.SafetyMargin;
        var round = RoundObstacles(boundary, GoAroundRoom(config));
        if ((obstacles.Count == 0 && round.Count == 0) || path.Count < 2) return true;
        double hitch = config.Tool.IsToolTrailing ? Math.Abs(config.Tool.TrailingHitchLength)
            : config.Tool.IsToolTBT ? Math.Abs(config.Tool.TankTrailingHitchLength) + Math.Abs(config.Tool.TrailingHitchLength) : 0;
        double settle = Math.Min(exitReach, 8 + 2 * hitch);
        var pivot = Densified(path, 0.5).ToList();
        int pathPoints = pivot.Count;
        // Straight on along the next pass past the end of the path.
        var exit = new List<Vec3>();
        if (exitReach > 0)
        {
            Vec3 a = path[^2], b = path[^1];
            double de = b.Easting - a.Easting, dn = b.Northing - a.Northing, len = Math.Sqrt(de * de + dn * dn);
            if (exitAlong != null && exitAlong.Count > 1 && len > 1e-6)
                exit.AddRange(OnAlong(exitAlong, b, de / len, dn / len, exitReach));
            else if (len > 1e-6)
                for (double d = 0.5; d <= exitReach; d += 0.5)
                    exit.Add(new Vec3(b.Easting + de / len * d, b.Northing + dn / len * d, b.Heading));
            pivot.AddRange(exit);
        }
        // The implement's sweep over the path and the exit in one go: a trailed implement is
        // still angled when the arc ends.
        ImplementSweptPathResult? swept = null;
        IReadOnlyList<Vec3> sweptPath = exit.Count == 0 ? path : path.Concat(exit).ToList();
        double margin = Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary);
        bool ImplementClear(IReadOnlyList<Vec2> fence, double pathMargin, double? exitMargin, double exitLength = double.PositiveInfinity, int from = 0)
        {
            swept ??= ImplementSweptPath.Compute(sweptPath, BuildToolGeometry(config));
            if (!TurnClearance.Evaluate(Corners(swept, from, path.Count), fence, TurnClearance.KeepSide.Outside, pathMargin).IsClear)
                return false;
            int exitEnd = exitLength >= exitReach ? sweptPath.Count : Math.Min(sweptPath.Count, path.Count + (int)Math.Ceiling(exitLength / 0.5));
            return exitMargin == null || exit.Count == 0
                || TurnClearance.Evaluate(Corners(swept, path.Count, exitEnd), fence, TurnClearance.KeepSide.Outside, exitMargin.Value).IsClear;
        }
        foreach (var o in obstacles)
        {
            if (only != null && !only.Contains(o.InnerIndex)) continue;
            var area = o.InnerIndex == turnedAt ? o.Tight : o.Area;
            if (pivot.Any(p => area.Contains(p.Easting, p.Northing)))
            {
                innerIndex = o.InnerIndex;
                return false;
            }
            if (!o.IsHard) continue;
            if (!ImplementClear(o.Fence, margin, goAroundMargin))
            {
                innerIndex = o.InnerIndex;
                return false;
            }
        }
        // From the arc on: the entry leg before it is the pass (arcFrom).
        int legEnd = Math.Clamp(arcFrom, 0, path.Count - 2);
        int roundFrom = legEnd == 0 ? 0 : Densified(path.Take(legEnd + 1).ToList(), 0.5).Count() - 1;
        foreach (var r in round)
        {
            if (obstacles.Any(o => o.InnerIndex == r.InnerIndex)) continue; // promoted: tested above
            if (only != null && !only.Contains(r.InnerIndex)) continue;
            int settleEnd = Math.Min(pivot.Count, pathPoints + (int)Math.Ceiling(settle / 0.5));
            for (int i = roundFrom; i < settleEnd; i++)
                if (r.Clear.Contains(pivot[i].Easting, pivot[i].Northing))
                {
                    innerIndex = r.InnerIndex;
                    return false;
                }
            if (!r.IsHard) continue;
            if (!ImplementClear(r.Fence, margin, goAroundMargin, settle, legEnd))
            {
                innerIndex = r.InnerIndex;
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// A point every half metre along <paramref name="line"/>, the way (<paramref name="ue"/>,
    /// <paramref name="un"/>) points, for <paramref name="reach"/> from where <paramref name="from"/>
    /// lies on it: the exit of a turn whose path ends on a Go around bend of the next pass goes on along
    /// the bend, as the line is steered (<see cref="LandsOnBend"/>), not straight on. Measured from
    /// <paramref name="from"/> taken onto the line's nearest stretch, not from its nearest point (a
    /// stretch's length off), and past the line's end straight on along its last stretch, not held at
    /// the end (the obstacles there were not looked at, and points on top of each other turned the
    /// implement's sweep to north: Sourcery on fork #472). Fork only.
    /// </summary>
    internal static IEnumerable<Vec3> OnAlong(List<Vec3> line, Vec3 from, double ue, double un, double reach)
    {
        // The stretch of the line nearest `from`, and where `from` lies along it.
        int seg = 0;
        double bestT = 0, best = double.MaxValue;
        for (int i = 0; i + 1 < line.Count; i++)
        {
            double se = line[i + 1].Easting - line[i].Easting, sn = line[i + 1].Northing - line[i].Northing;
            double len2 = se * se + sn * sn;
            double t = len2 < 1e-12 ? 0 : Math.Clamp(((from.Easting - line[i].Easting) * se + (from.Northing - line[i].Northing) * sn) / len2, 0, 1);
            double pe = line[i].Easting + se * t - from.Easting, pn = line[i].Northing + sn * t - from.Northing;
            double d2 = pe * pe + pn * pn;
            if (d2 < best) { best = d2; seg = i; bestT = t; }
        }
        // The walk: that point, then the line's points the way the exit goes.
        bool forward = (line[seg + 1].Easting - line[seg].Easting) * ue + (line[seg + 1].Northing - line[seg].Northing) * un >= 0;
        var walk = new List<Vec2>
        {
            new(line[seg].Easting + (line[seg + 1].Easting - line[seg].Easting) * bestT,
                line[seg].Northing + (line[seg + 1].Northing - line[seg].Northing) * bestT),
        };
        if (forward) for (int i = seg + 1; i < line.Count; i++) walk.Add(new Vec2(line[i].Easting, line[i].Northing));
        else for (int i = seg; i >= 0; i--) walk.Add(new Vec2(line[i].Easting, line[i].Northing));
        // Past the walk's end: straight on along its last stretch that has a length, else the way given.
        double te = ue, tn = un;
        for (int i = walk.Count - 1; i > 0; i--)
        {
            double de = walk[i].Easting - walk[i - 1].Easting, dn = walk[i].Northing - walk[i - 1].Northing, len = Math.Sqrt(de * de + dn * dn);
            if (len < 1e-6) continue;
            te = de / len;
            tn = dn / len;
            break;
        }
        int k = 0;
        double walked = 0;   // the walk's length up to walk[k]
        Vec2 At(double d)
        {
            while (k + 1 < walk.Count)
            {
                double len = Math.Sqrt(GeometryMath.DistanceSquared(walk[k], walk[k + 1]));
                if (walked + len >= d)
                {
                    double f = len < 1e-9 ? 0 : (d - walked) / len;
                    return new Vec2(walk[k].Easting + (walk[k + 1].Easting - walk[k].Easting) * f,
                        walk[k].Northing + (walk[k + 1].Northing - walk[k].Northing) * f);
                }
                walked += len;
                k++;
            }
            double past = d - walked;
            return new Vec2(walk[k].Easting + te * past, walk[k].Northing + tn * past);
        }
        for (double d = 0.5; d <= reach; d += 0.5)
        {
            var p = At(d);
            var q = At(d + 0.5);
            double h = Math.Atan2(q.Easting - p.Easting, q.Northing - p.Northing);
            yield return new Vec3(p.Easting, p.Northing, h < 0 ? h + TWO_PI : h);
        }
    }

    // The implement's four corner rails over the points [from, to) of a swept path.
    private static IEnumerable<Vec3> Corners(ImplementSweptPathResult s, int from, int to)
    {
        for (int i = from; i < to && i < s.FrontLeft.Count; i++)
        {
            yield return s.FrontLeft[i];
            yield return s.FrontRight[i];
            yield return s.RearLeft[i];
            yield return s.RearRight[i];
        }
    }

    /// <summary>
    /// The obstacle the rest of a turn being driven runs into, for when the obstacles changed
    /// under the turn: the path from the point nearest the tractor on, and the first metres of the
    /// next pass, tested as at planning (<see cref="ClearsTurnObstacles"/>), <paramref name="turnedAt"/>
    /// the obstacle the turn is made at (its inner index, or -1). Returns the obstacle's index in
    /// the inner boundaries, or -1 when the turn is still clear. With <paramref name="only"/>, only those
    /// obstacles (their inner indices) are looked at: the ones that changed (fork only).
    /// </summary>
    public int RestOfTurnBlockedBy(IReadOnlyList<Vec3> path, Position tractor, Boundary boundary, int turnedAt,
        IReadOnlyList<int>? promoted = null, Vec3? arcStart = null, IReadOnlyCollection<int>? only = null)
    {
        if (path.Count < 2) return -1;
        int nearest = 0;
        double best = double.MaxValue;
        for (int i = 0; i < path.Count; i++)
        {
            double de = path[i].Easting - tractor.Easting, dn = path[i].Northing - tractor.Northing, d = de * de + dn * dn;
            if (d < best) { best = d; nearest = i; }
        }
        int start = Math.Min(nearest, path.Count - 2);
        IReadOnlyList<Vec3> rest = start == 0 ? path : path.Skip(start).ToList();
        // The entry leg is the pass, as at planning (ClearsTurnObstacles' arcFrom).
        int arcFrom = arcStart is { } at ? Math.Max(0, PassEnds.NearestIndex(path, at.Easting, at.Northing) - start) : 0;
        if (!ClearsTurnObstacles(rest, boundary, _configStore, out int inner, ExitReach, turnedAt, promoted: promoted, arcFrom: arcFrom, only: only))
            return inner;
        return arcFrom > 0 ? EntryLegRunsInto(rest, arcFrom, boundary, promoted, only) : -1;
    }

    /// <summary>
    /// The Go around obstacle (its inner index) that the entry leg still to be driven, the path's
    /// points up to <paramref name="arcFrom"/>, runs into, or -1. The leg is the pass as it was bent
    /// round the Go around obstacles there were when the turn was planned, so it is not held to a
    /// turn's room (<see cref="ClearsTurnObstacles"/>); one added or moved onto it since is not gone
    /// round, and the tractor would drive the leg into it, or the implement over it. The pivot is kept
    /// out of each Go around obstacle grown by what the bend keeps from it less its margin: half the
    /// implement and its offset, or half the track if wider (<see cref="AgOpenWeb.Services.Track.ObstacleDetour.KeepOutFor"/>
    /// with no margin). A leg bent round an obstacle keeps that and the margin (0.3 m at least), so it
    /// is clear of it by construction. Obstacles with no room on this pass (<paramref name="promoted"/>)
    /// are U-turn obstacles, tested with the whole path. A low obstacle (a ditch) the implement passes over keeps
    /// the tractor's room alone, as its bend does (<see cref="Track.GoAroundPasses.LowKeepOutFor"/>). Fork only.
    /// </summary>
    private int EntryLegRunsInto(IReadOnlyList<Vec3> path, int arcFrom, Boundary boundary, IReadOnlyList<int>? promoted,
        IReadOnlyCollection<int>? only = null)
    {
        var c = _configStore;
        double grow = AgOpenWeb.Services.Track.ObstacleDetour.KeepOutFor(c.ActualToolWidth, c.Tool.Offset, c.Vehicle.TrackWidth, 0);
        double lowGrow = _goAround.LowKeepOutFor(0);
        var leg = Densified(path.Take(Math.Min(arcFrom, path.Count - 1) + 1).ToList(), 0.5).ToList();
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
        {
            var obstacle = boundary.InnerBoundaries[i];
            if (!obstacle.IsValid || obstacle.AtObstacle != ObstacleAction.GoRound) continue;
            if (promoted != null && promoted.Contains(i)) continue;
            if (only != null && !only.Contains(i)) continue;
            var outline = obstacle.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
            // An outline that can't be grown is held to itself, not left out.
            var ring = _polygonOffsetService.CreateOutwardOffset(outline,
                obstacle.IsLow && double.IsFinite(lowGrow) && lowGrow > 0 ? Math.Min(lowGrow, grow) : grow);
            if (ring == null || ring.Count < 3) ring = outline;
            if (leg.Exists(p => GeometryMath.IsPointInPolygon(ring, p.Easting, p.Northing))) return i;
        }
        return -1;
    }

    // The path's points with more between any two further apart than the step, so a turn line
    // is not stepped over.
    private static IEnumerable<Vec3> Densified(IReadOnlyList<Vec3> path, double step)
    {
        yield return path[0];
        for (int i = 1; i < path.Count; i++)
        {
            Vec3 a = path[i - 1], b = path[i];
            double d = Math.Sqrt((b.Easting - a.Easting) * (b.Easting - a.Easting) + (b.Northing - a.Northing) * (b.Northing - a.Northing));
            int n = (int)Math.Ceiling(d / step);
            for (int k = 1; k <= n; k++)
                yield return new Vec3(a.Easting + (b.Easting - a.Easting) * k / n, a.Northing + (b.Northing - a.Northing) * k / n, b.Heading);
        }
    }

    /// <summary>
    /// The obstacle the current pass runs into before anything else, walking it from the tractor
    /// the way the generator looks for the turn (FindCurveTurnPoint), or null when the first
    /// thing ahead is the outer turn line or nothing.
    /// </summary>
    private static TurnObstacle? ObstacleAhead(YouTurnCreationInput input, List<TurnObstacle> obstacles)
    {
        if (obstacles.Count == 0) return null;
        int step = input.IsHeadingSameWay ? 1 : -1;
        var points = input.GuidancePoints;
        // Outside the outer turn line the pass must have been in the workable area first, as its end
        // (PassEnds.Find): at the start of a job the tractor drives in over the turn line, and the
        // stretch outside it under the tractor is where the pass begins. Taken for the end, a U-turn
        // obstacle ahead was not seen, and a turn that did not fit before it was told as the
        // implement swinging into the hard boundary (fork only: the spreaders on a tester's field,
        // the farm job harness). An obstacle's turn area counts wherever it is met, the tractor
        // already in it too, as before. Index 0 is looked at as well, as PassEnds.Find does.
        bool seenInside = false;
        for (int j = input.CurrentLocationIndex; j >= 0 && j < points.Count; j += step)
        {
            int area = input.IsPointInsideTurnArea(points[j]);
            if (area == 0) { seenInside = true; continue; }
            if (area < 0 && !seenInside) continue;
            return area > 0 && area <= obstacles.Count ? obstacles[area - 1] : null;
        }
        return null;
    }
}
