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
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The snake's search for a turn (skip worked passes) builds a turn onto each pass it tries, inside the
/// GPS cycle. On a tester's tablet near obstacles and a hard fence one search built eight, each 0.1 to
/// 0.5 s, and the cycles of 1.0 to 1.24 s took AutoSteer off with "no GPS/guidance update for over 1 s"
/// (#169; Couto da Ribeira, the Puma, 23 Nov 2026). With a time for the search in the cycle
/// (<see cref="YouTurnStateMachine.TickContext.PlanningBudget"/>, given to live cycles) the search stops
/// before its next build once the time is up and goes on in the next cycle where it stopped, with the
/// same answer in the end. A build stops between two of its tries too (a front boom's turn at Couto da
/// Ribeira's 28R took 1.7 s, 1 Dec 2026; <see cref="TurnBuildStepsTests"/>), so a budget of zero makes the
/// search stop after every try: each cycle here goes on with one build or starts one. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class SnakeSearchOverCyclesTests
{
    private const double ToolWidth = 4.0;

    // Pass k is x = 4k + 2.
    private static double PassX(int k) => 4 * k + 2;

    private YouTurnStateMachine _sm = null!;
    private YouTurnCreationService _creation = null!;
    private Boundary _boundary = null!;
    private Models.Track.Track _track = null!;
    private List<Vec3> _turnLine = null!;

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
        // A 32 m loop and a hard fence 2 m past the turn line: a turn onto a pass 8 or 12 m over does
        // not clear the fence, even moved back towards the tractor; onto a pass 32 m over it is a plain U.
        c.Guidance.UTurnRadius = 16.0;
        c.Guidance.UTurnExtension = 16.0;
        c.Guidance.UTurnDistanceFromBoundary = 2.0;
        c.Guidance.UTurnStyle = 0;

        var offset = new PolygonOffsetService();
        _creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, offset, c);
        _sm = new YouTurnStateMachine(
            _creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, c),
            NullLogger<YouTurnStateMachine>.Instance, c);

        var outer = new List<Vec2> { new(-50, -50), new(50, -50), new(50, 50), new(-50, 50) };
        _boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = true,
            },
        };
        _track = Models.Track.Track.FromABLine("AB", new Vec3(0, -100, 0), new Vec3(0, 100, 0));
        _turnLine = offset.CalculatePointHeadings(new List<Vec2> { new(-48, -48), new(48, -48), new(48, 48), new(-48, 48) });
    }

    private YouTurnStateMachine.TickContext Ctx(double n, TimeSpan? budget, double headingDeg = 180) => new(
        new Position { Easting = PassX(0), Northing = n, Heading = headingDeg, Speed = 2.78 },
        _track, _boundary, _turnLine,
        UTurnSkipRows: 1, IsSkipWorkedMode: true,
        HeadlandCalculatedWidth: 10.0, HeadlandDistance: 10.0,
        PlanningBudget: budget);

    // On pass 0 heading south, passes 0, 2, 4 and 6 worked: the order's next pass is 8, far along the
    // headland, so the nearest passes still to do are tried first, 3 then -2, and neither takes a turn
    // here; the order's pass 8, 32 m over, does (SnakeOpenPassTests: three builds, one cycle).
    private (GuidanceWorkingState Guidance, YouTurnWorkingState Turn) OrderPassFar()
    {
        foreach (int k in new[] { 0, 2, 4, 6 }) _track.MarkPathWorked(k);
        return (new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = false },
            new YouTurnWorkingState { IsEnabled = true });
    }

    // The job's map of OrderPassFar: passes 0, 2, 4 and 6 painted inside the fence.
    private static bool Worked(double e, double n) =>
        Math.Abs(n) <= 50 && new[] { 0, 2, 4, 6 }.Any(k => e >= PassX(k) - ToolWidth / 2 && e < PassX(k) + ToolWidth / 2);

    // As above with passes 7 and 8 worked too: the order goes on to pass 10, and no pass tried takes a
    // turn here (3 and -2 beside the tractor, then 10 at the far side).
    private (GuidanceWorkingState Guidance, YouTurnWorkingState Turn) NoTurnAnywhere()
    {
        var setup = OrderPassFar();
        ConfigurationStore.Instance.Guidance.UTurnRadius = 24.0;
        return setup;
    }

    [Test]
    public void The_search_goes_on_over_cycles_one_build_each_and_ends_with_the_same_turn()
    {
        var (guidance, turn) = OrderPassFar();
        var builds = new List<int>();
        var said = new List<string?>();
        double n = -18;
        for (int cycle = 0; cycle < 100 && turn.TurnPath == null; cycle++, n -= 0.05)
        {
            int before = _creation.TurnPathBuilds;
            var effects = _sm.Tick(Ctx(n, TimeSpan.Zero), guidance, turn);
            builds.Add(_creation.TurnPathBuilds - before);
            Assert.That(effects.TurnCreationFailedSound, Is.False, $"cycle {cycle}: nothing sounded while the search goes on");
            if (turn.TurnPath == null)
            {
                said.Add(effects.StatusMessage);
                Assert.That(turn.NextTrack, Is.Null, $"cycle {cycle}: no next line drawn before there is a turn to it");
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Not.Null, "the turn, in the end");
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(8), "the same pass as in one cycle");
            Assert.That(builds, Has.All.LessThanOrEqualTo(1), "one build started a cycle at most");
            Assert.That(builds.Sum(), Is.EqualTo(3), "pass 3, pass -2, then the order's pass 8: each built once");
            Assert.That(builds.Count, Is.GreaterThan(3), "the builds went on over the cycles, a try a cycle");
            // Nothing at all, not only no "no room" (Sourcery on fork #324).
            Assert.That(said, Has.All.Null, "nothing said while the search goes on");
        });
    }

    [Test]
    public void With_no_limit_the_whole_search_is_one_cycle_as_before()
    {
        var (guidance, turn) = OrderPassFar();

        _sm.Tick(Ctx(-18, budget: null), guidance, turn);

        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Not.Null);
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(8));
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(3));
        });
    }

    [Test]
    public void An_end_with_no_turn_is_told_once_when_the_search_ends_and_tried_again_after_1_5_s()
    {
        var (guidance, turn) = NoTurnAnywhere();
        // The same end in one cycle, with no limit, for what is said.
        var reference = new YouTurnStateMachine(_creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
            NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);
        var refTurn = new YouTurnWorkingState { IsEnabled = true };
        var refGuidance = new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = false };
        var told = reference.Tick(Ctx(-18, budget: null), refGuidance, refTurn);
        int inOneCycle = _creation.TurnPathBuilds;
        Assert.That(refTurn.TurnPath, Is.Null, "the scenario: no turn here");
        Assert.That(told.TurnCreationFailedSound, Is.True, "the scenario: told in one cycle");
        Assert.That(inOneCycle, Is.GreaterThan(1), "the scenario: more than one build");

        int start = _creation.TurnPathBuilds;
        double n = -18;
        YouTurnEffects effects;
        int cycles = 0;
        do
        {
            int before = _creation.TurnPathBuilds;
            effects = _sm.Tick(Ctx(n, TimeSpan.Zero), guidance, turn);
            Assert.That(_creation.TurnPathBuilds - before, Is.LessThanOrEqualTo(1), $"cycle {cycles}: one build at most");
            cycles++;
            n -= 0.05;
        } while (!effects.TurnCreationFailedSound && cycles < 100);

        Assert.Multiple(() =>
        {
            Assert.That(effects.TurnCreationFailedSound, Is.True, "told when the search has ended");
            Assert.That(effects.StatusMessage, Is.EqualTo(told.StatusMessage), "the same words as in one cycle");
            Assert.That(cycles, Is.GreaterThanOrEqualTo(inOneCycle), "a cycle per build at least");
            Assert.That(_creation.TurnPathBuilds - start, Is.EqualTo(inOneCycle), "no pass built twice");
            Assert.That(turn.TurnPath, Is.Null);
        });
        n -= 3.0; // on far enough to try the end again after 1.5 s

        // Then, as before, nothing for 1.5 s, and tried again silently.
        int after = _creation.TurnPathBuilds;
        for (int i = 0; i < 14; i++, n -= 0.3)
            Assert.That(_sm.Tick(Ctx(n, TimeSpan.Zero), guidance, turn).TurnCreationFailedSound, Is.False);
        Assert.That(_creation.TurnPathBuilds, Is.EqualTo(after), "not built again before 1.5 s");
        var retry = _sm.Tick(Ctx(n, TimeSpan.Zero), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(after + 1), "tried again after 1.5 s, one build started");
            Assert.That(retry.TurnCreationFailedSound, Is.False, "silently");
        });
    }

    /// <summary>
    /// A search not gone on with in the very next cycle starts again, after any of its cycles. A cycle
    /// off the line's heading (out of the gate) has no search: the tractor's place and the field may have
    /// moved on since, so what was found before it (a pass with no turn, a turn made) is not used again.
    /// Started again, the search makes every build of a search from the start after the ones started
    /// before the gap; gone on with, it left out the passes it had built onto. A gap while a build is
    /// stopped half way does not tell the two apart (the build is started again either way), so the gap
    /// is tried after each cycle of the search (Sourcery on fork #324).
    /// </summary>
    [Test]
    public void A_search_not_gone_on_with_in_the_next_cycle_starts_again()
    {
        int fresh = BuildsToTheTurn(gapAfter: null, out _);
        Assert.That(fresh, Is.EqualTo(3), "the scenario: 3, -2 and 8, one build each, over several cycles");
        int gaps = 0;
        for (int k = 1; BuildsToTheTurn(k, out int before) is var total && before >= 0; k++, gaps++)
            Assert.That(total, Is.EqualTo(before + fresh),
                $"a gap after cycle {k}: the {before} builds started before it, then the whole search again");
        Assert.That(gaps, Is.GreaterThanOrEqualTo(3), "the scenario: gaps after builds stopped and after builds done");
    }

    // The builds started until the turn: the search gone on with in every cycle, or with one cycle off the
    // line's heading after cycle gapAfter. before: the builds started before that cycle, -1 when the turn
    // came first.
    private int BuildsToTheTurn(int? gapAfter, out int before)
    {
        SetUp();
        var (guidance, turn) = OrderPassFar();
        double n = -18;
        before = -1;
        for (int cycle = 0; cycle < 100 && turn.TurnPath == null; cycle++)
        {
            if (cycle == gapAfter)
            {
                before = _creation.TurnPathBuilds;
                _sm.Tick(Ctx(n -= 0.05, TimeSpan.Zero, headingDeg: 120), guidance, turn);
                Assert.That(_creation.TurnPathBuilds, Is.EqualTo(before), "the scenario: no build off the heading");
            }
            _sm.Tick(Ctx(n -= 0.05, TimeSpan.Zero), guidance, turn);
        }
        Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(8), "the order's pass, in the end");
        return _creation.TurnPathBuilds;
    }

    /// <summary>
    /// A GPS cycle with AutoSteer off has no U-turn tick, and is a cycle all the same: a search stopped
    /// before it starts again after it (<see cref="YouTurnStateMachine.CycleWithoutTick"/>, called by the
    /// cycle's U-turn step). Counted by the tick alone, it went on with what it had found before AutoSteer
    /// went off, wherever the tractor had been driven since (Sourcery on fork #324).
    /// </summary>
    [Test]
    public void A_cycle_with_AutoSteer_off_between_two_of_a_search_starts_it_again()
    {
        int Search(bool offBetween)
        {
            SetUp();
            var (guidance, _) = OrderPassFar();
            var step = new AgOpenWeb.Services.Pipeline.UTurnStep(_sm, NSubstitute.Substitute.For<AgOpenWeb.Services.Interfaces.IAudioService>(),
                ConfigurationStore.Instance, Worked, NullLogger.Instance);
            step.Mirror(youTurnEnabled: true, nextUTurnDirectionOverride: null);
            double n = -18;
            YouTurnEffects? Cycle(bool autoSteer) => step.Tick(null, autoSteer, true,
                new Position { Easting = PassX(0), Northing = n, Heading = 180, Speed = 2.78 }, PassX(0), n -= 0.05,
                _track, _boundary, _turnLine, null, 1, true, 10.0, 10.0, false, false, null, guidance,
                null, TimeSpan.Zero, 1.0, false, out _, out _, out _);
            Cycle(autoSteer: true);
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(1), "the scenario: stopped after one build");
            if (offBetween) Cycle(autoSteer: false);
            for (int cycle = 0; cycle < 20 && step.TurnPath == null; cycle++)
                Cycle(autoSteer: true);
            Assert.That(step.TurnPath, Is.Not.Null, "the scenario: a turn in the end");
            return _creation.TurnPathBuilds;
        }

        int goneOn = Search(offBetween: false);
        int afterOff = Search(offBetween: true);
        Assert.Multiple(() =>
        {
            Assert.That(goneOn, Is.GreaterThan(2), "the scenario: a search of several builds");
            Assert.That(afterOff, Is.EqualTo(goneOn + 1), "the build before AutoSteer went off made again");
        });
    }

    /// <summary>
    /// The U-turn arrow pressed before a search spread over cycles: the arrow is taken by the search's
    /// first build and given back before the next cycle names the end (<see cref="YouTurnWorkingState.HeldDirectionLeft"/>),
    /// so the search goes on and no pass is built twice (Sourcery on fork #324 asked whether it started
    /// again every cycle).
    /// </summary>
    [Test]
    public void The_U_turn_arrow_does_not_start_a_search_over_cycles_again()
    {
        // To the left the search builds two passes: the first takes no turn, the order's pass 8 does.
        const bool left = true;
        var (guidance, turn) = OrderPassFar();
        // The same end in one cycle, with no limit.
        var reference = new YouTurnStateMachine(_creation,
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, ConfigurationStore.Instance),
            NullLogger<YouTurnStateMachine>.Instance, ConfigurationStore.Instance);
        var refTurn = new YouTurnWorkingState { IsEnabled = true, NextUTurnDirectionLeftOverride = left };
        reference.Tick(Ctx(-18, budget: null), new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = false }, refTurn);
        int inOneCycle = _creation.TurnPathBuilds;

        int start = _creation.TurnPathBuilds;
        turn.NextUTurnDirectionLeftOverride = left;
        double n = -18;
        int cycles = 0;
        for (; cycles < 40 && turn.TurnPath == null; cycles++)
            _sm.Tick(Ctx(n -= 0.05, TimeSpan.Zero), guidance, turn);
        TestContext.Out.WriteLine($"arrow left: {inOneCycle} builds in one cycle, onto {refTurn.ReturnPassTargetPath}; "
            + $"over {cycles} cycles {_creation.TurnPathBuilds - start}, onto {turn.ReturnPassTargetPath}");
        Assert.Multiple(() =>
        {
            Assert.That(inOneCycle, Is.GreaterThan(1), "the scenario: more than one build");
            Assert.That(turn.TurnPath, Is.Not.Null.And.Count.EqualTo(refTurn.TurnPath?.Count ?? -1), "the same turn as in one cycle");
            Assert.That(turn.ReturnPassTargetPath, Is.EqualTo(refTurn.ReturnPassTargetPath), "onto the same pass");
            Assert.That(_creation.TurnPathBuilds - start, Is.EqualTo(inOneCycle), "no pass built twice");
        });
    }

    [Test]
    public void The_live_budget_with_one_slow_try_keeps_the_cycle_under_the_AutoSteer_guard()
    {
        // The slowest build on the tester's tablet was 0.5 s, and a try is a part of one; the search
        // stops before another try once the time is up.
        Assert.That(YouTurnStateMachine.LiveCyclePlanningBudget + TimeSpan.FromSeconds(0.5),
            Is.LessThan(AutoSteerService.GuidanceStaleLimit));
    }

    [Test]
    public void A_try_again_spread_over_cycles_writes_one_line_when_it_makes_no_turn_again()
    {
        // The try again of an end with no turn is held in the log while its search goes on over the
        // cycles, and left out as a whole when it makes no turn again (YouTurnLog). Fork only.
        var lines = new List<string>();
        var c = ConfigurationStore.Instance;
        _creation = new YouTurnCreationService(new CapturedLogger<YouTurnCreationService>(lines), new PolygonOffsetService(), c);
        _sm = new YouTurnStateMachine(_creation,
            new YouTurnPathingService(new CapturedLogger<YouTurnPathingService>(lines), c),
            new CapturedLogger<YouTurnStateMachine>(lines), c);
        var (guidance, turn) = NoTurnAnywhere();

        double n = -18;
        YouTurnEffects effects;
        int cycles = 0;
        int firstBuilds = _creation.TurnPathBuilds;
        do
        {
            effects = _sm.Tick(Ctx(n, TimeSpan.Zero), guidance, turn);
            cycles++;
            n -= 0.05;
        } while (!effects.TurnCreationFailedSound && cycles < 100);
        firstBuilds = _creation.TurnPathBuilds - firstBuilds;
        Assert.That(effects.TurnCreationFailedSound, Is.True, "the scenario: no turn here, told");
        Assert.That(lines.Count(l => l.StartsWith("YouTurnCreationService", StringComparison.Ordinal)), Is.GreaterThan(1),
            "the scenario: the first search writes what it tried");

        lines.Clear();
        int after = _creation.TurnPathBuilds;
        n -= 3.0; // on far enough to try the end again after 1.5 s
        for (int i = 0; i < 15 + cycles; i++, n -= 0.05)
            _sm.Tick(Ctx(n, TimeSpan.Zero), guidance, turn);
        Assert.That(_creation.TurnPathBuilds - after, Is.EqualTo(firstBuilds), "the scenario: tried again, each pass built once");
        Assert.Multiple(() =>
        {
            Assert.That(lines.Where(l => l.StartsWith("YouTurnCreationService", StringComparison.Ordinal)), Is.Empty,
                "what the try again built is not written again");
            Assert.That(lines.Where(l => l.Contains("going on in the next", StringComparison.Ordinal)), Is.Empty,
                "nor that it went on over the cycles");
            Assert.That(lines.Count(l => l.Contains("Tried the end again", StringComparison.Ordinal)
                    && l.Contains("still no turn", StringComparison.Ordinal)), Is.EqualTo(1),
                "one line says it was tried again: " + string.Join(" | ", lines));
        });
    }
}
