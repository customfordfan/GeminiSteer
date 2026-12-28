// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// No U-turn is planned tighter than AutoSteer steers the tractor (fork only, a safety check). AutoSteer never
/// steers past Max Steer Angle, so the tightest turn it follows is the wheelbase over tan(Max Steer Angle). A
/// tester's Maxxum with the seed drill (Couto da Ribeira, 5 Dec 2026) had the U-turn radius at 4.3 m with Max Steer
/// Angle 23° on a 2.7 m wheelbase, 6.4 m at the tightest: the wheels stayed at 23°, the tractor ran 2.8 m wide of
/// the turn and came to 3.0 m from a hard fence before the operator stopped it.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class UTurnRadiusTighterThanSteeredTests
{
    private const double ToolWidth = 3.0;

    // Pass k is x = 3k + 1.5.
    private static double PassX(int k) => 3 * k + 1.5;

    private YouTurnStateMachine _sm = null!;
    private YouTurnCreationService _creation = null!;
    private Boundary _boundary = null!;
    private Models.Track.Track _track = null!;
    private List<Vec3> _turnLine = null!;

    /// <summary>
    /// A logger that runs an action at the first line written to it once armed: a setting changed from another
    /// thread (a screen) while the cycle's thread makes a turn.
    /// </summary>
    private sealed class AtFirstLine<T> : ILogger<T>
    {
        private Action? _then;
        public bool Ran { get; private set; }
        public void Arm(Action then) => _then = then;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (_then is not { } then) return;
            _then = null;
            Ran = true;
            then();
        }
    }

    private void SetUp(double maxSteerAngle, double uTurnRadius, ILogger<YouTurnCreationService>? plannerLog = null,
        ILogger<YouTurnPathingService>? pathingLog = null, double fromBoundary = 2.0, bool hardFence = true)
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var c = ConfigurationStore.Instance;
        c.Vehicle.Wheelbase = 2.7;
        c.Vehicle.MaxSteerAngle = maxSteerAngle;
        c.Tool.Overlap = 0;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(ToolWidth * 100));
        c.Guidance.UTurnRadius = uTurnRadius;
        c.Guidance.UTurnExtension = 2 * uTurnRadius;
        c.Guidance.UTurnDistanceFromBoundary = fromBoundary;
        c.Guidance.UTurnStyle = 0;

        var offset = new PolygonOffsetService();
        _creation = new YouTurnCreationService(plannerLog ?? NullLogger<YouTurnCreationService>.Instance, offset, c);
        _sm = new YouTurnStateMachine(
            _creation,
            new YouTurnPathingService(pathingLog ?? NullLogger<YouTurnPathingService>.Instance, c),
            NullLogger<YouTurnStateMachine>.Instance, c);

        // A 200 x 200 m field with a hard fence, the turn line 2 m in.
        var outer = new List<Vec2> { new(-100, -100), new(100, -100), new(100, 100), new(-100, 100) };
        _boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                IsHard = hardFence,
            },
        };
        _track = Models.Track.Track.FromABLine("AB", new Vec3(0, -150, 0), new Vec3(0, 150, 0));
        double t = 100 - fromBoundary;
        _turnLine = offset.CalculatePointHeadings(new List<Vec2> { new(-t, -t), new(t, -t), new(t, t), new(-t, t) });
    }

    // Five rows skipped: the next pass 18 m over, a plain semicircle at 7.7 m (the radius the
    // settings page gives the Maxxum and the drill at 23°).
    private YouTurnStateMachine.TickContext Ctx(double n, double east = 0) => new(
        new Position { Easting = PassX(0) + east, Northing = n, Heading = 180, Speed = 2.78 },
        _track, _boundary, _turnLine,
        UTurnSkipRows: 5, IsSkipWorkedMode: false,
        HeadlandCalculatedWidth: 21.0, HeadlandDistance: 21.0);

    // On pass 0 heading south, 40 m from the turn line.
    private static (GuidanceWorkingState Guidance, YouTurnWorkingState Turn) OnPass0() =>
        (new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = false },
            new YouTurnWorkingState { IsEnabled = true });

    [Test]
    public void A_U_turn_radius_tighter_than_AutoSteer_steers_plans_no_turn_and_says_why_once()
    {
        SetUp(maxSteerAngle: 23, uTurnRadius: 4.3);
        var (guidance, turn) = OnPass0();

        var first = _sm.Tick(Ctx(-58), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "no turn the tractor can't follow");
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(0), "none built either");
            Assert.That(first.TellOperator, Is.True, "the operator is told");
            Assert.That(first.TurnCreationFailedSound, Is.True, "with the sound of a turn not made");
            Assert.That(first.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter than AutoSteer steers this tractor"));
            Assert.That(first.StatusMessage, Does.Contain("Max Steer Angle 23° on a 2.7 m wheelbase turns no tighter than 6.4 m"));
            Assert.That(first.StatusMessage, Does.Contain("Set the U-turn radius to 6.4 m or more"));
        });

        // Driving on towards the end: told once, nothing built.
        for (int i = 1; i <= 50; i++)
        {
            var effects = _sm.Tick(Ctx(-58 - 0.3 * i), guidance, turn);
            Assert.That(effects.TellOperator, Is.False, $"told once (cycle {i})");
        }
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(0));
        });
    }

    [TestCase(42.0, 4.3, TestName = "The same turn with Max Steer Angle 42° (2.7 ÷ tan 42° = 3.0 m) is planned")]
    [TestCase(23.0, 7.7, TestName = "At 23° with the U-turn radius at 7.7 m the turn is planned")]
    [TestCase(23.0, 6.4, TestName = "At 23° with the U-turn radius at the 6.4 m the message asks for the turn is planned")]
    public void A_radius_AutoSteer_steers_is_planned(double maxSteerAngle, double uTurnRadius)
    {
        SetUp(maxSteerAngle, uTurnRadius);
        var (guidance, turn) = OnPass0();

        var effects = _sm.Tick(Ctx(-58), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, $"the scenario: a turn fits here (\"{effects.StatusMessage}\")");
    }

    [Test]
    public void A_manual_U_turn_tighter_than_AutoSteer_steers_is_refused_and_says_why()
    {
        SetUp(maxSteerAngle: 23, uTurnRadius: 4.3);
        var (guidance, turn) = OnPass0();

        var effects = _sm.TriggerManual(turnLeft: true, isAutoSteerEngaged: true, Ctx(-20), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "no manual turn the tractor can't follow");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False);
            Assert.That(effects.TellOperator, Is.True);
            Assert.That(effects.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter than AutoSteer steers this tractor"));
        });

        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3);
        (guidance, turn) = OnPass0();
        _sm.TriggerManual(turnLeft: true, isAutoSteerEngaged: true, Ctx(-20), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "the scenario: at 42° the manual turn is made");
    }

    [TestCase(90.0, TestName = "A Max Steer Angle of 90° gives no tightest turn: nothing is refused")]
    public void A_steer_angle_that_gives_no_radius_refuses_nothing(double maxSteerAngle)
    {
        var vehicle = new VehicleConfig { Wheelbase = 2.7, MaxSteerAngle = maxSteerAngle };
        Assert.That(YouTurnStateMachine.RadiusTighterThanSteered(vehicle, 4.3), Is.Null);
    }

    // Sourcery on fork #572: 0° gave an infinite tightest turn, which was read as nothing to refuse, and the U-turns
    // refused every radius then. Since official #1099 the store refuses a Max Steer Angle that turns no wheels (10 to
    // 90°), whoever sends it, and keeps the one before, so no turn is planned with one.
    [TestCase(0.0)]
    [TestCase(-5.0)]
    [TestCase(double.NaN)]
    public void A_steer_angle_that_turns_no_wheels_is_refused_and_the_angle_before_kept(double maxSteerAngle)
    {
        var store = new ConfigurationStore();
        store.Vehicle.MaxSteerAngle = 23;
        using var sent = SettingSource.Command(store, "test");
        store.Vehicle.MaxSteerAngle = maxSteerAngle;
        Assert.That(store.Vehicle.MaxSteerAngle, Is.EqualTo(23));
        Assert.That(sent.Refused, Has.Count.EqualTo(1));
    }

    // Sourcery on fork #572: a turn is planned up to 2 km before it is driven, and it was kept when the radius
    // or the steering changed after that. The turn of 5 Dec, planned at 42° and driven at 23°, was still driven.
    [Test]
    public void A_turn_planned_before_Max_Steer_Angle_was_set_lower_is_dropped_and_refused()
    {
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3);
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(-58), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "the scenario: at 42° the turn is planned");
        int builds = _creation.TurnPathBuilds;

        ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23;
        var effects = _sm.Tick(Ctx(-58.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "the turn planned at 42° is not kept at 23°");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False);
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(builds), "and none is built in its place");
            Assert.That(effects.SyncTurnPathToMap, Is.True, "the map lets go of the path");
            Assert.That(effects.TellOperator, Is.True, "the operator is told why there is no turn now");
            Assert.That(effects.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter than AutoSteer steers this tractor"));
        });

        // Driven on to the end of the pass: never planned or started.
        for (int i = 1; i <= 120; i++)
        {
            var later = _sm.Tick(Ctx(-58.3 - 0.3 * i), guidance, turn);
            Assert.That(turn.TurnPath, Is.Null, $"no turn (cycle {i})");
            Assert.That(turn.IsExecuting, Is.False, $"none driven (cycle {i})");
            Assert.That(later.StatusMessage ?? "", Does.Not.StartWith("No U-turn: the U-turn radius"), $"told once (cycle {i})");
        }
    }

    [Test]
    public void A_turn_planned_before_the_radius_was_set_tighter_than_steered_is_dropped_and_refused()
    {
        SetUp(maxSteerAngle: 23, uTurnRadius: 7.7);
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(-58), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "the scenario: at 7.7 m the turn is planned");

        ConfigurationStore.Instance.Guidance.UTurnRadius = 4.3;
        var effects = _sm.Tick(Ctx(-58.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "the turn planned at 7.7 m is not kept");
            Assert.That(effects.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter"));
        });
    }

    [Test]
    public void A_turn_planned_before_the_wheelbase_was_set_longer_is_dropped_and_refused()
    {
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3); // 2.7 ÷ tan 42° = 3.0 m
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(-58), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "the scenario: on a 2.7 m wheelbase the turn is planned");

        ConfigurationStore.Instance.Vehicle.Wheelbase = 4.5; // 4.5 ÷ tan 42° = 5.0 m
        var effects = _sm.Tick(Ctx(-58.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "the turn planned for the shorter tractor is not kept");
            Assert.That(effects.StatusMessage, Does.Contain("on a 4.5 m wheelbase turns no tighter than 5.0 m"));
        });
    }

    [Test]
    public void A_turn_planned_before_the_radius_was_changed_is_planned_again_once()
    {
        SetUp(maxSteerAngle: 23, uTurnRadius: 7.7);
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(-58), guidance, turn);
        var planned = turn.TurnPath;
        Assert.That(planned, Is.Not.Null, "the scenario: at 7.7 m the turn is planned");

        // Nothing changed: the turn planned is kept, cycle after cycle.
        _sm.Tick(Ctx(-58.3), guidance, turn);
        Assert.That(turn.TurnPath, Is.SameAs(planned), "kept while nothing changes");
        int builds = _creation.TurnPathBuilds;

        ConfigurationStore.Instance.Guidance.UTurnRadius = 8.5;
        var effects = _sm.Tick(Ctx(-58.6), guidance, turn);
        var again = turn.TurnPath;
        Assert.Multiple(() =>
        {
            Assert.That(again, Is.Not.Null, $"a turn at 8.5 m fits here (\"{effects.StatusMessage}\")");
            Assert.That(again, Is.Not.SameAs(planned), "planned again for the new radius");
            Assert.That(_creation.TurnPathBuilds, Is.GreaterThan(builds));
        });

        builds = _creation.TurnPathBuilds;
        _sm.Tick(Ctx(-58.9), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.SameAs(again), "and kept from then on");
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(builds));
        });
    }

    [Test]
    public void A_refused_manual_U_turn_does_not_leave_the_automatic_turn_planned_before_it()
    {
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3);
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(-58), guidance, turn);
        Assert.That(turn.TurnPath, Is.Not.Null, "the scenario: at 42° the automatic turn is planned");

        ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23;
        var effects = _sm.TriggerManual(turnLeft: true, isAutoSteerEngaged: true, Ctx(-58.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(effects.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter"));
            Assert.That(turn.TurnPath, Is.Null, "the automatic turn planned at 42° goes with the refusal");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False);
            Assert.That(effects.SyncTurnPathToMap, Is.True, "the map lets go of the path");
        });
    }

    [Test]
    public void A_turn_being_driven_is_not_dropped_when_the_steering_changes()
    {
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3);
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(-58), guidance, turn);
        var planned = turn.TurnPath;
        Assert.That(planned, Is.Not.Null, "the scenario: at 42° the turn is planned");

        // Drive on along the pass until the turn starts.
        double n = -58;
        for (int i = 0; i < 400 && !turn.IsExecuting; i++) _sm.Tick(Ctx(n -= 0.3), guidance, turn);
        Assert.That(turn.IsExecuting, Is.True, "the scenario: the turn is started on its entry leg");
        var driven = turn.TurnPath;

        // Planning a turn again in its arc could whip the steering: a turn started is left as it is.
        ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23;
        _sm.Tick(Ctx(n - 0.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.SameAs(driven));
            Assert.That(turn.IsExecuting, Is.True);
        });
    }

    // Sourcery on fork #574: the settings are changed from another thread (a screen), and a turn takes up to a
    // quarter of a second to build. A turn was stamped with the steering as it was once it was built, so one built
    // while a setting changed was kept as made for the new setting.
    [Test]
    public void A_turn_built_while_Max_Steer_Angle_was_set_lower_is_not_kept()
    {
        var planner = new AtFirstLine<YouTurnCreationService>();
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3, planner);
        var (guidance, turn) = OnPass0();
        planner.Arm(() => ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23);

        _sm.Tick(Ctx(-58), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(planner.Ran, Is.True, "the scenario: Max Steer Angle set down to 23° while the turn was built");
            Assert.That(_creation.TurnPathBuilds, Is.GreaterThan(0), "the scenario: a turn was built in that cycle");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False);
        });

        var effects = _sm.Tick(Ctx(-58.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null, "the turn built for 42° is not kept at 23°");
            Assert.That(effects.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter than AutoSteer steers this tractor"));
        });
    }

    [Test]
    public void A_turn_built_while_the_radius_was_changed_is_planned_again_for_the_new_radius()
    {
        var planner = new AtFirstLine<YouTurnCreationService>();
        SetUp(maxSteerAngle: 23, uTurnRadius: 7.7, planner);
        var (guidance, turn) = OnPass0();
        planner.Arm(() => ConfigurationStore.Instance.Guidance.UTurnRadius = 8.5);

        _sm.Tick(Ctx(-58), guidance, turn);
        Assert.That(planner.Ran, Is.True, "the scenario: the radius set to 8.5 m while the turn was built");
        var builtMeanwhile = turn.TurnPath;
        int builds = _creation.TurnPathBuilds;

        _sm.Tick(Ctx(-58.3), guidance, turn);
        var again = turn.TurnPath;
        Assert.Multiple(() =>
        {
            Assert.That(again, Is.Not.Null, "a turn at 8.5 m fits here");
            Assert.That(again, Is.Not.SameAs(builtMeanwhile), "planned again, with the radius as it is now");
            Assert.That(_creation.TurnPathBuilds, Is.GreaterThan(builds));
        });

        builds = _creation.TurnPathBuilds;
        _sm.Tick(Ctx(-58.6), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.SameAs(again), "and kept from then on");
            Assert.That(_creation.TurnPathBuilds, Is.EqualTo(builds));
        });
    }

    // Planned late, a turn starts in the cycle it is built in, and a turn being driven is left alone: the steering
    // is looked at once more as it starts.
    [Test]
    public void A_turn_built_while_a_setting_changed_is_not_started_in_that_cycle()
    {
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3);
        var (guidance, turn) = OnPass0();
        _sm.Tick(Ctx(LateOnThePass), guidance, turn);
        Assert.That(turn.IsExecuting, Is.True, "the scenario: planned this late, the turn starts in the cycle it is built in");

        var planner = new AtFirstLine<YouTurnCreationService>();
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3, planner);
        (guidance, turn) = OnPass0();
        planner.Arm(() => ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23);
        var effects = _sm.Tick(Ctx(LateOnThePass), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(planner.Ran, Is.True, "the scenario: Max Steer Angle set down to 23° while the turn was built");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False, "not started for a steering it was not made for");
            Assert.That(turn.TurnPath, Is.Null, "and not left planned");
            Assert.That(effects.SyncTurnPathToMap, Is.True, "the map lets go of the path");
        });

        var next = _sm.Tick(Ctx(LateOnThePass - 0.3), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(turn.TurnPath, Is.Null);
            Assert.That(turn.IsExecuting, Is.False);
            Assert.That(next.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter than AutoSteer steers this tractor"));
        });
    }

    // 11.5 m before the turn line: the entry leg of the turn built from there begins at -86, behind the tractor.
    private const double LateOnThePass = -86.5;

    [Test]
    public void A_manual_U_turn_made_while_a_setting_changed_is_not_started()
    {
        var planner = new AtFirstLine<YouTurnCreationService>();
        var pathing = new AtFirstLine<YouTurnPathingService>();
        SetUp(maxSteerAngle: 42, uTurnRadius: 4.3, planner, pathing);
        var (guidance, turn) = OnPass0();
        bool changed = false;
        void SetLower()
        {
            if (changed) return;
            changed = true;
            ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23;
        }
        planner.Arm(SetLower);
        pathing.Arm(SetLower);

        var effects = _sm.TriggerManual(turnLeft: true, isAutoSteerEngaged: true, Ctx(-20), guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True, "the scenario: Max Steer Angle set down to 23° after the press was checked");
            Assert.That(turn.TurnPath, Is.Null, "no turn checked at 42° is started at 23°");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False);
            Assert.That(effects.TellOperator, Is.True);
            Assert.That(effects.StatusMessage, Is.EqualTo("The U-turn settings changed as the turn was made - press the U-turn button again"));
        });

        var again = _sm.TriggerManual(turnLeft: true, isAutoSteerEngaged: true, Ctx(-20.3), guidance, turn);
        Assert.That(again.StatusMessage, Does.StartWith("No U-turn: the U-turn radius of 4.3 m is tighter than AutoSteer steers this tractor"),
            "pressed again, it is refused for the steering as it is now");
    }

    // The planned arc already behind the tractor, the turn is made from where the tractor is and starts at once.
    [Test]
    public void A_turn_from_here_made_while_a_setting_changed_is_not_started()
    {
        (GuidanceWorkingState Guidance, YouTurnWorkingState Turn, YouTurnStateMachine.TickContext PastTheArc) Planned(
            ILogger<YouTurnCreationService>? plannerLog)
        {
            // A soft fence 12 m past the turn line: room to turn from past where the planned arc begins.
            SetUp(maxSteerAngle: 42, uTurnRadius: 4.3, plannerLog, fromBoundary: 12, hardFence: false);
            var (guidance, turn) = OnPass0();
            _sm.Tick(Ctx(-58), guidance, turn);
            Assert.That(turn.TurnPath, Is.Not.Null, "the scenario: the turn is planned");
            var arc = turn.ArcStart ?? turn.TurnPath![0];
            // 2 m beside the pass on the side away from the turn, a metre past where the arc begins.
            double away = turn.TurnPath![^1].Easting > PassX(0) ? -2 : 2;
            return (guidance, turn, Ctx(arc.Northing - 1, away));
        }

        var (guidance, turn, pastTheArc) = Planned(null);
        var started = _sm.Tick(pastTheArc, guidance, turn);
        Assert.That(turn.IsExecuting, Is.True, $"the scenario: the turn is made from here and started (\"{started.StatusMessage}\")");
        Assert.That(started.StatusMessage, Does.Contain("from here"));

        var planner = new AtFirstLine<YouTurnCreationService>();
        (guidance, turn, pastTheArc) = Planned(planner);
        planner.Arm(() => ConfigurationStore.Instance.Vehicle.MaxSteerAngle = 23);
        var effects = _sm.Tick(pastTheArc, guidance, turn);
        Assert.Multiple(() =>
        {
            Assert.That(planner.Ran, Is.True, "the scenario: Max Steer Angle set down to 23° while the turn from here was made");
            Assert.That(turn.IsTriggered || turn.IsExecuting, Is.False, "not started for a steering it was not made for");
            Assert.That(turn.TurnPath, Is.Null, "and the turn planned at 42° is dropped");
            Assert.That(effects.SyncTurnPathToMap, Is.True);
        });
    }

    [Test]
    public void A_radius_that_is_no_number_refuses_nothing()
    {
        var vehicle = new VehicleConfig { Wheelbase = 2.7, MaxSteerAngle = 23 };
        Assert.That(YouTurnStateMachine.RadiusTighterThanSteered(vehicle, double.NaN), Is.Null);
    }
}
