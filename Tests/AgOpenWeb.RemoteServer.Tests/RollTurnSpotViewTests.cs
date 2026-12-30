// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The spot of a roll zero by turning round in a top view (fork only; Renato, 22 Dec 2026: the turn has its bar, the
/// spot where the wheels go back had only two numbers). <c>rollTurnSpotView</c> in <c>js/network.js</c> puts the first
/// way's spot in the driver's own frame (the vehicle pointing up), and <c>drawRollTurnBox</c> draws it with its room in
/// green, a tractor's rear wheel marks at its track and tyre size, the tractor whole (Renato, the same day: longer, with its
/// front wheels) and the words "The marks: 92 cm behind, 30 cm left".
/// Run in node on the page's own markup: the implement's card ('rt-'), the tractor's card ('tt-') and the steer wizard's
/// Roll step ('wz-rt-').
/// </summary>
[TestFixture]
public class RollTurnSpotViewTests
{
    [Test]
    public void The_spot_is_put_in_the_drivers_own_frame_zoomed_so_its_room_shows()
    {
        string shown = Run("""
            const f = n => n.toFixed(2);
            const view = (name, off, across, along, maxAlong, wheels) => {
              const v = rollTurnSpotView(off, across, along, maxAlong, wheels);
              out(name + ': ' + (v ? 'ahead ' + f(v.ahead) + ' right ' + f(v.right) + ' half ' + v.half + ' grid ' + v.grid
                + ' at ' + f(v.x) + ',' + f(v.y) + ' vehicle at ' + f(v.cy) + ' turn ' + f(v.turn) : 'none') + '\n');
            };
            const tractor = { track: 1.8, wheelbase: 2.7, nose: 3.6, w: 0.5, d: 1.6, fw: 0.4, fd: 1.15 };
            view('turned round exactly', 0, 0.3, 0.8, 1, tractor);
            view('pointing right', 10, 0, 1, 1, tractor);
            view('far behind', -12, 0.4, -6, 1, tractor);
            view('past the widest', 0, 0, -70, 1, tractor);
            view('an implement', -2, 0.3, 3, 5, null);
            view('before the first way', NaN, NaN, NaN, 1, tractor);
            """);
        Assert.That(shown.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            // the point compared 0.3 m right and 0.8 m ahead of the first spot (in the first way's frame): turned round,
            // the spot is 0.8 m ahead of the vehicle and 0.3 m right of it; the view frames the tractor from behind its
            // rear tyres (0.95 m) to its nose (3.75 m), 2.75 m either way of the middle, so the rear axle is drawn low
            "turned round exactly: ahead 0.80 right 0.30 half 2.75 grid 1 at 163.09,146.18 vehicle at 181.09 turn 0.00",
            // pointing 10° right of turned round, the first way's lines lie turned 10° left on the screen
            "pointing right: ahead 0.98 right -0.17 half 2.75 grid 1 at 142.42,138.12 vehicle at 181.09 turn -10.00",
            // 6 m behind: the tractor and the spot's room (7.1 m behind to 3.75 m ahead), 6 m either way
            "far behind: ahead -5.95 right -0.86 half 6 grid 1 at 132.88,205.52 vehicle at 86.48 turn 12.00",
            // 70 m behind is past the widest view: the tractor kept in it (its nose at the top), the spot at the bottom edge
            "past the widest: ahead -70.00 right 0.00 half 30 grid 10 at 150.00,240.00 vehicle at 15.00 turn 0.00",
            // an implement's room is 5 m along: a wider view
            "an implement: ahead 2.99 right 0.40 half 8 grid 5 at 156.07,120.00 vehicle at 164.82 turn 2.00",
            "before the first way: none",
        }).AsCollection);
    }

    [Test]
    public void The_tractors_card_draws_the_tractor_whole_and_its_rear_wheel_marks_at_its_track_and_tyres_and_says_where_the_marks_are()
    {
        string shown = Run("""
            config = { vehicle: { trackWidth: 1.81, wheelbase: 2.7, rearTyre: '540/65R38', frontTyre: '440/65R28' } };
            const px = s => s.left + ',' + s.top + ' ' + s.width + ' by ' + s.height;
            const show = (name, t) => {
              drawRollTurnBox('tt-', tractorTurnBox(t));
              const ok = id => els[id].classList.contains('rt-ok') ? 'green' : 'red';
              out(name + ': ' + (els['tt-turnbox'].hidden ? 'no turn yet' : text('tt-dir') + ' | ' + text('tt-vscale')
                + ' | zone ' + px(els['tt-vzone'].style) + ' ' + els['tt-vzone'].style.transform
                + ' | mark ' + (els['tt-vm1'].hidden ? 'hidden' : px(els['tt-vm1'].style) + ' ' + ok('tt-vm1'))
                + ' | wheel ' + px(els['tt-vw2'].style) + ' | front ' + px(els['tt-vf2'].style) + ' | body ' + px(els['tt-vbody'].style)
                + ' | point compared ' + els['tt-vveh'].style.top + ' ' + ok('tt-vdot')) + '\n');
            };
            show('first way', { checks: 1 | 2 | 4 | 8 | 64, off: NaN, across: NaN, along: NaN });
            show('near', { checks: 1 | 2 | 4 | 8 | 16 | 64, off: 3, across: -0.35, along: -0.9 });
            show('on the marks', { checks: 1 | 2 | 4 | 8 | 16 | 32 | 64, off: 1.2, across: 0.08, along: 0.15 });
            show('far', { checks: 1 | 2 | 4 | 8 | 64, off: -12, across: 0.4, along: -6 });
            config = { roll: {} };
            show('no wheels set', { checks: 1 | 2 | 4 | 8 | 16 | 64, off: 0, across: 0, along: -0.5 });
            """);
        Assert.That(shown.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "first way: no turn yet",
            // 540/65R38 is 0.54 m wide and 1.67 m tall, 440/65R28 0.44 m by 1.28 m; a rear wheel half the 1.81 m track
            // right of the rear axle's middle, a front wheel the 2.7 m wheelbase ahead of it, the body 55 % of the track
            // wide from 0.5 m behind the rear axle to the nose 0.9 m past the front axle; the marks as far right of the
            // spot's middle, the spot's room 30 cm across and 50 cm along. 4 m either way (30 px a metre) holds the tractor
            // and the marks 92 cm behind.
            "near: The marks: 92 cm behind, 30 cm left | Grid 1 m | zone 136.4px,167.8px 9.0px by 15.0px rotate(-3.0deg)"
                + " | mark -30.8px,-17.5px 16.2px by 50.0px red | wheel 19.1px,-25.0px 16.2px by 50.0px"
                + " | front 20.6px,-100.2px 13.2px by 38.5px | body -14.9px,-108.0px 29.9px by 123.0px | point compared 147.7px red",
            "on the marks: The marks: 15 cm ahead, 8 cm right | Grid 1 m | zone 146.8px,162.8px 13.1px by 21.8px rotate(-1.2deg)"
                + " | mark -44.7px,-25.5px 23.6px by 72.8px green | wheel 27.7px,-36.4px 23.6px by 72.8px"
                + " | front 29.9px,-145.8px 19.2px by 56.0px | body -21.7px,-157.1px 43.4px by 178.9px | point compared 180.4px green",
            // 6 m away: zoomed out to 6 m either way
            "far: The marks: 6.0 m behind, 86 cm left | Grid 1 m | zone 129.9px,202.2px 6.0px by 10.0px rotate(12.0deg)"
                + " | mark -20.5px,-11.7px 10.8px by 33.3px red | wheel 12.7px,-16.7px 10.8px by 33.3px"
                + " | front 13.7px,-66.8px 8.8px by 25.7px | body -10.0px,-72.0px 19.9px by 82.0px | point compared 88.1px red",
            // no track or tyres set: 1.8 m, 0.5 by 1.6 m at the rear and 0.4 by 1.15 m at the front
            "no wheels set: The marks: 50 cm behind, centred | Grid 1 m | zone 143.5px,181.1px 13.1px by 21.8px rotate(0.0deg)"
                + " | mark -43.6px,-24.0px 21.8px by 69.8px red | wheel 28.4px,-34.9px 21.8px by 69.8px"
                + " | front 30.5px,-142.9px 17.5px by 50.2px | body -21.6px,-157.1px 43.2px by 178.9px | point compared 170.2px red",
        }).AsCollection);
    }

    [Test]
    public void Every_copy_of_the_box_holds_the_views_elements()
    {
        // the implement's card and the tractor's in index.html, the steer wizard's Roll step in js/wizards.js: an element
        // drawRollTurnBox asks for and a copy lacks throws there in a browser
        string root = WwwRoot();
        string network = File.ReadAllText(Path.Combine(root, "js", "network.js"));
        string box = Slice(network, "function drawRollTurnBox(", "\n}\n");
        var ids = Regex.Matches(box, @"\b(?:el|set|mark|row|place)\('([a-z0-9]+)'|\['([a-z0-9]+)', -?1\]")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Distinct().ToList();
        Assert.That(ids, Is.SupersetOf(new[] { "view", "dir", "vzone", "vm1", "vm2", "vveh", "vw1", "vw2", "vf1", "vf2", "vbody", "vdot", "vscale" }));
        string shown = Run("""
            const asked = IDS;
            for (const p of ['rt-', 'tt-', 'wz-rt-'])
              out(p + ' lacks ' + JSON.stringify(asked.filter(id => !els[p + id])) + '; view hidden at first ' + els[p + 'view'].hidden + '\n');
            """.Replace("IDS", System.Text.Json.JsonSerializer.Serialize(ids)));
        Assert.That(shown.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "rt- lacks []; view hidden at first true",
            "tt- lacks []; view hidden at first true",
            "wz-rt- lacks []; view hidden at first true",
        }).AsCollection);
    }

    // The node page: every element of index.html and of the steer wizard's Roll step (an id it does not hold throws, as it
    // would in a browser), the view and the box from js/network.js, the tractor's words from js/wizards.js and the tyre
    // sizes from js/map-draw.js; then body.
    private static string Run(string body)
    {
        string root = WwwRoot();
        string html = File.ReadAllText(Path.Combine(root, "index.html"));
        string network = File.ReadAllText(Path.Combine(root, "js", "network.js"));
        string wizards = File.ReadAllText(Path.Combine(root, "js", "wizards.js"));
        string mapDraw = File.ReadAllText(Path.Combine(root, "js", "map-draw.js"));
        var script = new StringBuilder("""
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const esc = s => String(s);
            const out = v => process.stdout.write(String(v));
            let config = { roll: {} };

            """);
        script.AppendLine(Slice(network, "const RT_HEARD = ", ";\n"));
        script.AppendLine(Slice(network, "const RT_BAR_DEG = ", ";"));
        script.AppendLine(Slice(network, "const RT_VIEW_W = ", "\n}\n"));
        script.AppendLine(Slice(network, "function drawRollTurnBox(", "\n}\n"));
        script.AppendLine(Slice(wizards, "function wzRollTurn(", "\n}\n"));
        script.AppendLine(Slice(wizards, "function tractorTurnBox(", "\n}\n"));
        script.AppendLine(Slice(mapDraw, "const tyreSizes = ", "\n"));
        script.AppendLine(Slice(mapDraw, "function tyreMetres(", "\n}\n"));
        script.AppendLine("const MARKUP = " + System.Text.Json.JsonSerializer.Serialize(html) + " + wzRollTurn();");
        script.AppendLine("""
            const els = {};
            for (const m of MARKUP.matchAll(/id="([^"]+)"[^>]*?(hidden)?>/g))
              els[m[1]] = { id: m[1], textContent: '', hidden: !!m[2], style: {}, dataset: {},
                classList: { s: new Set(), toggle(c, on) { (on ?? !this.s.has(c)) ? this.s.add(c) : this.s.delete(c); },
                  contains(c) { return this.s.has(c); } } };
            globalThis.document = { getElementById: id => { if (!els[id]) throw new Error('no element ' + id); return els[id]; } };
            const text = id => els[id].textContent;

            """);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    // the text of a file from where `start` begins to the end of the first `end` after it
    private static string Slice(string text, string start, string end)
    {
        text = text.Replace("\r\n", "\n");
        int from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.That(from, Is.GreaterThanOrEqualTo(0), $"no {start}");
        int to = text.IndexOf(end, from, StringComparison.Ordinal);
        Assert.That(to, Is.GreaterThan(from), $"no end of {start}");
        return text[from..(to + end.Length)];
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-spotview-" + Guid.NewGuid().ToString("N") + ".js");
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
