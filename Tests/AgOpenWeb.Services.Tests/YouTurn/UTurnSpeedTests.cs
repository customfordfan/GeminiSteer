// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.YouTurn;

/// <summary>
/// The model a planned U-turn is driven in at a speed (<see cref="UTurnSpeed"/>) and the warning that reads it
/// (<see cref="UTurnSpeedWarning"/>), on a turn drawn by hand: 10 m north on the pass, a half circle of 4.5 m to the
/// right, 10 m south on the next pass 12 m over. The closed-loop rig holds the whole chain
/// (<see cref="UTurnSpeedRigTests"/>). Fork only.
/// </summary>
[TestFixture]
public class UTurnSpeedTests
{
    private static List<Vec3> Turn(double radius = 4.5)
    {
        var path = new List<Vec3>();
        for (double n = 0; n < 10; n += 0.25) path.Add(new Vec3(0, n, 0));
        for (double a = 0; a <= Math.PI + 1e-9; a += 0.25 / radius)
            path.Add(new Vec3(radius - radius * Math.Cos(a), 10 + radius * Math.Sin(a), a));
        for (double n = 10; n >= 0; n -= 0.25) path.Add(new Vec3(2 * radius, n, Math.PI));
        return path;
    }

    private static readonly ConfigurationStore Store = new();

    private static double LookAhead(double kmh, double xte) => GoalLookAheadDistance.For(Store, kmh, xte);

    // The look-ahead settings are the store's, so the warning's drives (steered by them) are the ones Run makes with LookAhead.
    private static UTurnSpeed.Tractor Tractor(double wheelDegS) =>
        new(3.0, 35, wheelDegS, false, Store.Guidance.StanleyHeadingErrorGain, Store.Guidance.StanleyDistanceErrorGain,
            Store.Guidance.UTurnCompensation, Store.Guidance.UTurnStyle,
            new UTurnSpeed.LookAheadSettings(Store.Guidance.GoalPointLookAheadHold, Store.Guidance.GoalPointAcquireFactor,
                Store.Guidance.GoalPointLookAheadMult, Store.Guidance.MinLookAheadDistance));

    private static UTurnSpeed.Drive Run(double kmh, double wheelDegS, List<Vec3>? path = null) =>
        UTurnSpeed.Run(path ?? Turn(), kmh, Tractor(wheelDegS), LookAhead, new YouTurnGuidanceService(), new YouTurnGuidanceInput());

    [Test]
    public void Driven_slowly_with_quick_wheels_the_turn_is_driven_well()
    {
        var d = Run(6, 25);
        Assert.That(d.Lost, Is.False);
        Assert.That(d.Wide, Is.LessThan(0.2), "no further than the turn");
        Assert.That(d.LandOff, Is.LessThan(0.2), "onto the next pass");
        Assert.That(d.Fine(UTurnSpeed.Room(2)), Is.True);
    }

    [Test]
    public void Slow_wheels_go_wide_and_the_more_so_the_faster()
    {
        double at10 = Run(10, 12).Wide, at14 = Run(14, 12).Wide;
        Assert.That(at14, Is.GreaterThan(at10 + 0.3), $"12°/s: {at10:F2} m past the turn at 10 km/h, {at14:F2} m at 14");
        Assert.That(at14, Is.GreaterThan(1.0));
        Assert.That(Run(14, 25).Wide, Is.LessThan(at14 - 0.5), "quicker wheels go less wide");
    }

    [Test]
    public void The_safe_speed_is_the_fastest_whole_km_h_driven_well()
    {
        Assert.That(UTurnSpeed.SafeKmh(v => v <= 9, 12.4), Is.EqualTo(9));
        Assert.That(UTurnSpeed.SafeKmh(_ => false, 12.4), Is.EqualTo(0), "none from 2 km/h");
        Assert.That(UTurnSpeed.SafeKmh(_ => true, 12.4), Is.EqualTo(12), "below the speed asked");
    }

    [Test]
    public void The_room_past_the_turn_and_a_wheel_speed_never_measured()
    {
        Assert.That(UTurnSpeed.Room(2), Is.EqualTo(1.9).Within(1e-9), "the U-turn distance from boundary less the reserve");
        Assert.That(UTurnSpeed.Room(0), Is.EqualTo(UTurnSpeed.MinRoom));
        Assert.That((Tractor(0).WheelSpeed, Tractor(0).WheelSpeedKnown), Is.EqualTo((UTurnSpeed.UnmeasuredWheelSpeedDegS, false)));
        Assert.That((Tractor(24).WheelSpeed, Tractor(24).WheelSpeedKnown), Is.EqualTo((24.0, true)));
    }

    [Test]
    public void The_warning_is_given_once_within_the_lead_and_again_on_another_pass()
    {
        var w = new UTurnSpeedWarning();
        var path = Turn();
        var track = new object();
        UTurnSpeedWarning.Warning? At(double n, int pass = 0) =>
            w.Check(track, pass, true, path, 0, n, 0, 14, Tractor(12), 2);

        // 14 km/h: the lead is 8 s (31 m).
        Assert.That(At(-40), Is.Null, "40 m before the turn: not yet");
        var told = At(-25);
        Assert.That(told, Is.Not.Null, "within the lead");
        Assert.That(told!.Value.SafeKmh, Is.InRange(2, 13));
        Assert.That(told.Value.Notice, Is.EqualTo($"Slow down to {told.Value.SafeKmh} km/h for the U-turn"));
        Assert.That(told.Value.LogLine, Does.Contain("wheels 12°/s").And.Contain("past the turn"));
        Assert.That(At(-10), Is.Null, "told once at this end");
        Assert.That(At(-25, pass: 1), Is.Not.Null, "the next pass's end is told again");
    }

    [Test]
    public void Slow_enough_nothing_is_said()
    {
        var w = new UTurnSpeedWarning();
        Assert.That(w.Check(new object(), 0, true, Turn(), 0, -20, 0, 6, Tractor(12), 2), Is.Null);
    }

    [Test]
    public void A_tractor_under_the_lowest_speed_or_a_K_turn_is_not_driven_in_the_model()
    {
        var w = new UTurnSpeedWarning();
        // Under 2 km/h the model's time (three times the turn's) grows without end, for nothing to warn about.
        Assert.That(w.Check(new object(), 0, true, Turn(), 0, -10, 0, 1.5, Tractor(12), 2), Is.Null);
        // A K-turn backs up in the middle, which the model does not drive.
        var kTurn = Tractor(12) with { UTurnStyle = (int)YouTurnType.KStyle };
        Assert.That(w.Check(new object(), 0, true, Turn(), 0, -25, 0, 14, kTurn, 2), Is.Null);
        Assert.That(w.DrivesRun, Is.Zero);
    }

    [Test]
    public void A_turn_the_planner_made_is_looked_at_with_a_K_turn_kept_in_the_profile()
    {
        // The U-turn style is hidden while the planner makes the turns, and a profile can still hold a K-turn. A
        // planner turn has no style as it is steered, so the model drives it (Sourcery on fork #675).
        var c = new ConfigurationStore();
        c.Guidance.UTurnStyle = (int)YouTurnType.KStyle;
        Assert.That(UTurnSpeed.TractorOf(c).IsKTurn, Is.True, "the method before the planner: a K-turn");
        Assert.That(UTurnSpeed.TractorOf(c, plannerTurn: true).IsKTurn, Is.False, "a planner turn: no style");
        Assert.That(UTurnSpeed.TractorOf(c, plannerTurn: true) with { UTurnStyle = c.Guidance.UTurnStyle },
            Is.EqualTo(UTurnSpeed.TractorOf(c)), "nothing else changes");

        var w = new UTurnSpeedWarning();
        var planned = Tractor(12) with { UTurnStyle = UTurnSpeed.TractorOf(c, plannerTurn: true).UTurnStyle };
        Assert.That(w.Check(new object(), 0, true, Turn(), 0, -25, 0, 14, planned, 2), Is.Not.Null,
            "too fast for the turn: told");
    }

    [Test]
    public void A_changed_look_ahead_drives_the_turn_again()
    {
        var w = new UTurnSpeedWarning();
        var path = Turn();
        var track = new object();
        var tractor = Tractor(12) with { LookAhead = new UTurnSpeed.LookAheadSettings(4, 0.75, 1, 2) };
        Assert.That(w.Check(track, 0, true, path, 0, -25, 0, 14, tractor, 2), Is.Not.Null);
        int runs = w.DrivesRun;
        Assert.That(w.Check(track, 0, true, path, 0, -24, 0, 14, tractor, 2), Is.Null, "told once");
        Assert.That(w.DrivesRun, Is.EqualTo(runs), "the same settings: the drives kept");
        w.Check(track, 0, true, path, 0, -23, 0, 14, tractor with { LookAhead = new UTurnSpeed.LookAheadSettings(3, 0.75, 1, 2) }, 2);
        Assert.That(w.DrivesRun, Is.GreaterThan(runs), "another look-ahead: driven again");
    }

    [Test]
    public void A_turn_planned_again_at_the_same_end_is_told_only_for_a_slower_speed()
    {
        var w = new UTurnSpeedWarning();
        var track = new object();
        var told = w.Check(track, 0, true, Turn(), 0, -25, 0, 14, Tractor(12), 2);
        Assert.That(told, Is.Not.Null);
        Assert.That(w.Check(track, 0, true, Turn(), 0, -24, 0, 14, Tractor(12), 2), Is.Null,
            "the same turn planned again (a new path): not told again");
        var tighter = Turn(2.5);
        int tighterSafe = UTurnSpeed.SafeKmh(v => Run(v, 12, tighter).Fine(UTurnSpeed.Room(2)), 14);
        Assert.That(tighterSafe, Is.LessThan(told!.Value.SafeKmh), "the tighter turn asks for a slower speed");
        var again = w.Check(track, 0, true, tighter, 0, -23, 0, 14, Tractor(12), 2);
        Assert.That(again, Is.Not.Null, "a turn planned again that asks for a slower speed is told");
        Assert.That(again!.Value.SafeKmh, Is.EqualTo(tighterSafe));
    }

    [Test]
    public void The_safe_speed_told_is_the_fastest_whole_km_h_at_or_below_the_speed()
    {
        // At every speed from 6 to 16 km/h: no warning when the turn is driven well at the speed (its half km/h) or at
        // a whole km/h within the tolerance below it; else the fastest whole km/h at or below the speed driven well.
        var fine = new Dictionary<double, bool>();
        bool Fine(double kmh) => fine.TryGetValue(kmh, out var f) ? f : fine[kmh] = Run(kmh, 12).Fine(UTurnSpeed.Room(2));
        bool caught = false;
        for (int tenths = 60; tenths <= 160; tenths++)
        {
            double kmh = tenths / 10.0, bucket = Math.Round(kmh * 2) / 2;
            int whole = (int)Math.Floor(kmh), safe = 0;
            for (int s = whole; s >= UTurnSpeed.LowestKmh && safe == 0; s--) if (Fine(s)) safe = s;
            bool warn = !Fine(bucket) && !(safe > 0 && kmh <= safe + UTurnSpeedWarning.ToleranceKmh);
            var told = new UTurnSpeedWarning().Check(new object(), 0, true, Turn(), 0, -20, 0, kmh, Tractor(12), 2);
            Assert.That(told.HasValue, Is.EqualTo(warn), $"{kmh:F1} km/h");
            if (warn) Assert.That(told!.Value.SafeKmh, Is.EqualTo(safe), $"{kmh:F1} km/h");
            // The case a search from the speed less the tolerance got wrong: the whole km/h just below is driven well.
            caught |= !Fine(bucket) && kmh - whole < UTurnSpeedWarning.ToleranceKmh && Fine(whole);
        }
        Assert.That(caught, Is.True, "the sweep holds a speed just above a whole km/h driven well");
    }

    [Test]
    public void A_bend_and_a_U_turn_told_in_one_cycle_are_both_told()
    {
        Assert.That(GuidanceStep.JoinNotices(null, "Slow down to 9 km/h for the U-turn"), Is.EqualTo("Slow down to 9 km/h for the U-turn"));
        Assert.That(GuidanceStep.JoinNotices("Slow down to 8 km/h for the bend round Inner 2", "Slow down to 9 km/h for the U-turn"),
            Is.EqualTo("Slow down to 8 km/h for the bend round Inner 2. Slow down to 9 km/h for the U-turn"));
    }

    [Test]
    public void The_drives_are_steered_with_the_look_ahead_they_are_kept_by()
    {
        // One set of settings for both: the look-ahead the drives are steered with is worked out from the tractor's
        // settings, which the drives are kept by (a separate look-ahead could drift from them; Sourcery on fork #462).
        Assert.That(Tractor(12).LookAhead.At(9, 0.25), Is.EqualTo(LookAhead(9, 0.25)).Within(1e-12), "the guidance's own look-ahead");
        var quick = Tractor(12) with { LookAhead = new UTurnSpeed.LookAheadSettings(1, 0.75, 1, 1) };
        var slow = Tractor(12) with { LookAhead = new UTurnSpeed.LookAheadSettings(6, 0.75, 1, 4) };
        foreach (var tractor in new[] { quick, slow })
        {
            var told = new UTurnSpeedWarning().Check(new object(), 0, true, Turn(), 0, -25, 0, 14, tractor, 2);
            Assert.That(told, Is.Not.Null);
            var drive = UTurnSpeed.Run(Turn(), 14, tractor, tractor.LookAhead.At, new YouTurnGuidanceService(), new YouTurnGuidanceInput());
            Assert.That(told!.Value.Drive, Is.EqualTo(drive), $"look-ahead hold {tractor.LookAhead.Hold}");
        }
        Assert.That(UTurnSpeed.Run(Turn(), 14, quick, quick.LookAhead.At, new YouTurnGuidanceService(), new YouTurnGuidanceInput()),
            Is.Not.EqualTo(UTurnSpeed.Run(Turn(), 14, slow, slow.LookAhead.At, new YouTurnGuidanceService(), new YouTurnGuidanceInput())),
            "the settings change the drive");
    }

    [Test]
    public void A_U_turn_end_forgotten_is_told_again()
    {
        var w = new UTurnSpeedWarning();
        var track = new object();
        Assert.That(w.Check(track, 0, true, Turn(), 0, -25, 0, 14, Tractor(12), 2), Is.Not.Null);
        Assert.That(w.Check(track, 0, true, Turn(), 0, -24, 0, 14, Tractor(12), 2), Is.Null, "told once at this end");
        w.Forget(); // the cycle that found it took AutoSteer off: nothing was said
        Assert.That(w.Check(track, 0, true, Turn(), 0, -23, 0, 14, Tractor(12), 2), Is.Not.Null, "told again");
    }

    private static GuidanceStep Step(IAudioService audio, ILogger logger) =>
        new(Store, Substitute.For<ITrackGuidanceService>(), new YouTurnGuidanceService(),
            Substitute.For<IAutoSteerService>(), logger, audio, new GoAroundPasses(Store, new PolygonOffsetService()));

    // The step's log lines, so a warning dropped is seen not to be logged.
    private sealed class LinesLogger : ILogger
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    [Test]
    public void A_cycle_that_takes_AutoSteer_off_says_nothing_of_slowing_down()
    {
        // A bend (or a U-turn) found too fast in a cycle that then takes AutoSteer off (the end of a curve, a pass
        // that does not fit ahead, a guard further on): no notice, no sound, no log line (Sourcery on fork #462).
        // The log is read, not thrown away, so a warning logged before it is dropped would show (Sourcery on fork #508).
        var audio = Substitute.For<IAudioService>();
        var log = new LinesLogger();
        var step = Step(audio, log);

        step.AddSlowDown("Slow down to 8 km/h for the bend round Inner 2", "[Go around] Bend round Inner 2");
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: false), Is.Null);
        audio.DidNotReceive().Play(Arg.Any<SoundEffect>());
        Assert.That(log.Lines, Is.Empty, "nothing logged");
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: true), Is.Null, "dropped, not kept for the next cycle");
        Assert.That(log.Lines, Is.Empty, "nor logged later");

        step.AddSlowDown("Slow down to 8 km/h for the bend round Inner 2", "[Go around] Bend round Inner 2");
        step.AddSlowDown("Slow down to 9 km/h for the U-turn", "[U-turn] U-turn 20 m ahead");
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: true),
            Is.EqualTo("Slow down to 8 km/h for the bend round Inner 2. Slow down to 9 km/h for the U-turn"));
        audio.Received(1).Play(SoundEffect.GoAroundSlowDown);
        Assert.That(log.Lines, Is.EqualTo(new[] { "[Go around] Bend round Inner 2", "[U-turn] U-turn 20 m ahead" }));
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: true), Is.Null, "told once");
    }

    [Test]
    public void A_U_turn_told_is_told_again_after_a_cycle_with_AutoSteer_off_and_no_warning()
    {
        // Told, then AutoSteer off and on again before the turn: the cycles with it off found no warning (told once
        // already), and the told state kept the turn quiet when it went on again (Sourcery on fork #508).
        var step = Step(Substitute.For<IAudioService>(), new LinesLogger());
        var w = step.UTurnSpeedWarning;
        var track = new object();
        Assert.That(w.Check(track, 0, true, Turn(), 0, -25, 0, 14, Tractor(12), 2), Is.Not.Null);
        Assert.That(w.Check(track, 0, true, Turn(), 0, -24, 0, 14, Tractor(12), 2), Is.Null, "told once at this end");
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: true), Is.Null, "a cycle with AutoSteer on and nothing new");
        Assert.That(w.Check(track, 0, true, Turn(), 0, -23.5, 0, 14, Tractor(12), 2), Is.Null, "still told once");
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: false), Is.Null, "a cycle with AutoSteer off, no warning found");
        Assert.That(w.Check(track, 0, true, Turn(), 0, -23, 0, 14, Tractor(12), 2), Is.Not.Null, "told again");
    }

    [Test]
    public void A_warning_left_by_a_cycle_that_failed_is_never_told_late()
    {
        // A cycle found the warning and threw before its end (the pipeline logs it and goes on): the next cycle's
        // start drops it, nothing is said or logged, and it is told again while it still holds (Sourcery on fork #508).
        var audio = Substitute.For<IAudioService>();
        var log = new LinesLogger();
        var step = Step(audio, log);
        var w = step.UTurnSpeedWarning;
        var track = new object();
        var found = w.Check(track, 0, true, Turn(), 0, -25, 0, 14, Tractor(12), 2);
        Assert.That(found, Is.Not.Null);
        step.AddSlowDown(found!.Value.Notice, "[U-turn] " + found.Value.LogLine);

        step.DropUntoldSlowDown(); // the next cycle starts
        Assert.That(step.TakeSlowDownNotice(autoSteerOn: true), Is.Null, "not told late");
        audio.DidNotReceive().Play(Arg.Any<SoundEffect>());
        Assert.That(log.Lines, Is.Empty);
        Assert.That(w.Check(track, 0, true, Turn(), 0, -24, 0, 14, Tractor(12), 2), Is.Not.Null, "told again: nothing was said");

        step.DropUntoldSlowDown(); // nothing staged: nothing forgotten
        Assert.That(w.Check(track, 0, true, Turn(), 0, -23, 0, 14, Tractor(12), 2), Is.Null, "told once");
    }

    [Test]
    public void Not_measured_the_log_says_so()
    {
        var w = new UTurnSpeedWarning();
        var told = w.Check(new object(), 0, true, Turn(), 0, -20, 0, 14, Tractor(0), 0.3); // 15°/s goes 0.25 m past it
        Assert.That(told, Is.Not.Null);
        Assert.That(told!.Value.LogLine, Does.Contain("wheels 15°/s (not measured"));
    }
}
