// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models;

/// <summary>
/// How high an obstacle (an inner boundary) stands, chosen per obstacle in the boundary list
/// (<see cref="BoundaryPolygon.Level"/>): a fact about the ground, set once, whatever the job.
/// Kept in <c>field.geojson</c> as <c>isHard</c> and, for a low one, <c>isLow</c>. Fork only.
/// </summary>
public enum ObstacleLevel
{
    /// <summary>The implement may swing close to it (AgOpenGPS: a boundary that is not hard).</summary>
    Soft = 0,

    /// <summary>
    /// Low, as a ditch or a drain: hard for the tractor, whose wheels always keep out of it. Kept
    /// hard for the implement too, unless its tool profile says it passes over low obstacles (a
    /// mounted sprayer's boom, high above the ground). A tree, a pole or a wall stays
    /// <see cref="Hard"/>.
    /// </summary>
    Low = 1,

    /// <summary>Hard for the tractor and the implement: neither may enter it (a tree, a pole, a wall).</summary>
    Hard = 2,
}

/// <summary>The names <see cref="ObstacleLevel"/> has in web commands.</summary>
public static class ObstacleLevelNames
{
    public const string Soft = "soft";
    public const string Low = "low";
    public const string Hard = "hard";

    public static string ToName(this ObstacleLevel level) => level switch
    {
        ObstacleLevel.Low => Low,
        ObstacleLevel.Hard => Hard,
        _ => Soft,
    };

    /// <summary>The level a name stands for; null for a name that is none of them.</summary>
    public static ObstacleLevel? Parse(string? name) => name switch
    {
        Soft => ObstacleLevel.Soft,
        Low => ObstacleLevel.Low,
        Hard => ObstacleLevel.Hard,
        _ => null,
    };
}
