// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Models.YouTurn
{
    /// <summary>
    /// How far a U-turn at the end of a pass could be moved back along that pass, towards the crop,
    /// with the implement still painting only where it should (fork only; U-turn tab › <i>U-turns near
    /// the crop</i>). With the sections off in the headland the crop is the area inside the headland
    /// line, and the implement may be over it only while it is straight on a pass (its working centre
    /// within <see cref="OnPassDistance"/> of its line, its heading within <see cref="OnPassHeading"/>):
    /// on the pass it leaves until it turns off it, and on the next pass once it is straight on it, and
    /// that for <c>straight</c> metres before it comes back onto the crop (Renato, 1 Dec 2026: "as long as it
    /// goes into the area to paint straight"). Anywhere else in the turn (the implement turning off
    /// its pass, in the turn, coming onto the next pass at an angle) its working width must be off
    /// the crop.
    ///
    /// The implement is followed along the turn as <see cref="ImplementSweptPath"/> has it (a front or
    /// rear implement turns with the tractor, a trailed one follows its pin), and the pivot is driven on
    /// along the next pass past the path's end (<see cref="TailFor"/>: longer behind a long trailed implement),
    /// so a trailed implement that is still at an angle where the path ends is followed until it is straight.
    /// Moving the whole turn back
    /// by a distance brings each of its points that much nearer the crop along the pass, so the room is
    /// measured along the pass: from each point of the implement's working width in the turn, how far
    /// back along the pass it is to the crop (a point over the crop: how far it is over, negative).
    ///
    /// Made for straight ends of passes (AB lines, a curve that is straight where it ends): the passes are
    /// taken as straight lines along the turn's first leg. On a curve that still bends at its end the
    /// implement is never "on the pass" past its first metres, and the room is negative: no turn is moved.
    ///
    /// Heading convention as the rest of the guidance code: <c>atan2(easting, northing)</c>, clockwise
    /// from north.
    /// </summary>
    public static class CropEdgeRoom
    {
        /// <summary>The implement's working centre this near its line on a pass, m, and its heading within
        /// <see cref="OnPassHeading"/> of the pass's, is straight on that pass.</summary>
        public const double OnPassDistance = 0.15;

        /// <summary>The heading within which the implement is straight on a pass, rad (3°: the ends of an 8 m
        /// boom 0.2 m apart along the pass, its width across it 1 cm less).</summary>
        public const double OnPassHeading = 3.0 * Math.PI / 180.0;

        /// <summary>How far along the pass the room is looked for, m: more counts as this.</summary>
        public const double Reach = 80.0;

        /// <summary>How far the pivot is driven on along the next pass past the path's end, m, at least.</summary>
        public const double TailLength = 40.0;

        /// <summary>
        /// Behind a trailed implement the pivot is driven on this many times its trailing lengths, when that is
        /// more than <see cref="TailLength"/>: its heading and its place come onto the pass as e^(−s/L), L the length
        /// from the pin to its wheels (and from the tank's for a TBT tool), so from 60° off to the 3° of
        /// <see cref="OnPassHeading"/> takes 3 L, and 2 m beside its line to 0.15 m 2.6 L. With 40 m an implement
        /// longer than about 13 m was never straight within it, and no turn of it was moved (Sourcery on fork #431).
        /// </summary>
        public const double TailPerTrailedMetre = 5.0;

        /// <summary>Over how many metres of that the pivot comes onto the next pass's line where the path
        /// ends beside it, m.</summary>
        public const double TailJoin = 4.0;

        /// <summary>The spacing of the points looked at along the implement's working width, m.</summary>
        public const double WidthStep = 0.5;

        /// <summary>
        /// The most the implement turns between two of the widths whose sweep is looked at, rad (2°: an end 30 m from
        /// the turning centre 5 mm outside the straight line between two of them). Where it turns more between two
        /// positions of the path, the sweep is looked at a step at a time on the arcs its ends draw
        /// (<see cref="SweepBetween"/>).
        /// </summary>
        public const double MaxSweepTurn = 2.0 * Math.PI / 180.0;

        /// <summary>What was measured. <see cref="Room"/> is the smaller of the two.</summary>
        /// <param name="TurnRoom">Room for the implement wherever it is not straight on a pass, m.</param>
        /// <param name="EnterRoom">Room for the implement straight on the next pass, less the straight asked, m.</param>
        /// <param name="Settled">The implement came straight onto the next pass at all (within the path and its tail).</param>
        public readonly record struct Result(double TurnRoom, double EnterRoom, bool Settled)
        {
            public double Room => Settled ? Math.Min(TurnRoom, EnterRoom) : double.NegativeInfinity;
        }

        /// <summary>
        /// Measure the room for the turn <paramref name="pivotPath"/> (the path the pivot drives, from its
        /// leg on the pass it leaves to its leg on the next pass).
        /// </summary>
        /// <param name="pivotPath">The turn as the pivot drives it; its first leg on the pass it leaves.</param>
        /// <param name="geometry">The implement.</param>
        /// <param name="crop">The crop: a ring (closed or not).</param>
        /// <param name="nextOffset">How far the next pass is to the side of this one, m.</param>
        /// <param name="straight">How far the implement is straight on the next pass before it is over the crop, m.</param>
        public static Result Measure(IReadOnlyList<Vec3> pivotPath, ToolGeometry geometry, IReadOnlyList<Vec2> crop,
            double nextOffset, double straight)
        {
            if (pivotPath == null || pivotPath.Count < 3 || crop == null || crop.Count < 3)
                return new Result(double.NegativeInfinity, double.NegativeInfinity, false);

            // The pass the turn leaves: a line through the path's first point, along its first leg.
            var origin = pivotPath[0];
            double h0 = LegHeading(pivotPath);
            double ue = Math.Sin(h0), un = Math.Cos(h0);   // along the pass, the way it is driven
            double re = un, rn = -ue;                       // to its right
            // The next pass: beside it on the side the path ends, driven the other way.
            var end = pivotPath[^1];
            double tail = TailFor(geometry);
            double side = (end.Easting - origin.Easting) * re + (end.Northing - origin.Northing) * rn >= 0 ? 1.0 : -1.0;
            double nextLateral = side * Math.Abs(nextOffset);
            double h1 = Normalize(h0 + Math.PI);

            // The pivot driven on along the next pass past the path's end, onto its line over the first
            // metres where the path ends a little beside it (a turn planned for a front implement's
            // centre: the tractor still comes onto the pass there).
            double endAlong = (end.Easting - origin.Easting) * ue + (end.Northing - origin.Northing) * un;
            double endOff = (end.Easting - origin.Easting) * re + (end.Northing - origin.Northing) * rn - nextLateral;
            var path = new List<Vec3>(pivotPath.Count + (int)(tail / WidthStep) + 1);
            path.AddRange(pivotPath);
            for (double s = WidthStep; s <= tail + 1e-9; s += WidthStep)
            {
                double along = endAlong - s;
                double lateral = nextLateral + endOff * Math.Max(0.0, 1.0 - s / TailJoin);
                path.Add(new Vec3(origin.Easting + ue * along + re * lateral, origin.Northing + un * along + rn * lateral, h1));
            }
            var swept = ImplementSweptPath.Compute(path, geometry);

            int n = path.Count;
            // Straight on the pass it leaves from the start, and on the next pass to the end.
            // The implement's own line on each pass: beside the pass by its offset, to the right of the way it is driven.
            int firstOff = 0;
            while (firstOff < n && OnPass(swept, firstOff, origin, re, rn, geometry.Offset, h0)) firstOff++;
            int settled = n;
            while (settled > firstOff && OnPass(swept, settled - 1, origin, re, rn, nextLateral - geometry.Offset, h1)) settled--;
            if (firstOff == 0 || settled >= n)
                return new Result(double.NegativeInfinity, double.NegativeInfinity, false);

            // The ground swept from the last position straight on the pass it leaves onwards, to the first
            // straight on the next pass.
            var edges = EdgesNear(crop, swept, firstOff - 1, settled);
            double turnRoom = double.PositiveInfinity;
            var quad = new Vec3[4];   // the four ends of two widths in a row, filled by SweepRoom
            for (int i = firstOff - 1; i < settled; i++)
            {
                if (i >= firstOff)
                    turnRoom = Math.Min(turnRoom, WidthRoom(swept.LeftEdge[i], swept.RightEdge[i], edges, crop, ue, un));
                turnRoom = Math.Min(turnRoom, SweepBetween(swept, i, edges, ue, un, quad));
            }
            double enterRoom = WidthRoom(swept.LeftEdge[settled], swept.RightEdge[settled], edges, crop, ue, un) - straight;
            return new Result(Math.Min(turnRoom, Reach), Math.Min(enterRoom, Reach), true);
        }

        /// <summary>How far the pivot is driven on along the next pass past the path's end for this implement, m.</summary>
        public static double TailFor(ToolGeometry geometry)
        {
            double trailed = geometry.Mount switch
            {
                ToolMount.Trailing => Math.Abs(geometry.TrailingHitchLength),
                ToolMount.TBT => Math.Abs(geometry.TankTrailingHitchLength) + Math.Abs(geometry.TrailingHitchLength),
                _ => 0.0,
            };
            return Math.Max(TailLength, TailPerTrailedMetre * trailed);
        }

        /// <summary>The heading of the path's first leg: from its first point to the first one 2 m on.</summary>
        private static double LegHeading(IReadOnlyList<Vec3> path)
        {
            var a = path[0];
            for (int i = 1; i < path.Count; i++)
            {
                double de = path[i].Easting - a.Easting, dn = path[i].Northing - a.Northing;
                if (de * de + dn * dn >= 4.0 || i == path.Count - 1) return Normalize(Math.Atan2(de, dn));
            }
            return a.Heading;
        }

        /// <summary>Is the implement straight on its line <paramref name="lateral"/> m to the right of the first
        /// pass's line, driven at <paramref name="heading"/>, at point <paramref name="i"/>? What it paints is
        /// where the implement is: a tractor still coming onto the pass behind a front implement, or a trailed
        /// implement still at an angle behind a tractor already on it, are what is looked at here.</summary>
        private static bool OnPass(ImplementSweptPathResult swept, int i,
            Vec3 origin, double re, double rn, double lateral, double heading)
        {
            var t = swept.ToolCenter[i];
            double off = (t.Easting - origin.Easting) * re + (t.Northing - origin.Northing) * rn - lateral;
            return Math.Abs(off) <= OnPassDistance && AngleBetween(t.Heading, heading) <= OnPassHeading;
        }

        /// <summary>
        /// The room for one position of the implement's working width: from each of its points, how far
        /// back along the pass (against <c>(ue, un)</c>) it is to the crop, or, for a point over the crop,
        /// minus how far it is over it (to the crop's edge the other way).
        /// The points are <see cref="WidthStep"/> apart, and a corner of the crop between two of them could pass
        /// unseen (Sourcery on fork #431): moved back along the pass, the width first meets the crop at one of
        /// its own ends (points looked at) or at a corner of the crop, so each corner is looked at too, from the
        /// corner forward along the pass to the width. And a width that crosses an edge of the crop with none
        /// of its points over it (a narrow tongue of crop between two of them) is over the crop.
        /// </summary>
        private static double WidthRoom(Vec3 left, Vec3 right, List<(Vec2 A, Vec2 B)> edges, IReadOnlyList<Vec2> crop,
            double ue, double un)
        {
            double we = right.Easting - left.Easting, wn = right.Northing - left.Northing;
            double width = Math.Sqrt(we * we + wn * wn);
            int steps = Math.Max(1, (int)Math.Ceiling(width / WidthStep));
            double room = double.PositiveInfinity;
            for (int k = 0; k <= steps; k++)
            {
                double t = (double)k / steps;
                double e = left.Easting + we * t, nn = left.Northing + wn * t;
                double r = GeometryMath.IsPointInPolygon(crop, e, nn)
                    ? -FirstCrossing(e, nn, ue, un, edges)
                    : FirstCrossing(e, nn, -ue, -un, edges);
                if (r < room) room = r;
            }
            if (room < 0) return room;
            foreach (var (a, b) in edges)
            {
                if (Crosses(left, right, a, b))
                    return -WidthStep; // over the crop; any figure under 0 keeps the turn off it
                double t = ToWidth(a, ue, un, left, we, wn);
                if (t < room) room = t;
                t = ToWidth(b, ue, un, left, we, wn);
                if (t < room) room = t;
            }
            return room;
        }

        /// <summary>
        /// The room for the ground the working width sweeps from one position to the next (Sourcery on fork #466):
        /// the positions are those of the path, which a drive at speed spaces further apart, so a corner of the
        /// crop could lie between two widths, neither of them over it, or a narrow tongue of crop between them.
        /// The width's two ends draw a line each from one position to the next: one that crosses an edge of the
        /// crop, or a corner of the crop inside the four ends, is over the crop; else how far each corner is from
        /// those two lines forward along the pass (the widths themselves: <see cref="WidthRoom"/>).
        /// </summary>
        private static double SweepRoom(Vec3 l0, Vec3 r0, Vec3 l1, Vec3 r1, List<(Vec2 A, Vec2 B)> edges,
            double ue, double un, Vec3[] quad)
        {
            double room = double.PositiveInfinity;
            quad[0] = l0; quad[1] = r0; quad[2] = r1; quad[3] = l1;
            double le = l1.Easting - l0.Easting, ln = l1.Northing - l0.Northing;
            double se = r1.Easting - r0.Easting, sn = r1.Northing - r0.Northing;
            foreach (var (a, b) in edges)
            {
                if (Crosses(l0, l1, a, b) || Crosses(r0, r1, a, b)
                    || GeometryMath.IsPointInPolygon(quad, a.Easting, a.Northing)
                    || GeometryMath.IsPointInPolygon(quad, b.Easting, b.Northing))
                    return -WidthStep; // over the crop between the two positions
                room = Math.Min(room, Math.Min(ToWidth(a, ue, un, l0, le, ln), ToWidth(a, ue, un, r0, se, sn)));
                room = Math.Min(room, Math.Min(ToWidth(b, ue, un, l0, le, ln), ToWidth(b, ue, un, r0, se, sn)));
            }
            return room;
        }

        /// <summary>
        /// The room for the ground the working width sweeps from position <paramref name="i"/> of the path to the next
        /// (<see cref="SweepRoom"/>). Its ends do not move on the straight lines between the two positions: where the
        /// implement turns, they move on arcs, and the ground between a line and its arc, on the outside of the turn,
        /// was not looked at (Sourcery on fork #514: an end 10 m from the turning centre, turned 45° between two
        /// points of the path, is 0.76 m outside the line half way). The implement is a rigid body, so one turning
        /// centre takes it from one position to the next; turned about it <see cref="MaxSweepTurn"/> at a time, every
        /// point of it draws its arc, and each step's sweep is looked at.
        /// </summary>
        internal static double SweepBetween(ImplementSweptPathResult swept, int i, List<(Vec2 A, Vec2 B)> edges,
            double ue, double un, Vec3[] quad)
        {
            Vec3 l0 = swept.LeftEdge[i], r0 = swept.RightEdge[i], l1 = swept.LeftEdge[i + 1], r1 = swept.RightEdge[i + 1];
            Vec3 c0 = swept.ToolCenter[i], c1 = swept.ToolCenter[i + 1];
            double turn = Math.IEEERemainder(c1.Heading - c0.Heading, 2.0 * Math.PI);   // + clockwise, as the heading
            int steps = (int)Math.Ceiling(Math.Abs(turn) / MaxSweepTurn);
            if (steps <= 1)
                return SweepRoom(l0, r0, l1, r1, edges, ue, un, quad);

            // The turning centre O: c1 = O + M (c0 - O), M the turn clockwise, so (I - M) O = c1 - M c0.
            double cs = Math.Cos(turn), sn = Math.Sin(turn);
            double be = c1.Easting - (c0.Easting * cs + c0.Northing * sn);
            double bn = c1.Northing - (-c0.Easting * sn + c0.Northing * cs);
            double det = 2.0 * (1.0 - cs);
            double oe = ((1.0 - cs) * be + sn * bn) / det, on = (-sn * be + (1.0 - cs) * bn) / det;

            double room = double.PositiveInfinity;
            Vec3 pl = l0, pr = r0;
            for (int k = 1; k <= steps; k++)
            {
                Vec3 nl = l1, nr = r1;
                if (k < steps)
                {
                    double a = turn * k / steps, ca = Math.Cos(a), sa = Math.Sin(a);
                    nl = TurnedAbout(l0, oe, on, ca, sa);
                    nr = TurnedAbout(r0, oe, on, ca, sa);
                }
                room = Math.Min(room, SweepRoom(pl, pr, nl, nr, edges, ue, un, quad));
                if (room < 0) return room;
                pl = nl;
                pr = nr;
            }
            return room;
        }

        /// <summary><paramref name="p"/> turned clockwise about (<paramref name="oe"/>, <paramref name="on"/>) by the
        /// angle whose cosine and sine are <paramref name="ca"/> and <paramref name="sa"/>.</summary>
        private static Vec3 TurnedAbout(Vec3 p, double oe, double on, double ca, double sa)
        {
            double de = p.Easting - oe, dn = p.Northing - on;
            return new Vec3(oe + de * ca + dn * sa, on - de * sa + dn * ca, p.Heading);
        }

        /// <summary>How far from the crop's corner <paramref name="c"/> forward along the pass (<paramref name="ue"/>,
        /// <paramref name="un"/>) the working width (from <paramref name="left"/> by (<paramref name="we"/>,
        /// <paramref name="wn"/>)) is; <see cref="Reach"/> when it is not that way or further.</summary>
        private static double ToWidth(Vec2 c, double ue, double un, Vec3 left, double we, double wn)
        {
            double denom = ue * wn - un * we;
            if (Math.Abs(denom) < 1e-12) return Reach;
            double qe = left.Easting - c.Easting, qn = left.Northing - c.Northing;
            double t = (qe * wn - qn * we) / denom;   // along the pass from the corner
            double u = (qe * un - qn * ue) / denom;   // along the width from its left end
            return t >= 0 && u >= 0 && u <= 1 && t < Reach ? t : Reach;
        }

        /// <summary>Does the working width from <paramref name="left"/> to <paramref name="right"/> cross the crop's
        /// edge from <paramref name="a"/> to <paramref name="b"/>?</summary>
        private static bool Crosses(Vec3 left, Vec3 right, Vec2 a, Vec2 b)
        {
            static double Side(double ae, double an, double be, double bn, double pe, double pn) =>
                (be - ae) * (pn - an) - (bn - an) * (pe - ae);
            double d1 = Side(a.Easting, a.Northing, b.Easting, b.Northing, left.Easting, left.Northing);
            double d2 = Side(a.Easting, a.Northing, b.Easting, b.Northing, right.Easting, right.Northing);
            double d3 = Side(left.Easting, left.Northing, right.Easting, right.Northing, a.Easting, a.Northing);
            double d4 = Side(left.Easting, left.Northing, right.Easting, right.Northing, b.Easting, b.Northing);
            return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
        }

        /// <summary>How far from (e, n) along (de, dn) the first crop edge is; <see cref="Reach"/> when none is nearer.</summary>
        private static double FirstCrossing(double e, double n, double de, double dn, List<(Vec2 A, Vec2 B)> edges)
        {
            double best = Reach;
            foreach (var (a, b) in edges)
            {
                double se = b.Easting - a.Easting, sn = b.Northing - a.Northing;
                double denom = de * sn - dn * se;
                if (Math.Abs(denom) < 1e-12) continue;
                double qe = a.Easting - e, qn = a.Northing - n;
                double t = (qe * sn - qn * se) / denom;
                double u = (qe * dn - qn * de) / denom;
                if (t >= 0 && u >= 0 && u <= 1 && t < best) best = t;
            }
            return best;
        }

        /// <summary>The crop's edges within <see cref="Reach"/> of the implement's working width in the turn.</summary>
        private static List<(Vec2 A, Vec2 B)> EdgesNear(IReadOnlyList<Vec2> crop, ImplementSweptPathResult swept, int from, int to)
        {
            double minE = double.PositiveInfinity, minN = double.PositiveInfinity;
            double maxE = double.NegativeInfinity, maxN = double.NegativeInfinity;
            for (int i = from; i <= to && i < swept.LeftEdge.Count; i++)
            {
                foreach (var p in new[] { swept.LeftEdge[i], swept.RightEdge[i] })
                {
                    minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
                    minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
                }
            }
            minE -= Reach; minN -= Reach; maxE += Reach; maxN += Reach;
            var edges = new List<(Vec2, Vec2)>();
            int count = crop.Count;
            for (int i = 0; i < count; i++)
            {
                var a = crop[i];
                var b = crop[(i + 1) % count];
                if (Math.Max(a.Easting, b.Easting) < minE || Math.Min(a.Easting, b.Easting) > maxE
                    || Math.Max(a.Northing, b.Northing) < minN || Math.Min(a.Northing, b.Northing) > maxN)
                    continue;
                edges.Add((a, b));
            }
            return edges;
        }

        private static double AngleBetween(double a, double b)
        {
            double d = Math.Abs(Normalize(a) - Normalize(b));
            return d > Math.PI ? 2.0 * Math.PI - d : d;
        }

        private static double Normalize(double a)
        {
            a %= 2.0 * Math.PI;
            return a < 0 ? a + 2.0 * Math.PI : a;
        }
    }
}
