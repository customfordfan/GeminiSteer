// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// Which point a new AB line or curve is recorded from, and where that point is now (fork only). The operator chooses
/// <see cref="RecordingPoint.Tractor"/> (the pivot, as AgOpenGPS records) or, while the implement's own GPS is working,
/// <see cref="RecordingPoint.Implement"/> (its working centre where that GPS puts it). The creators (Drive AB, A+, a
/// recorded curve or pivot) ask <see cref="TryGet"/> for each point they take.
///
/// <para>The implement's point is only given from a pose that can be trusted: the implement's receiver RTK fixed and
/// paired with the tractor's fix of the same instant (<see cref="ImplementGpsView.PoseReady"/> 1), made in the last
/// second. Otherwise it says why and gives no point, and the tractor's is never put in its place: a line with some of
/// its points from one and some from the other would be neither.</para>
///
/// <para><b>Thread.</b> Host loop only, as the service that owns it: <see cref="Choice"/> is set by the web command
/// and read by the creators and the GPS handling, all there. The implement's view is the one object
/// <see cref="ImplementGpsService.View"/> replaces whole.</para>
/// </summary>
public sealed class RecordingPointPicker
{
    /// <summary>How old the implement's pose may be and still be taken (the map draws it up to 2 s).</summary>
    public const long MaxPoseAgeMs = 1000;

    private readonly Func<ImplementGpsView> _view;
    private readonly Func<long> _nowMs;
    private bool _gapTold;

    /// <param name="view">The implement GPS's view (<see cref="ImplementGpsService.View"/>).</param>
    /// <param name="nowMs">The clock the view's sample time is on (<see cref="Environment.TickCount64"/>).</param>
    public RecordingPointPicker(Func<ImplementGpsView> view, Func<long>? nowMs = null)
    {
        _view = view;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    /// <summary>The point the operator chose. Not saved: the tractor's each time the app starts.</summary>
    public RecordingPoint Choice { get; set; } = RecordingPoint.Tractor;

    /// <summary>The point of this moment (<paramref name="tool"/>: the model's tool pose, <see cref="IToolPositionService.Pose"/>): the tractor's as given, or the implement's. False with <paramref name="why"/>
    /// (plain words for the operator) when the implement's is chosen and not known.</summary>
    public bool TryGet(ToolPose tool, double tractorEasting, double tractorNorthing, double tractorHeadingDeg,
        out double easting, out double northing, out double headingDeg, out string? why)
    {
        why = null;
        if (Choice == RecordingPoint.Tractor)
        {
            easting = tractorEasting; northing = tractorNorthing; headingDeg = tractorHeadingDeg;
            return true;
        }
        easting = northing = headingDeg = 0;
        var v = _view();
        if (!v.Enabled) { why = "The implement's GPS is off: choose the tractor or switch it on in Network IO"; return false; }
        if (!v.Heard) { why = "The implement's GPS is not heard: no implement position to record"; return false; }
        if (!tool.HasPosition) { why = "The implement has no position yet"; return false; }
        if (!v.HasPose || v.SampleMs == 0 || _nowMs() - v.SampleMs > MaxPoseAgeMs)
        {
            why = "The implement's position is not known just now: no implement position to record";
            return false;
        }
        if (v.PoseReady != 1)
        {
            why = "The implement's GPS has no RTK fix (or its fix is not matched to the tractor's): its position is not good enough to record";
            return false;
        }
        var p = ImplementRecordingPlace.Place(tool.Position.Easting, tool.Position.Northing, tool.Heading,
            v.AcrossM, v.AlongM, v.HeadingDiffDeg);
        easting = p.Easting; northing = p.Northing; headingDeg = p.HeadingRad * 180.0 / Math.PI;
        return true;
    }

    /// <summary>For a recording that asks at each fix: true once when a point is first missing after one was
    /// there (so the operator is told, not told again at every fix); false while it stays missing, and again after it
    /// came back.</summary>
    public bool ShouldTellGap(bool gotPoint)
    {
        if (gotPoint) { _gapTold = false; return false; }
        if (_gapTold) return false;
        _gapTold = true;
        return true;
    }

}

/// <summary>A point a line is recorded from (the pivot's or the implement's), easting and northing in metres, the
/// heading in degrees.</summary>
public readonly record struct RecordingFix(double Easting, double Northing, double HeadingDeg);

/// <summary>What the operator is told when the point asked for is not known (<see cref="ImplementGpsService.TryRecordingPoint(ToolPose, double, double, double, out RecordingFix, RecordingUse)"/>).</summary>
public enum RecordingUse
{
    /// <summary>One point asked for (Drive AB's A or B, the start of a curve): told why, at once.</summary>
    Point,
    /// <summary>The A+ line: told why and that no line is made.</summary>
    APlus,
    /// <summary>A point that is only a bonus (a curve's last point): nothing told.</summary>
    Quiet,
    /// <summary>A point at each fix of a curve being recorded: told once when it goes missing, not at every fix.</summary>
    EachFix,
}
