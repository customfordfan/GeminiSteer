// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace AgOpenWeb.Models.HandTests;

/// <summary>What a test needs that the operator sets himself: the app checks it, never switches it.</summary>
public enum HandTestNeed
{
    /// <summary>The app's simulator on.</summary>
    Simulator,
    /// <summary>A real receiver's positions, the simulator off.</summary>
    RealGps,
    /// <summary>A real receiver with RTK fixed.</summary>
    Rtk,
}

/// <summary>
/// An obstacle drawn in a test's copy of a field: its corners (field metres, east and north of the field's origin) or
/// a circle (a tree), its level and what the pass does at it. <see cref="Name"/> is only for the operator.
/// </summary>
public sealed record HandTestObstacle(string Name, IReadOnlyList<(double E, double N)> Points, ObstacleCircle? Circle,
    ObstacleLevel Level, ObstacleAction At);

/// <summary>Where the simulator is put for a test: a point in field metres (east, north of the field's origin) and the
/// way it faces, degrees from north, clockwise, as the heading the app shows.</summary>
public readonly record struct HandTestStart(double E, double N, double Heading);

/// <summary>The U-turn skip mode, as the skip mode button cycles it (<c>MainViewModel.UTurnSkipMode</c>'s numbers).</summary>
public enum HandTestSkipMode
{
    /// <summary>Normal: the next pass is the rows count over.</summary>
    Normal = 0,
    /// <summary>Alternative: the skips alternate, out and back.</summary>
    Alternative = 1,
    /// <summary>Ignore worked tracks: the snake, passes painted are passed over.</summary>
    IgnoreWorked = 2,
}

/// <summary>The U-turn skip a test sets in its copy of a field: the mode and the rows (0 to 9; the two skip modes skip
/// at least one row, as the skip button gives them).</summary>
public readonly record struct HandTestSkip(HandTestSkipMode Mode, int Rows)
{
    public const int MaxRows = 9;

    /// <summary>The mode as the skip mode button names it.</summary>
    public string ModeText => Mode switch
    {
        HandTestSkipMode.Alternative => "Alternative",
        HandTestSkipMode.IgnoreWorked => "Ignore worked tracks",
        _ => "Normal",
    };

    /// <summary>How the operator reads it: the mode and the rows.</summary>
    public string Text => string.Create(CultureInfo.InvariantCulture, $"{ModeText} with {Rows} {(Rows == 1 ? "row" : "rows")}");

    /// <summary>The name a pack gives the mode.</summary>
    public string ModeName => Mode switch
    {
        HandTestSkipMode.Alternative => "alternative",
        HandTestSkipMode.IgnoreWorked => "ignoreWorked",
        _ => "normal",
    };
}

/// <summary>A track drawn in a test's copy of a field: two points are an AB line, more a curve through them.</summary>
public sealed record HandTestTrack(string Name, IReadOnlyList<(double E, double N)> Points);

/// <summary>
/// What the app prepares for a hand test (pack version 2, fork only, Docs/HAND_TESTS.md), shown to the operator
/// first and done when he says so:
/// <list type="bullet">
/// <item>checks what the test needs (<see cref="Needs"/>), which the operator sets himself;</item>
/// <item>loads the vehicle and tool profiles (<see cref="Vehicle"/>, <see cref="Tool"/>), put back when the test ends;</item>
/// <item>opens a field (<see cref="Field"/>), or a copy of it made for the tests (<see cref="Copy"/>): the copy is made
/// once, from the field, with the test's obstacles and tracks drawn in it. Nothing is ever drawn in a real field;</item>
/// <item>chooses a track by its name (<see cref="Track"/>);</item>
/// <item>starts a new job in the copy, so nothing is painted (<see cref="NewJob"/>), and sets the U-turn skip in it
/// (<see cref="Skip"/>): only in a copy, so a real field's jobs and skip are never written;</item>
/// <item>puts the simulator at the test's start, standing (<see cref="Start"/>).</item>
/// </list>
/// It never turns on AutoSteer, sections, Bench or Free Drive, never switches the simulator, and deletes nothing.
/// </summary>
public sealed record HandTestSetup(
    IReadOnlyList<HandTestNeed> Needs,
    string Vehicle,
    string Tool,
    string Field,
    string Copy,
    IReadOnlyList<HandTestObstacle> Obstacles,
    IReadOnlyList<HandTestTrack> Tracks,
    string Track)
{
    public const int MaxObstacles = 20;
    public const int MaxTracks = 10;
    public const int MaxObstaclePoints = 500;
    public const int MaxTrackPoints = 2000;
    public const int MaxName = 80;

    /// <summary>Where the simulator is put, standing, once the field is open and the track chosen; null to leave it.</summary>
    public HandTestStart? Start { get; init; }

    /// <summary>The copy is opened with a new job at every Prepare, so the test starts with nothing painted (the jobs
    /// before it are kept). Only with a <see cref="Copy"/>.</summary>
    public bool NewJob { get; init; }

    /// <summary>The U-turn skip set in the copy once it is open; null to leave it. Only with a <see cref="Copy"/>.</summary>
    public HandTestSkip? Skip { get; init; }

    /// <summary>The farthest a point may be from the field's origin, metres.</summary>
    public const double MaxReach = 50_000;

    /// <summary>Nothing for the app to do but check what the test needs.</summary>
    public bool OpensNothing => Vehicle.Length == 0 && Tool.Length == 0 && Field.Length == 0 && Track.Length == 0 && Start is null;

    /// <summary>Whether <paramref name="other"/> prepares the same: every value and every point, in order (a record
    /// compares its lists by reference, so two packs read from the same words are not equal by it).</summary>
    public bool SameAs(HandTestSetup other)
    {
        if (Vehicle != other.Vehicle || Tool != other.Tool || Field != other.Field || Copy != other.Copy || Track != other.Track
            || Start != other.Start || NewJob != other.NewJob || Skip != other.Skip
            || !Needs.SequenceEqual(other.Needs) || Obstacles.Count != other.Obstacles.Count || Tracks.Count != other.Tracks.Count)
            return false;
        for (int i = 0; i < Obstacles.Count; i++)
        {
            HandTestObstacle a = Obstacles[i], b = other.Obstacles[i];
            if (a.Name != b.Name || a.Circle != b.Circle || a.Level != b.Level || a.At != b.At || !a.Points.SequenceEqual(b.Points))
                return false;
        }
        for (int i = 0; i < Tracks.Count; i++)
            if (Tracks[i].Name != other.Tracks[i].Name || !Tracks[i].Points.SequenceEqual(other.Tracks[i].Points)) return false;
        return true;
    }

    /// <summary>The field the test runs in: the copy when there is one, else the field itself, or "".</summary>
    public string FieldToOpen => Copy.Length > 0 ? Copy : Field;

    /// <summary>
    /// What this setup would write in a field that only a copy may have (a new job, the U-turn skip, obstacles,
    /// tracks), when it has no <see cref="Copy"/>; null when it has a copy or writes none of them. The pack reader
    /// refuses such a setup, and the app that prepares it asks again: a setup can be made without the reader.
    /// </summary>
    public string? NeedsACopyFor =>
        Copy.Length > 0 ? null
        : NewJob ? "a new job"
        : Skip is not null ? "the U-turn skip"
        : Obstacles is { Count: > 0 } ? "obstacles"
        : Tracks is { Count: > 0 } ? "tracks"
        : null;

    /// <summary>
    /// Read a test's <c>setup</c>. Returns the setup or why it is refused (after <c>Test N: </c>).
    /// </summary>
    internal static (HandTestSetup? Setup, string? Refusal) Read(JsonElement s)
    {
        var inv = CultureInfo.InvariantCulture;
        if (s.ValueKind != JsonValueKind.Object) return (null, "its setup is not a setup");
        if (Unknown(s, SetupKeys) is { } key)
            return (null, $"its setup asks for something this AgOpenWeb does not do ({key}): update it, or leave that out");

        var needs = new List<HandTestNeed>();
        if (s.TryGetProperty("needs", out var ns))
        {
            if (ns.ValueKind != JsonValueKind.Array) return (null, "its needs are not a list");
            foreach (var n in ns.EnumerateArray())
            {
                HandTestNeed? need = n.ValueKind == JsonValueKind.String ? n.GetString() switch
                {
                    "simulator" => HandTestNeed.Simulator,
                    "realGps" => HandTestNeed.RealGps,
                    "rtk" => HandTestNeed.Rtk,
                    _ => null,
                } : null;
                if (need is null) return (null, "it needs something this app does not know (simulator, realGps or rtk)");
                if (!needs.Contains(need.Value)) needs.Add(need.Value);
            }
            if (needs.Contains(HandTestNeed.Simulator) && needs.Count > 1)
                return (null, "it needs the simulator and a real receiver at once");
        }

        if (!Name(s, "vehicle", out var vehicle)) return (null, "its vehicle profile name is not a name");
        if (!Name(s, "tool", out var tool)) return (null, "its tool profile name is not a name");
        if (!Name(s, "track", out var track)) return (null, "its track name is not a name");
        if (!FieldName(s, "field", out var field)) return (null, "its field is not a field name");
        if (!FieldName(s, "copy", out var copy)) return (null, "its copy is not a field name");
        if (copy.Length > 0 && field.Length == 0) return (null, "a copy needs the field it is made from");
        if (copy.Length > 0 && string.Equals(copy, field, StringComparison.OrdinalIgnoreCase))
            return (null, "its copy has the field's own name");
        if (track.Length > 0 && field.Length == 0) return (null, "a track needs a field");

        HandTestStart? start = null;
        if (s.TryGetProperty("start", out var st) && st.ValueKind != JsonValueKind.Null)
        {
            if (!Numbers(st, 3, out var sn) || !Near(sn[0], sn[1]) || sn[2] < 0 || sn[2] > 360)
                return (null, "its start is not [east, north, heading] with a heading of 0 to 360 degrees");
            if (field.Length == 0) return (null, "a start needs a field");
            if (!needs.Contains(HandTestNeed.Simulator)) return (null, "a start is for the simulator: it needs the simulator (needs)");
            start = new HandTestStart(sn[0], sn[1], sn[2] == 360 ? 0 : sn[2]);
        }

        var obstacles = new List<HandTestObstacle>();
        if (s.TryGetProperty("obstacles", out var os))
        {
            if (os.ValueKind != JsonValueKind.Array) return (null, "its obstacles are not a list");
            if (os.GetArrayLength() > MaxObstacles) return (null, string.Create(inv, $"more than {MaxObstacles} obstacles"));
            foreach (var o in os.EnumerateArray())
            {
                int k = obstacles.Count + 1;
                string At(string what) => string.Create(inv, $"obstacle {k} {what}");
                if (o.ValueKind != JsonValueKind.Object) return (null, At("is not an obstacle"));
                if (Unknown(o, ObstacleKeys) is { } okey)
                    return (null, At($"asks for something this AgOpenWeb does not do ({okey})"));
                if (!Name(o, "name", out var name)) return (null, At("has a name that is not a name"));
                var level = ObstacleLevel.Hard;
                if (o.TryGetProperty("level", out var lv))
                {
                    if (ObstacleLevelNames.Parse(lv.ValueKind == JsonValueKind.String ? lv.GetString() : null) is not { } l)
                        return (null, At("has a level that is not soft, low or hard"));
                    level = l;
                }
                var at = ObstacleAction.Turn;
                if (o.TryGetProperty("at", out var av))
                {
                    if (ObstacleActionNames.Parse(av.ValueKind == JsonValueKind.String ? av.GetString() : null) is not { } a)
                        return (null, At("says what to do at it in a way this app does not know (turn, goRound or driveThrough)"));
                    at = a;
                }
                ObstacleCircle? circle = null;
                IReadOnlyList<(double, double)> points = Array.Empty<(double, double)>();
                bool hasCircle = o.TryGetProperty("circle", out var c), hasPoints = o.TryGetProperty("points", out var ps);
                if (hasCircle == hasPoints) return (null, At("needs its points or a circle, one of the two"));
                if (hasCircle)
                {
                    if (!Numbers(c, 3, out var cn) || !Near(cn[0], cn[1]) || !ObstacleCircle.IsValidDiameter(cn[2]))
                        return (null, At(string.Create(inv,
                            $"has a circle that is not [east, north, diameter] with a diameter of {ObstacleCircle.MinDiameter} to {ObstacleCircle.MaxDiameter} m")));
                    circle = new ObstacleCircle(cn[0], cn[1], cn[2]);
                }
                else
                {
                    if (!Points(ps, 3, MaxObstaclePoints, out var p))
                        return (null, At(string.Create(inv, $"needs 3 to {MaxObstaclePoints} points, each [east, north] in metres")));
                    points = p;
                }
                obstacles.Add(new HandTestObstacle(name.Length > 0 ? name : string.Create(inv, $"Obstacle {k}"), points, circle, level, at));
            }
        }

        var tracks = new List<HandTestTrack>();
        if (s.TryGetProperty("tracks", out var ts))
        {
            if (ts.ValueKind != JsonValueKind.Array) return (null, "its tracks are not a list");
            if (ts.GetArrayLength() > MaxTracks) return (null, string.Create(inv, $"more than {MaxTracks} tracks"));
            foreach (var t in ts.EnumerateArray())
            {
                int k = tracks.Count + 1;
                if (t.ValueKind != JsonValueKind.Object || !Name(t, "name", out var name) || name.Length == 0)
                    return (null, string.Create(inv, $"track {k} has no name"));
                if (Unknown(t, TrackKeys) is { } tkey)
                    return (null, $"track {name} asks for something this AgOpenWeb does not do ({tkey})");
                if (tracks.Any(x => x.Name == name)) return (null, $"two tracks are named {name}");
                if (!t.TryGetProperty("points", out var ps) || !Points(ps, 2, MaxTrackPoints, out var p))
                    return (null, string.Create(inv, $"track {name} needs 2 to {MaxTrackPoints} points, each [east, north] in metres"));
                tracks.Add(new HandTestTrack(name, p));
            }
        }
        if ((obstacles.Count > 0 || tracks.Count > 0) && copy.Length == 0)
            return (null, "obstacles and tracks are drawn only in a copy of the field (copy)");

        bool newJob = false;
        if (s.TryGetProperty("job", out var jb) && jb.ValueKind != JsonValueKind.Null)
        {
            if (jb.ValueKind != JsonValueKind.String || jb.GetString() != "new") return (null, "its job is not \"new\"");
            if (copy.Length == 0) return (null, "a new job is started only in a copy of the field (copy)");
            newJob = true;
        }

        HandTestSkip? skip = null;
        if (s.TryGetProperty("skip", out var sk) && sk.ValueKind != JsonValueKind.Null)
        {
            const string NotASkip = "its skip is not {mode, rows}: normal, alternative or ignoreWorked, with 0 to 9 rows";
            if (sk.ValueKind != JsonValueKind.Object) return (null, NotASkip);
            if (Unknown(sk, SkipKeys) is { } skey) return (null, $"its skip asks for something this AgOpenWeb does not do ({skey})");
            HandTestSkipMode? mode = sk.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() switch
            {
                "normal" => HandTestSkipMode.Normal,
                "alternative" => HandTestSkipMode.Alternative,
                "ignoreWorked" => HandTestSkipMode.IgnoreWorked,
                _ => null,
            } : null;
            if (mode is null || !sk.TryGetProperty("rows", out var r) || r.ValueKind != JsonValueKind.Number
                || !r.TryGetInt32(out var rows) || rows < 0 || rows > HandTestSkip.MaxRows)
                return (null, NotASkip);
            if (mode != HandTestSkipMode.Normal && rows == 0)
                return (null, "its skip mode skips at least 1 row, as the skip button gives it");
            if (copy.Length == 0) return (null, "the U-turn skip is set only in a copy of the field (copy)");
            skip = new HandTestSkip(mode.Value, rows);
        }

        return (new HandTestSetup(needs, vehicle, tool, field, copy, obstacles, tracks, track)
        {
            Start = start, NewJob = newJob, Skip = skip,
        }, null);
    }

    // Every key a setup, an obstacle and a track may have. A key this app does not know is refused, not left alone:
    // it would be something a later app prepares, and the steps would say it was done.
    private static readonly string[] SetupKeys =
        { "needs", "vehicle", "tool", "field", "copy", "obstacles", "tracks", "track", "start", "job", "skip" };
    private static readonly string[] SkipKeys = { "mode", "rows" };
    private static readonly string[] ObstacleKeys = { "name", "points", "circle", "level", "at" };
    private static readonly string[] TrackKeys = { "name", "points" };

    private static string? Unknown(JsonElement o, string[] known)
    {
        foreach (var p in o.EnumerateObject())
            if (Array.IndexOf(known, p.Name) < 0) return p.Name.Length > 40 ? p.Name[..40] : p.Name;
        return null;
    }

    // A profile or track name: absent is "", one that is not text or is too long is refused.
    private static bool Name(JsonElement o, string key, out string value)
    {
        value = "";
        if (!o.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String) return false;
        value = (el.GetString() ?? "").Trim();
        return value.Length <= MaxName && value.IndexOfAny(new[] { '\t', '\r', '\n', '|' }) < 0;
    }

    // A field name the app could make a folder of (FieldNames' rule), or "".
    private static bool FieldName(JsonElement o, string key, out string value)
    {
        if (!Name(o, key, out value)) return false;
        if (value.Length == 0) return true;
        if (!FieldNames.TryCheck(value, out var checkedName, out _) || checkedName != value) return false;
        return value != "." && value != "..";
    }

    private static bool Numbers(JsonElement a, int count, out double[] values)
    {
        values = new double[count];
        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != count) return false;
        int i = 0;
        foreach (var v in a.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d) || !double.IsFinite(d)) return false;
            values[i++] = d;
        }
        return true;
    }

    private static bool Near(double e, double n) => Math.Abs(e) <= MaxReach && Math.Abs(n) <= MaxReach;

    private static bool Points(JsonElement a, int min, int max, out IReadOnlyList<(double, double)> points)
    {
        points = Array.Empty<(double, double)>();
        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < min || a.GetArrayLength() > max) return false;
        var list = new List<(double, double)>();
        foreach (var p in a.EnumerateArray())
        {
            if (!Numbers(p, 2, out var v) || !Near(v[0], v[1])) return false;
            list.Add((v[0], v[1]));
        }
        points = list;
        return true;
    }
}
