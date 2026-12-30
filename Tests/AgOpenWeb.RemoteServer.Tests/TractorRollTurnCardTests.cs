// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The tractor's roll zero by turning round on its own card (fork only; a tester asked for the steer wizard's button in
/// Tools › Roll Correction too, and in Vehicle › Roll, 12 Dec 2026). Both open <c>#tractorturn</c>; what it shows ends the
/// Status frame's tail (<see cref="TractorRollTurnDto"/>, read by <c>transport.js</c> only when the frame has it), and the
/// card (<c>renderTractorTurn</c> in <c>js/hud-tools.js</c>, with the wizard's words and <c>drawRollTurnBox</c>) is drawn and
/// pressed in node: it tells the host it is open about every second and that it closed at once.
/// </summary>
[TestFixture]
public class TractorRollTurnCardTests
{
    /// <summary>The Status frame's tail bytes this adds, last.</summary>
    public const int TailBytes = 1 + 1 + 4 + 4 + 1 + 4 + 4 + 4;

    /// <summary>The bytes written after it: the 100 Hz control loop's delivered rate (f32, f32, f32, u8; official #1074).</summary>
    public const int ControlLoopBytes = 4 + 4 + 4 + 1;

    /// <summary>The installer lock (u8, u32, f32, f32), after the control loop's (<see cref="InstallerLockPageTests"/>).</summary>
    public const int InstallerLockBytes = InstallerLockPageTests.TailBytes;

    /// <summary>Every byte written after this card's.</summary>
    public const int AfterTractorTurn = ImplementGpsTowBetweenFrameTests.ForkTailBytes + ControlLoopBytes + InstallerLockBytes + InstallerLockPageTests.After;

    private static readonly StatusDto Base = Projector().BuildStatus();

    // on the card, turned round 2.4° left of exactly, the rear axle 12 cm right and 0.5 m back of the first spot, every
    // check met, the second way measured with 6.5 s to go
    private static readonly TractorRollTurnDto Second = new(2, 3, 1.234, 6.5, 127, -2.4, 0.12, -0.5);

    private static SceneProjector Projector()
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), udp, Substitute.For<INtripProfileService>(),
            Substitute.For<IFieldService>(), settings, Substitute.For<IVehicleProfileService>(), persist);
    }

    [Test]
    public void It_ends_the_Status_frame_s_tail_always_written()
    {
        var idle = new TractorRollTurnDto(0, 0, double.NaN, 0, 0, double.NaN, double.NaN, double.NaN);
        byte[] none = WireCodec.EncodeStatus(Base with { TractorRollTurn = idle }),
            with = WireCodec.EncodeStatus(Base with { TractorRollTurn = Second }),
            noService = WireCodec.EncodeStatus(Base);
        int at = with.Length - AfterTractorTurn - TailBytes;
        Assert.Multiple(() =>
        {
            Assert.That(with.Length, Is.EqualTo(none.Length), "always written");
            Assert.That(with[..at], Is.EqualTo(none[..at]), "every byte before it as before");
            Assert.That(with[at], Is.EqualTo(2), "started on the card");
            Assert.That(with[at + 1], Is.EqualTo(3), "the step");
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(with.AsSpan(at + 2)), Is.EqualTo(1.234f), "the first way's roll as sent");
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(with.AsSpan(at + 6)), Is.EqualTo(6.5f), "the seconds to go");
            Assert.That(with[at + 10], Is.EqualTo(127), "the checks");
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(with.AsSpan(at + 11)), Is.EqualTo(-2.4f));
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(with.AsSpan(at + 15)), Is.EqualTo(0.12f));
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(with.AsSpan(at + 19)), Is.EqualTo(-0.5f));
            // none looked at
            Assert.That(none[at..(at + 2)], Is.All.EqualTo(0));
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(none.AsSpan(at + 2)), Is.NaN);
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(none.AsSpan(at + 6)), Is.EqualTo(0f));
            Assert.That(none[at + 10], Is.EqualTo(0));
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(none.AsSpan(at + 11)), Is.NaN);
            // a host without the service (no provider: a rig's own backend), Sourcery on fork #674
            Assert.That(noService.Length, Is.EqualTo(none.Length));
            Assert.That(noService[at], Is.EqualTo(TractorRollTurnDto.NoService), "said as no service, not as none started");
            Assert.That(noService[(at + 1)..], Is.EqualTo(none[(at + 1)..]), "the rest as with none looked at");
            Assert.That(with[^AfterTractorTurn..], Is.EqualTo(none[^AfterTractorTurn..]), "the control loop's and the lock's bytes after it");
        });
    }

    [Test]
    public void The_page_reads_it_when_the_frame_has_it_and_nothing_from_an_older_host()
    {
        byte[] frame = WireCodec.EncodeStatus(Base with { TractorRollTurn = Second });
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("place=2 step=3 first=1.23 left=6.5 checks=127 off=-2.40 across=0.12 along=-0.50|"));
            Assert.That(RunTransport(frame[..^AfterTractorTurn]), Is.EqualTo("place=2 step=3 first=1.23 left=6.5 checks=127 off=-2.40 across=0.12 along=-0.50|"),
                "a host from before the control loop's bytes");
            Assert.That(RunTransport(frame[..^(AfterTractorTurn + TailBytes)]), Is.EqualTo("none|"), "a host from before it");
            Assert.That(RunTransport(frame[..^(AfterTractorTurn + 5)]), Is.EqualTo("none|"), "a frame cut short is not read as one");
        });
    }

    [Test]
    public void The_control_loop_s_rate_ends_the_tail_and_the_page_reads_it_only_when_the_frame_has_it()
    {
        // official #1074's fields: the fork writes them last of its tail, official right after DataQuality
        byte[] frame = WireCodec.EncodeStatus(Base with
        {
            TractorRollTurn = Second, ControlLoopHz = 99.5, ControlLoopTargetHz = 100, ControlLoopWorstMs = 23.25,
            ControlLoopStalled = true,
        });
        const string loop = "out('hz=' + s.controlLoopHz + ' target=' + s.controlLoopTargetHz + ' worst=' + s.controlLoopWorstMs"
            + " + ' stalled=' + s.controlLoopStalled + ' card=' + (t ? t.step : 'none') + '|');";
        Assert.Multiple(() =>
        {
            var upToLock = frame[..^(InstallerLockBytes + InstallerLockPageTests.After)];
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(upToLock.AsSpan(upToLock.Length - 13)), Is.EqualTo(99.5f));
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(upToLock.AsSpan(upToLock.Length - 9)), Is.EqualTo(100f));
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(upToLock.AsSpan(upToLock.Length - 5)), Is.EqualTo(23.25f));
            Assert.That(upToLock[^1], Is.EqualTo(1), "stalled");
            Assert.That(RunTransport(frame, loop), Is.EqualTo("hz=99.5 target=100 worst=23.25 stalled=true card=3|"));
            Assert.That(RunTransport(upToLock, loop), Is.EqualTo("hz=99.5 target=100 worst=23.25 stalled=true card=3|"),
                "a host from before the installer lock");
            Assert.That(RunTransport(frame[..^AfterTractorTurn], loop), Is.EqualTo("hz=0 target=0 worst=0 stalled=false card=3|"),
                "a host from before them");
            Assert.That(RunTransport(upToLock[..^5], loop), Is.EqualTo("hz=0 target=0 worst=0 stalled=false card=3|"),
                "a frame cut short in them is not read as them");
        });
    }

    [Test]
    public void Roll_Correction_and_Vehicle_Roll_open_the_card_and_Back_returns_where_it_came_from()
    {
        string run = RunCard("""
            press('rc-turn'); out(opened() + '\n');
            press('tt-back'); out(opened() + '\n');
            press('vc-rollturn'); out(opened() + '\n');
            press('tt-back'); out(opened() + '\n');
            press('vc-rollturn'); press('tt-x'); out(opened() + '\n');
            """);
        Assert.That(run.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "tractorturn ln-tools",
            "rollcorr ln-tools",
            "tractorturn ln-vehicle",
            "vehiclecfg ln-vehicle populated",
            "closed",
        }).AsCollection);
    }

    [Test]
    public void While_open_it_tells_the_host_about_every_second_and_once_when_it_closes()
    {
        string run = RunCard("""
            press('rc-turn');            // opening draws it: told at once
            at(400); frame();
            at(1000); frame();
            at(1500); frame();
            at(2100); frame();
            iHoldControl = false;        // another screen took control: it tells nothing
            at(4000); frame();
            iHoldControl = true;
            at(4200); frame();
            close(); frame(); frame();   // its ✕, another panel: closed, said once
            out(sent.join(' '));
            """);
        Assert.That(run, Is.EqualTo("roll.turnRound|watch@0 roll.turnRound|watch@1000 roll.turnRound|watch@2100 roll.turnRound|watch@4200 roll.turnRound|close@4200"));
    }

    [Test]
    public void The_button_is_both_ways_and_Cancel_shows_while_it_is_under_way()
    {
        string run = RunCard("""
            press('rc-turn');
            const ready = { place: 0, checks: 1 | 2 | 4 | 8 | 64, off: NaN, across: NaN, along: NaN };
            show('none', null);
            show('no service', { place: 255, step: 0, checks: 0, off: NaN, across: NaN, along: NaN }); press('tt-go');
            show('ready', { step: 0, ...ready }); press('tt-go');
            show('first way', { place: 2, step: 1, left: 6.2, ...ready }); press('tt-go');
            show('turned', { place: 2, step: 2, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 }); press('tt-go'); press('tt-cancel');
            show('in the wizard', { place: 1, step: 3, left: 0.4, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 });
            iHoldControl = false;
            show('looking', { place: 2, step: 2, first: 1.234, checks: 127, off: -2.4, across: 0.12, along: -0.12 }); press('tt-go'); press('tt-cancel');
            out('sent: ' + sent.filter(s => !s.startsWith('roll.turnRound|watch')).map(s => s.split('@')[0]).join(' '));
            """);
        Assert.That(run.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "none: [This AgOpenWeb does not send the roll zero by turning round: update it.] go=Zero by turning round disabled |",
            "no service: [This AgOpenWeb has no roll zero by turning round.] go=Zero by turning round disabled |",
            "ready: [Not started] go=Zero by turning round | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still",
            "first way: [Measuring the first way] go=Measuring the first way… 7 s disabled cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still",
            "turned: [First way measured: turn round] go=Turned round: measure the second way cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-ok=Turned 177.6° side=Pointing 2.4° left of turned round (5° at most) spot-ok=Rear axle from the first spot: 12 cm across (15 at most), 12 cm along (25 at most)",
            "in the wizard: [Under way in the steer wizard: Measuring the second way] go=Measuring the second way… 1 s disabled cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-ok=Turned 177.6° side=Pointing 2.4° left of turned round (5° at most) spot-ok=Rear axle from the first spot: 12 cm across (15 at most), 12 cm along (25 at most)",
            "looking: [First way measured: turn round] go=Turned round: measure the second way disabled cancel | c1-ok=RTK fixed c2-ok=The antennas' heading ($PAOGI, a dual receiver) c3-ok=Standing still"
                + " | turned-ok=Turned 177.6° side=Pointing 2.4° left of turned round (5° at most) spot-ok=Rear axle from the first spot: 12 cm across (15 at most), 12 cm along (25 at most)",
            "sent: roll.turnRound|start roll.turnRound|second roll.turnRound|cancel",
        }).AsCollection);
    }

    [Test]
    public void The_hint_says_what_to_do_and_the_zero_line_where_it_is_saved()
    {
        string run = RunCard("""
            press('rc-turn');
            for (const t of [{ step: 0 }, { step: 2, first: -0.456 }]) {
              statusBar = { tractorTurn: { place: 2, checks: 0, off: NaN, across: NaN, along: NaN, ...t } };
              frame(); out(text('tt-hint') + '\n');
            }
            out(text('tt-zero') + '\n');
            statusBar = { tractorTurn: { place: 1, step: 1, left: 6, checks: 0, off: NaN, across: NaN, along: NaN } };
            frame(); out(text('tt-zero') + '\n');
            // a run started in the steer wizard is not stopped by closing the card (Sourcery on fork #674)
            statusBar = { tractorTurn: { place: 1, step: 2, first: -0.456, checks: 0, off: NaN, across: NaN, along: NaN } };
            frame(); out(text('tt-hint'));
            """);
        Assert.That(run.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "Ground that looks level may not be. Stand still with the checks above green, mark where the rear wheels stand and press. Turn round, put the rear wheels on the marks swapped, stand still and press again. The roll is averaged 10 s each way and the zero is the mean of the two ways, so the ground's own roll cancels.",
            "First way: roll -0.46° as sent. Turn round and put the rear wheels on the marks, swapped (each wheel on the other's mark), until the turn and the spot are green, stand still and press. Keep this card open until both ways are measured: closing it stops.",
            "Roll zero in use: -0.71° A zero found here is saved with the vehicle profile at once: a message says if it could not be.",
            "Roll zero in use: -0.71° A zero found in the steer wizard is saved when the wizard ends.",
            "First way: roll -0.46° as sent. Turn round and put the rear wheels on the marks, swapped (each wheel on the other's mark), until the turn and the spot are green, stand still and press. Closing this card does not stop it: it goes on in the steer wizard.",
        }).AsCollection);
    }

    [Test]
    public void The_page_holds_the_buttons_and_the_card_and_draws_it_every_frame_with_the_map_beside_it()
    {
        var root = WwwRoot();
        var page = File.ReadAllText(Path.Combine(root, "index.html"));
        string Panel(string id, string end) => Slice(page, "<div id=\"" + id + "\"", end);
        var nav = File.ReadAllText(Path.Combine(root, "js", "left-nav.js"));
        var frame = File.ReadAllText(Path.Combine(root, "js", "frame.js"));
        Assert.Multiple(() =>
        {
            Assert.That(Panel("rollcorr", "</div>\n  </div>"), Does.Contain("id=\"rc-turn\""), "in Tools › Roll Correction");
            Assert.That(Panel("vc-tab-roll", "IMU position"), Does.Contain("id=\"vc-rollturn\""), "in Vehicle › Roll");
            Assert.That(Regex.Match(nav, @"const LN_NAV_PANELS = \[[^\]]*'tractorturn'").Success, Is.True, "a panel of the left menu");
            Assert.That(Regex.Match(nav, @"const NO_SCRIM = new Set\(\[[^\]]*'tractorturn'").Success, Is.True,
                "no scrim: the map shows while the tractor is turned round");
            Assert.That(Slice(frame, "renderRollCorr();", "\n  } catch"), Does.Contain("renderTractorTurn();"),
                "every frame, open or not (it says when it closed)");
        });
    }

    [Test]
    public void Opened_by_the_left_menu_s_own_lnOpen_it_leaves_the_map_free()
    {
        // Sourcery on fork #674: the set's entry was read, not what lnOpen does with it. js/left-nav.js's lnOpen and its
        // two sets in node, the elements fakes that keep their classes (lnCloseAll takes every 'open' off, as it does).
        var nav = File.ReadAllText(Path.Combine(WwwRoot(), "js", "left-nav.js"));
        var script = new StringBuilder("""
            const out = v => process.stdout.write(String(v));
            const els = {};
            const el = id => els[id] ??= { id, classList: { s: new Set(), add(c) { this.s.add(c); }, contains(c) { return this.s.has(c); } } };
            globalThis.document = { getElementById: el };
            let abFlow = null;
            const abCancel = () => {};
            const lnCloseAll = () => { for (const e of Object.values(els)) e.classList.s.delete('open'); };
            const transport = { send() {} };
            const lnScrim = el('ln-scrim');

            """);
        script.AppendLine(Slice(nav, "const NO_SCRIM = ", ";\n"));
        script.AppendLine(Slice(nav, "const LIST_PANELS = ", ");\n"));
        script.AppendLine(Slice(nav, "function lnOpen(", "\n}\n"));
        script.AppendLine("""
            for (const [id, by] of [['rollcorr', 'ln-tools'], ['tractorturn', 'ln-tools'], ['vehiclecfg', 'ln-vehicle'], ['tractorturn', 'ln-vehicle']]) {
              lnOpen(id, by);
              out(id + ' ' + by + ': ' + (el(id).classList.contains('open') ? 'open' : 'closed')
                + ', scrim ' + (lnScrim.classList.contains('open') ? 'on' : 'off') + '\n');
            }
            """);
        Assert.That(Node(script.ToString()), Is.EqualTo(
            "rollcorr ln-tools: open, scrim on\n" +
            "tractorturn ln-tools: open, scrim off\n" +
            "vehiclecfg ln-vehicle: open, scrim on\n" +
            "tractorturn ln-vehicle: open, scrim off\n"), "the map shows and takes taps while the tractor is turned round");
    }

    // transport.js in node: a Hello, then the Status frame; prints the card's tail.
    private static string RunTransport(byte[] status, string? show = null)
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
              onStatusBar: s => { const t = s.tractorTurn, f = v => Number.isNaN(v) ? 'NaN' : v.toFixed(2);
                {{show ?? "out((t ? 'place=' + t.place + ' step=' + t.step + ' first=' + f(t.first) + ' left=' + t.left + ' checks=' + t.checks + ' off=' + f(t.off) + ' across=' + f(t.across) + ' along=' + f(t.along) : 'none') + '|');"}} },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(status)}}');
            """);
        return Node(script.ToString());
    }

    // The card in node: its markup is index.html's #tractorturn (an id it does not hold throws, as in a browser) with the
    // two buttons that open it; the card's code is js/hud-tools.js's, with the wizard's words (js/wizards.js) and
    // drawRollTurnBox (js/network.js); lnOpen, lnCloseAll, transport and the clock are fakes that say what they were
    // given. Then body.
    private static string RunCard(string body)
    {
        var root = WwwRoot();
        var page = File.ReadAllText(Path.Combine(root, "index.html"));
        var markup = Slice(page, "<div id=\"tractorturn\"", "<!-- Diagnostic chart cards");
        var hud = File.ReadAllText(Path.Combine(root, "js", "hud-tools.js"));
        var wizards = File.ReadAllText(Path.Combine(root, "js", "wizards.js"));
        var network = File.ReadAllText(Path.Combine(root, "js", "network.js"));
        var script = new StringBuilder("""
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const out = v => process.stdout.write(String(v));
            let iHoldControl = true, statusBar = { tractorTurn: null }, config = { roll: { rollZero: -0.71 } }, nowMs = 0;
            const sent = [], open = new Set();
            let lastOpen = '', populated = false;
            globalThis.performance = { now: () => nowMs };
            const transport = { send: s => sent.push(s + '@' + nowMs) };
            const lnCloseAll = () => { open.clear(); lastOpen = 'closed'; };
            const lnOpen = (id, nav, onOpen) => { open.clear(); open.add(id); lastOpen = id + ' ' + nav; populated = false; if (onOpen) onOpen(); };
            const populateVehicleCfg = () => { populated = true; };
            const renderRollCorr = () => {};
            const els = {};
            const el = (id, hidden) => els[id] = { id, textContent: '', hidden: !!hidden, style: {}, dataset: {}, handlers: {},
              addEventListener(type, fn) { this.handlers[type] = fn; },
              classList: { s: new Set(), id, toggle(c, on) { (on ?? !this.s.has(c)) ? this.s.add(c) : this.s.delete(c); },
                contains(c) { return c === 'open' ? open.has(this.id) : this.s.has(c); } } };

            """);
        script.AppendLine("const MARKUP = " + System.Text.Json.JsonSerializer.Serialize(markup) + ";");
        script.AppendLine("""
            for (const m of MARKUP.matchAll(/id="([^"]+)"[^>]*?(hidden)?>/g)) el(m[1], m[2]);
            el('rc-turn'); el('vc-rollturn');
            globalThis.document = { getElementById: id => { if (!els[id]) throw new Error('no element ' + id); return els[id]; } };

            """);
        script.AppendLine(Slice(network, "const RT_HEARD = ", ";\n"));
        script.AppendLine(Slice(network, "const RT_BAR_DEG = ", ";"));
        script.AppendLine(Slice(network, "const RT_VIEW_W = ", "\n}\n"));
        script.AppendLine(Slice(network, "function drawRollTurnBox(", "\n}\n"));
        script.AppendLine(Slice(wizards, "function tractorTurnTexts(", "\n}\n"));
        script.AppendLine(Slice(wizards, "function tractorTurnBox(", "\n}\n"));
        script.AppendLine(Slice(hud, "const TT_WATCH_MS = ", "\n}\n\n"));
        script.AppendLine("""
            const press = id => els[id].handlers.pointerdown({ stopPropagation() {}, preventDefault() {} });
            const at = ms => { nowMs = ms; };
            const frame = () => renderTractorTurn();
            const close = () => open.clear();
            const opened = () => lastOpen + (populated ? ' populated' : '');
            const text = id => els[id].textContent;
            const ok = id => els[id].classList.contains('rt-ok') ? '-ok' : els[id].classList.contains('rt-bad') ? '-bad' : '';
            const show = (name, t) => {
              statusBar = { tractorTurn: t };
              frame();
              const go = els['tt-go'];
              let s = name + ': [' + text('tt-step') + '] go=' + go.textContent
                + (go.classList.contains('disabled') ? ' disabled' : '') + (els['tt-cancel'].hidden ? '' : ' cancel') + ' |';
              if (!els['tt-checks'].hidden)
                for (const c of ['c1', 'c2', 'c3']) if (text('tt-' + c)) s += ' ' + c + ok('tt-' + c) + '=' + text('tt-' + c);
              if (!els['tt-turnbox'].hidden)
                s += ' | turned' + ok('tt-turned') + '=' + text('tt-turned') + ' side=' + text('tt-side')
                  + ' spot' + ok('tt-spot') + '=' + text('tt-spot');
              out(s + '\n');
            };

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
        var path = Path.Combine(Path.GetTempPath(), "aow-tractorcard-" + Guid.NewGuid().ToString("N") + ".js");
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
