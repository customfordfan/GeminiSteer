// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The implement GPS antenna's measures (fork only): they sit in Tool › Implement GPS, with the roll zero and the work input, not in
/// Network IO; they show and are typed in the units the app is set to (stored in metres); and switching Implement GPS on
/// in Network IO reminds the operator to set them. <c>js/core.js</c>'s units and the antenna code of <c>js/network.js</c>
/// are run in node.
/// </summary>
[TestFixture]
public class ImplementAntennaSettingsTests
{
    [Test]
    public void The_measures_are_in_the_tools_hitch_tab_and_not_in_Network_IO()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        int tool = html.IndexOf("<div id=\"toolcfg\"", StringComparison.Ordinal);
        int nio = html.IndexOf("<div id=\"networkio\"", StringComparison.Ordinal);
        Assert.That(tool, Is.GreaterThan(0));
        Assert.That(nio, Is.GreaterThan(0));
        foreach (var id in new[] { "tc-ia-h", "tc-ia-r", "tc-ia-b" })
        {
            int at = html.IndexOf("id=\"" + id + "\"", StringComparison.Ordinal);
            Assert.That(at, Is.GreaterThan(tool), id + " is in the Tool panel");
            Assert.That(html, Does.Contain("id=\"" + id + "-ft\""), id + " has a feet box");
            Assert.That(html, Does.Contain("id=\"" + id + "-in\""), id + " has an inches box");
        }
        int tab = html.IndexOf("id=\"tcs-implgps\"", StringComparison.Ordinal);
        Assert.That(tab, Is.GreaterThan(tool));
        foreach (var id in new[] { "nio-impl-inv", "nio-impl-zero", "nio-impl-turn", "nio-impl-work" })
            Assert.That(html.IndexOf("id=\"" + id + "\"", StringComparison.Ordinal), Is.GreaterThan(tab), id + " is in the Tool tab");
        foreach (var gone in new[] { "nio-impl-h", "nio-impl-r", "nio-impl-b\"" })
            Assert.That(html, Does.Not.Contain("id=\"" + gone), gone + " is no longer in Network IO");
    }

    [Test]
    public void The_measures_follow_metric_and_imperial_and_are_sent_in_metres_and_the_box_gives_a_reminder()
    {
        string shown = Node("""
            const el = id => els[id] ??= { id, textContent: '', value: '', checked: false, hidden: false, parentElement: {}, style: {}, dataset: {}, listeners: {},
              addEventListener(t, f) { (this.listeners[t] ??= []).push(f); }, getAttribute() { return null },
              querySelector(q) { return el(id + ' ' + q); }, querySelectorAll() { return []; } };
            const els = {};
            globalThis.document = { getElementById: el, querySelector: q => el(q), querySelectorAll: () => [], addEventListener() {},
              createElement: () => el('n' + Math.random()), activeElement: null, body: el('body') };
            globalThis.window = globalThis;
            globalThis.setInterval = () => 0; globalThis.setTimeout = () => 0;
            globalThis.tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const sent = [], out = [];
            globalThis.cfgSend = (k, v) => sent.push(k + ':' + v);
            const core = SRC_CORE.slice(SRC_CORE.indexOf('const UNIT_DEFS'), SRC_CORE.indexOf('applyUnits();   // fill'));
            const net = SRC_NET;
            const part = net.slice(net.indexOf('const IA_KEYS'), net.indexOf('// Tool › Hitch › Implement GPS antenna, drawn'))
              + net.slice(net.indexOf('function renderToolImplAntenna'), net.indexOf("// ---- The implement's roll zero by turning round: its own card"));
            eval(core + `
              let statusBar = { isMetric: true, implementGps: { antennaHeight: 3.2, antennaRight: -0.5, antennaBehindHitch: 2, trailed: true } };
              let iHoldControl = true, shownTitle = '';
              function showConfirm(t) { shownTitle = t; } function lnOpen() {} function populateToolCfg() {} function renderImplementSettings() {}
              ` + part + `
              renderToolImplAntenna();
              const sh = k => ia[k].m.parentElement.hidden + '/' + ia[k].ft.parentElement.hidden;
              out.push('m ' + ia.h.m.value + ' ' + ia.r.m.value + ' ' + ia.b.m.value + ' ' + sh('h'));
              statusBar.isMetric = false; renderToolImplAntenna();
              out.push('i ' + ia.h.ft.value + "'" + ia.h.inch.value + ' ' + ia.r.ft.value + "'" + ia.r.inch.value + ' ' + ia.b.ft.value + "'" + ia.b.inch.value + ' ' + sh('h'));
              ia.h.ft.value = '10'; ia.h.inch.value = '6'; for (const f of ia.h.ft.listeners.change) f();
              ia.r.ft.value = '-1'; ia.r.inch.value = '7.5'; for (const f of ia.r.inch.listeners.change) f();
              out.push(sent.join('|'));
              const on = el('nio-impl-on'); for (const f of on.listeners.change) f({ target: { checked: false } });
              out.push('off:' + shownTitle);
              for (const f of on.listeners.change) f({ target: { checked: true } });
              out.push('on:' + shownTitle);
            `);
            process.stdout.write(out.join('\n'));
            """);
        Assert.That(shown.Split('\n'), Is.EqualTo(new[]
        {
            "m 3.2 -0.5 2 false/true",
            "i 10'6 -1'7.7 6'6.7 true/false",
            "conn.implementGpsAntennaHeight:3.2|conn.implementGpsAntennaRight:-0.495",
            "off:",
            "on:Implement GPS: set the antenna measures",
        }));
    }

    private static string Node(string body)
    {
        var root = WwwRoot();
        var script = "const fs = require('fs');\n"
            + "const SRC_CORE = fs.readFileSync(" + Js(Path.Combine(root, "js", "core.js")) + ", 'utf8');\n"
            + "const SRC_NET = fs.readFileSync(" + Js(Path.Combine(root, "js", "network.js")) + ", 'utf8');\n" + body;
        var path = Path.Combine(Path.GetTempPath(), "aow-implant-" + Guid.NewGuid().ToString("N") + ".js");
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

    private static string Js(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
