// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The boundary menu's round obstacles (fork only; Sourcery on fork #60): a Move armed for a circle, or a diameter
/// being typed for one, stays with that circle. An obstacle deleted shifts the rows after it, and the row's number
/// then names another obstacle: the Move ends instead of moving that one, and the diameter typed goes to the circle
/// it was typed for or to none. The page's own functions (<c>js/hud-tools.js</c>) are run in node, the page's
/// elements stood in for.
/// </summary>
[TestFixture]
public class ObstacleCirclePageTests
{
    // Inner 1 a drawn obstacle, Inner 2, 3 and 4 circles (6, 8 and 9 m), Inner 3 selected; row 0 is the outer
    // boundary. rows(selected, diameters of the obstacles...), 0 for a drawn one.
    private const string ThreeObstacles = """
        const rows = (sel, ...inner) => ({ selectedIndex: sel, items: [{ index: 0, isInner: false, circleD: 0 }]
          .concat(inner.map((d, k) => ({ index: k + 1, isInner: true, circleD: d, boundaryType: 'Inner ' + (k + 1) }))) });
        boundary = rows(3, 0, 6, 8, 9);
        """;

    [Test]
    public void A_Move_ends_when_an_obstacle_before_its_circle_is_deleted()
    {
        var r = Run(ThreeObstacles + """
            mapTap = { bmTool: 'move', circle: bmCircleOf(bmSelItem(), boundary) };
            renderCircleBar(); const kept = !!mapTap;
            boundary = rows(3, 6, 8, 9);   // Inner 1 deleted: row 3, still selected, is now the 9 m circle
            renderCircleBar();
            out(kept + ',' + !!mapTap);
            """);
        Assert.That(r, Is.EqualTo("true,false"), "the same list keeps the Move; a row deleted before it ends it");
    }

    [Test]
    public void A_Move_ends_when_another_row_is_selected()
    {
        var r = Run(ThreeObstacles + """
            mapTap = { bmTool: 'move', circle: bmCircleOf(bmSelItem(), boundary) };
            boundary = rows(2, 0, 6, 8, 9);
            renderCircleBar();
            out(!!mapTap);
            """);
        Assert.That(r, Is.EqualTo("false"));
    }

    [Test]
    public void A_diameter_typed_goes_to_the_circle_it_was_typed_for()
    {
        var r = Run(ThreeObstacles + """
            const typed = bmCircleOf(bmSelItem(), boundary);   // the box got the focus on Inner 3
            boundary = rows(2, 0, 6, 8, 9);                     // then Inner 2 was selected
            const forTyped = bmStillTheCircle(typed, boundary, true);
            boundary = rows(2, 6, 8, 9);                        // Inner 1 deleted: row 3 is now the 9 m circle
            out(forTyped.boundaryType + ',' + bmStillTheCircle(typed, boundary, true));
            """);
        Assert.That(r, Is.EqualTo("Inner 3,null"));
    }

    [Test]
    public void The_box_being_typed_in_lets_go_when_another_row_is_selected()
    {
        var r = Run(ThreeObstacles + """
            document.activeElement = bmCircD; bmCircEditing = bmCircleOf(bmSelItem(), boundary);
            renderCircleBar(); const same = bmCircD.blurred;
            boundary = rows(2, 0, 6, 8, 9);
            renderCircleBar();
            const other = bmCircD.blurred;
            bmCircD.blurred = false; document.activeElement = bmCircD; bmCircEditing = null;   // typing for new circles
            boundary = rows(1, 0, 6, 8, 9);                  // a drawn obstacle selected: still new circles
            renderCircleBar(); const drawn = bmCircD.blurred;
            boundary = rows(3, 0, 6, 8, 9);                  // a circle selected
            renderCircleBar();
            out([same, other, drawn, bmCircD.blurred].join(','));
            """);
        Assert.That(r, Is.EqualTo("false,true,false,true"));
    }

    [Test]
    public void The_Move_and_the_diameter_send_what_they_were_armed_or_typed_for()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hud-tools.js"));
        Assert.Multiple(() =>
        {
            Assert.That(js, Does.Contain("const still = bmStillTheCircle(circle, boundary);"), "the Move's tap asks first");
            Assert.That(js, Does.Contain("if (still) transport.send('boundary.circle.move|' + still.index"), "and moves only that circle");
            Assert.That(js, Does.Contain("const it = bmStillTheCircle(editing, boundary, true);"), "the diameter goes where it was typed for");
            Assert.That(js, Does.Contain("bmCircD.addEventListener('focus', () => { bmCircEditing = bmCircleOf(bmSelItem(), boundary); });"));
        });
    }

    private static readonly string[] Names = ["bmSelItem", "bmCircleOf", "bmStillTheCircle", "renderCircleBar"];

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hud-tools.js"));
        var script = new StringBuilder("""
            let boundary = null, mapTap = null, bmCircEditing = null, bmNewD = 6;
            const el = () => ({ classList: { toggle() {} }, textContent: '', disabled: false });
            const bmCircD = { blurred: false, blur() { this.blurred = true; if (document.activeElement === this) document.activeElement = null; bmCircEditing = null; } };
            const document = { activeElement: null, getElementById: el };
            const tr = s => s, writeUnitInput = () => {}, endMapTap = () => { mapTap = null; };

            """);
        foreach (var name in Names) script.AppendLine(Definition(js, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-circles-" + Guid.NewGuid().ToString("N") + ".js");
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

    // A `function name(...) { ... }` of the page, as written.
    private static string Definition(string js, string name)
    {
        var f = Regex.Match(js, @"^function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"hud-tools.js has no {name}");
        int i = js.IndexOf('{', f.Index), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[f.Index..(i + 1)].Trim();
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
