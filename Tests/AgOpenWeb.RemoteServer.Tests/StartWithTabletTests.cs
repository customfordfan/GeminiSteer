// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// App Settings › Start with the Tablet (fork only): the Android app opened by itself when the tablet is switched on, off
/// until the operator turns it on. Only the Android app shows it (<c>window.agstart</c>, <c>WebStartBridge</c>), and it
/// says when Android has not yet allowed it. The page's own code from <c>js/app-menu.js</c> runs in node over stand-in
/// elements; the Android side, which no test here can start, is held by its source.
/// </summary>
[TestFixture]
public class StartWithTabletTests
{
    [Test]
    public void Switched_on_without_Androids_permission_it_asks_for_it_and_says_what_is_missing_until_it_is_given()
    {
        var r = Run(android: true, allowed: false, """
            const lines = ['start ' + state()];
            btn.fire('pointerdown'); lines.push('on ' + state());
            allow.fire('pointerdown'); lines.push('asked again ' + state());
            android.permission = true; window.fire('focus');       // back from Android's settings
            lines.push('allowed ' + state());
            btn.fire('pointerdown'); lines.push('off ' + state());
            out(lines.join('|'));
            """);
        Assert.That(r.Split('|'), Is.EqualTo(new[]
        {
            "start shown on=false active=false allow=false warn=false asked=0 AgOpenWeb opens by itself when",
            "on shown on=true active=true allow=true warn=true asked=1 Not working yet: in Android,",
            "asked again shown on=true active=true allow=true warn=true asked=2 Not working yet: in Android,",
            "allowed shown on=true active=true allow=false warn=false asked=2 AgOpenWeb opens when this tablet",
            "off shown on=false active=false allow=false warn=false asked=2 AgOpenWeb opens by itself when",
        }));
    }

    [Test]
    public void With_the_permission_there_nothing_is_asked()
    {
        var r = Run(android: true, allowed: true, "btn.fire('pointerdown'); out(state());");
        Assert.That(r, Is.EqualTo("shown on=true active=true allow=false warn=false asked=0 AgOpenWeb opens when this tablet"));
    }

    [Test]
    public void A_browser_on_another_device_does_not_show_it()
    {
        var r = Run(android: false, allowed: false, "renderStartWithTablet(); btn.fire('pointerdown'); out(state());");
        Assert.That(r, Is.EqualTo("hidden on=false active=false allow=false warn=false asked=0 "));

        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.That(html, Does.Contain("<div id=\"as-start\" hidden>").And.Contain("<button id=\"as-start-allow\" class=\"sa-act\" hidden>"));
    }

    [Test]
    public void It_is_read_when_the_panel_opens_not_on_every_frame()
    {
        var js = AppMenu();
        int from = js.IndexOf("function renderAppSettings()", StringComparison.Ordinal);
        int to = js.IndexOf("\n}\n", from, StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(js[from..to], Does.Not.Contain("renderStartWithTablet"),
                "App Settings is drawn on every frame while it is open, and each read asks Android");
            Assert.That(js, Does.Contain("lnOpen('appsettings', 'ln-filemenu', renderAppSettings); renderStartWithTablet(); });"));
        });
    }

    [Test]
    public void On_Android_it_is_off_until_switched_on_and_needs_the_two_permissions()
    {
        var android = Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Android");
        var receiver = File.ReadAllText(Path.Combine(android, "StartWithTablet.cs"));
        var bridge = File.ReadAllText(Path.Combine(android, "WebStartBridge.cs"));
        var ns = (XNamespace)"http://schemas.android.com/apk/res/android";
        var asked = XDocument.Load(Path.Combine(android, "Properties", "AndroidManifest.xml")).Root!
            .Elements("uses-permission").Select(e => (string?)e.Attribute(ns + "name")).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(receiver, Does.Contain("Enabled = false, Exported = false)]"), "off by definition, and only the system can start it");
            Assert.That(receiver, Does.Contain("[IntentFilter(new[] { Intent.ActionBootCompleted }, Priority = 999)]"),
                "Android tells one app after another: without a priority the app came after all the others");
            Assert.That(asked, Does.Contain("android.permission.RECEIVE_BOOT_COMPLETED"));
            Assert.That(asked, Does.Contain("android.permission.SYSTEM_ALERT_WINDOW"));
            Assert.That(File.ReadAllText(Path.Combine(android, "MainActivity.cs")),
                Does.Contain("web.AddJavascriptInterface(new WebStartBridge(), \"agstart\");"));
            // Each call the page makes is there under the same name.
            foreach (var call in Regex.Matches(AppMenu(), @"agStart\.(\w+)\(").Select(m => m.Groups[1].Value).Distinct())
                Assert.That(bridge, Does.Contain($"[Export(\"{call}\")]"), call);
        });
    }

    /// <summary>Just after the tablet is switched on its storage may not be there yet. The host is built only once it is:
    /// built before, it ran on an empty folder, with no fields and the default steer settings.</summary>
    [Test]
    public void The_host_is_built_only_once_the_tablets_storage_is_there()
    {
        var android = Path.Combine(RepoRoot(), "Platforms", "AgOpenWeb.Android");
        var root = File.ReadAllText(Path.Combine(android, "Services", "AndroidDataRoot.cs")).Replace("\r\n", "\n");
        var service = File.ReadAllText(Path.Combine(android, "BackendService.cs")).Replace("\r\n", "\n");
        int wait = service.IndexOf("if (!await WaitForDataFolderAsync(host)", StringComparison.Ordinal);
        int build = service.IndexOf("await host.StartAsync()", StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(wait, Is.GreaterThan(0));
            Assert.That(build, Is.GreaterThan(wait), "the wait comes before the host is built");
            Assert.That(service.Split("host.StartAsync()"), Has.Length.EqualTo(2), "and nothing else builds it");
            Assert.That(service, Does.Contain("while (!AgOpenWeb.Android.Services.AndroidDataRoot.Initialize("));
            Assert.That(root, Does.Contain("if (string.IsNullOrEmpty(external))\n                return false;"), "asked again, not taken as done");
            Assert.That(root, Does.Contain("_initialized || (_initialized = TryInitialize(context))"));
        });
    }

    /// <summary>Runs the setting's code from <c>js/app-menu.js</c> over stand-in elements, then <paramref name="body"/>.
    /// <c>state()</c> says what the panel shows and how often Android's page was opened.</summary>
    private static string Run(bool android, bool allowed, string body)
    {
        var js = AppMenu();
        int from = js.IndexOf("const agStart = window.agstart", StringComparison.Ordinal);
        int to = js.IndexOf("// Language picker", from, StringComparison.Ordinal);
        Assert.That(from, Is.GreaterThan(0), "the setting's code");
        Assert.That(to, Is.GreaterThan(from), "the code after it");
        var script = new StringBuilder($$"""
            class El {
              constructor() {
                this.on = {}; this.textContent = ''; this.hidden = false;
                const c = this.classes = new Set();
                this.classList = { toggle(n, on) { if (on) c.add(n); else c.delete(n); } };
              }
              addEventListener(type, f) { (this.on[type] = this.on[type] || []).push(f); }
              fire(type) { for (const f of this.on[type] || []) f({ type, stopPropagation() {} }); }
            }
            const box = new El(), btn = new El(), allow = new El(), hint = new El();
            box.hidden = allow.hidden = true;
            const document = new El();
            document.getElementById = id => ({ 'as-start': box, 'as-start-btn': btn, 'as-start-allow': allow, 'as-start-hint': hint })[id];
            const window = new El();
            const android = { on: false, permission: {{(allowed ? "true" : "false")}}, asked: 0 };
            if ({{(android ? "true" : "false")}}) window.agstart = {
              isOn: () => android.on, setOn: v => { android.on = v; }, allowed: () => android.permission, askToAllow: () => { android.asked++; },
            };
            const tr = s => s;
            const out = v => process.stdout.write(String(v));
            const state = () => (box.hidden ? 'hidden' : 'shown') + ' on=' + android.on + ' active=' + btn.classes.has('active')
              + ' allow=' + !allow.hidden + ' warn=' + hint.classes.has('warn') + ' asked=' + android.asked + ' '
              + hint.textContent.split(' ').slice(0, 5).join(' ');

            """);
        script.AppendLine(js[from..to]);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private static string AppMenu() => File.ReadAllText(Path.Combine(WwwRoot(), "js", "app-menu.js")).Replace("\r\n", "\n");

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-startwithtablet-" + Guid.NewGuid().ToString("N") + ".js");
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

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return dir!.FullName;
    }

    private static string WwwRoot() => Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
}
