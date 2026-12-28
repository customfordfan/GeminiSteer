// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.IO.Compression;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Fields;

namespace AgOpenWeb.Services.Tests;

/// <summary>A field's ground points on the disk (elevation.bin): small, only ever added to, and whole after a power
/// cut.</summary>
[TestFixture]
public class GroundFileTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp() =>
        _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "aow-ground-" + Guid.NewGuid().ToString("N"))).FullName;

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string Bin => Path.Combine(_dir, GroundFile.FileName);

    private (GroundFile File, List<TerrainPoint> Points, Dictionary<ushort, double> Shifts) Open(bool readOnly = false)
    {
        var points = new List<TerrainPoint>();
        var shifts = new Dictionary<ushort, double>();
        return (GroundFile.Open(_dir, 3, points.Add, (s, m) => shifts[s] = m, readOnly), points, shifts);
    }

    // a pass as a tractor drives it: a point every 2 feet, a hand's width of wander, the noise of a receiver and an IMU
    private static List<TerrainPoint> Pass(int count, ushort source, double e = 100, int seed = 1)
    {
        var r = new Random(seed);
        double Noise(double size) => (r.NextDouble() - 0.5) * 2 * size;
        var list = new List<TerrainPoint>(count);
        for (int k = 0; k < count; k++)
            list.Add(GroundFile.Rounded(new TerrainPoint(e + 0.05 * Math.Sin(k / 30.0) + Noise(0.01), -500 + k * 0.625 + Noise(0.05),
                250 + 3 * Math.Sin(k / 60.0) + Noise(0.015), 0.005 * Math.Sin(k / 25.0), 2 * Math.Sin(k / 80.0) + Noise(0.2),
                Math.Cos(k / 60.0) + Noise(0.2), source)));
        return list;
    }

    [Test]
    public void Points_a_shift_and_what_was_taken_out_come_back_as_they_were()
    {
        var a = Pass(300, 1);
        var b = Pass(200, 2, 106, 2);
        b[7] = b[7] with { RollDeg = double.NaN, PitchDeg = double.NaN };
        var (file, _, _) = Open();
        file.Append(a, [], null);
        file.Append(b, a.GetRange(50, 20), (2, 0.037));
        a.RemoveRange(50, 20);
        var (again, points, shifts) = Open();
        Assert.That(points, Is.EqualTo(a.Concat(b)));
        Assert.That(shifts, Is.EqualTo(new Dictionary<ushort, double> { [2] = 0.037 }));
        Assert.That((again.Count, again.LastSource), Is.EqualTo((480, (ushort)2)));
    }

    [Test]
    public void A_season_of_points_saved_every_10_seconds_is_a_tenth_of_what_the_csv_was()
    {
        var (file, _, _) = Open();
        var points = Pass(20_000, 1);
        for (int k = 0; k < points.Count; k += 40) file.Append(points.GetRange(k, 40), [], null);
        long asDriven = new FileInfo(Bin).Length;
        var (_, back, _) = Open();   // opened again: put together
        Assert.That(back, Is.EqualTo(points));
        long tidied = new FileInfo(Bin).Length;
        TestContext.Out.WriteLine($"{(double)asDriven / points.Count:F1} bytes a point as driven, {(double)tidied / points.Count:F1} once tidied");
        Assert.That(tidied, Is.LessThan(points.Count * 9));
        Assert.That(Open().Points, Is.EqualTo(points), "the tidied file reads the same");
    }

    [Test]
    public void A_power_cut_anywhere_in_a_save_loses_that_save_only()
    {
        var first = Pass(60, 1);
        var second = Pass(40, 1, 106, 2);
        var (file, _, _) = Open();
        file.Append(first, [], null);
        long good = new FileInfo(Bin).Length;
        file.Append(second, [], null);
        var whole = File.ReadAllBytes(Bin);
        for (long cut = good; cut < whole.Length; cut += 7)
        {
            File.WriteAllBytes(Bin, whole[..(int)cut]);
            var (after, points, _) = Open();
            Assert.That(points, Is.EqualTo(first), $"cut at {cut}");
            after.Append(second, [], null);
            Assert.That(Open().Points, Is.EqualTo(first.Concat(second)), $"cut at {cut}, then driven on");
        }
        // the length there, the bytes not yet: a power cut on many disks
        File.WriteAllBytes(Bin, whole[..(int)good].Concat(new byte[whole.Length - good]).ToArray());
        Assert.That(Open().Points, Is.EqualTo(first));
    }

    private void WriteCsv(string pitch = "0.500", int quality = 4)
    {
        var sb = new StringBuilder(ElevationLogService.Header).Append('\n');
        for (int k = 0; k < 100; k++)
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "38.0,-8.0,{0:F3},{1},{2:F3},{3:F3},90.0,1.500,{4}",
                100 + k * 0.01, quality, k * 2.9, k < 50 ? 0 : 60, pitch));
        File.WriteAllText(Path.Combine(_dir, ElevationLogService.FileName), sb.ToString());
    }

    [Test]
    public void An_elevation_csv_is_taken_in_once_and_the_original_is_kept()
    {
        WriteCsv();
        string csv = Path.Combine(_dir, ElevationLogService.FileName);
        string text = File.ReadAllText(csv);
        var expected = GroundFile.FromRows(ElevationLogService.Read(_dir, 3)).ToList();
        Assert.That(Open(readOnly: true).Points, Is.EqualTo(expected));
        Assert.That(File.Exists(Bin), Is.False, "only looked at");

        var (file, points, _) = Open();
        Assert.That(points, Is.EqualTo(expected));
        Assert.That(points.Select(p => p.Source).Distinct(), Is.EqualTo(new ushort[] { 1, 2 }), "a run of rows a source of its own");
        Assert.That(file.LastSource, Is.EqualTo(2));
        Assert.That(File.Exists(csv), Is.False);
        using (var zip = new StreamReader(new GZipStream(File.OpenRead(Path.Combine(_dir, GroundFile.OriginalFileName)), CompressionMode.Decompress)))
            Assert.That(zip.ReadToEnd(), Is.EqualTo(text));
        Assert.That(Open().Points, Is.EqualTo(expected));

        // stopped after the points went in, before the csv was put away
        File.WriteAllText(csv, text);
        Assert.That(Open().Points, Is.EqualTo(expected), "not taken twice");
    }

    [Test]
    public void Rows_not_RTK_fixed_are_not_taken()
    {
        WriteCsv(quality: 5);
        Assert.That(Open().Points, Is.Empty);
        Assert.That(Open().Points, Is.Empty);
    }

    [Test]
    public void A_file_of_a_newer_version_is_refused_and_left_alone()
    {
        Open().File.Append(Pass(10, 1), [], null);
        var bytes = File.ReadAllBytes(Bin);
        bytes[7] = 2;
        File.WriteAllBytes(Bin, bytes);
        Assert.Throws<InvalidDataException>(() => Open());
        Assert.That(File.ReadAllBytes(Bin), Is.EqualTo(bytes));
    }

    [Test]
    public void Thinning_leaves_a_terrace_whole_and_halves_smooth_ground()
    {
        var smooth = Enumerable.Range(0, 400).Select(k => new TerrainPoint(0, k * 0.61, 10 + k * 0.01, 0, 1, 0.9, 1)).ToList();
        Assert.That(GroundFile.Thin(smooth), Has.Count.EqualTo(200).Within(2));
        var terrace = Enumerable.Range(0, 60).Select(k => new TerrainPoint(0, k * 0.61, Math.Sin(k * 0.3), 0, 1, 15 * Math.Cos(k * 0.3), 1)).ToList();
        Assert.That(GroundFile.Thin(terrace), Has.Count.GreaterThan(55));
    }

    [Test]
    public void The_export_is_the_table_the_app_read_before()
    {
        var points = Pass(50, 1);
        Assert.That(GroundExport.Csv(_dir, null, 3), Is.Null);
        Open().File.Append(points, [], null);
        var plane = new LocalPlane(new Wgs84(45, -93), new SharedFieldProperties());
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        File.WriteAllText(Path.Combine(other, ElevationLogService.FileName), GroundExport.Csv(_dir, plane, 3));
        var rows = ElevationLogService.Read(other, 3);
        Assert.That(rows, Has.Count.EqualTo(50));
        Assert.That(GroundFile.FromRows(rows), Is.EqualTo(points).Using<TerrainPoint>((a, b) =>
            Math.Abs(a.E - b.E) < 1e-6 && Math.Abs(a.N - b.N) < 1e-6 && Math.Abs(a.Up - b.Up) < 1e-6 && Math.Abs(a.RollDeg - b.RollDeg) < 1e-6));
        Assert.That(rows[0].Latitude, Is.EqualTo(45).Within(0.01));
        Assert.That(rows[0].Longitude, Is.EqualTo(-93).Within(0.01));
    }
}
