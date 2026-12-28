// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// The curvature the tractor is driving now, measured from its own fixes: how far its heading turned over the last
/// <see cref="WindowM"/> or more of the way driven (fork only). The fence and hard obstacle guards
/// (<see cref="HardFenceGuard.Steering"/>) start their look-ahead from it: the wheels lag the angle the line asks by
/// as long as the steering takes to turn them, and where they are is what the tractor does next. Measured on the
/// tractor's way, it holds on the simulator and on a tractor alike, and a slip of the front wheels with it.
/// <para><b>Thread.</b> The GPS cycle's worker: <see cref="Add"/> once a cycle, <see cref="Curvature"/> read in the
/// same cycle. Nothing allocated after it is made.</para>
/// </summary>
public sealed class DrivenCurvature
{
    /// <summary>The heading's turn is measured over at least this much of the way driven (metres): over less, a
    /// receiver's noise in the heading reads as a tight turn.</summary>
    public const double WindowM = 0.5;

    /// <summary>A step between two fixes longer than this (metres: a jump, fixes lost at speed, another field's
    /// plane), or a turn of the heading wider than <see cref="TurnJumpRad"/>, starts the measure again.</summary>
    public const double JumpM = 2.0;

    /// <summary>A turn of the heading between two fixes wider than this (radians) is no turn driven: the heading
    /// read the other way round (backing up), or set anew.</summary>
    public const double TurnJumpRad = 1.0;

    /// <summary>Fixes kept: 3.2 s at 10 Hz. Slower than <see cref="WindowM"/> in that many fixes (under 0.6 km/h at
    /// 10 Hz) no curvature is measured.</summary>
    private const int Kept = 32;

    private readonly double[] _e = new double[Kept], _n = new double[Kept], _h = new double[Kept], _s = new double[Kept];
    private int _count, _newest;

    /// <summary>
    /// The tractor's place and heading (radians, clockwise from north) at this fix; <paramref name="reversing"/>
    /// forgets every fix (the heading is the way the tractor faces, and backing up it turns the other way). A place
    /// or heading that is no number forgets every fix too.
    /// </summary>
    public void Add(double easting, double northing, double heading, bool reversing = false)
    {
        if (reversing || !double.IsFinite(easting) || !double.IsFinite(northing) || !double.IsFinite(heading))
        {
            Clear();
            return;
        }
        double along = 0;
        if (_count > 0)
        {
            double de = easting - _e[_newest], dn = northing - _n[_newest];
            double step = Math.Sqrt(de * de + dn * dn);
            if (!(step <= JumpM) || Math.Abs(Turn(_h[_newest], heading)) > TurnJumpRad) Clear();
            else along = _s[_newest] + step;
        }
        _newest = _count == 0 ? 0 : (_newest + 1) % Kept;
        _e[_newest] = easting; _n[_newest] = northing; _h[_newest] = heading; _s[_newest] = along;
        if (_count < Kept) _count++;
    }

    /// <summary>Forgets every fix.</summary>
    public void Clear() => _count = 0;

    /// <summary>
    /// The curvature driven (1/m, + = to the right): the heading's turn from the newest fix back to the last fix at
    /// least <see cref="WindowM"/> of the way before it, over that way. No number (NaN) with no such fix kept.
    /// </summary>
    public double Curvature
    {
        get
        {
            if (_count < 2) return double.NaN;
            double s0 = _s[_newest];
            for (int k = 1; k < _count; k++)
            {
                int i = (_newest - k + Kept) % Kept;
                double way = s0 - _s[i];
                if (way >= WindowM) return Turn(_h[i], _h[_newest]) / way;
            }
            return double.NaN;
        }
    }

    /// <summary>
    /// The wheel angle (degrees, + = right) that drives <see cref="Curvature"/> on a tractor of
    /// <paramref name="wheelbase"/>: atan(curvature × wheelbase). No number when the curvature is not measured or
    /// without a wheelbase.
    /// </summary>
    public double WheelAngleDeg(double wheelbase)
    {
        double k = Curvature;
        if (!double.IsFinite(k) || !(wheelbase > 0)) return double.NaN;
        return Math.Atan(k * wheelbase) * 180 / Math.PI;
    }

    /// <summary>The turn from heading <paramref name="from"/> to <paramref name="to"/> (radians), within ±π.</summary>
    private static double Turn(double from, double to)
    {
        double d = (to - from) % (2 * Math.PI);
        if (d > Math.PI) d -= 2 * Math.PI;
        else if (d < -Math.PI) d += 2 * Math.PI;
        return d;
    }
}
