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
/// Smart WAS's panel says what its samples were taken in (fork only): the share taken with a section on, the
/// samples left out because the tractor's path was not straight around them and (9 Dec 2026) those left out for the
/// GPS fix end the Status frame's tail (f32, i32, i32), read by <c>transport.js</c> only when the frame has them, so a
/// page from before them reads every byte as before and a page newer than its host shows "–" and 0, the fix's row
/// hidden.
/// </summary>
[TestFixture]
public class SmartWasFrameTests
{
    // The bytes after them in the tail: the implement's own steer angle in work (SteerTrimFrameTests).
    private const int After = SteerTrimFrameTests.ToEnd;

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
        var smartWas = Substitute.For<ISmartWasCalibrationService>();
        smartWas.GetSnapshot().Returns(new SmartWasSnapshot
        {
            IsCollecting = true, SampleCount = 1200, Median = -1.45, RecommendedOffset = 1.45, Confidence = 85,
            HasValidCalibration = true, NotStraight = 340, NoFix = 75, SectionOnShare = 0.92, MeanSpeedMps = 1.86,
        });
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer, smartWas, udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist).BuildStatus();
    }

    [Test]
    public void The_share_with_a_section_on_and_the_samples_left_out_are_twelve_bytes_of_the_Status_frame_s_tail()
    {
        var status = Base();
        Assert.That(status.SmartWasSectionOnShare, Is.EqualTo(0.92), "the projector takes them from the snapshot");
        Assert.That(status.SmartWasNotStraight, Is.EqualTo(340));
        Assert.That(status.SmartWasNoFix, Is.EqualTo(75));

        byte[] frame = WireCodec.EncodeStatus(status),
            none = WireCodec.EncodeStatus(status with
            {
                SmartWasSectionOnShare = double.NaN, SmartWasNotStraight = 0, SmartWasNoFix = 0,
            });
        int at = frame.Length - 12 - After;
        Assert.Multiple(() =>
        {
            Assert.That(none.Length, Is.EqualTo(frame.Length), "always written");
            Assert.That(frame[..at], Is.EqualTo(none[..at]), "every byte before them as before");
            Assert.That(BitConverter.ToSingle(frame, at), Is.EqualTo(0.92f));
            Assert.That(BitConverter.ToInt32(frame, at + 4), Is.EqualTo(340));
            Assert.That(BitConverter.ToInt32(frame, at + 8), Is.EqualTo(75), "the samples left out for the GPS fix");
            Assert.That(float.IsNaN(BitConverter.ToSingle(none, at)), Is.True, "no samples: not a number");
        });
    }

    [Test]
    public void The_page_reads_them_when_the_frame_has_them_and_goes_on_without_them_from_an_older_host()
    {
        var status = Base();
        byte[] frame = WireCodec.EncodeStatus(status);
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("on=0.920 out=340 nofix=75 samples=1200|"));
            Assert.That(RunTransport(WireCodec.EncodeStatus(status with { SmartWasSectionOnShare = double.NaN })),
                Is.EqualTo("on=NaN out=340 nofix=75 samples=1200|"));
            Assert.That(RunTransport(frame[..^After]), Is.EqualTo("on=0.920 out=340 nofix=75 samples=1200|"),
                "a host from before the steer angle in work");
            Assert.That(RunTransport(frame[..^(4 + After)]), Is.EqualTo("on=0.920 out=340 nofix=null samples=1200|"),
                "a host from before the samples left out for the fix: not known");
            Assert.That(RunTransport(frame[..^(12 + After)]), Is.EqualTo("on=NaN out=0 nofix=null samples=1200|"),
                "a host from before them: not known, and the rest of the frame read as before");
        });
    }

    [Test]
    public void The_panel_shows_the_share_and_the_samples_left_out()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        Assert.That(page, Does.Contain("id=\"sw-sectionon\"").And.Contain("id=\"sw-notstraight\""));
        Assert.That(page, Does.Contain("id=\"sw-nofix-row\"").And.Contain("id=\"sw-nofix\""));
        Assert.That(page, Does.Contain("wait for 200 new ones before you apply again"));
        Assert.That(RunPanel("{ swSectionOn: 0.924, swNotStraight: 340, swNoFix: 75 }"), Is.EqualTo("92%|340|75|shown"));
        Assert.That(RunPanel("{ swSectionOn: NaN, swNotStraight: 0, swNoFix: 0 }"), Is.EqualTo("–|0|0|shown"));
        Assert.That(RunPanel("{ swSectionOn: 0.5, swNotStraight: 3, swNoFix: null }"), Is.EqualTo("50%|3|0|hidden"),
            "a host from before the samples left out for the fix: its row hidden");
        Assert.That(RunPanel("{}"), Is.EqualTo("–|0|0|hidden"), "a host from before them");

        // The row is hidden by its attribute: a rule of the panel's style shows it while hidden otherwise.
        var css = File.ReadAllText(Path.Combine(WwwRoot(), "css", "panels.css"));
        Assert.That(css, Does.Contain(".sw-row[hidden] { display: none; }"));
    }

    // populateSmartWas from js/config-panels.js on a stub page, the status bar given.
    private static string RunPanel(string statusBar)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "config-panels.js"));
        int start = js.IndexOf("function populateSmartWas", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "populateSmartWas in js/config-panels.js");
        int end = js.IndexOf("\n}\n", start, StringComparison.Ordinal);
        string fn = js[start..(end + 2)];
        var script = $$"""
            const els = {};
            const asSetText = (id, t) => { els[id] = t; };
            const made = {};
            const $ = id => made[id] || (made[id] = { id, classList: { toggle() {}, add() {}, remove() {} }, style: {}, disabled: false, textContent: '', hidden: false });
            const document = { getElementById: $ };
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const config = { autosteer: { countsPerDegree: 138 } };
            const iHoldControl = true;
            let statusBar = {{statusBar}};
            {{fn}}
            populateSmartWas();
            process.stdout.write(els['sw-sectionon'] + '|' + els['sw-notstraight'] + '|' + els['sw-nofix'] + '|'
              + (made['sw-nofix-row'] && made['sw-nofix-row'].hidden ? 'hidden' : 'shown'));
            """;
        return Node(script);
    }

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
              onStatusBar: s => out('on=' + (Number.isFinite(s.swSectionOn) ? s.swSectionOn.toFixed(3) : 'NaN')
                + ' out=' + s.swNotStraight + ' nofix=' + s.swNoFix + ' samples=' + s.swSamples + '|'),
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(status)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-smartwas-" + Guid.NewGuid().ToString("N") + ".js");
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
