// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Logging;

/// <summary>
/// The whole day's logs kept on the disk (fork only), so a field job can be looked at whole afterwards. A bug report
/// holds the last 5 minutes of the GPS cycle (the recorder's ring, <c>gps_data_log.csv</c>), and a tester does not
/// always make his report within 5 minutes of what he reports, nor one in every job (Renato, 7 Dec 2026). Every GPS
/// cycle is written to <c>&lt;data folder&gt;/DayLogs/gps_yyyy-MM-dd.csv</c> (the columns and rows of
/// <c>gps_data_log.csv</c>) and every line of the app's log to <c>DayLogs/log_yyyy-MM-dd.txt</c> (as <c>logs.txt</c>
/// has them, the Debug lines too), one file of each per day of the computer's calendar. A report made for Renato's
/// version's own service takes what was written since the last report sent (<see cref="AddToReport"/>), the
/// implement's GPS file (<c>ImplementGps/</c>) too, so a report at the end of a job holds the whole job.
///
/// <para>Nothing is added to the GPS cycle: the recorder already keeps each cycle in its ring (on the host loop), and
/// the writer takes what is new from it once a second, copied under the recorder's lock into an array of its own made
/// once, and the log store's new lines the same way. The ring holds 5 minutes, so only a disk slow for that long loses
/// rows, and they are counted. A day's file stops at <see cref="DefaultMaxDayFileBytes"/>; the folder is kept under
/// <see cref="DefaultMaxFolderBytes"/> by deleting whole days, the oldest first, never today's; nothing is written
/// while the disk has less than <see cref="DefaultMinFreeBytes"/> free. Fork Extras › Whole day's logs off: nothing is
/// written (what comes meanwhile is passed over) and the page asks for none in a report.</para>
///
/// <para><b>Thread.</b> The writer task owns the day files: it opens, writes, flushes and closes them and deletes the
/// old days, and its state is its own. <see cref="Start"/> and <see cref="Stop"/> run on the host loop (the
/// backend's); the stop waits up to 2 s for the writer to write what is left. <see cref="AddToReport"/> runs on the
/// bug report's own thread and only reads the files (opened shared, up to their last whole line);
/// <see cref="MarkSent"/> runs on the outbox's task. What was sent (each kind's file and how far,
/// <see cref="SentFileName"/>) is read and written by those two under one lock. <see cref="Describe"/> reads numbers
/// the writer keeps, from any thread.</para>
/// </summary>
public sealed class DayLogService
{
    public const string FolderName = "DayLogs";
    public const string GpsPrefix = "gps_";
    public const string LogPrefix = "log_";

    /// <summary>What the reports sent took of each kind of file: <c>kind \t file \t bytes</c>, one line each.</summary>
    public const string SentFileName = "sent.txt";

    /// <summary>Where a report holds the files: <c>day_logs/</c>, with <see cref="RangesEntry"/> and a README.</summary>
    public const string ReportFolder = "day_logs/";
    /// <summary>The parts of each file a report holds: <c>kind \t file \t from \t to</c> (bytes), read again when the
    /// report is sent (<see cref="MarkSent"/>).</summary>
    public const string RangesEntry = ReportFolder + "ranges.txt";
    public const string ReadmeEntry = ReportFolder + "README.txt";

    /// <summary>A day's file stops here: 10 GPS rows a second make about 150 MB in 24 h, and a flood of log lines must
    /// not fill the tablet.</summary>
    public const long DefaultMaxDayFileBytes = 256L * 1024 * 1024;
    /// <summary>The folder is kept under this: some 30 working days of 10 hours.</summary>
    public const long DefaultMaxFolderBytes = 2L * 1024 * 1024 * 1024;
    /// <summary>Nothing is written while the disk has less than this free.</summary>
    public const long DefaultMinFreeBytes = 512L * 1024 * 1024;
    /// <summary>What one report takes of the log and of the implement's GPS at most, the newest, before the zip packs
    /// them; the tractor's GPS rows twice that, some 14 hours at 10 a second (170 bytes a row). The zip packs the rows to
    /// about 30 %, the log lines to 9 % and the implement's rows to 13 % (Renato's reports of 5 Dec 2026), so a report
    /// with all three full is some 40 MB, under the 50 MB the report service takes.</summary>
    public const long DefaultReportBytesPerKind = 48L * 1024 * 1024;
    /// <summary>A report with the day's logs in it is no bigger than this once they are in: the report service takes
    /// 50 MB, and room is left for a screenshot or a photo added after (<c>BugReportAttachments</c> refuses one that
    /// would take the report past the service's limit). The day's logs are measured in the zip as they go in.</summary>
    public const long DefaultReportZipCap = 40L * 1024 * 1024;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private const long TidyEveryMs = 60_000;
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>A kind of file a report takes: its folder in the data folder, its name before the day and its
    /// extension, whether its first line names the columns (given again to a part that starts further in), how many
    /// times <see cref="DefaultReportBytesPerKind"/> a report takes of it, and the share of its bytes the zip is taken
    /// to keep (a little more than measured on Renato's reports: GPS rows 30 %, log lines 9 %, the implement's 13 %).</summary>
    private sealed record Kind(string Key, string Folder, string Prefix, string Extension, bool HasHeader, int Room, double Packed);

    private readonly Kind[] _kinds =
    {
        new("gps", FolderName, GpsPrefix, ".csv", true, 2, 0.35),
        new("log", FolderName, LogPrefix, ".txt", false, 1, 0.15),
        new("implement", Implement.ImplementGpsLog.FolderName, "ImplementGps_", ".csv", true, 1, 0.2),
    };

    private readonly GpsDataRecorder _recorder;
    private readonly LogStore _logs;
    private readonly ConfigurationStore _store;
    private readonly ILogger? _log;
    private readonly string _dataFolder, _folder;
    private readonly long _maxFolderBytes, _minFreeBytes, _reportBytesPerKind, _reportZipCap;
    private readonly Func<DateTime> _now;

    // What was sent is read and written under one lock for the process: a report sent by the backend before this one
    // (on Android and iOS the process outlives it) is marked by that backend's service on the same file.
    private static readonly object SentLock = new();

    // the writer's own (see the class comment)
    private readonly GpsDataRecorder.GpsRecord[] _rows = new GpsDataRecorder.GpsRecord[600];
    private readonly List<LogEntry> _lines = new();
    private readonly StringBuilder _text = new(1024);
    private readonly DayFile _gps, _logFile;
    private long _gpsNext, _logNext;

    // How far each log store's lines and each recorder's rows were written, for the process (on Android and iOS the
    // process outlives the backend, and the next backend's service goes on from there instead of writing again what the
    // ring still holds; the first one starts from the first, so what came before it was made is written too).
    private static readonly ConditionalWeakTable<LogStore, StrongBox<long>> Written = new();
    private static readonly ConditionalWeakTable<GpsDataRecorder, StrongBox<long>> RowsWritten = new();

    // The writer of each folder in the process: a writer starts only once the one before it on the same files has
    // ended (a stop waits 2 s for it, and one held up by the disk longer goes on after that).
    private static readonly Dictionary<string, Task> Writers = new(StringComparer.Ordinal);
    private long _lastTidyMs = long.MinValue;
    private volatile bool _lowDisk;
    private long _rowsLost, _linesLost, _notWritten;
    private long _gpsDroppedTold, _logDroppedTold; // the writer's

    private CancellationTokenSource? _stop;
    private Task? _writer;

    public DayLogService(GpsDataRecorder recorder, LogStore logs, ConfigurationStore store, ILoggerFactory? loggers = null,
        string? dataFolder = null, long maxDayFileBytes = DefaultMaxDayFileBytes, long maxFolderBytes = DefaultMaxFolderBytes,
        long minFreeBytes = DefaultMinFreeBytes, long reportBytesPerKind = DefaultReportBytesPerKind,
        Func<DateTime>? localNow = null, long reportZipCap = DefaultReportZipCap)
    {
        _recorder = recorder;
        _logs = logs;
        _store = store;
        _log = loggers?.CreateLogger("DayLog");
        _dataFolder = dataFolder ?? AppDataRoot.Documents;
        _folder = Path.Combine(_dataFolder, FolderName);
        _maxFolderBytes = maxFolderBytes;
        _minFreeBytes = minFreeBytes;
        _reportBytesPerKind = reportBytesPerKind;
        _reportZipCap = reportZipCap;
        _now = localNow ?? (() => DateTime.Now);
        _gps = new DayFile(_folder, GpsPrefix, ".csv", GpsDataRecorder.Header, maxDayFileBytes);
        _logFile = new DayFile(_folder, LogPrefix, ".txt", null, maxDayFileBytes);
        // From the first GPS cycle and the log's first line, or where the backend before this one in the process
        // stopped: the cycles and what the app said as it started, before this was made, are in the day's file too.
        _gpsNext = Volatile.Read(ref RowsWritten.GetOrCreateValue(recorder).Value);
        _logNext = Volatile.Read(ref Written.GetOrCreateValue(logs).Value);
    }

    /// <summary>On the host loop, from <c>WebBackend.StartServices</c>: the writer starts.</summary>
    public void Start()
    {
        lock (Writers)
        {
            if (_writer is { IsCompleted: false } && _stop is { IsCancellationRequested: false }) return;
            _stop = new CancellationTokenSource();
            var stop = _stop.Token;
            // After the writer before it on these files, this service's or another backend's, has ended: a stop waits
            // 2 s for it, and one the disk holds up longer would write the same files beside this one.
            var before = Writers.TryGetValue(_folder, out var w) ? w : Task.CompletedTask;
            var writer = before.ContinueWith(_ => WriteLoopAsync(stop), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            _writer = Writers[_folder] = writer;
            string folder = _folder;
            writer.ContinueWith(t => { lock (Writers) if (Writers.TryGetValue(folder, out var now) && now == t) Writers.Remove(folder); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>On the host loop, from <c>WebBackend.StopServices</c>: what is left is written and the files closed,
    /// waited for up to 2 s. A writer the disk holds up longer is still followed, so the next start waits for it.</summary>
    public void Stop()
    {
        var writer = _writer;
        if (writer == null) return;
        _stop?.Cancel();
        try { writer.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
    }

    /// <summary>Has the writer ended? For tests.</summary>
    internal bool WriterEnded => _writer is null or { IsCompleted: true };

    /// <summary>How many passes this service's writer has begun. For tests.</summary>
    internal int PassesMade => Volatile.Read(ref _passesMade);
    private int _passesMade;

    private async Task WriteLoopAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                bool last = stop.IsCancellationRequested;
                if (!last)
                {
                    try { await Task.Delay(Interval, stop).ConfigureAwait(false); }
                    catch (OperationCanceledException) { last = true; }
                }
                try { Pass(); }
                catch (Exception ex) { _log?.LogWarning(ex, "[DayLog] Writing the day's logs failed"); }
                if (last) break;
            }
        }
        finally
        {
            _gps.Close();
            _logFile.Close();
            TellDropped();
        }
    }

    /// <summary>One pass of the writer: the GPS rows and log lines made since the last, written and flushed, and once a
    /// minute the disk looked at. The writer's; a test calls it with no writer started.</summary>
    internal void Pass()
    {
        Interlocked.Increment(ref _passesMade);
        // On from where any writer of this recorder and log got to: one started after another's end (a new backend's,
        // or this one's again) does not write again what that one wrote.
        _gpsNext = Math.Max(_gpsNext, Volatile.Read(ref RowsWritten.GetOrCreateValue(_recorder).Value));
        _logNext = Math.Max(_logNext, Volatile.Read(ref Written.GetOrCreateValue(_logs).Value));
        long nowMs = Environment.TickCount64;
        if (_lastTidyMs == long.MinValue || nowMs - _lastTidyMs >= TidyEveryMs)
        {
            _lastTidyMs = nowMs;
            TellDropped();
            Tidy();
        }
        bool on = _store.ForkExtras.IsOn(ForkExtra.DayLogs);
        bool write = on && !_lowDisk;
        if (!on)
        {   // switched off: the files let go, nothing written, what comes meanwhile passed over
            _gps.Close();
            _logFile.Close();
        }

        int n;
        do
        {
            n = _recorder.CopySince(_gpsNext, _rows, out _gpsNext, out long lost);
            Volatile.Write(ref RowsWritten.GetOrCreateValue(_recorder).Value, _gpsNext);
            if (!on) continue;
            if (lost > 0) Interlocked.Add(ref _rowsLost, lost);
            if (!write) { Interlocked.Add(ref _notWritten, n); continue; }
            for (int i = 0; i < n; i++)
            {
                _text.Clear();
                GpsDataRecorder.AppendRow(_text, _rows[i]);
                _gps.Write(_rows[i].Timestamp.ToLocalTime(), _text);
            }
        } while (n == _rows.Length);

        _logNext = _logs.CopySince(_logNext, _lines, out long linesLost);
        Volatile.Write(ref Written.GetOrCreateValue(_logs).Value, _logNext);
        if (on)
        {
            if (linesLost > 0) Interlocked.Add(ref _linesLost, linesLost);
            if (!write) Interlocked.Add(ref _notWritten, _lines.Count);
            else
                foreach (var line in _lines)
                {
                    _text.Clear();
                    line.AppendTo(_text);
                    _logFile.Write(line.Timestamp, _text);
                }
        }
        _lines.Clear();
        if (write)
        {
            _gps.Flush();
            _logFile.Flush();
        }
    }

    /// <summary>For tests with no writer started: the files closed, as the writer's end does.</summary>
    internal void CloseFiles()
    {
        _gps.Close();
        _logFile.Close();
        TellDropped();
    }

    // The lines not written since the last note (refused by the disk, or past the day's size), said in the app's log once a minute and as the writer ends: the
    // count in Describe is this run's, and the log keeps it past a restart (logs.txt in a report, and the day's log
    // file once the disk takes lines again, from the next writer if not this one).
    private void TellDropped()
    {
        TellDropped(_gps, "GPS rows", ref _gpsDroppedTold);
        TellDropped(_logFile, "log lines", ref _logDroppedTold);
    }

    private void TellDropped(DayFile file, string what, ref long told)
    {
        long dropped = file.Dropped;
        if (dropped <= told) return;
        _log?.LogWarning("[DayLog] {Count} {What} not written to the day's file ({Why})", dropped - told, what,
            file.Error ?? file.LastFailure ?? "not known");
        told = dropped;
    }

    // Once a minute on the writer: the disk's free space, and the folder kept under its size by deleting whole days,
    // the oldest first, never today's nor a day being written.
    private void Tidy()
    {
        bool wasLow = _lowDisk;
        _lowDisk = FreeBytes(_folder) is long free && free < _minFreeBytes;
        if (_lowDisk != wasLow)
        {
            if (_lowDisk) _log?.LogWarning("[DayLog] Less than {Mb} MB free on the disk: the day's logs are not written", _minFreeBytes >> 20);
            else _log?.LogInformation("[DayLog] Room on the disk again: the day's logs are written");
        }
        if (!Directory.Exists(_folder)) return;
        var days = new SortedDictionary<string, List<FileInfo>>(StringComparer.Ordinal);
        long total = 0;
        foreach (var f in new DirectoryInfo(_folder).EnumerateFiles())
        {
            var day = DayOf(f.Name, GpsPrefix, ".csv") ?? DayOf(f.Name, LogPrefix, ".txt");
            if (day == null) continue;
            if (!days.TryGetValue(day, out var list)) days[day] = list = new List<FileInfo>();
            list.Add(f);
            total += f.Length;
        }
        if (total <= _maxFolderBytes) return;
        string today = Day(_now());
        foreach (var (day, files) in days)
        {
            if (total <= _maxFolderBytes) break;
            if (string.CompareOrdinal(day, today) >= 0 || day == _gps.OpenDay || day == _logFile.OpenDay) continue;
            foreach (var f in files)
            {
                long length = f.Length;
                try { f.Delete(); total -= length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.LogWarning("[DayLog] Could not delete {File}: {Why}", f.Name, ex.Message);
                }
            }
            _log?.LogInformation("[DayLog] Deleted the logs of {Day}: the folder is kept under {Mb} MB", day, _maxFolderBytes >> 20);
        }
    }

    // The free space on the disk that holds the folder, or null when the system can't say.
    private static long? FreeBytes(string folder)
    {
        try
        {
            string at = OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(folder))! : NearestExisting(folder);
            return new DriveInfo(at).AvailableFreeSpace;
        }
        catch (Exception) { return null; }
    }

    private static string NearestExisting(string folder)
    {
        var d = Path.GetFullPath(folder);
        while (!Directory.Exists(d) && Path.GetDirectoryName(d) is { } up) d = up;
        return d;
    }

    /// <summary>The day in a file's name (<c>gps_yyyy-MM-dd.csv</c>, or <c>..._2.csv</c> and on for another build's
    /// columns), or null for a name that is not one.</summary>
    internal static string? DayOf(string name, string prefix, string extension)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(extension, StringComparison.Ordinal)
            || name.Length < prefix.Length + 10 + extension.Length) return null;
        var day = name.Substring(prefix.Length, 10);
        if (!DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
        var rest = name.Substring(prefix.Length + 10, name.Length - prefix.Length - 10 - extension.Length);
        return rest.Length == 0 || (rest.Length > 1 && rest[0] == '_' && rest.Skip(1).All(char.IsAsciiDigit)) ? day : null;
    }

    private static string Day(DateTime local) => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>One line for the bug report: the files written today, and what was not written. Any thread.</summary>
    public string Describe()
    {
        if (!_store.ForkExtras.IsOn(ForkExtra.DayLogs)) return "Day logs: off (Fork Extras)";
        var b = new StringBuilder("Day logs: ");
        b.Append(_gps.Describe()).Append("; ").Append(_logFile.Describe());
        long lost = Interlocked.Read(ref _rowsLost), lines = Interlocked.Read(ref _linesLost), not = Interlocked.Read(ref _notWritten);
        if (lost > 0) b.Append(CultureInfo.InvariantCulture, $"; {lost} GPS rows gone from the ring before they were written");
        if (lines > 0) b.Append(CultureInfo.InvariantCulture, $"; {lines} log lines gone before they were written");
        if (not > 0) b.Append(CultureInfo.InvariantCulture, $"; {not} rows and lines not written (disk nearly full)");
        if (_lowDisk) b.Append("; NOT WRITING: the disk is nearly full");
        return b.ToString();
    }

    // ---- The report ---------------------------------------------------------------------------------------------

    /// <summary>A part of a file a report takes: its name, its path, and the bytes from and to (a whole line each).</summary>
    private sealed record Part(Kind Kind, string Name, string Path, long From, long To);

    /// <summary>
    /// Adds to a bug report the day's files written since the last report sent (<see cref="SentFileName"/>; with none
    /// sent yet, today's): the GPS rows, the log lines and the implement's GPS, under <see cref="ReportFolder"/>, each
    /// kind at most the newest <see cref="DefaultReportBytesPerKind"/> (the GPS rows twice that), with <see cref="RangesEntry"/> (read again when
    /// the report is sent) and a README that says what is in and what was left out. A part that starts in the middle of
    /// a file gets the file's first line again (the columns). On the report's own thread: it only reads the files.
    /// <paramref name="zipBytes"/> says how big the zip is so far (its stream's position): the day's logs never take it
    /// past <see cref="DefaultReportZipCap"/> less <see cref="ZipTail"/>, whole lines only, the GPS rows first, and what
    /// does not go in stays for the next report. It is asked for: a report with no measure of its zip had no cap.
    /// </summary>
    public void AddToReport(ZipArchive archive, Func<long> zipBytes)
    {
        Dictionary<string, (string File, long To)> sent;
        lock (SentLock) sent = ReadSent();
        string today = Day(_now());
        var ranges = new StringBuilder();
        var readme = new StringBuilder();
        readme.Append("The day's logs written since the last report sent from this computer (Renato's version only;\n")
            .Append("Fork Extras: Whole day's logs). Kept on the computer in the data folder's DayLogs and ImplementGps.\n")
            .Append("  gps_*.csv: every GPS cycle, the columns of gps_data_log.csv (timestamp = UTC time of day).\n")
            .Append("  log_*.txt: every line of the app's log, as logs.txt (local time), Debug lines too.\n")
            .Append("  ImplementGps_*.csv: the implement's GPS (Network IO, Implement GPS), when it was on.\n")
            .Append(CultureInfo.InvariantCulture, $"Made {_now():yyyy-MM-dd HH:mm:ss} (local). {Describe()}\n\n");
        bool any = false;
        // The room the zip has for them: each kind's part of it by what its parts are taken to pack to, so a report
        // whose other parts are big still has some of each, the newest; the rest is left out as a report's room is.
        var unsent = new List<(Kind Kind, List<Part> Parts, long LeftOut, string? NotRead)>();
        double packed = 0;
        foreach (var kind in _kinds)
        {
            sent.TryGetValue(kind.Key, out var mark);
            var parts = Unsent(kind, mark.File, mark.To, today, _reportBytesPerKind * kind.Room, out long leftOut, out string? notRead);
            unsent.Add((kind, parts, leftOut, notRead));
            packed += parts.Sum(p => p.To - p.From) * kind.Packed;
        }
        long zipRoom = _reportZipCap - zipBytes() - ZipTail;
        if (packed > Math.Max(0, zipRoom))
        {
            double share = Math.Max(0, zipRoom) / packed;
            for (int i = 0; i < unsent.Count; i++)
            {
                var (kind, parts, _, _) = unsent[i];
                sent.TryGetValue(kind.Key, out var mark);
                long room = (long)(parts.Sum(p => p.To - p.From) * share);
                var fewer = Unsent(kind, mark.File, mark.To, today, room, out long leftOut, out string? notRead);
                unsent[i] = (kind, fewer, leftOut, notRead);
            }
        }
        foreach (var (kind, parts, leftOut, notRead) in unsent)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                // Measured as it is written: the lines that would take the zip past the cap, however the part packs,
                // wait for the next report with the parts after them (the next report starts where this one ended).
                long end = Copy(archive, p, zipBytes, _reportZipCap - ZipTail);
                if (end > p.From)
                {
                    any = true;
                    ranges.Append(CultureInfo.InvariantCulture, $"{kind.Key}\t{p.Name}\t{p.From}\t{end}\n");
                    readme.Append(CultureInfo.InvariantCulture, $"{p.Name}: ")
                        .Append(p.From == 0 && end == p.To ? "the whole file"
                            : string.Create(CultureInfo.InvariantCulture, $"bytes {p.From} to {end}"))
                        .Append(CultureInfo.InvariantCulture, $", {(end - p.From) / 1048576.0:0.0} MB\n");
                }
                if (end < p.To)
                {
                    long waits = p.To - end + parts.Skip(i + 1).Sum(q => q.To - q.From);
                    readme.Append(CultureInfo.InvariantCulture, $"Not in this report for its size: {kind.Key} from {p.Name}")
                        .Append(end > p.From ? string.Create(CultureInfo.InvariantCulture, $" byte {end}") : "")
                        .Append(CultureInfo.InvariantCulture, $", {waits / 1048576.0:0.0} MB; the next report takes it.\n");
                    break;
                }
            }
            if (leftOut > 0)
                readme.Append(CultureInfo.InvariantCulture,
                    $"Left out of {kind.Key}: {leftOut / 1048576.0:0.0} MB written before that (no room in this report): kept on the computer in {kind.Folder}, not in a later report (a report takes the newest).\n");
            if (notRead != null)
                readme.Append(CultureInfo.InvariantCulture,
                    $"Could not read {notRead}: it and the {kind.Key} files after it wait for the next report.\n");
        }
        if (!any) readme.Append("Nothing written since the last report sent.\n");
        AddText(archive, RangesEntry, ranges.ToString());
        AddText(archive, ReadmeEntry, readme.ToString());
    }

    // The parts of one kind's files not sent yet: from what was sent (that file from its end, the later ones whole), or
    // with nothing sent yet today's; the newest kept up to the room, the rest counted as left out. A file that can't be
    // read ends the list there (named in notRead), so no report goes past it and it waits for the next one.
    private List<Part> Unsent(Kind kind, string? sentFile, long sentTo, string today, long room, out long leftOut,
        out string? notRead)
    {
        leftOut = 0;
        notRead = null;
        var parts = new List<Part>();
        string dir = Path.Combine(_dataFolder, kind.Folder);
        if (!Directory.Exists(dir)) return parts;
        var order = FileOrder(kind);
        var names = Directory.GetFiles(dir, kind.Prefix + "*" + kind.Extension)
            .Select(f => Path.GetFileName(f))
            .Where(n => DayOf(n, kind.Prefix, kind.Extension) != null)
            .OrderBy(n => n, order);
        foreach (var name in names)
        {
            if (sentFile == null ? DayOf(name, kind.Prefix, kind.Extension) != today : order.Compare(name, sentFile) < 0)
                continue;
            string path = Path.Combine(dir, name);
            long to, from = name == sentFile ? sentTo : 0;
            try { to = LastLineEnd(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notRead = name + " (" + ex.Message + ")";
                _log?.LogWarning("[DayLog] Could not read {File} for a report: {Why}", name, ex.Message);
                break;
            }
            if (to < from) from = 0; // not the file that was sent (made again)
            if (to > from) parts.Add(new Part(kind, name, path, from, to));
        }
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            var p = parts[i];
            long length = p.To - p.From;
            if (length <= room) { room -= length; continue; }
            long from = room <= 0 ? p.To : NextLineStart(p.Path, p.To - room, p.To);
            leftOut += from - p.From;
            for (int j = 0; j < i; j++) leftOut += parts[j].To - parts[j].From;
            parts.RemoveRange(0, i);
            if (from >= p.To) parts.RemoveAt(0);
            else parts[0] = p with { From = from };
            break;
        }
        return parts;
    }

    // Opened for reading beside the writer (which may be adding to it), and for its deletion.
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>The file's length up to the end of its last whole line (a line being written is left out).</summary>
    internal static long LastLineEnd(string path)
    {
        using var f = OpenShared(path);
        long end = f.Length;
        var buffer = new byte[4096];
        while (end > 0)
        {
            int n = (int)Math.Min(buffer.Length, end);
            f.Position = end - n;
            f.ReadExactly(buffer, 0, n);
            int at = Array.LastIndexOf(buffer, (byte)'\n', n - 1);
            if (at >= 0) return end - n + at + 1;
            end -= n;
        }
        return 0;
    }

    /// <summary>The first line's start at or after <paramref name="at"/> (just after a line's end), or
    /// <paramref name="to"/> with none before it.</summary>
    internal static long NextLineStart(string path, long at, long to)
    {
        if (at <= 0) return 0;
        using var f = OpenShared(path);
        f.Position = at - 1; // the byte before: a line's end there makes `at` a line's start
        var buffer = new byte[4096];
        long pos = at - 1;
        while (pos < to)
        {
            int n = f.Read(buffer, 0, (int)Math.Min(buffer.Length, to - pos));
            if (n <= 0) break;
            int i = Array.IndexOf(buffer, (byte)'\n', 0, n);
            if (i >= 0) return Math.Min(to, pos + i + 1);
            pos += n;
        }
        return to;
    }

    /// <summary>What the README, the ranges and the zip's own directory, written after the day's logs, are given of the
    /// report's room.</summary>
    internal const long ZipTail = 64 * 1024;

    /// <summary>The most <paramref name="raw"/> bytes can take in the zip once deflated: stored as they are when they do
    /// not pack, with a stored block's few bytes every 16 KB at worst, a flush's marker, and the entry's own header and
    /// data descriptor. Never under what they take, so lines that fit by it fit in the zip.</summary>
    internal static long MostPacked(long raw) => raw + raw / 256 + 4096;

    // The most raw bytes that fit in `room` by MostPacked.
    private static long RawThatFits(long room) => room <= 4096 ? 0 : (room - 4096) * 256 / 257;

    /// <summary>Writes as much of the part into the report as fits under <paramref name="cap"/>, whole lines only, and
    /// says where it ended (<c>p.From</c>: nothing written, and no entry made). Whenever the lines to be written next
    /// could take the zip past the cap by <see cref="MostPacked"/>, what was written is flushed into it and its size read
    /// again: lines that do not fit then wait for the next report, however the part packs, the last one too, a short
    /// part too and a line longer than the room left (Sourcery on fork #646).</summary>
    private static long Copy(ZipArchive archive, Part p, Func<long> zipBytes, long cap)
    {
        using var input = OpenShared(p.Path);
        byte[] header = [];
        if (p.From > 0 && p.Kind.HasHeader)
        {   // the file's first line, the columns, before a part from further in
            var first = new byte[64 * 1024];
            int n = input.Read(first, 0, first.Length);
            int lineEnd = Array.IndexOf(first, (byte)'\n', 0, Math.Max(0, n));
            if (lineEnd >= 0) header = first[..(lineEnd + 1)];
        }
        Stream? output = null;
        try
        {
            var buffer = new byte[81920];
            long at = p.From;
            long measured = zipBytes(), since = 0; // the zip's size when last read, and what was written after it
            while (at < p.To)
            {
                input.Position = at;
                int n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, p.To - at));
                if (n <= 0) break;
                // the next lines: those that end in what was read, or the one line it is the start of
                int last = Array.LastIndexOf(buffer, (byte)'\n', n - 1);
                long to = last >= 0 ? at + last + 1 : NextLineStart(p.Path, at + n, p.To);
                long headerFirst = output == null ? header.Length : 0;
                if (measured + MostPacked(since + headerFirst + (to - at)) > cap)
                {
                    output?.Flush(); // all of it into the zip (the deflater's sync flush): the size read is the zip's own
                    measured = zipBytes();
                    since = 0;
                    if (measured + MostPacked(headerFirst + (to - at)) > cap)
                    {   // not all of them: the lines that fit even if none packs (the zip is read again after them, and
                        // they mostly pack, so more may fit), and with none, the rest waits
                        long fits = RawThatFits(cap - measured) - headerFirst;
                        int cut = fits <= 0 ? -1 : Array.LastIndexOf(buffer, (byte)'\n', (int)Math.Min(n, fits) - 1);
                        if (cut < 0) break;
                        to = at + cut + 1;
                    }
                }
                if (output == null)
                {
                    output = archive.CreateEntry(ReportFolder + p.Name, CompressionLevel.Optimal).Open();
                    output.Write(header);
                }
                if (to - at <= n) output.Write(buffer, 0, (int)(to - at));
                else
                {   // a line longer than the buffer
                    output.Write(buffer, 0, n);
                    for (long pos = at + n; pos < to;)
                    {
                        int m = input.Read(buffer, 0, (int)Math.Min(buffer.Length, to - pos));
                        if (m <= 0) throw new EndOfStreamException(p.Name + " ended inside a line");
                        output.Write(buffer, 0, m);
                        pos += m;
                    }
                }
                since += headerFirst + (to - at);
                at = to;
            }
            return at;
        }
        finally { output?.Dispose(); }
    }

    private static void AddText(ZipArchive archive, string name, string text)
    {
        using var w = new StreamWriter(archive.CreateEntry(name).Open(), Utf8);
        w.Write(text);
    }

    /// <summary>
    /// A report was sent (the outbox's task): what its <see cref="RangesEntry"/> says it took is now sent, so the next
    /// report starts after it. A report sent later than a newer one (it waited in the outbox) moves nothing back. A
    /// report with none is left alone.
    /// </summary>
    public void MarkSent(string zipPath)
    {
        var took = new Dictionary<string, (string File, long To)>(StringComparer.Ordinal);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry(RangesEntry);
            if (entry == null) return;
            using var r = new StreamReader(entry.Open(), Utf8);
            while (r.ReadLine() is { } line)
            {
                var f = line.Split('\t');
                if (f.Length < 4 || _kinds.All(k => k.Key != f[0]) || f[1] != Path.GetFileName(f[1])
                    || !long.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out long to)) continue;
                if (!took.TryGetValue(f[0], out var had) || Later(KindOf(f[0]), f[1], to, had)) took[f[0]] = (f[1], to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log?.LogWarning("[DayLog] Could not read what the report sent took ({Zip}): {Why}", Path.GetFileName(zipPath), ex.Message);
            return;
        }
        if (took.Count == 0) return;
        lock (SentLock)
        {
            var sent = ReadSent();
            bool changed = false;
            foreach (var (kind, at) in took)
                if (!sent.TryGetValue(kind, out var had) || Later(KindOf(kind), at.File, at.To, had))
                {
                    sent[kind] = at;
                    changed = true;
                }
            if (!changed) return;
            try { WriteSent(sent); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.LogWarning("[DayLog] Could not keep what the report sent took: {Why}", ex.Message);
            }
        }
    }

    private bool Later(Kind kind, string file, long to, (string File, long To) than)
    {
        int c = FileOrder(kind).Compare(file, than.File);
        return c > 0 || (c == 0 && to > than.To);
    }

    private Kind KindOf(string key) => _kinds.First(k => k.Key == key);

    /// <summary>A kind's files in the order they were written: by day, then a day's <c>_2</c>, <c>_3</c> ... by number
    /// (by name, <c>_10</c> came before <c>_2</c>); a name that is not a day's file after them, by name.</summary>
    private static IComparer<string> FileOrder(Kind kind) => Comparer<string>.Create((a, b) =>
    {
        var (dayA, nA) = Place(kind, a);
        var (dayB, nB) = Place(kind, b);
        int c = string.CompareOrdinal(dayA, dayB);
        if (c == 0) c = nA.CompareTo(nB);
        return c != 0 ? c : string.CompareOrdinal(a, b);
    });

    // A day's file's day and its number (1 for the first, 2 for _2 ...); a name that is not one sorts last.
    internal static (string Day, long Number) Place(string name, string prefix, string extension)
    {
        var day = DayOf(name, prefix, extension);
        if (day == null) return ("\uffff", 0);
        var rest = name.Substring(prefix.Length + 10, name.Length - prefix.Length - 10 - extension.Length);
        return (day, rest.Length == 0 ? 1
            : long.TryParse(rest.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : long.MaxValue);
    }

    private static (string Day, long Number) Place(Kind kind, string name) => Place(name, kind.Prefix, kind.Extension);

    private string SentPath => Path.Combine(_folder, SentFileName);

    // Under SentLock.
    private Dictionary<string, (string File, long To)> ReadSent()
    {
        var sent = new Dictionary<string, (string File, long To)>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(SentPath)) return sent;
            foreach (var line in File.ReadAllLines(SentPath, Utf8))
            {
                var f = line.Split('\t');
                if (f.Length >= 3 && long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out long to))
                    sent[f[0]] = (f[1], to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[DayLog] Could not read what the reports sent took: {Why}", ex.Message);
        }
        return sent;
    }

    // Under SentLock: written aside, then put in the file's place whole.
    private void WriteSent(Dictionary<string, (string File, long To)> sent)
    {
        Directory.CreateDirectory(_folder);
        var text = new StringBuilder();
        foreach (var (kind, at) in sent.OrderBy(k => k.Key, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"{kind}\t{at.File}\t{at.To}\n");
        string aside = SentPath + ".new";
        File.WriteAllText(aside, text.ToString(), Utf8);
        File.Move(aside, SentPath, overwrite: true);
    }

    // ---- One kind of day file, written by the writer --------------------------------------------------------------

    /// <summary>The file of the day being written for one kind: opened on the first line of a day, given its columns
    /// when new, stopped at its size; a day's file begun with other columns (another build's) is left as it is and the
    /// rows go to <c>..._2</c>, as the implement's GPS file does. The writer's only, but <see cref="Describe"/>.</summary>
    private sealed class DayFile
    {
        private readonly string _folder, _prefix, _extension;
        private readonly string? _header;
        private readonly long _max;
        private StreamWriter? _w;
        private DateTime _date = DateTime.MinValue;
        private long _size, _dropped, _unflushed;
        private bool _failed, _full;
        private volatile string? _name, _error, _openDay, _lastFailure;

        public DayFile(string folder, string prefix, string extension, string? header, long max)
        {
            _folder = folder;
            _prefix = prefix;
            _extension = extension;
            _header = header;
            _max = max;
        }

        /// <summary>The day of the file being written (<c>yyyy-MM-dd</c>), or null.</summary>
        public string? OpenDay => _openDay;

        /// <summary>Lines not written: refused by the disk, held in the writer's buffer when a write or the flush failed
        /// (counted as not written, though some may have reached the disk), or past the day's size. This run's.</summary>
        public long Dropped => Interlocked.Read(ref _dropped);

        /// <summary>What stops the lines now (the disk's answer, the day's file full), or null.</summary>
        public string? Error => _error;

        /// <summary>What the disk said last time it refused a line, or null.</summary>
        public string? LastFailure => _lastFailure;

        public void Write(DateTime local, StringBuilder line)
        {
            if (_failed) { Interlocked.Increment(ref _dropped); return; }
            try
            {
                if (_w == null || local.Date != _date) Open(local.Date);
                long bytes = Environment.NewLine.Length;
                foreach (var chunk in line.GetChunks()) bytes += Utf8.GetByteCount(chunk.Span);
                if (_size + bytes > _max)
                {
                    Interlocked.Increment(ref _dropped);
                    _full = true;
                    _error = string.Create(CultureInfo.InvariantCulture, $"the day's file is full ({_max >> 20} MB)");
                    return;
                }
                _w!.Write(line);
                _w.WriteLine();
                Interlocked.Add(ref _size, bytes);
                _unflushed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref _dropped); // this line, and the ones in the buffer with it (Fail)
                Fail(ex);
            }
        }

        /// <summary>Once a pass: what was written goes to the disk; after a failure the next line tries again.</summary>
        public void Flush()
        {
            _failed = false;
            if (_w == null) return;
            try
            {
                _w.Flush();
                _unflushed = 0;
                if (!_full) _error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Fail(ex); }
        }

        // The writer let go after the disk refused a write or the flush: the lines in its buffer since the last flush
        // that went through are counted as not written with it.
        private void Fail(Exception ex)
        {
            Interlocked.Add(ref _dropped, _unflushed);
            _unflushed = 0;
            _failed = true;
            _error = _lastFailure = ex.Message;
            try { _w?.Dispose(); } catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException) { }
            _w = null;
            _openDay = null;
        }

        private void Open(DateTime date)
        {
            Close();
            Directory.CreateDirectory(_folder);
            string day = Day(date);
            string path = FileOfDay(day);
            var info = new FileInfo(path);
            long size = info.Exists ? info.Length : 0;
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
            bool cut = size > 0 && EndsMidLine(path);
            _w = new StreamWriter(stream, Utf8, 64 * 1024);
            if (cut)
            {   // a line the app was writing when it stopped: ended, so the next row is a row of its own
                _w.WriteLine();
                size += Environment.NewLine.Length;
            }
            if (size == 0 && _header != null)
            {
                _w.WriteLine(_header);
                size += Utf8.GetByteCount(_header) + Environment.NewLine.Length;
            }
            Interlocked.Exchange(ref _size, size);
            _date = date;
            _full = false;
            _openDay = day;
            _name = FolderName + "/" + Path.GetFileName(path);
        }

        public void Close()
        {
            if (_w == null) return;
            try { _w.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {   // the last lines, held in the buffer, did not reach the disk
                Interlocked.Add(ref _dropped, _unflushed);
                _error = _lastFailure = ex.Message;
            }
            _unflushed = 0;
            _w = null;
            _openDay = null;
        }

        private string FileOfDay(string day)
        {
            string path = Path.Combine(_folder, _prefix + day + _extension);
            for (int k = 2; _header != null && HasOtherColumns(path); k++)
                path = Path.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"{_prefix}{day}_{k}{_extension}"));
            return path;
        }

        // Read only as far as the columns go: a file whose first line has no end (one filled with zeros by a power cut)
        // was read whole into one line.
        private bool HasOtherColumns(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return false;
            using var r = new StreamReader(OpenShared(path), Utf8);
            var first = new char[_header!.Length + 2];
            int n = r.ReadBlock(first, 0, first.Length);
            var line = first.AsSpan(0, n);
            int end = line.IndexOfAny('\r', '\n');
            return end < 0 || !line[..end].SequenceEqual(_header);
        }

        private static bool EndsMidLine(string path)
        {
            using var f = OpenShared(path);
            if (f.Length == 0) return false;
            f.Position = f.Length - 1;
            return f.ReadByte() != '\n';
        }

        public string Describe()
        {
            var name = _name;
            var b = new StringBuilder(name ?? _prefix + "(none yet)");
            if (name != null) b.Append(CultureInfo.InvariantCulture, $" {Interlocked.Read(ref _size) / 1048576.0:0.0} MB");
            if (Dropped is > 0 and var dropped) b.Append(CultureInfo.InvariantCulture, $", {dropped} not written");
            if (_error is { } e) b.Append(", ").Append(e);
            return b.ToString();
        }
    }
}
