// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Tool › Tram › Highlight tram passes (fork only): the two settings end the Config frame's tail (u8, i32), the lines the
/// GPS cycle made end the Scene frame (i32 count and each line's points, u8 on a tram pass, i32 one pass in how many),
/// each read by <c>transport.js</c> only when the frame has it; the Tram tab's hint and its button run in node, and the
/// map draws the lines and the glow, the pass label its badge.
/// </summary>
[TestFixture]
public class TramPassFrameTests
{
    /// <summary>Its bytes in the Config frame's tail: on (u8) and the first highlighted pass (i32).</summary>
    public const int ConfigTail = 1 + 4;

    /// <summary>Its bytes and what the Config frame's tail holds after them, to the frame's end: the quick buttons.</summary>
    public const int ToEnd = ConfigTail + QuickButtonsPageTests.ToEnd;

    /// <summary>The Scene frame's last bytes with no line: the count, on a tram pass, one in how many.</summary>
    public const int SceneTail = 4 + 1 + 4;

    internal static SceneProjector Projector(ConfigurationStore config, ApplicationState state)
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
        return new SceneProjector(state, Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer, smartWas, udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist);
    }

    // ---- The Config frame ----

    [Test]
    public void Its_two_settings_are_in_the_config_frame_s_tail_and_a_page_reads_them_only_when_the_frame_has_them()
    {
        var config = new ConfigurationStore();
        var p = Projector(config, new ApplicationState());
        byte[] byDefinition = WireCodec.EncodeConfig(p.BuildConfig());
        long before = p.ConfigFingerprint();
        config.Tram.HighlightPasses = true;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a change sends the frame again");
        before = p.ConfigFingerprint();
        config.Tram.HighlightFirstPass = 3;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "and the other");
        byte[] set = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.Multiple(() =>
        {
            Assert.That(byDefinition[^ToEnd], Is.EqualTo(0), "off by definition");
            Assert.That(BitConverter.ToInt32(byDefinition, byDefinition.Length - ToEnd + 1), Is.EqualTo(1), "from 1R");
            Assert.That(set[^ToEnd], Is.EqualTo(1));
            Assert.That(BitConverter.ToInt32(set, set.Length - ToEnd + 1), Is.EqualTo(3));
            Assert.That(set, Is.EqualTo(byDefinition.Select((b, i) => i >= byDefinition.Length - ToEnd && i < byDefinition.Length - ToEnd + ConfigTail ? set[i] : b).ToArray()),
                "every byte but theirs as before");
            Assert.That(RunTransport(set, scene: false), Is.EqualTo("true 3"));
            Assert.That(RunTransport(set[..^QuickButtonsPageTests.ToEnd], scene: false), Is.EqualTo("true 3"), "a host from before what follows");
            Assert.That(RunTransport(set[..^ToEnd], scene: false), Is.EqualTo("false 1"),
                "a host from before them: off, from 1R");
        });

        var codec = File.ReadAllText(Path.Combine(WwwRoot(), "..", "WireCodec.cs")).Replace("\r\n", "\n");
        var encode = codec[codec.IndexOf("public static byte[] EncodeConfig(", StringComparison.Ordinal)..];
        encode = encode[..encode.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        Assert.That(encode, Does.Contain("w.Write((byte)(c.Tram.HighlightPasses ? 1 : 0));\n        w.Write(c.Tram.HighlightFirstPass);\n        // The quick buttons"),
            "in the frame's tail, the quick buttons after them (a setting added later goes last)");
    }

    // ---- The Scene frame ----

    [Test]
    public void The_lines_end_the_scene_frame_and_a_page_reads_them_only_when_the_frame_has_them()
    {
        var state = new ApplicationState();
        state.Guidance.ToolPass = new List<Vec3> { new(0, -100, 0), new(0, 100, 0) }; // a pass shown
        var p = Projector(new ConfigurationStore(), state);
        byte[] none = WireCodec.EncodeScene(p.BuildScene(1));
        long before = p.SceneFingerprint();
        TramPassLines? lastCycle = new TramPassLines(new IReadOnlyList<Vec3>[]
        {
            new List<Vec3> { new(-24, -100, 0), new(-24, 100, 0) },
            new List<Vec3> { new(0, -100, 0), new(0, 100, 0) },
            new List<Vec3> { new(48, -100, 0), new(48, 50, 0), new(49, 100, 0) },
        }, OnPassShown: true, Every: 8);
        p.TramPassesProvider = () => lastCycle; // the host's: the last GPS cycle's (RemoteServerWiring)
        Assert.That(p.SceneFingerprint(), Is.Not.EqualTo(before), "new lines send the frame again");
        var scene = p.BuildScene(2);
        Assert.Multiple(() =>
        {
            Assert.That(scene.TramPasses, Has.Count.EqualTo(3));
            Assert.That(scene.TramPasses![2].Select(v => (v.E, v.N)), Is.EqualTo(new[] { (48.0, -100.0), (48.0, 50.0), (49.0, 100.0) }));
            Assert.That(scene.OnTramPass, Is.True);
            Assert.That(scene.TramEvery, Is.EqualTo(8));
        });
        byte[] frame = WireCodec.EncodeScene(scene);
        int lines = 3 * 4 + (2 + 2 + 3) * 8;
        Assert.Multiple(() =>
        {
            Assert.That(none[^(SceneTail + SureTrackFrameTests.SceneTail)..^SureTrackFrameTests.SceneTail], Is.EqualTo(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0 }), "none by definition");
            Assert.That(frame.Length - none.Length, Is.EqualTo(lines), "each line as the guidelines are written");
            Assert.That(RunTransport(frame, scene: true), Is.EqualTo("3 [48,-100;48,50;49,100] true 8"));
            Assert.That(RunTransport(none[..^(SceneTail + SureTrackFrameTests.SceneTail)], scene: true), Is.EqualTo("0 [] false 0"),
                "a host from before them: nothing highlighted");
        });
        long shown = p.SceneFingerprint();
        state.Guidance.Reset();
        Assert.Multiple(() =>
        {
            Assert.That(p.BuildScene(3).TramPasses, Is.Null,
                "no pass shown (a field closed, guidance stopped): the last cycle's are not drawn, a fix come since or not");
            Assert.That(p.SceneFingerprint(), Is.Not.EqualTo(shown), "and the frame is sent again without them");
        });
    }

    internal static string RunTransport(byte[] frame, bool scene, string? show = null)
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
        string handler = scene
            ? "onScene: s => process.stdout.write(s.tramPasses.length + ' [' + (s.tramPasses[2] || []).map(q => q.e + ',' + q.n).join(';') + '] ' + s.onTramPass + ' ' + s.tramEvery),"
            : "onConfig: c => process.stdout.write(c.tram.highlight + ' ' + c.tram.highlightFirst),";
        if (show != null) handler = $"{(scene ? "onScene" : "onConfig")}: s => process.stdout.write({show}),";
        script.AppendLine($$"""
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({
              {{handler}}
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    // ---- The Tram tab ----

    [Test]
    public void The_tram_tab_says_one_pass_in_how_many_and_which_ones_and_why_none()
    {
        var r = RunPanel("""
            out(tcTramHint(24, 3, 1).text + ' | ' + tcTramHint(24, 3, 1).warn);
            out(tcTramHint(24, 3, 3).text);
            out(tcTramHint(24, 2.95, 1).text + ' | ' + tcTramHint(24, 2.95, 1).warn);
            out(tcTramHint(4, 3, 1).text + ' | ' + tcTramHint(4, 3, 1).warn);
            out(tcTramHint(24, 0, 1).warn);
            """);
        Assert.That(r, Is.EqualTo(new[]
        {
            "One pass in 8: tram width 24.0 m ÷ pass width 3.00 m. Highlighted: 1R, 9R, 17R … 8L, 16L … | false",
            "One pass in 8: tram width 24.0 m ÷ pass width 3.00 m. Highlighted: 3R, 11R, 19R … 6L, 14L …",
            "One pass in 8: tram width 24.0 m ÷ pass width 2.95 m. Highlighted: 1R, 9R, 17R … 8L, 16L … The tram width is "
                + "not a whole number of passes: the highlighted passes drift off the tram tracks. | true",
            "Nothing to highlight: the tram width is less than two passes (4.0 m ÷ 3.00 m). | true",
            "true",
        }));
    }

    [Test]
    public void Use_the_pass_shown_makes_it_a_tram_pass_as_the_host_counts_them()
    {
        // The same rule as TramPassRule.FirstFor, on both sides of the line.
        var r = RunPanel("""
            for (const q of [0, 7, 8, 10, -1, -6, -8, -9]) out(q + ' ' + tramFirstFor(q, 8) + ' ' + tramPassLabel(q));
            out(tramEvery(24, 3) + ' ' + tramEvery(21, 3) + ' ' + tramEvery(4, 3) + ' ' + tramEvery(24, 0) + ' ' + tramEvery(NaN, 3));
            """);
        var expected = new[] { 0, 7, 8, 10, -1, -6, -8, -9 }
            .Select(q => q + " " + TramPassRule.FirstFor(q, 8) + " " + TramPassRule.Label(q)).ToList();
        expected.Add("8 7 0 0 0");
        Assert.That(r, Is.EqualTo(expected));

        var js = Js("config-panels.js");
        Assert.That(js, Does.Contain("if (every) cfgSend('tram.highlightFirst', String(tramFirstFor(tick.op.passNumber | 0, every)));"),
            "the button sends the first pass that makes the pass shown one");
        Assert.That(js, Does.Contain("tcShow('tramhl', !!tram.highlight);"), "its rows show only with the setting on");
    }

    [Test]
    public void The_setting_its_rows_the_map_and_the_pass_label_are_on_the_page()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var tram = page[page.IndexOf("<div id=\"tc-tram\"", StringComparison.Ordinal)..];
        tram = tram[..tram.IndexOf("</div>\n    <div id=", StringComparison.Ordinal)];
        Assert.Multiple(() =>
        {
            Assert.That(tram, Does.Contain("class=\"cfg-tgl\" data-key=\"tram.highlight\""), "in Tool › Tram");
            Assert.That(tram, Does.Contain("<div class=\"cfg-grid\" data-show=\"tramhl\"><label>First highlighted pass</label><input class=\"cfg-num\" data-key=\"tram.highlightFirst\""));
            Assert.That(tram, Does.Contain("<button id=\"tc-tram-here\" class=\"cfg-act cfg-actwide\" data-show=\"tramhl\""));
            Assert.That(tram, Does.Contain("<p id=\"tc-tram-hint\" class=\"tc-tram-hint\" data-show=\"tramhl\"></p>"));
            Assert.That(page, Does.Contain("<div id=\"pass-hud\"><span id=\"pass-hud-lbl\"></span><span id=\"pass-hud-tram\" hidden>Tram pass</span></div>"));

            var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
            Assert.That(css, Does.Contain("#tc-tram [data-show][hidden] { display: none; }"),
                "a cfg-grid's display: grid would show the row while hidden");
            Assert.That(css, Does.Contain("#pass-hud-tram[hidden] { display: none; }"));

            var frame = Js("frame.js");
            int guides = frame.IndexOf("drawExtraGuidelinesSk(", StringComparison.Ordinal);
            int tramAt = frame.IndexOf("drawTramPassesSk(", StringComparison.Ordinal);
            Assert.That(tramAt, Is.GreaterThan(guides), "drawn over the extra guidelines");
            Assert.That(frame, Does.Contain("drawTramPassShownSk("), "and the glow under the line on a tram pass");

            var draw = Js("map-draw.js");
            Assert.That(draw, Does.Contain("function drawTramPassesSk(canvas)"));
            Assert.That(draw, Does.Contain("if (!scene || !scene.onTramPass"), "the glow only on a tram pass");

            var hud = Js("overlays.js");
            Assert.That(hud, Does.Contain("const tram = !!(scene && scene.onTramPass);"), "the badge from the host's word");
        });
    }

    // The Tram tab's functions of config-panels.js, run in node with tr and fmtUnit as the page fills them in.
    private static string[] RunPanel(string body)
    {
        var js = Js("config-panels.js");
        var script = new StringBuilder("""
            const lines = [], out = s => lines.push(String(s));
            const tr = (s, v) => s.replace(/\{(\w+)\}/g, (m, k) => v && k in v ? v[k] : m);
            const fmtUnit = (v, u, dec) => Number(v).toFixed(dec) + ' ' + u;

            """);
        foreach (var name in new[] { "TRAM_WHOLE_TOLERANCE", "tramEvery", "tramPassLabel", "tramFirstFor", "tcTramHint" })
            script.AppendLine(Definition(js, name));
        script.AppendLine(body);
        script.AppendLine("process.stdout.write(lines.join('\\n'));");
        return Node(script.ToString()).Split('\n');
    }

    private static string Js(string name) => File.ReadAllText(Path.Combine(WwwRoot(), "js", name)).Replace("\r\n", "\n");

    // A top-level `function name(...) { ... }` or `const name = ...;` of the page, as written.
    private static string Definition(string js, string name)
    {
        var c = Regex.Match(js, @"^const " + Regex.Escape(name) + @" = [^\n]*;$", RegexOptions.Multiline);
        if (c.Success) return c.Value;
        var f = Regex.Match(js, @"^function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"config-panels.js has no {name}");
        int i = js.IndexOf('{', f.Index), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[f.Index..(i + 1)];
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-tram-" + Guid.NewGuid().ToString("N") + ".js");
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
