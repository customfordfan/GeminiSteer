// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// The fork's extras switched off on this computer (<see cref="ForkExtras"/>; fork only), and the buttons hidden from the
/// map's bars (<see cref="BarButtons"/>) and the quick buttons put on the bottom bar (<see cref="Models.QuickButtons"/>). Kept in AppSettings, not in
/// a vehicle or tool profile: it is how this app works, not a fact about a machine. Written on the host loop by
/// <c>ForkExtrasService</c>; read anywhere, the GPS cycle's worker too (one 32-bit value, read whole).
/// </summary>
public class ForkExtrasConfig : SettingsObject
{
    private ForkExtra _off = ForkExtras.OffByDefault;

    /// <summary>The extras switched off; by default only those off by default (<see cref="ForkExtras.OffByDefault"/>).</summary>
    public ForkExtra Off
    {
        get => _off;
        set => Set(ref _off, value);
    }

    /// <summary>Is <paramref name="extra"/> on (not switched off)?</summary>
    public bool IsOn(ForkExtra extra) => (_off & extra) == 0;

    private BarButton _hiddenButtons;

    /// <summary>
    /// The buttons hidden from the map's bars on the *Bar Buttons* page (<see cref="BarButtons"/>), by default none.
    /// Hidden while <see cref="ForkExtra.BarButtonsHidden"/> is on; read by the page only.
    /// </summary>
    public BarButton HiddenButtons
    {
        get => _hiddenButtons;
        set => Set(ref _hiddenButtons, value);
    }

    private QuickButton _quickButtons;

    /// <summary>
    /// The quick buttons on the bottom bar, picked on the *Bar Buttons* page (<see cref="Models.QuickButtons"/>), by definition
    /// none, at most <see cref="Models.QuickButtons.MostShown"/> (<c>ForkExtrasService.SetQuickButton</c> refuses a sixth).
    /// Shown while <see cref="ForkExtra.BarButtonsHidden"/> is on; read by the page only.
    /// </summary>
    public QuickButton QuickButtons
    {
        get => _quickButtons;
        set => Set(ref _quickButtons, value);
    }
}
