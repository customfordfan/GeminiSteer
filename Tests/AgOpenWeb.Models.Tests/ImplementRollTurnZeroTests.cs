// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// A trailed implement's roll zero with no level ground, measured standing one way and turned round on the same spot
/// (fork only; <see cref="RollTurnZero"/>; a tester's seed drill, 8 Dec 2026). The board's mounting error reads
/// the same both ways and the ground's roll with one sign each way: the zero is the mean of the two ways, the ground's
/// roll half their difference. Fixes at 10 Hz, as the board sends them.
/// </summary>
[TestFixture]
public class ImplementRollTurnZeroTests
{
    // a place of no one's, for the fixes' latitude and longitude
    private const double Lat0 = 40.0, Lon0 = -8.0, R = 6_371_000;

    /// <summary>One way: <paramref name="seconds"/> of fixes from <paramref name="fromMs"/>, the wheels' middle at
    /// (<paramref name="e"/>, <paramref name="n"/>) metres, the antenna <paramref name="right"/> right of the centre line
    /// and <paramref name="ahead"/> ahead of the wheels. Returns the first news, or null.</summary>
    private static RollTurnNews? Way(RollTurnZero z, long fromMs, double rollDeg, double headingDeg,
        double e = 0, double n = 0, double right = 0, double ahead = 0, double noise = 0.05, int hz = 10,
        double seconds = 10.05, int quality = 4, double speedKmh = 0.03, double antennaRightSetting = double.NaN,
        bool invert = false, int badAt = -1, Func<int, ImplementGpsFix, ImplementGpsFix>? spoil = null, double lon0 = Lon0,
        double aheadSetting = 0)
    {
        double h = headingDeg * Math.PI / 180;
        double ae = e + right * Math.Cos(h) + ahead * Math.Sin(h);
        double an = n - right * Math.Sin(h) + ahead * Math.Cos(h);
        double lat = Lat0 + an / R * 180 / Math.PI;
        double lon = lon0 + ae / (R * Math.Cos(Lat0 * Math.PI / 180)) * 180 / Math.PI;
        int count = (int)(seconds * hz) + 1;
        for (int i = 0; i < count; i++)
        {
            var fix = new ImplementGpsFix(i, lat, lon, quality, 30, 0.5, 85, 0.8, speedKmh / 1.852, headingDeg, true,
                rollDeg + noise * Math.Sin(i * 1.7), true);
            if (spoil != null && i == badAt) fix = spoil(i, fix);
            var news = z.Add(fix, fromMs + i * 1000L / hz, double.IsNaN(antennaRightSetting) ? right : antennaRightSetting, invert,
                aheadSetting);
            if (news != null) return news;
        }
        return null;
    }

    // The drill's board mounted 0.8° off, on ground that tilts 2.5° right side down the first way.
    private const double Mount = 0.8, Ground = 2.5;

    private static (RollTurnZero Z, RollTurnNews First) FirstWayMeasured(double heading = 10)
    {
        var z = new RollTurnZero();
        z.Begin(0);
        var first = Way(z, 0, Ground + Mount, heading);
        Assert.That(first?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
        return (z, first!);
    }

    [Test]
    public void The_zero_is_the_mean_of_the_two_ways_and_the_ground_half_their_difference()
    {
        var (z, first) = FirstWayMeasured();
        Assert.Multiple(() =>
        {
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound));
            Assert.That(first.First!.Value.RollDeg, Is.EqualTo(Ground + Mount).Within(0.01));
            Assert.That(first.First.Value.Count, Is.EqualTo(101), "10 s at 10 Hz, both ends in");
            Assert.That(first.First.Value.HeadingDeg, Is.EqualTo(10).Within(1e-6));
        });

        Assert.That(z.Second(60_000), Is.True);
        var kept = Way(z, 60_000, -Ground + Mount, 190);

        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept));
            Assert.That(kept.Why, Is.Null);
            Assert.That(kept.ZeroDeg, Is.EqualTo(Mount).Within(0.01));
            Assert.That(kept.GroundDeg, Is.EqualTo(Ground).Within(0.01));
            Assert.That(kept.TurnDeg, Is.EqualTo(180).Within(1e-6));
            Assert.That(kept.ApartAcrossM, Is.EqualTo(0).Within(0.01));
            Assert.That(kept.Second!.Value.RollDeg, Is.EqualTo(-Ground + Mount).Within(0.01));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(z.First, Is.Null);
        });
    }

    [Test]
    public void Invert_roll_turns_the_zero_and_the_ground_round()
    {
        var (z, _) = FirstWayMeasured();
        z.Second(60_000);
        var kept = Way(z, 60_000, -Ground + Mount, 190, invert: true);

        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept));
            Assert.That(kept.ZeroDeg, Is.EqualTo(-Mount).Within(0.01), "in the setting's units: after the invert");
            Assert.That(kept.GroundDeg, Is.EqualTo(-Ground).Within(0.01));
        });
    }

    [Test]
    public void An_antenna_right_of_centre_and_ahead_of_the_wheels_is_the_same_spot_turned_round()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        Assert.That(Way(z, 0, Ground + Mount, 95, right: 0.75, ahead: 1.2)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
        z.Second(60_000);
        var kept = Way(z, 60_000, -Ground + Mount, 275, right: 0.75, ahead: 1.2);

        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept), "the antenna moved 1.5 m across and 2.4 m along");
            Assert.That(kept.ApartAcrossM, Is.EqualTo(0).Within(0.01), "the centre line is the same line");
            Assert.That(kept.ApartAlongM, Is.EqualTo(-2.4).Within(0.01), "twice the antenna ahead of the wheels");
        });
    }

    [Test]
    public void The_wheels_on_other_marks_are_not_the_same_spot_and_the_first_way_is_kept()
    {
        var (z, _) = FirstWayMeasured(heading: 0);
        z.Second(60_000);
        var refused = Way(z, 60_000, -Ground + Mount, 180, e: 0.8);

        Assert.Multiple(() =>
        {
            Assert.That(refused!.End, Is.EqualTo(RollTurnEnd.Refused));
            Assert.That(refused.Why, Is.EqualTo(RollTurnZero.NotSamePlace));
            Assert.That(refused.ApartAcrossM, Is.EqualTo(0.8).Within(0.01));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound), "put right and measured again");
            Assert.That(z.First, Is.Not.Null);
        });

        Assert.That(z.Second(120_000), Is.True);
        Assert.That(Way(z, 120_000, -Ground + Mount, 180)?.End, Is.EqualTo(RollTurnEnd.Kept));
    }

    [Test]
    public void Not_turned_round_is_refused_and_the_second_way_is_measured_again()
    {
        var (z, _) = FirstWayMeasured();
        z.Second(60_000);
        var refused = Way(z, 60_000, Ground + Mount, 15);

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotTurned));
            Assert.That(refused.TurnDeg, Is.EqualTo(5).Within(1e-6));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound));
        });
        z.Second(120_000);
        Assert.That(Way(z, 120_000, -Ground + Mount, 170)?.Why, Is.EqualTo(RollTurnZero.NotTurned),
            "160°: the ground's slope along the way would leak into the zero (Sourcery on fork #651)");
        z.Second(180_000);
        Assert.That(Way(z, 180_000, -Ground + Mount, 194)?.End, Is.EqualTo(RollTurnEnd.Kept), "184°: within 5° of round");
    }

    [Test]
    public void A_fix_with_no_heading_refuses_the_way_as_the_turn_round_cannot_be_checked()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        var refused = Way(z, 0, Ground + Mount, 10, badAt: 30, spoil: (_, f) => f with { Heading = double.NaN });
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NoHeading));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle), "the first way from the start again");
        });

        // a second way with no heading at all was kept unchecked (Sourcery on fork #651): measured again, the first kept
        var (z2, _) = FirstWayMeasured();
        z2.Second(60_000);
        Assert.That(Way(z2, 60_000, -Ground + Mount, 190, badAt: 0, spoil: (_, f) => f with { Heading = double.NaN })?.Why,
            Is.EqualTo(RollTurnZero.NoHeading));
        Assert.That(z2.Step, Is.EqualTo(RollTurnStep.TurnRound));

        // an IMU's heading ($PANDA) drifts and points to a north of its own: alone it checks no turn round (Sourcery on
        // fork #651); with one antenna the way's heading is the drive onto the spot's, and with no drive seen the way is
        // refused at its first fix (fork, 21 Dec 2026: OneAntennaRollTurnZeroTests)
        var z3 = new RollTurnZero();
        z3.Begin(0);
        Assert.That(Way(z3, 0, Ground + Mount, 10, badAt: 0, spoil: (_, f) => f with { HasDualHeading = false, IsPaogi = false })?.Why,
            Is.EqualTo(RollTurnZero.NoApproach));
        // a way's fixes are of one kind: a dual receiver losing its heading mid-way is refused
        var z4 = new RollTurnZero();
        z4.Begin(0);
        Assert.That(Way(z4, 0, Ground + Mount, 10, badAt: 30, spoil: (_, f) => f with { HasDualHeading = false, IsPaogi = false })?.Why,
            Is.EqualTo(RollTurnZero.NoHeading));
    }

    [Test]
    public void Turned_round_on_the_180th_meridian_is_the_same_spot()
    {
        // 1e-6° of longitude is 8.5 cm here: a fix of the first way on the other side of ±180, the second way on it too
        var z = new RollTurnZero();
        z.Begin(0);
        Assert.That(Way(z, 0, Ground + Mount, 0, lon0: -180 + 1e-6, badAt: 50,
            spoil: (_, f) => f with { Longitude = 180 - 1e-6 })?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
        Assert.That(Math.Abs(z.First!.Value.Longitude), Is.EqualTo(180).Within(1e-5), "the way's mean on the meridian, not near 0");
        z.Second(60_000);
        var kept = Way(z, 60_000, -Ground + Mount, 180, lon0: 180 - 0.5e-6);
        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept), kept.Why);
            Assert.That(kept.ApartAcrossM, Is.EqualTo(-0.13).Within(0.01), "13 cm west, not 360° of longitude");
        });
    }

    [Test]
    public void A_fix_not_RTK_fixed_refuses_the_way_the_first_from_the_start_the_second_from_the_turn()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        var refused = Way(z, 0, 3.3, 10, badAt: 40, spoil: (_, f) => f with { FixQuality = 5, Roll = 0 });
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotRtk));
            Assert.That(refused.Partial!.Value.Count, Is.EqualTo(40), "what it had taken by then");
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
        });

        (z, _) = FirstWayMeasured();
        z.Second(60_000);
        refused = Way(z, 60_000, -1.7, 190, badAt: 10, spoil: (_, f) => f with { FixQuality = 5 });
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotRtk));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound), "the first way kept");
            Assert.That(z.First, Is.Not.Null);
        });
    }

    [Test]
    public void The_implement_moving_or_turning_refuses_the_way()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        Assert.That(Way(z, 0, 3.3, 10, speedKmh: 0.6)?.Why, Is.EqualTo(RollTurnZero.Moved), "0.6 km/h");
        z.Begin(10_000);
        Assert.That(Way(z, 10_000, 3.3, 10, speedKmh: -5)?.Why, Is.EqualTo(RollTurnZero.Moved),
            "a speed below 0 is not standing still (Sourcery on fork #651)");

        z.Begin(20_000);
        Assert.That(Way(z, 20_000, 3.3, 10, badAt: 50, spoil: (_, f) => f with { Heading = 16 })?.Why,
            Is.EqualTo(RollTurnZero.Moved), "6° round");

        z.Begin(40_000);
        Assert.That(Way(z, 40_000, 3.3, 358, badAt: 50, spoil: (_, f) => f with { Heading = 2 })?.End,
            Is.EqualTo(RollTurnEnd.FirstWayDone), "4° round across north is still");
        Assert.That(z.First!.Value.HeadingDeg, Is.EqualTo(358).Within(0.1), "the mean across north");
    }

    [Test]
    public void A_roll_that_wanders_is_refused()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        var refused = Way(z, 0, 3.3, 10, noise: 0.6);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.Unsteady));
            Assert.That(refused.Partial!.Value.SdDeg, Is.GreaterThan(RollTurnZero.MaxSdDeg));
        });
    }

    [Test]
    public void Too_few_fixes_in_ten_seconds_is_refused()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        Assert.That(Way(z, 0, 3.3, 10, hz: 4)?.Why, Is.EqualTo(RollTurnZero.TooFew), "41 fixes");
        z.Begin(20_000);
        Assert.That(Way(z, 20_000, 3.3, 10, hz: 5)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone), "51 fixes");
    }

    [Test]
    public void Fixes_heard_before_the_press_are_not_taken_and_the_seconds_count_down()
    {
        var z = new RollTurnZero();
        z.Begin(5_000);
        var early = new ImplementGpsFix(1, Lat0, Lon0, 4, 30, 0.5, 85, 0.8, 0, 10, true, 9.9, true);
        Assert.That(z.Add(early, 4_900, 0, false), Is.Null);
        Assert.That(z.SecondsLeft, Is.EqualTo(10));

        Way(z, 5_000, 3.3, 10, seconds: 3);
        Assert.That(z.SecondsLeft, Is.EqualTo(7).Within(1e-9));
        Assert.That(Way(z, 8_100, 3.3, 10, seconds: 7)?.First!.Value.RollDeg, Is.EqualTo(3.3).Within(0.01),
            "the fix heard before the press (9.9°) is not in it");
    }

    [Test]
    public void A_board_gone_silent_refuses_the_way()
    {
        var z = new RollTurnZero();
        z.Begin(1_000);
        Assert.That(z.Look(3_000), Is.Null, "2 s with nothing yet");
        Assert.That(z.Look(3_001)?.Why, Is.EqualTo(RollTurnZero.Silent));
        Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));

        z.Begin(10_000);
        Way(z, 10_000, 3.3, 10, seconds: 3);
        Assert.That(z.Look(14_900), Is.Null);
        Assert.That(z.Look(15_001)?.Why, Is.EqualTo(RollTurnZero.Silent));
    }

    [Test]
    public void Fixes_further_apart_than_the_silence_refuse_the_way_without_the_look()
    {
        // the host loop held up across the gap, its fixes taken after the board spoke again: the look came too late to
        // see it (Sourcery on fork #651)
        var z = new RollTurnZero();
        z.Begin(0);
        Assert.That(Way(z, 0, 3.3, 10, seconds: 3), Is.Null);
        var refused = Way(z, 5_001, 3.3, 10, seconds: 7);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.Silent));
            Assert.That(refused.Partial!.Value.Count, Is.EqualTo(31), "the 3 s before the gap");
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
        });
        z.Begin(20_000);
        Way(z, 20_000, 3.3, 10, seconds: 3);
        Assert.That(Way(z, 25_000, 3.3, 10, seconds: 7)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone), "2 s apart is not silent");
    }

    [Test]
    public void A_first_fix_later_than_the_silence_after_the_press_refuses_the_way_without_the_look()
    {
        // the host loop held up from the press, the board's first fix taken before the look: as the look would have
        // refused it (Sourcery on fork #651)
        var z = new RollTurnZero();
        z.Begin(1_000);
        var late = Way(z, 3_001, 3.3, 10);
        Assert.Multiple(() =>
        {
            Assert.That(late?.Why, Is.EqualTo(RollTurnZero.Silent));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
        });
        z.Begin(10_000);
        Assert.That(Way(z, 12_000, 3.3, 10)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone), "2 s after the press is not silent");
        Assert.That(z.Second(30_000), Is.True);
        Assert.That(Way(z, 32_001, -1.7, 190)?.Why, Is.EqualTo(RollTurnZero.Silent), "the second way's press too");
        Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound), "the first way kept");
    }

    [Test]
    public void The_second_way_not_measured_within_half_an_hour_starts_again()
    {
        var (z, _) = FirstWayMeasured();
        long firstEnd = 10_000;
        Assert.That(z.Look(firstEnd + RollTurnZero.WaitMs), Is.Null, "a turn round takes time");
        var expired = z.Look(firstEnd + RollTurnZero.WaitMs + 1);
        Assert.Multiple(() =>
        {
            Assert.That(expired!.End, Is.EqualTo(RollTurnEnd.Expired));
            Assert.That(expired.First, Is.Not.Null, "what was measured, for the history");
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(z.Second(firstEnd + RollTurnZero.WaitMs + 2), Is.False, "the first way is gone");
        });

        // pressed after the wait, before the look ended it: not measured from the old first way (Sourcery on fork #651)
        var (z2, _) = FirstWayMeasured();
        Assert.That(z2.Second(firstEnd + RollTurnZero.WaitMs + 1), Is.False);
        Assert.That(z2.Step, Is.EqualTo(RollTurnStep.TurnRound), "the look ends it, and says so");
    }

    [Test]
    public void Cancel_says_what_was_measured_and_starts_again()
    {
        var z = new RollTurnZero();
        Assert.That(z.Cancel(), Is.Null, "nothing started");
        Assert.That(z.Second(0), Is.False, "no first way");

        (z, _) = FirstWayMeasured();
        z.Second(60_000);
        Way(z, 60_000, -1.7, 190, seconds: 2);
        var stopped = z.Cancel();
        Assert.Multiple(() =>
        {
            Assert.That(stopped!.End, Is.EqualTo(RollTurnEnd.Cancelled));
            Assert.That(stopped.First, Is.Not.Null);
            Assert.That(stopped.Partial!.Value.Count, Is.EqualTo(21), "the second way so far");
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
            Assert.That(z.First, Is.Null);
        });
    }

    [Test]
    public void A_zero_over_twenty_degrees_is_refused()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        Way(z, 0, 21 + Ground, 10);
        z.Second(60_000);
        var refused = Way(z, 60_000, 21 - Ground, 190);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.ZeroTooBig));
            Assert.That(refused.ZeroDeg, Is.EqualTo(21).Within(0.01));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle), "no setting can hold it: done");
        });
    }

    // One fix for the card's live look: the wheels' middle at (e, n) metres, the antenna right of the centre line.
    private static ImplementGpsFix At(double e, double n, double headingDeg, double right = 0, int quality = 4,
        double speedKmh = 0.03, bool dual = true)
    {
        double h = headingDeg * Math.PI / 180;
        double ae = e + right * Math.Cos(h), an = n - right * Math.Sin(h);
        return new ImplementGpsFix(0, Lat0 + an / R * 180 / Math.PI, Lon0 + ae / (R * Math.Cos(Lat0 * Math.PI / 180)) * 180 / Math.PI,
            quality, 30, 0.5, 85, 0.8, speedKmh / 1.852, headingDeg, dual, 3.3, true);
    }

    private const RollTurnChecks Ready = RollTurnChecks.Heard | RollTurnChecks.RtkFixed | RollTurnChecks.RollRead
        | RollTurnChecks.Heading | RollTurnChecks.Still;

    [Test]
    public void The_card_sees_the_checks_every_fix_of_a_way_must_pass_on_the_last_fix_heard()
    {
        // a tester with no marks on the ground asked how he would know he was within 5° (8 Dec 2026): the card shows
        // the checks as the board sends, before anything is pressed
        var z = new RollTurnZero();
        RollTurnChecks Look(ImplementGpsFix fix, bool heard = true)
        {
            var c = z.Checks(fix, heard, 0, out var live);
            Assert.That(live, Is.Null, "no turn before the first way is measured");
            return c;
        }
        Assert.Multiple(() =>
        {
            Assert.That(Look(At(0, 0, 10), heard: false), Is.EqualTo(RollTurnChecks.None), "the board silent 2 s");
            Assert.That(Look(At(0, 0, 10)), Is.EqualTo(Ready));
            Assert.That(Look(At(0, 0, 10, quality: 5)), Is.EqualTo(Ready & ~RollTurnChecks.RtkFixed), "RTK float");
            // one antenna: the heading is the drive onto the spot's, and none was driven
            Assert.That(Look(At(0, 0, 10, dual: false)), Is.EqualTo(Ready & ~RollTurnChecks.Heading | RollTurnChecks.ByDrive),
                "a $PANDA, nothing driven");
            Assert.That(Look(At(0, 0, double.NaN)), Is.EqualTo(Ready & ~RollTurnChecks.Heading | RollTurnChecks.ByDrive),
                "no heading in it");
            Assert.That(Look(At(0, 0, 10, speedKmh: 0.6)), Is.EqualTo(Ready & ~RollTurnChecks.Still), "moving");
            Assert.That(Look(At(0, 0, 10, speedKmh: -1)), Is.EqualTo(Ready & ~RollTurnChecks.Still), "a speed below 0");
            // Sourcery on fork #653: green with no roll, and the way refused at the press
            Assert.That(Look(At(0, 0, 10) with { Roll = double.NaN }), Is.EqualTo(Ready & ~RollTurnChecks.RollRead), "no roll in it");
        });
        var noRoll = new RollTurnZero();
        noRoll.Begin(0);
        Assert.That(noRoll.Add(At(0, 0, 10) with { Roll = double.NaN }, 10, 0, false)?.Why, Is.EqualTo(RollTurnZero.NoRoll),
            "the card's row red where the way is refused");

        // a way being measured refuses a fix turned more than 5° from its first as moved: Still is red for it then, and
        // only then (Sourcery on fork #653)
        var turning = new RollTurnZero();
        turning.Begin(0);
        Assert.That(turning.Add(At(0, 0, 10), 100, 0, false), Is.Null, "the way's first fix");
        Assert.Multiple(() =>
        {
            Assert.That(turning.Checks(At(0, 0, 14.9), true, 0, out _), Is.EqualTo(Ready), "within 5° of it");
            Assert.That(turning.Checks(At(0, 0, 15.1), true, 0, out _), Is.EqualTo(Ready & ~RollTurnChecks.Still), "past 5°");
            Assert.That(turning.Checks(At(0, 0, 4.9), true, 0, out _), Is.EqualTo(Ready & ~RollTurnChecks.Still), "past 5° the other way");
            Assert.That(z.Checks(At(0, 0, 15.1), true, 0, out _), Is.EqualTo(Ready), "nothing being measured: any heading");
        });
        Assert.That(turning.Add(At(0, 0, 15.1), 200, 0, false)?.Why, Is.EqualTo(RollTurnZero.Moved),
            "the card's row red where the way is refused");
    }

    [Test]
    public void Once_the_first_way_is_measured_the_card_sees_the_turn_and_the_spot_by_the_end_s_own_rule()
    {
        var (z, _) = FirstWayMeasured();   // heading 10, the wheels at (0, 0)
        double h = 10 * Math.PI / 180;
        RollTurnLive Look(ImplementGpsFix fix, RollTurnChecks expected)
        {
            var c = z.Checks(fix, true, 0, out var live);
            Assert.That(c, Is.EqualTo(expected));
            Assert.That(live, Is.Not.Null);
            return live!.Value;
        }
        Assert.Multiple(() =>
        {
            var turned = Look(At(0, 0, 187.5), Ready | RollTurnChecks.TurnedRound | RollTurnChecks.SameSpot);
            Assert.That(turned.TurnDeg, Is.EqualTo(177.5).Within(1e-6));
            Assert.That(turned.OffRoundDeg, Is.EqualTo(-2.5).Within(1e-6), "2.5° left of turned round");
            Assert.That(turned.AcrossM, Is.EqualTo(0).Within(1e-3));
            Assert.That(turned.AlongM, Is.EqualTo(0).Within(1e-3));

            var right = Look(At(0, 0, 196), Ready | RollTurnChecks.SameSpot);
            Assert.That(right.OffRoundDeg, Is.EqualTo(6).Within(1e-6), "6° right: more than the 5° taken");

            var aside = Look(At(0.6 * Math.Cos(h), -0.6 * Math.Sin(h), 190), Ready | RollTurnChecks.TurnedRound);
            Assert.That(aside.AcrossM, Is.EqualTo(0.6).Within(1e-3), "60 cm right of the first way: more than 50");
            var ahead = Look(At(4 * Math.Sin(h), 4 * Math.Cos(h), 190), Ready | RollTurnChecks.TurnedRound | RollTurnChecks.SameSpot);
            Assert.That(ahead.AlongM, Is.EqualTo(4).Within(1e-3), "4 m along: within 5");
        });
    }

    [Test]
    public void The_card_s_spot_takes_the_antenna_s_place_right_of_centre_out_as_the_end_does()
    {
        var z = new RollTurnZero();
        z.Begin(0);
        Assert.That(Way(z, 0, Ground + Mount, 10, right: 0.75)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
        // turned round on the same wheel spots: the antenna is 1.5 m from where it was, the centre line where it was
        z.Checks(At(0, 0, 190, right: 0.75), true, 0.75, out var live);
        z.Checks(At(0, 0, 190, right: 0.75), true, 0, out var unset);
        Assert.Multiple(() =>
        {
            Assert.That(live!.Value.AcrossM, Is.EqualTo(0).Within(1e-3));
            Assert.That(live.Value.SameSpot, Is.True);
            Assert.That(unset!.Value.AcrossM, Is.EqualTo(-1.5).Within(1e-3), "with no antenna setting the antenna itself");
        });
        Assert.That(z.Second(60_000), Is.True);
        z.Checks(At(0, 0, 190, right: 0.75), true, 0.75, out var measuring);
        Assert.That(measuring, Is.Not.Null, "seen while the second way is measured too");
        z.Cancel();
        Assert.That(z.Checks(At(0, 0, 190, right: 0.75), true, 0.75, out var cancelled), Is.EqualTo(Ready));
        Assert.That(cancelled, Is.Null, "nothing to turn round from after Cancel");
    }

    // ---- The tractor's (TractorRollTurnZeroService, the steer wizard's Roll step): the rear wheels on the same marks,
    // swapped, so the spot compared is the rear axle's middle, the antenna ahead of it and right of the centre taken out.

    [Test]
    public void A_tractor_s_rear_axle_is_the_spot_the_antenna_ahead_of_it_and_right_of_centre_taken_out()
    {
        // a tractor's antenna 1.5 m ahead of the rear axle and 0.3 m right: turned round about its rear wheels it moves
        // 3 m along and 0.6 m across, the axle's middle not at all
        var z = new RollTurnZero(RollTurnZero.TractorMaxApartAlongM);
        z.Begin(0);
        Assert.That(Way(z, 0, Ground + Mount, 95, right: 0.3, ahead: 1.5, aheadSetting: 1.5)?.End,
            Is.EqualTo(RollTurnEnd.FirstWayDone));
        z.Second(60_000);
        var kept = Way(z, 60_000, -Ground + Mount, 275, e: 0.05, n: 0.1, right: 0.3, ahead: 1.5, aheadSetting: 1.5);

        double h = 95 * Math.PI / 180;
        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept));
            Assert.That(kept.ZeroDeg, Is.EqualTo(Mount).Within(0.01));
            Assert.That(kept.ApartAcrossM, Is.EqualTo(0.05 * Math.Cos(h) - 0.1 * Math.Sin(h)).Within(0.01), "the axle's own move");
            Assert.That(kept.ApartAlongM, Is.EqualTo(0.05 * Math.Sin(h) + 0.1 * Math.Cos(h)).Within(0.01));
        });
    }

    [Test]
    public void A_tractor_s_rear_axle_30_cm_along_is_not_the_same_spot_an_implement_s_is()
    {
        // a tractor's rear wheels go back on their marks within 25 cm along (Renato, 22 Dec 2026: 1 m was allowed first)
        RollTurnNews Turned(RollTurnZero z)
        {
            z.Begin(0);
            Way(z, 0, Ground + Mount, 0, right: 0.3, ahead: 1.5, aheadSetting: 1.5);
            z.Second(60_000);
            return Way(z, 60_000, -Ground + Mount, 180, n: 0.3, right: 0.3, ahead: 1.5, aheadSetting: 1.5)!;
        }
        var tractor = Turned(new RollTurnZero(RollTurnZero.TractorMaxApartAlongM));
        var implement = Turned(new RollTurnZero());
        Assert.Multiple(() =>
        {
            Assert.That(tractor.Why, Is.EqualTo(RollTurnZero.NotSamePlace), "the rear wheels 30 cm off their marks");
            Assert.That(tractor.ApartAlongM, Is.EqualTo(0.3).Within(0.01));
            Assert.That(implement.End, Is.EqualTo(RollTurnEnd.Kept), "an implement's 5 m");
        });
    }

    [Test]
    public void A_tractor_s_card_takes_the_antenna_ahead_out_as_its_end_does_and_holds_it_to_its_25_cm()
    {
        var z = new RollTurnZero(RollTurnZero.TractorMaxApartAlongM);
        z.Begin(0);
        Way(z, 0, Ground + Mount, 10, ahead: 1.5, aheadSetting: 1.5);
        // turned round on the same rear wheel marks: the antenna 3 m from where it was
        RollTurnFix TurnedAt(double n)
        {
            double h = 190 * Math.PI / 180;
            double ae = 1.5 * Math.Sin(h) + n * Math.Sin(10 * Math.PI / 180), an = 1.5 * Math.Cos(h) + n * Math.Cos(10 * Math.PI / 180);
            return new RollTurnFix(Lat0 + an / R * 180 / Math.PI, Lon0 + ae / (R * Math.Cos(Lat0 * Math.PI / 180)) * 180 / Math.PI,
                4, 0.02, 190, true, 1.1);
        }
        var c = z.Checks(TurnedAt(0), true, 0, out var live, 1.5);
        var off = z.Checks(TurnedAt(0.3), true, 0, out var along, 1.5);
        z.Checks(TurnedAt(0), true, 0, out var antenna);
        Assert.Multiple(() =>
        {
            Assert.That(c.HasFlag(RollTurnChecks.SameSpot), Is.True);
            Assert.That(live!.Value.AlongM, Is.EqualTo(0).Within(1e-3));
            Assert.That(live.Value.MaxAlongM, Is.EqualTo(RollTurnZero.TractorMaxApartAlongM));
            Assert.That(off.HasFlag(RollTurnChecks.SameSpot), Is.False, "30 cm along: over the 25 cm");
            Assert.That(along!.Value.AlongM, Is.EqualTo(0.3).Within(1e-3));
            Assert.That(antenna!.Value.AlongM, Is.EqualTo(-3).Within(1e-3), "with no antenna ahead given, the antenna itself");
        });
    }

    [Test]
    public void An_implement_s_fix_is_the_rule_s_with_its_speed_in_km_h()
    {
        RollTurnFix f = new ImplementGpsFix(0, Lat0, Lon0, 4, 30, 0.5, 85, 0.8, 0.25, 12, true, 1.5, true);
        Assert.Multiple(() =>
        {
            Assert.That(f.SpeedKmh, Is.EqualTo(0.25 * 1.852).Within(1e-9));
            Assert.That(RollTurnZero.IsStill(f), Is.True, "0.46 km/h");
            Assert.That(f.Roll, Is.EqualTo(1.5));
            Assert.That(f.Heading, Is.EqualTo(12));
            Assert.That(RollTurnZero.IsStill(f with { SpeedKmh = double.NaN }), Is.False, "no number");
        });
    }
}
