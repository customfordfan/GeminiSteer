// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Update;

/// <summary>One channel as the page shows it.</summary>
public sealed record UpdateChannelStatus(UpdateChannel Channel, UpdateRelation Relation, string Name,
    string PublishedAt, long SizeBytes, string Error);

/// <summary>One place releases can come from: the key the page sends, the name it shows, the GitHub repository.</summary>
public sealed record UpdateSource(string Id, string Name, string Repo);

/// <summary>Everything the page shows: a snapshot, replaced whole.</summary>
public sealed record UpdateStatus(bool Supported, string State, int Percent, string Message,
    string CurrentVersion, string CurrentCommit, IReadOnlyList<UpdateChannelStatus> Channels,
    string Source = "", IReadOnlyList<UpdateSource>? Sources = null)
{
    /// <summary>The state names the page reads.</summary>
    public const string Idle = "idle", Checking = "checking", Downloading = "downloading",
        Installing = "installing", Failed = "failed";
}

/// <summary>
/// The "Check for updates" button (Windows; fork only). Nothing happens by itself: it looks on GitHub
/// only when the operator presses Check, and installs only when they pick a channel. It asks for the
/// "beta" and "stable" releases of the repository, tells whether each holds changes this build lacks
/// (GitHub's own comparison of the two commits), downloads the Windows zip of the one picked, checks
/// it against the fingerprint GitHub keeps for the file, unpacks it beside the program's data, and
/// hands over to a helper script (<see cref="UpdateScript"/>) that swaps the files after this program
/// has closed and puts the old ones back if the new version does not start. Settings, fields and jobs
/// live in the Documents folder, not the program's, so they are not touched.
/// <para>Thread: <see cref="CheckAsync"/> and <see cref="Install"/> may be called from any thread (the
/// web server's); one job runs at a time, taken under <c>_gate</c>, and its progress is written under it.
/// <see cref="Status"/> is one immutable object replaced whole, read from any thread.
/// <see cref="ExitHandler"/> is called once, from the job's thread, when the helper is running: the head
/// that owns the window closes the program there.</para>
/// </summary>
public sealed class UpdateService
{
    /// <summary>The repository the releases are read from.</summary>
    public const string DefaultRepo = "customfordfan/claudesteer";

    /// <summary>Where the operator may take updates from (fork only). The first is the default.</summary>
    public static readonly IReadOnlyList<UpdateSource> Sources = new[]
    {
        new UpdateSource("claudesteer", "Claudesteer", DefaultRepo),
        new UpdateSource("geministeer", "GeminiSteer", "customfordfan/GeminiSteer"),
    };

    private const string SourceFile = "source.txt";

    private readonly HttpClient _http;
    private volatile string _repo;
    private volatile string _sourceId;
    private readonly bool _fixedRepo;
    private readonly string _work;
    private readonly ILogger? _log;
    private readonly object _gate = new();
    private readonly Dictionary<UpdateChannel, UpdateRelease> _found = new();
    private readonly Dictionary<UpdateChannel, UpdateRelation> _relation = new();
    private volatile UpdateStatus _status;
    private bool _busy;

    /// <summary>The commit this build was made from ("" when unknown).</summary>
    public string CurrentCommit { get; }

    /// <summary>The version text shown ("26.7.1").</summary>
    public string CurrentVersion { get; }

    /// <summary>The program's own folder.</summary>
    public string AppDir { get; set; } = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Why now is a bad time ("" when it is fine): set by the wiring (AutoSteer on).</summary>
    public Func<string> BlockedReason { get; set; } = () => "";

    /// <summary>Closes the program so the helper can swap its files. Set by the head that owns the
    /// window; with none (a daemon, a phone) the update button is not offered.</summary>
    public Action? ExitHandler { get; set; }

    /// <summary>Android only: opens the new app file's address in the phone's browser, which downloads it
    /// and lets the person tap it to install. Returns "" when it was opened, else why not. Set by the
    /// Android head; with it set (and no <see cref="ExitHandler"/>) the service updates by that route.
    /// The app downloads and installs nothing itself, so it needs no permission to install apps (Play
    /// Protect warned about one).</summary>
    public Func<string, string>? DownloadOpener { get; set; }

    /// <summary>The web port the new version is waited for on.</summary>
    public Func<int> Port { get; set; } = () => 5174;

    /// <summary>Tests only: false to pretend the machine is not Windows, true to pretend it is.</summary>
    public bool? SupportedOverride { get; set; }

    /// <summary>Starts the helper (a test replaces it).</summary>
    public Func<ProcessStartInfo, bool> StartHelper { get; set; } = psi => Process.Start(psi) is not null;

    public UpdateService(HttpClient? http = null, string? repo = null, string? informationalVersion = null,
        string? workFolder = null, ILoggerFactory? logs = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("AgOpenWeb-Updater");
        _work = workFolder ?? Path.Combine(AppDataRoot.Documents, "Updates");
        _fixedRepo = repo is not null;   // a test's own repository: the saved choice is not used
        var chosen = _fixedRepo ? Sources[0] : SavedSource();
        _repo = repo ?? chosen.Repo;
        _sourceId = _fixedRepo ? "" : chosen.Id;
        _log = logs?.CreateLogger("Update");
        var info = informationalVersion ?? typeof(UpdateService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        CurrentCommit = UpdateRules.CommitOf(info);
        int plus = info.IndexOf('+');
        CurrentVersion = plus > 0 ? info[..plus] : (info.Length > 0 ? info : "unknown");
        _status = Make(UpdateStatus.Idle, 0, "", Array.Empty<UpdateChannelStatus>());
    }

    /// <summary>The source updates come from now ("" when a test fixed its own repository).</summary>
    public string SourceId => _sourceId;

    private UpdateSource SavedSource()
    {
        try
        {
            var id = File.ReadAllText(Path.Combine(_work, SourceFile)).Trim();
            foreach (var s in Sources) if (string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) return s;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Sources[0];
    }

    /// <summary>Picks where updates come from. Returns "" when done, else why not. What an earlier check
    /// found is forgotten, so an update of one source is never installed as another's. The choice is kept
    /// in the Updates folder, so it stays after a restart (and after the program is updated).</summary>
    public string SetSource(string id)
    {
        UpdateSource? src = null;
        foreach (var s in Sources) if (string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) src = s;
        if (src is null) return "That source is not known.";
        if (_fixedRepo) return "The source cannot be changed here.";
        lock (_gate)
        {
            if (_busy) return "An update is in progress. Try again when it is done.";
            _repo = src.Repo;
            _sourceId = src.Id;
            _found.Clear();
            _relation.Clear();
            _status = Make(UpdateStatus.Idle, 0, "", Array.Empty<UpdateChannelStatus>());
        }
        try
        {
            Directory.CreateDirectory(_work);
            File.WriteAllText(Path.Combine(_work, SourceFile), src.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("The update source could not be saved: {Message}", ex.Message);
            return "Changed for now, but it could not be saved, so it will be forgotten at the next start.";
        }
        _log?.LogInformation("Updates now come from {Source}", src.Name);
        return "";
    }

    /// <summary>True on a Windows program window that can close itself for the swap.</summary>
    public bool IsSupported => SupportedOverride ?? (IsAndroidRoute || (OperatingSystem.IsWindows() && ExitHandler is not null));

    /// <summary>True when an update goes by the phone's browser (the Android head set it).</summary>
    public bool IsAndroidRoute => DownloadOpener is not null && ExitHandler is null;

    private string Asset => IsAndroidRoute ? UpdateRules.AndroidAsset : UpdateRules.WindowsAsset;

    /// <summary>What the page shows now.</summary>
    public UpdateStatus Status => _status with { Supported = IsSupported };

    private UpdateStatus Make(string state, int percent, string message, IReadOnlyList<UpdateChannelStatus> channels) =>
        new(IsSupported, state, percent, message, CurrentVersion, CurrentCommit, channels, _sourceId, Sources);

    private void Set(string state, int percent, string message, IReadOnlyList<UpdateChannelStatus>? channels = null)
    {
        lock (_gate) _status = Make(state, percent, message, channels ?? _status.Channels);
    }

    /// <summary>Asks GitHub about both channels. Returns false when a job is already running.</summary>
    public async Task<bool> CheckAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_busy) return false;
            _busy = true;
        }
        try
        {
            Set(UpdateStatus.Checking, 0, "Looking for updates…");
            var list = new List<UpdateChannelStatus>();
            foreach (var ch in new[] { UpdateChannel.Beta, UpdateChannel.Stable })
                list.Add(await CheckOneAsync(ch, ct).ConfigureAwait(false));
            Set(UpdateStatus.Idle, 0, "", list);
            return true;
        }
        finally { lock (_gate) _busy = false; }
    }

    private async Task<UpdateChannelStatus> CheckOneAsync(UpdateChannel ch, CancellationToken ct)
    {
        var tag = UpdateRules.Tag(ch);
        lock (_gate) { _found.Remove(ch); _relation.Remove(ch); }
        try
        {
            using var rel = await _http.GetAsync($"https://api.github.com/repos/{_repo}/releases/tags/{tag}", ct).ConfigureAwait(false);
            if (rel.StatusCode == System.Net.HttpStatusCode.NotFound)
                return Note(ch, UpdateRelation.NotPublished, "", "", 0, "");
            if (!rel.IsSuccessStatusCode) return Note(ch, UpdateRelation.Failed, "", "", 0, $"GitHub answered {(int)rel.StatusCode}.");
            var json = await rel.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            string commit;
            using (var c = await _http.GetAsync($"https://api.github.com/repos/{_repo}/commits/{tag}", ct).ConfigureAwait(false))
            {
                if (!c.IsSuccessStatusCode) return Note(ch, UpdateRelation.Failed, "", "", 0, $"GitHub answered {(int)c.StatusCode}.");
                using var d = JsonDocument.Parse(await c.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                commit = d.RootElement.TryGetProperty("sha", out var s) ? s.GetString() ?? "" : "";
            }
            var release = UpdateRules.ParseRelease(json, commit, Asset);
            if (release is null)
                return Note(ch, UpdateRelation.Failed, "", "", 0, (IsAndroidRoute ? "The release has no Android download that can be checked." : "The release has no Windows download that can be checked."));

            var relation = await RelationAsync(commit, ct).ConfigureAwait(false);
            lock (_gate) { _found[ch] = release; _relation[ch] = relation; }
            return Note(ch, relation, release.Name, release.PublishedAt, release.AssetSize, "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log?.LogWarning("Update check on {Tag} failed: {Message}", tag, ex.Message);
            return Note(ch, UpdateRelation.Failed, "", "", 0, "Could not reach GitHub. Check the internet connection.");
        }
    }

    private static UpdateChannelStatus Note(UpdateChannel ch, UpdateRelation r, string name, string at, long size, string err) =>
        new(ch, r, name, at, size, err);

    private async Task<UpdateRelation> RelationAsync(string releaseCommit, CancellationToken ct)
    {
        if (CurrentCommit.Length == 0) return UpdateRelation.Different;   // a build that does not know its commit
        if (UpdateRules.SameCommit(CurrentCommit, releaseCommit)) return UpdateRelation.Same;
        try
        {
            using var r = await _http.GetAsync($"https://api.github.com/repos/{_repo}/compare/{CurrentCommit}...{releaseCommit}", ct).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) return UpdateRelation.Different;   // this build's commit is not on GitHub
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return UpdateRules.FromCompareStatus(d.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return UpdateRelation.Different;
        }
    }

    /// <summary>Starts installing what the last check found on a channel. Returns "" when the job
    /// began (its progress is in <see cref="Status"/>), else why it did not.</summary>
    public string Install(UpdateChannel channel)
    {
        if (!IsSupported) return "Updating from here works only in the Windows program window and the Android app.";
        var blocked = BlockedReason();
        if (blocked.Length > 0) return blocked;
        UpdateRelease release;
        lock (_gate)
        {
            if (_busy) return "An update is already in progress.";
            if (!_found.TryGetValue(channel, out release!) ||
                !_relation.TryGetValue(channel, out var rel) || rel is not (UpdateRelation.Newer or UpdateRelation.Different))
                return "There is nothing new on that channel. Check for updates first.";
            if (!IsAndroidRoute && !File.Exists(Path.Combine(AppDir, UpdateRules.ExeName)))
                return "This copy of the program cannot be updated (" + UpdateRules.ExeName + " is not in its folder).";
            if (!IsAndroidRoute && !CanWrite(AppDir)) return "The program's folder cannot be written to, so it cannot be updated from here.";
            _busy = true;
        }
        _ = Task.Run(() => RunAsync(release));
        return "";
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".update-write-test-" + Environment.ProcessId);
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task RunAsync(UpdateRelease release)
    {
        if (IsAndroidRoute)
        {
            string why;
            // The GitHub page of the release, where the person downloads the Android APK file (the app
            // never downloads it itself).
            try { why = DownloadOpener!($"https://github.com/{_repo}/releases/tag/{release.Tag}"); }
            catch (Exception ex) { why = "The download page could not be opened: " + ex.Message; }
            lock (_gate) _busy = false;
            if (why.Length > 0) Fail(why);
            else Set(UpdateStatus.Installing, 100, "The GitHub download page opened in your browser. Download the Android APK file there, then tap it and tap Install.");
            return;
        }
        var folder = Path.Combine(_work, release.Tag + "-" + release.Sha256[..12]);
        try
        {
            Directory.CreateDirectory(folder);
            var zip = Path.Combine(folder, Asset);
            Set(UpdateStatus.Downloading, 0, "Downloading the new version…");
            await DownloadAsync(release, zip).ConfigureAwait(false);

            Set(UpdateStatus.Installing, 100, "Checking the download…");
            if (!string.Equals(UpdateRules.Sha256Of(zip), release.Sha256, StringComparison.OrdinalIgnoreCase))
            { Fail("The download did not match its fingerprint, so it was not used. Try again."); return; }
            var staged = Path.Combine(folder, "new");
            var why = UpdateRules.Unpack(zip, staged);
            if (why.Length > 0) { Fail(why); return; }
            try { File.Delete(zip); } catch (IOException) { }

            var script = Path.Combine(_work, UpdateScript.FileName);
            File.WriteAllText(script, UpdateScript.Text, new System.Text.UTF8Encoding(true));
            var backup = AppDir + ".previous";
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            };
            foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script,
                "-ProcessId", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "-AppDir", AppDir,
                "-Staged", staged, "-Backup", backup, "-ExeName", UpdateRules.ExeName,
                "-Log", Path.Combine(_work, "update.log"), "-Port", Port().ToString(CultureInfo.InvariantCulture) })
                psi.ArgumentList.Add(a);

            Set(UpdateStatus.Installing, 100, "Closing the program to install the new version…");
            _log?.LogInformation("Installing {Tag} ({Name}); the program closes now", release.Tag, release.Name);
            if (!StartHelper(psi)) { Fail("The update helper could not be started."); return; }
            lock (_gate) _busy = false;
            ExitHandler?.Invoke();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException
                                       or System.ComponentModel.Win32Exception)
        {
            _log?.LogWarning("Update failed: {Message}", ex.Message);
            Fail("The update did not go through: " + ex.Message);
        }
    }

    private async Task DownloadAsync(UpdateRelease release, string zip)
    {
        using var resp = await _http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? release.AssetSize;
        await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using var dst = File.Create(zip);
        var buf = new byte[81920];
        long done = 0; int last = -1; int n;
        while ((n = await src.ReadAsync(buf).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
            done += n;
            int pct = total > 0 ? (int)Math.Min(99, done * 100 / total) : 0;
            if (pct != last) { last = pct; Set(UpdateStatus.Downloading, pct, "Downloading the new version…"); }
        }
    }

    private void Fail(string message)
    {
        lock (_gate) _busy = false;
        Set(UpdateStatus.Failed, 0, message);
    }
}
