// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Tests.YouTurn;
using AgOpenWeb.Services.YouTurn.Planner;

namespace AgOpenWeb.Services.Tests.Planner;

/// <summary>
/// Automatic U-turns switched off (the U-turn button, a screen) while a U-turn is driven: the turn is finished onto the
/// next pass with AutoSteer on, and no other is planned (Chris, 23 Dec 2026: two functions, related but separate). The
/// switch dropped the turn, and as the pass worked moves on only when a turn completes (#588) the line went back to the
/// pass the turn had left: the beta robot (Quinta Torta, 22 Dec 2026) pressed the button in two planner turns to passes
/// 15 and 19 over, and AutoSteer steered the tractor back 83 m and 125 m. A turn planned and not yet driven is dropped,
/// as before. Through the app's GPS pipeline, with the planner (<see cref="PlannedTurnRig"/>) and with the method before
/// it (<see cref="ObstacleScenarioRig"/>).
/// </summary>
[TestFixture]
public class UTurnSwitchedOffInTurnTests
{
    private static PlannedTurnRig OnPassBeforeItsEnd(string fence = "soft")
    {
        var rig = new PlannedTurnRig(PlannerCorpus.Cases().Single(c => c.Id == $"Olival|AB 159 deg|6m-r6|{fence}|normal"));
        var start = rig.Planner!.Stretches(-6)[^1];
        Assume.That(start.EndAhead(Along.WithTrack).Cause, Is.EqualTo(EndCause.Fence));
        rig.PutOn(-6, start.Entry(Along.WithTrack) + 5, Along.WithTrack);
        return rig;
    }

    [TestCase("soft", 0, TestName = "Switched_off_as_the_turn_starts_it_is_finished")]
    [TestCase("soft", 40, TestName = "Switched_off_part_way_round_the_turn_is_finished")]
    [TestCase("hard", 40, TestName = "Switched_off_part_way_round_at_a_hard_fence_the_turn_is_finished")]
    public void Switched_off_in_a_turn_being_driven_it_is_finished_with_AutoSteer_on(string fence, int fixesIn)
    {
        using var rig = OnPassBeforeItsEnd(fence);
        Assert.That(rig.DriveUntil(r => r.YouTurn?.IsExecuting == true, 4000), Is.True, "the turn is driven");
        for (int i = 0; i < fixesIn; i++) rig.Fix();
        Assume.That(rig.Last!.YouTurn?.IsExecuting, Is.True, "still in the turn");

        rig.Pipeline.SetYouTurnEnabled(false);
        bool finished = rig.DriveUntil(r => r.YouTurn?.IsExecuting != true, 600);

        Assert.Multiple(() =>
        {
            Assert.That(finished, Is.True, "the turn ends");
            Assert.That(rig.AutoSteerOn, Is.True, $"AutoSteer stays on in the turn ({rig.Last!.DisengageReason})");
            Assert.That(rig.Turns, Has.Count.EqualTo(1), "driven to its end, not dropped");
            Assert.That(rig.Last!.Guidance!.HowManyPathsAway, Is.EqualTo(-7), "on the next pass, not back on the one left");
        });

        // Along the new pass: on it, and no turn planned at its far end while the switch is off.
        double worst = 0;
        for (int i = 0; i < 400 && rig.AutoSteerOn; i++)
        {
            rig.Fix();
            Assert.That(rig.Last!.YouTurn?.TurnPath, Is.Null, "no further turn is planned");
            if (i >= 100) worst = Math.Max(worst, Math.Abs(rig.Last.Guidance!.CrossTrackError));
        }
        Assert.That(worst, Is.LessThan(0.1), "on the pass from 25 m after the turn");
    }

    [Test]
    public void Switched_off_with_a_turn_only_planned_it_is_dropped_and_AutoSteer_stays_on()
    {
        using var rig = OnPassBeforeItsEnd();
        Assert.That(rig.DriveUntil(r => r.YouTurn?.TurnPath is { Count: > 2 }, 4000), Is.True, "a turn is planned");
        Assume.That(rig.Last!.YouTurn!.IsExecuting, Is.False, "not yet driven");

        rig.Pipeline.SetYouTurnEnabled(false);
        var r = rig.Fix();

        Assert.Multiple(() =>
        {
            Assert.That(r.YouTurn?.TurnPath, Is.Null, "the turn planned is dropped");
            Assert.That(rig.AutoSteerOn, Is.True, "AutoSteer stays on: the tractor is still on its pass");
        });
    }

    [Test]
    public void AutoSteer_switched_off_after_it_still_drops_the_turn()
    {
        using var rig = OnPassBeforeItsEnd();
        Assert.That(rig.DriveUntil(r => r.YouTurn?.IsExecuting == true, 4000), Is.True, "the turn is driven");
        for (int i = 0; i < 20; i++) rig.Fix();
        rig.Pipeline.SetYouTurnEnabled(false);
        rig.Fix();
        Assume.That(rig.Last!.YouTurn?.IsExecuting, Is.True, "still in the turn");

        rig.Pipeline.SetAutoSteerEngaged(false);
        rig.Fix();
        var r = rig.Fix();

        Assert.That(r.YouTurn?.IsExecuting, Is.Not.True, "the operator took over: no turn is left behind");
    }

    [Test]
    public void With_the_method_before_the_planner_the_turn_is_finished_too()
    {
        // A hard fence 100 m ahead, an 8 m implement on the rear linkage, a 6 m radius.
        using var rig = new ObstacleScenarioRig(UTurnSpeedRigTests.Field(), "rear", 8);
        var c = ConfigurationStore.Instance;
        c.Guidance.UTurnRadius = 6;
        c.Guidance.UTurnDistanceFromBoundary = 2;
        rig.UseTrack(Models.Track.Track.FromABLine("AB", new Vec3(0, -300, 0), new Vec3(0, 300, 0)), 0);
        rig.Place(4, 200, 0);
        rig.Engage();
        rig.DriveUntil(() => rig.Executing && Math.Abs(rig.Heading) > 1);
        Assume.That(rig.Executing && rig.Engaged, Is.True, "well round in the turn");
        int left = rig.Pass;

        rig.Pipeline.SetYouTurnEnabled(false);
        rig.DriveUntil(() => !rig.Executing);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Executing, Is.False, "the turn ends");
            Assert.That(rig.Engaged, Is.True, $"AutoSteer stays on ({rig.KickoutReason})");
            Assert.That(Math.Abs(rig.Pass - left), Is.EqualTo(1), "on the next pass");
        });

        rig.Drive(10);
        Assert.Multiple(() =>
        {
            Assert.That(Math.Abs(rig.CrossTrack), Is.LessThan(0.1), "on the next pass");
            Assert.That(rig.Engaged, Is.True);
            Assert.That(rig.Planned, Is.False, "no further turn is planned");
        });
    }
}
