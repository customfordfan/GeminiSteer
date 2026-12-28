// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.RestorePoints;
using AgOpenWeb.Services.InstallerLock;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.RestorePoints;

/// <summary>What the screens are told about the restore points: one JSON object and its version, replaced whole.</summary>
public sealed record RestorePointSnapshot(long Version, string Json);

/// <summary>
/// Restore points (fork only; File / Application Menu › *Restore Settings*; the rules are <see cref="RestorePoint"/>): a
/// copy of the settings, every vehicle and tool profile with its AutoSteer settings, and the NTRIP profiles, kept in
/// <c>&lt;data folder&gt;/RestorePoints/&lt;id&gt;/</c> with a manifest naming each file and its SHA-256. The app makes one
/// before the Steer Wizard opens, before Reset All Settings or a profile's Reset, before another point is put back (so a
/// restore can be undone) and once a day; the operator makes one by hand; and the installer keeps one setup of their
/// own (<see cref="RestorePoint.InstallerId"/>), saved, replaced or deleted only with the installer lock open
/// (its PIN given), put back by anyone. A copy whose files are not the ones its manifest names (changed outside the
/// app) is refused. Not a security boundary: anyone with the folder can delete it.
/// <para>
/// Thread: the host loop owns every point and the snapshot. <see cref="Start"/> posts the folder's read and the day's
/// look there, and its timer ticks there; every command is run there by the wiring's command door (checked with
/// <see cref="OwnerThread"/>), and the files are read and written there (small JSON files). The broadcaster's thread
/// reads <see cref="Snapshot"/> (one record replaced whole, volatile).
/// </para>
/// </summary>
public sealed class RestorePointService
{
    /// <summary>How often the day's point is looked for after the start.</summary>
    public static readonly TimeSpan DailyLookEvery = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IUiDispatcher _host;
    private readonly ConfigurationStore _store;
    private readonly IConfigurationService _config;
    private readonly INtripProfileService? _ntrip;
    private readonly InstallerLockService? _lock;
    private readonly IUiTimerFactory? _timers;
    private readonly ILogger? _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly List<RestorePointInfo> _points = new();
    private readonly Dictionary<string, string> _damaged = new(StringComparer.Ordinal);
    private IUiTimer? _timer;
    private (string Id, List<SettingDifference> Rows, int More)? _diff;
    private long _version;
    private volatile RestorePointSnapshot _snapshot = new(0, "{}");

    public RestorePointService(IUiDispatcher host, ConfigurationStore store, IConfigurationService config,
        INtripProfileService? ntrip = null, InstallerLockService? installerLock = null, IUiTimerFactory? timers = null,
        ILoggerFactory? logs = null, string? dataRoot = null, Func<DateTimeOffset>? now = null)
    {
        _host = host;
        _store = store;
        _config = config;
        _ntrip = ntrip;
        _lock = installerLock;
        _timers = timers;
        _log = logs?.CreateLogger("RestorePoints");
        DataRoot = dataRoot ?? AppDataRoot.Documents;
        _now = now ?? (() => DateTimeOffset.Now);
        Publish();
    }

    /// <summary>The data folder the points copy from and put back into.</summary>
    public string DataRoot { get; }

    /// <summary>The folder of the points.</summary>
    public string Folder => Path.Combine(DataRoot, RestorePoint.FolderName);

    /// <summary>What the screens are told (any thread).</summary>
    public RestorePointSnapshot Snapshot => _snapshot;

    /// <summary>The points, the installer's setup first, then the newest first (host loop).</summary>
    public IReadOnlyList<RestorePointInfo> Points
    {
        get { OwnerThread.Assert(_host, "Restore points"); return _points.ToList(); }
    }

    /// <summary>Raised on the host loop after a point is put back (the wiring sends the settings to the screens again).</summary>
    public event EventHandler? Restored;

    /// <summary>Reads the folder and makes the day's point on the host loop, then looks for the next day's every hour.</summary>
    public void Start()
    {
        _host.Post(() =>
        {
            ReadFolder();
            MakeDailyIfDue();
            if (_timers is null || _timer is not null) return;
            _timer = _timers.Create();
            _timer.Interval = DailyLookEvery;
            _timer.Tick += (_, _) => MakeDailyIfDue();
            _timer.Start();
        });
    }

    public void Stop()
    {
        var t = _timer;
        _timer = null;
        t?.Stop();
    }

    // ── making a point ──────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Makes a point of this kind (host loop). An automatic point that holds the same files as the newest automatic one is
    /// not made (that one is kept as it is). One made by hand or the installer's saves the settings in use first, so the
    /// copy is what the screens show. Null with why when the copy could not be made.
    /// </summary>
    public RestorePointInfo? Make(RestorePointKind kind, out string? why)
    {
        OwnerThread.Assert(_host, "Restore points");
        why = null;
        if (kind == RestorePointKind.Installer) return SaveInstaller(out why);
        if (kind is RestorePointKind.ByHand or RestorePointKind.BeforeRestore) SaveSettingsInUse();
        try
        {
            var files = ReadLive();
            if (RestorePoint.IsAutomatic(kind) && NewestAutomatic() is { } last && SameFiles(last, files))
            {
                _log?.LogDebug("[Restore points] {Kind}: the same as {Id}, not made again", RestorePoint.KeyOf(kind), last.Id);
                return last;
            }
            var p = Write(NewId(kind), kind, files);
            Prune();
            _log?.LogInformation("[Restore points] Made {Id} ({Files} files)", p.Id, p.Files.Count);
            Publish();
            return p;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = "The restore point could not be written: " + WhyNot(ex);
            _log?.LogWarning(ex, "[Restore points] {Kind} not made", RestorePoint.KeyOf(kind));
            return null;
        }
    }

    /// <summary>
    /// Saves the installer's setup, in place of the one before (host loop): only with the installer lock's PIN set and
    /// the lock open, as nobody but the installer may change it.
    /// </summary>
    public RestorePointInfo? SaveInstaller(out string? why)
    {
        OwnerThread.Assert(_host, "Restore points");
        why = InstallerRefusal("save the installer's setup");
        if (why is not null) return null;
        SaveSettingsInUse();
        try
        {
            var p = Write(RestorePoint.InstallerId, RestorePointKind.Installer, ReadLive());
            _log?.LogInformation("[Restore points] The installer's setup saved ({Files} files, {Vehicle} / {Tool})",
                p.Files.Count, p.Vehicle, p.Tool);
            Publish();
            return p;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = "The installer's setup could not be saved: " + WhyNot(ex);
            _log?.LogWarning(ex, "[Restore points] The installer's setup not saved");
            return null;
        }
    }

    /// <summary>The installer's setup is changed only with a PIN set and the lock open: why not, or null.</summary>
    private string? InstallerRefusal(string what)
    {
        if (_lock is null) return $"No installer lock on this host: can't {what}.";
        var v = _lock.ViewAt();
        if (!v.PinSet) return $"Set an installer PIN first (File › Installer Lock) to {what}.";
        if (v.Locked) return $"Unlock the installer lock with its PIN first to {what}.";
        return null;
    }

    private void SaveSettingsInUse()
    {
        try
        {
            string vehicle = _store.ActiveVehicleProfileName ?? "", tool = _store.ActiveToolProfileName ?? "";
            if (vehicle.Length > 0 && tool.Length > 0) _config.SaveProfiles(vehicle, tool);
            _config.SaveAppSettings();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "[Restore points] The settings in use could not be saved before the copy");
        }
    }

    /// <summary>Makes the day's point when none was made today (host loop).</summary>
    public void MakeDailyIfDue()
    {
        OwnerThread.Assert(_host, "Restore points");
        var today = _now().Date;
        if (_points.Any(p => p.Kind == RestorePointKind.Daily && p.When.ToLocalTime().Date == today)) return;
        Make(RestorePointKind.Daily, out _);
    }

    // ── deleting, differences ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Deletes a point (host loop). The installer's setup only with the lock open (<see cref="InstallerRefusal"/>);
    /// one the app made never: it goes by itself, the oldest first (<see cref="RestorePoint.AutomaticKept"/>), and the
    /// page offers no Delete for it.</summary>
    public bool Delete(string id, out string? why)
    {
        OwnerThread.Assert(_host, "Restore points");
        why = null;
        var p = Find(id);
        if (p is null) { why = "No such restore point."; return false; }
        if (p.Automatic) { why = "The app's own restore points go by themselves, the oldest first."; return false; }
        if (p.Kind == RestorePointKind.Installer && (why = InstallerRefusal("delete the installer's setup")) is not null) return false;
        try
        {
            Directory.Delete(Path.Combine(Folder, p.Id), recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = "The restore point could not be deleted: " + WhyNot(ex);
            return false;
        }
        _points.Remove(p);
        _damaged.Remove(p.Id);
        if (_diff?.Id == p.Id) _diff = null;
        _log?.LogInformation("[Restore points] Deleted {Id}", p.Id);
        Publish();
        return true;
    }

    /// <summary>Works out what restoring a point would change, for the screens (host loop); null id clears it.</summary>
    public bool ShowDifferences(string? id, out string? why)
    {
        OwnerThread.Assert(_host, "Restore points");
        why = null;
        if (string.IsNullOrEmpty(id)) { _diff = null; Publish(); return true; }
        var p = Find(id);
        if (p is null) { why = "No such restore point."; return false; }
        var rows = new List<SettingDifference>();
        int more = 0;
        try
        {
            var live = ReadLive().ToDictionary(f => f.Path, f => f.Text, StringComparer.Ordinal);
            foreach (var f in p.Files)
            {
                live.TryGetValue(f.Path, out var now);
                more += RestorePoint.AddDifferences(rows, f.Path, now, ReadText(p, f.Path), RestorePoint.MaxDifferences);
            }
            var held = p.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var (path, text) in live)
                if (!held.Contains(path)) more += RestorePoint.AddDifferences(rows, path, text, null, RestorePoint.MaxDifferences);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = "The restore point could not be read: " + WhyNot(ex);
            return false;
        }
        _diff = (p.Id, rows, more);
        Publish();
        return true;
    }

    // ── restoring ───────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Puts a point back (host loop): its files checked against its manifest (a copy changed outside the app is
    /// refused), the settings in use kept first as a point of their own (so this can be undone), then the point's files
    /// put in place, all or none (a file that can't be put in place puts back the ones already moved), and the settings,
    /// the profiles and the NTRIP profiles read again. Files made since the point (a new profile) are left as they are.
    /// </summary>
    public bool Restore(string id, out string? why)
    {
        OwnerThread.Assert(_host, "Restore points");
        why = null;
        var p = Find(id);
        if (p is null) { why = "No such restore point."; return false; }
        var texts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            foreach (var f in p.Files)
            {
                var bytes = File.ReadAllBytes(Path.Combine(Folder, p.Id, Rel(f.Path)));
                if (bytes.LongLength != f.Bytes || Hash(bytes) != f.Sha256)
                {
                    _damaged[p.Id] = f.Path;
                    Publish();
                    why = $"This restore point was changed outside the app ({RestorePoint.Label(f.Path)}): it is not put back.";
                    _log?.LogWarning("[Restore points] {Id} refused: {File} is not the file its manifest names", p.Id, f.Path);
                    return false;
                }
                texts[f.Path] = bytes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _damaged[p.Id] = "missing";
            Publish();
            why = "This restore point is missing a file: it is not put back.";
            _log?.LogWarning(ex, "[Restore points] {Id} refused: a file could not be read", p.Id);
            return false;
        }

        var before = Make(RestorePointKind.BeforeRestore, out var beforeWhy);
        if (before is null)
        {
            why = "The settings in use could not be kept first, so nothing was put back. " + beforeWhy;
            return false;
        }

        if (!PutInPlace(texts, before, out why)) return false;

        try
        {
            _config.LoadAppSettings();
            string vehicle = p.Vehicle, tool = p.Tool;
            if (vehicle.Length == 0 || !File.Exists(Path.Combine(DataRoot, "Vehicles", vehicle + ".json")))
                vehicle = _store.ActiveVehicleProfileName ?? "";
            if (tool.Length == 0 || !File.Exists(Path.Combine(DataRoot, "Tools", tool + ".json")))
                tool = _store.ActiveToolProfileName ?? "";
            if (vehicle.Length > 0 && tool.Length > 0) _config.LoadProfiles(vehicle, tool);
            _ntrip?.LoadProfilesAsync().ContinueWith(
                t => _log?.LogWarning(t.Exception, "[Restore points] The NTRIP profiles were not read again"),
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "[Restore points] {Id} put back, but the settings were not all read again", p.Id);
            why = "The settings were put back, but not all were read again: restart AgOpenWeb.";
        }
        _diff = null;
        _log?.LogInformation("[Restore points] Put back {Id} ({Kind}, {When}); the settings before it are {Before}",
            p.Id, RestorePoint.KeyOf(p.Kind), p.When.ToString("u", CultureInfo.InvariantCulture), before.Id);
        Publish();
        Restored?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private bool PutInPlace(Dictionary<string, byte[]> texts, RestorePointInfo before, out string? why)
    {
        why = null;
        var staged = new List<string>();
        var moved = new List<string>();
        try
        {
            foreach (var (path, bytes) in texts)
            {
                var target = Path.Combine(DataRoot, Rel(path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target + ".restoring", bytes);
                staged.Add(path);
            }
            foreach (var path in staged)
            {
                var target = Path.Combine(DataRoot, Rel(path));
                File.Move(target + ".restoring", target, overwrite: true);
                moved.Add(path);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning(ex, "[Restore points] A file could not be put in place: putting back the {N} moved", moved.Count);
            foreach (var path in moved)
            {
                var target = Path.Combine(DataRoot, Rel(path));
                try
                {
                    var held = before.Files.FirstOrDefault(f => f.Path == path);
                    if (held is null) File.Delete(target);
                    else File.Copy(Path.Combine(Folder, before.Id, Rel(path)), target, overwrite: true);
                }
                catch (Exception undo) when (undo is IOException or UnauthorizedAccessException)
                {
                    _log?.LogError(undo, "[Restore points] {Path} could not be put back as it was", path);
                }
            }
            foreach (var path in staged.Except(moved))
                try { File.Delete(Path.Combine(DataRoot, Rel(path)) + ".restoring"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            why = "A file could not be put in place, so nothing was changed: " + WhyNot(ex);
            return false;
        }
    }

    // ── the files ───────────────────────────────────────────────────────────────────────────────────────────────────

    private sealed record LiveFile(string Path, string Text, byte[] Bytes, string Sha256);

    /// <summary>The files a point holds as they are on the disk now, by path.</summary>
    private List<LiveFile> ReadLive()
    {
        var files = new List<LiveFile>();
        void Add(string rel)
        {
            var bytes = File.ReadAllBytes(Path.Combine(DataRoot, Rel(rel)));
            files.Add(new LiveFile(rel, Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), bytes, Hash(bytes)));
        }
        if (File.Exists(Path.Combine(DataRoot, RestorePoint.SettingsFile))) Add(RestorePoint.SettingsFile);
        foreach (var folder in RestorePoint.Folders)
        {
            var dir = Path.Combine(DataRoot, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var rel = folder + "/" + Path.GetFileName(file);
                if (RestorePoint.IsHeldPath(rel)) Add(rel);
            }
        }
        return files;
    }

    private static bool SameFiles(RestorePointInfo p, List<LiveFile> files) =>
        p.Files.Count == files.Count
        && p.Files.All(f => files.Any(l => l.Path == f.Path && l.Sha256 == f.Sha256));

    private RestorePointInfo Write(string id, RestorePointKind kind, List<LiveFile> files)
    {
        Directory.CreateDirectory(Folder);
        var aside = Path.Combine(Folder, id + ".new");
        if (Directory.Exists(aside)) Directory.Delete(aside, recursive: true);
        foreach (var f in files)
        {
            var target = Path.Combine(aside, Rel(f.Path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, f.Bytes);
        }
        var p = new RestorePointInfo(id, kind, _now(), _store.ActiveVehicleProfileName ?? "", _store.ActiveToolProfileName ?? "",
            files.Select(f => new RestorePointFile(f.Path, f.Sha256, f.Bytes.LongLength)).ToList());
        Directory.CreateDirectory(aside);
        File.WriteAllText(Path.Combine(aside, RestorePoint.ManifestFile), RestorePoint.ToJson(p), new UTF8Encoding(false));
        var final = Path.Combine(Folder, id);
        if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
        Directory.Move(aside, final);
        _points.RemoveAll(x => x.Id == id);
        _damaged.Remove(id);
        _points.Add(p);
        Sort();
        return p;
    }

    private string? ReadText(RestorePointInfo p, string path)
    {
        var file = Path.Combine(Folder, p.Id, Rel(path));
        return File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8).TrimStart('\uFEFF') : null;
    }

    private void ReadFolder()
    {
        _points.Clear();
        _damaged.Clear();
        if (!Directory.Exists(Folder)) { Publish(); return; }
        foreach (var dir in Directory.EnumerateDirectories(Folder))
        {
            var name = Path.GetFileName(dir);
            if (name.EndsWith(".new", StringComparison.Ordinal) && RestorePoint.IsGoodId(name[..^4]))
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                continue;
            }
            if (!RestorePoint.IsGoodId(name)) continue;
            var manifest = Path.Combine(dir, RestorePoint.ManifestFile);
            if (!File.Exists(manifest)) continue;
            try
            {
                var p = RestorePoint.FromJson(File.ReadAllText(manifest, Encoding.UTF8), name, out var why);
                if (p is null) { _log?.LogWarning("[Restore points] {Id} left out: {Why}", name, why); continue; }
                if ((p.Kind == RestorePointKind.Installer) != (name == RestorePoint.InstallerId))
                {
                    _log?.LogWarning("[Restore points] {Id} left out: its kind is not its folder's", name);
                    continue;
                }
                _points.Add(p);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.LogWarning(ex, "[Restore points] {Id} left out: its manifest could not be read", name);
            }
        }
        Sort();
        Publish();
    }

    private void Sort() => _points.Sort((a, b) =>
        a.Kind == RestorePointKind.Installer ? -1 : b.Kind == RestorePointKind.Installer ? 1 : b.When.CompareTo(a.When));

    private void Prune()
    {
        foreach (var (automatic, kept) in new[] { (true, RestorePoint.AutomaticKept), (false, RestorePoint.ByHandKept) })
        {
            var old = _points.Where(p => p.Kind != RestorePointKind.Installer && p.Automatic == automatic)
                .OrderByDescending(p => p.When).Skip(kept).ToList();
            foreach (var p in old)
            {
                try { Directory.Delete(Path.Combine(Folder, p.Id), recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.LogWarning(ex, "[Restore points] {Id} could not be deleted", p.Id);
                    continue;
                }
                _points.Remove(p);
                if (_diff?.Id == p.Id) _diff = null;
            }
        }
    }

    private RestorePointInfo? Find(string? id) =>
        RestorePoint.IsGoodId(id) ? _points.FirstOrDefault(p => p.Id == id) : null;

    private RestorePointInfo? NewestAutomatic() =>
        _points.Where(p => p.Automatic).OrderByDescending(p => p.When).FirstOrDefault();

    private string NewId(RestorePointKind kind)
    {
        var stem = _now().UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + RestorePoint.KeyOf(kind);
        var id = stem;
        for (int n = 2; Directory.Exists(Path.Combine(Folder, id)) || _points.Any(p => p.Id == id); n++)
            id = stem + "-" + n.ToString(CultureInfo.InvariantCulture);
        return id;
    }

    private static string Rel(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string WhyNot(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "no permission",
        DirectoryNotFoundException or FileNotFoundException => "a file or folder is not there",
        _ => "the disk refused it",
    };

    // ── the screens and the bug report ──────────────────────────────────────────────────────────────────────────────

    private void Publish()
    {
        var points = new JsonArray();
        JsonObject? installer = null;
        foreach (var p in _points)
        {
            var o = new JsonObject
            {
                ["id"] = p.Id,
                ["kind"] = RestorePoint.KeyOf(p.Kind),
                ["when"] = p.When.ToUnixTimeMilliseconds(),
                ["vehicle"] = p.Vehicle,
                ["tool"] = p.Tool,
                ["files"] = p.Files.Count,
                ["automatic"] = p.Automatic,
                ["damaged"] = _damaged.ContainsKey(p.Id),
            };
            if (p.Kind == RestorePointKind.Installer) installer = o;
            else points.Add(o);
        }
        JsonObject? diff = null;
        if (_diff is { } d)
        {
            var rows = new JsonArray();
            foreach (var r in d.Rows)
                rows.Add(new JsonObject { ["what"] = r.What, ["key"] = r.Key, ["now"] = r.Now, ["then"] = r.Then });
            diff = new JsonObject { ["id"] = d.Id, ["rows"] = rows, ["more"] = d.More };
        }
        var defaults = new AutoSteerConfig();
        var root = new JsonObject
        {
            ["version"] = _version + 1,
            ["installer"] = installer,
            ["points"] = points,
            ["diff"] = diff,
            ["kept"] = new JsonObject { ["automatic"] = RestorePoint.AutomaticKept, ["byHand"] = RestorePoint.ByHandKept },
            ["steerDefaults"] = new JsonObject { ["wasOffset"] = defaults.WasOffset, ["countsPerDegree"] = defaults.CountsPerDegree },
        };
        _version++;
        _snapshot = new RestorePointSnapshot(_version, root.ToJsonString(JsonOut));
    }

    /// <summary>The lines of the bug report's <c>system_info.txt</c> (host loop): the points, never their settings.</summary>
    public string Describe()
    {
        var installer = _points.FirstOrDefault(p => p.Kind == RestorePointKind.Installer);
        var sb = new StringBuilder();
        sb.Append("Restore points: ").Append(_points.Count(p => p.Kind != RestorePointKind.Installer).ToString(CultureInfo.InvariantCulture));
        sb.Append(installer is null
            ? ", no installer's setup"
            : ", installer's setup of " + installer.When.ToString("u", CultureInfo.InvariantCulture) + $" ({installer.Vehicle} / {installer.Tool})");
        var newest = _points.Where(p => p.Kind != RestorePointKind.Installer).OrderByDescending(p => p.When).FirstOrDefault();
        if (newest is not null)
            sb.Append(", newest ").Append(newest.Id);
        if (_damaged.Count > 0) sb.Append(", changed outside the app: ").Append(string.Join(" ", _damaged.Keys));
        return sb.ToString();
    }
}
