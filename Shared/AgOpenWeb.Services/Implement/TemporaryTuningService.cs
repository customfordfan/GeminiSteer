// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// TEMPORARY (fork only; Docs/TEMPORARY_TUNING.md says how to remove it). Two things for the first field drives of
/// steering for the implement: the tuning page's numbers (<see cref="TemporaryTuning"/>, kept in
/// <c>ImplementSteer/temporary-tuning.json</c>, changed only by hand on the screen, refused with AutoSteer on), and the
/// live feed: every <see cref="SendEverySeconds"/> the implement's rows (without any map position), the learning's
/// numbers and each stop are written as a new file in a private GitHub repository. The feed only sends: nothing is ever
/// read back from it, so it can't change the steering.
///
/// <para><b>Thread.</b> The host loop owns its state: its 1 Hz timer, the rows and stops it is given, and every change
/// from the screen. The upload runs on the thread pool on a copy of the lines and posts its answer back. The web
/// server's threads read <see cref="Json"/> only, one string replaced whole.</para>
/// </summary>
public sealed class TemporaryTuningService
{
    public const string TuningFile = "temporary-tuning.json";
    public const string FeedFile = "temporary-live-feed.json";
    /// <summary>Filled in on the page, so only the key has to be pasted.</summary>
    public const string DefaultRepo = "customfordfan/claudesteer-feed";
    public const int SendEverySeconds = 15;
    /// <summary>Lines kept while there is no internet (an hour of driving); the oldest go first.</summary>
    public const int MaxWaiting = 40_000;
    /// <summary>Lines in one file at most.</summary>
    public const int MaxPerFile = 3000;

    /// <summary>The row's columns sent: no latitude, longitude, field coordinates or screen messages (those can name a
    /// field).</summary>
    public static readonly IReadOnlyList<string> Columns =
    [
        "tablet_utc", "paired", "time_diff_s", "impl_fix", "impl_sats", "impl_hdop", "impl_age", "impl_speed_kmh",
        "impl_receiver_heading", "impl_roll_raw", "impl_roll_used", "impl_heading", "across_cm", "along_cm",
        "heading_diff", "tractor_heading", "tractor_speed_kmh", "tractor_roll", "steer_angle", "xte_cm", "autosteer",
        "tractor_fix", "tractor_rtk_hold_m", "no_pose", "impl_work_input", "impl_xte_cm", "impl_steer",
        "impl_steer_est_cm", "impl_steer_pred_cm", "autosteer_off", "tractor_checks",
    ];

    private readonly ImplementSteerService _steer;
    private readonly IUiDispatcher _host;
    private readonly IGpsPipelineService? _pipeline;
    private readonly ImplementGpsService? _gps;
    private readonly ILogger? _log;
    private readonly IUiTimer _timer;
    private readonly HttpClient _http;
    private readonly string _folder;
    private readonly int[] _columns;
    private readonly Queue<string> _waiting = new();
    private string _repo = DefaultRepo, _key = "", _sent = "", _problem = "";
    private bool _feedOn, _sending, _stopped;
    private int _seconds;
    private long _dropped;
    private volatile string _json = "{}";

    public TemporaryTuningService(ImplementSteerService steer, IUiDispatcher host, IUiTimerFactory timers,
        IGpsPipelineService? pipeline = null, ImplementGpsService? gps = null, ILoggerFactory? logs = null,
        HttpMessageHandler? handler = null)
    {
        _steer = steer;
        _host = host;
        _pipeline = pipeline;
        _gps = gps;
        _log = logs?.CreateLogger("TemporaryTuning");
        _folder = steer.Folder;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(20);
        var header = ImplementGpsLog.Header.Split(',');
        _columns = Columns.Select(c => Array.IndexOf(header, c)).Where(i => i >= 0).ToArray();
        _timer = timers.Create();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => Tick();
        LoadTuning();
        LoadFeed();
        Publish();
    }

    /// <summary>What the page shows, as JSON. Never holds the key.</summary>
    public string Json => _json;

    /// <summary>A toast for the operator, on the host loop.</summary>
    public event Action<string>? Notice;

    public void Start()
    {
        if (_gps is not null) _gps.RowMade += OnRow;
        _steer.Notice += OnStop;
        _timer.Start();
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _timer.Stop();
        if (_gps is not null) _gps.RowMade -= OnRow;
        _steer.Notice -= OnStop;
    }

    /// <summary>One number changed by hand. Refused with AutoSteer on: the steering is never changed under the
    /// tractor.</summary>
    public void Set(string key, double value)
    {
        OwnerThread.Assert(_host, "The temporary tuning page");
        var next = _steer.Tune.With(key, Math.Round(value, 4));
        if (next is null) { Notice?.Invoke("Not changed: that value is outside the range"); return; }
        Take(next, $"{key} = {value.ToString(CultureInfo.InvariantCulture)}");
    }

    public void Reset()
    {
        OwnerThread.Assert(_host, "The temporary tuning page");
        Take(TemporaryTuning.Default, "everything back to the built-in values");
    }

    private void Take(TemporaryTuning next, string what)
    {
        if (_pipeline?.IsAutoSteerEngaged == true)
        {
            Notice?.Invoke("Turn AutoSteer off first: the steering is never changed under the tractor");
            return;
        }
        _steer.Tune = next;
        _log?.LogInformation("[Temporary tuning] {What}", what);
        Save(TuningFile, TuningNumbersNow());
        Publish();
    }

    private Dictionary<string, double> TuningNumbersNow() =>
        TemporaryTuning.Numbers.ToDictionary(n => n.Key, n => _steer.Tune.Get(n.Key));

    /// <summary>Where the feed goes and its key (empty: the one kept).</summary>
    public void SetFeedPlace(string repo, string key)
    {
        OwnerThread.Assert(_host, "The live feed's place");
        repo = repo.Trim();
        var parts = repo.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            Notice?.Invoke("Live feed: write the storage place as name/repository");
            return;
        }
        _repo = repo;
        key = key.Trim();
        if (key.Length > 0 && key.All(c => c is > ' ' and < '\x7f')) _key = key;
        _problem = "";
        SaveFeed();
        Publish();
    }

    public void SetFeed(bool on)
    {
        OwnerThread.Assert(_host, "The live feed");
        if (on && (_repo.Length == 0 || _key.Length == 0))
        {
            Notice?.Invoke("Live feed: paste the key and press Save first");
            return;
        }
        _feedOn = on;
        _seconds = 0;
        if (!on) _waiting.Clear();
        _problem = "";
        _log?.LogInformation("[Live feed] {OnOff}", on ? "on" : "off");
        SaveFeed();
        Publish();
    }

    private void OnRow(string row)
    {
        if (!_feedOn) return;
        var fields = Split(row);
        var b = new StringBuilder("R");
        foreach (int i in _columns) b.Append(',').Append(i < fields.Count ? fields[i] : "");
        Add(b.ToString());
    }

    private void OnStop(string text)
    {
        if (_feedOn) Add("E," + Now() + "," + text.Replace('\r', ' ').Replace('\n', ' '));
    }

    private void Add(string line)
    {
        _waiting.Enqueue(line);
        while (_waiting.Count > MaxWaiting) { _waiting.Dequeue(); _dropped++; }
    }

    internal void Tick()
    {
        OwnerThread.Assert(_host, "The live feed's tick");
        if (_feedOn)
        {
            var learning = _steer.Link.LearningNow;
            var view = _steer.View;
            Add(string.Create(CultureInfo.InvariantCulture,
                $"L,{Now()},{{\"on\":{(view.On ? "true" : "false")},\"autosteer\":{(_pipeline?.IsAutoSteerEngaged == true ? "true" : "false")},\"whyNot\":{JsonSerializer.Serialize(view.WhyNot)},\"learning\":{(learning.Length > 0 ? learning : "null")}}}"));
            if (++_seconds >= SendEverySeconds && !_sending) { _seconds = 0; _ = SendAsync(); }
        }
        Publish();
    }

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>The next file: what is in force first, the columns, then the oldest lines waiting. Taken off the queue
    /// only once stored.</summary>
    internal async Task SendAsync()
    {
        if (_sending || _waiting.Count == 0) return;
        _sending = true;
        var lines = _waiting.Take(MaxPerFile).ToList();
        long droppedBefore = _dropped;
        var now = DateTime.UtcNow;
        var file = new StringBuilder();
        file.Append("M,").Append(JsonSerializer.Serialize(new
        {
            sent = Now(), pair = _steer.Link.Settings.Pair, tuning = TuningNumbersNow(), dropped = _dropped,
        })).Append('\n');
        file.Append('H');
        foreach (var c in Columns) file.Append(',').Append(c);
        file.Append('\n');
        foreach (var l in lines) file.Append(l).Append('\n');
        string url = string.Create(CultureInfo.InvariantCulture,
            $"https://api.github.com/repos/{_repo}/contents/feed/{now:yyyy-MM-dd}/{now:HHmmss-fff}.csv");
        string key = _key, text = file.ToString();
        string problem = await Task.Run(() => Upload(url, key, text)).ConfigureAwait(false);
        _host.Post(() =>
        {
            _sending = false;
            _problem = problem;
            if (problem.Length == 0)
            {
                _sent = Now();
                // lines dropped while sending came off the front: fewer of the sent ones are still there
                long gone = _dropped - droppedBefore;
                for (long i = gone; i < lines.Count && _waiting.Count > 0; i++) _waiting.Dequeue();
            }
            else _log?.LogWarning("[Live feed] Not sent: {Problem}", problem);
            Publish();
        });
    }

    private async Task<string> Upload(string url, string key, string text)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.UserAgent.ParseAdd("AgOpenWeb-temporary-feed");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                message = "Live feed", content = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
            }), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            return (int)response.StatusCode switch
            {
                >= 200 and < 300 => "",
                401 => "The key was not accepted",
                403 or 404 => "The key has no access to that storage place",
                var code => "GitHub answered " + code.ToString(CultureInfo.InvariantCulture),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
        {
            return "No connection (" + ex.GetType().Name + ")";
        }
    }

    private void Publish() => _json = JsonSerializer.Serialize(new
    {
        numbers = TemporaryTuning.Numbers.Select(n => new
        {
            key = n.Key, group = n.Group, name = n.Name, help = n.Help, unit = n.Unit, value = _steer.Tune.Get(n.Key),
            usual = n.Default, min = n.Min, max = n.Max, step = n.Step,
        }),
        feed = new { on = _feedOn, repo = _repo, hasKey = _key.Length > 0, sent = _sent, problem = _problem, waiting = _waiting.Count },
    });

    private void LoadTuning()
    {
        if (Read<Dictionary<string, double>>(TuningFile) is not { } kept) return;
        var tune = TemporaryTuning.Default;
        foreach (var (key, value) in kept) tune = tune.With(key, value) ?? tune;
        if (tune != TemporaryTuning.Default) _steer.Tune = tune;
    }

    private sealed record Feed(string Repo, string Key, bool On);

    private void LoadFeed()
    {
        if (Read<Feed>(FeedFile) is not { } f) return;
        _repo = string.IsNullOrEmpty(f.Repo) ? DefaultRepo : f.Repo; _key = f.Key ?? "";
        _feedOn = f.On && _repo.Length > 0 && _key.Length > 0;
    }

    private void SaveFeed() => Save(FeedFile, new Feed(_repo, _key, _feedOn));

    private T? Read<T>(string name) where T : class
    {
        try
        {
            string file = Path.Combine(_folder, name);
            return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.LogWarning("[Temporary tuning] {File} could not be read: {Error}", name, ex.Message);
            return null;
        }
    }

    private void Save<T>(string name, T value)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, name), JsonSerializer.Serialize(value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[Temporary tuning] {File} could not be saved: {Error}", name, ex.Message);
        }
    }

    /// <summary>A CSV line's fields, a quoted one kept with its quotes.</summary>
    internal static List<string> Split(string line)
    {
        var fields = new List<string>();
        int from = 0;
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ',' && !quoted) { fields.Add(line[from..i]); from = i + 1; }
        }
        fields.Add(line[from..]);
        return fields;
    }
}
