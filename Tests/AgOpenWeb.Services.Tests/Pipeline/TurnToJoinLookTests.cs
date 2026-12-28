// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Pipeline;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The fence and hard obstacle guards stop their look at a planned turn's start only while the tractor can
/// still join that turn (<see cref="GpsPipelineService.LookToTurnToJoin(double, List{Vec3}, double, double, double)"/>):
/// going the turn's way, the start ahead of it, and the tractor on the turn's way in (the line through its start
/// the way it sets off). With the search planner a turn driven wide was handed back far off the next pass or facing
/// back, the next turn's start was behind the tractor or beside it, and the look stopped there and looked nowhere
/// (the beta robot, 13 Dec 2026). Sourcery on fork #681: a start behind the tractor or beside its way, a tractor and
/// a start on two sides of a line, (its third review) every way a line kept from the last cycle could be out of
/// date, which the turn's own way in does away with, and (its fourth) a tractor past the start along the way in or
/// crossing it at a large angle, and a point that is no number on the way the turn sets off, and (its fifth) a
/// tractor going away from the turn's way in, and a turn starting under the guards' least look ahead. Fork only.
/// </summary>
[TestFixture]
public class TurnToJoinLookTests
{
    private const double Look = 7;

    // A turn whose first piece runs north from (e, n), then turns away east. The tractor is at (0, 0) heading north
    // unless a test says otherwise.
    private static List<Vec3> TurnFrom(double e, double n) =>
        new() { new Vec3(e, n, 0), new Vec3(e, n + 2, 0), new Vec3(e + 2, n + 4, 0) };

    private static double LookFor(List<Vec3>? turn, double e = 0, double n = 0, double heading = 0)
        => GpsPipelineService.LookToTurnToJoin(Look, turn, e, n, heading);

    [Test]
    public void A_turn_starting_ahead_on_the_tractors_way_stops_the_look_at_its_start() =>
        Assert.That(LookFor(TurnFrom(0, 4)), Is.EqualTo(4).Within(1e-9));

    [Test]
    public void A_turn_starting_further_on_than_the_look_leaves_it_whole() =>
        Assert.That(LookFor(TurnFrom(0, 30)), Is.EqualTo(Look));

    [Test]
    public void A_turn_whose_start_the_tractor_has_passed_leaves_the_look_whole() =>
        Assert.That(LookFor(TurnFrom(0, -3)), Is.EqualTo(Look),
            "passed without being joined, the look stopped behind the tractor and covered nothing");

    [Test]
    public void A_turn_on_a_pass_beside_the_tractor_leaves_the_look_whole() =>
        Assert.That(LookFor(TurnFrom(6, 4)), Is.EqualTo(Look),
            "a turn handed back far off the next pass: its next turn starts on that pass, never reached by driving on");

    [TestCase(1.2)]
    [TestCase(-1.2)]
    public void A_tractor_a_little_beside_the_turns_way_in_still_joins_it(double e) =>
        Assert.That(LookFor(TurnFrom(0, 4), e), Is.EqualTo(4).Within(1e-9),
            "a turn is joined within 1.5 m of its path");

    [TestCase(1.6)]
    [TestCase(-1.6)]
    public void A_tractor_further_beside_the_turns_way_in_leaves_the_look_whole(double e) =>
        Assert.That(LookFor(TurnFrom(0, 4), e), Is.EqualTo(Look));

    [Test]
    public void A_start_beside_the_tractors_line_on_its_other_side_counts_from_the_tractor_not_the_line()
    {
        // The tractor 1.0 m left of a pass along easting 0, the turn's start 1.0 m right of it: each within 1.5 m of
        // the pass, 2 m from each other across it, so the tractor never comes onto the turn by driving on.
        Assert.That(LookFor(TurnFrom(1.0, 4), e: -1.0), Is.EqualTo(Look));
        Assert.That(LookFor(TurnFrom(0.9, 4), e: -0.5), Is.EqualTo(4).Within(1e-9));
    }

    [Test]
    public void A_tractor_going_the_other_way_leaves_the_look_whole() =>
        Assert.That(LookFor(TurnFrom(0, -4), heading: Math.PI), Is.EqualTo(Look),
            "going back down the pass, the tractor never joins the turn planned at the far end");

    [Test]
    public void The_way_along_is_judged_within_45_degrees()
    {
        // A turn setting off north from (0, 4), the tractor 1 m left of its way in and 1 m before the start, turned
        // 40° and 50° from north towards it: its look measured along its own heading. At 50° (80° too) the start is
        // still a little ahead and near the tractor's way, but the tractor's way crosses the turn's way in and runs
        // on past it.
        var turn = TurnFrom(0, 4);
        double a40 = 40 * Math.PI / 180;
        Assert.That(LookFor(turn, e: -1, n: 3, heading: a40), Is.EqualTo(Math.Sin(a40) + Math.Cos(a40)).Within(1e-9));
        Assert.That(LookFor(turn, e: -1, n: 3, heading: 50 * Math.PI / 180), Is.EqualTo(Look));
        Assert.That(LookFor(turn, e: -1, n: 3, heading: 80 * Math.PI / 180), Is.EqualTo(Look));
    }

    [Test]
    public void A_tractor_past_the_start_along_its_way_in_leaves_the_look_whole()
    {
        // 0.5 m past the start along the turn's way in and 1.4 m beside it, turned 44° towards it: the start is 0.6 m
        // ahead along the tractor's heading, but the tractor has gone by the turn's start.
        Assert.That(LookFor(TurnFrom(0, 4), e: -1.4, n: 4.5, heading: 44 * Math.PI / 180), Is.EqualTo(Look));
        // 0.5 m before it, the same: joined.
        Assert.That(LookFor(TurnFrom(0, 4), e: -1.4, n: 3.5, heading: 44 * Math.PI / 180),
            Is.EqualTo(1.4 * Math.Sin(44 * Math.PI / 180) + 0.5 * Math.Cos(44 * Math.PI / 180)).Within(1e-9));
    }

    [Test]
    public void A_tractor_going_away_from_the_turns_way_in_leaves_the_look_whole()
    {
        // 1 m right of the turn's way in, 4 m before its start, turned 30° further right: within 45° of the turn's way
        // and within 1.5 m of its way in now, but driving on it passes the start 2.9 m away, further than a turn is
        // joined.
        double a30 = 30 * Math.PI / 180;
        Assert.That(LookFor(TurnFrom(0, 4), e: 1, heading: a30), Is.EqualTo(Look));
        // Turned 30° towards the way in instead: the start is 1.1 m beside its way, and the look stops there.
        Assert.That(LookFor(TurnFrom(0, 4), e: 1, heading: -a30),
            Is.EqualTo(0.5 + 4 * Math.Cos(a30)).Within(1e-9));
    }

    [Test]
    public void A_turn_starting_under_the_guards_least_look_stops_the_look_at_that_least()
    {
        // Under HardFenceGuard.MinLookAhead the guards look at nothing: a turn 0.6 m ahead stopped the look there, and
        // the last metre before the turn's start was not looked at while the tractor went on at working speed.
        Assert.That(LookFor(TurnFrom(0, 0.6)), Is.EqualTo(HardFenceGuard.MinLookAhead).Within(1e-9));
        // At walking pace, the whole look under that least, the look is the whole look, as without a turn.
        Assert.That(GpsPipelineService.LookToTurnToJoin(0.8, TurnFrom(0, 0.6), 0, 0, 0), Is.EqualTo(0.8).Within(1e-9));
    }

    [Test]
    public void No_turn_or_one_with_no_way_leaves_the_look_whole()
    {
        Assert.That(LookFor(null), Is.EqualTo(Look));
        Assert.That(LookFor(new List<Vec3> { new(0, 4, 0) }), Is.EqualTo(Look));
        Assert.That(LookFor(new List<Vec3> { new(0, 4, 0), new(0, 4, 0), new(0.05, 4.05, 0) }), Is.EqualTo(Look),
            "every point within 0.1 m of the first: no way it sets off");
    }

    [Test]
    public void The_way_a_turn_sets_off_is_taken_past_points_at_one_place()
    {
        // The first points at the start or a few centimetres east of it: the way is north, to the first point on.
        var turn = new List<Vec3> { new(0, 4, 0), new(0, 4, 0), new(0.05, 4, 0), new(0, 6, 0), new(2, 8, 0) };
        Assert.That(LookFor(turn, e: 1.2), Is.EqualTo(4).Within(1e-9));
        Assert.That(LookFor(turn, e: -1.2), Is.EqualTo(4).Within(1e-9));
    }

    [Test]
    public void A_turn_that_bends_at_once_is_measured_along_its_pass()
    {
        // An arc of 4.3 m to the right from 4 m ahead, a point every 0.25 m: its first piece leaves the pass at under
        // 2°, so a tractor on the pass, or 1.3 m beside it either side, still joins it.
        const double r = 4.3;
        var turn = new List<Vec3>();
        for (int i = 0; i <= 20; i++)
        {
            double a = i * 0.25 / r;
            turn.Add(new Vec3(r - r * Math.Cos(a), 4 + r * Math.Sin(a), a));
        }
        Assert.That(LookFor(turn), Is.EqualTo(4).Within(1e-9));
        Assert.That(LookFor(turn, e: 1.3), Is.EqualTo(4).Within(1e-9));
        Assert.That(LookFor(turn, e: -1.3), Is.EqualTo(4).Within(1e-9));
    }

    [Test]
    public void A_place_a_heading_or_a_turn_point_that_is_no_number_leaves_the_look_whole()
    {
        Assert.That(LookFor(TurnFrom(0, 4), e: double.NaN), Is.EqualTo(Look));
        Assert.That(LookFor(TurnFrom(0, 4), heading: double.NaN), Is.EqualTo(Look));
        Assert.That(LookFor(new List<Vec3> { new(0, 4, 0), new(double.NaN, 6, 0) }), Is.EqualTo(Look));
        Assert.That(LookFor(new List<Vec3> { new(0, 4, 0), new(0, double.PositiveInfinity, 0) }), Is.EqualTo(Look));
        // A point that is no number on the way the turn sets off, before a good one: the turn is not trusted.
        Assert.That(LookFor(new List<Vec3> { new(0, 4, 0), new(double.NaN, 4.05, 0), new(0, 6, 0), new(2, 8, 0) }),
            Is.EqualTo(Look));
        Assert.That(LookFor(new List<Vec3> { new(0, 4, 0), new(double.PositiveInfinity, 4.05, 0), new(0, 6, 0) }),
            Is.EqualTo(Look));
    }
}
