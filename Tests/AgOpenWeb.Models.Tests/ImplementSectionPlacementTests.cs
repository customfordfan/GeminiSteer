// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The rule a trailed implement's sections and painted area are placed by (fork only;
/// <see cref="ImplementSectionPlacement"/>): turned about the pin, the way driven, the receiver's time of day. Following it
/// fix by fix is the service's (<c>ImplementSectionFollowerTests</c> in the Services tests).
/// </summary>
[TestFixture]
public class ImplementSectionPlacementTests
{
    [TestCase(0.0, 2.0)]
    [TestCase(45.0, -3.0)]
    [TestCase(300.0, 1.2)]
    [TestCase(359.0, 2.5)]
    public void Turned_about_the_pin_it_is_where_the_implement_s_own_gps_puts_it(double modelHeadingDeg, double diffDeg)
    {
        const double behind = 4.15;
        double h = modelHeadingDeg * Math.PI / 180, d = diffDeg * Math.PI / 180;
        double pinE = 12.0, pinN = -7.0;
        double modelE = pinE - Math.Sin(h) * behind, modelN = pinN - Math.Cos(h) * behind;
        // an antenna on the implement's centre line, 2 m behind the pin, the implement turned by diffDeg
        double antennaE = pinE - Math.Sin(h + d) * 2.0, antennaN = pinN - Math.Cos(h + d) * 2.0;
        var pose = ImplementGpsGeometry.Solve(antennaE, antennaN, double.NaN, double.NaN, pinE, pinN, behind, 0, 0,
            modelE, modelN, h)!.Value;

        var (e, n, heading) = ImplementSectionPlacement.TurnAboutPin(pinE, pinN, modelE, modelN, h, d);
        Assert.Multiple(() =>
        {
            Assert.That(pose.HeadingDiffDeg, Is.EqualTo(diffDeg).Within(1e-9));
            Assert.That(e, Is.EqualTo(pose.WorkE).Within(1e-9));
            Assert.That(n, Is.EqualTo(pose.WorkN).Within(1e-9));
            Assert.That(heading, Is.EqualTo(pose.HeadingRad).Within(1e-9));
            Assert.That(heading, Is.InRange(0, 2 * Math.PI));
        });
    }

    // Sourcery on fork #654: the receivers' noise moves a standing tractor's fix a centimetre or two a fix, and the
    // painted strip crept; a fix moved by another plane or by hand counted as up to a metre driven.
    [TestCase(0.02, 0.03, 0.0, TestName = "Standing_still_the_receivers_noise_is_no_way_driven")]
    [TestCase(0.02, 0.19, 0.0, TestName = "Under_0_2_m_a_second_the_tractor_stands")]
    [TestCase(0.2, 2.0, 0.2, TestName = "Driving_the_way_between_two_fixes_is_driven")]
    [TestCase(0.2, -2.0, 0.2, TestName = "Reversing_is_driven_too")]
    [TestCase(4.9, 2.0, 4.9, TestName = "A_way_of_fixes_lost_is_driven")]
    [TestCase(5.1, 2.0, 0.0, TestName = "A_jump_of_more_than_5_m_is_no_way_driven")]
    [TestCase(double.NaN, 2.0, 0.0, TestName = "No_way_is_no_way_driven")]
    [TestCase(0.2, double.NaN, 0.0, TestName = "No_speed_is_standing")]
    public void The_way_driven(double stepM, double speedMps, double driven) =>
        Assert.That(ImplementSectionPlacement.Driven(stepM, speedMps), Is.EqualTo(driven));

    [Test]
    public void Turned_clockwise_the_working_centre_behind_the_pin_goes_left()
    {
        // heading north, the drill 2.5 m behind the pin, turned 1 degree clockwise: 4.4 cm left
        var (e, n, _) = ImplementSectionPlacement.TurnAboutPin(0, 0, 0, -2.5, 0, Math.PI / 180);
        Assert.Multiple(() =>
        {
            Assert.That(e, Is.EqualTo(-2.5 * Math.Sin(Math.PI / 180)).Within(1e-12));
            Assert.That(e, Is.LessThan(-0.04));
            Assert.That(n, Is.EqualTo(-2.5 * Math.Cos(Math.PI / 180)).Within(1e-12));
        });
    }

    [TestCase(10_000L, 9_000L, 1_000L, TestName = "A_second_later_is_a_second")]
    [TestCase(9_000L, 10_000L, -1_000L, TestName = "A_second_earlier_is_minus_a_second")]
    [TestCase(500L, 86_399_500L, 1_000L, TestName = "Across_the_days_end_is_the_second_between")]
    [TestCase(86_399_500L, 500L, -1_000L, TestName = "Back_across_the_days_end_is_minus_the_second_between")]
    public void Time_of_day_between_two_fixes(long a, long b, long since) =>
        Assert.That(ImplementSectionPlacement.DayClockSince(a, b), Is.EqualTo(since));
}
