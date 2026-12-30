// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The Fork Extras page (js/fork-extras.js, fork only) lists the host's extras with the same keys and bits
/// (<see cref="ForkExtras.All"/>), and reads the extras switched off where the host writes them: the Config frame's
/// last bytes. A row with another bit would switch the wrong extra; one missing could never be switched back on.
/// </summary>
[TestFixture]
public class ForkExtrasPageTests
{
    [Test]
    public void The_page_lists_every_extra_with_the_hosts_key_and_bit()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var fx = Regex.Matches(js[..js.IndexOf("};", StringComparison.Ordinal)], @"(\w+): (\d+)")
            .ToDictionary(m => m.Groups[1].Value, m => uint.Parse(m.Groups[2].Value));
        var rows = Regex.Matches(js, @"\{ key: '(\w+)', bit: FX\.(\w+),")
            .Select(m => (Key: m.Groups[1].Value, Bit: fx[m.Groups[2].Value])).ToList();
        Assert.That(rows.Select(r => r.Key), Is.EqualTo(ForkExtras.All.Select(x => x.Key)), "the same keys, in the same order");
        Assert.Multiple(() =>
        {
            foreach (var (key, bit) in rows)
                Assert.That(bit, Is.EqualTo((uint)ForkExtras.Find(key)!.Extra), key);
        });
    }

    [Test]
    public void The_page_shows_the_extras_in_its_groups_each_in_one_and_a_groups_rows_together()
    {
        // Every row names one of the page's groups, and the rows of a group come together, in the groups' order (as
        // ForkExtras.All lists them, the test above): a row naming no group, or one the page does not have, would
        // never be shown; a group with no row would be an empty header.
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var groups = Regex.Matches(js, @"\{ id: '(\w+)', name: tr\(").Select(m => m.Groups[1].Value).ToList();
        var rows = Regex.Matches(js, @"\{ key: '(\w+)', bit: FX\.\w+, group: '(\w+)',")
            .Select(m => (Key: m.Groups[1].Value, Group: m.Groups[2].Value)).ToList();
        Assert.That(groups, Is.Not.Empty.And.Unique);
        Assert.That(rows.Select(r => r.Key), Is.EqualTo(ForkExtras.All.Select(x => x.Key)), "every row names its group");
        var order = rows.Select(r => r.Group).Where((g, i) => i == 0 || g != rows[i - 1].Group).ToList();
        Assert.That(order, Is.EqualTo(groups), "each group's rows together, in the groups' order, and no group empty");
    }

    [Test]
    public void The_page_draws_its_groups_folded_and_a_groups_rows_once_it_is_opened_by_a_tap_or_the_keyboard()
    {
        // The page's own render() over stand-in elements (Sourcery on fork #647: the test above reads the source only).
        // Each line: what the page shows after a step, a group "id+" open or "id-" folded (its header's aria-expanded),
        // "@" where the focus is, an open group's rows by key.
        var r = RunWholePage("""
            const show = () => list.children.map(b => {
              const head = b.querySelector('.fx-ghead'), open = head.getAttribute('aria-expanded') === 'true';
              if (open !== b.className.includes('open')) throw new Error('header out of step with its group');
              const rows = open ? b.children[0].children.map(r => r.dataset.key) : [];
              const name = FX_GROUPS.find(g => g.id === b.dataset.group).name;
              return b.dataset.group + (open ? '+' : '-') + (focused === head ? '@' : '') + (rows.length ? ' ' + rows.join(',') : '')
                + (b.querySelector('.fx-gname').textContent === name ? '' : ' (no name)');
            }).join('|');
            const head = id => list.children.find(b => b.dataset.group === id).querySelector('.fx-ghead');
            const lines = [];
            $('fm-forkextras').fire('pointerdown');                  // opened from the menu
            lines.push(show());
            head('map').fire('pointerdown');                          // a tap
            head('map').fire('click', 1);                             // the tap's own click, on the header drawn again
            lines.push(show());
            head('steering').focus();                                 // Tab to the header,
            head('steering').fire('click', 0);                        // and Enter
            lines.push(show());
            head('steering').fire('click', 0);                        // Enter again: the header drawn again has the focus
            lines.push(show());
            for (const g of FX_GROUPS) if (head(g.id).getAttribute('aria-expanded') !== 'true') head(g.id).fire('pointerdown');
            lines.push(list.children.flatMap(b => b.children[0].children.map(r => r.dataset.key)).join(','));
            $('forkextras').classList.add('open');
            ForkExtras.onConfig({ forkExtrasOff: 0 });                // a Config frame draws the page again, the groups kept open
            lines.push(list.children.filter(b => b.className.includes('open')).length
              + (focused === head('steering') ? ' focus kept' : ' focus lost'));
            focused = null;                                           // the menu's button pressed
            $('fm-forkextras').fire('pointerdown');                  // opened from the menu again: all folded
            lines.push(show());
            out(lines.join('\n'));
            """).Split('\n');
        const string folded = "steering-|uTurns-|field-|fieldCard-|map-|simulator-|reports-|cards-";
        Assert.That(r[0], Is.EqualTo(folded));
        Assert.That(r[1], Is.EqualTo("steering-|uTurns-|field-|fieldCard-|map+ mapDrawings,cameraPad,barButtons,kmh,xteFilter|simulator-|reports-|cards-"));
        Assert.That(r[2], Is.EqualTo(
            "steering+@ frontBends,sideStep,steerTests,steerTrim,steerResponseColours|uTurns-|field-|fieldCard-|map+ mapDrawings,cameraPad,barButtons,kmh,xteFilter|simulator-|reports-|cards-"));
        Assert.That(r[3], Is.EqualTo("steering-@|uTurns-|field-|fieldCard-|map+ mapDrawings,cameraPad,barButtons,kmh,xteFilter|simulator-|reports-|cards-"));
        Assert.That(r[4], Is.EqualTo(string.Join(",", ForkExtras.All.Select(x => x.Key))), "every extra drawn once, in the host's order");
        Assert.That(r[5], Is.EqualTo("8 focus kept"), "the header the focus is on keeps it when a Config frame draws the page again");
        Assert.That(r[6], Is.EqualTo(folded));
    }

    // A group's header says how many of its extras are on, "!" here where some are off (orange on the page).
    [TestCase("null", "steering 4 of 5 on!|uTurns all on|field all on|fieldCard all on|map 4 of 5 on!|simulator all on|reports 1 of 3 on!|cards all on",
        TestName = "Before the first Config frame: as by default, the diagnostics line, the XTE display filter, the Steer Response colours and the day logs off")]
    [TestCase("{ forkExtrasOff: 0 }", "steering all on|uTurns all on|field all on|fieldCard all on|map all on|simulator all on|reports all on|cards all on",
        TestName = "Every extra on")]
    [TestCase("{ forkExtrasOff: FX.MAP_DRAWINGS | FX.KMH | FX.FRONT_BENDS | FX.SIDE_STEP | FX.STEER_TESTS | FX.STEER_TRIM }",
        "steering 1 of 5 on!|uTurns all on|field all on|fieldCard all on|map 3 of 5 on!|simulator all on|reports all on|cards all on",
        TestName = "Some off: counted in their own group")]
    public void A_groups_header_says_how_many_of_its_extras_are_on(string config, string expected)
    {
        var r = RunPage($$"""
            let config = {{config}};
            out(FX_GROUPS.map(g => { const c = fxGroupCount(g.id); return g.id + ' ' + c.text + (c.allOn ? '' : '!'); }).join('|'));
            """);
        Assert.That(r, Is.EqualTo(expected));
    }

    [Test]
    public void A_row_that_changes_the_steering_says_it_is_switched_only_with_AutoSteer_off()
    {
        Assert.That(RowsWith("autoSteerOff: true"), Is.EqualTo(ForkExtras.All.Where(x => x.OnlyWithAutoSteerOff).Select(x => x.Key)));
    }

    [Test]
    public void A_row_that_changes_the_simulators_10x_says_it_is_switched_only_with_the_10x_off()
    {
        Assert.That(RowsWith("sim10xOff: true"), Is.EqualTo(ForkExtras.All.Where(x => x.OnlyWithSimulator10xOff).Select(x => x.Key)));
    }

    [Test]
    public void The_extras_off_until_switched_on_are_off_on_the_page_before_the_first_Config_frame_too()
    {
        // extraOn() answers before the first Config frame from the rows marked so: a row the host has off by default and
        // the page not would show the diagnostics line until the first frame.
        Assert.That(RowsWith("offByDefault: true"), Is.EqualTo(ForkExtras.All.Where(x => x.OffByDefault).Select(x => x.Key)));
        // ... and extraOn() reads those rows before the first frame (the page's code is not run here: read as written).
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        Assert.That(js, Does.Contain("const FX_OFF_BY_DEFAULT = FORK_EXTRAS.reduce((off, x) => x.offByDefault ? off | x.bit : off, 0);"));
        Assert.That(js, Does.Contain("function extraOn(bit) { return config ? !((config.forkExtrasOff >>> 0) & bit) : !(FX_OFF_BY_DEFAULT & bit); }"));
    }

    [Test]
    public void The_field_card_is_solid_with_its_look_switched_off_and_its_work_time_rows_are_the_forks()
    {
        // Field card see-through and compact (fieldCardLook): its one door is applyFieldCardLook, run on every Config
        // frame; off, the background is 100 %. The Work time and Sections on rows hide with Ground left, time left and
        // work time off (fx-fork-row), as the Pace row.
        var overlays = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        var core = File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js"));
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var setup = File.ReadAllText(Path.Combine(WwwRoot(), "js", "skia-setup.js"));
        Assert.Multiple(() =>
        {
            Assert.That(overlays, Does.Contain("const pct = extraOn(FX.FIELD_CARD_LOOK) ? fieldCardOpacity() : 100;"));
            Assert.That(core, Does.Contain("applyFieldCardLook();"));
            Assert.That(css, Does.Contain("color-mix(in srgb, var(--panel) var(--fc-bg, 100%), transparent)"));
            // Off, the two buttons are laid out as the card's own children, as official's.
            Assert.That(css, Does.Contain(".fc-btns { display: contents; }"));
            // What a see-through card still covers (the gauge, the camera pad, the clock) is hidden until it is closed.
            Assert.That(setup, Does.Contain("coveredBySideCard(lr, clock);"));
            Assert.That(css, Does.Contain("body.fc-see .fc-covered { visibility: hidden; }"));
            // It is marked again whenever the card or the area panel opens, closes or grows: placeCorner, which
            // marks it, watches both (opened three seconds after the last placement, the gauge and the clock are
            // marked at once; Sourcery on fork #568 asked).
            Assert.That(setup, Does.Contain("const ro = new ResizeObserver(placeCorner);"));
            Assert.That(setup, Does.Contain("ro.observe(document.getElementById('sb-fieldcard'));"));
            Assert.That(setup, Does.Contain("ro.observe(document.getElementById('area-panel'));"));
            foreach (var id in new[] { "fc-worktime", "fc-sectionson" })
                Assert.That(Regex.IsMatch(html, $@"<div class=""gc-row fx-fork-row""><span class=""gc-k"">[^<]+</span><span class=""gc-v"" id=""{id}"">"),
                    Is.True, id);
        });
    }

    [Test]
    public void The_diagnostics_line_shows_with_the_marker_or_with_its_extra_on()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        Assert.That(js, Does.Contain("if (s.devOverlay || extraOn(FX.DIAG_LINE)) {"), "the marker file still shows it, as official");
    }

    [Test]
    public void What_an_extra_hides_when_off_is_marked_with_its_key_and_hidden_by_its_rule()
    {
        // An element marked data-fx="key" is the extra's own (a setting, a tool, a column): hidden by fork-extras.css
        // while the extra is off. A key no extra has, or one with no rule, would leave it on the screen.
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var keys = Regex.Matches(html, @"data-fx=""(\w+)""").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.That(keys, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (var key in keys)
            {
                Assert.That(ForkExtras.Find(key), Is.Not.Null, key);
                Assert.That(css, Does.Contain($"body.fx-off-{key} [data-fx=\"{key}\"]"), key);
            }
        });
    }

    [Test]
    public void With_the_obstacles_extra_off_the_map_and_the_list_show_obstacles_as_official()
    {
        var map = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js"));
        var frame = File.ReadAllText(Path.Combine(WwwRoot(), "js", "frame.js"));
        var list = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hud-tools.js"));
        Assert.Multiple(() =>
        {
            Assert.That(map, Does.Contain("k === 2 ? (extraOn(FX.OBSTACLES) ? SKP.boundaryGoRound : SKP.boundaryInner)"),
                "a Go around obstacle drawn as a U-turn one");
            Assert.That(frame, Does.Contain("scene.boundaryLow[bi] && extraOn(FX.OBSTACLES)"), "a low one drawn as hard");
            Assert.That(list, Does.Contain("const at = !fx && it.atObstacle === 1 ? 0 : it.atObstacle, low = fx && it.low;"),
                "listed as U-turn and hard");
        });
    }

    [Test]
    public void With_the_U_turn_extras_off_the_tab_shows_only_the_official_settings()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        int tab = html.IndexOf("<div id=\"tc-uturn\"", StringComparison.Ordinal);
        int end = html.IndexOf("<!-- ===== MACHINE ===== -->", tab, StringComparison.Ordinal);
        var uturn = html[tab..end];
        // Each fork setting of the tab sits in an element marked with the extra's key.
        var hidden = Regex.Matches(uturn, @"<div[^>]*data-fx=""uTurnExtras""[^>]*>").Select(m => m.Index).ToList();
        Assert.That(hidden, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (var key in new[] { "uturn.crossGap", "uturn.entryMode", "uturn.entryStraight", "uturn.deadEndWay",
                         "uturn.frontTool", "uturn.trailedTool", "uturn.teardrop", "uturn.nearCrop" })
            {
                int at = uturn.IndexOf($"data-key=\"{key}\"", StringComparison.Ordinal);
                Assert.That(at, Is.GreaterThan(0), key);
                Assert.That(hidden.Any(h => h < at && Closes(uturn, h) > at), Is.True, key + " is hidden with the extra off");
            }
            foreach (var key in new[] { "uturn.style", "uturn.extension", "uturn.smoothing", "uturn.radius", "uturn.distanceFromBoundary" })
            {
                int at = uturn.IndexOf($"data-key=\"{key}\"", StringComparison.Ordinal);
                Assert.That(hidden.Any(h => h < at && Closes(uturn, h) > at), Is.False, key + " is official's and stays");
            }
        });
    }

    [Test]
    public void With_the_field_tools_off_their_buttons_are_hidden_and_an_area_being_drawn_ends()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("<button id=\"fc-area\" class=\"fc-bnd\" data-fx=\"fieldTools\">"), "Unpainted in an area");
            Assert.That(html, Does.Contain("<div id=\"area-panel\" data-fx=\"fieldTools\">"), "its panel");
            Assert.That(html, Does.Contain("<div class=\"of-move\" data-fx=\"fieldTools\">"), "Move the field instead");
            int along = html.IndexOf("id=\"fb-hl-alongpasses\"", StringComparison.Ordinal);
            int row = html.LastIndexOf("<div", along, StringComparison.Ordinal);
            Assert.That(html[row..along], Does.Contain("data-fx=\"fieldTools\""), "Along the Passes");
            Assert.That(js, Does.Contain("if ((off & FX.FIELD_TOOLS) && areaDraw) endAreaDraw();"));
        });
    }

    [Test]
    public void With_the_steering_tests_off_tune_on_line_and_bench_are_hidden()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("<button id=\"as-linetune\" class=\"as-actbtn blue\" data-fx=\"steerTests\">"), "Tune on Line");
            Assert.That(html, Does.Contain("<div id=\"linetune\" class=\"ln-panel sw-panel\" data-fx=\"steerTests\">"), "its panel");
            Assert.That(html, Does.Contain("<button id=\"sim-drive\" class=\"sim-toggle sim-drive\" data-fx=\"steerTests\""), "Bench");
        });
    }

    [Test]
    public void With_the_map_drawings_off_the_map_is_drawn_as_official_and_their_settings_are_hidden()
    {
        var draw = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js"));
        var layers = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-layers.js"));
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.Multiple(() =>
        {
            Assert.That(draw, Does.Contain("if (!tl || !veh || !extraOn(FX.MAP_DRAWINGS)) return false;"), "no implement picture: the section bars");
            Assert.That(draw, Does.Contain("if (!extraOn(FX.MAP_DRAWINGS)) return null; // Fork Extras"), "the vehicle picture as it is: no colour, its own lights and links");
            Assert.That(draw, Does.Contain("return extraOn(FX.MAP_DRAWINGS) && treadPaint(TREADS.l)"), "the pictures' own tyres, none rolling");
            Assert.That(draw, Does.Contain("veh && extraOn(FX.MAP_DRAWINGS) ? Math.max(0, Math.min(2, veh.dualWheels | 0)) : 0"), "no dual wheels");
            Assert.That(draw, Does.Contain("const cols = extraOn(FX.MAP_DRAWINGS) ? ART_SINGLE : [0, 256];"), "the articulated halves whole");
            Assert.That(layers, Does.Contain("drawnByCpu() || !extraOn(FX.MAP_DRAWINGS)) return null;"), "the plain coverage colour");
            foreach (var setting in new[] { "data-key=\"display.rollingWheels\" data-fx=\"mapDrawings\"",
                         "<div class=\"cfg-label\" data-fx=\"mapDrawings\">Machine brand</div>",
                         "<div class=\"cfg-label\" data-fx=\"mapDrawings\">Wheels</div>",
                         "<div class=\"cfg-label\" data-fx=\"mapDrawings\">Tyres, as written on them</div>",
                         "<div class=\"cfg-label\" data-fx=\"mapDrawings\">Picture on the map</div>",
                         "data-key=\"tool.picture\" data-fx=\"mapDrawings\"",
                         "<div id=\"tc-piccolrow\" data-fx=\"mapDrawings\" hidden>" })
                Assert.That(html, Does.Contain(setting), setting);
        });
    }

    // Off, the report is made as official (no Take Screenshot, the image always in) and still sent to Renato: the
    // official maintainers' service takes reports only from the official repository's builds (Chris, 17 Dec 2026), so
    // the panel has no choice of who it goes to (BugReportPanelPageTests runs the press).
    [Test]
    public void With_the_bug_report_extra_off_the_report_is_made_as_official_and_still_sent_to_Renato()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var menu = File.ReadAllText(Path.Combine(WwwRoot(), "js", "app-menu.js"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "panels.css"));
        var extras = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("<label class=\"nio-cklbl\" data-fx=\"bugReport\"><input type=\"checkbox\" id=\"br-bgimage\">"), "the image choice hidden");
            Assert.That(menu, Does.Contain("const bg = !extraOn(FX.BUG_REPORT) || document.getElementById('br-bgimage').checked ? '1' : '0';"),
                "and the image always in");
            Assert.That(html, Does.Contain("id=\"br-screenshot\" style=\"margin-top:4px\" data-fx=\"bugReport\">"), "no Take Screenshot");
            foreach (var gone in new[] { "id=\"br-to\"", "data-to=\"official\"", "br-official", "br-fork\"", "Send the report to" })
                Assert.That(html, Does.Not.Contain(gone), "no choice of who it goes to: " + gone);
            foreach (var gone in new[] { "brToNow", "brShowTo", "getItem('agopenweb.bugReportTo')", "'app.bugReport.send'", "'app.bugReport.send|" })
            {
                Assert.That(menu, Does.Not.Contain(gone), gone);
                Assert.That(extras, Does.Not.Contain(gone), gone);
            }
            Assert.That(menu, Does.Contain("transport.send('app.bugReport.sendFork|'"), "to Renato's version's own service");
            Assert.That(css, Does.Contain("#br-download { display: none !important; }"), "Save the Report is the download");
        });
    }

    [Test]
    public void With_the_SIM_button_extra_on_the_map_shows_SIM_only_while_the_simulator_is_on()
    {
        // On: the launcher chip (shown while the sim bar is closed) is hidden unless the simulator is on, so the bar is
        // opened from the app menu's Simulator and a simulator left running is still one tap from its Stop. Off: the
        // chip shows whenever the bar is closed, as official. Before the first Config frame the body has no fx-off-*
        // class: as by default, hidden.
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var bar = File.ReadAllText(Path.Combine(WwwRoot(), "js", "sim-bar.js"));
        var core = File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js"));
        var menu = File.ReadAllText(Path.Combine(WwwRoot(), "js", "app-menu.js"));
        var apply = bar[bar.IndexOf("function applySimBarVisible()", StringComparison.Ordinal)..];
        apply = apply[..(apply.IndexOf("\n}", StringComparison.Ordinal) + 2)];
        var onStatus = Regex.Match(core, @"onStatusBar\(s\) \{[^\n]*").Value;
        Assert.Multiple(() =>
        {
            Assert.That(css, Does.Contain("body:not(.fx-off-simButton) #sim-launch:not(.sim-on) { display: none !important; }"));
            Assert.That(apply, Does.Contain("SIM.launch.classList.toggle('sim-on', !!(statusBar && statusBar.simEnabled));"),
                "marked where the chip is shown");
            Assert.That(apply, Does.Contain("SIM.launch.classList.toggle('show', !open);"), "shown as official while the bar is closed");
            Assert.That(onStatus, Does.Contain("applySimBarVisible();"), "on every Status frame");
            Assert.That(html, Does.Contain("<button class=\"fo-btn\" id=\"fm-simulator\">Simulator</button>"), "the menu has Simulator");
            Assert.That(menu, Does.Contain("document.getElementById('fm-simulator').addEventListener('pointerdown', e => { e.stopPropagation(); transport.send('sim.togglePanel');"),
                "the menu's Simulator opens the bar");
            Assert.That(ForkExtras.Find("simButton")!.Extra, Is.EqualTo(ForkExtra.SimButtonOnlyWhileSimulatorOn));
        });
    }

    [Test]
    public void With_the_camera_pad_extra_on_the_tilt_and_view_mode_show_only_when_asked_for()
    {
        // On: the pad is folded to zoom − and + with the view button between them, which opens the tilt and the camera
        // mode for 10 s after the last press; open while the map is moved by hand (camera mode 2), so its mode button brings
        // it back to the tractor. Off: the pad is always open, as official, and the view button is hidden. Before the first
        // Config frame the pad has no "open" class: as by default, folded.
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hud-tools.js"));
        int pad = html.IndexOf("<div id=\"campad\">", StringComparison.Ordinal);
        var campad = html[pad..Closes(html, pad)];
        Assert.Multiple(() =>
        {
            Assert.That(campad, Does.Contain("id=\"cp-view\" data-fx=\"cameraPad\""), "the view button, hidden with the extra off");
            Assert.That(css, Does.Contain("#campad:not(.open) :is(#cp-tiltup, #cp-mode, #cp-tiltdown) { display: none; }"),
                "folded: the tilt and the camera mode hidden, zoom kept");
            Assert.That(css, Does.Contain("#campad.open #cp-view { display: none; }"), "open: the official cross");
            Assert.That(js, Does.Contain("const CAMPAD_OPEN_MS = 10000;"));
            Assert.That(js, Does.Contain(
                "const open = !extraOn(FX.CAMERA_PAD) || cameraMode === 2 || performance.now() < campadOpenUntil;"),
                "always open with the extra off, as official; open while the map is moved by hand");
            Assert.That(js, Does.Contain("document.getElementById('campad').classList.toggle('open', open);"),
                "the open state is the pad's class the CSS shows the tilt and the mode by");
            Assert.That(File.ReadAllText(Path.Combine(WwwRoot(), "js", "frame.js")), Does.Contain("    renderCampad();"),
                "drawn with the rest of the page on every frame: the 10 s run out and a move by hand show by themselves");
            Assert.That(js, Does.Contain(
                "if (campadOpen || e.target.closest('#cp-view')) campadOpenUntil = performance.now() + CAMPAD_OPEN_MS;"),
                "the view button opens it, and every press while open keeps it open");
            Assert.That(ForkExtras.Find("cameraPad")!.Extra, Is.EqualTo(ForkExtra.CameraPadFolded));
        });
    }

    // Where the div that opens at the index closes.
    private static int Closes(string html, int open)
    {
        int depth = 0;
        foreach (Match m in Regex.Matches(html[open..], @"<div\b|</div>"))
        {
            depth += m.Value == "</div>" ? -1 : 1;
            if (depth == 0) return open + m.Index;
        }
        return html.Length;
    }

    // The keys of the page's rows whose entry holds the text.
    private static IEnumerable<string> RowsWith(string text)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var starts = Regex.Matches(js, @"\{ key: '(\w+)'").ToList();
        return starts.Where((m, i) =>
        {
            int end = i + 1 < starts.Count ? starts[i + 1].Index : js.IndexOf("];", m.Index, StringComparison.Ordinal);
            return js[m.Index..end].Contains(text);
        }).Select(m => m.Groups[1].Value).ToList();
    }

    [Test]
    public void With_web_cards_switched_off_the_open_cards_are_closed_and_come_back_when_switched_on()
    {
        var fx = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var cards = File.ReadAllText(Path.Combine(WwwRoot(), "js", "web-cards.js")).Replace("\r\n", "\n");
        var disable = cards[cards.IndexOf("function disable()", StringComparison.Ordinal)..];
        disable = disable[..disable.IndexOf("\n  }", StringComparison.Ordinal)];
        Assert.Multiple(() =>
        {
            Assert.That(fx, Does.Contain("if (!(off & FX.WEB_CARDS)) WebCards.enable(); else WebCards.disable();"));
            Assert.That(disable, Does.Contain("c.card.remove(); CardPane.untrack(c.pc);"), "their pages unloaded, hidden or not");
            Assert.That(disable, Does.Contain("restored = false;"), "enable() opens them again");
            Assert.That(cards, Does.Contain("return { setBookmarks, render, enable, disable };"), "WebCards.disable is there to call");
            Assert.That(disable, Does.Not.Contain("save()"), "the cards open kept as this browser saved them");
        });
    }

    [Test]
    public void A_translation_found_by_its_kph_key_says_km_h_and_turns_back_with_the_switch_off()
    {
        var i18n = File.ReadAllText(Path.Combine(WwwRoot(), "i18n.js"));
        Assert.Multiple(() =>
        {
            Assert.That(i18n, Does.Contain("const asKmh = s => s && s.replace(/\\bkph\\b/g, 'km/h');"));
            Assert.That(i18n, Does.Contain("asKmh(dict[key.replace(/km\\/h/g, 'kph')])"));
            Assert.That(i18n, Does.Contain("const speedUnit = s => (kph && s.includes('km/h') ? s.replace(/km\\/h/g, 'kph') : s);"));
        });
    }

    [Test]
    public void The_sim_bars_speed_is_ten_times_the_speed_set_only_with_the_time_lapse_off()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        Assert.That(js, Does.Contain("SIM.speedVal.textContent = fmtUnit((s.simSpeedKph || 0) * (s.sim10x && !extraOn(FX.TIME_LAPSE) ? 10 : 1), 'kmh', 1);"),
            "as SimulatorSpeedDisplay: the official app's ten times with the extra off");
    }

    [Test]
    public void The_extras_switched_off_end_the_Config_frame_on_both_sides()
    {
        var codec = File.ReadAllText(Path.Combine(WwwRoot(), "..", "WireCodec.cs"));
        var encode = codec[codec.IndexOf("public static byte[] EncodeConfig(", StringComparison.Ordinal)..];
        encode = encode[..encode.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        Assert.That(Regex.IsMatch(encode.Replace("\r\n", "\n"),
                @"w\.Write\(\(int\)c\.ForkExtrasOff\);\n\s*w\.Write\(\(int\)c\.BarButtonsHidden\);\n\s*// The frame's tail"),
            Is.True, "the host writes the extras off, then the buttons hidden, and only the frame's tail after them");

        var transport = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var decode = transport[..transport.IndexOf("handlers.onConfig && handlers.onConfig(", StringComparison.Ordinal)].TrimEnd();
        Assert.That(Regex.IsMatch(decode.Replace("\r\n", "\n"),
                @"const forkExtrasOff = i32\(\) >>> 0;\n\s*const barButtonsHidden = i32\(\) >>> 0;\n\s*// The frame's tail"),
            Is.True, "the page reads them in the same order, and only the frame's tail after them");
    }

    // The page's lists and its group count run in node (tr fills in its values, as i18n.js does).
    private static string RunPage(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var script = new StringBuilder("const tr = (s, v) => s.replace(/\\{(\\w+)\\}/g, (_, k) => v[k]);\n");
        foreach (var name in new[] { "FX", "FX_GROUPS", "FORK_EXTRAS", "FX_OFF_BY_DEFAULT" })
            script.AppendLine(Const(js, name));
        foreach (var name in new[] { "extraOn", "fxGroupCount" })
            script.AppendLine(Definition(js, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        return Node(script.ToString());
    }

    // The whole of fork-extras.js, as the page loads it, over stand-in elements: one made for each id asked for, and
    // one for each selector asked of an element whose markup was set (the page's markup is not parsed); what the page
    // adds is in `children`. The menu's lnOpen opens the panel and runs its callback.
    private static string RunWholePage(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js"));
        var script = new StringBuilder("""
            class Classes {
              constructor() { this.s = new Set(); }
              add(c) { this.s.add(c); } remove(c) { this.s.delete(c); } contains(c) { return this.s.has(c); }
              toggle(c, on) { if (on === undefined) on = !this.s.has(c); if (on) this.s.add(c); else this.s.delete(c); return on; }
            }
            let focused = null;
            class El {
              constructor() { this.children = []; this.parts = new Map(); this.on = {}; this.attrs = {}; this.dataset = {};
                this.classList = new Classes(); this.className = ''; this.textContent = ''; this.html = ''; }
              set innerHTML(h) { this.html = h; this.children = []; this.parts = new Map(); }
              get innerHTML() { return this.html; }
              querySelector(sel) { if (!this.parts.has(sel)) this.parts.set(sel, new El()); return this.parts.get(sel); }
              appendChild(c) { this.children.push(c); return c; }
              addEventListener(type, f) { (this.on[type] = this.on[type] || []).push(f); }
              setAttribute(k, v) { this.attrs[k] = String(v); }
              getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
              focus() { focused = this; }
              fire(type, detail) { for (const f of this.on[type] || []) f({ type, detail: detail || 0, stopPropagation() {} }); }
            }
            const els = new Map();
            const document = { body: new El(), createElement: () => new El(), get activeElement() { return focused; },
              getElementById: id => { if (!els.has(id)) els.set(id, new El()); return els.get(id); } };
            const $ = id => document.getElementById(id), list = $('fx-list');
            const tr = (s, v) => s.replace(/\{(\w+)\}/g, (_, k) => v[k]);
            let config = null;
            const transport = { send() {} }, LN_NAV_PANELS = [];
            const WebCards = { enable() {}, disable() {} }, UNIT_DEFS = { kmh: {} }, applyUnits = () => {}, I18n = { setKph() {} };
            let areaDraw = null; const endAreaDraw = () => {};
            const lnOpen = (id, from, then) => { $(id).classList.add('open'); then(); };
            const out = v => process.stdout.write(String(v));

            """);
        script.AppendLine(js);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-forkextras-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script);
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(path); // one argument, a temporary folder with a space in its path too
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
            Assert.That(p.ExitCode, Is.Zero, stderr);
            return stdout.Result;
        }
        finally { File.Delete(path); }
    }

    // A `const NAME = ...;` of the page, as written (one statement, up to its semicolon at a line's end).
    private static string Const(string js, string name)
    {
        var m = Regex.Match(js, @"^const " + Regex.Escape(name) + @" = .*?;\s*$", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.That(m.Success, Is.True, $"fork-extras.js has no {name}");
        return m.Value.Trim();
    }

    // A `function name(...) { ... }` of the page, as written.
    private static string Definition(string js, string name)
    {
        var f = Regex.Match(js, @"^function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"fork-extras.js has no {name}");
        int i = js.IndexOf('{', f.Index), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[f.Index..(i + 1)].Trim();
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
