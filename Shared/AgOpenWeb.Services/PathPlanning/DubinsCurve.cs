// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Services.PathPlanning;

/// <summary>
/// One Dubins path (fork only): its word and the three segment lengths in radii (a turn's angle,
/// a straight's length over the radius), from a start pose at a radius. Lengths in metres are
/// <see cref="Length"/>; a pose along it is <see cref="DubinsCurve.PoseAt"/>.
/// </summary>
public readonly record struct DubinsWord(DubinsPathType Type, double T, double P, double Q, double Radius)
{
    /// <summary>The path's length (m).</summary>
    public double Length => (T + P + Q) * Radius;
}

/// <summary>
/// The Dubins paths between two poses in closed form (fork only), for a search that asks for
/// many of them: the shortest forward-only way at a turning radius, in the app's compass headings
/// (radians clockwise from north, east = sin, north = cos). <see cref="DubinsPathService"/> builds
/// the points of a path for a turn; this one gives the lengths without a point, and a pose at any
/// distance along a path. The formulas are the usual ones (Shkel and Lumelsky 2001, as in
/// Andrew Walker's Dubins-Curves): in a frame where the start is at the origin and the goal on the
/// x axis, at a distance of d radii.
/// </summary>
public static class DubinsCurve
{
    private const double TwoPi = 2.0 * Math.PI;

    /// <summary>The six words, in the order <see cref="Words"/> fills them.</summary>
    public const int WordCount = 6;

    /// <summary>
    /// Every Dubins path from <paramref name="start"/> to <paramref name="goal"/> at
    /// <paramref name="radius"/> into <paramref name="into"/> (at least <see cref="WordCount"/>
    /// long), and how many there are. Unsorted.
    /// </summary>
    public static int Words(Vec3 start, Vec3 goal, double radius, Span<DubinsWord> into)
    {
        // The math frame: x east, y north, angles counter-clockwise from east.
        double th0 = Math.PI / 2 - start.Heading, th1 = Math.PI / 2 - goal.Heading;
        double dx = goal.Easting - start.Easting, dy = goal.Northing - start.Northing;
        double d = GeometryMath.Distance(start, goal) / radius;
        double theta = Mod2Pi(Math.Atan2(dy, dx));
        double alpha = Mod2Pi(th0 - theta), beta = Mod2Pi(th1 - theta);
        double sa = Math.Sin(alpha), sb = Math.Sin(beta), ca = Math.Cos(alpha), cb = Math.Cos(beta);
        double cab = Math.Cos(alpha - beta);
        int n = 0;

        // LSL
        {
            double pSq = 2 + d * d - 2 * cab + 2 * d * (sa - sb);
            if (pSq >= 0)
            {
                double tmp = Math.Atan2(cb - ca, d + sa - sb);
                into[n++] = new DubinsWord(DubinsPathType.LSL, Mod2Pi(tmp - alpha), Math.Sqrt(pSq), Mod2Pi(beta - tmp), radius);
            }
        }
        // RSR
        {
            double pSq = 2 + d * d - 2 * cab + 2 * d * (sb - sa);
            if (pSq >= 0)
            {
                double tmp = Math.Atan2(ca - cb, d - sa + sb);
                into[n++] = new DubinsWord(DubinsPathType.RSR, Mod2Pi(alpha - tmp), Math.Sqrt(pSq), Mod2Pi(tmp - beta), radius);
            }
        }
        // LSR
        {
            double pSq = -2 + d * d + 2 * cab + 2 * d * (sa + sb);
            if (pSq >= 0)
            {
                double p = Math.Sqrt(pSq);
                double tmp = Math.Atan2(-ca - cb, d + sa + sb) - Math.Atan2(-2.0, p);
                into[n++] = new DubinsWord(DubinsPathType.LSR, Mod2Pi(tmp - alpha), p, Mod2Pi(tmp - Mod2Pi(beta)), radius);
            }
        }
        // RSL
        {
            double pSq = -2 + d * d + 2 * cab - 2 * d * (sa + sb);
            if (pSq >= 0)
            {
                double p = Math.Sqrt(pSq);
                double tmp = Math.Atan2(ca + cb, d - sa - sb) - Math.Atan2(2.0, p);
                into[n++] = new DubinsWord(DubinsPathType.RSL, Mod2Pi(alpha - tmp), p, Mod2Pi(beta - tmp), radius);
            }
        }
        // RLR
        {
            double tmp = (6.0 - d * d + 2 * cab + 2 * d * (sa - sb)) / 8.0;
            if (Math.Abs(tmp) <= 1)
            {
                double phi = Math.Atan2(ca - cb, d - sa + sb);
                double p = Mod2Pi(TwoPi - Math.Acos(tmp));
                double t = Mod2Pi(alpha - phi + Mod2Pi(p / 2.0));
                into[n++] = new DubinsWord(DubinsPathType.RLR, t, p, Mod2Pi(alpha - beta - t + Mod2Pi(p)), radius);
            }
        }
        // LRL
        {
            double tmp = (6.0 - d * d + 2 * cab + 2 * d * (sb - sa)) / 8.0;
            if (Math.Abs(tmp) <= 1)
            {
                double phi = Math.Atan2(ca - cb, d + sa - sb);
                double p = Mod2Pi(TwoPi - Math.Acos(tmp));
                double t = Mod2Pi(-alpha - phi + p / 2.0);
                into[n++] = new DubinsWord(DubinsPathType.LRL, t, p, Mod2Pi(Mod2Pi(beta) - alpha - t + Mod2Pi(p)), radius);
            }
        }
        return n;
    }

    /// <summary>The length of the shortest Dubins path (m); +∞ when there is none (it always exists for
    /// a positive radius).</summary>
    public static double ShortestLength(Vec3 start, Vec3 goal, double radius)
    {
        Span<DubinsWord> words = stackalloc DubinsWord[WordCount];
        int n = Words(start, goal, radius, words);
        double best = double.PositiveInfinity;
        for (int i = 0; i < n; i++) best = Math.Min(best, words[i].Length);
        return best;
    }

    /// <summary>
    /// The pose <paramref name="s"/> metres along <paramref name="word"/> from <paramref name="start"/>
    /// (clamped to the path), heading in compass radians, 0 to 2π.
    /// </summary>
    public static Vec3 PoseAt(in DubinsWord word, Vec3 start, double s)
    {
        double r = word.Radius;
        double rem = Math.Clamp(s / r, 0.0, word.T + word.P + word.Q);
        // In radii, in the math frame.
        double x = 0, y = 0, th = Math.PI / 2 - start.Heading;
        Span<double> len = stackalloc double[3] { word.T, word.P, word.Q };
        for (int k = 0; k < 3 && rem > 0; k++)
        {
            double step = Math.Min(rem, len[k]);
            rem -= step;
            switch (Segment(word.Type, k))
            {
                case 'L':
                    x += Math.Sin(th + step) - Math.Sin(th);
                    y += -Math.Cos(th + step) + Math.Cos(th);
                    th += step;
                    break;
                case 'R':
                    x += -Math.Sin(th - step) + Math.Sin(th);
                    y += Math.Cos(th - step) - Math.Cos(th);
                    th -= step;
                    break;
                default:
                    x += Math.Cos(th) * step;
                    y += Math.Sin(th) * step;
                    break;
            }
        }
        double heading = Mod2Pi(Math.PI / 2 - th);
        return new Vec3(start.Easting + x * r, start.Northing + y * r, heading);
    }

    /// <summary>The curvature of segment <paramref name="k"/> (0, 1, 2) of a word, + to the right (1/m).</summary>
    public static double Curvature(in DubinsWord word, int k) => Segment(word.Type, k) switch
    {
        'L' => -1.0 / word.Radius,
        'R' => 1.0 / word.Radius,
        _ => 0.0,
    };

    private static char Segment(DubinsPathType type, int k) => type switch
    {
        DubinsPathType.LSL => "LSL"[k],
        DubinsPathType.RSR => "RSR"[k],
        DubinsPathType.LSR => "LSR"[k],
        DubinsPathType.RSL => "RSL"[k],
        DubinsPathType.RLR => "RLR"[k],
        _ => "LRL"[k],
    };

    private static double Mod2Pi(double a)
    {
        a %= TwoPi;
        return a < 0 ? a + TwoPi : a;
    }
}
