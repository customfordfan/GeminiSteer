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
/// The implement receiver's own button and card on the top bar (fork only; T, 17 Dec 2026: "the same as the tractor's
/// GNSS card, for the implement"). The button sits beside the tractor's fix button and is there only while the implement
/// GPS is on; its card shows what the implement's own receiver sends (position, height, satellites, HDOP, fix, age,
/// sentence, heading, roll, rate). The position, height and HDOP end the Status frame (u8 there, f64, f64, f32, f32), read
/// by the page only when the frame has them. The page's drawing is run in node.
/// </summary>
[TestFixture]
public class ImplementReceiverCardTests
{
    private const int Tail = TractorRollTurnCardTests.ControlLoopBytes + TractorRollTurnCardTests.InstallerLockBytes + InstallerLockPageTests.After;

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

    private static ImplementGpsDto Gps(bool heard = true) => new(
        true, "", "192.168.5.130", "PAOGI", heard, 10, 4, 30, 0.8, true, 0, 87.5, 3.3, 3.17,
        false, 0, 0, 0, double.NaN, "", 0, "", 0, 2.5, 0.75, false, 0.13, 3, true,
        Latitude: heard ? 38.7123456 : double.NaN, Longitude: heard ? -9.1234567 : double.NaN,
        Altitude: heard ? 112.4 : double.NaN, Hdop: heard ? 0.62 : double.NaN);

    [Test]
    public void The_status_frame_ends_with_the_implement_receivers_position_height_and_hdop()
    {
        byte[] on = WireCodec.EncodeStatus(Base() with { ImplementGps = Gps() });
        byte[] off = WireCodec.EncodeStatus(Base());
        int at = on.Length - 24 - Tail;
        Assert.Multiple(() =>
        {
            Assert.That(on[at - 1], Is.EqualTo(1), "there");
            Assert.That(BitConverter.ToDouble(on, at), Is.EqualTo(38.7123456));
            Assert.That(BitConverter.ToDouble(on, at + 8), Is.EqualTo(-9.1234567));
            Assert.That(BitConverter.ToSingle(on, at + 16), Is.EqualTo(112.4f));
            Assert.That(BitConverter.ToSingle(on, at + 20), Is.EqualTo(0.62f));
            Assert.That(off[^(1 + Tail)], Is.EqualTo(0), "with the implement GPS off only the byte that says none");
        });
    }

    [Test]
    public void The_page_reads_them_only_when_the_frame_has_them_and_a_frame_without_them_still_reads()
    {
        byte[] frame = WireCodec.EncodeStatus(Base() with { ImplementGps = Gps() });
        byte[] older = frame[..^(25 + Tail)]; // a host from before: the frame ends where the implement steering ends
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("38.7123456 -9.1234567 112.40 0.62|"));
            Assert.That(RunTransport(older), Is.EqualTo("undefined undefined undefined undefined|"));
            Assert.That(RunTransport(WireCodec.EncodeStatus(Base())), Is.EqualTo("off|"));
        });
    }

    [Test]
    public void The_button_shows_only_with_the_implement_gps_on_and_the_card_holds_the_receivers_numbers()
    {
        string heard = RunCard(Gps(), open: true), silent = RunCard(Gps(false), open: true), off = RunCard(null, open: true);
        Assert.Multiple(() =>
        {
            Assert.That(heard, Is.EqualTo("hidden=false dot=#22c55e lat=38.7123456 lon=-9.1234567 elev=112.4 sats=30 hdop=0.62 "
                + "fix=RTK fixed age=0.8 sentence=$PAOGI hdg=87.5° roll=3.2° rate=10 Hz"));
            Assert.That(silent, Does.StartWith("hidden=false dot=#6b7280 lat=— lon=— elev=— sats=— hdop=— fix=Nothing heard"),
                "on but nothing heard: the button stays, the numbers are dashes and the dot grey");
            Assert.That(off, Is.EqualTo("hidden=true card=none"), "off: no button, and the card closes");
        });
    }

    [Test]
    public void The_button_is_beside_the_tractors_and_one_card_opens_at_a_time()
    {
        string page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        string js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        Assert.Multiple(() =>
        {
            int fix = page.IndexOf("id=\"sb-fixbtn\"", StringComparison.Ordinal);
            int impl = page.IndexOf("id=\"sb-implbtn\"", StringComparison.Ordinal);
            int age = page.IndexOf("id=\"sb-age\"", StringComparison.Ordinal);
            Assert.That(impl, Is.GreaterThan(fix).And.LessThan(age), "right after the tractor's button, before its age");
            Assert.That(page, Does.Contain("id=\"sb-implbtn\" title=\"Implement GPS detail\" hidden"));
            Assert.That(js, Does.Contain("if (show) SB.implCard.style.display = 'none';"), "the tractor's card closes the implement's");
            Assert.That(js, Does.Contain("if (show) { SB.gpsCard.style.display = 'none'; SB.modPop.style.display = 'none';"),
                "the implement's closes the tractor's");
            Assert.That(js, Does.Contain("if (SB.implCard) SB.implCard.style.display = 'none';"), "a tap anywhere else closes it");
        });
    }

    private static string FnText(string js, string head)
    {
        int fn = js.IndexOf(head, StringComparison.Ordinal);
        Assert.That(fn, Is.GreaterThanOrEqualTo(0), head);
        int i = js.IndexOf('{', fn), depth = 0;
        for (; i < js.Length; i++)
        {
            if (js[i] == '{') depth++;
            else if (js[i] == '}' && --depth == 0) break;
        }
        return js[fn..(i + 1)];
    }

    private static string RunCard(ImplementGpsDto? g, bool open)
    {
        var overlays = File.ReadAllText(Path.Combine(WwwRoot(), "js", "overlays.js"));
        var network = File.ReadAllText(Path.Combine(WwwRoot(), "js", "network.js"));
        var data = g == null ? "null" : "{ heard: " + (g.Heard ? "true" : "false") + ", fixQuality: " + g.FixQuality + ", sats: " + g.Satellites
            + ", age: " + g.AgeS.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", sentence: 'PAOGI', rateHz: "
            + g.RateHz.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", receiverHeading: " + g.ReceiverHeadingDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ", rollUsed: " + g.RollUsedDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ", latitude: " + (double.IsNaN(g.Latitude) ? "NaN" : g.Latitude.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + ", longitude: " + (double.IsNaN(g.Longitude) ? "NaN" : g.Longitude.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + ", altitude: " + (double.IsNaN(g.Altitude) ? "NaN" : g.Altitude.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + ", hdop: " + (double.IsNaN(g.Hdop) ? "NaN" : g.Hdop.ToString(System.Globalization.CultureInfo.InvariantCulture)) + " }";
        var script = new StringBuilder("""
            const tr = (s, v) => v ? s.replace(/\{(\w+)\}/g, (_, k) => String(v[k])) : s;
            const fmtUnit = (v, u, d) => v.toFixed(d);
            const els = {};
            const el = id => els[id] ??= { textContent: '', style: {}, hidden: false };
            const document = { getElementById: el };
            const SB = { implBtn: el('b'), implDot: el('d'), implCard: el('c') };

            """);
        script.AppendLine(FnText(overlays, "function fixColor(q)"));
        script.AppendLine(FnText(network, "function implGpsFixName(q)"));
        script.AppendLine(FnText(overlays, "function renderImplementCard(s)"));
        script.AppendLine($$"""
            SB.implBtn.hidden = true;
            SB.implCard.style.display = {{(open ? "'block'" : "'none'")}};
            renderImplementCard({ implementGps: {{data}} });
            const t = id => document.getElementById(id).textContent;
            process.stdout.write(SB.implBtn.hidden && SB.implCard.style.display === 'none' ? 'hidden=true card=none'
              : 'hidden=' + SB.implBtn.hidden + ' dot=' + SB.implDot.style.background + ' lat=' + t('ic-lat') + ' lon=' + t('ic-lon')
              + ' elev=' + t('ic-elev') + ' sats=' + t('ic-sats') + ' hdop=' + t('ic-hdop') + ' fix=' + t('ic-fix') + ' age=' + t('ic-age')
              + ' sentence=' + t('ic-sentence') + ' hdg=' + t('ic-hdg') + ' roll=' + t('ic-roll') + ' rate=' + t('ic-rate'));
            """);
        return Node(script.ToString());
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
              onStatusBar: s => { const g = s.implementGps;
                out(g ? g.latitude + ' ' + g.longitude + ' ' + (g.altitude === undefined ? 'undefined' : g.altitude.toFixed(2)) + ' '
                  + (g.hdop === undefined ? 'undefined' : g.hdop.toFixed(2)) + '|' : 'off|'); },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(status)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-implcard-" + Guid.NewGuid().ToString("N") + ".js");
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
