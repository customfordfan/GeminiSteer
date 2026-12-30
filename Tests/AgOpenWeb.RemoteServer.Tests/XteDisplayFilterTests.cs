// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The XTE display filter (fork only; Fork Extras › XTE display filter, off by definition; js/xte-filter.js): a small
/// distance from the line shows as 0 on the light bar until it has stayed on one side for the time set, a larger one at
/// once, and once shown the real distance until it crosses the line. Its two settings end the Config frame and
/// <c>transport.js</c> reads them only when the frame has them; the rule and the panel are run in node; the light bar's
/// number, arrow and cells read the filtered distance and nothing else does. The host is not touched: it steers, logs
/// and records the real distance.
/// </summary>
[TestFixture]
public class XteDisplayFilterTests
{
    /// <summary>The Config frame's last bytes: the minimum deviation and the deviation duration, f64 each.</summary>
    public const int ConfigTail = 8 + 8;

    /// <summary>Its bytes and what the Config frame's tail holds after them, to the frame's end: the tram passes
    /// highlighted (<see cref="TramPassFrameTests"/>).</summary>
    public const int ToEnd = ConfigTail + TramPassFrameTests.ToEnd;

    // ---- The Config frame ----

    private static SceneProjector Projector(ConfigurationStore config)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        var smartWas = Substitute.For<ISmartWasCalibrationService>();
        smartWas.GetSnapshot().Returns(default(SmartWasSnapshot));
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer, smartWas, udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist);
    }

    [Test]
    public void Its_two_settings_end_the_config_frame_and_a_page_reads_them_only_when_the_frame_has_them()
    {
        var config = new ConfigurationStore();
        var p = Projector(config);
        byte[] byDefinition = WireCodec.EncodeConfig(p.BuildConfig());
        long before = p.ConfigFingerprint();
        config.AutoSteer.XteFilterMinCm = 2.5;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a change sends the frame again");
        before = p.ConfigFingerprint();
        config.AutoSteer.XteFilterSeconds = 0.8;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "and the other");
        byte[] set = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToDouble(byDefinition, byDefinition.Length - ToEnd), Is.EqualTo(1.5));
            Assert.That(BitConverter.ToDouble(byDefinition, byDefinition.Length - ToEnd + 8), Is.EqualTo(2.0));
            Assert.That(BitConverter.ToDouble(set, set.Length - ToEnd), Is.EqualTo(2.5));
            Assert.That(BitConverter.ToDouble(set, set.Length - ToEnd + 8), Is.EqualTo(0.8));
            Assert.That(set[..^ToEnd], Is.EqualTo(byDefinition[..^ToEnd]), "every byte before them as before");
            Assert.That(RunTransport(set), Is.EqualTo("2.5 0.8"));
            Assert.That(RunTransport(set[..^TramPassFrameTests.ToEnd]), Is.EqualTo("2.5 0.8"), "a host from before what follows");
            Assert.That(RunTransport(set[..^ToEnd]), Is.EqualTo("1.5 2"), "a host from before them: as by definition");
        });

        var codec = File.ReadAllText(Path.Combine(WwwRoot(), "..", "WireCodec.cs")).Replace("\r\n", "\n");
        var encode = codec[codec.IndexOf("public static byte[] EncodeConfig(", StringComparison.Ordinal)..];
        encode = encode[..encode.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        Assert.That(encode, Does.Contain("w.Write(a.XteFilterMinCm);\n        w.Write(a.XteFilterSeconds);\n        // The tram passes highlighted"),
            "in the frame's tail, the tram passes highlighted after them (a setting added later goes last)");
    }

    private static string RunTransport(byte[] frame)
    {
        string hello = Convert.ToBase64String(WireCodec.EncodeHello("c1", SwitchedFeature.WebCards));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var script = new StringBuilder("""
            const sockets = [];
            globalThis.window = { addEventListener() {} };
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.location = { protocol: 'http:', host: 'host', reload() {} };
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = () => 0;
            class FakeSocket {
              constructor() { this.readyState = 0; sockets.push(this); }
              send() {}
              close() {}
            }
            FakeSocket.CONNECTING = 0; FakeSocket.OPEN = 1;
            globalThis.WebSocket = FakeSocket;

            """);
        script.AppendLine(js);
        script.AppendLine($$"""
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({
              onConfig: c => process.stdout.write(c.autosteer.xteFilterMinCm + ' ' + c.autosteer.xteFilterSeconds),
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    // ---- The rule ----

    [Test]
    public void A_small_distance_shows_as_0_until_it_has_lasted_and_a_large_one_at_once()
    {
        // 1.5 cm and 2 s, as DaneR set them. A tick each 0.1 to 1 s.
        var r = RunPage("""
            const st = XteFilter.newState(), f = (t, xte) => XteFilter.step(st, xte, t, 1.5, 2).toFixed(3);
            out([
              f(0, 0.010),     // 1 cm right: 0
              f(1000, 0.012),
              f(1900, 0.010),  // 1.9 s on the right: still 0
              f(2000, 0.010),  // 2 s: shown
              f(2100, 0.004),  // shown until it crosses the line, however small
              f(2200, -0.005), // crossed: 0 again
              f(2300, -0.020), // 2 cm: at once
              f(2400, -0.005), // shown until it crosses
              f(2500, 0),      // on the line
              f(2600, 0.010),  // the other side: 0
              f(3700, 0.010),  // no tick for 1.1 s: started again here
              f(4600, 0.010),
              f(5600, 0.010),  // 1.9 s since 3.7 s: 0
              f(5700, 0.010),  // 2 s: shown
            ].join(','));
            """);
        Assert.That(r, Is.EqualTo("0.000,0.000,0.000,0.010,0.004,0.000,-0.020,-0.005,0.000,0.000,0.000,0.000,0.000,0.010"));
    }

    [TestCase(0, 2, TestName = "A minimum deviation of 0 is no filtering")]
    [TestCase(1.5, 0, TestName = "A deviation duration of 0 is no filtering")]
    [TestCase(double.NaN, 2, TestName = "A setting that is no number is no filtering")]
    public void Either_setting_0_is_no_filtering(double minCm, double seconds)
    {
        string m = double.IsNaN(minCm) ? "NaN" : minCm.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var r = RunPage($$"""
            const st = XteFilter.newState();
            out([0, 100, 200].map(t => XteFilter.step(st, 0.01, t, {{m}}, {{seconds}}).toFixed(3)).join(','));
            """);
        Assert.That(r, Is.EqualTo("0.010,0.010,0.010"));
    }

    // ---- The page ----

    [Test]
    public void Off_the_light_bar_shows_the_ticks_own_distance_and_its_number_is_no_button()
    {
        var r = RunPage("""
            const lines = [];
            const t = { crossTrackError: 0.01, guidanceActive: true };
            lines.push('before ' + XteFilter.shown(t));                       // before the first Config frame: off
            config = { forkExtrasOff: FX.XTE_FILTER, autosteer: { xteFilterMinCm: 1.5, xteFilterSeconds: 2 } };
            lines.push('off ' + XteFilter.shown({ crossTrackError: 0.01 }));
            XteFilter.render();
            lines.push('tap ' + lbCore.classList.contains('xf-tap') + ' ' + lbCore.fire('pointerdown') + ' ' + opened.join(','));
            out(lines.join('|'));
            """);
        Assert.That(r, Is.EqualTo("before 0.01|off 0.01|tap false false "));
    }

    [Test]
    public void On_each_tick_is_stepped_once_and_its_number_opens_the_panel()
    {
        var r = RunPage("""
            const lines = [];
            config = { forkExtrasOff: 0, autosteer: { xteFilterMinCm: 1.5, xteFilterSeconds: 2 } };
            const t1 = { crossTrackError: 0.01, guidanceActive: true };
            clock = 0; lines.push(XteFilter.shown(t1));
            clock = 900; lines.push(XteFilter.shown(t1));                     // the same tick on the next frame
            const t2 = { crossTrackError: 0.01, guidanceActive: true };
            lines.push(XteFilter.shown(t2));
            clock = 1800; lines.push(XteFilter.shown({ crossTrackError: 0.01, guidanceActive: true }));
            clock = 2000; tick = { crossTrackError: 0.01, guidanceActive: true }; lines.push(XteFilter.shown(tick));
            lines.push(XteFilter.shown(tick));                                 // the card pane's strip on the same frame
            config = { forkExtrasOff: 0 };                                    // a Config frame with no AutoSteer part
            lines.push('none ' + XteFilter.shown({ crossTrackError: 0.01 }) + ' ' + XteFilter.shown(null));
            out(lines.join(','));
            """);
        // With no settings to go by the tick's own distance; no tick reads 0.
        Assert.That(r, Is.EqualTo("0,0,0,0,0.01,0.01,none 0.01 0"));
    }

    [Test]
    public void Its_panel_opens_from_the_number_or_Screen_and_Alerts_and_goes_back_where_it_came_from()
    {
        var r = RunPage("""
            const lines = [];
            config = { forkExtrasOff: 0, autosteer: { xteFilterMinCm: 1.5, xteFilterSeconds: 2 } };
            clock = 0; tick = { crossTrackError: 0.012, guidanceActive: true };
            XteFilter.render();
            lines.push('tap ' + lbCore.classList.contains('xf-tap') + ' ' + lbCore.fire('pointerdown') + ' ' + opened.join(','));
            XteFilter.render();
            lines.push('live ' + $('xf-live').textContent + ' off=' + $('xf-off').style.display + ' filled=' + populated);
            XteFilter.render();
            lines.push('again filled=' + populated);
            metric = false; XteFilter.render();
            lines.push('units filled=' + populated);
            $('xtefilter').querySelector('.xf-back').fire('pointerdown');
            lines.push('back ' + opened.join(','));
            opened.length = 0;
            $('sa-xtefilter').fire('pointerdown');
            $('xtefilter').querySelector('.xf-back').fire('pointerdown');
            lines.push('from s&a ' + opened.join(','));
            opened.length = 0;
            $('sa-xtefilter').fire('pointerdown');
            config = { forkExtrasOff: FX.XTE_FILTER, autosteer: config.autosteer };
            XteFilter.render();
            lines.push('switched off live="' + $('xf-live').textContent + '" off=' + $('xf-off').style.display + ' tap=' + lbCore.classList.contains('xf-tap'));
            tick = { crossTrackError: 0.012, guidanceActive: false }; config = { forkExtrasOff: 0, autosteer: config.autosteer };
            XteFilter.render();
            lines.push('no line ' + $('xf-live').textContent);
            out(lines.join('|'));
            """);
        Assert.That(r.Split('|'), Is.EqualTo(new[]
        {
            "tap true true xtefilter",
            "live Real 1.2 cm R · shown 0.0 cm off=none filled=1",
            "again filled=1",
            "units filled=2",
            "back xtefilter,closed",
            "from s&a xtefilter@ln-screenalerts,screenalerts@ln-screenalerts",
            "switched off live=\"\" off= tap=false",
            "no line No line in use: the distance shows here once a line is.",
        }));
    }

    [Test]
    public void The_light_bars_number_arrow_and_cells_read_the_filtered_distance_and_nothing_else_does()
    {
        string Js(string name) => File.ReadAllText(Path.Combine(WwwRoot(), "js", name)).Replace("\r\n", "\n");
        var overlays = Js("overlays.js");
        var layers = Js("map-layers.js");
        var pane = Js("card-pane.js");
        Assert.Multiple(() =>
        {
            // The readout (number and arrow): the filtered distance; the slow yellow average: the real one.
            Assert.That(overlays, Does.Contain("const real = tick.crossTrackError || 0, xte = XteFilter.shown(tick);"));
            Assert.That(overlays, Does.Contain("lbAvgM = lbAvgM * 0.98 + Math.abs(real) * 0.02;"));
            // The light bar's cells, on the map and in the card pane's strip, and the strip's arrow and number.
            Assert.That(layers, Does.Contain("const val = XteFilter.shown(tick), PER = cpp / 100;"));
            Assert.That(pane, Does.Contain("const xte = XteFilter.shown(tick), onLine = Math.abs(xte) < 0.05;"));
            Assert.That(pane, Does.Contain("val = XteFilter.shown(tick);"));
            // Every other reader of the distance keeps the real one: the XTE chart, the plough's side.
            foreach (var name in new[] { "hud-tools.js", "map-draw.js", "overlays.js", "map-layers.js", "card-pane.js" })
                Assert.That(Js(name), Does.Not.Contain("XteFilter.step").And.Not.Contain("XteFilter.newState"), name);
            Assert.That(Js("hud-tools.js"), Does.Contain("xte: [toDisplayUnit(t.crossTrackError, 'm')]"), "the chart: the real distance");
            Assert.That(Js("frame.js"), Does.Contain("XteFilter.render();"), "the number a button, the panel's live line, every frame");
        });
    }

    [Test]
    public void Its_elements_hide_with_the_extra_off_and_its_boxes_are_its_settings()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        var helpers = File.ReadAllText(Path.Combine(WwwRoot(), "..", "..", "AgOpenWeb.RemoteWiring", "RemoteServerWiring.Helpers.cs"));
        Assert.Multiple(() =>
        {
            Assert.That(css, Does.Contain("body.fx-off-xteFilter [data-fx=\"xteFilter\"] { display: none !important; }"));
            Assert.That(page, Does.Contain("<button class=\"sa-opt sa-newrow\" id=\"sa-xtefilter\" data-fx=\"xteFilter\">"),
                "Screen & Alerts' button, not an sa-act (those send their data-cmd) nor an sa-opt with a data-val");
            foreach (var key in new[] { "autosteer.xteFilterMinCm", "autosteer.xteFilterSeconds" })
            {
                Assert.That(page, Does.Contain("data-key=\"" + key + "\""), key + ": a box in the panel");
                Assert.That(helpers, Does.Contain("case \"" + key + "\":"), key + ": taken by config.set");
                Assert.That(SettingRules.ByKey(key), Is.Not.Null, key + ": its rule");
            }
            // Its script after the ones it uses as it loads (Docs/WEB_CLIENT.md) and before the frame loop.
            int mine = page.IndexOf("/js/xte-filter.js", StringComparison.Ordinal);
            Assert.That(mine, Is.GreaterThan(0));
            foreach (var before in new[] { "/js/core.js", "/js/cfg-controls.js", "/js/left-nav.js", "/js/fork-extras.js", "/js/overlays.js" })
                Assert.That(page.IndexOf(before, StringComparison.Ordinal), Is.InRange(1, mine - 1), before + " before xte-filter.js");
            Assert.That(page.IndexOf("/js/frame.js", StringComparison.Ordinal), Is.GreaterThan(mine), "frame.js after it");
            // Before the first Config frame an extra off by definition has its elements hidden too.
            Assert.That(File.ReadAllText(Path.Combine(WwwRoot(), "js", "fork-extras.js")),
                Does.Contain("for (const x of FORK_EXTRAS) if (x.offByDefault) document.body.classList.add('fx-off-' + x.key);"));
        });
    }

    // ---- Sliders, not boxes (Derek, 20 Dec 2026: the boxes brought up Android's keyboard, hard to put away) ----

    [Test]
    public void Its_two_settings_are_sliders_with_their_value_beside_them_and_no_box_to_type_in()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html")).Replace("\r\n", "\n");
        int from = page.IndexOf("<div id=\"xtefilter\"", StringComparison.Ordinal);
        int to = page.IndexOf("<!-- Bar Buttons", from, StringComparison.Ordinal);
        Assert.That(from, Is.GreaterThan(0));
        Assert.That(to, Is.GreaterThan(from));
        var panel = page[from..to];
        Assert.Multiple(() =>
        {
            Assert.That(panel, Does.Not.Contain("cfg-num").And.Not.Contain("type=\"number\""),
                "no number box in the panel: a tap on one brings up the tablet's keyboard");
            foreach (var (id, key, fmt) in new[] { ("xf-min", "autosteer.xteFilterMinCm", "cm"), ("xf-sec", "autosteer.xteFilterSeconds", "f1") })
            {
                var rule = SettingRules.ByKey(key)!;
                Assert.That(rule.Min, Is.Zero, key + ": 0 is no filtering, so the slider starts there");
                var max = rule.Max.ToString(System.Globalization.CultureInfo.InvariantCulture);
                // In an as-valrow with its value box first: wireCfgControls gives it − and + and the box can be tapped
                // to type a value (cfg-controls.js wireSliderNudge), as AutoSteer's Steer Response.
                Assert.That(panel, Does.Contain("<div class=\"as-valrow\"><span class=\"as-valbox cfg-ro\" data-for=\"" + key
                    + "\" data-fmt=\"" + fmt + "\">—</span><input id=\"" + id + "\" class=\"cfg-slider\" data-key=\"" + key
                    + "\" data-fmt=\"" + fmt + "\" type=\"range\" min=\"0\" max=\"" + max + "\" step=\"0.1\""),
                    key + ": a slider from 0 to the setting's most, with its value beside it");
            }
        });
    }

    [Test]
    public void The_minimum_deviations_slider_shows_and_takes_cm_or_inches_as_the_units_are()
    {
        var r = RunControls("""
            const lines = [];
            lines.push('ro ' + fmtRo(1.5, 'cm') + ' ' + fmtRo(0, 'cm'));
            statusBar.isMetric = false;
            lines.push('ro in ' + fmtRo(1.5, 'cm') + ' ' + fmtRo(5, 'cm'));
            statusBar.isMetric = true;
            // Metric: − and + move it a step and send it on release; its value box typed in cm.
            const s = slider('autosteer.xteFilterMinCm', 'cm', '1.5'), ro = new El();
            wireSliderNudge(s, ro);
            const plus = s.afterEl, minus = s.beforeEl;
            plus.fire('pointerdown'); plus.fire('pointerup');
            minus.fire('pointerdown'); minus.fire('pointerup'); minus.fire('pointerdown'); minus.fire('pointerup');
            lines.push('nudge ' + sent.join(',') + ' ro=' + ro.textContent);
            sent.length = 0;
            ro.fire('pointerdown');
            lines.push('typed shows ' + ro.afterEl.value);
            ro.afterEl.value = '2'; ro.afterEl.fire('keydown', { key: 'Enter' });
            lines.push('typed ' + sent.join(','));
            // Imperial: the box shows inches and an inch typed is kept as its cm, on the slider's step.
            sent.length = 0; statusBar.isMetric = false;
            ro.fire('pointerdown');
            lines.push('in shows ' + ro.afterEl.value);
            ro.afterEl.value = '1'; ro.afterEl.fire('keydown', { key: 'Enter' });
            lines.push('in typed ' + sent.join(',') + ' ro=' + ro.textContent);
            // A percent slider is typed in percent, as before.
            sent.length = 0; statusBar.isMetric = true;
            const p = slider('display.fieldCardOpacity', 'p0', '0.25'), pro = new El();
            p.min = '0'; p.max = '1'; p.step = '0.01';
            wireSliderNudge(p, pro);
            pro.fire('pointerdown');
            lines.push('pct shows ' + pro.afterEl.value);
            pro.afterEl.value = '30'; pro.afterEl.fire('keydown', { key: 'Enter' });
            lines.push('pct typed ' + sent.join(','));
            out(lines.join('|'));
            """);
        Assert.That(r.Split('|'), Is.EqualTo(new[]
        {
            "ro 1.5 0.0",
            "ro in 0.6 2.0",
            "nudge autosteer.xteFilterMinCm=1.6,autosteer.xteFilterMinCm=1.5,autosteer.xteFilterMinCm=1.4 ro=1.4",
            "typed shows 1.4",
            "typed autosteer.xteFilterMinCm=2",
            "in shows 0.8",
            "in typed autosteer.xteFilterMinCm=2.5 ro=1.0",
            "pct shows 25",
            "pct typed display.fieldCardOpacity=0.3",
        }));
    }

    /// <summary>Runs <c>js/cfg-controls.js</c> with the page's own unit helpers from <c>js/core.js</c> over stand-in
    /// elements, then <paramref name="body"/>. <c>slider(key, fmt, value)</c> makes a slider from 0 to 5 in steps of 0.1;
    /// <c>sent</c> holds what <c>cfgSend</c> sent (key=value); <c>statusBar.isMetric</c> the units.</summary>
    private static string RunControls(string body)
    {
        var core = File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js")).Replace("\r\n", "\n");
        var units = new StringBuilder();
        var defs = System.Text.RegularExpressions.Regex.Match(core, @"\nconst UNIT_DEFS = \{.*?\n\};", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.That(defs.Success, Is.True, "UNIT_DEFS in js/core.js");
        units.AppendLine(defs.Value);
        foreach (var name in new[] { "isMetric", "unitLabel", "toDisplayUnit", "fromDisplayUnit", "roundDisplay" })
        {
            var f = System.Text.RegularExpressions.Regex.Match(core, @"\nfunction " + name + @"\(.*?(\n\}|\}\n)", System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.That(f.Success, Is.True, name + " in js/core.js");
            units.AppendLine(f.Value);
        }
        var script = new StringBuilder("""
            class El {
              constructor() { this.on = {}; this.dataset = {}; this.textContent = ''; this.hidden = false; this.value = '';
                this.classList = { add() {}, remove() {}, contains() { return false; } }; }
              addEventListener(type, f) { (this.on[type] = this.on[type] || []).push(f); }
              fire(type, extra) { for (const f of this.on[type] || []) f(Object.assign({ type, pointerId: 1, preventDefault() {}, stopPropagation() {} }, extra || {})); }
              before(e) { this.beforeEl = e; } after(e) { this.afterEl = e; }
              remove() {} focus() {} select() {}
            }
            const document = { createElement: () => new El() };
            const statusBar = { isMetric: true };
            const sent = [];
            const transport = { send: m => sent.push(m.replace(/^config\.set\|/, '').replace(':', '=')) }; // cfgSend's way out
            const tr = s => s, makeNumericField = () => {};
            const slider = (key, fmt, value) => { const s = new El(); s.dataset.key = key; s.dataset.fmt = fmt; s.value = value;
              s.min = '0'; s.max = '5'; s.step = '0.1'; return s; };
            const out = v => process.stdout.write(String(v));

            """);
        script.AppendLine(units.ToString());
        script.AppendLine(File.ReadAllText(Path.Combine(WwwRoot(), "js", "cfg-controls.js")));
        script.AppendLine(body);
        return Node(script.ToString());
    }

    /// <summary>Runs <c>js/xte-filter.js</c> as the page loads it, over stand-in elements (one made for each id asked for),
    /// then <paramref name="body"/>. <c>clock</c> is the page's time, <c>opened</c> the panels opened, <c>out(v)</c> writes.</summary>
    private static string RunPage(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "xte-filter.js"));
        var script = new StringBuilder("""
            class Classes {
              constructor() { this.s = new Set(); }
              add(c) { this.s.add(c); } remove(c) { this.s.delete(c); } contains(c) { return this.s.has(c); }
              toggle(c, on) { if (on === undefined) on = !this.s.has(c); if (on) this.s.add(c); else this.s.delete(c); return on; }
            }
            class El {
              constructor() { this.on = {}; this.classList = new Classes(); this.style = {}; this.textContent = ''; this.parts = new Map(); }
              addEventListener(type, f) { (this.on[type] = this.on[type] || []).push(f); }
              querySelector(sel) { if (!this.parts.has(sel)) this.parts.set(sel, new El()); return this.parts.get(sel); }
              fire(type) { let stopped = false; for (const f of this.on[type] || []) f({ type, stopPropagation() { stopped = true; } }); return stopped; }
            }
            const els = new Map();
            const document = { getElementById: id => { if (!els.has(id)) els.set(id, new El()); return els.get(id); } };
            const $ = id => document.getElementById(id);
            const FX = { XTE_FILTER: 268435456 };
            // As fork-extras.js's, with this extra off by definition before the first Config frame.
            const extraOn = bit => config ? !((config.forkExtrasOff >>> 0) & bit) : false;
            let config = null, tick = null, metric = true, clock = 0, populated = 0;
            const performance = { now: () => clock };
            const LN_NAV_PANELS = [], opened = [];
            const lnOpen = (id, nav, then) => { opened.push(id + (nav ? '@' + nav : '')); $(id).classList.add('open'); if (then) then(); };
            const lnCloseAll = () => { for (const id of LN_NAV_PANELS) $(id).classList.remove('open'); opened.push('closed'); };
            const populateScreenAlerts = () => {}, wireCfgControls = () => {};
            const populateCfgControls = () => { populated++; };
            const tr = (s, v) => s.replace(/\{(\w+)\}/g, (_, k) => v[k]);
            const fmtUnit = (v, u, d) => v.toFixed(d) + ' cm', unitLabel = () => 'cm', isMetric = () => metric;
            const lbCore = new El();
            const out = v => process.stdout.write(String(v));

            """);
        script.AppendLine(js);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-xtefilter-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script);
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(path);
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

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
