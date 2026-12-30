// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The Bug Report panel's attachments (fork only; Sourcery on the review copy of official #824): Send waits while a
/// file, a screenshot or the notes go into the report (sent then, the report went without them); a file or a
/// screenshot goes to the report it was taken for, not one created while it was on its way; and the screenshot is
/// taken at the map's own pixel ratio, and with the card drawer full over the map. The page's own functions
/// (<c>js/app-menu.js</c>) are run in node, the page's elements stood in for.
/// </summary>
[TestFixture]
public class BugReportPanelPageTests
{
    // Fork only (customfordfan/claudesteer): reports are saved as a zip, not sent; the send controls are hidden.
    [Test]
    public void The_send_controls_are_hidden_and_Save_the_Report_is_shown()
    {
        var root = TestContext.CurrentContext.TestDirectory;
        string? wwwroot = null;
        for (var d = new DirectoryInfo(root); d != null && wwwroot == null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
            if (Directory.Exists(c)) wwwroot = c;
        }
        Assert.That(wwwroot, Is.Not.Null);
        var html = File.ReadAllText(Path.Combine(wwwroot!, "index.html"));
        var css = File.ReadAllText(Path.Combine(wwwroot!, "css", "panels.css"));
        Assert.That(css, Does.Contain(".br-nosend { display: none !important; }"));
        var wrapper = Regex.Match(html, "<div class=\"br-nosend\">(?:(?!</div>).)*id=\"br-send\"", RegexOptions.Singleline);
        Assert.That(wrapper.Success, Is.True, "Send Report must sit in the hidden wrapper");
        Assert.That(html, Does.Contain("id=\"br-forksave\""));
        Assert.That(html, Does.Not.Contain("Send Report sends this report to Renato"));
    }

    [Test]
    public void Send_waits_while_something_is_being_added_to_the_report()
    {
        var r = Run("""
            brUpdateSend(); const before = el('br-send').disabled;
            brSetAttaching(true);
            const during = [el('br-send').disabled, el('br-attach').disabled, el('br-screenshot').disabled].join(',');
            brSetAttaching(false);
            out(before + '|' + during + '|' + el('br-send').disabled + ',' + el('br-attach').disabled);
            """);
        Assert.That(r, Is.EqualTo("false|true,true,true|false,false"));
    }

    // Fork only: Send Report goes to Renato's version's own service with Fork Extras › Bug report on or off, with no
    // title or description needed; the official maintainers' service takes reports only from the official
    // repository's builds (Chris, 17 Dec 2026), and the panel no longer offers it.
    [TestCase(true)]
    [TestCase(false)]
    public void Send_goes_to_Renatos_service_with_the_bug_report_extra_on_or_off(bool on)
    {
        var r = Run($$"""
            bugReportExtraOn = {{(on ? "true" : "false")}};
            const need = brMissing();
            brSend();
            out(need + '|' + sent.join() + '|' + el('br-send').disabled);
            """);
        Assert.That(r, Is.EqualTo("|app.bugReport.sendFork|bugreport_x.zip\trenatorgr\t\t\t|true"));
    }

    // Only the way to reply is asked for, as before for Renato; an email does as well as a GitHub username.
    [Test]
    public void Send_asks_only_for_a_way_to_reply()
    {
        var r = Run("""
            el('br-ghuser').value = '';
            const none = brMissing(); brSend(); const sentWithNone = sent.length;
            el('br-email').value = 'someone@example.com';
            const withEmail = brMissing(); brSend();
            out(none + '|' + sentWithNone + '|' + withEmail + '|' + sent.join());
            """);
        Assert.That(r, Is.EqualTo("Add your GitHub username or email so we can reply|0||app.bugReport.sendFork|bugreport_x.zip\t\tsomeone@example.com\t\t"));
    }

    [Test]
    public void A_file_goes_to_the_report_it_was_for_and_a_report_created_meanwhile_keeps_its_list()
    {
        var r = Run("""
            brFile = 'bugreport_a.zip'; brFiles = [{ name: 'kept.txt', size: 1 }];
            let answer;
            fetch = (url) => { asked.push(url); return new Promise(ok => { answer = ok; }); };
            const p = brChangeFiles('attach', 'screen.jpg', new Uint8Array(1), brFile);
            brFile = 'bugreport_b.zip';                       // Create pressed again while it was on its way
            answer({ ok: true, status: 200, json: async () => ({ files: [{ name: 'screen.jpg', size: 1 }] }) });
            p.then(ok => out(ok + '|' + new URLSearchParams(asked[0].split('?')[1]).get('zip') + '|' + brFiles.map(f => f.name)));
            """);
        Assert.That(r, Is.EqualTo("true|bugreport_a.zip|kept.txt"));
    }

    // The list on the screen, not only the array behind it (Sourcery on fork #643): renderBrFiles is a spy here.
    [Test]
    public void The_list_shown_follows_a_file_added_to_the_report_shown()
    {
        var r = Run("""
            brFile = 'bugreport_a.zip'; brFiles = [];
            fetch = async () => ({ ok: true, status: 200, json: async () => ({ files: [{ name: 'screen.jpg', size: 1 }] }) });
            brChangeFiles('attach', 'screen.jpg', new Uint8Array(1)).then(ok => out(ok + '|' + rendered.at(-1)));
            """);
        Assert.That(r, Is.EqualTo("true|screen.jpg"));
    }

    // A file taken out goes through the same gate as one going in (Sourcery on fork #643): refused while something
    // is being added, and while it is taken out nothing else goes in, Send waits, and the list's ✕ are redrawn off.
    [Test]
    public void A_file_is_taken_out_one_change_at_a_time()
    {
        var r = Run("""
            brFile = 'bugreport_a.zip'; brFiles = [{ name: 'a.txt', size: 1 }, { name: 'b.txt', size: 1 }];
            let answer;
            fetch = (url) => { asked.push(url); return new Promise(ok => { answer = ok; }); };
            brAttaching = true;
            brDetach('a.txt');                                   // something is being added: refused
            const refused = asked.length;
            brAttaching = false;
            const p = brDetach('a.txt');
            const during = [brAttaching, el('br-send').disabled, el('br-attach').disabled, rendered.at(-1) + '@' + brAttaching].join(',');
            brDetach('b.txt');                                   // a second ✕ while the first goes: refused
            answer({ ok: true, status: 200, json: async () => ({ files: [{ name: 'b.txt', size: 1 }] }) });
            p.then(() => out(refused + '|' + during + '|' + asked.length + '|' + brAttaching + ',' + el('br-attach').disabled
              + '|' + rendered.at(-1)));
            """);
        Assert.That(r, Is.EqualTo("0|true,true,true,a.txt+b.txt@true|1|false,false|b.txt"));
    }

    // The drawer can go full over the map while its picture is waited for: the page alone is taken, as with the
    // drawer full from the start (Sourcery on fork #643).
    [Test]
    public void The_drawer_going_full_while_the_map_is_waited_for_takes_the_page_alone()
    {
        var r = Run("""
            mapPictureCanvas = () => { CardPane.coversMap = true; return Promise.reject(new Error('map not drawn')); };
            brScreenshot().then(b => out(b + '|' + drawn.join()), e => out('failed: ' + e.message));
            """);
        Assert.That(r, Is.EqualTo("jpeg|page"));
    }

    // The map's picture waited for is answered at once when the frame does not draw the map (the drawer went full),
    // not after its 2 s (frame.js; Sourcery on fork #643); a frame that draws it gives the picture.
    [Test]
    public void A_frame_that_does_not_draw_the_map_answers_its_picture_at_once()
    {
        var frame = File.ReadAllText(Path.Combine(WwwRoot(), "js", "frame.js"));
        var script = new StringBuilder("""
            let skSurface = {}; const CardPane = { coversMap: false }; let given = 0;
            const giveMapPictures = () => { given++; const ws = _mapPictureWaiters; _mapPictureWaiters = []; for (const w of ws) w.resolve('cv'); };

            """);
        script.AppendLine(Regex.Match(frame, @"^let _mapPictureWaiters = \[\];$", RegexOptions.Multiline).Value);
        foreach (var name in new[] { "mapPictureCanvas", "answerMapPictures" })
            script.AppendLine(Definition(frame, name));
        script.AppendLine("""
            const out = v => process.stdout.write(String(v));
            const t0 = Date.now(), seen = [];
            const a = mapPictureCanvas().then(v => seen.push('drawn:' + v), e => seen.push('a:' + e.message));
            answerMapPictures(true);
            const b = mapPictureCanvas().then(v => seen.push(v), e => seen.push('b:' + e.message + ':' + (Date.now() - t0 < 1000)));
            CardPane.coversMap = true;
            answerMapPictures(false);
            answerMapPictures(false);                             // nothing waits: nothing to do
            Promise.all([a, b]).then(() => out(seen.join('|') + '|' + given));
            """);
        Assert.That(RunScript(script.ToString()), Is.EqualTo("drawn:cv|b:map not drawn:true|1"));
    }

    [TestCase(false, "2|map")]
    [TestCase(true, "2|")]
    public void The_screenshot_is_taken_at_the_maps_pixel_ratio_and_with_the_drawer_over_the_map(bool drawerFull, string expected)
    {
        var r = Run($$"""
            CardPane.coversMap = {{(drawerFull ? "true" : "false")}};
            brScreenshot().then(b => out(htmlToImage.ratio + '|' + drawn.filter(d => d === 'map').join()));
            """);
        Assert.That(r, Is.EqualTo(expected), "the map's dpr (2) on a 3x screen; no map drawn under a full drawer, and no failure");
    }

    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "app-menu.js"));
        var script = new StringBuilder("""
            let brFile = 'bugreport_x.zip', brFiles = [], brFilesFor = null, brAttaching = false, brSendBusy = false, myClientId = 'c1';
            let fetch = null; const asked = [];
            const els = new Map();
            const el = id => { if (!els.has(id)) els.set(id, { id, value: '', disabled: false, textContent: '' }); return els.get(id); };
            const document = { getElementById: el, body: {}, createElement: () => canvas() };
            el('br-ghuser').value = 'renatorgr';
            const tr = (s, v) => s, brAttachHint = () => '';
            let bugReportExtraOn = true; const extraOn = () => bugReportExtraOn, FX = { BUG_REPORT: 1 };
            const sent = [], transport = { send: m => sent.push(m) };
            const localStorage = { setItem() {} };
            const rendered = [], renderBrFiles = () => rendered.push(brFiles.map(f => f.name).join('+'));
            const drawn = [];
            const canvas = () => ({ width: 0, height: 0,
              getContext: () => ({ fillRect() {}, drawImage: x => drawn.push(x === 'mapcv' ? 'map' : 'page') }),
              toBlob: cb => cb('jpeg') });
            const CardPane = { coversMap: false };
            let mapPictureCanvas = () => CardPane.coversMap ? Promise.reject(new Error('map not drawn')) : Promise.resolve('mapcv');
            const htmlToImage = { ratio: 0, toCanvas: async (n, o) => { htmlToImage.ratio = o.pixelRatio; const c = canvas(); c.width = 10; c.height = 10; return c; } };
            const ckcv = { getBoundingClientRect: () => ({ left: 0, top: 0, width: 10, height: 10 }) };
            const getComputedStyle = () => ({ backgroundColor: '#000', display: 'block' });
            const devicePixelRatio = 3, dpr = 2, innerWidth = 10, innerHeight = 10;
            const brOne = id => document.getElementById(id).value.replace(/\t/g, ' ').trim();

            """);
        foreach (var name in new[] { "brSetAttaching", "brUpdateSend", "brMissing", "brSend", "brDetach", "brChangeFiles", "brScreenshot" })
            script.AppendLine(Definition(js, name));
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        return RunScript(script.ToString());
    }

    private static string RunScript(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-bugreport-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script);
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

    // A `function name(...) { ... }` (or `async function`) of the page, as written.
    private static string Definition(string js, string name)
    {
        var f = Regex.Match(js, @"^(async )?function " + Regex.Escape(name) + @"\(", RegexOptions.Multiline);
        Assert.That(f.Success, Is.True, $"the page has no {name}");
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
