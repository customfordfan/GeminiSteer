// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The simple fallback turn checked only the ray ahead of the pass and the exit end against the
/// boundary. On a boundary slanting across the end of the pass the arc's far side crossed it:
/// the tractor was driven 2.6 m out of an olive grove with an 8 m sprayer, 12 m out of a field
/// with a 21 m cultivator. The whole arc and the leg back are checked now, and the arc is seated
/// further back along the pass until the path keeps the set distance from the fence.
/// </summary>
[TestFixture, NonParallelizable]
public class FallbackTurnInsideBoundaryTests
{
    private ConfigurationStore _config = null!;
    private YouTurnCreationService _creation = null!;

    [SetUp]
    public void SetUp()
    {
        _config = new ConfigurationStore();
        ConfigurationStore.SetInstance(_config);
        _config.NumSections = 2;
        _config.Tool.SetSectionWidth(0, 600);
        _config.Tool.SetSectionWidth(1, 600);           // 12 m passes
        _config.Tool.Overlap = 0;
        _config.Guidance.UTurnRadius = 8;
        _config.Guidance.UTurnDistanceFromBoundary = 1;
        _config.Guidance.UTurnSmoothing = 1; // 1 is no smoothing (TurnPathSmoothing.Smooth), the least the setting takes
        _creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
            Substitute.For<AgOpenWeb.Services.Geometry.IPolygonOffsetService>(), _config);
    }

    // AB line due north on x = 0; pass 0 is at x = 6, pass 1 at x = 18 (PassGeometry).
    private static readonly AgOpenWeb.Models.Track.Track Track = AgOpenWeb.Models.Track.Track.FromABLine(
        "AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));

    // The north edge slants down to the east: from (-50, 60) to (60, 10), y = 10 + (60 - x) * 5 / 11.
    // At x = 6 it is at y = 34.5, at x = 22 (the arc's far side) at y = 27.3.
    private static readonly List<Vec2> Slanted = new() { new(-50, -50), new(60, -50), new(60, 10), new(-50, 60) };

    private static Boundary Field() => new()
    {
        OuterBoundary = new BoundaryPolygon
        {
            Points = Slanted.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
        },
    };

    // The distance to the fence itself, not the gap straight north to a slanted edge (0.9 m
    // north of this one is 0.82 m from it).
    private static double FenceDistance(List<Vec2> fence, Vec3 p)
    {
        double min = double.MaxValue;
        for (int i = 0, j = fence.Count - 1; i < fence.Count; j = i++)
            min = Math.Min(min, GeometryMath.PointToSegmentDistance(new Vec2(p.Easting, p.Northing), fence[j], fence[i]));
        return min;
    }

    private List<Vec3> TurnRightFromPass0(double tractorNorthing, double headlandAhead)
    {
        var g = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { DistanceToHeadland = headlandAhead, NextTrackTurnOffset = 12 };
        var tractor = new Position { Easting = 6, Northing = tractorNorthing, Heading = 0 };
        return _creation.SimpleFallback(tractor, abHeading: 0, turnLeft: false, Field(),
            g, turn, uTurnSkipRows: 0, headlandDistance: 10, selectedTrack: Track);
    }

    [Test]
    public void The_arc_is_seated_back_until_the_whole_path_keeps_its_distance_from_the_fence()
    {
        // Heading north on pass 0 at y = 10, the headland 10 m ahead (y = 20); the fence is 14.5 m
        // on at x = 6. The old fallback put the arc start 5.5 m into the headland and its apex at
        // y = 33.5 on x = 14, where the fence is at y = 30.9: 2.6 m out, the exit end inside.
        var path = TurnRightFromPass0(10, 10);

        Assert.That(path, Is.Not.Empty, "a fallback turn is still made");
        foreach (var p in path)
        {
            Assert.That(GeometryMath.IsPointInPolygon(Slanted, new Vec2(p.Easting, p.Northing)), Is.True,
                $"path point ({p.Easting:F1},{p.Northing:F1}) is outside the fence");
            Assert.That(FenceDistance(Slanted, p), Is.GreaterThanOrEqualTo(0.99),
                $"path point ({p.Easting:F1},{p.Northing:F1}) is within 1 m of the fence");
        }
        Assert.That(path.Max(p => p.Northing), Is.LessThan(33.5 - 1), "the arc was seated further back");
        Assert.That(path[0].Easting, Is.EqualTo(6).Within(0.05), "entry leg on pass 0");
        Assert.That(path[^1].Easting, Is.EqualTo(18).Within(0.05), "exit leg on pass 1");
    }

    [Test]
    public void A_square_end_keeps_the_old_turn()
    {
        // The same turn against a square fence 14.5 m past the headland is clear as built.
        var square = new List<Vec2> { new(-50, -50), new(60, -50), new(60, 34.5), new(-50, 34.5) };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = square.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        var g = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { DistanceToHeadland = 10, NextTrackTurnOffset = 12 };
        var path = _creation.SimpleFallback(new Position { Easting = 6, Northing = 10, Heading = 0 }, 0, false, boundary,
            g, turn, 0, 10, Track);

        Assert.That(path, Is.Not.Empty);
        Assert.That(path.Max(p => p.Northing), Is.EqualTo(33.5).Within(0.3), "the apex where the old fallback put it");
    }

    [Test]
    public void With_no_room_in_the_headland_the_arc_is_seated_into_the_field()
    {
        // The fence 3 m past the headland on x = 6 and sloping away, y = -1.5 + (60 - x) * 5 / 11:
        // at x = 22, the arc's far side, it is at y = 15.8, 4 m before the headland crossing at
        // y = 20. The arc has to sit in the field, 1 m from the fence all round: the pass end is
        // left unworked rather than the tractor driven out. The tractor 14 m from the headland
        // so that the seated arc still starts ahead of it.
        var tight = new List<Vec2> { new(-50, -50), new(60, -50), new(60, -1.5), new(-50, 48.5) };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = tight.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        _config.Guidance.UTurnExtension = 3; // the shortest the setting takes (official #1099)
        var g = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { DistanceToHeadland = 14, NextTrackTurnOffset = 12 };
        var path = _creation.SimpleFallback(new Position { Easting = 6, Northing = 6, Heading = 0 }, 0, false, boundary,
            g, turn, 0, 10, Track);

        Assert.That(path, Is.Not.Empty, "a turn inside the field is still made");
        foreach (var p in path)
        {
            Assert.That(GeometryMath.IsPointInPolygon(tight, new Vec2(p.Easting, p.Northing)), Is.True,
                $"path point ({p.Easting:F1},{p.Northing:F1}) is outside the fence");
            Assert.That(FenceDistance(tight, p), Is.GreaterThanOrEqualTo(0.99),
                $"path point ({p.Easting:F1},{p.Northing:F1}) is within 1 m of the fence");
        }
        Assert.That(path.Max(p => p.Northing), Is.LessThan(20), "the apex before the headland crossing");
        Assert.That(path.Min(p => p.Northing), Is.GreaterThanOrEqualTo(6 - 0.05), "the path starts at or ahead of the tractor");
        Assert.That(path[0].Easting, Is.EqualTo(6).Within(0.05), "entry leg on pass 0");
        Assert.That(path[^1].Easting, Is.EqualTo(18).Within(0.05), "exit leg on pass 1");
    }

    [Test]
    public void No_turn_when_the_seated_arc_would_start_behind_the_tractor()
    {
        // The same fence with the tractor 10 m from the headland: the arc that clears the fence
        // starts 0.9 m behind it. No turn rather than one the tractor joins mid-way.
        var tight = new List<Vec2> { new(-50, -50), new(60, -50), new(60, -1.5), new(-50, 48.5) };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = tight.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        _config.Guidance.UTurnExtension = 3; // the shortest the setting takes (official #1099)
        var g = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { DistanceToHeadland = 10, NextTrackTurnOffset = 12 };
        var path = _creation.SimpleFallback(new Position { Easting = 6, Northing = 10, Heading = 0 }, 0, false, boundary,
            g, turn, 0, 10, Track);

        Assert.That(path, Is.Empty);
    }

    [Test]
    public void No_turn_when_no_seating_keeps_the_path_inside()
    {
        // A fence at x = 21, inside the arc's reach (x = 6 to 22) wherever it is seated: no turn.
        var narrow = new List<Vec2> { new(-50, -50), new(21, -50), new(21, 50), new(-50, 50) };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = narrow.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        _config.Guidance.UTurnExtension = 3; // the shortest the setting takes (official #1099)
        var g = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { DistanceToHeadland = 10, NextTrackTurnOffset = 12 };
        var path = _creation.SimpleFallback(new Position { Easting = 6, Northing = 10, Heading = 0 }, 0, false, boundary,
            g, turn, 0, 10, Track);

        Assert.That(path, Is.Empty);
    }

    // The distance to the fence itself (to its nearest edge), whatever its shape.
    private static double ToFence(List<Vec2> fence, Vec3 p)
    {
        double min = double.MaxValue;
        for (int i = 0, j = fence.Count - 1; i < fence.Count; j = i++)
            min = Math.Min(min, GeometryMath.PointToSegmentDistance(new Vec2(p.Easting, p.Northing), fence[j], fence[i]));
        return min;
    }

    [Test]
    public void A_turn_that_fits_only_with_its_arc_at_the_limit_is_still_made()
    {
        // The slanted fence again, the tractor 1.02 m from the headland: the arc may be seated
        // back 4.52 m at most (to start 2 m ahead of the tractor), and it clears the fence from
        // 4.48 m back. The seating goes back by the intrusion, at least 0.5 m a step, and its
        // last step went past the limit (to 4.58 m): no turn, though one fitted at the limit.
        var path = TurnRightFromPass0(20 - 1.02, 1.02);

        Assert.That(path, Is.Not.Empty, "the turn seated at the limit is made");
        foreach (var p in path)
            Assert.That(ToFence(Slanted, p), Is.GreaterThanOrEqualTo(0.99),
                $"path point ({p.Easting:F1},{p.Northing:F1}) is within 1 m of the fence");
        // The apex is the arc's start plus the 8 m radius: the arc starts 2 m ahead of the tractor.
        Assert.That(path.Max(p => p.Northing) - 8 - (20 - 1.02), Is.EqualTo(2.0).Within(0.05));
    }

    [Test]
    public void A_fence_inside_the_bend_is_kept_clear_of_by_the_smoothed_path()
    {
        // A square end 14.5 m past the headland, and a bay of the fence 0.2 m wide coming up from
        // the south between the two passes, its tip 1.1 m inside the arc's apex (14, 33.5).
        // Smoothing pulls the arc in towards its centre, 0.2 m at 14 passes on this 8 m radius:
        // checked before it was smoothed, the path driven went 0.95 m from the tip with the
        // distance set to 1 m. Seated back it only comes nearer the tip, so there is no turn here.
        var bay = new List<Vec2>
        {
            new(-50, -50), new(13.9, -50), new(13.9, 32.4), new(14.1, 32.4), new(14.1, -50),
            new(60, -50), new(60, 34.5), new(-50, 34.5),
        };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = bay.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        var g = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { DistanceToHeadland = 10, NextTrackTurnOffset = 12 };
        var tractor = new Position { Easting = 6, Northing = 10, Heading = 0 };

        // The scenario: unsmoothed, the turn is made where the square end puts it, 1.1 m from the tip.
        var plain = _creation.SimpleFallback(tractor, 0, false, boundary, g, turn, 0, 10, Track);
        Assert.That(plain, Is.Not.Empty);
        Assert.That(plain.Min(p => ToFence(bay, p)), Is.GreaterThanOrEqualTo(0.99));

        _config.Guidance.UTurnSmoothing = 14;
        var smoothed = _creation.SimpleFallback(tractor, 0, false, boundary, g, turn, 0, 10, Track);
        foreach (var p in smoothed)
            Assert.That(ToFence(bay, p), Is.GreaterThanOrEqualTo(0.99),
                $"path point ({p.Easting:F1},{p.Northing:F1}) of the smoothed turn is within 1 m of the fence");
    }

    [Test]
    public void A_smoothed_turn_is_still_made_beside_a_slanted_fence()
    {
        // The first test's turn with the default smoothing: made, and the path driven keeps the distance.
        _config.Guidance.UTurnSmoothing = 14;
        var path = TurnRightFromPass0(10, 10);

        Assert.That(path, Is.Not.Empty);
        foreach (var p in path)
            Assert.That(ToFence(Slanted, p), Is.GreaterThanOrEqualTo(0.99),
                $"path point ({p.Easting:F1},{p.Northing:F1}) is within 1 m of the fence");
        Assert.That(path[0].Easting, Is.EqualTo(6).Within(0.05), "entry leg on pass 0");
        Assert.That(path[^1].Easting, Is.EqualTo(18).Within(0.05), "exit leg on pass 1");
    }
}
