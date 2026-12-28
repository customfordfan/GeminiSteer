// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;
using AgOpenWeb.Services.Headland;

namespace AgOpenWeb.Services.Tests;

/// <summary><c>PerImplement.json</c> (fork only): each implement's own headland in a field, and whose the field's
/// files hold.</summary>
[TestFixture]
public class PerImplementFileTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-perimpl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static ImplementHeadland AlongPasses(double ends, double sides) => new(
        new List<HeadlandSegment>
        {
            new()
            {
                Name = "Along AB", Type = HeadlandSegmentType.AlongPasses, Offset = ends, SideOffset = sides, PassHeading = 0.5,
                BoundaryPoints = new() { new Vec3(0, 0, 0), new Vec3(100, 0, 0), new Vec3(100, 200, 0) },
                OffsetPoints = new() { new Vec3(8, 24, 0) },
            },
        },
        new List<Vec3> { new(8, 24, 0), new(92, 24, 0), new(92, 176, 0) }, 24);

    [Test]
    public void An_implements_headland_is_read_back_as_written_by_its_name_in_any_case()
    {
        var root = new JsonObject();
        PerImplementFile.SetHeadland(root, "Drill 3 m", AlongPasses(18, 3));
        PerImplementFile.SetHolder(root, "Drill 3 m");
        PerImplementFile.Save(_dir, root);

        var back = PerImplementFile.Load(_dir)!;
        var h = PerImplementFile.Headland(back, "DRILL 3 M")!;
        Assert.Multiple(() =>
        {
            Assert.That(PerImplementFile.Holder(back), Is.EqualTo("Drill 3 m"));
            Assert.That(h.Segments.Single().Type, Is.EqualTo(HeadlandSegmentType.AlongPasses));
            Assert.That(h.Segments.Single().Offset, Is.EqualTo(18));
            Assert.That(h.Segments.Single().SideOffset, Is.EqualTo(3));
            Assert.That(h.Line, Has.Count.EqualTo(3));
            Assert.That(h.Distance, Is.EqualTo(24));
            Assert.That(PerImplementFile.Headland(back, "Sprayer"), Is.Null, "no headland of its own yet");
            Assert.That(PerImplementFile.WithHeadland(back), Is.EqualTo(new[] { "Drill 3 m" }));
        });
    }

    [Test]
    public void What_this_build_does_not_read_is_written_back()
    {
        File.WriteAllText(Path.Combine(_dir, PerImplementFile.FileName),
            "{ \"future\": 1, \"implements\": { \"Drill\": { \"skip\": { \"mode\": 2 } } } }");
        var root = PerImplementFile.Load(_dir)!;
        PerImplementFile.SetHeadland(root, "drill", AlongPasses(18, 3));
        PerImplementFile.Save(_dir, root);

        var text = File.ReadAllText(Path.Combine(_dir, PerImplementFile.FileName));
        var back = JsonNode.Parse(text)!;
        Assert.Multiple(() =>
        {
            Assert.That((int)back["future"]!, Is.EqualTo(1));
            Assert.That((int)back["implements"]!["Drill"]!["skip"]!["mode"]!, Is.EqualTo(2));
            Assert.That(back["implements"]!["Drill"]!["headland"], Is.Not.Null, "kept under the name it had");
        });
    }

    [Test]
    public void A_file_that_does_not_read_is_not_written_over()
    {
        File.WriteAllText(Path.Combine(_dir, PerImplementFile.FileName), "{ not json");
        Assert.That(PerImplementFile.Load(_dir), Is.Null);
        PerImplementFile.Move(_dir, 1, 1);
        Assert.That(File.ReadAllText(Path.Combine(_dir, PerImplementFile.FileName)), Is.EqualTo("{ not json"));
    }

    [Test]
    public void Each_implements_headland_moves_with_the_field()
    {
        var root = new JsonObject();
        PerImplementFile.SetHeadland(root, "Drill", AlongPasses(18, 3));
        PerImplementFile.SetHeadland(root, "Sprayer", AlongPasses(24, 8));
        PerImplementFile.Save(_dir, root);

        PerImplementFile.Move(_dir, 2.5, -1);

        var back = PerImplementFile.Load(_dir)!;
        foreach (var name in new[] { "Drill", "Sprayer" })
        {
            var h = PerImplementFile.Headland(back, name)!;
            Assert.Multiple(() =>
            {
                Assert.That(h.Segments[0].BoundaryPoints[1].Easting, Is.EqualTo(102.5), name);
                Assert.That(h.Segments[0].BoundaryPoints[1].Northing, Is.EqualTo(-1), name);
                Assert.That(h.Segments[0].OffsetPoints[0].Easting, Is.EqualTo(10.5), name);
                Assert.That(h.Line![2].Northing, Is.EqualTo(175), name);
                Assert.That(h.Segments[0].PassHeading, Is.EqualTo(0.5), "the passes keep their heading");
            });
        }
    }

    [Test]
    public void Each_implements_skip_and_chosen_line_are_kept_apart_and_none_chosen_reads_as_none()
    {
        var root = new System.Text.Json.Nodes.JsonObject();
        PerImplementFile.SetSkip(root, "Sprayer 8 m", new AgOpenWeb.Services.YouTurn.UTurnSkipFileService.Choice(1, 2));
        PerImplementFile.SetLine(root, "Sprayer 8 m", "A+ 15:45");
        PerImplementFile.SetSkip(root, "Drill 3 m", new AgOpenWeb.Services.YouTurn.UTurnSkipFileService.Choice(7, 42));
        PerImplementFile.SetLine(root, "Drill 3 m", null);
        PerImplementFile.Save(_dir, root);

        var again = PerImplementFile.Load(_dir)!;
        Assert.Multiple(() =>
        {
            Assert.That(PerImplementFile.Skip(again, "sprayer 8 M"), Is.EqualTo(new AgOpenWeb.Services.YouTurn.UTurnSkipFileService.Choice(1, 2)));
            Assert.That(PerImplementFile.Line(again, "Sprayer 8 m"), Is.EqualTo("A+ 15:45"));
            Assert.That(PerImplementFile.Skip(again, "Drill 3 m"), Is.EqualTo(new AgOpenWeb.Services.YouTurn.UTurnSkipFileService.Choice(2, 9)), "held to what the button allows");
            Assert.That(PerImplementFile.Line(again, "Drill 3 m"), Is.Null);
            Assert.That(PerImplementFile.Skip(again, "Roller"), Is.Null);
            Assert.That(PerImplementFile.Headland(again, "Sprayer 8 m"), Is.Null, "a skip kept is not a headland");
        });
    }

    [Test]
    public void A_headland_that_does_not_read_whole_is_none_of_its_own()
    {
        // Sourcery on fork #480: a list of segments that did not read was an empty headland, and put in the field it
        // took the place of the one in use.
        File.WriteAllText(Path.Combine(_dir, PerImplementFile.FileName), """
            { "implements": {
                "Bad segments": { "headland": { "segments": [1, 2], "line": [], "distance": 18 } },
                "No segments": { "headland": { "line": [], "distance": 18 } },
                "Bad point": { "headland": { "segments": [], "line": [[1, 2, 0], [1, "x", 0]], "distance": 18 } },
                "Bad line": { "headland": { "segments": [], "line": 5, "distance": 18 } },
                "Good": { "headland": { "segments": [], "line": [[1, 2, 0]], "distance": 18 } } } }
            """);
        var root = PerImplementFile.Load(_dir)!;
        Assert.Multiple(() =>
        {
            foreach (var name in new[] { "Bad segments", "No segments", "Bad point", "Bad line" })
                Assert.That(PerImplementFile.Headland(root, name), Is.Null, name);
            Assert.That(PerImplementFile.Headland(root, "Good")!.Line, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void What_this_build_does_not_read_of_a_headland_is_kept()
    {
        File.WriteAllText(Path.Combine(_dir, PerImplementFile.FileName),
            "{ \"implements\": { \"Drill\": { \"headland\": { \"future\": 7, \"segments\": [] } } } }");
        var root = PerImplementFile.Load(_dir)!;
        PerImplementFile.SetHeadland(root, "Drill", AlongPasses(18, 3));
        PerImplementFile.Save(_dir, root);

        var back = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, PerImplementFile.FileName)))!;
        Assert.Multiple(() =>
        {
            Assert.That((int)back["implements"]!["Drill"]!["headland"]!["future"]!, Is.EqualTo(7));
            Assert.That(PerImplementFile.Headland(PerImplementFile.Load(_dir)!, "Drill")!.Segments.Single().Offset, Is.EqualTo(18));
        });
    }
}
