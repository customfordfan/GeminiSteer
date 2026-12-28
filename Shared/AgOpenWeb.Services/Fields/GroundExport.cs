// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Services.Fields;

/// <summary>
/// A field's ground points as a table a spreadsheet opens: the columns <c>elevation.csv</c> always had
/// (<see cref="ElevationLogService.Header"/>), so what read that file still does. Only reads the field's file, on whatever
/// thread asks (the web server's); points not yet saved, 10 seconds' worth, are not in it.
/// </summary>
public static class GroundExport
{
    /// <summary>The table, or null with no ground logged.</summary>
    public static string? Csv(string fieldDirectory, LocalPlane? plane, double antennaHeight)
    {
        if (!GroundFile.Exists(fieldDirectory)) return null;
        var text = new StringBuilder(ElevationLogService.Header).Append("\r\n");
        GroundFile.Open(fieldDirectory, antennaHeight, p =>
        {
            var at = plane?.ConvertGeoCoordToWgs84(new GeoCoord(p.N, p.E));
            text.Append(ElevationLogService.Row(at?.Latitude ?? double.NaN, at?.Longitude ?? double.NaN, p.Up, 4, p.E, p.N,
                (p.HeadingRad * 180 / Math.PI + 360) % 360, p.RollDeg, p.PitchDeg)).Append("\r\n");
        }, (_, _) => { }, readOnly: true);
        return text.ToString();
    }
}
