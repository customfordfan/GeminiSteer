// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.GpsOut;

/// <summary>The GPS_Out program on this computer: whether one runs, starting it, and closing the one the app started.</summary>
public interface IGpsOutProcess
{
    /// <summary>A GPS_Out runs on this computer, started by anyone.</summary>
    bool IsRunning();

    /// <summary>Start <paramref name="exePath"/> in its own folder, with no arguments. Throws when it can't.</summary>
    void Start(string exePath);

    /// <summary>Close the GPS_Out this app started, if it still runs (its window asked to close, as AgIO does).</summary>
    void CloseStarted();
}

/// <summary>The real GPS_Out, through <see cref="Process"/>.</summary>
public sealed class GpsOutProcess : IGpsOutProcess
{
    private Process? _started;

    public bool IsRunning()
    {
        var all = Process.GetProcessesByName("GPS_Out");
        foreach (var p in all) p.Dispose();
        return all.Length > 0;
    }

    public void Start(string exePath)
    {
        _started?.Dispose();
        _started = Process.Start(new ProcessStartInfo(exePath)
        {
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Windows did not start it");
    }

    public void CloseStarted()
    {
        if (_started is not { } p) return;
        try { if (!p.HasExited) p.CloseMainWindow(); }
        catch (InvalidOperationException) { /* already gone */ }
        p.Dispose();
        _started = null;
    }
}

/// <summary>What the Network IO card is told: on Windows or not, the path typed, start with the app, GPS_Out running,
/// and the last thing said (why it did not start, or that it did).</summary>
public sealed record GpsOutState(bool Windows, string Path, bool AutoStart, bool Running, string Message);

/// <summary>
/// Starts AgOpenGPS's GPS_Out program with the app, as AgIO's "Auto run GPS_Out" does (fork only; Docs/GPS_RECEIVERS.md,
/// "NMEA out to another device"). GPS_Out turns the position the app sends (PGN 100 and 214, Network IO › Send corrected
/// position) into NMEA on a serial port for a third-party display, seed monitor or rate controller. AgOpenWeb does not
/// ship GPS_Out, so the operator types where GPS_Out.exe is (a folder or the file; Windows' "Copy as path" quotes taken
/// off), or leaves it empty for one beside the app. Only a file named GPS_Out.exe is started: the path comes from a
/// web page any screen on the network may show. Windows only (GPS_Out is a Windows program).
/// <para>
/// Started: at the backend's start with *Start GPS_Out with AgOpenWeb* ticked, or by the card's *Start GPS_Out now*.
/// Not started a second time while one runs. Starting it turns *Send corrected position* on (GPS_Out has nothing to
/// send without it) and says so. At the backend's stop the GPS_Out this app started is asked to close, as AgIO closes
/// it on exit; one started by hand is left alone.
/// </para>
/// <para>
/// Thread: the host loop owns its state: the web commands (posted there by the wiring), its 2 s timer that looks
/// whether GPS_Out runs, <see cref="Start"/> and <see cref="Stop"/>. The web server's broadcast thread reads
/// <see cref="Snapshot"/>, a whole new record made on the host loop and swapped in.
/// </para>
/// </summary>
public sealed class GpsOutService
{
    public const string ExeName = "GPS_Out.exe";

    /// <summary>
    /// The folder beside the app the Windows download puts its own GPS_Out in (<c>deploy/windows/package.sh</c>): a
    /// folder of its own, as GPS_Out is a .NET Framework program whose libraries are not the app's.
    /// </summary>
    public const string BundledFolder = "GPS_Out";

    private readonly ISettingsService _settings;
    private readonly IConfigurationService _config;
    private readonly ConfigurationStore _store;
    private readonly IUiDispatcher _host;
    private readonly IUiTimerFactory _timers;
    private readonly IGpsOutProcess _process;
    private readonly bool _windows;
    private readonly string _appFolder;
    private readonly ILogger? _log;
    private IUiTimer? _timer;
    private bool _running;
    private string _message = "";
    private long _version;
    private volatile Snap _snapshot = new(0, "{}");

    private sealed record Snap(long Version, string Json);

    /// <summary>Something to tell the operator (a toast): GPS_Out started, or why not.</summary>
    public event Action<string>? Notice;

    public GpsOutService(ISettingsService settings, IConfigurationService config, ConfigurationStore store,
        IUiDispatcher host, IUiTimerFactory timers, IGpsOutProcess? process = null, bool? windows = null,
        string? appFolder = null, ILoggerFactory? logs = null)
    {
        _settings = settings;
        _config = config;
        _store = store;
        _host = host;
        _timers = timers;
        _process = process ?? new GpsOutProcess();
        _windows = windows ?? OperatingSystem.IsWindows();
        _appFolder = appFolder ?? AppContext.BaseDirectory;
        _log = logs?.CreateLogger("GpsOut");
        Publish();
    }

    /// <summary>The page's state: a number that changes with every change, and the state as JSON.</summary>
    public (long Version, string Json) Snapshot { get { var s = _snapshot; return (s.Version, s.Json); } }

    public GpsOutState State => new(_windows, _settings.Settings.GpsOutPath ?? "", _settings.Settings.GpsOutAutoStart,
        _running, _message);

    /// <summary>At the backend's start: GPS_Out started when ticked, and the look every 2 s whether it runs.</summary>
    public void Start()
    {
        if (!_windows) return;
        _running = SafeIsRunning();
        if (_settings.Settings.GpsOutAutoStart) Launch("with the app");
        _timer = _timers.Create();
        _timer.Interval = TimeSpan.FromSeconds(2);
        _timer.Tick += (_, _) =>
        {
            bool now = SafeIsRunning();
            if (now == _running) return;
            _running = now;
            Publish();
        };
        _timer.Start();
        Publish();
    }

    /// <summary>At the backend's stop: the GPS_Out this app started is asked to close.</summary>
    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        try { _process.CloseStarted(); }
        catch (Exception ex) { _log?.LogWarning("[GPS_Out] Could not close it: {Message}", ex.Message); }
    }

    /// <summary>The path typed on the card (<c>gpsout.path|text</c>). Kept as typed, quotes taken off.</summary>
    public void SetPath(string typed)
    {
        OwnerThread.Assert(_host, "GPS_Out's settings");
        string path = Clean(typed);
        if (path == (_settings.Settings.GpsOutPath ?? "")) return;
        _settings.Settings.GpsOutPath = path;
        _config.SaveAppSettings();
        var (_, why) = Resolve(path, _appFolder, File.Exists, Directory.Exists);
        _message = why ?? "";
        _log?.LogInformation("[GPS_Out] Path set to \"{Path}\"{Why}", path, why is null ? "" : ": " + why);
        Publish();
    }

    /// <summary>Start GPS_Out with the app, or not (<c>gpsout.auto|1|0</c>).</summary>
    public void SetAutoStart(bool on)
    {
        OwnerThread.Assert(_host, "GPS_Out's settings");
        if (on == _settings.Settings.GpsOutAutoStart) return;
        _settings.Settings.GpsOutAutoStart = on;
        _config.SaveAppSettings();
        _log?.LogInformation("[GPS_Out] Start with AgOpenWeb: {On}", on ? "on" : "off");
        Publish();
    }

    /// <summary>Start GPS_Out now (<c>gpsout.start</c>).</summary>
    public void StartNow()
    {
        OwnerThread.Assert(_host, "GPS_Out");
        Launch("from the screen");
    }

    private void Launch(string how)
    {
        if (!_windows)
        {
            Say("GPS_Out runs on Windows only.");
            return;
        }
        var (exe, why) = Resolve(_settings.Settings.GpsOutPath ?? "", _appFolder, File.Exists, Directory.Exists);
        if (exe is null)
        {
            Say("GPS_Out not started: " + why);
            return;
        }
        if (SafeIsRunning())
        {
            _running = true;
            Say("GPS_Out is already running.");
            return;
        }
        try
        {
            _process.Start(exe);
        }
        catch (Exception ex)
        {
            Say("GPS_Out not started: " + ex.Message);
            return;
        }
        _running = true;
        string said = "GPS_Out started.";
        if (!_store.Connections.SendCorrectedPosition)
        {
            // GPS_Out reads the position the app sends; without it it has nothing to send on.
            _store.Connections.SendCorrectedPosition = true;
            _config.SaveAppSettings();
            said += " Send corrected position turned on: GPS_Out needs it.";
        }
        _log?.LogInformation("[GPS_Out] Started {How}: {Exe}", how, exe);
        Say(said);
    }

    private void Say(string what)
    {
        _message = what;
        _log?.LogInformation("[GPS_Out] {What}", what);
        Publish();
        Notice?.Invoke(what);
    }

    private bool SafeIsRunning()
    {
        try { return _process.IsRunning(); }
        catch (Exception) { return false; }
    }

    private void Publish()
    {
        var json = JsonSerializer.Serialize(new
        {
            windows = _windows,
            path = _settings.Settings.GpsOutPath ?? "",
            auto = _settings.Settings.GpsOutAutoStart,
            running = _running,
            message = _message,
        });
        _snapshot = new Snap(++_version, json);
    }

    /// <summary>A path as typed: spaces and the quotes Windows' "Copy as path" puts round it taken off.</summary>
    public static string Clean(string? typed)
    {
        string s = (typed ?? "").Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1].Trim();
        return s;
    }

    /// <summary>
    /// The GPS_Out.exe to start for a path typed, or why none: empty is the one beside the app, else the copy the
    /// Windows download brings in its <c>GPS_Out</c> folder (<see cref="BundledFolder"/>); a folder is its
    /// GPS_Out.exe; a file must be named GPS_Out.exe (any letter case) and be there.
    /// </summary>
    public static (string? Exe, string? Why) Resolve(string typed, string appFolder,
        Func<string, bool> fileExists, Func<string, bool> folderExists)
    {
        string path = Clean(typed);
        if (path.Length == 0)
        {
            string beside = Join(appFolder, ExeName);
            if (fileExists(beside)) return (beside, null);
            string bundled = Join(Join(appFolder, BundledFolder), ExeName);
            return fileExists(bundled)
                ? (bundled, null)
                : (null, "type where GPS_Out.exe is (the folder AgOpenGPS is in, or the file).");
        }
        if (folderExists(path)) path = Join(path, ExeName);
        if (!string.Equals(FileName(path), ExeName, StringComparison.OrdinalIgnoreCase))
            return (null, "only a program named GPS_Out.exe can be started.");
        if (!fileExists(path))
            return (null, $"there is no {ExeName} at {path}.");
        return (path, null);
    }

    // On the path's own separators, so a Windows path reads the same wherever the tests run.
    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    private static string Join(string folder, string file)
    {
        if (folder.Length == 0) return file;
        if (folder[^1] is '\\' or '/') return folder + file;
        return folder + (folder.Contains('\\') ? "\\" : "/") + file;
    }
}
