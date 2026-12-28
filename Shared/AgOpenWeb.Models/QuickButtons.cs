// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models;

/// <summary>
/// A quick button on the map's bottom bar, after the AB line button: one tap starts a line the way the Quick AB dialog's
/// mode of the same name does, opens the Tracks manager, or makes the pass shown a highlighted tram pass
/// (<see cref="TramHere"/>) (fork only). The operator picks up to <see cref="QuickButtons.MostShown"/> on the *Bar
/// Buttons* page; none by definition. Shown while Fork Extras › <see cref="ForkExtra.BarButtonsHidden"/> is on. There is
/// no A+ among them: a line made in one press takes the heading of that moment, and an installer's customers made
/// crooked lines with it (Derek, 20 Dec 2026); the straight one is Drive AB, where the operator presses A and then B.
/// </summary>
[Flags]
public enum QuickButton : uint
{
    None = 0,
    DriveAB = 1,
    RecordCurve = 2,
    BoundaryCurve = 4,
    LongestEdge = 8,
    DrawStraight = 16,
    DrawCurve = 32,
    Tracks = 64,
    /// <summary>The pass shown becomes a highlighted tram pass and the others move with it, as Tool › Tram › *Use the
    /// pass shown* (an installer: "a quick access nudge tramline button would be good", 24 Dec 2026).</summary>
    TramHere = 128,
}

/// <summary>One quick button: its bit, the key it is saved and sent under (the Quick AB dialog's mode,
/// <c>tracks</c> for the Tracks manager, or <c>tramHere</c>), and its name.</summary>
public sealed record QuickButtonInfo(QuickButton Button, string Key, string Name);

/// <summary>The quick buttons the operator may put on the bottom bar, and their saved form (fork only).</summary>
public static class QuickButtons
{
    /// <summary>How many the bar shows at most: a tablet's bottom bar has room for five more buttons beside its own.</summary>
    public const int MostShown = 5;

    /// <summary>Every quick button, in the bar's and the page's order. The page's own list (<c>js/bar-buttons.js</c>)
    /// has the same keys and bits, and each is a button marked <c>data-qb="key"</c> in <c>index.html</c>.</summary>
    public static IReadOnlyList<QuickButtonInfo> All { get; } = new[]
    {
        new QuickButtonInfo(QuickButton.DriveAB, "driveAB", "Drive AB"),
        new QuickButtonInfo(QuickButton.RecordCurve, "recordCurve", "Record a curve"),
        new QuickButtonInfo(QuickButton.BoundaryCurve, "boundaryCurve", "Curve along the boundary"),
        new QuickButtonInfo(QuickButton.LongestEdge, "boundaryEdge", "AB line on the longest edge"),
        new QuickButtonInfo(QuickButton.DrawStraight, "drawStraight", "Draw a straight line on the map"),
        new QuickButtonInfo(QuickButton.DrawCurve, "drawCurve", "Draw a curve on the map"),
        new QuickButtonInfo(QuickButton.Tracks, "tracks", "Tracks"),
        new QuickButtonInfo(QuickButton.TramHere, "tramHere", "Tram pass here"),
    };

    /// <summary>The quick button saved and sent under <paramref name="key"/>, or null for a key none has.</summary>
    public static QuickButtonInfo? Find(string key) => All.FirstOrDefault(x => x.Key == key);

    /// <summary>How many quick buttons <paramref name="set"/> holds.</summary>
    public static int Count(QuickButton set) => All.Count(x => (set & x.Button) != 0);

    /// <summary>
    /// The quick buttons the saved keys name, at most <see cref="MostShown"/> in the bar's order: a key none has (one
    /// taken out since) is left out, and so are those past the fifth (a file written by hand), as the bar shows five.
    /// </summary>
    public static QuickButton FromKeys(IEnumerable<string>? keys)
    {
        var named = QuickButton.None;
        foreach (var k in keys ?? Array.Empty<string>())
            if (Find(k) is { } x) named |= x.Button;
        return AtMostShown(named);
    }

    /// <summary><paramref name="set"/> with only its first <see cref="MostShown"/> in the bar's order.</summary>
    public static QuickButton AtMostShown(QuickButton set)
    {
        var kept = QuickButton.None;
        int n = 0;
        foreach (var x in All)
            if ((set & x.Button) != 0 && n++ < MostShown) kept |= x.Button;
        return kept;
    }

    /// <summary>The keys of the quick buttons in <paramref name="set"/>, in the bar's order, to be saved.</summary>
    public static List<string> ToKeys(QuickButton set) => All.Where(x => (set & x.Button) != 0).Select(x => x.Key).ToList();

    /// <summary>One line for the log and the bug report: "none", or the names of the quick buttons on the bar.</summary>
    public static string Describe(QuickButton set) =>
        set == QuickButton.None ? "none" : string.Join(", ", All.Where(x => (set & x.Button) != 0).Select(x => x.Name));
}
