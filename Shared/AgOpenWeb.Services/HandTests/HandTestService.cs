// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.HandTests;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.HandTests;

/// <summary>How a hand test ended.</summary>
public enum HandTestOutcome { Passed, Failed, Stopped }

/// <summary>What the operator said of one step: not said yet, as expected, or not as expected.</summary>
public enum HandTestMark { None, AsExpected, NotAsExpected }

/// <summary>Where a test's setup is (pack version 2): none, shown and waiting for the operator, being done, done, failed,
/// or left to the operator.</summary>
public enum HandTestSetupStage { None, Planned, Preparing, Ready, Failed, ByHand }

/// <summary>The test being done: its number and title, the step on the screen, what was said of each step, a note, and
/// its setup: the stage, what was done or why not, and the profiles to put back when it ends ("" for none).</summary>
public sealed record HandTestRun(int Id, string Title, int Step, IReadOnlyList<HandTestMark> Marks, string Note, DateTimeOffset Started)
{
    public HandTestSetupStage Setup { get; init; }
    public string SetupNote { get; init; } = "";
    public string RestoreVehicle { get; init; } = "";
    public string RestoreTool { get; init; } = "";

    /// <summary>When its steps were first shown (its setup done or left to the operator); null before.</summary>
    public DateTimeOffset? StepsFrom { get; init; }

    /// <summary>What the app told the operator while the steps were shown (the last <see cref="HandTestService.MaxSeen"/>).</summary>
    public IReadOnlyList<HandTestSeen> Seen { get; init; } = Array.Empty<HandTestSeen>();

    /// <summary>How many were told in all, those left out of <see cref="Seen"/> too.</summary>
    public int SeenCount { get; init; }
}

/// <summary>Something the app told the operator during a test (a toast, an alarm, a dialog, AutoSteer on or off): the
/// seconds since the steps were shown, the step on the screen (from 0) and the words.</summary>
public sealed record HandTestSeen(int Seconds, int Step, string What)
{
    /// <summary>As written in the result and the bug report: <c>1:05 step 2: Toast: ...</c>.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Seconds / 60}:{Seconds % 60:00} step {Step + 1}: {What}");
}

/// <summary>A hand test done: one line of <c>results.jsonl</c>; <see cref="Setup"/> says how it was set up
/// (<c>app</c>, <c>by hand</c>, or "" for a test with no setup).</summary>
public sealed record HandTestResult(int Id, string Title, HandTestOutcome Outcome, string Note,
    DateTimeOffset Started, DateTimeOffset Finished, IReadOnlyList<HandTestMark> Marks, string Build)
{
    public string Setup { get; init; } = "";

    /// <summary>What the app told the operator during the test, each as <see cref="HandTestSeen.ToString"/>.</summary>
    public IReadOnlyList<string> Seen { get; init; } = Array.Empty<string>();
}

/// <summary>What the page is sent: a number that changes with every change, and the state as JSON.</summary>
public sealed record HandTestSnapshot(long Version, string Json);

/// <summary>
/// Profiles a hand test loaded, to put back when it ends: the pair in use before it, and the test that loaded them.
/// Kept on the disk while that test runs (<see cref="HandTestService.PutBackFile"/>), so an app stopped during the test
/// still knows them at its next start.
/// </summary>
public sealed record HandTestPutBack(int Test, string Title, string Vehicle, string Tool);

/// <summary>
/// Guided hand tests (fork only, Docs/HAND_TESTS.md): the tester's pack of tests still to do
/// (<see cref="HandTestPack"/>), the test being done and what was said of each step, and the results, kept in the data
/// folder (<c>HandTests/pack.json</c>, <c>HandTests/results.jsonl</c>), told in the log as <c>[HandTest]</c> lines and
/// put in every bug report (<see cref="Report"/>). It guides and records; it changes nothing else in the app.
///
/// State: the pack, the run and the results, owned by the host loop: written there only (checked in debug builds:
/// the web commands that change them are run there), and read there (the bug report). The page reads
/// <see cref="Snapshot"/>, a whole new record made on the host loop after each change and swapped in, so the
/// broadcaster's thread reads it without a lock. The files are written on the host loop, one small write per tap.
/// Lives as long as the backend; <see cref="Start"/> reads the files once (of the results, only the newest
/// <see cref="ResultsKept"/>, from the end of the file).
/// <para>
/// A result is kept in memory and shown once the test ends; it is on the disk once appended to <c>results.jsonl</c>.
/// One the disk refuses waits (<see cref="Unwritten"/>), is said to the operator (<see cref="WriteFailed"/>, the page,
/// the bug report) and is written before the next one, in order: not lost while the app runs.
/// </para>
/// <para>
/// The shared folder (<see cref="SyncFolder"/>, kept in <c>HandTests/sync.json</c>, this computer's own): a folder a
/// cloud drive keeps in step (Google Drive for desktop), where the pack is read from and the results are written to
/// (<see cref="HandTestSharedFolder"/>). Its file work runs on a worker, one look at a time
/// (<see cref="Sync"/>, <see cref="FindSyncFolder"/>): a cloud drive's folder can hold a read up while it downloads,
/// and the host loop must not wait for it. The worker reads and writes only the files, with what it was handed; what it
/// found is applied on the host loop (a pack loaded as <see cref="Load"/> loads one, the status for the page), never
/// while a test is being done (its steps are the pack's). Looked at when the service starts, when the window's list is
/// opened (<c>handtest.sync</c>) and after each result.
/// </para>
/// </summary>
public sealed class HandTestService
{
    public const string PackFile = "pack.json";
    public const string ResultsFile = "results.jsonl";
    /// <summary>The profiles to put back, while a test that loaded others runs (<see cref="HandTestPutBack"/>).</summary>
    public const string PutBackFile = "putback.json";
    /// <summary>The shared folder's setting, this computer's own (<see cref="SyncFolder"/>).</summary>
    public const string SyncFile = "sync.json";

    /// <summary>The results kept in memory and told to the page (the file keeps every one; only these are read).</summary>
    public const int ResultsKept = 500;

    /// <summary>The most a note may be.</summary>
    public const int MaxNote = 2000;

    /// <summary>The most a test keeps of what the app told the operator (the last ones), and the longest each is kept.</summary>
    public const int MaxSeen = 100;
    public const int MaxSeenText = 300;

    // The tester's words as he wrote them (accents, "+", quotes) in the results file and the frame: both are read as
    // JSON, never put into a page as HTML (the page uses textContent).
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IUiDispatcher _host;
    private readonly ILogger? _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly List<HandTestResult> _results = new();
    private readonly List<HandTestResult> _unwritten = new();
    private long _version;
    private volatile HandTestSnapshot _snapshot;
    private string? _packText;       // the pack in use as its file has it, to tell a pack in the shared folder from it
    private bool _syncBusy, _syncAgain, _findBusy;

    public HandTestService(IUiDispatcher host, ILoggerFactory? logs = null, string? folder = null, Func<DateTimeOffset>? now = null)
    {
        _host = host;
        _log = logs?.CreateLogger("HandTest");
        Folder = folder ?? Path.Combine(AppDataRoot.Documents, "HandTests");
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _snapshot = new HandTestSnapshot(0, BuildJson());
    }

    /// <summary>How the shared folder's file work is run: on the thread pool. A test runs it at once, on its own thread.</summary>
    internal Func<Action, System.Threading.Tasks.Task> RunAside { get; set; } = work => System.Threading.Tasks.Task.Run(work);

    /// <summary>The computer's name in its results file there (<see cref="HandTestSharedFolder.ResultsFileFor"/>).</summary>
    internal string Computer { get; set; } = Environment.MachineName;

    /// <summary>The cloud drives' roots <see cref="FindSyncFolder"/> looks in.</summary>
    internal Func<IEnumerable<string>> DriveRoots { get; set; } = HandTestSharedFolder.DriveRoots;

    /// <summary>The shared folder the pack is read from and the results written to, "" for none (this computer's own,
    /// <see cref="SyncFile"/>).</summary>
    public string SyncFolder { get; private set; } = "";

    /// <summary>What the last look at the shared folder did, in words for the screen and the bug report ("" before any).</summary>
    public string SyncStatus { get; private set; } = "";

    /// <summary>When the last look at the shared folder ended, or null.</summary>
    public DateTimeOffset? SyncedAt { get; private set; }

    /// <summary>The folder the pack and the results are in.</summary>
    public string Folder { get; }

    public HandTestPack? Pack { get; private set; }

    /// <summary>Why the pack in the folder was not read at start, or null.</summary>
    public string? PackRefusal { get; private set; }

    public HandTestRun? Running { get; private set; }

    /// <summary>A test ended (passed, failed or stopped), on the host loop, after its result is written: the setup
    /// puts back the profiles it loaded (<see cref="HandTestRun.RestoreVehicle"/>).</summary>
    public event Action<HandTestRun>? Ended;

    /// <summary>The last <see cref="ResultsKept"/> results, oldest first.</summary>
    public IReadOnlyList<HandTestResult> Results => _results;

    /// <summary>How many results the disk refused, waiting to be written before the next one (lost if the app stops).</summary>
    public int Unwritten => _unwritten.Count;

    /// <summary>Why the last write of the results failed, while any is waiting; null when all are on the disk.</summary>
    public string? WriteError { get; private set; }

    /// <summary>The disk refused a result: what to tell the operator (on the host loop).</summary>
    public event Action<string>? WriteFailed;

    /// <summary>
    /// Profiles a test loaded before the app stopped during it (read at start from <see cref="PutBackFile"/>): the pair in
    /// use before that test, never put back. The window offers to put them back (the setup runner, as at a test's end)
    /// or to leave them; the next test that loads profiles puts them back when it ends instead. Null when none.
    /// </summary>
    public HandTestPutBack? Stranded { get; private set; }

    /// <summary>The state for the page, made new after every change (any thread may read it).</summary>
    public HandTestSnapshot Snapshot => _snapshot;

    /// <summary>Read the pack and the results from the folder, on the host loop (the backend's start).</summary>
    public void Start() => _host.Post(ReadFolder);

    /// <summary>Read the pack and the results from the folder. A file that cannot be read leaves nothing loaded.</summary>
    public void ReadFolder()
    {
        OwnerThread.Assert(_host, "Hand tests");
        Pack = null;
        PackRefusal = null;
        Stranded = null;
        _results.Clear();
        _packText = null;
        ReadPutBack();
        ReadSyncSetting();
        var packPath = Path.Combine(Folder, PackFile);
        try
        {
            if (File.Exists(packPath))
            {
                var text = File.ReadAllText(packPath, Encoding.UTF8);
                var (pack, refusal) = HandTestPack.Parse(text);
                Pack = pack;
                PackRefusal = refusal;
                if (pack is not null) _packText = text;
                if (refusal is not null) _log?.LogWarning("The pack in {Folder} was not read: {Refusal}", Folder, refusal);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PackRefusal = "The pack could not be read: " + ex.Message;
            _log?.LogWarning("The pack in {Folder} could not be read: {Error}", Folder, ex.Message);
        }
        try
        {
            var resultsPath = Path.Combine(Folder, ResultsFile);
            if (File.Exists(resultsPath))
                foreach (var line in NewestLines(resultsPath, ResultsKept))
                    if (ReadResult(line) is { } r) Keep(r);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("The hand test results in {Folder} could not be read: {Error}", Folder, ex.Message);
        }
        if (Pack is not null)
            _log?.LogInformation("Pack \"{Name}\" ({Made}): {Count} tests", Pack.Name, Pack.Made, Pack.Tests.Count);
        Changed();
        Sync();
    }

    /// <summary>
    /// Take a pack (the file the operator picked), keep it in the folder and use it. Returns why it is refused,
    /// or null. A test being done when the pack changes goes on if the new pack has it done the same way (its steps
    /// and setup, <see cref="HandTest.DoneAs"/>), else it is stopped: what was said of each step was said of those steps.
    /// </summary>
    public string? Load(string json)
    {
        OwnerThread.Assert(_host, "Hand tests");
        var (pack, refusal) = HandTestPack.Parse(json);
        if (pack is null) return refusal;
        try
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, PackFile);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The pack could not be saved: " + ex.Message;
        }
        var before = Running is { } r ? Pack?.Find(r.Id) : null;
        Pack = pack;
        PackRefusal = null;
        _packText = json;
        _log?.LogInformation("Pack \"{Name}\" ({Made}) loaded: {Count} tests", pack.Name, pack.Made, pack.Tests.Count);
        if (Running is { } run)
        {
            if (pack.Find(run.Id) is { } t && before is not null && before.DoneAs(t))
                Running = run with { Title = t.Title };
            else
            {
                _log?.LogInformation("Test {Id} is stopped: the pack loaded {Why}", run.Id,
                    pack.Find(run.Id) is null ? "has no test of that number" : "has its steps or its setup changed");
                Stop();
            }
        }
        Changed();
        return null;
    }

    /// <summary>
    /// Use <paramref name="path"/> as the shared folder ("" for none), keep it in <see cref="SyncFile"/> and look at it
    /// at once. Returns why it is refused, or null: a folder must be there, named in full.
    /// </summary>
    public string? SetSyncFolder(string path)
    {
        OwnerThread.Assert(_host, "Hand tests");
        path = OneLine(path ?? "").Trim('"');
        if (path.Length > 0)
        {
            string full;
            try
            {
                if (!Path.IsPathFullyQualified(path)) return "Give the folder's whole path (for example G:\\My Drive\\Agopenweb)";
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return "That is not a folder's path: " + ex.Message;
            }
            if (!Directory.Exists(full)) return "There is no folder " + full;
            if (IsOurOwn(full)) return "That is the app's own data folder: choose the folder your cloud drive keeps in step";
            path = full;
        }
        try
        {
            Directory.CreateDirectory(Folder);
            var file = Path.Combine(Folder, SyncFile);
            if (path.Length == 0) File.Delete(file);
            else
            {
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new { folder = path }, Json), new UTF8Encoding(false));
                File.Move(tmp, file, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The folder could not be kept: " + ex.Message;
        }
        SyncFolder = path;
        SyncStatus = "";
        SyncedAt = null;
        _log?.LogInformation(path.Length == 0 ? "No shared folder for the hand tests" : "Shared folder for the hand tests: {Folder}", path);
        Changed();
        Sync();
        return null;
    }

    // The app's own data folder (the folder of HandTests/) or a folder in it: never the shared one, whose name is the same
    // but for its case on the tester's computers (Documents\AgOpenWeb and the Drive's Agopenweb).
    private bool IsOurOwn(string full)
    {
        var data = Path.GetDirectoryName(Path.GetFullPath(Folder));
        if (data is null) return false;
        data = Path.TrimEndingDirectorySeparator(data);
        return full.Equals(data, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private void ReadSyncSetting()
    {
        SyncFolder = "";
        var path = Path.Combine(Folder, SyncFile);
        try
        {
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("folder", out var f)
                && f.ValueKind == JsonValueKind.String && f.GetString() is { Length: > 0 } folder && Path.IsPathFullyQualified(folder))
                SyncFolder = OneLine(folder);
            else _log?.LogWarning("{File} in {Folder} does not read: no shared folder", SyncFile, Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _log?.LogWarning("{File} in {Folder} could not be read: {Error}", SyncFile, Folder, ex.Message);
        }
    }

    /// <summary>
    /// Look at the shared folder (on a worker): its newest pack is loaded when it is not the one in use, and this
    /// computer's results are written there. Nothing with no shared folder; one look at a time (asked again while one
    /// runs, another follows it).
    /// </summary>
    public void Sync()
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (SyncFolder.Length == 0) return;
        if (_syncBusy) { _syncAgain = true; return; }
        _syncBusy = true;
        _syncAgain = false;
        Changed();
        string folder = SyncFolder, results = Path.Combine(Folder, ResultsFile), computer = Computer;
        RunAside(() =>
        {
            HandTestFolderLook look;
            try { look = HandTestSharedFolder.Look(folder, results, computer); }
            catch (Exception ex)
            {   // a fault of the look is said, never left on the worker
                look = new HandTestFolderLook(true, null, "", "the look failed: " + ex.Message, HandTestSharedFolder.ResultsFileFor(computer), 0, false, null);
            }
            _host.Post(() => ApplyLook(folder, look));
        });
    }

    // What a look found, on the host loop. A look at a folder no longer the one set is let go (the folder was changed
    // while it ran: the change looks again).
    private void ApplyLook(string folder, HandTestFolderLook look)
    {
        OwnerThread.Assert(_host, "Hand tests");
        _syncBusy = false;
        if (folder != SyncFolder)
        {
            _syncAgain = false;
            if (SyncFolder.Length > 0) Sync(); else Changed();
            return;
        }
        var said = new List<string>();
        if (!look.FolderThere) said.Add("the folder is not there (is the cloud drive running?)");
        else
        {
            if (look.PackError is not null) said.Add("the pack was not read: " + look.PackError);
            else if (look.PackText is null) said.Add("no pack in it (a .json file with \"hand-tests\" in its name)");
            else if (look.PackText == _packText) said.Add("pack up to date");
            else if (Running is not null) { said.Add(look.PackFile + " is waiting: loaded once no test is being done"); }
            else
            {
                var (pack, refusal) = HandTestPack.Parse(look.PackText);
                if (pack is null) said.Add(look.PackFile + " was not read: " + refusal);
                else if (Pack is { } inUse && Older(pack.Made, inUse.Made))
                    said.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{look.PackFile} (made {OneLine(pack.Made)}) is older than the pack in use (made {OneLine(inUse.Made)}): left"));
                else if (Load(look.PackText) is { } notLoaded) said.Add(look.PackFile + " not loaded: " + notLoaded);
                else said.Add(string.Create(CultureInfo.InvariantCulture, $"pack loaded from {look.PackFile}: {pack.Tests.Count} tests"));
            }
            said.Add(look.ResultsError is not null ? "the results were not written: " + look.ResultsError
                : look.ResultsLines == 0 ? "no results to send yet"
                : string.Create(CultureInfo.InvariantCulture,
                    $"{look.ResultsLines} results {(look.ResultsWritten ? "written to" : "already in")} {look.ResultsFile}"));
        }
        SyncStatus = string.Join("; ", said);
        SyncedAt = _now();
        if (look.ResultsError is not null || look.PackError is not null || !look.FolderThere)
            _log?.LogWarning("Shared folder {Folder}: {Status}", folder, SyncStatus);
        else if (look.ResultsWritten || SyncStatus.Contains("loaded", StringComparison.Ordinal))
            _log?.LogInformation("Shared folder {Folder}: {Status}", folder, SyncStatus);
        Changed();
        if (_syncAgain) Sync();
    }

    // A pack made before another, when both say when as a date. The tester's script writes "2026-12-18 18:52 Lisbon":
    // the date and time first, then the place, read by the first 16 characters; any other date as .NET reads it.
    private static bool Older(string made, string than) => Made(made) is { } a && Made(than) is { } b && a < b;

    private static DateTime? Made(string made)
    {
        made = (made ?? "").Trim();
        if (made.Length >= 16 && DateTime.TryParseExact(made[..16], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var stamped)) return stamped;
        return DateTime.TryParse(made, CultureInfo.InvariantCulture, DateTimeStyles.None, out var any) ? any : null;
    }

    /// <summary>
    /// Look for the shared folder in this computer's cloud drives (on a worker, <see cref="HandTestSharedFolder.Find"/>):
    /// the first found is used (one with a pack in it first) and said with the others; none found is said.
    /// </summary>
    public void FindSyncFolder()
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (_findBusy) return;
        _findBusy = true;
        SyncStatus = "looking for the folder " + HandTestSharedFolder.FolderName + " in this computer's cloud drives…";
        Changed();
        string data = Path.GetDirectoryName(Path.GetFullPath(Folder)) ?? Folder;
        var roots = DriveRoots;
        RunAside(() =>
        {
            IReadOnlyList<string> found;
            try
            {
                found = HandTestSharedFolder.Find(roots(), data)
                    .OrderByDescending(f => HasPack(f)).ToList();
            }
            catch (Exception ex)
            {
                _host.Post(() => { _findBusy = false; SyncStatus = "the folder could not be looked for: " + ex.Message; Changed(); });
                return;
            }
            _host.Post(() => FoundFolders(found));
        });
    }

    private static bool HasPack(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Any(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(f).Contains(HandTestSharedFolder.PackNamePart, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void FoundFolders(IReadOnlyList<string> found)
    {
        OwnerThread.Assert(_host, "Hand tests");
        _findBusy = false;
        if (found.Count == 0)
        {
            SyncStatus = "no folder named " + HandTestSharedFolder.FolderName
                + " in a Google Drive on this computer: is Google Drive for desktop installed and signed in? Or give its path";
            SyncedAt = _now();
            _log?.LogInformation("No shared folder for the hand tests found");
            Changed();
            return;
        }
        _log?.LogInformation("Shared folders found: {Folders}", string.Join(", ", found));
        if (SetSyncFolder(found[0]) is { } refused)
        {
            SyncStatus = "found " + found[0] + " but it is not used: " + refused;
            Changed();
        }
        else if (found.Count > 1)
        {
            SyncStatus = "found " + found.Count.ToString(CultureInfo.InvariantCulture) + " folders, using the first; the others: "
                + string.Join(", ", found.Skip(1));
            Changed();
        }
    }

    /// <summary>Start a test of the pack (a test being done is stopped first). Returns why not, or null.</summary>
    public string? Begin(int id)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Pack?.Find(id) is not { } test) return string.Create(CultureInfo.InvariantCulture, $"There is no test {id} in the pack");
        if (Running is not null) Stop();
        Running = new HandTestRun(test.Id, test.Title, 0, new HandTestMark[test.Steps.Count], "", _now())
        {
            Setup = test.Setup is null ? HandTestSetupStage.None : HandTestSetupStage.Planned,
            StepsFrom = test.Setup is null ? _now() : null,
        };
        _log?.LogInformation("Test {Id} started: {Title}", test.Id, test.Title);
        if (test.Setup is null) LogStep();
        else _log?.LogInformation("Test {Id}: its setup is shown", test.Id);
        Changed();
        return null;
    }

    /// <summary>Show another step of the test being done (Back, or the next one).</summary>
    public void GoTo(int step)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { } run || !StepsShown(run) || step < 0 || step >= run.Marks.Count || step == run.Step) return;
        Running = run with { Step = step };
        LogStep();
        Changed();
    }

    /// <summary>What the operator said of a step; as expected for the step on the screen moves on to the next step. A
    /// mark for another step (a tap sent twice, or late, after the screen moved on) is kept and leaves the step shown.</summary>
    public void Mark(int step, HandTestMark mark)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { } run || !StepsShown(run) || step < 0 || step >= run.Marks.Count) return;
        var marks = run.Marks.ToArray();
        marks[step] = mark;
        int next = step != run.Step ? run.Step
            : mark == HandTestMark.AsExpected && step + 1 < marks.Length ? step + 1 : step;
        Running = run with { Marks = marks, Step = next };
        _log?.LogInformation("Test {Id} step {Step} of {Steps}: {Mark}", run.Id, step + 1, marks.Length, Words(mark));
        if (next != run.Step) LogStep();
        Changed();
    }

    /// <summary>The setup of the test being done has started (the operator said Prepare).</summary>
    public void SetupBegun()
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { Setup: HandTestSetupStage.Planned or HandTestSetupStage.Failed } run) return;
        Running = run with { Setup = HandTestSetupStage.Preparing, SetupNote = "" };
        _log?.LogInformation("Test {Id}: preparing", run.Id);
        Changed();
    }

    /// <summary>The setup a step further: what is being done now, for the screen.</summary>
    public void SetupDoing(string what)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { Setup: HandTestSetupStage.Preparing } run || run.SetupNote == what) return;
        Running = run with { SetupNote = what };
        _log?.LogInformation("Test {Id}: {What}", run.Id, what);
        Changed();
    }

    /// <summary>The setup is done: what was done, and the profiles to put back when the test ends ("" for none).</summary>
    public void SetupDone(string done, string restoreVehicle, string restoreTool)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { Setup: HandTestSetupStage.Preparing } run) return;
        Running = PutBackLater(run with { Setup = HandTestSetupStage.Ready, SetupNote = done, StepsFrom = _now() },
            restoreVehicle, restoreTool);
        _log?.LogInformation("Test {Id} prepared: {Done}", run.Id, done);
        LogStep();
        Changed();
    }

    /// <summary>
    /// The setup loaded other profiles: the pair in use before, put back when the test ends. Kept with the run at once
    /// (and on the disk), so a setup the operator takes over, or a test stopped while its field opens, still puts them
    /// back (Sourcery on fork #406).
    /// </summary>
    public void SetupLoadedProfiles(string restoreVehicle, string restoreTool)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { Setup: HandTestSetupStage.Preparing } run) return;
        Running = PutBackLater(run, restoreVehicle, restoreTool);
        Changed();
    }

    /// <summary>The setup stopped: why (the operator can put it right and Prepare again, or set the test up himself).
    /// Profiles it loaded before it stopped are still put back at the end.</summary>
    public void SetupFailed(string why, string restoreVehicle = "", string restoreTool = "")
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { Setup: HandTestSetupStage.Preparing } run) return;
        Running = PutBackLater(run with { Setup = HandTestSetupStage.Failed, SetupNote = why }, restoreVehicle, restoreTool);
        _log?.LogWarning("Test {Id} not prepared: {Why}", run.Id, why);
        Changed();
    }

    /// <summary>The operator sets the test up himself (also while the app was preparing it): the steps are shown.</summary>
    public void SetupByHand()
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { Setup: HandTestSetupStage.Planned or HandTestSetupStage.Failed or HandTestSetupStage.Preparing } run) return;
        Running = run with { Setup = HandTestSetupStage.ByHand, StepsFrom = _now() };
        _log?.LogInformation("Test {Id}: set up by hand", run.Id);
        LogStep();
        Changed();
    }

    // The profiles the test's setup loaded over (kept from its first Prepare that loaded any), kept on the disk until the
    // test ends. Profiles left by a test the app stopped during are the ones put back instead: the pair in use before that
    // test, not that test's own.
    private HandTestRun PutBackLater(HandTestRun run, string vehicle, string tool)
    {
        if (run.RestoreVehicle.Length + run.RestoreTool.Length > 0 || vehicle.Length + tool.Length == 0) return run;
        if (Stranded is { } st)
        {
            _log?.LogInformation("Test {Id} puts back the profiles in use before test {Before} when it ends: {Vehicle} and {Tool}",
                run.Id, st.Test, st.Vehicle, st.Tool);
            vehicle = st.Vehicle;
            tool = st.Tool;
            Stranded = null;
        }
        run = run with { RestoreVehicle = vehicle, RestoreTool = tool };
        WritePutBack(new HandTestPutBack(run.Id, run.Title, vehicle, tool));
        return run;
    }

    /// <summary>The profiles left by a test the app stopped during are put back (by the setup runner) or left as they
    /// are: no longer offered.</summary>
    public void ForgetStranded()
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Stranded is not { } st) return;
        Stranded = null;
        _log?.LogInformation("The profiles in use before test {Test} are no longer offered", st.Test);
        DeletePutBack();
        Changed();
    }

    private void ReadPutBack()
    {
        var path = Path.Combine(Folder, PutBackFile);
        try
        {
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.Object
                && r.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.Number && test.TryGetInt32(out int id)
                && r.TryGetProperty("vehicle", out var v) && v.ValueKind == JsonValueKind.String
                && r.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String
                && v.GetString()!.Length + t.GetString()!.Length > 0)
            {
                string title = r.TryGetProperty("title", out var ti) && ti.ValueKind == JsonValueKind.String ? ti.GetString()! : "";
                Stranded = new HandTestPutBack(id, OneLine(title), OneLine(v.GetString()!), OneLine(t.GetString()!));
                _log?.LogWarning("The app stopped during hand test {Test}, which had loaded other profiles: the ones in use before it were {Vehicle} and {Tool}",
                    id, Stranded.Vehicle, Stranded.Tool);
            }
            else _log?.LogWarning("{File} in {Folder} does not read: left alone", PutBackFile, Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.LogWarning("{File} in {Folder} could not be read: {Error}", PutBackFile, Folder, ex.Message);
        }
    }

    private void WritePutBack(HandTestPutBack p)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var tmp = Path.Combine(Folder, PutBackFile + ".tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { test = p.Test, title = p.Title, vehicle = p.Vehicle, tool = p.Tool }, Json),
                new UTF8Encoding(false));
            File.Move(tmp, Path.Combine(Folder, PutBackFile), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("The profiles to put back after test {Test} could not be kept on the disk: {Error}", p.Test, ex.Message);
        }
    }

    private void DeletePutBack()
    {
        try { File.Delete(Path.Combine(Folder, PutBackFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("{File} in {Folder} could not be deleted: {Error}", PutBackFile, Folder, ex.Message);
        }
    }

    /// <summary>
    /// Something the app told the operator (a toast, an alarm, a dialog, AutoSteer on or off), noted with the test being
    /// done while its steps are shown, so the result says what the app did as well as what the operator saw. Not
    /// logged again: the log has it already. <paramref name="at"/> is when it was told (it is posted here from other
    /// threads): one told before the steps of the test being done were shown is not that test's.
    /// </summary>
    public void Seen(string what, DateTimeOffset? at = null)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { StepsFrom: { } from } run || !StepsShown(run)) return;
        var when = at ?? _now();
        if (when < from) return;
        what = OneLine(what);
        if (what.Length == 0) return;
        if (what.Length > MaxSeenText) what = what[..MaxSeenText];
        int seconds = (int)Math.Clamp((when - from).TotalSeconds, 0, int.MaxValue);
        var seen = run.Seen.Count < MaxSeen ? new List<HandTestSeen>(run.Seen) : run.Seen.Skip(run.Seen.Count - MaxSeen + 1).ToList();
        seen.Add(new HandTestSeen(seconds, run.Step, what));
        Running = run with { Seen = seen, SeenCount = run.SeenCount + 1 };
        Changed();
    }

    /// <summary>The operator's note on the test being done (replaces the one before).</summary>
    public void SetNote(string note)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { } run) return;
        note = OneLine(note);
        if (note.Length > MaxNote) note = note[..MaxNote];
        if (note == run.Note) return;
        Running = run with { Note = note };
        _log?.LogInformation("Test {Id} note: {Note}", run.Id, note);
        Changed();
    }

    /// <summary>End the test being done, passed or failed: its result is written. Null when none was being done, or
    /// its steps are not shown yet (its setup not done).</summary>
    public HandTestResult? Finish(bool passed) =>
        Running is { } run && StepsShown(run) ? End(passed ? HandTestOutcome.Passed : HandTestOutcome.Failed) : null;

    /// <summary>Stop the test being done without a verdict; written as stopped. Null when none was being done.</summary>
    public HandTestResult? Stop() => End(HandTestOutcome.Stopped);

    private HandTestResult? End(HandTestOutcome outcome)
    {
        OwnerThread.Assert(_host, "Hand tests");
        if (Running is not { } run) return null;
        var result = new HandTestResult(run.Id, run.Title, outcome, run.Note, run.Started, _now(), run.Marks, Build)
        {
            Seen = run.Seen.Select(x => x.ToString()).ToArray(),
            Setup = run.Setup switch
            {
                HandTestSetupStage.Ready => "app",
                HandTestSetupStage.ByHand => "by hand",
                HandTestSetupStage.None => "",
                _ => "not prepared",
            },
        };
        Running = null;
        // Its profiles are put back now (the setup runner, on Ended) or the operator is told to: no longer kept.
        if (run.RestoreVehicle.Length + run.RestoreTool.Length > 0) DeletePutBack();
        Keep(result);
        _unwritten.Add(result);
        _log?.LogInformation("Test {Id} {Outcome}{Note}", run.Id, outcome.ToString().ToLowerInvariant(),
            run.Note.Length == 0 ? "" : " (note: " + run.Note + ")");
        WriteWaiting();
        Changed();
        Ended?.Invoke(run);
        Sync();
        return result;
    }

    // Every result not on the disk yet, oldest first, appended to results.jsonl. One the disk refuses stays with the rest
    // after it, said once each time (the log, the operator), and is tried again with the next result.
    private void WriteWaiting()
    {
        if (_unwritten.Count == 0) return;
        var path = Path.Combine(Folder, ResultsFile);
        try
        {
            Directory.CreateDirectory(Folder);
            while (_unwritten.Count > 0)
            {
                AppendLine(path, WriteResult(_unwritten[0]));
                _unwritten.RemoveAt(0);
            }
            if (WriteError is not null) _log?.LogInformation("The hand test results waiting are written to {Folder}", Folder);
            WriteError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteError = ex.Message;
            _log?.LogWarning("{Count} hand test results could not be written to {Folder}: {Error}", _unwritten.Count, Folder, ex.Message);
            WriteFailed?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"The hand test result is not saved on the disk ({ex.Message}). It is kept on the screen and saved with the next result; {_unwritten.Count} waiting."));
        }
    }

    // One line at the end of the file. A last line cut short (a power cut while it was written) gets its line break
    // first, so the new line is read as one of its own and not as the end of the cut one.
    private static void AppendLine(string path, string line)
    {
        using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        bool cut = false;
        if (fs.Length > 0)
        {
            fs.Seek(-1, SeekOrigin.End);
            cut = fs.ReadByte() != '\n';
        }
        fs.Seek(0, SeekOrigin.End);
        var bytes = new UTF8Encoding(false).GetBytes((cut ? "\n" : "") + line + "\n");
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    // The last <paramref name="count"/> whole lines of a file (a record ends with '}'; a line cut short by a power cut
    // does not), oldest first, read back from its end a block at a time: a file of years of results is not read whole at
    // the start (on the host loop). A line break is one byte in UTF-8 and never part of another character, so the text
    // is decoded from a line's start only.
    internal static List<string> NewestLines(string path, int count)
    {
        const int Block = 64 * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long end = fs.Length, start = end;
        int whole = 0;
        int lastByte = -1;            // the last byte of the line being read back that is not a space, -1 for none yet
        var buffer = new byte[Block];
        bool enough = false;
        while (start > 0 && !enough)
        {
            int n = (int)Math.Min(Block, start);
            long at = start - n;
            fs.Seek(at, SeekOrigin.Begin);
            fs.ReadExactly(buffer, 0, n);
            start = at;
            for (int i = n - 1; i >= 0; i--)
            {
                byte c = buffer[i];
                if (c == '\n')
                {
                    if (lastByte == '}' && ++whole == count) { start = at + i + 1; enough = true; break; }
                    lastByte = -1;
                }
                else if (lastByte < 0 && c is not ((byte)' ' or (byte)'\r' or (byte)'\t'))
                    lastByte = c;
            }
        }
        fs.Seek(start, SeekOrigin.Begin);
        var bytes = new byte[end - start];
        fs.ReadExactly(bytes, 0, bytes.Length);
        var lines = Encoding.UTF8.GetString(bytes).Split('\n').Where(l => l.TrimEnd().EndsWith('}')).ToList();
        return lines.Count > count ? lines.GetRange(lines.Count - count, count) : lines;
    }

    /// <summary>
    /// The bug report's <c>hand_tests.txt</c>: the pack, the test being done and the last results, and the steps of the
    /// test being done or, with none, of the last one ended (a failed test's bug report is made just after it ends), each
    /// with what was said of it. Every text from the pack or the results file on one line of its own.
    /// </summary>
    public string Report()
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(inv, $"Folder: {Folder}\n");
        if (Pack is { } p) sb.Append(inv, $"Pack: \"{OneLine(p.Name)}\" ({OneLine(p.Made)}), {p.Tests.Count} tests\n");
        else sb.Append(PackRefusal is null ? "Pack: none\n" : "Pack: not read: " + OneLine(PackRefusal) + "\n");
        sb.Append("Shared folder: ").Append(SyncFolder.Length == 0 ? "none" : OneLine(SyncFolder));
        if (SyncStatus.Length > 0) sb.Append(inv, $"; last look {SyncedAt:yyyy-MM-dd HH:mm:ss} UTC: ").Append(OneLine(SyncStatus));
        sb.Append('\n');
        if (_unwritten.Count > 0)
            sb.Append(inv, $"NOT SAVED ON THE DISK: {_unwritten.Count} results, waiting ({OneLine(WriteError ?? "")})\n");
        if (Stranded is { } st)
            sb.Append(inv, $"The app stopped during test {st.Test}, which had loaded other profiles; the ones in use before it, not put back yet: {OneLine(st.Vehicle)} and {OneLine(st.Tool)}\n");
        if (Running is { } run)
        {
            sb.Append(inv, $"Being done: test {run.Id} \"{OneLine(run.Title)}\", step {run.Step + 1} of {run.Marks.Count}, since {run.Started:yyyy-MM-dd HH:mm:ss} UTC\n");
            if (run.Setup != HandTestSetupStage.None)
                sb.Append(inv, $"  setup: {run.Setup}{(run.SetupNote.Length > 0 ? ": " + OneLine(run.SetupNote) : "")}\n");
            AppendSteps(sb, Pack?.Find(run.Id), run.Marks);
            if (run.Note.Length > 0) sb.Append("  note: ").Append(OneLine(run.Note)).Append('\n');
            if (run.SeenCount > run.Seen.Count) sb.Append(inv, $"  seen by the app: the last {run.Seen.Count} of {run.SeenCount}\n");
            foreach (var x in run.Seen) sb.Append("  seen: ").Append(OneLine(x.ToString())).Append('\n');
        }
        sb.Append(inv, $"Results (last {Math.Min(30, _results.Count)} of {_results.Count} kept):\n");
        foreach (var r in _results.Skip(Math.Max(0, _results.Count - 30)))
        {
            sb.Append(inv, $"  {r.Finished:yyyy-MM-dd HH:mm} test {r.Id} {r.Outcome.ToString().ToLowerInvariant()}");
            sb.Append(" [").Append(string.Join(' ', r.Marks.Select(m => m == HandTestMark.None ? "-" : Short(m)))).Append(']');
            if (r.Setup.Length > 0) sb.Append(" setup: ").Append(OneLine(r.Setup));
            if (r.Note.Length > 0) sb.Append(" note: ").Append(OneLine(r.Note));
            sb.Append(inv, $" ({OneLine(r.Build)})\n");
        }
        // The last test ended (a failed test's bug report is made just after it): its steps and what the app told the operator.
        if (Running is null && _results.Count > 0)
        {
            var last = _results[^1];
            sb.Append(inv, $"Last test ended: test {last.Id} \"{OneLine(last.Title)}\", {last.Outcome.ToString().ToLowerInvariant()}\n");
            AppendSteps(sb, Pack?.Find(last.Id), last.Marks);
        }
        if (_results.Count > 0 && _results[^1] is { Seen.Count: > 0 } lastResult)
        {
            sb.Append(inv, $"Seen by the app during test {lastResult.Id}:\n");
            foreach (var x in lastResult.Seen) sb.Append("  ").Append(OneLine(x)).Append('\n');
        }
        return sb.ToString();
    }

    // Each step with what was said of it, and its words from the pack when the pack has the test with those steps.
    private static void AppendSteps(StringBuilder sb, HandTest? test, IReadOnlyList<HandTestMark> marks)
    {
        var inv = CultureInfo.InvariantCulture;
        bool words = test is not null && test.Steps.Count == marks.Count;
        if (!words) sb.Append("  (the steps' words are not in the pack loaded now)\n");
        for (int i = 0; i < marks.Count; i++)
        {
            sb.Append(inv, $"  step {i + 1}: {Words(marks[i])}\n");
            if (!words) continue;
            sb.Append("    do: ").Append(Clip(OneLine(test!.Steps[i].Do), MaxStepText)).Append('\n');
            if (test.Steps[i].Should.Length > 0) sb.Append("    should: ").Append(Clip(OneLine(test.Steps[i].Should), MaxStepText)).Append('\n');
        }
    }

    // The most of a step's words the bug report keeps (the pack holds them whole).
    private const int MaxStepText = 400;

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    // The steps are shown once the setup is done or left to the operator (or the test has none).
    private static bool StepsShown(HandTestRun run) =>
        run.Setup is HandTestSetupStage.None or HandTestSetupStage.Ready or HandTestSetupStage.ByHand;

    private void Keep(HandTestResult r)
    {
        _results.Add(r);
        if (_results.Count > ResultsKept) _results.RemoveRange(0, _results.Count - ResultsKept);
    }

    private void LogStep()
    {
        if (Running is not { } run || Pack?.Find(run.Id) is not { } t) return;
        _log?.LogInformation("Test {Id} step {Step} of {Steps} shown: {Do}", run.Id, run.Step + 1, t.Steps.Count, OneLine(t.Steps[run.Step].Do));
    }

    private void Changed()
    {
        _version++;
        _snapshot = new HandTestSnapshot(_version, BuildJson());
    }

    // The page's view: the pack whole (the steps' words), the run, and the results newest last.
    private string BuildJson()
    {
        var o = new Dictionary<string, object?>
        {
            ["refusal"] = PackRefusal,
            ["pack"] = Pack is null ? null : new
            {
                name = Pack.Name,
                made = Pack.Made,
                tests = Pack.Tests.Select(t => new
                {
                    id = t.Id, title = t.Title, group = t.Group, minutes = t.Minutes, where = t.Where,
                    steps = t.Steps.Select(s => new { @do = s.Do, should = s.Should }),
                    setup = t.Setup is not { } su ? null : new
                    {
                        needs = su.Needs.Select(n => n switch
                        {
                            HandTestNeed.Simulator => "simulator", HandTestNeed.RealGps => "realGps", _ => "rtk",
                        }),
                        vehicle = su.Vehicle, tool = su.Tool, field = su.Field, copy = su.Copy, track = su.Track,
                        obstacles = su.Obstacles.Select(o => new { name = o.Name, level = o.Level.ToName(), at = o.At.ToName(), tree = o.Circle is not null }),
                        tracks = su.Tracks.Select(x => x.Name),
                        start = su.Start is { } st ? new[] { st.E, st.N, st.Heading } : null,
                        job = su.NewJob ? "new" : null,
                        skip = su.Skip is { } sk ? new { mode = sk.ModeName, rows = sk.Rows } : null,
                    },
                }),
            },
            ["run"] = Running is null ? null : new
            {
                id = Running.Id, title = Running.Title, step = Running.Step,
                marks = Running.Marks.Select(Short), note = Running.Note,
                seen = Running.Seen.Skip(Math.Max(0, Running.Seen.Count - 5)).Select(x => new { t = x.Seconds, step = x.Step, what = x.What }),
                seenCount = Running.SeenCount,
                started = Running.Started.ToString("o", CultureInfo.InvariantCulture),
                setup = Running.Setup switch
                {
                    HandTestSetupStage.Planned => "planned", HandTestSetupStage.Preparing => "preparing",
                    HandTestSetupStage.Ready => "ready", HandTestSetupStage.Failed => "failed",
                    HandTestSetupStage.ByHand => "byHand", _ => "none",
                },
                setupNote = Running.SetupNote,
                restore = Running.RestoreVehicle.Length + Running.RestoreTool.Length > 0,
            },
            ["unsaved"] = _unwritten.Count == 0 ? null : new { count = _unwritten.Count, why = WriteError ?? "" },
            ["stranded"] = Stranded is not { } sp ? null : new { test = sp.Test, title = sp.Title, vehicle = sp.Vehicle, tool = sp.Tool },
            ["sync"] = new
            {
                folder = SyncFolder, status = SyncStatus,
                at = SyncedAt?.ToString("o", CultureInfo.InvariantCulture),
                busy = _syncBusy || _findBusy,
                results = HandTestSharedFolder.ResultsFileFor(Computer),
            },
            ["results"] = _results.Select(r => new
            {
                id = r.Id, title = r.Title, outcome = r.Outcome.ToString().ToLowerInvariant(), note = r.Note,
                finished = r.Finished.ToString("o", CultureInfo.InvariantCulture), marks = r.Marks.Select(Short),
            }),
        };
        return JsonSerializer.Serialize(o, Json);
    }

    private static string WriteResult(HandTestResult r) => JsonSerializer.Serialize(new
    {
        test = r.Id,
        title = r.Title,
        outcome = r.Outcome.ToString().ToLowerInvariant(),
        note = r.Note,
        started = r.Started.ToString("o", CultureInfo.InvariantCulture),
        finished = r.Finished.ToString("o", CultureInfo.InvariantCulture),
        steps = r.Marks.Select(Short),
        seen = r.Seen,
        setup = r.Setup,
        build = r.Build,
    }, Json);

    // One line of results.jsonl as WriteResult writes it, or null for a line that is not one (a line cut by a power cut,
    // a hand edit): the test's number, a title, an outcome, the two times and the steps said must be there and read; the
    // note, the build, the setup and what was seen may be missing (lines written before them), never of another kind.
    // A row taken with a field it could not read would be another result than the one done (stopped for a word not
    // known, the year 1 for a time).
    internal static HandTestResult? ReadResult(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("test", out var id) || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt32(out var n) || n < 1) return null;
            bool bad = false;
            string S(string k, bool required)
            {
                if (!o.TryGetProperty(k, out var v)) { bad |= required; return ""; }
                if (v.ValueKind != JsonValueKind.String) { bad = true; return ""; }
                return v.GetString() ?? "";
            }
            DateTimeOffset T(string k)
            {
                if (DateTimeOffset.TryParseExact(S(k, true), "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)) return d;
                bad = true;
                return default;
            }
            HandTestOutcome? outcome = S("outcome", true) switch
            {
                "passed" => HandTestOutcome.Passed, "failed" => HandTestOutcome.Failed, "stopped" => HandTestOutcome.Stopped, _ => null,
            };
            string title = S("title", true), note = S("note", false), build = S("build", false), setup = S("setup", false);
            DateTimeOffset started = T("started"), finished = T("finished");
            var marks = new List<HandTestMark>();
            if (!o.TryGetProperty("steps", out var st) || st.ValueKind != JsonValueKind.Array) return null;
            foreach (var m in st.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.String || FromShort(m.GetString()) is not { } mark) return null;
                marks.Add(mark);
            }
            var seenList = new List<string>();
            if (o.TryGetProperty("seen", out var sn))
            {
                if (sn.ValueKind != JsonValueKind.Array) return null;
                foreach (var x in sn.EnumerateArray())
                {
                    if (x.ValueKind != JsonValueKind.String) return null;
                    seenList.Add(x.GetString() ?? "");
                }
            }
            if (bad || outcome is null) return null;
            return new HandTestResult(n, title, outcome.Value, note, started, finished, marks, build)
            {
                Setup = setup,
                Seen = seenList,
            };
        }
        catch (JsonException) { return null; }
    }

    private static string Short(HandTestMark m) => m switch
    {
        HandTestMark.AsExpected => "ok",
        HandTestMark.NotAsExpected => "not",
        _ => "",
    };

    // A step's mark as written, or null for a word that is not one.
    private static HandTestMark? FromShort(string? s) => s switch
    {
        "ok" => HandTestMark.AsExpected,
        "not" => HandTestMark.NotAsExpected,
        "" => HandTestMark.None,
        _ => null,
    };

    private static string Words(HandTestMark m) => m switch
    {
        HandTestMark.AsExpected => "as expected",
        HandTestMark.NotAsExpected => "NOT as expected",
        _ => "not said",
    };

    // A note or a step's words on one log line (InMemoryLogger writes a line break as \n anyway; this keeps them short).
    private static string OneLine(string s) => s.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static readonly string Build =
        typeof(HandTestService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
