// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// SureTrack (from GeminiSteer): its settings end the Config frame's tail and its rows, row sets and passes end the Scene
/// frame, after every field written before them, so a page from before reads every byte it knows where it was.
/// </summary>
[TestFixture]
public class SureTrackFrameTests
{
    /// <summary>Its bytes at the end of the Config frame: row capture (u8, f64, f64), the rows (i32, f64, f64, f64),
    /// then the cross-width guidance (i32, u8, i32, u8) and the rows in each section (i32).</summary>
    public const int ConfigTail = 1 + 8 + 8 + 4 + 8 + 8 + 8 + 4 + 1 + 4 + 1 + 4;

    /// <summary>Its bytes at the end of the Scene frame with no rows and no tracks: the row paths' count, the
    /// track list's count, the job in use (empty), the pass count and number, the passes' count, the guess rows' count
    /// and the count of jobs with lines.</summary>
    public const int SceneTail = 4 + 4 + 4 + 4 + 4 + 4 + 4 + 4;

    [Test]
    public void Its_settings_end_the_config_frame()
    {
        var config = new ConfigurationStore();
        var p = TramPassFrameTests.Projector(config, new ApplicationState());
        byte[] byDefinition = WireCodec.EncodeConfig(p.BuildConfig());
        long before = p.ConfigFingerprint();
        config.Tool.RowsPerSection = 3;
        byte[] threeRows = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.That(threeRows[..^ConfigTail], Is.EqualTo(byDefinition[..^ConfigTail]), "every byte before them as before");
        config.NumSections = 8;
        config.Tool.SetAllSectionWidths(152.4);
        config.Tool.RowsPerSection = 2;
        config.Tool.SureTrackRowPhaseShift = 3;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a change sends the frame again");
        byte[] set = WireCodec.EncodeConfig(p.BuildConfig());
        int rows = set.Length - ConfigTail + 1 + 8 + 8;
        int shift = set.Length - 4 - 1 - 4;
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.ToInt32(byDefinition, byDefinition.Length - 4), Is.EqualTo(1), "a row a section");
            Assert.That(BitConverter.ToInt32(set, set.Length - 4), Is.EqualTo(2));
            Assert.That(BitConverter.ToInt32(set, rows), Is.EqualTo(16), "from the sections");
            Assert.That(BitConverter.ToDouble(set, rows + 4), Is.EqualTo(0.762).Within(1e-9));
            Assert.That(BitConverter.ToInt32(set, shift), Is.EqualTo(3));
        });

        var codec = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "WireCodec.cs")).Replace("\r\n", "\n");
        var encode = codec[codec.IndexOf("public static byte[] EncodeConfig(", StringComparison.Ordinal)..];
        encode = encode[..encode.IndexOf("return ms.ToArray();", StringComparison.Ordinal)].TrimEnd();
        Assert.That(encode, Does.EndWith("w.Write(c.Tool.RowsPerSection);"), "last in the frame (a setting added later goes after it)");
    }

    /// <summary>How many rows the implement has is set where its sections are, never beside the lines.</summary>
    [Test]
    public void Rows_per_section_is_set_with_the_implements_sections()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot", "index.html"));
        int sections = page.IndexOf("id=\"tcs-sections\"", StringComparison.Ordinal);
        int setting = page.IndexOf("data-key=\"tool.rowsPerSection\"", StringComparison.Ordinal);
        int next = page.IndexOf("id=\"tcs-switches\"", StringComparison.Ordinal);
        Assert.Multiple(() =>
        {
            Assert.That(sections, Is.GreaterThan(0));
            Assert.That(setting, Is.GreaterThan(sections));
            Assert.That(next, Is.GreaterThan(setting));
            Assert.That(page, Does.Not.Contain("trk-ap-spacing").And.Not.Contain("trk-ap-fit"));
            Assert.That(page, Does.Not.Contain("Record SureTrack"), "recorded by itself, by job");
        });
    }

    [Test]
    public void With_no_rows_the_scene_frame_ends_with_empty_lists()
    {
        var p = TramPassFrameTests.Projector(new ConfigurationStore(), new ApplicationState());
        byte[] scene = WireCodec.EncodeScene(p.BuildScene(1));
        Assert.That(scene[^SceneTail..], Is.EqualTo(new byte[SceneTail]), "no rows, no job with lines, none in use");
    }

    /// <summary>The menu's list: the jobs lines can be made from and the one in use, as the page reads them.</summary>
    [Test]
    public void The_page_reads_the_jobs_lines_can_be_made_from()
    {
        var p = TramPassFrameTests.Projector(new ConfigurationStore(), new ApplicationState());
        long before = p.SceneFingerprint();
        p.SureTrackGuidanceFingerprintProvider = () => 7;
        Assert.That(p.SceneFingerprint(), Is.Not.EqualTo(before), "a change sends the frame again");
        var none = Array.Empty<IReadOnlyList<Vec2Dto>>();
        p.SureTrackGuidanceProvider = () => new SureTrackGuidanceSceneDto("Planting", 3, 2, none, none,
            new[] { new SureTrackJobDto("Planting", "Seeding", "2026-04-20"), new SureTrackJobDto("Strip till", "", "2026-04-02") });
        Assert.That(TramPassFrameTests.RunTransport(WireCodec.EncodeScene(p.BuildScene(1)), scene: true,
                show: "[s.sureTrackJob, s.sureTrackPassCount, s.sureTrackActivePassNumber, JSON.stringify(s.sureTrackJobs)].join(' ')"),
            Is.EqualTo("Planting 3 2 [{\"name\":\"Planting\",\"workType\":\"Seeding\",\"lastWorked\":\"2026-04-20\"},{\"name\":\"Strip till\",\"workType\":\"\",\"lastWorked\":\"2026-04-02\"}]"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return dir!.FullName;
    }
}
