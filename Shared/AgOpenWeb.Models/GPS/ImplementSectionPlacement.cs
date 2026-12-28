// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.GPS;

/// <summary>
/// The rule a trailed implement's sections and painted area are placed by, against the model's (fork only; Network IO ›
/// Implement GPS › <i>Sections and painting where it really is</i>, off by default): its numbers and its pure helpers.
/// The model follows the pin and never slides; on a slope a trailed drill slides downhill, and its own GPS measures
/// where it really is (<see cref="ImplementGpsGeometry"/>). Both turn about the same pin, the tractor's, so where the
/// real implement works is the model's turned about the pin by the difference of their headings
/// (<see cref="ImplementGpsPose.HeadingDiffDeg"/>, <see cref="TurnAboutPin"/>). The measures are followed
/// by the implement GPS service (<c>ImplementSectionFollower</c> in <c>Services/Implement</c>, which holds the state:
/// Models keeps the rule's numbers and pure helpers only, CONTRIBUTING.md; Sourcery on fork #654).
///
/// <para><b>When its GPS is followed.</b> Every trusted measure is taken, whatever its size (T, 17 Dec 2026: no limit
/// against the model any more: the implement's own receiver is where it really is). With no trusted measure for
/// <see cref="FreshMs"/> of the tractor receiver's time (the time of day on its fixes, the day's end taken across,
/// <see cref="DayClockSince"/>) there is nothing to follow and the model is used.</para>
///
/// <para><b>No easing.</b> The heading used is the one measured, at once, and the model's at once when there is no
/// measure to follow (T, 17 Dec 2026: the gentle move between the two is gone; a step shows in the painted area where
/// the receiver gains or loses its trusted fix).</para>
///
/// <para>Made for a tester's no-till drill (3 m, trailed, a dual-antenna GPS on it since 1 Dec 2026): on his slopes the
/// drill worked 4 to 6 cm off the model on average, 1 to 2 cm more for each degree of roll, and up to 15 cm, while the
/// map painted the model's strip (3 and 5 Dec 2026).</para>
/// </summary>
public static class ImplementSectionPlacement
{
    /// <summary>The measure is followed while one was taken this recently (ms of the tractor receiver's time); then the
    /// model is used again.</summary>
    public const long FreshMs = 1000;

    private const long DayMs = 24L * 3600 * 1000;

    /// <summary>Below this speed (m/s) the tractor stands, and the way between two fixes is the receivers' noise, not a
    /// way driven: nothing moves (<see cref="Driven"/>). 0.2 m/s is 0.7 km/h; a drill sows at 5 to 10 km/h.</summary>
    public const double MovingMps = 0.2;

    /// <summary>Two places further apart than this (m) are not a way driven between two fixes or two ticks: another
    /// field's plane, the fix moved by hand (Offset Fix), the tractor's fixes lost for seconds (<see cref="Driven"/>).</summary>
    public const double JumpM = 5.0;

    /// <summary>The way driven between two fixes (or two control ticks) that may move the heading used: nothing while the
    /// tractor stands (under <see cref="MovingMps"/>, the receivers' noise moves the fix a centimetre or two a fix) and
    /// nothing for a jump over <see cref="JumpM"/> (another plane, the fix moved by hand); not a number, negative: none
    /// (Sourcery on fork #654).</summary>
    /// <param name="stepM">How far apart the two places are, metres.</param>
    /// <param name="speedMps">The tractor's speed, m/s (either way).</param>
    public static double Driven(double stepM, double speedMps) =>
        double.IsFinite(stepM) && stepM > 0 && stepM <= JumpM && double.IsFinite(speedMps)
            && Math.Abs(speedMps) >= MovingMps ? stepM : 0;

    /// <summary><paramref name="a"/> less <paramref name="b"/> on the clock of the day (ms), from minus half a day to half
    /// a day: the day's end between them taken across.</summary>
    public static long DayClockSince(long a, long b)
    {
        long d = (a - b) % DayMs;
        if (d > DayMs / 2) d -= DayMs;
        if (d < -DayMs / 2) d += DayMs;
        return d;
    }

    /// <summary>The model's working centre and heading turned about the pin by <paramref name="diffRad"/> (clockwise,
    /// headings 0 north and clockwise, radians): where a trailed implement whose heading is that far from the model's
    /// works. Pure: the control tick's turn of the tool before the sections.</summary>
    public static (double E, double N, double HeadingRad) TurnAboutPin(double pinE, double pinN, double toolE, double toolN,
        double toolHeadingRad, double diffRad)
    {
        double dE = toolE - pinE, dN = toolN - pinN;
        double c = Math.Cos(diffRad), s = Math.Sin(diffRad);
        double heading = toolHeadingRad + diffRad;
        heading %= 2 * Math.PI;
        if (heading < 0) heading += 2 * Math.PI;
        return (pinE + dE * c + dN * s, pinN - dE * s + dN * c, heading);
    }
}
