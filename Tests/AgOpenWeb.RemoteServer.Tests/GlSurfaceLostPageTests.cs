// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The map's graphics surface taken away (fork only; a tester's tractor, 17 Dec 2026: the map went dark with only the
/// A and B letters left, the coverage safe in the host, and only a restart brought it back). <c>js/gl-lost.js</c>
/// (run in node with the canvas, storage and timer stood in for) tells the host's log and loads the page again, but
/// never more than <c>MAX_RELOADS</c> times in <c>WINDOW_MS</c>.
/// </summary>
[TestFixture]
public class GlSurfaceLostPageTests
{
    [Test]
    public void A_lost_surface_is_told_to_the_host_and_the_page_loads_itself_again()
    {
        Assert.That(Run("lose(); out('before=' + reloads.length + ' '); runTimers(); out('after=' + reloads.length + ' prevented=' + prevented + ' said=' + said.length);"),
            Is.EqualTo("before=0 after=1 prevented=1 said=1"),
            "told first, the reload a moment later, and the lost event kept from making the loss final");
    }

    [Test]
    public void Two_losses_before_the_reload_make_one_reload()
    {
        Assert.That(Run("lose(); lose(); runTimers(); out(reloads.length);"), Is.EqualTo("1"));
    }

    [Test]
    public void A_surface_that_keeps_going_is_not_reloaded_for_ever()
    {
        Assert.That(Run("""
            for (let i = 0; i < 6; i++) { lose(); runTimers(); now += 5000; fresh(); }
            out('reloads=' + reloads.length + ' lastSaid=' + said[said.length - 1].includes('does not load itself again'));
            """), Is.EqualTo("reloads=3 lastSaid=true"));
    }

    [Test]
    public void The_count_starts_again_once_the_window_has_passed()
    {
        Assert.That(Run("""
            for (let i = 0; i < 3; i++) { lose(); runTimers(); now += 5000; fresh(); }
            now += GlLost.WINDOW_MS; lose(); runTimers();
            out(reloads.length);
            """), Is.EqualTo("4"));
    }

    [Test]
    public void Storage_that_does_not_read_is_taken_as_none()
    {
        Assert.That(Run("store.v = 'not json'; lose(); runTimers(); out(reloads.length);"), Is.EqualTo("1"));
    }

    [Test]
    public void The_page_asks_for_the_script_and_listens_for_the_loss()
    {
        var root = WwwRoot();
        Assert.That(File.ReadAllText(Path.Combine(root, "index.html")), Does.Contain("/js/gl-lost.js"));
        Assert.That(File.ReadAllText(Path.Combine(root, "js", "gl-lost.js")), Does.Contain("webglcontextlost"));
    }

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "gl-lost.js"));
        var script = new StringBuilder("""
            const reloads = [], said = [], timers = []; let prevented = 0, now = 1000000, handler = null;
            const store = { v: null, getItem() { return this.v; }, setItem(k, x) { this.v = x; } };
            const canvas = { addEventListener(n, f) { if (n === 'webglcontextlost') handler = f; } };
            """);
        script.AppendLine(js.Split("if (typeof ckcv")[0]);
        script.AppendLine("""
            let w = GlLost.watch(canvas, { reload: () => reloads.push(1), say: t => said.push(t), storage: store, now: () => now, later: f => timers.push(f) });
            // A reload makes a new page (nothing pending); the storage carries the count over.
            const fresh = () => { w = GlLost.watch(canvas, { reload: () => reloads.push(1), say: t => said.push(t), storage: store, now: () => now, later: f => timers.push(f) }); };
            const out = v => process.stdout.write(String(v));
            const runTimers = () => { while (timers.length) timers.shift()(); };
            const lose = () => handler({ preventDefault() { prevented++; } });
            """);
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-gllost-" + Guid.NewGuid().ToString("N") + ".js");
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

    private static string WwwRoot()
    {
        var dir = TestContext.CurrentContext.TestDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "Shared", "AgOpenWeb.RemoteServer", "wwwroot")))
            dir = Path.GetDirectoryName(dir);
        Assert.That(dir, Is.Not.Null, "repo root not found");
        return Path.Combine(dir!, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
