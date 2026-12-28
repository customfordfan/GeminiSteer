// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.Track;

/// <summary>
/// Which point of the machine a new AB line or curve is recorded from (fork only). The tractor's pivot is what AgOpenGPS
/// records; with a GPS on the implement the operator may record the implement's working centre instead, so a line driven
/// to put the implement where it should work is the implement's own track.
/// </summary>
public enum RecordingPoint
{
    /// <summary>The tractor's pivot, as AgOpenGPS records.</summary>
    Tractor = 0,
    /// <summary>The implement's working centre, where its own GPS puts it.</summary>
    Implement = 1,
}

/// <summary>
/// Where the implement's working centre is on the field's plane, from the model's (pure; fork only). The implement's
/// GPS pose is kept against the model's working centre: across (+ right of the model's heading), along (+ ahead) and the
/// heading difference (+ clockwise), the way the map draws it (<c>implementGpsSk</c>).
/// </summary>
public static class ImplementRecordingPlace
{
    /// <param name="modelEasting">The model's working centre.</param>
    /// <param name="modelNorthing">The model's working centre.</param>
    /// <param name="modelHeadingRad">The model's tool heading, radians clockwise from north.</param>
    /// <param name="acrossM">The implement's working centre against the model's, + right of the model's heading.</param>
    /// <param name="alongM">And along the model's heading, + ahead.</param>
    /// <param name="headingDiffDeg">The implement's real heading less the model's, degrees, + clockwise.</param>
    /// <returns>The implement's working centre and its real heading in radians, 0 to 2π.</returns>
    public static (double Easting, double Northing, double HeadingRad) Place(
        double modelEasting, double modelNorthing, double modelHeadingRad,
        double acrossM, double alongM, double headingDiffDeg)
    {
        double s = Math.Sin(modelHeadingRad), c = Math.Cos(modelHeadingRad);
        double e = modelEasting + c * acrossM + s * alongM;
        double n = modelNorthing - s * acrossM + c * alongM;
        double h = (modelHeadingRad + headingDiffDeg * Math.PI / 180.0) % (2 * Math.PI);
        if (h < 0) h += 2 * Math.PI;
        return (e, n, h);
    }
}
