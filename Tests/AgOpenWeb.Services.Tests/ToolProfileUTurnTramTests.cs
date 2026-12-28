// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Profile;
using AgOpenWeb.Services.Tram;

namespace AgOpenWeb.Services.Tests;

/// <summary>The U-Turn and Tram tabs of the tool configuration are saved with the tool
/// profile (#330). They were saved with the vehicle (tram width with the field), so
/// swapping a drill for a sprayer on one tractor kept the drill's turn and tram
/// settings.</summary>
[TestFixture]
public class ToolProfileUTurnTramTests
{
    private string _tools = null!;
    private string _vehicles = null!;
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "aow-tooluturn-" + Guid.NewGuid().ToString("N"));
        _tools = Path.Combine(_root, "Tools");
        _vehicles = Path.Combine(_root, "Vehicles");
        Directory.CreateDirectory(_tools);
        Directory.CreateDirectory(_vehicles);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_root, true); } catch { } }

    private static ConfigurationStore Sprayer()
    {
        var s = new ConfigurationStore();
        s.Guidance.UTurnRadius = 11.5;
        s.Guidance.UTurnExtension = 32.0;
        s.Guidance.UTurnDistanceFromBoundary = 6.5;
        s.Guidance.UTurnStyle = (int)YouTurnType.KStyle;
        s.Guidance.UTurnSmoothing = 22;
        s.Guidance.MaxTurnLength = 250;
        s.Tram.TramWidth = 21.0;
        s.Guidance.TramPasses = 7;
        s.Guidance.TramDisplay = false;
        s.Guidance.TramLine = 4;
        s.Tram.IsOuterInverted = true;
        s.Tram.HighlightPasses = true;     // the tram passes highlighted (fork only)
        s.Tram.HighlightFirstPass = 3;
        return s;
    }

    private static void AssertSprayer(ConfigurationStore d) => Assert.Multiple(() =>
    {
        Assert.That(d.Guidance.UTurnRadius, Is.EqualTo(11.5));
        Assert.That(d.Guidance.UTurnExtension, Is.EqualTo(32.0));
        Assert.That(d.Guidance.UTurnDistanceFromBoundary, Is.EqualTo(6.5));
        Assert.That(d.Guidance.UTurnStyle, Is.EqualTo((int)YouTurnType.KStyle));
        Assert.That(d.Guidance.UTurnSmoothing, Is.EqualTo(22));
        Assert.That(d.Guidance.MaxTurnLength, Is.EqualTo(250));
        Assert.That(d.Tram.TramWidth, Is.EqualTo(21.0));
        Assert.That(d.Tram.IsOuterInverted, Is.True);
        Assert.That(d.Guidance.TramPasses, Is.EqualTo(7));
        Assert.That(d.Guidance.TramDisplay, Is.False);
        Assert.That(d.Guidance.TramLine, Is.EqualTo(4));
        Assert.That(d.Tram.HighlightPasses, Is.True, "the tram passes highlighted (fork only)");
        Assert.That(d.Tram.HighlightFirstPass, Is.EqualTo(3));
    });

    [Test]
    public void UTurnAndTramSettings_RoundTripThroughTheToolProfile()
    {
        ToolProfileJsonService.Save(_tools, "Sprayer", Sprayer());
        var dst = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_tools, "Sprayer", dst), Is.True);
        AssertSprayer(dst);
    }

    [Test]
    public void LoadingAVehicle_LeavesTheToolsUTurnAndTramSettingsAlone()
    {
        // Another tractor's profile, saved while a drill with other settings was on it.
        VehicleProfileJsonService.Save(_vehicles, "Other tractor", new ConfigurationStore());

        var live = Sprayer();
        Assert.That(VehicleProfileJsonService.Load(_vehicles, "Other tractor", live), Is.True);
        AssertSprayer(live);
    }

    [Test]
    public void SwitchingTools_OnOneTractor_BringsEachToolsSettings()
    {
        var store = Sprayer();
        ToolProfileJsonService.Save(_tools, "Sprayer", store);
        ToolProfileJsonService.Save(_tools, "Drill", new ConfigurationStore());

        Assert.That(ToolProfileJsonService.Load(_tools, "Drill", store), Is.True);
        var def = new GuidanceConfig();
        Assert.Multiple(() =>
        {
            Assert.That(store.Guidance.UTurnRadius, Is.EqualTo(def.UTurnRadius));
            Assert.That(store.Guidance.UTurnDistanceFromBoundary, Is.EqualTo(def.UTurnDistanceFromBoundary));
            Assert.That(store.Tram.TramWidth, Is.EqualTo(new TramConfig().TramWidth));
            Assert.That(store.Guidance.TramPasses, Is.EqualTo(def.TramPasses));
        });

        Assert.That(ToolProfileJsonService.Load(_tools, "Sprayer", store), Is.True);
        AssertSprayer(store);
    }

    [Test]
    public void AToolFileWithoutTheSections_LoadsTheDefaults_NotThePreviousTool()
    {
        ToolProfileJsonService.Save(_tools, "Plain", new ConfigurationStore());
        var path = Path.Combine(_tools, "Plain.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.That(node.Remove("youTurn"), Is.True, "the U-turn section is written");
        Assert.That(node.Remove("tram"), Is.True, "the tram section is written");
        File.WriteAllText(path, node.ToJsonString());

        var dst = Sprayer();   // as left by the tool that was active before
        Assert.That(ToolProfileJsonService.Load(_tools, "Plain", dst), Is.True);

        var def = new GuidanceConfig();
        Assert.Multiple(() =>
        {
            Assert.That(dst.Guidance.UTurnRadius, Is.EqualTo(def.UTurnRadius));
            Assert.That(dst.Guidance.UTurnExtension, Is.EqualTo(def.UTurnExtension));
            Assert.That(dst.Guidance.UTurnDistanceFromBoundary, Is.EqualTo(def.UTurnDistanceFromBoundary));
            Assert.That(dst.Guidance.UTurnStyle, Is.EqualTo(def.UTurnStyle));
            Assert.That(dst.Guidance.UTurnSmoothing, Is.EqualTo(def.UTurnSmoothing));
            Assert.That(dst.Guidance.MaxTurnLength, Is.EqualTo(GuidanceConfig.DefaultMaxTurnLength));
            Assert.That(dst.Tram.TramWidth, Is.EqualTo(new TramConfig().TramWidth));
            Assert.That(dst.Guidance.TramPasses, Is.EqualTo(def.TramPasses));
            Assert.That(dst.Guidance.TramDisplay, Is.EqualTo(def.TramDisplay));
            Assert.That(dst.Guidance.TramLine, Is.EqualTo(def.TramLine));
            Assert.That(dst.Tram.IsOuterInverted, Is.False);
            Assert.That(dst.Tram.HighlightPasses, Is.False, "no tram passes highlighted by definition");
            Assert.That(dst.Tram.HighlightFirstPass, Is.EqualTo(1));
        });
    }

    [Test]
    public void OpeningAField_LeavesTheToolsTramSettingsAlone()
    {
        string field = Path.Combine(_root, "Field");
        Directory.CreateDirectory(field);

        // A field saved while another tool's tram settings were live...
        var other = new TramConfig { TramWidth = 36.0, StartPass = 5, IsOuterInverted = false };
        TramConfigFileService.Save(field, other);

        // ...opened with the sprayer on: its width, first pass and outer/inner stay.
        var tram = new TramConfig { TramWidth = 21.0, StartPass = 3, IsOuterInverted = true };
        TramConfigFileService.Load(field, tram);

        Assert.Multiple(() =>
        {
            Assert.That(tram.TramWidth, Is.EqualTo(21.0));
            Assert.That(tram.StartPass, Is.EqualTo(3));
            Assert.That(tram.IsOuterInverted, Is.True);
        });
    }

    [TestCase("goAroundRadius", 0.0)]
    [TestCase("goAroundRadius", 900.0)]
    [TestCase("goAroundMargin", -2.0)]
    [TestCase("goAroundMargin", 90.0)]
    [TestCase("entryStraight", 500.0)]
    [TestCase("entryStraight", -3.0)]
    public void GoAroundAndLineEntrySettings_OutOfRangeInAFile_AreRefusedAndTheOperatorIsTold(string key, double bad)
    {
        // A profile edited by hand, or written by a build with other limits: a Go around radius of
        // 0 bent the pass at a corner, a margin of 0 took the implement along the tree's bark, and
        // 500 m of straight before the crop found no way onto any pass. The store refuses them
        // (official #1099): the setting keeps the value it had, and the operator is told.
        RefusedFromTheFile(key, bad);
    }

    [TestCase("goAroundRadius", "NaN")]
    [TestCase("goAroundRadius", "Infinity")]
    [TestCase("goAroundMargin", "NaN")]
    [TestCase("entryStraight", "NaN")]
    [TestCase("entryStraight", "Infinity")]
    public void GoAroundAndLineEntrySettings_ThatAreNoNumberInAFile_AreRefused(string key, string bad)
    {
        // The profile files may hold NaN and the infinities: the bend round an obstacle and the way
        // onto a pass were built from no number at all.
        RefusedFromTheFile(key, bad);
    }

    private void RefusedFromTheFile(string key, System.Text.Json.Nodes.JsonNode bad)
    {
        ToolProfileJsonService.Save(_tools, "Odd", new ConfigurationStore());
        string path = Path.Combine(_tools, "Odd.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        Assert.That(root["youTurn"]![key], Is.Not.Null, "the key is written");
        root["youTurn"]![key] = bad;
        File.WriteAllText(path, root.ToJsonString());

        var d = new ConfigurationStore();
        d.Guidance.GoAroundRadius = 9;
        d.Guidance.GoAroundMargin = 2;
        d.Guidance.LineEntryStraight = 7;
        var told = new System.Collections.Generic.List<string>();
        d.FileSettingsRefused += (_, refused) => { foreach (var r in refused) told.Add(r.Reason); };

        Assert.That(ToolProfileJsonService.Load(_tools, "Odd", d), Is.True);
        var defaults = new GuidanceConfig();
        Assert.Multiple(() =>
        {
            Assert.That(d.Guidance.GoAroundRadius, Is.EqualTo(key == "goAroundRadius" ? 9 : defaults.GoAroundRadius));
            Assert.That(d.Guidance.GoAroundMargin, Is.EqualTo(key == "goAroundMargin" ? 2 : defaults.GoAroundMargin));
            Assert.That(d.Guidance.LineEntryStraight, Is.EqualTo(key == "entryStraight" ? 7 : defaults.LineEntryStraight));
            Assert.That(told, Has.Count.EqualTo(1), "the operator is told");
        });
    }

    [Test]
    public void UTurnExitSwungForTheTrailedImplement_IsSavedWithTheToolProfile_AndOffInOneSavedBeforeIt()
    {
        // Fork only: the choice is the implement's (a trailed drill), and a profile saved before
        // it, or loaded after one that had it on, plans the turn for the tractor.
        var drill = new ConfigurationStore();
        drill.Guidance.UTurnForTrailedTool = true;
        ToolProfileJsonService.Save(_tools, "Drill", drill);
        ToolProfileJsonService.Save(_tools, "Boom", new ConfigurationStore());

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_tools, "Drill", d), Is.True);
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.True, "saved with the profile");
        Assert.That(d.Guidance.UTurnForFrontTool, Is.False, "the front implement's choice is another one");
        Assert.That(ToolProfileJsonService.Load(_tools, "Boom", d), Is.True);
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.False, "another implement's profile turns it off");

        // A profile from before the setting: the key is not in the file.
        string file = Path.Combine(_tools, "Drill.json");
        string text = File.ReadAllText(file);
        Assert.That(text, Does.Contain("\"forTrailedTool\": true"));
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\\s*\"forTrailedTool\": true,?", ""));
        d.Guidance.UTurnForTrailedTool = true;
        Assert.That(ToolProfileJsonService.Load(_tools, "Drill", d), Is.True);
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.False, "off unless the profile says on");

        // An AgOpenGPS profile: AgOpenGPS plans for the tractor, whatever the implement open before had.
        d.Guidance.UTurnForTrailedTool = true;
        AgOpenWeb.Services.Profile.AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", d);
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.False, "an AgOpenGPS profile plans for the tractor");
    }

    [Test]
    public void UTurnSizedForTheTrailedImplement_IsSavedWithTheToolProfile_AndOffInOneSavedBeforeIt()
    {
        // Fork only: the whole turn sized for the trailed implement is a second choice on top of
        // the swung exit, saved with the implement's profile and off in one saved before it.
        var drill = new ConfigurationStore();
        drill.Guidance.UTurnForTrailedTool = true;
        drill.Guidance.UTurnTrailedOpen = true;
        ToolProfileJsonService.Save(_tools, "Drill", drill);
        var exitOnly = new ConfigurationStore();
        exitOnly.Guidance.UTurnForTrailedTool = true;
        ToolProfileJsonService.Save(_tools, "Trailer", exitOnly);

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_tools, "Drill", d), Is.True);
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.True);
        Assert.That(d.Guidance.UTurnTrailedOpen, Is.True, "saved with the profile");
        Assert.That(ToolProfileJsonService.Load(_tools, "Trailer", d), Is.True);
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.True, "the swung exit alone");
        Assert.That(d.Guidance.UTurnTrailedOpen, Is.False, "another implement's profile turns it off");

        // A profile from before the setting: the key is not in the file.
        string file = Path.Combine(_tools, "Drill.json");
        string text = File.ReadAllText(file);
        Assert.That(text, Does.Contain("\"trailedOpen\": true"));
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\\s*\"trailedOpen\": true,?", ""));
        d.Guidance.UTurnTrailedOpen = true;
        Assert.That(ToolProfileJsonService.Load(_tools, "Drill", d), Is.True);
        Assert.That(d.Guidance.UTurnTrailedOpen, Is.False, "off unless the profile says on");
        Assert.That(d.Guidance.UTurnForTrailedTool, Is.True, "the swung exit as the profile has it");

        // An AgOpenGPS profile: AgOpenGPS plans for the tractor, whatever the implement open before had.
        d.Guidance.UTurnTrailedOpen = true;
        AgOpenWeb.Services.Profile.AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", d);
        Assert.That(d.Guidance.UTurnTrailedOpen, Is.False, "an AgOpenGPS profile plans for the tractor");
    }

    [Test]
    public void TeardropUTurn_IsSavedWithTheToolProfile_AndOffInOneSavedBeforeIt()
    {
        // Fork only: the teardrop at obstacles is the implement's choice, saved with its profile.
        var boom = new ConfigurationStore();
        boom.Guidance.UTurnTeardrop = true;
        ToolProfileJsonService.Save(_tools, "Boom", boom);
        ToolProfileJsonService.Save(_tools, "Plough", new ConfigurationStore());

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_tools, "Boom", d), Is.True);
        Assert.That(d.Guidance.UTurnTeardrop, Is.True, "saved with the profile");
        Assert.That(ToolProfileJsonService.Load(_tools, "Plough", d), Is.True);
        Assert.That(d.Guidance.UTurnTeardrop, Is.False, "another implement's profile turns it off");

        // A profile from before the setting: the key is not in the file.
        string file = Path.Combine(_tools, "Boom.json");
        string text = File.ReadAllText(file);
        Assert.That(text, Does.Contain("\"teardrop\": true"));
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\\s*\"teardrop\": true,?", ""));
        d.Guidance.UTurnTeardrop = true;
        Assert.That(ToolProfileJsonService.Load(_tools, "Boom", d), Is.True);
        Assert.That(d.Guidance.UTurnTeardrop, Is.False, "off unless the profile says on");

        // An AgOpenGPS profile: AgOpenGPS has no teardrop.
        d.Guidance.UTurnTeardrop = true;
        AgOpenWeb.Services.Profile.AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", d);
        Assert.That(d.Guidance.UTurnTeardrop, Is.False, "an AgOpenGPS profile has no teardrop");
    }

    [Test]
    public void UTurnNearCrop_IsSavedWithTheToolProfile_AndOffInOneSavedBeforeIt()
    {
        // Fork only: U-turns near the crop are the implement's choice (a sprayer with its sections off in the
        // headland), saved with its profile, as the teardrop.
        var boom = new ConfigurationStore();
        boom.Guidance.UTurnNearCrop = true;
        ToolProfileJsonService.Save(_tools, "Boom", boom);
        ToolProfileJsonService.Save(_tools, "Plough", new ConfigurationStore());

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_tools, "Boom", d), Is.True);
        Assert.That(d.Guidance.UTurnNearCrop, Is.True, "saved with the profile");
        Assert.That(ToolProfileJsonService.Load(_tools, "Plough", d), Is.True);
        Assert.That(d.Guidance.UTurnNearCrop, Is.False, "another implement's profile turns it off");

        // A profile from before the setting: the key is not in the file.
        string file = Path.Combine(_tools, "Boom.json");
        string text = File.ReadAllText(file);
        Assert.That(text, Does.Contain("\"nearCrop\": true"));
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "\\s*\"nearCrop\": true,?", ""));
        d.Guidance.UTurnNearCrop = true;
        Assert.That(ToolProfileJsonService.Load(_tools, "Boom", d), Is.True);
        Assert.That(d.Guidance.UTurnNearCrop, Is.False, "off unless the profile says on");

        // An AgOpenGPS profile: AgOpenGPS turns at the turn line.
        d.Guidance.UTurnNearCrop = true;
        AgOpenWeb.Services.Profile.AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", d);
        Assert.That(d.Guidance.UTurnNearCrop, Is.False, "an AgOpenGPS profile turns at the turn line");
    }

    [Test]
    public void DeadEndWay_IsSavedWithTheToolProfile_AndItsDefaultInAnAgOpenGpsProfile()
    {
        // Fork only: the way through the headland at a dead end is the implement's choice, saved with its
        // profile. An AgOpenGPS profile has none, and took the choice of the implement open before
        // (Sourcery on fork #412): it gets the setting's default.
        var spreader = new ConfigurationStore();
        spreader.Guidance.DeadEndWay = DeadEndWayMode.Drive;
        ToolProfileJsonService.Save(_tools, "Spreader", spreader);

        var d = new ConfigurationStore();
        Assert.That(ToolProfileJsonService.Load(_tools, "Spreader", d), Is.True);
        Assert.That(d.Guidance.DeadEndWay, Is.EqualTo(DeadEndWayMode.Drive), "saved with the profile");

        AgOpenWeb.Services.Profile.AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", d);
        Assert.That(d.Guidance.DeadEndWay, Is.EqualTo(GuidanceConfig.DefaultDeadEndWay), "an AgOpenGPS profile has no way through the headland");
    }
}
