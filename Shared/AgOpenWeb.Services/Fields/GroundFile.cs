// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Services.Fields;

/// <summary>
/// A field's ground points on the disk: <c>elevation.bin</c>, about three bytes a point where <c>elevation.csv</c> took
/// ninety. The format is in Docs/FIELD_FILE_FORMATS.md.
///
/// <para><b>Only ever added to.</b> After the header come blocks: points, points taken out again (the ground changed
/// since), and a day's height shift. Each block has its length and its checksum, and is on the disk when
/// <see cref="Append"/> returns. A power cut in the middle of one leaves a tail that does not read: it is left out, and the
/// next block takes its place. A file of many small blocks is written again as few large ones when it is opened
/// (<see cref="Tidy"/>), aside, and put in its place whole.</para>
///
/// <para><b>An <c>elevation.csv</c> is taken in once.</b> Written before this format, imported from AgOpenGPS or copied
/// into the folder by hand: its RTK fixed rows become points, the file is read back, and the original is kept beside it as
/// <see cref="OriginalFileName"/>.</para>
///
/// <para>Thread: not shared; the ground map's worker, one file at a time.</para>
/// </summary>
public sealed class GroundFile
{
    public const string FileName = "elevation.bin";
    public const string OriginalFileName = "elevation-original.csv.gz";
    /// <summary>What was kept of a file whose middle did not read, or that was no ground file at all.</summary>
    public const string UnreadFileName = "elevation-unread.bin";

    /// <summary>Blocks more than this are put together when the file is opened.</summary>
    public const int TidyBlocks = 400;
    /// <summary>With more points than this, those on smooth ground are thinned as the file is tidied.</summary>
    public const int ThinPoints = 1_500_000;

    private const byte PointsBlock = 1, RemovedBlock = 2, ShiftBlock = 3;
    private const int BlockHead = 5, BlockTail = 4, PointsPerBlock = 50_000, NoAngle = 20_000;
    private const long TailM = 65_536;
    private static readonly byte[] Magic = "AOWGRND\u0001"u8.ToArray();

    private readonly string _dir, _path;
    private long _good;      // the length that read: the next block goes here
    private int _blocks;

    private GroundFile(string dir) { _dir = dir; _path = Path.Combine(dir, FileName); }

    /// <summary>Points in the file, those taken out again not among them, and the last session's number.</summary>
    public int Count { get; private set; }
    public ushort LastSource { get; private set; }

    /// <summary>Whether a folder holds ground points of either kind.</summary>
    public static bool Exists(string dir) =>
        File.Exists(Path.Combine(dir, FileName)) || File.Exists(Path.Combine(dir, ElevationLogService.FileName));

    /// <summary>Opens a field's ground and gives every point in it, and every known height shift. With
    /// <paramref name="readOnly"/> nothing on the disk is touched, an <c>elevation.csv</c> only read.</summary>
    public static GroundFile Open(string dir, double antennaHeight, Action<TerrainPoint> point, Action<ushort, double> shift,
        bool readOnly = false)
    {
        var f = new GroundFile(dir);
        string csv = Path.Combine(dir, ElevationLogService.FileName);
        if (!readOnly && File.Exists(csv)) f.TakeIn(csv, antennaHeight);
        f.Read(point, shift, readOnly);
        if (readOnly && File.Exists(csv))
        {
            foreach (var p in FromRows(ElevationLogService.Read(dir, antennaHeight), f.LastSource)) f.Give(p, point);
        }
        else if (!readOnly && f._blocks > TidyBlocks) f.Tidy();
        return f;
    }

    private void Give(in TerrainPoint p, Action<TerrainPoint> point)
    {
        Count++;
        LastSource = Math.Max(LastSource, p.Source);
        point(p);
    }

    /// <summary>A point as the file keeps it: place and height to 1 cm, angles to 0.1°.</summary>
    public static TerrainPoint Rounded(in TerrainPoint p) => new(Math.Round(p.E, 2), Math.Round(p.N, 2), Math.Round(p.Up, 2),
        Rad(Tenths(p.HeadingRad * 180 / Math.PI)), Deg(Tenths(p.RollDeg)), Deg(Tenths(p.PitchDeg)), p.Source);

    /// <summary>The elevation log's rows as points: RTK fixed rows only, a run of rows a source of its own, broken where a
    /// row is further than <see cref="RunBreakM"/> from the one before, a pitch only from a row that has one.</summary>
    public static IEnumerable<TerrainPoint> FromRows(IReadOnlyList<ElevationLogService.GroundSample> rows, ushort lastSource = 0)
    {
        int run = lastSource + 1;
        double lastE = double.NaN, lastN = double.NaN;
        foreach (var s in rows)
        {
            double de = s.Easting - lastE, dn = s.Northing - lastN;
            if (de * de + dn * dn > RunBreakM * RunBreakM) run++;
            lastE = s.Easting; lastN = s.Northing;
            if (s.FixQuality != 4 || !double.IsFinite(s.Easting + s.Northing + s.Elevation)) continue;
            yield return Rounded(new TerrainPoint(s.Easting, s.Northing, s.Elevation, s.Heading * Math.PI / 180.0,
                s.Roll, s.Older ? double.NaN : s.Pitch, (ushort)Math.Min(run, ushort.MaxValue - 1)));
        }
    }

    /// <summary>A row further than this from the one before is another session's, or logging was paused: a source of its
    /// own, so a day's height offset is not read as a slope.</summary>
    public const double RunBreakM = 20.0;

    /// <summary>Adds what a drive changed, in one write that is on the disk when this returns. The points taken out are the
    /// file's own (<see cref="GroundRepair.Removed"/>).</summary>
    public void Append(IReadOnlyList<TerrainPoint> points, IReadOnlyList<TerrainPoint> removed, (ushort Source, double Metres)? shift)
    {
        using var all = new MemoryStream();
        int blocks = 0;
        for (int k = 0; k < points.Count; k += PointsPerBlock)
        {
            WriteBlock(all, PointsBlock, Encode(points, k, Math.Min(PointsPerBlock, points.Count - k), true));
            blocks++;
        }
        // after the points: one of them may be among those taken out again
        if (removed.Count > 0) { WriteBlock(all, RemovedBlock, Encode(removed, 0, removed.Count, false)); blocks++; }
        if (shift is { } s) { WriteBlock(all, ShiftBlock, EncodeShift(s.Source, s.Metres)); blocks++; }
        if (blocks == 0) return;

        using (var file = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            if (_good < Magic.Length) { file.SetLength(0); file.Write(Magic); _good = Magic.Length; }
            else if (file.Length != _good) file.SetLength(_good);
            file.Position = _good;
            file.Write(all.GetBuffer(), 0, (int)all.Length);
            file.Flush(true);
            _good = file.Length;
        }
        _blocks += blocks;
        Count += points.Count - removed.Count;
        foreach (var p in points) LastSource = Math.Max(LastSource, p.Source);
    }

    private void Read(Action<TerrainPoint> point, Action<ushort, double> shift, bool readOnly)
    {
        if (!File.Exists(_path)) return;
        byte[] bytes;
        // an export may read while the worker writes: a block half written is left out
        using (var from = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var all = new MemoryStream())
        {
            from.CopyTo(all);
            bytes = all.ToArray();
        }
        if (bytes.Length >= Magic.Length && bytes.AsSpan(0, Magic.Length - 1).SequenceEqual(Magic.AsSpan(0, Magic.Length - 1))
            && bytes[Magic.Length - 1] > Magic[^1])
            throw new InvalidDataException("The ground file is of a newer version of the app");
        if (bytes.Length < Magic.Length || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            if (bytes.Length >= Magic.Length && !readOnly) File.WriteAllBytes(Path.Combine(_dir, UnreadFileName), bytes);
            return;
        }

        // first what reads and what was taken out again, then the points
        var blocks = new List<(byte Type, int At, int Length)>();
        int at = Magic.Length;
        while (at + BlockHead + BlockTail <= bytes.Length)
        {
            int length = BitConverter.ToInt32(bytes, at + 1);
            if (length < 0 || length > bytes.Length - at - BlockHead - BlockTail) break;
            uint sum = BitConverter.ToUInt32(bytes, at + BlockHead + length);
            if (Crc32.Compute(bytes.AsSpan(at, BlockHead + length)) != sum) break;
            blocks.Add((bytes[at], at + BlockHead, length));
            at += BlockHead + length + BlockTail;
        }
        _good = at;
        _blocks = blocks.Count;
        // more than one save's worth does not read: a fault of the disk, not a power cut. It is kept
        if (bytes.Length - at > TailM && !readOnly) File.WriteAllBytes(Path.Combine(_dir, UnreadFileName), bytes);

        var gone = new Dictionary<(int, int, int, ushort), int>();   // the last block that took the point out
        for (int b = 0; b < blocks.Count; b++)
            if (blocks[b].Type == RemovedBlock)
                foreach (var p in Decode(bytes, blocks[b].At, blocks[b].Length, false)) gone[KeyOf(p)] = b;
        for (int b = 0; b < blocks.Count; b++)
        {
            var (type, start, length) = blocks[b];
            if (type == ShiftBlock)
            {
                var (source, metres) = DecodeShift(bytes, start, length);
                LastSource = Math.Max(LastSource, source);
                shift(source, metres);
            }
            if (type != PointsBlock) continue;
            foreach (var p in Decode(bytes, start, length, true))
            {
                LastSource = Math.Max(LastSource, p.Source);
                if (gone.TryGetValue(KeyOf(p), out int by) && by > b) continue;
                Give(p, point);
            }
        }
    }

    private static (int, int, int, ushort) KeyOf(in TerrainPoint p) => (Cm(p.E), Cm(p.N), Cm(p.Up), p.Source);

    /// <summary>The same ground in few large blocks, what was taken out left out for good.</summary>
    private void Tidy()
    {
        var points = new List<TerrainPoint>(Count);
        var shifts = new Dictionary<ushort, double>();
        var now = new GroundFile(_dir);
        now.Read(points.Add, (s, m) => shifts[s] = m, false);
        if (points.Count > ThinPoints) points = Thin(points);
        WriteWhole(points, shifts);
    }

    private void WriteWhole(List<TerrainPoint> points, Dictionary<ushort, double> shifts)
    {
        string aside = FileName + ".new";
        File.Delete(Path.Combine(_dir, aside));
        var w = new GroundFile(_dir, aside);
        // no session has more than one shift, and a file with none needs its header all the same
        w.Append(points, [], null);
        foreach (var (s, m) in shifts) w.Append([], [], (s, m));
        if (w._good == 0) return;
        File.Move(w._path, _path, overwrite: true);
        (_good, _blocks, Count, LastSource) = (w._good, w._blocks, points.Count, Math.Max(LastSource, w.LastSource));
    }

    private GroundFile(string dir, string name) { _dir = dir; _path = Path.Combine(dir, name); }

    /// <summary>On smooth ground every other point goes: the tractor's readings and heights either side say the same.</summary>
    internal static List<TerrainPoint> Thin(List<TerrainPoint> points)
    {
        var kept = new List<TerrainPoint>(points.Count);
        for (int k = 0; k < points.Count; k++)
        {
            if (k > 0 && k + 1 < points.Count && kept[^1].Equals(points[k - 1]) && Between(points[k - 1], points[k], points[k + 1]))
                continue;
            kept.Add(points[k]);
        }
        return kept;
    }

    private static bool Between(in TerrainPoint a, in TerrainPoint p, in TerrainPoint b)
    {
        if (a.Source != p.Source || b.Source != p.Source) return false;
        double e = b.E - a.E, n = b.N - a.N, d2 = e * e + n * n;
        if (d2 > 1.6 * 1.6 || d2 < 0.01) return false;
        double t = ((p.E - a.E) * e + (p.N - a.N) * n) / d2;
        if (t is < 0.2 or > 0.8 || Math.Abs(a.Up + t * (b.Up - a.Up) - p.Up) > 0.011) return false;
        static bool Near(double x, double y) => double.IsNaN(x) ? double.IsNaN(y) : Math.Abs(x - y) <= 0.51;
        static double Turn(double x, double y) => Math.Abs(Math.IEEERemainder(x - y, 2 * Math.PI)) * 180 / Math.PI;
        return Near(a.RollDeg, p.RollDeg) && Near(b.RollDeg, p.RollDeg) && Near(a.PitchDeg, p.PitchDeg) && Near(b.PitchDeg, p.PitchDeg)
            && Turn(a.HeadingRad, p.HeadingRad) <= 0.51 && Turn(b.HeadingRad, p.HeadingRad) <= 0.51;
    }

    // elevation.csv's points and the file's own into one new file, put in its place whole; then the csv is put away
    private void TakeIn(string csv, double antennaHeight)
    {
        string original = Path.Combine(_dir, OriginalFileName);
        for (int k = 2; File.Exists(original); k++) original = Path.Combine(_dir, $"elevation-original_{k}.csv.gz");

        var points = new List<TerrainPoint>();
        var shifts = new Dictionary<ushort, double>();
        var own = new GroundFile(_dir);
        own.Read(points.Add, (s, m) => shifts[s] = m, false);
        // a stop after the points went in and before the csv was put away left both: its points are not taken twice
        var known = new HashSet<(int, int, int)>();
        foreach (var p in points) known.Add((Cm(p.E), Cm(p.N), Cm(p.Up)));
        int before = points.Count;
        foreach (var p in FromRows(ElevationLogService.Read(_dir, antennaHeight), own.LastSource))
            if (!known.Contains((Cm(p.E), Cm(p.N), Cm(p.Up)))) points.Add(p);
        if (points.Count > before)
        {
            WriteWhole(points, shifts);
            var check = new GroundFile(_dir);
            check.Read(_ => { }, (_, _) => { }, false);
            if (check.Count != points.Count) throw new IOException("The ground file did not read back as it was written");
        }
        using (var from = File.OpenRead(csv))
        using (var to = File.Create(original + ".new"))
        {
            using (var zip = new GZipStream(to, CompressionLevel.Optimal, leaveOpen: true)) from.CopyTo(zip);
            to.Flush(true);
        }
        File.Move(original + ".new", original);
        File.Delete(csv);
        _good = _blocks = Count = 0;
        LastSource = 0;
    }

    // --- blocks ---

    private static void WriteBlock(Stream to, byte type, byte[] payload)
    {
        var b = new byte[BlockHead + payload.Length + BlockTail];
        b[0] = type;
        BitConverter.TryWriteBytes(b.AsSpan(1), payload.Length);
        payload.CopyTo(b, BlockHead);
        BitConverter.TryWriteBytes(b.AsSpan(BlockHead + payload.Length), Crc32.Compute(b.AsSpan(0, BlockHead + payload.Length)));
        to.Write(b);
    }

    private static int Cm(double metres) => (int)Math.Round(metres * 100);
    private static int Tenths(double degrees) =>
        double.IsFinite(degrees) && Math.Abs(degrees) < 1000 ? (int)Math.Round(degrees * 10) : NoAngle;
    private static double Deg(int tenths) => tenths == NoAngle ? double.NaN : tenths / 10.0;
    private static double Rad(int tenths) => Deg(tenths) * Math.PI / 180;

    // column by column (each kind of number packs best among its own), the place as the change of the step from point to
    // point: next to nothing on a straight pass
    private static byte[] Encode(IReadOnlyList<TerrainPoint> points, int from, int count, bool angles)
    {
        using var raw = new MemoryStream();
        Number(raw, count);
        Column(p => p.Source, 1);
        Column(p => Cm(p.E), 2);
        Column(p => Cm(p.N), 2);
        Column(p => Cm(p.Up), 1);
        if (angles)
        {
            Column(p => Tenths(p.HeadingRad * 180 / Math.PI), 1);
            Column(p => Tenths(p.RollDeg), 1);
            Column(p => Tenths(p.PitchDeg), 1);
        }
        using var packed = new MemoryStream();
        using (var z = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw.GetBuffer(), 0, (int)raw.Length);
        return packed.ToArray();

        void Column(Func<TerrainPoint, int> of, int order)
        {
            int last = 0, step = 0;
            for (int k = from; k < from + count; k++)
            {
                int v = of(points[k]), d = v - last;
                Number(raw, order == 2 ? d - step : d);
                last = v; step = d;
            }
        }
    }

    private static List<TerrainPoint> Decode(byte[] bytes, int at, int length, bool angles)
    {
        using var z = new DeflateStream(new MemoryStream(bytes, at, length), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var b = raw.GetBuffer().AsSpan(0, (int)raw.Length);
        int k = 0, count = Number(b, ref k);
        if (count < 0 || count > b.Length) throw new InvalidDataException("A block of the ground file holds no points");
        var columns = new int[angles ? 7 : 4][];
        for (int c = 0; c < columns.Length; c++)
        {
            var column = columns[c] = new int[count];
            int last = 0, step = 0;
            for (int i = 0; i < count; i++)
            {
                int d = Number(b, ref k);
                if (c is 1 or 2) d += step;
                step = d;
                column[i] = last += d;
            }
        }
        var points = new List<TerrainPoint>(count);
        for (int i = 0; i < count; i++)
            points.Add(new TerrainPoint(columns[1][i] / 100.0, columns[2][i] / 100.0, columns[3][i] / 100.0,
                angles ? Rad(columns[4][i]) : double.NaN, angles ? Deg(columns[5][i]) : double.NaN,
                angles ? Deg(columns[6][i]) : double.NaN, (ushort)columns[0][i]));
        return points;
    }

    private static byte[] EncodeShift(ushort source, double metres)
    {
        using var raw = new MemoryStream();
        Number(raw, source);
        Number(raw, (int)Math.Round(metres * 1000));
        return raw.ToArray();
    }

    private static (ushort, double) DecodeShift(byte[] bytes, int at, int length)
    {
        int k = 0;
        var b = bytes.AsSpan(at, length);
        return ((ushort)Number(b, ref k), Number(b, ref k) / 1000.0);
    }

    // a whole number, small ones in one byte, either sign
    private static void Number(Stream to, int value)
    {
        uint v = (uint)((value << 1) ^ (value >> 31));
        for (; v >= 0x80; v >>= 7) to.WriteByte((byte)(v | 0x80));
        to.WriteByte((byte)v);
    }

    private static int Number(ReadOnlySpan<byte> b, ref int k)
    {
        uint v = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (k >= b.Length || shift > 28) throw new InvalidDataException("A block of the ground file ends in the middle of a number");
            byte x = b[k++];
            v |= (uint)(x & 0x7F) << shift;
            if (x < 0x80) return (int)(v >> 1) ^ -(int)(v & 1);
        }
    }
}
