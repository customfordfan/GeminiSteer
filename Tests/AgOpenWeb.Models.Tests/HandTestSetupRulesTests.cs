// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.HandTests;
using JobRecord = AgOpenWeb.Models.Job.Job;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The rules a hand test's setup follows that need no app (<see cref="HandTestSetupRules"/>, Docs/HAND_TESTS.md): when
/// it holds off changing things, whether the job open is the one it started, and what it writes only in a copy. Fork
/// only; Sourcery's review of fork #433.
/// </summary>
public class HandTestSetupRulesTests
{
    [TestCase(false, false, false, 0.0, HandTestHold.None)]
    [TestCase(false, false, false, 1.0, HandTestHold.None)]
    [TestCase(false, false, false, 1.5, HandTestHold.Moving)]
    [TestCase(false, false, true, 8.0, HandTestHold.None)]          // the simulator's speed is the operator's to set
    [TestCase(true, false, true, 0.0, HandTestHold.AutoSteerOn)]    // AutoSteer on: never, simulator or not, standing or not
    [TestCase(true, false, false, 6.0, HandTestHold.AutoSteerOn)]
    [TestCase(true, true, true, 0.0, HandTestHold.AutoSteerOn)]
    [TestCase(false, true, true, 0.0, HandTestHold.SteeringDriven)] // Bench, Free Drive or the steer wizard (Sourcery on fork #406)
    [TestCase(false, true, false, 0.0, HandTestHold.SteeringDriven)]
    [TestCase(false, true, false, 6.0, HandTestHold.SteeringDriven)]
    public void The_setup_holds_off_while_AutoSteer_is_on_or_a_real_tractor_moves(bool autoSteer, bool driven, bool simulator, double kmh, HandTestHold expected)
    {
        Assert.That(HandTestSetupRules.HoldFor(autoSteer, driven, simulator, kmh), Is.EqualTo(expected));
    }

    [Test]
    public void A_new_jobs_name_says_the_test_and_the_second_it_was_asked()
    {
        Assert.That(HandTestSetupRules.NewJobName(212, new DateTime(2026, 12, 4, 17, 5, 9)), Is.EqualTo("Hand test 212 2026-12-04 17-05-09"));
    }

    private static readonly Guid Before = Guid.NewGuid();
    private const string Asked = "Hand test 212 2026-12-04 17-05-09";

    private static JobRecord Job(string task, string field = "Eucaliptal - tests", Guid? id = null) =>
        new() { Id = id ?? Guid.NewGuid(), FieldName = field, TaskName = task };

    [Test]
    public void The_job_asked_for_is_the_one_by_its_name_in_its_field_and_not_the_one_before()
    {
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked), "Eucaliptal - tests", Asked, Before), Is.True);
        // A job of that name was there already: the job service adds a number.
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked + "_2"), "Eucaliptal - tests", Asked, Before), Is.True);
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked + "_12"), "Eucaliptal - tests", Asked, Before), Is.True);
    }

    [Test]
    public void Another_job_started_in_the_field_meanwhile_is_not_the_one_asked_for()
    {
        // Started by a screen or by hand while the test's job was on its way: the test would run on its painting.
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job("Spraying 2026-12-04"), "Eucaliptal - tests", Asked, Before), Is.False);
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked + "_x"), "Eucaliptal - tests", Asked, Before), Is.False);
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked + "_"), "Eucaliptal - tests", Asked, Before), Is.False);
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked + "2"), "Eucaliptal - tests", Asked, Before), Is.False);
        // In another field, the job active before, none, or nothing asked.
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked, field: "Eucaliptal"), "Eucaliptal - tests", Asked, Before), Is.False);
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(Asked, id: Before), "Eucaliptal - tests", Asked, Before), Is.False);
        Assert.That(HandTestSetupRules.IsTheJobAsked(null, "Eucaliptal - tests", Asked, Before), Is.False);
        Assert.That(HandTestSetupRules.IsTheJobAsked(Job(""), "Eucaliptal - tests", "", Before), Is.False);
    }

    private static HandTestSetup Setup(string copy, bool newJob = false, HandTestSkip? skip = null, bool obstacle = false, bool track = false) =>
        new(Array.Empty<HandTestNeed>(), "", "", "Eucaliptal", copy,
            obstacle ? new[] { new HandTestObstacle("Tree", new[] { (0.0, 0.0), (5.0, 0.0), (5.0, 5.0) }, null, ObstacleLevel.Hard, ObstacleAction.Turn) } : Array.Empty<HandTestObstacle>(),
            track ? new[] { new HandTestTrack("Straight", new[] { (0.0, 0.0), (0.0, 100.0) }) } : Array.Empty<HandTestTrack>(),
            "")
        { NewJob = newJob, Skip = skip };

    [Test]
    public void A_setup_made_without_the_pack_reader_names_what_it_would_write_in_a_real_field()
    {
        // The pack reader refuses these; a setup can be built without it, and the app asks again before anything.
        Assert.That(Setup("", newJob: true).NeedsACopyFor, Is.EqualTo("a new job"));
        Assert.That(Setup("", skip: new HandTestSkip(HandTestSkipMode.Alternative, 1)).NeedsACopyFor, Is.EqualTo("the U-turn skip"));
        Assert.That(Setup("", obstacle: true).NeedsACopyFor, Is.EqualTo("obstacles"));
        Assert.That(Setup("", track: true).NeedsACopyFor, Is.EqualTo("tracks"));
        Assert.That(Setup("").NeedsACopyFor, Is.Null);
        Assert.That(Setup("Eucaliptal - tests", newJob: true, skip: new HandTestSkip(HandTestSkipMode.Normal, 0), obstacle: true, track: true).NeedsACopyFor, Is.Null);
    }
}
