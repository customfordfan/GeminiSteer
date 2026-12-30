// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Tune on Line moves the line and steers with the values it tries while it runs. Its panel going (its ✕, its
/// Back, another menu opened) hid the run's status and its Stop while the run went on nudging the line; it now
/// stops the run (fork only; Sourcery on the review copy of official #805). The page's own functions
/// (<c>js/left-nav.js</c>) are run in node, the page's elements stood in for.
/// </summary>
[TestFixture]
public class LineTunePanelPageTests
{
    // stage: 0 Ready, 1 Waiting, 2 Measuring, 3 Done (a value waiting for an answer), 4 In use, 5 Stopped. The stop
    // is sent whatever the last Status frame said: a run started just before the panel closed is not in it yet, and
    // the host's stop changes nothing outside a run (LineTuneRun.Stop; Sourcery on fork #642).
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    public void Closing_the_panel_stops_a_run_whatever_the_last_status_said(int stage)
    {
        var r = Run($$"""
            statusBar = { lineTune: { stage: {{stage}} } };
            open('linetune');
            lnCloseAll();
            out(sent.join(';') + '|' + isOpen('linetune'));
            """);
        Assert.That(r, Is.EqualTo("linetune.stop|false"));
    }

    // Start pressed and the panel closed before the Status frame that shows the run: the page still has no
    // line tune status at all.
    [Test]
    public void A_run_started_just_before_the_panel_closed_is_stopped_too()
    {
        var r = Run("""
            statusBar = {};
            open('linetune');
            lnCloseAll();
            out(sent.join(';'));
            """);
        Assert.That(r, Is.EqualTo("linetune.stop"));
    }

    [Test]
    public void Its_Back_to_the_AutoSteer_page_stops_the_run_too()
    {
        var r = Run("""
            statusBar = { lineTune: { stage: 2 } };
            open('linetune');
            lnOpen('autosteercfg', 'ln-autosteer');
            out(sent.join(';') + '|' + isOpen('linetune') + '|' + isOpen('autosteercfg'));
            """);
        Assert.That(r, Is.EqualTo("linetune.stop|false|true"));
    }

    [Test]
    public void A_screen_not_in_control_sends_nothing()
    {
        var r = Run("""
            statusBar = { lineTune: { stage: 2 } }; iHoldControl = false;
            open('linetune');
            lnCloseAll();
            out(sent.length);
            """);
        Assert.That(r, Is.EqualTo("0"));
    }

    [Test]
    public void Another_menu_closed_with_the_panel_not_open_leaves_the_run_alone()
    {
        var r = Run("""
            statusBar = { lineTune: { stage: 2 } };
            open('networkio');
            lnCloseAll();
            lnOpen('filemenu', 'ln-filemenu');
            out(sent.length);
            """);
        Assert.That(r, Is.EqualTo("0"));
    }

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "left-nav.js"));
        var script = new StringBuilder("""
            let statusBar = null, iHoldControl = true, mapTap = null, cfgEditedSinceOpen = false, abFlow = null;
            const sent = [];
            const transport = { send: c => sent.push(c) };
            const els = new Map();
            const el = id => {
              if (!els.has(id)) {
                const set = new Set();
                els.set(id, { classList: { add: c => set.add(c), remove: c => set.delete(c), contains: c => set.has(c) } });
              }
              return els.get(id);
            };
            const document = { activeElement: null, getElementById: el };
            const lnScrim = el('ln-scrim');
            const open = id => el(id).classList.add('open'), isOpen = id => el(id).classList.contains('open');
            const endMapTap = () => {}, saveProfile = () => {}, abCancel = () => {};

            """);
        foreach (var name in new[] { "LN_NAV_PANELS", "NO_SCRIM", "PROFILE_PANELS", "LIST_PANELS" })
            script.AppendLine(Const(js, name));
        foreach (var name in new[] { "lnCloseAll", "lnStopLineTune", "lnOpen" })
            script.AppendLine(Definition(js, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-linetune-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script.ToString());
        try
        {
            var start = new ProcessStartInfo("node", path) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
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
        Assert.That(m.Success, Is.True, $"left-nav.js has no {name}");
        return m.Value.Trim();
    }

    // A `function name(...) { ... }` of the page, as written.
    private static string Definition(string js, string name)
    {
        var f = Regex.Match(js, @"^function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"left-nav.js has no {name}");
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
