// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.State;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The quick buttons on the bottom bar (fork only): picked on the Bar Buttons page with the host's keys and bits
/// (<see cref="QuickButtons.All"/>), each a button after the AB line button with its own picture, sent at the end of the
/// Config frame's tail (u32) and read by <c>transport.js</c> only when the frame has it; a press starts what the Quick AB
/// dialog's button of the same name starts, the first pass on the right, and the straight line is Drive AB, never A+.
/// Tram pass here makes the pass shown a highlighted tram pass in one tap, saved with the tool profile.
/// </summary>
[TestFixture]
public class QuickButtonsPageTests
{
    /// <summary>Its bytes at the end of the Config frame's tail: the quick buttons on the bar (u32).</summary>
    public const int ConfigTail = 4;

    /// <summary>Its bytes and what the Config frame's tail holds after them, to the frame's end: SureTrack's settings.</summary>
    public const int ToEnd = ConfigTail + SureTrackFrameTests.ConfigTail;

    // ---- The Config frame ----

    [Test]
    public void The_choice_ends_the_config_frame_s_tail_and_a_page_reads_it_only_when_the_frame_has_it()
    {
        var config = new ConfigurationStore();
        var p = TramPassFrameTests.Projector(config, new ApplicationState());
        byte[] byDefinition = WireCodec.EncodeConfig(p.BuildConfig());
        long before = p.ConfigFingerprint();
        config.ForkExtras.QuickButtons = QuickButton.DriveAB | QuickButton.BoundaryCurve | QuickButton.Tracks;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a change sends the frame again");
        byte[] set = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToUInt32(byDefinition, byDefinition.Length - ToEnd), Is.EqualTo(0u), "none by definition");
            Assert.That(BitConverter.ToUInt32(set, set.Length - ToEnd), Is.EqualTo(1u + 4u + 64u));
            Assert.That(set[..^ToEnd], Is.EqualTo(byDefinition[..^ToEnd]), "every byte before its own as before");
            Assert.That(set[^SureTrackFrameTests.ConfigTail..], Is.EqualTo(byDefinition[^SureTrackFrameTests.ConfigTail..]), "every byte after its own as before");
            Assert.That(RunTransport(set), Is.EqualTo("69"));
            Assert.That(RunTransport(set[..^SureTrackFrameTests.ConfigTail]), Is.EqualTo("69"), "a host from before what follows");
            Assert.That(RunTransport(set[..^ToEnd]), Is.EqualTo("0"), "a host from before it: none");
        });

        var codec = File.ReadAllText(Path.Combine(WwwRoot(), "..", "WireCodec.cs")).Replace("\r\n", "\n");
        var encode = codec[codec.IndexOf("public static byte[] EncodeConfig(", StringComparison.Ordinal)..];
        encode = encode[..encode.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        encode = encode[..encode.IndexOf("// SureTrack rows (from GeminiSteer)", StringComparison.Ordinal)].TrimEnd();
        Assert.That(encode, Does.EndWith("w.Write((int)c.QuickButtons);"), "in the frame's tail, SureTrack's settings only after it");
    }

    // ---- The page's list and the bar ----

    [Test]
    public void The_page_lists_every_quick_button_with_the_hosts_key_and_bit_and_none_of_another()
    {
        var js = Js("bar-buttons.js");
        var list = js[js.IndexOf("const QUICK_BUTTONS = [", StringComparison.Ordinal)..];
        list = list[..list.IndexOf("];", StringComparison.Ordinal)];
        var rows = Regex.Matches(list, @"\{ key: '(\w+)', bit: (\d+), name: tr\('([^']+)'\) \}")
            .Select(m => (Key: m.Groups[1].Value, Bit: uint.Parse(m.Groups[2].Value), Name: m.Groups[3].Value)).ToList();
        Assert.That(rows.Select(r => r.Key), Is.EqualTo(QuickButtons.All.Select(x => x.Key)), "the same keys, in the same order");
        Assert.Multiple(() =>
        {
            foreach (var (key, bit, name) in rows)
            {
                Assert.That(bit, Is.EqualTo((uint)QuickButtons.Find(key)!.Button), key);
                Assert.That(name, Is.EqualTo(QuickButtons.Find(key)!.Name), key);
            }
            Assert.That(js, Does.Contain($"const QUICK_MOST = {QuickButtons.MostShown};"));
        });
    }

    [Test]
    public void Every_quick_button_is_a_button_on_the_bottom_bar_after_the_AB_line_button_with_its_own_picture()
    {
        var html = Read("index.html");
        var bar = html[html.IndexOf("id=\"bn-abmenu\"", StringComparison.Ordinal)..];
        bar = bar[..bar.IndexOf("</div>\n    </div>", StringComparison.Ordinal)];
        var buttons = Regex.Matches(bar, @"<button class=""bn-btn bn-qb"" data-qb=""(\w+)"" data-fx=""barButtons""[^>]*><img class=""bn-ic"" src=""/icons/([A-Za-z]+\.png)""")
            .Select(m => (Key: m.Groups[1].Value, Icon: m.Groups[2].Value)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(buttons.Select(b => b.Key), Is.EqualTo(QuickButtons.All.Select(x => x.Key)), "after the AB line button, in the bar's order");
            Assert.That(Regex.Matches(html, @"data-qb=""").Count, Is.EqualTo(QuickButtons.All.Count), "no other");
            Assert.That(buttons.Select(b => b.Icon), Is.Unique, "each its own picture");
            foreach (var (key, icon) in buttons)
                Assert.That(File.Exists(Path.Combine(WwwRoot(), "icons", icon)), Is.True, key + ": " + icon);
            Assert.That(bar, Does.Contain(@"<div class=""bn-qsep"" id=""bn-qsep"" data-fx=""barButtons""></div>"));
            // The two pictures made for them, and the Quick AB dialog's buttons of the same name that had none.
            Assert.That(html, Does.Contain(@"data-qab=""boundaryCurve"" title=""Curve along the boundary from A to B, either way round""><img src=""/icons/ABTrackBoundaryCurve.png"""));
            Assert.That(html, Does.Contain(@"data-qab=""boundaryEdge"" title=""AB line along the longest boundary edge""><img src=""/icons/ABTrackLongestEdge.png"""));
        });
    }

    [Test]
    public void They_show_while_picked_and_never_with_the_Fork_Extras_row_off()
    {
        var css = Read("css", "fork-extras.css");
        var js = Js("bar-buttons.js");
        Assert.Multiple(() =>
        {
            Assert.That(css, Does.Contain("body.fx-off-barButtons [data-fx=\"barButtons\"] { display: none !important; }"));
            Assert.That(css, Does.Contain("#bottomnav .bn-qb:not(.qb-on), #bn-qsep:not(.qb-on) { display: none; }"));
            Assert.That(js, Does.Contain("el.classList.toggle('qb-on', !!(quickSet & q.bit));"));
            Assert.That(js, Does.Contain("document.getElementById('bn-qsep').classList.toggle('qb-on', quickSet !== 0);"));
            Assert.That(Read("js", "core.js"), Does.Contain("    BarButtons.onConfig(c);"), "put in force by every Config frame");
        });
    }

    [Test]
    public void A_tap_on_a_row_flips_it_and_sends_what_it_shows_but_never_a_sixth()
    {
        // The host refuses a sixth with a toast; the row is not flipped, as with the link down or another screen in control.
        var js = Js("bar-buttons.js");
        Assert.Multiple(() =>
        {
            Assert.That(js, Does.Contain("transport.send('buttons.quick|' + q.key + '|' + (next ? '1' : '0'));"));
            Assert.That(js, Does.Contain("if (!iHoldControl || (next && quickShown().length >= QUICK_MOST)) return;"));
            Assert.That(js, Does.Contain("on = next; show(); waitQuick(q.key, on);"));
        });
    }

    // ---- A press ----

    [Test]
    public void A_press_starts_the_Quick_AB_line_of_the_same_name_with_the_first_pass_on_the_right()
    {
        var r = RunPress("""
            press('driveAB'); press('boundaryCurve');
            control = false; press('recordCurve'); press('tracks');
            control = true; flow = 'straight'; press('drawCurve');
            """);
        Assert.That(r, Is.EqualTo(new[]
        {
            "close", "start driveAB right",
            "close", "start boundaryCurve right",
            "close",                       // no control: nothing starts
            "close", "tracks",             // the Tracks manager: an observer can look at it
            "close", "hint Finish or cancel the line being made first",
        }));
    }

    [Test]
    public void Each_quick_line_starts_as_in_the_Quick_AB_dialog_and_the_straight_one_is_Drive_AB_not_A_plus()
    {
        var tracks = Js("tracks.js");
        var start = Definition(tracks, "startQuickTrack");
        var script = new StringBuilder("""
            const out = [];
            const transport = { send: m => out.push('send ' + m) };
            const qabHeading = { value: '' };
            const implementHeard = () => false, qabPoint = 'tractor';
            const openLatLonLine = m => out.push('latLon ' + m);
            const startRecordCurve = p => out.push('recordCurve' + (p ? ' pivot' : ''));
            const startDriveAB = () => out.push('driveAB');
            const startBoundaryCurve = () => out.push('boundaryCurve');
            const startDrawTrack = m => out.push('draw ' + m);

            """);
        script.AppendLine(start);
        foreach (var q in QuickButtons.All.Where(x => x.Button is not (QuickButton.Tracks or QuickButton.TramHere)))
            script.AppendLine($"out.push('-- {q.Key}'); startQuickTrack('{q.Key}', 'right');");
        script.AppendLine("process.stdout.write(out.join('\\n'));");
        Assert.That(Node(script.ToString()).Split('\n'), Is.EqualTo(new[]
        {
            "-- driveAB", "send track.recordPoint|tractor", "send track.refSide|right", "driveAB",
            "-- recordCurve", "send track.recordPoint|tractor", "send track.refSide|right", "recordCurve",
            "-- boundaryCurve", "boundaryCurve",
            "-- boundaryEdge", "send track.createFromBoundary",
            "-- drawStraight", "draw straight",
            "-- drawCurve", "draw curve",
        }));
        Assert.That(tracks, Does.Contain("closeDialog();\n  startQuickTrack(b.dataset.qab, qabSide);"), "the dialog starts its lines there too");
    }

    [Test]
    public void Tram_pass_here_is_taken_from_the_screen_in_control_and_not_while_a_line_is_made()
    {
        var r = RunPress("""
            press('tramHere');
            control = false; press('tramHere');
            control = true; flow = 'straight'; press('tramHere');
            """);
        Assert.That(r, Is.EqualTo(new[]
        {
            "close", "tram here",
            "close",
            "close", "hint Finish or cancel the line being made first",
        }));
    }

    [Test]
    public void Tram_pass_here_makes_the_pass_shown_a_tram_pass_and_saves_it()
    {
        // An installer, 24 Dec 2026: "a quick access nudge tramline button would be good". A 3 m drill and a 24 m
        // sprayer: one pass in 8. The first highlighted pass is the host's own rule (TramPassRule.FirstFor).
        var r = RunTramHere("""
            press(4); press(-1); press(20);
            config.tram.highlight = false; press(4);
            """);
        Assert.That(r, Is.EqualTo(new[]
        {
            "tram.highlightFirst:" + TramPassRule.FirstFor(4, 8), "save", "toast Tram pass: 5R, one pass in 8",
            "tram.highlightFirst:" + TramPassRule.FirstFor(-1, 8), "save", "toast Tram pass: 1L, one pass in 8",
            "tram.highlightFirst:" + TramPassRule.FirstFor(20, 8), "save", "toast Tram pass: 21R, one pass in 8",
            "tram.highlight:1", "tram.highlightFirst:5", "save", "toast Tram pass: 5R, one pass in 8",
        }));
        Assert.That(TramPassRule.IsTramPass(20, TramPassRule.FirstFor(20, 8), 8), Is.True, "the pass pressed on is one of them");
    }

    [Test]
    public void Tram_pass_here_changes_nothing_with_no_pass_shown_or_no_tram_width()
    {
        var r = RunTramHere("""
            tick.guidanceActive = false; press(4);
            tick.guidanceActive = true; tick.op.contour = true; press(4);
            tick.op.contour = false; config.tram.width = 4; press(4);
            tick = null; tramPassHere();
            config = null; tramPassHere();
            """);
        Assert.That(r, Is.EqualTo(new[]
        {
            "toast Choose a line first: no pass is shown",
            "toast Choose a line first: no pass is shown",
            "toast The tram width is less than two passes: set it in Tool › Tram",
            "toast Choose a line first: no pass is shown",
        }));
    }

    // The quick button Tram pass here of config-panels.js, run in node with a 3 m drill and a 24 m tram width.
    private static string[] RunTramHere(string body)
    {
        var js = Js("config-panels.js");
        var script = new StringBuilder("""
            const out = [];
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (m, k) => v[k]) : s;
            const showToast = t => out.push('toast ' + t);
            const cfgSend = (k, v) => out.push(k + ':' + v);
            const saveProfile = () => out.push('save');
            let config = { tram: { width: 24, highlight: true, highlightFirst: 1 }, tool: { totalWidth: 3.1, overlap: 0.1 } };
            let tick = { guidanceActive: true, op: { passNumber: 0, contour: false } };

            """);
        foreach (var f in new[] { "tramEvery", "tramPassLabel", "tramFirstFor", "tramPassHere" })
            script.AppendLine(Definition(js, f));
        script.AppendLine("const press = q => { tick.op.passNumber = q; tramPassHere(); };");
        script.AppendLine(body);
        script.AppendLine("process.stdout.write(out.join('\\n'));");
        return Node(script.ToString()).Split('\n');
    }

    // The press of bar-buttons.js, run in node with what it calls recorded.
    private static string[] RunPress(string body)
    {
        var press = Definition(Js("bar-buttons.js"), "pressQuick");
        var script = new StringBuilder("""
            const out = [];
            let control = true, flow = null;
            const tr = s => s;
            const abFlyoutClose = () => out.push('close');
            const openTracksManager = () => out.push('tracks');
            const flashHint = t => out.push('hint ' + t);
            const startQuickTrack = (k, side) => out.push('start ' + k + ' ' + side);
            const tramPassHere = () => out.push('tram here');

            """);
        script.AppendLine(press.Replace("iHoldControl", "control").Replace("abFlow", "flow"));
        script.AppendLine("const press = pressQuick;");
        script.AppendLine(body);
        script.AppendLine("process.stdout.write(out.join('\\n'));");
        return Node(script.ToString()).Split('\n');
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
              onConfig: c => process.stdout.write(String(c.quickButtons)),
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    // A `function name(...) { ... }` of the page as written, at any depth.
    private static string Definition(string js, string name)
    {
        var f = Regex.Match(js, @"^ *function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"no function {name}");
        int i = js.IndexOf('{', f.Index), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[f.Index..(i + 1)];
    }

    private static string Js(string name) => Read("js", name);

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { WwwRoot() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-quick-" + Guid.NewGuid().ToString("N") + ".js");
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
