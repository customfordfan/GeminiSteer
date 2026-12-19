// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Result of evaluating a candidate turn path's implement-and-tractor footprint against a hard
/// outer field boundary and any non-drive-through inner obstacle polygons.
/// </summary>
public readonly record struct ImplementTurnClearanceResult(
    bool IsClear,
    double MaxIntrusionM,
    bool ViolatedOuter,
    bool ViolatedInnerObstacle,
    double OuterIntrusionM,
    double InnerIntrusionM);

/// <summary>
/// Evaluates hard-boundary and inner-obstacle clearance for candidate U-turns and S-turns.
/// When passive implement steering is enabled, the working point stays on the planned turn path
/// while the tractor swings outward by kinematic off-tracking; this evaluator checks both the
/// working-point-on-path implement footprint and the tractor/tank outward swing envelope, in
/// addition to the standard <see cref="ImplementSweptPath"/> body corners.
/// </summary>
public static class ImplementTurnClearance
{
    private const double Eps = 1e-9;

    /// <summary>
    /// Builds all footprint points (in world Easting/Northing) that must remain clear of hard
    /// boundaries and obstacles along <paramref name="path"/>.
    /// </summary>
    public static List<Vec2> BuildFootprintPoints(
        IReadOnlyList<Vec3> path,
        ToolGeometry toolGeom,
        double trackWidthM,
        double wheelbaseM,
        bool passiveSteerEnabled)
    {
        var vec3Points = BuildFootprintVec3Points(path, toolGeom, trackWidthM, wheelbaseM, passiveSteerEnabled);
        var result = new List<Vec2>(vec3Points.Count);
        for (int i = 0; i < vec3Points.Count; i++)
        {
            result.Add(new Vec2(vec3Points[i].Easting, vec3Points[i].Northing));
        }
        return result;
    }

    /// <summary>
    /// Evaluates a candidate turn path against an optional hard outer boundary polygon
    /// (<see cref="TurnClearance.KeepSide.Inside"/>) and optional non-drive-through inner obstacle
    /// polygons (<see cref="TurnClearance.KeepSide.Outside"/>).
    /// </summary>
    public static ImplementTurnClearanceResult Evaluate(
        IReadOnlyList<Vec3> path,
        ToolGeometry toolGeom,
        double trackWidthM,
        double wheelbaseM,
        bool passiveSteerEnabled,
        IReadOnlyList<Vec2>? hardOuterPolygon,
        IReadOnlyList<IReadOnlyList<Vec2>>? innerObstaclePolygons,
        double marginM)
    {
        bool checkOuter = hardOuterPolygon != null && hardOuterPolygon.Count >= 3;
        bool checkInner = innerObstaclePolygons != null && innerObstaclePolygons.Count > 0;

        if (path == null || path.Count == 0 || (!checkOuter && !checkInner))
        {
            return new ImplementTurnClearanceResult(
                IsClear: true,
                MaxIntrusionM: double.NegativeInfinity,
                ViolatedOuter: false,
                ViolatedInnerObstacle: false,
                OuterIntrusionM: double.NegativeInfinity,
                InnerIntrusionM: double.NegativeInfinity);
        }

        double margin = Math.Max(0.0, marginM);
        var footprint = BuildFootprintVec3Points(path, toolGeom, trackWidthM, wheelbaseM, passiveSteerEnabled);

        double outerIntrusion = double.NegativeInfinity;
        bool violatedOuter = false;
        if (checkOuter)
        {
            var outerResult = TurnClearance.Evaluate(footprint, hardOuterPolygon!, TurnClearance.KeepSide.Inside, margin);
            outerIntrusion = outerResult.MaxIntrusion;
            violatedOuter = !outerResult.IsClear;
        }

        double innerIntrusion = double.NegativeInfinity;
        bool violatedInner = false;
        if (checkInner)
        {
            for (int i = 0; i < innerObstaclePolygons!.Count; i++)
            {
                var obstacle = innerObstaclePolygons[i];
                if (obstacle == null || obstacle.Count < 3) continue;
                var obsResult = TurnClearance.Evaluate(footprint, obstacle, TurnClearance.KeepSide.Outside, margin);
                if (obsResult.MaxIntrusion > innerIntrusion) innerIntrusion = obsResult.MaxIntrusion;
                if (!obsResult.IsClear) violatedInner = true;
            }
        }

        double maxIntrusion = Math.Max(outerIntrusion, innerIntrusion);
        return new ImplementTurnClearanceResult(
            IsClear: !violatedOuter && !violatedInner,
            MaxIntrusionM: maxIntrusion,
            ViolatedOuter: violatedOuter,
            ViolatedInnerObstacle: violatedInner,
            OuterIntrusionM: outerIntrusion,
            InnerIntrusionM: innerIntrusion);
    }

    private static List<Vec3> BuildFootprintVec3Points(
        IReadOnlyList<Vec3> path,
        ToolGeometry toolGeom,
        double trackWidthM,
        double wheelbaseM,
        bool passiveSteerEnabled)
    {
        if (path == null || path.Count == 0)
            return new List<Vec3>();

        var swept = ImplementSweptPath.Compute(path, toolGeom);
        int n = path.Count;
        int extraPerPoint = passiveSteerEnabled
            ? (toolGeom.Mount == ToolMount.TBT ? 10 : 8)
            : 0;
        var points = new List<Vec3>(n * (4 + extraPerPoint));

        for (int i = 0; i < swept.FrontLeft.Count; i++) points.Add(swept.FrontLeft[i]);
        for (int i = 0; i < swept.FrontRight.Count; i++) points.Add(swept.FrontRight[i]);
        for (int i = 0; i < swept.RearLeft.Count; i++) points.Add(swept.RearLeft[i]);
        for (int i = 0; i < swept.RearRight.Count; i++) points.Add(swept.RearRight[i]);

        if (!passiveSteerEnabled)
            return points;

        double halfWidth = Math.Max(0.0, toolGeom.Width * 0.5);
        double halfTrack = Math.Max(0.5, trackWidthM * 0.5);
        double tractorNose = Math.Max(1.0, wheelbaseM) + 0.5;
        double rearExt = toolGeom.Mount is ToolMount.Trailing or ToolMount.TBT
            ? Math.Max(0.0, toolGeom.TrailingToolToPivotLength)
            : Math.Max(0.0, toolGeom.Length);

        double hitchAbs = Math.Abs(toolGeom.AttachX);
        double bTrailing = hitchAbs + Math.Max(0.0, toolGeom.TrailingHitchLength);
        double bTank = hitchAbs + Math.Max(0.0, toolGeom.TankTrailingHitchLength);
        double bTbtImpl = Math.Max(0.0, toolGeom.TankRearHitchLength) + Math.Max(0.0, toolGeom.TrailingHitchLength);

        for (int i = 0; i < n; i++)
        {
            Vec3 p = path[i];
            double heading = TangentHeadingAt(path, i);
            double sinH = Math.Sin(heading);
            double cosH = Math.Cos(heading);
            // Right unit vector in clockwise-from-North frame
            double rE = cosH;
            double rN = -sinH;

            // 1. Working-point-on-path implement wingtips and rear corners
            points.Add(new Vec3(p.Easting + rE * halfWidth, p.Northing + rN * halfWidth, heading));
            points.Add(new Vec3(p.Easting - rE * halfWidth, p.Northing - rN * halfWidth, heading));

            double rearE = p.Easting - sinH * rearExt;
            double rearN = p.Northing - cosH * rearExt;
            points.Add(new Vec3(rearE + rE * halfWidth, rearN + rN * halfWidth, heading));
            points.Add(new Vec3(rearE - rE * halfWidth, rearN - rN * halfWidth, heading));

            // 2. Tractor outward off-tracking swing envelope (sign: kappa > 0 is right turn -> outside is left / -right)
            double kappa = EstimateCurvatureAt(path, i);
            double absKappa = Math.Abs(kappa);
            double dOut = toolGeom.Mount switch
            {
                ToolMount.FrontFixed => -0.5 * (hitchAbs * hitchAbs) * kappa,
                ToolMount.RearFixed => 0.5 * (hitchAbs * hitchAbs) * kappa,
                ToolMount.Trailing => Math.Sign(kappa) * Math.Min(
                    0.5 * bTrailing * bTrailing * absKappa,
                    Math.Min(bTrailing * 0.70, 0.45 / Math.Max(0.02, absKappa))),
                ToolMount.TBT => Math.Sign(kappa) * Math.Min(
                    0.5 * (bTank * bTank + bTbtImpl * bTbtImpl) * absKappa,
                    Math.Min((bTank + bTbtImpl) * 0.65, 0.55 / Math.Max(0.02, absKappa))),
                _ => 0.0,
            };

            double latT = -dOut - toolGeom.Offset;
            double longT = toolGeom.Mount switch
            {
                ToolMount.FrontFixed => -hitchAbs,
                ToolMount.RearFixed => hitchAbs,
                ToolMount.Trailing => bTrailing + Math.Max(0.0, toolGeom.TrailingToolToPivotLength),
                ToolMount.TBT => bTank + bTbtImpl + Math.Max(0.0, toolGeom.TrailingToolToPivotLength),
                _ => 0.0,
            };

            // Tractor rear axle corners shifted along path tangent (wait: evaluate at path point directly so
            // straight-to-curve transitions conservatively bound outward swing right at the arc station too)
            double baseE = p.Easting + sinH * Math.Min(longT, 0.0);
            double baseN = p.Northing + cosH * Math.Min(longT, 0.0);
            if (toolGeom.Mount is ToolMount.Trailing or ToolMount.TBT)
            {
                baseE = p.Easting;
                baseN = p.Northing;
            }

            double tCenterE = baseE + rE * latT;
            double tCenterN = baseN + rN * latT;

            points.Add(new Vec3(tCenterE + rE * halfTrack, tCenterN + rN * halfTrack, heading));
            points.Add(new Vec3(tCenterE - rE * halfTrack, tCenterN - rN * halfTrack, heading));

            double noseE = tCenterE + sinH * tractorNose;
            double noseN = tCenterN + cosH * tractorNose;
            points.Add(new Vec3(noseE + rE * halfTrack, noseN + rN * halfTrack, heading));
            points.Add(new Vec3(noseE - rE * halfTrack, noseN - rN * halfTrack, heading));

            if (toolGeom.Mount == ToolMount.TBT)
            {
                double tankLat = -0.5 * (bTbtImpl * bTbtImpl) * kappa - toolGeom.Offset;
                double tankHalfWidth = Math.Max(1.0, halfTrack);
                double tankE = p.Easting + rE * tankLat;
                double tankN = p.Northing + rN * tankLat;
                points.Add(new Vec3(tankE + rE * tankHalfWidth, tankN + rN * tankHalfWidth, heading));
                points.Add(new Vec3(tankE - rE * tankHalfWidth, tankN - rN * tankHalfWidth, heading));
            }
        }

        return points;
    }

    private static double TangentHeadingAt(IReadOnlyList<Vec3> path, int i)
    {
        int n = path.Count;
        if (n < 2) return path[i].Heading;
        int prev = Math.Max(0, i - 1);
        int next = Math.Min(n - 1, i + 1);
        double dx = path[next].Easting - path[prev].Easting;
        double dy = path[next].Northing - path[prev].Northing;
        if (dx * dx + dy * dy < Eps) return path[i].Heading;
        return Math.Atan2(dx, dy);
    }

    private static double EstimateCurvatureAt(IReadOnlyList<Vec3> path, int i)
    {
        int n = path.Count;
        if (n < 3) return 0.0;

        int prev = Math.Max(0, i - 1);
        int next = Math.Min(n - 1, i + 1);
        if (prev == i || next == i) return 0.0;

        double uE = path[i].Easting - path[prev].Easting;
        double uN = path[i].Northing - path[prev].Northing;
        double vE = path[next].Easting - path[i].Easting;
        double vN = path[next].Northing - path[i].Northing;
        double wE = path[next].Easting - path[prev].Easting;
        double wN = path[next].Northing - path[prev].Northing;

        double d1 = Math.Sqrt(uE * uE + uN * uN);
        double d2 = Math.Sqrt(vE * vE + vN * vN);
        double d3 = Math.Sqrt(wE * wE + wN * wN);
        if (d1 < 1e-6 || d2 < 1e-6 || d3 < 1e-6) return 0.0;

        // Clockwise signed cross product in (Easting, Northing): + for right/clockwise turn
        double crossCw = vE * uN - vN * uE;
        double kappa = (2.0 * crossCw) / (d1 * d2 * d3);
        return Math.Clamp(kappa, -0.35, 0.35);
    }
}
