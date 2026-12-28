// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// #99: the AutoSteer panel edits GuidanceConfig's steering-tuning values directly.
/// </summary>
[TestFixture]
public class GuidanceConfigTests
{
    [TestCase(1.0, 0.0)]
    [TestCase(0.2, -80.0)]  // AgOpenGPS slider minimum
    [TestCase(2.0, 100.0)]  // AgOpenGPS slider maximum
    [TestCase(1.25, 25.0)]
    public void UTurnCompensation_PercentRoundTrips(double multiplier, double percent)
    {
        Assert.That(GuidanceConfig.UTurnCompensationToPercent(multiplier), Is.EqualTo(percent).Within(1e-9));
        Assert.That(GuidanceConfig.UTurnCompensationFromPercent(percent), Is.EqualTo(multiplier).Within(1e-9));
    }

    [Test]
    public void The_distance_from_the_boundary_is_never_negative_and_always_a_number()
    {
        // A negative distance (the settings box takes one) put the turn line outside the fence.
        var store = new ConfigurationStore();
        var g = store.Guidance;
        g.UTurnDistanceFromBoundary = 4.5;
        Assert.That(g.UTurnDistanceFromBoundary, Is.EqualTo(4.5));

        using (var sent = SettingSource.Command(store, "test"))
        {
            g.UTurnDistanceFromBoundary = -3;
            g.UTurnDistanceFromBoundary = double.NaN;
            g.UTurnDistanceFromBoundary = double.NegativeInfinity;
            Assert.That(sent.Refused, Has.Count.EqualTo(3));
        }
        Assert.That(g.UTurnDistanceFromBoundary, Is.EqualTo(4.5), "the value before is kept");
    }

    [Test]
    public void ResetSteeringTuning_RestoresNewProfileDefaults_AndLeavesUTurnGeometry()
    {
        var g = new GuidanceConfig
        {
            IsPurePursuit = false,
            GoalPointLookAheadHold = 9,
            GoalPointLookAheadMult = 2.5,
            PurePursuitIntegralGain = 0.4,
            StanleyDistanceErrorGain = 3,
            StanleyHeadingErrorGain = 3,
            UTurnCompensation = 1.8,
            UTurnRadius = 12,
        };

        g.ResetSteeringTuning();

        Assert.Multiple(() =>
        {
            Assert.That(g.IsPurePursuit, Is.True);
            Assert.That(g.GoalPointLookAheadHold, Is.EqualTo(3.0)); // AgOpenGPS's defaults (checklist 10.7)
            Assert.That(g.GoalPointLookAheadMult, Is.EqualTo(1.5));
            Assert.That(g.PurePursuitIntegralGain, Is.EqualTo(0.0));
            Assert.That(g.StanleyDistanceErrorGain, Is.EqualTo(1.0));
            Assert.That(g.StanleyHeadingErrorGain, Is.EqualTo(1.0));
            Assert.That(g.UTurnCompensation, Is.EqualTo(1.0));
            Assert.That(g.UTurnRadius, Is.EqualTo(12), "Not a steering-tuning value — must be left alone");
        });
    }

    // "NaN" parses as a number; every "gap longer than the setting" test is then false, so a
    // headland gap of any length was driven across. Such a value, or a negative one, is refused and
    // the setting keeps its length (#1099's rule; it was put at 0 before, fork only).
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    [TestCase(double.NegativeInfinity)]
    [TestCase(-5.0)]
    public void A_gap_setting_that_is_no_length_is_refused(double value)
    {
        var store = new ConfigurationStore();
        store.Guidance.UTurnCrossGap = 12;
        using var sent = SettingSource.Command(store, "test");
        store.Guidance.UTurnCrossGap = value;
        Assert.That(store.Guidance.UTurnCrossGap, Is.EqualTo(12.0));
        Assert.That(sent.Refused, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_gap_setting_keeps_a_length()
    {
        var g = new GuidanceConfig { UTurnCrossGap = 12.5 };
        Assert.That(g.UTurnCrossGap, Is.EqualTo(12.5));
    }

    /// <summary>The choice in force from the two flags: 0 the tractor, 1 the exit swung, 2 the whole turn.</summary>
    private static int TrailedChoice(GuidanceConfig g) => !g.UTurnForTrailedTool ? 0 : g.UTurnTrailedOpen ? 2 : 1;

    [Test]
    public void The_trailed_implement_s_turn_choice_is_never_a_third_one_on_the_way_from_one_to_another(
        [Values(0, 1, 2)] int from, [Values(0, 1, 2)] int to)
    {
        // The GPS cycle reads the two flags while a screen sets them: from the tractor to the whole
        // turn, the swung exit alone was in force for a moment, and a turn planned then was that one.
        var g = new GuidanceConfig();
        g.SetUTurnForTrailedTool(from >= 1, from == 2);
        Assert.That(TrailedChoice(g), Is.EqualTo(from));

        var seen = new System.Collections.Generic.List<int>();
        g.PropertyChanged += (_, _) => seen.Add(TrailedChoice(g));
        g.SetUTurnForTrailedTool(to >= 1, to == 2);

        Assert.That(TrailedChoice(g), Is.EqualTo(to));
        Assert.That(g.UTurnTrailedOpen, Is.EqualTo(to == 2), "the whole-turn flag is as asked, the swing on or off");
        Assert.That(seen, Is.All.EqualTo(from).Or.EqualTo(to), "every state on the way");
    }

    [Test]
    public void The_whole_turn_flag_alone_is_kept_as_a_profile_has_it()
    {
        var g = new GuidanceConfig();
        g.SetUTurnForTrailedTool(swingExit: false, wholeTurn: true);
        Assert.That(g.UTurnForTrailedTool, Is.False);
        Assert.That(g.UTurnTrailedOpen, Is.True);
    }
}
