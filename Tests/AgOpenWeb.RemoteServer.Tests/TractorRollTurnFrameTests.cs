// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using AgOpenWeb.Models;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The tractor's roll zero by turning round on the steer wizard's Roll step (fork only; a tester's ground that looks level
/// is not, 8 Dec 2026). Where it is and its card's live checks, turn and spot end the Wizard frame (<see cref="WizardRollTurnDto"/>,
/// written only on that step, read by the page only when the frame has it), <c>transport.js</c> reads them, and the step's
/// box (<c>wzRollTurn</c>, <c>wzRenderRollTurn</c> in <c>js/wizards.js</c>, drawing its checks with the implement card's
/// <c>drawRollTurnBox</c> in <c>js/network.js</c>) is drawn in node.
/// </summary>
[TestFixture]
public class TractorRollTurnFrameTests
{
    private static readonly WizardDto Roll = WizardDto.ClosedByHost with { Closed = false, TotalSteps = 15, StepKind = "roll" };

    // turned round, 2.4° left of exactly, the rear axle 12 cm right and 0.5 m back of the first spot, every check met
    private static readonly WizardRollTurnDto Turned = new(2, 1.234, 0, 127, -2.4, 0.12, -0.5);

    [Test]
    public void It_ends_the_Wizard_frame_on_the_Roll_step_and_every_other_frame_is_as_before()
    {
        byte[] none = WireCodec.EncodeWizard(Roll), with = WireCodec.EncodeWizard(Roll with { RollTurn = Turned });
        int at = none.Length;
        Assert.Multiple(() =>
        {
            Assert.That(with.Length, Is.EqualTo(none.Length + 23), "a byte and 22 bytes");
            Assert.That(with[..at], Is.EqualTo(none), "every byte before it as before");
            Assert.That(none[^1], Is.EqualTo(0), "without it the frame still ends with the closed flag");
            Assert.That(with[at], Is.EqualTo(1));
            Assert.That(with[at + 1], Is.EqualTo(2), "the step");
            Assert.That(BitConverter.ToSingle(with, at + 2), Is.EqualTo(1.234f), "the first way's roll");
            Assert.That(BitConverter.ToSingle(with, at + 6), Is.EqualTo(0f), "the seconds to go");
            Assert.That(with[at + 10], Is.EqualTo(127), "the checks");
            Assert.That(BitConverter.ToSingle(with, at + 11), Is.EqualTo(-2.4f));
            Assert.That(BitConverter.ToSingle(with, at + 15), Is.EqualTo(0.12f));
            Assert.That(BitConverter.ToSingle(with, at + 19), Is.EqualTo(-0.5f));
        });
    }

    [Test]
    public void The_page_reads_it_when_the_frame_has_it_and_goes_on_without_it()
    {
        byte[] with = WireCodec.EncodeWizard(Roll with { RollTurn = Turned with { Step = 3, SecondsLeft = 6.5 } });
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(with), Is.EqualTo("roll step=3 first=1.23 left=6.5 checks=127 off=-2.40 across=0.12 along=-0.50|"));
            Assert.That(RunTransport(WireCodec.EncodeWizard(Roll)), Is.EqualTo("roll none|"), "another step, or a host from before it");
            Assert.That(RunTransport(with[..^5]), Is.EqualTo("roll none|"), "a frame cut short is not read as one");
        });
    }

    [Test]
    public void The_box_shows_each_step_on_its_button_checks_turn_and_spot()
    {
        string drawn = RunBox("""
            show('none', null);
            show('not heard', { step: 0, checks: 0, off: NaN, across: NaN, along: NaN });
            show('ready', { step: 0, checks: 1 | 2 | 4 | 8 | 64, off: NaN, across: NaN, along: NaN });
            show('no roll', { step: 0, checks: 1 | 2 | 4 | 8, off: NaN, across: NaN, along: NaN });
            show('first way', { step: 1, left: 6.2, checks: 1 | 2 | 4 | 8 | 64, off: NaN, across: NaN, along: NaN });
            show('not yet turned', { step: 2, first: 1.234, checks: 1 | 2 | 4 | 8 | 64, off: 171.5, across: 0.3, along: -6.2 });
            show('turned', { step: 2, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 });
            show('second way', { step: 3, left: 0.4, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 });
            iHoldControl = false;
            show('looking', { step: 2, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 });
            """);
        Assert.That(drawn.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "none: hidden",
            "not heard: [Not started] go=Zero by turning round act=TurnRoundStart | c1-bad=The tractor's GPS is not heard",
            "ready: [Not started] go=Zero by turning round act=TurnRoundStart | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still",
            "no roll: [Not started] go=Zero by turning round act=TurnRoundStart | c1-bad=RTK fixed, but no roll in its sentences c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still",
            "first way: [Measuring the first way] go=Measuring the first way… 7 s act= disabled cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still",
            "not yet turned: [First way measured: turn round] go=Turned round: measure the second way act=TurnRoundSecond cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-bad=Turned 8.5° pin=100.0% side=Pointing 171.5° right of turned round (5° at most) spot-bad=Rear axle from the first spot: 30 cm across (15 at most), 620 cm along (25 at most)",
            "turned: [First way measured: turn round] go=Turned round: measure the second way act=TurnRoundSecond cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-ok=Turned 177.6° pin=44.0% side=Pointing 2.4° left of turned round (5° at most) spot-ok=Rear axle from the first spot: 12 cm across (15 at most), 12 cm along (25 at most)",
            "second way: [Measuring the second way] go=Measuring the second way… 1 s act= disabled cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-ok=Turned 177.6° pin=44.0% side=Pointing 2.4° left of turned round (5° at most) spot-ok=Rear axle from the first spot: 12 cm across (15 at most), 12 cm along (25 at most)",
            "looking: [First way measured: turn round] go=Turned round: measure the second way act=TurnRoundSecond disabled cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-ok=Turned 177.6° pin=44.0% side=Pointing 2.4° left of turned round (5° at most) spot-ok=Rear axle from the first spot: 12 cm across (15 at most), 12 cm along (25 at most)",
        }).AsCollection);
    }

    [Test]
    public void The_hint_says_what_to_do_at_each_step()
    {
        string hints = RunBox("""
            for (const t of [{ step: 0 }, { step: 1, left: 9 }, { step: 2, first: -0.456 }])
              { wzRenderRollTurn({ checks: 0, off: NaN, across: NaN, along: NaN, ...t }); out(text('wz-rt-hint') + '\n'); }
            """);
        Assert.That(hints.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "Ground that looks level may not be. Stand still with the checks above green, mark where the rear wheels stand and press. Turn round, put the rear wheels on the marks swapped, stand still and press again. The roll is averaged 10 s each way and the zero is the mean of the two ways, so the ground's own roll cancels.",
            "Keep still. The tractor's GPS must stay RTK fixed.",
            "First way: roll -0.46° as sent. Turn round and put the rear wheels on the marks, swapped (each wheel on the other's mark), until the turn and the spot are green, stand still and press.",
        }).AsCollection);
    }

    [Test]
    public void With_one_antenna_the_box_and_the_hint_say_the_heading_is_the_drive_onto_the_marks()
    {
        // one antenna and an IMU (21 Dec 2026): bit 128, the checks without the antennas' heading
        string drawn = RunBox("""
            show('one antenna, no drive yet', { step: 0, checks: 1 | 2 | 8 | 64 | 128, off: NaN, across: NaN, along: NaN });
            show('one antenna, driven', { step: 0, checks: 1 | 2 | 4 | 8 | 64 | 128, off: NaN, across: NaN, along: NaN });
            for (const t of [{ step: 0 }, { step: 2, first: -0.456 }])
              { wzRenderRollTurn({ checks: 1 | 2 | 8 | 64 | 128, off: NaN, across: NaN, along: NaN, ...t }); out(text('wz-rt-hint') + '\n'); }
            """);
        var lines = drawn.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Does.Contain("c2-bad=One antenna: the last 3 m driven straight onto the spot, with the IMU's heading"));
            Assert.That(lines[1], Does.Contain("c2-ok=One antenna: the last 3 m driven straight onto the spot, with the IMU's heading"));
            Assert.That(lines[2], Does.EndWith("With one antenna, drive the last 3 m straight forwards onto the marks each way: that drive gives the heading, and the IMU shows the tractor did not turn."));
            Assert.That(lines[3], Does.StartWith("First way: roll -0.46° as sent. Turn round and drive the last 3 m straight forwards onto the marks"));
        });
    }

    [Test]
    public void The_Roll_step_holds_the_box()
    {
        var wizards = File.ReadAllText(Path.Combine(WwwRoot(), "js", "wizards.js"));
        int roll = wizards.IndexOf("case 'roll':", StringComparison.Ordinal);
        int next = wizards.IndexOf("case '", roll + 1, StringComparison.Ordinal);
        Assert.That(wizards[roll..next], Does.Contain("wzRollTurn()"), "the Roll step's markup");
    }

    // The page's own renderWizard run in node (Sourcery on fork #656: a text search took a call that never runs): every
    // frame on the Roll step draws the box, after the loop that greys every data-act button for a screen without
    // control, so the box's own greying (a way being measured) wins; on another step there is no box and nothing drawn.
    [Test]
    public void Every_frame_on_the_Roll_step_draws_the_box_after_the_buttons_are_greyed()
    {
        var wizards = File.ReadAllText(Path.Combine(WwwRoot(), "js", "wizards.js"));
        string drawn = RunBox(Function(wizards, "function renderWizard(", "\n}\n") + """

            // what renderWizard reads besides the box, as plain as the page's own
            let wizard = null, _wzGone = false, _wzKey = '', _wzStage = '', _wzStageAt = 0, built = '';
            const asSetText = () => {}, fmtUnit = () => '', cfgGet = () => 0, wzHowTo = () => {}, wzResult = () => {},
              wzVal = () => 0, UNIT_DEFS = {}, roundDisplay = v => v, toDisplayUnit = v => v;
            const buildWizardContent = w => w.stepKind === 'roll' ? wzRollTurn() : '<div>' + w.stepKind + '</div>';
            const wzContent = {
              set innerHTML(h) { built = h; },
              querySelectorAll: sel => sel === '[data-act],[data-wzset]' && built.includes('id="wz-rt"')
                ? [els['wz-rt-go'], els['wz-rt-cancel']] : [],
            };
            const chrome = {};
            for (const id of ['wz-progressbar', 'wz-next', 'wz-back', 'wz-skip'])
              chrome[id] = { style: {}, textContent: '', classList: { toggle() {} } };
            const inBox = document.getElementById;
            document.getElementById = id => chrome[id] ?? (built.includes('id="' + id + '"') ? inBox(id) : null);
            const frame = (name, t, kind = 'roll') => {
              wizard = { stepKind: kind, stepIndex: kind === 'roll' ? 3 : 4, totalSteps: 15, rollTurn: t };
              renderWizard();
              const go = els['wz-rt-go'];
              out(name + ': ' + (els['wz-rt'].hidden ? 'hidden' : '[' + text('wz-rt-step') + '] ' + go.textContent
                + (go.classList.contains('disabled') ? ' disabled' : '')) + '\n');
            };
            const ready = { checks: 1 | 2 | 4 | 8 | 64, off: NaN, across: NaN, along: NaN };
            frame('ready', { step: 0, ...ready });
            frame('first way', { step: 1, left: 6.2, ...ready });
            frame('turned', { step: 2, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 });
            iHoldControl = false;
            frame('looking', { step: 2, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 });
            iHoldControl = true;
            els['wz-rt'].hidden = true;
            frame('another step', undefined, 'was');
            """);
        Assert.That(drawn.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "ready: [Not started] Zero by turning round",
            "first way: [Measuring the first way] Measuring the first way… 7 s disabled",
            "turned: [First way measured: turn round] Turned round: measure the second way",
            "looking: [First way measured: turn round] Turned round: measure the second way disabled",
            "another step: hidden",
        }).AsCollection);
    }

    // transport.js in node: a Hello, then the Wizard frame; prints its step kind and the zero by turning round.
    private static string RunTransport(byte[] wizard)
    {
        string hello = Convert.ToBase64String(WireCodec.EncodeHello("c1", SwitchedFeature.WebCards));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var script = new StringBuilder("""
            const sockets = [];
            globalThis.window = { addEventListener() {} };
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.location = { protocol: 'http:', host: 'host', reload() {} };
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = () => 0;
            class FakeSocket {
              constructor() { this.readyState = 0; sockets.push(this); }
              send() {}
              close() {}
            }
            FakeSocket.CONNECTING = 0; FakeSocket.OPEN = 1;
            globalThis.WebSocket = FakeSocket;

            """);
        script.AppendLine(js);
        script.AppendLine($$"""
            const out = v => process.stdout.write(String(v));
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({
              onWizard: w => { const t = w.rollTurn, f = v => Number.isNaN(v) ? 'NaN' : v.toFixed(2);
                out(w.stepKind + ' ' + (t ? 'step=' + t.step + ' first=' + f(t.first) + ' left=' + t.left + ' checks=' + t.checks
                  + ' off=' + f(t.off) + ' across=' + f(t.across) + ' along=' + f(t.along) : 'none') + '|'); },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(wizard)}}');
            """);
        return Node(script.ToString());
    }

    // The step's box in node: wzRollTurn's markup is the page (an id it does not hold throws, as it would in a browser),
    // wzRenderRollTurn draws into it, with drawRollTurnBox and its constants from js/network.js; then body.
    private static string RunBox(string body)
    {
        var wizards = File.ReadAllText(Path.Combine(WwwRoot(), "js", "wizards.js"));
        var network = File.ReadAllText(Path.Combine(WwwRoot(), "js", "network.js"));
        var script = new StringBuilder("""
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const out = v => process.stdout.write(String(v));
            const esc = s => String(s);
            let iHoldControl = true;

            """);
        script.AppendLine(Function(network, "const RT_HEARD = ", ";\n"));
        script.AppendLine(Function(network, "const RT_BAR_DEG = ", ";"));
        script.AppendLine(Function(network, "const RT_VIEW_W = ", "\n}\n"));
        script.AppendLine(Function(network, "function drawRollTurnBox(", "\n}\n"));
        script.AppendLine(Function(wizards, "function wzRollTurn(", "\n}\n"));
        script.AppendLine(Function(wizards, "function wzRenderRollTurn(", "\n}\n"));
        script.AppendLine(Function(wizards, "function tractorTurnTexts(", "\n}\n"));
        script.AppendLine(Function(wizards, "function tractorTurnBox(", "\n}\n"));
        script.AppendLine("""
            const els = {};
            for (const m of wzRollTurn().matchAll(/id="([^"]+)"[^>]*?(hidden)?>/g))
              els[m[1]] = { id: m[1], textContent: '', hidden: !!m[2], style: {}, dataset: {},
                classList: { s: new Set(), toggle(c, on) { (on ?? !this.s.has(c)) ? this.s.add(c) : this.s.delete(c); },
                  contains(c) { return this.s.has(c); } } };
            globalThis.document = { getElementById: id => { if (!els[id]) throw new Error('no element ' + id); return els[id]; } };
            const text = id => els[id].textContent;
            const ok = id => els[id].classList.contains('rt-ok') ? '-ok' : els[id].classList.contains('rt-bad') ? '-bad' : '';
            const show = (name, t) => {
              wzRenderRollTurn(t);
              const box = els['wz-rt'], go = els['wz-rt-go'];
              if (box.hidden) { out(name + ': hidden\n'); return; }
              let s = name + ': [' + text('wz-rt-step') + '] go=' + go.textContent + ' act=' + go.dataset.act
                + (go.classList.contains('disabled') ? ' disabled' : '') + (els['wz-rt-cancel'].hidden ? '' : ' cancel') + ' |';
              if (!els['wz-rt-checks'].hidden)
                for (const c of ['c1', 'c2', 'c3']) if (text('wz-rt-' + c)) s += ' ' + c + ok('wz-rt-' + c) + '=' + text('wz-rt-' + c);
              if (!els['wz-rt-turnbox'].hidden)
                s += ' | turned' + ok('wz-rt-turned') + '=' + text('wz-rt-turned') + ' pin=' + els['wz-rt-pin'].style.left
                  + ' side=' + text('wz-rt-side') + ' spot' + ok('wz-rt-spot') + '=' + text('wz-rt-spot');
              out(s + '\n');
            };

            """);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    // the text of a file from where `start` begins to the end of the first `end` after it
    private static string Function(string js, string start, string end)
    {
        int from = js.IndexOf(start, StringComparison.Ordinal);
        Assert.That(from, Is.GreaterThanOrEqualTo(0), $"no {start}");
        int to = js.IndexOf(end, from, StringComparison.Ordinal);
        Assert.That(to, Is.GreaterThan(from), $"no end of {start}");
        return js[from..(to + end.Length)];
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-tractorturn-" + Guid.NewGuid().ToString("N") + ".js");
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
