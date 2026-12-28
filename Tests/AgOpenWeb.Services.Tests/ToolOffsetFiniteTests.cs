// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The tool offset (<see cref="ToolConfig.Offset"/>) is always a number in the settings page's range. A profile file may
/// hold NaN and the infinities (the profile readers take named floating-point literals, and an AgOpenGPS file is parsed
/// as text), and a screen sends finite numbers only, so only a file edited by hand gave one. Read, it made every GPS cycle
/// throw (the offset curve's bend test) or held the cycle in a loop of int.MaxValue points (the hard obstacle guard), as a
/// huge finite one did too. Since official #1099 the store refuses such a value whoever sends it, and the offset before is
/// kept (fork #688 held it to the range and read no number as 0, which official replaced). These cases are each reader the
/// fork has (the tool profile, the older combined profile, the AgOpenGPS import); official #1101 holds the tool profile.
/// </summary>
[TestFixture]
public class ToolOffsetFiniteTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-tooloffset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    [TestCase(double.NegativeInfinity)]
    [TestCase(double.MaxValue)]
    [TestCase(-1e6)]
    [TestCase(25.5)] // the store lets a length 0.05 ft past its range (a value typed in feet rounds to it)
    public void The_setting_refuses_an_offset_out_of_its_range_whoever_sets_it(double offset)
    {
        var store = new ConfigurationStore();
        store.Tool.Offset = 1.25;
        using var sent = SettingSource.Command(store, "test");
        store.Tool.Offset = offset;
        Assert.That(store.Tool.Offset, Is.EqualTo(1.25), "refused, the offset before kept");
        Assert.That(sent.Refused, Has.Count.EqualTo(1));

        store.Tool.Offset = -25;
        Assert.That(store.Tool.Offset, Is.EqualTo(-25), "a number in the range is kept as it is");
    }

    [Test]
    public void The_settings_page_refuses_what_the_setting_would_not_keep()
    {
        var store = new ConfigurationStore();
        Assert.That(VehicleToolLimits.Check("tool.offset", "25", store), Is.Null, "the furthest kept is taken");
        Assert.That(VehicleToolLimits.Check("tool.offset", "-25", store), Is.Null);
        Assert.That(VehicleToolLimits.Check("tool.offset", "25.01", store), Is.Not.Null, "further is refused");
        Assert.That(VehicleToolLimits.Check("tool.offset", "-25.01", store), Is.Not.Null);
    }

    [TestCase("NaN", 3.0, 1)]
    [TestCase("Infinity", 3.0, 1)]
    [TestCase("-Infinity", 3.0, 1)]
    [TestCase("1.5", 1.5, 0)]
    [TestCase("30", 3.0, 1)]
    [TestCase("-30", 3.0, 1)]
    public void A_tool_profile_edited_by_hand_reads_only_a_number_in_the_settings_range(string written, double read, int refused)
    {
        ToolProfileJsonService.Save(_dir, "Drill", new ConfigurationStore());
        var path = Path.Combine(_dir, "Drill.json");
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["tool"]!.AsObject()["offset"] = Written(written);
        File.WriteAllText(path, node.ToJsonString());

        var store = Opened(out var told);
        Assert.That(ToolProfileJsonService.Load(_dir, "Drill", store), Is.True, "the profile reads");
        Assert.That(store.Tool.Offset, Is.EqualTo(read));
        Assert.That(told(), Is.EqualTo(refused));
    }

    [TestCase("NaN", 3.0, 1)]
    [TestCase("Infinity", 3.0, 1)]
    [TestCase("1.5", 1.5, 0)]
    [TestCase("30", 3.0, 1)]
    public void An_older_combined_profile_edited_by_hand_reads_only_a_number_in_the_settings_range(string written, double read, int refused)
    {
        ProfileJsonServiceV1.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["tool"]!.AsObject()["offset"] = Written(written);
        File.WriteAllText(path, node.ToJsonString());

        var store = Opened(out var told);
        Assert.That(ProfileJsonServiceV1.Load(_dir, "Old", store), Is.True, "the profile reads");
        Assert.That(store.Tool.Offset, Is.EqualTo(read));
        Assert.That(told(), Is.EqualTo(refused));
    }

    [TestCase("NaN", 3.0, 1)]
    [TestCase("Infinity", 3.0, 1)]
    [TestCase("1e400", 3.0, 1)] // read as an infinity
    [TestCase("0.4", 0.4, 0)]
    [TestCase("30", 3.0, 1)]
    public void An_AgOpenGPS_profile_reads_only_a_number_in_the_settings_range(string written, double read, int refused)
    {
        var store = Opened(out var told);
        AgOpenGpsSettings.ApplyToStore(new Dictionary<string, string> { ["setVehicle_toolOffset"] = written },
            "Imported", "Imported.xml", store);
        Assert.That(store.Tool.Offset, Is.EqualTo(read));
        Assert.That(told(), Is.EqualTo(refused));
    }

    // The store with the implement open before (offset 3 m), and how many settings of a file it refused.
    private static ConfigurationStore Opened(out Func<int> told)
    {
        var store = new ConfigurationStore();
        store.Tool.Offset = 3;
        var refused = new List<SettingRefusal>();
        store.FileSettingsRefused += (_, list) => refused.AddRange(list);
        told = () => refused.FindAll(r => r.Setting.EndsWith(nameof(ToolConfig.Offset), StringComparison.Ordinal)).Count;
        return store;
    }

    // A number is written as a JSON number, NaN and the infinities as the named literals the readers take.
    private static JsonNode Written(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
            ? JsonValue.Create(v)
            : JsonValue.Create(text);
}
