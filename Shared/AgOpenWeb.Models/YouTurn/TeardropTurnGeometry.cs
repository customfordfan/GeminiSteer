// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.YouTurn
{
    /// <summary>
    /// The teardrop U-turn onto a pass nearer than twice the turn radius (fork only): from the end
    /// of the pass the tractor turns away from the next pass, into the room on the other side, by
    /// half a turn and an angle more, runs straight back across its own pass and turns that angle
    /// onto the next pass. It reaches only one radius past where it leaves the pass (a sagitta turn
    /// onto a pass 8 m over at a 5.4 m radius reaches 12.7 m, a keyhole 10.7 m), so beside an
    /// obstacle that stops the pass it leaves less of it to do; it lands behind where it left the
    /// pass, and its loop drives over the crop on the free side. A tester drew it on his field
    /// (Couto da Ribeira, 27 Nov 2026): on a pass a big obstacle stops, loop into the free room
    /// beside it and come back up the pass beside.
    ///
    /// The plain teardrop loops at once and crosses its own pass on its way back about a radius
    /// below where it left it, so it lands well behind (15.6 m below the end of the next pass on
    /// that field, planned for an 8 m front boom). A <see cref="Shape"/> can first veer into the free
    /// side and run on along it before it loops (<see cref="Shape.Veer"/>, <see cref="Shape.Run"/>):
    /// where the obstacle's turn line opens away on the free side the loop is made up there and the
    /// way back crosses the pass near its end, so the turn lands about a radius below the end of the
    /// next pass (6 m there; the tester asked for both ends as near the obstacle as can be, 1 Dec
    /// 2026). The planner seats a few shapes and keeps the one that leaves least of the two passes
    /// (<see cref="Shapes"/>, <see cref="Neighbours"/>).
    ///
    /// Heading convention as the rest of the guidance code: <c>atan2(easting, northing)</c>,
    /// clockwise from north.
    /// </summary>
    public static class TeardropTurnGeometry
    {
        private const double TwoPi = Math.PI * 2.0;

        /// <summary>
        /// The least straight between the loop and the arc onto the next pass, as a share of the
        /// radius: the steering goes from one lock to the other there.
        /// </summary>
        public const double MinStraightShare = 0.5;

        /// <summary>
        /// One teardrop: <see cref="Veer"/> rad turned away from the next pass first, <see cref="Run"/> m
        /// straight on that way, the loop round by half a turn less the veer plus <see cref="Angle"/>,
        /// the straight back (<see cref="Straight(double, double, Shape)"/>), and <see cref="Angle"/>
        /// back onto the next pass. The plain teardrop has no veer and no run.
        /// </summary>
        public readonly record struct Shape(double Veer, double Run, double Angle)
        {
            /// <summary>The whole turning of the shape, rad: the veer and the loop are half a turn
            /// and the angle, and the angle back.</summary>
            public double TotalTurn => Math.PI + 2 * Angle;
        }

        /// <summary>The largest veer tried, rad: past it the run heads back along the pass.</summary>
        public static readonly double MaxVeer = GeometryMath.ToRadians(85);

        /// <summary>The longest run tried, as a share of the radius.</summary>
        public const double MaxRunShare = 3.0;

        /// <summary>The smallest and the largest angle back tried, rad.</summary>
        public static readonly double MinAngle = GeometryMath.ToRadians(60), MaxAngle = GeometryMath.ToRadians(170);

        /// <summary>The plain teardrop onto a pass <paramref name="lateral"/> m to the side, with the
        /// angle <see cref="Angle"/>; NaN in its angle when there is none.</summary>
        public static Shape Plain(double turningRadius, double lateral) =>
            new(0, 0, Angle(turningRadius, lateral));

        /// <summary>
        /// Whether <paramref name="shape"/> can be made onto a pass <paramref name="lateral"/> m to the
        /// side: within the ranges tried, and its straight back at least <see cref="MinStraightShare"/>
        /// of the radius. The plain teardrop's own angle is always one.
        /// </summary>
        public static bool IsValid(double turningRadius, double lateral, Shape shape)
        {
            if (turningRadius <= 0 || Math.Abs(lateral) >= 2 * turningRadius) return false;
            if (double.IsNaN(shape.Angle) || shape.Angle <= 0 || shape.Angle >= Math.PI) return false;
            bool fits = Straight(turningRadius, lateral, shape) >= MinStraightShare * turningRadius - 1e-9;
            if (shape.Veer == 0 && shape.Run == 0) return fits;
            return fits && shape.Veer > 0 && shape.Veer <= MaxVeer + 1e-9 && shape.Run >= 0
                && shape.Run <= MaxRunShare * turningRadius + 1e-9
                && shape.Angle >= MinAngle - 1e-9 && shape.Angle <= MaxAngle + 1e-9;
        }

        /// <summary>
        /// The shapes the planner seats first: the plain teardrop, then a veer of 30°, 55° or 80°, a run
        /// of half, one and a quarter or two radii and an angle back of 95°, 120° or 145°, those that
        /// can be made (<see cref="IsValid"/>), the ones that land nearest where they leave the pass
        /// first. On the tester's field the best of them leaves 13.5 m of the two passes; refined
        /// (<see cref="Neighbours"/>) 13.0 m; the best of two thousand 12.7 m.
        /// </summary>
        public static List<Shape> Shapes(double turningRadius, double lateral)
        {
            var shapes = new List<Shape>();
            var plain = Plain(turningRadius, lateral);
            if (!IsValid(turningRadius, lateral, plain)) return shapes;
            var others = new List<Shape>();
            foreach (double veer in new[] { 30.0, 55.0, 80.0 })
                foreach (double run in new[] { 0.5, 1.25, 2.0 })
                    foreach (double angle in new[] { 95.0, 120.0, 145.0 })
                    {
                        var shape = new Shape(GeometryMath.ToRadians(veer), run * turningRadius, GeometryMath.ToRadians(angle));
                        if (IsValid(turningRadius, lateral, shape)) others.Add(shape);
                    }
            others.Sort((a, b) => LandsBehind(turningRadius, lateral, a).CompareTo(LandsBehind(turningRadius, lateral, b)));
            shapes.Add(plain);
            shapes.AddRange(others);
            return shapes;
        }

        /// <summary>
        /// The shapes beside <paramref name="shape"/> that can be made, one setting moved by a step:
        /// the veer by 10°, the run by half a radius, the angle back by 12°, each times
        /// <paramref name="scale"/> (halved for each round of the planner's refining).
        /// </summary>
        public static List<Shape> Neighbours(double turningRadius, double lateral, Shape shape, double scale)
        {
            double veer = GeometryMath.ToRadians(10) * scale, run = 0.5 * turningRadius * scale, angle = GeometryMath.ToRadians(12) * scale;
            var all = new[]
            {
                shape with { Veer = shape.Veer + veer }, shape with { Veer = shape.Veer - veer },
                shape with { Run = shape.Run + run }, shape with { Run = shape.Run - run },
                shape with { Angle = shape.Angle + angle }, shape with { Angle = shape.Angle - angle },
            };
            var result = new List<Shape>();
            foreach (var s in all)
            {
                // A shape with a run and no veer is the plain one seated further back.
                var t = s.Veer <= 1e-9 ? s with { Veer = 0, Run = 0 } : s;
                if (t.Veer > 0 && t.Run < 0) continue;
                if (IsValid(turningRadius, lateral, t)) result.Add(t);
            }
            return result;
        }

        /// <summary>
        /// The angle past half a turn the loop turns (and the last arc turns back) for a pass
        /// <paramref name="lateral"/> m to the side, rad: the largest that leaves the straight
        /// between them <see cref="MinStraightShare"/> of the radius, as the larger the angle the
        /// nearer the end of the next pass the turn lands. NaN when there is no teardrop (the pass
        /// twice the radius away or further, or no radius).
        /// </summary>
        public static double Angle(double turningRadius, double lateral)
        {
            double d = Math.Abs(lateral);
            if (turningRadius <= 0 || d >= 2 * turningRadius) return double.NaN;
            double minStraight = MinStraightShare * turningRadius;
            // The straight shortens as the angle grows, to none at acos(-d / 2R).
            double lo = 1e-3, hi = Math.Acos(-d / (2 * turningRadius));
            for (int i = 0; i < 60; i++)
            {
                double mid = (lo + hi) / 2;
                if (Straight(turningRadius, d, mid) >= minStraight) lo = mid; else hi = mid;
            }
            return lo;
        }

        /// <summary>The straight between the loop and the arc onto the next pass, m, for the angle
        /// <paramref name="angle"/>: it must end where an arc of that angle lands on the pass.</summary>
        public static double Straight(double turningRadius, double lateral, double angle) =>
            (Math.Abs(lateral) + 2 * turningRadius * Math.Cos(angle)) / Math.Sin(angle);

        /// <summary>The straight back of <paramref name="shape"/>, m: from the loop to where an arc of
        /// its angle lands on the pass.</summary>
        public static double Straight(double turningRadius, double lateral, Shape shape) =>
            (Math.Abs(lateral) + 2 * turningRadius * Math.Cos(shape.Angle) + shape.Run * Math.Sin(shape.Veer))
            / Math.Sin(shape.Angle);

        /// <summary>How far behind the point where it leaves its pass the turn lands on the next
        /// one, m (along the passes).</summary>
        public static double LandsBehind(double turningRadius, double lateral) =>
            LandsBehind(turningRadius, lateral, Plain(turningRadius, lateral));

        /// <summary>How far behind the point where it leaves its pass <paramref name="shape"/> lands on
        /// the next one, m (along the passes; negative ahead of it). NaN for no angle.</summary>
        public static double LandsBehind(double turningRadius, double lateral, Shape shape)
        {
            if (double.IsNaN(shape.Angle)) return double.NaN;
            return 2 * turningRadius * Math.Sin(shape.Angle)
                + Straight(turningRadius, lateral, shape) * Math.Cos(shape.Angle)
                - shape.Run * Math.Cos(shape.Veer);
        }

        /// <summary>The whole turning of the shape, rad: the loop's half turn and the angle, and the
        /// angle back.</summary>
        public static double TotalTurn(double turningRadius, double lateral) =>
            Math.PI + 2 * Angle(turningRadius, lateral);

        /// <summary>
        /// The teardrop from <paramref name="start"/> onto the pass <paramref name="lateral"/> m to
        /// the right (<paramref name="nextPassRight"/>) or left: it ends on that pass heading back,
        /// <see cref="LandsBehind"/> behind the start. Empty when there is no teardrop for that pass.
        /// </summary>
        public static List<Vec3> Build(Vec3 start, double heading, bool nextPassRight,
            double turningRadius, double lateral) =>
            Build(start, heading, nextPassRight, turningRadius, lateral, Plain(turningRadius, lateral));

        /// <summary>
        /// <paramref name="shape"/> from <paramref name="start"/> onto the pass <paramref name="lateral"/> m
        /// to the right (<paramref name="nextPassRight"/>) or left: it ends on that pass heading back.
        /// Empty when the shape can't be made (<see cref="IsValid"/>).
        /// </summary>
        public static List<Vec3> Build(Vec3 start, double heading, bool nextPassRight,
            double turningRadius, double lateral, Shape shape)
        {
            if (!IsValid(turningRadius, lateral, shape)) return new List<Vec3>();
            double straight = Straight(turningRadius, lateral, shape);
            double step = turningRadius * 0.1;

            var points = new List<Vec3> { new Vec3(start.Easting, start.Northing, heading) };
            var pos = points[0];
            double theta = heading;
            AddArc(ref pos, ref theta, points, shape.Veer * turningRadius, !nextPassRight, turningRadius);
            AddStraight(ref pos, theta, points, shape.Run, step);
            AddArc(ref pos, ref theta, points, (Math.PI - shape.Veer + shape.Angle) * turningRadius, !nextPassRight, turningRadius);
            AddStraight(ref pos, theta, points, straight, step);
            AddArc(ref pos, ref theta, points, shape.Angle * turningRadius, nextPassRight, turningRadius);
            return points;
        }

        private static void AddStraight(ref Vec3 pos, double theta, List<Vec3> path, double length, double step)
        {
            if (length <= 1e-9) return;
            int segments = Math.Max(1, (int)Math.Ceiling(length / step));
            double dist = length / segments;
            double sinH = Math.Sin(theta), cosH = Math.Cos(theta);
            for (int i = 0; i < segments; i++)
            {
                pos.Easting += sinH * dist;
                pos.Northing += cosH * dist;
                pos.Heading = theta;
                path.Add(pos);
            }
        }

        // As SagittaTurnGeometry's: step to the arc's centre, turn, step back out to the rim.
        private static void AddArc(ref Vec3 pos, ref double theta, List<Vec3> path,
            double length, bool isTurningRight, double turningRadius)
        {
            if (length <= 1e-9) return;
            int segments = Math.Max(1, (int)Math.Ceiling(length / (turningRadius * 0.1)));
            double dist = length / segments;
            double turnParameter = (dist / turningRadius) * (isTurningRight ? 1.0 : -1.0);
            double radius = isTurningRight ? turningRadius : -turningRadius;
            double sinH = Math.Sin(theta), cosH = Math.Cos(theta);
            for (int i = 0; i < segments; i++)
            {
                pos.Easting += cosH * radius;
                pos.Northing -= sinH * radius;
                theta += turnParameter;
                theta %= TwoPi;
                if (theta < 0) theta += TwoPi;
                sinH = Math.Sin(theta);
                cosH = Math.Cos(theta);
                pos.Easting -= cosH * radius;
                pos.Northing += sinH * radius;
                pos.Heading = theta;
                path.Add(pos);
            }
        }
    }
}
