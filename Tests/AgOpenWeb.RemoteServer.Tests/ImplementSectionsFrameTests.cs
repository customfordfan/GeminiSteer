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
/// Network IO › Implement GPS › <i>Sections and painting where it really is</i> on the screen (fork only): whether it is
/// on, whether the sections are placed by the implement's GPS now, and where that puts them against the model end the
/// Status frame's tail (u8, f32), read by <c>transport.js</c> only when the frame has them (the rule of fork #380,
/// <c>FieldCardFrameTests</c>); the card's line (<c>implGpsSectionsLine</c> in <c>js/network.js</c>) and its tick box,
/// drawn by <c>renderImplementGps</c>, are run in node.
/// </summary>
[TestFixture]
public class ImplementSectionsFrameTests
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

    // what the frame's tail has after them: Smart WAS's share with a section on and samples left out, not straight and
    // for the fix (f32, i32, i32; SmartWasFrameTests)
    private const int After = 12 + SteerTrimFrameTests.ToEnd;

    [Test]
    public void Where_the_sections_are_placed_is_five_bytes_of_the_Status_frame_s_tail_and_nothing_else()
    {
        byte[] model = Frame(Heard), following = Frame(Heard with { SectionsOn = true, SectionsByGps = true, SectionsAcrossM = -0.08 }),
            easing = Frame(Heard with { SectionsOn = false, SectionsByGps = false, SectionsAcrossM = 0.031 }),
            notRtk = Frame(Heard with { SectionsOn = true, SectionsWhy = 3 }),
            notRecent = Frame(Heard with { SectionsOn = true, SectionsWhy = 6 }),
            setNotUsed = Frame(Heard with { SectionsSet = true }),
            setFollowing = Frame(Heard with { SectionsSet = true, SectionsOn = true, SectionsByGps = true });
        int at = model.Length - 5 - After;
        Assert.Multiple(() =>
        {
            Assert.That(model.Length, Is.EqualTo(following.Length).And.EqualTo(easing.Length), "always written");
            Assert.That(model[..at], Is.EqualTo(following[..at]), "every byte before them as before");
            Assert.That(model[at], Is.EqualTo(0));
            Assert.That(BitConverter.ToSingle(model, at + 1), Is.EqualTo(0));
            Assert.That(following[at], Is.EqualTo(3), "on, and by its GPS");
            Assert.That(BitConverter.ToSingle(following, at + 1), Is.EqualTo(-0.08f));
            Assert.That(easing[at], Is.EqualTo(0));
            Assert.That(BitConverter.ToSingle(easing, at + 1), Is.EqualTo(0.031f));
            Assert.That(notRtk.Length, Is.EqualTo(model.Length), "why it is not followed: in the same byte");
            Assert.That(notRtk[at], Is.EqualTo(1 | 3 << 2), "on, and why in bits 2 to 4");
            Assert.That(notRecent[at], Is.EqualTo(1 | 6 << 2));
            // Sourcery on fork #654: the box showed the option in use, so ticked with a fixed tool it read unticked
            Assert.That(setNotUsed.Length, Is.EqualTo(model.Length), "the option as ticked: in the same byte");
            Assert.That(setNotUsed[at], Is.EqualTo(32), "ticked and not in use: bit 5 alone");
            Assert.That(setFollowing[at], Is.EqualTo(32 | 3));
        });
    }

    [Test]
    public void With_Implement_GPS_off_they_are_written_as_the_model_s()
    {
        byte[] off = Frame(null);
        Assert.That(off[^(5 + After)], Is.EqualTo(0));
        Assert.That(BitConverter.ToSingle(off, off.Length - 4 - After), Is.EqualTo(0));
    }

    [Test]
    public void The_page_reads_them_when_the_frame_has_them_and_goes_on_without_them_from_an_older_host()
    {
        byte[] frame = Frame(Heard with { SectionsOn = true, SectionsByGps = true, SectionsAcrossM = -0.08, TurnStep = 2 });
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("on=true gps=true across=-0.080 why=0 set=false step=2 roll=3.30|"));
            Assert.That(RunTransport(Frame(Heard with { SectionsOn = true, SectionsWhy = 5, SectionsAcrossM = 0.02 })),
                Is.EqualTo("on=true gps=false across=0.020 why=5 set=false step=0 roll=3.30|"), "why it is not followed");
            Assert.That(RunTransport(Frame(Heard with { SectionsSet = true })),
                Is.EqualTo("on=false gps=false across=0.000 why=0 set=true step=0 roll=3.30|"), "ticked, not in use");
            Assert.That(RunTransport(frame[..^(5 + After)]), Is.EqualTo("on=false gps=false across=0.000 why=0 set=false step=2 roll=3.30|"),
                "a host from before them: the model's place, and the rest of the frame read as before");
            Assert.That(RunTransport(Frame(null)), Is.EqualTo("off|"), "Implement GPS off: nothing to put them on");
        });
    }

    [Test]
    public void The_card_says_where_the_sections_are()
    {
        string shown = RunNetwork("""
            const show = g => {
              renderImplementGps({ implementGps: Object.assign({ listening: true, heard: true, rollZero: 0, lineWould: 0 }, g) });
              out(el('nio-impl-sections-line').textContent + '|');
            };
            show({ sectionsOn: false, sectionsByGps: false, sectionsAcross: 0 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: true, sectionsAcross: -0.08 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: true, sectionsAcross: 0.031 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: true, sectionsAcross: 0.002 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: false, sectionsAcross: -0.05, sectionsWhy: 3 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: false, sectionsAcross: 0, sectionsWhy: 1 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: false, sectionsAcross: 0, sectionsWhy: 2 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: false, sectionsAcross: 0, sectionsWhy: 3 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: false, sectionsAcross: 0, sectionsWhy: 4 });
            show({ sectionsSet: true, sectionsOn: true, sectionsByGps: false, sectionsAcross: 0, sectionsWhy: 6 });
            show({ sectionsOn: false, sectionsByGps: false, sectionsAcross: 0.04 });
            show({ sectionsSet: true, sectionsOn: false, sectionsByGps: false, sectionsAcross: 0, trailed: false });
            show({ sectionsSet: true, sectionsOn: false, sectionsByGps: false, sectionsAcross: 0, trailed: true });
            show({ sectionsSet: false, sectionsOn: true, sectionsByGps: true, sectionsAcross: 0 });
            """);
        // every line ends with '|', so the last piece is empty; the empty lines in between are real (nothing said)
        Assert.That(shown.Split('|')[..^1], Is.EqualTo(new[]
        {
            "",
            "Sections and painting by its GPS: 8 cm left of the model",
            "Sections and painting by its GPS: 3 cm right of the model",
            "Sections and painting by its GPS: on the model",
            "Sections going back to the model's place: 5 cm left of the model; a receiver is not RTK fixed",
            "Sections and painting by the model: no position from its GPS for 2 s",
            "Sections and painting by the model: no pose of the implement",
            "Sections and painting by the model: a receiver is not RTK fixed",
            "Sections and painting by the model: the tractor's fix is on old corrections or held since RTK was lost",
            "Sections and painting by the model: no fix of both receivers at the same instant in the last second",
            "Sections going back to the model's place: 4 cm right of the model",
            // a fixed tool: kept and not used
            "Not used: the tool is not a trailed one",
            "",
            "Sections and painting by its GPS: on the model",
        }).AsCollection);
    }

    // Couto da Ribeira, 8 Dec 2026: the implement's receiver on plain GPS after an NTRIP drop was drawn 1.5 m aside. The
    // host now sends no pose and "not_rtk"; the card says why in words, with the dot yellow (heard, not drawn).
    [Test]
    public void The_card_says_an_implement_with_no_RTK_is_not_drawn()
    {
        string shown = RunNetwork("""
            renderImplementGps({ implementGps: { listening: true, heard: true, hasPose: false, why: 'not_rtk', fixQuality: 1,
              sender: '192.168.5.126', sentence: 'PAOGI', rateHz: 10, sats: 30, age: 240, rollZero: 0, lineWould: 0 } });
            out(el('nio-impl-why').hidden + ' / ' + el('nio-impl-why').textContent + ' / ' + el('nio-impl-dot').style.background);
            """);
        Assert.That(shown, Is.EqualTo("false / The implement's receiver has no RTK (its corrections are not arriving): not drawn,"
            + " its place is metres out / #eab308"));
    }

    // transport.js in node: a Hello, then the Status frame; prints where the implement's sections are placed and its raw roll.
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
              onStatusBar: s => { const g = s.implementGps; out(g ? 'on=' + g.sectionsOn + ' gps=' + g.sectionsByGps
                + ' across=' + g.sectionsAcross.toFixed(3) + ' why=' + g.sectionsWhy + ' set=' + g.sectionsSet + ' step=' + g.turnStep + ' roll=' + g.rollRaw.toFixed(2) + '|' : 'off|'); },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(status)}}');
            """);
        return Node(script.ToString());
    }

    // The whole js/network.js in node on a stub page: every element asked for by its id is made the first time (its
    // listeners kept, to be pressed), the screen holds control, sent commands are kept in sent; then body.
    // before: run ahead of network.js (the page as it finds it when it loads).
    private static string RunNetwork(string body, string before = "")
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
            let iHoldControl = true, statusBar = null;

            """);
        script.AppendLine(before);
        script.AppendLine(js);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-implsect-" + Guid.NewGuid().ToString("N") + ".js");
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
