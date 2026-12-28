// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.SlideSimulator;

/// <summary>The soil at a point, as the tyres and openers feel it.</summary>
/// <param name="Grip">How hard the ground holds a tyre or an opener sideways: its cornering stiffness is multiplied by
/// this. 1 firm soil, 0.6 a sandy strip, never under 0.1.</param>
/// <param name="BiasEast">A side pull the soil itself gives, east, as a share of the body's weight (a hidden bias: the
/// physics a controller knows does not have it, the learning has to find it). 0.005 is 0.5 % of the weight.</param>
/// <param name="BiasNorth">... north.</param>
public readonly record struct Soil(double Grip, double BiasEast, double BiasNorth)
{
    public static readonly Soil Firm = new(1, 0, 0);
}

/// <summary>The ground: its height and its soil at any point of the field's plane (east, north metres). Read only,
/// safe from any thread.</summary>
public interface ITerrain
{
    /// <summary>Metres up.</summary>
    double Height(double e, double n);

    Soil SoilAt(double e, double n);
}

/// <summary>
/// Where the soil is not plain firm ground: a grip for the whole field, strips of loose ground, and a hidden side pull
/// that wanders across the field (a sum of a few long waves, from a seed). Shared by every terrain.
/// </summary>
public sealed class SoilMap
{
    /// <summary>A strip of other soil: every point within <paramref name="HalfWidth"/> of the line through
    /// (<paramref name="E"/>, <paramref name="N"/>) at <paramref name="HeadingDeg"/>.</summary>
    public readonly record struct Strip(double E, double N, double HeadingDeg, double HalfWidth, double Grip);

    private readonly double _grip;
    private readonly Strip[] _strips;
    private readonly double _biasE, _biasN;
    private readonly (double Ke, double Kn, double Phase, double AmpE, double AmpN)[] _waves;

    /// <param name="grip">The field's grip (1 firm).</param>
    /// <param name="biasEast">A steady side pull, east, share of the weight.</param>
    /// <param name="biasNorth">... north.</param>
    /// <param name="wanderingBias">The hidden pull's size, share of the weight (0 none).</param>
    /// <param name="seed">The waves' seed: one seed, one field.</param>
    public SoilMap(double grip = 1, double biasEast = 0, double biasNorth = 0, double wanderingBias = 0, int seed = 1,
        params Strip[] strips)
    {
        _grip = Math.Max(0.1, grip);
        _biasE = biasEast; _biasN = biasNorth;
        _strips = strips;
        var rng = new Random(seed);
        _waves = new (double, double, double, double, double)[wanderingBias > 0 ? 4 : 0];
        for (int i = 0; i < _waves.Length; i++)
        {
            double wavelength = 60 + 120 * rng.NextDouble();
            double dir = rng.NextDouble() * 2 * Math.PI;
            double k = 2 * Math.PI / wavelength;
            double a = wanderingBias / 2 * (0.5 + rng.NextDouble());
            double pull = rng.NextDouble() * 2 * Math.PI;
            _waves[i] = (k * Math.Sin(dir), k * Math.Cos(dir), rng.NextDouble() * 2 * Math.PI, a * Math.Sin(pull), a * Math.Cos(pull));
        }
    }

    public static readonly SoilMap Plain = new();

    public Soil At(double e, double n)
    {
        double grip = _grip;
        foreach (var s in _strips)
        {
            double h = s.HeadingDeg * Math.PI / 180;
            double across = (e - s.E) * Math.Cos(h) - (n - s.N) * Math.Sin(h);
            if (Math.Abs(across) <= s.HalfWidth) grip = Math.Max(0.1, s.Grip);
        }
        double be = _biasE, bn = _biasN;
        foreach (var w in _waves)
        {
            double c = Math.Sin(w.Ke * e + w.Kn * n + w.Phase);
            be += w.AmpE * c; bn += w.AmpN * c;
        }
        return new Soil(grip, be, bn);
    }
}

/// <summary>A plane: <paramref name="slopeDeg"/> falling towards <paramref name="downhillDeg"/> (0 north, clockwise).
/// 0° is flat ground.</summary>
public sealed class PlaneGround(double slopeDeg = 0, double downhillDeg = 90, SoilMap? soil = null) : ITerrain
{
    private readonly double _gE = -Math.Tan(slopeDeg * Math.PI / 180) * Math.Sin(downhillDeg * Math.PI / 180);
    private readonly double _gN = -Math.Tan(slopeDeg * Math.PI / 180) * Math.Cos(downhillDeg * Math.PI / 180);
    private readonly SoilMap _soil = soil ?? SoilMap.Plain;

    public static PlaneGround Flat(SoilMap? soil = null) => new(0, 90, soil);

    public double Height(double e, double n) => 100 + _gE * e + _gN * n;
    public Soil SoilAt(double e, double n) => _soil.At(e, n);
}

/// <summary>
/// Ground laid along a path, for the measured scenarios: at every station the ground falls across the path by the cross
/// slope there (+ falls to the right of the path's direction of travel) and along it by the grade (+ downhill the way the
/// path runs). So a terrace curve of 40 m radius with 8° of cross slope and 4 % downhill is exactly that all the way
/// round. The cross slope may change along the path (a table of stations and degrees, straight lines between): the
/// slope changing sides along a pass. Good within 30 m or so of the path.
/// </summary>
public sealed class PathAlignedSlope : ITerrain
{
    private readonly GuidePath _path;
    private readonly (double Station, double Deg)[] _cross;
    private readonly (double Station, double Share)[] _grade;
    private readonly SoilMap _soil;

    /// <param name="crossDeg">The cross slope, + falling to the right of the path, the same all along.</param>
    /// <param name="gradePercent">+ downhill along the path.</param>
    public PathAlignedSlope(GuidePath path, double crossDeg, double gradePercent = 0, SoilMap? soil = null)
        : this(path, new[] { (0.0, crossDeg) }, gradePercent, soil) { }

    /// <param name="gradeByStation">(station m, percent downhill along the path) pairs, in order of station: straight
    /// lines between, so the ground noses down over some metres.</param>
    public PathAlignedSlope(GuidePath path, double crossDeg, (double Station, double Percent)[] gradeByStation, SoilMap? soil = null)
        : this(path, new[] { (0.0, crossDeg) }, 0, soil)
    {
        if (gradeByStation.Length == 0) throw new ArgumentException("No grade", nameof(gradeByStation));
        _grade = gradeByStation.Select(g => (g.Station, g.Percent / 100)).ToArray();
    }

    /// <param name="crossByStation">(station m, cross slope °) pairs, in order of station.</param>
    public PathAlignedSlope(GuidePath path, (double Station, double Deg)[] crossByStation, double gradePercent = 0, SoilMap? soil = null)
    {
        if (crossByStation.Length == 0) throw new ArgumentException("No cross slope", nameof(crossByStation));
        _path = path;
        _cross = crossByStation;
        _grade = [(0, gradePercent / 100)];
        _soil = soil ?? SoilMap.Plain;
    }

    public double CrossDegAt(double station)
    {
        if (station <= _cross[0].Station) return _cross[0].Deg;
        for (int i = 1; i < _cross.Length; i++)
        {
            if (station <= _cross[i].Station)
            {
                var (s0, d0) = _cross[i - 1];
                var (s1, d1) = _cross[i];
                return d0 + (d1 - d0) * (station - s0) / (s1 - s0);
            }
        }
        return _cross[^1].Deg;
    }

    public double Height(double e, double n)
    {
        var p = _path.Project(e, n);
        return 100 - Math.Tan(CrossDegAt(p.Station) * Math.PI / 180) * p.Lateral - Fallen(p.Station);
    }

    // how far the path has fallen from its start
    private double Fallen(double station)
    {
        if (station <= _grade[0].Station) return _grade[0].Share * station;
        double down = _grade[0].Share * _grade[0].Station;
        for (int i = 1; i < _grade.Length; i++)
        {
            var (s0, g0) = _grade[i - 1];
            var (s1, g1) = _grade[i];
            double s = Math.Min(station, s1), g = g0 + (g1 - g0) * (s - s0) / (s1 - s0);
            down += (s - s0) * (g0 + g) / 2;
            if (station <= s1) return down;
        }
        return down + _grade[^1].Share * (station - _grade[^1].Station);
    }

    public Soil SoilAt(double e, double n) => _soil.At(e, n);
}

/// <summary>
/// A terraced field as in south-west Iowa's loess hills: a spur (a ridge running north, its nose at the south end) whose
/// sides fall away at <see cref="SlopeDeg"/>, its top rising northward at <see cref="GradePercent"/>, with broad-base
/// terraces along the contours: every <see cref="Spacing"/> metres out from the ridge line a ridge of earth
/// (<see cref="RidgeHeight"/> high) with its channel just uphill. Crops are planted on the contour, parallel to the
/// terraces, so the passes run straight down each side of the spur and round its nose in half circles
/// (<see cref="ContourPass"/>): the pass 40 m from the ridge line, half way between two terraces, is a 40 m curve on
/// the hill's own slope. A wide implement can straddle a
/// terrace ridge while the tractor is beside it, and the two roll differently. A gentle swell over the whole field, a
/// sandy strip across it and a hidden side pull (<see cref="SoilMap"/>) make it less tidy.
/// </summary>
public sealed class TerraceField : ITerrain
{
    public double SlopeDeg { get; }
    public double GradePercent { get; }
    public double Spacing { get; }
    public double RidgeHeight { get; }
    public double ChannelDepth { get; }
    /// <summary>The ridge line runs from (0, 0), the nose, to (0, <see cref="SpurLength"/>).</summary>
    public double SpurLength { get; }
    /// <summary>The first terrace's distance from the ridge line; the others every <see cref="Spacing"/> out.</summary>
    public double FirstTerrace { get; }

    /// <summary>How much the sides' slope rises and falls along the spur, degrees (0: the same all along), and over how
    /// many metres: a hillside steeper where a spur juts out and gentler in a cove between two.</summary>
    public double SlopeWaveDeg { get; }
    public double SlopeWaveLength { get; }

    private readonly double _tan;
    private readonly SoilMap _soil;

    public TerraceField(double slopeDeg = 8, double gradePercent = 1.5, double spacing = 36.6, double firstTerrace = 40 - 36.6 / 2,
        double ridgeHeight = 0.45, double channelDepth = 0.3, double spurLength = 400, SoilMap? soil = null,
        double slopeWaveDeg = 0, double slopeWaveLength = 160)
    {
        SlopeDeg = slopeDeg; GradePercent = gradePercent; Spacing = spacing; FirstTerrace = firstTerrace;
        RidgeHeight = ridgeHeight; ChannelDepth = channelDepth; SpurLength = spurLength;
        SlopeWaveDeg = slopeWaveDeg; SlopeWaveLength = slopeWaveLength;
        _tan = Math.Tan(slopeDeg * Math.PI / 180);
        _soil = soil ?? new SoilMap(1, 0, 0, 0.006, 51501,
            new SoilMap.Strip(0, 250, 90, 15, 0.6));
    }

    /// <summary>Distance from the ridge line (a segment): the side slopes' and the nose's radius.</summary>
    public double FromRidge(double e, double n)
    {
        double along = Math.Clamp(n, 0, SpurLength);
        double dn = n - along;
        return Math.Sqrt(e * e + dn * dn);
    }

    public double Height(double e, double n)
    {
        double rho = FromRidge(e, n);
        double tan = SlopeWaveDeg == 0 ? _tan
            : Math.Tan((SlopeDeg + SlopeWaveDeg * Math.Sin(2 * Math.PI * Math.Clamp(n, 0, SpurLength) / SlopeWaveLength)) * Math.PI / 180);
        double baseH = 300 - tan * rho + GradePercent / 100 * Math.Clamp(n, -50, SpurLength + 50)
            + 0.25 * Math.Sin(e / 70.0) * Math.Cos(n / 90.0);
        // the nearest terrace line and how far beyond it (+ downhill, away from the ridge line)
        double k = Math.Round((rho - FirstTerrace) / Spacing);
        if (k < 0) k = 0;
        double d = rho - (FirstTerrace + k * Spacing);
        double ridge = RidgeHeight * Math.Exp(-Sq((d - 1.0) / 2.5));
        double channel = -ChannelDepth * Math.Exp(-Sq((d + 3.5) / 2.0));
        return baseH + ridge + channel;
    }

    public Soil SoilAt(double e, double n) => _soil.At(e, n);

    /// <summary>A pass on the contour at <paramref name="fromRidge"/> metres from the ridge line: north to south down
    /// the west side, round the nose (a half circle of that radius) and north up the east side. The ground falls to
    /// its right all the way, the way the work goes round a terraced hill.</summary>
    public GuidePath ContourPass(double fromRidge) =>
        GuidePath.From(-fromRidge, SpurLength, 180).Straight(SpurLength).Arc(fromRidge, -180).Straight(SpurLength);

    private static double Sq(double x) => x * x;
}

/// <summary>The ground's slope as a body reads it, straight from a terrain's heights: the plane through the heights
/// <see cref="HalfSpan"/> metres either way east and north (about a tractor's track and the map's fit). For the
/// simulator's looks and its perfect map; never given to the planner as the truth in a gate.</summary>
public static class TerrainSlope
{
    public const double HalfSpan = 1.5;

    public static AgOpenWeb.Models.ImplementSteer.GroundGradient At(ITerrain t, double e, double n, double halfSpan = HalfSpan) =>
        new((t.Height(e + halfSpan, n) - t.Height(e - halfSpan, n)) / (2 * halfSpan),
            (t.Height(e, n + halfSpan) - t.Height(e, n - halfSpan)) / (2 * halfSpan));
}
