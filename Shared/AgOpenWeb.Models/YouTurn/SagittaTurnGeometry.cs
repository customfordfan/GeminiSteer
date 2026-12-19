// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.YouTurn
{
    /// <summary>
    /// Pure geometry for the U-turns onto a pass closer than twice the turn radius, which a
    /// single semicircle can't reach.
    ///
    /// <see cref="BuildOffsetArc"/> is Brian Tischler's "sagitta" U-turn (AOG dev-fork
    /// CYouTurn.GetOffsetSemicirclePoints / AddCoordinatesToPath), the default: a short
    /// counter-arc lead-in, then one offset arc that lands on the pass already heading back.
    /// The lead-in makes the path meet the crop row tangentially, eliminating the
    /// straight-leg→arc curvature step that makes Omega turns feel sharp.
    ///
    /// <see cref="BuildKeyhole"/> mirrors that lead-in at the end, centring the loop between
    /// the passes (#418). With 6 m passes at an 8 m radius the sagitta turn is 22.8 m deep and
    /// reaches 10 m past the start pass; the keyhole 19.6 m and 5 m either side.
    ///
    /// Heading convention matches the rest of the guidance code:
    /// <c>theta = atan2(easting, northing)</c> (clockwise from north).
    /// </summary>
    public static class SagittaTurnGeometry
    {
        private const double TwoPi = Math.PI * 2.0;

        /// <summary>
        /// Builds the sagitta offset arc starting at <paramref name="start"/>.
        /// </summary>
        /// <param name="start">Arc start point.</param>
        /// <param name="theta">Start heading in radians.</param>
        /// <param name="isTurningRight">True to curve right, false to curve left.</param>
        /// <param name="turningRadius">Turn radius in metres (must be &gt; 0).</param>
        /// <param name="offsetDistance">
        /// Pullback from a full 2R semicircle, in metres. The arc lands
        /// <c>2R - offsetDistance</c> sideways, so to land exactly on a row at
        /// lateral distance <c>L</c> pass <c>offsetDistance = 2R - L</c>. 0 gives a
        /// plain semicircle landing at 2R. Valid range [0, 2R].
        /// </param>
        /// <param name="angle">Main sweep angle in radians (Math.PI for a semicircle).</param>
        public static List<Vec3> BuildOffsetArc(Vec3 start, double theta, bool isTurningRight,
            double turningRadius, double offsetDistance, double angle)
        {
            var points = new List<Vec3> { start };
            if (turningRadius <= 0) return points;

            // Sagitta relation s = R(1 - cos θ)  ->  θ = acos(1 - s/R).
            // The 0.5 factor splits the sagitta across the lead-in counter-arc.
            double ratio = 1.0 - (offsetDistance * 0.5) / turningRadius;
            if (ratio > 1.0) ratio = 1.0;
            if (ratio < -1.0) ratio = -1.0;
            double firstArcAngle = Math.Acos(ratio);

            var pos = start;

            if (offsetDistance > 0)
            {
                // Counter-arc lead-in: curve the opposite way to align the entry tangent.
                AddArc(ref pos, ref theta, points, firstArcAngle * turningRadius, !isTurningRight, turningRadius);
            }

            // Main arc completes the turn; the extra firstArcAngle compensates for the lead-in.
            double remainingAngle = angle + firstArcAngle;
            AddArc(ref pos, ref theta, points, remainingAngle * turningRadius, isTurningRight, turningRadius);

            return points;
        }

        /// <summary>
        /// The keyhole turn from <paramref name="start"/> onto the pass <paramref name="lateral"/>
        /// metres to the side: it ends there, level with the start, heading back.
        /// </summary>
        /// <param name="start">Turn start, on the current pass.</param>
        /// <param name="theta">Start heading in radians.</param>
        /// <param name="isTurningRight">True to turn right, false to turn left.</param>
        /// <param name="turningRadius">Turn radius in metres (must be &gt; 0).</param>
        /// <param name="lateral">Distance to the target pass, in [0, 2R]. At 2R the
        /// counter-arcs vanish and the turn is a plain semicircle.</param>
        public static List<Vec3> BuildKeyhole(Vec3 start, double theta, bool isTurningRight,
            double turningRadius, double lateral)
        {
            var points = new List<Vec3> { start };
            if (turningRadius <= 0) return points;

            // Counter-arc centres sit R beyond each pass, level with the start; the main arc's
            // centre midway between the passes, 2R from both (the arcs touch). Each counter-arc
            // turns through the angle of the line between its centre and the main one.
            double l = Math.Clamp(lateral, 0, 2 * turningRadius);
            double across = l / 2 + turningRadius;
            double ahead = Math.Sqrt(Math.Max(0, 4 * turningRadius * turningRadius - across * across));
            double counter = Math.Atan2(ahead, across);

            var pos = start;
            if (counter > 0) AddArc(ref pos, ref theta, points, counter * turningRadius, !isTurningRight, turningRadius);
            AddArc(ref pos, ref theta, points, (Math.PI + 2 * counter) * turningRadius, isTurningRight, turningRadius);
            if (counter > 0) AddArc(ref pos, ref theta, points, counter * turningRadius, !isTurningRight, turningRadius);
            return points;
        }

        /// <summary>How far past the start a keyhole onto a pass <paramref name="lateral"/>
        /// metres away reaches: the main arc's centre plus its radius.</summary>
        public static double KeyholeDepth(double turningRadius, double lateral)
        {
            double across = Math.Clamp(lateral, 0, 2 * turningRadius) / 2 + turningRadius;
            return turningRadius + Math.Sqrt(Math.Max(0, 4 * turningRadius * turningRadius - across * across));
        }

        /// <summary>
        /// Builds an exact closed-form C1-continuous exit-counter-arc S-turn (fence-safe S-turn)
        /// from <paramref name="start"/> onto the parallel pass <paramref name="lateral"/> metres
        /// to the inward side, for <c>0 &lt; lateral &lt; 2 * turningRadius</c>.
        /// <para>
        /// Unlike <see cref="BuildOffsetArc"/> and <see cref="BuildKeyhole"/>, which swing outward
        /// past the start pass at entry (intruding into a side fence), this path sweeps immediately
        /// inward by <c>π + α</c> (where <c>cos α = lateral / (2R)</c>), then counter-steers on the
        /// open-field side by <c>α</c> to land exactly on the target pass at heading <c>θ + π</c>,
        /// with zero outward kick toward the side fence and headland depth equal to <c>R</c>.
        /// </para>
        /// </summary>
        public static List<Vec3> BuildFenceSafeSTurn(Vec3 start, double theta, bool isTurningRight,
            double turningRadius, double lateral)
        {
            if (turningRadius <= 0.0 || lateral <= 0.0 || lateral >= 2.0 * turningRadius - 1e-3)
                return new List<Vec3>();

            double s = isTurningRight ? 1.0 : -1.0;
            double fE = Math.Sin(theta);
            double fN = Math.Cos(theta);
            double rE = Math.Cos(theta);
            double rN = -Math.Sin(theta);
            double uE = s * rE;
            double uN = s * rN;

            double r = turningRadius;
            double alpha = Math.Acos(Math.Clamp(lateral / (2.0 * r), -1.0, 1.0));
            double step = Math.Max(0.15, Math.Min(0.5, r * 0.08));

            double c1E = start.Easting + r * uE;
            double c1N = start.Northing + r * uN;

            double twoRCosA = 2.0 * r * Math.Cos(alpha);
            double twoRSinA = 2.0 * r * Math.Sin(alpha);
            double c2E = start.Easting + (r + twoRCosA) * uE - twoRSinA * fE;
            double c2N = start.Northing + (r + twoRCosA) * uN - twoRSinA * fN;

            double arc1Angle = Math.PI + alpha;
            double arc2Angle = alpha;
            int n1 = Math.Max(2, (int)Math.Ceiling((r * arc1Angle) / step));
            int n2 = Math.Max(2, (int)Math.Ceiling((r * arc2Angle) / step));

            var points = new List<Vec3>(n1 + n2 + 1);

            for (int i = 0; i <= n1; i++)
            {
                double phi = (arc1Angle * i) / n1;
                double cosPhi = Math.Cos(phi);
                double sinPhi = Math.Sin(phi);
                double pE = c1E - r * cosPhi * uE + r * sinPhi * fE;
                double pN = c1N - r * cosPhi * uN + r * sinPhi * fN;
                double h = NormalizeHeading(theta + s * phi);
                points.Add(new Vec3(pE, pN, h));
            }

            // Skip psi == 0 because P2(0) == P1(pi + alpha)
            for (int j = 1; j <= n2; j++)
            {
                double psi = (arc2Angle * j) / n2;
                double ang = alpha - psi;
                double cosAng = Math.Cos(ang);
                double sinAng = Math.Sin(ang);
                double pE = c2E - r * cosAng * uE + r * sinAng * fE;
                double pN = c2N - r * cosAng * uN + r * sinAng * fN;
                double h = NormalizeHeading(theta + s * (arc1Angle - psi));
                points.Add(new Vec3(pE, pN, h));
            }

            return points;
        }

        private static double NormalizeHeading(double heading)
        {
            heading %= TwoPi;
            return heading < 0.0 ? heading + TwoPi : heading;
        }

        /// <summary>
        /// Appends points along a constant-radius arc of the given <paramref name="length"/>,
        /// advancing <paramref name="pos"/> and <paramref name="theta"/> by reference.
        /// </summary>
        private static void AddArc(ref Vec3 pos, ref double theta, List<Vec3> path,
            double length, bool isTurningRight, double turningRadius)
        {
            int segments = (int)Math.Ceiling(length / (turningRadius * 0.1));
            if (segments < 1) segments = 1;

            double dist = length / segments;
            double turnParameter = (dist / turningRadius) * (isTurningRight ? 1.0 : -1.0);
            double radius = isTurningRight ? turningRadius : -turningRadius;

            double sinH = Math.Sin(theta);
            double cosH = Math.Cos(theta);

            for (int i = 0; i < segments; i++)
            {
                // Step to the arc centre, rotate the heading, step back out to the rim.
                pos.Easting += cosH * radius;
                pos.Northing -= sinH * radius;

                theta += turnParameter;
                theta %= TwoPi;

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
