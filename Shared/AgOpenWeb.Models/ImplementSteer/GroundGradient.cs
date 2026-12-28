// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// How the ground rises: metres up per metre east and per metre north (the plane's gradient). Read at a heading it
/// gives what a body standing there would read: its roll (+ right side down, the tractor's sign) and its pitch (+ nose
/// up), and the controller's cross slope and grade. Pure, nothing allocated.
///
/// <para>Signs as the rest of the app: heading 0 north, clockwise, radians; forward is (sin h, cos h) east and north,
/// right is (cos h, −sin h). tan(pitch) is the rise along forward, tan(roll) the fall along right.</para>
/// </summary>
public readonly record struct GroundGradient(double East, double North)
{
    private const double Deg = 180.0 / Math.PI;

    /// <summary>The gradient of the ground under a body heading <paramref name="headingRad"/> that reads
    /// <paramref name="rollDeg"/> and <paramref name="pitchDeg"/> (no pitch sensor: 0, the roll alone).</summary>
    public static GroundGradient FromAttitude(double headingRad, double rollDeg, double pitchDeg)
    {
        double tr = Math.Tan(rollDeg / Deg), tp = Math.Tan(pitchDeg / Deg);
        double s = Math.Sin(headingRad), c = Math.Cos(headingRad);
        // g = tan(pitch) * forward - tan(roll) * right
        return new GroundGradient(tp * s - tr * c, tp * c + tr * s);
    }

    /// <summary>The roll a body heading <paramref name="headingRad"/> reads here, degrees, + right side down: how
    /// steeply and to which side the ground falls across it (the cross slope).</summary>
    public double RollDeg(double headingRad) =>
        Math.Atan(-(East * Math.Cos(headingRad) - North * Math.Sin(headingRad))) * Deg;

    /// <summary>The pitch a body heading <paramref name="headingRad"/> reads here, degrees, + nose up: the grade, + uphill
    /// ahead.</summary>
    public double PitchDeg(double headingRad) =>
        Math.Atan(East * Math.Sin(headingRad) + North * Math.Cos(headingRad)) * Deg;

    /// <summary>The steepest slope, degrees.</summary>
    public double SlopeDeg => Math.Atan(Math.Sqrt(East * East + North * North)) * Deg;
}

/// <summary>One point of the ground: where it is (field plane metres), its height, and what the tractor standing over it
/// read (its heading, roll and pitch; NaN where there was no reading, as an older elevation row's pitch).</summary>
/// <param name="Source">Which set of points it came from (an older file, today's passes): each source gets a height of
/// its own in a fit, so two sets a few centimetres apart in height (another base station, another year's tillage) share
/// their slope without spoiling it.</param>
public readonly record struct TerrainPoint(
    double E, double N, double Up, double HeadingRad, double RollDeg, double PitchDeg, ushort Source);
