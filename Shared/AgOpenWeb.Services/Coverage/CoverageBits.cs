// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Services.Coverage;

/// <summary>
/// The coverage map's detection grid as a reader on another thread sees it (fork only): the bits,
/// a bit per 0.1 m cell, row-major, the lowest bit of a byte first, and the cell coordinates of bit 0,
/// in one object the map replaces whole (<see cref="Interfaces.ICoverageMapService.DetectionBits"/>), so
/// they always agree. The map goes on painting into the same bits (it only sets them, so a cell
/// painted meanwhile may or may not be seen) and makes a new array when it grows (this one is then
/// left as it was); a new job clears them. A reader that needs the map as it is now checks again
/// on the thread that owns it.
/// </summary>
public sealed class CoverageBits
{
    private readonly byte[] _bits;
    private readonly int _originE, _originN, _width, _height;
    private readonly double _cell;

    public CoverageBits(byte[] bits, int originE, int originN, int width, int height, double cellSize)
    {
        _bits = bits;
        _originE = originE;
        _originN = originN;
        _width = width;
        _height = height;
        _cell = cellSize;
    }

    /// <summary>True when the cell under (e, n) is painted; false outside the grid.</summary>
    public bool IsCovered(double e, double n) =>
        IsCellCovered((long)Math.Floor(e / _cell), (long)Math.Floor(n / _cell));

    /// <summary>True when this cell (in absolute cells, not the grid's own) is painted; false outside the grid.</summary>
    public bool IsCellCovered(long cellE, long cellN)
    {
        long ce = cellE - _originE, cn = cellN - _originN;
        if (ce < 0 || cn < 0 || ce >= _width || cn >= _height) return false;
        long bit = cn * _width + ce;
        long b = bit >> 3;
        return b < _bits.Length && (_bits[b] & (1 << (int)(bit & 7))) != 0;
    }
}
