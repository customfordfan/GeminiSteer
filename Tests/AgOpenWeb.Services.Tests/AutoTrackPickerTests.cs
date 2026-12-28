// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Services.Track;
using TrackModel = AgOpenWeb.Models.Track.Track;
using TrackType = AgOpenWeb.Models.Track.TrackType;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Auto Track (<see cref="AutoTrackPicker"/>): the track the tractor drives along, by heading and the
/// nearest pass, as AgOpenGPS's <c>CTrack.UpdateAutoTrack</c>; the boundary curve only on its first two
/// laps. A field 200 m east by 400 m north, a 6 m pass width, the boundary curve on its fence and an AB line
/// drawn along its west edge (T, field SG120: Auto Track brought up the boundary line and never the lines).
/// </summary>
[TestFixture]
public class AutoTrackPickerTests
{
    private const double W = 6.0;
    private const double North = 0, East = Math.PI / 2;

    private static TrackModel AB(string name, double ax, double ay, double bx, double by, bool visible = true) => new()
    {
        Name = name, Type = TrackType.ABLine, IsVisible = visible,
        Points = new List<Vec3> { new(ax, ay, 0), new(bx, by, 0) },
    };

    private static TrackModel BoundaryCurve() => new()
    {
        Name = "Boundary Curve", Type = TrackType.Curve, IsVisible = true, IsClosed = true,
        Points = CurveProcessing.DensifyLoop(new List<Vec3> { new(0, 0, 0), new(200, 0, 0), new(200, 400, 0), new(0, 400, 0), new(0, 0, 0) }),
    };

    private static TrackModel Curve(string name, List<Vec3> pts) => new()
    {
        Name = name, Type = TrackType.Curve, IsVisible = true, Points = pts,
    };

    /// <summary>The searches' clock (s), moved on by <see cref="Drive"/> one search at a time.</summary>
    private static double _clockS;

    /// <summary>Drives from <paramref name="from"/> along <paramref name="heading"/> for
    /// <paramref name="metres"/>, a fix a metre, and returns the track in use at the end.</summary>
    private static TrackModel Drive(AutoTrackPicker picker, List<TrackModel> tracks, TrackModel selected,
        Vec2 from, double heading, double metres, double kmh = 8, bool reverse = false)
    {
        for (int m = 0; m <= metres; m++)
        {
            _clockS += AutoTrackPicker.SearchIntervalS; // every fix is a search here
            var p = new Vec2(from.Easting + Math.Sin(heading) * m, from.Northing + Math.Cos(heading) * m);
            selected = picker.Pick(tracks, selected, p, heading, kmh, reverse, W, 0, t => 0);
        }
        return selected;
    }

    [Test]
    public void In_the_middle_of_the_field_the_AB_line_is_brought_up_not_the_boundary()
    {
        var bnd = BoundaryCurve();
        var ab = AB("West edge", 0, 0, 0, 400);
        var tracks = new List<TrackModel> { bnd, ab };

        // On a pass of the AB line 100 m in (pass 16: 16.5 × 6 = 99 m), heading north.
        var now = Drive(new AutoTrackPicker(() => _clockS), tracks, bnd, new Vec2(99, 150), North, 10);
        Assert.That(now, Is.SameAs(ab));
    }

    [Test]
    public void Beside_the_side_fence_with_the_boundary_in_use_the_AB_line_comes_up_from_the_third_lap()
    {
        var bnd = BoundaryCurve();
        var ab = AB("West edge", 0, 0, 0, 400);
        var tracks = new List<TrackModel> { bnd, ab };

        // The boundary's first lap along the east fence (3 m in): the boundary is kept.
        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, bnd, new Vec2(197, 150), North, 10), Is.SameAs(bnd));
        // Its third lap (15 m in): no longer the boundary's to keep.
        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, bnd, new Vec2(183, 150), North, 10), Is.SameAs(ab));
    }

    [Test]
    public void Along_the_end_fence_the_boundary_curve_is_taken_across_the_lines()
    {
        var bnd = BoundaryCurve();
        var ab = AB("West edge", 0, 0, 0, 400);
        var tracks = new List<TrackModel> { bnd, ab };

        // The first lap along the south fence, heading east, square to the AB line.
        var now = Drive(new AutoTrackPicker(() => _clockS), tracks, ab, new Vec2(80, 3), East, 3);
        Assert.That(now, Is.SameAs(bnd));
    }

    [Test]
    public void A_line_that_fits_as_well_does_not_take_the_place_of_the_one_in_use()
    {
        var a = AB("A", 0, 0, 0, 400);
        var b = AB("B", 0.5, 0, 0.5, 400);
        var tracks = new List<TrackModel> { a, b };

        // 15.5 m from A's centre line, B's only half a metre nearer: under the one metre it takes to switch.
        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, a, new Vec2(15.5, 100), North, 20), Is.SameAs(a));
    }

    [Test]
    public void A_better_pass_needs_two_metres_driven()
    {
        var a = AB("A", 0, 0, 0, 400);
        var b = AB("B", 3, 0, 3, 400);
        var tracks = new List<TrackModel> { a, b };
        var picker = new AutoTrackPicker(() => _clockS);

        // On B's pass 0 (6 m), between two of A's passes (3 and 9 m).
        Assert.That(Drive(picker, tracks, a, new Vec2(6, 100), North, 1), Is.SameAs(a), "one metre");
        Assert.That(Drive(picker, tracks, a, new Vec2(6, 102), North, 1), Is.SameAs(b), "two metres");
    }

    [Test]
    public void Standing_still_the_track_is_held()
    {
        var bnd = BoundaryCurve();
        var ab = AB("West edge", 0, 0, 0, 400);
        var now = Drive(new AutoTrackPicker(() => _clockS), new List<TrackModel> { bnd, ab }, bnd, new Vec2(99, 150), North, 10, kmh: 0.5);
        Assert.That(now, Is.SameAs(bnd));
    }

    [Test]
    public void Reversing_only_a_clear_heading_match_switches()
    {
        var a = AB("A", 0, 0, 0, 400);
        var b = AB("B", 3, 0, 3, 400);
        var across = AB("Across", 0, 200, 200, 200);
        var tracks = new List<TrackModel> { a, b, across };

        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, a, new Vec2(6, 100), North, 10, reverse: true), Is.SameAs(a));
        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, a, new Vec2(50, 201), East, 0, reverse: true), Is.SameAs(across));
    }

    [Test]
    public void A_curve_is_gated_by_its_heading_beside_the_tractor()
    {
        var ab = AB("A", 0, 0, 0, 400);
        // A curve running east beside the tractor, then turning north far away.
        var pts = new List<Vec3>();
        for (int x = 0; x <= 100; x += 2) pts.Add(new Vec3(x, 100, 0));
        for (int y = 102; y <= 400; y += 2) pts.Add(new Vec3(100, y, 0));
        var curve = Curve("Bend", pts);
        var tracks = new List<TrackModel> { ab, curve };

        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, ab, new Vec2(51, 99), North, 10), Is.SameAs(ab), "heading north");
        Assert.That(Drive(new AutoTrackPicker(() => _clockS), tracks, ab, new Vec2(51, 99), East, 3), Is.SameAs(curve), "heading east");
    }

    [TestCase(false, TrackType.ABLine)]
    [TestCase(true, TrackType.RecordedPath)]
    [TestCase(true, TrackType.Contour)]
    public void Hidden_tracks_recorded_paths_and_contours_are_never_taken(bool visible, TrackType type)
    {
        var a = AB("A", 0, 0, 0, 400);
        var other = AB("Across", 0, 200, 200, 200, visible);
        other.Type = type;
        var now = Drive(new AutoTrackPicker(() => _clockS), new List<TrackModel> { a, other }, a, new Vec2(50, 201), East, 5);
        Assert.That(now, Is.SameAs(a));
    }

    [Test]
    public void The_search_runs_every_half_second_not_on_every_fix()
    {
        var bnd = BoundaryCurve();
        var ab = AB("West edge", 0, 0, 0, 400);
        var tracks = new List<TrackModel> { bnd, ab };
        double clock = 0;
        var picker = new AutoTrackPicker(() => clock);
        TrackModel selected = bnd;
        double switchedAt = -1;
        // A fix every tenth of a second, 0.2 m each, on the pass of the AB line (as the test above).
        for (int i = 0; i < 80 && switchedAt < 0; i++)
        {
            clock = i * 0.1;
            var p = new Vec2(99, 150 + clock * 2);
            selected = picker.Pick(tracks, selected, p, North, 8, false, W, 0, t => 0);
            if (ReferenceEquals(selected, ab)) switchedAt = clock;
        }
        Assert.That(switchedAt, Is.GreaterThan(0), "the line is found by a search");
        // Searches are due on whole half seconds only: the switch lands on one of them, not between.
        Assert.That(Math.Abs(switchedAt * 2 - Math.Round(switchedAt * 2)), Is.LessThan(1e-9),
            "switches on a search that is due, not on the fixes between");
    }

    [Test]
    public void The_line_last_engaged_is_preferred_until_another_is_engaged_or_picked_by_hand()
    {
        // Two parallel AB lines; the tractor stands on the first. Only the bonus tells them apart.
        var a = AB("First", 0, 0, 0, 400);
        var b = AB("Second", 0.3, 0, 0.3, 400);
        var tracks = new List<TrackModel> { a, b };
        var pivot = new Vec2(0.1, 150); // 0.1 m from the first line's centre line, 0.2 m from the second's

        Assert.That(new AutoTrackPicker(() => 0).PickFirst(tracks, pivot, North, W, 0, t => 0), Is.SameAs(a), "no line engaged: the nearer one");

        var picker = new AutoTrackPicker(() => 0);
        picker.Sync(b, engaged: true);
        picker.Sync(b, engaged: false);
        Assert.That(picker.PickFirst(tracks, pivot, North, W, 0, t => 0), Is.SameAs(b), "last engaged is preferred");

        picker.Sync(a, engaged: false); // picked by hand
        Assert.That(picker.LastEngaged, Is.Null, "a line picked by hand gives up the preference");
        Assert.That(picker.PickFirst(tracks, pivot, North, W, 0, t => 0), Is.SameAs(a));
    }
}
