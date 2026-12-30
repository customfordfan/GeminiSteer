// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The implement drawn where its own GPS puts it (fork only): with the implement's GPS heard, RTK fixed and paired with
/// the tractor, the picture is drawn at the real working centre and heading (<c>renderToolShown</c> in
/// <c>js/overlays.js</c>), easing in and out over 0.4 s; with no usable fix it is the model's, as before. The receiver is
/// drawn as the tractor's antennas are, with no line over the implement (<c>implementGpsSk</c> in
/// <c>js/map-layers.js</c>). The page's own functions are run in node, as the CI runner checks the client scripts with it.
/// </summary>
[TestFixture]
public class ImplementShownOnMapTests
{
    [Test]
    public void With_a_good_fix_the_picture_is_drawn_at_the_real_place_and_heading()
    {
        var r = Run("""
            tool = { e: 100, n: 200, heading: 0 };
            tick = { implementPose: { ready: 1, age: 0.1, across: 0.3, along: -0.5, headingDiff: 2 } };
            now = 1000; renderToolShown();            // the first look starts the clock
            now = 2000; const s = renderToolShown();  // a second later: eased in whole
            out(`${s.e.toFixed(3)} ${s.n.toFixed(3)} ${(s.heading * 180 / Math.PI).toFixed(2)}`);
            """);
        Assert.That(r, Is.EqualTo("100.300 199.500 2.00"));
    }

    [Test]
    public void The_real_place_is_measured_in_the_models_frame_whatever_way_it_heads()
    {
        // heading 90 degrees (east): right of it is south, ahead of it east
        var r = Run("""
            tool = { e: 100, n: 200, heading: Math.PI / 2 };
            tick = { implementPose: { ready: 1, age: 0, across: 0.3, along: -0.5, headingDiff: 0 } };
            now = 1000; renderToolShown(); now = 2000;
            const s = renderToolShown();
            out(`${s.e.toFixed(3)} ${s.n.toFixed(3)}`);
            """);
        Assert.That(r, Is.EqualTo("99.500 199.700"));
    }

    [Test]
    public void It_eases_in_and_out_instead_of_jumping()
    {
        var r = Run("""
            tool = { e: 10, n: 10, heading: 0 };
            tick = { implementPose: { ready: 1, age: 0, across: 1, along: 0, headingDiff: 0 } };
            const seen = [];
            for (const t of [1000, 1100, 1200, 1500]) { now = t; seen.push(renderToolShown().e.toFixed(2)); }
            tick = { implementPose: { ready: 0, age: 0, across: 1, along: 0, headingDiff: 0 } };  // the fix is lost
            for (const t of [1600, 1700, 2000]) { now = t; seen.push(renderToolShown().e.toFixed(2)); }
            out(seen.join(' '));
            """);
        Assert.That(r, Is.EqualTo("10.00 10.25 10.50 11.00 10.75 10.50 10.00"));
    }

    [TestCase("null")]
    [TestCase("{ ready: 0, age: 0, across: 1, along: 1, headingDiff: 5 }")]   // not RTK fixed or not paired
    [TestCase("{ ready: 1, age: 2.5, across: 1, along: 1, headingDiff: 5 }")] // 2 s old
    [TestCase("{ ready: 1, age: 0, across: NaN, along: 1, headingDiff: 5 }")]
    public void With_no_usable_fix_it_is_the_models_place(string pose)
    {
        var r = Run($$"""
            tool = { e: 100, n: 200, heading: 0.1 };
            tick = { implementPose: {{pose}} };
            now = 1000; renderToolShown(); now = 5000;
            const s = renderToolShown();
            out(`${s.e} ${s.n} ${s.heading}`);
            """);
        Assert.That(r, Is.EqualTo("100 200 0.1"));
    }

    [Test]
    public void The_receiver_is_an_antenna_like_the_tractors_with_no_lines_over_the_implement()
    {
        var r = Run("""
            tool = { e: 100, n: 200, heading: 0 };
            tick = { implementPose: { ready: 1, age: 0, across: 0.3, along: -0.5, headingDiff: 2, antAcross: 1, antAlong: -2 } };
            implementGpsSk(canvas);
            out(`lines ${calls.filter(c => c === 'drawLine' || c === 'stroke').length}, rrects ${calls.filter(c => c === 'drawRRect').length}, ` +
                `at ${frame.e.toFixed(2)} ${frame.n.toFixed(2)} ${(frame.heading * 180 / Math.PI).toFixed(1)}`);
            """);
        Assert.That(r, Is.EqualTo("lines 0, rrects 5, at 101.00 198.00 2.0"));
    }

    [Test]
    public void A_fix_not_RTK_fixed_is_drawn_faint_and_one_gone_stale_not_at_all()
    {
        var r = Run("""
            tool = { e: 100, n: 200, heading: 0 };
            tick = { implementPose: { ready: 0, age: 0, across: 0, along: 0, headingDiff: 0, antAcross: 0, antAlong: 0 } };
            implementGpsSk(canvas);
            const faint = calls.includes('saveLayer') ? 'faint' : 'strong';
            calls.length = 0;
            tick.implementPose.age = 3; implementGpsSk(canvas);
            out(`${faint} ${calls.length}`);
            """);
        Assert.That(r, Is.EqualTo("faint 0"));
    }

    private const string Setup = """
        let tool = null, tick = null, now = 0, mapDrawings = true, frame = null;
        const performance = { now: () => now };
        const renderTool = () => tool && { ...tool };
        const FX = { MAP_DRAWINGS: 1 };
        const extraOn = () => mapDrawings;
        const pw = () => 10;
        const w2s = () => [0, 0];
        const ckColor = c => c;
        const calls = [];
        const SKP = {};
        const CK = { Paint: class { setAntiAlias() {} setColor() {} setAlphaf() {} setStyle() {} setStrokeWidth() {} },
          PaintStyle: {}, RRectXY: (r, a, b) => r, LTRBRect: (...a) => a };
        const canvas = { drawRRect() { calls.push('drawRRect'); }, drawCircle() { calls.push('drawCircle'); },
          drawLine() { calls.push('drawLine'); }, drawPath() { calls.push('stroke'); },
          saveLayer() { calls.push('saveLayer'); }, restore() { calls.push('restore'); } };
        function strokePtsSk() { calls.push('stroke'); }
        function beginVehicleFrame(c, p) { frame = p; }
        """;

    private static readonly (string File, string Name)[] Names =
    [
        ("overlays.js", "IMPL_SHOWN_EASE_S"), ("overlays.js", "implShownBlend"), ("overlays.js", "implShownStep"),
        ("overlays.js", "implRealPose"), ("overlays.js", "renderToolShown"),
        ("map-draw.js", "GPS_ANTENNA"), ("map-draw.js", "gpsAntennaPaints"), ("map-draw.js", "gpsAntennaAt"),
        ("map-layers.js", "implementGpsSk"),
    ];

    private static string Run(string body)
    {
        var script = new StringBuilder(Setup);
        foreach (var (file, name) in Names)
            script.AppendLine(Definition(File.ReadAllText(Path.Combine(WwwRoot(), "js", file)), file, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-impl-shown-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script.ToString());
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(path);
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            using (p)
            {
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(30_000))
                {
                    p.Kill(entireProcessTree: true);
                    Assert.Fail("node did not finish in 30 s");
                }
                p.WaitForExit();
                Assert.That(p.ExitCode, Is.Zero, stderr.Result);
                return stdout.Result;
            }
        }
        finally { File.Delete(path); }
    }

    // A top-level `function name(...) { ... }`, or `const` / `let` declaration naming it first, as written: a function to
    // the brace that closes its body, a declaration to its first `;` outside brackets (it may run over several lines).
    private static string Definition(string js, string file, string name)
    {
        var m = Regex.Match(js, @"^(?:function " + Regex.Escape(name) + @"\(|(?:const|let) " + Regex.Escape(name) + @"\b)",
            RegexOptions.Multiline);
        Assert.That(m.Success, Is.True, $"{file} has no {name}");
        int i = m.Index, depth = 0;
        if (m.Value.StartsWith("function"))
        {
            for (i = js.IndexOf('{', m.Index); i < js.Length; i++)
            {
                if (js[i] == '{') depth++;
                else if (js[i] == '}' && --depth == 0) break;
            }
        }
        else
        {
            for (; i < js.Length; i++)
            {
                if ("({[".Contains(js[i])) depth++;
                else if (")}]".Contains(js[i])) depth--;
                else if (js[i] == ';' && depth == 0) break;
            }
        }
        return js[m.Index..(i + 1)];
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
