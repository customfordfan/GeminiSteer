// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;

using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Services.PathPlanning;

/// <summary>
/// An obstacle for <see cref="FreeSpaceGrid.Build"/> (fork only): its outline, how far the tractor's
/// pivot keeps from it (its turn line's distance, or a Go around obstacle's room), and whether the
/// implement keeps its distance from it too (hard for the implement loaded).
/// </summary>
public sealed record GridObstacle(IReadOnlyList<Vec2> Outline, double PivotRoom, bool HardForImplement);

/// <summary>
/// The ground a way through the headland may use, on a square grid over a box of the field (fork
/// only, <see cref="HybridAStar"/>): where the tractor's pivot may be (inside the fence, outside
/// the crop still to do and every obstacle's room), where the crop still to do is (the implement and
/// the wheels keep off it), where the crop is already worked (the coverage map painted it: the way may
/// cross it, at a cost), how far each cell is from the fence (from the nearest cell outside it), and
/// how far from the nearest hard obstacle (for the implement, measured up to the room asked for).
/// Built once per search, on the search's own thread, and read only after: immutable once made.
/// <para>A distance is from the cell's centre to the nearest blocked cell's centre, less half a
/// cell, so it is within a cell of the true distance to the outline; the way found is checked
/// again on the real outlines before it is offered.</para>
/// </summary>
public sealed class FreeSpaceGrid
{
    public double OriginE { get; }
    public double OriginN { get; }
    public double Cell { get; }
    public int Cols { get; }
    public int Rows { get; }

    /// <summary>How many cells of the crop are worked already (for the log).</summary>
    public int WorkedCells { get; }

    private readonly bool[] _pivotFree;
    private readonly bool[] _inCrop;
    private readonly bool[] _worked;
    private readonly float[] _fenceClear;
    private readonly float[] _hardClear;

    private FreeSpaceGrid(double originE, double originN, double cell, int cols, int rows,
        bool[] pivotFree, bool[] inCrop, bool[] worked, int workedCells, float[] fenceClear, float[] hardClear)
    {
        OriginE = originE; OriginN = originN; Cell = cell; Cols = cols; Rows = rows;
        _pivotFree = pivotFree; _inCrop = inCrop; _worked = worked; WorkedCells = workedCells;
        _fenceClear = fenceClear; _hardClear = hardClear;
    }

    /// <summary>
    /// Build the grid over the box (<paramref name="minE"/>, <paramref name="minN"/>) to
    /// (<paramref name="maxE"/>, <paramref name="maxN"/>).
    /// </summary>
    /// <param name="fence">The field's outer boundary: outside it nothing may be.</param>
    /// <param name="crop">The cultivated area (inside the headland line): the pivot keeps out of it. Null: none.</param>
    /// <param name="obstacles">The obstacles the way keeps out of (not those driven through).</param>
    /// <param name="hardRoom">How far from a hard obstacle <see cref="HardClear"/> is measured; further is +∞.</param>
    /// <param name="cropRoom">How far the pivot keeps from the crop still to do (m): the way is checked
    /// again on the real headland line and the map, and a cell's centre outside it can have a corner inside.</param>
    /// <param name="covered">The coverage map (fork only, phase 2 of the way through the headland): a cell
    /// of the crop with <see cref="WorkedGround.OnTheGrid"/> of its points painted is worked, free ground
    /// for the pivot and the implement; the rest of the crop is still to do. Called on the thread that
    /// builds the grid. Null: the whole crop is still to do (phase 1).</param>
    /// <param name="ct">A search no longer wanted, or out of its time: looked at between the stages of the build,
    /// which on a big field take a while (Sourcery on fork #412), and every 64 rows or columns inside the fills and
    /// the distances, each of which goes over the whole grid (Sourcery on fork #486); cancelled, it throws
    /// <see cref="OperationCanceledException"/>.</param>
    public static FreeSpaceGrid Build(double minE, double minN, double maxE, double maxN, double cell,
        IReadOnlyList<Vec2> fence, IReadOnlyList<Vec2>? crop, IEnumerable<GridObstacle> obstacles, double hardRoom,
        double cropRoom = 0, Func<double, double, bool>? covered = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int cols = Math.Max(1, (int)Math.Ceiling((maxE - minE) / cell));
        int rows = Math.Max(1, (int)Math.Ceiling((maxN - minN) / cell));
        int count = cols * rows;

        var inside = new bool[count];
        Fill(fence, minE, minN, cell, cols, rows, inside, ct);

        var pivotFree = (bool[])inside.Clone();
        var inCrop = new bool[count];
        var worked = new bool[count];
        int workedCells = 0;
        if (crop is { Count: >= 3 })
        {
            Fill(crop, minE, minN, cell, cols, rows, inCrop, ct);
            // The crop already worked leaves the crop still to do: the pivot keeps its room only from
            // what is left, and the implement and the wheels may be over what is done.
            ct.ThrowIfCancellationRequested();
            if (covered != null)
                for (int r = 0; r < rows; r++)
                {
                    if ((r & 63) == 0) ct.ThrowIfCancellationRequested();
                    double n = minN + (r + 0.5) * cell;
                    for (int c = 0; c < cols; c++)
                    {
                        int i = r * cols + c;
                        if (!inCrop[i] || !inside[i]) continue;
                        if (WorkedGround.Painted(covered, minE + (c + 0.5) * cell, n, cell) < WorkedGround.OnTheGrid) continue;
                        worked[i] = true;
                        inCrop[i] = false;
                        workedCells++;
                    }
                }
            if (cropRoom > 0)
            {
                ct.ThrowIfCancellationRequested();
                var fromCrop = Distances(inCrop, cols, rows, cell, ct);
                for (int i = 0; i < count; i++) if (fromCrop[i] < cropRoom) pivotFree[i] = false;
            }
            else
                for (int i = 0; i < count; i++) if (inCrop[i]) pivotFree[i] = false;
        }

        // From the fence: the cells outside it are the source.
        var outside = new bool[count];
        for (int i = 0; i < count; i++) outside[i] = !inside[i];
        ct.ThrowIfCancellationRequested();
        var fenceClear = Distances(outside, cols, rows, cell, ct);

        var hardClear = new float[count];
        Array.Fill(hardClear, float.PositiveInfinity);
        foreach (var o in obstacles)
        {
            ct.ThrowIfCancellationRequested();
            if (o.Outline.Count < 3) continue;
            // Only the box round the obstacle grown by the most either distance asks: further out
            // nothing is blocked and the implement is clear.
            double reach = Math.Max(Math.Max(0.0, o.PivotRoom), o.HardForImplement ? hardRoom : 0.0) + 2 * cell;
            var (oMinE, oMinN, oMaxE, oMaxN) = Box(o.Outline);
            int c0 = Math.Max(0, (int)Math.Floor((oMinE - reach - minE) / cell));
            int c1 = Math.Min(cols - 1, (int)Math.Ceiling((oMaxE + reach - minE) / cell));
            int r0 = Math.Max(0, (int)Math.Floor((oMinN - reach - minN) / cell));
            int r1 = Math.Min(rows - 1, (int)Math.Ceiling((oMaxN + reach - minN) / cell));
            if (c0 > c1 || r0 > r1) continue;
            int sc = c1 - c0 + 1, sr = r1 - r0 + 1;
            var inObstacle = new bool[sc * sr];
            Fill(o.Outline, minE + c0 * cell, minN + r0 * cell, cell, sc, sr, inObstacle, ct);
            var d = Distances(inObstacle, sc, sr, cell, ct);
            for (int r = 0; r < sr; r++)
                for (int c = 0; c < sc; c++)
                {
                    int g = (r0 + r) * cols + (c0 + c);
                    float dist = d[r * sc + c];
                    if (inObstacle[r * sc + c] || dist < o.PivotRoom) pivotFree[g] = false;
                    if (o.HardForImplement && dist < hardClear[g]) hardClear[g] = dist;
                }
        }
        return new FreeSpaceGrid(minE, minN, cell, cols, rows, pivotFree, inCrop, worked, workedCells, fenceClear, hardClear);
    }

    private static (double, double, double, double) Box(IReadOnlyList<Vec2> pts)
    {
        double minE = double.MaxValue, minN = double.MaxValue, maxE = double.MinValue, maxN = double.MinValue;
        foreach (var p in pts)
        {
            minE = Math.Min(minE, p.Easting); maxE = Math.Max(maxE, p.Easting);
            minN = Math.Min(minN, p.Northing); maxN = Math.Max(maxN, p.Northing);
        }
        return (minE, minN, maxE, maxN);
    }

    /// <summary>The cell of (e, n), or -1 outside the box.</summary>
    public int IndexOf(double e, double n)
    {
        int c = (int)Math.Floor((e - OriginE) / Cell);
        int r = (int)Math.Floor((n - OriginN) / Cell);
        if (c < 0 || r < 0 || c >= Cols || r >= Rows) return -1;
        return r * Cols + c;
    }

    /// <summary>True when the pivot may be at (e, n); false outside the box.</summary>
    public bool PivotFree(double e, double n)
    {
        int i = IndexOf(e, n);
        return i >= 0 && _pivotFree[i];
    }

    /// <summary>How far (e, n) is inside the fence (m); 0 outside it or the box.</summary>
    public double FenceClear(double e, double n)
    {
        int i = IndexOf(e, n);
        return i < 0 ? 0.0 : _fenceClear[i];
    }

    /// <summary>True when (e, n) is in the crop still to do (inside the headland line, not worked).</summary>
    public bool InCrop(double e, double n)
    {
        int i = IndexOf(e, n);
        return i >= 0 && _inCrop[i];
    }

    /// <summary>
    /// True when (e, n) may be on the crop still to do: the centre of one of the four cells round it is.
    /// A cell is crop when its centre is, so a point in a cell whose centre is outside can itself be in
    /// the crop, up to half the cell's diagonal; where the crop's edge is straight across the four
    /// centres round (e, n), one of them is on the crop's side when (e, n) is. The implement and the rear
    /// wheels are kept off the crop by this: by <see cref="InCrop"/> the way checked again on the real
    /// headland line could have the implement over it (Sourcery on fork #412).
    /// </summary>
    public bool NearCrop(double e, double n)
    {
        int c = (int)Math.Floor((e - OriginE) / Cell - 0.5);
        int r = (int)Math.Floor((n - OriginN) / Cell - 0.5);
        return CropAt(c, r) || CropAt(c + 1, r) || CropAt(c, r + 1) || CropAt(c + 1, r + 1);
    }

    private bool CropAt(int c, int r) => c >= 0 && r >= 0 && c < Cols && r < Rows && _inCrop[r * Cols + c];

    /// <summary>True when (e, n) is in the crop and worked already (fork only, phase 2).</summary>
    public bool OnWorked(double e, double n)
    {
        int i = IndexOf(e, n);
        return i >= 0 && _worked[i];
    }

    /// <summary>How far (e, n) is from the nearest hard obstacle (m); +∞ with none near.</summary>
    public double HardClear(double e, double n)
    {
        int i = IndexOf(e, n);
        return i < 0 ? 0.0 : _hardClear[i];
    }

    // ── Filling a polygon (even-odd, by rows at the cells' centres) ──────────

    private static void Fill(IReadOnlyList<Vec2> poly, double minE, double minN, double cell, int cols, int rows, bool[] into,
        CancellationToken ct)
    {
        int m = poly.Count;
        if (m < 3) return;
        var (_, pMinN, _, pMaxN) = Box(poly);
        int r0 = Math.Max(0, (int)Math.Floor((pMinN - minN) / cell));
        int r1 = Math.Min(rows - 1, (int)Math.Ceiling((pMaxN - minN) / cell));
        var xs = new List<double>(16);
        for (int r = r0; r <= r1; r++)
        {
            if (((r - r0) & 63) == 0) ct.ThrowIfCancellationRequested();
            double y = minN + (r + 0.5) * cell;
            xs.Clear();
            for (int i = 0, j = m - 1; i < m; j = i++)
            {
                double yi = poly[i].Northing, yj = poly[j].Northing;
                if ((yi > y) == (yj > y)) continue;
                double x = poly[i].Easting + (y - yi) / (yj - yi) * (poly[j].Easting - poly[i].Easting);
                xs.Add(x);
            }
            if (xs.Count < 2) continue;
            xs.Sort();
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                // Cells whose centre lies between the two crossings.
                int c0 = Math.Max(0, (int)Math.Ceiling((xs[k] - minE) / cell - 0.5));
                int c1 = Math.Min(cols - 1, (int)Math.Floor((xs[k + 1] - minE) / cell - 0.5));
                for (int c = c0; c <= c1; c++) into[r * cols + c] = true;
            }
        }
    }

    // ── Euclidean distance transform (Felzenszwalb and Huttenlocher 2012) ───

    /// <summary>For every cell, the distance (m) from its centre to the nearest source cell's centre,
    /// less half a cell (0 at a source); +∞ with no source.</summary>
    private static float[] Distances(bool[] source, int cols, int rows, double cell, CancellationToken ct)
    {
        const double Inf = 1e20;
        int count = cols * rows;
        var d2 = new double[count];
        bool any = false;
        for (int i = 0; i < count; i++)
        {
            d2[i] = source[i] ? 0.0 : Inf;
            any |= source[i];
        }
        var result = new float[count];
        if (!any)
        {
            Array.Fill(result, float.PositiveInfinity);
            return result;
        }
        int len = Math.Max(cols, rows);
        var f = new double[len];
        var outD = new double[len];
        var v = new int[len];
        var z = new double[len + 1];
        // Columns, then rows.
        for (int c = 0; c < cols; c++)
        {
            if ((c & 63) == 0) ct.ThrowIfCancellationRequested();
            for (int r = 0; r < rows; r++) f[r] = d2[r * cols + c];
            Transform1D(f, rows, outD, v, z);
            for (int r = 0; r < rows; r++) d2[r * cols + c] = outD[r];
        }
        for (int r = 0; r < rows; r++)
        {
            if ((r & 63) == 0) ct.ThrowIfCancellationRequested();
            for (int c = 0; c < cols; c++) f[c] = d2[r * cols + c];
            Transform1D(f, cols, outD, v, z);
            for (int c = 0; c < cols; c++)
            {
                double d = outD[c];
                result[r * cols + c] = d >= Inf / 2 ? float.PositiveInfinity
                    : (float)Math.Max(0.0, Math.Sqrt(d) * cell - (source[r * cols + c] ? 0.0 : cell * 0.5));
            }
        }
        return result;
    }

    /// <summary>The squared distance transform of one row (<paramref name="f"/>: 0 at a source, a
    /// large number elsewhere) by the lower envelope of parabolas.</summary>
    private static void Transform1D(double[] f, int n, double[] d, int[] v, double[] z)
    {
        int k = 0;
        v[0] = 0;
        z[0] = double.NegativeInfinity;
        z[1] = double.PositiveInfinity;
        for (int q = 1; q < n; q++)
        {
            double s = Intersect(f, q, v[k]);
            while (s <= z[k])
            {
                k--;
                s = Intersect(f, q, v[k]);
            }
            k++;
            v[k] = q;
            z[k] = s;
            z[k + 1] = double.PositiveInfinity;
        }
        k = 0;
        for (int q = 0; q < n; q++)
        {
            while (z[k + 1] < q) k++;
            int p = v[k];
            d[q] = (q - p) * (double)(q - p) + f[p];
        }

        static double Intersect(double[] f, int q, int p) =>
            ((f[q] + (double)q * q) - (f[p] + (double)p * p)) / (2.0 * q - 2.0 * p);
    }
}
