// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Services.PathPlanning;

/// <summary>Where a trailed implement is, carried along a way being searched (fork only): its pivot
/// and, for a TBT tool, the tank's. A fixed implement needs none.</summary>
public readonly record struct RigState(double ToolE, double ToolN, double TankE, double TankN);

/// <summary>
/// The tractor and its implement as a way through the headland is searched for (fork only): the
/// tractor's track and wheelbase, the implement placed as <see cref="ImplementSweptPath"/> places it
/// (the same hitch points; a trailed implement follows its tow point, Torriem's rule, so it is
/// carried from one pose to the next in a <see cref="RigState"/>, and is held at its largest angle to the
/// tractor, <see cref="ToolGeometry.MaxAngle"/>, as the map holds it: Sourcery on fork #439). Immutable.
/// </summary>
public sealed class RigFootprint
{
    private const double TwoPi = 2 * Math.PI;

    public ToolGeometry Tool { get; }
    public double HalfTrack { get; }
    public double Wheelbase { get; }

    public RigFootprint(ToolGeometry tool, double trackWidth, double wheelbase)
    {
        Tool = tool;
        HalfTrack = Math.Max(0.0, trackWidth) / 2;
        Wheelbase = Math.Max(0.0, wheelbase);

        // The implement's reach from the pivot driven straight north: along is northing, across easting.
        var at = new Vec3(0, 0, 0);
        var pts = new Vec2[MaxImplementPoints];
        int k = ImplementPoints(Seed(at), at, pts);
        for (int i = 0; i < k; i++)
        {
            _reachBehind = Math.Max(_reachBehind, -pts[i].Northing);
            _reachAhead = Math.Max(_reachAhead, pts[i].Northing);
            _reachSide = Math.Max(_reachSide, Math.Abs(pts[i].Easting));
        }
    }

    private readonly double _reachBehind, _reachAhead, _reachSide;

    private bool Trailed => Tool.Mount is ToolMount.Trailing or ToolMount.TBT;

    /// <summary>The rig driven straight up to <paramref name="pose"/>: a trailed implement right behind.</summary>
    public RigState Seed(Vec3 pose)
    {
        var hitch = Along(pose, Tool.AttachX);
        if (Tool.Mount == ToolMount.TBT)
        {
            var tank = Behind(hitch, pose.Heading, Tool.TankTrailingHitchLength);
            var tool = Behind(tank, pose.Heading, Tool.TrailingHitchLength);
            return new RigState(tool.Easting, tool.Northing, tank.Easting, tank.Northing);
        }
        var t = Behind(hitch, pose.Heading, Tool.TrailingHitchLength);
        return new RigState(t.Easting, t.Northing, 0, 0);
    }

    /// <summary>The rig once the pivot has moved on to <paramref name="pose"/> from where <paramref name="s"/> left it.</summary>
    public RigState Advance(in RigState s, Vec3 pose)
    {
        if (!Trailed) return s;
        var hitch = Along(pose, Tool.AttachX);
        if (Tool.Mount == ToolMount.TBT)
        {
            double tankHeading = RigGeometry.HoldTrailedAngle(DirectionFrom(s.TankE, s.TankN, hitch, pose.Heading), pose.Heading, Tool.MaxAngle);
            var tank = Behind(hitch, tankHeading, Tool.TankTrailingHitchLength);
            double toolHeading = DirectionFrom(s.ToolE, s.ToolN, tank, tankHeading);
            var tool = Behind(tank, toolHeading, Tool.TrailingHitchLength);
            return new RigState(tool.Easting, tool.Northing, tank.Easting, tank.Northing);
        }
        double heading = RigGeometry.HoldTrailedAngle(DirectionFrom(s.ToolE, s.ToolN, hitch, pose.Heading), pose.Heading, Tool.MaxAngle);
        var p = Behind(hitch, heading, Tool.TrailingHitchLength);
        return new RigState(p.Easting, p.Northing, 0, 0);
    }

    /// <summary>
    /// The implement's points to keep clear, for the pivot at <paramref name="pose"/> and a trailed
    /// implement where <paramref name="s"/> has it: its body's front and rear edges and its working
    /// line, a point at least every metre across. Returns how many were written to <paramref name="into"/>.
    /// </summary>
    public int ImplementPoints(in RigState s, Vec3 pose, Vec2[] into)
    {
        double heading = pose.Heading;
        Vec3 attachment, center;
        double toolHeading;
        var hitch = Along(pose, Tool.AttachX);
        switch (Tool.Mount)
        {
            case ToolMount.Trailing:
                // Held as Advance holds it, and placed from the pin so the drawbar's length is kept when it is.
                toolHeading = RigGeometry.HoldTrailedAngle(DirectionFrom(s.ToolE, s.ToolN, hitch, heading), heading, Tool.MaxAngle);
                attachment = Behind(hitch, toolHeading, Tool.TrailingHitchLength);
                center = Behind(attachment, toolHeading, Tool.TrailingToolToPivotLength);
                break;
            case ToolMount.TBT:
                toolHeading = DirectionFrom(s.ToolE, s.ToolN, new Vec3(s.TankE, s.TankN, 0), heading);
                attachment = new Vec3(s.ToolE, s.ToolN, toolHeading);
                center = Behind(attachment, toolHeading, Tool.TrailingToolToPivotLength);
                break;
            default:
                toolHeading = heading;
                attachment = hitch;
                center = hitch;
                break;
        }
        double perp = toolHeading + Math.PI / 2;
        double sp = Math.Sin(perp), cp = Math.Cos(perp);
        double offE = sp * Tool.Offset, offN = cp * Tool.Offset;
        var front = new Vec3(attachment.Easting + offE, attachment.Northing + offN, toolHeading);
        double bodyDist = Tool.Mount == ToolMount.FrontFixed ? -Tool.Length : Tool.Length;
        var rear = Behind(front, toolHeading, bodyDist);
        var work = new Vec3(center.Easting + offE, center.Northing + offN, toolHeading);

        double half = Math.Max(0.0, Tool.Width) / 2;
        int across = Math.Max(1, (int)Math.Ceiling(Tool.Width / 1.0));
        int n = 0;
        AddEdge(front);
        if (Math.Abs(bodyDist) > 1e-6) AddEdge(rear);
        if (Trailed && Math.Abs(Tool.TrailingToolToPivotLength) > 1e-6) AddEdge(work);
        return n;

        void AddEdge(Vec3 mid)
        {
            for (int k = 0; k <= across && n < into.Length; k++)
            {
                double t = -half + 2 * half * k / across;
                into[n++] = new Vec2(mid.Easting + sp * t, mid.Northing + cp * t);
            }
        }
    }

    /// <summary>True when the implement has a body with a length: <see cref="ImplementPoints"/> then writes its rear
    /// edge second, after the front one.</summary>
    public bool HasBody => Math.Abs(Tool.Length) > 1e-6;

    /// <summary>The most points <see cref="ImplementPoints"/> writes.</summary>
    public int MaxImplementPoints => 3 * (Math.Max(1, (int)Math.Ceiling(Tool.Width / 1.0)) + 1);

    /// <summary>The tractor's four wheels for the pivot at <paramref name="pose"/>: the rear ones half the
    /// track either side of the pivot, the front ones a wheelbase ahead of them.</summary>
    public (Vec2 RearRight, Vec2 RearLeft, Vec2 FrontRight, Vec2 FrontLeft) Wheels(Vec3 pose)
    {
        double sh = Math.Sin(pose.Heading), ch = Math.Cos(pose.Heading);
        double ae = ch * HalfTrack, an = -sh * HalfTrack; // half the track to the right
        double fe = pose.Easting + sh * Wheelbase, fn = pose.Northing + ch * Wheelbase;
        return (new Vec2(pose.Easting + ae, pose.Northing + an), new Vec2(pose.Easting - ae, pose.Northing - an),
            new Vec2(fe + ae, fn + an), new Vec2(fe - ae, fn - an));
    }

    /// <summary>
    /// True when (e, n) is where the front wheels come onto the pass a way's goal at <paramref name="goal"/>
    /// leads onto, and may be on its crop (fork only): within a wheelbase of the goal's pose along its heading
    /// (and <paramref name="slack"/> more ahead), and within half the implement (half the track at least) and
    /// <paramref name="slack"/> of its line. The front wheels come onto that pass a wheelbase before the pivot
    /// does, still turning onto its line; anywhere else, and further along that pass, they keep off the crop
    /// still to do, as the rear ones (Sourcery on fork #461).
    /// </summary>
    public bool OnPassOf(Vec3 goal, double e, double n, double slack)
    {
        double sh = Math.Sin(goal.Heading), ch = Math.Cos(goal.Heading);
        double de = e - goal.Easting, dn = n - goal.Northing;
        double along = de * sh + dn * ch, across = de * ch - dn * sh;
        return along >= -Wheelbase && along <= Wheelbase + slack
            && Math.Abs(across) <= Math.Max(Math.Max(0.0, Tool.Width) / 2, HalfTrack) + slack;
    }

    /// <summary>How far off the goal's line the front wheels may still be, coming onto its pass (m): see <see cref="OnPassOf"/>.</summary>
    public const double GoalPassSlack = 1.0;

    /// <summary>
    /// True when (e, n) is on the ground the implement covers on the pass a way's goal at <paramref name="goal"/>
    /// leads onto (fork only): from as far as it reaches behind the pivot a wheelbase before the goal's pose (the rig
    /// coming onto the pass, as <see cref="OnPassOf"/>) to as far as it reaches ahead of it at
    /// <paramref name="tailAlong"/> on along the pass (the end of the goal's run into the crop), and as far to either
    /// side as it or the tractor's wheels reach, each <paramref name="slack"/> more. A pass done driven back along
    /// keeps the clearance its implement has there from a hard fence, and only there: the rest of the way onto it
    /// keeps the U-turn distance (Sourcery on fork #511).
    /// </summary>
    public bool InPassBand(Vec3 goal, double tailAlong, double e, double n, double slack)
    {
        double sh = Math.Sin(goal.Heading), ch = Math.Cos(goal.Heading);
        double de = e - goal.Easting, dn = n - goal.Northing;
        double along = de * sh + dn * ch, across = de * ch - dn * sh;
        return along >= -(_reachBehind + Wheelbase + slack) && along <= Math.Max(0.0, tailAlong) + _reachAhead + slack
            && Math.Abs(across) <= Math.Max(_reachSide, HalfTrack) + slack;
    }

    private static Vec3 Along(Vec3 pose, double x) =>
        new(pose.Easting + Math.Sin(pose.Heading) * x, pose.Northing + Math.Cos(pose.Heading) * x, pose.Heading);

    private static Vec3 Behind(Vec3 from, double heading, double dist) =>
        new(from.Easting - Math.Sin(heading) * dist, from.Northing - Math.Cos(heading) * dist, heading);

    private static double DirectionFrom(double fromE, double fromN, Vec3 to, double fallback)
    {
        double dx = to.Easting - fromE, dy = to.Northing - fromN;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return fallback;
        double a = Math.Atan2(dx, dy);
        return a < 0 ? a + TwoPi : a;
    }
}

/// <summary>
/// A forward-only way for a tractor and its implement through free ground, by hybrid A* (Dolgov,
/// Thrun, Montemerlo and Diebel 2008; fork only): poses on a grid of places and headings, joined by
/// arcs of 1 m at five curvatures up to the turning radius, the cost the length driven with a little
/// more for a tight arc and for changing the steering; the estimate the larger of the shortest
/// Dubins path and the shortest way over the free ground (a grid search from the goals), so the
/// search goes round what is in the way and never into a pocket with no way out. From poses near a
/// goal, every Dubins path to it is tried; the first that fits ends the search. Every pose is tested
/// for the whole rig (<see cref="RigFootprint"/>, <see cref="FreeSpaceGrid"/>): the pivot on free
/// ground, the tractor's wheels inside the fence and off the crop still to do (the front ones may go onto
/// the pass a Dubins path to a goal leads onto, <see cref="RigFootprint.OnPassOf"/>), the implement its
/// distance off the fence and the hard obstacles and off the crop still to do. Ground of the crop
/// already worked (phase 2) is free, each metre over it costing <see cref="WorkedFactor"/>: the
/// headland first, passes already worked where it does not fit or is much longer. Several goals at
/// once: the cheapest reached, each with a bias added to its cost.
/// <para><b>Thread.</b> Pure: the request is immutable and the search keeps its state on its own
/// stack, so it runs on any thread (the GPS cycle runs it on the thread pool).</para>
/// </summary>
public static class HybridAStar
{
    private const double TwoPi = 2 * Math.PI;
    private const int HeadingBins = 72;
    private const double BinSize = 1.0;
    private const double Step = 1.5;
    private const double SubStep = 0.5;
    private const double PathSpacing = 0.25;
    private const double HoloCell = 1.0;
    private const double Weight = 1.3;
    private const int MoreAfterFound = 10_000;
    private const double DubinsNear = 60;

    /// <summary>A metre over crop already worked costs this many in the headland (fork only, phase 2):
    /// the wheels and the implement on worked crop do it no good, so a way keeps to the headland unless
    /// the worked passes give it room it has not, or save more than half its length.</summary>
    public const double WorkedFactor = 2.0;

    /// <summary>A pose to reach: its <see cref="Pose"/>, a cost added to ways that end there (m), and the
    /// poses after it (straight on into the crop) that the rig must also fit, the pivot anywhere.
    /// <see cref="NearFenceMargin"/>: on the ground its pass covers (<see cref="RigFootprint.InPassBand"/>), the
    /// implement keeps this from a hard fence in place of <see cref="Request.FenceMargin"/>; null, the request's
    /// everywhere (a pass done driven back along, nearer the fence than that: fork only).</summary>
    public sealed record Goal(Vec3 Pose, double Bias, IReadOnlyList<Vec3> Tail, double? NearFenceMargin = null);

    /// <summary>A search that ran out of its time says this first: it did not show there is no way.</summary>
    public const string OutOfTime = "out of time";

    /// <summary>What to search for.</summary>
    /// <param name="FenceMargin">The implement's distance off a hard fence (m); a soft one it only keeps inside.</param>
    /// <param name="HardMargin">The implement's distance off a hard obstacle (m).</param>
    /// <param name="TractorFenceClear">The pivot and the front axle's distance off the fence (m): the wheels inside it.</param>
    /// <param name="ImplementOffCrop">The implement keeps off the crop (inside the headland line) until the goal's tail.</param>
    public sealed record Request(
        Vec3 Start,
        IReadOnlyList<Goal> Goals,
        double Radius,
        FreeSpaceGrid Grid,
        RigFootprint Rig,
        double FenceMargin,
        bool FenceIsHard,
        double HardMargin,
        double TractorFenceClear,
        double MaxLength,
        bool ImplementOffCrop = true,
        int MaxExpansions = 400_000,
        double BudgetMs = 3000);

    /// <summary>The way found: points about 0.25 m apart from the start to the end of the goal's tail,
    /// headings in compass radians; <see cref="OnGoalAt"/> is the index of the goal pose itself.
    /// <see cref="Length"/> is from the start to the goal, <see cref="Worked"/> how much of it is over crop
    /// already worked (m).</summary>
    public sealed record Result(List<Vec3> Path, int GoalIndex, int OnGoalAt, double Length, int Expansions, long Milliseconds,
        double Worked = 0);

    private struct Node
    {
        // G is the cost (a metre over worked crop counts WorkedFactor), L the length, W the length over worked crop.
        public double E, N, H, G, L, W, Est, Kappa;
        public int Parent;
        public RigState Rig;
    }

    /// <summary>Search for the way; null when none is found within the budget. <paramref name="why"/>
    /// says how the search ended, for the log.</summary>
    public static Result? Search(Request q, CancellationToken ct, out string why)
    {
        var clock = Stopwatch.StartNew();
        var grid = q.Grid;
        var rig = q.Rig;
        double r = Math.Max(1.0, q.Radius);
        var pts = new Vec2[Math.Max(4, rig.MaxImplementPoints)];

        // A goal is kept only with the rig fitting straight on the pass where its run onto the pass
        // ends: a pass whose implement is never its distance off a hard fence there (a pass along it)
        // can be reached by no way, and the search looked for one until its time ran out (3 s a try,
        // the farm job harness at a dead end on Tapada da Casa, 1 Dec 2026).
        // A goal's pass may keep less from a hard fence than the request asks (a pass done driven back along,
        // nearer the fence than that): on the ground its implement covers there and nowhere else, so the rest of
        // the way keeps the request's (Sourcery on fork #511).
        var goals = new List<Goal>();
        var nearFence = new List<(Vec3 Pose, double TailAlong, double Margin)>();
        int goalsWithNoRoom = 0;
        foreach (var g in q.Goals)
        {
            if (!grid.PivotFree(g.Pose.Easting, g.Pose.Northing)) continue;
            var end = g.Tail.Count > 0 ? g.Tail[^1] : g.Pose;
            int mark = nearFence.Count;
            if (q.FenceIsHard && g.NearFenceMargin is { } m && m < q.FenceMargin)
                nearFence.Add((g.Pose, (end.Easting - g.Pose.Easting) * Math.Sin(g.Pose.Heading)
                    + (end.Northing - g.Pose.Northing) * Math.Cos(g.Pose.Heading), m));
            if (!RigFits(end, rig.Seed(end), onPass: true))
            {
                goalsWithNoRoom++;
                if (nearFence.Count > mark) nearFence.RemoveAt(mark);
                continue;
            }
            goals.Add(g);
        }
        if (goals.Count == 0)
        {
            why = goalsWithNoRoom > 0 ? "no room for the rig on any pass still to do near" : "no goal on free ground";
            return null;
        }

        // Looked at while the map is made too: a search no longer wanted, or out of its time, ends there
        // (Sourcery on fork #412).
        var holo = Holonomic(grid, goals, ct, clock, q.BudgetMs, out bool late);
        if (holo == null) { why = late ? $"{OutOfTime} while the map to the goals was made" : "cancelled"; return null; }
        double HoloAt(double e, double n)
        {
            int c = (int)Math.Floor((e - grid.OriginE) / HoloCell), rr = (int)Math.Floor((n - grid.OriginN) / HoloCell);
            if (c < 0 || rr < 0 || c >= holo.Cols || rr >= holo.Rows) return double.PositiveInfinity;
            return holo.Cost[rr * holo.Cols + c];
        }

        // The rig at a pose: the wheels inside the fence, the implement its distance off the fence and
        // the hard obstacles, and it and the wheels off the crop still to do (sections in Auto would
        // work it at an angle, the wheels would run it down) except on the goal's tail, which is the pass,
        // and the front wheels on the pass the path leads onto (toward: a Dubins path to that goal).
        bool RigFits(Vec3 pose, in RigState s, bool onPass = false, Goal? toward = null)
        {
            if (grid.FenceClear(pose.Easting, pose.Northing) < q.TractorFenceClear) return false;
            double sh = Math.Sin(pose.Heading), ch = Math.Cos(pose.Heading);
            double fe = pose.Easting + sh * rig.Wheelbase;
            double fn = pose.Northing + ch * rig.Wheelbase;
            if (grid.FenceClear(fe, fn) < q.TractorFenceClear) return false;
            if (!onPass && q.ImplementOffCrop && WheelOnCrop(pose, toward) != null) return false;
            int k = rig.ImplementPoints(in s, pose, pts);
            for (int i = 0; i < k; i++)
            {
                var p = pts[i];
                // Inside the fence always; a hard fence also its distance off.
                double fc = grid.FenceClear(p.Easting, p.Northing);
                if (fc <= 0 || (q.FenceIsHard && fc < q.FenceMargin && !OnPassNearFence(p, fc))) return false;
                if (grid.HardClear(p.Easting, p.Northing) < q.HardMargin) return false;
                if (!onPass && q.ImplementOffCrop && grid.NearCrop(p.Easting, p.Northing)) return false;
            }
            return true;
        }
        // An implement point fc from a hard fence, nearer than the request keeps, on the ground of a goal's pass
        // that keeps no more than fc.
        bool OnPassNearFence(Vec2 p, double fc)
        {
            foreach (var (pose, tailAlong, margin) in nearFence)
                if (fc >= margin && rig.InPassBand(pose, tailAlong, p.Easting, p.Northing, RigFootprint.GoalPassSlack))
                    return true;
            return false;
        }
        bool Fits(Vec3 pose, in RigState s, Goal? toward = null) =>
            grid.PivotFree(pose.Easting, pose.Northing) && RigFits(pose, in s, toward: toward);

        // Which wheel is on the crop still to do, or null. The pivot keeps its room from it on the grid; the
        // wheels are further out, and the front ones a wheelbase ahead swing out further still in a turn (1.5 m
        // outside the pivot's track at a 5.4 m radius and a 2.7 m wheelbase), so where a way weaves between
        // passes still to do over those already worked, or turns towards the crop, they could run it down while
        // the pivot and the rear wheels kept off (Sourcery on fork #461). The front ones may be on the pass a
        // Dubins path to a goal leads onto (toward): they come onto it a wheelbase before the pivot does.
        string? WheelOnCrop(Vec3 pose, Goal? toward = null)
        {
            var (rr, rl, fr, fl) = rig.Wheels(pose);
            if (grid.NearCrop(rr.Easting, rr.Northing) || grid.NearCrop(rl.Easting, rl.Northing)) return "a rear wheel";
            return FrontOnCrop(fr, toward) || FrontOnCrop(fl, toward) ? "a front wheel" : null;
        }
        bool FrontOnCrop(Vec2 w, Goal? toward) =>
            grid.NearCrop(w.Easting, w.Northing)
            && !(toward != null && rig.OnPassOf(toward.Pose, w.Easting, w.Northing, RigFootprint.GoalPassSlack));

        // What stops the rig a step straight on from where the search starts, for the log: a way that
        // cannot leave its start said only "no way through (1 poses)".
        string StuckAt()
        {
            var at = new Vec3(q.Start.Easting, q.Start.Northing, Norm(q.Start.Heading));
            var s = rig.Seed(at);
            string? first = WhatStops(at, in s);
            if (first != null) return "already there, " + first;
            for (double d = SubStep; d <= Step + 1e-9; d += SubStep)
            {
                var pose = Move(at, 0.0, d);
                s = rig.Advance(in s, pose);
                if (WhatStops(pose, in s) is { } stop) return FormattableString.Invariant($"{d:0.0} m straight on, {stop}");
            }
            return double.IsPositiveInfinity(HoloAt(q.Start.Easting, q.Start.Northing))
                ? "no free ground from there to a pass still to do"
                : "every turn from there is in the way";
        }
        string? WhatStops(Vec3 pose, in RigState s)
        {
            double pc = grid.FenceClear(pose.Easting, pose.Northing);
            if (pc <= 0) return "the tractor outside the fence";
            if (!grid.PivotFree(pose.Easting, pose.Northing))
                return grid.InCrop(pose.Easting, pose.Northing) ? "the tractor on the crop still to do"
                    : "the tractor at the edge of the crop still to do or by an obstacle";
            if (pc < q.TractorFenceClear) return FormattableString.Invariant($"the rear wheels {pc:0.0} m from the fence ({q.TractorFenceClear:0.0} m kept)");
            double fe = pose.Easting + Math.Sin(pose.Heading) * rig.Wheelbase;
            double fn = pose.Northing + Math.Cos(pose.Heading) * rig.Wheelbase;
            double fc0 = grid.FenceClear(fe, fn);
            if (fc0 < q.TractorFenceClear) return FormattableString.Invariant($"the front wheels {fc0:0.0} m from the fence ({q.TractorFenceClear:0.0} m kept)");
            if (q.ImplementOffCrop && WheelOnCrop(pose) is { } wheel)
                return wheel + " on the crop still to do";
            int k = rig.ImplementPoints(in s, pose, pts);
            for (int i = 0; i < k; i++)
            {
                var p = pts[i];
                double fc = grid.FenceClear(p.Easting, p.Northing);
                if (fc <= 0) return "the implement outside the fence";
                if (q.FenceIsHard && fc < q.FenceMargin && !OnPassNearFence(p, fc))
                    return FormattableString.Invariant($"the implement {fc:0.0} m from the hard fence ({q.FenceMargin:0.0} m kept)");
                double hc = grid.HardClear(p.Easting, p.Northing);
                if (hc < q.HardMargin) return FormattableString.Invariant($"the implement {hc:0.0} m from a hard obstacle ({q.HardMargin:0.0} m kept)");
                if (q.ImplementOffCrop && grid.NearCrop(p.Easting, p.Northing)) return "the implement over the crop still to do";
            }
            return null;
        }

        double Heuristic(double e, double n, double h, out double holoCost)
        {
            holoCost = HoloAt(e, n);
            if (double.IsPositiveInfinity(holoCost)) return double.PositiveInfinity;
            // Far from every goal the way over the free ground is the better estimate; near one the
            // heading counts, which only the Dubins length sees.
            if (holoCost > DubinsNear) return holoCost;
            double dubins = double.PositiveInfinity;
            var from = new Vec3(e, n, h);
            foreach (var g in goals) dubins = Math.Min(dubins, DubinsCurve.ShortestLength(from, g.Pose, r) + g.Bias);
            return Math.Max(holoCost, dubins);
        }

        var nodes = new List<Node>(4096);
        var best = new Dictionary<long, double>(1 << 16);
        var open = new PriorityQueue<int, double>();
        var start = new Node
        {
            E = q.Start.Easting, N = q.Start.Northing, H = Norm(q.Start.Heading), G = 0, L = 0, W = 0, Kappa = 0, Parent = -1,
            Rig = rig.Seed(q.Start),
        };
        start.Est = Heuristic(start.E, start.N, start.H, out _);
        nodes.Add(start);
        best[Key(grid, start.E, start.N, start.H)] = 0;
        open.Enqueue(0, Weight * start.Est);

        // The best way found so far: a Dubins path from a node to a goal. The search goes on until no
        // pose left can lead to a cheaper one (its estimate is never more than the true cost), so a
        // goal further on with less added to it is not missed for the first one a path reached.
        double bestCost = double.PositiveInfinity, bestShotWorked = 0;
        int bestNode = -1, bestGoal = -1, foundAt = 0;
        DubinsWord bestWord = default;

        Span<double> kappas = stackalloc double[] { -1.0 / r, -0.5 / r, 0.0, 0.5 / r, 1.0 / r };
        Span<DubinsWord> words = stackalloc DubinsWord[DubinsCurve.WordCount];
        int expansions = 0;
        string ended = "";
        if (ct.IsCancellationRequested) { why = "cancelled"; return null; }
        while (open.TryDequeue(out int ni, out double priority))
        {
            var node = nodes[ni];
            if (best.TryGetValue(Key(grid, node.E, node.N, node.H), out double bg) && bg < node.G - 1e-6) continue;
            if (bestNode >= 0)
            {
                if (priority >= bestCost) { ended = "best"; break; }  // within the weight of the cheapest: as weighted A* promises
                if (expansions - foundAt > MoreAfterFound) { ended = "enough"; break; }
                if (node.G + node.Est >= bestCost) continue;
            }
            expansions++;
            if ((expansions & 255) == 0)
            {
                if (ct.IsCancellationRequested) { why = "cancelled"; return null; }
                if (clock.ElapsedMilliseconds > q.BudgetMs) { ended = "time"; break; }
            }
            if (expansions > q.MaxExpansions) { ended = "poses"; break; }

            // A Dubins path from here to a goal: from every pose near one, and now and then further out.
            double nodeHolo = HoloAt(node.E, node.N);
            if (nodeHolo < 40 || expansions % 32 == 1)
            {
                var from = new Vec3(node.E, node.N, node.H);
                for (int gi = 0; gi < goals.Count; gi++)
                {
                    var goal = goals[gi];
                    int nw = DubinsCurve.Words(from, goal.Pose, r, words);
                    SortByLength(words, nw);
                    for (int w = 0; w < nw; w++)
                    {
                        var word = words[w];
                        // The word's length is the least it costs: over worked crop it costs more, so a
                        // longer word that keeps to the headland may still be the cheaper one.
                        if (node.G + word.Length + goal.Bias >= bestCost) break;
                        if (node.L + word.Length > q.MaxLength) break;
                        if (word.Length > 3 * nodeHolo + 30) break; // a long way round the free ground: leave it to the search
                        double shot = ShotCost(in word, from, node.Rig, goal, bestCost - node.G - goal.Bias, out double shotWorked);
                        double cost = node.G + shot + goal.Bias;
                        if (cost >= bestCost) continue;
                        if (bestNode < 0) foundAt = expansions;
                        bestCost = cost; bestNode = ni; bestGoal = gi; bestWord = word; bestShotWorked = shotWorked;
                    }
                }
            }

            foreach (double kappa in kappas)
            {
                var pose = new Vec3(node.E, node.N, node.H);
                var s = node.Rig;
                bool ok = true;
                double worked = 0;
                for (double d = SubStep; d <= Step + 1e-9; d += SubStep)
                {
                    pose = Move(new Vec3(node.E, node.N, node.H), kappa, d);
                    s = rig.Advance(in s, pose);
                    if (!Fits(pose, in s)) { ok = false; break; }
                    if (grid.OnWorked(pose.Easting, pose.Northing)) worked += SubStep;
                }
                if (!ok) continue;
                double l = node.L + Step;
                if (l > q.MaxLength) continue;
                double g = node.G + (Step + (WorkedFactor - 1) * worked) * (1 + 0.05 * Math.Abs(kappa) * r)
                    + 0.3 * Math.Abs(kappa - node.Kappa) * r;
                long key = Key(grid, pose.Easting, pose.Northing, pose.Heading);
                if (best.TryGetValue(key, out double old) && old <= g + 1e-6) continue;
                double h = Heuristic(pose.Easting, pose.Northing, pose.Heading, out _);
                if (double.IsPositiveInfinity(h) || g + h >= bestCost) continue;
                best[key] = g;
                nodes.Add(new Node { E = pose.Easting, N = pose.Northing, H = pose.Heading, G = g, L = l, W = node.W + worked,
                    Est = h, Kappa = kappa, Parent = ni, Rig = s });
                open.Enqueue(nodes.Count - 1, g + Weight * h);
            }
        }

        if (bestNode < 0)
        {
            why = ended switch
            {
                "time" => $"{OutOfTime} after {expansions} poses",
                "poses" => $"out of poses ({expansions})",
                _ => expansions <= 1 ? $"no way on from where it starts: {StuckAt()}" : $"no way through ({expansions} poses)",
            };
            return null;
        }
        var fromBest = new Vec3(nodes[bestNode].E, nodes[bestNode].N, nodes[bestNode].H);
        var path = Reconstruct(nodes, bestNode, r);
        int onGoal = AppendShot(path, in bestWord, fromBest);
        foreach (var t in goals[bestGoal].Tail) path.Add(t);
        double workedM = nodes[bestNode].W + bestShotWorked;
        why = workedM > 0
            ? FormattableString.Invariant($"found after {expansions} poses, {bestCost:F0} m ({(ended == "" ? "searched all" : ended)}), {workedM:F0} m over passes already worked")
            : $"found after {expansions} poses, {bestCost:F0} m ({(ended == "" ? "searched all" : ended)})";
        return new Result(path, IndexIn(q.Goals, goals[bestGoal]), onGoal, nodes[bestNode].L + bestWord.Length,
            expansions, clock.ElapsedMilliseconds, workedM);

        // What a Dubins path to the goal costs (its length, a metre over worked crop counting
        // WorkedFactor), +∞ when the rig does not fit along it and the goal's tail, or when it would
        // cost more than below (walked no further once the worked ground already makes it so).
        double ShotCost(in DubinsWord word, Vec3 from, RigState s, Goal goal, double below, out double worked)
        {
            worked = 0;
            double len = word.Length, prev = 0;
            // The pivot's ground first, a cell lookup a step: most shots that do not fit leave it,
            // and the rig is followed along the shot only once that is known.
            for (double d = SubStep; d < len + SubStep - 1e-9; d += SubStep)
            {
                var p = DubinsCurve.PoseAt(in word, from, Math.Min(d, len));
                if (!grid.PivotFree(p.Easting, p.Northing)) return double.PositiveInfinity;
            }
            for (double d = SubStep; d < len + SubStep - 1e-9; d += SubStep)
            {
                double at = Math.Min(d, len);
                var pose = DubinsCurve.PoseAt(in word, from, at);
                if (grid.OnWorked(pose.Easting, pose.Northing))
                {
                    worked += at - prev;
                    if (len + (WorkedFactor - 1) * worked >= below) return double.PositiveInfinity;
                }
                prev = at;
                s = rig.Advance(in s, pose);
                if (!Fits(pose, in s, goal)) return double.PositiveInfinity;
            }
            foreach (var t in goal.Tail)
            {
                s = rig.Advance(in s, t);
                if (!RigFits(t, in s, onPass: true)) return double.PositiveInfinity;
            }
            return len + (WorkedFactor - 1) * worked;
        }
    }

    private static int IndexIn(IReadOnlyList<Goal> list, Goal g)
    {
        for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], g)) return i;
        return -1;
    }

    private static void SortByLength(Span<DubinsWord> words, int n)
    {
        for (int i = 1; i < n; i++)
        {
            var w = words[i];
            int j = i - 1;
            while (j >= 0 && words[j].Length > w.Length) { words[j + 1] = words[j]; j--; }
            words[j + 1] = w;
        }
    }

    /// <summary>The pose <paramref name="d"/> metres on from <paramref name="p"/> at curvature
    /// <paramref name="kappa"/> (+ to the right, 1/m).</summary>
    internal static Vec3 Move(Vec3 p, double kappa, double d)
    {
        if (Math.Abs(kappa) < 1e-9)
            return new Vec3(p.Easting + Math.Sin(p.Heading) * d, p.Northing + Math.Cos(p.Heading) * d, p.Heading);
        double h1 = p.Heading + kappa * d;
        return new Vec3(
            p.Easting + (Math.Cos(p.Heading) - Math.Cos(h1)) / kappa,
            p.Northing + (Math.Sin(h1) - Math.Sin(p.Heading)) / kappa,
            Norm(h1));
    }

    private static List<Vec3> Reconstruct(List<Node> nodes, int last, double radius)
    {
        var chain = new List<int>();
        for (int i = last; i >= 0; i = nodes[i].Parent) chain.Add(i);
        chain.Reverse();
        var path = new List<Vec3>(chain.Count * 4 + 64);
        var first = nodes[chain[0]];
        path.Add(new Vec3(first.E, first.N, first.H));
        for (int k = 1; k < chain.Count; k++)
        {
            var parent = nodes[chain[k - 1]];
            var node = nodes[chain[k]];
            var from = new Vec3(parent.E, parent.N, parent.H);
            for (double d = PathSpacing; d <= Step + 1e-9; d += PathSpacing)
                path.Add(Move(from, node.Kappa, d));
        }
        _ = radius;
        return path;
    }

    /// <summary>The shot's points after <paramref name="from"/>, and the index of its last (the goal).</summary>
    private static int AppendShot(List<Vec3> path, in DubinsWord word, Vec3 from)
    {
        double len = word.Length;
        for (double d = PathSpacing; d < len - 1e-6; d += PathSpacing)
            path.Add(DubinsCurve.PoseAt(in word, from, d));
        path.Add(DubinsCurve.PoseAt(in word, from, len));
        return path.Count - 1;
    }

    private static long Key(FreeSpaceGrid grid, double e, double n, double h)
    {
        long ix = (long)Math.Floor((e - grid.OriginE) / BinSize);
        long iy = (long)Math.Floor((n - grid.OriginN) / BinSize);
        long ih = (long)Math.Floor(Norm(h) / (TwoPi / HeadingBins)) % HeadingBins;
        return ((ix * 1_000_003L) + iy) * HeadingBins + ih;
    }

    private static double Norm(double a)
    {
        a %= TwoPi;
        return a < 0 ? a + TwoPi : a;
    }

    // ── The shortest way over the free ground, from the goals (8 neighbours, 1 m cells) ──

    private sealed record HoloGrid(int Cols, int Rows, double[] Cost);

    /// <summary>Null when <paramref name="ct"/> is cancelled while it is made, or the search's time runs
    /// out (<paramref name="late"/>).</summary>
    private static HoloGrid? Holonomic(FreeSpaceGrid grid, List<Goal> goals, CancellationToken ct, Stopwatch clock,
        double budgetMs, out bool late)
    {
        late = false;
        int cols = Math.Max(1, (int)Math.Ceiling(grid.Cols * grid.Cell / HoloCell));
        int rows = Math.Max(1, (int)Math.Ceiling(grid.Rows * grid.Cell / HoloCell));
        var free = new bool[cols * rows];
        // A metre over worked crop costs WorkedFactor: a cell whose free ground is all worked costs that
        // to cross, so the estimate knows the headland is cheaper and stays under the true cost.
        var factor = new double[cols * rows];
        for (int r = 0; r < rows; r++)
        {
            if ((r & 31) == 0)
            {
                if (ct.IsCancellationRequested) return null;
                if (clock.ElapsedMilliseconds > budgetMs) { late = true; return null; }
            }
            for (int c = 0; c < cols; c++)
            {
                // Free when any of its fine cells is: the pivot's ground is narrow in places.
                double e0 = grid.OriginE + c * HoloCell, n0 = grid.OriginN + r * HoloCell;
                bool any = false, allWorked = true;
                for (double dn = grid.Cell / 2; dn < HoloCell; dn += grid.Cell)
                    for (double de = grid.Cell / 2; de < HoloCell; de += grid.Cell)
                    {
                        if (!grid.PivotFree(e0 + de, n0 + dn)) continue;
                        any = true;
                        if (!grid.OnWorked(e0 + de, n0 + dn)) allWorked = false;
                    }
                free[r * cols + c] = any;
                factor[r * cols + c] = any && allWorked && grid.WorkedCells > 0 ? WorkedFactor : 1.0;
            }
        }
        var cost = new double[cols * rows];
        Array.Fill(cost, double.PositiveInfinity);
        var queue = new PriorityQueue<int, double>();
        foreach (var g in goals)
        {
            int c = (int)Math.Floor((g.Pose.Easting - grid.OriginE) / HoloCell);
            int r = (int)Math.Floor((g.Pose.Northing - grid.OriginN) / HoloCell);
            if (c < 0 || r < 0 || c >= cols || r >= rows) continue;
            int i = r * cols + c;
            if (g.Bias < cost[i]) { cost[i] = g.Bias; queue.Enqueue(i, g.Bias); }
        }
        const double Diag = 1.41421356237;
        int popped = 0;
        while (queue.TryDequeue(out int i, out double d))
        {
            if ((++popped & 4095) == 0)
            {
                if (ct.IsCancellationRequested) return null;
                if (clock.ElapsedMilliseconds > budgetMs) { late = true; return null; }
            }
            if (d > cost[i] + 1e-9) continue;
            int r = i / cols, c = i % cols;
            for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                {
                    if (dr == 0 && dc == 0) continue;
                    int rr = r + dr, cc = c + dc;
                    if (rr < 0 || cc < 0 || rr >= rows || cc >= cols) continue;
                    int j = rr * cols + cc;
                    if (!free[j]) continue;
                    double nd = d + (dr != 0 && dc != 0 ? Diag : 1.0) * HoloCell * (factor[i] + factor[j]) / 2;
                    if (nd < cost[j]) { cost[j] = nd; queue.Enqueue(j, nd); }
                }
        }
        // The octile distance runs up to 8 % over the straight line: scaled down to stay an estimate.
        for (int k = 0; k < cost.Length; k++) if (!double.IsPositiveInfinity(cost[k])) cost[k] *= 0.92;
        return new HoloGrid(cols, rows, cost);
    }
}
