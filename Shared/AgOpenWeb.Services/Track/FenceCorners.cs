// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.YouTurn;
using Clipper2Lib;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// The corners of a hard fence a pass runs past with no room for the rig, in the middle of the
/// field: the ground outside the fence within the rig's reach of the pass's line
/// (<see cref="PassEnds.RigSides"/>, its longer side either way), on a stretch of the pass with the
/// field going on past it both ways. <see cref="GoAroundPasses"/> gives them to
/// <see cref="ObstacleDetour"/> as Go around obstacles of this pass, so the pass is bent round a
/// corner of the fence as round a tree. Fork only.
/// <para>
/// Before, such a corner was the end of the pass (<see cref="PassEnds.RigFits"/>): the U-turn was
/// made there and the rest of the pass was left to do. On a tester's field (Eucaliptal, 3 Dec
/// 2026, a 3 m trailed drill) pass 39L crosses a spike of the fence that comes 0.9 m over its line
/// for 14 m, with 150 m of the pass past it, and the turn was made at the spike. The tester asked
/// for the pass to go round it by itself.
/// </para>
/// <para>
/// A corner is ground outside the fence within the rig's reach of the line, every piece of it
/// within <see cref="RoomEachSide"/> of another along the pass taken together, no longer than
/// <see cref="MaxLength"/> along it, and with <see cref="RoomEachSide"/> of the pass on each side
/// clear of the fence's ground: where the pass leaves the field at its ends the ground outside
/// reaches the end of the line, so the end of a pass, and a corner near it, is never one. Whether
/// there is room to go round is <see cref="ObstacleDetour"/>'s: the bent line must stay inside
/// the field, half the implement off the fence. Pure geometry, no state.
/// </para>
/// </summary>
public static class FenceCorners
{
    /// <summary>The pass clear of the fence on each side of a corner, metres: a pass's landing length.</summary>
    public const double RoomEachSide = PassEnds.DriveOnLength;

    /// <summary>The longest stretch of a pass a corner may take, metres; a longer one is a fence along the pass.</summary>
    public const double MaxLength = 60.0;

    /// <summary>A piece of ground smaller than this is a rounding of the outlines, m².</summary>
    private const double MinArea = 0.01;

    /// <summary>Past the rig's reach, so a corner that just touches it is a piece, metres.</summary>
    private const double ReachSlack = 0.05;

    private const double Scale = 1000.0;

    /// <summary>
    /// The corners of <paramref name="fence"/> <paramref name="pass"/> runs past within
    /// <paramref name="reach"/> metres of its line, as rings; none for a soft fence or no reach. A pass
    /// of two points, or a straight one run across the field, is the straight line through its ends.
    /// </summary>
    public static List<List<Vec2>> Find(IReadOnlyList<Vec3> pass, BoundaryPolygon? fence, double reach)
    {
        var corners = new List<List<Vec2>>();
        if (pass.Count < 2 || fence is not { IsValid: true, IsHard: true } || !double.IsFinite(reach) || reach <= 0)
            return corners;
        double band = reach + ReachSlack;
        // A straight pass across the field is one line however it is given (the pipeline's two
        // points, the planner's point every 2 m), so every caller gets the same corners.
        var line = AcrossTheField(pass, fence) ? AcrossBox(pass[0], pass[^1], fence, band + RoomEachSide + 5) : Plain(pass);
        if (line == null || line.Count < 2) return corners;

        var path = new Path64(line.Count);
        foreach (var p in line) path.Add(P(p.Easting, p.Northing));
        var offset = new ClipperOffset();
        offset.AddPath(path, JoinType.Round, EndType.Butt);
        var strip = new Paths64();
        offset.Execute(band * Scale, strip);
        if (strip.Count == 0) return corners;
        var ring = new Path64(fence.Points.Count);
        foreach (var p in fence.Points) ring.Add(P(p.Easting, p.Northing));
        var outside = Clipper.Difference(strip, new Paths64 { ring }, FillRule.NonZero);
        if (outside.Count == 0) return corners;

        // Each piece's stretch along the line, in the order of the line.
        var stations = Stations(line);
        double length = stations[^1];
        var pieces = new List<(double From, double To, Path64 Piece)>();
        foreach (var piece in outside)
        {
            if (piece.Count < 3 || Math.Abs(Clipper.Area(piece)) < MinArea * Scale * Scale) continue;
            double from = double.MaxValue, to = double.MinValue;
            foreach (var q in piece)
            {
                double s = Station(line, stations, q.X / Scale, q.Y / Scale);
                from = Math.Min(from, s);
                to = Math.Max(to, s);
            }
            pieces.Add((from, to, piece));
        }
        pieces.Sort((a, b) => a.From.CompareTo(b.From));

        // Pieces nearer than RoomEachSide along the pass are one corner.
        int i = 0;
        while (i < pieces.Count)
        {
            int j = i;
            double from = pieces[i].From, to = pieces[i].To;
            while (j + 1 < pieces.Count && pieces[j + 1].From <= to + RoomEachSide) to = Math.Max(to, pieces[++j].To);
            if (from - RoomEachSide >= 0 && to + RoomEachSide <= length && to - from <= MaxLength)
                for (int k = i; k <= j; k++)
                {
                    var corner = new List<Vec2>(pieces[k].Piece.Count);
                    foreach (var q in pieces[k].Piece) corner.Add(new Vec2(q.X / Scale, q.Y / Scale));
                    corners.Add(corner);
                }
            i = j + 1;
        }
        return corners;
    }

    // Whether the pass is a straight line: two points, or more all within a millimetre of the line
    // from its first to its last, both outside the fence (run across the field).
    private static bool AcrossTheField(IReadOnlyList<Vec3> pass, BoundaryPolygon fence)
    {
        if (pass.Count == 2) return true;
        Vec3 a = pass[0], b = pass[^1];
        double de = b.Easting - a.Easting, dn = b.Northing - a.Northing, len = Math.Sqrt(de * de + dn * dn);
        if (len < 1e-6) return false;
        foreach (var p in pass)
            if (Math.Abs((p.Easting - a.Easting) * dn - (p.Northing - a.Northing) * de) / len > 1e-3) return false;
        return !fence.IsPointInside(a.Easting, a.Northing) && !fence.IsPointInside(b.Easting, b.Northing);
    }

    // The straight line through a and b, as far as it crosses the fence's box grown by `grow`; null
    // when it misses it.
    private static List<Vec2>? AcrossBox(Vec3 a, Vec3 b, BoundaryPolygon fence, double grow)
    {
        double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
        foreach (var p in fence.Points)
        {
            minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
            minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
        }
        minE -= grow; maxE += grow; minN -= grow; maxN += grow;
        double de = b.Easting - a.Easting, dn = b.Northing - a.Northing;
        double len = Math.Sqrt(de * de + dn * dn);
        if (len < 1e-9) return null;
        de /= len; dn /= len;
        double lo = double.NegativeInfinity, hi = double.PositiveInfinity;
        if (!Clip(a.Easting, de, minE, maxE, ref lo, ref hi) || !Clip(a.Northing, dn, minN, maxN, ref lo, ref hi)) return null;
        return new List<Vec2>
        {
            new(a.Easting + de * lo, a.Northing + dn * lo),
            new(a.Easting + de * hi, a.Northing + dn * hi),
        };
    }

    // Narrows [lo, hi] to where x0 + d t lies in [min, max]; false when nothing is left.
    private static bool Clip(double x0, double d, double min, double max, ref double lo, ref double hi)
    {
        if (Math.Abs(d) < 1e-12) return x0 >= min && x0 <= max;
        double t1 = (min - x0) / d, t2 = (max - x0) / d;
        if (t1 > t2) (t1, t2) = (t2, t1);
        lo = Math.Max(lo, t1);
        hi = Math.Min(hi, t2);
        return lo < hi;
    }

    private static List<Vec2> Plain(IReadOnlyList<Vec3> pass)
    {
        var line = new List<Vec2>(pass.Count);
        foreach (var p in pass)
            if (line.Count == 0 || Math.Abs(line[^1].Easting - p.Easting) + Math.Abs(line[^1].Northing - p.Northing) > 1e-6)
                line.Add(new Vec2(p.Easting, p.Northing));
        return line;
    }

    private static double[] Stations(List<Vec2> line)
    {
        var s = new double[line.Count];
        for (int k = 1; k < line.Count; k++)
            s[k] = s[k - 1] + Math.Sqrt(Sq(line[k].Easting - line[k - 1].Easting) + Sq(line[k].Northing - line[k - 1].Northing));
        return s;
    }

    // How far along the line its point nearest (e, n) is.
    private static double Station(List<Vec2> line, double[] stations, double e, double n)
    {
        double best = double.MaxValue, at = 0;
        for (int k = 1; k < line.Count; k++)
        {
            double ae = line[k - 1].Easting, an = line[k - 1].Northing;
            double de = line[k].Easting - ae, dn = line[k].Northing - an;
            double l2 = de * de + dn * dn;
            double t = l2 > 0 ? Math.Clamp(((e - ae) * de + (n - an) * dn) / l2, 0, 1) : 0;
            double d = Sq(ae + t * de - e) + Sq(an + t * dn - n);
            if (d < best) { best = d; at = stations[k - 1] + t * Math.Sqrt(l2); }
        }
        return at;
    }

    private static double Sq(double x) => x * x;

    private static Point64 P(double e, double n) => new((long)Math.Round(e * Scale), (long)Math.Round(n * Scale));
}
