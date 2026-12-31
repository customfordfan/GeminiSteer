// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The left, right and bottom bars folded away on a screen smaller than the app is laid out for
/// (<c>js/bar-folds.js</c>, run in node over stand-in elements; its rules in <c>css/map-side.css</c>).
/// </summary>
[TestFixture]
public class BarFoldTests
{
    [TestCase(1010, 450, true)] // a phone on its side
    [TestCase(450, 1010, true)]
    [TestCase(1280, 720, true)]
    [TestCase(1024, 800, true)]
    [TestCase(1280, 800, false)] // the screen the app is laid out for
    [TestCase(800, 1280, false)]
    [TestCase(1279, 799, false)] // a device's scaling rounded
    [TestCase(1920, 1080, false)]
    public void The_buttons_show_only_on_a_screen_smaller_than_the_design(int w, int h, bool small)
        => Assert.That(Run(w, h, "press('left'); show();"), Is.EqualTo(small ? "small-screen fold-left" : ""));

    [Test]
    public void Each_bar_folds_on_its_own_comes_back_and_is_kept_without_a_command()
    {
        Assert.That(Run(1010, 450, "press('right'); press('bottom'); show(); press('right'); show(); console.log(JSON.stringify(kept)); console.log(sent.length);"),
            Is.EqualTo("small-screen fold-right fold-bottom\nsmall-screen fold-bottom\n{\"barFolded.right\":\"0\",\"barFolded.bottom\":\"1\"}\n0"));
    }

    [Test]
    public void A_bar_kept_folded_is_folded_as_the_page_loads_and_shows_on_a_larger_screen()
    {
        const string kept = "kept['barFolded.left'] = '1';";
        Assert.That(Run(1010, 450, "show();", kept), Is.EqualTo("small-screen fold-left"));
        Assert.That(Run(1280, 800, "show();", kept), Is.EqualTo(""));
    }

    [Test]
    public void The_browser_refusing_to_keep_it_folds_the_bar_all_the_same()
        => Assert.That(Run(1010, 450, "press('left'); show();", "localStorage.getItem = localStorage.setItem = () => { throw new Error('refused'); };"),
            Is.EqualTo("small-screen fold-left"));

    [Test]
    public void Folding_the_bottom_bar_closes_its_menus()
        => Assert.That(Run(1010, 450, "press('left'); console.log(closed); press('bottom'); console.log(closed);"),
            Is.EqualTo("0\n3"));

    [Test]
    public void The_right_bar_folded_keeps_AutoSteer_and_the_buttons_are_a_fingers_size()
    {
        var css = PageInNode.Read("css", "map-side.css");
        Assert.That(css, Does.Contain("body.fold-right #rightnav > :not(#rn-steer) { display: none !important; }"));
        Assert.That(css, Does.Contain("width: 48px; height: 64px;").And.Contain("width: 56px; height: 48px;"));
        var page = PageInNode.Read("index.html");
        foreach (var bar in new[] { "left", "right", "bottom" })
            Assert.That(page, Does.Contain($"id=\"fold-{bar}\" class=\"bar-fold\" data-fold=\"{bar}\""));
    }

    private static string Run(int w, int h, string steps, string before = "") => PageInNode.Run($$"""
        const kept = {}, sent = []; let closed = 0;
        const localStorage = { getItem: k => kept[k] ?? null, setItem: (k, v) => { kept[k] = v; } };
        const screen = { width: {{w}}, height: {{h}} };
        const transport = { send: x => sent.push(x) }, tr = s => s, addEventListener = () => {};
        const classes = new Set();
        const classList = { toggle: (c, on) => on ? classes.add(c) : classes.delete(c) };
        const bnFlags = { classList: { remove: () => closed++ } }, abFlyoutClose = () => closed++;
        const folds = ['left', 'right', 'bottom'].map(f => ({ dataset: { fold: f }, setAttribute() {}, addEventListener(t, h) { this.h = h; } }));
        const document = { body: { classList }, querySelectorAll: () => folds, getElementById: () => bnFlags };
        const press = bar => folds.find(f => f.dataset.fold === bar).h({ preventDefault() {}, stopPropagation() {} });
        const show = () => console.log([...classes].join(' '));
        {{before}}
        """ + PageInNode.Read("js", "bar-folds.js") + steps);
}
