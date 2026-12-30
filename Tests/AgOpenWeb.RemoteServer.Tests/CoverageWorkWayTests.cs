// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The way each pass was driven, as the page keeps it for the painted area's texture and the side a plough or a mower
/// works (fork only; Sourcery on fork #579 and #580): not taken in reverse, let go with another field, line or pass
/// width, and the pass changes only by the way driven on its line. The page's own functions
/// (<c>js/map-layers.js</c>, <c>js/map-draw.js</c>) are run in node, as the CI runner checks the client scripts with it.
/// </summary>
[TestFixture]
public class CoverageWorkWayTests
{
    // A line north from the origin, 6 m passes; the tool's pass at e 0 (pass 0) or e 6 (one pass right of the line).
    private const string Setup = """
        config = { tool: { totalWidth: 6, overlap: 0, offset: 0 } };
        const pass0 = [{ e: 0, n: 0 }, { e: 0, n: 100 }], pass1 = [{ e: 6, n: 0 }, { e: 6, n: 100 }];
        const field = (name, toolPass) => ({ fieldName: name, toolPass, tracks: [{ name: 'AB', points: [{ e: 0, n: 0 }] }] });
        const drive = (heading, speed, op) => ({ activeTrackName: 'AB', tool: { heading }, pose: { speed }, op: op || {} });
        """;

    [Test]
    public void Backing_up_on_another_pass_leaves_the_way_as_it_was()
    {
        var r = Run(Setup + """
            scene = field('A', pass0); tick = drive(0, 2);
            const forward = coverageWayFlip(coverageWorkFrame(), 'rolled');
            scene = field('A', pass1); tick = drive(0, -1, { reverse: true });   // facing north, going south
            out(forward + ',' + coverageWayFlip(coverageWorkFrame(), 'rolled'));
            """);
        Assert.That(r, Is.EqualTo("0,0"), "taken in reverse, the next pass's parity would give 1");
    }

    [Test]
    public void Another_field_lets_the_way_go()
    {
        var r = Run(Setup + """
            scene = field('A', pass1); tick = drive(0, 2);
            const before = coverageWayFlip(coverageWorkFrame(), 'rolled');
            scene = field('B', [{ e: 6, n: 0 }, { e: 6, n: 100 }]); tick = drive(0, 0);   // standing
            out(before + ',' + coverageWayFlip(coverageWorkFrame(), 'rolled'));
            """);
        Assert.That(r, Is.EqualTo("1,0"));
    }

    [Test]
    public void Another_pass_width_makes_the_frame_again()
    {
        var r = Run(Setup + """
            scene = field('A', pass1); tick = drive(0, 2);
            const before = coverageWorkFrame().passes;
            config.tool.overlap = 3;                                                     // passes 3 m apart
            out(before + ',' + coverageWorkFrame().passes);
            """);
        Assert.That(r, Is.EqualTo("-1,-2"));
    }

    [Test]
    public void A_pass_counts_by_the_way_driven_on_its_line_only()
    {
        var r = Run("""
            config = { tool: { totalWidth: 6 } };
            scene = { fieldName: 'A', trackList: [{ active: true, index: 0 }] };
            const go = (label, e, n, speed, xte, line) => {
              tick = { activeTrackName: line || 'AB', lineLabel: label, guidanceActive: true, crossTrackError: xte || 0,
                pose: { e, n, speed }, op: { executing: false, turnLeft: false } };
              return implWorkLeft();
            };
            for (let n = 0; n <= 12; n++) go('↑1R', 0, n, 2);
            const seen = [];
            go('↓2R', 3, 20, 2, 2); go('↓2R', 3, 25, 2); go('↓2R', 3, 28, 2);
            seen.push(go('↓2R', 3, 31, 2));              // 6 m on the line (11 m with the way from off it)
            for (let i = 0; i < 60; i++) go('↓2R', 3, 31 + i % 2 * 0.4, 0);
            seen.push(go('↓2R', 3, 31, 2));              // standing: the noise not counted
            go('↓2R', 3, 34, 2);
            seen.push(go('↓2R', 3, 37, 2));              // 12 m on the line
            for (let n = 0; n <= 12; n++) go('↑1R', 0, n, 2, 0, 'CD');   // another line: from the arrow again
            go('↓2R', 3, 20, 2, 0, 'CD'); go('↓2R', 3, 23, 2, 0, 'CD'); go('↓2R', 3, 26, 2, 0, 'CD');
            go('↓2R', 3, 31, 0, 0, 'CD');                // standing, the place 5 m out
            go('↓2R', 3, 29, 2, 0, 'CD');
            seen.push(go('↓2R', 3, 32, 2, 0, 'CD'));     // 9 m on the line (14 m with the way to and from that place)
            out(seen.join(','));
            """);
        Assert.That(r, Is.EqualTo("false,false,true,false"));
    }

    private static readonly (string File, string[] Names)[] Parts =
    [
        ("map-layers.js", ["coverageWorkFrame", "coverageWorkShift", "covShift", "coverageWayFlip", "covWay"]),
        ("map-draw.js", ["implSide", "implWorkLeft"]),
    ];

    private static string Run(string body)
    {
        var script = new StringBuilder();
        script.AppendLine("let scene, tick, config, covWorkFrame = null, _covWorkPass = null, _covWorkTrack, _covWorkPw = null, _covWorkKey = null;");
        script.AppendLine("const toolWidthM = () => config.tool.totalWidth;");
        script.AppendLine("function implSectionsMiddle(tl) { return tl.offset || 0; }");
        foreach (var (file, names) in Parts)
        {
            var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", file));
            foreach (var name in names) script.AppendLine(Definition(js, name, file));
        }
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-work-way-" + Guid.NewGuid().ToString("N") + ".js");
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
    private static string Definition(string js, string name, string file)
    {
        var c = Regex.Match(js, @"^const " + Regex.Escape(name) + @" = [^\n]*;$", RegexOptions.Multiline);
        if (c.Success) return c.Value;
        var f = Regex.Match(js, @"^function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"{file} has no {name}");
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
