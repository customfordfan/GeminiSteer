// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.PathPlanning;

using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>A pass a way through the headland may lead to, driven one way (fork only).</summary>
/// <param name="Pass">The pass.</param>
/// <param name="SameWay">Driven along the track's own direction (true) or against it.</param>
/// <param name="Goal">Where the way reaches it, straight on it before the crop, and the run into the crop.</param>
/// <param name="Then">A pass already worked driven back along (phase 2b): the pass still to do the U-turn at its
/// far end goes onto, driven the other way. Null: <paramref name="Pass"/> is still to do.</param>
/// <param name="BackLine">With <paramref name="Then"/>: the pass driven back along, a point a metre from where the
/// way enters its crop to its far end, for the check again to ask the job's map that it is still worked.</param>
public sealed record HeadlandWayGoal(int Pass, bool SameWay, HybridAStar.Goal Goal, int? Then = null,
    IReadOnlyList<Vec2>? BackLine = null);

/// <summary>
/// Everything a search for a way through the headland needs (fork only), made on the GPS cycle's
/// thread and read only after (copies of the outlines, no reference to the field or the settings),
/// so the search runs on the thread pool.
/// </summary>
/// <param name="FromPass">The pass the tractor is on, driven <paramref name="FromSameWay"/>.</param>
/// <param name="Prefix">From the tractor along its pass to <paramref name="Start"/> (not included), 0.25 m apart.</param>
/// <param name="Start">Where the way leaves the pass: past the crop's end by the implement's length behind the pivot.</param>
/// <param name="ExitToStart">How far <paramref name="Start"/> is past the crop's end along the pass (m).</param>
/// <param name="Beyond">The pass on past <paramref name="Start"/>, 0.25 m apart: the way starts further on
/// where the rig is not clear of the crop at <paramref name="Start"/> (a pass leaving the crop at a slant).</param>
/// <param name="Worked">The coverage map's bits (phase 2): the crop they show painted is worked, and the way
/// may cross it. Read on the search's thread (<see cref="CoverageBits"/>). Null: none (phase 1).</param>
/// <param name="BackAlong">Passes already worked to drive back along to their far end, each with the pass
/// still to do the U-turn there goes onto (phase 2b, <see cref="HeadlandWayGoal.Then"/>): searched for only
/// when no way to a pass still to do (<paramref name="Goals"/>) was found. Null or empty: none.</param>
/// <param name="BackAlongAfterTimeOut">The search made once more after one that ran out of time
/// (<see cref="Pipeline.HeadlandWayStep"/>): back along a pass already worked is searched for even when the search for a
/// pass still to do runs out of its time again. False: only when that search found no way.</param>
public sealed record HeadlandWayInput(
    int FromPass, bool FromSameWay,
    List<Vec3> Prefix, Vec3 Start, double ExitToStart, IReadOnlyList<Vec3> Beyond,
    IReadOnlyList<HeadlandWayGoal> Goals,
    IReadOnlyList<Vec2> Fence, IReadOnlyList<Vec2> Crop, IReadOnlyList<GridObstacle> Obstacles,
    double MinE, double MinN, double MaxE, double MaxN, double Cell,
    ToolGeometry Tool, double TrackWidth, double Wheelbase, double Radius,
    bool FenceIsHard, double FenceMargin, double HardMargin, double MaxLength, double BudgetMs,
    CoverageBits? Worked = null, IReadOnlyList<HeadlandWayGoal>? BackAlong = null, bool BackAlongAfterTimeOut = false);

/// <summary>A way found (fork only): the whole path from the tractor, the prefix along its pass first.</summary>
/// <param name="PrefixCount">How many of <paramref name="Path"/>'s points are the tractor's own pass.</param>
/// <param name="OnPassFrom">The first point on the pass it leads to (the goal).</param>
/// <param name="ExitToStart">How far the way's start (<c>Path[PrefixCount]</c>) is past the crop's end along the tractor's pass (m).</param>
/// <param name="WorkedLength">How much of the way is over passes already worked (m; phase 2).</param>
/// <param name="Then">The way leads onto <paramref name="Pass"/>, already worked, to drive back along it, and
/// the U-turn at its far end goes onto this pass, still to do (phase 2b). Null: <paramref name="Pass"/> is
/// still to do.</param>
/// <param name="BackLine">With <paramref name="Then"/>: the pass driven back along (<see cref="HeadlandWayGoal.BackLine"/>).</param>
public sealed record HeadlandWayFound(List<Vec3> Path, int PrefixCount, int OnPassFrom, int Pass, bool SameWay,
    double Length, double ExitToStart, string Why, long Milliseconds, double WorkedLength = 0, int? Then = null,
    IReadOnlyList<Vec2>? BackLine = null);

/// <summary>
/// The search for a way through the headland (fork only): the grid of free ground built from the
/// input, then <see cref="HybridAStar"/>. Pure, on whatever thread runs it.
/// </summary>
public static class HeadlandWaySearch
{
    /// <summary>The grid's cell is this unless the field is too big for it, m.</summary>
    private const double FineCell = 0.5;
    private const int MaxCells = 3_000_000;
    /// <summary>The pivot keeps this far from the crop on the grid: the way is checked again on the
    /// real headland line (m).</summary>
    private const double CropRoom = 0.4;
    /// <summary>Added to the distances the implement keeps on the grid, for the cell's size (m).</summary>
    private const double GridSlack = 0.3;

    /// <summary>The cell for a box: <see cref="FineCell"/>, or 1 m on a field too big for it.</summary>
    public static double CellFor(double minE, double minN, double maxE, double maxN) =>
        (maxE - minE) / FineCell * ((maxN - minN) / FineCell) > MaxCells ? 1.0 : FineCell;

    /// <summary>Whether a search that found nothing ran out of its time (<paramref name="why"/> as
    /// <see cref="Run"/> says it): there may be a way it did not get to.</summary>
    public static bool TimedOut(string why) => why.StartsWith(HybridAStar.OutOfTime, StringComparison.Ordinal);

    public static HeadlandWayFound? Run(HeadlandWayInput input, System.Threading.CancellationToken ct, out string why)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double hardRoom = input.HardMargin + GridSlack + 1.0;
        FreeSpaceGrid grid;
        // The grid's build stops at the search's time too: it took the time out of the budget only once it was
        // made, so on a big field and a slow tablet the search ran past its time before it began (Sourcery on
        // fork #486). Out of time there is said as the search's own, so the step makes it once more.
        using var buildTime = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (input.BudgetMs < int.MaxValue) buildTime.CancelAfter((int)Math.Max(1, input.BudgetMs)); // NaN: no time set
        try
        {
            grid = FreeSpaceGrid.Build(input.MinE, input.MinN, input.MaxE, input.MaxN, input.Cell,
                input.Fence, input.Crop, input.Obstacles, hardRoom, CropRoom, input.Worked is { } bits ? bits.IsCovered : null,
                buildTime.Token);
        }
        catch (OperationCanceledException)
        {
            why = ct.IsCancellationRequested ? "cancelled"
                : FormattableString.Invariant($"{HybridAStar.OutOfTime} while the grid was made ({clock.ElapsedMilliseconds} ms)");
            return null;
        }
        long gridMs = clock.ElapsedMilliseconds;
        var rig = new RigFootprint(input.Tool, input.TrackWidth, input.Wheelbase);

        // Where the pass leaves the crop at a slant or runs on along its edge, half a metre past the
        // crop's end the pivot is still within the crop's room on the grid, or an end of the implement
        // over the crop: no step from there fits. The way starts on along the pass where neither is, as
        // a U-turn leaves the pass at the turn line, not at the crop's end, and never with the tractor's
        // wheels nearer the fence than they keep (every search at the dead ends of the farm job harness
        // on Tapada da Casa, 1 Dec 2026, stopped at its first pose: an 8 m front boom's end was over the
        // crop for the first 25 m of a pass running on along the crop's edge).
        var start = input.Start;
        int walked = 0;
        double walkedM = 0;
        var seedPts = new Vec2[rig.MaxImplementPoints];
        bool ClearOfCrop(Vec3 at)
        {
            if (!grid.PivotFree(at.Easting, at.Northing)) return false;
            int n = rig.ImplementPoints(rig.Seed(at), at, seedPts);
            for (int i = 0; i < n; i++) if (grid.NearCrop(seedPts[i].Easting, seedPts[i].Northing)) return false;
            // The wheels too, as the search keeps them (the front ones since Sourcery on fork #461).
            var (rr, rl, fr, fl) = rig.Wheels(at);
            return !grid.NearCrop(rr.Easting, rr.Northing) && !grid.NearCrop(rl.Easting, rl.Northing)
                && !grid.NearCrop(fr.Easting, fr.Northing) && !grid.NearCrop(fl.Easting, fl.Northing);
        }
        if (!ClearOfCrop(start))
        {
            double wheelsKeep = rig.HalfTrack + GridSlack;
            for (int i = 0; i < input.Beyond.Count; i++)
            {
                var at = input.Beyond[i];
                if (grid.FenceClear(at.Easting, at.Northing) < wheelsKeep
                    || grid.FenceClear(at.Easting + Math.Sin(at.Heading) * rig.Wheelbase,
                                       at.Northing + Math.Cos(at.Heading) * rig.Wheelbase) < wheelsKeep) break;
                if (!ClearOfCrop(at)) continue;
                walked = i + 1;
                var prev = input.Start;
                for (int j = 0; j < walked; j++) { walkedM += GeometryMath.Distance(prev, input.Beyond[j]); prev = input.Beyond[j]; }
                start = input.Beyond[i];
                break;
            }
        }

        // An implement nearer the fence than the distance where the way starts (a pass along it)
        // keeps no less than it has there, as a manual U-turn.
        double fenceMargin = input.FenceMargin + GridSlack;
        if (input.FenceIsHard)
        {
            var pts = new Vec2[rig.MaxImplementPoints];
            int k = rig.ImplementPoints(rig.Seed(start), start, pts);
            double atStart = double.PositiveInfinity;
            for (int i = 0; i < k; i++) atStart = Math.Min(atStart, grid.FenceClear(pts[i].Easting, pts[i].Northing));
            if (atStart < fenceMargin) fenceMargin = Math.Max(input.Cell, atStart - 0.05);
        }

        var goals = input.Goals;
        var request = new HybridAStar.Request(start, goals.Select(g => g.Goal).ToList(), input.Radius, grid, rig,
            fenceMargin, input.FenceIsHard, input.HardMargin + GridSlack, rig.HalfTrack + GridSlack, input.MaxLength,
            // The grid's time is the search's too: a search takes the budget at most (Sourcery on fork #412).
            BudgetMs: Math.Max(0, input.BudgetMs - clock.ElapsedMilliseconds));
        HybridAStar.Result? result = null;
        string searchWhy = "no pass still to do near";
        if (request.Goals.Count > 0) result = HybridAStar.Search(request, ct, out searchWhy);

        // No way to a pass still to do: back along a pass already worked, to turn at its far end onto one
        // (phase 2b). A search of its own, with its own time: a way to a pass still to do is taken first
        // (the pass driven back along and the U-turn at its end are a long way round), and searched for in
        // one search the two ran together out of time: with no way to a pass still to do, the search went
        // round every corner of the headland before it got to the pass done (the pipeline tests' bay).
        // Said out of time when either ran out of it, so the step searches once more. Not after a search for a
        // pass still to do that ran out of its time: it did not find there is no way to one, and the step makes
        // it once more; that second search goes on back along a pass done when it runs out of time again
        // (BackAlongAfterTimeOut). Taken at once, the way back along a pass done was offered or driven with a
        // way to a pass still to do not looked for to the end (Sourcery on fork #463).
        bool searchOnceMore = HeadlandWaySearch.TimedOut(searchWhy) && !input.BackAlongAfterTimeOut;
        if (result == null && input.BackAlong is { Count: > 0 } back && searchWhy != "cancelled" && !searchOnceMore)
        {
            // A pass done keeps no less from a hard fence than its implement has on it: it was worked so
            // (a pass along the fence, as the tractor's own at the start). Each pass's own clearance holds on
            // that pass alone (HybridAStar.Goal.NearFenceMargin, the ground its implement covers there), and the
            // rest of the way keeps the U-turn distance as any way: given to the whole way, the way onto a pass
            // along the fence could run along it anywhere at that pass's clearance (Sourcery on fork #511). The
            // passes nearer the fence are searched apart, the others together first, all in the time of one
            // search (Sourcery on fork #463).
            var groups = back.GroupBy(g => BackMargin(g, fenceMargin, input, grid, rig)).OrderByDescending(m => m.Key).ToList();
            var backClock = System.Diagnostics.Stopwatch.StartNew();
            var whys = new List<string>(groups.Count);
            bool backOutOfTime = false;
            HybridAStar.Result? backResult = null;
            List<HeadlandWayGoal>? backGoals = null;
            foreach (var group in groups)
            {
                double left = request.BudgetMs - backClock.ElapsedMilliseconds;
                if (left <= 0)
                {
                    backOutOfTime = true;
                    whys.Add($"{HybridAStar.OutOfTime} before the passes nearer the fence");
                    break;
                }
                var these = group.ToList();
                backResult = HybridAStar.Search(request with
                {
                    Goals = these.Select(g => group.Key < fenceMargin ? g.Goal with { NearFenceMargin = group.Key } : g.Goal).ToList(),
                    BudgetMs = left,
                }, ct, out string w);
                whys.Add(groups.Count > 1 ? FormattableString.Invariant($"{w} ({group.Key:0.00} m off the fence)") : w);
                if (backResult != null) { backGoals = these; break; }
                if (w == "cancelled") break;
                if (HeadlandWaySearch.TimedOut(w)) { backOutOfTime = true; break; }
            }
            string backWhy = string.Join("; ", whys);
            if (backOutOfTime && !HeadlandWaySearch.TimedOut(backWhy)) backWhy = $"{HybridAStar.OutOfTime}: {backWhy}";
            if (backResult != null && backGoals != null)
            {
                result = backResult;
                goals = backGoals;
                searchWhy = $"{backWhy} (to a pass still to do: {searchWhy})";
            }
            else
            {
                searchWhy = HeadlandWaySearch.TimedOut(backWhy) && !HeadlandWaySearch.TimedOut(searchWhy)
                    ? $"{backWhy} back along a pass already worked (to a pass still to do: {searchWhy})"
                    : $"{searchWhy}; back along a pass already worked: {backWhy}";
            }
        }
        string gridSaid = grid.WorkedCells > 0
            ? FormattableString.Invariant($"grid {grid.Cols}x{grid.Rows}, {grid.WorkedCells * grid.Cell * grid.Cell / 10000:0.00} ha of the crop worked, in {gridMs} ms")
            : $"grid {grid.Cols}x{grid.Rows} in {gridMs} ms";
        why = walked > 0
            ? FormattableString.Invariant($"{searchWhy} (started {walkedM:0.0} m on along the pass, clear of the crop; {gridSaid})")
            : $"{searchWhy} ({gridSaid})";
        if (result == null) return null;

        // The tractor's pass up to where the way starts: the prefix, then the pass walked on past the
        // crop's room.
        int prefixCount = input.Prefix.Count + walked;
        var path = new List<Vec3>(prefixCount + result.Path.Count);
        path.AddRange(input.Prefix);
        if (walked > 0)
        {
            path.Add(input.Start);
            for (int j = 0; j < walked - 1; j++) path.Add(input.Beyond[j]);
        }
        path.AddRange(result.Path);
        var goal = goals[result.GoalIndex];
        // The ground the implement sweeps, looked at closely: the search and the cycle's check look at its points
        // a metre apart across it, and a narrow piece of crop between two of them was crossed (Sourcery on fork
        // #486). Here, on the search's thread, as the cycle's check would hold it up.
        // To the goal's pose and with it: the search holds the rig off the crop there too, and only the run into the
        // crop after it is on the pass (Sourcery on fork #525: the pose itself was left out). Stopped when the search
        // is cancelled: nobody waits for its way then.
        string? over;
        try
        {
            over = WayOverCrop(path, prefixCount, result.OnGoalAt, rig, input.Crop,
                input.Worked is { } covered ? covered.IsCovered : null, ct);
        }
        catch (OperationCanceledException)
        {
            why = "cancelled";
            return null;
        }
        if (over != null)
        {
            why = $"{over} ({gridSaid})";
            return null;
        }
        return new HeadlandWayFound(path, prefixCount, prefixCount + result.OnGoalAt, goal.Pass, goal.SameWay,
            result.Length, input.ExitToStart + walkedM, why, clock.ElapsedMilliseconds, result.Worked, goal.Then, goal.BackLine);
    }

    /// <summary>
    /// <see cref="ImplementOverCrop"/> for a way found: from where the way leaves the tractor's pass
    /// (<paramref name="prefixCount"/>) to the goal's pose, <paramref name="onGoalAt"/> points on, and that pose with
    /// it. The run into the crop after it is the pass the way leads onto, and is not looked at.
    /// </summary>
    internal static string? WayOverCrop(IReadOnlyList<Vec3> path, int prefixCount, int onGoalAt, RigFootprint rig,
        IReadOnlyList<Vec2> crop, Func<double, double, bool>? covered, System.Threading.CancellationToken ct = default) =>
        ImplementOverCrop(path, prefixCount, prefixCount + onGoalAt + 1, rig, crop, covered, ct);

    /// <summary>How far apart the implement's ground is looked at by <see cref="ImplementOverCrop"/> (m), across it
    /// and along the track of each of its points.</summary>
    internal const double SweptStep = 0.25;

    /// <summary>A point of the implement this far into the crop is the rig followed in other steps, not the crop
    /// (m): as the cycle's check of the way (<c>YouTurnCreationService.RigOverCrop</c>).</summary>
    private const double SweptSlack = 0.1;

    /// <summary>
    /// The ground the implement sweeps from <paramref name="from"/> to <paramref name="to"/> on the crop still to do
    /// (fork only): its edges (<see cref="RigFootprint.ImplementPoints"/>, a point a metre) filled in every
    /// <see cref="SweptStep"/> across, and each of those points followed from one pose of the path to the next every
    /// <see cref="SweptStep"/>, so no piece of crop wider than about half a metre lies between two points looked at.
    /// An implement with a body (a length from its front edge to its rear one) has its two sides followed the same
    /// way, and the ground under it looked at every <see cref="SweptStep"/> where the way starts: a piece of crop
    /// between the front and the rear edge, under the body at the start or come over from the side as the implement
    /// swings, lay between the edges' tracks (Sourcery on fork #525). A body comes over new ground only with its
    /// edges and sides, so the ground under it is looked at once, not at every pose.
    /// A point of crop worked (<paramref name="covered"/>, as the cycle's check judges it) or within
    /// <see cref="SweptSlack"/> of the crop's edge does not count. Null when the implement keeps off, else where it
    /// does not. Pure: the search's thread; <paramref name="ct"/> is looked at at every pose
    /// (<see cref="OperationCanceledException"/>).
    /// </summary>
    internal static string? ImplementOverCrop(IReadOnlyList<Vec3> path, int from, int to, RigFootprint rig,
        IReadOnlyList<Vec2> crop, Func<double, double, bool>? covered, System.Threading.CancellationToken ct = default)
    {
        to = Math.Min(to, path.Count);
        if (to <= from || from < 0 || crop.Count < 3 || PolygonSlabIndex.Build(crop) is not { } index) return null;
        int max = rig.MaxImplementPoints, perEdge = Math.Max(1, max / 3);
        // How many pieces between two points an edge has across, and between the front edge and the rear one:
        // from the implement's own measures, so every pose has the same points and each is followed from its own
        // place at the pose before.
        double width = Math.Max(0.0, rig.Tool.Width);
        int acrossParts = Parts(width / Math.Max(1, perEdge - 1));
        bool body = rig.HasBody;
        int bodyParts = body ? Parts(Math.Abs(rig.Tool.Length)) : 1;
        var pts = new Vec2[max];
        var now = new List<Vec2>(max * 5);
        var before = new List<Vec2>(max * 5);
        var front = new List<Vec2>(perEdge * 5);
        var rear = new List<Vec2>(perEdge * 5);
        var state = rig.Seed(path[from]);
        for (int i = from; i < to; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pose = path[i];
            if (i > from) state = rig.Advance(in state, pose);
            int k = rig.ImplementPoints(in state, pose, pts);
            now.Clear();
            for (int j = 0; j < k; j++)
            {
                now.Add(pts[j]);
                if ((j + 1) % perEdge == 0 || j + 1 >= k) continue; // the last point of its edge
                Between(pts[j], pts[j + 1], acrossParts, now);
            }
            bool hasRear = body && k >= 2 * perEdge; // the rear edge is the second one written
            if (hasRear)
            {
                // the body's two sides, from the front edge's ends to the rear edge's: followed from pose to pose as
                // the edges are, they are what comes over the ground beside the implement as it swings
                Between(pts[0], pts[perEdge], bodyParts, now);
                Between(pts[perEdge - 1], pts[2 * perEdge - 1], bodyParts, now);
            }
            bool track = before.Count == now.Count;
            for (int j = 0; j < now.Count; j++)
            {
                if (Over(now[j]) is { } at) return at;
                if (!track) continue;
                var a = before[j];
                var b = now[j];
                int n = (int)Math.Ceiling(Math.Sqrt(Sq(b.Easting - a.Easting) + Sq(b.Northing - a.Northing)) / SweptStep);
                for (int t = 1; t < n; t++)
                {
                    double f = (double)t / n;
                    if (Over(new Vec2(a.Easting + (b.Easting - a.Easting) * f, a.Northing + (b.Northing - a.Northing) * f)) is { } on)
                        return on;
                }
            }
            if (hasRear && bodyParts > 1 && !track)
            {
                // the ground under the body where the way starts (and at a pose whose points could not be followed
                // from the pose before): from each point of the front edge to its own on the rear one. After that
                // the body comes over new ground only with its edges and sides, which are followed.
                front.Clear();
                rear.Clear();
                for (int j = 0; j < perEdge; j++)
                {
                    front.Add(pts[j]);
                    rear.Add(pts[perEdge + j]);
                    if (j + 1 >= perEdge) continue;
                    Between(pts[j], pts[j + 1], acrossParts, front);
                    Between(pts[perEdge + j], pts[perEdge + j + 1], acrossParts, rear);
                }
                for (int j = 0; j < front.Count; j++)
                for (int t = 1; t < bodyParts; t++)
                {
                    double f = (double)t / bodyParts;
                    var a = front[j];
                    var b = rear[j];
                    if (Over(new Vec2(a.Easting + (b.Easting - a.Easting) * f, a.Northing + (b.Northing - a.Northing) * f)) is { } under)
                        return under;
                }
            }
            (before, now) = (now, before);
        }
        return null;

        string? Over(Vec2 p)
        {
            if (!index.Contains(p.Easting, p.Northing)) return null;
            if (covered != null && WorkedGround.Painted(covered, p.Easting, p.Northing, WorkedGround.PivotPatch) >= WorkedGround.UnderThePivot)
                return null;
            double depth = double.MaxValue;
            for (int a = 0, b = crop.Count - 1; a < crop.Count; b = a++)
                depth = Math.Min(depth, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                    crop[b].Easting, crop[b].Northing, crop[a].Easting, crop[a].Northing));
            return depth <= SweptSlack ? null
                : FormattableString.Invariant($"the implement over the crop{(covered != null ? " still to do" : "")} at {p.Easting:F1},{p.Northing:F1}, between the points the search looked at");
        }

        // The pieces of SweptStep at most a length is cut in (a hair under a whole number of steps is that number).
        static int Parts(double length) => Math.Max(1, (int)Math.Ceiling(length / SweptStep - 1e-6));

        static void Between(Vec2 a, Vec2 b, int n, List<Vec2> into)
        {
            for (int t = 1; t < n; t++)
            {
                double f = (double)t / n;
                into.Add(new Vec2(a.Easting + (b.Easting - a.Easting) * f, a.Northing + (b.Northing - a.Northing) * f));
            }
        }

        static double Sq(double x) => x * x;
    }

    /// <summary>
    /// How far a way back along pass done <paramref name="g"/> keeps the implement from a hard fence (phase 2b):
    /// <paramref name="fenceMargin"/>, or less where the implement on that pass is nearer (where the way
    /// reaches it and on the run into the crop), as it was worked.
    /// </summary>
    private static double BackMargin(HeadlandWayGoal g, double fenceMargin, HeadlandWayInput input, FreeSpaceGrid grid, RigFootprint rig)
    {
        if (!input.FenceIsHard) return fenceMargin;
        double margin = fenceMargin;
        var pts = new Vec2[rig.MaxImplementPoints];
        for (int t = -1; t < g.Goal.Tail.Count; t++)
        {
            var at = t < 0 ? g.Goal.Pose : g.Goal.Tail[t];
            int k = rig.ImplementPoints(rig.Seed(at), at, pts);
            for (int i = 0; i < k; i++)
            {
                double c = grid.FenceClear(pts[i].Easting, pts[i].Northing);
                if (c < margin) margin = Math.Max(input.Cell, c - 0.05);
            }
        }
        return margin;
    }
}

/// <summary>
/// The way through the headland at a dead end (fork only): the search's input made, and the way found
/// checked again. Thread: both run on the GPS cycle's worker, as the rest of the planner; the input
/// is copies of the outlines and settings, handed to the search on the thread pool
/// (<see cref="HeadlandWaySearch"/>), which reads nothing of this service.
/// </summary>
public partial class YouTurnCreationService
{
    /// <summary>The search for a way through the headland starts this far before the crop ends at most (m).</summary>
    public const double HeadlandWaySearchFrom = 80.0;

    /// <summary>Why nothing is looked for yet: the crop's end is further than <see cref="HeadlandWaySearchFrom"/> ahead.</summary>
    public const string HeadlandWayEndNotNear = "the crop's end is not near ahead";

    /// <summary>A pass this many either side of the tractor's may be gone to.</summary>
    public const int HeadlandWayPassReach = 8;

    /// <summary>A way longer than this is not driven (m).</summary>
    public const double HeadlandWayMaxLength = 600.0;

    /// <summary>Added to a way's length for each pass further than the nearest one (m): of two ways
    /// about as long, the nearer pass.</summary>
    private const double HeadlandWayPassBias = 5.0;

    /// <summary>Past the crop's end, the way starts this much further than the implement reaches behind the pivot (m).</summary>
    private const double HeadlandWayStartClear = 0.5;

    /// <summary>The way may start up to this much further on along the pass, where the rig is clear of the crop (m).</summary>
    private const double HeadlandWayStartWalk = 40.0;

    /// <summary>
    /// The search for a way through the headland at a dead end (fork only): no U-turn fits at the end
    /// of the pass ahead, so the way goes on along the pass past the crop's end, through the headland,
    /// and into a pass still to do at its start, forward only. Made on the GPS cycle's thread; null when
    /// there is nothing to search for (the crop's end not ahead within <see cref="HeadlandWaySearchFrom"/>,
    /// no pass still to do near). <paramref name="why"/> says which.
    /// </summary>
    /// <param name="pivot">The tractor's pivot, heading in radians.</param>
    /// <param name="passFor">A pass line, extended past both ends, in the track's own order, for
    /// driving along the track's direction (true) or against it.</param>
    /// <param name="stillToDo">Whether a pass is still to do entered at a pose (the snake's tests).</param>
    /// <param name="worked">The coverage map's bits, taken on this thread for the search to read (phase 2:
    /// the way may cross the crop they show worked). Null: the headland only.</param>
    /// <param name="backAlong">Passes already worked may be driven back along, to turn at their far end onto
    /// a pass still to do (phase 2b, <see cref="BackAlongGoals"/>): not from a pass driven back along
    /// already, nor without the job's map (<paramref name="worked"/>).</param>
    public HeadlandWayInput? PrepareHeadlandWay(Vec3 pivot, int passNumber, bool sameWayNow,
        Func<int, bool, IReadOnlyList<Vec3>?> passFor, Func<int, Vec3, bool> stillToDo,
        IReadOnlyList<Vec3> headlandLine, Boundary boundary, double budgetMs, out string why,
        CoverageBits? worked = null, bool backAlong = false)
    {
        var config = _configStore;
        var outer = boundary.OuterBoundary;
        if (outer == null || !outer.IsValid || headlandLine.Count < 3) { why = "no field"; return null; }

        // Where the crop ends ahead on the tractor's pass.
        var here = passFor(passNumber, sameWayNow) is { Count: >= 2 } p0 ? EntryLine.Build(p0, reverse: !sameWayNow) : null;
        if (here == null) { why = "no pass"; return null; }
        here.Project(pivot.Easting, pivot.Northing, out double tractorS, out _, out _);
        double? exitS = here.FindExit(headlandLine, tractorS);
        if (exitS is not { } exit || exit - tractorS > HeadlandWaySearchFrom) { why = HeadlandWayEndNotNear; return null; }

        var tool = BuildToolGeometry(config);
        var rig = new RigFootprint(tool, config.Vehicle.TrackWidth, config.Vehicle.Wheelbase);
        double behind = ImplementBehind(rig);
        double startS = exit + Math.Max(0.0, behind) + HeadlandWayStartClear;
        if (startS <= tractorS + 0.5) { why = "past the crop's end"; return null; }
        var startPt = here.PointAt(startS);
        var start = new Vec3(startPt.Easting, startPt.Northing, here.HeadingAt(startS));
        var prefix = new List<Vec3>((int)((startS - tractorS) / LineEntrySpacing) + 2);
        for (double s = tractorS; s < startS - 1e-6; s += LineEntrySpacing)
        {
            var p = here.PointAt(s);
            prefix.Add(new Vec3(p.Easting, p.Northing, here.HeadingAt(s)));
        }
        var beyond = new List<Vec3>((int)(HeadlandWayStartWalk / LineEntrySpacing) + 1);
        for (double s = startS + LineEntrySpacing; s <= startS + HeadlandWayStartWalk + 1e-6; s += LineEntrySpacing)
        {
            var p = here.PointAt(s);
            beyond.Add(new Vec3(p.Easting, p.Northing, here.HeadingAt(s)));
        }

        // The passes still to do near, each way, at the start nearest where the way starts.
        double frontReach = RigGeometry.Mount(config.Tool) == ToolMount.FrontFixed
            ? Math.Abs(RigGeometry.AttachX(config.Vehicle, config.Tool)) : 0.0;
        double lead = Math.Max(0.0, config.Guidance.LineEntryStraight) + frontReach;
        var goals = new List<HeadlandWayGoal>();
        for (int k = 1; k <= HeadlandWayPassReach; k++)
            foreach (int pass in new[] { passNumber - k, passNumber + k })
                foreach (bool sameWay in new[] { true, false })
                {
                    if (passFor(pass, sameWay) is not { Count: >= 2 } pts) continue;
                    var line = EntryLine.Build(pts, reverse: !sameWay);
                    if (line == null || line.NearestEntry(headlandLine, start) is not { } entryS) continue;
                    double goalS = entryS - lead;
                    var gp = line.PointAt(goalS);
                    var goalPose = new Vec3(gp.Easting, gp.Northing, line.HeadingAt(goalS));
                    if (GeometryMath.Distance(goalPose.Easting, goalPose.Northing, start.Easting, start.Northing) > HeadlandWayMaxLength / 2)
                        continue;
                    if (!stillToDo(pass, goalPose)) continue;
                    goals.Add(new HeadlandWayGoal(pass, sameWay,
                        new HybridAStar.Goal(goalPose, HeadlandWayPassBias * (k - 1), GoalTail(line, goalS, entryS))));
                }
        var back = backAlong && worked != null
            ? BackAlongGoals(passNumber, sameWayNow, start, lead, passFor, stillToDo, headlandLine,
                config.ActualToolWidth - config.Tool.Overlap, worked)
            : null;
        if (goals.Count == 0 && back is not { Count: > 0 }) { why = "no pass still to do near"; return null; }

        // The obstacles as a turn keeps out of them: the pivot outside a U-turn obstacle's turn line
        // (the implement's reach more for a hard one) and a Go around obstacle's room; the implement
        // the U-turn distance off a hard one. Those driven through are left out.
        double distance = Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary);
        bool passesOverLow = config.Tool.MayPassOverLowObstacles;
        var promoted = _goAround.CurrentBlocked;
        double roundRoom = GoAroundRoom(config);
        var obstacles = new List<GridObstacle>();
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
        {
            var inner = boundary.InnerBoundaries[i];
            if (!inner.IsValid || inner.IsDriveThrough) continue;
            bool hard = inner.IsHardForImplement(passesOverLow);
            bool turnAt = inner.AtObstacle == ObstacleAction.Turn || promoted.Contains(i);
            double room = turnAt ? distance + (hard ? HardReach(config) : 0) : roundRoom;
            obstacles.Add(new GridObstacle(inner.Points.Select(q => new Vec2(q.Easting, q.Northing)).ToArray(), room, hard));
        }

        var fence = outer.Points.Select(q => new Vec2(q.Easting, q.Northing)).ToArray();
        var crop = headlandLine.Select(q => new Vec2(q.Easting, q.Northing)).ToArray();
        double minE = fence.Min(q => q.Easting) - 3, maxE = fence.Max(q => q.Easting) + 3;
        double minN = fence.Min(q => q.Northing) - 3, maxN = fence.Max(q => q.Northing) + 3;
        why = back is { Count: > 0 } ? $"{goals.Count} goals, {back.Count} back along a pass already worked" : $"{goals.Count} goals";
        return new HeadlandWayInput(passNumber, sameWayNow, prefix, start, startS - exit, beyond, goals, fence, crop, obstacles,
            minE, minN, maxE, maxN, HeadlandWaySearch.CellFor(minE, minN, maxE, maxN),
            tool, config.Vehicle.TrackWidth, config.Vehicle.Wheelbase,
            Math.Max(config.Guidance.UTurnRadius, MinManualTurnRadius),
            outer.IsHard, distance, distance, HeadlandWayMaxLength, budgetMs, worked, back);
    }

    /// <summary>The run onto a pass after a goal: straight on from <paramref name="goalS"/> into the crop,
    /// <see cref="LineEntryRunOn"/> past where it enters it.</summary>
    private static List<Vec3> GoalTail(EntryLine line, double goalS, double entryS)
    {
        var tail = new List<Vec3>();
        for (double s = goalS + LineEntrySpacing; s < entryS + LineEntryRunOn + 1e-9; s += LineEntrySpacing)
        {
            var tp = line.PointAt(s);
            tail.Add(new Vec3(tp.Easting, tp.Northing, line.HeadingAt(s)));
        }
        return tail;
    }

    /// <summary>Of a pass driven back along, at least this share of its metres in the crop are worked (phase 2b):
    /// a pass worked has its middle painted all along but where its sections were off (round a tree).</summary>
    private const double BackAlongWorkedShare = 0.9;

    /// <summary>A pass driven back along from <paramref name="fromS"/> to <paramref name="toS"/> on it, a point a metre.</summary>
    private static List<Vec2> PointsAlong(EntryLine line, double fromS, double toS)
    {
        var points = new List<Vec2>(Math.Max(1, (int)(toS - fromS) + 1));
        for (double s = fromS; s <= toS; s += 1.0) points.Add(line.PointAt(s));
        return points;
    }

    /// <summary>
    /// A pass driven back along is worked (phase 2b): the ground under the tractor's middle worked as the way over
    /// passes worked takes it (<see cref="WorkedGround.UnderThePivot"/> of the points round it painted) at
    /// <see cref="BackAlongWorkedShare"/> of its metres (<paramref name="line"/>, a point a metre) or more.
    /// </summary>
    private static bool WorkedAlong(IReadOnlyList<Vec2> line, Func<double, double, bool> covered)
    {
        int painted = 0;
        foreach (var p in line)
            if (WorkedGround.Painted(covered, p.Easting, p.Northing, WorkedGround.PivotPatch) >= WorkedGround.UnderThePivot)
                painted++;
        return line.Count > 0 && painted >= BackAlongWorkedShare * line.Count;
    }

    /// <summary>
    /// The passes already worked a way may lead onto to drive back along (phase 2b; fork only): the
    /// tractor's own pass and those up to <see cref="HeadlandWayPassReach"/> either side, driven the
    /// other way, entered at this end, not still to do there, and each with a pass still to do at its
    /// far end for the U-turn there (<see cref="FarEndTarget"/>), searched for only when no way leads to a
    /// pass still to do (<see cref="HeadlandWaySearch"/>). A way can use worked ground wider than
    /// the implement (phase 2), not run back along one pass exactly the implement's width, whose ends
    /// hang over the passes beside at once; driven back along on its line, the implement is on that
    /// pass. Renato's idea (14 Nov 2026, Casa, 3R going south with no U-turn at the end): "podia ser 2R",
    /// back north on the pass done beside it and the U-turn at the north end.
    /// </summary>
    private static List<HeadlandWayGoal> BackAlongGoals(int passNumber, bool sameWayNow, Vec3 start, double lead,
        Func<int, bool, IReadOnlyList<Vec3>?> passFor, Func<int, Vec3, bool> stillToDo,
        IReadOnlyList<Vec3> headlandLine, double spacing, CoverageBits worked)
    {
        var goals = new List<HeadlandWayGoal>();
        bool backWay = !sameWayNow;
        for (int k = 0; k <= HeadlandWayPassReach; k++)
            foreach (int pass in k == 0 ? new[] { passNumber } : new[] { passNumber - k, passNumber + k })
            {
                if (passFor(pass, backWay) is not { Count: >= 2 } pts) continue;
                var line = EntryLine.Build(pts, reverse: !backWay);
                if (line == null || line.NearestEntry(headlandLine, start) is not { } entryS) continue;
                double goalS = entryS - lead;
                var gp = line.PointAt(goalS);
                var goalPose = new Vec3(gp.Easting, gp.Northing, line.HeadingAt(goalS));
                if (GeometryMath.Distance(goalPose.Easting, goalPose.Northing, start.Easting, start.Northing) > HeadlandWayMaxLength / 2)
                    continue;
                if (stillToDo(pass, goalPose)) continue; // a way onto it is a way to a pass still to do
                if (line.FindExit(headlandLine, entryS + 1.0) is not { } farS) continue;
                // Worked from end to end: not still to do at this end is also a pass worked on the whole (half
                // painted) or only its piece here, and driven back along it the rest of its crop still to do
                // was crossed, the operator told it was worked (Sourcery on fork #463).
                var backLine = PointsAlong(line, entryS, farS);
                if (!WorkedAlong(backLine, worked.IsCovered)) continue;
                var fe = line.PointAt(farS);
                if (FarEndTarget(passNumber, sameWayNow, pass, new Vec3(fe.Easting, fe.Northing, line.HeadingAt(farS)),
                        passFor, stillToDo, headlandLine, spacing) is not { } then) continue;
                goals.Add(new HeadlandWayGoal(pass, backWay,
                    new HybridAStar.Goal(goalPose, HeadlandWayPassBias * k, GoalTail(line, goalS, entryS)), then, backLine));
            }
        return goals;
    }

    /// <summary>
    /// The pass the U-turn at the far end of <paramref name="backPass"/> goes onto (phase 2b): still to do
    /// there, driven the tractor's way now (a U-turn's), entered at that end, up to
    /// <see cref="HeadlandWayPassReach"/> from <paramref name="backPass"/>; of those the nearest to the
    /// tractor's pass, where the work is, and of two as near the one further from <paramref name="backPass"/>,
    /// the way the work goes. Null when there is none.
    /// </summary>
    private static int? FarEndTarget(int passNumber, bool sameWayNow, int backPass, Vec3 farEnd,
        Func<int, bool, IReadOnlyList<Vec3>?> passFor, Func<int, Vec3, bool> stillToDo,
        IReadOnlyList<Vec3> headlandLine, double spacing)
    {
        int? best = null;
        int bestFromTractor = int.MaxValue, bestFromBack = -1;
        for (int j = 1; j <= HeadlandWayPassReach; j++)
            foreach (int pass in new[] { backPass - j, backPass + j })
            {
                int fromTractor = Math.Abs(pass - passNumber);
                if (fromTractor > bestFromTractor || (fromTractor == bestFromTractor && j <= bestFromBack)) continue;
                if (passFor(pass, sameWayNow) is not { Count: >= 2 } pts) continue;
                var line = EntryLine.Build(pts, reverse: !sameWayNow);
                if (line == null || line.NearestEntry(headlandLine, farEnd) is not { } entryS) continue;
                var ep = line.PointAt(entryS);
                // Its entry at that end of the field, not at the other.
                if (GeometryMath.Distance(ep.Easting, ep.Northing, farEnd.Easting, farEnd.Northing) > j * Math.Max(spacing, 1.0) + 30.0)
                    continue;
                if (!stillToDo(pass, new Vec3(ep.Easting, ep.Northing, line.HeadingAt(entryS)))) continue;
                best = pass;
                bestFromTractor = fromTractor;
                bestFromBack = j;
            }
        return best;
    }

    /// <summary>How far the implement reaches behind the pivot, driven straight (m; negative when it is all ahead).</summary>
    private static double ImplementBehind(RigFootprint rig)
    {
        var at = new Vec3(0, 0, 0);
        var pts = new Vec2[rig.MaxImplementPoints];
        int k = rig.ImplementPoints(rig.Seed(at), at, pts);
        double minN = double.PositiveInfinity;
        for (int i = 0; i < k; i++) minN = Math.Min(minN, pts[i].Northing);
        return double.IsFinite(minN) ? -minN : 0.0;
    }

    /// <summary>A point of the implement or a rear wheel this far into the crop is the rig followed in
    /// steps other than the search's (m), not the crop.</summary>
    private const double OverCropSlack = 0.1;

    /// <summary>
    /// The implement and the wheels of a way found, on the real headland line and the map (fork
    /// only): the search keeps them off the crop still to do on its grid, and the check of the pivot
    /// alone let the implement over it where the crop's edge runs between the grid's cells (Sourcery on
    /// fork #412). Followed from where the way leaves the pass to where it is on the next one, the
    /// implement as the search seeds it there; over worked crop as the pivot is
    /// (<see cref="WorkedGround.UnderThePivot"/>). The front wheels too (Sourcery on fork #461), but on the
    /// pass the way leads onto (<see cref="RigFootprint.OnPassOf"/> its first point there): they come onto
    /// it a wheelbase before the pivot does. Only the points from <paramref name="judgeFrom"/> on are judged,
    /// the rig still followed from where the way leaves the pass. Null when it keeps off, else what is over
    /// the crop.
    /// </summary>
    private string? RigOverCrop(HeadlandWayFound way, IReadOnlyList<Vec3> headlandLine, Func<double, double, bool>? isPointCovered,
        int judgeFrom = 0)
    {
        if (way.OnPassFrom <= way.PrefixCount || PolygonSlabIndex.Build(headlandLine) is not { } crop) return null;
        var config = _configStore;
        var rig = new RigFootprint(BuildToolGeometry(config), config.Vehicle.TrackWidth, config.Vehicle.Wheelbase);
        var pts = new Vec2[rig.MaxImplementPoints + 4];
        var path = way.Path;
        var goal = path[Math.Min(way.OnPassFrom, path.Count - 1)];
        var state = rig.Seed(path[way.PrefixCount]);
        for (int i = way.PrefixCount; i < way.OnPassFrom; i++)
        {
            var pose = path[i];
            if (i > way.PrefixCount) state = rig.Advance(in state, pose);
            if (i < judgeFrom) continue; // driven already: followed, not judged
            int k = rig.ImplementPoints(in state, pose, pts);
            int wheels = k;
            var (rr, rl, fr, fl) = rig.Wheels(pose);
            pts[k++] = rr;
            pts[k++] = rl;
            int front = k;
            pts[k++] = fr;
            pts[k++] = fl;
            for (int j = 0; j < k; j++)
            {
                var p = pts[j];
                if (!crop.Contains(p.Easting, p.Northing)) continue;
                if (j >= front && rig.OnPassOf(goal, p.Easting, p.Northing, RigFootprint.GoalPassSlack)) continue;
                if (isPointCovered != null
                    && WorkedGround.Painted(isPointCovered, p.Easting, p.Northing, WorkedGround.PivotPatch) >= WorkedGround.UnderThePivot)
                    continue;
                if (DepthIn(headlandLine, p) <= OverCropSlack) continue;
                return FormattableString.Invariant(
                    $"{(j >= front ? "a front wheel" : j >= wheels ? "a rear wheel" : "the implement")} over the crop{(isPointCovered != null ? " still to do" : "")} at {p.Easting:F1},{p.Northing:F1}");
            }
        }
        return null;

        static double DepthIn(IReadOnlyList<Vec3> ring, Vec2 p)
        {
            double best = double.MaxValue;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
                best = Math.Min(best, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                    ring[j].Easting, ring[j].Northing, ring[i].Easting, ring[i].Northing));
            return best;
        }
    }

    /// <summary>What a way onto a pass done may come nearer a hard fence than the implement is on that pass (m): the
    /// search measures both on its grid, one distance for every point of a cell, and keeps the way 0.05 m off
    /// what it measured on the pass (<see cref="HeadlandWaySearch"/>). A way it found that this refuses is no
    /// way, as any refused here.</summary>
    private const double BackAlongFenceSlack = 0.35;

    /// <summary>
    /// How far the implement is from a hard outer fence on the pass a way leads onto (phase 2b): set straight
    /// on it, as the search seeds it, from where the way reaches it to the end of its run into the crop. Null
    /// with no hard fence.
    /// </summary>
    private double? OnPassFenceClear(HeadlandWayFound way, Boundary boundary)
    {
        var outer = boundary.OuterBoundary;
        if (outer == null || !outer.IsValid || !outer.IsHard || way.OnPassFrom >= way.Path.Count) return null;
        var config = _configStore;
        var rig = new RigFootprint(BuildToolGeometry(config), config.Vehicle.TrackWidth, config.Vehicle.Wheelbase);
        var pts = new Vec2[rig.MaxImplementPoints];
        var ring = outer.Points;
        double clear = double.PositiveInfinity;
        for (int i = way.OnPassFrom; i < way.Path.Count; i++)
        {
            var at = way.Path[i];
            int k = rig.ImplementPoints(rig.Seed(at), at, pts);
            for (int j = 0; j < k; j++)
            {
                var p = pts[j];
                double d = double.PositiveInfinity;
                for (int a = 0, b = ring.Count - 1; a < ring.Count; b = a++)
                    d = Math.Min(d, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                        ring[b].Easting, ring[b].Northing, ring[a].Easting, ring[a].Northing));
                if (!outer.IsPointInside(p.Easting, p.Northing)) d = 0.0;
                clear = Math.Min(clear, d);
            }
        }
        return double.IsFinite(clear) ? clear : null;
    }

    /// <summary>
    /// A way onto a pass done nearer a hard fence than the U-turn distance (phase 2b), off that pass: the implement's
    /// corners outside the ground it covers on the pass (<see cref="RigFootprint.InPassBand"/> from where the way
    /// reaches it to the end of its run into the crop) keep the U-turn distance, as on any way, or, where the
    /// implement is already nearer than that where the way starts, as a manual U-turn keeps it
    /// (<see cref="SweepKeepsToFence"/>). Held to the pass's clearance all along, the way onto a pass along a fence
    /// could run along any fence as near (Sourcery on fork #511). <paramref name="intrusion"/>: how far the worst
    /// corner is inside the distance.
    /// </summary>
    private bool OffThePassDoneKeepsFence(HeadlandWayFound way, Boundary boundary, out double intrusion)
    {
        intrusion = 0.0;
        var outer = boundary.OuterBoundary;
        var path = way.Path;
        if (outer == null || !outer.IsValid || !outer.IsHard || path.Count < 2 || way.OnPassFrom >= path.Count) return true;
        var config = _configStore;
        double margin = Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary);
        var tool = BuildToolGeometry(config);
        var rig = new RigFootprint(tool, config.Vehicle.TrackWidth, config.Vehicle.Wheelbase);
        var swept = ImplementSweptPath.Compute(path, tool);
        var goal = path[way.OnPassFrom];
        var end = path[^1];
        double tailAlong = (end.Easting - goal.Easting) * Math.Sin(goal.Heading) + (end.Northing - goal.Northing) * Math.Cos(goal.Heading);
        var ring = outer.Points;
        var corners = new[] { swept.FrontLeft, swept.FrontRight, swept.RearLeft, swept.RearRight };

        // Where the implement is where the way starts (the tractor: the path's first point).
        var atStart = new double[corners.Length];
        bool clearAtStart = true;
        for (int c = 0; c < corners.Length; c++)
        {
            atStart[c] = corners[c].Count > 0 ? Into(corners[c][0]) : double.NegativeInfinity;
            if (atStart[c] > 0.0) clearAtStart = false;
        }
        double worst = double.NegativeInfinity;
        bool keeps = true;
        for (int c = 0; c < corners.Length; c++)
            for (int i = 1; i < corners[c].Count; i++)
            {
                var p = corners[c][i];
                if (rig.InPassBand(goal, tailAlong, p.Easting, p.Northing, RigFootprint.GoalPassSlack)) continue;
                double into = Into(p);
                worst = Math.Max(worst, into);
                if (clearAtStart ? into > 0.0 : into > Math.Max(margin, atStart[c] + ManualTurnFenceSlack)) keeps = false;
            }
        intrusion = double.IsFinite(worst) ? worst : 0.0;
        return keeps;

        // How far the point is inside the U-turn distance from the fence (over it: across the fence).
        double Into(Vec3 p)
        {
            double edge = double.PositiveInfinity;
            for (int a = 0, b = ring.Count - 1; a < ring.Count; b = a++)
                edge = Math.Min(edge, GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                    ring[b].Easting, ring[b].Northing, ring[a].Easting, ring[a].Northing));
            return outer.IsPointInside(p.Easting, p.Northing) ? margin - edge : margin + edge;
        }
    }

    /// <summary>
    /// A way found checked again on the real outlines, on the GPS cycle's thread (fork only): from where
    /// it leaves the pass to where it is on the next one, through the headland, or over the crop only
    /// where the coverage map has it worked (phase 2, <paramref name="isPointCovered"/>: the tractor's
    /// middle over ground <see cref="WorkedGround.UnderThePivot"/> of 25 points painted round it; null,
    /// the headland only), the implement and the wheels off the crop still to do too
    /// (<see cref="RigOverCrop"/>), in the field and out of every obstacle not driven through, the implement off
    /// a hard fence as a manual U-turn keeps it, and clear of the obstacles as a turn.
    /// <paramref name="why"/> names the check that failed. <paramref name="judgeFrom"/>, a way being driven
    /// checked again when the worked area changed (<see cref="Pipeline.HeadlandWayStep"/>): the point the
    /// tractor is at, before which the crop is not judged, as the ground it crossed was worked when it crossed
    /// it (Sourcery on fork #509); the fence and the obstacles, which the worked area does not change, are
    /// checked on the whole way as when it was taken.
    /// </summary>
    public bool HeadlandWayFits(HeadlandWayFound way, IReadOnlyList<Vec3> headlandLine, Boundary boundary, out string why,
        Func<double, double, bool>? isPointCovered = null, int judgeFrom = 0)
    {
        var path = way.Path;
        for (int i = Math.Max(way.PrefixCount, judgeFrom); i < way.OnPassFrom; i++)
        {
            if (!GeometryMath.IsPointInPolygon(headlandLine, path[i].Easting, path[i].Northing)) continue;
            if (isPointCovered == null)
            { why = "it crosses the crop"; return false; }
            if (WorkedGround.Painted(isPointCovered, path[i].Easting, path[i].Northing, WorkedGround.PivotPatch) < WorkedGround.UnderThePivot)
            {
                why = FormattableString.Invariant($"it crosses crop still to do at {path[i].Easting:F1},{path[i].Northing:F1}");
                return false;
            }
        }
        if (RigOverCrop(way, headlandLine, isPointCovered, judgeFrom) is { } over) { why = over; return false; }
        // The pass driven back along is still worked on the job's map, end to end as when the way was found: the
        // search read the map as it was, and a job begun or replaced since has it to do (Sourcery on fork #511).
        if (way.Then != null)
        {
            if (isPointCovered == null) { why = "no job's map to show the pass to drive back along is worked"; return false; }
            if (way.BackLine is not { Count: > 0 } backLine || !WorkedAlong(backLine, isPointCovered))
            { why = "the pass to drive back along is no longer worked end to end"; return false; }
        }
        if (LeavesField(path, boundary)) { why = "it leaves the field or enters an obstacle"; return false; }
        // A pass done driven back along keeps no less from a hard fence than its implement has on it, and the
        // way onto it as much, as the search keeps it (HeadlandWaySearch.BackMargin): held to the U-turn
        // distance here, a way found onto a pass along the fence was always refused (Sourcery on fork #463).
        // That clearance is the pass's alone: the rest of the way keeps the U-turn distance, as any way
        // (OffThePassDoneKeepsFence; Sourcery on fork #511).
        double fenceMargin = Math.Max(0.0, _configStore.Guidance.UTurnDistanceFromBoundary);
        bool nearerOnPass = false;
        if (way.Then != null && OnPassFenceClear(way, boundary) is { } onPass && onPass < fenceMargin)
        {
            fenceMargin = Math.Max(0.0, onPass - BackAlongFenceSlack);
            nearerOnPass = true;
        }
        if (!ManualTurnClearsHardBoundary(path, boundary, _configStore, out double intrusion, keep: fenceMargin)
            || (nearerOnPass && !OffThePassDoneKeepsFence(way, boundary, out intrusion)))
        { why = $"the implement comes {intrusion:F2} m within the hard boundary's distance"; return false; }
        if (!ClearsTurnObstacles(path, boundary, _configStore, out int inner, promoted: _goAround.CurrentBlocked, arcFrom: way.PrefixCount))
        { why = $"it comes too near Inner {inner + 1}"; return false; }
        why = "";
        return true;
    }
}
