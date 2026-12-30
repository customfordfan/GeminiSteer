// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// An extra guideline that never enters the field is not drawn (<c>entersField</c> in
/// <c>js/map-draw.js</c>; fork only): round a boundary curve the passes outside the fence are rings
/// outside the field. A curve's points were looked at (up to 256), so a pass crossing a narrow part
/// of the field between two of them was left out (Sourcery on fork #206); its pieces are now tested
/// against the boundary's edges too. The page's own functions are run in node (the CI runner has it,
/// as it checks the client scripts parse with it).
/// </summary>
[TestFixture]
public class GuidelinesInFieldTests
{
    // An L: a block 100 m square and a strip 4 m wide running 200 m east from it.
    private const string Field =
        "[{e:0,n:0},{e:100,n:0},{e:100,n:48},{e:300,n:48},{e:300,n:52},{e:100,n:52},{e:100,n:100},{e:0,n:100}]";

    [Test]
    public void A_pass_across_a_narrow_part_of_the_field_between_its_points_enters_the_field()
    {
        // North-south at e 200, a point every 50 m (n -475, -425 ... 525): none in the strip.
        var r = Run("const gl = []; for (let n = -475; n <= 525; n += 50) gl.push({ e: 200, n }); out(entersField(gl, field));");
        Assert.That(r, Is.EqualTo("true"));
    }

    [Test]
    public void A_pass_beside_the_strip_or_round_the_field_does_not()
    {
        Assert.Multiple(() =>
        {
            // Inside the field's box, in the corner the L leaves out, never touching the strip.
            Assert.That(Run("const gl = []; for (let n = 60; n <= 95; n += 5) gl.push({ e: 200, n }); out(entersField(gl, field));"),
                Is.EqualTo("false"), "in the box, outside the field");
            // A ring 10 m outside the block and the strip.
            Assert.That(Run("out(entersField([{e:-10,n:-10},{e:310,n:-10},{e:310,n:110},{e:-10,n:110},{e:-10,n:-10}], field));"),
                Is.EqualTo("false"), "round the field");
        });
    }

    [Test]
    public void A_pass_with_a_point_in_the_field_enters_it()
    {
        Assert.That(Run("out(entersField([{e:50,n:-20},{e:50,n:50},{e:50,n:120}], field));"), Is.EqualTo("true"));
    }

    private static readonly string[] Parts =
        ["_entersField", "entersField", "insideRing", "_ringGrid", "ringGrid", "forCells", "crossesRing", "piecesCross"];

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js"));
        var script = new StringBuilder();
        foreach (var name in Parts) script.AppendLine(Definition(js, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine("const field = " + Field + ";");
        script.AppendLine(body);
        var file = Path.Combine(Path.GetTempPath(), "aow-guidelines-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(file, script.ToString());
        try
        {
            var start = new ProcessStartInfo("node", file) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
            Assert.That(p.ExitCode, Is.Zero, stderr);
            return stdout.Result;
        }
        finally { File.Delete(file); }
    }

    // A top-level `function name(...) { ... }` or `const name = ...;` of the page, as written.
    private static string Definition(string js, string name)
    {
        var c = Regex.Match(js, @"^const " + Regex.Escape(name) + @" = [^\n]*;$", RegexOptions.Multiline);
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
