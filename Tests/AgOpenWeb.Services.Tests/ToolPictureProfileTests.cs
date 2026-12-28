// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Tests;

/// <summary>The implement's picture on the map (Tool > Type > Picture on the map; fork only) is the
/// tool profile's: the seed drill's profile shows the drill, the sprayer's the boom and its tank.
/// A profile saved before it, or with a value this build does not know, shows the section bars. Its
/// colour (Colour on the map) is the profile's too; without one it is red, the default. So is the painted area's look
/// (the work's texture, the coverage colour with its pattern, or the plain colour); without one, the texture.</summary>
[TestFixture]
public class ToolPictureProfileTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-toolpic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    [TestCaseSource(nameof(EveryPicture))]
    public void The_picture_is_saved_with_the_tool_profile(ToolPicture picture)
    {
        var src = new ConfigurationStore();
        src.Tool.Picture = picture;
        ToolProfileJsonService.Save(_dir, "Implement", src);

        var dst = new ConfigurationStore();
        dst.Tool.Picture = picture == ToolPicture.SeedDrill ? ToolPicture.FrontSprayer : ToolPicture.SeedDrill; // the tool before
        Assert.That(ToolProfileJsonService.Load(_dir, "Implement", dst), Is.True);
        Assert.That(dst.Tool.Picture, Is.EqualTo(picture));
    }

    private static ToolPicture[] EveryPicture() => Enum.GetValues<ToolPicture>();

    [TestCase(null, Description = "saved before the setting")]
    [TestCase(99, Description = "a picture this build does not have")]
    [TestCase(-1)]
    public void A_profile_without_a_known_picture_shows_the_section_bars(int? stored)
    {
        ToolProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var tool = node["tool"]!.AsObject();
        Assert.That(tool.ContainsKey("picture"), Is.True, "the setting is written");
        tool.Remove("picture");
        if (stored is int v) tool["picture"] = v;
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Tool.Picture = ToolPicture.SeedDrill; // the tool that was active before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Tool.Picture, Is.EqualTo(ToolPicture.None));
    }

    [Test]
    public void An_unknown_value_is_refused_and_the_picture_kept()
    {
        var store = new ConfigurationStore();
        store.Tool.Picture = ToolPicture.FrontSprayer;
        using var sent = SettingSource.Command(store, "test");
        store.Tool.Picture = (ToolPicture)99;
        Assert.That(store.Tool.Picture, Is.EqualTo(ToolPicture.FrontSprayer));
        Assert.That(sent.Refused, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_new_tool_profile_has_no_picture()
    {
        var store = new ConfigurationStore();
        store.Tool.Picture = ToolPicture.SeedDrill;
        new TestToolProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(store.Tool.Picture, Is.EqualTo(ToolPicture.None));
    }

    [TestCase(0x1B4F9C)]
    [TestCase(0x000000, Description = "black is a colour")]
    [TestCase(0xFFFFFF)]
    [TestCase(ToolConfig.DefaultPictureColor)]
    public void The_colour_is_saved_with_the_tool_profile(int colour)
    {
        var src = new ConfigurationStore();
        src.Tool.Picture = ToolPicture.RakeFour;
        src.Tool.PictureColor = colour;
        ToolProfileJsonService.Save(_dir, "Implement", src);

        var dst = new ConfigurationStore();
        dst.Tool.PictureColor = 0x123456; // the tool before
        Assert.That(ToolProfileJsonService.Load(_dir, "Implement", dst), Is.True);
        Assert.That(dst.Tool.PictureColor, Is.EqualTo(colour));
    }

    [TestCase(null, Description = "saved before the setting")]
    [TestCase(-1, Description = "the old own colours")]
    public void A_profile_without_a_colour_is_red(int? stored)
    {
        ToolProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var tool = node["tool"]!.AsObject();
        Assert.That(tool.ContainsKey("pictureColor"), Is.True, "the setting is written");
        tool.Remove("pictureColor");
        if (stored is int v) tool["pictureColor"] = v;
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Tool.PictureColor = 0x3B8A3A; // the tool that was active before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Tool.PictureColor, Is.EqualTo(ToolConfig.DefaultPictureColor));
    }

    // A value that is no colour, in a file edited by hand, is refused and the tool before keeps its colour (official #1099).
    [TestCase(0x1000000)]
    [TestCase(-7)]
    public void A_profile_whose_colour_is_not_one_is_refused_and_the_colour_before_kept(int stored)
    {
        ToolProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["tool"]!.AsObject()["pictureColor"] = stored;
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Tool.PictureColor = 0x3B8A3A; // the tool that was active before
        int refused = 0;
        dst.FileSettingsRefused += (_, list) => refused += list.Count;
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Tool.PictureColor, Is.EqualTo(0x3B8A3A));
        Assert.That(refused, Is.EqualTo(1));
    }

    [Test]
    public void A_new_tool_profile_is_red()
    {
        var store = new ConfigurationStore();
        store.Tool.PictureColor = 0x3B8A3A; // the tool that was active before
        new TestToolProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(store.Tool.PictureColor, Is.EqualTo(ToolConfig.DefaultPictureColor));
    }

    [TestCase(PaintedAreaLook.WorkTexture)]
    [TestCase(PaintedAreaLook.ColourWithPattern)]
    [TestCase(PaintedAreaLook.PlainColour)]
    public void The_painted_area_s_look_is_saved_with_the_tool_profile(PaintedAreaLook look)
    {
        var src = new ConfigurationStore();
        src.Tool.Picture = ToolPicture.ReversiblePlough;
        src.Tool.PaintedArea = look;
        ToolProfileJsonService.Save(_dir, "Implement", src);

        var dst = new ConfigurationStore();
        dst.Tool.PaintedArea = look == PaintedAreaLook.PlainColour ? PaintedAreaLook.WorkTexture : PaintedAreaLook.PlainColour; // the tool before
        Assert.That(ToolProfileJsonService.Load(_dir, "Implement", dst), Is.True);
        Assert.That(dst.Tool.PaintedArea, Is.EqualTo(look));
    }

    [TestCase(null, Description = "saved before the setting")]
    [TestCase(3, Description = "a look this build does not have")]
    [TestCase(-1)]
    public void A_profile_without_a_known_look_has_the_work_s_texture(int? stored)
    {
        ToolProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var tool = node["tool"]!.AsObject();
        Assert.That(tool.ContainsKey("paintedArea"), Is.True, "the setting is written");
        tool.Remove("paintedArea");
        if (stored is int v) tool["paintedArea"] = v;
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Tool.PaintedArea = PaintedAreaLook.PlainColour; // the tool that was active before
        Assert.That(ToolProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Tool.PaintedArea, Is.EqualTo(PaintedAreaLook.WorkTexture));
    }

    [Test]
    public void A_new_tool_profile_has_the_work_s_texture()
    {
        var store = new ConfigurationStore();
        store.Tool.PaintedArea = PaintedAreaLook.PlainColour; // the tool that was active before
        new TestToolProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(store.Tool.PaintedArea, Is.EqualTo(PaintedAreaLook.WorkTexture));
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
