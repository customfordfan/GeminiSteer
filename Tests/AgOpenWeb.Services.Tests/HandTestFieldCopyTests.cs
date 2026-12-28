// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.HandTests;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.HandTests;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// A hand test's copy of a field (<see cref="HandTestFieldCopy"/>, fork only): made once from the field the test
/// names, with the test's obstacles and tracks drawn in it and the marker beside them; the field it is made from is
/// only read, and a folder of that name not made for the tests is never written.
/// </summary>
[TestFixture]
public class HandTestFieldCopyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);
    private string _root = null!;
    private readonly FieldService _fields = new();

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"agopenweb_handtest_copy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        MakeSource();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    // The tester's field: a 200 m square with two AB lines.
    private void MakeSource()
    {
        var outer = new BoundaryPolygon();
        foreach (var (e, n) in new[] { (0.0, 0.0), (200.0, 0.0), (200.0, 200.0), (0.0, 200.0) })
            outer.Points.Add(new BoundaryPoint(e, n, 0));
        outer.UpdateBounds();
        var field = new Field
        {
            Name = "Farm",
            DirectoryPath = Path.Combine(_root, "Farm"),
            Origin = new Position { Latitude = 39.5, Longitude = -8.2 },
            Boundary = new Boundary { OuterBoundary = outer },
        };
        GeoJsonFieldService.Save(field, new[]
        {
            Models.Track.Track.FromABLine("Straight", new Vec3(0, 10, 0), new Vec3(200, 10, 0)),
            Models.Track.Track.FromABLine("Keep", new Vec3(10, 0, 0), new Vec3(10, 200, 0)),
        });
    }

    private static HandTestSetup Setup(IReadOnlyList<HandTestObstacle>? obstacles = null, IReadOnlyList<HandTestTrack>? tracks = null,
        string copy = "Farm - test 9") =>
        new(Array.Empty<HandTestNeed>(), "", "", "Farm", copy, obstacles ?? Array.Empty<HandTestObstacle>(),
            tracks ?? Array.Empty<HandTestTrack>(), "");

    private static readonly HandTestObstacle Ditch = new("Ditch", new[] { (40.0, 100.0), (160.0, 100.0), (160.0, 104.0), (40.0, 104.0) },
        null, ObstacleLevel.Low, ObstacleAction.Turn);

    private static readonly HandTestObstacle Tree = new("Tree", Array.Empty<(double, double)>(), new ObstacleCircle(100, 150, 6),
        ObstacleLevel.Hard, ObstacleAction.GoRound);

    private static readonly HandTestTrack Curve = new("Tight curve", new[] { (20.0, 20.0), (60.0, 40.0), (90.0, 80.0), (100.0, 140.0) });

    private string Dir(string name) => Path.Combine(_root, name);

    private static Dictionary<string, byte[]> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    [Test]
    public void The_copy_is_made_with_the_obstacles_and_tracks_and_the_field_is_only_read()
    {
        var source = Snapshot(Dir("Farm"));
        var straight = new HandTestTrack("Straight", new[] { (0.0, 50.0), (200.0, 50.0) });

        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch, Tree }, new[] { Curve, straight }), 9, Now);

        Assert.That(refusal, Is.Null);
        Assert.That(done, Is.EqualTo(HandTestFieldCopy.Outcome.Made));
        Assert.That(Snapshot(Dir("Farm")), Is.EqualTo(source), "the tester's field is not written");
        Assert.That(Directory.GetDirectories(_root).Select(Path.GetFileName), Is.EquivalentTo(new[] { "Farm", "Farm - test 9" }),
            "nothing left beside them");

        var copy = _fields.LoadField(Dir("Farm - test 9"));
        Assert.That(copy.Name, Is.EqualTo("Farm - test 9"));
        Assert.That(copy.Boundary!.OuterBoundary!.Points, Has.Count.EqualTo(4));
        var inner = copy.Boundary.InnerBoundaries;
        Assert.That(inner, Has.Count.EqualTo(2));
        Assert.That((inner[0].Level, inner[0].IsLow, inner[0].IsHard, inner[0].AtObstacle),
            Is.EqualTo((ObstacleLevel.Low, true, true, ObstacleAction.Turn)));
        Assert.That(inner[0].Points.Min(p => p.Easting), Is.EqualTo(40).Within(0.01));
        Assert.That(inner[0].Points.Max(p => p.Northing), Is.EqualTo(104).Within(0.01));
        Assert.That((inner[1].Level, inner[1].AtObstacle), Is.EqualTo((ObstacleLevel.Hard, ObstacleAction.GoRound)));
        Assert.That(inner[1].Circle, Is.Not.Null, "a tree stays a circle");
        var c = inner[1].Circle!.Value;
        Assert.That((c.CenterEasting, c.CenterNorthing, c.Diameter), Is.EqualTo((100.0, 150.0, 6.0)).Using<(double, double, double)>(
            (a, b) => Math.Abs(a.Item1 - b.Item1) < 1e-3 && Math.Abs(a.Item2 - b.Item2) < 1e-3 && Math.Abs(a.Item3 - b.Item3) < 1e-3));

        var tracks = _fields.PeekTracks(Dir("Farm - test 9"));
        Assert.That(tracks.Select(t => t.Name), Is.EquivalentTo(new[] { "Keep", "Straight", "Tight curve" }), "the test's track takes the place of one of its name");
        var line = tracks.Single(t => t.Name == "Straight");
        Assert.That(line.IsABLine, Is.True);
        Assert.That(line.Points[0].Northing, Is.EqualTo(50).Within(0.01));
        var curve = tracks.Single(t => t.Name == "Tight curve");
        Assert.That(curve.IsCurve, Is.True);
        Assert.That(curve.Points.Count, Is.GreaterThan(Curve.Points.Count), "smoothed through the points given");

        using var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir("Farm - test 9"), HandTestFieldCopy.MarkerFile)));
        Assert.That(marker.RootElement.GetProperty("test").GetInt32(), Is.EqualTo(9));
        Assert.That(marker.RootElement.GetProperty("from").GetString(), Is.EqualTo("Farm"));
        Assert.That(marker.RootElement.GetProperty("obstacles").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "Ditch", "Tree" }));
    }

    [Test]
    public void A_copy_already_made_is_used_as_it_is_by_every_test_that_draws_the_same()
    {
        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch }, new[] { Curve }), 9, Now).Done, Is.EqualTo(HandTestFieldCopy.Outcome.Made));
        var made = Snapshot(Dir("Farm - test 9"));

        // Another test sharing the copy: the same field, obstacles and tracks, whatever else it sets.
        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root,
            Setup(new[] { Ditch }, new[] { Curve }) with { Track = "Tight curve", NewJob = true }, 10, Now.AddHours(1));

        Assert.That((done, refusal), Is.EqualTo(((HandTestFieldCopy.Outcome?)HandTestFieldCopy.Outcome.AlreadyThere, (string?)null)));
        Assert.That(Snapshot(Dir("Farm - test 9")), Is.EqualTo(made), "not made again: what the operator did in it is kept");
    }

    [Test]
    public void A_copy_drawn_for_other_obstacles_or_tracks_is_not_used_for_this_test()
    {
        // Sourcery on fork #405: any copy with the mark was taken, so a test ran on a copy drawn without its obstacles.
        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch }), 9, Now).Done, Is.EqualTo(HandTestFieldCopy.Outcome.Made));
        var made = Snapshot(Dir("Farm - test 9"));

        foreach (var other in new[]
        {
            Setup(new[] { Ditch, Tree }),                                                          // one more obstacle
            Setup(new[] { Ditch with { Points = new[] { (40.0, 100.0), (160.0, 100.0), (160.0, 105.0) } } }), // a corner moved
            Setup(new[] { Ditch with { Level = ObstacleLevel.Hard } }),                            // another level
            Setup(new[] { Ditch }, new[] { Curve }),                                               // a track more
            Setup(new[] { Ditch }) with { Field = "Other farm" },                                  // another field
        })
        {
            var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, other, 11, Now.AddHours(1));
            Assert.That(done, Is.Null);
            Assert.That(refusal, Does.Contain("was made for the hand tests from another field, or with other obstacles or tracks (by test 9)")
                .And.Contain("delete it"));
        }
        Assert.That(Snapshot(Dir("Farm - test 9")), Is.EqualTo(made), "left as it is");
    }

    [Test]
    public void A_copy_marked_before_its_drawing_was_kept_is_judged_by_its_field_and_names()
    {
        // Copies made by the first builds of the guide (a tester's tablet has them): their mark has the field and the
        // obstacles' and tracks' names only.
        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch }, new[] { Curve }), 9, Now).Done, Is.EqualTo(HandTestFieldCopy.Outcome.Made));
        var mark = Path.Combine(Dir("Farm - test 9"), HandTestFieldCopy.MarkerFile);
        File.WriteAllText(mark, "{\"madeFor\":\"AgOpenWeb hand tests\",\"test\":9,\"from\":\"Farm\",\"made\":\"2026-11-30T15:00:00Z\",\"obstacles\":[\"Ditch\"],\"tracks\":[\"Tight curve\"]}");

        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch }, new[] { Curve }), 12, Now).Done,
            Is.EqualTo(HandTestFieldCopy.Outcome.AlreadyThere));
        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch, Tree }, new[] { Curve }), 12, Now).Refusal, Does.Contain("other obstacles"));
        File.WriteAllText(mark, "{ cut");
        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch }, new[] { Curve }), 12, Now).Refusal, Does.Contain("does not read"));
    }

    [Test]
    public void A_field_of_that_name_not_made_for_the_tests_is_left_alone()
    {
        Directory.CreateDirectory(Dir("Farm - test 9"));
        File.WriteAllText(Path.Combine(Dir("Farm - test 9"), "field.geojson"), "the operator's own");

        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch }), 9, Now);

        Assert.That(done, Is.Null);
        Assert.That(refusal, Does.Contain("not made for the hand tests"));
        Assert.That(File.ReadAllText(Path.Combine(Dir("Farm - test 9"), "field.geojson")), Is.EqualTo("the operator's own"));
        Assert.That(File.Exists(Path.Combine(Dir("Farm - test 9"), HandTestFieldCopy.MarkerFile)), Is.False);
    }

    [Test]
    public void A_field_whose_name_differs_only_in_case_is_left_alone()
    {
        Directory.CreateDirectory(Dir("FARM - TEST 9"));

        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, Setup(), 9, Now);

        Assert.That(done, Is.Null);
        Assert.That(refusal, Does.Contain("FARM - TEST 9"));
        Assert.That(Directory.Exists(Dir("Farm - test 9")), Is.False);
    }

    [Test]
    public void No_copy_is_made_from_a_field_that_is_not_there()
    {
        var setup = Setup() with { Field = "Nowhere" };
        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, setup, 9, Now);
        Assert.That(done, Is.Null);
        Assert.That(refusal, Is.EqualTo("There is no field named Nowhere"));
        Assert.That(Directory.Exists(Dir("Farm - test 9")), Is.False);
    }

    [Test]
    public void An_obstacle_outside_the_field_or_a_tree_on_its_fence_makes_no_copy()
    {
        var outside = Ditch with { Name = "Far ditch", Points = new[] { (300.0, 0.0), (320.0, 0.0), (320.0, 5.0) } };
        var onFence = Tree with { Name = "Fence tree", Circle = new ObstacleCircle(0, 100, 6) };

        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Ditch, outside }), 9, Now).Refusal,
            Is.EqualTo("Far ditch is outside the field"));
        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { onFence }), 9, Now).Refusal,
            Is.EqualTo("Fence tree is not wholly inside the field"));
        Assert.That(Directory.GetDirectories(_root).Select(Path.GetFileName), Is.EqualTo(new[] { "Farm" }), "nothing half made left behind");
    }

    [Test]
    public void A_ditch_drawn_past_the_fence_is_kept_to_the_field()
    {
        var across = Ditch with { Points = new[] { (150.0, 100.0), (260.0, 100.0), (260.0, 104.0), (150.0, 104.0) } };

        Assert.That(HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { across }), 9, Now).Refusal, Is.Null);

        var ditch = _fields.LoadField(Dir("Farm - test 9")).Boundary!.InnerBoundaries.Single();
        Assert.That(ditch.Points.Max(p => p.Easting), Is.EqualTo(200).Within(0.01), "as an obstacle drawn on the map");
    }

    [Test]
    public void A_copy_cut_short_before_is_made_again_whole()
    {
        var building = Dir("Farm - test 9") + HandTestFieldCopy.BuildingSuffix;
        Directory.CreateDirectory(building);
        File.WriteAllText(Path.Combine(building, HandTestFieldCopy.BuildingMarkerFile), "{}");   // marked when it was begun
        File.WriteAllText(Path.Combine(building, "field.geojson"), "half written");

        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Tree }), 9, Now);

        Assert.That((done, refusal), Is.EqualTo(((HandTestFieldCopy.Outcome?)HandTestFieldCopy.Outcome.Made, (string?)null)));
        Assert.That(Directory.Exists(building), Is.False);
        Assert.That(_fields.LoadField(Dir("Farm - test 9")).Boundary!.InnerBoundaries, Has.Count.EqualTo(1));
        Assert.That(File.Exists(Path.Combine(Dir("Farm - test 9"), HandTestFieldCopy.BuildingMarkerFile)), Is.False, "the copy has its own mark only");
    }

    [Test]
    public void A_folder_of_the_building_s_name_not_begun_by_the_hand_tests_is_never_deleted()
    {
        // Sourcery on fork #405 (critical): any folder of that name was deleted whole before building.
        var building = Dir("Farm - test 9") + HandTestFieldCopy.BuildingSuffix;
        Directory.CreateDirectory(building);
        File.WriteAllText(Path.Combine(building, "field.geojson"), "the operator's own");

        var (done, refusal) = HandTestFieldCopy.Ensure(_fields, _root, Setup(new[] { Tree }), 9, Now);

        Assert.That(done, Is.Null);
        Assert.That(refusal, Does.Contain("was not made for the hand tests: it is left alone"));
        Assert.That(File.ReadAllText(Path.Combine(building, "field.geojson")), Is.EqualTo("the operator's own"));
        Assert.That(Directory.Exists(Dir("Farm - test 9")), Is.False);
    }

    [Test]
    public void Two_points_make_an_AB_line_and_more_a_curve_through_them()
    {
        var ab = HandTestFieldCopy.MakeTrack(new HandTestTrack("AB", new[] { (0.0, 0.0), (0.0, 100.0) }));
        Assert.That((ab.IsABLine, ab.Points.Count), Is.EqualTo((true, 2)));
        Assert.That(ab.Heading, Is.EqualTo(0).Within(1e-9), "north");

        var curve = HandTestFieldCopy.MakeTrack(Curve);
        Assert.That((curve.IsCurve, curve.IsClosed), Is.EqualTo((true, false)));
        Assert.That(curve.Points[0].Easting, Is.EqualTo(20).Within(0.01));
        Assert.That(curve.Points[^1].Northing, Is.EqualTo(140).Within(0.01));
        foreach (var (e, n) in Curve.Points)
            Assert.That(curve.Points.Min(p => Math.Sqrt((p.Easting - e) * (p.Easting - e) + (p.Northing - n) * (p.Northing - n))),
                Is.LessThan(0.01), "through each point given");
    }
}
