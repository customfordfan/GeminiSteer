// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.SlideSimulator;

/// <summary>
/// An ordinary field for the app's simulator (phase 7b of the plan for steering a passive implement; T, 8 Dec 2026:
/// "no major side hills, no major slip, just some average side hills and slip"). Its ground is a few long, low swells
/// (300 to 500 m long, the field's side hills: mostly 1 to 3° of slope, now and then 4 or 5), some shorter ones (60 to
/// 120 m) and small bumps (a few metres long, a centimetre or two high: the tractor rocks a little as it goes). Its soil
/// grips as ordinary soil and pulls a little to one side here and there (at most about 0.5 % of the weight, wandering over
/// 60 to 180 m).
///
/// <para>Random but fixed by <see cref="Seed"/>: the app's simulator takes the seed from where the field is on the earth
/// (<see cref="SeedAt"/>), so the same place has the same ground every time it is driven. Every value is an estimate for a
/// simulator, simulator-only. Read only, safe from any thread; nothing allocated per call.</para>
/// </summary>
public sealed class AverageField : ITerrain
{
    // (k east, k north, phase, amplitude): height = Σ a sin(ke e + kn n + phase)
    private readonly (double Ke, double Kn, double Phase, double Amp)[] _waves;
    private readonly SoilMap _soil;

    /// <summary>The steepest the ground's swells can add up to, degrees (all at their steepest, one way: a bound, rarely
    /// met; most of the field is under half of it).</summary>
    public double SteepestDeg { get; }

    public int Seed { get; }

    public AverageField(int seed)
    {
        Seed = seed;
        var rng = new Random(seed);
        // (wavelength from, to, metres; slope at its steepest, degrees)
        (double From, double To, double SlopeDeg)[] bands =
        {
            (300, 500, 1.6), (300, 500, 1.3), (300, 500, 1.0),   // the side hills
            (60, 120, 0.6), (60, 120, 0.4),                       // swells
            (4, 7, 0.35), (6, 11, 0.3), (9, 15, 0.25),           // bumps
        };
        _waves = new (double, double, double, double)[bands.Length];
        double steepest = 0;
        for (int i = 0; i < bands.Length; i++)
        {
            var b = bands[i];
            double wavelength = b.From + (b.To - b.From) * rng.NextDouble();
            double k = 2 * Math.PI / wavelength;
            double dir = rng.NextDouble() * 2 * Math.PI;
            double slope = Math.Tan(b.SlopeDeg * Math.PI / 180) * (0.75 + 0.5 * rng.NextDouble());
            _waves[i] = (k * Math.Sin(dir), k * Math.Cos(dir), rng.NextDouble() * 2 * Math.PI, slope / k);
            steepest += slope;
        }
        SteepestDeg = Math.Atan(steepest) * 180 / Math.PI;
        _soil = new SoilMap(grip: 1, wanderingBias: 0.008, seed: rng.Next());
    }

    /// <summary>A seed for the ground at a place on the earth: the same for every point within the same hundredth of a
    /// degree of latitude and of longitude (about a kilometre), so a field keeps its ground from one day to the next.</summary>
    public static int SeedAt(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude)) return 1;
        long la = (long)Math.Round(latitude * 100), lo = (long)Math.Round(longitude * 100);
        unchecked
        {
            ulong h = 1469598103934665603UL;
            foreach (long v in stackalloc long[] { la, lo })
            {
                for (int b = 0; b < 8; b++) { h ^= (byte)(v >> (8 * b)); h *= 1099511628211UL; }
            }
            return (int)(h & 0x7FFFFFFF);
        }
    }

    public double Height(double e, double n)
    {
        double z = 100;
        foreach (var w in _waves) z += w.Amp * Math.Sin(w.Ke * e + w.Kn * n + w.Phase);
        return z;
    }

    public Soil SoilAt(double e, double n) => _soil.At(e, n);
}
