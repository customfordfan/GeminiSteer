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
/// The implement's roll on the roll gauge (fork only; a tester's seed drill with its own GPS, 7 Dec 2026: "how do I see
/// the drill's tilt on the screen?"). While its GPS is heard the Tick ends with its roll as used (after its zero), pose
/// or not, NaN while it is not heard; the page draws it on the tractor's gauge as a thinner orange bar with its value
/// under it, smaller and orange, and hides both with NaN. A field added to the Tick goes last and is read only when the
/// frame has it, so a page and a host from before it go on as they were (the rule of fork #380, <c>FieldCardFrameTests</c>).
/// <c>transport.js</c> and <c>renderRoll</c> (<c>js/hud-tools.js</c>) are run in node on the frames <see cref="WireCodec"/> writes.
/// </summary>
[TestFixture]
public class ImplementRollGaugeTests
{
    private static SceneProjector Make()
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), Substitute.For<IPersistentStateService>());
    }

    /// <summary>The fork's tow-between hitch (f32, f32) after the roll (ImplementGpsTowBetweenFrameTests).</summary>
    private const int HitchBytes = 8;

    private static TickDto Tick(double implementRoll, ImplementPoseDto? pose = null)
    {
        var p = Make();
        p.ImplementRollProvider = () => implementRoll;
        if (pose != null) p.ImplementPoseProvider = () => pose;
        return p.BuildTick(1);
    }

    private static readonly ImplementPoseDto Pose = new(1, 0.12, -0.3, 1.5, 0.4, -1.2, 0.1);

    [Test]
    public void The_Tick_ends_with_the_implements_roll_after_its_pose()
    {
        byte[] f = WireCodec.EncodeTick(Tick(-2.34, Pose));
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToSingle(f, f.Length - 4 - HitchBytes), Is.EqualTo(-2.34f), "the roll, before the fork's hitch");
            Assert.That(BitConverter.ToSingle(f, f.Length - 8 - HitchBytes), Is.EqualTo(0.1f), "the pose's age just before it");
            Assert.That(f[f.Length - 4 - HitchBytes - 25], Is.EqualTo(1), "the pose's ready byte where it was");
        });
    }

    [Test]
    public void With_no_implement_GPS_heard_the_roll_is_no_number_and_the_rest_is_as_before()
    {
        var p = Make();
        TickDto none = p.BuildTick(1);
        Assert.That(none.ImplementRollDeg, Is.NaN, "no provider: a head with no implement GPS");
        byte[] f = WireCodec.EncodeTick(none), heard = WireCodec.EncodeTick(none with { ImplementRollDeg = 3.5 });
        Assert.Multiple(() =>
        {
            Assert.That(float.IsNaN(BitConverter.ToSingle(f, f.Length - 4 - HitchBytes)), Is.True);
            Assert.That(f.Length, Is.EqualTo(heard.Length), "always written");
            Assert.That(f[..^(4 + HitchBytes)], Is.EqualTo(heard[..^(4 + HitchBytes)]), "every byte before it the same");
            Assert.That(f[^HitchBytes..], Is.EqualTo(heard[^HitchBytes..]), "and the fork's hitch after it");
        });
    }

    [Test]
    public void The_roll_is_sent_with_no_pose_too()
    {
        TickDto t = Tick(1.25);
        byte[] f = WireCodec.EncodeTick(t);
        Assert.Multiple(() =>
        {
            Assert.That(t.ImplementPose, Is.Null);
            Assert.That(t.ImplementRollDeg, Is.EqualTo(1.25));
            Assert.That(BitConverter.ToSingle(f, f.Length - 4 - HitchBytes), Is.EqualTo(1.25f), "in the frame, with no pose before it");
            Assert.That(RunTransport(f), Is.EqualTo("roll=1.25 pose=none"), "and read so by the page");
        });
    }

    [Test]
    public void The_page_reads_the_roll_and_the_pose_before_it()
    {
        string r = RunTransport(WireCodec.EncodeTick(Tick(-2.34, Pose)));
        Assert.That(r, Is.EqualTo("roll=-2.34 pose=1,0.12"));
    }

    [Test]
    public void The_page_reads_a_tick_from_a_host_from_before_it_with_no_roll()
    {
        byte[] f = WireCodec.EncodeTick(Tick(-2.34, Pose));
        string r = RunTransport(f[..^(4 + HitchBytes)]);
        Assert.That(r, Is.EqualTo("roll=NaN pose=1,0.12"), "the frame ending with the pose: no roll, the pose as before");
    }

    // transport.js in node: a Hello, then the Tick; prints the roll and the pose's ready byte and across.
    private static string RunTransport(byte[] tick)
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
              onTick: t => out('roll=' + (Number.isNaN(t.implementRoll) ? 'NaN' : t.implementRoll.toFixed(2))
                + ' pose=' + (t.implementPose ? t.implementPose.ready + ',' + t.implementPose.across.toFixed(2) : 'none')),
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(tick)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-implroll-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script);
        try
        {
            // The path as one argument, so a temporary folder with spaces in its name is one too (Sourcery on fork #648).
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
