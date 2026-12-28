// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.GPS;

/// <summary>
/// The ground under a tractor's antenna: the antenna taken back down the tractor's own up axis by its height, through
/// the roll and the pitch. On an 8° side hill a 3.2 m antenna is 0.45 m to the downhill side of the ground it stands
/// over, and taking its height off straight down puts the ground 0.03 m too low and in the wrong place: the elevation
/// log was the antenna's place less its height. Pure, nothing allocated.
///
/// <para>Signs as the rest of the app: heading 0 north, clockwise, radians; roll + the tractor tilted right (its right
/// side down, as <c>AntennaToPivotTransform</c>); pitch + nose up. The tractor's up axis in its own frame, the roll
/// taken about its forward axis first, then the pitch about its right axis, is (forward −cos roll sin pitch, right
/// sin roll, up cos roll cos pitch).</para>
/// </summary>
public static class GroundPoint
{
    /// <summary>A roll or pitch further than this (degrees), or no number, is no reading and is taken as 0: no sensor
    /// gives a tractor at work that much, and a sentinel (88888, 65535) must not throw the point metres away.</summary>
    public const double MaxAngleDeg = 45.0;

    /// <summary>A roll or pitch as used: 0 when it is no reading (<see cref="MaxAngleDeg"/>).</summary>
    public static double Angle(double degrees) =>
        double.IsFinite(degrees) && Math.Abs(degrees) <= MaxAngleDeg ? degrees : 0;

    /// <summary>The ground under the antenna, against the antenna: metres east, north and up (the up part is negative,
    /// the ground is below).</summary>
    /// <param name="headingRad">The tractor's heading, radians, 0 north, clockwise.</param>
    /// <param name="rollDeg">The tractor's roll, degrees, + right side down.</param>
    /// <param name="pitchDeg">The tractor's pitch, degrees, + nose up.</param>
    /// <param name="antennaHeight">The antenna's height above the ground, metres.</param>
    public static (double DEast, double DNorth, double DUp) FromAntenna(
        double headingRad, double rollDeg, double pitchDeg, double antennaHeight)
    {
        if (!double.IsFinite(antennaHeight) || !double.IsFinite(headingRad)) return (0, 0, 0);
        double roll = Angle(rollDeg) * Math.PI / 180.0, pitch = Angle(pitchDeg) * Math.PI / 180.0;
        double upForward = -Math.Cos(roll) * Math.Sin(pitch);
        double upRight = Math.Sin(roll);
        double upUp = Math.Cos(roll) * Math.Cos(pitch);
        double sin = Math.Sin(headingRad), cos = Math.Cos(headingRad);
        // forward is (sin, cos) east and north, right is (cos, −sin)
        double upEast = upForward * sin + upRight * cos;
        double upNorth = upForward * cos - upRight * sin;
        return (-antennaHeight * upEast, -antennaHeight * upNorth, -antennaHeight * upUp);
    }

    /// <summary>Latitude and longitude moved by a few metres east and north (WGS84 radii of curvature at that
    /// latitude): within a millimetre for the metre or so an antenna leans.</summary>
    public static (double Latitude, double Longitude) Move(double latitude, double longitude, double east, double north)
    {
        const double a = 6378137.0, e2 = 6.69437999014e-3;
        double phi = latitude * Math.PI / 180.0;
        double s = Math.Sin(phi);
        double w = 1 - e2 * s * s;
        double meridian = a * (1 - e2) / (w * Math.Sqrt(w));
        double normal = a / Math.Sqrt(w);
        double cosPhi = Math.Cos(phi);
        double dLat = north / meridian * 180.0 / Math.PI;
        double dLon = Math.Abs(cosPhi) < 1e-9 ? 0 : east / (normal * cosPhi) * 180.0 / Math.PI;
        return (latitude + dLat, longitude + dLon);
    }
}
