// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Two fingers on the map: pinching zooms and twisting turns it (<c>js/map-input.js</c>; fork only).
/// Touch screens had one-finger pan and the buttons only; a two-finger move was swallowed so the
/// page itself would not zoom, and did nothing for the map. The page's own script is run in node
/// (the CI runner has it) with a pretend page and fingers (<c>Fixtures/pinch-harness.js</c>): spreading
/// zooms in by the ratio of the distances, a small wobble does not turn the map or drop follow mode,
/// a twist turns it the way the fingers turn, a mouse never pinches, and a two-finger gesture is no pan.
/// </summary>
[TestFixture]
public class MapPinchZoomPageTests
{
    [Test]
    public void Pinch_zooms_and_twist_turns_the_map_and_a_single_finger_still_pans()
    {
        var harness = Path.Combine(AppContext.BaseDirectory, "Fixtures", "pinch-harness.js");
        var page = Path.Combine(WwwRoot(), "js", "map-input.js");
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        start.ArgumentList.Add(harness);
        start.ArgumentList.Add(page);
        Process p;
        try { p = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
        var lines = stdout.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Is.Not.Empty, stderr);
        Assert.Multiple(() =>
        {
            foreach (var line in lines) Assert.That(line, Does.StartWith("PASS"), line);
        });
        Assert.That(p.ExitCode, Is.Zero, stderr);
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
