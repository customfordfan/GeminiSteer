// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Headland;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Headland;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Each implement keeps its own headland, U-turn skip choice and chosen line in each field (fork only,
/// <see cref="PerImplementService"/>). A tester
/// sowed with his 3 m drill on the headland made with the 8 m sprayer (24 m at the ends, 8 m at the sides: 2 2/3 drill
/// passes at the sides), Eucaliptal, 3 Dec 2026. The whole chain runs here: the real field service on temporary field
/// folders, the view model's open and close, the tool profile changed in the store, the service joined as the backend
/// joins it (<c>WebBackend.StartServices</c>); a second view model stands for the app started again.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class PerImplementTests
{
    private string _root = null!;
    private string _dir = null!;
    private FieldService _fields = null!;
    private MainViewModel _vm = null!;
    private PerImplementService _service = null!;
    private IGpsPipelineService _pipeline = null!;
    private readonly List<string> _notices = new();
    private readonly List<(string Title, string Message, string Use, string Keep, Action Take)> _asked = new();

    private static ConfigurationStore Store => ConfigurationStore.Instance;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _notices.Clear();
        _asked.Clear();
        _root = Path.Combine(Path.GetTempPath(), "aow-hlimpl-" + Guid.NewGuid().ToString("N"));
        _dir = Path.Combine(_root, "Eucaliptal");
        Directory.CreateDirectory(_dir);
        var outer = new BoundaryPolygon();
        foreach (var (e, n) in new[] { (0.0, 0.0), (100.0, 0.0), (100.0, 200.0), (0.0, 200.0) })
            outer.Points.Add(new BoundaryPoint(e, n, 0));
        outer.UpdateBounds();
        var field = new Field
        {
            Name = "Eucaliptal", DirectoryPath = _dir,
            Origin = new Position { Latitude = 39.5, Longitude = -8.2 },
            Boundary = new Boundary { OuterBoundary = outer },
        };
        var north = new Track
        {
            Name = "A+ 15:45", Type = TrackType.ABLine, IsVisible = true,
            Points = new() { new Vec3(50, 0, 0), new Vec3(50, 100, 0) },
        };
        var across = new Track
        {
            Name = "Across", Type = TrackType.ABLine, IsVisible = true,
            Points = new() { new Vec3(0, 100, Math.PI / 2), new Vec3(100, 100, Math.PI / 2) },
        };
        Services.GeoJson.GeoJsonFieldService.Save(field, tracks: new List<Track> { north, across });
        Sprayer();
        NewApp();
    }

    [TearDown]
    public void TearDown()
    {
        _service.Stop();
        try { Directory.Delete(_root, true); } catch { }
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    private void NewApp()
    {
        _service?.Stop();
        _fields = new FieldService();
        var b = new MainViewModelBuilder { FieldService = _fields };
        b.SettingsService.Settings.Returns(new AppSettings { FieldsDirectory = _root });
        _vm = b.Build();
        _vm.FailureReported += _notices.Add;
        _pipeline = Substitute.For<IGpsPipelineService>();
        _service = new PerImplementService(_fields, Store, _pipeline, new InlineUiDispatcher(),
            NullLogger<PerImplementService>.Instance);
        _service.Notice += _notices.Add;
        _service.Ask += (t, m, u, k, take) => _asked.Add((t, m, u, k, take));
        _service.Changed += _vm.ReloadForImplement;
        _vm.FieldFullyLoaded += _service.OnFieldLoaded;
        _service.Start();
    }

    // The tool profiles: the profile's settings are loaded before its name is set, as ToolProfileJsonService does.
    private static void Tool(string name, double width, double radius, double distance)
    {
        Store.NumSections = 1;
        Store.Tool.SetSectionWidth(0, width * 100);
        Store.Tool.Width = width;
        Store.Tool.Overlap = 0;
        Store.Guidance.UTurnRadius = radius;
        Store.Guidance.UTurnDistanceFromBoundary = distance;
        Store.ActiveToolProfileName = name;
    }

    private static void Sprayer() => Tool("Sprayer 8 m", 8, 5.4, 1.5);
    private static void Drill() => Tool("Drill 3 m", 3, 8, 2);

    private async Task OpenAsync() => await _vm.OpenFieldAsync(_dir, "Eucaliptal");

    private (double Ends, double Sides) Headland()
    {
        var seg = _vm.HeadlandSegments.Single();
        Assert.That(seg.Type, Is.EqualTo(HeadlandSegmentType.AlongPasses));
        Assert.That(_vm.HasHeadland, Is.True);
        return (seg.Offset, seg.SideOffset);
    }

    private (double Ends, double Sides) HeadlandInTheFieldsFile()
    {
        var seg = HeadlandSegmentFileService.Load(_dir).Single();
        return (seg.Offset, seg.SideOffset);
    }

    private async Task SprayersHeadlandAsync()
    {
        await OpenAsync();
        _vm.SelectTrackAt(0);
        _vm.RemoteCreateHeadlandAlongPasses(24, 8);
        Assume.That(Headland(), Is.EqualTo((24.0, 8.0)));
    }

    [Test]
    public async Task The_drill_on_the_sprayers_headland_is_offered_its_own_in_whole_passes_and_each_keeps_its_own()
    {
        await SprayersHeadlandAsync();

        Drill();

        Assert.That(_asked, Has.Count.EqualTo(1), "asked once");
        var q = _asked[0];
        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)), "kept until the offer is taken");
            Assert.That(q.Title, Is.EqualTo("Headland for Drill 3 m"));
            Assert.That(q.Use, Is.EqualTo("Use 18 m and 3 m"));
            Assert.That(q.Keep, Is.EqualTo("Keep 24 m and 8 m"));
            Assert.That(q.Message, Does.Contain("18 m at the pass ends (6 passes) and 3 m at the sides (1 pass)"));
        });

        q.Take();

        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((18.0, 3.0)));
            Assert.That(HeadlandInTheFieldsFile(), Is.EqualTo((18.0, 3.0)), "the field's own files hold the one in use");
            Assert.That(_vm.CurrentHeadlandLine!.Min(p => p.Northing), Is.EqualTo(18).Within(0.3), "built on the boundary");
        });

        Sprayer();
        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)), "the sprayer's own again");
            Assert.That(_vm.CurrentHeadlandLine!.Min(p => p.Northing), Is.EqualTo(24).Within(0.3));
            Assert.That(_notices, Does.Contain("Sprayer 8 m in this field: headland 24 m at the pass ends, 8 m at the sides"));
        });

        Drill();
        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((18.0, 3.0)), "the drill's own again");
            Assert.That(_asked, Has.Count.EqualTo(1), "nothing asked: it has its own");
        });
    }

    [Test]
    public async Task Each_implement_finds_its_own_headland_when_the_field_is_opened_again_after_a_new_start()
    {
        await SprayersHeadlandAsync();
        Drill();
        _asked.Single().Take();
        await _vm.CloseFieldAsync();

        NewApp();
        Sprayer();
        await OpenAsync();
        Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
        await _vm.CloseFieldAsync();

        Drill();
        await OpenAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((18.0, 3.0)));
            Assert.That(_asked, Has.Count.EqualTo(1), "asked only the first time");
        });
    }

    [Test]
    public async Task A_change_made_in_the_Field_Builder_is_kept_for_the_implement_in_use()
    {
        await SprayersHeadlandAsync();
        Drill();                                   // keeps 24 m and 8 m: the offer not taken
        _vm.RemoteCreateHeadlandAlongPasses(21, 6); // the drill's own, made by hand
        Sprayer();
        Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
        Drill();
        Assert.That(Headland(), Is.EqualTo((21.0, 6.0)));
    }

    [Test]
    public async Task An_implement_that_keeps_the_headland_in_use_is_not_asked_again()
    {
        await SprayersHeadlandAsync();
        Drill();                 // not answered: it keeps 24 m and 8 m
        Sprayer();
        Drill();
        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
            Assert.That(_asked, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task A_field_opened_with_the_drill_on_a_headland_from_before_is_offered_the_drills_once_loaded()
    {
        await SprayersHeadlandAsync();
        await _vm.CloseFieldAsync();
        File.Delete(Path.Combine(_dir, PerImplementFile.FileName)); // a field from before this build

        Drill();
        await OpenAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
            Assert.That(_asked.Single().Use, Is.EqualTo("Use 18 m and 3 m"));
        });
    }

    private (int Mode, int Rows) Skip() => (_vm.UTurnSkipMode, _vm.UTurnSkipRows);
    private string? Line() => _vm.SelectedTrack?.Name;

    [Test]
    public async Task Each_implement_keeps_its_own_U_turn_skip_and_chosen_line()
    {
        await SprayersHeadlandAsync();                  // the sprayer on A+ 15:45
        _vm.ToggleUTurnSkipRowsCommand!.Execute(null);  // Alternative, 1 row
        _vm.CycleUTurnSkipRowsCommand!.Execute(null);   // 2 rows
        Assume.That(Skip(), Is.EqualTo((1, 2)));

        Drill();
        Assert.Multiple(() =>
        {
            Assert.That(Skip(), Is.EqualTo((1, 2)), "none of its own yet: it keeps the one in use");
            Assert.That(Line(), Is.EqualTo("A+ 15:45"));
        });
        _vm.ToggleUTurnSkipRowsCommand!.Execute(null);  // Ignore worked tracks
        _vm.SelectTrackAt(1);                           // the drill sows across

        Sprayer();
        Assert.Multiple(() =>
        {
            Assert.That(Skip(), Is.EqualTo((1, 2)));
            Assert.That(Line(), Is.EqualTo("A+ 15:45"));
            Assert.That(_notices.Last(), Does.Contain("U-turn skip Alternative, 2 rows").And.Contain("line A+ 15:45"));
        });

        Drill();
        Assert.Multiple(() =>
        {
            Assert.That(Skip(), Is.EqualTo((2, 2)));
            Assert.That(Line(), Is.EqualTo("Across"));
        });

        await _vm.CloseFieldAsync();
        NewApp();
        Sprayer();
        await OpenAsync();
        Assert.That((Skip(), Line()), Is.EqualTo(((1, 2), "A+ 15:45")), "the sprayer's, after a new start");
    }

    [Test]
    public async Task The_line_steered_is_not_changed_by_a_profile_loaded_while_AutoSteer_is_on()
    {
        await SprayersHeadlandAsync();
        Drill();
        _asked.Single().Take();
        _vm.SelectTrackAt(1);                           // the drill's own: Across
        Sprayer();
        Assume.That(Line(), Is.EqualTo("A+ 15:45"));

        _pipeline.IsAutoSteerEngaged.Returns(true);
        Drill();

        Assert.Multiple(() =>
        {
            Assert.That(Line(), Is.EqualTo("A+ 15:45"), "the line under the tractor");
            Assert.That(Headland(), Is.EqualTo((18.0, 3.0)), "the headland is the drill's");
            Assert.That(_notices.Last(), Does.Contain("line A+ 15:45 kept while AutoSteer is on (its own: Across)"));
        });
    }

    [Test]
    public async Task With_the_skip_not_kept_per_field_the_skip_stays_in_memory_and_the_rest_is_per_implement()
    {
        Store.ForkExtras.Off |= ForkExtra.UTurnSkipPerField;
        await SprayersHeadlandAsync();
        _vm.ToggleUTurnSkipRowsCommand!.Execute(null);  // Alternative
        Drill();
        _vm.ToggleUTurnSkipRowsCommand!.Execute(null);  // Ignore worked tracks
        _vm.SelectTrackAt(1);
        Sprayer();

        Assert.Multiple(() =>
        {
            Assert.That(Skip().Mode, Is.EqualTo(2), "the last choice stays, as official");
            Assert.That(Line(), Is.EqualTo("A+ 15:45"));
            Assert.That(File.Exists(Path.Combine(_dir, Services.YouTurn.UTurnSkipFileService.FileName)), Is.False);
        });
    }

    [Test]
    public async Task Switched_off_the_field_has_one_headland_and_line_whatever_the_implement()
    {
        Store.ForkExtras.Off |= ForkExtra.PerImplement;
        await SprayersHeadlandAsync();

        Drill();
        _vm.SelectTrackAt(1);
        Sprayer();

        Assert.Multiple(() =>
        {
            Assert.That(_asked, Is.Empty);
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
            Assert.That(Line(), Is.EqualTo("Across"), "one line for the field, as official");
            Assert.That(File.Exists(Path.Combine(_dir, PerImplementFile.FileName)), Is.False);
        });
    }

    private string PerImplementJson => Path.Combine(_dir, PerImplementFile.FileName);

    [Test]
    public async Task A_switch_that_fails_part_way_puts_back_what_the_field_held()
    {
        // Sourcery on fork #480: the headland written and the line not, the file still named the sprayer, and the next
        // switch kept the drill's headland as the sprayer's.
        await SprayersHeadlandAsync();
        Drill();
        _asked.Single().Take();                         // the drill's own: 18 and 3
        _vm.SelectTrackAt(1);                           // the drill's own line: Across
        Sprayer();
        Assume.That(HeadlandInTheFieldsFile(), Is.EqualTo((24.0, 8.0)));
        var chosen = Path.Combine(_dir, PerImplementFile.ChosenLineFileName);
        File.Delete(chosen);
        Directory.CreateDirectory(chosen);              // the line can't be written

        Drill();

        Directory.Delete(chosen);
        Assert.Multiple(() =>
        {
            Assert.That(HeadlandInTheFieldsFile(), Is.EqualTo((24.0, 8.0)), "the sprayer's headland put back");
            Assert.That(PerImplementFile.Holder(PerImplementFile.Load(_dir)!), Is.EqualTo("Sprayer 8 m"));
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)), "the screen shows what the field holds");
        });
        Sprayer();
        Drill();
        Assert.That(Headland(), Is.EqualTo((18.0, 3.0)), "the drill's own, kept apart");
    }

    [Test]
    public async Task An_implements_own_headland_that_does_not_read_whole_does_not_replace_the_one_in_use()
    {
        // Sourcery on fork #480: segments that did not read were an empty headland, put in the field.
        await SprayersHeadlandAsync();
        Drill();
        _asked.Single().Take();
        Sprayer();
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(PerImplementJson))!;
        root["implements"]!["Drill 3 m"]!["headland"]!["segments"] = new System.Text.Json.Nodes.JsonArray(1, 2);
        File.WriteAllText(PerImplementJson, root.ToJsonString());

        Drill();

        Assert.Multiple(() =>
        {
            Assert.That(HeadlandInTheFieldsFile(), Is.EqualTo((24.0, 8.0)), "the headland in use kept");
            Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
        });
    }

    [Test]
    public async Task An_implements_own_headland_at_another_distance_is_put_in()
    {
        // Sourcery on fork #480: the same segments and points with another distance were taken for the same headland.
        await SprayersHeadlandAsync();
        Drill();                                        // keeps the sprayer's, the sprayer's own kept
        Sprayer();
        double was = Services.GeoJson.GeoJsonFieldService.LoadHeadlandLine(_dir).Tracks[0].MoveDistance;
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(PerImplementJson))!;
        root["implements"]!["Drill 3 m"]!["headland"]!["distance"] = was + 6;
        File.WriteAllText(PerImplementJson, root.ToJsonString());

        Drill();

        Assert.That(Services.GeoJson.GeoJsonFieldService.LoadHeadlandLine(_dir).Tracks[0].MoveDistance, Is.EqualTo(was + 6));
    }

    [Test]
    public async Task Switched_off_and_on_with_the_field_open_what_it_holds_is_the_implements_in_use()
    {
        // Sourcery on fork #480: a headland made while the extra was off was kept, at the next switch, as the
        // implement's the file named before it went off.
        await SprayersHeadlandAsync();                  // the sprayer's: 24 and 8
        Store.ForkExtras.Off |= ForkExtra.PerImplement;
        Drill();                                        // off: nothing changes in the field
        _vm.RemoteCreateHeadlandAlongPasses(30, 6);     // made with the drill while off
        Store.ForkExtras.Off &= ~ForkExtra.PerImplement;

        Sprayer();
        Assert.That(Headland(), Is.EqualTo((24.0, 8.0)), "the sprayer's own, kept as the extra went off");
        Drill();
        Assert.That(Headland(), Is.EqualTo((30.0, 6.0)), "the drill's: what the field held as the extra went on");
    }

    [Test]
    public async Task Switched_off_a_field_with_each_implements_own_has_one_headland_whatever_the_implement()
    {
        // Sourcery on fork #480: the test above it starts with no PerImplement.json.
        await SprayersHeadlandAsync();
        Drill();
        _asked.Single().Take();                         // the drill's own: 18 and 3
        Sprayer();
        await _vm.CloseFieldAsync();
        Assume.That(PerImplementFile.WithHeadland(PerImplementFile.Load(_dir)!), Has.Count.EqualTo(2));
        Store.ForkExtras.Off |= ForkExtra.PerImplement;

        Drill();
        await OpenAsync();
        Assert.That(Headland(), Is.EqualTo((24.0, 8.0)), "the field's, not the drill's own");
        Sprayer();
        Drill();
        Assert.That(Headland(), Is.EqualTo((24.0, 8.0)));
    }

    [Test]
    public async Task An_implements_own_line_renamed_since_is_not_put_in_and_the_line_in_use_is_kept()
    {
        // Sourcery on fork #481: the name was put in the field, no line had it, and the operator was told the drill's
        // line was put in.
        await SprayersHeadlandAsync();                  // the sprayer on A+ 15:45
        Drill();
        _vm.SelectTrackAt(1);                           // the drill's: Across
        Sprayer();
        Assume.That(Line(), Is.EqualTo("A+ 15:45"));
        _vm.RenameTrackAt(1, "Across the hill");        // renamed with the sprayer in use

        Drill();

        Assert.Multiple(() =>
        {
            Assert.That(Line(), Is.EqualTo("A+ 15:45"), "the line in use kept");
            Assert.That(_notices.Last(), Does.Contain("line A+ 15:45 kept (its own, Across, is no longer in the field)"));
            Assert.That(PerImplementFile.Line(PerImplementFile.Load(_dir)!, "Drill 3 m"), Is.Null, "the name forgotten");
        });
    }
}
