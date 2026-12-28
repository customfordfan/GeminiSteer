// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgOpenWeb.Services.Update;

/// <summary>The two places a new version is published: the rolling "beta" release and a "stable"
/// release the owner publishes on purpose.</summary>
public enum UpdateChannel { Beta, Stable }

/// <summary>How the release on a channel compares with the version running now.</summary>
public enum UpdateRelation
{
    /// <summary>Nothing is published on the channel (no release of that name yet).</summary>
    NotPublished,
    /// <summary>The release is the version running now.</summary>
    Same,
    /// <summary>The release has changes this version does not have.</summary>
    Newer,
    /// <summary>This version already has everything in the release.</summary>
    Older,
    /// <summary>Another line of work (a build from a branch): not newer, not older.</summary>
    Different,
    /// <summary>The release could not be asked about (no network, GitHub refused).</summary>
    Failed,
}

/// <summary>What a published release offers for Windows.</summary>
public sealed record UpdateRelease(string Tag, string Name, string Commit, string PublishedAt,
    string AssetUrl, long AssetSize, string Sha256);

/// <summary>
/// The pure rules of the update button: which release is on which channel, how a build's own
/// version names its commit, how GitHub's comparison reads, and how a download is judged and
/// unpacked. No network, no process: every rule here is tested on its own (<c>UpdateRulesTests</c>).
/// Thread: none; every member is a pure function of its arguments.
/// </summary>
public static class UpdateRules
{
    /// <summary>The file a Windows release carries (<c>build-deploy-bundles.yml</c>).</summary>
    public const string WindowsAsset = "agopenweb-win-x64.zip";

    /// <summary>The file an Android release carries (<c>build-deploy-bundles.yml</c>).</summary>
    public const string AndroidAsset = "agopenweb-android.apk";

    /// <summary>The program inside the zip's folder.</summary>
    public const string ExeName = "AgOpenWeb.Desktop.exe";

    /// <summary>The release's tag on a channel.</summary>
    public static string Tag(UpdateChannel channel) => channel == UpdateChannel.Beta ? "beta" : "stable";

    /// <summary>The commit a build was made from, read from its version text ("26.7.1+9af23a4"
    /// or "26.7.1+9af23a4-dirty"); "" when the text names none.</summary>
    public static string CommitOf(string? informationalVersion)
    {
        if (string.IsNullOrEmpty(informationalVersion)) return "";
        int plus = informationalVersion.IndexOf('+');
        if (plus < 0) return "";
        var hash = informationalVersion[(plus + 1)..];
        int dash = hash.IndexOf('-');
        if (dash >= 0) hash = hash[..dash];
        return hash.Length >= 7 && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : "";
    }

    /// <summary>True when two commit names are the same commit (one may be the short form).</summary>
    public static bool SameCommit(string a, string b)
    {
        if (a.Length < 7 || b.Length < 7) return false;
        var n = Math.Min(a.Length, b.Length);
        return string.Equals(a[..n], b[..n], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads GitHub's "compare current...release" answer. <paramref name="status"/> is the
    /// answer's <c>status</c> (ahead, behind, identical, diverged); anything else is "different".</summary>
    public static UpdateRelation FromCompareStatus(string? status) => status switch
    {
        "identical" => UpdateRelation.Same,
        "ahead" => UpdateRelation.Newer,      // the release is ahead of this build
        "behind" => UpdateRelation.Older,
        _ => UpdateRelation.Different,
    };

    /// <summary>The release GitHub describes (<c>/releases/tags/&lt;tag&gt;</c>), or null when it
    /// holds no file for this device or the file's fingerprint is missing: an update that cannot be checked
    /// against its fingerprint is never offered. <paramref name="commit"/> is the release's commit.</summary>
    public static UpdateRelease? ParseRelease(string json, string commit, string assetName = WindowsAsset)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            foreach (var a in assets.EnumerateArray())
            {
                if (Str(a, "name") != assetName) continue;
                var url = Str(a, "browser_download_url");
                var digest = Str(a, "digest");
                var sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : "";
                if (url.Length == 0 || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) return null;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
                long size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                return new UpdateRelease(Str(root, "tag_name"), Str(root, "name"), commit,
                    Str(root, "published_at"), url, size, sha);
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>The SHA-256 of a file, as lower-case hex.</summary>
    public static string Sha256Of(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    /// <summary>Unpacks the downloaded zip into <paramref name="into"/> (made new), taking the
    /// folder the zip holds its files in off the paths. Returns "" when it is the program, else why
    /// not: a path that climbs out of the folder, no <see cref="ExeName"/>, an empty zip.</summary>
    public static string Unpack(string zipPath, string into)
    {
        try
        {
            if (Directory.Exists(into)) Directory.Delete(into, true);
            Directory.CreateDirectory(into);
            var root = Path.GetFullPath(into) + Path.DirectorySeparatorChar;
            using var zip = ZipFile.OpenRead(zipPath);
            var files = zip.Entries.Where(e => e.Name.Length > 0).ToList();
            if (files.Count == 0) return "The download is empty.";
            // The zip keeps everything in one folder ("agopenweb-win-x64/"); take it off.
            var first = files[0].FullName.Replace('\\', '/');
            int slash = first.IndexOf('/');
            string prefix = slash > 0 && files.All(e => e.FullName.Replace('\\', '/').StartsWith(first[..(slash + 1)], StringComparison.Ordinal))
                ? first[..(slash + 1)] : "";
            foreach (var e in files)
            {
                var rel = e.FullName.Replace('\\', '/')[prefix.Length..];
                var target = Path.GetFullPath(Path.Combine(into, rel));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return "The download holds a file outside its folder, so it was not used.";
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                e.ExtractToFile(target, true);
            }
            return File.Exists(Path.Combine(into, ExeName)) ? "" : "The download is not AgOpenWeb (no " + ExeName + " in it).";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return "The download could not be unpacked: " + ex.Message;
        }
    }

    /// <summary>Why an update must wait ("" when it may go): AutoSteer on.</summary>
    public static string WhyNotNow(bool autoSteerOn) =>
        autoSteerOn ? "Turn AutoSteer off first. The update closes the program." : "";
}
