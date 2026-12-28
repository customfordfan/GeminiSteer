// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The roll zero by turning round with one antenna and an IMU (fork only; <see cref="RollTurnZero"/>; a tester asked
/// whether a single antenna could do it, 21 Dec 2026). Standing, one antenna gives no heading, and the IMU's points to a
/// north of its own (here 37° off the ground's) and drifts: each way's heading is that of the last 3 m driven straight onto
/// the spot (<see cref="RollTurnZero.Track"/>), and the IMU only shows the vehicle went straight over them and did not
/// turn after. The rest is the antennas' rule. Fixes at 10 Hz, each given to <see cref="RollTurnZero.Track"/> and then to
/// <see cref="RollTurnZero.Add"/>, as the services do.
/// </summary>
[TestFixture]
public class OneAntennaRollTurnZeroTests
{
    // a place of no one's
    private const double Lat0 = 40.0, Lon0 = -8.0, R = 6_371_000;
    // the receiver mounted 0.8° off, on ground that tilts 2.5° right side down the first way
    private const double Mount = 0.8, Ground = 2.5;
    // the IMU's own north, this far off the ground's: it never enters the heading
    private const double ImuNorth = 37;

    private long _t;               // the clock, ms
    private double _right, _ahead; // the antenna right of the point compared and ahead of it (a tractor's rear axle)

    [SetUp]
    public void SetUp()
    {
        _t = 1_000_000;
        _right = 0;
        _ahead = 0;
    }

    // One fix with one antenna: the point compared at (e, n) metres, the vehicle's heading, the IMU's own heading
    // (its north ImuNorth off, plus imuOffDeg).
    private RollTurnFix At(double e, double n, double headingDeg, double roll, double speedKmh, double imuOffDeg = 0,
        int quality = 4)
    {
        double h = headingDeg * Math.PI / 180;
        double ae = e + _right * Math.Cos(h) + _ahead * Math.Sin(h);
        double an = n - _right * Math.Sin(h) + _ahead * Math.Cos(h);
        return new RollTurnFix(Lat0 + an / R * 180 / Math.PI, Lon0 + ae / (R * Math.Cos(Lat0 * Math.PI / 180)) * 180 / Math.PI,
            quality, speedKmh, ((headingDeg + ImuNorth + imuOffDeg) % 360 + 360) % 360, false, roll);
    }

    // A fix heard now, as the services give it: the drive first, then the way.
    private RollTurnNews? Hear(RollTurnZero z, RollTurnFix fix)
    {
        z.Track(fix, _t);
        var news = z.Add(fix, _t, _right, false, _ahead);
        _t += 100;
        return news;
    }

    // Driven straight onto (e, n) heading headingDeg, the last `metres` of it at 1 m/s (forwards; backwards: the point
    // comes from ahead). imuOff: the IMU's heading off the vehicle's at each metre still to go. quality: at each metre.
    private RollTurnNews? Drive(RollTurnZero z, double e, double n, double headingDeg, double metres = 5,
        Func<double, double>? imuOff = null, Func<double, int>? quality = null, bool backwards = false, double roll = 1)
    {
        double h = headingDeg * Math.PI / 180, dir = backwards ? -1 : 1;
        for (double left = metres; left > -1e-9; left -= 0.1)
        {
            double back = Math.Max(0, left) * dir;
            var news = Hear(z, At(e - back * Math.Sin(h), n - back * Math.Cos(h), headingDeg, roll, left > 1e-9 ? 3.6 : 0.03,
                imuOff?.Invoke(left) ?? 0, quality?.Invoke(left) ?? 4));
            if (news != null) return news;
        }
        return null;
    }

    // Standing on (e, n) for the seconds a way takes: the first news, or null. imuOff: the IMU's heading off the vehicle's.
    private RollTurnNews? Stand(RollTurnZero z, double e, double n, double headingDeg, double rollDeg, double seconds = 10.05,
        double imuOffDeg = 0, double noise = 0.05)
    {
        int count = (int)(seconds * 10) + 1;
        for (int i = 0; i < count; i++)
        {
            var news = Hear(z, At(e, n, headingDeg, rollDeg + noise * Math.Sin(i * 1.7), 0.03, imuOffDeg));
            if (news != null) return news;
        }
        return null;
    }

    // Driven onto the spot heading 10°, stood a second, pressed and measured.
    private RollTurnZero FirstWayMeasured(double maxAlongM = RollTurnZero.MaxApartAlongM)
    {
        var z = new RollTurnZero(maxAlongM);
        Assert.That(Drive(z, 0, 0, 10), Is.Null);
        Stand(z, 0, 0, 10, Ground + Mount, seconds: 1);
        z.Begin(_t);
        var first = Stand(z, 0, 0, 10, Ground + Mount);
        Assert.That(first?.End, Is.EqualTo(RollTurnEnd.FirstWayDone), first?.Why);
        return z;
    }

    [Test]
    public void Each_ways_heading_is_the_drive_onto_the_spot_and_the_zero_the_mean_of_the_two()
    {
        var z = FirstWayMeasured();
        var first = z.First!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(first.HeadingDeg, Is.EqualTo(10).Within(0.1), "the drive's, not the IMU's");
            Assert.That(first.ImuHeadingDeg, Is.EqualTo(10 + ImuNorth).Within(0.1), "the IMU's own, kept for the record");
            Assert.That(first.ByDrive, Is.True);
            Assert.That(first.ApproachM, Is.GreaterThanOrEqualTo(RollTurnZero.ApproachM).And.LessThan(RollTurnZero.ApproachM + 0.2));
            Assert.That(first.ApproachTurnDeg, Is.EqualTo(0).Within(1e-9));
        });

        // driven off, round and back onto the same spot from the other side: the last 5 m straight
        Assert.That(Drive(z, 0, 0, 190), Is.Null, "nothing measured while driving");
        Stand(z, 0, 0, 190, -Ground + Mount, seconds: 2);
        Assert.That(z.Second(_t), Is.True);
        var kept = Stand(z, 0, 0, 190, -Ground + Mount);

        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept), kept.Why);
            Assert.That(kept.ZeroDeg, Is.EqualTo(Mount).Within(0.01));
            Assert.That(kept.GroundDeg, Is.EqualTo(Ground).Within(0.01));
            Assert.That(kept.TurnDeg, Is.EqualTo(180).Within(0.2));
            Assert.That(kept.ApartAcrossM, Is.EqualTo(0).Within(0.01));
            Assert.That(kept.ApartAlongM, Is.EqualTo(0).Within(0.01));
            Assert.That(kept.Second!.Value.HeadingDeg, Is.EqualTo(190).Within(0.1));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
        });
    }

    [Test]
    public void A_tractors_rear_wheels_back_on_the_marks_swapped_are_the_same_spot()
    {
        // the antenna 1.5 m ahead of the rear axle and 0.3 m right: put back to the axle by the drive's heading
        _ahead = 1.5;
        _right = 0.3;
        var z = FirstWayMeasured(RollTurnZero.TractorMaxApartAlongM);
        Drive(z, 0, 0, 190);
        z.Second(_t);
        var kept = Stand(z, 0, 0, 190, -Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(kept!.End, Is.EqualTo(RollTurnEnd.Kept), kept.Why);
            Assert.That(kept.ApartAcrossM, Is.EqualTo(0).Within(0.01), "the rear axle on its spot, the antenna 3 m from its own");
            Assert.That(kept.ApartAlongM, Is.EqualTo(0).Within(0.01));
        });
    }

    [Test]
    public void Driven_backwards_onto_the_spot_one_way_reads_no_turn()
    {
        var z = FirstWayMeasured();
        // the tractor turned round and backed onto the spot: it points 190° and its antenna came from 10°
        Assert.That(Drive(z, 0, 0, 190, backwards: true), Is.Null);
        z.Second(_t);
        var refused = Stand(z, 0, 0, 190, -Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotTurned));
            Assert.That(refused.TurnDeg, Is.EqualTo(0).Within(0.2));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound), "the first way kept");
        });
    }

    [Test]
    public void Backwards_both_ways_with_the_antenna_ahead_of_the_axle_is_not_the_same_spot()
    {
        // both drives backwards: the turn reads 180 and the zero would be right, but the antenna is put back to the axle the
        // wrong way, four times its place along: refused unless the antenna is on the axle
        _ahead = 1.5;
        var z = new RollTurnZero(RollTurnZero.TractorMaxApartAlongM);
        Drive(z, 0, 0, 10, backwards: true);
        z.Begin(_t);
        Assert.That(Stand(z, 0, 0, 10, Ground + Mount)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
        Drive(z, 0, 0, 190, backwards: true);
        z.Second(_t);
        var refused = Stand(z, 0, 0, 190, -Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotSamePlace));
            Assert.That(Math.Abs(refused.ApartAlongM), Is.EqualTo(4 * 1.5).Within(0.02));
        });
    }

    [Test]
    public void Standing_with_no_drive_onto_the_spot_is_refused_at_the_first_fix()
    {
        var z = new RollTurnZero();
        Stand(z, 0, 0, 10, Ground + Mount, seconds: 1);
        z.Begin(_t);
        var refused = Stand(z, 0, 0, 10, Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NoApproach));
            Assert.That(refused.Partial!.Value.Count, Is.EqualTo(0), "told at once, not 10 s later");
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle), "the first way from the start again");
        });
    }

    [Test]
    public void Less_than_3_m_driven_onto_the_spot_is_no_drive()
    {
        var z = new RollTurnZero();
        Drive(z, 0, 0, 10, metres: 2.5);
        z.Begin(_t);
        Assert.That(Stand(z, 0, 0, 10, Ground + Mount)?.Why, Is.EqualTo(RollTurnZero.NoApproach));

        // 3 m are enough
        var z2 = new RollTurnZero();
        Drive(z2, 0, 0, 10, metres: 3.05);
        z2.Begin(_t);
        Assert.That(Stand(z2, 0, 0, 10, Ground + Mount)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
    }

    [Test]
    public void A_drive_onto_the_spot_that_was_not_straight_is_refused()
    {
        // the IMU turned 3° over the last 3 m: the drive's heading is not the vehicle's
        var z = new RollTurnZero();
        Drive(z, 0, 0, 10, imuOff: left => left > 1.5 ? 3 : 0);
        z.Begin(_t);
        var refused = Stand(z, 0, 0, 10, Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotStraight));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.Idle));
        });

        // a bend before the last 3 m is not in them
        var z2 = new RollTurnZero();
        Drive(z2, 0, 0, 10, metres: 6, imuOff: left => left > 3.5 ? 20 : 0);
        z2.Begin(_t);
        Assert.That(Stand(z2, 0, 0, 10, Ground + Mount)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
    }

    [Test]
    public void Turned_after_the_drive_is_refused()
    {
        // the IMU 2.5° off where the drive ended, standing (one brake and the wheels on full lock): at the way's first fix
        var z = new RollTurnZero();
        Drive(z, 0, 0, 10);
        z.Begin(_t);
        Assert.That(Stand(z, 0, 0, 10, Ground + Mount, imuOffDeg: 2.5)?.Why, Is.EqualTo(RollTurnZero.NotStraight));

        // within 2° it is the same heading
        var z2 = new RollTurnZero();
        Drive(z2, 0, 0, 10);
        z2.Begin(_t);
        Assert.That(Stand(z2, 0, 0, 10, Ground + Mount, imuOffDeg: 1.5)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
    }

    [Test]
    public void A_drive_more_than_2_minutes_before_the_press_is_no_drive()
    {
        var z = new RollTurnZero();
        Drive(z, 0, 0, 10);
        Stand(z, 0, 0, 10, Ground + Mount, seconds: 120);   // two minutes on the spot, the IMU's drift unchecked
        z.Begin(_t);
        Assert.That(Stand(z, 0, 0, 10, Ground + Mount)?.Why, Is.EqualTo(RollTurnZero.NoApproach));
    }

    [Test]
    public void The_drive_is_RTK_fixed_all_along_and_heard_with_no_silence()
    {
        // RTK float for a moment 2 m before the spot: the drive starts again there, too short
        var z = new RollTurnZero();
        Drive(z, 0, 0, 10, quality: left => Math.Abs(left - 2) < 0.05 ? 5 : 4);
        z.Begin(_t);
        Assert.That(Stand(z, 0, 0, 10, Ground + Mount)?.Why, Is.EqualTo(RollTurnZero.NoApproach), "RTK float in it");

        // the GPS silent 3 s after the drive, then heard again: the drive is not taken across the silence
        var z2 = new RollTurnZero();
        Drive(z2, 0, 0, 10);
        _t += 3_000;
        Stand(z2, 0, 0, 10, Ground + Mount, seconds: 1);
        z2.Begin(_t);
        Assert.That(Stand(z2, 0, 0, 10, Ground + Mount)?.Why, Is.EqualTo(RollTurnZero.NoApproach), "a silence after it");

        // a fix with the antennas' heading starts it again too: a way is measured by one heading or the other
        var z3 = new RollTurnZero();
        Drive(z3, 0, 0, 10);
        z3.Track(At(0, 0, 10, 1, 0.03) with { HasDualHeading = true, Heading = 10 }, _t);
        _t += 100;
        z3.Begin(_t);
        Assert.That(Stand(z3, 0, 0, 10, Ground + Mount)?.Why, Is.EqualTo(RollTurnZero.NoApproach), "a dual fix in between");
    }

    [Test]
    public void A_second_way_with_no_drive_keeps_the_first()
    {
        var z = FirstWayMeasured();
        // turned round and pressed with no drive seen since the first way's (the GPS silent on the way round)
        _t += 60_000;
        Stand(z, 0, 0, 190, -Ground + Mount, seconds: 1);
        z.Second(_t);
        var refused = Stand(z, 0, 0, 190, -Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NoApproach));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound), "drive onto the spot again and measure the second way");
            Assert.That(z.First, Is.Not.Null);
        });
        Drive(z, 0, 0, 190);
        z.Second(_t);
        Assert.That(Stand(z, 0, 0, 190, -Ground + Mount)?.End, Is.EqualTo(RollTurnEnd.Kept));
    }

    [Test]
    public void Not_turned_round_by_the_drive_is_refused_and_the_first_way_kept()
    {
        var z = FirstWayMeasured();
        Drive(z, 0, 0, 197);   // 7° off round
        z.Second(_t);
        var refused = Stand(z, 0, 0, 197, -Ground + Mount);
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Why, Is.EqualTo(RollTurnZero.NotTurned));
            Assert.That(refused.TurnDeg, Is.EqualTo(173).Within(0.2));
            Assert.That(z.Step, Is.EqualTo(RollTurnStep.TurnRound));
        });
    }

    [Test]
    public void The_card_sees_the_drive_onto_the_spot_and_follows_the_turn_as_the_vehicle_is_driven_onto_it()
    {
        var z = new RollTurnZero();
        const RollTurnChecks still = RollTurnChecks.Heard | RollTurnChecks.RtkFixed | RollTurnChecks.RollRead
            | RollTurnChecks.Still | RollTurnChecks.ByDrive;
        var standing = At(0, 0, 10, 1, 0.03);
        Assert.That(z.Checks(standing, true, 0, out _), Is.EqualTo(still), "nothing driven: the heading's row red");
        Drive(z, 0, 0, 10);
        Assert.That(z.Checks(standing, true, 0, out var none), Is.EqualTo(still | RollTurnChecks.Heading), "driven onto it");
        Assert.That(none, Is.Null, "no turn before the first way");

        z.Begin(_t);
        Assert.That(Stand(z, 0, 0, 10, Ground + Mount)?.End, Is.EqualTo(RollTurnEnd.FirstWayDone));
        // driving round: once the last 3 m are straight the card shows the turn and the spot
        double h = 190 * Math.PI / 180;
        RollTurnLive? live = null;
        RollTurnChecks c = default;
        for (double left = 5; left > 1e-9; left -= 0.1)
        {
            var fix = At(-left * Math.Sin(h), -left * Math.Cos(h), 190, 1, 3.6);
            Hear(z, fix);
            c = z.Checks(fix, true, 0, out live);
            if (left > 2.05) Assert.That(live, Is.Null, $"{left:F1} m out: not 3 m driven yet");
        }
        Assert.Multiple(() =>
        {
            Assert.That(live!.Value.TurnDeg, Is.EqualTo(180).Within(0.2));
            Assert.That(live.Value.AlongM, Is.EqualTo(0.1).Within(0.02), "a fix before the spot");
            Assert.That(c & (RollTurnChecks.Heading | RollTurnChecks.TurnedRound | RollTurnChecks.Still),
                Is.EqualTo(RollTurnChecks.Heading | RollTurnChecks.TurnedRound), "still moving");
        });
    }
}
