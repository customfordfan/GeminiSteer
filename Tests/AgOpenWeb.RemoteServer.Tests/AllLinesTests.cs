// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Show all lines (fork only): the right bar's button shows every saved AB line and curve of the field, each as it
/// was recorded. The host sends them once when asked (the AllLines frame); the page draws them and picks one.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class AllLinesTests
{
    private static SceneProjector Make(ApplicationState state)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        return new SceneProjector(state, Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), Substitute.For<IAutoSteerService>(),
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), Substitute.For<IPersistentStateService>());
    }

    private static Models.Track.Track Line(string name, TrackType type, bool visible, params (double e, double n)[] pts) =>
        new() { Name = name, Type = type, IsVisible = visible, Points = pts.Select(p => new Vec3(p.e, p.n, 0)).ToList() };

    [Test]
    public void Every_line_is_sent_hidden_ones_too_each_as_recorded_with_its_place_in_the_field_s_list()
    {
        var state = new ApplicationState();
        state.Field.Tracks.Add(Line("A", TrackType.ABLine, true, (0, 0), (0, 100)));
        state.Field.Tracks.Add(Line("Rec", TrackType.RecordedPath, true, (0, 0), (5, 5)));
        state.Field.Tracks.Add(Line("Hidden curve", TrackType.Curve, false, (0, 0), (10, 5), (20, 0)));
        state.Field.Tracks.Add(Line("Strip", TrackType.Contour, true, (0, 0), (5, 5)));
        state.Field.Tracks.Add(Line("One point", TrackType.ABLine, true, (1, 1)));
        using var projector = Make(state);

        var lines = projector.BuildAllLines();

        Assert.That(lines.Select(l => (l.Index, l.Name, l.Visible)),
            Is.EqualTo(new[] { (0, "A", true), (2, "Hidden curve", false) }).AsCollection,
            "a recorded path, a contour strip and a line with one point are not lines to pick; the index is the field list's, as track.select takes");
        Assert.That(lines[1].Points.Select(p => (p.E, p.N)), Is.EqualTo(new[] { (0.0, 0.0), (10.0, 5.0), (20.0, 0.0) }).AsCollection,
            "the line as recorded: no offset pass, no extension");
    }

    private static readonly AllLineDto Pass =
        new(-1, "Corn Pass 1", (int)TrackType.Row, true, true, new[] { new Vec2Dto(0, 0), new Vec2Dto(0, 100) });

    // Place 0: an AB line. 1: a curve. 2: a row saved with the field.
    private static int[] Listed(SureTrackLinesDto? sureTrack)
    {
        var state = new ApplicationState();
        state.Field.Tracks.Add(Line("AB", TrackType.ABLine, true, (9, 0), (9, 100)));
        state.Field.Tracks.Add(Line("Curve", TrackType.Curve, true, (12, 0), (13, 50), (12, 100)));
        state.Field.Tracks.Add(Line("Row 1", TrackType.Row, true, (20, 0), (20, 100)));
        using var projector = Make(state);
        return projector.BuildAllLines(sureTrack).Select(l => l.Index).ToArray();
    }

    [Test]
    public void The_kind_of_line_in_use_is_listed_and_no_other()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Listed(null), Is.EqualTo(new[] { 0, 1 }), "SureTrack lines not in use: none of them");
            Assert.That(Listed(new SureTrackLinesDto(new[] { Pass })), Is.EqualTo(new[] { -1 }), "a job's passes in use");
            Assert.That(Listed(new SureTrackLinesDto(new[] { Pass }, SavedRows: true)), Is.EqualTo(new[] { 2, -1 }), "a saved row in use");
        });
    }

    [Test]
    public void A_SureTrack_ends_where_its_rows_end_and_a_pass_has_no_Delete()
    {
        var js = Read("js", "all-lines.js");
        Assert.That(js, Does.Contain("l.type === TRACK_TYPE_ROW ? l.points : extendAbLine(l.points)"), "a row of two points is no AB line");
        Assert.That(js, Does.Contain("alEl('al-delete').style.display = l.index < 0 ? 'none' : ''"));
    }

    [Test]
    public void The_frame_carries_each_line_in_the_order_the_page_reads_it()
    {
        var lines = new[]
        {
            new AllLineDto(3, "Curve é", 4, false, true, new[] { new Vec2Dto(1.5, 2.5), new Vec2Dto(3, 4) }),
        };
        using var r = new BinaryReader(new MemoryStream(WireCodec.EncodeAllLines(lines)));

        Assert.That(r.ReadByte(), Is.EqualTo(WireCodec.AllLines));
        Assert.That(r.ReadInt32(), Is.EqualTo(1));
        Assert.That(r.ReadInt32(), Is.EqualTo(3), "index");
        Assert.That(System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())), Is.EqualTo("Curve é"));
        Assert.That(r.ReadInt32(), Is.EqualTo(4), "type");
        Assert.That(r.ReadByte(), Is.EqualTo(0), "visible");
        Assert.That(r.ReadByte(), Is.EqualTo(1), "active");
        Assert.That(r.ReadInt32(), Is.EqualTo(2), "points");
        Assert.That((r.ReadSingle(), r.ReadSingle()), Is.EqualTo((1.5f, 2.5f)));
        Assert.That((r.ReadSingle(), r.ReadSingle()), Is.EqualTo((3f, 4f)));
        Assert.That(r.BaseStream.Position, Is.EqualTo(r.BaseStream.Length), "nothing left over");
    }

    [Test]
    public void The_page_reads_the_frame_by_the_hosts_type_number_and_the_commands_it_sends_exist_on_the_host()
    {
        var transport = Read("transport.js");
        Assert.That(Regex.IsMatch(transport, $@"ALL_LINES: {WireCodec.AllLines}\b"), Is.True, "the page's frame type is the host's");
        Assert.That(transport, Does.Contain("case TYPE.ALL_LINES"));
        var page = Read("js", "all-lines.js");
        var host = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteWiring", "RemoteServerWiring.cs"));
        foreach (var cmd in new[] { "lines.request", "track.pickAny" })
        {
            Assert.That(page, Does.Contain("'" + cmd), cmd + " is sent by the page");
            Assert.That(host, Does.Contain("case \"" + cmd + "\""), cmd + " is taken by the host");
        }
    }

    [Test]
    public void The_host_answers_the_view_with_AutoSteer_on_but_refuses_to_change_the_line_then()
    {
        var host = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteWiring", "RemoteServerWiring.cs"));
        var request = Regex.Match(host, @"case ""lines\.request"":.*?return;", RegexOptions.Singleline).Value;
        var pick = Regex.Match(host, @"case ""track\.pickAny"":.*?vm\.SelectTrackAt\(pi\);", RegexOptions.Singleline).Value;
        Assert.Multiple(() =>
        {
            Assert.That(request, Does.Not.Contain("IsAutoSteerEngaged"), "looking at the lines changes nothing, so it is allowed while steering");
            Assert.That(pick, Does.Contain("vm.IsAutoSteerEngaged"));
            Assert.That(pick, Does.Contain("Turn AutoSteer off to pick a line"));
            Assert.That(pick.IndexOf("IsAutoSteerEngaged", StringComparison.Ordinal),
                Is.LessThan(pick.IndexOf("SelectTrackAt", StringComparison.Ordinal)), "checked before the line is changed");
        });
    }

    [Test]
    public void The_page_keeps_the_view_open_while_steering_and_only_blocks_Use_and_Delete()
    {
        var page = Read("js", "all-lines.js");
        Assert.Multiple(() =>
        {
            Assert.That(page, Does.Not.Contain("op.autoSteer ||"), "AutoSteer going on no longer closes the view");
            Assert.That(page, Does.Contain("if (alSteering && l.active) { alEngagedToast(); return; }"), "Delete refuses the line steered on");
            Assert.That(page, Does.Contain("track.setVisible|"), "unhide only while steering");
        });
    }

    [Test]
    public void A_far_AB_line_with_one_end_behind_the_camera_can_still_be_picked()
    {
        var js = Read("js", "all-lines.js");
        var fn = Regex.Match(js, @"function allLinesScreenDist.*?\n\}\n", RegexOptions.Singleline).Value;
        // A camera at the origin looking north: w is the way ahead, so a point south of it is behind (w < 1).
        var script = "const pw = (e, n) => n;\n" +
            "const w2s = (e, n) => [400 + 100 * e / n, 600 - 1000 / n];\n" + fn + "\n" +
            "const ab = [{ e: 0, n: -3000 }, { e: 0, n: 3000 }];\n" +
            "process.stdout.write(String(allLinesScreenDist(ab, 400, 500)));";
        var file = Path.Combine(Path.GetTempPath(), "aow-alllines-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(file, script);
        try
        {
            System.Diagnostics.Process p;
            try { p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", file) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 })!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True);
            Assert.That(p.ExitCode, Is.Zero, stderr);
            Assert.That(double.Parse(stdout.Result, System.Globalization.CultureInfo.InvariantCulture), Is.LessThan(1.0));
        }
        finally { File.Delete(file); }
    }

    private static string Read(params string[] path) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot" }.Concat(path).ToArray()));

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "AgOpenWeb.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
