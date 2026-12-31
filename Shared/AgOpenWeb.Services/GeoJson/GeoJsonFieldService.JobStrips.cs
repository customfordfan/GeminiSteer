// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.GeoJson;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Fields;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.GeoJson;

/// <summary>One row's path as a job keeps it: the points, the pass it belongs to (the <see cref="Run"/> and the pass's
/// number in it), and the implement's rows as they were set.</summary>
public sealed record JobStrip(
    string Run, int Pass, int Row, int Rows, double Spacing, int RowsPerSection, double Right, double Ahead,
    IReadOnlyList<Vec3> Points);

// A job's strips: where each row of the implement really ran while its section was on, in the job's own folder
// (strips.geojsonl). One GeoJSON feature a line, only ever added to, so a pass costs its own lines however long the job
// is, and a power cut costs at most the line it cut. Docs/FIELD_FILE_FORMATS.md has it.
public static partial class GeoJsonFieldService
{
    public const string JobStripsFileName = "strips.geojsonl";

    private const int StripDecimals = 9; // 0.1 mm

    public static string JobStripsPath(string fieldDirectory, string taskName) =>
        Path.Combine(JobJsonService.JobDirectory(fieldDirectory, taskName), JobStripsFileName);

    public static bool HasJobStrips(string fieldDirectory, string taskName) =>
        new FileInfo(JobStripsPath(fieldDirectory, taskName)) is { Exists: true, Length: > 0 };

    public static void DeleteJobStrips(string fieldDirectory, string taskName) =>
        File.Delete(JobStripsPath(fieldDirectory, taskName));

    public static void AppendJobStrips(string fieldDirectory, string taskName, IReadOnlyList<JobStrip> strips)
    {
        if (strips.Count == 0) return;
        var geo = CachedProjectionOfField(fieldDirectory);
        var sb = new StringBuilder();
        foreach (var strip in strips)
            sb.Append(JsonSerializer.Serialize(FeatureOf(strip, geo))).Append('\n');

        using var fs = new FileStream(JobStripsPath(fieldDirectory, taskName), FileMode.OpenOrCreate, FileAccess.ReadWrite);
        if (fs.Length > 0)
        {   // a line a power cut left unfinished is closed, so it takes no other with it
            fs.Position = fs.Length - 1;
            if (fs.ReadByte() != '\n') sb.Insert(0, '\n');
        }
        fs.Position = fs.Length;
        fs.Write(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static object FeatureOf(JobStrip s, Projection geo) => new
    {
        type = "Feature",
        properties = new
        {
            run = s.Run, pass = s.Pass, row = s.Row, rows = s.Rows, spacing = s.Spacing,
            rowsPerSection = s.RowsPerSection, right = s.Right, ahead = s.Ahead,
        },
        geometry = new
        {
            type = GeoJsonTypes.LineString,
            coordinates = geo.ToGeoJsonCoordinates(s.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList())
                .Select(c => new[] { Math.Round(c[0], StripDecimals), Math.Round(c[1], StripDecimals) }),
        },
    };

    /// <summary>
    /// A job's strips as rows to guide by; none when it has none. The strips of one implement are one row set, whatever
    /// days they were made on, and their passes are numbered in the order they were driven. A line that does not read is
    /// left out.
    /// </summary>
    public static List<TrackModel> LoadJobRows(string fieldDirectory, string taskName)
    {
        var rows = new List<TrackModel>();
        var path = JobStripsPath(fieldDirectory, taskName);
        if (!File.Exists(path)) return rows;
        var geo = ProjectionOfField(fieldDirectory);
        var passes = new Dictionary<string, Dictionary<(string, int), int>>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            if (StripOf(line, geo) is not { } s) continue;
            var set = FormattableString.Invariant(
                $"{s.Rows} x {Math.Round(s.Spacing, 6)} m, {s.RowsPerSection} a section, {s.Right} right, {s.Ahead} ahead");
            if (!passes.TryGetValue(set, out var numbers)) passes[set] = numbers = new Dictionary<(string, int), int>();
            if (!numbers.TryGetValue((s.Run, s.Pass), out var pass)) numbers[(s.Run, s.Pass)] = pass = numbers.Count + 1;
            rows.Add(TrackModel.FromRow(
                FormattableString.Invariant($"{taskName} P{pass} R{s.Row + 1}"),
                CurveProcessing.CalculateHeadings(s.Points.ToList()),
                new RowMetadata(set, taskName, s.Spacing, pass, s.Row, s.Rows)));
        }
        return rows;
    }

    private static JobStrip? StripOf(string line, Projection geo)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var p = doc.RootElement.GetProperty("properties");
            var points = geo.FromGeoJsonCoordinatesVec3(
                ParseCoordArray(doc.RootElement.GetProperty("geometry").GetProperty("coordinates")));
            int rows = p.GetProperty("rows").GetInt32(), row = p.GetProperty("row").GetInt32();
            double spacing = p.GetProperty("spacing").GetDouble();
            if (points.Count < 2 || rows < 1 || row < 0 || row >= rows || !(spacing > 0)) return null;
            return new JobStrip(p.GetProperty("run").GetString() ?? "", p.GetProperty("pass").GetInt32(), row, rows, spacing,
                p.GetProperty("rowsPerSection").GetInt32(), p.GetProperty("right").GetDouble(),
                p.GetProperty("ahead").GetDouble(), points);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
