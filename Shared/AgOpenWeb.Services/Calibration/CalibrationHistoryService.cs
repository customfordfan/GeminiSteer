// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Calibration;

/// <summary>
/// Each vehicle profile's calibration history (fork only): every value a calibration measured (the steer wizard's
/// zeros, motor test, locks, circles and wheel tuning, Smart WAS, Tune on Line), with the date, the setting it gave
/// and whether the setting was changed from it, even when nothing reads it yet. Renato's rule (30 Nov 2026): a value
/// measured once and thrown away has to be measured again on the tractor when a later feature needs it. The steps add
/// what they measured to <see cref="ConfigurationStore.Calibrations"/>; this writes each record, as it comes, as one
/// JSON line of <c>&lt;data folder&gt;/Calibrations/&lt;vehicle profile&gt;.jsonl</c>, puts the vehicle's history back
/// in the store when another vehicle profile is in use (loaded, saved as a new one, renamed), moves the file with a
/// rename, and writes the bug report's <c>calibrations.txt</c> (<see cref="Report"/>). The file is never deleted:
/// deleting a vehicle profile leaves its history, and a profile made again under that name finds it.
///
/// <para>Nothing measured is lost to the disk: a record the disk refused stays in <see cref="Unwritten"/> and is
/// written before the next one, and one left there at the backend's stop, or added after it (a run that ends as the
/// backend stops), is handed on to the next backend's service on the same folder: on Android and iOS the process
/// outlives the backend, and each backend has a store of its own (<c>BackendStateLease</c>). A record cut short on
/// the disk (a write that failed part way) is left as a line of its own, and the record is written whole after it. A
/// rename is kept in <see cref="RenamesFileName"/> from before its history is moved until it is: one the disk refused
/// is tried again at the next record, the next profile change and the next start, and until then the renamed
/// profile's history is read from both files. A history kept under the name the first build gave its file
/// (<see cref="FirstSafeName"/>) is read and moved to the name's file now, and goes with a rename. Only the newest
/// <see cref="CalibrationLog.Kept"/> records are read, a record in two files once (a line repeated in one file is as
/// many records); the report counts every record.</para>
///
/// <para><b>Thread.</b> The host loop owns the history: the steps add records there (the steer wizard, the line tune and
/// the AutoSteer page run there), the vehicle profile changes there (the picker's commands), and the bug report is read
/// there; each record is written there, one small append. <see cref="Start"/> and <see cref="Stop"/> run there, called
/// by the backend (<c>WebBackend</c>); debug and test builds fail a write from another thread. A record a stopped
/// service hands on crosses to the service following the folder as a post to that one's host loop
/// (<c>TakeLate</c>); the two static lists both go by (what is handed on, who follows a folder) share one lock.</para>
/// </summary>
public sealed class CalibrationHistoryService
{
    public const string FolderName = "Calibrations";
    public const string Extension = ".jsonl";

    /// <summary>A history on its way to a new name (<see cref="MoveHistory(string, string)"/>): never a history file's name.</summary>
    private const string MovingExtension = ".moving";

    /// <summary>The renames whose history could not be moved yet, kept in the folder so a restart still makes them
    /// (one JSON array of old and new names; gone when there is none). Never a history file's name.</summary>
    public const string RenamesFileName = "renames-not-made.json";

    /// <summary>The renames file as it is written, before it takes the file's place whole.</summary>
    internal const string RenamesAsideExtension = ".new";

    /// <summary>The records the bug report lists in full (the newest); the file keeps every one.</summary>
    public const int ReportedInFull = 100;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        // The operator's profile names and the steps' words (°, accents) as they are: read as JSON, never as HTML.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly ConfigurationStore _store;
    private readonly IConfigurationService? _configService;
    private readonly IUiDispatcher _host;
    private readonly ILogger? _log;
    private string _vehicle = "";
    private int _vehicleLines;
    private bool _started;

    // Renames whose history could not be moved yet (old name, new name): tried again, read from both until then, and
    // kept in RenamesFileName for the next start.
    private readonly List<(string Old, string New)> _moves = new();

    // The records not on the disk yet, oldest first, whatever vehicle they were measured on.
    private readonly List<CalibrationRecord> _unwritten = new();

    // What the stop left to the next service on the folder: a record added to this store after it.
    private Action<CalibrationRecord>? _afterStop;

    // The renames file on the disk is not what _moves says (the disk refused its write or its delete): tried again
    // with every flush and at the stop, also with no rename left to make. Left as it was, an entry of a rename
    // already made was tried again at the next start, and by then the old name can be another vehicle's.
    private bool _renamesNotKept;

    /// <summary>Deletes the renames file (a test's disk refuses it).</summary>
    internal Action<string> DeleteRenamesFile { get; set; } = File.Delete;

    // Records a stopped service could not write, for the next one started on the same folder, by the folder's full path.
    // Each backend's host loop reads it (a backend's stop and the next one's start can be on two threads): locked.
    private static readonly Dictionary<string, List<CalibrationRecord>> HandedOn = new(StringComparer.Ordinal);

    // The service following each folder now, by the folder's full path (under HandedOn's lock): a record handed on
    // after its start is written at once, not with its next record, which may never come.
    private static readonly Dictionary<string, CalibrationHistoryService> Following = new(StringComparer.Ordinal);

    public CalibrationHistoryService(ConfigurationStore store, IUiDispatcher host,
        IConfigurationService? configService = null, ILoggerFactory? logs = null, string? folder = null)
    {
        _store = store;
        _host = host;
        _configService = configService;
        _log = logs?.CreateLogger("Calibration");
        Folder = folder ?? Path.Combine(AppDataRoot.Documents, FolderName);
    }

    /// <summary>The folder the histories are in, one file per vehicle profile.</summary>
    public string Folder { get; }

    /// <summary>A record that could not be written (the disk), for the bug report: the last one's reason.</summary>
    public string? LastWriteError { get; private set; }

    /// <summary>The records not on the disk yet (refused by it, written before the next one), oldest first, whatever
    /// vehicle they were measured on. Every one is kept until it is written: they are made by hand, a few a day.</summary>
    public IReadOnlyList<CalibrationRecord> Unwritten => _unwritten;

    /// <summary>Follow the store's records and the vehicle profile in use, and read that vehicle's history. On the host
    /// loop, once, by the backend, after the profiles are loaded.</summary>
    public void Start()
    {
        OwnerThread.Assert(_host, "The calibration history");
        if (_started)
            return;
        _started = true;
        if (_afterStop != null)
        {   // this service started again on the same store: what it handed on is taken back by the flush below
            _store.Calibrations.Recorded -= _afterStop;
            _afterStop = null;
        }
        _store.Calibrations.Recorded += Write;
        _store.PropertyChanged += OnStoreChanged;
        if (_configService != null)
            _configService.VehicleProfileRenamed += OnVehicleRenamed;
        lock (HandedOn)
            Following[HandOnKey] = this;
        ReadRenames();
        FinishMoves();
        Flush(); // what a stopped service handed on, and the renames not made
        ReadVehicle();
    }

    /// <summary>Stop following (the backend's stop). What is not on the disk yet, and a record added to this store
    /// after it, is handed on to the next service on the same folder, which writes it: as it starts, or at once when
    /// it is already following the folder.</summary>
    public void Stop()
    {
        if (!_started)
            return;
        _started = false;
        _store.Calibrations.Recorded -= Write;
        _store.PropertyChanged -= OnStoreChanged;
        if (_configService != null)
            _configService.VehicleProfileRenamed -= OnVehicleRenamed;
        if (_renamesNotKept)
            WriteRenames();
        string key = HandOnKey;
        lock (HandedOn)
        {
            if (Following.TryGetValue(key, out var following) && ReferenceEquals(following, this))
                Following.Remove(key);
        }
        if (_unwritten.Count > 0)
            HandOn(key, _unwritten.ToList());
        _unwritten.Clear();
        _afterStop = record => HandOn(key, new[] { record });
        _store.Calibrations.Recorded += _afterStop;
    }

    private string HandOnKey => Path.GetFullPath(Folder);

    private static void HandOn(string key, IReadOnlyCollection<CalibrationRecord> records)
    {
        CalibrationHistoryService? following;
        lock (HandedOn)
        {
            if (!HandedOn.TryGetValue(key, out var list))
                HandedOn[key] = list = new List<CalibrationRecord>();
            list.AddRange(records);
            Following.TryGetValue(key, out following);
        }
        // The next service is already following the folder (its start's flush is over): it writes them now, on its
        // own host loop. With none yet, the next one's start takes them.
        following?._host.Post(following.TakeLate);
    }

    // What a stopped service handed on after this one's start: written now, and shown with the vehicle in use's.
    private void TakeLate()
    {
        if (!_started)
            return;
        Flush();
        ReadVehicle(tryMovesAgain: false);
    }

    // What a stopped service on this folder handed on, put among the records not written yet in time order.
    private void TakeHandedOn()
    {
        List<CalibrationRecord>? taken;
        lock (HandedOn)
        {
            if (!HandedOn.Remove(HandOnKey, out taken))
                return;
        }
        foreach (var record in taken)
        {
            int at = _unwritten.FindIndex(r => r.When > record.When);
            _unwritten.Insert(at < 0 ? _unwritten.Count : at, record);
        }
    }

    /// <summary>The history file of <paramref name="vehicle"/> in <paramref name="folder"/>.</summary>
    public static string FileFor(string folder, string vehicle) => Path.Combine(folder, SafeName(vehicle) + Extension);

    /// <summary>
    /// A vehicle profile's name as a file name, one file per name: what a file name can't hold on some head (and a
    /// space or a dot at either end, and "%" itself) is written as "%" and its two hex digits, so two names never share
    /// a file ("A:B" is <c>A%3AB</c>, "A_B" stays <c>A_B</c>), and no profile ("") is "%". An ordinary name is itself.
    /// </summary>
    internal static string SafeName(string vehicle)
    {
        if (string.IsNullOrEmpty(vehicle))
            return "%";
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(vehicle.Length);
        for (int i = 0; i < vehicle.Length; i++)
        {
            char c = vehicle[i];
            bool end = (i == 0 || i == vehicle.Length - 1) && (c is ' ' or '.');
            if (end || c < ' ' || c is '%' or '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || Array.IndexOf(bad, c) >= 0)
                sb.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The name the first build of the history (1 Dec 2026) gave a vehicle profile's file: what a file name can't hold
    /// became "_", the name trimmed. Read only to find a history kept under it (<see cref="FirstNameFile"/>).
    /// </summary>
    internal static string FirstSafeName(string vehicle)
    {
        if (string.IsNullOrWhiteSpace(vehicle))
            return "_";
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(vehicle.Length);
        foreach (char c in vehicle.Trim())
            sb.Append(Array.IndexOf(bad, c) >= 0 || c is '/' or '\\' or ':' ? '_' : c);
        string name = sb.ToString();
        return name is "." or ".." ? "_" : name;
    }

    /// <summary>
    /// The file the first build kept <paramref name="vehicle"/>'s history in, when it is another file than the one used
    /// now and certainly this vehicle's: the first build kept the name as it is (nothing replaced, nothing trimmed,
    /// so no other name led there), and no name leads there now ("50%" was <c>50%.jsonl</c>, is <c>50%25.jsonl</c>;
    /// "A%3AB" was <c>A%3AB.jsonl</c>, which is now "A:B"'s, so it is left alone). Null otherwise.
    /// </summary>
    internal static string? FirstNameFile(string folder, string vehicle)
    {
        string first = FirstSafeName(vehicle);
        if (!string.Equals(first, vehicle, StringComparison.Ordinal)
            || string.Equals(first, SafeName(vehicle), StringComparison.Ordinal)
            || string.Equals(SafeName(NameOf(first)), first, StringComparison.Ordinal))
            return null;
        return Path.Combine(folder, first + Extension);
    }

    /// <summary>The vehicle profile a history file's name is for (<see cref="SafeName"/> read back).</summary>
    internal static string NameOf(string safeName)
    {
        if (safeName == "%")
            return "";
        var sb = new StringBuilder(safeName.Length);
        for (int i = 0; i < safeName.Length; i++)
        {
            if (safeName[i] == '%' && i + 2 < safeName.Length
                && int.TryParse(safeName.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
            {
                sb.Append((char)code);
                i += 2;
            }
            else
            {
                sb.Append(safeName[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>One record as its line of the history file.</summary>
    public static string ToLine(CalibrationRecord record) => JsonSerializer.Serialize(record, Json);

    /// <summary>A line of the history file read back, or null when it is not a record (a line cut short by a power cut).</summary>
    public static CalibrationRecord? FromLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            var r = JsonSerializer.Deserialize<CalibrationRecord>(line, Json);
            return r is { Kind.Length: > 0 } ? r : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The newest <see cref="CalibrationLog.Kept"/> records of <paramref name="vehicle"/>'s history, oldest first; none
    /// when there is no file. A history whose move to this name stopped half way (<see cref="MoveHistory(string, string)"/>),
    /// or was kept under the first build's name (<see cref="FirstNameFile"/>), is read with it, a record in two of them
    /// once (a merge whose source could not be deleted).
    /// </summary>
    public IReadOnlyList<CalibrationRecord> Read(string vehicle) => ReadHistory(vehicle, out _);

    private List<CalibrationRecord> ReadHistory(string vehicle, out int lines)
    {
        string file = FileFor(Folder, vehicle);
        var paths = new List<string> { file, file + MovingExtension };
        foreach (var (old, renamed) in _moves)
        {
            if (renamed != vehicle)
                continue;
            paths.Add(FileFor(Folder, old));
            if (FirstNameFile(Folder, old) is { } oldFirstName)
                paths.Add(oldFirstName); // the old name's own move from the first build's name was refused too
        }
        if (FirstNameFile(Folder, vehicle) is { } firstName)
            paths.Add(firstName);
        var read = new List<string>();
        foreach (var path in paths)
        {
            if (!File.Exists(path))
                continue;
            // A rename by case alone not made yet, on a disk that ignores case: the two names are one file, read once.
            if (read.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)
                    && !(ThereByExactName(p) && ThereByExactName(path))))
                continue;
            read.Add(path);
        }
        var newest = new List<string>();
        // One file is read as it is, a line as often as it is there. With several, a line is a record of another
        // file already read only as often as that file has it.
        var seen = read.Count > 1 ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
        lines = 0;
        foreach (var path in read)
            lines += ReadNewest(path, newest, seen);
        var list = new List<CalibrationRecord>(newest.Count);
        foreach (var line in newest)
            if (FromLine(line) is { } r)
                list.Add(r);
        // In time order, the order written kept for the same time: a record handed on by a stopped backend can come
        // after one measured later.
        return list.OrderBy(r => r.When).TakeLast(CalibrationLog.Kept).ToList();
    }

    // Whether the folder holds a file of exactly this name: false for the other spelling of a name by case on a disk
    // that ignores case (File.Exists is true for both spellings there).
    private static bool ThereByExactName(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            string name = Path.GetFileName(path);
            return dir != null && Directory.Exists(dir)
                && Directory.EnumerateFiles(dir, name).Any(f => string.Equals(Path.GetFileName(f), name, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return File.Exists(path);
        }
    }

    // The newest record lines of one file added to newest (the newest Kept of them), without holding the rest: a history
    // of years is read in the time a few hundred records take to parse. Returns every record line in it (one cut
    // short by a power cut is not one). With several files to read (seen: each line and how often the files read so
    // far have it at most), a line this file has no more often than one of those is that file's record again (a merge
    // whose source could not be deleted): not added and not counted, wherever in the file it is. A line repeated in
    // one file is as many records: two readings can be the same to the last digit.
    private int ReadNewest(string path, List<string> newest, Dictionary<string, int>? seen)
    {
        int lines = 0;
        var mine = new Queue<string>();
        var here = seen == null ? null : new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(path))
                return 0;
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                if (!line.TrimEnd().EndsWith('}'))
                    continue;
                if (here != null)
                {
                    int times = here[line] = here.GetValueOrDefault(line) + 1;
                    if (times <= seen!.GetValueOrDefault(line))
                        continue;
                }
                lines++;
                mine.Enqueue(line);
                if (mine.Count > CalibrationLog.Kept)
                    mine.Dequeue();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[Calibration] {Path} could not be read: {Error}", path, ex.Message);
        }
        if (here != null)
            foreach (var (line, times) in here)
                if (times > seen!.GetValueOrDefault(line))
                    seen[line] = times;
        newest.AddRange(mine);
        return lines;
    }

    private void Write(CalibrationRecord record)
    {
        _unwritten.Add(record);
        Flush();
    }

    /// <summary>
    /// Every record not on the disk yet (<see cref="Unwritten"/>, with what a stopped service handed on), oldest first,
    /// each appended to its vehicle's file. One the disk refuses stays there with the rest after it: in memory, in this
    /// session's bug report, and tried again before the next record and at the next start.
    /// </summary>
    private void Flush()
    {
        OwnerThread.Assert(_host, "The calibration history");
        TakeHandedOn();
        TryMovesAgain();
        while (_unwritten.Count > 0)
        {
            var record = _unwritten[0];
            string path = FileFor(Folder, record.Vehicle);
            try
            {
                Directory.CreateDirectory(Folder);
                Append(path, ToLine(record));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LastWriteError = ex.Message;
                _log?.LogWarning("[Calibration] {Title} measured on {Vehicle} could not be written to {Path} ({Count} waiting): {Error}",
                    CalibrationKinds.Title(record.Kind), record.Vehicle, path, _unwritten.Count, ex.Message);
                return;
            }
            _unwritten.RemoveAt(0);
            if (record.Vehicle == _vehicle)
                _vehicleLines++;
            LastWriteError = null;
            _log?.LogInformation("[Calibration] {Title} ({Outcome}) kept for {Vehicle}: {Summary}",
                CalibrationKinds.Title(record.Kind), record.Outcome, record.Vehicle, record.Summary);
        }
    }

    /// <summary>
    /// <paramref name="line"/> appended to <paramref name="path"/> as a line of its own, in one write. A file that does
    /// not end with a line's end has the start of a record whose write failed part way (the disk full, a cable pulled):
    /// the record is written whole after it, and the part is a line of its own, which reading leaves out.
    /// </summary>
    internal static void Append(string path, string line)
    {
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        bool cutShort = false;
        if (file.Length > 0)
        {
            file.Seek(-1, SeekOrigin.End);
            cutShort = file.ReadByte() != '\n';
        }
        file.Seek(0, SeekOrigin.End);
        file.Write(Utf8.GetBytes((cutShort ? "\n" : "") + line + "\n"));
    }

    // A vehicle profile loaded, saved as a new one or renamed: the history in the store becomes that vehicle's.
    private void OnStoreChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConfigurationStore.ActiveVehicleProfileName))
            ReadVehicle();
    }

    private void ReadVehicle(bool tryMovesAgain = true)
    {
        OwnerThread.Assert(_host, "The calibration history");
        if (tryMovesAgain)
            TryMovesAgain();
        _vehicle = _store.ActiveVehicleProfileName ?? "";
        if (FirstNameFile(Folder, _vehicle) is { } firstName && File.Exists(firstName))
            MoveHistory(firstName, _vehicle, Path.GetFileName(firstName)); // refused, it is read from there below
        _store.Calibrations.Replace(ReadHistory(_vehicle, out _vehicleLines)
            .Concat(_unwritten.Where(r => r.Vehicle == _vehicle)));
    }

    // A vehicle profile renamed: its history goes with it (the active one's name changed before this, and found none).
    private void OnVehicleRenamed(object? sender, VehicleProfileRename e)
    {
        OwnerThread.Assert(_host, "The calibration history");
        TakeHandedOn();
        foreach (var r in _unwritten)
            if (r.Vehicle == e.OldName)
                r.Vehicle = e.NewName; // its records not on the disk yet go to the new name
        for (int i = 0; i < _moves.Count; i++)
            if (_moves[i].New == e.OldName)
                _moves[i] = (_moves[i].Old, e.NewName); // a move into the old name not made yet goes on to the new one
        // Kept on the disk before the move is tried: a stop in the middle of it (the disk slow to refuse, the power
        // cut) finds it at the next start. Tried again there with the move already made, it finds nothing to move.
        if (!_moves.Contains((e.OldName, e.NewName)))
            _moves.Add((e.OldName, e.NewName));
        WriteRenames();
        if (MoveHistory(e.OldName, e.NewName))
        {
            _moves.Remove((e.OldName, e.NewName));
            WriteRenames();
        }
        if (string.Equals(_store.ActiveVehicleProfileName, e.NewName, StringComparison.Ordinal))
            ReadVehicle(tryMovesAgain: false);
    }

    private void TryMovesAgain()
    {
        if (_moves.Count == 0 && !_renamesNotKept)
            return;
        foreach (var move in _moves.ToList())
            if (MoveHistory(move.Old, move.New))
                _moves.Remove(move);
        WriteRenames();
    }

    private sealed record RenameNotMade(string Old, string New);

    // The renames not made yet, kept for the next start: written aside (RenamesAsideExtension) and put in the file's
    // place whole; both gone when there is none. A disk that refuses this too keeps them in memory, and the file is
    // tried again with every flush until it is what _moves says (_renamesNotKept).
    private void WriteRenames()
    {
        string path = Path.Combine(Folder, RenamesFileName), aside = path + RenamesAsideExtension;
        try
        {
            if (_moves.Count == 0)
            {
                if (File.Exists(aside))
                    DeleteRenamesFile(aside);
                if (File.Exists(path))
                    DeleteRenamesFile(path);
                _renamesNotKept = false;
                return;
            }
            Directory.CreateDirectory(Folder);
            File.WriteAllText(aside, JsonSerializer.Serialize(_moves.Select(m => new RenameNotMade(m.Old, m.New)), Json), Utf8);
            File.Move(aside, path, overwrite: true);
            _renamesNotKept = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _renamesNotKept = true;
            _log?.LogWarning("[Calibration] The renames not made yet could not be kept on the disk: {Error}", ex.Message);
        }
    }

    // The renames a session before could not make (its stop, a restart), tried again by the flush at the start. A
    // file written aside and whole (it reads) that a stop kept from its place is the newer one: read instead of the
    // file. One cut short does not read, and the file is read.
    private void ReadRenames()
    {
        string path = Path.Combine(Folder, RenamesFileName);
        var kept = ReadRenamesFrom(path + RenamesAsideExtension, out bool asideCutShort) ?? ReadRenamesFrom(path, out _);
        foreach (var m in kept ?? new List<RenameNotMade>())
            if (m is { Old: not null, New: not null } && !_moves.Contains((m.Old, m.New)))
                _moves.Add((m.Old, m.New));
        // The start's flush puts the disk right: the renames still to make in the file's place, or the file and the
        // one written aside gone with every rename made.
        _renamesNotKept = kept != null || asideCutShort;
    }

    // The renames one file holds; null when it is not there or does not read (cutShort: there, and not whole).
    private List<RenameNotMade>? ReadRenamesFrom(string path, out bool cutShort)
    {
        cutShort = false;
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<List<RenameNotMade>>(File.ReadAllText(path, Encoding.UTF8), Json)
                : null;
        }
        catch (JsonException ex)
        {
            cutShort = true;
            _log?.LogWarning("[Calibration] The renames not made yet do not read from {Path}: {Error}", path, ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[Calibration] The renames not made yet could not be read from {Path}: {Error}", path, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// <paramref name="oldName"/>'s history to <paramref name="newName"/>'s file, in two steps that can each be made
    /// again. First out of the old name's way, to the new name's <see cref="MovingExtension"/> file: on a disk that
    /// ignores case, a rename by case alone is one file under both names, and added to itself it was deleted. Then onto
    /// the new name, merged in time order with a history kept under it before (a profile of that name deleted).
    /// True when it is all under the new name; false when the disk refused a step: the move is tried again from where
    /// it stopped, and a <see cref="MovingExtension"/> file left by a stop is finished at the next start.
    /// </summary>
    private bool MoveHistory(string oldName, string newName)
    {
        // A history still under the first build's name of the old one (its move to the old name's file refused so
        // far) is the old name's too: it goes with it, and a refusal keeps the rename to be made.
        bool firstMoved = FirstNameFile(Folder, oldName) is not { } first || !File.Exists(first)
            || MoveHistory(first, newName, oldName);
        return MoveHistory(FileFor(Folder, oldName), newName, oldName) && firstMoved;
    }

    // The same, from the history file at from (another vehicle's, or the first build's name of this one).
    private bool MoveHistory(string from, string newName, string oldName)
    {
        string to = FileFor(Folder, newName), moving = to + MovingExtension;
        if (string.Equals(from, to, StringComparison.Ordinal))
            return true;
        try
        {
            // A move into the old name that stopped half way is part of its history (not on a case-only rename,
            // where on a disk that ignores case it is the new name's own).
            string comingIn = from + MovingExtension;
            foreach (var path in new[] { from, comingIn })
            {
                if (path == comingIn && string.Equals(comingIn, moving, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!File.Exists(path))
                    continue;
                if (File.Exists(moving))
                    Merge(path, moving);
                else
                    File.Move(path, moving);
            }
            if (File.Exists(moving))
            {
                MoveIn(moving, to);
                _log?.LogInformation("[Calibration] The history of {Old} now belongs to {New}", oldName, newName);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[Calibration] The history of {Old} could not be moved to {New} yet: {Error}", oldName, newName, ex.Message);
            return false;
        }
    }

    // The second step of a move: the moving file onto the history's own name.
    private static void MoveIn(string moving, string to)
    {
        if (File.Exists(to))
            Merge(moving, to);
        else
            File.Move(moving, to);
    }

    /// <summary><paramref name="from"/>'s records added to <paramref name="into"/>'s in time order (a line in both is
    /// kept once: as often as the file that has it most, as two readings in one file can be the same to the last
    /// digit), written aside and put in its place whole, then <paramref name="from"/> deleted.</summary>
    private static void Merge(string from, string into)
    {
        var lines = new List<(string Line, DateTimeOffset When)>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var path in new[] { into, from })
        {
            var here = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                if (FromLine(line) is not { } r)
                    continue;
                int times = here[line] = here.GetValueOrDefault(line) + 1;
                if (times > seen.GetValueOrDefault(line))
                    lines.Add((line, r.When));
            }
            foreach (var (line, times) in here)
                if (times > seen.GetValueOrDefault(line))
                    seen[line] = times;
        }
        string aside = into + ".merging";
        File.WriteAllText(aside, string.Concat(lines.OrderBy(l => l.When).Select(l => l.Line + "\n")), Utf8);
        File.Move(aside, into, overwrite: true);
        File.Delete(from);
    }

    // A move the app was closed in the middle of: its moving file goes onto the name it was for.
    private void FinishMoves()
    {
        try
        {
            if (!Directory.Exists(Folder))
                return;
            foreach (var moving in Directory.GetFiles(Folder, "*" + Extension + MovingExtension))
                MoveIn(moving, moving[..^MovingExtension.Length]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[Calibration] A history left half moved could not be finished yet: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// The bug report's <c>calibrations.txt</c>: the vehicle in use's history, newest first (the newest
    /// <see cref="ReportedInFull"/> in full: every value, table and note), and the other vehicles that have one.
    /// </summary>
    public string Report()
    {
        var sb = new StringBuilder();
        var records = _store.Calibrations.Records;
        string vehicle = _store.ActiveVehicleProfileName ?? "";
        // Every record of the history, not only those read (the newest CalibrationLog.Kept).
        int waiting = _unwritten.Count(r => r.Vehicle == vehicle);
        int total = vehicle == _vehicle ? _vehicleLines + waiting : records.Count;
        sb.Append(Inv($"Calibrations measured on the vehicle profile \"{vehicle}\": {Math.Max(total, records.Count)}"));
        sb.Append(Inv($" (file {FolderName}/{SafeName(vehicle)}{Extension})"));
        sb.Append(records.Count > ReportedInFull ? Inv($", the newest {ReportedInFull} below.\n") : ".\n");
        if (_unwritten.Count > 0)
            sb.Append(Inv($"Not written to the disk yet: {_unwritten.Count} (tried again with the next record and at the next start).\n"));
        if (LastWriteError != null)
            sb.Append("The last record could not be written to the disk: ").Append(LastWriteError).Append('\n');
        if (_moves.Count > 0)
            sb.Append("Not moved yet with a rename: ").Append(string.Join(", ", _moves.Select(m => m.Old + " -> " + m.New))).Append('\n');
        var others = OtherVehicles(vehicle);
        if (others.Count > 0)
            sb.Append("Other vehicle profiles with a calibration history: ").Append(string.Join(", ", others)).Append('\n');
        foreach (var r in records.Reverse().Take(ReportedInFull))
            Describe(sb.Append('\n'), r);
        return sb.ToString();
    }

    /// <summary>One record in words, all its numbers, as in <c>calibrations.txt</c>.</summary>
    public static StringBuilder Describe(StringBuilder sb, CalibrationRecord r)
    {
        sb.Append(r.When.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" UTC  ")
          .Append(CalibrationKinds.Title(r.Kind)).Append(": ").Append(r.Outcome);
        if (!string.IsNullOrEmpty(r.Vehicle))
            sb.Append(" (").Append(r.Vehicle).Append(')');
        sb.Append('\n');
        if (r.Summary.Length > 0)
            sb.Append("  ").Append(r.Summary).Append('\n');
        if (r.Values.Count > 0)
            sb.Append("  ").Append(string.Join(", ", r.Values.Select(kv => kv.Key + " " + Num(kv.Value)))).Append('\n');
        foreach (var (name, table) in r.Tables)
        {
            sb.Append("  ").Append(name).Append(": ").Append(string.Join(" | ", table.Columns)).Append('\n');
            foreach (var row in table.Rows)
                sb.Append("    ").Append(string.Join(" | ", row.Select(Num))).Append('\n');
        }
        foreach (var note in r.Notes)
            sb.Append("  · ").Append(note).Append('\n');
        return sb;
    }

    private List<string> OtherVehicles(string vehicle)
    {
        try
        {
            if (!Directory.Exists(Folder))
                return new List<string>();
            string mine = SafeName(vehicle);
            return Directory.GetFiles(Folder, "*" + Extension)
                .Where(f => f.EndsWith(Extension, StringComparison.Ordinal))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => n != null && !string.Equals(n, mine, StringComparison.Ordinal))
                .Select(n => NameOf(n!) is { Length: > 0 } name ? name : "(no profile)")
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private static string Num(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
