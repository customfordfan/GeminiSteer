// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Services.Extras;

namespace AgOpenWeb.Services.Tests.Extras;

/// <summary>
/// The field's obstacles as the official app reads them, for the GPS cycle with Fork Extras › *Go around, low obstacles
/// and the obstacle tools* off (fork only): a Go around obstacle has a U-turn before it, a low one is hard, and the
/// field's own boundary keeps the operator's choices.
/// </summary>
[TestFixture]
public class ObstaclesAsOfficialTests
{
    private static BoundaryPolygon Square(double e0, double n0, double side, ObstacleAction at, ObstacleLevel level)
    {
        var p = new BoundaryPolygon { AtObstacle = at, Level = level };
        foreach (var (e, n) in new[] { (e0, n0), (e0 + side, n0), (e0 + side, n0 + side), (e0, n0 + side) })
            p.Points.Add(new BoundaryPoint(e, n, 0));
        return p;
    }

    private static Boundary Field(params BoundaryPolygon[] obstacles)
    {
        var b = new Boundary { OuterBoundary = Square(0, 0, 200, ObstacleAction.Turn, ObstacleLevel.Hard) };
        b.InnerBoundaries.AddRange(obstacles);
        return b;
    }

    [Test]
    public void A_field_with_no_Go_around_or_low_obstacle_is_given_back_as_it_is()
    {
        var field = Field(Square(50, 50, 4, ObstacleAction.Turn, ObstacleLevel.Hard),
            Square(80, 50, 4, ObstacleAction.DriveThrough, ObstacleLevel.Soft));
        var view = new ObstaclesAsOfficial();
        Assert.That(view.For(field), Is.SameAs(field));
        Assert.That(view.For(null), Is.Null);
    }

    [Test]
    public void A_Go_around_obstacle_has_a_U_turn_before_it_and_a_low_one_is_hard()
    {
        var tree = Square(50, 50, 4, ObstacleAction.GoRound, ObstacleLevel.Hard);
        var ditch = Square(80, 50, 30, ObstacleAction.Turn, ObstacleLevel.Low);
        var lowTree = Square(120, 50, 4, ObstacleAction.GoRound, ObstacleLevel.Low);
        var pond = Square(150, 50, 10, ObstacleAction.DriveThrough, ObstacleLevel.Soft);
        var field = Field(tree, ditch, lowTree, pond);

        var view = new ObstaclesAsOfficial().For(field)!;
        var inner = view.InnerBoundaries;
        Assert.Multiple(() =>
        {
            Assert.That(view, Is.Not.SameAs(field));
            Assert.That(view.OuterBoundary, Is.SameAs(field.OuterBoundary));
            Assert.That(inner.Select(i => i.AtObstacle), Is.EqualTo(new[]
                { ObstacleAction.Turn, ObstacleAction.Turn, ObstacleAction.Turn, ObstacleAction.DriveThrough }));
            Assert.That(inner.Select(i => i.Level), Is.EqualTo(new[]
                { ObstacleLevel.Hard, ObstacleLevel.Hard, ObstacleLevel.Hard, ObstacleLevel.Soft }));
            Assert.That(inner[0].Points, Is.SameAs(tree.Points), "the same outline");
            Assert.That(inner[3], Is.SameAs(pond), "one official reads the same is the field's own");
            // The field keeps the operator's choices, for when the extra is on again.
            Assert.That(tree.AtObstacle, Is.EqualTo(ObstacleAction.GoRound));
            Assert.That(ditch.IsLow && lowTree.IsLow, Is.True);
        });
    }

    [Test]
    public void The_same_view_is_given_until_the_field_or_an_obstacle_changes()
    {
        var tree = Square(50, 50, 4, ObstacleAction.GoRound, ObstacleLevel.Hard);
        var field = Field(tree, Square(80, 50, 4, ObstacleAction.Turn, ObstacleLevel.Hard));
        var view = new ObstaclesAsOfficial();
        var first = view.For(field);
        Assert.That(view.For(field), Is.SameAs(first));

        // Nothing allocated while nothing changes: it runs on every GPS cycle.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) view.For(field);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);

        tree.AtObstacle = ObstacleAction.DriveThrough; // another choice
        var second = view.For(field);
        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(second!.InnerBoundaries[0], Is.SameAs(tree), "driven through, as official reads it too");

        tree.AtObstacle = ObstacleAction.GoRound;
        var third = view.For(field);
        tree.Points[2] = new BoundaryPoint(56, 56, 0); // a corner moved in place
        tree.UpdateBounds();
        Assert.That(view.For(field), Is.Not.SameAs(third), "the outline changed");

        var fourth = view.For(field);
        field.InnerBoundaries.Add(Square(100, 100, 4, ObstacleAction.Turn, ObstacleLevel.Hard)); // one added
        Assert.That(view.For(field)!.InnerBoundaries, Has.Count.EqualTo(3));
        Assert.That(view.For(field), Is.Not.SameAs(fourth));
    }
}
