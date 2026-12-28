// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.Guidance;

/// <summary>
/// Which passes the map highlights as tram passes (fork only; Tool › Tram › <i>Highlight tram passes</i>,
/// <see cref="Configuration.TramConfig.HighlightPasses"/>). A drill or a planter leaves the sprayer's wheel tracks
/// unsown on one pass in every N, N the tram width over the pass width; a combine's or a drill's own terminal shows
/// those passes, and the operator works the field by them (an installer's customers, 20 Dec 2026). Pure arithmetic: the
/// lines are made by the GPS cycle (<c>GuidanceStep</c>).
/// <para>A pass is numbered as the guidance counts it (<c>HowManyPathsAway</c>): 0 is 1R, the pass on the line,
/// 1 is 2R, -1 is 1L. The count goes on across the line, so with the first tram pass at 1R and every 8th pass
/// highlighted, 1R, 9R, 17R … and 8L, 16L … are, the same 8 passes apart on both sides.</para>
/// </summary>
public static class TramPassRule
{
    /// <summary>How many tram passes either side of the pass shown are drawn, in tram widths.</summary>
    public const int Reach = 3;

    /// <summary>The share of a pass the tram width may be off a whole number of passes and still be told as whole.</summary>
    public const double WholeTolerance = 0.02;

    /// <summary>
    /// One pass in how many is a tram pass: the tram width over the pass width to the nearest whole number;
    /// 0 (nothing highlighted) when it comes to under 2 or a width is not a positive number.
    /// </summary>
    public static int Every(double tramWidth, double passWidth)
    {
        if (!double.IsFinite(tramWidth) || !double.IsFinite(passWidth) || tramWidth <= 0 || passWidth <= 0) return 0;
        double n = Math.Round(tramWidth / passWidth, MidpointRounding.AwayFromZero);
        return n >= 2 && n <= 999 ? (int)n : 0;
    }

    /// <summary>Whether the tram width is a whole number of passes, within <see cref="WholeTolerance"/> of a pass.</summary>
    public static bool IsWhole(double tramWidth, double passWidth)
    {
        int n = Every(tramWidth, passWidth);
        return n > 0 && Math.Abs(tramWidth / passWidth - n) <= WholeTolerance;
    }

    /// <summary>The pass number (0 = 1R) of the first tram pass as the operator gives it (1 = 1R).</summary>
    public static int FirstPassIndex(int firstPass) => firstPass - 1;

    /// <summary>Whether pass <paramref name="pass"/> (0 = 1R) is a tram pass.</summary>
    public static bool IsTramPass(int pass, int firstPass, int every)
    {
        if (every < 2) return false;
        long d = (long)pass - FirstPassIndex(firstPass);
        return ((d % every) + every) % every == 0;
    }

    /// <summary>The first tram pass to give (1 = 1R) so that pass <paramref name="pass"/> is one: the smallest.</summary>
    public static int FirstFor(int pass, int every)
    {
        if (every < 2) return 1;
        return (int)((((long)pass % every) + every) % every) + 1;
    }

    /// <summary>The pass label the screen shows: 0 is "1R", -1 is "1L".</summary>
    public static string Label(int pass) => pass >= 0 ? (pass + 1) + "R" : (-pass) + "L";

    /// <summary>
    /// The tram passes within <see cref="Reach"/> tram widths of <paramref name="shown"/>, in order across the field,
    /// written into <paramref name="into"/> (cleared first). The pass shown itself is left out: it is told apart
    /// (<see cref="TramPassLines.OnPassShown"/>).
    /// </summary>
    public static void Near(int shown, int firstPass, int every, List<int> into)
    {
        into.Clear();
        if (every < 2) return;
        int reach = Reach * every;
        for (int q = shown - reach; q <= shown + reach; q++)
            if (q != shown && IsTramPass(q, firstPass, every)) into.Add(q);
    }
}

/// <summary>
/// The tram passes the map highlights near the pass shown, as the GPS cycle made them (fork only): each line as the
/// extra guidelines are (an AB line's two points moved across, a curve's offset pass), whether the pass shown is one,
/// and one pass in how many is. One object replaced whole; null when nothing is highlighted.
/// </summary>
public sealed record TramPassLines(IReadOnlyList<IReadOnlyList<Vec3>> Lines, bool OnPassShown, int Every);
