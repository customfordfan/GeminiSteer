// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The implement's own steer angle in work (<see cref="ToolConfig.SteerTrimInWork"/>) is the tool profile's: a no-till
/// drill pulls the tractor to one side, a sprayer does not. Nothing added (0) in a new profile, in one saved before the
/// setting and in an AgOpenGPS profile read in. Fork only.
/// </summary>
[TestFixture]
public class SteerTrimProfileTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-tooltrim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    [Test]
    public void The_angle_is_saved_with_the_tool_profile_and_another_profile_brings_its_own()
    {
        var drill = new ConfigurationStore();
        drill.Tool.SteerTrimInWork = 1.4;
        ToolProfileJsonService.Save(_dir, "Drill", drill);
        ToolProfileJsonService.Save(_dir, "Sprayer", new ConfigurationStore());

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_dir, "Drill", d), Is.True);
        Assert.That(d.Tool.SteerTrimInWork, Is.EqualTo(1.4), "saved with the profile");
        Assert.That(ToolProfileJsonService.Load(_dir, "Sprayer", d), Is.True);
        Assert.That(d.Tool.SteerTrimInWork, Is.EqualTo(0), "the other implement adds nothing");
    }

    [Test]
    public void A_profile_saved_before_the_setting_adds_nothing_and_one_out_of_range_is_refused()
    {
        var drill = new ConfigurationStore();
        drill.Tool.SteerTrimInWork = 1.4;
        ToolProfileJsonService.Save(_dir, "Old", drill);
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var tool = node["tool"]!.AsObject();
        Assert.That(tool["steerTrimInWork"]?.GetValue<double>(), Is.EqualTo(1.4), "the setting is written");
        tool.Remove("steerTrimInWork");
        File.WriteAllText(path, node.ToJsonString());

        var d = new ConfigurationStore();
        d.Tool.SteerTrimInWork = 0.8; // the implement open before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", d), Is.True);
        Assert.That(d.Tool.SteerTrimInWork, Is.EqualTo(0), "nothing added, as before the setting");

        tool["steerTrimInWork"] = 40;
        File.WriteAllText(path, node.ToJsonString());
        d.Tool.SteerTrimInWork = 0.8; // the implement open before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", d), Is.True);
        Assert.That(d.Tool.SteerTrimInWork, Is.EqualTo(0.8), "out of the range: refused, the value before kept (official #1099)");
    }

    [Test]
    public void A_new_tool_profile_and_an_AgOpenGPS_profile_add_nothing()
    {
        var store = new ConfigurationStore();
        store.Tool.SteerTrimInWork = 1.4;
        new TestToolProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(store.Tool.SteerTrimInWork, Is.EqualTo(0), "a new implement");

        store.Tool.SteerTrimInWork = 1.4;
        AgOpenGpsSettings.ApplyToStore(new Dictionary<string, string>(), "Imported", "Imported.xml", store);
        Assert.That(store.Tool.SteerTrimInWork, Is.EqualTo(0), "AgOpenGPS has one WAS zero for every implement");
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
