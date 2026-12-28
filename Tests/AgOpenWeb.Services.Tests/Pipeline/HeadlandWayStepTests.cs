// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.PathPlanning;
using AgOpenWeb.Services.YouTurn;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// When the way through the headland at a dead end is looked for again (fork only;
/// <see cref="HeadlandWayStep"/>): the step on its own, its search replaced by one that answers as
/// the test says. The real search and the cycle are <c>HeadlandWayPipelineTests</c>.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class HeadlandWayStepTests
{
    private readonly List<string> _log = new();
    private readonly List<HeadlandWayInput> _inputs = new();
    private int _searches;
    private Func<int, (HeadlandWayFound? Way, string Why)> _answer = null!;
    private HeadlandWayStep _step = null!;
    private Models.Track.Track _track = null!;
    private Boundary _boundary = null!;
    private List<Vec3> _headland = null!;

    private sealed class ListLogger(List<string> into) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => into.Add(formatter(state, exception));
    }

    [SetUp]
    public void SetUp()
    {
        _log.Clear();
        _inputs.Clear();
        _searches = 0;
        _answer = _ => (null, "no way through (86 poses)");
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        var youTurn = new YouTurnStateMachine(
            new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new Geometry.PolygonOffsetService(), config),
            new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
            NullLogger<YouTurnStateMachine>.Instance, config);
        _step = new HeadlandWayStep(youTurn, new ListLogger(_log), (input, _) => { _inputs.Add(input); return _answer(++_searches); });
        _track = Models.Track.Track.FromABLine("AB", new Vec3(63, 0, 0), new Vec3(63, 200, 0));
        _boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(0, 0, 0), new(100, 0, 0), new(100, 200, 0), new(0, 200, 0) },
                IsHard = true,
            },
        };
        _headland = new List<Vec3> { new(10, 30, 0), new(66, 30, 0), new(66, 188, 0), new(10, 188, 0) };
    }

    /// <summary>What the step sees with the tractor at <paramref name="n"/> on its pass, going north,
    /// no U-turn at the end ahead.</summary>
    private HeadlandWayStep.View View(double n, IReadOnlyList<int>? blocked = null, bool autoSteer = true, int worked = 0) =>
        new(DeadEndWayMode.Ask, Wanted: autoSteer, Inline: true, _track, Pass: 0, Nudge: 0, SameWay: true,
            new Vec3(64.5, n, 0), Speed: 2.2, _headland, _boundary, SettingsStamp: 1, WayDriven: null,
            NoTurnHere: true, Blocked: blocked, WorkedGeneration: worked);

    /// <summary>The crop to E 94 (phase 2): <see cref="EastWay"/>, at E 80, is over it from N 150.</summary>
    private static readonly List<Vec3> WideHeadland = new() { new(10, 30, 0), new(94, 30, 0), new(94, 188, 0), new(10, 188, 0) };

    /// <summary>The passes from E 66 east worked.</summary>
    private static bool EastWorked(double e, double n) => e >= 66;

    /// <summary>What the step sees with the crop to E 94, the map <paramref name="covered"/> of the worked area's
    /// generation <paramref name="worked"/>, and the way driven, if any.</summary>
    private HeadlandWayStep.View WorkedView(double n, Func<double, double, bool> covered, int worked, List<Vec3>? driven = null,
        List<Vec3>? headland = null) =>
        new(DeadEndWayMode.Ask, Wanted: driven == null, Inline: true, _track, Pass: 0, Nudge: 0, SameWay: true,
            new Vec3(64.5, n, 0), Speed: 2.2, headland ?? WideHeadland, _boundary, SettingsStamp: 1, WayDriven: driven,
            NoTurnHere: true, IsPointCovered: covered, WorkedGeneration: worked);

    private static HeadlandWayInput Input() => new(
        0, true, new List<Vec3>(), new Vec3(64.5, 190, 0), 2, Array.Empty<Vec3>(), Array.Empty<HeadlandWayGoal>(),
        Array.Empty<Vec2>(), Array.Empty<Vec2>(), Array.Empty<GridObstacle>(), 0, 0, 100, 200, 0.5,
        default(ToolGeometry), 1.8, 2.5, 6, true, 1, 1, 600, HeadlandWayStep.SearchBudgetMs);

    /// <summary>The tractor driven north a metre a cycle from N 120 to <paramref name="to"/>; the
    /// notices told, and where each search was made (<paramref name="searchedAt"/>).</summary>
    private List<string> Drive(Func<double, HeadlandWayStep.View>? view = null, double to = 180,
        List<double>? searchedAt = null)
    {
        var notices = new List<string>();
        for (double n = 120; n <= to; n += 1)
        {
            int before = _searches;
            _step.Tick((view ?? (x => View(x)))(n), Input, answer: null);
            if (_searches != before) searchedAt?.Add(n);
            if (_step.TakeNotice() is { } told) notices.Add(told);
        }
        return notices;
    }

    private static string OutOfTime => $"{HybridAStar.OutOfTime} after 41000 poses (grid 212x412 in 10 ms)";

    /// <summary>A way in the east headland, out of the crop and inside the fence, starting at N 170: it
    /// passes the turn's checks on the real outlines.</summary>
    private static HeadlandWayFound EastWay() => new(
        Enumerable.Range(0, 40).Select(i => new Vec3(80, 150 + i, 0)).ToList(), PrefixCount: 20, OnPassFrom: 30,
        Pass: -1, SameWay: true, Length: 40, ExitToStart: 2, Why: "found", Milliseconds: 5);

    [Test]
    public void A_search_that_found_no_way_is_not_made_again_at_the_same_end()
    {
        var notices = Drive();

        Assert.That(_searches, Is.EqualTo(1));
        Assert.That(notices, Is.EqualTo(new[] { HeadlandWayStep.NoWayNotice }));
    }

    [Test]
    public void A_search_that_ran_out_of_time_is_made_once_more_before_it_is_no_way()
    {
        // Out of time is not no way: the first search in a process runs on code not yet compiled to
        // its quickest, and the machine may have been busy (Sourcery on fork #414).
        _answer = _ => (null, OutOfTime);
        var notices = Drive();

        Assert.That(_searches, Is.EqualTo(2), "once more, and no more");
        Assert.That(notices, Is.EqualTo(new[] { HeadlandWayStep.NoWayNotice }), "told once, after the second");
        Assert.That(_log, Has.One.Contains("looking once more"));
    }

    [Test]
    public void The_search_once_more_also_looks_back_along_a_pass_done_if_it_runs_out_of_time_again()
    {
        // The first search leaves the passes done out when its search for a pass still to do runs out of
        // time: made once more, that search may find one. The one made once more looks back along them
        // even when it runs out of time again (Sourcery on fork #463).
        _answer = _ => (null, OutOfTime);
        Drive();

        Assert.That(_inputs.Select(i => i.BackAlongAfterTimeOut), Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public void A_way_found_the_second_time_after_running_out_of_time_is_offered()
    {
        var way = EastWay();
        _answer = k => k == 1 ? (null, OutOfTime) : (way, "found after 9 poses");
        var notices = Drive(n => View(Math.Min(n, 160))); // stopped short of the way's start: the offer stays

        Assert.That(_searches, Is.EqualTo(2));
        Assert.That(notices, Is.Empty, "nothing told: the second search found it");
        Assert.That(_step.Offer, Is.SameAs(way), "offered");
    }

    [Test]
    public void Obstacles_with_no_room_round_them_that_change_make_the_search_again()
    {
        // The way keeps out of the Go around obstacles with no room on the pass as U-turn obstacles
        // (PrepareHeadlandWay, HeadlandWayFits): another set is another search (Sourcery on fork #414).
        var notices = Drive(n => View(n, blocked: n < 150 ? null : new[] { 2 }));

        Assert.That(_searches, Is.EqualTo(2));
        Assert.That(notices, Has.Count.EqualTo(2));
    }

    [Test]
    public void Two_sets_of_blocked_obstacles_are_told_apart_one_by_one()
    {
        // [0, 31] and [1, 0] gave the same number when the set was kept as one (Sourcery on fork #456).
        var notices = Drive(n => View(n, blocked: n < 150 ? new[] { 0, 31 } : new[] { 1, 0 }));

        Assert.That(_searches, Is.EqualTo(2), "another set, another search");
        Assert.That(notices, Has.Count.EqualTo(2));
    }

    [Test]
    public void The_same_set_given_again_is_not_searched_again()
    {
        // The same obstacles in a new list each cycle: the same end, so no way is kept.
        var notices = Drive(n => View(n, blocked: new[] { 0, 31 }));

        Assert.That(_searches, Is.EqualTo(1));
        Assert.That(notices, Has.Count.EqualTo(1));
    }

    [Test]
    public void The_search_once_more_waits_as_far_on_after_AutoSteer_off_and_on_again()
    {
        // Out of time at N 120, AutoSteer off at N 121 and on at N 122: the second search is still
        // made 5 m on, not at once (Sourcery on fork #456).
        _answer = _ => (null, OutOfTime);
        var searchedAt = new List<double>();
        var notices = Drive(n => View(n, autoSteer: n != 121), searchedAt: searchedAt);

        Assert.That(searchedAt, Is.EqualTo(new[] { 120.0, 125.0 }));
        Assert.That(notices, Is.EqualTo(new[] { HeadlandWayStep.NoWayNotice }));
    }

    [Test]
    public void A_search_after_one_found_the_way_gets_its_own_search_once_more()
    {
        // Out of time, then found; AutoSteer off and on again: the next search that runs out of time is
        // made once more too, not taken for no way at once (Sourcery on fork #456).
        var way = EastWay();
        _answer = k => k == 2 ? (way, "found after 9 poses") : (null, OutOfTime);
        var searchedAt = new List<double>();
        var notices = Drive(n => View(n, autoSteer: n != 130), to: 160, searchedAt: searchedAt);

        Assert.That(searchedAt, Is.EqualTo(new[] { 120.0, 125.0, 131.0, 136.0 }));
        Assert.That(notices, Is.EqualTo(new[] { HeadlandWayStep.NoWayNotice }), "told once, after the fourth");
    }
    [Test]
    public void A_worked_area_cleared_or_replaced_has_an_end_with_no_way_searched_again()
    {
        // The passes still to do and the ground the way may cross are the job's worked area: a new job, or
        // another one loaded, is another search at the same end (Sourcery on fork #461). Painting does not
        // change the generation.
        var notices = Drive(n => View(n, worked: n < 150 ? 4 : 5));

        Assert.That(_searches, Is.EqualTo(2));
        Assert.That(notices, Is.EqualTo(new[] { HeadlandWayStep.NoWayNotice, HeadlandWayStep.NoWayNotice }));
    }

    [Test]
    public void A_way_offered_is_dropped_when_the_worked_area_is_cleared_or_replaced()
    {
        // Found and offered over the passes worked; then the worked area cleared (a new job): the offer was
        // judged on ground that is no longer worked. It is dropped and looked for again on the map as it is
        // (Sourcery on fork #461: it stayed offered, and taken it was driven).
        var way = EastWay();
        _answer = k => k == 1 ? (way, "found after 9 poses") : (null, "no way through (12 poses)");
        var offered = new List<bool>();
        var notices = new List<string>();
        for (double n = 120; n <= 145; n += 1)
        {
            bool cleared = n >= 140;
            _step.Tick(WorkedView(n, cleared ? (_, _) => false : EastWorked, cleared ? 8 : 7), Input, answer: null);
            offered.Add(ReferenceEquals(_step.Offer, way));
            if (_step.TakeNotice() is { } told) notices.Add(told);
        }

        Assert.That(offered.Take(20), Is.All.True, "offered while the worked area stands");
        Assert.That(offered.Skip(20), Is.All.False, "dropped when it is cleared");
        Assert.That(_searches, Is.EqualTo(2), "looked for again");
        Assert.That(notices, Is.EqualTo(new[] { HeadlandWayStep.NoWayNotice }));
        Assert.That(_log, Has.One.Contains("the job's worked area was cleared or replaced"));
    }

    [Test]
    public void A_way_driven_is_checked_again_when_the_worked_area_changes_and_stopped_when_it_no_longer_fits()
    {
        // Driven over the passes worked; the worked area changed under it. The same ground still worked
        // (another grid, a job loaded again): it goes on. Cleared: AutoSteer off, as for the fence
        // (Sourcery on fork #461).
        var way = EastWay();
        _answer = _ => (way, "found after 9 poses");
        Assert.That(_step.Tick(WorkedView(120, EastWorked, 7), Input, answer: null).Action, Is.EqualTo(HeadlandWayStep.Action.Offered));
        var start = _step.Tick(WorkedView(121, EastWorked, 7), Input, answer: true);
        Assert.That(start.Action, Is.EqualTo(HeadlandWayStep.Action.Start));
        var path = start.Way!.Path;

        Assert.That(_step.Tick(WorkedView(122, EastWorked, 7, path), Input, answer: null).Action, Is.EqualTo(HeadlandWayStep.Action.None));
        Assert.That(_step.Tick(WorkedView(123, EastWorked, 8, path), Input, answer: null).Action, Is.EqualTo(HeadlandWayStep.Action.None),
            "the same ground worked: it still fits");
        Assert.That(_log, Has.One.Contains("checked again, it still fits"));

        var stop = _step.Tick(WorkedView(124, (_, _) => false, 9, path), Input, answer: null);
        Assert.That(stop.Action, Is.EqualTo(HeadlandWayStep.Action.Stop));
        Assert.That(stop.Reason, Is.EqualTo(HeadlandWayStep.WorkedChangedReason));
        Assert.That(_log, Has.One.Contains("no longer fits: it crosses crop still to do"));
    }

    [Test]
    public void A_way_taken_along_the_pass_before_it_is_checked_again_up_to_its_own_goal()
    {
        // Taken with the tractor 12 m along the pass before the way, the points behind it are left out of the
        // path, and the goal's place in it was left where it was: the check again when the worked area changed
        // read the path 12 points past the goal, past its end (Sourcery on fork #509).
        var way = EastWay();
        _answer = _ => (way, "found after 9 poses");
        for (double n = 120; n < 162; n += 1)
            _step.Tick(WorkedView(n, EastWorked, 7), Input, answer: null);
        Assert.That(_step.Offer, Is.SameAs(way), "offered");
        var start = _step.Tick(WorkedView(162, EastWorked, 7), Input, answer: true);
        Assert.That(start.Action, Is.EqualTo(HeadlandWayStep.Action.Start));
        Assert.That(start.Way!.Path[0].Northing, Is.EqualTo(162), "the stretch behind the tractor left out");
        Assert.That(start.Way.Path[start.Way.OnPassFrom].Northing, Is.EqualTo(180), "the goal where it was on the ground");
        var path = start.Way.Path;

        Assert.That(_step.Tick(WorkedView(163, EastWorked, 8, path), Input, answer: null).Action, Is.EqualTo(HeadlandWayStep.Action.None),
            "the same ground worked: it still fits");
        Assert.That(_log, Has.One.Contains("checked again, it still fits"));
    }

    [Test]
    public void A_way_driven_past_the_crop_it_crossed_is_not_stopped_for_that_crop_when_the_worked_area_is_cleared()
    {
        // The way crosses the passes worked from N 160 to the crop's end at N 170, then runs on in the headland
        // to the goal at N 190. The worked area cleared with the tractor at N 185: the crop it crossed was
        // worked when it crossed it, and judged on the map cleared it stopped AutoSteer with the rest of the way
        // in the headland (Sourcery on fork #509). Cleared with the tractor still before that crop, it stops.
        var cropToN170 = new List<Vec3> { new(10, 30, 0), new(94, 30, 0), new(94, 170, 0), new(10, 170, 0) };
        var way = new HeadlandWayFound(Enumerable.Range(0, 53).Select(i => new Vec3(80, 140 + i, 0)).ToList(),
            PrefixCount: 20, OnPassFrom: 50, Pass: -1, SameWay: true, Length: 53, ExitToStart: 2, Why: "found", Milliseconds: 5);

        (HeadlandWayStep.Outcome Last, List<Vec3> Path) DriveTo(double clearedAt)
        {
            SetUp();
            _answer = _ => (way, "found after 9 poses");
            Assert.That(_step.Tick(WorkedView(120, EastWorked, 7, headland: cropToN170), Input, answer: null).Action,
                Is.EqualTo(HeadlandWayStep.Action.Offered));
            var start = _step.Tick(WorkedView(121, EastWorked, 7, headland: cropToN170), Input, answer: true);
            Assert.That(start.Action, Is.EqualTo(HeadlandWayStep.Action.Start));
            var path = start.Way!.Path;
            HeadlandWayStep.Outcome last = start;
            for (double n = 122; n <= clearedAt; n += 1)
            {
                bool cleared = n >= clearedAt;
                last = _step.Tick(WorkedView(n, cleared ? (_, _) => false : EastWorked, cleared ? 8 : 7, path, cropToN170), Input, answer: null);
                if (last.Action is HeadlandWayStep.Action.SwitchPass or HeadlandWayStep.Action.Trim) path = last.Way!.Path;
                if (!cleared) Assert.That(last.Action, Is.Not.EqualTo(HeadlandWayStep.Action.Stop), $"stopped at N {n}");
            }
            return (last, path);
        }

        var (past, _) = DriveTo(185);
        Assert.That(past.Action, Is.Not.EqualTo(HeadlandWayStep.Action.Stop), string.Join(" | ", _log));
        Assert.That(_log, Has.One.Contains("checked again, it still fits"));

        var (before, _) = DriveTo(150);
        Assert.That(before.Action, Is.EqualTo(HeadlandWayStep.Action.Stop));
        Assert.That(before.Reason, Is.EqualTo(HeadlandWayStep.WorkedChangedReason));
        Assert.That(_log, Has.One.Contains("no longer fits: it crosses crop still to do"));
    }

    [Test]
    public void A_way_driven_is_stopped_when_the_setting_is_switched_off_under_it()
    {
        // U-turn tab › Dead end set to Off while the way is driven: the way is the feature's, and it went on
        // steering through the headland (Sourcery on fork #486). AutoSteer off, as for the obstacles.
        var way = EastWay();
        _answer = _ => (way, "found after 9 poses");
        Assert.That(_step.Tick(WorkedView(120, EastWorked, 7), Input, answer: null).Action, Is.EqualTo(HeadlandWayStep.Action.Offered));
        var start = _step.Tick(WorkedView(121, EastWorked, 7), Input, answer: true);
        Assert.That(start.Action, Is.EqualTo(HeadlandWayStep.Action.Start));
        var path = start.Way!.Path;
        Assert.That(_step.Tick(WorkedView(122, EastWorked, 7, path), Input, answer: null).Action, Is.EqualTo(HeadlandWayStep.Action.None));

        var stop = _step.Tick(WorkedView(123, EastWorked, 7, path) with { Mode = DeadEndWayMode.Off }, Input, answer: null);

        Assert.That(stop.Action, Is.EqualTo(HeadlandWayStep.Action.Stop));
        Assert.That(stop.Reason, Is.EqualTo(HeadlandWayStep.SwitchedOffReason));
        Assert.That(_step.Drives(path), Is.False);
    }

    [Test]
    public void The_field_s_stamp_tells_apart_edits_of_the_headland_line_that_a_sum_would_not()
    {
        // A sum of the points weighted by their place kept its value when two points moved by amounts that
        // cancel in it, and a way found for the old line was driven on the new one (Sourcery on fork #486).
        var line = new List<Vec3> { new(10, 30, 0), new(94, 30, 0), new(94, 188, 0), new(10, 188, 0) };
        var edits = new List<List<Vec3>>
        {
            line,
            new() { new(10, 30, 0), new(94.002, 30, 0), new(93.999, 188, 0), new(10, 188, 0) },
            new() { new(10, 30, 0), new(93.998, 30, 0), new(94.001, 188, 0), new(10, 188, 0) },
            new() { new(94, 30, 0), new(10, 30, 0), new(94, 188, 0), new(10, 188, 0) },
            new() { new(10, 30, 0), new(94, 30, 0), new(94, 188, 0) },
        };

        var stamps = edits.Select(l => HeadlandWayStep.FieldStamp(_boundary, l)).ToList();

        Assert.That(stamps, Is.Unique);
        Assert.That(HeadlandWayStep.FieldStamp(_boundary, new List<Vec3>(line)), Is.EqualTo(stamps[0]), "the same line, the same stamp");
    }

    [Test]
    public void The_way_checked_again_may_cross_passes_worked_and_never_crop_still_to_do()
    {
        // Phase 2: the way found is checked again on the cycle's thread with the coverage map as it is
        // then. A way 20 m down a pass at E 80, inside the headland line.
        var creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
            new Geometry.PolygonOffsetService(), ConfigurationStore.Instance);
        var headland = new List<Vec3> { new(10, 30, 0), new(94, 30, 0), new(94, 188, 0), new(10, 188, 0) };
        var path = Enumerable.Range(0, 81).Select(i => new Vec3(80, 100 + i * 0.25, 0)).ToList();
        var way = new HeadlandWayFound(path, PrefixCount: 0, OnPassFrom: path.Count, Pass: 2, SameWay: true,
            Length: 20, ExitToStart: 0, Why: "", Milliseconds: 1, WorkedLength: 20);

        Assert.That(creation.HeadlandWayFits(way, headland, _boundary, out string why), Is.False, "phase 1: no map");
        Assert.That(why, Is.EqualTo("it crosses the crop"));

        Assert.That(creation.HeadlandWayFits(way, headland, _boundary, out why, (e, _) => e >= 66), Is.True,
            "the passes from E 66 worked: " + why);

        // A strip 0.2 m wide left between two passes is still a pass worked under the pivot.
        Assert.That(creation.HeadlandWayFits(way, headland, _boundary, out why, (e, _) => e >= 66 && (e < 79.9 || e >= 80.1)),
            Is.True, why);

        // A piece of the crop still to do across the way (painted since the search began, then not: a
        // new job), N 110 to 112: refused.
        Assert.That(creation.HeadlandWayFits(way, headland, _boundary, out why, (e, n) => e >= 66 && (n < 110 || n >= 112)),
            Is.False);
        Assert.That(why, Does.StartWith("it crosses crop still to do at 80.0,1"));
    }

    [Test]
    public void The_way_checked_again_keeps_the_implement_and_the_rear_wheels_off_the_crop()
    {
        // The pivot alone was checked on the real headland line, and the search keeps the implement and
        // the rear wheels off the crop on its grid, whose cells the crop's edge runs between (Sourcery on
        // fork #412). A way 20 m north along the headland, the pivot 2.5 m east of the crop's edge at E 66,
        // a rear implement 6 m wide right behind it: its west end is 0.5 m over the crop.
        var config = ConfigurationStore.Instance;
        config.Vehicle.TrackWidth = 1.8;
        config.Tool.SetToolType("rear");
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 600);
        config.Tool.Overlap = 0;
        config.Tool.Offset = 0;
        var creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
            new Geometry.PolygonOffsetService(), config);
        HeadlandWayFound WayAt(double e)
        {
            var path = Enumerable.Range(0, 81).Select(i => new Vec3(e, 100 + i * 0.25, 0)).ToList();
            return new HeadlandWayFound(path, PrefixCount: 0, OnPassFrom: path.Count, Pass: 2, SameWay: true,
                Length: 20, ExitToStart: 0, Why: "", Milliseconds: 1);
        }

        Assert.That(creation.HeadlandWayFits(WayAt(68.5), _headland, _boundary, out string why), Is.False);
        Assert.That(why, Does.StartWith("the implement over the crop at 65.5,"));

        // Worked there (phase 2): it may.
        Assert.That(creation.HeadlandWayFits(WayAt(68.5), _headland, _boundary, out why, (e, _) => e >= 60), Is.True, why);

        // Its end 5 cm in: the rig followed in other steps than the search's, not the crop.
        Assert.That(creation.HeadlandWayFits(WayAt(68.95), _headland, _boundary, out why), Is.True, why);

        // A narrow implement, a rear wheel 0.4 m over the crop: the search keeps the wheels off it too.
        config.Tool.SetSectionWidth(0, 100);
        Assert.That(creation.HeadlandWayFits(WayAt(66.5), _headland, _boundary, out why), Is.False);
        Assert.That(why, Does.StartWith("a rear wheel over the crop at 65.6,"));
    }

    [Test]
    public void The_way_checked_again_keeps_the_front_wheels_off_the_crop_but_on_the_pass_it_leads_onto()
    {
        // The front wheels, a wheelbase ahead, were not checked (Sourcery on fork #461). The tractor heading
        // north-west towards the crop's edge at E 66: the pivot and the rear wheels off the crop, the left
        // front wheel over it.
        var config = ConfigurationStore.Instance;
        config.Vehicle.TrackWidth = 1.8;
        config.Vehicle.Wheelbase = 2.5;
        config.Tool.SetToolType("rear");
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 100);
        config.Tool.Overlap = 0;
        config.Tool.Offset = 0;
        var creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
            new Geometry.PolygonOffsetService(), config);
        double nw = 1.75 * Math.PI;
        var stretch = Enumerable.Range(0, 5).Select(i => new Vec3(68.6 - i * 0.25, 100 + i * 0.25, nw)).ToList();

        // Leading onto a pass further on: refused.
        var elsewhere = new List<Vec3>(stretch) { new(80, 150, 0) };
        var way = new HeadlandWayFound(elsewhere, PrefixCount: 0, OnPassFrom: stretch.Count, Pass: 2, SameWay: true,
            Length: 2, ExitToStart: 0, Why: "", Milliseconds: 1);
        Assert.That(creation.HeadlandWayFits(way, _headland, _boundary, out string why), Is.False);
        Assert.That(why, Does.StartWith("a front wheel over the crop at"));

        // Leading onto the pass ahead of it: the front wheels come onto it first.
        var onto = new List<Vec3>(stretch) { new(stretch[^1].Easting - 0.18, stretch[^1].Northing + 0.18, nw) };
        way = way with { Path = onto };
        Assert.That(creation.HeadlandWayFits(way, _headland, _boundary, out why), Is.True, why);
    }
}
