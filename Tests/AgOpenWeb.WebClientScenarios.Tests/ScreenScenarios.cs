// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.WebClientScenarios.Tests;

/// <summary>
/// S: one screen at a time, holding control, with a job running. Does everything the operator
/// needs fit, can every button be tapped, do the menus open inside the screen, and do the
/// AutoSteer and section buttons work by touch? (Checklist 12.4, 12.5, 12.8.)
/// </summary>
public static class ScreenScenarios
{
    public const string Group = "S: screens";

    /// <summary>The menus an operator opens in the cab, by the taps that open them.</summary>
    private static readonly (string Name, string[] Taps)[] Menus =
    {
        ("File menu", new[] { "#ln-filemenu" }),
        ("Screen & Alerts", new[] { "#ln-screenalerts" }),
        ("Tools", new[] { "#ln-tools" }),
        ("Vehicle & Tool", new[] { "#ln-vehicle" }),
        ("Vehicle settings", new[] { "#ln-vehicle", "#vth-vehconfig" }),
        ("Tool settings", new[] { "#ln-vehicle", "#vth-toolconfig" }),
        ("AutoSteer", new[] { "#ln-autosteer" }),
        ("AutoSteer, full", new[] { "#ln-autosteer", "#as-expand" }),
        ("Field Operations", new[] { "#ln-fieldops" }),
        ("Field Tools", new[] { "#ln-fieldtools" }),
        ("Network", new[] { "#ln-network" }),
    };

    public static async Task RunAsync(Run run)
    {
        // The screen target: a 10" tablet in landscape (the Panasonic FZ-G1, 1920×1200 at 150% =
        // 1280×800 CSS px). Other screens are out of scope (Docs/WEB_CLIENT.md).
        var d = Device.Tablet10;
        await run.ScenarioAsync(Group, "S1", $"{d.Name} ({d.Size})",
            $"The only screen, holding control, {d.Size} CSS px, touch; a job running on the AB line.",
            s => OneScreenAsync(run, s, "S1", d, "en-US"));

        await run.ScenarioAsync(Group, "S3", "Tick boxes the host answers",
            "The tick boxes whose choice the host keeps (the sim bar's realistic roll, pitch and side draft; Network IO's "
            + "Steer the tractor for the implement), tapped on and off: does each show the host's choice, from the tap on?",
            s => HostAnsweredBoxesAsync(run, s));

        await run.ScenarioAsync(Group, "S2", "10\" tablet in Portuguese",
            "As S1 with the app in Portuguese (pt-PT): the longest labels on the target screen.",
            async s =>
            {
                await run.Rig.SendAsync("app.setLanguage", "pt");
                try { await OneScreenAsync(run, s, "S2", Device.Tablet10, "pt-PT"); }
                finally { await run.Rig.SendAsync("app.setLanguage", "en"); }
            });
    }

    /// <summary>S3: a tick box whose choice the host keeps must show that choice, and the one just tapped while the host
    /// answers. Drawn from the last Status frame on every frame, the sim bar's box went back for a moment after each tap;
    /// Network IO's steering switch kept the page's own value while it had the focus, so once switched off it stayed
    /// ticked, and the next tap sent "off" again (T, 11 Dec 2026).</summary>
    private static async Task HostAnsweredBoxesAsync(Run run, Scenario s)
    {
        var d = Device.Tablet10;
        await using var screen = await run.OpenAsync(d, d.Name);
        if (!await screen.WaitReadyAsync()) { s.Harness("the page did not connect within 20 s"); return; }
        if (!await screen.WaitForAsync("iHoldControl", 5000)) { s.Harness("the only screen did not get control within 5 s"); return; }
        await run.Rig.SetSpeedAsync(0);
        try
        {
            // The sim bar's box.
            if (!await screen.EvalAsync<bool>("() => !!(statusBar && statusBar.simPanelVisible !== false)"))
                await screen.SendAsync("sim.togglePanel");
            if (!await screen.WaitForAsync("statusBar && statusBar.simPanelVisible !== false", 3000)) { s.Harness("the sim bar did not open"); return; }
            foreach (bool want in new[] { true, false })
                await BoxFollowsAsync(run, s, screen, "#sim-real", "#sim-real input", want, "the sim bar's realistic box",
                    () => run.Rig.State.Simulator.IsRealistic == want);

            // Network IO's steering switch, with the implement's GPS on.
            await screen.SendAsync("config.set|conn.implementGpsEnabled:1");
            await screen.EvalAsync<object?>("() => { lnCloseAll(); return null; }");
            if (!(await screen.TapAsync("#ln-network")).Hit) { s.Harness("the Network IO button can't be tapped"); return; }
            if (!await screen.WaitForAsync("!document.getElementById('nio-impl').hidden", 3000)) { s.Harness("Network IO shows no implement GPS"); return; }
            var steer = run.Rig.Store.Connections;
            await screen.EvalAsync<object?>("() => { document.getElementById('nio-impl-steer').scrollIntoView({ block: 'center' }); return null; }");
            await BoxFollowsAsync(run, s, screen, "#nio-impl-steer", "#nio-impl-steer", true, "Steer the tractor for the implement",
                () => steer.ImplementSteerEnabled, confirm: "#dlgc-ok");
            if (steer.ImplementSteerEnabled)
                await BoxFollowsAsync(run, s, screen, "#nio-impl-steer", "#nio-impl-steer", false, "Steer the tractor for the implement",
                    () => !steer.ImplementSteerEnabled);
        }
        finally
        {
            await screen.SendAsync("implementSteer.set|0");
            await screen.SendAsync("config.set|conn.implementGpsEnabled:0");
            await screen.SendAsync("sim.realistic|0");
            await screen.EvalAsync<object?>("() => { lnCloseAll(); return null; }");
        }
    }

    /// <summary>Tap the box to <paramref name="want"/> (and the confirmation, if asked) and watch it every 20 ms until the
    /// host has the choice, then 1 s more: it must show <paramref name="want"/> all along, from the confirmation on.</summary>
    private static async Task BoxFollowsAsync(Run run, Scenario s, Screen screen, string tap, string box, bool want, string name,
        Func<bool> hostHas, string? confirm = null)
    {
        var hit = await screen.TapAsync(tap);
        if (!hit.Hit) { s.Problem(Severity.Layout, "BOX-TAP-FAILED", $"{name}: the box can't be tapped ({hit.Why})"); return; }
        if (confirm != null)
        {
            if (!await screen.WaitForAsync($"document.getElementById('{confirm[1..]}').offsetParent !== null", 2000))
            { s.Problem(Severity.Bug, "BOX-NO-CONFIRM", $"{name}: switching it {(want ? "on" : "off")} asked nothing"); return; }
            await screen.TapAsync(confirm);
        }
        var shown = new List<bool>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long hostAt = -1;
        while (clock.ElapsedMilliseconds < 4000 && (hostAt < 0 || clock.ElapsedMilliseconds - hostAt < 1000))
        {
            shown.Add(await screen.EvalAsync<bool>("sel => document.querySelector(sel).checked", box));
            if (hostAt < 0 && await run.Rig.ReadAsync(hostHas)) hostAt = clock.ElapsedMilliseconds;
            await Task.Delay(20);
        }
        string onOff = want ? "on" : "off";
        if (hostAt < 0) { s.Problem(Severity.Bug, "BOX-NOT-TAKEN", $"{name}: tapped {onOff}, the host did not take it within 4 s"); return; }
        int wrong = shown.Count(v => v != want);
        if (wrong > 0)
            s.Problem(Severity.Bug, "BOX-SHOWS-WRONG", $"{name}: tapped {onOff}, the host took it, and the box showed {(want ? "off" : "on")} "
                + $"in {wrong} of {shown.Count} looks (every 20 ms){(shown[^1] != want ? ", still at the end" : "")}");
        else s.Ok($"{name}: tapped {onOff}, the box shows {onOff} from the tap on, and the host has it");
    }

    private static async Task OneScreenAsync(Run run, Scenario s, string code, Device d, string locale)
    {
        await using var screen = await run.OpenAsync(d, d.Name, locale: locale);
        if (!await screen.WaitReadyAsync()) { s.Harness("the page did not connect within 20 s"); return; }
        if (!await screen.WaitForAsync("iHoldControl", 5000))
            s.Problem(Severity.Bug, "SOLE-SCREEN-NO-CONTROL", $"the only screen did not get control within 5 s: {await screen.ViewAsync()}");
        await run.Rig.SetSpeedAsync(8);
        await Task.Delay(1500);
        var lay = await Layout.MeasureAsync(screen);
        s.Step($"page {lay.PageWidth}×{lay.PageHeight} px on a {d.Size} screen; renderer '{lay.Renderer}', {lay.Frames} frames/s; {lay.Controls.Count} buttons in the bars");

        if (lay.PageWidth > d.Width + 1 || lay.PageHeight > d.Height + 1)
            s.Problem(Severity.Layout, "PAGE-SCROLLS", $"the page is {lay.PageWidth}×{lay.PageHeight} px on a {d.Size} screen: it scrolls, and the map with it");
        else s.Ok("the page fits the screen (no page scrolling)");

        // The bars: every button reachable, by a tap or after scrolling its bar.
        var lost = lay.Controls.Where(c => !c.Reachable).ToList();
        foreach (var g in lost.GroupBy(c => c.Group))
            s.Problem(Severity.Layout, "BUTTON-UNREACHABLE",
                $"{g.Key}: {g.Count()} of {lay.Controls.Count(c => c.Group == g.Key)} buttons can't be tapped: "
                + string.Join("; ", g.Take(6).Select(c => $"{Label(c)} {c.How}")) + (g.Count() > 6 ? "; …" : ""));
        var scroll = lay.Controls.Where(c => c.How == "after scrolling its bar").ToList();
        if (scroll.Count > 0)
            s.Note($"{scroll.Count} buttons need their bar scrolled first: " + string.Join(", ", scroll.GroupBy(c => c.Group).Select(g => $"{g.Key} {g.Count()}")));
        if (lost.Count == 0) s.Ok($"all {lay.Controls.Count} buttons of the bars can be tapped" + (scroll.Count > 0 ? " (some after scrolling)" : ""));

        // A finger in a moving cab.
        if (d.Touch)
        {
            var small = lay.Controls.Where(c => c.Reachable && c.MinSide < Layout.MinTouchPx).ToList();
            if (small.Count > 0)
                s.Problem(Severity.Improvement, "SMALL-TOUCH-TARGET",
                    $"{small.Count} buttons are under {Layout.MinTouchPx:0} px on their short side: "
                    + string.Join(", ", small.GroupBy(c => c.Group).Select(g => $"{g.Key}: " + string.Join(" ", g.Take(5).Select(c => $"{Label(c)} {c.Box}")))));
            else s.Ok($"every button is at least {Layout.MinTouchPx:0} px");
        }

        // The readouts the operator glances at.
        foreach (var r in lay.Readouts)
        {
            if (!r.OnScreen) s.Problem(Severity.Layout, "READOUT-OFF-SCREEN", $"the {r.Name} ('{r.Text}') is not on the screen");
            else if (r.Cut) s.Problem(r.Name == "field / job line" ? Severity.Improvement : Severity.Layout, "READOUT-CUT", $"the {r.Name} is cut: '{r.Text}'");
        }
        if (lay.Readouts.All(r => r.OnScreen && !r.Cut)) s.Ok("role, speed, heading, GPS fix, field line and cross-track are on the screen, uncut");

        // The two buttons that move the machine, by touch.
        if (await run.TapUntilAsync(screen, "#rn-steer", () => run.Rig.Vm.IsAutoSteerEngaged))
        {
            s.Ok("tapping AutoSteer engages it");
            await run.ShotAsync(s, screen, $"{code}-{d.Code}.png");
            if (await run.TapUntilAsync(screen, "#rn-steer", () => !run.Rig.Vm.IsAutoSteerEngaged)) s.Ok("tapping it again disengages it");
            else s.Problem(Severity.Bug, "AUTOSTEER-TAP-FAILED", "a second tap on AutoSteer did not disengage it");
        }
        else
        {
            await run.ShotAsync(s, screen, $"{code}-{d.Code}.png");
            s.Problem(Severity.Layout, "AUTOSTEER-TAP-FAILED", $"tapping the AutoSteer button did not engage AutoSteer ({(await screen.TapAsync("#rn-steer")).Why})");
        }
        if (await run.TapUntilAsync(screen, "#rn-auto", () => run.Rig.Vm.IsSectionMasterOn)
            && await run.TapUntilAsync(screen, "#rn-auto", () => !run.Rig.Vm.IsSectionMasterOn))
            s.Ok("tapping the section master turns the sections to Auto and back off");
        else s.Problem(Severity.Layout, "SECTION-MASTER-TAP-FAILED", "the section master button did not switch Auto on and off by touch");
        await run.Rig.SetSpeedAsync(0);

        // The menus.
        foreach (var (name, taps) in Menus)
            await MenuAsync(run, s, screen, d, name, taps);

        // The whole screen as the operator sees it, for reviewing a layout change.
        await run.ShotAsync(s, screen, $"{code}-{d.Code}-screen.png");
        Run.PageErrors(s, screen);
    }

    private static async Task MenuAsync(Run run, Scenario s, Screen screen, Device d, string name, string[] taps)
    {
        await screen.EvalAsync<object?>("() => { lnCloseAll(); return null; }");
        foreach (var sel in taps)
        {
            await screen.ScrollToAsync(sel);
            var tap = await screen.TapAsync(sel);
            if (!tap.Hit)
            {
                s.Problem(Severity.Layout, "MENU-WONT-OPEN", $"{name}: its button {sel} can't be tapped ({tap.Why})");
                return;
            }
            await Task.Delay(350);
        }
        var panel = await Layout.OpenPanelAsync(screen);
        if (panel is not { } p) { s.Problem(Severity.Bug, "MENU-WONT-OPEN", $"{name}: tapping {string.Join(" then ", taps)} opened no panel"); return; }
        var lost = p.Controls.Where(c => !c.Reachable).ToList();
        string where = Run.F($"#{p.Id} {p.W:0}×{p.H:0} px at {p.X:0},{p.Y:0}");
        if (p.X < -1 || p.Y < -1 || p.X + p.W > d.Width + 1 || p.Y + p.H > d.Height + 1)
            s.Note($"{name}: the panel ({where}) runs past the screen's edge");
        if (lost.Count > 0)
        {
            bool close = lost.Any(c => c.Name.Contains("close", StringComparison.OrdinalIgnoreCase) || c.Title is "✕" or "×" || c.Title.StartsWith("‹", StringComparison.Ordinal));
            s.Problem(Severity.Layout, "MENU-CONTROL-UNREACHABLE",
                $"{name} ({where}): {lost.Count} of {p.Controls.Count} controls can't be reached{(close ? ", including its close/back button" : "")}: "
                + string.Join("; ", lost.Take(5).Select(c => $"{Label(c)} {c.How}")) + (lost.Count > 5 ? "; …" : ""));
            await run.ShotAsync(s, screen, $"{s.Row.Code}-{d.Code}-{Slug(name)}.png");
        }
        else s.Ok($"{name}: all {p.Controls.Count} controls reachable ({where})");
        await screen.EvalAsync<object?>("() => { lnCloseAll(); return null; }");
    }

    private static string Label(Control c) => c.Name.StartsWith('#') || c.Name.StartsWith('[') ? c.Name + (c.Title.Length > 0 && c.Title.Length <= 24 ? $" ('{c.Title}')" : "") : $"'{c.Name}'";

    private static string Slug(string s) => new string(s.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Replace("--", "-").Trim('-');
}
