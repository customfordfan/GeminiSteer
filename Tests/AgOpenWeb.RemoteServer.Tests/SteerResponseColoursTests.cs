// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Colours on the Steer Response slider (fork only, Fork Extras › steerResponseColours, off by definition): a band under
/// AutoSteer Configuration's Steer Response slider, red from 1 to 2 (too aggressive), green from 2 to 3.5 (the values
/// most used), orange from 3.5 to 10 (too slow), and a legend (an installer, 19 Dec 2026: "numbers are often confusing to
/// some"; the bands from his AgOpenGPS, whose Look Ahead Hold is this same number: 0 to 1.5 too aggressive, 2 to 3.5
/// usable, 3.5 to 5 very slow). The band's edges must sit where the slider's thumb is at 2 and 3.5, whatever the
/// slider's range.
/// </summary>
[TestFixture]
public class SteerResponseColoursTests
{
    [Test]
    public void The_bands_edges_are_where_the_slider_is_at_2_and_3_5()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var slider = Regex.Match(html, "<input class=\"cfg-slider\" data-key=\"autosteer.steerResponseHold\"[^>]*min=\"([0-9.]+)\" max=\"([0-9.]+)\"");
        Assert.That(slider.Success, "the Steer Response slider");
        double min = double.Parse(slider.Groups[1].Value, CultureInfo.InvariantCulture);
        double max = double.Parse(slider.Groups[2].Value, CultureInfo.InvariantCulture);
        var rule = SettingRules.ByKey("autosteer.steerResponseHold")!;
        Assert.That((min, max), Is.EqualTo((rule.Min, rule.Max)), "the slider's range is the setting's");

        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var stops = Regex.Match(css, @"#e0453a 0 ([0-9.]+)%, #3cb44b ([0-9.]+)% ([0-9.]+)%, #f0932b ([0-9.]+)% 100%");
        Assert.That(stops.Success, "red, green and orange, edge to edge");
        double Pct(int g) => double.Parse(stops.Groups[g].Value, CultureInfo.InvariantCulture);
        Assert.Multiple(() =>
        {
            Assert.That(Pct(1), Is.EqualTo(Pct(2)).And.EqualTo((2 - min) / (max - min) * 100).Within(0.01), "red to green at 2");
            Assert.That(Pct(3), Is.EqualTo(Pct(4)).And.EqualTo((3.5 - min) / (max - min) * 100).Within(0.01), "green to orange at 3.5");
            // The band is under the thumb's travel: the − button's margin box (38 px less two 6 px margins), the row's
            // gap, the slider's own 2 px margin and half the 16 px thumb from each side (measured in Chromium: the thumb's
            // centre at 1, 2.5, 5 and 10 within half a pixel of the band's ends and edges).
            var panels = File.ReadAllText(Path.Combine(WwwRoot(), "css", "panels.css"));
            Assert.That(panels, Does.Contain(".as-valrow .as-nudge { flex: none; width: 38px; height: 38px; margin: 0 -6px;"));
            Assert.That(panels, Does.Contain(".as-valrow { display: flex; align-items: center; gap: 14px;"));
            Assert.That(css, Does.Contain(".as-valrow .sr-slider { flex: 1; min-width: 0; display: flex; align-items: center; gap: 14px; position: relative; }"));
            const int fromSide = 38 - 6 - 6 + 14 + 2 + 16 / 2;
            Assert.That(css, Does.Contain($"position: absolute; left: {fromSide}px; right: {fromSide}px;"));
        });
    }

    [Test]
    public void The_band_and_its_legend_show_only_with_the_extra_on_which_is_off_by_definition()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var info = ForkExtras.Find("steerResponseColours");
        Assert.Multiple(() =>
        {
            Assert.That(info, Is.Not.Null);
            Assert.That(info!.OffByDefault, Is.True, "off by definition, as official: the slider alone");
            // The slider in a row of its own, which wireSliderNudge puts the − and + in, the band beside it.
            Assert.That(html, Does.Contain("<div class=\"sr-slider\"><input class=\"cfg-slider\" data-key=\"autosteer.steerResponseHold\" data-fmt=\"f1\" type=\"range\" min=\"1\" max=\"10\" step=\"0.1\"><div class=\"sr-bands\" data-fx=\"steerResponseColours\" aria-hidden=\"true\"></div></div></div>"));
            Assert.That(html, Does.Contain("<div class=\"sr-legend\" data-fx=\"steerResponseColours\"><span class=\"sr-r\">Too aggressive</span> <span class=\"sr-g\">Most used</span> <span class=\"sr-o\">Too slow</span></div>"));
            Assert.That(css, Does.Contain("body.fx-off-steerResponseColours [data-fx=\"steerResponseColours\"] { display: none !important; }"));
            Assert.That((uint)ForkExtra.SteerResponseColours, Is.EqualTo(1u << 31), "the last of the 32 bits");
        });
    }

    [Test]
    public void The_Fork_Extras_page_names_the_bands_own_edges()
    {
        // The page's words for the extra said 2.5 and 5 after the band moved to 2 and 3.5 (fork #706): what the operator
        // reads before switching it on must be what the band shows.
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var stops = Regex.Match(css, @"#e0453a 0 ([0-9.]+)%, #3cb44b ([0-9.]+)% ([0-9.]+)%, #f0932b ([0-9.]+)% 100%");
        Assert.That(stops.Success, "red, green and orange, edge to edge");
        var rule = SettingRules.ByKey("autosteer.steerResponseHold")!;
        double Edge(int g) => rule.Min + double.Parse(stops.Groups[g].Value, CultureInfo.InvariantCulture) / 100 * (rule.Max - rule.Min);

        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var row = Regex.Match(js, @"key: 'steerResponseColours'.*?\n\s*on: tr\('([^']*)'\)");
        Assert.That(row.Success, "the extra's row on the Fork Extras page");
        var named = Regex.Match(row.Groups[1].Value, @"red [^(]*\(([0-9.]+) to ([0-9.]+)\), green [^(]*\(([0-9.]+) to ([0-9.]+)\), orange [^(]*\(([0-9.]+) to ([0-9.]+)\)");
        Assert.That(named.Success, "red, green and orange, each from one value to another: " + row.Groups[1].Value);
        double N(int g) => double.Parse(named.Groups[g].Value, CultureInfo.InvariantCulture);
        Assert.Multiple(() =>
        {
            Assert.That(N(1), Is.EqualTo(rule.Min), "red from the slider's lowest");
            Assert.That(N(2), Is.EqualTo(Edge(1)).Within(0.01), "red to green where the band changes");
            Assert.That(N(3), Is.EqualTo(Edge(2)).Within(0.01), "green from there");
            Assert.That(N(4), Is.EqualTo(Edge(3)).Within(0.01), "green to orange where the band changes");
            Assert.That(N(5), Is.EqualTo(Edge(4)).Within(0.01), "orange from there");
            Assert.That(N(6), Is.EqualTo(rule.Max), "orange to the slider's highest");
        });
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
