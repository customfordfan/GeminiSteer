// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// A fence's outline as it was when copied: its corners, an inside test of its own built from them and whether every
/// corner is a number. <see cref="HardFenceGuard.OverEach(FenceOutline, Vec3, double, double, Span{double}, HardFenceGuard.OverScratch?)"/>
/// measures a point against these edges and tests it inside with this index, so one look measures one outline whatever
/// the host loop does to the fence meanwhile: the fence's own inside test reads the index of the points it has when it
/// is asked, and its list may be replaced, or replaced and put back, between two reads of it (Sourcery on fork #686:
/// a point tested inside one outline and measured against another's edges). Immutable once made; made in the GPS cycle
/// once for each outline the in-turn check sees (<see cref="FenceInTurnWatch"/>), and only for an outline whose copy
/// and index are small (<see cref="MostCorners"/>, <see cref="MostStripEntries"/>): a bigger one is not copied, and the
/// fence's own index (its grid, its strips) is never built for it. Fork only.
/// </summary>
public sealed class FenceOutline
{
    /// <summary>The most corners copied: a fence of more is not measured in a turn (AutoSteer off, as for a fence that
    /// can't be read). A boundary driven round at 10 Hz is a few thousand corners; this is one with a corner every
    /// 10 cm round 6.5 km. It is the most <see cref="HardFenceGuard.OverScratch"/> holds.</summary>
    public const int MostCorners = HardFenceGuard.MostScratchEdges;

    /// <summary>The most entries the inside test's strips take (<see cref="PolygonSlabIndex"/> puts each edge in every
    /// <see cref="StripWidthM"/> strip of easting its span touches): an outline that would take more, its edges long and
    /// zigzagging across a wide span, or one corner kilometres away, is not copied. A field's boundary takes about one
    /// entry an edge.</summary>
    public const long MostStripEntries = 16L * MostCorners;

    /// <summary>The width of <see cref="PolygonSlabIndex"/>'s strips (its own <c>SlabWidth</c>), for
    /// <see cref="MostStripEntries"/>.</summary>
    internal const double StripWidthM = 5.0;

    private readonly BoundaryPoint[] _corners;
    private readonly PolygonSlabIndex? _slabs;
    // How many edges each of the inside test's strips holds, and the box its strips cover (PolygonSlabIndex's own):
    // what one inside test walks (InsideEdges). Null with no inside test.
    private readonly int[]? _stripEdges;
    private readonly double _minE, _maxE, _minN, _maxN;

    private FenceOutline(List<BoundaryPoint> source, BoundaryPoint[] corners, ulong hash, bool finite, PolygonSlabIndex? slabs)
    {
        Source = source;
        _corners = corners;
        Hash = hash;
        Finite = finite;
        _slabs = slabs;
        if (slabs is not null) _stripEdges = StripEdges(corners, out _minE, out _maxE, out _minN, out _maxN);
    }

    /// <summary>The list copied: <see cref="IsOutlineOf"/> asks whether it still holds these corners.</summary>
    internal List<BoundaryPoint> Source { get; }

    /// <summary>The corners as copied, each a point of its own: never changed.</summary>
    internal BoundaryPoint[] Corners => _corners;

    /// <summary>How many corners.</summary>
    public int Count => _corners.Length;

    /// <summary>Every corner a number: an outline that is not can't be measured (no inside test is built for it).</summary>
    public bool Finite { get; }

    /// <summary><see cref="HashOf"/> the corners as copied.</summary>
    internal ulong Hash { get; }

    /// <summary>Whether the place is inside this outline (the crossing rule the fence's own inside test uses, on these
    /// corners); never with fewer than 3 corners or a corner that is no number.</summary>
    public bool IsInside(double easting, double northing) => _slabs?.Contains(easting, northing) ?? false;

    /// <summary>How many edges <see cref="IsInside"/> walks for that place: every edge of the strip of easting it falls
    /// in, none outside the outline's box or with no inside test. The edges of one strip are not bounded by anything but
    /// the corners (a fence that runs back and forth within 5 m of easting puts them all in one), so a look that tests
    /// thousands of points counts this against the most edges it walks (<see cref="HardFenceGuard.MostEdgesPerLook"/>;
    /// Sourcery on fork #686). The strips and the box are <see cref="PolygonSlabIndex"/>'s, worked out as it works them
    /// out.</summary>
    internal int InsideEdges(double easting, double northing)
    {
        var strips = _stripEdges;
        if (strips is null || !(easting >= _minE && easting <= _maxE && northing >= _minN && northing <= _maxN)) return 0;
        return strips[Strip(easting, _minE, strips.Length)];
    }

    /// <summary>
    /// A copy of <paramref name="source"/>'s corners now, each read once, or null when it has more than
    /// <paramref name="mostCorners"/> corners or its inside test would take more than
    /// <paramref name="mostStripEntries"/> entries: nothing is built for it then.
    /// </summary>
    public static FenceOutline? Copy(List<BoundaryPoint> source, int mostCorners = MostCorners,
        long mostStripEntries = MostStripEntries)
    {
        int count = source.Count;
        if (count > mostCorners) return null;
        var corners = new BoundaryPoint[count];
        bool finite = true;
        for (int i = 0; i < count; i++)
        {
            var corner = source[i];
            double e = corner.Easting, n = corner.Northing;
            corners[i] = new BoundaryPoint(e, n, corner.Heading);
            if (!double.IsFinite(e) || !double.IsFinite(n)) finite = false;
        }
        if (finite && StripEntries(corners, mostStripEntries) > mostStripEntries) return null;
        var slabs = finite ? PolygonSlabIndex.Build(corners) : null;
        return new FenceOutline(source, corners, HashOf(corners), finite, slabs);
    }

    /// <summary>Whether <paramref name="source"/> is still the list copied, with as many corners, each at the same
    /// place to the bit (<see cref="HashOf"/>): a list changed in place since is another outline.</summary>
    internal bool IsOutlineOf(List<BoundaryPoint> source)
        => ReferenceEquals(Source, source) && source.Count == Count && HashOf(source) == Hash;

    /// <summary>Whether this outline has as many corners as <paramref name="other"/>, each within
    /// <paramref name="tolerance"/> (metres) of the same corner there, as the crow flies.</summary>
    internal bool IsWithin(FenceOutline other, double tolerance)
    {
        var mine = _corners;
        var theirs = other._corners;
        if (mine.Length != theirs.Length) return false;
        for (int i = 0; i < mine.Length; i++)
        {
            double dE = mine[i].Easting - theirs[i].Easting, dN = mine[i].Northing - theirs[i].Northing;
            if (!(dE * dE + dN * dN <= tolerance * tolerance)) return false;
        }
        return true;
    }

    /// <summary>Every corner's exact place (its bits, not rounded) and how many there are, mixed (splitmix64's
    /// finaliser).</summary>
    internal static ulong HashOf(IReadOnlyList<BoundaryPoint> corners)
    {
        ulong h = Mix(0x9E3779B97F4A7C15UL ^ (ulong)corners.Count);
        for (int i = 0; i < corners.Count; i++)
        {
            h = Mix(h ^ (ulong)BitConverter.DoubleToInt64Bits(corners[i].Easting));
            h = Mix(h ^ (ulong)BitConverter.DoubleToInt64Bits(corners[i].Northing));
        }
        return h;
    }

    // The entries PolygonSlabIndex.Build would make for these corners (all numbers), counted without making them, and
    // stopped once past the most.
    private static long StripEntries(BoundaryPoint[] corners, long most)
    {
        if (corners.Length < 3) return 0;
        double minE = double.MaxValue, maxE = double.MinValue;
        foreach (var c in corners)
        {
            minE = Math.Min(minE, c.Easting);
            maxE = Math.Max(maxE, c.Easting);
        }
        double strips = Math.Floor((maxE - minE) / StripWidthM) + 1;
        if (!(strips <= most)) return most + 1;
        long entries = 0;
        for (int i = 0, j = corners.Length - 1; i < corners.Length; j = i++)
        {
            double lo = Math.Min(corners[i].Easting, corners[j].Easting);
            double hi = Math.Max(corners[i].Easting, corners[j].Easting);
            entries += (long)(Math.Floor((hi - minE) / StripWidthM) - Math.Floor((lo - minE) / StripWidthM)) + 1;
            if (entries > most) return entries;
        }
        return entries;
    }

    // How many edges each strip holds, as PolygonSlabIndex.Build puts them in: an edge in every strip from the one its
    // westmost end is in to the one its eastmost end is in. Only for corners that are all numbers and whose strips
    // StripEntries has counted under the most, so the strips are fewer than that.
    private static int[] StripEdges(BoundaryPoint[] corners, out double minE, out double maxE, out double minN, out double maxN)
    {
        minE = double.MaxValue; maxE = double.MinValue; minN = double.MaxValue; maxN = double.MinValue;
        foreach (var c in corners)
        {
            minE = Math.Min(minE, c.Easting); maxE = Math.Max(maxE, c.Easting);
            minN = Math.Min(minN, c.Northing); maxN = Math.Max(maxN, c.Northing);
        }
        var strips = new int[(int)((maxE - minE) / StripWidthM) + 1];
        for (int i = 0, j = corners.Length - 1; i < corners.Length; j = i++)
        {
            int s0 = Strip(Math.Min(corners[i].Easting, corners[j].Easting), minE, strips.Length);
            int s1 = Strip(Math.Max(corners[i].Easting, corners[j].Easting), minE, strips.Length);
            for (int k = s0; k <= s1; k++) strips[k]++;
        }
        return strips;
    }

    // PolygonSlabIndex's strip of an easting.
    private static int Strip(double easting, double minE, int strips)
        => Math.Clamp((int)((easting - minE) / StripWidthM), 0, strips - 1);

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
