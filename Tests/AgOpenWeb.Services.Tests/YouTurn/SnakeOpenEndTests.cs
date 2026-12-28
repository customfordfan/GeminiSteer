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
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The snake order (skip worked passes) counts a pass worked when at least half of it is covered
/// on the job's map. A pass left short of the end ahead is still to do there: the turn goes onto
/// it. On Tapada da Casa 27R was 71 % covered with its last 100 m at the north-east end left, and
/// the turn from 29R at that end found no pass to go to. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class SnakeOpenEndTests
{
    private const double ToolWidth = 4.0;

    // Pass k is x = 4k + 2; the cultivated square -40..40 holds passes -10..9.
    private static double PassX(int k) => 4 * k + 2;

    private YouTurnStateMachine _sm = null!;
    private YouTurnPathingService _pathing = null!;
    private Boundary _boundary = null!;
    private Models.Track.Track _track = null!;
    private List<Vec3> _square = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.5;
        c.Vehicle.MaxSteerAngle = 35;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(ToolWidth * 100));
        c.Guidance.UTurnRadius = 4.0;
        c.Guidance.UTurnExtension = 16.0;
        c.Guidance.UTurnDistanceFromBoundary = 2.0;
        c.Guidance.UTurnStyle = 0;

        var offset = new PolygonOffsetService();
        _pathing = new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, c);
        _sm = new YouTurnStateMachine(
            new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, offset, c),
            _pathing, NullLogger<YouTurnStateMachine>.Instance, c);

        var outer = new List<Vec2> { new(-50, -50), new(50, -50), new(50, 50), new(-50, 50) };
        _boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        _track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _square = offset.CalculatePointHeadings(new List<Vec2> { new(-40, -40), new(40, -40), new(40, 40), new(-40, 40) });
    }

    /// <summary>Every pass covered but pass 4 where <paramref name="left"/> says (north, metres).</summary>
    private static Func<double, double, bool> AllCoveredBut(Func<double, bool> left) =>
        (e, n) => !(Math.Abs(e - PassX(4)) < ToolWidth / 2 && left(n));

    private YouTurnStateMachine.TickContext Ctx(double e, double n, double headingDeg, Func<double, double, bool> covered) => new(
        new Position { Easting = e, Northing = n, Heading = headingDeg, Speed = 2.78 },
        _track, _boundary, _square,
        UTurnSkipRows: 1, IsSkipWorkedMode: true,
        HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0,
        IsPointCovered: covered);

    private (YouTurnEffects Effects, YouTurnWorkingState Turn) DriveSouthOnPass6(Func<double, double, bool> covered)
    {
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 6, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        var effects = _sm.Tick(Ctx(PassX(6), -25, 180, covered), guidance, turn);
        return (effects, turn);
    }

    [Test]
    public void A_pass_worked_on_the_whole_but_left_short_of_this_end_gets_the_turn()
    {
        // Pass 4: covered from 10 m south of the middle to the north edge (62 %), its south 30 m left.
        var covered = AllCoveredBut(n => n < -10);
        Assert.That(_pathing.IsPassWorked(_track, 4, 0, _boundary, _square, covered), Is.True,
            "the scenario: pass 4 counts as worked on the whole");

        var (effects, turn) = DriveSouthOnPass6(covered);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{effects.StatusMessage}\"");
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(4));
            Assert.That(effects.TurnCreationFailedSound, Is.False);
        });
    }

    [Test]
    public void Sections_off_a_little_early_at_the_headland_leave_the_pass_worked()
    {
        // Pass 4 covered but its last 2 m at the south edge.
        var covered = AllCoveredBut(n => n < -38);

        var (effects, turn) = DriveSouthOnPass6(covered);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(effects.StatusMessage, Is.EqualTo("Field complete — all tracks worked"));
        });
    }

    [Test]
    public void A_pass_left_short_of_the_other_end_is_not_turned_onto_at_this_one()
    {
        // Pass 4's north 30 m left: still worked at the south end, where the tractor turns.
        var covered = AllCoveredBut(n => n > 10);

        var (effects, turn) = DriveSouthOnPass6(covered);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(effects.StatusMessage, Is.EqualTo("Field complete — all tracks worked"));
        });
    }

    [Test]
    public void With_the_turn_line_the_open_end_is_measured_from_the_headland_line()
    {
        // Official #816: the U-turn gets the turn line (here 2 m in from the fence, ±48) and the
        // headland (±30, 20 m wide) is left to the sections, so every pass is uncovered for the
        // 18 m between them. Measured from the turn line, the 20 m next to the end were that band,
        // and every worked pass looked open at this end; measured from the headland line they are
        // the crop. The pipeline gives the headland as PassEndLine.
        var offset = new PolygonOffsetService();
        var turnLine = offset.CalculatePointHeadings(new List<Vec2> { new(-48, -48), new(48, -48), new(48, 48), new(-48, 48) });
        var headland = offset.CalculatePointHeadings(new List<Vec2> { new(-30, -30), new(30, -30), new(30, 30), new(-30, 30) });
        Func<double, double, bool> cropWorked = (e, n) => Math.Abs(n) < 30;
        var position = new Position { Easting = PassX(6), Northing = -25, Heading = 180, Speed = 2.78 };
        Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, _boundary, turnLine, position,
            headingSameWay: false, headlandAhead: 23, cropWorked), Is.True, "the scenario: from the turn line pass 4 looks open");

        var ctx = new YouTurnStateMachine.TickContext(position, _track, _boundary, turnLine,
            UTurnSkipRows: 1, IsSkipWorkedMode: true, HeadlandCalculatedWidth: 20.0, HeadlandDistance: 20.0,
            IsPointCovered: cropWorked, WorkHeadlandLine: headland, PassEndLine: headland);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 6, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        var effects = _sm.Tick(ctx, guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, $"no turn onto a worked pass (to {turn.ReturnPassTargetPath})");
            Assert.That(effects.StatusMessage, Is.EqualTo("Field complete — all tracks worked"));
        });
    }

    [Test]
    public void A_pass_left_to_do_beyond_where_the_turn_lands_on_it_is_worked_at_this_end()
    {
        // The fence reaches 20 m further south west of x = 22 (a corner of the field), so pass 4's
        // own end is 20 m past the turn line ahead of the tractor on pass 6. Pass 4 is covered down
        // to n = -52 and left below that, at its end. A turn here lands on pass 4 abreast of the
        // turn line at -48 and drives north over the covered part: the end stays as it was, and the
        // whole pass would be driven again for nothing (a tester's field, simulator: 2R driven twice).
        var fence = new List<Vec2> { new(-50, -70), new(22, -70), new(22, -50), new(50, -50), new(50, 50), new(-50, 50) };
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = fence.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
            },
        };
        // The turn line: the fence 2 m in.
        var turnLine = new PolygonOffsetService().CalculatePointHeadings(new List<Vec2>
            { new(-48, -68), new(20, -68), new(20, -48), new(48, -48), new(48, 48), new(-48, 48) });
        var covered = AllCoveredBut(n => n < -52);
        var position = new Position { Easting = PassX(6), Northing = -20, Heading = 180, Speed = 2.78 };
        Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, boundary, turnLine, position,
            headingSameWay: false, headlandAhead: 28, covered), Is.True, "the scenario: pass 4 is left to do at its south end");

        var ctx = new YouTurnStateMachine.TickContext(position, _track, boundary, turnLine,
            UTurnSkipRows: 1, IsSkipWorkedMode: true, HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0,
            IsPointCovered: covered);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 6, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        _sm.Tick(ctx, guidance, turn);
        var effects = _sm.Tick(ctx, guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, $"no turn onto pass {turn.ReturnPassTargetPath}");
            Assert.That(effects.StatusMessage, Is.EqualTo("Field complete — all tracks worked"));
        });
    }

    [Test]
    public void A_turn_that_lands_on_the_part_left_to_do_reaches_it()
    {
        var turnPath = Enumerable.Range(0, 30).Select(i => new Vec3(PassX(4), -38 + i, 0)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(_pathing.TurnReachesUnworkedGround(turnPath, _boundary, _square, AllCoveredBut(n => n < -10)),
                Is.True, "left below -10: the turn's last 20 m are on it");
            Assert.That(_pathing.TurnReachesUnworkedGround(turnPath, _boundary, _square, AllCoveredBut(n => n < -40)),
                Is.False, "left below the field's edge here: nothing of it is reached");
            Assert.That(_pathing.TurnReachesUnworkedGround(turnPath, _boundary, _square, null), Is.True, "no map");
        });
    }

    [Test]
    public void A_curve_with_long_bare_stretches_is_judged_at_its_end_not_at_its_points()
    {
        // A curve of three points 100 m apart (drawn with a few taps), straight up the field. Its
        // pass has a point at the middle of the field and one outside each end: the stretch at the
        // south end was sampled at the middle point alone, so a pass left at the south was not
        // open there, and one left only at the middle was.
        var curve = Models.Track.Track.FromCurve("Drawn",
            new List<Vec3> { new(0, -100, 0), new(0, 0, 0), new(0, 100, 0) }, isClosed: false);
        var position = new Position { Easting = PassX(6), Northing = -25, Heading = 180 };

        Assert.Multiple(() =>
        {
            Assert.That(_pathing.IsPassOpenAtThisEnd(curve, 0, 4, 0, _boundary, _square, position,
                headingSameWay: false, headlandAhead: 15, AllCoveredBut(n => n < -10)), Is.True, "left at the south end");
            Assert.That(_pathing.IsPassOpenAtThisEnd(curve, 0, 4, 0, _boundary, _square, position,
                headingSameWay: false, headlandAhead: 15, AllCoveredBut(n => Math.Abs(n) < 5)), Is.False, "left only at the middle");
        });
    }

    [Test]
    public void The_stretch_at_this_end_is_measured_from_where_the_pass_leaves_the_field()
    {
        var position = new Position { Easting = PassX(6), Northing = -25, Heading = 180 };
        var leftSouth = AllCoveredBut(n => n < -10);
        var leftNorth = AllCoveredBut(n => n > 10);

        Assert.Multiple(() =>
        {
            Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, _boundary, _square, position,
                headingSameWay: false, headlandAhead: 15, leftSouth), Is.True, "south end, left there");
            Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, _boundary, _square, position,
                headingSameWay: false, headlandAhead: 15, leftNorth), Is.False, "south end, left at the north");
            // Heading north, the end ahead is the north one.
            var north = new Position { Easting = PassX(6), Northing = 25, Heading = 0 };
            Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, _boundary, _square, north,
                headingSameWay: true, headlandAhead: 15, leftNorth), Is.True, "north end, left there");
            // The point abreast of the end is inside (the headland is still 40 m ahead): the edge is found.
            Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, _boundary, _square, north,
                headingSameWay: true, headlandAhead: 0, leftNorth), Is.True, "found forward from inside");
            Assert.That(_pathing.IsPassOpenAtThisEnd(_track, 0, 4, 0, _boundary, _square, position,
                headingSameWay: false, headlandAhead: 15, null), Is.False, "no map");
        });
    }

    // Official #815 (the job harness on Baetas): a bay cuts the passes, and a section on anywhere on
    // a pass marked it worked (Track.WorkedPaths), so once its short piece was done its main piece
    // was never turned onto. With the map the snake asks the map, and at each end the piece of the
    // pass a turn there lands on.

    /// <summary>
    /// The cultivated area with a bay in from the east fence between n = -18 and -10, to x = 12: the
    /// passes from 3 (x = 14) east are cut into a 22 m piece in the south and a 50 m piece north of it.
    /// </summary>
    private static List<Vec3> AreaWithABay() => new PolygonOffsetService().CalculatePointHeadings(new List<Vec2>
        { new(-40, -40), new(40, -40), new(40, -18), new(12, -18), new(12, -10), new(40, -10), new(40, 40), new(-40, 40) });

    private (YouTurnEffects Effects, YouTurnWorkingState Turn) OnPass6(List<Vec3> area, Func<double, double, bool> covered,
        bool north, double northing)
    {
        var ctx = new YouTurnStateMachine.TickContext(
            new Position { Easting = PassX(6), Northing = northing, Heading = north ? 0 : 180, Speed = 2.78 },
            _track, _boundary, area,
            UTurnSkipRows: 1, IsSkipWorkedMode: true,
            HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0,
            IsPointCovered: covered);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 6, IsHeadingSameWay = north };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        var effects = _sm.Tick(ctx, guidance, turn);
        return (effects, turn);
    }

    [Test]
    public void A_pass_cut_by_a_bay_with_only_its_short_piece_done_gets_the_turn_at_the_other_end()
    {
        var area = AreaWithABay();
        var covered = AllCoveredBut(n => n > -18); // pass 4: only its short piece south of the bay
        for (int k = -10; k <= 9; k++) _track.MarkPathWorked(k); // sections were on on every pass
        Assert.That(_pathing.IsPassWorked(_track, 4, 0, _boundary, area, covered), Is.False,
            "the scenario: 22 m of pass 4's 72 m in the field are covered");

        var (effects, turn) = OnPass6(area, covered, north: true, northing: 25);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{effects.StatusMessage}\"");
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(4), "onto pass 4's main piece, at its north end");
        });
    }

    [Test]
    public void A_pass_cut_by_a_bay_is_not_turned_onto_where_its_piece_is_done()
    {
        // The same field at the south end: a turn onto pass 4 there drives its 22 m piece again and
        // stops at the bay. Its main piece is turned onto from the north.
        var area = AreaWithABay();
        var covered = AllCoveredBut(n => n > -18);
        var position = new Position { Easting = PassX(6), Northing = -25, Heading = 180 };
        Assert.That(_pathing.IsPieceDoneAtThisEnd(_track, 0, 4, 0, _boundary, area, position,
            headingSameWay: false, headlandAhead: 15, covered), Is.True, "the scenario: the piece at the south end is done");

        var (effects, turn) = OnPass6(area, covered, north: false, northing: -25);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, $"no turn onto pass {turn.ReturnPassTargetPath}");
            // Not "Field complete": pass 4's main piece north of the bay is still to do.
            Assert.That(effects.StatusMessage, Is.EqualTo("1 pass still to do, but no room on the next pass at this end"));
        });
    }

    [Test]
    public void A_pass_with_no_bay_done_only_at_this_end_still_gets_the_turn_here()
    {
        // No bay: pass 4 is one piece, done only in its south 20 m (sections on there, so marked
        // worked). A turn onto it at the south end drives on over the rest.
        var covered = AllCoveredBut(n => n > -20);
        for (int k = -10; k <= 9; k++) _track.MarkPathWorked(k);
        var position = new Position { Easting = PassX(6), Northing = -25, Heading = 180 };
        Assert.That(_pathing.IsPieceDoneAtThisEnd(_track, 0, 4, 0, _boundary, _square, position,
            headingSameWay: false, headlandAhead: 15, covered), Is.False, "the piece at this end is the whole pass, 25 % done");

        var (effects, turn) = DriveSouthOnPass6(covered);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{effects.StatusMessage}\"");
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(4));
        });
    }

    [Test]
    public void With_no_map_the_mark_says_which_passes_are_worked()
    {
        _track.MarkPathWorked(4);
        Assert.Multiple(() =>
        {
            Assert.That(_pathing.IsPassWorked(_track, 4, 0, _boundary, _square, null), Is.True);
            Assert.That(_pathing.IsPassWorked(_track, 5, 0, _boundary, _square, null), Is.False);
            Assert.That(_pathing.IsPassWorked(_track, 4, 0, _boundary, _square, (e, n) => false), Is.False,
                "with a map, the map: nothing is covered");
        });
    }

    // The snake's area (fork only): with the operator's headland on and the sections off in it, the
    // band between the turn line and the headland line is not painted until the headland is worked.
    // A pass lying in it stayed "to do" for ever, and next in the order it hid the passes still to do
    // beyond it.

    /// <summary>The fence ±50, the turn line ±48, the headland line ±40: passes 10 and 11 (x 42, 46) and
    /// -11, -12 lie in the band only. Every pass of the crop covered but <paramref name="left"/>.</summary>
    private YouTurnStateMachine.TickContext BandField(int? left, bool bandPainted, double northing = -25)
    {
        ConfigurationStore.Instance.Tool.IsHeadlandSectionControl = true;
        var offset = new PolygonOffsetService();
        var turnLine = offset.CalculatePointHeadings(new List<Vec2> { new(-48, -48), new(48, -48), new(48, 48), new(-48, 48) });
        var headland = offset.CalculatePointHeadings(new List<Vec2> { new(-40, -40), new(40, -40), new(40, 40), new(-40, 40) });
        double edge = bandPainted ? 48 : 40;
        Func<double, double, bool> covered = (e, n) => Math.Abs(e) < edge && Math.Abs(n) < edge
            && !(left is int k && Math.Abs(e - PassX(k)) < ToolWidth / 2);
        return new YouTurnStateMachine.TickContext(
            new Position { Easting = PassX(8), Northing = northing, Heading = 180, Speed = 2.78 },
            _track, _boundary, turnLine,
            UTurnSkipRows: 1, IsSkipWorkedMode: true, HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0,
            IsPointCovered: covered, WorkHeadlandLine: headland, PassEndLine: headland);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_pass_in_the_headland_band_does_not_hide_a_pass_still_to_do(bool bandPainted)
    {
        // On pass 8 heading south: the order goes on to 10 (the band), 11, 9, 7, ... and pass -5,
        // 13 passes over, is the only pass of the crop left. Before, with the band unpainted, 10 was
        // the next pass "to do", no turn could land on it, and "End of field reached" was said.
        var ctx = BandField(left: -5, bandPainted);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 8, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };

        var effects = _sm.Tick(ctx, guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Not.Null, $"a turn, not \"{effects.StatusMessage}\"");
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(-5));
            Assert.That(turn.SnakeSequence, Does.Not.Contain(10).And.Not.Contain(-12), "the order is the crop's passes");
        });
    }

    [Test]
    public void With_only_the_headland_band_left_the_field_is_complete()
    {
        var ctx = BandField(left: null, bandPainted: false);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 8, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };

        var effects = _sm.Tick(ctx, guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(effects.StatusMessage, Is.EqualTo("Field complete — all tracks worked"),
                "the headland is worked by its own laps");
        });
    }

    // The end with no pass to turn onto asks again on every GPS cycle, and its line was written on
    // every cycle: on the mini PC's simulator at 10x (Couto da Ribeira, 1 Dec 2026) 1,289 of a bug
    // report's 2000 lines said "no pass to turn onto at this end", and in the next report 1,992 said
    // "field done", so each reached back 20 to 48 s. Written once for each end now. Fork only.

    /// <summary>The planner as in <see cref="SetUp"/>, writing its log into <paramref name="lines"/>.</summary>
    private void LogInto(List<string> lines)
    {
        var c = ConfigurationStore.Instance;
        _pathing = new YouTurnPathingService(new CapturedLogger<YouTurnPathingService>(lines), c);
        _sm = new YouTurnStateMachine(
            new YouTurnCreationService(new CapturedLogger<YouTurnCreationService>(lines), new PolygonOffsetService(), c),
            _pathing, new CapturedLogger<YouTurnStateMachine>(lines), c);
    }

    [Test]
    public void With_no_pass_to_turn_onto_at_this_end_the_log_says_so_once_not_on_every_cycle()
    {
        var lines = new List<string>();
        LogInto(lines);
        var area = AreaWithABay();
        var covered = AllCoveredBut(n => n > -18);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 6, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };

        var said = new List<string?>();
        for (int i = 0; i < 30; i++)
        {
            var ctx = new YouTurnStateMachine.TickContext(
                new Position { Easting = PassX(6), Northing = -25 - 0.1 * i, Heading = 180, Speed = 2.78 },
                _track, _boundary, area,
                UTurnSkipRows: 1, IsSkipWorkedMode: true,
                HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0,
                IsPointCovered: covered);
            said.Add(_sm.Tick(ctx, guidance, turn).StatusMessage);
        }

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "the scenario: no turn at this end");
            Assert.That(said, Is.All.EqualTo("1 pass still to do, but no room on the next pass at this end"),
                "the operator's message is the same on every cycle");
            Assert.That(lines.Count(l => l.Contains("no pass to turn onto at this end", StringComparison.Ordinal)), Is.EqualTo(1),
                string.Join(" | ", lines.Take(10)));
        });
    }

    [Test]
    public void A_finished_field_says_so_in_the_log_once_for_each_end()
    {
        var lines = new List<string>();
        LogInto(lines);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 8, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };

        var south = BandField(left: null, bandPainted: false);
        string? said = null;
        for (int i = 0; i < 30; i++) said = _sm.Tick(south, guidance, turn).StatusMessage; // parked, AutoSteer on
        int southLines = lines.Count(l => l.Contains("Snake sequence complete", StringComparison.Ordinal));

        // Turned round on the same pass: the other end, said once more.
        guidance.IsHeadingSameWay = true;
        var north = south with { CurrentPosition = new Position { Easting = PassX(8), Northing = 25, Heading = 0, Speed = 2.78 } };
        for (int i = 0; i < 30; i++) _sm.Tick(north, guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(said, Is.EqualTo("Field complete — all tracks worked"), "the scenario");
            Assert.That(southLines, Is.EqualTo(1), "30 cycles at one end: one line");
            Assert.That(lines.Count(l => l.Contains("Snake sequence complete", StringComparison.Ordinal)), Is.EqualTo(2),
                "the other end: one line more");
        });
    }

    // Only the last end was kept, so two ends asked in turn wrote the line at every change (Sourcery on
    // fork #432): the last few are kept.
    [Test]
    public void Two_ends_asked_in_turn_are_each_said_once()
    {
        var lines = new List<string>();
        LogInto(lines);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 8, IsHeadingSameWay = false };
        var turn = new YouTurnWorkingState { IsEnabled = true };
        var south = BandField(left: null, bandPainted: false);
        var north = south with { CurrentPosition = new Position { Easting = PassX(8), Northing = 25, Heading = 0, Speed = 2.78 } };

        string? said = null;
        for (int i = 0; i < 30; i++)
        {
            guidance.IsHeadingSameWay = i % 2 == 1;
            said = _sm.Tick(guidance.IsHeadingSameWay ? north : south, guidance, turn).StatusMessage;
        }

        Assert.Multiple(() =>
        {
            Assert.That(said, Is.EqualTo("Field complete — all tracks worked"), "the scenario");
            Assert.That(lines.Count(l => l.Contains("Snake sequence complete", StringComparison.Ordinal)), Is.EqualTo(2),
                "each end once, however often they are asked in turn");
        });
    }

    [Test]
    public void A_manual_u_turn_steps_over_the_passes_the_map_says_are_worked()
    {
        // Pass 2 has a 10 m piece painted, so a section was on on it (marked worked), and the map says
        // it is still to do. A manual turn to the right from pass 0 with "Ignore worked tracks" went to
        // pass 3, stepping over it; the automatic turns go by the map.
        _track.MarkPathWorked(2);
        Func<double, double, bool> covered = (e, n) => Math.Abs(e - PassX(2)) < ToolWidth / 2 && n > 30;
        var ctx = new YouTurnStateMachine.TickContext(
            new Position { Easting = PassX(0), Northing = 0, Heading = 0, Speed = 2.78 },
            _track, _boundary, _square, UTurnSkipRows: 1, IsSkipWorkedMode: true,
            HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0, IsPointCovered: covered);
        var guidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true };
        var turn = new YouTurnWorkingState { IsEnabled = true };

        _sm.TriggerManual(turnLeft: false, isAutoSteerEngaged: true, in ctx, guidance, turn);

        Assert.That(turn.PlannedNextPath, Is.EqualTo(2), "the map says pass 2 is still to do");
    }
}
