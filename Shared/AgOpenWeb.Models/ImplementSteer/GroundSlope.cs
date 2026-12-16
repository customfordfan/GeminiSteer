// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Ground topography metrics at a specific location and heading.
/// </summary>
public readonly record struct GroundSlope(
    double ElevationM,
    double CrossSlopeRad,
    double GradeRad)
{
    public static readonly GroundSlope Flat = new(0.0, 0.0, 0.0);

    /// <summary>Cross slope in degrees (+ right side lower / falling right).</summary>
    public double CrossSlopeDeg => CrossSlopeRad * (180.0 / Math.PI);

    /// <summary>Longitudinal grade in degrees (+ uphill / climbing).</summary>
    public double GradeDeg => GradeRad * (180.0 / Math.PI);

    /// <summary>Equivalent vehicle roll angle in degrees (+ right roll).</summary>
    public double RollDeg => CrossSlopeDeg;

    /// <summary>Equivalent vehicle pitch angle in degrees (+ nose up).</summary>
    public double PitchDeg => GradeDeg;

    /// <summary>
    /// Computes ground cross slope and grade from a 2D elevation gradient (dZ/dE, dZ/dN) along heading.
    /// </summary>
    /// <param name="elevationM">Elevation in meters.</param>
    /// <param name="dz_dE">Elevation gradient with respect to Easting.</param>
    /// <param name="dz_dN">Elevation gradient with respect to Northing.</param>
    /// <param name="headingRad">Travel heading in radians clockwise from North.</param>
    public static GroundSlope FromGradient(double elevationM, double dz_dE, double dz_dN, double headingRad)
    {
        double sinH = Math.Sin(headingRad);
        double cosH = Math.Cos(headingRad);

        // Grade is the directional slope along forward heading: (sinH, cosH)
        double slopeFwd = dz_dE * sinH + dz_dN * cosH;
        double gradeRad = Math.Atan(slopeFwd);

        // Lateral slope along the rightward vector: (cosH, -sinH)
        // If ground drops to the right, dz_lat is negative, so CrossSlopeRad is positive.
        double slopeRight = dz_dE * cosH - dz_dN * sinH;
        double crossSlopeRad = -Math.Atan(slopeRight);

        return new GroundSlope(elevationM, crossSlopeRad, gradeRad);
    }

    /// <summary>
    /// Constructs a GroundSlope directly from roll and pitch in degrees.
    /// </summary>
    public static GroundSlope FromRollPitchDeg(double elevationM, double rollDeg, double pitchDeg)
    {
        return new GroundSlope(
            elevationM,
            rollDeg * (Math.PI / 180.0),
            pitchDeg * (Math.PI / 180.0));
    }

    /// <summary>
    /// Converts this slope along <paramref name="headingRad"/> back into world-frame
    /// elevation partial derivatives (dZ/dE, dZ/dN).
    /// </summary>
    public (double DzDe, double DzDn) ToWorldGradient(double headingRad)
    {
        return ToWorldGradient(headingRad, CrossSlopeRad, GradeRad);
    }

    /// <summary>
    /// Converts vehicle roll (+ right side down) and pitch (+ nose up) along <paramref name="headingRad"/>
    /// (clockwise from North) into world-frame elevation partial derivatives (dZ/dE, dZ/dN).
    /// </summary>
    public static (double DzDe, double DzDn) ToWorldGradient(double headingRad, double rollRad, double pitchRad)
    {
        double sinH = Math.Sin(headingRad);
        double cosH = Math.Cos(headingRad);
        double slopeFwd = Math.Tan(pitchRad);
        double slopeRight = -Math.Tan(rollRad);

        double dzDe = slopeFwd * sinH + slopeRight * cosH;
        double dzDn = slopeFwd * cosH - slopeRight * sinH;
        return (dzDe, dzDn);
    }
}
