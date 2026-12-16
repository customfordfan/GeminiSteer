// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// A simulated Southwest Iowa terrace field model with rolling topography,
/// an 8° side-hill slope, 4% downhill grade, and contour terrace curves (R = 40 m)
/// with realistic terrace ridges and channels.
/// </summary>
public sealed class SouthwestIowaTerraceField : ITerrainSurface
{
    /// <summary>Base side-hill slope in degrees (default 8.0°).</summary>
    public double BaseSideHillDeg { get; init; } = 8.0;

    /// <summary>Downhill grade ratio (e.g. 0.04 = 4% grade downhill towards South).</summary>
    public double DownhillGradeRatio { get; init; } = 0.04;

    /// <summary>Terrace curve radius in meters (default 40 m).</summary>
    public double TerraceCurveRadiusM { get; init; } = 40.0;

    /// <summary>Center Easting of the main contour terrace arc.</summary>
    public double TerraceCenterE { get; init; } = 40.0;

    /// <summary>Center Northing of the main contour terrace arc.</summary>
    public double TerraceCenterN { get; init; } = 0.0;

    /// <summary>Height of the terrace ridge in meters (default 0.75 m).</summary>
    public double RidgeHeightM { get; init; } = 0.75;

    /// <summary>Spacing between consecutive terrace ridges down the hill in meters.</summary>
    public double TerraceSpacingM { get; init; } = 45.0;

    public double GetElevation(double easting, double northing)
    {
        // 1. Regional slope: East falls with BaseSideHillDeg; North falls with DownhillGradeRatio (going south decreases elevation)
        double tanSideHill = Math.Tan(BaseSideHillDeg * (Math.PI / 180.0));
        double zRegional = -easting * tanSideHill - northing * DownhillGradeRatio;

        // 2. Contour terrace wave: radial terraces centered around (TerraceCenterE, TerraceCenterN)
        double de = easting - TerraceCenterE;
        double dn = northing - TerraceCenterN;
        double distFromCenter = Math.Sqrt(de * de + dn * dn);

        // Sinusoidal terrace berms and channels with period = TerraceSpacingM
        double terracePhase = (distFromCenter - TerraceCurveRadiusM) * (2.0 * Math.PI / TerraceSpacingM);
        double zTerraceBerm = RidgeHeightM * Math.Sin(terracePhase);

        return zRegional + zTerraceBerm;
    }

    public GroundSlope GetSlopeAt(double easting, double northing, double headingRad)
    {
        double elev = GetElevation(easting, northing);

        // Analytical partial derivatives
        double tanSideHill = Math.Tan(BaseSideHillDeg * (Math.PI / 180.0));
        double dz_dE = -tanSideHill;
        double dz_dN = -DownhillGradeRatio;

        double de = easting - TerraceCenterE;
        double dn = northing - TerraceCenterN;
        double dist = Math.Sqrt(de * de + dn * dn);

        if (dist > 1e-4)
        {
            double k = (2.0 * Math.PI / TerraceSpacingM);
            double terracePhase = (dist - TerraceCurveRadiusM) * k;
            double dZ_dDist = RidgeHeightM * k * Math.Cos(terracePhase);

            dz_dE += dZ_dDist * (de / dist);
            dz_dN += dZ_dDist * (dn / dist);
        }

        return GroundSlope.FromGradient(elev, dz_dE, dz_dN, headingRad);
    }
}
