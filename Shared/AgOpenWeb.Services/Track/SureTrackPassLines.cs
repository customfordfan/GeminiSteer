// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;

namespace AgOpenWeb.Services.Track;

/// <summary>
/// The path one planted pass really took, from the rows recorded on it and from no other: every row says where the
/// middle of the implement was (its own place less its place across the implement), and the path is the mean of the rows
/// there are at each metre. A row missing or broken in the middle of the pass changes nothing: the others say the same.
/// Pure: built once for a pass, read by <see cref="SureTrackGuidanceService"/> under its lock; it holds no state of the
/// application.
/// </summary>
internal sealed class SureTrackPassLines
{
    /// <summary>One recorded piece of a row, in the way it was driven.</summary>
    internal readonly record struct RowPiece(IReadOnlyList<Vec3> Points, int RowIndex);

    private const double StationStepM = 1.0;
    /// <summary>A stretch longer than this with no row is a gap in the pass: the path stops and starts again after it.</summary>
    internal const double MaxGapM = 3.5;
    internal const double MinLengthM = 5.0;
    private const double SimplifyM = SureTrackRecorderService.SimplifyToleranceMeters;
    /// <summary>A row is taken for this pass's only this near its place across the implement.</summary>
    private const double MostOffPlaceM = 1.5;
    /// <summary>The path is looked at this far past its ends for rows that reach further.</summary>
    private const double EndReachM = 6.0;
    private const double TangentReachM = 3.0;
    /// <summary>A row counts fully this far in from its ends, so one that starts or stops makes no step in the path.</summary>
    private const double FadeM = 5.0;
    /// <summary>
    /// Rows that stop within this of each other stop together: the last station has them all, not the one that ran a
    /// hair further.
    /// </summary>
    private const double SameEndM = 0.3;

    private readonly double[] _offsets;
    private readonly List<Stretch> _stretches = new();
    private readonly Dictionary<(int Stretch, double Offset, int First, int Last), List<List<Vec3>>> _lines = new();

    private readonly int[] _stretchOf;

    private SureTrackPassLines(double[] offsets, int pieces)
    {
        _offsets = offsets;
        _stretchOf = new int[pieces];
        Array.Fill(_stretchOf, -1);
    }

    /// <summary>How many rows the implement that made the pass has.</summary>
    public int RowCount => _offsets.Length;

    /// <summary>The pieces the pass is in along its way: one, or more with a waterway across it.</summary>
    public int StretchCount => _stretches.Count;

    /// <summary>The stretch a row piece lies on, by its place in the list the pass was built from; -1 for none.</summary>
    public int StretchOf(int piece) => _stretchOf[piece];

    /// <summary>
    /// Builds the pass. Null when no row of it has a length.
    /// </summary>
    /// <param name="pieces">Every row piece recorded on the pass.</param>
    /// <param name="rowsInPass">The rows of the implement that made it.</param>
    /// <param name="rowSpacing">Their mean spacing, metres, for the rows no neighbour measures.</param>
    public static SureTrackPassLines? Build(IReadOnlyList<RowPiece> pieces, int rowsInPass, double rowSpacing)
    {
        var rows = new List<Row>(pieces.Count);
        for (int i = 0; i < pieces.Count; i++)
        {
            if (pieces[i].RowIndex < 0) continue;
            rowsInPass = Math.Max(rowsInPass, pieces[i].RowIndex + 1);
            var line = Line.Of(pieces[i].Points);
            if (line.Length >= 0.5) rows.Add(new Row(line, pieces[i].RowIndex, i));
        }
        if (rows.Count == 0) return null;

        var pass = new SureTrackPassLines(MeasureOffsets(rows, rowsInPass, rowSpacing), pieces.Count);
        rows.Sort((a, b) => b.Line.Length.CompareTo(a.Line.Length));
        while (rows.Count > 0)
        {
            var stretch = pass.BuildStretch(rows);
            if (stretch == null)
            {
                rows.RemoveAt(0); // the longest left fits no path, not even its own
                continue;
            }
            pass._stretches.Add(stretch);
            foreach (var row in rows)
                if (stretch.Holds(row)) pass._stretchOf[row.Piece] = pass._stretches.Count - 1;
            rows.RemoveAll(stretch.Holds);
        }
        return pass._stretches.Count > 0 ? pass : null;
    }

    /// <summary>
    /// Where a place in the row order lies across the implement, metres right of its middle; 1.5 is half way between
    /// the second and the third row. Past the outer rows it goes on at <paramref name="rowSpacing"/>.
    /// </summary>
    public double OffsetAt(double rowPosition, double rowSpacing)
    {
        int last = _offsets.Length - 1;
        if (rowPosition <= 0) return _offsets[0] + rowPosition * rowSpacing;
        if (rowPosition >= last) return _offsets[last] + (rowPosition - last) * rowSpacing;
        int i = (int)rowPosition;
        return _offsets[i] + (rowPosition - i) * (_offsets[i + 1] - _offsets[i]);
    }

    /// <summary>
    /// The lines of one stretch <paramref name="offset"/> metres right of the pass's middle, where any of the rows
    /// <paramref name="firstRow"/> to <paramref name="lastRow"/> was recorded, as those rows say it. Worked out once and kept: not to be changed by the caller.
    /// </summary>
    public List<List<Vec3>> LinesAt(int stretch, double offset, int firstRow, int lastRow)
    {
        if (_lines.TryGetValue((stretch, offset, firstRow, lastRow), out var lines)) return lines;
        lines = new List<List<Vec3>>();
        foreach (var run in _stretches[stretch].Evaluate(_offsets, offset, firstRow, lastRow))
        {
            var thin = SureTrackRecorderService.SimplifyDouglasPeucker(run, SimplifyM);
            if (thin.Count >= 2 && Line.Of(thin).Length >= MinLengthM)
                lines.Add(CurveProcessing.CalculateHeadings(thin));
        }
        _lines[(stretch, offset, firstRow, lastRow)] = lines;
        return lines;
    }

    // ── The rows' places across the implement ──────────────────────────────────

    /// <summary>
    /// Each row's place right of the implement's middle, from the distance to the row before it (the median along the
    /// pass, so sections of different widths come out as they are), the nominal spacing where no two lie side by side.
    /// </summary>
    private static double[] MeasureOffsets(List<Row> rows, int count, double spacing)
    {
        var byIndex = new List<Line>?[count];
        foreach (var r in rows) (byIndex[r.Index] ??= new List<Line>()).Add(r.Line);

        var offsets = new double[count];
        int before = -1;
        var gaps = new List<double>();
        for (int i = 0; i < count; i++)
        {
            if (byIndex[i] is not { } line)
            {
                offsets[i] = i == 0 ? 0 : offsets[i - 1] + spacing;
                continue;
            }
            if (before >= 0)
            {
                double expected = (i - before) * spacing;
                double measured = MeasureGap(byIndex[before]!, line, expected, gaps);
                for (int k = before + 1; k <= i; k++)
                    offsets[k] = offsets[before] + measured * (k - before) / (i - before);
            }
            else
            {
                offsets[i] = i * spacing;
            }
            before = i;
        }

        double mean = 0;
        for (int i = 0; i < count; i++) mean += offsets[i];
        mean /= count;
        for (int i = 0; i < count; i++) offsets[i] -= mean;
        return offsets;
    }

    private static double MeasureGap(List<Line> left, List<Line> right, double expected, List<double> gaps)
    {
        gaps.Clear();
        foreach (var r in right)
        {
            int looks = Math.Clamp((int)(r.Length / 5.0), 5, 60);
            for (int k = 0; k <= looks; k++)
            {
                var q = r.At(r.Length * k / looks, out double te, out double tn);
                double best = double.NaN;
                foreach (var l in left)
                    if (l.TryBeside(q, te, tn, expected, out _, out double y)
                        && !(Math.Abs(best - expected) <= Math.Abs(y - expected))) best = y;
                if (best > 0.2 * expected && best < 2.2 * expected) gaps.Add(best);
            }
        }
        if (gaps.Count < 3) return expected;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }

    // ── The path ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The path along the longest row of <paramref name="rows"/>, moved to the implement's middle, carried on at both
    /// ends along the rows that reach further, then put twice at the mean of all of them.
    /// </summary>
    private Stretch? BuildStretch(List<Row> rows)
    {
        var moved = new List<Line>(rows.Count);
        foreach (var r in rows) moved.Add(r.Line.Moved(-_offsets[r.Index]));

        var path = moved[0];
        path = CarryOn(path, moved);
        for (int i = 0; i < moved.Count; i++) moved[i] = moved[i].Reversed();
        path = CarryOn(path.Reversed(), moved).Reversed();

        Stretch? stretch = null;
        for (int round = 0; round < 3; round++)
        {
            stretch = Stretch.Of(path, rows, _offsets);
            if (stretch == null) return null;
            if (round == 2) break;
            var runs = stretch.Evaluate(_offsets, 0, 0, _offsets.Length - 1);
            if (runs.Count == 0) return null;
            var joined = new List<Vec3>();
            foreach (var run in runs) joined.AddRange(run);
            path = Line.Of(joined);
        }
        return stretch;
    }

    private static Line CarryOn(Line path, List<Line> moved)
    {
        for (int guard = 0; guard < moved.Count; guard++)
        {
            var end = path.Points[^1];
            path.At(path.Length, out double te, out double tn);
            Line? best = null;
            double bestFrom = 0, bestLength = 4.0; // less than that is found by looking past the end
            foreach (var m in moved)
            {
                double from;
                if (m.TryBeside(new Vec2(end.Easting, end.Northing), te, tn, 0, out double s, out double y) && Math.Abs(y) < MostOffPlaceM)
                    from = s;
                else
                {
                    var p = m.Points[0];
                    double along = (p.Easting - end.Easting) * te + (p.Northing - end.Northing) * tn;
                    double right = (p.Easting - end.Easting) * tn - (p.Northing - end.Northing) * te;
                    m.At(0, out double me, out double mn);
                    if (along <= 0 || along > MaxGapM || Math.Abs(right) > MostOffPlaceM || me * te + mn * tn < 0.5) continue;
                    from = 0;
                }
                if (m.Length - from > bestLength)
                {
                    bestLength = m.Length - from;
                    bestFrom = from;
                    best = m;
                }
            }
            if (best == null) return path;
            path = path.JoinedWith(best, bestFrom);
        }
        return path;
    }

    private sealed record Row(Line Line, int Index, int Piece);

    /// <summary>A path with stations to measure from, and the rows that lie along it.</summary>
    private sealed class Stretch
    {
        private readonly record struct Placed(Row Row, double Start, double End);

        private readonly Line _path;
        private readonly List<Placed> _rows;

        private Stretch(Line path, List<Placed> rows)
        {
            _path = path;
            _rows = rows;
        }

        public bool Holds(Row row)
        {
            foreach (var p in _rows)
                if (ReferenceEquals(p.Row, row)) return true;
            return false;
        }

        public static Stretch? Of(Line path, List<Row> rows, double[] offsets)
        {
            path = path.WithEndsCarriedOn(EndReachM);
            var placed = new List<Placed>(rows.Count);
            foreach (var row in rows)
            {
                double offset = offsets[row.Index];
                var first = row.Line.At(0, out double te, out double tn);
                if (!path.TryBeside(first, te, tn, offset, out double start, out double y) || Math.Abs(y - offset) > MostOffPlaceM)
                    continue;
                // Along the row from there, metre by metre: a pass that comes back beside itself is not taken for the
                // place it came from.
                double end = start;
                int segment = 0;
                for (double s = Math.Ceiling(start / StationStepM) * StationStepM; s <= path.Length; s += StationStepM)
                {
                    if (!TryRowAt(path, row, s, offset, ref segment, out _))
                    {
                        if (s - end > EndReachM) break;
                        continue;
                    }
                    end = s;
                }
                var last = row.Line.At(row.Line.Length, out te, out tn);
                if (path.TryBeside(last, te, tn, offset, end - 2 * StationStepM, end + 2 * StationStepM, out double lastAt, out y)
                    && Math.Abs(y - offset) <= MostOffPlaceM) end = Math.Max(end, lastAt);
                if (end - start > 0.5) placed.Add(new Placed(row, start, end));
            }
            return placed.Count > 0 ? new Stretch(path, placed) : null;
        }

        /// <summary>The runs, gaps left out, of the line <paramref name="offset"/> right of the middle.</summary>
        public List<List<Vec3>> Evaluate(double[] offsets, double offset, int firstRow, int lastRow)
        {
            var rows = new List<Placed>(_rows.Count);
            foreach (var p in _rows)
                if (p.Row.Index >= firstRow && p.Row.Index <= lastRow) rows.Add(p);
            var runs = new List<List<Vec3>>();
            if (rows.Count == 0) return runs;
            rows.Sort((a, b) => a.Start.CompareTo(b.Start));

            var segments = new int[rows.Count];
            int from = 0;
            while (from < rows.Count)
            {
                double start = rows[from].Start, end = rows[from].End;
                int to = from + 1;
                while (to < rows.Count && rows[to].Start <= end + MaxGapM) end = Math.Max(end, rows[to++].End);

                var run = new List<Vec3>((int)(end - start) + 3);
                bool done = false;
                for (double s = start; !done;)
                {
                    done = s >= end;
                    if (done) s = end;
                    double sum = 0, weights = 0;
                    for (int i = from; i < to; i++)
                    {
                        var p = rows[i];
                        if (s < p.Start - SameEndM || s > p.End + SameEndM) continue;
                        double place = offsets[p.Row.Index];
                        if (!TryRowAt(_path, p.Row, s, place, ref segments[i], out double y)) continue;
                        double weight = Math.Clamp(Math.Min(s - p.Start, p.End - s) / FadeM, 0.02, 1.0);
                        sum += weight * (y - (place - offset));
                        weights += weight;
                    }
                    if (weights > 0)
                    {
                        var at = _path.At(s, out double te, out double tn);
                        double right = sum / weights;
                        run.Add(new Vec3(at.Easting + right * tn, at.Northing - right * te, 0));
                    }
                    double next = (Math.Floor(s / StationStepM + 1e-9) + 1) * StationStepM;
                    // no station within a hand of the end: two so near make a heading of nothing
                    s = next > end - 0.2 ? end : next;
                }
                if (run.Count >= 2) runs.Add(run);
                from = to;
            }
            return runs;
        }

        /// <summary>
        /// How far right of the path at <paramref name="s"/> the row runs, near its place across the implement;
        /// <paramref name="segment"/> goes on along the row with the calls.
        /// </summary>
        private static bool TryRowAt(Line path, Row row, double s, double place, ref int segment, out double right)
        {
            right = 0;
            var at = path.At(s, out double te, out double tn);
            var pts = row.Line.Points;
            int first = Math.Max(0, segment - 3);
            // From the end of the piece it was last on: a straight one is as long as the row is straight, and the next
            // was never looked at past one longer than this reach, so the path ended there.
            double stop = row.Line.Distances[segment + 1] + EndReachM + 2 * MostOffPlaceM + 20.0;
            double e0 = pts[first].Easting - at.Easting, n0 = pts[first].Northing - at.Northing;
            double a0 = e0 * te + n0 * tn, y0 = e0 * tn - n0 * te;
            for (int g = first; g < pts.Count - 1 && row.Line.Distances[g] <= stop; g++)
            {
                double e1 = pts[g + 1].Easting - at.Easting, n1 = pts[g + 1].Northing - at.Northing;
                double a1 = e1 * te + n1 * tn, y1 = e1 * tn - n1 * te;
                bool crosses = a0 <= (g == 0 ? SameEndM : 0) && a1 >= (g == pts.Count - 2 ? -SameEndM : 0) && a1 > a0;
                if (crosses)
                {
                    double y = y0 + (y1 - y0) * Math.Clamp(-a0 / (a1 - a0), 0, 1);
                    if (Math.Abs(y - place) <= MostOffPlaceM)
                    {
                        segment = g;
                        right = y;
                        return true;
                    }
                }
                a0 = a1;
                y0 = y1;
            }
            return false;
        }
    }

    // ── A line with its distances ──────────────────────────────────────────────

    private sealed class Line
    {
        public List<Vec3> Points { get; }
        public double[] Distances { get; }
        public double Length => Distances[^1];
        private int _last; // where At looked last: the calls go along the line

        private Line(List<Vec3> points, double[] distances)
        {
            Points = points;
            Distances = distances;
        }

        public static Line Of(IReadOnlyList<Vec3> source)
        {
            var points = new List<Vec3>(source.Count);
            var distances = new List<double>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                double step = 0;
                if (points.Count > 0)
                {
                    step = Math.Sqrt(Squared(points[^1], source[i]));
                    if (!(step > 1e-4)) continue;
                }
                points.Add(source[i]);
                distances.Add(points.Count == 1 ? 0 : distances[^1] + step);
            }
            if (points.Count == 0) { points.Add(default); distances.Add(0); }
            return new Line(points, distances.ToArray());
        }

        /// <summary>The place <paramref name="s"/> metres on and the way the line goes there (looked at a few metres round).</summary>
        public Vec2 At(double s, out double te, out double tn)
        {
            var p = PlaceAt(s);
            var a = PlaceAt(Math.Max(0, s - TangentReachM));
            var b = PlaceAt(Math.Min(Length, s + TangentReachM));
            // At an end the way is the end's own, not a chord half as long on one side.
            if (s < TangentReachM) b = PlaceAt(Math.Min(Length, Math.Max(2 * s, 1.0)));
            else if (s > Length - TangentReachM) a = PlaceAt(Math.Max(0, Math.Min(Length - 1.0, 2 * s - Length)));
            te = b.Easting - a.Easting;
            tn = b.Northing - a.Northing;
            double len = Math.Sqrt(te * te + tn * tn);
            if (len > 1e-9) { te /= len; tn /= len; }
            else { te = 0; tn = 1; }
            return p;
        }

        private Vec2 PlaceAt(double s)
        {
            if (Points.Count < 2 || s <= 0) return new Vec2(Points[0].Easting, Points[0].Northing);
            if (s >= Length) return new Vec2(Points[^1].Easting, Points[^1].Northing);
            int i = Math.Min(_last, Points.Count - 2);
            while (i > 0 && Distances[i] > s) i--;
            while (i < Points.Count - 2 && Distances[i + 1] < s) i++;
            _last = i;
            double t = (s - Distances[i]) / (Distances[i + 1] - Distances[i]);
            return new Vec2(
                Points[i].Easting + t * (Points[i + 1].Easting - Points[i].Easting),
                Points[i].Northing + t * (Points[i + 1].Northing - Points[i].Northing));
        }

        /// <summary>
        /// Where a place lies beside the line: <paramref name="s"/> along it and <paramref name="right"/> of it, taking
        /// of all the places the line passes it by, the same way as (te, tn), the one nearest <paramref name="expected"/>.
        /// </summary>
        public bool TryBeside(Vec2 q, double te, double tn, double expected, out double s, out double right) =>
            TryBeside(q, te, tn, expected, double.NegativeInfinity, double.PositiveInfinity, out s, out right);

        public bool TryBeside(Vec2 q, double te, double tn, double expected, double from, double to, out double s, out double right)
        {
            s = right = 0;
            double best = double.MaxValue;
            for (int i = 0; i < Points.Count - 1; i++)
            {
                if (Distances[i + 1] < from || Distances[i] > to) continue;
                double len = Distances[i + 1] - Distances[i];
                double de = (Points[i + 1].Easting - Points[i].Easting) / len;
                double dn = (Points[i + 1].Northing - Points[i].Northing) / len;
                if (de * te + dn * tn < 0.5) continue;
                double e = q.Easting - Points[i].Easting, n = q.Northing - Points[i].Northing;
                double along = e * de + n * dn;
                double t = Math.Clamp(along, 0, len);
                double past = Math.Abs(along - t);
                bool atOpenEnd = (i == 0 && along < 0) || (i == Points.Count - 2 && along > len);
                if (atOpenEnd && past > 0.05) continue;
                double y = e * dn - n * de;
                // Round the outside of a bend a place is past the end of one piece and before the next: its distance.
                if (past > 0) y = Math.CopySign(Math.Sqrt(y * y + past * past), y);
                double off = Math.Abs(y - expected);
                if (off >= best - 1e-9) continue;
                best = off;
                s = Distances[i] + t;
                right = y;
            }
            return best < double.MaxValue;
        }

        public Line Moved(double right)
        {
            var points = new List<Vec3>(Points.Count);
            for (int i = 0; i < Points.Count; i++)
            {
                double e = 0, n = 0;
                if (i > 0) Add(i - 1);
                if (i < Points.Count - 1) Add(i);
                double len = Math.Sqrt(e * e + n * n);
                if (len < 1e-9) continue;
                points.Add(new Vec3(Points[i].Easting + right * n / len, Points[i].Northing - right * e / len, 0));

                void Add(int segment)
                {
                    double d = Distances[segment + 1] - Distances[segment];
                    e += (Points[segment + 1].Easting - Points[segment].Easting) / d;
                    n += (Points[segment + 1].Northing - Points[segment].Northing) / d;
                }
            }
            return Of(points);
        }

        public Line Reversed()
        {
            var points = new List<Vec3>(Points);
            points.Reverse();
            return Of(points);
        }

        public Line JoinedWith(Line next, double from)
        {
            var points = new List<Vec3>(Points);
            for (int i = 0; i < next.Points.Count; i++)
                if (next.Distances[i] > from + 1.0 || (from <= 0 && i == 0)) points.Add(next.Points[i]);
            return Of(points);
        }

        public Line WithEndsCarriedOn(double metres)
        {
            At(0, out double se, out double sn);
            At(Length, out double ee, out double en);
            var points = new List<Vec3>(Points.Count + 2)
            {
                new(Points[0].Easting - metres * se, Points[0].Northing - metres * sn, 0),
            };
            points.AddRange(Points);
            points.Add(new Vec3(Points[^1].Easting + metres * ee, Points[^1].Northing + metres * en, 0));
            return Of(points);
        }

        private static double Squared(Vec3 a, Vec3 b) =>
            (a.Easting - b.Easting) * (a.Easting - b.Easting) + (a.Northing - b.Northing) * (a.Northing - b.Northing);
    }
}
