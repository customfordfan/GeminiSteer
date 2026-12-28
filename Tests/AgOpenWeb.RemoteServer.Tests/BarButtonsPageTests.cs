// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The Bar Buttons page (js/bar-buttons.js, fork only) lists the host's buttons with the same keys and bits
/// (<see cref="BarButtons.All"/>), each marked on the bars (<c>data-bb</c>), and never the buttons that stop or start
/// the machine or the way back to the page.
/// </summary>
[TestFixture]
public class BarButtonsPageTests
{
    [Test]
    public void The_page_lists_every_button_with_the_hosts_key_bit_and_bar()
    {
        var js = Read("js", "bar-buttons.js");
        var rows = Regex.Matches(js, @"\{ key: '(\w+)', bit: (\d+), bar: '(\w+)',")
            .Select(m => (Key: m.Groups[1].Value, Bit: uint.Parse(m.Groups[2].Value), Bar: m.Groups[3].Value)).ToList();
        Assert.That(rows.Select(r => r.Key), Is.EqualTo(BarButtons.All.Select(x => x.Key)), "the same keys, in the same order");
        Assert.Multiple(() =>
        {
            foreach (var (key, bit, bar) in rows)
            {
                Assert.That(bit, Is.EqualTo((uint)BarButtons.Find(key)!.Button), key);
                Assert.That(bar, Is.EqualTo(BarButtons.Find(key)!.Bar), key);
            }
        });
    }

    [Test]
    public void Every_button_on_the_page_is_marked_on_its_bar_and_every_mark_is_a_button()
    {
        var html = Read("index.html");
        var marked = Regex.Matches(html, @"data-bb=""(\w+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.Multiple(() =>
        {
            foreach (var key in marked.Distinct()) Assert.That(BarButtons.Find(key), Is.Not.Null, key);
            foreach (var b in BarButtons.All) Assert.That(marked, Does.Contain(b.Key), b.Key + " has a button marked on its bar");
        });
    }

    [Test]
    public void AutoSteer_the_sections_the_U_turn_and_the_app_menu_can_never_be_hidden()
    {
        var html = Read("index.html");
        Assert.Multiple(() =>
        {
            foreach (var id in new[] { "rn-steer", "rn-manual", "rn-auto", "rn-isobus", "rn-youturn", "ln-filemenu" })
            {
                var tag = Regex.Match(html, $@"<button[^>]*\bid=""{id}""[^>]*>");
                Assert.That(tag.Success, Is.True, id);
                Assert.That(tag.Value, Does.Not.Contain("data-bb"), id);
            }
        });
    }

    [Test]
    public void A_button_is_hidden_only_while_its_Fork_Extras_row_is_on()
    {
        var js = Read("js", "bar-buttons.js");
        var css = Read("css", "fork-extras.css");
        Assert.Multiple(() =>
        {
            Assert.That(js, Does.Contain("el.classList.toggle('bb-hidden', on && !!(hidden & b.bit));"));
            Assert.That(js, Does.Contain("on = extraOn(FX.BAR_BUTTONS)"));
            Assert.That(Read("js", "core.js"), Does.Contain("    BarButtons.onConfig(c);"),
                "put in force by every Config frame");
            Assert.That(css, Does.Contain(".bb-hidden { display: none !important; }"));
            Assert.That(ForkExtras.Find("barButtons")!.Extra, Is.EqualTo(ForkExtra.BarButtonsHidden));
        });
    }

    [Test]
    public void A_tap_on_a_row_flips_it_at_once_and_sends_what_it_shows()
    {
        // A second tap before the host's Config frame comes back sends the other way, not the same command again
        // (Sourcery on #427); the icons drawn inline (Web Cards, Network IO) are copied, not left as empty boxes, and
        // so are the six set by their bar only while it is drawn.
        var js = Read("js", "bar-buttons.js");
        Assert.Multiple(() =>
        {
            Assert.That(js, Does.Contain("const next = !hide;"));
            Assert.That(js, Does.Contain("transport.send('buttons.hide|' + b.key + '|' + (next ? '1' : '0'));"));
            Assert.That(js, Does.Contain("hide = next; show(); wait(b.key, hide);"));
            // A tap the host cannot take leaves the row as it was, and a Config frame sent before the host took a tap
            // does not draw the row back (Sourcery on fork #429).
            Assert.That(js, Does.Contain("if (connState !== 'connected') return;"));
            Assert.That(js, Does.Contain("if (!iHoldControl) return;"));
            Assert.That(js, Does.Contain("let hide = p ? p.hide : !!(hidden & b.bit);"));
            Assert.That(js, Does.Contain("const copy = svg.cloneNode(true);"));
            // A button whose bar sets its picture only while drawn (no field open yet) has its row's icon: the six
            // named here, each with a file (with every icon taken out the loop alone found nothing to check).
            Assert.That(js, Does.Contain("img && b.icon ? '/icons/' + b.icon : ''"));
            var icons = Regex.Matches(js, @"\{ key: '(\w+)'[^}]*\bicon: '([A-Za-z]+\.png)'")
                .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            Assert.That(icons.Keys, Is.EquivalentTo(new[] { "skipMode", "sectionsInHeadland", "headland", "tramLines", "contour", "autoTrack" }));
            foreach (var (key, icon) in icons)
                Assert.That(File.Exists(Path.Combine(WwwRoot(), "icons", icon)), Is.True, key + ": " + icon);
        });
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { WwwRoot() }.Concat(parts).ToArray()));

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
