// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Tuning on the line in the Status frame (fork only). The way byte is a flag, 1 Stanley and 0 Pure Pursuit, as
/// every page reads it; "both ways compared" is the first byte of the frame's tail, which a page reads only when
/// the frame has it. Fork #541 first put it in the way byte's bit 1: a page from before it read 2 as Stanley while
/// Pure Pursuit was measured (Sourcery on fork #541; the rule of fork #380: a page reads the fields it knows and
/// stops). The tail's later fields (the job's two times, <see cref="FieldCardFrameTests"/>) come after it.
/// </summary>
[TestFixture]
public class LineTuneFrameTests
{
    private static StatusDto Status()
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        var projector = new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist);
        return projector.BuildStatus();
    }

    private static readonly StatusDto Base = Status();

    private static byte[] Frame(bool stanley, bool both) => WireCodec.EncodeStatus(
        Base with { LineTune = new LineTuneDto(2, stanley, 3, "Measuring", "", "0.30 m out", both) });

    /// <summary>What the tail holds after "both ways compared": the job's two times, f64 each, then the implement's
    /// roll zero by turning round (u8, f32, f32) and its card's live checks, turn and spot (u8, f32, f32, f32), then where
    /// its sections are placed (u8, f32), then Smart WAS's share with a section on and samples left out, not straight
    /// and for the fix (f32, i32, i32).</summary>
    private const int AfterBoth = 16 + 9 + 13 + 5 + 12 + SteerTrimFrameTests.ToEnd;

    /// <summary>The tail's first byte: "both ways compared".</summary>
    private static int BothAt(byte[] frame) => frame.Length - 1 - AfterBoth;

    private static int[] Differing(byte[] a, byte[] b)
    {
        Assert.That(a.Length, Is.EqualTo(b.Length), "the two frames are as long as each other");
        return Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToArray();
    }

    [Test]
    public void Both_ways_compared_is_the_tail_s_first_byte_and_nothing_else([Values] bool stanley)
    {
        byte[] one = Frame(stanley, both: false), both = Frame(stanley, both: true);

        Assert.Multiple(() =>
        {
            Assert.That(Differing(one, both), Is.EqualTo(new[] { BothAt(one) }),
                "a page from before the tail reads every byte it knows as with one way tuned");
            Assert.That(one[BothAt(one)], Is.EqualTo(0), "one way");
            Assert.That(both[BothAt(both)], Is.EqualTo(1), "both ways");
        });
    }

    [Test]
    public void The_way_byte_is_a_flag_1_for_Stanley_and_0_for_Pure_Pursuit([Values] bool both)
    {
        byte[] purePursuit = Frame(stanley: false, both), stanley = Frame(stanley: true, both);

        int[] differing = Differing(purePursuit, stanley);
        Assert.That(differing, Has.Length.EqualTo(1), "the way is one byte");
        Assert.Multiple(() =>
        {
            Assert.That(differing[0], Is.LessThan(BothAt(purePursuit)), "not the tail");
            Assert.That(purePursuit[differing[0]], Is.EqualTo(0),
                "Pure Pursuit: 0, also while both ways are compared (2 was read as Stanley by a page that reads a flag)");
            Assert.That(stanley[differing[0]], Is.EqualTo(1), "Stanley");
        });
    }

    [Test]
    public void With_no_tuning_the_tail_is_written_as_0()
    {
        byte[] none = WireCodec.EncodeStatus(Base with { LineTune = null });

        Assert.That(none[BothAt(none)], Is.EqualTo(0));
    }

    [Test]
    public void The_page_reads_the_tail_only_when_the_frame_has_it_after_everything_else()
    {
        string js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        int status = js.IndexOf("case TYPE.STATUS:", System.StringComparison.Ordinal);
        int implementGps = js.IndexOf("if (o < dv.byteLength) o += 10;", status, System.StringComparison.Ordinal);
        int tail = js.IndexOf("const lineTuneBoth = o < dv.byteLength && !!u8();", status, System.StringComparison.Ordinal);
        int handed = js.IndexOf("handlers.onStatusBar && handlers.onStatusBar(", status, System.StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.GreaterThan(0), "the Status frame's decoder");
            Assert.That(js, Does.Contain("stanley: !!(way & 1)"), "the way byte read as Stanley or not");
            Assert.That(tail, Is.GreaterThan(implementGps).And.LessThan(handed),
                "the tail is read last, and only when the frame has it: a host older than the page ends before it");
            Assert.That(implementGps, Is.GreaterThan(0));
        });
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "the repository's root");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
