// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// The hard fence while a U-turn is driven with AutoSteer on (fork only). The fence guard
/// (<see cref="HardFenceGuard.HeadingOut"/>) is off in a turn, as the turn was planned to keep the implement the
/// U-turn distance inside; a turn driven wide of its path had nothing to stop it (the beta robot on Tapada da Casa,
/// the night of 15 Dec 2026: an 8 m front boom 2.3 m over the fence inside a planner turn). The first
/// <see cref="Look"/> of a turn keeps how far each point of the implement is over the fence
/// (<see cref="HardFenceGuard.OverEach"/>: 0 for a point inside); a later look that finds a point more than
/// <see cref="HardFenceGuard.Margin"/> further over than it was then says <see cref="Verdict.FurtherOver"/>, and one
/// that can't measure (a fence corner, a place or a heading that is no number, a fence too big to copy) says
/// <see cref="Verdict.Unread"/>.
/// Each point is held to its own start, so a turn started with one end over (a manual turn on a pass along the fence)
/// may go on as long as no point goes further out, and an end that was inside may not cross by more than the margin.
/// The margin is the fence guard's own: a measured place moves a few centimetres from fix to fix, and a turn that
/// starts with the implement at the fence must not be stopped by that.
/// Each look measures a copy of the fence's outline (<see cref="FenceOutline"/>: its corners and an inside test built
/// from them), taken once for each outline it sees: the edges a point is measured against and the test that says it is
/// inside are then of one outline, whatever the host loop does to the fence while the look runs (Sourcery on fork #686:
/// the fence's own inside test reads the index of the points it has when asked, and its list may be replaced, or
/// replaced and put back, between two reads). The copy is the same one while the fence holds the same list with the
/// same corners, each at the same place to the bit (<see cref="FenceOutline.HashOf"/>); a list changed in place is
/// another outline. The fence's own index (its grid, its strips) is never built for it, and an outline too big to copy
/// (<see cref="FenceOutline.MostCorners"/>, <see cref="FenceOutline.MostStripEntries"/>) is not copied: it says
/// <see cref="Verdict.Unread"/>.
/// The start is measured afresh when the fence changes: another copy than the one the start was measured on, unless
/// it has as many corners and each is within <see cref="OutlineTolerance"/> (1 cm) of that one's, as the crow flies
/// (no point's distance to the fence then moves by more than that, a fiftieth of the margin). Copies are compared
/// corner by corner, never by a rounded stamp: a corner moved a millimetre across a rounding step is the same fence,
/// a whole outline moved 1.4 cm diagonally within its centimetre steps is not (Sourcery on fork #686), and edits that
/// add up past the centimetre are held to the start's outline, never to the last one. It is measured afresh too when the
/// implement's width changes, when AutoSteer has come on again (the pipeline's count of the times it came on, so a
/// switch off by another guard of the cycle and on again before the next cycle counts too), and after
/// <see cref="Forget"/> (no turn driven, no hard fence), which lets every copy go: nothing of a fence is held between
/// two turns (Sourcery on fork #686), and a turn's first look copies the fence again. It is measured afresh too when
/// the stamp of the settings the place was worked out with changes (the pipeline's <c>rig</c>: the stamp the 100 Hz
/// control loop published with the place, <see cref="Interfaces.ToolPose.Rig"/>, with the offset the pipeline adds;
/// Sourcery on fork #686: a tool offset changed in a turn moved every point at once, and that move was taken as the
/// turn's), so a change is measured from the first place worked out with it, however late that comes. A width that is
/// no number, under 0 or wider than any implement the settings take (<see cref="MostReach"/>) is
/// <see cref="Verdict.Unread"/>: looked at only at its centre, or at millions of points, it would pass or stall the
/// cycle (Sourcery on fork #686). Thread: owned by the GPS cycle's thread (GpsPipelineService runs every look and every
/// forget there); nothing else reads or writes it, so it takes no lock. Its arrays (the points' start and now, and
/// <see cref="HardFenceGuard.OverEach(FenceOutline, Vec3, double, double, Span{double}, HardFenceGuard.OverScratch?)"/>'s
/// room, <see cref="HardFenceGuard.OverScratch"/>) are made again only when the implement needs more points, or the
/// fence has more corners, than they hold, and the copy once in a turn and when the outline changes: nothing is
/// allocated per cycle.
/// </summary>
public sealed class FenceInTurnWatch
{
    /// <summary>Half the widest implement the settings take (<see cref="HardFenceGuard.MostReach"/>): a reach past it
    /// is no implement, and at a point every <see cref="HardFenceGuard.ObstacleStep"/> it is 12 801 points at most.</summary>
    public const double MostReach = HardFenceGuard.MostReach;

    /// <summary>How far each corner of a fence replaced in a turn may be from the same corner of the outline the start
    /// was measured on for the start to be kept (metres): a fiftieth of <see cref="HardFenceGuard.Margin"/>.</summary>
    public const double OutlineTolerance = 0.01;

    public enum Verdict
    {
        /// <summary>Nothing to say: the start kept, or no point further over than it allows.</summary>
        Fine,

        /// <summary>A point of the implement more than <see cref="HardFenceGuard.Margin"/> further over the fence
        /// than it was when the turn started.</summary>
        FurtherOver,

        /// <summary>How far the implement is over can't be measured: a fence corner, a place or a heading that is no
        /// number, or a fence too big to copy (<see cref="FenceOutline.MostCorners"/>,
        /// <see cref="FenceOutline.MostStripEntries"/>).</summary>
        Unread,
    }

    // The start by each source of the implement's place: 0 the model's, 1 its own GPS's.
    private readonly double[][] _starts = { Array.Empty<double>(), Array.Empty<double>() };
    private readonly bool[] _has = new bool[2];
    // How much further over each point was at the last look than at its start.
    private double[] _gain = Array.Empty<double>();
    private double[] _now = Array.Empty<double>();
    private readonly HardFenceGuard.OverScratch _scratch = new();
    private readonly int _mostCorners;
    private int _points; // 0 = no start kept
    // The last outline copied (for the next look, while the fence still holds it), the copy the start was measured on,
    // and a later copy found within OutlineTolerance of that one (so it is compared once, not at every look).
    private FenceOutline? _copy;
    private FenceOutline? _startOutline;
    private FenceOutline? _closeOutline;
    private double _reach;
    private long _engagement;
    private int _rig;

    public FenceInTurnWatch() : this(FenceOutline.MostCorners) { }

    /// <summary>For the tests: a watch that copies no fence of more than <paramref name="mostCorners"/> corners.</summary>
    internal FenceInTurnWatch(int mostCorners) => _mostCorners = mostCorners;

    /// <summary>For the tests: runs between a look's copy of the fence and its measure, where a fence replaced while a
    /// look measures it shows.</summary>
    internal Action? BeforeMeasure { get; set; }

    /// <summary>For the tests: how many copies of a fence's outline this watch has made.</summary>
    internal int OutlinesCopied { get; private set; }

    /// <summary>For the tests: whether any copy of an outline is held (none after <see cref="Forget"/>).</summary>
    internal bool HoldsAnOutline => _copy is not null || _startOutline is not null || _closeOutline is not null;

    /// <summary>Whether a turn's start is kept (a turn being watched).</summary>
    public bool Watching => _points > 0;

    /// <summary>After <see cref="Verdict.FurtherOver"/>: how far the point that went furthest is over now, and how far
    /// it was when the turn started (metres).</summary>
    public double OverNow { get; private set; }

    /// <inheritdoc cref="OverNow"/>
    public double OverAtStart { get; private set; }

    /// <summary>No turn watched any more: the next <see cref="Look"/> keeps a new start.</summary>
    public void Forget()
    {
        _points = 0;
        _has[0] = _has[1] = false;
        // Every copy goes with it: no later start is ever compared with the start's, and a fence no longer in use is not
        // held until the next turn (Sourcery on fork #686).
        _copy = null;
        _startOutline = null;
        _closeOutline = null;
    }

    /// <summary>
    /// One look, in a cycle with a U-turn driven forward with AutoSteer on and <paramref name="fence"/> the hard outer
    /// boundary: the implement is the line <paramref name="reach"/> either side of <paramref name="toolCentre"/>,
    /// across <paramref name="toolHeading"/> (radians). <paramref name="engagement"/> is how many times AutoSteer has
    /// come on (<c>GpsPipelineService</c> counts them): another number than the start's is a turn AutoSteer came on
    /// again in, measured from then. <paramref name="rig"/> is a stamp of the settings <paramref name="toolCentre"/> was
    /// worked out with (<see cref="Interfaces.ToolPose.Rig"/> and the offset added to it): another one measures the
    /// start afresh. <paramref name="byReceiver"/> says the place is the implement's own GPS's, not the model's: each
    /// of the two has its own start, kept while the other is looked at, and the one that comes second in a turn starts
    /// with what the first had already gone over taken off. One start measured afresh at each change of source let an
    /// implement whose GPS came and went creep over the fence with AutoSteer on (1.6 m, GPS in and out every 0.2 s).
    /// A <see cref="Verdict.FurtherOver"/> or <see cref="Verdict.Unread"/> forgets the start: AutoSteer
    /// goes off with it.
    /// </summary>
    public Verdict Look(BoundaryPolygon fence, Vec3 toolCentre, double toolHeading, double reach, long engagement,
        int rig = 0, bool byReceiver = false)
    {
        if (!double.IsFinite(toolHeading) || !double.IsFinite(toolCentre.Easting) || !double.IsFinite(toolCentre.Northing)
            || !(reach >= 0 && reach <= MostReach))
        {
            Forget();
            return Verdict.Unread;
        }

        var outline = OutlineOf(fence.Points);
        if (outline is null || !outline.Finite)
        {
            // Too big to copy, or a corner that is no number: it can't be measured.
            Forget();
            return Verdict.Unread;
        }

        int points = HardFenceGuard.PointsAcross(reach);
        if (_now.Length < points) _now = new double[points];
        var now = _now.AsSpan(0, points);
        BeforeMeasure?.Invoke();
        HardFenceGuard.OverEach(outline, toolCentre, toolHeading, reach, now, _scratch);
        foreach (double over in now)
            if (!double.IsFinite(over))
            {
                Forget();
                return Verdict.Unread;
            }

        var startOutline = _startOutline;
        bool keep = _points == points && _reach == reach && _engagement == engagement && _rig == rig
            && startOutline is not null
            && (ReferenceEquals(outline, startOutline) || ReferenceEquals(outline, _closeOutline)
                || outline.IsWithin(startOutline, OutlineTolerance));
        int source = byReceiver ? 1 : 0;
        if (!keep)
        {
            _has[0] = _has[1] = false;
            KeepStart(source, now, carried: false);
            _points = points;
            _startOutline = outline;
            _closeOutline = null;
            _reach = reach;
            _engagement = engagement;
            _rig = rig;
            return Verdict.Fine;
        }
        if (!ReferenceEquals(outline, startOutline)) _closeOutline = outline;
        if (!_has[source])
        {
            KeepStart(source, now, carried: true);
            return Verdict.Fine;
        }

        var start = _starts[source];
        int worst = -1;
        double worstGain = HardFenceGuard.Margin;
        for (int i = 0; i < points; i++)
        {
            double gain = now[i] - start[i];
            _gain[i] = gain;
            if (gain > worstGain)
            {
                worstGain = gain;
                worst = i;
            }
        }
        if (worst < 0) return Verdict.Fine;

        OverNow = now[worst];
        OverAtStart = start[worst];
        Forget();
        return Verdict.FurtherOver;
    }

    // The start by this source: where each point is now, less what it had gone over by the other source already
    // (carried), so a second source adds nothing to the margin.
    private void KeepStart(int source, ReadOnlySpan<double> now, bool carried)
    {
        if (_starts[source].Length < now.Length) _starts[source] = new double[now.Length];
        if (_gain.Length < now.Length) _gain = new double[now.Length];
        var start = _starts[source];
        for (int i = 0; i < now.Length; i++)
        {
            if (!carried) _gain[i] = 0;
            start[i] = Math.Max(0, now[i] - Math.Max(0, _gain[i]));
        }
        _has[source] = true;
    }

    // The copy of the fence's outline for this look: the last one while the fence still holds its list with the same
    // corners at the same places, else a new copy (none for an outline too big to copy, nothing built for it).
    private FenceOutline? OutlineOf(List<BoundaryPoint> corners)
    {
        var copy = _copy;
        if (copy is not null && copy.IsOutlineOf(corners)) return copy;
        copy = FenceOutline.Copy(corners, _mostCorners);
        _copy = copy;
        if (copy is not null) OutlinesCopied++;
        return copy;
    }
}
