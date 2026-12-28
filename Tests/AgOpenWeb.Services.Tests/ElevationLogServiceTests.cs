// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services;

namespace AgOpenWeb.Services.Tests;

/// <summary>Reading elevation.csv, this app's log before its ground file and AgOpenGPS's imported into it, and the ground
/// under the tractor from its antenna, its roll and its pitch.</summary>
[TestFixture]
public class ElevationLogServiceTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-elev-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    private string Csv => Path.Combine(_dir, ElevationLogService.FileName);

    [Test]
    public void AgOpenGPS_ElevationTxt_IsImportedThenDeleted()
    {
        File.WriteAllLines(Path.Combine(_dir, "Elevation.txt"), new[]
        {
            "2025-June-15 10:30:00 AM", "$FieldDir", "Elevation", "$Offsets", "0,0", "Convergence", "0", "StartFix", "32.5,-87.1",
            "Latitude,Longitude,Elevation,Quality,Easting,Northing,Heading,Roll",
            "32.5000000,-87.1000000,97.000,4,0.000,0.000,0.000,0.000",
            "32.6000000,-87.2000000,98.000,4,10.000,10.000,0.000,0.000",
        });

        ElevationLogService.ImportAgOpenGpsFile(_dir);

        Assert.That(File.Exists(Path.Combine(_dir, "Elevation.txt")), Is.False);
        var lines = File.ReadAllLines(Csv);
        Assert.That(lines, Has.Length.EqualTo(3));
        Assert.That(lines[0], Is.EqualTo(ElevationLogService.Header));
        Assert.That(lines[1], Does.EndWith(",0,0," + ElevationLogService.AgOpenGpsMark), "marked as AgOpenGPS's");
        var read = ElevationLogService.Read(_dir, 3.0);
        Assert.That(read, Has.Count.EqualTo(2));
        Assert.That(read.All(p => p.Older), Is.True);
        Assert.That(read[0].Elevation, Is.EqualTo(97.0).Within(1e-9), "level ground: the row as it was");
    }

    [Test]
    public void An_older_row_is_read_with_the_correction_from_its_own_roll()
    {
        // logged as the antenna less its height straight down, tilted 8° right heading north
        const double h = 3.2;
        File.WriteAllLines(Csv, new[]
        {
            ElevationLogService.OlderHeader,
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"52.0000000,5.0000000,{100 - h:F3},4,50.000,60.000,0.000,8.000"),
        });
        var p = ElevationLogService.Read(_dir, h).Single();
        Assert.That(p.Older, Is.True);
        Assert.That(p.Pitch, Is.EqualTo(0));
        double r = 8 * Math.PI / 180;
        Assert.That(p.Easting, Is.EqualTo(50 - h * Math.Sin(r)).Within(1e-6));
        Assert.That(p.Northing, Is.EqualTo(60).Within(1e-6));
        Assert.That(p.Elevation, Is.EqualTo(100 - h * Math.Cos(r)).Within(1e-6));
        Assert.That(p.Longitude, Is.LessThan(5.0), "moved west with it");
    }

    /// <summary>The phase 1 gate: a tractor standing on a side hill, its wheels on the ground and its antenna along the
    /// ground's own normal, the roll and the pitch read off the slope as an inclinometer would. Every point logged lands
    /// on the ground under the tractor within 2 cm, across and along, and in height, at every heading.</summary>
    [Test]
    public void Side_hill_points_land_under_the_wheels_within_2_cm()
    {
        const double h = 3.2;
        var read = new System.Collections.Generic.List<(double E, double N, double Up)>();
        var expected = new System.Collections.Generic.List<(double E, double N, double Up)>();
        int k = 0;
        foreach (double slopeDeg in new[] { 4.0, 8.0, 12.0 })
        foreach (double downhillDeg in new[] { 0.0, 70.0, 200.0 })
        foreach (double headingDeg in new[] { 0.0, 45.0, 90.0, 135.0, 180.0, 225.0, 270.0, 315.0 })
        {
            double s = slopeDeg * Math.PI / 180, d = downhillDeg * Math.PI / 180, th = headingDeg * Math.PI / 180;
            // the ground's normal leans to the downhill side
            var nrm = (E: Math.Sin(s) * Math.Sin(d), N: Math.Sin(s) * Math.Cos(d), U: Math.Cos(s));
            // the tractor's forward axis: its heading laid on the slope
            var f = (E: Math.Sin(th), N: Math.Cos(th), U: 0.0);
            double fn = f.E * nrm.E + f.N * nrm.N;
            var F = Norm((f.E - fn * nrm.E, f.N - fn * nrm.N, -fn * nrm.U));
            // right = forward x up
            var R = Norm((F.N * nrm.U - F.U * nrm.N, F.U * nrm.E - F.E * nrm.U, F.E * nrm.N - F.N * nrm.E));
            double pitchDeg = Math.Asin(F.U) * 180 / Math.PI;      // nose up +
            double rollDeg = -Math.Asin(R.U) * 180 / Math.PI;      // right side down +

            // the ground point, 30 m apart each, and the antenna on its normal
            double gE = 30.0 * k, gN = 7.0 * k, gUp = 100 + 0.5 * k;
            k++;
            double aE = gE + h * nrm.E, aN = gN + h * nrm.N, aUp = gUp + h * nrm.U;
            var (dE, dN, dUp) = GroundPoint.FromAntenna(th, rollDeg, pitchDeg, h);
            read.Add((aE + dE, aN + dN, aUp + dUp));
            expected.Add((gE, gN, gUp));
        }

        for (int i = 0; i < read.Count; i++)
        {
            var p = read[i];
            var x = expected[i];
            Assert.That(Math.Sqrt((p.E - x.E) * (p.E - x.E) + (p.N - x.N) * (p.N - x.N)),
                Is.LessThan(0.02), $"point {i}: across and along");
            Assert.That(Math.Abs(p.Up - x.Up), Is.LessThan(0.02), $"point {i}: height");
        }

        // the antenna less its height straight down was off by 0.45 m across at 8°
        var straightDown = h * Math.Sin(8 * Math.PI / 180);
        Assert.That(straightDown, Is.GreaterThan(0.4));
    }

    private static (double E, double N, double U) Norm((double E, double N, double U) v)
    {
        double l = Math.Sqrt(v.E * v.E + v.N * v.N + v.U * v.U);
        return (v.E / l, v.N / l, v.U / l);
    }
    // Phase 8 of the passive implement steering plan (T, 9 Dec 2026): AgOpenGPS's elevation files must cost the map nothing.
    // AgOpenGPS (Position.designer.cs) writes its fix already moved sideways by the roll, the antenna's altitude less the
    // antenna height straight down, the heading in radians ("N3") and the IMU's roll (88888 with none), its easting and
    // northing with thousands separators ("N2").

    private static string[] AgOpenGpsFile(params string[] rows) => new[]
    {
        "2026-December-09 10:00:00 AM", "$FieldDir", "Elevation", "$Offsets", "0,0", "Convergence", "0", "StartFix", "45,-93",
        "Latitude,Longitude,Elevation,Quality,Easting,Northing,Heading,Roll",
    }.Concat(rows).ToArray();

    [Test]
    public void AgOpenGPS_rows_are_marked_their_heading_in_degrees_and_no_roll_is_none()
    {
        File.WriteAllLines(Path.Combine(_dir, "Elevation.txt"), AgOpenGpsFile(
            "45.0000000,-93.0000000,97.000,4,10.00,20.00,1.571,2.5",
            "45.0000000,-93.0000000,97.000,4,13.00,20.00,3.142,88888"));
        ElevationLogService.ImportAgOpenGpsFile(_dir);
        var lines = File.ReadAllLines(Csv);
        Assert.That(lines[1], Is.EqualTo("45.0000000,-93.0000000,97.000,4,10,20,90.012,2.5,agopengps"));
        Assert.That(lines[2], Is.EqualTo("45.0000000,-93.0000000,97.000,4,13,20,180.023,NaN,agopengps"));
    }

    [Test]
    public void AgOpenGPS_rows_past_a_kilometre_are_kept()
    {
        File.WriteAllLines(Path.Combine(_dir, "Elevation.txt"), AgOpenGpsFile(
            "45.0000000,-93.0000000,97.000,4,-1,234.56,12,345.67,0.000,1.0",
            "45.0000000,-93.0000000,97.000,4,999.99,1,000.00,0.000,1.0"));
        ElevationLogService.ImportAgOpenGpsFile(_dir);
        var read = ElevationLogService.Read(_dir, 3.0);
        Assert.That(read, Has.Count.EqualTo(2), "every row more than a kilometre out was left out before");
        Assert.That(read[0].Easting, Is.EqualTo(-1234.56));
        Assert.That(read[0].Northing, Is.EqualTo(12345.67));
        Assert.That(read[1].Easting, Is.EqualTo(999.99));
        Assert.That(read[1].Northing, Is.EqualTo(1000.0));
    }

    [Test]
    public void An_AgOpenGPS_row_on_a_side_hill_is_not_moved_sideways_a_second_time()
    {
        // heading east (π/2), right side down 8°, the antenna 3.2 m up: AgOpenGPS moved its fix 0.445 m left (north)
        // already, from the antenna at (100, 0) to (100, 0.445)
        double h = 3.2, roll = 8;
        double side = h * Math.Sin(roll * Math.PI / 180);
        string row = $"45.0000000,-93.0000000,{(50 + h - h).ToString(CultureInfo.InvariantCulture)},4,100.00," +
            $"{side.ToString("0.00", CultureInfo.InvariantCulture)},{(Math.PI / 2).ToString("0.000", CultureInfo.InvariantCulture)},8";
        File.WriteAllLines(Path.Combine(_dir, "Elevation.txt"), AgOpenGpsFile(row));
        ElevationLogService.ImportAgOpenGpsFile(_dir);
        var p = ElevationLogService.Read(_dir, h).Single();
        Assert.That(p.Easting, Is.EqualTo(100).Within(0.01));
        Assert.That(p.Northing, Is.EqualTo(side).Within(0.01), "AgOpenGPS's place, not moved again");
        Assert.That(p.Heading, Is.EqualTo(90).Within(0.05), "degrees");
        Assert.That(p.Roll, Is.EqualTo(8));
        Assert.That(p.Elevation, Is.EqualTo(50 + h - h * Math.Cos(roll * Math.PI / 180)).Within(1e-3),
            "the antenna less its height down the tilted axis");
        Assert.That(p.Older, Is.True, "no pitch: the map takes none");
    }

    [Test]
    public void An_AgOpenGPS_file_whose_every_roll_is_0_read_no_roll()
    {
        File.WriteAllLines(Path.Combine(_dir, "Elevation.txt"), AgOpenGpsFile(
            "45.0000000,-93.0000000,97.000,4,10.00,20.00,0.000,0",
            "45.0000000,-93.0000000,97.000,4,13.00,20.00,0.000,0"));
        ElevationLogService.ImportAgOpenGpsFile(_dir);
        Assert.That(ElevationLogService.Read(_dir, 3).All(p => double.IsNaN(p.Roll)), Is.True,
            "a receiver with no tilt sensor said level everywhere: the map takes the slope from the heights");
    }

    private void OlderRows(Func<int, double> heading)
    {
        var rows = new List<string> { ElevationLogService.OlderHeader };
        for (int i = 0; i < 30; i++)
            rows.Add($"45.0000000,-93.0000000,97.000,4,{i * 3}.00,0.00,{heading(i).ToString("0.000", CultureInfo.InvariantCulture)},2");
        File.WriteAllLines(Csv, rows);
    }

    [Test]
    public void AgOpenGPS_rows_imported_before_they_were_marked_are_told_by_their_headings()
    {
        OlderRows(i => i < 15 ? 1.571 : 4.712);   // east, then back west: radians
        var read = ElevationLogService.Read(_dir, 3.0);
        Assert.That(read[0].Heading, Is.EqualTo(90).Within(0.05));
        Assert.That(read[0].Northing, Is.EqualTo(0), "AgOpenGPS's place, not moved again");
    }

    [Test]
    public void This_apps_older_rows_are_still_read_as_before()
    {
        OlderRows(i => i < 15 ? 90 : 270);   // degrees
        var read = ElevationLogService.Read(_dir, 3.0);
        Assert.That(read[0].Heading, Is.EqualTo(90));
        Assert.That(read[0].Northing, Is.EqualTo(3.0 * Math.Sin(2 * Math.PI / 180)).Within(1e-6),
            "the antenna's place, moved down its axis (left, north, of a tractor going east leaning right)");
    }
}
