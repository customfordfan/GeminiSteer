// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The section strip folds down to a dotted line (js/overlays.js, js/bars.js): a view change only, kept in the browser,
/// that needs no control and sends nothing, so the master Auto / On buttons on the right bar are untouched.
/// </summary>
[TestFixture]
public class SectionBarMinimizeTests
{
    [Test]
    public void The_strip_has_a_handle_that_folds_it_without_sending_a_command()
    {
        var overlays = Read("js", "overlays.js");
        var bars = Read("js", "bars.js");
        var css = Read("css", "map-hud.css");
        Assert.That(overlays, Does.Contain("sec-handle"));
        Assert.That(overlays, Does.Contain("localStorage.setItem(SEC_MIN_KEY"));
        Assert.That(css, Does.Contain("#sectionbar.minimized .sec-row"));
        Assert.That(css, Does.Not.Contain("dotted"), "a collapse arrow, not a dotted line");
        var handler = bars.Substring(bars.IndexOf("closest('.sec-handle')", StringComparison.Ordinal));
        handler = handler.Substring(0, handler.IndexOf('\n'));
        Assert.That(handler, Does.Contain("setSectionBarMinimized"));
        Assert.That(handler, Does.Not.Contain("transport.send"));
    }

    [Test]
    public void The_handle_is_a_fingers_size_and_comes_after_the_section_buttons()
    {
        // 28 px was hard to tap, and as the bar's first button it was pressed in place of section 1.
        Assert.That(Read("js", "overlays.js"), Does.Contain("sectionBar.append(h)").And.Not.Contain("sectionBar.prepend(h)"));
        var css = Read("css", "map-hud.css");
        Assert.That(Px(css, "#sectionbar .sec-handle {", "width"), Is.GreaterThanOrEqualTo(40));
        Assert.That(Px(css, "#sectionbar.minimized {", "min-height"), Is.GreaterThanOrEqualTo(40), "folded too");
        Assert.That(Px(css, "#sectionbar { position: relative;", "padding-left"),
            Is.GreaterThanOrEqualTo(Px(css, "#sectionbar .sec-handle {", "width") + 4), "clear of the section buttons");
    }

    [Test]
    public void The_section_buttons_squeeze_to_fit_an_upright_screen()
    {
        var css = Read("css", "map-hud.css");
        Assert.That(css, Does.Contain("max-width: calc(100 * var(--vw) - var(--win-sal) - var(--win-sar))"));
        Assert.That(css, Does.Contain("width: 46px; min-width: 0; flex-shrink: 1;"));
    }

    [Test]
    public void Folded_the_stack_closes_up_and_the_android_left_bar_keeps_to_the_screens_edge()
    {
        var css = Read("css", "map-hud.css");
        Assert.That(css, Does.Contain("#bottomstack:has(#sectionbar.minimized) { gap: 0; }"));
        var nav = Read("css", "panels.css");
        Assert.That(nav, Does.Contain("html.android-app { --nav-l: var(--map-l); }").And.Contain("left: var(--nav-l, var(--sal));"));
        Assert.That(Read("js", "overlays.js"), Does.Contain("classList.toggle('android-app', inAndroidApp)"));
    }

    [Test]
    public void The_bottom_bar_and_both_side_bars_scroll_under_a_finger()
    {
        Assert.That(Read("css", "map-hud.css"), Does.Contain("overflow-x: auto; overflow-y: hidden;").And.Contain("touch-action: pan-x;"));
        Assert.That(Read("css", "panels.css"), Does.Contain("#leftnav, #rightnav { touch-action: pan-y;"));
    }

    private static int Px(string css, string rule, string property)
    {
        int at = css.IndexOf(rule, StringComparison.Ordinal);
        Assert.That(at, Is.GreaterThanOrEqualTo(0), rule);
        var m = System.Text.RegularExpressions.Regex.Match(css.Substring(at, css.IndexOf('}', at) - at), @"[;{\s]" + property + @":\s*(\d+)px");
        Assert.That(m.Success, Is.True, rule + " " + property);
        return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { WwwRoot() }.Concat(parts).ToArray()));

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
