// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Fields;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// How high each obstacle stands (<see cref="ObstacleLevel"/>), set in the boundary list's Hard cell:
/// soft, low (a ditch) or hard. A low obstacle is hard (<c>isHard</c> true in the file), so every reader
/// that does not know <c>isLow</c>, an older build or the official one, keeps the tractor and the
/// implement out of it. Only an obstacle is low; the outer boundary stays hard or soft. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class ObstacleLevelTests
{
    private string _root = null!;
    private string _dir = null!;
    private MainViewModelBuilder _b = null!;

    private static BoundaryPolygon Square(double e0, double n0, double side)
    {
        var p = new BoundaryPolygon();
        foreach (var (e, n) in new[] { (e0, n0), (e0 + side, n0), (e0 + side, n0 + side), (e0, n0 + side) })
            p.Points.Add(new BoundaryPoint(e, n, 0));
        p.UpdateBounds();
        return p;
    }

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _root = Path.Combine(Path.GetTempPath(), "aow-obstacle-level-" + Guid.NewGuid().ToString("N"));
        _dir = Path.Combine(_root, "F");
        Directory.CreateDirectory(_dir);
        var b = new Boundary { OuterBoundary = Square(0, 0, 200) };
        b.AddNewObstacle(Square(50, 50, 30)); // a ditch, drawn as a patch
        b.AddNewObstacle(Square(120, 120, 3)); // a tree
        GeoJsonFieldService.Save(new Field
        {
            Name = "F", DirectoryPath = _dir, Origin = new Position { Latitude = 52, Longitude = 5 }, Boundary = b,
        }, tracks: null);
        _b = new MainViewModelBuilder { FieldService = new FieldService() };
        _b.SettingsService.Settings.Returns(new AppSettings { FieldsDirectory = _root });
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, true); } catch { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private static Boundary OnDisk(string dir) => new FieldService().LoadField(dir).Boundary!;

    // The service the backend registers, on the view model's open field and the store the tests set.
    private static LowObstacleService LowObstacles(MainViewModel vm) =>
        new(vm.State.Field, ConfigurationStore.Instance, new InlineUiDispatcher(), Substitute.For<IUiTimerFactory>(),
            NullLogger<LowObstacleService>.Instance);

    // The boundary list's Hard cell, as the page sends it (boundary.level|row:level), through the web wiring's command
    // on a container with the service, as the heads register it.
    private static void SetLevel(MainViewModel vm, int row, ObstacleLevel level) =>
        AgOpenWeb.RemoteWiring.RemoteServerWiring.SetObstacleLevel(vm,
            new ServiceCollection().AddSingleton(LowObstacles(vm)).BuildServiceProvider(), $"{row}:{level.ToName()}");

    private static List<(bool Hard, bool? Low)> InnerFlagsInFile(string dir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "field.geojson")));
        var flags = new List<(bool, bool?)>();
        foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            var props = f.GetProperty("properties");
            if (props.GetProperty("role").GetString() != "inner-boundary") continue;
            flags.Add((props.GetProperty("isHard").GetBoolean(),
                props.TryGetProperty("isLow", out var low) ? low.GetBoolean() : null));
        }
        return flags;
    }

    [Test]
    public async Task A_ditch_marked_low_is_saved_hard_and_low_shown_in_the_list_and_kept_after_a_reopen()
    {
        var vm = _b.Build();
        await vm.OpenFieldAsync(_dir, "F");
        vm.RefreshBoundaryList();
        Assert.That(vm.BoundaryItems.Skip(1).Select(i => i.HardDisplay), Is.All.EqualTo("Hard"), "a new obstacle is hard");

        SetLevel(vm, 1, ObstacleLevel.Low); // Inner 1, the ditch

        Assert.Multiple(() =>
        {
            Assert.That(OnDisk(_dir).InnerBoundaries.Select(i => i.Level),
                Is.EqualTo(new[] { ObstacleLevel.Low, ObstacleLevel.Hard }).AsCollection);
            Assert.That(InnerFlagsInFile(_dir), Is.EqualTo(new (bool, bool?)[] { (true, true), (true, false) }).AsCollection,
                "isHard stays true: a reader without isLow keeps everything out of it");
            Assert.That(vm.State.Field.CurrentBoundary!.InnerBoundaries[0].IsLow, Is.True, "in the live boundary");
            Assert.That(vm.State.Field.CurrentBoundary!.InnerBoundaries[0].IsHard, Is.True, "low is hard for the tractor");
            Assert.That(vm.BoundaryItems[1].IsLow, Is.True);
            Assert.That(vm.BoundaryItems[1].HardDisplay, Is.EqualTo("Low"));
            Assert.That(vm.SelectedBoundaryIndex, Is.EqualTo(1), "the row stays selected");
        });

        await vm.CloseFieldAsync();
        await vm.OpenFieldAsync(_dir, "F");
        vm.RefreshBoundaryList();
        Assert.That(vm.BoundaryItems[1].HardDisplay, Is.EqualTo("Low"), "after a reopen");
        Assert.That(vm.BoundaryItems[2].HardDisplay, Is.EqualTo("Hard"), "the tree stays hard");
    }

    [Test]
    public async Task A_host_without_the_low_obstacles_service_changes_nothing_and_does_not_fail()
    {
        // A harness rig wires the web commands with its own list of services, which may leave it out.
        var vm = _b.Build();
        await vm.OpenFieldAsync(_dir, "F");
        Assert.DoesNotThrow(() => AgOpenWeb.RemoteWiring.RemoteServerWiring.SetObstacleLevel(vm,
            new ServiceCollection().BuildServiceProvider(), "1:low"));
        Assert.That(OnDisk(_dir).InnerBoundaries.Select(i => i.Level),
            Is.EqualTo(new[] { ObstacleLevel.Hard, ObstacleLevel.Hard }).AsCollection);
    }

    [Test]
    public async Task The_operator_is_told_when_the_implement_passes_over_the_field_s_low_obstacles()
    {
        // A front boom whose tool profile passes over low obstacles (fork only): the screen says what the app will do.
        var tool = ConfigurationStore.Instance.Tool;
        tool.IsToolRearFixed = false;
        tool.IsToolFrontFixed = true;
        tool.PassesOverLowObstacles = true;
        var vm = _b.Build();
        var low = LowObstacles(vm);
        low.Notice += vm.ReportFailure; // as the backend joins them (WebBackend.StartServices)
        var told = new List<string>();
        vm.FailureReported += told.Add;
        await vm.OpenFieldAsync(_dir, "F");
        low.Tick();
        Assert.That(told, Is.Empty, "no low obstacle in the field");

        SetLevel(vm, 1, ObstacleLevel.Low); // the ditch
        low.Tick();
        low.Tick();
        Assert.That(told, Is.EqualTo(new[] { "This implement passes over the low obstacle Inner 1: the tractor keeps out of it" })
            .AsCollection, "once");

        tool.PassesOverLowObstacles = false; // the drill's tool profile loaded
        low.Tick();
        Assert.That(told[^1], Is.EqualTo("This implement keeps out of the low obstacles"));

        tool.PassesOverLowObstacles = true; // a trailed implement whose profile says it passes over
        tool.IsToolFrontFixed = false;
        tool.IsToolTrailing = true;
        low.Tick();
        Assert.That(told, Has.Count.EqualTo(2), "a trailed implement keeps out: nothing new to tell");

        tool.IsToolTrailing = false;
        tool.IsToolRearFixed = true; // the sprayer's profile again, on the rear links
        low.Tick();
        await vm.CloseFieldAsync();
        low.Tick();
        Assert.That(told, Has.Count.EqualTo(3), "told again, and nothing when the field closes");
        Assert.That(told[^1], Does.StartWith("This implement passes over the low obstacle Inner 1"));
    }

    [Test]
    public async Task A_field_opened_again_with_no_tick_between_is_told_again()
    {
        // Closed and opened again (or another field with the same low obstacles' names) in one go, with no tick in
        // between: what was told was about the field closed, so the field opened is told afresh (Sourcery on fork #396).
        var tool = ConfigurationStore.Instance.Tool;
        tool.IsToolRearFixed = false;
        tool.IsToolFrontFixed = true;
        tool.PassesOverLowObstacles = true;
        var vm = _b.Build();
        var low = LowObstacles(vm);
        low.Notice += vm.ReportFailure;
        var told = new List<string>();
        vm.FailureReported += told.Add;
        await vm.OpenFieldAsync(_dir, "F");
        SetLevel(vm, 1, ObstacleLevel.Low); // the ditch
        low.Tick();
        Assert.That(told, Has.Count.EqualTo(1));

        await vm.CloseFieldAsync();
        await vm.OpenFieldAsync(_dir, "F");
        low.Tick();
        Assert.That(told, Is.EqualTo(new[]
        {
            "This implement passes over the low obstacle Inner 1: the tractor keeps out of it",
            "This implement passes over the low obstacle Inner 1: the tractor keeps out of it",
        }).AsCollection, "told again for the field opened");
        low.Tick();
        Assert.That(told, Has.Count.EqualTo(2), "once");
    }

    [Test]
    public async Task Switched_off_on_the_Fork_Extras_page_no_obstacle_is_low_and_nothing_is_told_as_official()
    {
        // Fork Extras › Go around, low obstacles and the obstacle tools, off: the official app reads a low obstacle as
        // hard, so the implement passes over none and the operator is told nothing about them; the level is kept.
        var tool = ConfigurationStore.Instance.Tool;
        tool.IsToolRearFixed = false;
        tool.IsToolFrontFixed = true;
        tool.PassesOverLowObstacles = true;
        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.Obstacles;
        var vm = _b.Build();
        var low = LowObstacles(vm);
        low.Notice += vm.ReportFailure;
        var told = new List<string>();
        vm.FailureReported += told.Add;
        await vm.OpenFieldAsync(_dir, "F");
        SetLevel(vm, 1, ObstacleLevel.Low); // the ditch
        low.Tick();
        Assert.That(told, Is.Empty, "nothing told with the extra off");
        Assert.That(vm.State.Field.CurrentBoundary!.InnerBoundaries[0].IsLow, Is.True, "the level kept");

        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.None; // switched on again
        low.Tick();
        Assert.That(told, Is.EqualTo(new[] { "This implement passes over the low obstacle Inner 1: the tractor keeps out of it" })
            .AsCollection);
    }

    [Test]
    public async Task The_cell_goes_from_hard_to_low_to_soft_and_back_to_hard()
    {
        var vm = _b.Build();
        await vm.OpenFieldAsync(_dir, "F");
        vm.RefreshBoundaryList();

        var seen = new List<string>();
        foreach (var level in new[] { ObstacleLevel.Low, ObstacleLevel.Soft, ObstacleLevel.Hard })
        {
            SetLevel(vm, 1, level);
            seen.Add(vm.BoundaryItems[1].HardDisplay);
        }
        Assert.That(seen, Is.EqualTo(new[] { "Low", "Soft", "Hard" }).AsCollection);
        Assert.That(InnerFlagsInFile(_dir)[0], Is.EqualTo((true, (bool?)false)), "hard again, not low");
    }

    [Test]
    public async Task The_same_level_sent_twice_changes_nothing_more()
    {
        var vm = _b.Build();
        await vm.OpenFieldAsync(_dir, "F");
        vm.RefreshBoundaryList();

        SetLevel(vm, 1, ObstacleLevel.Low);
        SetLevel(vm, 1, ObstacleLevel.Low); // a double tap sends the next level twice

        Assert.That(OnDisk(_dir).InnerBoundaries[0].Level, Is.EqualTo(ObstacleLevel.Low));
    }

    [Test]
    public async Task The_hard_toggle_makes_a_low_obstacle_soft_and_then_hard_not_low()
    {
        var vm = _b.Build();
        await vm.OpenFieldAsync(_dir, "F");
        vm.RefreshBoundaryList();
        SetLevel(vm, 1, ObstacleLevel.Low);

        vm.SelectedBoundaryIndex = 1;
        vm.ToggleHardCommand!.Execute(null);
        Assert.That(OnDisk(_dir).InnerBoundaries[0].Level, Is.EqualTo(ObstacleLevel.Soft));
        vm.ToggleHardCommand!.Execute(null);
        Assert.That(OnDisk(_dir).InnerBoundaries[0].Level, Is.EqualTo(ObstacleLevel.Hard),
            "a ditch is marked low on purpose, never by the hard toggle");
    }

    [Test]
    public async Task The_outer_boundary_is_never_low()
    {
        var vm = _b.Build();
        await vm.OpenFieldAsync(_dir, "F");
        vm.RefreshBoundaryList();
        vm.SelectedBoundaryIndex = 0;
        vm.ToggleHardCommand!.Execute(null); // the outer boundary hard

        SetLevel(vm, 0, ObstacleLevel.Low);

        var outer = OnDisk(_dir).OuterBoundary!;
        Assert.That(outer.IsHard, Is.True);
        Assert.That(outer.IsLow, Is.False);
        Assert.That(vm.BoundaryItems[0].HardDisplay, Is.EqualTo("Hard"));
    }

    [Test]
    public void A_file_made_soft_by_a_reader_that_kept_isLow_reads_soft_and_is_written_back_not_low()
    {
        // Another build that does not know isLow keeps it as it is and writes it back: an obstacle made soft
        // there has isHard false and isLow true. A soft obstacle is never low.
        var path = Path.Combine(_dir, "field.geojson");
        var b = OnDisk(_dir);
        b.InnerBoundaries[0].Level = ObstacleLevel.Low;
        GeoJsonFieldService.Save(new Field
        {
            Name = "F", DirectoryPath = _dir, Origin = new Position { Latitude = 52, Longitude = 5 }, Boundary = b,
        }, tracks: null);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var ditch = root["features"]!.AsArray()
            .First(f => (string?)f!["properties"]!["role"] == "inner-boundary")!["properties"]!;
        Assert.That((bool)ditch["isLow"]!, Is.True);
        ditch["isHard"] = false; // made soft by a reader that kept isLow as it was
        File.WriteAllText(path, root.ToJsonString());

        var read = OnDisk(_dir).InnerBoundaries[0];
        Assert.That(read.Level, Is.EqualTo(ObstacleLevel.Soft));
        Assert.That(read.IsLow, Is.False);

        var again = OnDisk(_dir);
        GeoJsonFieldService.Save(new Field
        {
            Name = "F", DirectoryPath = _dir, Origin = new Position { Latitude = 52, Longitude = 5 }, Boundary = again,
        }, tracks: null);
        Assert.That(InnerFlagsInFile(_dir)[0], Is.EqualTo((false, (bool?)false)), "not written back low");
    }
}
