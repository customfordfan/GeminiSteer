// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.RemoteServer;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>The box over the map while the implement's receiver can't be used (<c>ImplementReceiverHold</c>): what is wrong
/// is the last of the Status frame, and the page shows it with <i>Use tractor only</i>.</summary>
[TestFixture]
public class ImplementReceiverHoldPageTests
{
    private const string NotFixed = "the implement's receiver is not RTK fixed";

    [Test]
    public void Why_work_is_held_ends_the_Status_frame_and_the_page_reads_it_only_when_it_is_there()
    {
        var status = DistanceToBaseTests.PlainStatus();
        byte[] free = WireCodec.EncodeStatus(status), held = WireCodec.EncodeStatus(status with { ReceiverHold = NotFixed });
        Assert.Multiple(() =>
        {
            Assert.That(held[..(free.Length - 4)], Is.EqualTo(free[..^4]), "every byte before it as before");
            Assert.That(DistanceToBaseTests.RunTransport(held, "s.receiverHold"), Is.EqualTo(NotFixed));
            Assert.That(DistanceToBaseTests.RunTransport(free, "'[' + s.receiverHold + ']'"), Is.EqualTo("[]"));
            Assert.That(DistanceToBaseTests.RunTransport(free[..^4], "'[' + s.receiverHold + ']'"), Is.EqualTo("[]"), "a host from before it");
        });
    }

    // the Status frame's fields the box goes by; whether this screen is in control
    [TestCase("{ receiverHold: \"the implement's receiver is not RTK fixed\", fieldData: {} }", true, "shown|The implement receiver has no RTK fix.|sent implGps.tractorOnly")]
    [TestCase("{ receiverHold: 'no position from it', fieldData: {} }", true, "shown|No signal from the implement receiver.|sent implGps.tractorOnly")]
    [TestCase("{ receiverHold: 'anything else', fieldData: {} }", true, "shown|The position of the implement receiver can't be used.|sent implGps.tractorOnly")]
    [TestCase("{ receiverHold: 'no position from it', fieldData: {} }", false, "shown|No signal from the implement receiver.|nothing sent")]
    [TestCase("{ receiverHold: 'no position from it', fieldData: null }", true, "hidden|No signal from the implement receiver.|sent implGps.tractorOnly")]
    [TestCase("{ receiverHold: 'no position from it', fieldData: {}, gpsLost: true }", true, "hidden|No signal from the implement receiver.|sent implGps.tractorOnly")]
    [TestCase("{ receiverHold: '', fieldData: {} }", true, "hidden||sent implGps.tractorOnly")]
    public void The_box_says_what_is_wrong_and_offers_the_tractor_only(string status, bool inControl, string expected)
    {
        var alerts = File.ReadAllText(Path.Combine(WwwRoot(), "js", "alerts.js"));
        var script = new StringBuilder("""
            const els = {};
            const document = { getElementById: id => els[id] ??= { textContent: '', on: false, classList: { toggle(c, v) { els[id].on = v; } },
              addEventListener(e, f) { this.click = f; } } };
            const tr = s => s;
            let sent = 'nothing sent';
            const transport = { send: c => { sent = 'sent ' + c; } };

            """);
        script.AppendLine($"const iHoldControl = {(inControl ? "true" : "false")};");
        foreach (var name in new[] { "syncGpsLost", "implHoldWhy", "syncReceiverHold" })
            script.AppendLine(Regex.Match(alerts, $@"function {name}\(.*?\n\}}", RegexOptions.Singleline).Value);
        script.AppendLine(Regex.Match(alerts, @"document\.getElementById\('implhold-tractor'\)\.addEventListener.*?\n\}\);", RegexOptions.Singleline).Value);
        script.AppendLine($"syncGpsLost({status}); els['implhold-tractor'].click();");
        script.AppendLine("process.stdout.write((els.implhold.on ? 'shown' : 'hidden') + '|' + (els['implhold-why'] || { textContent: '' }).textContent + '|' + sent);");
        Assert.That(Node(script.ToString()), Is.EqualTo(expected));
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-implhold-" + Guid.NewGuid().ToString("N") + ".js");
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
