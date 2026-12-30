// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The implement's roll zero by turning round on the screen (fork only; a tester's seed drill with no level ground,
/// 8 Dec 2026). Where it is (its step, the first way's roll, the seconds to go), then its card's live checks, turn and spot
/// (the same tester: with no marks on the ground, how does he know he is within 5°?) end the Status frame's tail, as a
/// field added to a frame goes last and is read only when the frame has it (the rule of fork #380,
/// <c>FieldCardFrameTests</c>): the ImplementGps block is not grown. <c>transport.js</c>, the card's words
/// (<c>implGpsTurnTexts</c> in <c>js/network.js</c>), the card drawn (<c>renderRollTurn</c>, and Network IO's line,
/// <c>renderImplementGps</c>) and its buttons pressed are run in node.
/// </summary>
[TestFixture]
public class ImplementRollTurnZeroFrameTests
{
    private static StatusDto Base()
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
            Substitute.For<ISmartWasCalibrationService>(), udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist).BuildStatus();
    }

    private static readonly ImplementGpsDto Heard = new(true, "", "192.168.5.130", "PAOGI", true, 10, 4, 30, 0.8, true, 0,
        10, 3.3, 3.17, false, 0, 0, 0, double.NaN, "", 0, "ImplementGps/ImplementGps_2026-12-08.csv", 400,
        2.5, 0.75, false, 0.13, 3, true);

    private static byte[] Frame(ImplementGpsDto? g) => ImplementGpsTowBetweenFrameTests.WithoutReceiverFix(WireCodec.EncodeStatus(Base() with { ImplementGps = g }), g != null);

    // what the frame's tail has after them: where the sections are placed (u8, f32; ImplementSectionsFrameTests), then
    // Smart WAS's share with a section on and samples left out, not straight and for the fix (f32, i32, i32;
    // SmartWasFrameTests)
    private const int After = 5 + 12 + SteerTrimFrameTests.ToEnd;

    // the live part: every check met, turned 177.6° (2.4° left of turned round), 0.12 m right and 1.5 m back of the first spot
    private static readonly ImplementGpsDto Live = Heard with
    {
        TurnStep = 2, TurnFirstDeg = 3.31, TurnChecks = 127, TurnOffRoundDeg = -2.4, TurnApartAcrossM = 0.12, TurnApartAlongM = -1.5,
    };

    [Test]
    public void Its_step_first_way_and_seconds_left_then_its_card_s_checks_turn_and_spot_are_in_the_Status_frame_s_tail()
    {
        byte[] idle = Frame(Heard), waiting = Frame(Heard with { TurnStep = 2, TurnFirstDeg = 3.31, TurnSecondsLeft = 0 }),
            measuring = Frame(Heard with { TurnStep = 3, TurnFirstDeg = 3.31, TurnSecondsLeft = 6.5 }), live = Frame(Live);
        int at = idle.Length - 22 - After, card = idle.Length - 13 - After;

        Assert.Multiple(() =>
        {
            Assert.That(idle.Length, Is.EqualTo(waiting.Length).And.EqualTo(measuring.Length).And.EqualTo(live.Length), "always written");
            Assert.That(idle[..at], Is.EqualTo(measuring[..at]), "every byte before them as before");
            Assert.That(idle[at], Is.EqualTo(0));
            Assert.That(float.IsNaN(BitConverter.ToSingle(idle, at + 1)), Is.True, "no first way yet");
            Assert.That(waiting[at], Is.EqualTo(2));
            Assert.That(BitConverter.ToSingle(waiting, at + 1), Is.EqualTo(3.31f));
            Assert.That(measuring[at], Is.EqualTo(3));
            Assert.That(BitConverter.ToSingle(measuring, at + 5), Is.EqualTo(6.5f));
            // the card's live part, last
            Assert.That(idle[card], Is.EqualTo(0), "no checks given");
            Assert.That(float.IsNaN(BitConverter.ToSingle(idle, card + 1)), Is.True, "no turn before the first way");
            Assert.That(live[card], Is.EqualTo(127));
            Assert.That(BitConverter.ToSingle(live, card + 1), Is.EqualTo(-2.4f));
            Assert.That(BitConverter.ToSingle(live, card + 5), Is.EqualTo(0.12f));
            Assert.That(BitConverter.ToSingle(live, card + 9), Is.EqualTo(-1.5f));
        });
    }

    [Test]
    public void With_Implement_GPS_off_they_are_written_as_not_started()
    {
        byte[] off = Frame(null);
        int at = off.Length - 22 - After, card = off.Length - 13 - After;
        Assert.Multiple(() =>
        {
            Assert.That(off[at], Is.EqualTo(0));
            Assert.That(float.IsNaN(BitConverter.ToSingle(off, at + 1)), Is.True);
            Assert.That(BitConverter.ToSingle(off, at + 5), Is.EqualTo(0));
            Assert.That(off[card], Is.EqualTo(0));
            Assert.That(float.IsNaN(BitConverter.ToSingle(off, card + 1)), Is.True);
            Assert.That(float.IsNaN(BitConverter.ToSingle(off, card + 5)), Is.True);
            Assert.That(float.IsNaN(BitConverter.ToSingle(off, card + 9)), Is.True);
        });
    }

    [Test]
    public void The_page_reads_them_when_the_frame_has_them_and_goes_on_without_them_from_an_older_host()
    {
        byte[] frame = Frame(Live with { TurnStep = 3, TurnSecondsLeft = 6.5 });
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("step=3 first=3.31 left=6.5 checks=127 off=-2.40 across=0.12 along=-1.50 roll=3.30|"));
            Assert.That(RunTransport(frame[..^(13 + After)]), Is.EqualTo("step=3 first=3.31 left=6.5 checks=0 off=NaN across=NaN along=NaN roll=3.30|"),
                "a host from before the card: the step read, no checks and no turn");
            Assert.That(RunTransport(frame[..^(22 + After)]), Is.EqualTo("step=0 first=NaN left=0 checks=0 off=NaN across=NaN along=NaN roll=3.30|"),
                "a host from before them all: not started, and the rest of the frame read as before");
            Assert.That(RunTransport(Frame(null)), Is.EqualTo("off|"), "Implement GPS off: nothing to put them on");
        });
    }

    [Test]
    public void The_card_says_what_to_do_at_each_step()
    {
        string said = RunTexts("""
            for (const g of [{ turnStep: 0 }, { turnStep: 1, turnLeft: 7.2 }, { turnStep: 2, turnFirst: 3.314 },
                             { turnStep: 3, turnLeft: 0.4, turnFirst: 3.314 }]) {
              const t = implGpsTurnTexts(g);
              out(t.button + ' / ' + t.hint + '|');
            }
            """);
        var lines = said.Split('|', StringSplitOptions.RemoveEmptyEntries);
        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Length.EqualTo(4));
            Assert.That(lines[0], Does.StartWith("Zero by turning round / No level ground"));
            Assert.That(lines[1], Does.StartWith("Measuring the first way… 8 s / Keep still"));
            Assert.That(lines[2], Does.StartWith("Turned round: measure the second way / First way: roll 3.31° as sent. Turn round"));
            Assert.That(lines[3], Does.StartWith("Measuring the second way… 1 s / Keep still. First way: roll 3.31°"));
        });
    }

    [Test]
    public void With_one_antenna_the_card_says_each_way_is_driven_onto_the_spot()
    {
        // one antenna and an IMU (21 Dec 2026): the checks carry bit 128
        string said = RunTexts("""
            for (const g of [{ turnStep: 0, turnChecks: 128 }, { turnStep: 2, turnFirst: 3.314, turnChecks: 128 },
                             { turnStep: 2, turnFirst: 3.314, turnChecks: 0 }]) {
              const t = implGpsTurnTexts(g);
              out(t.hint + '|');
            }
            """);
        var lines = said.Split('|', StringSplitOptions.RemoveEmptyEntries);
        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Does.EndWith("With one antenna, drive the last 3 m straight forwards onto the spot each way: that drive gives the heading, and the IMU shows the implement did not turn."));
            Assert.That(lines[1], Does.Contain("Turn round and drive the last 3 m straight forwards onto the same spot"));
            Assert.That(lines[2], Does.Not.Contain("drive the last 3 m"), "two antennas: as before");
        });
    }

    [Test]
    public void The_card_shows_each_step_on_its_buttons_and_hint()
    {
        // renderRollTurn and Network IO's line, renderImplementGps, themselves (Sourcery on fork #651: the words were tested,
        // not what the card does with them)
        string shown = RunNetwork("""
            const show = () => {
              const b = el('rt-go'), c = el('rt-cancel'), level = el('nio-impl-zero');
              out(el('rt-step').textContent + ' / ' + b.textContent + ' / ' + (b.classList.contains('disabled') ? 'disabled' : 'enabled')
                + ' / Cancel ' + (c.hidden ? 'hidden' : 'shown' + (c.classList.contains('disabled') ? ', disabled' : ''))
                + ' / level ' + (level.classList.contains('disabled') ? 'disabled' : 'enabled')
                + ' / ' + el('rt-hint').textContent + ' / Network IO: ' + el('nio-impl-turnhint').textContent + '|');
            };
            const g = step => ({ implementGps: { listening: true, heard: false, turnStep: step, turnLeft: 7.2, turnFirst: 3.314,
              rollZero: 0.13, lineWould: 0 } });
            for (const step of [0, 1, 2, 3]) { const s = g(step); renderImplementGps(s); renderRollTurn(s); show(); }
            iHoldControl = false;   // a screen that only looks
            { const s = g(2); renderImplementGps(s); renderRollTurn(s); show(); }
            iHoldControl = true;
            renderRollTurn({ implementGps: null }); show();   // Implement GPS off
            """);
        var lines = shown.Split('|', StringSplitOptions.RemoveEmptyEntries);
        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Length.EqualTo(6));
            Assert.That(lines[0], Does.StartWith("Not started / Zero by turning round / enabled / Cancel hidden / level enabled / No level ground"));
            Assert.That(lines[0], Does.Contain("/ Network IO: No level ground: the card measures the roll"));
            // the level-ground zero waits while it is under way: its end puts its own zero over it (Sourcery on fork #651)
            Assert.That(lines[1], Does.StartWith("Measuring the first way / Measuring the first way… 8 s / disabled / Cancel shown / level disabled / Keep still"));
            Assert.That(lines[1], Does.EndWith("/ Network IO: Measuring the first way… 8 s"), "Network IO says where it is");
            Assert.That(lines[2], Does.StartWith("First way measured: turn round / Turned round: measure the second way / enabled / Cancel shown / level disabled / First way: roll 3.31° as sent."));
            Assert.That(lines[3], Does.StartWith("Measuring the second way / Measuring the second way… 8 s / disabled / Cancel shown / level disabled / Keep still. First way: roll 3.31°"));
            Assert.That(lines[4], Does.StartWith("First way measured: turn round / Turned round: measure the second way / disabled / Cancel shown, disabled / level disabled /"));
            Assert.That(lines[5], Does.StartWith("Implement GPS is off: switch it on in Network IO. / Zero by turning round / disabled / Cancel hidden"));
        });
    }

    [Test]
    public void The_card_shows_the_checks_then_the_turn_and_the_spot_as_they_are_made()
    {
        // a tester with no marks on the ground asked how he would know he was within 5° (8 Dec 2026): the bits the host
        // sends (RollTurnZero.Checks) as ticks and crosses, the turn in degrees, the bar's pin and the spot
        string shown = RunNetwork("""
            const mark = id => el(id).classList.contains('rt-ok') ? '✓' : el(id).classList.contains('rt-bad') ? '✗' : '?';
            const row = id => el(id).textContent ? mark(id) + ' ' + el(id).textContent : '';
            const show = what => {
              const box = el('rt-turnbox');
              out(what + ': ' + [row('rt-c1'), row('rt-c2'), row('rt-c3')].filter(x => x).join('; ')
                + (box.hidden ? ' / no turn' : ' / ' + mark('rt-turned') + ' ' + el('rt-turned').textContent
                  + ' / ' + el('rt-side').textContent + ' / pin ' + el('rt-pin').style.left
                  + (el('rt-pin').classList.contains('rt-bad') ? ' red' : ' green') + ' / ' + row('rt-spot'))
                + ' / ' + el('rt-hint').textContent.split('. ')[0] + '\n');
            };
            const g = (step, checks, more) => ({ implementGps: Object.assign({ listening: true, heard: true, turnStep: step, turnLeft: 0,
              turnFirst: NaN, rollZero: 0.13, turnChecks: checks, turnOff: NaN, turnAcross: NaN, turnAlong: NaN }, more) });
            renderRollTurn(g(0, 0)); show('silent');
            renderRollTurn(g(0, 1 | 4 | 64)); show('float, no speed');
            renderRollTurn(g(0, 1 | 2 | 4 | 8)); show('no roll');
            renderRollTurn(g(0, 1 | 2 | 4 | 8 | 64)); show('ready');
            renderRollTurn(g(2, 1 | 2 | 4 | 8 | 64, { turnFirst: 3.314, turnOff: 171.5, turnAcross: 0.3, turnAlong: -6.2 })); show('not yet turned');
            renderRollTurn(g(2, 1 | 2 | 4 | 8 | 16 | 32 | 64, { turnFirst: 3.314, turnOff: -2.44, turnAcross: 0.123, turnAlong: -1.46 })); show('turned round');
            renderRollTurn(g(2, 1 | 2 | 4 | 8 | 32 | 64, { turnFirst: 3.314, turnOff: 7.5, turnAcross: -0.14, turnAlong: 4.9 })); show('too far right');
            """);
        Assert.That(shown.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "silent: ✗ The implement's GPS is not heard / no turn / No level ground: lift the implement and stand still with the checks above green, then press",
            "float, no speed: ✗ RTK fixed; ✓ The antennas' heading ($PAOGI, a dual receiver); ✗ Standing still / no turn / No level ground: lift the implement and stand still with the checks above green, then press",
            "no roll: ✗ RTK fixed, but no roll in its sentences; ✓ The antennas' heading ($PAOGI, a dual receiver); ✓ Standing still / no turn / No level ground: lift the implement and stand still with the checks above green, then press",
            "ready: ✓ RTK fixed; ✓ The antennas' heading ($PAOGI, a dual receiver); ✓ Standing still / no turn / No level ground: lift the implement and stand still with the checks above green, then press",
            "not yet turned: ✓ RTK fixed; ✓ The antennas' heading ($PAOGI, a dual receiver); ✓ Standing still / ✗ Turned 8.5° / "
                + "Pointing 171.5° right of turned round (5° at most) / pin 100.0% red / "
                + "✗ From the first spot: 30 cm across (15 at most), 6.2 m along (5 at most) / First way: roll 3.31° as sent",
            "turned round: ✓ RTK fixed; ✓ The antennas' heading ($PAOGI, a dual receiver); ✓ Standing still / ✓ Turned 177.6° / "
                + "Pointing 2.4° left of turned round (5° at most) / pin 43.9% green / "
                + "✓ From the first spot: 12 cm across (15 at most), 1.5 m along (5 at most) / First way: roll 3.31° as sent",
            "too far right: ✓ RTK fixed; ✓ The antennas' heading ($PAOGI, a dual receiver); ✓ Standing still / ✗ Turned 172.5° / "
                + "Pointing 7.5° right of turned round (5° at most) / pin 68.8% red / "
                + "✓ From the first spot: 14 cm across (15 at most), 4.9 m along (5 at most) / First way: roll 3.31° as sent",
        }).AsCollection);
    }

    [Test]
    public void The_card_shows_the_first_spot_in_a_top_view_without_wheels()
    {
        // Renato, 22 Dec 2026: the turn has its bar, the spot only two numbers. The implement's point compared is its
        // centre line at the antenna, 5 m along at most: no wheels or marks, its room 0.3 m across and 10 m along
        // (RollTurnSpotViewTests draws the tractor's)
        string shown = RunNetwork("""
            const g = (checks, off, across, along) => ({ implementGps: { listening: true, heard: true, turnStep: 2, turnLeft: 0,
              turnFirst: 3.314, rollZero: 0.13, turnChecks: checks, turnOff: off, turnAcross: across, turnAlong: along } });
            const show = what => out(what + ': ' + (el('rt-turnbox').hidden || el('rt-view').hidden ? 'no view' : el('rt-dir').textContent + ' | '
              + el('rt-vscale').textContent + ' | marks ' + (el('rt-vm1').hidden ? 'hidden' : 'shown')
              + ' | wheels ' + (el('rt-vw1').hidden ? 'hidden' : 'shown') + ' | body ' + el('rt-vbody').style.width
              + ' | point ' + (el('rt-vdot').classList.contains('rt-ok') ? 'green' : 'red')) + '\n');
            renderRollTurn(g(1 | 2 | 4 | 8 | 64, NaN, NaN, NaN)); show('first way');
            renderRollTurn(g(1 | 2 | 4 | 8 | 16 | 64, -2, 0.3, 3)); show('turned round');
            renderRollTurn(g(1 | 2 | 4 | 8 | 16 | 32 | 64, 1, -0.12, 0.4)); show('on the spot');
            """);
        Assert.That(shown.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "first way: no view",
            "turned round: The first spot: 3.0 m ahead, 40 cm right | Grid 5 m | marks hidden | wheels hidden | body 3.0px | point red",
            "on the spot: The first spot: 40 cm ahead, 13 cm left | Grid 5 m | marks hidden | wheels hidden | body 3.0px | point green",
        }).AsCollection);
    }

    [Test]
    public void The_button_starts_then_measures_the_second_way()
    {
        // the handlers network.js puts on the card's buttons, pressed (Sourcery on fork #651: a pattern in the file was
        // tested); what the host does with the commands goes through the wiring's door in ImplementRollTurnZeroServiceTests
        string sent = RunNetwork("""
            const press = id => el(id).listeners.pointerdown.forEach(f => f({ stopPropagation() {} }));
            const tell = what => { out(what + ': ' + (sent.join(',') || 'nothing') + '\n'); sent.length = 0; };
            statusBar = { implementGps: { turnStep: 0 } };
            press('nio-impl-turn'); tell('Network IO');
            for (const step of [0, 1, 2, 3]) { statusBar = { implementGps: { turnStep: step } }; press('rt-go'); tell('step ' + step); }
            press('rt-cancel'); tell('Cancel');
            for (const step of [2, 0]) { statusBar = { implementGps: { turnStep: step, rollRaw: 1.234 } }; press('nio-impl-zero'); tell('level, step ' + step); }
            statusBar = { implementGps: null }; press('rt-go'); tell('Implement GPS off');
            press('rt-back'); tell('Back'); press('rt-x'); tell('Close');
            iHoldControl = false;
            for (const step of [0, 2]) { statusBar = { implementGps: { turnStep: step } }; press('rt-go'); tell('looking, step ' + step); }
            press('rt-cancel'); tell('looking, Cancel');
            press('nio-impl-turn'); tell('looking, Network IO');
            """);
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var nav = File.ReadAllText(Path.Combine(WwwRoot(), "js", "left-nav.js"));
        var frame = File.ReadAllText(Path.Combine(WwwRoot(), "js", "wizards.js"));
        Assert.Multiple(() =>
        {
            Assert.That(sent.Split('\n', StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
            {
                "Network IO: open rollturn",                      // Network IO's button opens the card
                "step 0: implGps.rollZeroTurn|start",
                "step 1: nothing",                                // measuring the first way
                "step 2: implGps.rollZeroTurn|second",            // turned round
                "step 3: nothing",                                // measuring the second way
                "Cancel: implGps.rollZeroTurn|cancel",
                "level, step 2: nothing",                         // the zero on level ground waits while it is under way
                "level, step 0: config.set|conn.implementGpsRollZero:1.23",
                "Implement GPS off: nothing",
                "Back: open networkio",
                "Close: close all",
                "looking, step 0: nothing",                       // a screen without control sends nothing
                "looking, step 2: nothing",
                "looking, Cancel: nothing",
                "looking, Network IO: open rollturn",             // but sees the card
            }).AsCollection);
            Assert.That(html, Does.Contain("id=\"rollturn\"").And.Contain("id=\"rt-go\"").And.Contain("id=\"rt-cancel\"")
                .And.Contain("id=\"nio-impl-turn\"").And.Not.Contain("nio-impl-turnstop"));
            // RunNetwork's page makes any element asked for, so every id the card's drawing asks for is looked for in the
            // page itself: one left out of index.html throws there in a browser (Sourcery on fork #653)
            var network = File.ReadAllText(Path.Combine(WwwRoot(), "js", "network.js"));
            int from = network.IndexOf("function renderRollTurn(", StringComparison.Ordinal);
            int to = network.IndexOf("\n}\n", from, StringComparison.Ordinal);
            var ids = System.Text.RegularExpressions.Regex.Matches(network[from..to], @"'(rt-[a-z0-9-]+)'")
                .Select(m => m.Groups[1].Value).Distinct()
                .Where(id => !network[from..to].Contains($"toggle('{id}'", StringComparison.Ordinal)).ToList();   // not its classes
            // and the checks, turn and spot it draws with drawRollTurnBox('rt-', ...), each element asked for by its suffix
            // (the steer wizard's Roll step draws its own with 'wz-rt-': TractorRollTurnFrameTests)
            int box = network.IndexOf("function drawRollTurnBox(", StringComparison.Ordinal);
            int boxEnd = network.IndexOf("\n}\n", box, StringComparison.Ordinal);
            ids.AddRange(System.Text.RegularExpressions.Regex.Matches(network[box..boxEnd], @"\b(?:el|set|mark|row)\('([a-z0-9]+)'")
                .Select(m => "rt-" + m.Groups[1].Value).Distinct());
            Assert.That(ids, Has.Count.GreaterThanOrEqualTo(14), "the drawing's ids found");
            Assert.That(ids.Where(id => !html.Contains($"id=\"{id}\"")), Is.Empty, "ids renderRollTurn asks for that the page lacks");
            // a sub-panel of Network IO with no scrim (the map shows while the implement is turned round), drawn every frame
            Assert.That(nav, Does.Match(@"LN_NAV_PANELS = \[[^\]]*'rollturn'").And.Match(@"NO_SCRIM = new Set\(\[[^\]]*'rollturn'"));
            Assert.That(frame, Does.Contain("if (rtPanel.classList.contains('open')) renderRollTurn(statusBar);"));
        });
    }

    // transport.js in node: a Hello, then the Status frame; prints the implement's turn-round fields and its raw roll.
    private static string RunTransport(byte[] status)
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
              onStatusBar: s => { const g = s.implementGps, f = v => Number.isNaN(v) ? 'NaN' : v.toFixed(2);
                out(g ? 'step=' + g.turnStep + ' first=' + f(g.turnFirst) + ' left=' + g.turnLeft + ' checks=' + g.turnChecks
                  + ' off=' + f(g.turnOff) + ' across=' + f(g.turnAcross) + ' along=' + f(g.turnAlong) + ' roll=' + g.rollRaw.toFixed(2) + '|' : 'off|'); },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(status)}}');
            """);
        return Node(script.ToString());
    }

    // implGpsTurnTexts from js/network.js in node, tr() filling in the values as i18n.js does in English.
    private static string RunTexts(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "network.js"));
        int fn = js.IndexOf("function implGpsTurnTexts(g)", StringComparison.Ordinal);
        Assert.That(fn, Is.GreaterThanOrEqualTo(0), "network.js has no implGpsTurnTexts");
        int i = js.IndexOf('{', fn), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        var script = new StringBuilder("""
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const out = v => process.stdout.write(String(v));

            """);
        // the checks' bits it reads (RT_BYDRIVE: one antenna)
        int bits = js.IndexOf("const RT_HEARD = ", StringComparison.Ordinal);
        Assert.That(bits, Is.GreaterThanOrEqualTo(0), "network.js has no RT_HEARD");
        script.AppendLine(js[bits..(js.IndexOf(";\n", bits, StringComparison.Ordinal) + 1)]);
        script.AppendLine(js[fn..(i + 1)]);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    // The whole js/network.js in node on a stub page: every element asked for by its id is made the first time (its
    // listeners kept, to be pressed), the screen holds control, sent commands are kept in sent; then body.
    private static string RunNetwork(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "network.js"));
        var script = new StringBuilder("""
            const els = {};
            const el = id => els[id] ??= { id, textContent: '', value: '', checked: false, hidden: false, style: {}, dataset: {},
              classList: { s: new Set(), toggle(c, on) { (on ?? !this.s.has(c)) ? this.s.add(c) : this.s.delete(c); },
                add(c) { this.s.add(c); }, remove(c) { this.s.delete(c); }, contains(c) { return this.s.has(c); } },
              listeners: {}, addEventListener(t, f) { (this.listeners[t] ??= []).push(f); },
              querySelector(q) { return el(id + ' ' + q); }, querySelectorAll() { return []; }, appendChild() {}, replaceChildren() {},
              setAttribute() {}, removeAttribute() {}, getAttribute() { return null; }, closest() { return null; }, focus() {}, blur() {} };
            globalThis.document = { getElementById: el, querySelector: q => el(q), querySelectorAll: () => [], addEventListener() {},
              createElement: t => el('new ' + t + Math.random()), activeElement: null, body: el('body') };
            globalThis.window = globalThis;
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = () => 0;
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const out = v => process.stdout.write(String(v));
            const sent = [];
            const transport = { send: m => sent.push(m) };
            const cfgSend = (key, v) => sent.push('config.set|' + key + ':' + v);
            // the card drawn as it opens; Network IO's own drawing is not these tests'
            const lnOpen = (id, nav, onOpen) => { sent.push('open ' + id); if (id === 'rollturn') onOpen(); };
            const lnCloseAll = () => sent.push('close all');
            let iHoldControl = true, statusBar = null;

            """);
        script.AppendLine(js);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-implturn-" + Guid.NewGuid().ToString("N") + ".js");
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
