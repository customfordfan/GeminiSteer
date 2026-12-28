// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// U-turns near the crop (<see cref="GuidanceConfig.UTurnNearCrop"/>, <c>YouTurnCreationService.NearCrop.cs</c>):
/// with a 24 m headland whose sections are off, the turn at the north end of a 200 x 300 m field is moved
/// from the turn line (1.5 m from the fence) back towards the crop, as far as the implement keeps off the crop
/// wherever it is not straight on a pass, and is straight on the next pass the line entry's straight before
/// it comes onto the crop again. Renato asked (Couto da Ribeira, 1 Dec 2026). Fork only.
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton.
public class NearCropTurnPlanTests
{
    private const double Distance = 1.5, Radius = 5.4, Width = 8.0, Headland = 24.0;
    private const double FenceNorth = 150, CropNorth = FenceNorth - Headland;

    private static YouTurnCreationService NewCreation(bool nearCrop, ILogger<YouTurnCreationService>? logger = null,
        double frontReach = 0, bool headlandSectionsOff = true, string toolType = "rear")
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.9;
        if (frontReach > 0)
        {
            c.Vehicle.FrontHitchLength = frontReach - 0.2;
            c.Tool.SetToolType("front");
            c.Tool.WorkingPointFromHitch = 0.2;
            c.Guidance.UTurnForFrontTool = true;
        }
        else
        {
            c.Tool.SetToolType(toolType);
        }
        c.Tool.Width = Width;
        c.Tool.Offset = 0;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(Width * 100));
        c.Tool.IsHeadlandSectionControl = headlandSectionsOff;
        c.Guidance.UTurnDistanceFromBoundary = Distance;
        c.Guidance.UTurnRadius = Radius;
        c.Guidance.UTurnExtension = 11;
        c.Guidance.UTurnStyle = 0;
        c.Guidance.LineEntryStraight = 3;
        c.Guidance.UTurnNearCrop = nearCrop;
        return new YouTurnCreationService(logger ?? NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), c);
    }

    [TearDown]
    public void TearDown() => ConfigurationStore.SetInstance(new ConfigurationStore());

    private static BoundaryPolygon Ring(params (double E, double N)[] points)
    {
        var p = new BoundaryPolygon();
        foreach (var (e, n) in points) p.Points.Add(new BoundaryPoint(e, n, 0));
        p.UpdateBounds();
        return p;
    }

    private static Boundary Field(bool hard = false)
    {
        var b = new Boundary { OuterBoundary = Ring((-100, -150), (100, -150), (100, FenceNorth), (-100, FenceNorth)) };
        b.OuterBoundary.IsHard = hard;
        return b;
    }

    /// <summary>The turn line, the fence moved in by the U-turn distance.</summary>
    private static List<Vec3> TurnLine() => new()
    {
        new(-100 + Distance, -150 + Distance, 0), new(100 - Distance, -150 + Distance, 0),
        new(100 - Distance, FenceNorth - Distance, 0), new(-100 + Distance, FenceNorth - Distance, 0),
    };

    /// <summary>The crop: inside the headland line, <paramref name="headland"/> m in from the fence; its north
    /// edge slants by <paramref name="slant"/> m over the field's width (higher to the west).</summary>
    private static List<Vec3> Crop(double slant = 0, double headland = Headland) => new()
    {
        new(-100 + headland, -150 + headland, 0), new(100 - headland, -150 + headland, 0),
        new(100 - headland, FenceNorth - headland - slant / 2, 0), new(-100 + headland, FenceNorth - headland + slant / 2, 0),
    };

    private static readonly Models.Track.Track Line =
        Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));

    private static double PassX => Models.Track.PassGeometry.EdgeOffset(Line, Width);

    /// <summary>On pass 0 going north from y = 0, the turn to the left (west), <paramref name="skip"/> rows over.</summary>
    private static YouTurnCreationService.TurnPathResult Turn(YouTurnCreationService creation, Boundary field,
        List<Vec3>? crop, int skip = 1, double speedKmh = 0)
    {
        var pos = new Position { Easting = PassX, Northing = 0, Heading = 0, Speed = speedKmh / 3.6 };
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true };
        return creation.CreateTurnPath(pos, Line, headingRadians: 0, abHeading: 0, field, TurnLine(), guidance, turn,
            uTurnSkipRows: skip, headlandCalculatedWidth: Headland, headlandDistance: Headland, cropLine: crop);
    }

    /// <summary>
    /// Wherever the implement is not straight on a pass (its centre more than 0.15 m off its line, or more than
    /// 3° off the pass's heading), the lowest its working width comes, m north: what is over the crop there is
    /// painted crooked. And the lowest it is where it has come straight onto the next pass.
    /// </summary>
    private static (double TurnLow, double SettledLow) WorkLows(List<Vec3> pivotPath, double nextX)
    {
        // The pivot on along the next pass past the path's end, as the room is measured.
        var path = new List<Vec3>(pivotPath);
        var end = pivotPath[^1];
        for (int i = 1; i <= 80; i++) path.Add(new Vec3(nextX + (end.Easting - nextX) * Math.Max(0, 1 - i * 0.5 / 4), end.Northing - i * 0.5, Math.PI));
        var swept = ImplementSweptPath.Compute(path, YouTurnCreationService.BuildToolGeometry(ConfigurationStore.Instance));
        bool Straight(int i, double x, double heading)
        {
            double Off(double v) => Math.Abs(((v - heading) % (2 * Math.PI) + 3 * Math.PI) % (2 * Math.PI) - Math.PI);
            return Math.Abs(swept.ToolCenter[i].Easting - x) <= 0.15 && Off(swept.ToolCenter[i].Heading) <= 3 * Math.PI / 180;
        }
        int first = 0;
        while (first < path.Count && Straight(first, PassX, 0)) first++;
        int settled = path.Count;
        while (settled > first && Straight(settled - 1, nextX, Math.PI)) settled--;
        double low = double.PositiveInfinity;
        for (int i = first; i < settled; i++)
            low = Math.Min(low, Math.Min(swept.LeftEdge[i].Northing, swept.RightEdge[i].Northing));
        double settledLow = Math.Min(swept.LeftEdge[settled].Northing, swept.RightEdge[settled].Northing);
        return (low, settledLow);
    }

    private static double Top(List<Vec3> path) => path.Max(p => p.Northing);

    /// <summary>
    /// The turn as the app steers it: the U-turn steering in the model of <see cref="UTurnSpeed"/> at
    /// <paramref name="kmh"/>, from the turn's first point until it is handed back to the line, with 3 m of the
    /// pass before it (the tractor on its line there).
    /// </summary>
    private static List<Vec3> Steered(List<Vec3> path, double kmh = YouTurnCreationService.NearCropDriveKmh)
    {
        var c = ConfigurationStore.Instance;
        var driven = new List<Vec3>();
        var drive = UTurnSpeed.Run(path, kmh, UTurnSpeed.TractorOf(c), (v, xte) => GoalLookAheadDistance.For(c, v, xte),
            new YouTurnGuidanceService(), new YouTurnGuidanceInput(), driven: driven);
        Assert.That(drive.Lost, Is.False, "the model steers the turn");
        var start = driven[0];
        var track = new List<Vec3>();
        for (double back = 3; back > 1e-9; back -= 0.5)
            track.Add(new Vec3(start.Easting - Math.Sin(start.Heading) * back, start.Northing - Math.Cos(start.Heading) * back, start.Heading));
        track.AddRange(driven);
        return track;
    }

    [Test]
    public void With_the_sections_off_in_the_headland_the_turn_is_made_near_the_crop()
    {
        var field = Field();
        var atLine = Turn(NewCreation(nearCrop: false), field, Crop());
        var log = new ListLogger();
        var near = Turn(NewCreation(nearCrop: true, log), field, Crop());
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, log.Lines.Where(l => l.Contains("Near the crop"))));
        TestContext.Out.WriteLine($"at the turn line: top {Top(atLine.Path!):F1}, leaves {atLine.ArcStart?.Northing:F1}; near the crop: top {Top(near.Path!):F1}, leaves {near.ArcStart?.Northing:F1}, gain {near.NearCropGain:F1}");

        Assert.That(atLine.Path, Is.Not.Null);
        Assert.That(atLine.NearCropGain, Is.EqualTo(0), "the setting off: the turn at the turn line");
        Assert.That(Top(atLine.Path!), Is.GreaterThan(FenceNorth - Distance - 1), "which reaches the turn line");
        Assert.That(near.Path, Is.Not.Null);
        Assert.That(near.UsedFallback, Is.False);
        Assert.That(near.NearCropGain, Is.GreaterThan(5), "moved well back towards the crop");
        Assert.That(near.NearCropKmh, Is.EqualTo(YouTurnCreationService.NearCropDriveKmh), "standing: driven at 8 km/h in the model");
        Assert.That(Top(near.Path!), Is.EqualTo(Top(atLine.Path!) - near.NearCropGain).Within(0.01));

        double nextX = PassX - 2 * Width;
        Assert.That(near.Path![^1].Easting, Is.EqualTo(nextX).Within(0.3), "onto the pass two over");
        var (turnLow, settledLow) = WorkLows(near.Path!, nextX);
        TestContext.Out.WriteLine($"the implement off the crop in the turn: {turnLow - CropNorth:F2} m; straight on the next pass {settledLow - CropNorth:F2} m before it");
        Assert.That(turnLow, Is.GreaterThanOrEqualTo(CropNorth + YouTurnCreationService.NearCropMargin - 0.05),
            "the implement off the crop wherever it is not straight on a pass");
        Assert.That(settledLow, Is.GreaterThanOrEqualTo(CropNorth + 3 + YouTurnCreationService.NearCropMargin - 0.05),
            "and straight on the next pass the straight before the crop");
        // As steered (Pure Pursuit starts the turn early and comes onto the next pass gradually), the same, and the
        // nearer of the two is what holds the turn back: it is as near the crop as that allows.
        var (steeredTurnLow, steeredSettledLow) = WorkLows(Steered(near.Path!), nextX);
        double steeredSpare = Math.Min(steeredTurnLow - CropNorth, steeredSettledLow - CropNorth - 3) - YouTurnCreationService.NearCropMargin;
        TestContext.Out.WriteLine($"as steered: off the crop in the turn {steeredTurnLow - CropNorth:F2} m; straight on the next pass {steeredSettledLow - CropNorth:F2} m before it; {steeredSpare:F2} m to spare");
        Assert.That(steeredSpare, Is.GreaterThanOrEqualTo(-0.05), "off the crop and straight before it as steered too");
        Assert.That(steeredSpare, Is.LessThan(1.5), "as near the crop as that allows");
        Assert.That(log.Lines.Any(l => l.StartsWith("[YouTurn] Near the crop: the turn leaves the pass")), Is.True);
    }

    [Test]
    public void As_steered_the_implement_is_off_the_crop_in_the_turn_and_straight_before_it_comes_back()
    {
        // Sourcery on fork #431: Pure Pursuit aims ahead, so the tractor starts the turn before the path does and
        // comes onto the next pass gradually; in the simulator a front boom turned a metre or two before the plan,
        // its end 0.8 m over the crop. Measured on the path planned alone, the 8 m rear boom's turn was moved
        // 14.4 m: steered at 8 km/h the boom was then over the crop while it turned, and not yet straight on the
        // next pass where it came back over the crop. Measured on the path as steered too, it is moved less.
        var field = Field();
        double nextX = PassX - 2 * Width;
        foreach (double kmh in new[] { YouTurnCreationService.NearCropDriveKmh, 12.0 })
        {
            var near = Turn(NewCreation(nearCrop: true), field, Crop(), speedKmh: kmh);
            Assert.That(near.Path, Is.Not.Null);
            var (turnLow, settledLow) = WorkLows(Steered(near.Path!, kmh), nextX);
            TestContext.Out.WriteLine($"{kmh:F0} km/h: gain {near.NearCropGain:F1}; as steered off the crop in the turn {turnLow - CropNorth:F2} m, straight on the next pass {settledLow - CropNorth:F2} m before it");
            Assert.That(near.NearCropGain, Is.GreaterThan(YouTurnCreationService.NearCropMinGain), $"{kmh} km/h: still moved");
            Assert.That(near.NearCropKmh, Is.EqualTo(kmh + YouTurnCreationService.NearCropSpeedHeadroomKmh).Within(1e-9),
                $"{kmh} km/h: driven in the model a little faster than the tractor goes");
            Assert.That(turnLow, Is.GreaterThanOrEqualTo(CropNorth + YouTurnCreationService.NearCropMargin - 0.05),
                $"{kmh} km/h: as steered, the boom off the crop wherever it is not straight on a pass");
            Assert.That(settledLow, Is.GreaterThanOrEqualTo(CropNorth + 3 + YouTurnCreationService.NearCropMargin - 0.05),
                $"{kmh} km/h: and straight on the next pass the straight before the crop");
        }
    }

    [Test]
    public void Planned_for_a_front_boom_the_boom_is_off_the_crop_before_it_turns_and_straight_before_it_comes_back()
    {
        // The tester's rig: an 8 m boom 4.7 m ahead of the rear axle, turns planned for its centre, a hard fence.
        // Coming off the turn at an angle (41° where it lands on the pass), the boom is straight on the next
        // pass about 12 m on, and a 24 m headland leaves no room to move the turn: it stays at the turn line.
        // With 36 m there is.
        const double reach = 4.7;
        var field = Field(hard: true);
        var at24 = Turn(NewCreation(nearCrop: true, frontReach: reach), field, Crop());
        Assert.That(at24.Path, Is.Not.Null);
        Assert.That(at24.NearCropGain, Is.EqualTo(0), "no room with a 24 m headland");

        const double wide = 36;
        double cropNorth = FenceNorth - wide;
        var atLine = Turn(NewCreation(nearCrop: false, frontReach: reach), field, Crop(headland: wide));
        var log = new ListLogger();
        var near = Turn(NewCreation(nearCrop: true, log, frontReach: reach), field, Crop(headland: wide));
        TestContext.Out.WriteLine(string.Join(Environment.NewLine, log.Lines.Where(l => l.Contains("Near the crop"))));
        TestContext.Out.WriteLine($"front boom: at the turn line top {Top(atLine.Path!):F1}; near the crop top {Top(near.Path!):F1}, gain {near.NearCropGain:F1}");

        Assert.That(atLine.ToolLeavesPassAt, Is.Not.Null, "planned for the boom");
        Assert.That(near.Path, Is.Not.Null);
        Assert.That(near.ToolLeavesPassAt, Is.Not.Null, "moved, and still planned for the boom");
        Assert.That(near.NearCropGain, Is.GreaterThan(5));
        var (turnLow, settledLow) = WorkLows(near.Path!, PassX - 2 * Width);
        TestContext.Out.WriteLine($"the boom off the crop in the turn: {turnLow - cropNorth:F2} m; straight on the next pass {settledLow - cropNorth:F2} m before it");
        Assert.That(turnLow, Is.GreaterThanOrEqualTo(cropNorth + YouTurnCreationService.NearCropMargin - 0.05));
        Assert.That(settledLow, Is.GreaterThanOrEqualTo(cropNorth + 3 + YouTurnCreationService.NearCropMargin - 0.05));
        Assert.That(settledLow - cropNorth, Is.LessThan(3 + 3), "as near the crop as that allows");
    }

    [Test]
    public void A_trailed_implement_is_followed_until_it_is_straight_on_the_next_pass()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var field = Field();
        var creation = NewCreation(nearCrop: true, toolType: "trailing");
        var c = ConfigurationStore.Instance;
        // The tester's drill: wheels 4.15 m behind the pin, the discs 1.6 m ahead of them.
        c.Tool.TrailingHitchLength = 4.15;
        c.Tool.TrailingToolToPivotLength = -1.6;
        var near = Turn(creation, field, Crop());
        Assert.That(near.Path, Is.Not.Null);
        TestContext.Out.WriteLine($"trailed: gain {near.NearCropGain:F1}");
        Assert.That(near.NearCropGain, Is.GreaterThanOrEqualTo(YouTurnCreationService.NearCropMinGain),
            "moved towards the crop (the turn at the turn line has room in this headland too)");
        var (turnLow, settledLow) = WorkLows(near.Path!, PassX - 2 * Width);
        TestContext.Out.WriteLine($"the drill off the crop in the turn: {turnLow - CropNorth:F2} m; straight on the next pass {settledLow - CropNorth:F2} m before it");
        Assert.That(turnLow, Is.GreaterThanOrEqualTo(CropNorth + YouTurnCreationService.NearCropMargin - 0.05));
        Assert.That(settledLow, Is.GreaterThanOrEqualTo(CropNorth + 3 + YouTurnCreationService.NearCropMargin - 0.05));
    }

    [Test]
    public void Where_the_crop_edge_slants_the_side_that_is_nearer_decides()
    {
        // The crop's edge 40 m higher over the field's width to the west: the next pass, to the west, comes
        // onto the crop 4 m further up than the pass the turn leaves.
        var field = Field();
        var flat = Turn(NewCreation(nearCrop: true), field, Crop());
        var slanted = Turn(NewCreation(nearCrop: true), field, Crop(slant: 40));
        double nextX = PassX - 2 * Width;
        double cropAtNext = CropNorth + 40.0 / 2 * (-nextX) / 76.0;
        TestContext.Out.WriteLine($"flat: top {Top(flat.Path!):F1}; slanted: top {Top(slanted.Path!):F1}, the crop on the next pass at {cropAtNext:F1}");
        Assert.That(slanted.Path, Is.Not.Null);
        Assert.That(Top(slanted.Path!), Is.GreaterThan(Top(flat.Path!)), "less room where the next pass's crop is higher");
        var (_, settledLow) = WorkLows(slanted.Path!, nextX);
        Assert.That(settledLow, Is.GreaterThanOrEqualTo(cropAtNext + 3 - 0.3), "straight before the next pass's crop");
    }

    [Test]
    public void With_the_sections_working_in_the_headland_or_no_crop_given_the_turn_is_at_the_turn_line()
    {
        var field = Field();
        var atLine = Turn(NewCreation(nearCrop: false), field, Crop());
        var sectionsOn = Turn(NewCreation(nearCrop: true, headlandSectionsOff: false), field, Crop());
        var noCrop = Turn(NewCreation(nearCrop: true), field, crop: null);
        Assert.That(sectionsOn.NearCropGain, Is.EqualTo(0));
        Assert.That(Top(sectionsOn.Path!), Is.EqualTo(Top(atLine.Path!)).Within(0.01));
        Assert.That(noCrop.NearCropGain, Is.EqualTo(0));
        Assert.That(Top(noCrop.Path!), Is.EqualTo(Top(atLine.Path!)).Within(0.01));
    }

    [Test]
    public void Switched_off_the_U_turn_tabs_extras_turn_at_the_turn_line_as_official()
    {
        var field = Field();
        var atLine = Turn(NewCreation(nearCrop: false), field, Crop());
        var creation = NewCreation(nearCrop: true);
        ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.UTurnExtras;
        var off = Turn(creation, field, Crop());
        Assert.That(off.NearCropGain, Is.EqualTo(0));
        Assert.That(Top(off.Path!), Is.EqualTo(Top(atLine.Path!)).Within(0.01));
    }

    [Test]
    public void A_headland_too_narrow_to_gain_anything_keeps_the_turn_at_the_turn_line()
    {
        // The crop 8 m from the fence: the turn at the turn line has no room to spare.
        var field = Field();
        var narrow = new List<Vec3>
        {
            new(-92, -142, 0), new(92, -142, 0), new(92, FenceNorth - 8, 0), new(-92, FenceNorth - 8, 0),
        };
        var atLine = Turn(NewCreation(nearCrop: false), field, narrow);
        var near = Turn(NewCreation(nearCrop: true), field, narrow);
        Assert.That(near.Path, Is.Not.Null, "never no turn where there was one");
        Assert.That(near.NearCropGain, Is.EqualTo(0));
        Assert.That(Top(near.Path!), Is.EqualTo(Top(atLine.Path!)).Within(0.01));
    }

    [Test]
    public void A_turn_moved_near_the_crop_is_planned_again_when_the_tractor_goes_faster_than_it_was_driven_at()
    {
        // Sourcery on fork #466: the turn is moved as near the crop as the implement keeps off it as the app steers
        // it at the tractor's speed, and faster Pure Pursuit starts the turn earlier. The state machine plans a turn
        // not yet started again once the tractor goes faster than it was driven at in the model (its speed then
        // plus a kilometre an hour). Planned again it is moved no nearer the crop. Fork only.
        var creation = NewCreation(nearCrop: true);
        var sm = new YouTurnStateMachine(creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
            NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);
        var field = Field();
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        double northing = 0;
        YouTurnStateMachine.TickContext At(double kmh) => new(
            new Position { Easting = PassX, Northing = northing += 0.5, Heading = 0, Speed = kmh / 3.6 },
            Line, field, TurnLine(), UTurnSkipRows: 1, IsSkipWorkedMode: false,
            HeadlandCalculatedWidth: Headland, HeadlandDistance: Headland, WorkHeadlandLine: Crop());

        sm.Tick(At(8), guidance, turn);
        var planned = turn.TurnPath;
        Assert.That(planned, Is.Not.Null, "the scenario: a turn planned at 8 km/h");
        Assert.That(Top(planned!), Is.LessThan(FenceNorth - Distance - 1), "and moved towards the crop");

        sm.Tick(At(8.9), guidance, turn);
        Assert.That(turn.TurnPath, Is.SameAs(planned), "within the kilometre an hour it was driven faster at: kept");

        sm.Tick(At(14), guidance, turn);
        var again = turn.TurnPath;
        TestContext.Out.WriteLine($"top at 8 km/h {Top(planned!):F2}, at 14 km/h {(again == null ? "none" : Top(again).ToString("F2"))}");
        Assert.That(again, Is.Not.SameAs(planned), "faster than that: planned again");
        Assert.That(again, Is.Not.Null, "and made");
        Assert.That(Top(again!), Is.GreaterThanOrEqualTo(Top(planned!) - 0.01), "no nearer the crop than at 8 km/h");

        sm.Tick(At(14.5), guidance, turn);
        Assert.That(turn.TurnPath, Is.SameAs(again), "planned for 14 km/h, kept at 14.5");
    }

    [Test]
    public void Too_near_the_turn_to_plan_it_again_the_turn_as_planned_takes_its_place()
    {
        // Sourcery on fork #514: a turn moved near the crop is dropped when the tractor goes faster than it was
        // driven at, to be planned again; within the last 10 m of the pass no turn is planned, and dropped there
        // it was missed. Too near the turn to plan it again, the turn as planned at the turn line takes its place.
        double asPlannedTop = Top(Turn(NewCreation(nearCrop: false), Field(), Crop(), speedKmh: 8).Path!);
        var creation = NewCreation(nearCrop: true);
        var sm = new YouTurnStateMachine(creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
            NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);
        var field = Field();
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        YouTurnStateMachine.TickContext At(double northing, double kmh) => new(
            new Position { Easting = PassX, Northing = northing, Heading = 0, Speed = kmh / 3.6 },
            Line, field, TurnLine(), UTurnSkipRows: 1, IsSkipWorkedMode: false,
            HeadlandCalculatedWidth: Headland, HeadlandDistance: Headland, WorkHeadlandLine: Crop());

        sm.Tick(At(0.5, 8), guidance, turn);
        var moved = turn.TurnPath;
        Assert.That(moved, Is.Not.Null, "the scenario: a turn planned at 8 km/h");
        Assert.That(Top(moved!), Is.LessThan(asPlannedTop - 1), "and moved towards the crop");
        double start = moved![0].Northing;
        TestContext.Out.WriteLine($"moved: starts at {start:F1}, top {Top(moved):F2}; as planned: top {asPlannedTop:F2}");

        sm.Tick(At(start - 10, 8), guidance, turn);
        Assert.That(turn.TurnPath, Is.SameAs(moved), "10 m before it at the speed it was measured at: kept");
        sm.Tick(At(start - 9.5, 14), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "faster there: a turn, not none");
        Assert.That(turn.TurnPath, Is.Not.SameAs(moved));
        Assert.That(Top(turn.TurnPath!), Is.EqualTo(asPlannedTop).Within(0.05), "the turn as planned, at the turn line");
        Assert.That(turn.IsExecuting, Is.False);
    }

    [Test]
    public void The_turn_as_planned_is_not_taken_for_a_steering_changed_since_it_was_built()
    {
        // Sourcery on fork #574: the turn as planned at the turn line is built with the turn moved near the crop,
        // for the steering then. Taken in its place it was stamped with the steering as it is now, so a setting
        // changed since kept it: here Max Steer Angle set down until the radius is tighter than AutoSteer steers.
        var creation = NewCreation(nearCrop: true);
        var sm = new YouTurnStateMachine(creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
            NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);
        var field = Field();
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        YouTurnStateMachine.TickContext At(double northing, double kmh) => new(
            new Position { Easting = PassX, Northing = northing, Heading = 0, Speed = kmh / 3.6 },
            Line, field, TurnLine(), UTurnSkipRows: 1, IsSkipWorkedMode: false,
            HeadlandCalculatedWidth: Headland, HeadlandDistance: Headland, WorkHeadlandLine: Crop());

        sm.Tick(At(0.5, 8), guidance, turn);
        var moved = turn.TurnPath;
        Assert.That(moved, Is.Not.Null, "the scenario: a turn planned at 8 km/h");
        double start = moved![0].Northing;
        sm.Tick(At(start - 10, 8), guidance, turn);
        Assert.That(turn.TurnPath, Is.SameAs(moved), "the scenario: kept until something changes");

        // 2.9 m ÷ tan 20° = 8.0 m, and the U-turn radius is 5.4 m. Faster too, in the same cycle.
        ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 20;
        var effects = sm.Tick(At(start - 9.5, 14), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "no turn built for the steering before is kept or put in its place");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False);
            Assert.That(effects.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 5.4 m is tighter than AutoSteer steers this tractor"));
        });
    }

    [Test]
    public void A_turn_built_over_cycles_while_the_tractor_speeds_up_near_it_is_taken_as_planned()
    {
        // Sourcery on fork #514: a build that goes over GPS cycles is made from where the tractor was when it
        // started, and its turn moved near the crop was driven in the model at the speed then. Taken as built,
        // it could be started in the same cycle, before the next one planned it again for the speed now. Too
        // near the turn for that, the turn as planned at the turn line is taken.
        double asPlannedTop = Top(Turn(NewCreation(nearCrop: false), Field(), Crop(), speedKmh: 8).Path!);
        double movedStart = Turn(NewCreation(nearCrop: true), Field(), Crop(), speedKmh: 8).Path![0].Northing;
        var creation = NewCreation(nearCrop: true);
        var sm = new YouTurnStateMachine(creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
            NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);
        var field = Field();
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        double northing = movedStart - 18;
        YouTurnStateMachine.TickContext At(double kmh) => new(
            new Position { Easting = PassX, Northing = northing += 0.2, Heading = 0, Speed = kmh / 3.6 },
            Line, field, TurnLine(), UTurnSkipRows: 1, IsSkipWorkedMode: false,
            HeadlandCalculatedWidth: Headland, HeadlandDistance: Headland, WorkHeadlandLine: Crop(),
            PlanningBudget: TimeSpan.Zero);

        sm.Tick(At(8), guidance, turn);
        Assert.That(turn.TurnPath, Is.Null, "the scenario: the build goes on in the next cycles");
        int cycles = 1;
        while (turn.TurnPath == null && cycles < 60)
        {
            sm.Tick(At(14), guidance, turn);
            cycles++;
        }
        TestContext.Out.WriteLine($"built over {cycles} cycles, the tractor at {northing:F1}; the moved turn would start at {movedStart:F1}");
        Assert.That(turn.TurnPath, Is.Not.Null, "a turn");
        Assert.That(Top(turn.TurnPath!), Is.EqualTo(asPlannedTop).Within(0.05), "the turn as planned, at the turn line");
    }

    [Test]
    public void Built_a_try_at_a_time_it_is_the_same_turn()
    {
        var field = Field();
        var whole = Turn(NewCreation(nearCrop: true), field, Crop());
        var creation = NewCreation(nearCrop: true);
        var pos = new Position { Easting = PassX, Northing = 0, Heading = 0 };
        var guidance = new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 };
        var turn = new YouTurnWorkingState { IsTurnLeft = true };
        var build = creation.StartTurnBuild(pos, Line, 0, 0, field, TurnLine(), guidance, turn, 1, Headland, Headland, Crop());
        int stops = 0;
        while (!build.RunUntil(deadline: 0))
        {
            stops++;
            // Another build between two of its tries.
            Turn(creation, Field(), crop: null, skip: 0);
        }
        var stepped = build.Result!.Value;
        TestContext.Out.WriteLine($"{stops} stops");
        Assert.That(stops, Is.GreaterThan(0));
        Assert.That(stepped.NearCropGain, Is.EqualTo(whole.NearCropGain).Within(1e-9));
        Assert.That(stepped.Path!.Count, Is.EqualTo(whole.Path!.Count));
        for (int i = 0; i < whole.Path!.Count; i++)
        {
            Assert.That(stepped.Path[i].Easting, Is.EqualTo(whole.Path[i].Easting).Within(1e-9));
            Assert.That(stepped.Path[i].Northing, Is.EqualTo(whole.Path[i].Northing).Within(1e-9));
        }
    }

    private sealed class ListLogger : ILogger<YouTurnCreationService>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
