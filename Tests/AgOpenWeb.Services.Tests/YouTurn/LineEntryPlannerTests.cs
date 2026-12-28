// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The way through the headland to the start of the pass, for AutoSteer joining a new line
/// (U-turn settings › Joining a new line in the headland; fork only). A 200 × 300 m field with a
/// 20 m headland, the passes running north at the U-turn radius of 6 m: the way stays in the
/// headland, puts the tractor straight on the pass before the headland line, and is not planned
/// in the crop or on the line already; facing out of the field, it turns round through the
/// headland when the way fits.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class LineEntryPlannerTests
{
    private const double HalfE = 100, HalfN = 150, Headland = 20;
    private YouTurnCreationService _creation = null!;
    private ConfigurationStore _config = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _config = ConfigurationStore.Instance;
        _config.Tool.Width = 6;
        _config.NumSections = 1;
        _config.Tool.SetSectionWidth(0, 600);
        _config.Tool.Overlap = 0;
        // A fixed tool's working point 2 m from the rear axle: the tractor's hitch there, the tool on it (#547).
        _config.Vehicle.ThreePointHitchLength = _config.Vehicle.FrontHitchLength = System.Math.Abs(2);
        _config.Tool.WorkingPointFromHitch = 0;
        _config.Tool.IsToolRearFixed = true;
        _config.Tool.IsToolTrailing = false;
        _config.Tool.IsToolTBT = false;
        _config.Tool.IsToolFrontFixed = false;
        _config.Guidance.UTurnRadius = 6;
        _config.Guidance.UTurnDistanceFromBoundary = 1.0;
        _creation = new YouTurnCreationService(
            NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), _config);
    }

    private static Boundary Field(bool hard = false) => new()
    {
        OuterBoundary = new BoundaryPolygon
        {
            Points = Rect(HalfE, HalfN).Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            IsHard = hard,
        },
    };

    private static List<Vec3> HeadlandLine(double width = Headland) =>
        Rect(HalfE - width, HalfN - width).Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();

    private static List<Vec2> Rect(double e, double n) =>
        new() { new(-e, -n), new(e, -n), new(e, n), new(-e, n) };

    /// <summary>The pass at <paramref name="e"/>, running north, run on far past the field.</summary>
    private static Func<bool, IReadOnlyList<Vec3>?> PassAt(double e) =>
        _ => new List<Vec3> { new(e, -650, 0), new(e, 650, 0) };

    private LineEntryPlan Plan(double e, double n, double headingDeg, Boundary? field = null,
        List<Vec3>? headlandLine = null, double passE = 0) =>
        _creation.PlanLineEntry(new Vec3(e, n, headingDeg * Math.PI / 180.0), PassAt(passE),
            headlandLine ?? HeadlandLine(), field ?? Field(), onLineWithin: 3);

    private static bool InCrop(Vec3 p, double width = Headland) =>
        Math.Abs(p.Easting) < HalfE - width && Math.Abs(p.Northing) < HalfN - width;

    [Test]
    public void From_the_headland_the_way_goes_to_the_start_of_the_pass()
    {
        var plan = Plan(-40, -140, 90); // in the south headland, heading east

        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        var path = plan.Path!;
        Assert.Multiple(() =>
        {
            Assert.That(plan.HeadingSameWay, Is.True, "driven north, the track's own way");
            Assert.That(path[0].Easting, Is.EqualTo(-40).Within(1e-9), "starts at the tractor");
            Assert.That(path[0].Northing, Is.EqualTo(-140).Within(1e-9));
            Assert.That(path[^1].Easting, Is.EqualTo(0).Within(0.05), "ends on the pass");
            Assert.That(path[^1].Northing, Is.EqualTo(-HalfN + Headland + YouTurnCreationService.LineEntryRunOn).Within(0.3),
                "a little past the headland line");
            Assert.That(path.All(p => !InCrop(p) || Math.Abs(p.Easting) < 0.05), Is.True,
                "the way never cuts across the crop: in it only on the pass");
            Assert.That(path.All(p => p.Northing > -HalfN), Is.True, "inside the field");
            var straight = path.Where(p => p.Northing >= -HalfN + Headland - _config.Guidance.LineEntryStraight + 0.3);
            Assert.That(straight.All(p => Math.Abs(p.Easting) < 0.05), Is.True,
                "straight on the pass the set distance before the headland line");
        });
    }

    [Test]
    public void From_the_other_side_the_way_turns_the_other_way()
    {
        var plan = Plan(40, -140, 270); // heading west

        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        Assert.That(plan.Path![^1].Easting, Is.EqualTo(0).Within(0.05));
        Assert.That(plan.Path.All(p => !InCrop(p) || Math.Abs(p.Easting) < 0.05), Is.True);
    }

    [Test]
    public void At_the_far_end_the_pass_is_driven_against_the_track()
    {
        var plan = Plan(-40, 140, 90); // the north headland: the pass starts there, driven south

        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        Assert.Multiple(() =>
        {
            Assert.That(plan.HeadingSameWay, Is.False);
            Assert.That(plan.Path![^1].Northing, Is.EqualTo(HalfN - Headland - YouTurnCreationService.LineEntryRunOn).Within(0.3));
            Assert.That(plan.Path.All(p => !InCrop(p) || Math.Abs(p.Easting) < 0.05), Is.True);
        });
    }

    [Test]
    public void A_longer_straight_puts_the_tractor_on_the_pass_sooner()
    {
        _config.Guidance.LineEntryStraight = 10;
        var plan = Plan(-40, -146, 90);

        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        var straight = plan.Path!.Where(p => p.Northing >= -HalfN + Headland - 10 + 0.3);
        Assert.That(straight.All(p => Math.Abs(p.Easting) < 0.05), Is.True);
    }

    [Test]
    public void A_front_implement_adds_its_reach_to_the_straight()
    {
        _config.Tool.IsToolRearFixed = false;
        _config.Tool.IsToolFrontFixed = true;
        // A fixed tool's working point 3 m from the rear axle: the tractor's hitch there, the tool on it (#547).
        _config.Vehicle.ThreePointHitchLength = _config.Vehicle.FrontHitchLength = System.Math.Abs(3);
        _config.Tool.WorkingPointFromHitch = 0;
        _config.Guidance.LineEntryStraight = 3;
        var plan = Plan(-40, -146, 90);

        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        var straight = plan.Path!.Where(p => p.Northing >= -HalfN + Headland - 6 + 0.3);
        Assert.That(straight.All(p => Math.Abs(p.Easting) < 0.05), Is.True);
    }

    [TestCase(-40, 0, 90, TestName = "In the crop")]
    [TestCase(-40, -160, 90, TestName = "Outside the field")]
    public void Not_in_the_headland_nothing_is_planned(double e, double n, double headingDeg)
    {
        Assert.That(Plan(e, n, headingDeg).Outcome, Is.EqualTo(LineEntryOutcome.NotInHeadland));
    }

    [Test]
    public void On_the_line_already_nothing_is_needed()
    {
        Assert.That(Plan(0.5, -140, 2).Outcome, Is.EqualTo(LineEntryOutcome.NotNeeded));
    }

    [Test]
    public void On_a_pass_in_the_headland_band_heading_along_it_nothing_is_needed()
    {
        // The pass at 90 m east runs in the east headland band (80 to 100 m) its whole length: it
        // never enters the cultivated area. On it, heading along it (either way), AutoSteer follows it
        // (Renato on Couto da Ribeira, 10 Dec 2026: lined up on such a pass, the app jumped to another).
        Assert.Multiple(() =>
        {
            Assert.That(Plan(90.5, 0, 2, passE: 90).Outcome, Is.EqualTo(LineEntryOutcome.NotNeeded), "north");
            Assert.That(Plan(89.5, 0, 178, passE: 90).Outcome, Is.EqualTo(LineEntryOutcome.NotNeeded), "south");
        });
    }

    [Test]
    public void Past_an_open_curves_end_in_the_headland_band_the_pass_is_not_kept()
    {
        // An open curve's pass at 90 m east, in the east headland band, from 150 m south to 50 m
        // south, run on 500 m past both ends, where it is not steered (AutoSteer goes off past the
        // end of an open curve; Sourcery on fork #668). On it, or on the run-on before its start
        // heading towards it, the pass is kept; on the run-on past its end, heading on, it is not.
        Func<bool, IReadOnlyList<Vec3>?> curve = _ => new List<Vec3>
            { new(90, -650, 0), new(90, -150, 0), new(90, -50, 0), new(90, 450, 0) };
        LineEntryPlan At(double e, double n, double headingDeg) =>
            _creation.PlanLineEntry(new Vec3(e, n, headingDeg * Math.PI / 180.0), curve,
                HeadlandLine(), Field(), onLineWithin: 3, passRunOn: 500);
        Assert.Multiple(() =>
        {
            Assert.That(At(90.5, -100, 2).Outcome, Is.EqualTo(LineEntryOutcome.NotNeeded), "on the pass");
            Assert.That(At(90.5, 0, 178).Outcome, Is.EqualTo(LineEntryOutcome.NotNeeded), "before its start, heading to it");
            Assert.That(At(90.5, 0, 2).Outcome, Is.EqualTo(LineEntryOutcome.NoStart), "past its end, heading on");
        });
    }

    [Test]
    public void Before_an_open_curves_line_the_pass_is_not_kept()
    {
        // The same curve run on only 50 m past both ends: the tractor 30 m before the run-on, lined
        // up with it, is not on the pass. The side distance to the first segment's line runs on for
        // ever, and counted it as on the pass (Sourcery on fork #668).
        Func<bool, IReadOnlyList<Vec3>?> curve = _ => new List<Vec3>
            { new(90, -100, 0), new(90, -50, 0), new(90, 0, 0), new(90, 50, 0) };
        var plan = _creation.PlanLineEntry(new Vec3(90.5, -130, 2 * Math.PI / 180.0), curve,
            HeadlandLine(), Field(), onLineWithin: 3, passRunOn: 50);
        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.NoStart));
    }

    [Test]
    public void A_start_on_the_run_on_past_an_open_curves_end_is_not_taken()
    {
        // An open curve in the east headland band whose last bend turns it north-west: the run-on
        // past its end enters the crop 3 m ahead of a tractor on it. AutoSteer would go off there
        // ("past end of curve"), so that is no start, and the tractor is not on the pass (it was
        // kept: Sourcery on fork #668).
        Func<bool, IReadOnlyList<Vec3>?> curve = _ => new List<Vec3>
            { new(90, -640, 0), new(90, -140, 0), new(90, -110, 0), new(85, -105, 0), new(85 - 353.55, -105 + 353.55, 0) };
        var plan = _creation.PlanLineEntry(new Vec3(82, -102, 315 * Math.PI / 180.0), curve,
            HeadlandLine(), Field(), onLineWithin: 3, passRunOn: 500);
        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.NoStart));
    }

    [Test]
    public void Across_a_pass_in_the_headland_band_there_is_no_start()
    {
        // The same pass, the tractor on it heading across it, or beside it: no start, as before.
        Assert.Multiple(() =>
        {
            Assert.That(Plan(90, 0, 90, passE: 90).Outcome, Is.EqualTo(LineEntryOutcome.NoStart), "across");
            Assert.That(Plan(95, 0, 0, passE: 90).Outcome, Is.EqualTo(LineEntryOutcome.NoStart), "5 m beside it");
        });
    }

    [Test]
    public void Facing_out_of_the_field_the_way_turns_round_through_the_headland()
    {
        // In the south headland, 16 m from a hard fence, facing it: the pass driven south has no
        // start ahead, so the way turns round onto it driven north, inside the headland. (10 m
        // from the fence there is no room: the loop at radius 6 starts 3 m ahead.)
        var plan = Plan(-40, -134, 180, Field(hard: true));

        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        var path = plan.Path!;
        Assert.Multiple(() =>
        {
            Assert.That(plan.HeadingSameWay, Is.True, "into the field, driven north");
            Assert.That(path[^1].Easting, Is.EqualTo(0).Within(0.05), "ends on the pass");
            Assert.That(path.All(p => !InCrop(p) || Math.Abs(p.Easting) < 0.05), Is.True, "not across the crop");
            Assert.That(path.All(p => p.Northing > -HalfN + 1), Is.True, "off the fence");
        });
    }

    [Test]
    public void Facing_out_of_the_field_with_no_room_to_turn_round_there_is_none()
    {
        // 3 m from a hard fence, facing it.
        Assert.That(Plan(-40, -147, 180, Field(hard: true)).Outcome, Is.EqualTo(LineEntryOutcome.NoRoom));
    }

    [Test]
    public void A_start_too_far_away_is_not_driven_to()
    {
        // The pass 160 m along the headland: further than the planner looks.
        var plan = _creation.PlanLineEntry(new Vec3(-90, -140, 0), PassAt(75), HeadlandLine(), Field(), 3);
        Assert.That(plan.Outcome, Is.Not.EqualTo(LineEntryOutcome.Planned));
    }

    [Test]
    public void A_headland_narrower_than_the_turn_has_no_room()
    {
        var plan = Plan(-40, -147.5, 90, headlandLine: HeadlandLine(5));
        Assert.That(plan.Outcome, Is.EqualTo(LineEntryOutcome.NoRoom));
    }

    [Test]
    public void A_hard_fence_keeps_the_implement_off_it()
    {
        // Heading west, away from the pass: the way loops round towards the south fence. The
        // tractor stays in the field, but a 6 m implement goes over the fence on the loop.
        var soft = Plan(-40, -136, 270, Field(hard: false));
        var hard = Plan(-40, -136, 270, Field(hard: true));

        Assert.That(soft.Outcome, Is.EqualTo(LineEntryOutcome.Planned), "a soft fence allows it, as a manual turn");
        Assert.That(soft.Path!.Min(p => p.Northing), Is.LessThan(-HalfN + 3), "the implement's end goes past the fence");
        Assert.That(hard.Outcome, Is.EqualTo(LineEntryOutcome.NoRoom),
            "with a hard fence the implement keeps the U-turn distance from it: no way, the nearest point");
    }

    [Test]
    public void A_hard_fence_with_room_for_the_implement_still_gets_its_way()
    {
        // Heading east towards the pass, 10 m from the south fence: the way keeps the implement
        // inside, so a hard fence changes nothing (a planner refusing every way beside a hard fence
        // would pass the test above).
        var hard = Plan(-40, -140, 90, Field(hard: true));

        Assert.That(hard.Outcome, Is.EqualTo(LineEntryOutcome.Planned));
        Assert.Multiple(() =>
        {
            Assert.That(hard.Path![^1].Easting, Is.EqualTo(0).Within(0.05), "ends on the pass");
            Assert.That(hard.Path!.Min(p => p.Northing), Is.GreaterThan(-HalfN + 3 + _config.Guidance.UTurnDistanceFromBoundary),
                "half the 6 m implement and the distance from boundary inside the fence all the way");
        });
    }

    [Test]
    public void The_way_has_a_point_every_step_from_the_tractor_on()
    {
        // The straight from the tractor to where the turn starts was one 3 m stretch between two
        // points: the checks look at points, so a corner of the headland line or the fence between
        // them went unseen.
        var path = Plan(-40, -140, 90).Path!;
        double longest = 0;
        for (int i = 1; i < path.Count; i++)
            longest = Math.Max(longest, GeometryMath.Distance(path[i - 1], path[i]));
        Assert.That(longest, Is.LessThan(0.6));
    }

    [Test]
    public void An_obstacle_in_the_way_is_not_driven_through()
    {
        var field = Field();
        var pond = new BoundaryPolygon
        {
            Points = new List<BoundaryPoint>
            {
                new(-25, -146, 0), new(-15, -146, 0), new(-15, -134, 0), new(-25, -134, 0),
            },
            AtObstacle = ObstacleAction.Turn,
            IsHard = true,
        };
        field.InnerBoundaries.Add(pond);

        // The pond sits across the headland between the tractor and the pass.
        Assert.That(Plan(-40, -140, 90, field).Outcome, Is.EqualTo(LineEntryOutcome.NoRoom));
        // Past it, the way is free again.
        Assert.That(Plan(-10, -140, 90, field).Outcome, Is.EqualTo(LineEntryOutcome.Planned));
    }
}
