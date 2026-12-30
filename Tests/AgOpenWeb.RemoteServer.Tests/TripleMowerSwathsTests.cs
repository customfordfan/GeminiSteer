// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// A triple mower lays three swaths, one behind each of its mowers, which another implement gathers later (fork only;
/// Renato, 20 Dec 2026): the mown texture had one swath down the middle of the pass whatever the mower. The page's own
/// functions (<c>js/map-draw.js</c>, <c>js/work-textures.js</c>) are run in node, as the CI runner checks the client
/// scripts with it.
/// </summary>
[TestFixture]
public class TripleMowerSwathsTests
{
    [Test]
    public void The_triple_mower_lays_a_swath_behind_each_of_its_three_mowers()
    {
        var r = Run("""
            const W = 9, units = [];
            iMowerUnit = (c, x0, x1) => units.push((x0 + x1) / 2);
            tripleMowerPictureSk(canvas, { totalWidth: W, workingPointFromHitch: 0.9 }, { threePointHitchLength: -1.2, wheelbase: 2.7 });
            const middles = units.map(m => +((m + W / 2) / W).toFixed(4)).sort((a, b) => a - b);
            const swath = x => WORK_TEXTURES.mown.rgb(x, 1.3, W, 4, 0.01, { swaths: TRIPLE_MOWER_SWATHS })[0] < 140;
            const across = [];
            for (let i = 0; i <= 90; i++) across.push(swath(i * W / 90) ? 'S' : '.');
            out(JSON.stringify({ middles, swaths: TRIPLE_MOWER_SWATHS.map(f => +f.toFixed(4)), across: across.join('') }));
            """);
        var m = Regex.Match(r, "\"middles\":\\[([^\\]]*)\\],\"swaths\":\\[([^\\]]*)\\],\"across\":\"([S.]+)\"");
        Assert.That(m.Success, Is.True, r);
        var across = m.Groups[3].Value;
        Assert.Multiple(() =>
        {
            Assert.That(m.Groups[1].Value, Is.EqualTo(m.Groups[2].Value), "a swath behind the middle of each mower as drawn");
            Assert.That(Regex.Matches(across, "S+").Count, Is.EqualTo(3), "three swaths across the pass: " + across);
            Assert.That(across[0] == '.' && across[^1] == '.', Is.True, "stubble at the pass's edges: " + across);
        });
    }

    [Test]
    public void The_triple_mowers_front_one_is_drawn_as_the_front_mower_is()
    {
        // Renato, 20 Dec 2026: the pictures beside each other. The triple's front mower had no frame from the linkage to
        // its cover and no drive, and looked as if it floated ahead of the tractor where the front mower did not. Both
        // are one drawing now: what the triple draws ahead of the rear axle is what the front mower of its width draws
        // with its cutter bar as far ahead of the same linkage.
        var r = Run("""
            let calls = [];
            // each call with its numbers and where it is along the tractor (its first y: + behind the rear axle)
            const rec = (kind, y) => (c, ...a) => calls.push({ y: a[y], k: kind + ' ' + a.filter(v => typeof v === 'number').map(v => v.toFixed(3)).join(',') });
            iBar = rec('bar', 1); iRRect = rec('rrect', 1); iMowerUnit = rec('mower', 2);
            const W = 9, veh = { threePointHitchLength: -1.2, wheelbase: 2.5, frontHitchLength: 3.4 };
            tripleMowerPictureSk(canvas, { totalWidth: W, workingPointFromHitch: 0.9 }, veh);
            const triple = calls.filter(c => c.y < 0).map(c => c.k);
            calls = [];
            frontMowerPictureSk(canvas, { totalWidth: W * TRIPLE_MOWER_FRONT, workingPointFromHitch: TRIPLE_MOWER_FRONT_AHEAD }, veh);
            out(JSON.stringify({ triple, front: calls.map(c => c.k) }));
            """);
        var m = Regex.Match(r, "\"triple\":\\[(.*)\\],\"front\":\\[(.*)\\]");
        Assert.That(m.Success, Is.True, r);
        Assert.Multiple(() =>
        {
            Assert.That(m.Groups[1].Value, Is.EqualTo(m.Groups[2].Value));
            Assert.That(m.Groups[2].Value, Does.Contain("rrect"), "the drive");
            Assert.That(Regex.Matches(m.Groups[2].Value, "bar ").Count, Is.EqualTo(5), "the linkage's two arms and the frame's three bars");
        });
    }

    [Test]
    public void A_mower_with_one_swath_still_lays_it_down_the_middle()
    {
        var r = Run("""
            const W = 3, across = [];
            for (let i = 0; i <= 30; i++) across.push(WORK_TEXTURES.mown.rgb(i * W / 30, 1.3, W, 4, 0.01, {})[0] < 140 ? 'S' : '.');
            out(across.join(''));
            """);
        Assert.Multiple(() =>
        {
            Assert.That(Regex.Matches(r, "S+").Count, Is.EqualTo(1), r);
            Assert.That(r[15], Is.EqualTo('S'), "the swath in the middle: " + r);
        });
    }

    [Test]
    public void The_triple_mower_s_row_gives_the_painted_area_its_swaths()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js"));
        var layers = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-layers.js"));
        Assert.Multiple(() =>
        {
            Assert.That(js, Does.Contain("work: 'mown', draw: tripleMowerPictureSk, swaths: TRIPLE_MOWER_SWATHS,"));
            Assert.That(layers, Does.Contain("swaths: pic.swaths || null"), "coverageWork hands the row's swaths to the tile");
        });
    }

    private static string Run(string body)
    {
        var draw = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js"));
        var script = new StringBuilder();
        script.AppendLine("const tr = s => s;");
        script.AppendLine(File.ReadAllText(Path.Combine(WwwRoot(), "js", "work-textures.js")));
        script.AppendLine("const canvas = { restore() {}, translate() {} }, noop = () => {};");
        script.AppendLine("const renderPose = () => ({}), implSectionsMiddle = () => 0, ip = noop, implTractorFrame = noop;");
        script.AppendLine("const iLowerLinks = noop, iHeadstock = noop, IC = {};");
        script.AppendLine("let iMowerUnit = noop, iBar = noop, iRRect = noop;");
        foreach (var name in new[] { "TRIPLE_MOWER_REAR", "TRIPLE_MOWER_FRONT_AHEAD", "TRIPLE_MOWER_SWATHS", "iFrontMower",
                                     "frontMowerPictureSk", "tripleMowerPictureSk" })
            script.AppendLine(Definition(draw, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-triple-mower-" + Guid.NewGuid().ToString("N") + ".js");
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

    // A top-level `function name(...) { ... }` or one-line `const name = ...;` of the page, as written.
    private static string Definition(string js, string name)
    {
        var c = Regex.Match(js, @"^const " + Regex.Escape(name) + @" = [^\n]*;", RegexOptions.Multiline);
        if (c.Success) return c.Value;
        var f = Regex.Match(js, @"^function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"map-draw.js has no {name}");
        int i = js.IndexOf('{', f.Index), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[f.Index..(i + 1)];
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
