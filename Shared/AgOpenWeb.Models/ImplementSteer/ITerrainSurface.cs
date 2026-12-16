// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Provides elevation and slope queries across a continuous 2D field coordinate space.
/// </summary>
public interface ITerrainSurface
{
    /// <summary>
    /// Gets the elevation (m) at the given Easting and Northing coordinate.
    /// </summary>
    double GetElevation(double easting, double northing);

    /// <summary>
    /// Computes the cross-slope and longitudinal grade at the given location for a vehicle facing headingRad.
    /// </summary>
    GroundSlope GetSlopeAt(double easting, double northing, double headingRad);
}

/// <summary>
/// Completely flat field with zero elevation and zero slope everywhere.
/// </summary>
public sealed class FlatTerrainSurface : ITerrainSurface
{
    public static readonly FlatTerrainSurface Instance = new();

    public double GetElevation(double easting, double northing) => 0.0;

    public GroundSlope GetSlopeAt(double easting, double northing, double headingRad) => GroundSlope.Flat;
}

/// <summary>
/// Uniform constant planar slope (e.g. an 8° side hill falling to the East).
/// </summary>
public sealed class UniformSlopeSurface : ITerrainSurface
{
    private readonly double _slopeAngleRad;
    private readonly double _fallDirectionRad; // direction towards lowest ground (rad clockwise from North)

    public UniformSlopeSurface(double slopeAngleDeg, double fallDirectionDeg = 90.0)
    {
        _slopeAngleRad = slopeAngleDeg * (System.Math.PI / 180.0);
        _fallDirectionRad = fallDirectionDeg * (System.Math.PI / 180.0);
    }

    public double GetElevation(double easting, double northing)
    {
        // Distance in fall direction: de*sin(fall) + dn*cos(fall)
        double distFall = easting * System.Math.Sin(_fallDirectionRad) + northing * System.Math.Cos(_fallDirectionRad);
        return -distFall * System.Math.Tan(_slopeAngleRad);
    }

    public GroundSlope GetSlopeAt(double easting, double northing, double headingRad)
    {
        double elev = GetElevation(easting, northing);
        // Gradient towards fall direction
        double tanSlope = System.Math.Tan(_slopeAngleRad);
        double dz_dE = -System.Math.Sin(_fallDirectionRad) * tanSlope;
        double dz_dN = -System.Math.Cos(_fallDirectionRad) * tanSlope;
        return GroundSlope.FromGradient(elev, dz_dE, dz_dN, headingRad);
    }
}
