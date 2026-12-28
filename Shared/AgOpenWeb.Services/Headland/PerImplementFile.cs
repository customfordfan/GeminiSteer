// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Headland;
using AgOpenWeb.Services.YouTurn;

namespace AgOpenWeb.Services.Headland;

/// <summary>One implement's headland in a field, as the field's own files hold a headland: the Field Builder's
/// segments (<c>HeadlandSegments.json</c>, plane metres), the headland line (<c>field.geojson</c>'s
/// <c>headland-line</c>, here in plane metres) and its distance. None of either is "no headland".</summary>
public sealed record ImplementHeadland(List<HeadlandSegment> Segments, List<Vec3>? Line, double Distance)
{
    public bool IsNone => Segments.Count == 0 && (Line == null || Line.Count == 0);
}

/// <summary>
/// <c>PerImplement.json</c> in a field's folder (fork only): what each implement (tool profile, by name) keeps of
/// its own in the field, and which implement's the field's own files hold now (<c>fieldHolds</c>). Read and
/// written by <see cref="PerImplementService"/>; moved with the field (<c>GeoJsonFieldService.MoveField</c>)
/// and copied with its headland (<c>FieldCopyService</c>).
/// <code>
/// { "fieldHolds": "Drill 3 m",
///   "implements": { "Drill 3 m": {
///     "headland": { "segments": [...], "line": [[e, n, heading], ...], "distance": 18 },
///     "uTurnSkip": { "mode": 2, "rows": 1 },
///     "chosenLine": "A+ 15:45" } } }
/// </code>
/// <c>chosenLine</c> null is no line chosen; a key that is not there is nothing kept yet.
/// Names are matched ignoring case, as profile files are on Windows. What this build does not read (another key of
/// an implement, of the file) is written back as it was.
/// </summary>
public static class PerImplementFile
{
    public const string FileName = "PerImplement.json";

    private const string HoldsKey = "fieldHolds";
    private const string ImplementsKey = "implements";
    private const string HeadlandKey = "headland";
    private const string SkipKey = "uTurnSkip";
    private const string LineKey = "chosenLine";

    /// <summary>The field's chosen line, one name in the field's folder (<c>MainViewModel</c>'s last used track,
    /// #148).</summary>
    public const string ChosenLineFileName = "ActiveTrack.txt";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static bool Exists(string fieldDirectory) => File.Exists(Path.Combine(fieldDirectory, FileName));

    /// <summary>The file's content; an empty one when there is none. Null when it is there and does not read:
    /// nothing is then written over it.</summary>
    public static JsonObject? Load(string fieldDirectory)
    {
        var path = Path.Combine(fieldDirectory, FileName);
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Save(string fieldDirectory, JsonObject root) =>
        File.WriteAllText(Path.Combine(fieldDirectory, FileName), root.ToJsonString(Indented));

    /// <summary>The implement whose headland the field's own files hold, or null when not known (a field from
    /// before, from AgOpenGPS, or this extra switched off).</summary>
    public static string? Holder(JsonObject root) =>
        root[HoldsKey] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    public static void SetHolder(JsonObject root, string implement) => root[HoldsKey] = implement;

    /// <summary>The field's own files are no implement's in particular (the extra switched off with the field open).</summary>
    public static void ForgetHolder(JsonObject root) => root.Remove(HoldsKey);

    /// <summary>
    /// The implement's own headland in the field, or null when it has none of its own yet, or one that does not read
    /// whole (segments or points that are not there or do not read): put in the field it would take the place of the
    /// headland in use with less, an empty one where the segments did not read (Sourcery on fork #480). It is then
    /// kept anew from the field's files at the next switch, as for an implement with none of its own.
    /// </summary>
    public static ImplementHeadland? Headland(JsonObject root, string implement)
    {
        if (Implement(root, implement, create: false)?[HeadlandKey] is not JsonObject h) return null;
        if (h["segments"] is not JsonArray a) return null;
        var segments = HeadlandSegmentFileService.Deserialize(a.ToJsonString());
        if (segments.Count != a.Count) return null; // a list that does not read is read as none
        List<Vec3>? line = null;
        if (h["line"] is JsonArray l)
        {
            line = Points(l);
            if (line.Count != l.Count) return null;
        }
        else if (h["line"] != null) return null;
        double distance = h["distance"] is JsonValue d && d.TryGetValue<double>(out var x) && double.IsFinite(x) ? x : 0;
        return new ImplementHeadland(segments, line, distance);
    }

    /// <summary>The implement's own headland set; what this build does not read of it (another key) is kept
    /// (Sourcery on fork #480).</summary>
    public static void SetHeadland(JsonObject root, string implement, ImplementHeadland headland)
    {
        var o = Implement(root, implement, create: true)!;
        if (o[HeadlandKey] is not JsonObject h)
        {
            h = new JsonObject();
            o[HeadlandKey] = h;
        }
        h["segments"] = JsonNode.Parse(HeadlandSegmentFileService.Serialize(headland.Segments));
        h["line"] = headland.Line is { Count: > 0 } line ? ToArray(line) : new JsonArray();
        h["distance"] = headland.Distance;
    }

    /// <summary>The implement's own U-turn skip choice in the field, or null when it has none of its own yet.</summary>
    public static UTurnSkipFileService.Choice? Skip(JsonObject root, string implement)
    {
        if (Implement(root, implement, create: false)?[SkipKey] is not JsonObject o) return null;
        return o["mode"] is JsonValue m && m.TryGetValue<int>(out var mode)
            && o["rows"] is JsonValue r && r.TryGetValue<int>(out var rows)
            ? new UTurnSkipFileService.Choice(mode, rows).Clamped()
            : null;
    }

    public static void SetSkip(JsonObject root, string implement, UTurnSkipFileService.Choice choice)
    {
        var c = choice.Clamped();
        Implement(root, implement, create: true)![SkipKey] = new JsonObject { ["mode"] = c.Mode, ["rows"] = c.Rows };
    }

    /// <summary>The name of the implement's own chosen line in the field, or null when it has none (none kept yet,
    /// or none chosen).</summary>
    public static string? Line(JsonObject root, string implement) =>
        Implement(root, implement, create: false)?[LineKey] is JsonValue v && v.TryGetValue<string>(out var s)
            && s.Length > 0 ? s : null;

    public static void SetLine(JsonObject root, string implement, string? name) =>
        Implement(root, implement, create: true)![LineKey] = string.IsNullOrEmpty(name) ? null : JsonValue.Create(name);

    /// <summary>The implements that have a headland of their own in the field.</summary>
    public static IReadOnlyList<string> WithHeadland(JsonObject root) =>
        root[ImplementsKey] is JsonObject all
            ? all.Where(kv => kv.Value is JsonObject o && o[HeadlandKey] is JsonObject).Select(kv => kv.Key).ToList()
            : Array.Empty<string>();

    /// <summary>
    /// The field moved on its plane (Offset Fix › Move the field instead): each implement's headland moves with it,
    /// as the field's own segments do. Nothing when there is no file, or one that does not read.
    /// </summary>
    public static void Move(string fieldDirectory, double dEasting, double dNorthing)
    {
        if (MovedText(fieldDirectory, dEasting, dNorthing) is { } text)
            File.WriteAllText(Path.Combine(fieldDirectory, FileName), text);
    }

    /// <summary>The file's text after <see cref="Move"/>, written nowhere: for the field's move, which puts it in place
    /// with the field's other files. Null when there is no file, or one that does not read.</summary>
    public static string? MovedText(string fieldDirectory, double dEasting, double dNorthing)
    {
        if (!Exists(fieldDirectory) || Load(fieldDirectory) is not { } root) return null;
        if (root[ImplementsKey] is not JsonObject all) return null;
        foreach (var name in all.Select(kv => kv.Key).ToList())
        {
            if (Headland(root, name) is not { } h) continue;
            foreach (var s in h.Segments)
            {
                s.BoundaryPoints = Moved(s.BoundaryPoints, dEasting, dNorthing);
                s.OffsetPoints = Moved(s.OffsetPoints, dEasting, dNorthing);
            }
            SetHeadland(root, name, h with { Line = h.Line == null ? null : Moved(h.Line, dEasting, dNorthing) });
        }
        return root.ToJsonString(Indented);
    }

    // The implement's object, found ignoring case; made under the name given when asked to.
    private static JsonObject? Implement(JsonObject root, string implement, bool create)
    {
        if (root[ImplementsKey] is not JsonObject all)
        {
            if (!create) return null;
            all = new JsonObject();
            root[ImplementsKey] = all;
        }
        foreach (var kv in all)
            if (string.Equals(kv.Key, implement, StringComparison.OrdinalIgnoreCase) && kv.Value is JsonObject found)
                return found;
        if (!create) return null;
        var made = new JsonObject();
        all[implement] = made;
        return made;
    }

    private static List<Vec3> Moved(List<Vec3> points, double dE, double dN) =>
        points.Select(p => new Vec3(p.Easting + dE, p.Northing + dN, p.Heading)).ToList();

    private static JsonArray ToArray(List<Vec3> points)
    {
        var a = new JsonArray();
        foreach (var p in points) a.Add(new JsonArray(p.Easting, p.Northing, p.Heading));
        return a;
    }

    private static List<Vec3> Points(JsonArray a)
    {
        var points = new List<Vec3>(a.Count);
        foreach (var n in a)
            if (n is JsonArray c && c.Count >= 3
                && c[0] is JsonValue e && e.TryGetValue<double>(out var x)
                && c[1] is JsonValue no && no.TryGetValue<double>(out var y)
                && c[2] is JsonValue he && he.TryGetValue<double>(out var h))
                points.Add(new Vec3(x, y, h));
        return points;
    }
}
