// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// A SureTrack row or pass has no A and B (fork only): the active line's markers (<c>activeAbPoints</c> in
/// <c>js/map-draw.js</c>) are an AB line's and a curve's, and a row being recorded has no named ends. The page's own
/// functions are run in node.
/// </summary>
[TestFixture]
public class SureTrackNoAbLettersTests
{
    private const string Points = "points: [{e:0,n:0},{e:0,n:100},{e:5,n:200}]";

    [Test]
    public void A_row_or_a_pass_made_from_rows_has_no_A_and_B()
    {
        Assert.That((int)Models.Track.TrackType.Row, Is.EqualTo(512), "the page's TRACK_TYPE_ROW");
        Assert.That(Run("scene = { tracks: [{ type: 512, " + Points + " }] }; out(activeAbPoints());"), Is.EqualTo("null"));
    }

    [TestCase(Models.Track.TrackType.ABLine)]
    [TestCase(Models.Track.TrackType.Curve)]
    public void A_line_and_a_curve_keep_theirs(Models.Track.TrackType type)
    {
        Assert.That(Run("scene = { tracks: [{ type: " + (int)type + ", " + Points + " }] }; out(activeAbPoints().map(p => p.n));"),
            Is.EqualTo("[0,200]"));
    }

    [TestCase("row", "Record", "Stop")]
    [TestCase("pivot", "Start", "Finish")]
    [TestCase("curve", "Set Point A", "Set Point B")]
    public void The_button_names_no_end_of_a_row(string mode, string first, string second)
    {
        Assert.That(Run("recMode = '" + mode + "'; out([recButtonText(false), recButtonText(true)]);"),
            Is.EqualTo($"[\"{first}\",\"{second}\"]"));
    }

    [TestCase("row", 0)]
    [TestCase("curve", 2)]
    public void A_row_being_recorded_has_no_end_dots(string mode, int dots)
    {
        Assert.That(Run("abFlow = 'recordCurve'; recMode = '" + mode + "'; abSetPoint(); abSetPoint(); out([sent.length, drawPts.length]);"),
            Is.EqualTo($"[2,{dots}]"));
    }

    [TestCase(512, "\"none\"")]
    [TestCase(2, "\"block\"")]
    public void A_SureTrack_line_has_no_pass_number_under_the_light_bar(int type, string shown)
    {
        Assert.That(Run("scene = { tracks: [{ type: " + type + " }] }; updatePassHud(); out(passHud.style.display);"),
            Is.EqualTo(shown));
    }

    [TestCase(512, 0)]
    [TestCase(2, 1)]
    public void A_SureTrack_line_has_no_goal_dot_on_it(int type, int asked)
    {
        Assert.That(Run("scene = { tracks: [{ type: " + type + " }] }; drawGoalSk(null); out(goalsAsked);"),
            Is.EqualTo(asked.ToString()));
    }

    private static string Run(string body)
    {
        var map = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-draw.js")).Replace("\r\n", "\n");
        var tracks = File.ReadAllText(Path.Combine(WwwRoot(), "js", "tracks.js")).Replace("\r\n", "\n");
        var script = new StringBuilder("let scene = null, drawPts = [], abFlow = null, recMode = 'curve';\n");
        script.AppendLine(Regex.Match(map, @"^const TRACK_TYPE_ROW = \d+;", RegexOptions.Multiline).Value);
        script.AppendLine(Definition(map, "sureTrackLine"));
        script.AppendLine(Definition(map, "activeAbPoints"));
        var overlays = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js")).Replace("\r\n", "\n");
        script.AppendLine("let goalsAsked = 0; const renderGoal = () => { goalsAsked++; return null; };");
        script.AppendLine(Definition(map, "drawGoalSk"));
        script.AppendLine("const tick = { guidanceActive: true, op: {}, lineLabel: '1R' }, passHud = { style: {} }, passHudLbl = {}, passHudTram = { hidden: true };");
        script.AppendLine("const isMetric = () => true, unitLabel = u => u;");
        script.AppendLine(Definition(overlays, "updatePassHud"));
        script.AppendLine("const sent = [], transport = { send: c => sent.push(c) }, tr = t => t, document = { getElementById: () => ({}) };");
        script.AppendLine("const recPose = () => ({ e: 1, n: 2 }), poseEdgePt = recPose, setAbHint = () => {}, setTimeout = () => {};");
        script.AppendLine("let driveStep = 0, _lastCurveMark = null, recImpl = false;");
        script.AppendLine(Definition(tracks, "recButtonText"));
        script.AppendLine(Definition(tracks, "abSetPoint"));
        script.AppendLine("const out = v => process.stdout.write(JSON.stringify(v));");
        script.AppendLine(body);
        var file = Path.Combine(Path.GetTempPath(), "aow-suretrack-ab-" + Guid.NewGuid().ToString("N") + ".js");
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
        Assert.That(f.Success, Is.True, $"the page has no {name}");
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
