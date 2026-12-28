// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The pass width of every tool profile in the data folder (fork only), which a field's lines saved with no width kept
/// are read against (<c>TrackPassPosition.CountedWidth</c>): a tester's lines saved with his 8 m sprayer opened with his
/// drill nudged by up to 1.4 m (Couto da Ribeira, 5 Dec 2026).
/// </summary>
[TestFixture]
public class ToolProfilePassWidthsTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), "aow-toolwidths-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private void Profile(string name, int sections, double sectionCm, double overlapM)
    {
        var store = new ConfigurationStore { NumSections = sections };
        for (int i = 0; i < sections; i++) store.Tool.SetSectionWidth(i, sectionCm);
        store.Tool.Overlap = overlapM;
        ToolProfileJsonService.Save(_dir, name, store);
    }

    [Test]
    public void Each_profile_gives_its_sections_width_less_its_overlap_and_a_broken_one_is_left_out()
    {
        Profile("Sprayer", 8, 100, 0);       // 8 m
        Profile("Drill", 1, 300, 0.044);     // 2.956 m
        File.WriteAllText(Path.Combine(_dir, "Broken.json"), "{ not json");

        var widths = ToolProfilePassWidths.Read(_dir);

        Assert.That(widths, Is.EquivalentTo(new[] { 8.0, 2.956 }).Using<double>((a, b) => Math.Abs(a - b) < 1e-9));
    }

    [Test]
    public void No_folder_gives_no_widths()
    {
        Assert.That(ToolProfilePassWidths.Read(_dir), Is.Empty);
        Assert.That(ToolProfilePassWidths.Read(null), Is.Empty);
        Assert.That(ToolProfilePassWidths.Read(""), Is.Empty);
    }
}
