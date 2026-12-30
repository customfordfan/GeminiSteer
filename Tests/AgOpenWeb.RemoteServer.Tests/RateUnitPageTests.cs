// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The field card's Rate and Pace and the Stats page's Rate (<c>fmtRate</c> in js/overlays.js) write an hour as "h", the
/// SI symbol: "ha/h" and "ac/h", not "ha/hr" (a tester asked, 12 Dec 2026; fork only). Run under node with the page's
/// <c>fmtUnit</c> stood in for.
/// </summary>
[TestFixture]
public class RateUnitPageTests
{
    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }

    private static string Rates(bool imperial)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        int start = js.IndexOf("function fmtRate", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "fmtRate is in js/overlays.js");
        int end = js.IndexOf('\n', start);
        var main = $$"""
            const IMPERIAL = {{(imperial ? "true" : "false")}};
            function fmtUnit(v, u, dec) { return IMPERIAL && u === 'ha' ? (v * 2.47105).toFixed(dec) + ' ac' : v.toFixed(dec) + ' ' + u; }
            {{js[start..end]}}
            process.stdout.write(fmtRate(3.2) + '|' + fmtRate(null));
            """;
        var file = Path.Combine(Path.GetTempPath(), $"rate-unit-{Guid.NewGuid():N}.js");
        File.WriteAllText(file, main);
        try
        {
            var psi = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
            psi.ArgumentList.Add(file);
            Process p;
            try { p = Process.Start(psi)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            string output = p.StandardOutput.ReadToEnd(), error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.That(p.ExitCode, Is.Zero, error);
            return output;
        }
        finally { File.Delete(file); }
    }

    [Test]
    public void A_rate_is_written_per_h()
    {
        Assert.That(Rates(imperial: false), Is.EqualTo("3.2 ha/h|—"));
        Assert.That(Rates(imperial: true), Is.EqualTo("7.9 ac/h|—"));
    }
}
