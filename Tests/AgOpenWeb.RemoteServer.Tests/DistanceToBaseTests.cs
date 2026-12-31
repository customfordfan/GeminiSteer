// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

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
/// The distance to the corrections' base (fork only; Derek, an installer, 22 Dec 2026): worked out from the base's own
/// position, in the NTRIP stream or in the corrections the steer module's radio hears (24 Dec 2026), the last of the
/// Status frame's tail (f32, u8, u8), shown in System Data and on the GPS card.
/// </summary>
[TestFixture]
public class DistanceToBaseTests
{
    /// <summary>The Status frame's bytes from the base's distance to its end: the distance's own, and after them why work
    /// is held off without the implement's receiver, an empty string here (<c>ImplementReceiverHoldPageTests</c>).</summary>
    public const int TailBytes = 4 + 1 + 1 + HoldBytes;
    private const int HoldBytes = 4;

    private static readonly RtcmBasePosition Station = new(7, 39.5, -8.0, false), OwnRadioBase = new(1, 39.59, -8.0, false);

    // ntripSilentS: seconds since the caster's last message (NaN: none has come).
    private static StatusDto Status(double latitude, double longitude, RtcmBasePosition? station, bool ntrip = true,
        RtcmBasePosition? radio = null, double ntripSilentS = 1)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        var client = Substitute.For<INtripClientService>();
        client.IsActive.Returns(ntrip);
        client.Status.Returns(new NtripSessionStatus(NtripState.Streaming, "", null, "", 0, 0, NtripVersion.V2));
        client.GetRtcmStreamSnapshot().Returns(RtcmStreamSnapshot.Empty with
        {
            Base = station,
            Types = double.IsNaN(ntripSilentS) ? [] : [new RtcmTypeStat(1077, 9, 900, ntripSilentS, 1)],
        });
        var state = new ApplicationState();
        (state.Vehicle.Latitude, state.Vehicle.Longitude) = (latitude, longitude);
        return new SceneProjector(state, Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), udp, Substitute.For<INtripProfileService>(),
            Substitute.For<IFieldService>(), settings, Substitute.For<IVehicleProfileService>(), persist, client) { RadioBaseProvider = () => radio }.BuildStatus();
    }

    [Test]
    public void It_is_from_the_tractor_to_the_base_and_unknown_without_either()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Status(39.6, -8.0, Station).BaseDistance!.Metres, Is.EqualTo(11_120).Within(5), "a tenth of a degree north");
            Assert.That(Status(39.5, -8.0, Station).BaseDistance!.Metres, Is.Zero.Within(0.001), "beside it");
            Assert.That(Status(39.6, -8.0, null).BaseDistance!.Metres, Is.NaN, "the base has not said where it is");
            Assert.That(Status(0, 0, Station).BaseDistance!.Metres, Is.NaN, "no position from the GPS yet");
            Assert.That(Status(39.6, -8.0, Station with { IsVirtual = true }).BaseDistance!.IsVirtual, Is.True);
            Assert.That(Status(39.6, -8.0, Station, ntrip: false).BaseDistance!.Metres, Is.NaN, "NTRIP not running");
        });
    }

    [Test]
    public void It_is_to_the_base_of_the_corrections_in_use_the_radios_when_NTRIP_sends_nothing()
    {
        static string Said(StatusDto s) => $"{s.BaseDistance!.Metres:F0} {(s.BaseDistance.ByRadio ? "radio" : "ntrip")}";
        Assert.Multiple(() =>
        {
            Assert.That(Said(Status(39.6, -8.0, null, ntrip: false, radio: OwnRadioBase)), Does.Match(@"^111\d radio$"), "NTRIP off");
            Assert.That(Said(Status(39.6, -8.0, null, radio: OwnRadioBase, ntripSilentS: double.NaN)), Does.EndWith(" radio"),
                "NTRIP on, with no internet: nothing has come");
            Assert.That(Said(Status(39.6, -8.0, Station, radio: OwnRadioBase, ntripSilentS: 40)), Does.EndWith(" radio"),
                "the internet gone in the field: the caster's base is history");
            Assert.That(Said(Status(39.6, -8.0, Station, radio: OwnRadioBase)), Does.Match(@"^111\d\d ntrip$"),
                "both: the receiver takes NTRIP");
            Assert.That(Said(Status(39.6, -8.0, Station, ntripSilentS: 40)), Does.EndWith(" ntrip"), "no radio: as before");
            Assert.That(Said(Status(0, 0, null, ntrip: false, radio: OwnRadioBase)), Is.EqualTo("NaN radio"), "no position from the GPS yet");
        });
    }

    [Test]
    public void It_ends_the_Status_frame_and_the_page_reads_it_only_when_it_is_there()
    {
        byte[] near = WireCodec.EncodeStatus(Status(39.6, -8.0, Station)),
            isVirtual = WireCodec.EncodeStatus(Status(39.6, -8.0, Station with { IsVirtual = true })),
            none = WireCodec.EncodeStatus(Status(39.6, -8.0, null)),
            off = WireCodec.EncodeStatus(Status(39.6, -8.0, Station, ntrip: false)),
            radio = WireCodec.EncodeStatus(Status(39.6, -8.0, null, ntrip: false, radio: OwnRadioBase));
        Assert.Multiple(() =>
        {
            Assert.That(near.Length, Is.EqualTo(none.Length), "always written");
            Assert.That(near[..^TailBytes], Is.EqualTo(none[..^TailBytes]), "every byte before it as before");
            Assert.That(RunTransport(near), Does.Match(@"^111\d\d\.\d+ false false$"));
            Assert.That(RunTransport(isVirtual), Does.EndWith(" true false"));
            Assert.That(RunTransport(none), Is.EqualTo("NaN false false"));
            Assert.That(RunTransport(off), Is.EqualTo("NaN false false"), "NTRIP not running");
            Assert.That(RunTransport(near[..^TailBytes]), Is.EqualTo("NaN false false"), "a host from before it");
            Assert.That(RunTransport(near[..^(1 + HoldBytes)]), Is.EqualTo(RunTransport(near)), "a host from before the radio's");
            Assert.That(RunTransport(radio), Does.Match(@"^111\d\.\d+ false true$"));
        });
    }

    [TestCase(double.NaN, false, false, true, "—")]
    [TestCase(0.4, false, false, true, "0 m")]
    [TestCase(349.6, false, false, true, "350 m")]
    [TestCase(12_340, false, false, true, "12.3 km")]
    [TestCase(123_400, false, false, true, "123 km")]
    [TestCase(2_100, true, false, true, "2.1 km (virtual)")]
    [TestCase(double.NaN, false, true, true, "—")]
    [TestCase(1_240, false, true, true, "1.2 km (radio)")]
    [TestCase(300, false, true, false, "984 ft (radio)")]
    [TestCase(2_100, true, true, true, "2.1 km (virtual)")]
    [TestCase(300, false, false, false, "984 ft")]
    [TestCase(12_340, false, false, false, "7.7 mi")]
    public void The_page_writes_it_short(double metres, bool isVirtual, bool byRadio, bool metric, string expected)
    {
        var network = File.ReadAllText(Path.Combine(WwwRoot(), "js", "network.js"));
        var core = File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js"));
        var script = new StringBuilder();
        script.AppendLine($"const statusBar = {{ isMetric: {(metric ? "true" : "false")} }};");
        script.AppendLine("const tr = (s, v) => s.replace(/\\{(\\w+)\\}/g, (_, k) => v[k]);");
        script.AppendLine(Regex.Match(core, @"const UNIT_DEFS = \{.*?\n\};", RegexOptions.Singleline).Value);
        foreach (var name in new[] { "isMetric", "unitLabel", "toDisplayUnit" })
            script.AppendLine(Regex.Match(core, $@"function {name}\(.*").Value);
        script.AppendLine(Regex.Match(core, @"function fmtUnit\(.*?\n\}", RegexOptions.Singleline).Value);
        script.AppendLine(Regex.Match(network, @"function baseDistanceText\(.*?\n\}", RegexOptions.Singleline).Value);
        string value = double.IsNaN(metres) ? "NaN" : metres.ToString(System.Globalization.CultureInfo.InvariantCulture);
        script.AppendLine($"process.stdout.write(baseDistanceText({{ baseDistanceM: {value}, baseIsVirtual: {(isVirtual ? "true" : "false")}, baseByRadio: {(byRadio ? "true" : "false")} }}));");
        Assert.That(Node(script.ToString()), Is.EqualTo(expected));
    }

    internal static StatusDto PlainStatus() => Status(39.6, -8.0, Station);

    internal static string RunTransport(byte[] frame, string read = "s.baseDistanceM + ' ' + s.baseIsVirtual + ' ' + s.baseByRadio")
    {
        string hello = Convert.ToBase64String(WireCodec.EncodeHello("c1", SwitchedFeature.WebCards));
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
        script.AppendLine(File.ReadAllText(Path.Combine(WwwRoot(), "transport.js")));
        script.AppendLine($$"""
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({ onStatusBar: s => process.stdout.write({{read}}) }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-basedistance-" + Guid.NewGuid().ToString("N") + ".js");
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
