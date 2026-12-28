// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.GPS;

/// <summary>
/// How far a trailed implement slides for each degree the tractor leans, learned while it works (fork only;
/// <see cref="ImplementLineShift"/> uses it where the slip cannot be measured yet: the first metres of a pass, with the
/// implement still swinging in behind the tractor). A straight line, slip = a + b × roll, put through the slips measured
/// by least squares, each weighted by the metres it was measured over. Older measures fade over <see cref="FarM"/>
/// metres, so the line is the ground and the soil of the last few passes, not of the whole day.
///
/// <para>On the flat the roll hardly changes, and a slope b read from its noise would be thrown about: b is pulled to 0 by
/// <see cref="PullM"/>, which measures on slopes soon outweigh, and held between 0 and <see cref="MaxPerDegM"/> (an
/// implement slides downhill, never up). With b at 0 the line is the mean slip. Nothing is said before
/// <see cref="NeedM"/> metres are measured. Kept in memory only: each start of the app learns it again.</para>
///
/// <para>Learned so from a tester's no-till drill (3 m, trailed): 0.83 cm a degree on 8 Dec 2026, 0.89 on 11 Dec, 0.82 on
/// 24 Dec, with 2 to 4 cm left of the model on level ground.</para>
/// </summary>
public sealed class ImplementSlipByRoll
{
    /// <summary>A measure weighs a third (1/e) of a new one once this many metres were measured after it.</summary>
    public const double FarM = 2000;

    /// <summary>Metres measured before anything is said.</summary>
    public const double NeedM = 50;

    /// <summary>The pull of the slip a degree to 0, in metres × degrees²: as much as 250 m measured 2° from the mean
    /// roll.</summary>
    public const double PullM = 1000;

    /// <summary>The slip a degree is taken as this at most (2 cm: twice what was measured).</summary>
    public const double MaxPerDegM = 0.02;

    // sums over the metres measured, faded: the metres, and roll, slip, roll² and roll × slip times them
    private double _m, _roll, _slip, _rollRoll, _rollSlip;

    /// <summary>Metres measured, the old ones faded.</summary>
    public double MeasuredM => _m;

    /// <summary>Enough is measured for <see cref="At"/> to say something.</summary>
    public bool Known => _m >= NeedM;

    /// <summary>One slip measured over <paramref name="metres"/> metres driven at <paramref name="rollDeg"/> (+ right side
    /// down), + right of the way driven (metres).</summary>
    public void Add(double metres, double rollDeg, double slipM)
    {
        if (!(metres > 0) || !double.IsFinite(metres) || !double.IsFinite(rollDeg) || !double.IsFinite(slipM)) return;
        double fade = Math.Exp(-metres / FarM);
        _m = _m * fade + metres;
        _roll = _roll * fade + metres * rollDeg;
        _slip = _slip * fade + metres * slipM;
        _rollRoll = _rollRoll * fade + metres * rollDeg * rollDeg;
        _rollSlip = _rollSlip * fade + metres * rollDeg * slipM;
    }

    /// <summary>The slip to expect with the tractor leaning <paramref name="rollDeg"/>, + right of the way driven (metres);
    /// NaN before <see cref="NeedM"/> metres are measured.</summary>
    public double At(double rollDeg)
    {
        if (!Known || !double.IsFinite(rollDeg)) return double.NaN;
        return _slip / _m + PerDegM * (rollDeg - _roll / _m);
    }

    /// <summary>The slip a degree of roll (metres), 0 before anything is measured.</summary>
    public double PerDegM
    {
        get
        {
            if (!(_m > 0)) return 0;
            double spread = _rollRoll - _roll * _roll / _m;
            double together = _rollSlip - _roll * _slip / _m;
            return Math.Clamp(together / (spread + PullM), 0, MaxPerDegM);
        }
    }

    /// <summary>Back to nothing measured.</summary>
    public void Forget() => _m = _roll = _slip = _rollRoll = _rollSlip = 0;
}
