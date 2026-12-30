// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using AgOpenWeb.Models;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// A page left open over an update of the host (fork only; Sourcery on fork #60). The host serves the page it was
/// built with, and a frame given a new field is read at the wrong places by a page from before it. The Hello frame
/// ends with the host's build (<see cref="WireCodec.BuildId"/>), and the page (<c>transport.js</c>, run in node
/// with a socket stood in for, given the frames <see cref="WireCodec"/> writes) loads itself again when a link
/// comes back to another build, reading nothing more from that link.
/// </summary>
[TestFixture]
public class HostBuildReloadTests
{
    [Test]
    public void The_hello_ends_with_the_hosts_build()
    {
        var f = WireCodec.EncodeHello("abc", SwitchedFeature.WebCards);
        using var r = new BinaryReader(new MemoryStream(f));
        Assert.That(r.ReadByte(), Is.EqualTo(7), "the Hello frame");
        Assert.That(Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())), Is.EqualTo("abc"));
        Assert.That(r.ReadByte(), Is.EqualTo((byte)SwitchedFeature.WebCards));
        Assert.That(Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())), Is.EqualTo(WireCodec.BuildId));
        Assert.That(r.BaseStream.Position, Is.EqualTo(f.Length), "the build is last");
        Assert.That(WireCodec.BuildId, Is.EqualTo(typeof(WireCodec).Assembly.ManifestModule.ModuleVersionId.ToString("N")));
        Assert.That(WireCodec.BuildId, Does.Match("^[0-9a-f]{32}$"));
    }

    [Test]
    public void The_first_hello_never_reloads_whatever_its_build()
    {
        foreach (var first in new[] { Hello("A"), OldHostHello() })
            Assert.That(Run($"open(sockets[0]); deliver(sockets[0], '{first}'); report();"),
                Is.EqualTo("hellos=c1 reloads=0 sockets=1"));
    }

    [Test]
    public void The_same_build_after_a_lost_link_goes_on_as_before()
    {
        Assert.That(Run($"""
            open(sockets[0]); deliver(sockets[0], '{Hello("A")}');
            drop(sockets[0]); open(sockets[1]); deliver(sockets[1], '{Hello("A", "c2")}'); report();
            """), Is.EqualTo("hellos=c1,c2 reloads=0 sockets=2"));
    }

    [Test]
    public void Another_build_after_a_lost_link_reloads_the_page_and_reads_nothing_more()
    {
        Assert.That(Run($"""
            open(sockets[0]); deliver(sockets[0], '{Hello("A")}');
            drop(sockets[0]); open(sockets[1]); deliver(sockets[1], '{Hello("B", "c2")}');
            deliver(sockets[1], '{Hello("B", "c3")}'); runTimers(); report();
            out(' said=' + sent.some(m => m.startsWith('diag.page|the host is another build')));
            """), Is.EqualTo("hellos=c1 reloads=1 sockets=2 said=true"),
            "no Hello read after it, no link made again, and the host's log told why");
    }

    [Test]
    public void A_host_with_no_build_after_one_with_a_build_reloads_the_page()
    {
        Assert.That(Run($"""
            open(sockets[0]); deliver(sockets[0], '{Hello("A")}');
            drop(sockets[0]); open(sockets[1]); deliver(sockets[1], '{OldHostHello()}'); report();
            """), Is.EqualTo("hellos=c1 reloads=1 sockets=2"), "a host put back to a build from before the build was sent");
    }

    private static string Hello(string build, string id = "c1") =>
        Convert.ToBase64String(WireCodec.EncodeHello(id, SwitchedFeature.WebCards, build));

    // The Hello of a host from before the build was sent: the client's id and the features only.
    private static string OldHostHello()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)7);
        var id = Encoding.UTF8.GetBytes("c1");
        w.Write(id.Length);
        w.Write(id);
        w.Write((byte)SwitchedFeature.WebCards);
        return Convert.ToBase64String(ms.ToArray());
    }

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var script = new StringBuilder("""
            const reloads = [], sent = [], hellos = [], timers = [], sockets = [];
            const listen = { addEventListener() {} };
            globalThis.window = listen;
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.location = { protocol: 'http:', host: 'host', reload() { reloads.push(1); } };
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = f => { timers.push(f); return 0; };
            class FakeSocket {
              constructor() { this.readyState = 0; sockets.push(this); }
              send(m) { sent.push(m); }
              close() { if (this.readyState === 3) return; this.readyState = 3; this.onclose && this.onclose({ code: 1000, reason: '', wasClean: true }); }
            }
            FakeSocket.CONNECTING = 0; FakeSocket.OPEN = 1;
            globalThis.WebSocket = FakeSocket;

            """);
        script.AppendLine(js);
        script.AppendLine("""
            const out = v => process.stdout.write(String(v));
            const runTimers = () => { while (timers.length) timers.shift()(); };
            const open = s => { s.readyState = 1; s.onopen(); };
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            const drop = s => { s.readyState = 3; s.onclose({ code: 1006, reason: '', wasClean: false }); runTimers(); };
            const report = () => out(`hellos=${hellos.join(',')} reloads=${reloads.length} sockets=${sockets.length}`);
            window.RemoteTransport.create({ onHello: id => hellos.push(id) }).start();
            """);
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-hostbuild-" + Guid.NewGuid().ToString("N") + ".js");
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
