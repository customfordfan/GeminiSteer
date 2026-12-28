// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tool;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// A reversible plough and a centre-pivot mower conditioner paint the side where they really work (fork only; a
/// tester, 6 Dec 2026: "the ploughs do not paint the area really worked"). The side is that of the ground still to
/// work, followed from the pass label and the way the passes change (as the map's picture follows it), and their
/// sections move that way: the coverage, the sections' on and off and the tool's corners go with them.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class ImplementWorkSideTests
{
    private ConfigurationStore _config = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        _config = ConfigurationStore.Instance;
        _config.Vehicle.Type = VehicleType.Tractor;
        _config.Vehicle.TrackWidth = 1.9;
        _config.Vehicle.ThreePointHitchLength = 1.2;
        _config.Vehicle.HitchLength = 1.2;
        _config.Tool.TrailingHitchLength = 3.5;
        _config.Tool.Offset = 0;
    }

    private void Tool(string type, ToolPicture picture, int sections, int widthCm)
    {
        _config.Tool.SetToolType(type);
        _config.Tool.Picture = picture;
        _config.NumSections = sections;
        for (int i = 0; i < sections; i++) _config.Tool.SetSectionWidth(i, widthCm);
    }

    // ── The side ────────────────────────────────────────────────────────────────────────────────

    // One cycle on pass `pass`, driven the way `sameWay` says, at (e, n), on the line.
    private static bool Drive(ImplementWorkSide side, int pass, bool sameWay, double e, double n,
        bool turnLeft = false, bool inUTurn = false, double xte = 0, string track = "AB")
        => side.Update(track, 0, 0, true, pass, sameWay, xte, e, n, inUTurn, turnLeft, 3.0);

    [Test]
    public void Before_any_pass_change_the_next_U_turns_side_says_where_the_work_is()
    {
        var side = new ImplementWorkSide();
        Assert.Multiple(() =>
        {
            // Going A to B with the turn to the right: the ground still to work is on the right.
            Assert.That(Drive(side, 0, true, 0, 0, turnLeft: false), Is.False);
            Assert.That(Drive(side, 0, true, 0, 1, turnLeft: true), Is.True);
            // Going B to A with the turn to the left: on the left.
            Assert.That(Drive(side, 0, false, 0, 2, turnLeft: true), Is.True);
        });
    }

    [Test]
    public void Once_the_passes_change_the_way_the_work_goes_across_the_field_says_it()
    {
        var side = new ImplementWorkSide();
        for (int i = 0; i <= 12; i++) Drive(side, 0, true, 0, i);       // pass 1R counted, A to B
        // The U-turn lands on 2R (to the right of A to B), driven B to A: the work goes right of A to B, which is on
        // the tractor's left going B to A, as soon as the turn is driven.
        Assert.That(Drive(side, 1, false, 3, 12, turnLeft: false, inUTurn: true), Is.True, "in the U-turn");
        for (int i = 11; i >= 0; i--) Assert.That(Drive(side, 1, false, 3, i, turnLeft: true), Is.True);
        // The next U-turn lands on 3R, driven A to B: the work on the right, whatever the arrow says.
        Assert.That(Drive(side, 2, true, 6, 0, turnLeft: true, inUTurn: true), Is.False);
    }

    [Test]
    public void A_pass_crossed_in_a_turn_by_hand_does_not_count()
    {
        var side = new ImplementWorkSide();
        for (int i = 0; i <= 12; i++) Drive(side, 3, true, 9, i);       // pass 4R counted
        // Looping by hand over 3R for 6 m, then back on 4R: no pass change, the arrow still says where the work is.
        for (int i = 0; i < 6; i++) Drive(side, 2, true, 6, 12 + i, turnLeft: false);
        Assert.That(Drive(side, 3, true, 9, 20, turnLeft: false), Is.False);
        // Off the line by more than a quarter of the tool's width, 20 m on 5R: no pass change either.
        for (int i = 0; i < 20; i++) Drive(side, 4, true, 12, 20 + i, turnLeft: false, xte: 1.2);
        Assert.That(Drive(side, 3, true, 9, 41, turnLeft: false), Is.False);
    }

    [Test]
    public void Another_track_starts_again()
    {
        var side = new ImplementWorkSide();
        for (int i = 0; i <= 12; i++) Drive(side, 0, true, 0, i);
        for (int i = 0; i <= 12; i++) Drive(side, 1, false, 3, 12 - i);   // the work goes right of A to B
        Assert.That(Drive(side, 1, false, 3, 0, turnLeft: false), Is.True);
        // Another line: from its U-turn arrow again (right, going B to A: the work on the right).
        Assert.That(Drive(side, 1, false, 3, 0, turnLeft: false, track: "Other"), Is.False);
    }

    // Sourcery on fork #580: only the way between two fixes on the pass's line counts, each a fix the app takes with the
    // tractor moving, and another field starts again.

    [Test]
    public void The_way_from_a_fix_off_the_line_does_not_count()
    {
        var side = new ImplementWorkSide();
        for (int i = 0; i <= 12; i++) Drive(side, 0, true, 0, i);       // pass 1R counted, A to B
        // 2R, driven B to A with the arrow to the right: off its line first, then on it 5 m on and 3 m at a time.
        Drive(side, 1, false, 3, 20, xte: 1.2);
        Drive(side, 1, false, 3, 25);
        Drive(side, 1, false, 3, 28);
        Assert.That(Drive(side, 1, false, 3, 31), Is.False, "6 m on the line: 2R not counted yet (11 m with the way to it)");
        Drive(side, 1, false, 3, 34);
        Assert.That(Drive(side, 1, false, 3, 37), Is.True, "12 m on the line: 2R counted, the work right of A to B");
    }

    [Test]
    public void A_receivers_noise_or_a_fix_turned_down_does_not_count()
    {
        var side = new ImplementWorkSide();
        for (int i = 0; i <= 12; i++) Drive(side, 0, true, 0, i);
        // On 2R standing, the place wandering 0.4 m at each fix: 24 m of noise in all.
        for (int i = 0; i < 60; i++)
            side.Update("AB", 0, 0, true, 1, false, 0, 3, i % 2 * 0.4, false, false, 3.0, travelCounts: false);
        Assert.That(Drive(side, 1, false, 3, 0), Is.False, "standing: 2R not counted");
        for (int i = 1; i <= 12; i++) Drive(side, 1, false, 3, i);
        Assert.That(Drive(side, 1, false, 3, 13), Is.True, "driven 12 m: counted");
    }

    [Test]
    public void The_way_to_or_from_a_fix_turned_down_does_not_count()
    {
        var side = new ImplementWorkSide();
        for (int i = 0; i <= 12; i++) Drive(side, 0, true, 0, i);
        Drive(side, 1, false, 3, 20);
        Drive(side, 1, false, 3, 23);
        Drive(side, 1, false, 3, 26);                                     // 6 m on 2R
        side.Update("AB", 0, 0, true, 1, false, 0, 3, 31, false, false, 3.0, travelCounts: false); // 5 m out, turned down
        Drive(side, 1, false, 3, 29);
        Assert.That(Drive(side, 1, false, 3, 32), Is.False, "9 m on 2R: not counted (the 5 m to the fix turned down left out)");
        Assert.That(Drive(side, 1, false, 3, 35), Is.True, "12 m: counted");
    }

    [Test]
    public void Another_field_starts_again_with_the_same_line()
    {
        var side = new ImplementWorkSide();
        object fieldA = new(), fieldB = new();
        bool Go(object field, int pass, bool sameWay, double e, double n) =>
            side.Update("AB", 0, 0, true, pass, sameWay, 0, e, n, false, false, 3.0, field: field);
        for (int i = 0; i <= 12; i++) Go(fieldA, 0, true, 0, i);
        for (int i = 0; i <= 12; i++) Go(fieldA, 1, false, 3, 12 - i);
        Assert.That(Go(fieldA, 1, false, 3, 0), Is.True, "the work right of A to B");
        // A copy of the field, its line the same name and place: from the U-turn arrow again.
        Assert.That(Go(fieldB, 1, false, 3, 0), Is.False);
    }

    // ── How far the sections move ───────────────────────────────────────────────────────────────

    [Test]
    public void A_plough_works_half_its_width_less_its_front_body_from_the_tractors_middle_towards_the_ground_to_plough()
    {
        // 7 bodies of 40 cm, 1.9 m track: the front body's land side 30 cm inside the tyre, 0.65 m from the middle.
        Tool("rear", ToolPicture.ReversiblePlough, 7, 40);
        Assert.Multiple(() =>
        {
            Assert.That(ImplementWorkSide.Shift(_config, workLeft: false), Is.EqualTo(1.4 - 0.65).Within(1e-9));
            Assert.That(ImplementWorkSide.Shift(_config, workLeft: true), Is.EqualTo(-(1.4 - 0.65)).Within(1e-9));
        });
        Tool("rear", ToolPicture.DiscPlough, 4, 30);
        Assert.That(ImplementWorkSide.Shift(_config, workLeft: false), Is.EqualTo(0.6 - 0.65).Within(1e-9),
            "a narrow plough works a little towards the land ploughed before");
        Tool("trailing", ToolPicture.SemiMountedPlough, 10, 40);
        Assert.That(ImplementWorkSide.Shift(_config, workLeft: true), Is.EqualTo(-(2.0 - 0.65)).Within(1e-9));
    }

    [Test]
    public void A_mower_conditioner_swings_as_far_as_its_strip_still_covers_its_pass_line()
    {
        Tool("trailing", ToolPicture.MowerConditioner, 1, 320);
        // tan 25° x 3.5 m = 1.63 m, held to 1.6 - 0.3 = 1.3 m.
        Assert.That(ImplementWorkSide.Shift(_config, workLeft: true), Is.EqualTo(-1.3).Within(1e-9));
        _config.Tool.TrailingHitchLength = 2.0;
        Assert.That(ImplementWorkSide.Shift(_config, workLeft: false),
            Is.EqualTo(System.Math.Tan(25 * System.Math.PI / 180) * 2.0).Within(1e-9));
    }

    [Test]
    public void Nothing_moves_for_another_implement_a_picture_not_drawn_or_the_map_drawings_off()
    {
        Tool("rear", ToolPicture.QuickDiscHarrow, 3, 100);
        Assert.That(ImplementWorkSide.Shift(_config, true), Is.Zero, "another implement");
        Tool("trailing", ToolPicture.ReversiblePlough, 4, 40);
        Assert.That(ImplementWorkSide.Shift(_config, true), Is.Zero, "a mounted plough's picture on a trailing tool");
        Tool("rear", ToolPicture.ReversiblePlough, 4, 40);
        _config.Vehicle.Type = VehicleType.Harvester;
        Assert.That(ImplementWorkSide.Shift(_config, true), Is.Zero, "on a combine");
        _config.Vehicle.Type = VehicleType.FourWD;
        Assert.That(ImplementWorkSide.Shift(_config, true), Is.Not.Zero, "on an articulated tractor");
        _config.ForkExtras.Off = ForkExtra.MapDrawings;
        Assert.That(ImplementWorkSide.Shift(_config, true), Is.Zero, "Fork Extras › Map drawings off: as official");
    }

    [Test]
    public void The_tool_offset_is_taken_out_so_the_sections_are_where_the_picture_draws_it()
    {
        // Sourcery on fork #580: the picture draws the plough from the tractor's tyre and the mower swung on its
        // drawbar, whatever the offset; the sections had the offset on top.
        Tool("rear", ToolPicture.ReversiblePlough, 7, 40);
        _config.Tool.Offset = 0.5;
        Assert.Multiple(() =>
        {
            Assert.That(ImplementWorkSide.Shift(_config, workLeft: false), Is.EqualTo(1.4 - 0.65 - 0.5).Within(1e-9));
            Assert.That(ImplementWorkSide.Shift(_config, workLeft: true), Is.EqualTo(-(1.4 - 0.65) - 0.5).Within(1e-9));
        });
        Tool("rear", ToolPicture.QuickDiscHarrow, 3, 100);
        Assert.That(ImplementWorkSide.Shift(_config, true), Is.Zero, "another implement keeps its offset");
    }

    [Test]
    public void The_sections_paint_where_the_plough_works()
    {
        Tool("rear", ToolPicture.ReversiblePlough, 7, 40);
        var toolPosition = new ToolPositionService(_config);
        var sections = new SectionControlService(toolPosition, new CoverageMapService(_config), _config);
        sections.RecalculateSectionPositions();
        toolPosition.Update(new Vec3(0, 0, 0), 0);                         // facing north at the origin
        sections.WorkSideShift = ImplementWorkSide.Shift(_config, workLeft: false);
        var (left, _) = sections.GetSectionWorldPosition(0, toolPosition.ToolPosition, toolPosition.ToolHeading);
        var (_, right) = sections.GetSectionWorldPosition(6, toolPosition.ToolPosition, toolPosition.ToolHeading);
        Assert.Multiple(() =>
        {
            // From the front body's land side, 0.65 m left of the middle (the tyre in the furrow on the left), 2.8 m
            // to the right, the ground still to plough.
            Assert.That(left.Easting, Is.EqualTo(-0.65).Within(1e-9));
            Assert.That(right.Easting, Is.EqualTo(2.15).Within(1e-9));
        });
        sections.WorkSideShift = double.NaN;
        Assert.That(sections.WorkSideShift, Is.Zero, "no number moves nothing");
    }
}
