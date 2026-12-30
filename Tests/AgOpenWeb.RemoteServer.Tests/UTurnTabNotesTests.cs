// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The U-turn tab's orange notes start folded, each behind a "?" beside the setting it explains, and say what the
/// setting does in a sentence or two (fork only). Shown whole, they made the tab scroll by more than half its height
/// on a tablet (a tester, 12 Dec 2026: Tool › U-Turn at 1280 x 800, 1005 px of tab, now 724). The "?" is wired by
/// <c>wireCfgControls</c> (js/cfg-controls.js), run here under node over fake elements.
/// </summary>
[TestFixture]
public class UTurnTabNotesTests
{
    /// <summary>The most a note may say: the longest of them before was 940 characters.</summary>
    private const int MaxNoteChars = 400;

    [Test]
    public void Every_orange_note_on_the_U_turn_tab_starts_folded_behind_its_question_mark()
    {
        var tab = UTurnTab();
        var notes = Regex.Matches(tab, @"<div class=""cfg-note""([^>]*)>").ToList();
        Assert.That(notes, Has.Count.EqualTo(7), "the seven notes of the fork's U-turn settings");
        var ids = notes.Select(n => Attr(n.Groups[1].Value, "id")).ToList();
        Assert.That(ids, Is.Unique, "each note has an id of its own: its button finds it by getElementById");
        foreach (var note in notes)
        {
            var attrs = note.Groups[1].Value;
            var id = Attr(attrs, "id");
            Assert.That(id, Is.Not.Null.And.Not.Empty, "a note has an id for its button: " + note.Value);
            Assert.That(Regex.IsMatch(attrs, @"(?:^|\s)hidden(?=\s|=|$)"), Is.True, id + " starts folded (the hidden attribute itself)");

            var buttons = Regex.Matches(tab, @"<button class=""cfg-why""([^>]*)>\?</button>")
                .Where(b => Attr(b.Groups[1].Value, "data-why") == id).ToList();
            Assert.That(buttons, Has.Count.EqualTo(1), "one \"?\" shows " + id);
            var b = buttons[0].Groups[1].Value;
            Assert.That(Attr(b, "aria-expanded"), Is.EqualTo("false"), id);
            Assert.That(Attr(b, "aria-controls"), Is.EqualTo(id), id);
            Assert.That(Attr(b, "aria-label"), Is.EqualTo("What it does"), id);
            Assert.That(buttons[0].Index, Is.LessThan(note.Index), "the \"?\" comes before " + id + ", beside the setting");

            // Its name is its own word and its setting's label, so a screen reader tells the seven apart (Sourcery on
            // fork #673: all seven read "What it does").
            var label = Regex.Match(tab, $@"<span id=""{Regex.Escape(id)}-l"">(.*?)</span><button class=""cfg-why""");
            Assert.That(label.Success, Is.True, "the setting's label for " + id + " has an id, just before its \"?\"");
            Assert.That(Attr(b, "id"), Is.EqualTo(id + "-q"), id);
            Assert.That(Attr(b, "aria-labelledby"), Is.EqualTo($"{id}-q {id}-l"), id);
            Assert.That(Regex.Replace(label.Groups[1].Value, "<[^>]*>", "").Trim(), Is.Not.Empty, id);

            int row = tab.LastIndexOf('<', buttons[0].Index - 1);
            while (row >= 0 && (tab[row + 1] == '/' || tab.AsSpan(row).StartsWith("<span"))) row = tab.LastIndexOf('<', row - 1);
            Assert.That(tab[row..buttons[0].Index], Does.Contain("cfg-whyrow"),
                "the label holding the \"?\" for " + id + " is a row, so a long label wraps beside it");
        }
    }

    /// <summary>What each note must name of its setting, so a short note still explains the setting it is for.</summary>
    private static readonly Dictionary<string, string[]> NoteNames = new()
    {
        ["ut-why-gap"] = ["headland", "sections off"],
        ["ut-why-entry"] = ["headland", "Start of the pass", "Straight"],
        ["ut-why-deadend"] = ["no U-turn fits", "pass still to do", "Ask"],
        ["ut-why-front"] = ["front implement", "The tractor", "The front implement"],
        ["ut-why-trailed"] = ["trailed implement", "The tractor", "Wide exit", "Whole turn"],
        ["ut-why-teardrop"] = ["obstacle", "loops"],
        ["ut-why-nearcrop"] = ["Off in headland", "crop", "turn line"],
    };

    [Test]
    public void Each_U_turn_note_says_what_its_setting_does_in_a_sentence_or_two()
    {
        var notes = Regex.Matches(UTurnTab(), @"<div class=""cfg-note""([^>]*)>([^<]*)</div>").ToList();
        Assert.That(notes.Select(n => Attr(n.Groups[1].Value, "id")), Is.EquivalentTo(NoteNames.Keys));
        foreach (var note in notes)
        {
            var id = Attr(note.Groups[1].Value, "id")!;
            var text = WebUtility.HtmlDecode(note.Groups[2].Value).Trim();
            Assert.That(text.Length, Is.LessThanOrEqualTo(MaxNoteChars), text);
            foreach (var name in NoteNames[id])
                Assert.That(text, Does.Contain(name), id + " names " + name);
        }
    }

    [Test]
    public void A_tap_or_a_key_shows_the_note_and_the_next_hides_it()
    {
        Assert.That(RunToggle(), Is.EqualTo(
            "tap:shown,true,true|tap:hidden,false,false|key:shown,true,true|mouse-click-after-tap:shown,true,true|unknown:ok"
            + "|space:shown,prevented,not-stopped|space-up:prevented|enter:not-prevented"));
    }

    private static string RunToggle()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "cfg-controls.js"));
        var main = $$"""
            const note = { hidden: true };
            const document = { getElementById: id => (id === 'ut-why-test' ? note : null) };
            const fakeButton = why => {
              const h = {}, cls = new Set(), attrs = { 'aria-expanded': 'false' };
              return {
                dataset: { why },
                addEventListener: (t, f) => { h[t] = f; },
                fire: (t, e) => { const r = { prevented: false, stopped: false };
                  h[t]({ stopPropagation() { r.stopped = true; }, preventDefault() { r.prevented = true; }, ...e }); return r; },
                classList: { toggle: (c, on) => (on ? cls.add(c) : cls.delete(c)) },
                setAttribute: (k, v) => { attrs[k] = v; },
                state: () => (note.hidden ? 'hidden' : 'shown') + ',' + cls.has('active') + ',' + attrs['aria-expanded'],
              };
            };
            const b = fakeButton('ut-why-test'), lost = fakeButton('no-such-note');
            const panel = { querySelectorAll: sel => (sel === '.cfg-why' ? [b, lost] : []), querySelector: () => null };
            {{js}}
            wireCfgControls(panel);
            const out = [];
            b.fire('pointerdown'); out.push('tap:' + b.state());
            b.fire('pointerdown'); out.push('tap:' + b.state());
            b.fire('click', { detail: 0 }); out.push('key:' + b.state());
            b.fire('pointerdown'); b.fire('click', { detail: 1 }); b.fire('pointerdown'); out.push('mouse-click-after-tap:' + b.state());
            lost.fire('pointerdown'); lost.fire('click', { detail: 0 }); out.push('unknown:ok');
            // Space is the simulator's Stop key: the button's own press is prevented and the key goes on (not stopped).
            const sp = b.fire('keydown', { key: ' ' });
            out.push('space:' + b.state().split(',')[0] + ',' + (sp.prevented ? 'prevented' : 'taken') + ',' + (sp.stopped ? 'stopped' : 'not-stopped'));
            out.push('space-up:' + (b.fire('keyup', { key: ' ' }).prevented ? 'prevented' : 'taken'));
            out.push('enter:' + (b.fire('keydown', { key: 'Enter' }).prevented ? 'prevented' : 'not-prevented'));
            process.stdout.write(out.join('|'));
            """;
        var file = Path.Combine(Path.GetTempPath(), $"uturn-notes-{Guid.NewGuid():N}.js");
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

    /// <summary>The value of the attribute itself (not one that ends with its name, as data-id for id), or null.</summary>
    private static string? Attr(string attrs, string name)
    {
        var m = Regex.Match(attrs, $@"(?:^|\s){Regex.Escape(name)}=""([^""]*)""");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string UTurnTab()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        int start = html.IndexOf("<div id=\"tc-uturn\"", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "the U-turn tab is in index.html");
        int end = html.IndexOf("<!-- ===== MACHINE ===== -->", start, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThan(start), "the Machine tab follows it");
        return html[start..end];
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
