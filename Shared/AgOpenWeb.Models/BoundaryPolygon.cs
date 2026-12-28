// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;

namespace AgOpenWeb.Models;

/// <summary>
/// Represents a single boundary polygon (outer or inner)
/// Points are in local coordinates (meters from field origin)
/// </summary>
public class BoundaryPolygon
{
    /// <summary>The properties of this part's feature in field.geojson that this build does not
    /// read (a newer build's, another tool's), written back as they were (FIELD_FILE_FORMATS.md).</summary>
    public IReadOnlyDictionary<string, object?>? UnknownProperties { get; set; }

    /// <summary>
    /// Boundary points (Easting, Northing, Heading in local coordinates)
    /// Minimum 3 points required for valid polygon
    /// </summary>
    public List<BoundaryPoint> Points { get; set; } = new List<BoundaryPoint>();

    // Bounding box, segment grid and point-in-polygon index, built together from Points and
    // published as one immutable object: the GPS cycle and the 100 Hz control tick read the
    // same polygon. Rebuilt when Points is replaced or changes length; call UpdateBounds after
    // moving points in place.
    private const double GRID_CELL_SIZE = 50.0; // meters per cell

    private sealed class Index
    {
        public required List<BoundaryPoint> Source { get; init; }
        public required int Count { get; init; }
        public required PolygonSlabIndex? Slabs { get; init; }
        public required PolygonClearGrid? Clear { get; init; } // where the inside is clear of the outline
        public required double MinEasting { get; init; }
        public required double MaxEasting { get; init; }
        public required double MinNorthing { get; init; }
        public required double MaxNorthing { get; init; }
        public required Dictionary<(int, int), List<int>> Grid { get; init; } // cell -> segment indices
        public required int GridOffsetE { get; init; } // makes grid indices non-negative
        public required int GridOffsetN { get; init; }
        public required long Outline { get; init; } // every corner, to the centimetre (OutlineStamp)
        public required bool Finite { get; init; } // every corner a number (IsFinite); fork only
    }

    private Index? _index;

    /// <summary>
    /// Call this after modifying Points in place to rebuild the bounding box and indexes
    /// </summary>
    public void UpdateBounds() => Volatile.Write(ref _index, Build(Points));

    private Index Current()
    {
        var index = Volatile.Read(ref _index);
        var points = Points;
        if (index != null && ReferenceEquals(index.Source, points) && index.Count == points.Count)
            return index;
        index = Build(points);
        Volatile.Write(ref _index, index);
        return index;
    }

    private static Index Build(List<BoundaryPoint> points)
    {
        double minE = 0, maxE = 0, minN = 0, maxN = 0;
        long outline = points.Count;
        bool finite = true;
        if (points.Count > 0)
        {
            minE = minN = double.MaxValue;
            maxE = maxN = double.MinValue;
            foreach (var pt in points)
            {
                if (pt.Easting < minE) minE = pt.Easting;
                if (pt.Easting > maxE) maxE = pt.Easting;
                if (pt.Northing < minN) minN = pt.Northing;
                if (pt.Northing > maxN) maxN = pt.Northing;
                outline = Mix(Mix(outline ^ Cm(pt.Easting)) ^ Cm(pt.Northing));
                if (!double.IsFinite(pt.Easting) || !double.IsFinite(pt.Northing)) finite = false;
            }
        }

        // A corner that is no number (fork only): no grid or inside index is built (an infinite corner made the grid's
        // loop run without end), so nothing is inside and no edge is found near a point; the fork's planner guard counts
        // such an outline as met (IsFinite, BoxOverlaps). The app's own inputs never give one (a drawn corner is read
        // only as a finite number, field.geojson holds no NaN): an outline made in code, or a file written elsewhere.
        if (!finite)
            return new Index
            {
                Source = points, Count = points.Count, Slabs = null, Clear = null,
                MinEasting = minE, MaxEasting = maxE, MinNorthing = minN, MaxNorthing = maxN,
                Grid = new Dictionary<(int, int), List<int>>(), GridOffsetE = 0, GridOffsetN = 0,
                Outline = outline, Finite = false,
            };

        // Grid-based spatial index for fast segment lookup
        var grid = new Dictionary<(int, int), List<int>>();
        int offsetE = (int)Math.Floor(minE / GRID_CELL_SIZE);
        int offsetN = (int)Math.Floor(minN / GRID_CELL_SIZE);
        for (int i = 0; i < points.Count; i++)
        {
            int j = (i + 1) % points.Count;
            var p1 = points[i];
            var p2 = points[j];

            // Find all cells this segment touches
            int cellMinE = (int)Math.Floor(Math.Min(p1.Easting, p2.Easting) / GRID_CELL_SIZE) - offsetE;
            int cellMaxE = (int)Math.Floor(Math.Max(p1.Easting, p2.Easting) / GRID_CELL_SIZE) - offsetE;
            int cellMinN = (int)Math.Floor(Math.Min(p1.Northing, p2.Northing) / GRID_CELL_SIZE) - offsetN;
            int cellMaxN = (int)Math.Floor(Math.Max(p1.Northing, p2.Northing) / GRID_CELL_SIZE) - offsetN;

            for (int ce = cellMinE; ce <= cellMaxE; ce++)
            {
                for (int cn = cellMinN; cn <= cellMaxN; cn++)
                {
                    if (!grid.TryGetValue((ce, cn), out var list))
                    {
                        list = new List<int>();
                        grid[(ce, cn)] = list;
                    }
                    list.Add(i);
                }
            }
        }

        var slabs = PolygonSlabIndex.Build(points);
        return new Index
        {
            Source = points,
            Count = points.Count,
            Slabs = slabs,
            Clear = PolygonClearGrid.Build(slabs),
            MinEasting = minE, MaxEasting = maxE, MinNorthing = minN, MaxNorthing = maxN,
            Grid = grid, GridOffsetE = offsetE, GridOffsetN = offsetN,
            Outline = outline,
            Finite = true,
        };
    }

    private static long Cm(double metres) => (long)Math.Round(metres * 100);

    // Scrambles the stamp after each coordinate (splitmix64's last step), so one corner's move is
    // never undone by a move of its other coordinate: summed as 31 x east + north, a corner moved
    // 1 cm east and 31 cm south left the stamp as it was.
    private static long Mix(long value)
    {
        unchecked
        {
            ulong z = (ulong)value + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return (long)(z ^ (z >> 31));
        }
    }

    /// <summary>
    /// A fingerprint of the whole outline: every corner, to the centimetre. Worked out with the
    /// polygon's index (when <see cref="Points"/> is replaced or changes length, or after
    /// <see cref="UpdateBounds"/>), so reading it costs nothing: the U-turn reads it for every
    /// obstacle on every cycle a turn is planned (YouTurnCreationService.ObstacleStamp).
    /// </summary>
    public long OutlineStamp => Current().Outline;

    /// <summary>
    /// Whether every corner of the outline is a number (fork only): one that is not (NaN, infinity) can't be judged
    /// against a place, so the planner's obstacle guard (<c>GpsPipelineService.ObstacleNearSegment</c>) counts such an
    /// outline as met rather than as clear. Read from the polygon's index: nothing more once it is built, and the first
    /// read after <see cref="Points"/> is replaced or changes length builds it, as any read of the index does.
    /// </summary>
    public bool IsFinite => Current().Finite;

    /// <summary>
    /// Get segment indices near a point (from spatial index)
    /// </summary>
    private static IEnumerable<int> GetNearbySegments(Index index, double easting, double northing, double radius)
    {
        // Find cells within radius
        int cellE = (int)Math.Floor(easting / GRID_CELL_SIZE) - index.GridOffsetE;
        int cellN = (int)Math.Floor(northing / GRID_CELL_SIZE) - index.GridOffsetN;
        int cellRadius = (int)Math.Ceiling(radius / GRID_CELL_SIZE);

        var seen = new HashSet<int>();

        for (int ce = cellE - cellRadius; ce <= cellE + cellRadius; ce++)
        {
            for (int cn = cellN - cellRadius; cn <= cellN + cellRadius; cn++)
            {
                if (index.Grid.TryGetValue((ce, cn), out var segments))
                {
                    foreach (int idx in segments)
                    {
                        if (seen.Add(idx)) // Only yield each segment once
                            yield return idx;
                    }
                }
            }
        }
    }

    /// <summary>
    /// What the tractor does at this inner boundary when a pass meets it (an outer boundary
    /// keeps the default and never uses it).
    /// </summary>
    public ObstacleAction AtObstacle { get; set; } = ObstacleAction.Turn;

    /// <summary>
    /// The circle this inner boundary was made from (a tree), or null for a drawn shape. The
    /// points are its polygon (<see cref="ObstacleCircle.ToPoints"/>); set both together with
    /// <see cref="SetCircle"/>.
    /// </summary>
    public ObstacleCircle? Circle { get; set; }

    /// <summary>This boundary becomes <paramref name="circle"/>: its polygon and the circle.</summary>
    public void SetCircle(ObstacleCircle circle)
    {
        Points = circle.ToPoints();
        Circle = circle;
        UpdateBounds();
    }

    /// <summary>
    /// Whether this is a drive-through boundary (true) or avoid boundary (false): the
    /// <see cref="ObstacleAction.DriveThrough"/> choice, as AgOpenGPS's flag. Clearing it makes
    /// a drive-through boundary a U-turn one and leaves the other choices as they are.
    /// </summary>
    public bool IsDriveThrough
    {
        get => AtObstacle == ObstacleAction.DriveThrough;
        set
        {
            if (value) AtObstacle = ObstacleAction.DriveThrough;
            else if (AtObstacle == ObstacleAction.DriveThrough) AtObstacle = ObstacleAction.Turn;
        }
    }

    /// <summary>
    /// The longest distance across the polygon, between its two farthest points, metres: an
    /// obstacle's size in the boundary list. The two farthest points are corners of its convex
    /// hull, found round the hull with rotating calipers: the boundary list measures every
    /// obstacle each time it is shown, and every pair of a recorded pond's thousands of points
    /// held up the host.
    /// </summary>
    public double LongestSpan()
    {
        var hull = ConvexHull(Points);
        int h = hull.Count;
        if (h < 2) return 0;
        if (h == 2) return Math.Sqrt(Distance2(hull[0], hull[1]));
        double best = 0;
        int k = 1;
        for (int i = 0; i < h; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % h];
            // The corner farthest from edge a-b; it moves on round the hull as the edge does.
            while (Area2(a, b, hull[(k + 1) % h]) > Area2(a, b, hull[k])) k = (k + 1) % h;
            best = Math.Max(best, Math.Max(Distance2(a, hull[k]), Distance2(b, hull[k])));
        }
        return Math.Sqrt(best);
    }

    private static double Distance2((double E, double N) a, (double E, double N) b) =>
        (a.E - b.E) * (a.E - b.E) + (a.N - b.N) * (a.N - b.N);

    private static double Area2((double E, double N) a, (double E, double N) b, (double E, double N) c) =>
        Math.Abs((b.E - a.E) * (c.N - a.N) - (b.N - a.N) * (c.E - a.E));

    // Andrew's monotone chain: the convex hull's corners counter-clockwise, none in a line.
    private static List<(double E, double N)> ConvexHull(List<BoundaryPoint> points)
    {
        var p = new List<(double E, double N)>(points.Count);
        foreach (var pt in points) p.Add((pt.Easting, pt.Northing));
        p.Sort((x, y) => x.E != y.E ? x.E.CompareTo(y.E) : x.N.CompareTo(y.N));
        if (p.Count < 3) return p;
        var hull = new List<(double E, double N)>(p.Count + 1);
        static double Cross((double E, double N) o, (double E, double N) a, (double E, double N) b) =>
            (a.E - o.E) * (b.N - o.N) - (a.N - o.N) * (b.E - o.E);
        foreach (var pt in p)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], pt) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(pt);
        }
        int lower = hull.Count + 1;
        for (int i = p.Count - 2; i >= 0; i--)
        {
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], p[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p[i]);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>
    /// Hard boundary: there are obstacles/objects (fence, building, trees) right
    /// at this edge, so the implement's swept path must not cross it during a
    /// U-turn. Soft boundaries (default) allow the implement to swing close, as
    /// today. Used by the U-turn clearance check to keep the implement clear.
    /// </summary>
    public bool IsHard
    {
        get => _isHard;
        set
        {
            _isHard = value;
            if (!value) _isLow = false; // a soft obstacle is never low (fork only)
        }
    }
    private bool _isHard;

    private bool _isLow;
    /// <summary>
    /// A low obstacle (a ditch, a drain): <see cref="ObstacleLevel.Low"/>. Only an obstacle that is
    /// <see cref="IsHard"/> is low (set on a soft one, it stays not low), and a low one is hard for
    /// the tractor everywhere: everything that reads <see cref="IsHard"/> keeps the tractor and the
    /// implement out of it, as before. Only an implement whose tool profile passes over low obstacles
    /// may go over it. Fork only.
    /// </summary>
    public bool IsLow
    {
        get => _isLow;
        set => _isLow = value && _isHard;
    }

    /// <summary>
    /// Whether the implement must keep out of this boundary: <see cref="IsHard"/>, unless it is low and the implement
    /// loaded passes over low obstacles (<see cref="Configuration.ToolConfig.MayPassOverLowObstacles"/>). Only the
    /// implement's checks ask this; the tractor keeps out of a low obstacle as of a hard one. Fork only.
    /// </summary>
    public bool IsHardForImplement(bool implementPassesOverLow) => IsHard && !(IsLow && implementPassesOverLow);

    /// <summary>Soft, low or hard (<see cref="IsHard"/> and <see cref="IsLow"/> together); fork only.</summary>
    public ObstacleLevel Level
    {
        get => !IsHard ? ObstacleLevel.Soft : IsLow ? ObstacleLevel.Low : ObstacleLevel.Hard;
        set
        {
            IsHard = value != ObstacleLevel.Soft;
            IsLow = value == ObstacleLevel.Low;
        }
    }

    /// <summary>
    /// Area in square meters (calculated from points)
    /// </summary>
    public double AreaSquareMeters
    {
        get
        {
            if (Points.Count < 3) return 0;

            // Shoelace formula for polygon area
            double area = 0;
            for (int i = 0; i < Points.Count; i++)
            {
                int j = (i + 1) % Points.Count;
                area += Points[i].Easting * Points[j].Northing;
                area -= Points[j].Easting * Points[i].Northing;
            }
            return Math.Abs(area) / 2.0;
        }
    }

    /// <summary>
    /// Area in hectares (10,000 square meters = 1 hectare)
    /// </summary>
    public double AreaHectares => AreaSquareMeters / 10000.0;

    /// <summary>
    /// Area in acres (4046.86 square meters = 1 acre)
    /// </summary>
    public double AreaAcres => AreaSquareMeters / 4046.86;

    /// <summary>
    /// Check if this polygon is valid
    /// </summary>
    public bool IsValid => Points.Count >= 3;

    /// <summary>
    /// Check if a point is inside this polygon (the crossing rule of GeometryMath.CrossesSouth,
    /// through the polygon's strip index: a dozen edges instead of all of them)
    /// </summary>
    /// <param name="easting">Point easting coordinate</param>
    /// <param name="northing">Point northing coordinate</param>
    /// <returns>True if point is inside the polygon</returns>
    public bool IsPointInside(double easting, double northing)
    {
        if (Points.Count < 3) return false;
        return Current().Slabs?.Contains(easting, northing) ?? false;
    }

    /// <summary>
    /// Whether the polygon's bounding box overlaps the box given. Read from the polygon's index (as
    /// <see cref="IsPointInside"/>): nothing more once it is built (the first read after <see cref="Points"/> is replaced
    /// or changes length builds it), so a look for a piece near the outline leaves out an outline whose
    /// box is nowhere near before walking its edges (fork only: the planner's obstacle guard,
    /// <c>GpsPipelineService.ObstacleNearSegment</c>, walked every edge of every obstacle for each piece of its reach).
    /// </summary>
    public bool BoxOverlaps(double minEasting, double maxEasting, double minNorthing, double maxNorthing)
    {
        if (Points.Count == 0) return false;
        var index = Current();
        // An outline with a corner that is no number has no box to judge by: it overlaps every box, so a look for an
        // obstacle near a piece never passes it over as clear (Sourcery's fourteenth review of fork #678: its box, made
        // of the corners that are numbers, left it out).
        if (!index.Finite) return true;
        return index.MaxEasting >= minEasting && index.MinEasting <= maxEasting
            && index.MaxNorthing >= minNorthing && index.MinNorthing <= maxNorthing;
    }

    /// <summary>
    /// Check boundary status for a section segment using coordinate transform method.
    /// More accurate than point-based check as it detects when section edges cross boundary.
    /// </summary>
    /// <param name="sectionCenter">Center point of section in world coords.</param>
    /// <param name="heading">Section heading in radians.</param>
    /// <param name="halfWidth">Half the section width in meters.</param>
    /// <returns>Boundary result with inside percentage and crossing info.</returns>
    public BoundaryResult GetSegmentBoundaryStatus(Vec2 sectionCenter, double heading, double halfWidth)
    {
        if (Points.Count < 3)
            return BoundaryResult.FullyInside; // No boundary = always inside

        // FAST PATH: nothing of the outline is within the section's half width of its centre and
        // the centre is inside, so the whole section is: skip the intersection tests. The
        // bounding box moved in 50 m was used here, and a section in a notch of the fence (deep
        // inside the box, outside the field) was answered "inside": the sections stayed on there.
        var index = Current();
        if (index.Clear != null && index.Clear.IsClearInside(sectionCenter.Easting, sectionCenter.Northing, halfWidth))
        {
            return BoundaryResult.FullyInside;
        }

        // FAST PATH: the section's line, with a 1 m margin, lies wholly beside the bounding box: no edge can cross it and its ends and centre
        // are outside, so the walk below would answer fully outside. An obstacle away from the
        // tool is this case, every section three times a control tick (82 obstacles cost
        // 0.8 ms and 1.5 MB a tick without it).
        {
            double reach = halfWidth + 1.0;
            double dE = Math.Abs(Math.Cos(heading)) * reach, dN = Math.Abs(Math.Sin(heading)) * reach;
            if (sectionCenter.Easting + dE < index.MinEasting || sectionCenter.Easting - dE > index.MaxEasting ||
                sectionCenter.Northing + dN < index.MinNorthing || sectionCenter.Northing - dN > index.MaxNorthing)
                return BoundaryResult.FullyOutside;
        }

        // Precompute transform
        double cos = Math.Cos(-heading);
        double sin = Math.Sin(-heading);

        // Find where boundary edges cross Y=0 (the section line) in local coords
        var crossings = new List<double>();

        // Use spatial index to only check nearby segments (within search radius)
        double searchRadius = halfWidth + GRID_CELL_SIZE; // Section width + one cell margin

        WorkCounters.PolygonTests++;
        foreach (int i in GetNearbySegments(index, sectionCenter.Easting, sectionCenter.Northing, searchRadius))
        {
            WorkCounters.PolygonEdges++;
            int j = (i + 1) % Points.Count;

            // Transform boundary points to local coordinates
            var p1 = GeometryMath.ToLocalCoords(
                new Vec2(Points[i].Easting, Points[i].Northing),
                sectionCenter, cos, sin);
            var p2 = GeometryMath.ToLocalCoords(
                new Vec2(Points[j].Easting, Points[j].Northing),
                sectionCenter, cos, sin);

            // Find X intercept where edge crosses Y=0
            var intercept = GeometryMath.GetXInterceptAtYZero(p1, p2);
            if (intercept.HasValue)
            {
                // Only crossings on the section itself: the walk below starts at its left end
                // (inside or not), so a crossing beyond either end must not toggle it. Counted up to
                // 1 m beyond the ends, an edge crossing the section's line just past its end turned
                // a section wholly in the field to 0 % inside (path job scenarios P1, the outer
                // section shut along the boundary on the first lap).
                if (intercept.Value > -halfWidth && intercept.Value < halfWidth)
                {
                    crossings.Add(intercept.Value);
                }
            }
        }

        // Check endpoints: perpendicular to heading
        double perpHeading = heading + Math.PI / 2.0;
        bool leftEdgeInside = IsPointInside(
            sectionCenter.Easting + Math.Sin(perpHeading) * (-halfWidth),
            sectionCenter.Northing + Math.Cos(perpHeading) * (-halfWidth));
        bool rightEdgeInside = IsPointInside(
            sectionCenter.Easting + Math.Sin(perpHeading) * halfWidth,
            sectionCenter.Northing + Math.Cos(perpHeading) * halfWidth);

        // No crossings - entire segment is either inside or outside
        if (crossings.Count == 0)
        {
            // Check center point to determine
            bool centerInside = IsPointInside(sectionCenter.Easting, sectionCenter.Northing);
            if (centerInside)
                return BoundaryResult.FullyInside;
            else
                return BoundaryResult.FullyOutside;
        }

        // Sort crossings from left to right
        crossings.Sort();

        // Calculate inside percentage by walking along section
        // Start from left edge, toggle inside/outside at each crossing
        double totalWidth = halfWidth * 2;
        double insideLength = 0;

        // Determine starting state (is left edge inside?)
        bool currentlyInside = leftEdgeInside;
        double lastX = -halfWidth;

        foreach (double crossX in crossings)
        {
            // Clip to section bounds
            double clippedX = Math.Max(-halfWidth, Math.Min(halfWidth, crossX));

            if (currentlyInside)
            {
                insideLength += clippedX - lastX;
            }

            lastX = clippedX;
            currentlyInside = !currentlyInside;
        }

        // Handle final segment to right edge
        if (currentlyInside)
        {
            insideLength += halfWidth - lastX;
        }

        double insidePercent = Math.Max(0, Math.Min(1, insideLength / totalWidth));

        return new BoundaryResult(
            IsFullyInside: insidePercent > 0.99,
            IsFullyOutside: insidePercent < 0.01,
            CrossesBoundary: crossings.Count > 0,
            InsidePercent: insidePercent
        );
    }
}

/// <summary>
/// Represents a single point in a boundary polygon
/// Coordinates are in local system (meters from field origin)
/// </summary>
public class BoundaryPoint : IPlanarPoint
{
    /// <summary>
    /// Easting (X coordinate) in meters
    /// </summary>
    public double Easting { get; set; }

    /// <summary>
    /// Northing (Y coordinate) in meters
    /// </summary>
    public double Northing { get; set; }

    /// <summary>
    /// Heading/direction at this point in radians
    /// </summary>
    public double Heading { get; set; }

    public BoundaryPoint() { }

    public BoundaryPoint(double easting, double northing, double heading)
    {
        Easting = easting;
        Northing = northing;
        Heading = heading;
    }
}
