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
/// Each implement's own steer angle in work (fork only): what Smart WAS learned of it and the angle added now end the
/// Status frame's tail (u8, i32, f32, f32, i32, u8, f32), the tool's setting the Config frame's (f64), each read by
/// <c>transport.js</c> only when the frame has it; the Smart WAS panel shows the implement's card while the readings are
/// told apart, and Apply is offered on the tractor's zero, which its angle comes with.
/// </summary>
[TestFixture]
public class SteerTrimFrameTests
{
    /// <summary>The Status frame's tail bytes this adds.</summary>
    public const int TailBytes = 1 + 4 + 4 + 4 + 4 + 1 + 4;

    /// <summary>Its bytes and what the tail holds after them, to the frame's end: the session's count and the tractor's
    /// roll zero card (<see cref="SessionCountFrameTests"/>, <see cref="TractorRollTurnCardTests"/>).</summary>
    public const int ToEnd = TailBytes + SessionCountFrameTests.ToEnd;

    private static SceneProjector Projector(ConfigurationStore config, SmartWasSnapshot snap)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        var smartWas = Substitute.For<ISmartWasCalibrationService>();
        smartWas.GetSnapshot().Returns(snap);
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer, smartWas, udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist);
    }

    private static readonly SmartWasSnapshot Split = new()
    {
        IsCollecting = true, SampleCount = 420, Median = 0.15, RecommendedOffset = -0.15, Confidence = 80,
        HasValidCalibration = true, Splits = true, WorkSampleCount = 760, WorkMedian = 1.55, RecommendedTrim = 1.4,
        TrimConfidence = 77, HasValidTrim = true, Settling = 31,
    };

    private static StatusDto Status()
    {
        var p = Projector(new ConfigurationStore(), Split);
        p.SteerTrimProvider = () => (2, 1.25);
        return p.BuildStatus();
    }

    [Test]
    public void What_Smart_WAS_learned_and_the_angle_added_now_come_before_the_session_s_count()
    {
        var status = Status();
        Assert.That(status.SteerTrim, Is.EqualTo(new SteerTrimDto(true, true, 760, 1.4, 77, 31, 2, 1.25)),
            "from the snapshot and the service");

        byte[] frame = WireCodec.EncodeStatus(status), none = WireCodec.EncodeStatus(status with { SteerTrim = null });
        int at = frame.Length - ToEnd;
        Assert.Multiple(() =>
        {
            Assert.That(none.Length, Is.EqualTo(frame.Length), "always written");
            Assert.That(frame[..at], Is.EqualTo(none[..at]), "every byte before them as before");
            Assert.That(frame[at], Is.EqualTo(3), "told apart, and an angle to apply");
            Assert.That(BitConverter.ToInt32(frame, at + 1), Is.EqualTo(760));
            Assert.That(BitConverter.ToSingle(frame, at + 5), Is.EqualTo(1.4f));
            Assert.That(BitConverter.ToSingle(frame, at + 9), Is.EqualTo(77f));
            Assert.That(BitConverter.ToInt32(frame, at + 13), Is.EqualTo(31));
            Assert.That(frame[at + 17], Is.EqualTo(2), "in work now");
            Assert.That(BitConverter.ToSingle(frame, at + 18), Is.EqualTo(1.25f), "the angle added now, its last");
            Assert.That(none[at..(at + TailBytes)], Is.All.EqualTo(0), "none: not told apart, nothing added");
        });
    }

    [Test]
    public void The_page_reads_them_when_the_frame_has_them_and_nothing_from_an_older_host()
    {
        byte[] frame = WireCodec.EncodeStatus(Status());
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame, status: true),
                Is.EqualTo("splits=true valid=true n=760 trim=1.40 conf=77 settling=31 now=2 added=1.25 nofix=0|"));
            Assert.That(RunTransport(frame[..^ToEnd], status: true), Is.EqualTo("none nofix=0|"),
                "a host from before it: not known, and Smart WAS's own read as before");
        });
    }

    // After it, the machine pictures (MachinePictureFrameTests): two empty strings and no pack, 12 bytes; then the XTE
    // display filter's two f64 (XteDisplayFilterTests).
    private const int PicturesTail = 12 + XteDisplayFilterTests.ToEnd;

    [Test]
    public void The_tools_setting_is_the_eight_bytes_before_the_machine_pictures()
    {
        var config = new ConfigurationStore();
        var p = Projector(config, default);
        config.Tool.SteerTrimInWork = 0;
        byte[] zero = WireCodec.EncodeConfig(p.BuildConfig());
        long before = p.ConfigFingerprint();
        config.Tool.SteerTrimInWork = 1.4;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a change sends the frame again");
        byte[] set = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToDouble(set, set.Length - PicturesTail - 8), Is.EqualTo(1.4));
            Assert.That(set.Length, Is.EqualTo(zero.Length));
            Assert.That(set[..^(PicturesTail + 8)], Is.EqualTo(zero[..^(PicturesTail + 8)]), "every byte before it as before");
            Assert.That(set[^PicturesTail..], Is.EqualTo(zero[^PicturesTail..]), "and after it");
            Assert.That(RunTransport(set, status: false), Is.EqualTo("trim=1.4 opacity=100|"));
            Assert.That(RunTransport(set[..^PicturesTail], status: false), Is.EqualTo("trim=1.4 opacity=100|"),
                "a host from before the machine pictures");
            Assert.That(RunTransport(set[..^(PicturesTail + 8)], status: false), Is.EqualTo("trim=0 opacity=100|"),
                "a host from before it: nothing added shown");
        });
    }

    [Test]
    public void The_panel_shows_the_implements_card_while_they_are_told_apart_and_offers_Apply_with_the_tractors_zero()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.That(page, Does.Contain("id=\"sw-work-card\" data-fx=\"steerTrim\" hidden"));
        Assert.That(page, Does.Contain("data-key=\"tool.steerTrimInWork\""));
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "fork-extras.css"));
        Assert.That(css, Does.Contain("body.fx-off-steerTrim [data-fx=\"steerTrim\"] { display: none !important; }"));

        Assert.That(RunPanel("{ swValid: false, steerTrim: { splits: true, valid: true, workSamples: 760, trimDeg: 1.4, "
                + "trimConfidence: 77, settling: 31, workNow: 2, appliedDeg: 1.25 } }"),
            Is.EqualTo("card=shown title=Tractor (implement lifted) now=In work n=760 / 200 min trim=+1.40° conf=77% "
                + "settling=31 use=1.40° set, 1.25° added now apply=off"),
            "never the angle alone: it is measured against the samples lifted (Sourcery on fork #662)");
        Assert.That(RunPanel("{ swValid: true, steerTrim: { splits: true, valid: true, workSamples: 760, trimDeg: 1.4, "
                + "trimConfidence: 77, settling: 31, workNow: 2, appliedDeg: 1.25 } }"), Does.EndWith("apply=on"));
        Assert.That(RunPanel("{ swValid: false, steerTrim: { splits: false } }"),
            Is.EqualTo("card=hidden title=Statistics apply=off"));
        Assert.That(RunPanel("{ swValid: true }"), Is.EqualTo("card=hidden title=Statistics apply=on"),
            "a host from before it: as before");
    }

    // populateSmartWas from js/config-panels.js on a stub page, the status bar given.
    private static string RunPanel(string statusBar)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "config-panels.js"));
        int start = js.IndexOf("function populateSmartWas", StringComparison.Ordinal);
        int end = js.IndexOf("\n}\n", start, StringComparison.Ordinal);
        string fn = js[start..(end + 2)];
        var script = $$"""
            const els = {};
            const asSetText = (id, t) => { els[id] = t; };
            const made = {};
            const $ = id => made[id] || (made[id] = { id, cls: new Set(), classList: { toggle(c, on) { on ? this.owner.cls.add(c) : this.owner.cls.delete(c); } }, hidden: false });
            const document = { getElementById: id => { const e = $(id); e.classList.owner = e; return e; } };
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const config = { autosteer: { countsPerDegree: 138 }, tool: { steerTrimInWork: 1.4 } };
            const iHoldControl = true;
            let statusBar = {{statusBar}};
            {{fn}}
            populateSmartWas();
            const card = made['sw-work-card'].hidden ? 'hidden' : 'shown';
            const apply = made['sw-apply'].cls.has('disabled') ? 'off' : 'on';
            process.stdout.write(card === 'hidden'
              ? 'card=' + card + ' title=' + els['sw-stats-title'] + ' apply=' + apply
              : 'card=' + card + ' title=' + els['sw-stats-title'] + ' now=' + els['sw-worknow'] + ' n=' + els['sw-worksamples']
                + ' trim=' + els['sw-trim'] + ' conf=' + els['sw-trimconf'] + ' settling=' + els['sw-settling']
                + ' use=' + els['sw-trimnow'] + ' apply=' + apply);
            """;
        return Node(script);
    }

    private static string RunTransport(byte[] frame, bool status)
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
              onStatusBar: s => { const t = s.steerTrim; out((t
                ? 'splits=' + t.splits + ' valid=' + t.valid + ' n=' + t.workSamples + ' trim=' + t.trimDeg.toFixed(2)
                  + ' conf=' + Math.round(t.trimConfidence) + ' settling=' + t.settling + ' now=' + t.workNow
                  + ' added=' + t.appliedDeg.toFixed(2)
                : 'none') + ' nofix=' + s.swNoFix + '|'); },
              onConfig: c => out('trim=' + c.tool.steerTrimInWork + ' opacity=' + c.display.fieldCardOpacity + '|'),
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-steertrim-" + Guid.NewGuid().ToString("N") + ".js");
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
