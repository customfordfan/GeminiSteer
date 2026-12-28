// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.GPS;

/// <summary>
/// How far a point is beside a pass, + right of the way driven (fork only; phase 10 of the plan for steering a passive
/// implement: the implement GPS file's <c>impl_xte_cm</c>). A pass of two points is the whole line through them (an AB
/// line's pass, which the map draws across the field); a longer one is its polyline, the nearest of its stretches, and
/// past either end the line its end stretch runs on. Pure; nothing allocated.
/// </summary>
public static class PassLateral
{
    /// <summary>The distance of (<paramref name="e"/>, <paramref name="n"/>) from <paramref name="pass"/>, metres, + right
    /// of the way driven: the pass's own way when <paramref name="headingRad"/> (the way the point travels, radians, 0
    /// north, clockwise) is within 90° of the nearest stretch's, otherwise the other way. NaN with no pass (fewer than two
    /// points), a point or a heading that is not a number, or a pass with no length.</summary>
    public static double RightOf(IReadOnlyList<Vec3>? pass, double e, double n, double headingRad)
    {
        if (pass is null || pass.Count < 2 || !double.IsFinite(e) || !double.IsFinite(n) || !double.IsFinite(headingRad))
            return double.NaN;
        double bestD2 = double.PositiveInfinity, lateral = double.NaN, dirE = 0, dirN = 0;
        int last = pass.Count - 2;
        for (int i = 0; i <= last; i++)
        {
            var a = pass[i];
            var b = pass[i + 1];
            double se = b.Easting - a.Easting, sn = b.Northing - a.Northing;
            double len2 = se * se + sn * sn;
            if (!(len2 > 1e-12)) continue;
            double t = ((e - a.Easting) * se + (n - a.Northing) * sn) / len2;
            // the end stretches run on past their ends; the others stop at theirs
            if (t < 0 && i > 0) t = 0;
            if (t > 1 && i < last) t = 1;
            double pe = a.Easting + t * se, pn = a.Northing + t * sn;
            double de = e - pe, dn = n - pn;
            double d2 = de * de + dn * dn;
            if (d2 >= bestD2) continue;
            bestD2 = d2;
            // right of the stretch's way (its direction turned a quarter clockwise, (sn, -se)); the distance to the
            // nearest point, which is the corner itself beside a bend
            double cross = (e - a.Easting) * sn - (n - a.Northing) * se;
            lateral = cross >= 0 ? Math.Sqrt(d2) : -Math.Sqrt(d2);
            dirE = se; dirN = sn;
        }
        if (double.IsNaN(lateral)) return double.NaN;
        double along = dirE * Math.Sin(headingRad) + dirN * Math.Cos(headingRad);
        return along >= 0 ? lateral : -lateral;
    }
}
