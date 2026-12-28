// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.SlideSimulator;

/// <summary>Where a point lies against a <see cref="GuidePath"/>.</summary>
/// <param name="Station">Metres along the path from its start to the nearest point.</param>
/// <param name="Lateral">Metres right of the path (+ right of its direction of travel).</param>
/// <param name="E">The nearest point on the path, east.</param>
/// <param name="N">... north.</param>
/// <param name="Heading">The path's direction there, radians, 0 north, clockwise.</param>
/// <param name="Curvature">1 / radius there, + a bend to the right, 0 straight.</param>
public readonly record struct PathPoint(double Station, double Lateral, double E, double N, double Heading, double Curvature);

/// <summary>
/// A path made of straights and arcs, in the field's plane (east, north metres; heading 0 north, clockwise). The path the
/// simulator's operator steers along, and the line a terrain can be laid along (<see cref="PathAlignedSlope"/>). Built
/// once, then only read: every method is pure and safe from any thread.
/// </summary>
public sealed class GuidePath
{
    private readonly List<Piece> _pieces = new();
    private double _e, _n, _heading, _length;

    private readonly record struct Piece(double E0, double N0, double Heading0, double Station0, double Length, double Curvature);

    private GuidePath(double e, double n, double heading)
    {
        _e = e; _n = n; _heading = heading;
    }

    /// <summary>A path starting at (e, n), heading <paramref name="headingDeg"/> degrees.</summary>
    public static GuidePath From(double e, double n, double headingDeg) => new(e, n, headingDeg * Math.PI / 180.0);

    public double Length => _length;
    public (double E, double N, double Heading) End => (_e, _n, _heading);

    /// <summary>A straight of <paramref name="length"/> metres.</summary>
    public GuidePath Straight(double length) => Add(length, 0);

    /// <summary>An arc of <paramref name="radius"/> metres turning <paramref name="turnDeg"/> degrees: + right, − left.</summary>
    public GuidePath Arc(double radius, double turnDeg)
    {
        if (radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        double turn = turnDeg * Math.PI / 180.0;
        return Add(radius * Math.Abs(turn), Math.Sign(turn) / radius);
    }

    private GuidePath Add(double length, double curvature)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        _pieces.Add(new Piece(_e, _n, _heading, _length, length, curvature));
        (_e, _n, _heading) = PointOn(_pieces[^1], length);
        _length += length;
        return this;
    }

    private static (double E, double N, double Heading) PointOn(in Piece p, double s)
    {
        if (p.Curvature == 0)
            return (p.E0 + Math.Sin(p.Heading0) * s, p.N0 + Math.Cos(p.Heading0) * s, p.Heading0);
        double r = 1 / p.Curvature;                 // signed: + to the right
        double h = p.Heading0 + s * p.Curvature;
        // the centre is r to the right of the start
        double ce = p.E0 + Math.Cos(p.Heading0) * r, cn = p.N0 - Math.Sin(p.Heading0) * r;
        return (ce - Math.Cos(h) * r, cn + Math.Sin(h) * r, h);
    }

    /// <summary>The point <paramref name="station"/> metres along the path (held to its ends).</summary>
    public PathPoint At(double station)
    {
        station = Math.Clamp(station, 0, _length);
        for (int i = 0; i < _pieces.Count; i++)
        {
            var p = _pieces[i];
            if (station <= p.Station0 + p.Length || i == _pieces.Count - 1)
            {
                var (e, n, h) = PointOn(p, station - p.Station0);
                return new PathPoint(station, 0, e, n, h, p.Curvature);
            }
        }
        return default;
    }

    /// <summary>The nearest point of the path to (e, n), and how far right of it (e, n) lies. Past either end the
    /// path runs on straight.</summary>
    public PathPoint Project(double e, double n)
    {
        PathPoint best = default;
        double bestD = double.MaxValue;
        for (int i = 0; i < _pieces.Count; i++)
        {
            var p = _pieces[i];
            double s = LocalStation(p, e, n);
            double lo = i == 0 ? double.NegativeInfinity : 0;
            double hi = i == _pieces.Count - 1 ? double.PositiveInfinity : p.Length;
            if (p.Curvature != 0) { lo = Math.Max(lo, 0); hi = Math.Min(hi, p.Length); }
            s = Math.Clamp(s, lo, hi);
            double pe, pn, ph;
            if (p.Curvature == 0 || (s >= 0 && s <= p.Length)) (pe, pn, ph) = PointOn(p, s);
            else (pe, pn, ph) = (p.E0 + Math.Sin(p.Heading0) * s, p.N0 + Math.Cos(p.Heading0) * s, p.Heading0);
            double de = e - pe, dn = n - pn;
            double d = de * de + dn * dn;
            if (d < bestD)
            {
                bestD = d;
                double lateral = de * Math.Cos(ph) - dn * Math.Sin(ph);
                bool onPiece = s >= 0 && s <= p.Length;
                best = new PathPoint(p.Station0 + s, lateral, pe, pn, ph, onPiece ? p.Curvature : 0);
            }
        }
        return best;
    }

    private static double LocalStation(in Piece p, double e, double n)
    {
        if (p.Curvature == 0)
            return (e - p.E0) * Math.Sin(p.Heading0) + (n - p.N0) * Math.Cos(p.Heading0);
        double r = 1 / p.Curvature;
        double ce = p.E0 + Math.Cos(p.Heading0) * r, cn = p.N0 - Math.Sin(p.Heading0) * r;
        // the heading of the arc where it is nearest (e, n): the point's angle from the centre
        // point = centre - r (cos h, -sin h)
        double h = Math.Atan2((n - cn) / r, -(e - ce) / r);
        double dh = h - p.Heading0;
        // the turn so far, wrapped to (-π, π] around the middle of the arc
        double mid = p.Length * p.Curvature / 2;
        dh = mid + Wrap(dh - mid);
        return dh / p.Curvature;
    }

    /// <summary>An angle wrapped to (−π, π].</summary>
    public static double Wrap(double a)
    {
        a %= 2 * Math.PI;
        if (a > Math.PI) a -= 2 * Math.PI;
        if (a <= -Math.PI) a += 2 * Math.PI;
        return a;
    }
}
