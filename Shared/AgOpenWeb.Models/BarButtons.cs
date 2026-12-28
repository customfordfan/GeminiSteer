// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models;

/// <summary>
/// A button on the map's bars that the operator can hide on the *Bar Buttons* page, one he never uses (fork only). The
/// page marks each with <c>data-bb="key"</c> and hides it while it is in <see cref="Configuration.ForkExtrasConfig.HiddenButtons"/>
/// and Fork Extras › <see cref="ForkExtra.BarButtonsHidden"/> is on. AutoSteer, the section buttons (manual, auto,
/// ISOBUS), the U-turn button and the File / Application Menu are never in the list: what stops or starts the machine
/// stays on the screen, and so does the way back to this page.
/// </summary>
[Flags]
public enum BarButton : uint
{
    None = 0,
    // The bottom bar.
    UTurnSkipRows = 1,
    UTurnSkipMode = 2,
    MappingColour = 4,
    ResetTool = 8,
    SectionsInHeadland = 16,
    Headland = 32,
    Flags = 64,
    Nudge = 128,
    SnapToPivot = 256,
    TramLines = 512,
    AbLineMenu = 1024,
    // The right bar.
    Contour = 2048,
    NextTrack = 4096,
    AutoTrack = 8192,
    AllLines = 8388608,
    // The left bar.
    ScreenAndAlerts = 16384,
    Tools = 32768,
    VehicleConfig = 65536,
    AutoSteerConfig = 131072,
    FieldOperations = 262144,
    FieldTools = 524288,
    VirtualTerminal = 1048576,
    WebCards = 2097152,
    NetworkIo = 4194304,
}

/// <summary>One button on the page: its bit, the key it is saved and sent under, its bar and its name.</summary>
public sealed record BarButtonInfo(BarButton Button, string Key, string Bar, string Name);

/// <summary>The buttons that can be hidden from the map's bars, and their saved form (fork only).</summary>
public static class BarButtons
{
    public const string Bottom = "bottom", Right = "right", Left = "left";

    /// <summary>Every button that can be hidden, in the page's order. The page's own list (<c>js/bar-buttons.js</c>) has the same keys.</summary>
    public static IReadOnlyList<BarButtonInfo> All { get; } = new[]
    {
        new BarButtonInfo(BarButton.UTurnSkipRows, "skipRows", Bottom, "U-turn skip rows"),
        new BarButtonInfo(BarButton.UTurnSkipMode, "skipMode", Bottom, "U-turn skip mode"),
        new BarButtonInfo(BarButton.MappingColour, "mappingColour", Bottom, "Section mapping colour"),
        new BarButtonInfo(BarButton.ResetTool, "resetTool", Bottom, "Reset tool heading"),
        new BarButtonInfo(BarButton.SectionsInHeadland, "sectionsInHeadland", Bottom, "Section control in headland"),
        new BarButtonInfo(BarButton.Headland, "headland", Bottom, "Headland on/off"),
        new BarButtonInfo(BarButton.Flags, "flags", Bottom, "Flags"),
        new BarButtonInfo(BarButton.Nudge, "nudge", Bottom, "Nudge line left and right"),
        new BarButtonInfo(BarButton.SnapToPivot, "snapToPivot", Bottom, "Snap to pivot"),
        new BarButtonInfo(BarButton.TramLines, "tramLines", Bottom, "Tram lines"),
        new BarButtonInfo(BarButton.AbLineMenu, "abLineMenu", Bottom, "AB line options"),
        new BarButtonInfo(BarButton.Contour, "contour", Right, "Contour"),
        new BarButtonInfo(BarButton.NextTrack, "nextTrack", Right, "Next and previous track"),
        new BarButtonInfo(BarButton.AutoTrack, "autoTrack", Right, "Auto track"),
        new BarButtonInfo(BarButton.AllLines, "allLines", Right, "Show all lines"),
        new BarButtonInfo(BarButton.ScreenAndAlerts, "screenAlerts", Left, "Screen & Alerts"),
        new BarButtonInfo(BarButton.Tools, "tools", Left, "Tools"),
        new BarButtonInfo(BarButton.VehicleConfig, "vehicle", Left, "Vehicle & Tool Configuration"),
        new BarButtonInfo(BarButton.AutoSteerConfig, "autoSteerConfig", Left, "AutoSteer Configuration"),
        new BarButtonInfo(BarButton.FieldOperations, "fieldOps", Left, "Field Operations"),
        new BarButtonInfo(BarButton.FieldTools, "fieldTools", Left, "Field Tools"),
        new BarButtonInfo(BarButton.VirtualTerminal, "vt", Left, "Virtual Terminal"),
        new BarButtonInfo(BarButton.WebCards, "webCards", Left, "Web Cards"),
        new BarButtonInfo(BarButton.NetworkIo, "network", Left, "Network IO"),
    };

    /// <summary>The button saved and sent under <paramref name="key"/>, or null for a key no button has.</summary>
    public static BarButtonInfo? Find(string key) => All.FirstOrDefault(x => x.Key == key);

    /// <summary>The buttons the saved keys name; a key no button has (one taken out since) is left out.</summary>
    public static BarButton FromKeys(IEnumerable<string>? keys)
    {
        var set = BarButton.None;
        foreach (var k in keys ?? Array.Empty<string>())
            if (Find(k) is { } x) set |= x.Button;
        return set;
    }

    /// <summary>The keys of the buttons in <paramref name="set"/>, in the page's order, to be saved.</summary>
    public static List<string> ToKeys(BarButton set) => All.Where(x => (set & x.Button) != 0).Select(x => x.Key).ToList();

    /// <summary>One line for the log and the bug report: "none", or the names of the buttons hidden.</summary>
    public static string Describe(BarButton hidden) =>
        hidden == BarButton.None ? "none" : string.Join(", ", All.Where(x => (hidden & x.Button) != 0).Select(x => x.Name));
}
