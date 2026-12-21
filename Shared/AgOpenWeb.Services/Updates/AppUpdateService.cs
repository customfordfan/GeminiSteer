// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AgOpenWeb.Services.Updates;

/// <summary>Allowlisted GitHub release repository source.</summary>
public sealed record UpdateSource(
    string Id,
    string DisplayName,
    string OwnerRepo,
    string ReleasesPageUrl)
{
    public string ApiUrl => $"https://api.github.com/repos/{OwnerRepo}/releases?per_page=20";
}

/// <summary>One downloadable release option (stable or beta) from a source repository.</summary>
public sealed record UpdateReleaseOption(
    string SourceId,
    string SourceName,
    string OwnerRepo,
    string Channel,
    string TagName,
    string Name,
    string? Build,
    DateTimeOffset? PublishedAt,
    string HtmlUrl,
    string Body,
    string? AssetName,
    long? AssetSize,
    string? DownloadUrl,
    bool IsNewer);

/// <summary>Response returned by <see cref="AppUpdateService.CheckAsync"/>.</summary>
public sealed record UpdateCheckResult(
    string CurrentVersion,
    string? CurrentBuild,
    string Platform,
    bool CanAutoApply,
    IReadOnlyList<UpdateReleaseOption> Releases,
    IReadOnlyList<string> Errors,
    DateTimeOffset CheckedAt);

/// <summary>Request payload to download and apply a specific release.</summary>
public sealed record UpdateApplyRequest(
    [property: JsonPropertyName("sourceId")] string SourceId,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("tagName")] string? TagName = null);

/// <summary>Live download/apply status reported to the web UI.</summary>
public sealed record UpdateProgressSnapshot(
    string State,
    string? SourceId,
    string? Channel,
    string? TagName,
    string? AssetName,
    long BytesReceived,
    long? TotalBytes,
    int? Percent,
    string Message,
    string? Error,
    string? DownloadedPath,
    bool CanAutoApply);

/// <summary>
/// Checks GitHub Releases for allowlisted AgOpenWeb forks (GeminiSteer and claudesteer),
/// lets the operator pick a stable or beta release, downloads the matching platform bundle,
/// and applies it automatically by spawning a detached updater script that waits for this
/// process to exit, replaces the installed files, and relaunches the app.
/// </summary>
public sealed class AppUpdateService
{
    private static readonly IFormatProvider Inv = CultureInfo.InvariantCulture;

    public static readonly IReadOnlyList<UpdateSource> Sources =
    [
        new("geministeer", "GeminiSteer", "customfordfan/GeminiSteer", "https://github.com/customfordfan/GeminiSteer/releases"),
        new("claudesteer", "ClaudeSteer", "customfordfan/claudesteer", "https://github.com/customfordfan/claudesteer/releases"),
    ];

    private readonly HttpClient _http;
    private readonly Func<string> _installDirProvider;
    private readonly Func<string> _stagingRootProvider;
    private readonly string _currentVersion;
    private readonly string? _currentBuild;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _applyGate = new(1, 1);

    private UpdateProgressSnapshot _status;
    private IReadOnlyList<UpdateReleaseOption> _lastReleases = Array.Empty<UpdateReleaseOption>();

    /// <summary>Optional hook called shortly after launching the detached updater script so the
    /// host can shut down gracefully and release locked binaries. Defaults to Environment.Exit(0).</summary>
    public Action? RequestShutdown { get; set; }

    /// <summary>Optional launcher command-line arguments to forward when relaunching.</summary>
    public string[] RelaunchArgs { get; set; } = Environment.GetCommandLineArgs().Skip(1).ToArray();

    public AppUpdateService()
        : this(CreateDefaultHttpClient(), () => AppContext.BaseDirectory, DefaultStagingRoot, ReadCurrentVersion(), ReadCurrentBuild())
    {
    }

    public AppUpdateService(
        HttpClient http,
        Func<string> installDirProvider,
        Func<string> stagingRootProvider,
        string currentVersion,
        string? currentBuild = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _installDirProvider = installDirProvider ?? throw new ArgumentNullException(nameof(installDirProvider));
        _stagingRootProvider = stagingRootProvider ?? throw new ArgumentNullException(nameof(stagingRootProvider));
        _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "0.0.0" : currentVersion.Trim();
        _currentBuild = string.IsNullOrWhiteSpace(currentBuild) ? null : currentBuild.Trim();
        _status = new UpdateProgressSnapshot(
            "idle", null, null, null, null, 0, null, null, "", null, null, CanAutoApplyOnCurrentPlatform());
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgOpenWeb-Updater", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string DefaultStagingRoot() =>
        Path.Combine(AppDataRoot.Documents, "Updates");

    private static string ReadCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString() ?? "0.0.0";
    }

    private static string? ReadCurrentBuild()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+', StringComparison.Ordinal);
            if (plus > 0 && plus + 1 < info.Length)
            {
                var hash = info[(plus + 1)..].Trim();
                return hash.Length > 8 ? hash[..8] : hash;
            }
        }
        return null;
    }

    public static string CurrentPlatformId()
    {
        if (OperatingSystem.IsAndroid()) return "android";
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
        };
        if (OperatingSystem.IsWindows()) return $"win-{arch}";
        if (OperatingSystem.IsMacOS()) return $"macos-{arch}";
        if (OperatingSystem.IsLinux()) return $"linux-{arch}";
        return $"{RuntimeInformation.OSDescription.ToLowerInvariant()}-{arch}";
    }

    public static bool CanAutoApplyOnCurrentPlatform() =>
        OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    public UpdateProgressSnapshot GetStatus()
    {
        lock (_stateLock) return _status;
    }

    private void SetStatus(UpdateProgressSnapshot next)
    {
        lock (_stateLock) _status = next;
    }

    public static UpdateSource? ResolveSource(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return null;
        return Sources.FirstOrDefault(s => string.Equals(s.Id, sourceId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task<UpdateCheckResult> CheckAsync(string? sourceFilter = null, CancellationToken ct = default)
    {
        var selected = SelectSources(sourceFilter);
        var releases = new List<UpdateReleaseOption>();
        var errors = new List<string>();
        var platform = CurrentPlatformId();
        var isHeadless = RelaunchArgs.Any(a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));
        bool canAutoApply = CanAutoApplyOnCurrentPlatform();

        foreach (var source in selected)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, source.ApiUrl);
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"{source.DisplayName}: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                    continue;
                }
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                releases.AddRange(ParseReleases(json, source, _currentVersion, platform, isHeadless));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
            {
                errors.Add($"{source.DisplayName}: {ex.Message}");
            }
        }

        lock (_stateLock)
        {
            _lastReleases = releases.ToArray();
        }

        return new UpdateCheckResult(_currentVersion, _currentBuild, platform, canAutoApply, releases, errors, DateTimeOffset.UtcNow);
    }

    private static IReadOnlyList<UpdateSource> SelectSources(string? sourceFilter)
    {
        if (string.IsNullOrWhiteSpace(sourceFilter)
            || string.Equals(sourceFilter, "both", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sourceFilter, "all", StringComparison.OrdinalIgnoreCase))
            return Sources;

        var single = ResolveSource(sourceFilter);
        return single is not null ? [single] : Sources;
    }

    /// <summary>Parses a GitHub Releases API array into the latest stable and latest beta options.</summary>
    public static IReadOnlyList<UpdateReleaseOption> ParseReleases(
        string json,
        UpdateSource source,
        string currentVersion,
        string platform,
        bool preferHeadlessLinux = false)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return Array.Empty<UpdateReleaseOption>();

        var valid = new List<(JsonElement Elem, bool Prerelease, string Tag, DateTimeOffset? Published)>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                continue;

            bool prerelease = el.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
            string tag = el.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(tag)) continue;

            bool isBeta = prerelease || IsPrereleaseTag(tag);

            DateTimeOffset? published = null;
            if (el.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(pubProp.GetString(), Inv, DateTimeStyles.AssumeUniversal, out var dto))
                published = dto;

            valid.Add((el, isBeta, tag, published));
        }

        var results = new List<UpdateReleaseOption>();

        // Latest stable release (prerelease == false).
        var stable = valid
            .Where(r => !r.Prerelease)
            .OrderByDescending(r => r.Published ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (stable.Tag is not null)
            results.Add(BuildOption(stable.Elem, source, "stable", stable.Tag, stable.Published, currentVersion, platform, preferHeadlessLinux));

        // Latest beta / prerelease (prerelease == true).
        var beta = valid
            .Where(r => r.Prerelease)
            .OrderByDescending(r => r.Published ?? DateTimeOffset.MinValue)
            .ThenByDescending(r => string.Equals(r.Tag, "beta", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .FirstOrDefault();
        if (beta.Tag is not null)
            results.Add(BuildOption(beta.Elem, source, "beta", beta.Tag, beta.Published, currentVersion, platform, preferHeadlessLinux));

        return results;
    }

    private static bool IsPrereleaseTag(string tag) =>
        tag.Contains("beta", StringComparison.OrdinalIgnoreCase)
        || tag.Contains("alpha", StringComparison.OrdinalIgnoreCase)
        || tag.Contains("-rc", StringComparison.OrdinalIgnoreCase)
        || tag.Contains("-pre", StringComparison.OrdinalIgnoreCase);

    private static UpdateReleaseOption BuildOption(
        JsonElement el,
        UpdateSource source,
        string channel,
        string tag,
        DateTimeOffset? published,
        string currentVersion,
        string platform,
        bool preferHeadlessLinux)
    {
        string name = el.TryGetProperty("name", out var nameProp) && !string.IsNullOrWhiteSpace(nameProp.GetString())
            ? nameProp.GetString()!
            : tag;
        string? build = null;
        if (el.TryGetProperty("target_commitish", out var commitProp) && commitProp.ValueKind == JsonValueKind.String)
        {
            var rawCommit = commitProp.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(rawCommit))
                build = rawCommit.Length >= 12 && rawCommit.All(Uri.IsHexDigit) ? rawCommit[..8] : rawCommit;
        }
        string htmlUrl = el.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? source.ReleasesPageUrl : source.ReleasesPageUrl;
        string body = el.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
        if (body.Length > 1200) body = body[..1200] + "…";

        var (assetName, assetSize, downloadUrl) = MatchAsset(el, platform, preferHeadlessLinux);
        bool isNewer = channel == "beta" || IsVersionNewer(tag, currentVersion);

        return new UpdateReleaseOption(
            source.Id,
            source.DisplayName,
            source.OwnerRepo,
            channel,
            tag,
            name,
            build,
            published,
            htmlUrl,
            body,
            assetName,
            assetSize,
            downloadUrl,
            isNewer);
    }

    internal static (string? Name, long? Size, string? Url) MatchAsset(
        JsonElement releaseElem,
        string platform,
        bool preferHeadlessLinux)
    {
        if (!releaseElem.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
            return (null, null, null);

        var candidates = new List<(string Name, long Size, string Url)>();
        foreach (var asset in assetsProp.EnumerateArray())
        {
            var n = asset.TryGetProperty("name", out var np) ? np.GetString() : null;
            var u = asset.TryGetProperty("browser_download_url", out var up) ? up.GetString() : null;
            var sz = asset.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var l) ? l : 0L;
            if (!string.IsNullOrWhiteSpace(n) && !string.IsNullOrWhiteSpace(u) && IsAllowedDownloadUrl(u))
                candidates.Add((n, sz, u));
        }

        if (candidates.Count == 0) return (null, null, null);

        string[] preferred = platform switch
        {
            "win-x64" => ["agopenweb-win-x64.zip", "win-x64.zip"],
            "win-arm64" => ["agopenweb-win-arm64.zip", "win-arm64.zip"],
            "linux-x64" => preferHeadlessLinux
                ? ["agopenweb-linux-x64.tar.gz", "agopenweb-launcher-linux-x64.tar.gz", "linux-x64.tar.gz"]
                : ["agopenweb-launcher-linux-x64.tar.gz", "agopenweb-linux-x64.tar.gz", "linux-x64.tar.gz"],
            "linux-arm64" => preferHeadlessLinux
                ? ["agopenweb-linux-arm64.tar.gz", "agopenweb-launcher-linux-arm64.tar.gz", "linux-arm64.tar.gz"]
                : ["agopenweb-launcher-linux-arm64.tar.gz", "agopenweb-linux-arm64.tar.gz", "linux-arm64.tar.gz"],
            "macos-arm64" => ["agopenweb-macos-arm64.dmg", "macos-arm64.dmg", ".dmg"],
            "macos-x64" => ["agopenweb-macos-x64.dmg", "macos-x64.dmg", ".dmg"],
            "android" => ["agopenweb-android.apk", ".apk"],
            _ => [],
        };

        foreach (var pat in preferred)
        {
            var exact = candidates.FirstOrDefault(c => string.Equals(c.Name, pat, StringComparison.OrdinalIgnoreCase));
            if (exact.Name is not null) return (exact.Name, exact.Size, exact.Url);

            var contains = candidates.FirstOrDefault(c => c.Name.Contains(pat, StringComparison.OrdinalIgnoreCase));
            if (contains.Name is not null) return (contains.Name, contains.Size, contains.Url);
        }

        return (null, null, null);
    }

    public static bool IsAllowedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsVersionNewer(string candidateTag, string currentVersion)
    {
        if (TryParseVersion(candidateTag, out var cand) && TryParseVersion(currentVersion, out var cur))
            return cand > cur;
        return !string.Equals(candidateTag.TrimStart('v', 'V'), currentVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseVersion(string raw, out Version version)
    {
        var s = raw.Trim().TrimStart('v', 'V');
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0) s = s[..dash];
        var plus = s.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0) s = s[..plus];
        return Version.TryParse(s, out version!);
    }

    /// <summary>Starts downloading and applying the chosen release in the background.
    /// Returns false with an error message if another update is active or the release is invalid.</summary>
    public (bool Started, string? Error) TryStartUpdate(UpdateApplyRequest request)
    {
        if (request is null) return (false, "Missing update request");
        var source = ResolveSource(request.SourceId);
        if (source is null) return (false, "Unknown update source");

        var channel = string.Equals(request.Channel, "beta", StringComparison.OrdinalIgnoreCase) ? "beta"
            : string.Equals(request.Channel, "stable", StringComparison.OrdinalIgnoreCase) ? "stable"
            : null;
        if (channel is null) return (false, "Channel must be 'stable' or 'beta'");

        if (!_applyGate.Wait(0))
            return (false, "An update is already in progress");

        SetStatus(new UpdateProgressSnapshot(
            "checking", source.Id, channel, request.TagName, null, 0, null, 0,
            $"Preparing {source.DisplayName} ({channel}) update…", null, null, CanAutoApplyOnCurrentPlatform()));

        _ = Task.Run(async () =>
        {
            try
            {
                await RunUpdateAsync(source, channel, request.TagName, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SetStatus(new UpdateProgressSnapshot(
                    "error", source.Id, channel, request.TagName, null, 0, null, null,
                    "Update failed.", ex.Message, null, CanAutoApplyOnCurrentPlatform()));
            }
            finally
            {
                _applyGate.Release();
            }
        });

        return (true, null);
    }

    private async Task RunUpdateAsync(UpdateSource source, string channel, string? requestedTag, CancellationToken ct)
    {
        UpdateReleaseOption? target;
        lock (_stateLock)
        {
            target = _lastReleases.FirstOrDefault(r =>
                string.Equals(r.SourceId, source.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Channel, channel, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(requestedTag) || string.Equals(r.TagName, requestedTag, StringComparison.OrdinalIgnoreCase)));
        }

        if (target is null)
        {
            var check = await CheckAsync(source.Id, ct).ConfigureAwait(false);
            target = check.Releases.FirstOrDefault(r =>
                string.Equals(r.SourceId, source.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Channel, channel, StringComparison.OrdinalIgnoreCase));
        }

        if (target is null)
            throw new InvalidOperationException($"No {channel} release found on {source.DisplayName}.");

        if (string.IsNullOrWhiteSpace(target.DownloadUrl) || string.IsNullOrWhiteSpace(target.AssetName))
            throw new InvalidOperationException($"Release {target.TagName} has no compatible bundle for {CurrentPlatformId()}.");

        if (!IsAllowedDownloadUrl(target.DownloadUrl))
            throw new InvalidOperationException("Refused download URL outside GitHub.");

        var stagingRoot = _stagingRootProvider();
        var runDir = Path.Combine(stagingRoot, DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss", Inv));
        Directory.CreateDirectory(runDir);
        var archivePath = Path.Combine(runDir, Path.GetFileName(target.AssetName));

        await DownloadFileAsync(target, archivePath, ct).ConfigureAwait(false);

        bool canAutoApply = CanAutoApplyOnCurrentPlatform();
        if (!canAutoApply)
        {
            SetStatus(new UpdateProgressSnapshot(
                "ready", source.Id, channel, target.TagName, target.AssetName,
                target.AssetSize ?? 0, target.AssetSize, 100,
                $"Downloaded {target.AssetName}. Open it to complete installation.",
                null, archivePath, false));
            return;
        }

        SetStatus(new UpdateProgressSnapshot(
            "extracting", source.Id, channel, target.TagName, target.AssetName,
            target.AssetSize ?? 0, target.AssetSize, 100,
            $"Extracting {target.AssetName}…", null, archivePath, true));

        var extractDir = Path.Combine(runDir, "extracted");
        Directory.CreateDirectory(extractDir);

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZipSafe(archivePath, extractDir);
            var payloadRoot = FindPayloadRoot(extractDir, "AgOpenWeb.Desktop.exe") ?? extractDir;
            var installDir = _installDirProvider();
            var scriptPath = WriteWindowsUpdaterScript(runDir, payloadRoot, installDir, Environment.ProcessId, RelaunchArgs);

            SetStatus(new UpdateProgressSnapshot(
                "applying", source.Id, channel, target.TagName, target.AssetName,
                target.AssetSize ?? 0, target.AssetSize, 100,
                $"Installing {source.DisplayName} {target.TagName} and restarting…", null, archivePath, true));

            LaunchWindowsUpdater(scriptPath);
            TriggerShutdownAfterDelay();
            return;
        }

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsLinux())
        {
            await ExtractTarGzAsync(archivePath, extractDir, ct).ConfigureAwait(false);
            var payloadRoot = FindPayloadRoot(extractDir, "AgOpenWeb.Desktop") ?? extractDir;
            var installDir = _installDirProvider();
            var scriptPath = WriteLinuxUpdaterScript(runDir, payloadRoot, installDir, Environment.ProcessId, RelaunchArgs);

            SetStatus(new UpdateProgressSnapshot(
                "applying", source.Id, channel, target.TagName, target.AssetName,
                target.AssetSize ?? 0, target.AssetSize, 100,
                $"Installing {source.DisplayName} {target.TagName} and restarting…", null, archivePath, true));

            LaunchLinuxUpdater(scriptPath);
            TriggerShutdownAfterDelay();
            return;
        }

        SetStatus(new UpdateProgressSnapshot(
            "ready", source.Id, channel, target.TagName, target.AssetName,
            target.AssetSize ?? 0, target.AssetSize, 100,
            $"Downloaded {target.AssetName}. Extract it to complete installation.",
            null, archivePath, false));
    }

    private async Task DownloadFileAsync(UpdateReleaseOption target, string destinationPath, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(target.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength ?? target.AssetSize;
        long received = 0;
        int lastPercent = -1;

        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(destinationPath);
        var buffer = new byte[81920];
        int read;
        while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            int? pct = totalBytes is > 0 ? (int)Math.Clamp(received * 100L / totalBytes.Value, 0, 100) : null;
            if (pct != lastPercent)
            {
                lastPercent = pct ?? -1;
                SetStatus(new UpdateProgressSnapshot(
                    "downloading", target.SourceId, target.Channel, target.TagName, target.AssetName,
                    received, totalBytes, pct,
                    pct.HasValue
                        ? $"Downloading {target.AssetName} ({pct.Value.ToString(Inv)}%)…"
                        : $"Downloading {target.AssetName}…",
                    null, null, CanAutoApplyOnCurrentPlatform()));
            }
        }
    }

    /// <summary>Extracts a zip archive while rejecting path-traversal entries.</summary>
    public static void ExtractZipSafe(string zipPath, string destinationDir)
    {
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var entryPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!entryPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Zip entry escapes destination directory: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(entryPath);
                continue;
            }

            var parent = Path.GetDirectoryName(entryPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            entry.ExtractToFile(entryPath, overwrite: true);
        }
    }

    /// <summary>Finds the directory containing the expected executable inside an extracted bundle.</summary>
    public static string? FindPayloadRoot(string extractDir, string exeName)
    {
        var direct = Path.Combine(extractDir, exeName);
        if (File.Exists(direct)) return extractDir;
        var match = Directory.EnumerateFiles(extractDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
        return match is not null ? Path.GetDirectoryName(match) : null;
    }

    public static string WriteWindowsUpdaterScript(
        string runDir,
        string payloadRoot,
        string installDir,
        int waitPid,
        IReadOnlyList<string> relaunchArgs)
    {
        static string PsQuote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

        var exePath = Path.Combine(installDir, "AgOpenWeb.Desktop.exe");
        var argsLiteral = relaunchArgs.Count > 0
            ? " -ArgumentList " + string.Join(",", relaunchArgs.Select(PsQuote))
            : "";

        var script = new StringBuilder();
        script.AppendLine("$ErrorActionPreference = 'Stop'");
        script.AppendLine(Inv, $"$waitPid = {waitPid}");
        script.AppendLine("for ($i = 0; $i -lt 60; $i++) {");
        script.AppendLine("  if (-not (Get-Process -Id $waitPid -ErrorAction SilentlyContinue)) { break }");
        script.AppendLine("  Start-Sleep -Milliseconds 500");
        script.AppendLine("}");
        script.AppendLine(Inv, $"$src = {PsQuote(payloadRoot)}");
        script.AppendLine(Inv, $"$dst = {PsQuote(installDir.TrimEnd('\\', '/'))}");
        script.AppendLine("Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force");
        script.AppendLine(Inv, $"$exe = {PsQuote(exePath)}");
        script.AppendLine("if (Test-Path $exe) {");
        script.AppendLine(Inv, $"  Start-Process -FilePath $exe -WorkingDirectory $dst{argsLiteral}");
        script.AppendLine("}");
        script.AppendLine(Inv, $"Remove-Item -Path {PsQuote(runDir)} -Recurse -Force -ErrorAction SilentlyContinue");

        var scriptPath = Path.Combine(runDir, "apply-update.ps1");
        File.WriteAllText(scriptPath, script.ToString(), new UTF8Encoding(false));
        return scriptPath;
    }

    private static void LaunchWindowsUpdater(string scriptPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    private static async Task ExtractTarGzAsync(string archivePath, string destinationDir, CancellationToken ct)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "tar",
            Arguments = $"-xzf \"{archivePath}\" -C \"{destinationDir}\"",
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start tar to extract update archive.");
        var err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"tar failed ({proc.ExitCode.ToString(Inv)}): {err.Trim()}");
    }

    public static string WriteLinuxUpdaterScript(
        string runDir,
        string payloadRoot,
        string installDir,
        int waitPid,
        IReadOnlyList<string> relaunchArgs)
    {
        static string ShQuote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        var exePath = Path.Combine(installDir, "AgOpenWeb.Desktop");
        var argsStr = string.Join(" ", relaunchArgs.Select(ShQuote));

        var sb = new StringBuilder();
        sb.AppendLine("#!/usr/bin/env bash");
        sb.AppendLine("set -euo pipefail");
        sb.AppendLine(Inv, $"WAIT_PID={waitPid}");
        sb.AppendLine("for _ in $(seq 1 60); do");
        sb.AppendLine("  kill -0 \"$WAIT_PID\" 2>/dev/null || break");
        sb.AppendLine("  sleep 0.5");
        sb.AppendLine("done");
        sb.AppendLine(Inv, $"cp -a {ShQuote(payloadRoot)}/. {ShQuote(installDir)}/");
        sb.AppendLine(Inv, $"chmod +x {ShQuote(exePath)} 2>/dev/null || true");
        sb.AppendLine(Inv, $"nohup {ShQuote(exePath)} {argsStr} >/dev/null 2>&1 &");
        sb.AppendLine(Inv, $"rm -rf {ShQuote(runDir)}");

        var scriptPath = Path.Combine(runDir, "apply-update.sh");
        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));
        return scriptPath;
    }

    private static void LaunchLinuxUpdater(string scriptPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "bash",
            Arguments = $"\"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    private void TriggerShutdownAfterDelay()
    {
        _ = Task.Run(async () =>
        {
            // Give the browser a moment to receive the HTTP response and show "restarting…".
            await Task.Delay(1200).ConfigureAwait(false);
            if (RequestShutdown is { } shutdown)
                shutdown();
            else
                Environment.Exit(0);
        });
    }
}
