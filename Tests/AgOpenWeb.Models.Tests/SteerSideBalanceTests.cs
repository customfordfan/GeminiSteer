// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Models.Configuration;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>Fork: the left / right steering values (a single-rod cylinder, a valve that opens later one
/// way), kept in the vehicle profile's AutoSteer settings and sent in PGN 251 bytes 10 and 11.</summary>
[TestFixture]
public class SteerSideBalanceTests
{
    [Test]
    public void Both_are_0_by_definition_and_in_a_profile_saved_before_them()
    {
        Assert.That((new AutoSteerConfig().SideBalance, new AutoSteerConfig().SideMinExtra), Is.EqualTo((0, 0)));
        var dto = JsonSerializer.Deserialize<AutoSteerConfigDto>("{}");
        var a = new AutoSteerConfig { SideBalance = 20, SideMinExtra = -8 };
        a.ApplyFromDto(dto!);
        Assert.That((a.SideBalance, a.SideMinExtra), Is.EqualTo((0, 0)));
    }

    [TestCase(33)]
    [TestCase(-18)]
    [TestCase(50)]
    [TestCase(-50)]
    public void Each_within_50_either_side_is_taken(int set)
    {
        var a = new AutoSteerConfig { SideBalance = set, SideMinExtra = set };
        Assert.That((a.SideBalance, a.SideMinExtra), Is.EqualTo((set, set)));
    }

    // Further out, the values keep what they had (#1099's rule; they were held to 50 before).
    [TestCase(80)]
    [TestCase(-120)]
    public void Further_out_both_are_refused_and_kept(int set)
    {
        var store = new ConfigurationStore();
        store.AutoSteer.SideBalance = 12;
        store.AutoSteer.SideMinExtra = -7;
        using var sent = SettingSource.Command(store, "test");
        store.AutoSteer.SideBalance = set;
        store.AutoSteer.SideMinExtra = set;
        Assert.That((store.AutoSteer.SideBalance, store.AutoSteer.SideMinExtra), Is.EqualTo((12, -7)));
        Assert.That(sent.Refused, Has.Count.EqualTo(2));
    }

    [Test]
    public void They_round_trip_through_the_profile_and_go_back_to_0_on_a_reset()
    {
        var a = new AutoSteerConfig { SideBalance = 31, SideMinExtra = -17 };
        var json = JsonSerializer.Serialize(a.ToDto());

        var b = new AutoSteerConfig();
        b.ApplyFromDto(JsonSerializer.Deserialize<AutoSteerConfigDto>(json)!);
        Assert.That((b.SideBalance, b.SideMinExtra), Is.EqualTo((31, -17)));

        b.ResetToDefaults();
        Assert.That((b.SideBalance, b.SideMinExtra), Is.EqualTo((0, 0)));
    }

    // The Gain tab's Minimum To Move Right and Left: MinPwm is the lower (PGN 252), the difference
    // the extra (PGN 251 byte 11), + the right side.
    [TestCase(true, 39, 36, 3, 39, 36)]     // right needs 3 more
    [TestCase(false, 39, 36, -3, 36, 39)]   // left needs 3 more (a Puma: 36 right, 39 left)
    [TestCase(true, 30, 30, -6, 30, 36)]    // right lowered under the left: it is the lower now
    [TestCase(true, 120, 36, 50, 86, 36)]   // held within 50 of the other side
    [TestCase(false, 0, 1, 35, 36, 1)]      // within Min PWM's range, 1 to 200
    public void Each_side_s_minimum_sets_the_lower_one_and_the_difference(
        bool right, int value, int minPwm, int extra, int shownRight, int shownLeft)
    {
        var a = new AutoSteerConfig { MinPwm = 36 };
        a.SetSideMinPwm(right, value);
        Assert.That((a.MinPwm, a.SideMinExtra, a.MinPwmRight, a.MinPwmLeft), Is.EqualTo((minPwm, extra, shownRight, shownLeft)));
    }

    [Test]
    public void Setting_one_side_keeps_the_other()
    {
        var a = new AutoSteerConfig { MinPwm = 36 };
        a.SetSideMinPwm(right: false, 39);
        a.SetSideMinPwm(right: true, 41);
        Assert.That((a.MinPwmRight, a.MinPwmLeft, a.MinPwm, a.SideMinExtra), Is.EqualTo((41, 39, 39, 2)));
        a.SetSideMinPwm(right: true, 39);
        Assert.That((a.MinPwmRight, a.MinPwmLeft, a.MinPwm, a.SideMinExtra), Is.EqualTo((39, 39, 39, 0)), "both alike: the frame AgOpenGPS sends");
    }

    // The side that needs more goes up to 250 (the lower at most 200, Min PWM's own range, and 50 more):
    // the tune step finds one when a steering starts only above 200 one way, and changing either side
    // kept it at 200 and took the difference away (Sourcery on #410).
    [TestCase(36, 1, 86)]
    [TestCase(1, 1, 51)]
    [TestCase(200, 150, 250)]
    [TestCase(230, 180, 200)]   // the other side is the higher: this one is the lower, at most 200
    [TestCase(250, 200, 200)]
    [TestCase(300, 200, 200)]   // above what a side can be (a profile file written by hand): held to 250
    [TestCase(0, 1, 51)]
    public void A_side_s_range_beside_the_other(int other, int min, int max) =>
        Assert.That(AutoSteerConfig.SideMinPwmRange(other), Is.EqualTo((min, max)));

    [Test]
    public void A_side_above_200_is_kept_when_either_side_is_changed()
    {
        var a = new AutoSteerConfig { MinPwm = 190, SideMinExtra = 40 };
        Assert.That((a.MinPwmRight, a.MinPwmLeft), Is.EqualTo((230, 190)));

        a.SetSideMinPwm(right: false, 185);
        Assert.That((a.MinPwmRight, a.MinPwmLeft, a.MinPwm, a.SideMinExtra), Is.EqualTo((230, 185, 185, 45)), "the left changed, the right kept");

        a.SetSideMinPwm(right: true, 235);
        Assert.That((a.MinPwmRight, a.MinPwmLeft, a.MinPwm, a.SideMinExtra), Is.EqualTo((235, 185, 185, 50)), "the right itself set above 200");

        a.SetSideMinPwm(right: false, 220);
        Assert.That((a.MinPwmRight, a.MinPwmLeft, a.MinPwm), Is.EqualTo((235, 200, 200)), "the lower never above 200");
    }

    // A Min PWM above what a side can be (written by hand in a profile file; PGN 252 sends 200 at most)
    // gave a lowest value above the highest, and moving either slider threw (Sourcery on the review copy
    // of official #1007). The store refuses such a Min PWM now (#1099), so a side is always set within a range.
    [TestCase(true)]
    [TestCase(false)]
    public void A_Min_PWM_above_what_a_side_can_be_is_refused_and_a_side_is_still_set(bool right)
    {
        var store = new ConfigurationStore();
        var a = store.AutoSteer;
        a.MinPwm = 150;
        using (SettingSource.File(store, "a hand-edited profile"))
            a.MinPwm = 300;
        Assert.That(a.MinPwm, Is.EqualTo(150), "refused, the Min PWM before kept");
        Assert.DoesNotThrow(() => a.SetSideMinPwm(right, 120));
        Assert.That(right ? (a.MinPwmRight, a.MinPwmLeft) : (a.MinPwmLeft, a.MinPwmRight), Is.EqualTo((120, 150)));
        Assert.That(a.MinPwm, Is.EqualTo(120));
    }
}
