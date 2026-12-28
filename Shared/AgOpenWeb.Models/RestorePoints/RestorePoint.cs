// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgOpenWeb.Models.RestorePoints;

/// <summary>Why a restore point was made. The key of each (<see cref="RestorePoint.KeyOf"/>) is written in its
/// manifest and sent to the page; keep them.</summary>
public enum RestorePointKind
{
    /// <summary>The installer's setup: one, saved, replaced and deleted only with the installer lock's PIN given;
    /// restored by anyone.</summary>
    Installer,
    /// <summary>Made by hand from File › Restore Settings.</summary>
    ByHand,
    /// <summary>Made as the Steer Wizard opens.</summary>
    BeforeSteerWizard,
    /// <summary>Made before Reset All Settings, or the Reset of a profile.</summary>
    BeforeReset,
    /// <summary>Made before another restore point is put back, so a restore can be undone.</summary>
    BeforeRestore,
    /// <summary>Made once a day, at the app's start or when the day changes.</summary>
    Daily,
}

/// <summary>A file a restore point holds: its path in the data folder (forward slashes), its SHA-256 and its size.</summary>
public sealed record RestorePointFile(string Path, string Sha256, long Bytes);

/// <summary>
/// One restore point (fork only, File › Restore Settings): a copy of the settings, every vehicle and tool profile with
/// its AutoSteer settings, and the NTRIP profiles, as they were on the disk at <see cref="When"/>. Its manifest
/// (<see cref="RestorePoint.ManifestFile"/>) names each file with its SHA-256, so a copy changed outside the app is
/// found and never put back.
/// </summary>
public sealed record RestorePointInfo(string Id, RestorePointKind Kind, DateTimeOffset When, string Vehicle, string Tool,
    IReadOnlyList<RestorePointFile> Files)
{
    /// <summary>Made by the app (before the Steer Wizard, a reset, a restore, or once a day), pruned to the newest
    /// <see cref="RestorePoint.AutomaticKept"/>.</summary>
    public bool Automatic => RestorePoint.IsAutomatic(Kind);
}

/// <summary>A setting that is not the same now as in a restore point: where it is (<see cref="What"/>: the settings,
/// a vehicle's, its AutoSteer's, a tool's, an NTRIP profile's), its name in that file, and its value now and in the
/// copy (what restoring the copy puts back). A file that is in only one of the two is one row with an empty key.</summary>
public sealed record SettingDifference(string What, string Key, string Now, string Then);

/// <summary>
/// The rules of restore points, pure: which files a point holds, its manifest, and the settings that differ between
/// a point and now (fork only; the service is <c>RestorePointService</c>).
/// </summary>
public static class RestorePoint
{
    /// <summary>The <c>format</c> a manifest names.</summary>
    public const string Format = "agopenweb-restore-point";
    /// <summary>The manifest's version this build writes and reads.</summary>
    public const int Version = 1;
    /// <summary>The manifest's name in a point's folder.</summary>
    public const string ManifestFile = "restore-point.json";
    /// <summary>The folder of the points in the data folder.</summary>
    public const string FolderName = "RestorePoints";
    /// <summary>The installer's setup's id (its folder's name): there is one.</summary>
    public const string InstallerId = "installer";
    /// <summary>The settings file, at the top of the data folder.</summary>
    public const string SettingsFile = "appsettings.json";
    /// <summary>The folders whose <c>*.json</c> files a point holds (only those at their top: not a <c>.bak</c>, a
    /// file written aside, or a damaged file put aside).</summary>
    public static readonly IReadOnlyList<string> Folders = new[] { "Vehicles", "Tools", "NtripProfiles" };

    /// <summary>The automatic points kept (the oldest deleted beyond), and those made by hand.</summary>
    public const int AutomaticKept = 30, ByHandKept = 20;
    /// <summary>The most rows of differences told (a profile with many sections differs in many lines).</summary>
    public const int MaxDifferences = 300;
    /// <summary>The longest a value is told in a difference.</summary>
    public const int MaxValueText = 80;

    public static bool IsAutomatic(RestorePointKind kind) =>
        kind is RestorePointKind.BeforeSteerWizard or RestorePointKind.BeforeReset
            or RestorePointKind.BeforeRestore or RestorePointKind.Daily;

    public static string KeyOf(RestorePointKind kind) => kind switch
    {
        RestorePointKind.Installer => "installer",
        RestorePointKind.ByHand => "byHand",
        RestorePointKind.BeforeSteerWizard => "beforeSteerWizard",
        RestorePointKind.BeforeReset => "beforeReset",
        RestorePointKind.BeforeRestore => "beforeRestore",
        _ => "daily",
    };

    public static RestorePointKind? KindOf(string? key) => key switch
    {
        "installer" => RestorePointKind.Installer,
        "byHand" => RestorePointKind.ByHand,
        "beforeSteerWizard" => RestorePointKind.BeforeSteerWizard,
        "beforeReset" => RestorePointKind.BeforeReset,
        "beforeRestore" => RestorePointKind.BeforeRestore,
        "daily" => RestorePointKind.Daily,
        _ => null,
    };

    /// <summary>An id the app makes: the installer's, or <c>yyyyMMdd-HHmmss</c> (UTC) and the kind's key, with
    /// <c>-2</c>, <c>-3</c>... when that is taken. Letters, digits and <c>-</c> only, so it is a folder's name on any
    /// system and a command's argument.</summary>
    public static bool IsGoodId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>
    /// Whether a manifest's path is one a point may hold: the settings file, or a <c>*.json</c> file at the top of one
    /// of <see cref="Folders"/>, written with forward slashes, with no other folder in it (so a manifest written by
    /// hand can never put a file anywhere else).
    /// </summary>
    public static bool IsHeldPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path == SettingsFile) return true;
        int slash = path.IndexOf('/');
        if (slash <= 0 || path.IndexOf('/', slash + 1) >= 0) return false;
        string folder = path[..slash], name = path[(slash + 1)..];
        if (!Folders.Contains(folder)) return false;
        if (name.Length <= 5 || !name.EndsWith(".json", StringComparison.Ordinal)) return false;
        if (name.StartsWith('.') || name.Contains('\\') || name.Contains(':') || name.Contains("..")) return false;
        return name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0
            && name.IndexOfAny(new[] { '<', '>', '"', '|', '?', '*' }) < 0;
    }

    private static readonly JsonSerializerOptions Out = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The manifest's text.</summary>
    public static string ToJson(RestorePointInfo p)
    {
        var files = new JsonArray();
        foreach (var f in p.Files)
            files.Add(new JsonObject { ["path"] = f.Path, ["sha256"] = f.Sha256, ["bytes"] = f.Bytes });
        var root = new JsonObject
        {
            ["format"] = Format,
            ["version"] = Version,
            ["kind"] = KeyOf(p.Kind),
            ["when"] = p.When.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["vehicle"] = p.Vehicle,
            ["tool"] = p.Tool,
            ["files"] = files,
        };
        return root.ToJsonString(Out);
    }

    /// <summary>A manifest read, every field checked, or null with why (a manifest of a later version is refused).</summary>
    public static RestorePointInfo? FromJson(string json, string id, out string? why)
    {
        why = null;
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { root = null; }
        if (root is null) { why = "the manifest does not read"; return null; }
        if ((string?)Str(root, "format") != Format) { why = "the manifest is not a restore point's"; return null; }
        if (root["version"] is not JsonValue vv || !vv.TryGetValue(out int version)) { why = "the manifest has no version"; return null; }
        if (version > Version) { why = $"the manifest is of a later version ({version})"; return null; }
        if (version < 1) { why = "the manifest's version does not read"; return null; }
        if (KindOf(Str(root, "kind")) is not { } kind) { why = "the manifest names no kind this build knows"; return null; }
        if (!DateTimeOffset.TryParse(Str(root, "when"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
        { why = "the manifest's time does not read"; return null; }
        if (root["files"] is not JsonArray arr) { why = "the manifest lists no files"; return null; }
        var files = new List<RestorePointFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in arr)
        {
            if (n is not JsonObject f) { why = "a file of the manifest does not read"; return null; }
            string? path = Str(f, "path"), sha = Str(f, "sha256");
            if (!IsHeldPath(path)) { why = $"the manifest names a file a restore point does not hold: {path}"; return null; }
            if (sha is null || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) { why = $"the manifest's hash of {path} does not read"; return null; }
            if (f["bytes"] is not JsonValue bv || !bv.TryGetValue(out long bytes) || bytes < 0) { why = $"the manifest's size of {path} does not read"; return null; }
            if (!seen.Add(path!)) { why = $"the manifest names {path} twice"; return null; }
            files.Add(new RestorePointFile(path!, sha.ToLowerInvariant(), bytes));
        }
        return new RestorePointInfo(id, kind, when, Str(root, "vehicle") ?? "", Str(root, "tool") ?? "", files);
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>What a held file is called on the page: the settings, Vehicle X, AutoSteer X, Tool X, NTRIP X.</summary>
    public static string Label(string path)
    {
        if (path == SettingsFile) return "Settings";
        int slash = path.IndexOf('/');
        string folder = slash > 0 ? path[..slash] : "", name = slash > 0 ? path[(slash + 1)..] : path;
        if (name.EndsWith(".json", StringComparison.Ordinal)) name = name[..^5];
        if (folder == "Vehicles" && name.EndsWith(".AutoSteer", StringComparison.Ordinal))
            return "AutoSteer " + name[..^".AutoSteer".Length];
        return folder switch
        {
            "Vehicles" => "Vehicle " + name,
            "Tools" => "Tool " + name,
            "NtripProfiles" => "NTRIP " + name,
            _ => name,
        };
    }

    /// <summary>A setting whose value is never told (a password, a key): the page shows that it differs, not what it is.</summary>
    public static bool IsHidden(string key)
    {
        var k = key.ToLowerInvariant();
        return k.Contains("password") || k.Contains("secret") || k.Contains("token") || k.Contains("apikey")
            || k.EndsWith("pin", StringComparison.Ordinal);
    }

    /// <summary>
    /// Adds the settings of one file that differ between now and the copy, at most <paramref name="max"/> rows in all
    /// (the count of those left out is the answer). A file only now (made since: restoring leaves it) or only in the copy
    /// (restoring puts it back) is one row; a file that does not read as JSON is one row too, when the two texts differ.
    /// </summary>
    public static int AddDifferences(List<SettingDifference> into, string path, string? nowJson, string? thenJson, int max)
    {
        string what = Label(path);
        if (nowJson is null && thenJson is null) return 0;
        if (nowJson is null) return Add(into, max, new SettingDifference(what, "", "not there now", "put back"));
        if (thenJson is null) return Add(into, max, new SettingDifference(what, "", "made since", "left as it is"));
        if (nowJson == thenJson) return 0;
        var now = Flatten(nowJson);
        var then = Flatten(thenJson);
        if (now is null || then is null)
            return Add(into, max, new SettingDifference(what, "", now is null ? "does not read" : "differs", then is null ? "does not read" : "differs"));
        int left = 0;
        foreach (var (key, thenValue) in then)
        {
            now.TryGetValue(key, out var nowValue);
            if (nowValue == thenValue) continue;
            left += Add(into, max, Row(what, key, nowValue ?? "not there", thenValue));
        }
        foreach (var (key, nowValue) in now)
            if (!then.ContainsKey(key)) left += Add(into, max, Row(what, key, nowValue, "not there"));
        return left;
    }

    private static SettingDifference Row(string what, string key, string now, string then) =>
        IsHidden(key)
            ? new SettingDifference(what, key, "(hidden)", "(hidden, differs)")
            : new SettingDifference(what, key, Cut(now), Cut(then));

    private static int Add(List<SettingDifference> into, int max, SettingDifference row)
    {
        if (into.Count >= max) return 1;
        into.Add(row);
        return 0;
    }

    private static string Cut(string s) => s.Length <= MaxValueText ? s : s[..(MaxValueText - 1)] + "…";

    /// <summary>Every value of a JSON text by its path (<c>A.B</c>, <c>A[2].C</c>), in the order of the text, or null
    /// when it does not read.</summary>
    public static Dictionary<string, string>? Flatten(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return null; }
        var into = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(root, "", into);
        return into;
    }

    private static void Walk(JsonNode? node, string path, Dictionary<string, string> into)
    {
        switch (node)
        {
            case JsonObject o:
                if (o.Count == 0) { into[path] = "{}"; return; }
                foreach (var (k, v) in o) Walk(v, path.Length == 0 ? k : path + "." + k, into);
                return;
            case JsonArray a:
                if (a.Count == 0) { into[path] = "[]"; return; }
                for (int i = 0; i < a.Count; i++) Walk(a[i], path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]", into);
                return;
            case JsonValue v:
                into[path] = v.TryGetValue(out string? s) ? s : v.ToJsonString();
                return;
            default:
                into[path] = "null";
                return;
        }
    }
}
