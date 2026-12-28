// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services.Implement;

/// <summary>What the tractor's fix said at one instant: where the model puts the implement, and how the tractor drove.
/// Positions on the field's plane (the Offset Fix in them), headings in radians (0 north, clockwise).</summary>
/// <param name="TimeCentiseconds">The tractor receiver's time of day; -1 none (the simulator).</param>
/// <param name="PinE">The drawbar pin (the cycle's hitch point).</param>
/// <param name="ModelWorkE">The model's working centre (the cycle's tool point).</param>
/// <param name="FixQuality">The tractor receiver's own fix (4 RTK fixed).</param>
/// <param name="RtkHoldM">How far the tractor's position is held from its receiver's (Hold the line when RTK is lost);
/// 0 none. It takes out the tractor receiver's own step, so it is NOT added to the implement's position.</param>
/// <param name="OldCorrections">The fix checks turned it down for its corrections' age alone (older than Max differential
/// age): it is kept for the file and drawn beside, as the app steers by it.</param>
/// <param name="ToolPass">The centre of the pass the implement works (the cycle's <c>GuidanceSnapshot.ToolPass</c>, on
/// the same plane: the Offset Fix moves the tractor and the implement, not the lines); null with no line. The file's
/// <c>impl_xte_cm</c> is the implement's working point measured against it.</param>
public readonly record struct TractorEpoch(
    int TimeCentiseconds,
    double PinE, double PinN,
    double ModelWorkE, double ModelWorkN, double ModelHeadingRad,
    double PivotE, double PivotN, double HeadingRad,
    double SpeedKmh, double RollDeg, double SteerDeg, double CrossTrackM,
    bool AutoSteer, string Pass,
    double DriftE, double DriftN,
    int FixQuality = 0, double RtkHoldM = 0, bool OldCorrections = false,
    IReadOnlyList<AgOpenWeb.Models.Base.Vec3>? ToolPass = null)
{
    /// <summary>No tractor fix at all: every number empty (and no Offset Fix known: the antenna's place is as its
    /// receiver gave it).</summary>
    public static readonly TractorEpoch None = new(-1, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
        double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, false, "",
        0, 0, -1, double.NaN);
}

/// <summary>Why a fix from the implement's GPS gives no pose (it is still written to the file).</summary>
public enum ImplementGpsNoPose
{
    /// <summary>It has one.</summary>
    None = 0,
    /// <summary>The tractor's GPS gave no fix to put it beside.</summary>
    NoTractor,
    /// <summary>The tractor's fix of its time is missing and the nearest is too far off (the tractor's GPS silent).</summary>
    TractorStale,
    /// <summary>The implement's receiver has no fix (quality 0).</summary>
    NoFix,
    /// <summary>No field plane yet.</summary>
    NoPlane,
    /// <summary>The tool is not a trailing one.</summary>
    NotTrailed,
    /// <summary>The antenna is on the pin: no direction.</summary>
    AntennaOnPin,
    /// <summary>The implement's receiver has a fix but no RTK (plain GPS or DGPS): its place is metres out, so the
    /// implement is not drawn there. A receiver that lost its corrections (an NTRIP link down) sends quality 1, and the
    /// map drew a tester's drill 1.5 m beside the model and turned 36° (Couto da Ribeira, 8 Dec 2026).</summary>
    NotRtk,
    /// <summary>A tow-between tool whose antenna's place behind the cart's hitch is not set (Network IO).</summary>
    AntennaNotPlaced,
    /// <summary>A tow-between tool: the cart's length and the antenna's place behind its hitch do not reach the antenna
    /// from the tractor's pin (a measure wrong, or the antenna's place jumped).</summary>
    ChainApart,
}

/// <summary>How the implement's GPS is fitted: the implement's own measures (Network IO) and the model's.</summary>
/// <param name="BehindPin">The pin to the working centre (<c>RigGeometry.ToolBehindPivot</c>).</param>
/// <param name="Trailed">The tool is a trailing one: only then does its centre line run through the pin.</param>
/// <param name="TowBetween">The tool is a tow-between one (a cart between it and the tractor): solved by the cart's
/// length (<paramref name="TankToHitch"/>, the pin to the cart's rear hitch) and the antenna's place behind that hitch
/// (<paramref name="AntennaBehindHitch"/>); <paramref name="BehindPin"/> is then from the cart's hitch.</param>
public readonly record struct ImplementGpsFitting(
    double BehindPin, double AntennaHeight, double AntennaRight, bool RollInvert, double RollZero, bool Trailed,
    bool TowBetween = false, double TankToHitch = 0, double AntennaBehindHitch = 0)
{
    /// <summary>The roll as the app uses it: turned round if set, less its reading on level ground; NaN stays NaN.</summary>
    public double RollUsed(double raw) => double.IsNaN(raw) ? double.NaN : (RollInvert ? -raw : raw) - RollZero;
}

/// <summary>One implement fix put beside the tractor's.</summary>
/// <param name="Paired">The tractor's fix of the same receiver time was found; otherwise the nearest one.</param>
/// <param name="TimeDiffCentiseconds">Implement time less tractor time; 0 when either has none.</param>
/// <param name="Pose">Null when there is none: <paramref name="NoPose"/> says why.</param>
/// <param name="Number">The fix's number in the order the receiver queued it (<c>ImplementGpsReceiver.Queued</c>), as
/// given to <see cref="ImplementGpsTracker.AddImplement"/>; 0 when none was given.</param>
public readonly record struct ImplementGpsSample(
    ImplementGpsFix Fix, TractorEpoch Tractor, bool Paired, int TimeDiffCentiseconds,
    double AntennaE, double AntennaN, double RollUsed, ImplementGpsPose? Pose,
    ImplementGpsNoPose NoPose = ImplementGpsNoPose.None, long Number = 0);

/// <summary>
/// Puts each fix from the implement's GPS beside the tractor's fix of the same instant (fork only). Both receivers send
/// at 10 Hz on the GNSS second, so the same time of day is the same instant: the tractor's last
/// <see cref="RingSize"/> fixes are kept, and an implement fix waits up to <see cref="HoldMs"/> for its tractor fix
/// (the two come over different links). Without one by then it goes with the nearest, marked unpaired, and only when
/// that one is within <see cref="NearCs"/>: beside an older tractor fix (the tractor's GPS silent) it would be drawn
/// where it is not, so it gets no pose. Every fix comes out, with a pose or the reason for none, so every one is
/// written. Pure, for tests: the clock and the plane are given.
/// </summary>
public sealed class ImplementGpsTracker
{
    public const int RingSize = 40;      // 4 s at 10 Hz
    public const long HoldMs = 500;
    public const int SameInstantCs = 2;  // receivers put their time to the hundredth
    public const int NearCs = 30;        // an unpaired fix gets a pose only this near its tractor fix (0.6 m at 7 km/h)
    public const long StaleMs = 1000;    // with no times to compare: the tractor's latest fix no older than this
    private const int MaxPending = 50;
    private const int DayCs = 8_640_000;

    private readonly TractorEpoch[] _ring = new TractorEpoch[RingSize];
    private int _count, _next;
    private readonly List<(ImplementGpsFix Fix, long ArrivedMs, long Number)> _pending = new();
    private long _newestArrivedMs;

    /// <summary>Fixes that came out with no tractor fix at all to put them beside.</summary>
    public long WithoutTractor { get; private set; }
    /// <summary>Fixes lost because nothing took them out (more than <c>MaxPending</c> waiting).</summary>
    public long Lost { get; private set; }

    public void AddTractor(in TractorEpoch epoch, long nowMs)
    {
        _ring[_next] = epoch;
        _next = (_next + 1) % RingSize;
        if (_count < RingSize) _count++;
        _newestArrivedMs = nowMs;
    }

    /// <param name="number">The fix's number in the receiver's queue, carried to its sample (<see cref="ImplementGpsSample.Number"/>).</param>
    public void AddImplement(in ImplementGpsFix fix, long arrivedMs, long number = 0)
    {
        _pending.Add((fix, arrivedMs, number));
        if (_pending.Count > MaxPending) { _pending.RemoveAt(0); Lost++; }
    }

    /// <summary>Forget the tractor's fixes (another plane: they are in the old one's metres). The implement's fixes
    /// still waiting stay, for the tractor's next ones.</summary>
    public void ClearTractor()
    {
        _count = 0; _next = 0;
    }

    /// <summary>Forget everything (the listener stopped, after its last <see cref="Drain"/>).</summary>
    public void Clear()
    {
        ClearTractor();
        _pending.Clear();
    }

    private ref readonly TractorEpoch Newest => ref _ring[(_next + RingSize - 1) % RingSize];

    /// <summary>Time a less time b on the clock of the day (-half a day .. half a day).</summary>
    public static int DiffCs(int a, int b)
    {
        int d = (a - b) % DayCs;
        if (d > DayCs / 2) d -= DayCs;
        if (d < -DayCs / 2) d += DayCs;
        return d;
    }

    /// <summary>Puts every waiting fix that can be beside its tractor fix, in the order they came, and solves it.
    /// <paramref name="toPlane"/> gives a latitude / longitude on the field's plane (null with no plane).</summary>
    public void Drain(long nowMs, ImplementGpsFitting fitting, Func<double, double, (double E, double N)?> toPlane,
        List<ImplementGpsSample> output)
    {
        int i = 0;
        while (i < _pending.Count)
        {
            var (fix, arrived, number) = _pending[i];
            bool waitedOut = nowMs - arrived > HoldMs;
            if (_count == 0)
            {
                // no tractor fix at all: written as it came, with nothing beside it
                if (waitedOut)
                {
                    output.Add(Solve(fix, TractorEpoch.None, false, 0, fitting, toPlane, ImplementGpsNoPose.NoTractor) with { Number = number });
                    _pending.RemoveAt(i);
                    WithoutTractor++;
                }
                else i++;
                continue;
            }
            ref readonly var newest = ref Newest;
            if (fix.TimeCentiseconds < 0 || newest.TimeCentiseconds < 0)
            {
                // no time on one side (the simulator): the tractor's latest fix, unpaired, while it is a fresh one
                bool silent = nowMs - _newestArrivedMs > StaleMs;
                output.Add(Solve(fix, newest, false, 0, fitting, toPlane,
                    silent ? ImplementGpsNoPose.TractorStale : ImplementGpsNoPose.None) with { Number = number });
                _pending.RemoveAt(i);
                continue;
            }
            int best = -1, bestAbs = int.MaxValue;
            for (int k = 0; k < _count; k++)
            {
                int t = _ring[k].TimeCentiseconds;
                if (t < 0) continue;
                int d = Math.Abs(DiffCs(fix.TimeCentiseconds, t));
                if (d < bestAbs) { bestAbs = d; best = k; }
            }
            bool tractorPast = DiffCs(newest.TimeCentiseconds, fix.TimeCentiseconds) > SameInstantCs;
            if (best >= 0 && bestAbs <= SameInstantCs)
            {
                output.Add(Solve(fix, _ring[best], true, DiffCs(fix.TimeCentiseconds, _ring[best].TimeCentiseconds), fitting, toPlane)
                    with { Number = number });
                _pending.RemoveAt(i);
            }
            else if (waitedOut || tractorPast)
            {
                var e = best >= 0 ? _ring[best] : newest;
                int d = DiffCs(fix.TimeCentiseconds, e.TimeCentiseconds);
                output.Add(Solve(fix, e, false, d, fitting, toPlane,
                    Math.Abs(d) > NearCs ? ImplementGpsNoPose.TractorStale : ImplementGpsNoPose.None) with { Number = number });
                _pending.RemoveAt(i);
            }
            else i++;   // its tractor fix is still to come
        }
    }

    /// <summary>A fix quality whose place is good enough to draw the implement by: RTK fixed (4) or RTK float (5).</summary>
    public static bool HasRtk(int fixQuality) => fixQuality == 4 || fixQuality == 5;

    /// <summary>The implement's pose from one fix and the tractor's of that instant, or why it has none
    /// (<paramref name="noPose"/>: a reason the pairing already knows). Public for tests.</summary>
    /// <remarks>One reason is given, the first of: the receiver with no fix (<see cref="ImplementGpsNoPose.NoFix"/>), the
    /// tool (<see cref="ImplementGpsNoPose.NotTrailed"/>: a setting that never changes by itself), the receiver with no RTK
    /// (<see cref="ImplementGpsNoPose.NotRtk"/>), the tractor (the pairing's reason) or the field
    /// (<see cref="ImplementGpsNoPose.NoPlane"/>), the geometry (<see cref="ImplementGpsNoPose.AntennaOnPin"/>). The
    /// file's row keeps the fix quality and the tractor's fix beside it whatever the reason (Sourcery on fork #655).</remarks>
    public static ImplementGpsSample Solve(in ImplementGpsFix fix, in TractorEpoch t, bool paired, int diffCs,
        ImplementGpsFitting fitting, Func<double, double, (double E, double N)?> toPlane,
        ImplementGpsNoPose noPose = ImplementGpsNoPose.None)
    {
        double rollUsed = fitting.RollUsed(fix.Roll);
        // a receiver with no fix still sends numbers (its last, or zeros): they are not a place
        if (fix.FixQuality <= 0)
            return new ImplementGpsSample(fix, t, paired, diffCs, double.NaN, double.NaN, rollUsed, null, ImplementGpsNoPose.NoFix);
        var p = toPlane(fix.Latitude, fix.Longitude);
        // the Offset Fix moves the whole map, so the implement too. The RTK hold is NOT added: it takes out the step
        // the tractor's own receiver made, and the implement's receiver made none of it.
        double ae = double.NaN, an = double.NaN;
        if (p is { } plane) { ae = plane.E + t.DriftE; an = plane.N + t.DriftN; }
        // the setting that never changes by itself first
        if (!fitting.Trailed && !fitting.TowBetween)
            return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, null, ImplementGpsNoPose.NotTrailed);
        // only RTK places the antenna within centimetres: fixed (4) or float (5, drawn pale by the page). Plain GPS and DGPS
        // are metres out, and the pose turns about the pin, so a metre aside is tens of degrees (the file keeps the raw
        // fix). Said before what the field and the tractor lack: a reason of theirs hid it (Sourcery on fork #655)
        if (!HasRtk(fix.FixQuality))
            return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, null, ImplementGpsNoPose.NotRtk);
        if (p is null)
            return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, null,
                noPose != ImplementGpsNoPose.None ? noPose : ImplementGpsNoPose.NoPlane);
        if (noPose != ImplementGpsNoPose.None)
            return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, null, noPose);
        if (fitting.TowBetween)
        {
            if (!(fitting.AntennaBehindHitch >= ImplementGpsGeometry.MinPinDistance))
                return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, null, ImplementGpsNoPose.AntennaNotPlaced);
            var tbt = ImplementGpsGeometry.SolveTowBetween(ae, an, rollUsed, fix.Heading, t.PinE, t.PinN,
                fitting.TankToHitch, fitting.AntennaBehindHitch, fitting.BehindPin, fitting.AntennaHeight,
                fitting.AntennaRight, t.ModelWorkE, t.ModelWorkN, t.ModelHeadingRad);
            return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, tbt,
                tbt == null ? ImplementGpsNoPose.ChainApart : ImplementGpsNoPose.None);
        }
        var pose = ImplementGpsGeometry.Solve(ae, an, rollUsed, fix.Heading, t.PinE, t.PinN, fitting.BehindPin,
            fitting.AntennaHeight, fitting.AntennaRight, t.ModelWorkE, t.ModelWorkN, t.ModelHeadingRad);
        return new ImplementGpsSample(fix, t, paired, diffCs, ae, an, rollUsed, pose,
            pose == null ? ImplementGpsNoPose.AntennaOnPin : ImplementGpsNoPose.None);
    }
}
