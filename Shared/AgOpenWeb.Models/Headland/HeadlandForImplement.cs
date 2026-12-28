// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.Headland;

/// <summary>
/// The headland offered to an implement that has none of its own in a field yet (fork only,
/// <c>PerImplementService</c>): whole passes of its width, so its headland laps fill the headland
/// exactly. At the ends of the passes, the passes that hold the room its U-turn needs: the U-turn's distance
/// from the boundary plus twice its radius (a turn as wide as it is deep, from the turn line in); at the
/// sides, one pass. A tester's 3 m trailed drill with a U-turn radius of 8 m and 2 m from the boundary gets
/// 18 m (6 passes) at the ends and 3 m at the sides, his own rule for that drill; the 8 m sprayer's headland
/// it was using (24 m and 8 m) left 2 2/3 passes at the sides (Eucaliptal, 3 Dec 2026).
/// </summary>
public static class HeadlandForImplement
{
    /// <summary>The room along the passes a U-turn takes at their end: its distance from the boundary plus its
    /// diameter.</summary>
    public static double TurnRoom(double uTurnRadius, double distanceFromBoundary) =>
        Math.Max(0.0, Finite(distanceFromBoundary)) + 2.0 * Math.Max(0.0, Finite(uTurnRadius));

    /// <summary>The fewest whole passes of <paramref name="passWidth"/> that hold <paramref name="metres"/>; at
    /// least one.</summary>
    public static int PassesFor(double metres, double passWidth)
    {
        if (!(passWidth > 0) || !double.IsFinite(passWidth)) return 1;
        // A centimetre's grace: 18 m in passes of 3 m is 6 passes, not 7 for a rounding.
        double n = Math.Ceiling(Math.Max(0.0, Finite(metres)) / passWidth - 0.01 / passWidth);
        return Math.Max(1, (int)Math.Min(n, 1000));
    }

    /// <summary>The headland offered: <see cref="Widths.Ends"/> at the ends of the passes (and all round for a
    /// whole-boundary headland), <see cref="Widths.Sides"/> at their sides (a headland along the passes).</summary>
    public static Widths Offer(double passWidth, double uTurnRadius, double distanceFromBoundary)
    {
        int ends = PassesFor(TurnRoom(uTurnRadius, distanceFromBoundary), passWidth);
        return new Widths(ends * passWidth, passWidth, ends, 1);
    }

    /// <summary>Whether two widths are the same headland (within a centimetre).</summary>
    public static bool Same(double a, double b) => Math.Abs(a - b) < 0.01;

    private static double Finite(double v) => double.IsFinite(v) ? v : 0.0;

    /// <summary>A headland's widths in metres and in passes of the implement's width.</summary>
    public readonly record struct Widths(double Ends, double Sides, int EndPasses, int SidePasses);
}
