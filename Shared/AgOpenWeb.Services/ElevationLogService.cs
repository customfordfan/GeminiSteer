// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services;

/// <summary>
/// Reads a field's <c>elevation.csv</c>: the ground's height, a row each 2.9 m, as this app logged it before its ground
/// file (<see cref="Fields.GroundFile"/>, which takes it in once), and AgOpenGPS's <c>Elevation.txt</c>, imported into it.
///
/// <para>Rows written before the <c>pitch</c> column (and AgOpenGPS's) are the antenna's place less its height straight
/// down: their <c>pitch</c> cell is empty, and <see cref="Read"/> corrects them from their own roll (pitch 0) and marks
/// them as older.</para>
///
/// <para>Thread: no state; the ground map's worker reads, the field's opening imports before it.</para>
/// </summary>
public static class ElevationLogService
{
    public const string FileName = "elevation.csv";
    public const string Header = "latitude,longitude,elevation,fixQuality,easting,northing,heading,roll,pitch";
    /// <summary>The header before the pitch column: its rows are the antenna less its height straight down.</summary>
    public const string OlderHeader = "latitude,longitude,elevation,fixQuality,easting,northing,heading,roll";

    // Plain UTF-8: a byte-order mark shows up as junk before "latitude" in some CSV tools.
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static void AppendRows(string fieldDirectory, string rows)
    {
        var path = Path.Combine(fieldDirectory, FileName);
        if (!File.Exists(path))
            File.WriteAllText(path, Header + Environment.NewLine, Utf8);
        else
            UpgradeOlderFile(path);
        File.AppendAllText(path, rows, Utf8);
    }

    /// <summary>A file begun before the pitch column gets it, empty on each of its rows (so they read as older), once,
    /// before rows with a pitch go in: one header for every row. Written aside and put in its place whole.</summary>
    private static void UpgradeOlderFile(string path)
    {
        string? first;
        using (var r = new StreamReader(path, Utf8)) first = r.ReadLine();
        if (first == null || first.Trim() != OlderHeader) return;
        string temp = path + ".new";
        using (var r = new StreamReader(path, Utf8))
        using (var w = new StreamWriter(temp, false, Utf8))
        {
            r.ReadLine();
            w.WriteLine(Header);
            string? line;
            while ((line = r.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                w.WriteLine(line.TrimEnd() + ",");
            }
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>One row, as <see cref="Header"/> names its cells.</summary>
    public static string Row(double lat, double lon, double up, int quality, double e, double n, double heading, double roll, double pitch) =>
        string.Format(CultureInfo.InvariantCulture, "{0:F9},{1:F9},{2:F3},{3},{4:F3},{5:F3},{6:F3},{7:F3},{8:F3}",
            lat, lon, up, quality, e, n, heading, roll, pitch);

    /// <summary>One point of the ground, as <see cref="Read"/> gives it. <see cref="Older"/>: the row was the antenna
    /// less its height straight down (written before the pitch column, or AgOpenGPS's), corrected here from its own roll
    /// with pitch 0 and the antenna height given, which may not be the one it was logged with.</summary>
    public readonly record struct GroundSample(
        double Latitude, double Longitude, double Elevation, int FixQuality,
        double Easting, double Northing, double Heading, double Roll, double Pitch, bool Older);

    /// <summary>The <c>pitch</c> cell of a row imported from AgOpenGPS's <c>Elevation.txt</c> (phase 8 of the passive
    /// implement steering plan): its easting and northing are AgOpenGPS's fix, already moved sideways by its roll when it
    /// read one; its elevation the antenna's less the antenna height straight down; its roll NaN when AgOpenGPS read none
    /// (88888). Its heading is in degrees, as every row's.</summary>
    public const string AgOpenGpsMark = "agopengps";

    /// <summary>The fewest older rows the test for AgOpenGPS rows imported before <see cref="AgOpenGpsMark"/> looks at.</summary>
    public const int AgOpenGpsTellRows = 20;

    /// <summary>The ground points of a field's elevation.csv, each the ground under the tractor (older rows corrected
    /// from their own roll, pitch 0, and marked); rows that do not read are left out. Empty with no file.
    ///
    /// <para>AgOpenGPS's rows (<see cref="AgOpenGpsMark"/>, and older rows imported before it, told by their headings,
    /// <see cref="LooksLikeAgOpenGps"/>) are read as AgOpenGPS wrote them: the place as it is (AgOpenGPS moved its fix
    /// sideways by the roll already: moved again, the map stood an antenna height times the roll's sine beside the ground,
    /// 0.45 m on an 8° side hill with a 3.2 m antenna), the height brought down the tilted axis, and a roll only where it
    /// read one (a file whose every roll is 0 read none: a receiver with no tilt sensor, which said "level" everywhere).
    /// The map then takes their slope from their heights alone.</para></summary>
    /// <param name="antennaHeight">The tractor's antenna height, for the older and AgOpenGPS rows only.</param>
    public static List<GroundSample> Read(string fieldDirectory, double antennaHeight)
    {
        var list = new List<GroundSample>();
        var path = Path.Combine(fieldDirectory, FileName);
        if (!File.Exists(path)) return list;
        var inv = CultureInfo.InvariantCulture;
        double h = double.IsFinite(antennaHeight) ? antennaHeight : 0;
        var older = new List<double[]>();
        var aog = new List<double[]>();
        // the order of the rows: a new row, an older one or an AgOpenGPS one, by its index in its list
        var order = new List<(int Kind, int Index)>();
        foreach (var raw in File.ReadLines(path, Utf8))
        {
            var f = raw.Trim().Split(',');
            if (f.Length < 8 || !double.TryParse(f[0], NumberStyles.Float, inv, out _)) continue;
            var v = new double[8];
            bool ok = true;
            for (int i = 0; i < 8 && ok; i++)
                ok = double.TryParse(f[i], NumberStyles.Float, inv, out v[i]);
            if (!ok) continue;
            string pitchCell = f.Length < 9 ? "" : f[8].Trim();
            if (pitchCell.Length == 0) { order.Add((1, older.Count)); older.Add(v); continue; }
            if (pitchCell == AgOpenGpsMark) { order.Add((2, aog.Count)); aog.Add(v); continue; }
            if (!double.TryParse(pitchCell, NumberStyles.Float, inv, out double pitch)) continue;   // a pitch that does not read
            order.Add((0, list.Count));
            list.Add(new GroundSample(v[0], v[1], v[2], (int)v[3], v[4], v[5], v[6], v[7], pitch, false));
        }
        if (older.Count == 0 && aog.Count == 0) return list;

        // older rows imported from AgOpenGPS before they were marked: their headings are its radians
        bool olderAreAgOpenGps = LooksLikeAgOpenGps(older);
        if (olderAreAgOpenGps)
            foreach (var v in older) { v[6] = v[6] * 180.0 / Math.PI; if (!(Math.Abs(v[7]) <= GroundPoint.MaxAngleDeg)) v[7] = double.NaN; }
        // AgOpenGPS with no tilt sensor writes 88888, or 0 on every row
        bool aogRead = aog.Any(v => double.IsFinite(v[7]) && v[7] != 0 && Math.Abs(v[7]) <= GroundPoint.MaxAngleDeg);
        bool olderAogRead = !olderAreAgOpenGps || older.Any(v => double.IsFinite(v[7]) && v[7] != 0);

        var news = list.ToArray();
        list.Clear();
        foreach (var (kind, i) in order)
        {
            if (kind == 0) { list.Add(news[i]); continue; }
            var v = kind == 1 ? older[i] : aog[i];
            bool fromAog = kind == 2 || olderAreAgOpenGps;
            if (!fromAog)
            {
                // the antenna less its height straight down: the antenna back, then down its up axis through the roll
                double roll = GroundPoint.Angle(v[7]);
                var (dE, dN, dUp) = GroundPoint.FromAntenna(v[6] * Math.PI / 180.0, roll, 0, h);
                var (glat, glon) = GroundPoint.Move(v[0], v[1], dE, dN);
                list.Add(new GroundSample(glat, glon, v[2] + h + dUp, (int)v[3], v[4] + dE, v[5] + dN, v[6], roll, 0, true));
                continue;
            }
            bool read = kind == 2 ? aogRead : olderAogRead;
            double r = read && double.IsFinite(v[7]) && Math.Abs(v[7]) <= GroundPoint.MaxAngleDeg ? v[7] : double.NaN;
            // the place is AgOpenGPS's fix (sideways by the roll already when it read one); its latitude and longitude the
            // antenna's, moved as the fix was
            var (le, ln, lu) = GroundPoint.FromAntenna(v[6] * Math.PI / 180.0, double.IsFinite(r) ? r : 0, 0, h);
            var (alat, alon) = GroundPoint.Move(v[0], v[1], le, ln);
            list.Add(new GroundSample(alat, alon, v[2] + h + lu, (int)v[3], v[4], v[5], v[6], r, 0, true));
        }
        return list;
    }

    /// <summary>Older rows (an empty pitch) that AgOpenGPS wrote, imported before <see cref="AgOpenGpsMark"/>: every
    /// heading within one turn of radians, and passes driven more than one way among them (read as degrees, every one of
    /// them would point within 6.3° of north). At least <see cref="AgOpenGpsTellRows"/> rows.</summary>
    public static bool LooksLikeAgOpenGps(IReadOnlyList<double[]> older)
    {
        if (older.Count < AgOpenGpsTellRows) return false;
        bool north = false, south = false, east = false, west = false;
        foreach (var v in older)
        {
            double hd = v[6];
            if (!(hd >= 0 && hd <= 2 * Math.PI + 0.001)) return false;
            double c = Math.Cos(hd), sn = Math.Sin(hd);
            north |= c > 0.5; south |= c < -0.5; east |= sn > 0.5; west |= sn < -0.5;
        }
        return (north && south) || (east && west);
    }

    /// <summary>
    /// Import AgOpenGPS's Elevation.txt (field metadata lines, then a
    /// "Latitude,Longitude,Elevation,Quality,Easting,Northing,Heading,Roll" header and rows in
    /// that order) into elevation.csv, then delete it. Each row is marked <see cref="AgOpenGpsMark"/>, its heading (AgOpenGPS's
    /// radians) written in degrees and a roll of none (88888) as NaN. AgOpenGPS writes its easting and northing with
    /// thousands separators ("N2": 1,234.56), so a row with a coordinate past 999.99 m has more than eight cells: its
    /// pieces are joined again (left out before: every row more than a kilometre from the field's origin).
    /// </summary>
    public static void ImportAgOpenGpsFile(string fieldDirectory)
    {
        var path = Path.Combine(fieldDirectory, "Elevation.txt");
        if (!File.Exists(path))
            return;
        var lines = File.ReadAllLines(path);
        int header = Array.FindIndex(lines, l => l.TrimStart().StartsWith("Latitude,", StringComparison.OrdinalIgnoreCase));
        var text = new StringBuilder();
        if (header >= 0)
            foreach (var line in lines.Skip(header + 1))
                if (AgOpenGpsRow(line.Trim()) is { } row) text.Append(row).Append(Environment.NewLine);
        if (text.Length > 0)
            AppendRows(fieldDirectory, text.ToString());
        File.Delete(path);
    }

    /// <summary>One row of AgOpenGPS's Elevation.txt as an elevation.csv row marked <see cref="AgOpenGpsMark"/>; null
    /// when it does not read.</summary>
    internal static string? AgOpenGpsRow(string line)
    {
        var inv = CultureInfo.InvariantCulture;
        var f = line.Split(',');
        if (f.Length < 8) return null;
        // latitude, longitude, elevation, quality; then the easting and the northing, each its "N2" pieces (a piece
        // with the decimal point ends it); then heading and roll
        var cells = new List<string>(8) { f[0], f[1], f[2], f[3] };
        int k = 4;
        for (int coord = 0; coord < 2; coord++)
        {
            var b = new StringBuilder();
            while (k < f.Length - 2)
            {
                string piece = f[k++].Trim();
                if (b.Length > 0 && !(piece.Length >= 3 && piece.Take(3).All(char.IsDigit))) return null;
                b.Append(piece);
                if (piece.Contains('.')) break;
            }
            cells.Add(b.ToString());
        }
        if (k != f.Length - 2) return null;
        cells.Add(f[k]); cells.Add(f[k + 1]);
        var v = new double[8];
        for (int i = 0; i < 8; i++)
            if (!double.TryParse(cells[i], NumberStyles.Float, inv, out v[i])) return null;
        double roll = Math.Abs(v[7]) <= GroundPoint.MaxAngleDeg ? v[7] : double.NaN;
        return string.Format(inv, "{0},{1},{2},{3},{4},{5},{6:0.###},{7},{8}",
            cells[0], cells[1], cells[2], cells[3], v[4].ToString("R", inv), v[5].ToString("R", inv),
            v[6] * 180.0 / Math.PI, double.IsFinite(roll) ? roll.ToString("R", inv) : "NaN", AgOpenGpsMark);
    }
}
