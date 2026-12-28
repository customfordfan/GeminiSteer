// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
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
/// The field card's new values on the wire (fork only): the job's work time and its time with a section on end
/// the Status frame's tail, and how solid the card's background is ends the Config frame's. Fork #568 first wrote
/// the two times inside the field data block and the background inside the Display part: a page from before it
/// (a tablet's tab left open over an update of the host) read every field after them from the wrong place
/// (Sourcery on fork #568; the rule of fork #380: a page reads the fields it knows and stops, a new one goes last
/// and is read only when the frame has it).
/// </summary>
[TestFixture]
public class FieldCardFrameTests
{
    private static (SceneProjector Projector, ConfigurationStore Config) Make()
    {
        var config = new ConfigurationStore();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        var projector = new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist);
        return (projector, config);
    }

    private static readonly StatusDto Base = Make().Projector.BuildStatus();

    private static FieldDataDto Card(double workSeconds, double sectionsOnSeconds) =>
        new(120_000, 30_000, 30_000, 4_200, 3.1, 28_000, 92_000, 2.9, 11_400,
            WorkSeconds: workSeconds, SectionsOnSeconds: sectionsOnSeconds);

    private static byte[] Status(FieldDataDto? card) => WireCodec.EncodeStatus(Base with { FieldData = card });

    /// <summary>What the tail holds after the two times: the implement's roll zero by turning round (u8, f32, f32) and its
    /// card's live checks, turn and spot (u8, f32, f32, f32; <c>ImplementRollTurnZeroFrameTests</c>), then where its sections
    /// are placed (u8, f32; <c>ImplementSectionsFrameTests</c>), then Smart WAS's three (f32, i32, i32;
    /// <c>SmartWasFrameTests</c>), then the implement's own steer angle in work (<c>SteerTrimFrameTests</c>), then the
    /// session's count (<c>SessionCountFrameTests</c>), the tractor's roll zero card and the fork's own end
    /// (<c>ImplementGpsTowBetweenFrameTests.ForkTailBytes</c>, in <c>SessionCountFrameTests.ToEnd</c>).</summary>
    private const int AfterTimes = 9 + 13 + 5 + 12 + SteerTrimFrameTests.ToEnd;

    private static int[] Differing(byte[] a, byte[] b)
    {
        Assert.That(a.Length, Is.EqualTo(b.Length), "the two frames are as long as each other");
        return Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToArray();
    }

    [Test]
    public void The_jobs_two_times_are_the_Status_frame_s_sixteen_bytes_before_the_implement_s_roll_zero()
    {
        byte[] frame = Status(Card(5_400, 4_980));
        int end = frame.Length - AfterTimes;

        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToDouble(frame, end - 16), Is.EqualTo(5_400), "the work time");
            Assert.That(BitConverter.ToDouble(frame, end - 8), Is.EqualTo(4_980), "the time with a section on");
        });
    }

    [Test]
    public void A_page_from_before_them_reads_every_byte_it_knows_as_it_was()
    {
        byte[] early = Status(Card(60, 30)), late = Status(Card(5_400, 4_980));

        int tail = early.Length - AfterTimes - 16;
        Assert.That(Differing(early, late), Is.All.GreaterThanOrEqualTo(tail),
            "the two times change nothing before the tail's last two fields: not the field data block, which a page "
            + "from before them reads to its own end");
    }

    [Test]
    public void The_field_data_block_is_as_long_as_before_the_two_times()
    {
        // 12 doubles, as the page of the builds before fork #568 reads it: the frame with a card is longer than
        // the one without by those and nothing else (the tail is written either way).
        Assert.That(Status(Card(60, 30)).Length - Status(null).Length, Is.EqualTo(12 * 8));
    }

    [Test]
    public void With_no_field_open_the_tail_s_two_times_are_not_a_number()
    {
        byte[] frame = Status(null);
        int end = frame.Length - AfterTimes;

        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToDouble(frame, end - 16), Is.NaN);
            Assert.That(BitConverter.ToDouble(frame, end - 8), Is.NaN);
        });
    }

    [Test]
    public void The_cards_background_is_the_Config_frame_s_tail_s_first_four_bytes_and_nothing_else()
    {
        var (projector, config) = Make();
        config.Display.FieldCardOpacity = 100;
        byte[] solid = WireCodec.EncodeConfig(projector.BuildConfig());
        config.Display.FieldCardOpacity = 50;
        byte[] seeThrough = WireCodec.EncodeConfig(projector.BuildConfig());

        Assert.Multiple(() =>
        {
            // After it, the tool's steer angle in work (f64; SteerTrimFrameTests), the machine pictures (two empty
            // strings and no pack, 12 bytes; MachinePictureFrameTests) and the XTE display filter (XteDisplayFilterTests).
            const int after = 8 + 12 + XteDisplayFilterTests.ToEnd;
            Assert.That(BitConverter.ToInt32(solid, solid.Length - after - 4), Is.EqualTo(100));
            Assert.That(BitConverter.ToInt32(seeThrough, seeThrough.Length - after - 4), Is.EqualTo(50));
            Assert.That(Differing(solid, seeThrough), Is.All.InRange(solid.Length - after - 4, solid.Length - after - 1),
                "a page from before the setting reads every byte it knows as it was: the Display part, the "
                + "AutoSteer part after it, the extras switched off and the buttons hidden");
        });
    }

    [Test]
    public void The_page_reads_each_only_when_the_frame_has_it()
    {
        var transport = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js")).Replace("\r\n", "\n");

        Assert.Multiple(() =>
        {
            // Status: after "both ways compared", and only with both doubles there (a host from before them).
            Assert.That(Regex.IsMatch(transport,
                    @"const lineTuneBoth = o < dv\.byteLength && !!u8\(\);\n[^\n]*\n(\s*//[^\n]*\n)*\s*if \(o \+ 16 <= dv\.byteLength\) \{\n\s*const workS = f64\(\), sectionsOnS = f64\(\);"),
                Is.True, "the two times: read after the tail's first byte, and only when the frame holds them");
            Assert.That(Regex.IsMatch(transport, @"selTimeLeftS: f64\(\) \};"), Is.True,
                "the field data block ends where it did before the two times");
            // Config: after the buttons hidden, solid when the host is from before the setting.
            Assert.That(Regex.IsMatch(transport,
                    @"const barButtonsHidden = i32\(\) >>> 0;\n(\s*//[^\n]*\n)*\s*if \(o \+ 4 <= dv\.byteLength\) display\.fieldCardOpacity = i32\(\);\n"),
                Is.True, "the card's background: the tail's first, and only when the frame holds it");
            Assert.That(Regex.IsMatch(transport, @"rollingWheels: !!u8\(\),\n(\s*//[^\n]*\n)*\s*fieldCardOpacity: 100,\n\s*\};"),
                Is.True, "solid when the frame ends before it: the Display part reads nothing for it");
            Assert.That(transport, Does.Not.Contain("fieldCardOpacity: i32()"),
                "not in the Display part, where a page from before it would read it as the next field");
        });
    }

    [Test]
    public void The_host_writes_them_last_in_the_order_the_page_reads_them()
    {
        var codec = File.ReadAllText(Path.Combine(WwwRoot(), "..", "WireCodec.cs")).Replace("\r\n", "\n");

        var status = codec[codec.IndexOf("public static byte[] EncodeStatus(", StringComparison.Ordinal)..];
        status = status[..status.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        Assert.That(status, Does.Contain(
                "w.Write(fd?.WorkSeconds ?? double.NaN);\n        w.Write(fd?.SectionsOnSeconds ?? double.NaN);"),
            "the two times, one after the other");
        string afterTimes = status[(status.IndexOf("w.Write(fd?.SectionsOnSeconds", StringComparison.Ordinal))..];
        Assert.That(Regex.Matches(afterTimes, @"w\.Write\(").Count, Is.EqualTo(1 + 3 + 4 + 2 + 3 + 7 + 2 + 8 + (2 + 1 + 1 + 12 + 1 + 4) + 4 + 4 + 3),
            "after them only the implement's roll zero by turning round and its card (ImplementRollTurnZeroFrameTests), "
            + "where its sections are placed (ImplementSectionsFrameTests), Smart WAS's three (SmartWasFrameTests), the "
            + "implement's own steer angle in work (SteerTrimFrameTests), the session's count (SessionCountFrameTests), the "
            + "tractor's roll zero card (TractorRollTurnCardTests), then the fork's own end: the tow-between tool's two "
            + "fields, the simulator's realistic tick box, the implement steering's part and the implement receiver's fix for the top bar card (ImplementGpsTowBetweenFrameTests, ImplementReceiverCardTests), then upstream's control loop rate and the installer lock (TractorRollTurnCardTests, InstallerLockPageTests) and the distance to the base (DistanceToBaseTests)");
        string afterRollTurn = status[status.IndexOf("var tt = s.TractorRollTurn;", StringComparison.Ordinal)..];
        Assert.That(afterRollTurn, Does.Contain(
                "w.Write((byte)(ig is { TowBetween: true } ? 1 : 0));\n        w.Write((float)(ig?.AntennaBehindHitch ?? 0));\n"),
            "the tow-between tool's two fields after upstream's tail");
        Assert.That(afterRollTurn, Does.Contain("w.Write((byte)(s.SimRealistic ? 1 : 0));\n"),
            "the sim bar's realistic roll, pitch and side draft");
        Assert.That(status[status.IndexOf("s.SimRealistic ? 1 : 0", StringComparison.Ordinal)..],
            Does.Contain("var ist = s.ImplementSteer;\n        w.Write((byte)(ist != null ? 1 : 0));"),
            "then the implement steering's part, last (phase 8)");

        var config = codec[codec.IndexOf("public static byte[] EncodeConfig(", StringComparison.Ordinal)..];
        config = config[..config.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        Assert.That(config, Does.Contain("w.Write(d.FieldCardOpacity);"), "the Config frame's tail: the card's background");
        Assert.That(config, Does.Contain("w.Write(c.Tool.SteerTrimInWork);"),
            "then the tool's steer angle in work (SteerTrimFrameTests)");
        string afterTrim = config[(config.IndexOf("w.Write(c.Tool.SteerTrimInWork);", StringComparison.Ordinal) + 32)..];
        Assert.That(afterTrim, Does.StartWith("\n        // Machine pictures").And.Contain("WriteStr(w, c.Vehicle.ImportedPicture);"),
            "and after it only the machine pictures (MachinePictureFrameTests)");
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "the repository root was not found above the test directory");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
