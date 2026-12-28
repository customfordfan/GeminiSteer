// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// A trailed implement's largest angle to the tractor (<see cref="ToolConfig.TrailingMaxAngle"/>) is the tool
/// profile's: each implement's drawbar touches the tyre at its own angle. No limit (0) in a new profile, in one saved
/// before the setting and in an AgOpenGPS profile read in. Fork only.
/// </summary>
[TestFixture]
public class TrailedMaxAngleProfileTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-toolangle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    [Test]
    public void The_angle_is_saved_with_the_tool_profile_and_another_profile_brings_its_own()
    {
        var drill = new ConfigurationStore();
        drill.Tool.TrailingMaxAngle = 75;
        ToolProfileJsonService.Save(_dir, "Drill", drill);
        ToolProfileJsonService.Save(_dir, "Sprayer", new ConfigurationStore());

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_dir, "Drill", d), Is.True);
        Assert.That(d.Tool.TrailingMaxAngle, Is.EqualTo(75), "saved with the profile");
        Assert.That(ToolProfileJsonService.Load(_dir, "Sprayer", d), Is.True);
        Assert.That(d.Tool.TrailingMaxAngle, Is.EqualTo(0), "the other profile has none");
    }

    [Test]
    public void A_profile_saved_before_the_setting_has_no_limit_and_one_out_of_range_is_refused()
    {
        var drill = new ConfigurationStore();
        drill.Tool.TrailingMaxAngle = 75;
        ToolProfileJsonService.Save(_dir, "Old", drill);
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var tool = node["tool"]!.AsObject();
        Assert.That(tool["trailingMaxAngle"]?.GetValue<double>(), Is.EqualTo(75), "the setting is written");
        tool.Remove("trailingMaxAngle");
        File.WriteAllText(path, node.ToJsonString());

        var d = new ConfigurationStore();
        d.Tool.TrailingMaxAngle = 60; // the implement open before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", d), Is.True);
        Assert.That(d.Tool.TrailingMaxAngle, Is.EqualTo(0), "no limit, as before the setting");

        tool["trailingMaxAngle"] = 400;
        File.WriteAllText(path, node.ToJsonString());
        d.Tool.TrailingMaxAngle = 60; // the implement open before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", d), Is.True);
        Assert.That(d.Tool.TrailingMaxAngle, Is.EqualTo(60), "out of the range: refused, the value before kept (official #1099)");
    }

    [Test]
    public void A_new_tool_profile_and_an_AgOpenGPS_profile_have_no_limit()
    {
        var store = new ConfigurationStore();
        store.Tool.TrailingMaxAngle = 75;
        new TestToolProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(store.Tool.TrailingMaxAngle, Is.EqualTo(0), "a new implement");

        store.Tool.TrailingMaxAngle = 75;
        AgOpenGpsSettings.ApplyToStore(new Dictionary<string, string>(), "Imported", "Imported.xml", store);
        Assert.That(store.Tool.TrailingMaxAngle, Is.EqualTo(0), "AgOpenGPS springs the implement back instead");
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
