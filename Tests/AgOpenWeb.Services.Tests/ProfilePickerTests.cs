// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Profile;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The Vehicle &amp; Tool picker's commands, as the careless operator of the Vehicle &amp; Tool
/// scenarios sent them: New keeps the profile in use and the next measurements overwrote it,
/// a name with a slash went into a sub-folder, one with <c>../</c> outside the Vehicles
/// folder, <c>PUMA</c> beside <c>Puma</c> was a second file on Linux only, and the refusals
/// said nothing.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class ProfilePickerTests
{
    private string _root = null!, _vehicles = null!, _tools = null!;
    private ConfigurationStore _store = null!;
    private ConfigurationService _cfg = null!;
    private AppSettings _settings = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "AgOpenWeb-Picker-" + Guid.NewGuid().ToString("N"));
        _vehicles = Path.Combine(_root, "Documents", "Vehicles");
        _tools = Path.Combine(_root, "Documents", "Tools");
        Directory.CreateDirectory(_vehicles);
        Directory.CreateDirectory(_tools);
        _store = new ConfigurationStore();
        ConfigurationStore.SetInstance(_store);
        _settings = new AppSettings();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(_settings);
        _cfg = new ConfigurationService(
            new TestVehicleProfileService(_vehicles), new TestToolProfileService(_tools), settings, _store);

        // A Case Puma with the 8 m sprayer in use, and a vineyard tractor saved beside it.
        _store.Vehicle.Wheelbase = 2.10;
        _cfg.SaveProfiles("Vineyard", "Sprayer");
        _store.Vehicle.Wheelbase = 2.88;
        _cfg.SaveProfiles("Puma", "Sprayer");
        Assume.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string? Send(string cmd, string arg) => ProfilePicker.Apply(_store, _cfg, cmd, arg);

    private double SavedWheelbase(string vehicle)
    {
        var probe = new ConfigurationStore();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings());
        var cfg = new ConfigurationService(new TestVehicleProfileService(_vehicles), new TestToolProfileService(_tools),
            settings, probe);
        Assume.That(cfg.LoadProfiles(vehicle, "Sprayer"), Is.True);
        return probe.Vehicle.Wheelbase;
    }

    [Test]
    public void New_saves_the_live_settings_under_the_new_name_and_puts_it_in_use()
    {
        _store.Vehicle.Wheelbase = 2.40;

        Assert.That(Send("profile.new", "vehicle\tPuma copy"), Is.Null);

        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Puma copy"));
        Assert.That(_settings.LastUsedVehicleProfile, Is.EqualTo("Puma copy"));
        // The next measurement and Save go to the new profile; the Puma keeps its own.
        _store.Vehicle.Wheelbase = 2.50;
        _cfg.SaveProfiles(_store.ActiveVehicleProfileName, _store.ActiveToolProfileName);
        Assert.That(SavedWheelbase("Puma"), Is.EqualTo(2.88));
        Assert.That(SavedWheelbase("Puma copy"), Is.EqualTo(2.50));
    }

    [Test]
    public void New_tool_puts_the_new_tool_in_use()
    {
        Assert.That(Send("profile.new", "tool\tSprayer 12 m"), Is.Null);
        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Sprayer 12 m"));
        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Puma"));
        Assert.That(File.Exists(Path.Combine(_tools, "Sprayer 12 m.json")), Is.True);
    }

    [Test]
    public void New_tool_starts_with_sections_only_not_the_picture_of_the_tool_in_use()
    {
        // A manure spreader made new with the seed drill in use was drawn as the seed drill (both trailed).
        _store.Tool.Picture = ToolPicture.SeedDrill;
        _store.Tool.ImportedPicture = "0123456789abcdef";
        _cfg.SaveProfiles(_store.ActiveVehicleProfileName, _store.ActiveToolProfileName);
        Assume.That(_store.Tool.ImportedPicture, Is.EqualTo("0123456789abcdef"));

        Assert.That(Send("profile.new", "tool\tManure spreader"), Is.Null);

        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.None));
        Assert.That(_store.Tool.ImportedPicture, Is.Empty);
        // Saved so, and the tool it was made from keeps its own picture.
        Assume.That(_cfg.LoadProfiles("Puma", "Manure spreader"), Is.True);
        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.None));
        Assume.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.SeedDrill));
        Assert.That(_store.Tool.ImportedPicture, Is.EqualTo("0123456789abcdef"));
    }

    [Test]
    public void New_tool_made_for_an_implement_has_its_picture_and_its_type()
    {
        // The implement chosen in the picker's list: a trailed manure spreader made with a front boom in use.
        _store.Tool.SetToolType("front");
        _store.Tool.Picture = ToolPicture.FrontSprayer;
        _store.Tool.ImportedPicture = "0123456789abcdef";
        _cfg.SaveProfiles(_store.ActiveVehicleProfileName, _store.ActiveToolProfileName);

        Assert.That(Send("profile.new", "tool\tManure spreader\t" + (int)ToolPicture.ManureSpreader + "\ttrailing"), Is.Null);

        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Manure spreader"));
        // Saved so, and the tool in use before keeps its own.
        Assume.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
        Assert.That(_store.Tool.IsToolFrontFixed, Is.True);
        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.FrontSprayer));
        Assume.That(_cfg.LoadProfiles("Puma", "Manure spreader"), Is.True);
        Assert.That(_store.Tool.IsToolTrailing, Is.True);
        Assert.That(_store.Tool.IsToolFrontFixed, Is.False);
        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.ManureSpreader));
        Assert.That(_store.Tool.ImportedPicture, Is.Empty);
    }

    [TestCase("tool\tNew one\t0\ttrailing")]
    [TestCase("tool\tNew one\t9999\ttrailing")]
    [TestCase("tool\tNew one\t-5\ttrailing")]
    [TestCase("tool\tNew one\tx\ttrailing")]
    [TestCase("tool\tNew one\t5\ttowed")]
    [TestCase("tool\tVINEYARD TOOL\t5\ttrailing")]
    public void New_tool_for_an_implement_there_is_not_changes_nothing(string arg)
    {
        Assume.That(Send("profile.new", "tool\tVineyard tool"), Is.Null);
        _store.Tool.SetToolType("rear");
        _store.Tool.Picture = ToolPicture.Roller;

        Assert.That(Send("profile.new", arg), Is.Not.Null.And.Not.Empty);

        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Vineyard tool"));
        Assert.That(_store.Tool.IsToolRearFixed, Is.True);
        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.Roller));
        Assert.That(File.Exists(Path.Combine(_tools, "New one.json")), Is.False);
    }

    [Test]
    public void New_tool_for_a_combine_is_only_a_front_implement()
    {
        _store.Vehicle.Type = AgOpenWeb.Models.VehicleType.Harvester;
        _store.Tool.SetToolType("front");

        Assert.That(Send("profile.new", "tool\tManure spreader\t" + (int)ToolPicture.ManureSpreader + "\ttrailing"), Does.Contain("only a front implement"));
        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Sprayer"));
        Assert.That(Send("profile.new", "tool\tGrain header\t" + (int)ToolPicture.GrainHeader + "\tfront"), Is.Null);
        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Grain header"));
    }

    [Test]
    public void New_vehicle_keeps_the_tool_s_picture()
    {
        _store.Tool.Picture = ToolPicture.SeedDrill;
        Assert.That(Send("profile.new", "vehicle\tPuma copy"), Is.Null);
        Assert.That(_store.Tool.Picture, Is.EqualTo(ToolPicture.SeedDrill));
    }

    [TestCase("Puma 180/CVX")]
    [TestCase("../outside")]
    [TestCase("..\\outside")]
    [TestCase("C:")]
    [TestCase("What?")]
    [TestCase(" ")]
    [TestCase("Puma.")]
    public void A_name_that_is_no_file_name_is_refused_and_nothing_is_written(string name)
    {
        string? said = Send("profile.new", "vehicle\t" + name);

        Assert.That(said, Is.Not.Null.And.Not.Empty);
        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Puma"));
        Assert.That(Directory.GetDirectories(_vehicles), Is.Empty, "no sub-folder");
        Assert.That(Directory.GetFiles(Path.Combine(_root, "Documents"), "*.json"), Is.Empty, "nothing beside the folder");
        Assert.That(Send("profile.rename", "vehicle\tVineyard\t" + name), Is.Not.Null);
        Assert.That(File.Exists(Path.Combine(_vehicles, "Vineyard.json")), Is.True);
    }

    [TestCase("Vineyard")]
    [TestCase("VINEYARD")]
    public void New_with_the_name_of_another_profile_is_refused_not_overwritten(string name)
    {
        _store.Vehicle.Wheelbase = 2.40;

        Assert.That(Send("profile.new", "vehicle\t" + name), Is.EqualTo("There is already a vehicle profile named 'Vineyard'"));
        Assert.That(SavedWheelbase("Vineyard"), Is.EqualTo(2.10));
        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Puma"));
    }

    [Test]
    public void Rename_onto_another_profile_is_refused_a_case_only_rename_is_not()
    {
        Assert.That(Send("profile.rename", "vehicle\tVineyard\tpuma"), Is.EqualTo("There is already a vehicle profile named 'Puma'"));
        Assert.That(Send("profile.rename", "vehicle\tVineyard\tVineyard 80 hp"), Is.Null);
        Assert.That(Send("profile.rename", "vehicle\tPuma\tPUMA"), Is.Null);
        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("PUMA"));
    }

    [Test]
    public void A_rename_the_disk_refuses_says_what_the_disk_said()
    {
        // Sourcery on fork #513: a vehicle's AutoSteer file that could not follow its rename read
        // "could not be renamed", as a name already taken does. A folder where the file should go
        // makes the move fail.
        Assume.That(File.Exists(Path.Combine(_vehicles, "Vineyard.AutoSteer.json")), Is.True);
        Directory.CreateDirectory(Path.Combine(_vehicles, "Vineyard 80 hp.AutoSteer.json"));

        string? said = Send("profile.rename", "vehicle\tVineyard\tVineyard 80 hp");

        Assert.That(said, Does.StartWith("The vehicle profile 'Vineyard' could not be renamed: ")
            .And.Contain("AutoSteer settings could not be renamed with it").And.Contain("keeps its name"));
        Assert.That(File.Exists(Path.Combine(_vehicles, "Vineyard.json")), Is.True, "put back");
    }

    [Test]
    public void Delete_says_why_it_is_refused()
    {
        Assert.That(Send("profile.delete", "vehicle\tPuma"), Is.EqualTo("The vehicle profile in use can't be deleted: load another one first"));
        Assert.That(Send("profile.delete", "vehicle\tGhost"), Is.EqualTo("There is no vehicle profile named 'Ghost'"));
        Assert.That(Send("profile.delete", "vehicle\t../Vehicles/Vineyard"), Is.Not.Null);
        Assert.That(File.Exists(Path.Combine(_vehicles, "Vineyard.json")), Is.True);

        Assert.That(Send("profile.delete", "vehicle\tVineyard"), Is.Null);
        Assert.That(File.Exists(Path.Combine(_vehicles, "Vineyard.json")), Is.False);
    }

    [Test]
    public void A_profile_the_picker_does_not_list_is_not_loaded()
    {
        Assert.That(Send("profile.load", "Ghost\tSprayer"), Is.EqualTo("There is no vehicle profile named 'Ghost'"));
        Assert.That(Send("profile.load", "../Vehicles/Vineyard\tSprayer"), Is.Not.Null);
        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Puma"));
        Assert.That(_store.Vehicle.Wheelbase, Is.EqualTo(2.88));

        Assert.That(Send("profile.load", "Vineyard\tSprayer"), Is.Null);
        Assert.That(_store.Vehicle.Wheelbase, Is.EqualTo(2.10));
    }

    [Test]
    public void A_combine_loaded_with_a_trailed_implement_gets_it_in_front_and_is_told()
    {
        _store.Vehicle.Type = VehicleType.Harvester;
        _cfg.SaveProfiles("Combine", "Sprayer");
        _store.Vehicle.Type = VehicleType.Tractor;
        _store.Tool.SetToolType("trailing");
        _cfg.SaveProfiles("Puma", "Mower");

        Assert.That(Send("profile.load", "Combine\tMower"), Is.EqualTo("Implement set to front: a combine takes only a front implement"));
        Assert.That(_store.Tool.IsToolFrontFixed, Is.True);
    }

    [Test]
    public void A_pair_loaded_by_the_picker_is_written_to_the_log_with_the_command_and_the_pair_before_it()
    {
        // A hand test loaded the boom; Configure Tool… then loaded the seed drill picked in the list,
        // and the bug report showed it only by the per-implement toast (6 Dec 2026).
        _cfg.SaveProfiles("Puma", "Seed drill");
        Assume.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
        var lines = new List<string>();
        var log = new ListLogger(lines);

        Assert.That(ProfilePicker.Apply(_store, _cfg, "profile.configureTool", "Sprayer", log), Is.Null);
        Assert.That(lines, Is.Empty, "the tool in use is configured, nothing loaded");

        Assert.That(ProfilePicker.Apply(_store, _cfg, "profile.configureTool", "Seed drill", log), Is.Null);
        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Seed drill"));
        Assert.That(lines, Is.EqualTo(new[] { "[Profile] profile.configureTool: Puma / Seed drill loaded (was Puma / Sprayer)" }));

        Assert.That(ProfilePicker.Apply(_store, _cfg, "profile.load", "Vineyard\tSprayer", log), Is.Null);
        Assert.That(lines[^1], Is.EqualTo("[Profile] profile.load: Vineyard / Sprayer loaded (was Puma / Seed drill)"));

        Assert.That(ProfilePicker.Apply(_store, _cfg, "profile.load", "Ghost\tSprayer", log), Is.Not.Null);
        Assert.That(lines, Has.Count.EqualTo(2), "a load refused writes no line");
    }

    [Test]
    public void A_tool_profile_that_does_not_read_is_said_with_the_tool_still_in_use_never_as_loaded()
    {
        // Sourcery on fork #598: the tool is read best-effort, so a tool file that does not read left the tool before
        // it in use, and the log said the one asked for was loaded.
        _cfg.SaveProfiles("Puma", "Seed drill");
        Assume.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
        foreach (var f in Directory.GetFiles(_tools, "Seed drill.json*")) File.Delete(f);
        File.WriteAllText(Path.Combine(_tools, "Seed drill.json"), "{ this is not a tool profile");
        var lines = new List<string>();

        var told = ProfilePicker.Apply(_store, _cfg, "profile.load", "Vineyard\tSeed drill", new ListLogger(lines));

        Assert.That(_store.ActiveVehicleProfileName, Is.EqualTo("Vineyard"));
        Assert.That(_store.ActiveToolProfileName, Is.EqualTo("Sprayer"), "the tool before it is still in use");
        Assert.That(_cfg.LastToolProfileNotRead, Is.True);
        Assert.That(told, Is.EqualTo("The tool profile 'Seed drill' could not be read: 'Sprayer' is still in use"));
        Assert.That(lines, Is.EqualTo(new[]
        {
            "[Profile] profile.load: the tool profile Seed drill could not be read; Vineyard / Sprayer in use (was Puma / Sprayer)",
        }));
    }

    [Test]
    public void The_tool_in_use_asked_for_again_and_not_read_is_said_by_the_load_s_own_answer()
    {
        // Sourcery on fork #618: asked for the tool already in use, a tool file that does not read leaves that name in
        // the store, with its settings from before the load, and the name compared said it was loaded.
        var cfg = Substitute.For<IConfigurationService>();
        cfg.GetAvailableProfiles().Returns(new[] { "Puma", "Vineyard" });
        cfg.GetAvailableToolProfiles().Returns(new[] { "Sprayer" });
        _store.ActiveVehicleProfileName = "Puma";
        _store.ActiveToolProfileName = "Sprayer";
        cfg.LoadProfiles("Vineyard", "Sprayer").Returns(_ => { _store.ActiveVehicleProfileName = "Vineyard"; return true; });
        cfg.LastToolProfileNotRead.Returns(true);
        var lines = new List<string>();

        var told = ProfilePicker.Apply(_store, cfg, "profile.load", "Vineyard\tSprayer", new ListLogger(lines));

        Assert.That(told, Is.EqualTo("The tool profile 'Sprayer' could not be read: its settings in use are kept"));
        Assert.That(lines, Is.EqualTo(new[]
        {
            "[Profile] profile.load: the tool profile Sprayer could not be read; Vineyard / Sprayer in use (was Puma / Sprayer)",
        }));
    }

    [Test]
    public void A_tool_profile_that_does_not_read_after_an_older_combined_vehicle_profile_names_the_vehicle_as_the_source()
    {
        // Sourcery on fork #618's third round: a v1 vehicle profile sets the tool as it is read, so the tool settings
        // in use were its own, and the picker said the tool before the load was kept.
        var old = new ConfigurationStore();
        old.Tool.Width = 7.5;
        old.NumSections = 3;
        for (int i = 0; i < 3; i++) old.Tool.SetSectionWidth(i, 250);
        ProfileJsonServiceV1.Save(_vehicles, "Old tractor", old);
        _cfg.SaveProfiles("Puma", "Seed drill");
        Assume.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
        foreach (var f in Directory.GetFiles(_tools, "Seed drill.json*")) File.Delete(f);
        File.WriteAllText(Path.Combine(_tools, "Seed drill.json"), "{ this is not a tool profile");
        var lines = new List<string>();

        var told = ProfilePicker.Apply(_store, _cfg, "profile.load", "Old tractor\tSeed drill", new ListLogger(lines));

        Assert.That(_store.Tool.Width, Is.EqualTo(7.5), "the tool settings in use are the vehicle profile's");
        Assert.That(_cfg.LastToolSettingsFromVehicle, Is.True);
        Assert.That(told, Is.EqualTo("The tool profile 'Seed drill' could not be read: the tool settings in use are the ones in the vehicle profile 'Old tractor'"));
        Assert.That(lines, Is.EqualTo(new[]
        {
            "[Profile] profile.load: the tool profile Seed drill could not be read; the tool settings in use are the ones in the vehicle profile Old tractor (an older combined profile), named Sprayer (was Puma / Sprayer)",
        }));

        // A vehicle profile of its own kind leaves the tool before it, and says so as before (the file that did not
        // read was put aside as it was read).
        Assume.That(ProfilePicker.Apply(_store, _cfg, "profile.load", "Puma\tSprayer"), Is.Null);
        File.WriteAllText(Path.Combine(_tools, "Seed drill.json"), "{ this is not a tool profile");
        Assert.That(ProfilePicker.Apply(_store, _cfg, "profile.load", "Vineyard\tSeed drill"),
            Is.EqualTo("The tool profile 'Seed drill' could not be read: 'Sprayer' is still in use"));
        Assert.That(_cfg.LastToolSettingsFromVehicle, Is.False);
    }

    [Test]
    public void An_AgOpenGPS_vehicle_profile_with_no_tool_settings_replaces_the_tool_before_it_all_the_same()
    {
        // Sourcery on fork #618's fourth round asked whether a vehicle .XML with no tool settings leaves the tool before
        // it in use, so that "the tool settings in use are the ones in the vehicle profile" would be wrong. It does not:
        // AgOpenGpsSettings.ApplyToStore sets every tool setting and the sections, from the file or AgOpenGPS's own.
        _store.Tool.Width = 8.0;                         // the 8 m sprayer in use
        File.WriteAllText(Path.Combine(_vehicles, "Old tractor.XML"),
            "<?xml version=\"1.0\"?><settings><setting name=\"setVehicle_wheelbase\"><value>2.6</value></setting></settings>");
        foreach (var f in Directory.GetFiles(_tools, "Seed drill.json*")) File.Delete(f);
        File.WriteAllText(Path.Combine(_tools, "Seed drill.json"), "{ this is not a tool profile");

        var told = ProfilePicker.Apply(_store, _cfg, "profile.load", "Old tractor\tSeed drill");

        Assert.That(_store.Vehicle.Wheelbase, Is.EqualTo(2.6));
        Assert.That(_store.Tool.Width, Is.EqualTo(6.0), "AgOpenGPS's tool width, not the sprayer's");
        Assert.That(_cfg.LastToolSettingsFromVehicle, Is.True);
        Assert.That(told, Is.EqualTo("The tool profile 'Seed drill' could not be read: the tool settings in use are the ones in the vehicle profile 'Old tractor'"));
    }

    [Test]
    public void A_tool_profile_read_resets_what_the_load_before_said()
    {
        _cfg.SaveProfiles("Puma", "Sprayer");
        File.WriteAllText(Path.Combine(_tools, "Broken.json"), "{ this is not a tool profile");
        Assume.That(_cfg.LoadProfiles("Puma", "Broken"), Is.True);
        Assume.That(_cfg.LastToolProfileNotRead, Is.True);

        Assert.That(_cfg.LoadProfiles("Puma", "Sprayer"), Is.True);
        Assert.That(_cfg.LastToolProfileNotRead, Is.False);
    }

    [TestCase("Case Puma 180 CVX", true)]
    [TestCase("Sprayer 8 m (8 x 1 m)", true)]
    [TestCase("Pulverizador 8 m", true)]
    [TestCase("Trator ç ã é", true)]
    [TestCase("", false)]
    [TestCase("a|b", false)]
    [TestCase("a\tb", false)]
    [TestCase(".hidden", false)]
    [TestCase(" Puma", false)]
    [TestCase("Puma.AutoSteer", false)]
    [TestCase("Puma.autosteer", false)]
    [TestCase("AutoSteer", true)]
    [TestCase("CON", false)]
    [TestCase("nul", false)]
    [TestCase("com1.x", false)]
    [TestCase("Console", true)]
    [TestCase("COM10", true)]
    public void Profile_names(string name, bool ok)
    {
        Assert.That(ProfileNames.WhyNot(name) == null, Is.EqualTo(ok));
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir)
            : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class ListLogger(List<string> into) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) => into.Add(formatter(state, exception));
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
