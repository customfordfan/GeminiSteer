// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Headland;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Moving a field's drawing is all or nothing (fork only, Sourcery on fork #192): field.geojson, the headland segments
/// and each implement's copy of them are written aside first and put in place together, and a move that fails part way
/// leaves every file as it was.
/// </summary>
[TestFixture]
public class FieldMoveAllOrNothingTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"agopenweb_move_all_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        var outer = new BoundaryPolygon();
        foreach (var (e, n) in new[] { (0.0, 0.0), (200.0, 0.0), (200.0, 200.0), (0.0, 200.0) })
            outer.Points.Add(new BoundaryPoint(e, n, 0));
        outer.UpdateBounds();
        GeoJsonFieldService.Save(new Field
        {
            Name = "F", DirectoryPath = _dir, Origin = new Position { Latitude = 39.42, Longitude = -7.53 },
            Boundary = new Boundary { OuterBoundary = outer },
        }, tracks: null);
        var segment = new HeadlandSegment
        {
            Name = "South", Type = HeadlandSegmentType.Line, Offset = 12,
            BoundaryPoints = new List<Vec3> { new(0, 0, 0), new(200, 0, 0) },
            OffsetPoints = new List<Vec3> { new(0, 12, 0), new(200, 12, 0) },
        };
        HeadlandSegmentFileService.Save(_dir, new[] { segment });
        File.WriteAllText(Path.Combine(_dir, PerImplementFile.FileName), "{\"implements\":{}}");
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly string[] Files = { "field.geojson", "HeadlandSegments.json", PerImplementFile.FileName };

    private Dictionary<string, string> Read() => Files.ToDictionary(f => f, f => File.ReadAllText(Path.Combine(_dir, f)));

    private string[] LeftBehind() => Directory.GetFileSystemEntries(_dir)
        .Select(Path.GetFileName).Where(f => f!.EndsWith(GeoJsonFieldService.MovingSuffix)
            || f.EndsWith(GeoJsonFieldService.BeforeMoveSuffix)).ToArray()!;

    [Test]
    public void A_move_puts_every_file_in_place_and_leaves_nothing_beside_them()
    {
        var before = Read();

        GeoJsonFieldService.MoveField(_dir, 1.5, -2, moveTracks: true);

        var after = Read();
        var segment = HeadlandSegmentFileService.Load(_dir).Single();
        Assert.Multiple(() =>
        {
            Assert.That(after["field.geojson"], Is.Not.EqualTo(before["field.geojson"]), "the boundary moved");
            Assert.That((segment.BoundaryPoints[0].Easting, segment.BoundaryPoints[0].Northing), Is.EqualTo((1.5, -2.0)), "its segments too");
            Assert.That(LeftBehind(), Is.Empty);
        });
    }

    [Test]
    public void A_file_that_cannot_be_written_aside_moves_none_of_them()
    {
        var before = Read();
        Directory.CreateDirectory(Path.Combine(_dir, "HeadlandSegments.json" + GeoJsonFieldService.MovingSuffix));

        Assert.That(() => GeoJsonFieldService.MoveField(_dir, 1.5, -2, moveTracks: true),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());

        Assert.Multiple(() =>
        {
            Assert.That(Read(), Is.EqualTo(before), "every file as it was");
            Assert.That(LeftBehind(), Is.EqualTo(new[] { "HeadlandSegments.json" + GeoJsonFieldService.MovingSuffix }),
                "nothing left beside them but what stopped it");
        });
    }

    [Test]
    public void A_file_that_cannot_be_put_in_place_puts_back_those_before_it()
    {
        var before = Read();
        // the last file's place for the one before it is taken: field.geojson and the segments are in place by then
        var taken = Path.Combine(_dir, PerImplementFile.FileName + GeoJsonFieldService.BeforeMoveSuffix);
        Directory.CreateDirectory(taken);
        File.WriteAllText(Path.Combine(taken, "x"), "x");

        Assert.That(() => GeoJsonFieldService.MoveField(_dir, 1.5, -2, moveTracks: true),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());

        Assert.Multiple(() =>
        {
            Assert.That(Read(), Is.EqualTo(before), "every file as it was");
            Assert.That(LeftBehind(), Is.EqualTo(new[] { PerImplementFile.FileName + GeoJsonFieldService.BeforeMoveSuffix }),
                "nothing left beside them but what stopped it");
        });
    }
}
