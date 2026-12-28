// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Services.PathPlanning;

/// <summary>
/// Ground already worked, as the way through the headland judges it (fork only): how many of 5 × 5
/// points round a place the coverage map has painted. Not one point: two passes side by side leave a
/// few centimetres unpainted between them now and then, and one point on such a sliver would make it
/// a strip of crop still to do that no way could cross. A strip under about a fifth of the patch
/// (0.1 m on the grid's 0.5 m cells) leaves 20 of 25 painted; a real strip left unworked, a pass
/// still to do, leaves none.
/// </summary>
public static class WorkedGround
{
    /// <summary>The points looked at: 5 × 5.</summary>
    public const int Samples = 25;

    /// <summary>A cell of the search's grid is worked with this many of its points painted (60 %),
    /// the points spread over the cell.</summary>
    public const int OnTheGrid = 15;

    /// <summary>The way found is checked again on the map as it is, with the points 0.1 m apart round
    /// each place the tractor's middle passes over the crop: this many painted (40 %). Less than the
    /// grid asks: the grid's cells do not lie where the way's points do, and on the grid the pivot keeps
    /// its room from every cell still to do; this only catches a way over ground mostly not worked.</summary>
    public const int UnderThePivot = 10;

    /// <summary>The patch the way's points are checked on (m): 5 points 0.1 m apart, the map's own cells.</summary>
    public const double PivotPatch = 0.5;

    /// <summary>How many of the 5 × 5 points spread evenly over a square of side <paramref name="side"/>
    /// centred on (e, n) are painted.</summary>
    public static int Painted(Func<double, double, bool> covered, double e, double n, double side)
    {
        double step = side / 5;
        double e0 = e - 2 * step, n0 = n - 2 * step;
        int count = 0;
        for (int j = 0; j < 5; j++)
            for (int i = 0; i < 5; i++)
                if (covered(e0 + i * step, n0 + j * step)) count++;
        return count;
    }
}
