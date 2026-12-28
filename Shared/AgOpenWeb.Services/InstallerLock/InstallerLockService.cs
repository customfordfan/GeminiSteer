// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgOpenWeb.Models;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.InstallerLock;

/// <summary>The lock as it is: a PIN set or not, the parts chosen, open until when and the wait after wrong PINs
/// (both on <see cref="InstallerLockService"/>'s clock, milliseconds). One object, replaced whole.</summary>
public sealed record InstallerLockState(bool PinSet, InstallerLockItem Items, long OpenUntilMs, long WaitUntilMs)
{
    /// <summary>Locked: a PIN set and not opened with it in the last <see cref="InstallerLockService.OpenMinutes"/>.</summary>
    public bool LockedAt(long nowMs) => PinSet && nowMs >= OpenUntilMs;
}

/// <summary>What the screens are told (the Status frame's tail): a PIN set, locked now, waiting after wrong PINs, the
/// parts chosen, the seconds until it locks again (NaN when locked or with no PIN) and the seconds to wait.</summary>
public readonly record struct InstallerLockView(bool PinSet, bool Locked, bool Waiting, InstallerLockItem Items,
    float RelockSeconds, float WaitSeconds);

/// <summary>
/// The installer lock (fork only; File / Application Menu › *Installer Lock*; the rule is <see cref="Models.InstallerLock"/>):
/// the installer sets a PIN and ticks the parts it locks (by definition <see cref="Models.InstallerLock.ByDefinition"/>);
/// while it is locked their doors are hidden on every screen and the host refuses their commands
/// (<see cref="Refusal"/>, asked by <c>RemoteServerWiring</c> at the command door). Unlocked with the PIN, everything is
/// open until <see cref="OpenMinutes"/> pass with no command of a part chosen (each renews it), or until *Lock Now*. A
/// PIN set locks again at every start. <see cref="MaxWrong"/> wrong PINs in a row make the next try wait
/// <see cref="WaitSeconds"/>, and each wrong one after that too. Not a security boundary: deleting
/// <c>InstallerLock.json</c> takes the lock off (a PIN forgotten), and the PIN goes over the network as every command
/// does. The PIN is never written to the log or the file: the file keeps a salted PBKDF2 hash.
/// <para>
/// Thread: the host loop owns the state. <see cref="Start"/> posts the file's read there; <see cref="Command"/> and
/// <see cref="Refusal"/> are run there by the wiring's command door (checked with <see cref="OwnerThread"/>), and the
/// file is written there, a small write per change. The broadcaster's thread reads <see cref="State"/> (one record
/// replaced whole, volatile) through <see cref="ViewAt"/>; whether it is open is worked out from the clock at each look,
/// so no timer is needed to lock it again.
/// </para>
/// </summary>
public sealed class InstallerLockService
{
    public const string FileName = "InstallerLock.json";
    public const string Format = "agopenweb-installer-lock";

    /// <summary>How long it stays open after the PIN, and after each command of a part chosen.</summary>
    public const int OpenMinutes = 30;

    /// <summary>Wrong PINs in a row before a try has to wait, and how long.</summary>
    public const int MaxWrong = 5, WaitSeconds = 60;

    /// <summary>PBKDF2-SHA256 rounds: the hash is for the file, not a defence against someone with the folder.</summary>
    public const int Iterations = 10_000;

    /// <summary>A refusal of one part is written to the log at most once in this long (the toast each time).</summary>
    private const long RefusalLogEveryMs = 10_000;

    private static readonly long OpenMs = OpenMinutes * 60_000L;

    private readonly IUiDispatcher _host;
    private readonly ILogger? _log;
    private readonly Func<long> _clock;
    private volatile InstallerLockState _state = new(false, Models.InstallerLock.ByDefinition, 0, 0);
    private byte[]? _salt, _hash;
    private int _iterations = Iterations;
    private int _wrong;
    private bool _openNoted;
    private readonly List<string> _keysNotKnown = new();
    private readonly Dictionary<InstallerLockItem, long> _refusalLogged = new();

    public InstallerLockService(IUiDispatcher host, ILoggerFactory? logs = null, string? folder = null, Func<long>? clockMs = null)
    {
        _host = host;
        _log = logs?.CreateLogger("InstallerLock");
        Folder = folder ?? AppDataRoot.Documents;
        _clock = clockMs ?? (() => Environment.TickCount64);
    }

    /// <summary>The folder <see cref="FileName"/> is in (the data folder).</summary>
    public string Folder { get; }

    public string FilePath => Path.Combine(Folder, FileName);

    /// <summary>The lock as it is (any thread).</summary>
    public InstallerLockState State => _state;

    /// <summary>Read the file on the host loop (the backend's start).</summary>
    public void Start() => _host.Post(Read);

    /// <summary>What the screens are told now (any thread).</summary>
    public InstallerLockView ViewAt(long? nowMs = null)
    {
        var s = _state;
        long now = nowMs ?? _clock();
        bool locked = s.LockedAt(now);
        bool waiting = now < s.WaitUntilMs;
        return new InstallerLockView(s.PinSet, locked, waiting, s.Items,
            s.PinSet && !locked ? (float)((s.OpenUntilMs - now) / 1000.0) : float.NaN,
            waiting ? (float)((s.WaitUntilMs - now) / 1000.0) : 0f);
    }

    /// <summary>
    /// Why the host does not take this command now (the toast's words), or null to take it. A command of a part chosen
    /// while it is open renews the open time, a door or not.
    /// </summary>
    public string? Refusal(string cmd, string arg)
    {
        var s = _state;
        if (!s.PinSet) return null;
        var (item, door) = Models.InstallerLock.Owner(cmd, arg);
        if (item == InstallerLockItem.None || (s.Items & item) == 0) return null;
        OwnerThread.Assert(_host, "Installer lock");
        long now = _clock();
        if (!s.LockedAt(now))
        {
            _state = s with { OpenUntilMs = now + OpenMs };
            return null;
        }
        NoteLockedAgain();
        if (!door) return null;
        var name = Models.InstallerLock.Find(item)?.Name ?? item.ToString();
        if (!_refusalLogged.TryGetValue(item, out var last) || now - last >= RefusalLogEveryMs)
        {
            _refusalLogged[item] = now;
            _log?.LogInformation("[Installer lock] Refused {Command}: {Part} is locked", cmd, name);
        }
        return $"Locked by the installer: {name}. Unlock it in File › Installer Lock.";
    }

    /// <summary>
    /// One of the lock's own commands (<c>lock.setPin</c>, <c>lock.unlock</c>, <c>lock.lock</c>, <c>lock.removePin</c>,
    /// <c>lock.items</c>): the words to tell the screen in control, or null for a command that is not the lock's.
    /// </summary>
    public string? Command(string cmd, string arg)
    {
        if (!cmd.StartsWith("lock.", StringComparison.Ordinal)) return null;
        OwnerThread.Assert(_host, "Installer lock");
        long now = _clock();
        var s = _state;
        bool open = !s.PinSet || !s.LockedAt(now);
        if (s.PinSet && !open) NoteLockedAgain();
        switch (cmd)
        {
            case "lock.setPin":
                if (!open) return "Unlock with the PIN first.";
                if (!Models.InstallerLock.IsGoodPin(arg))
                    return $"The PIN must be {Models.InstallerLock.MinPinLength} to {Models.InstallerLock.MaxPinLength} digits.";
                bool change = s.PinSet;
                var kept = (_salt, _hash, _iterations);
                _salt = RandomNumberGenerator.GetBytes(16);
                _iterations = Iterations;
                _hash = Hash(arg, _salt, _iterations);
                _state = s with { PinSet = true, OpenUntilMs = now + OpenMs, WaitUntilMs = 0 };
                if (!Save())
                {
                    (_salt, _hash, _iterations) = kept;
                    _state = s;
                    return change ? "The new PIN could not be saved: the PIN is as it was." : "The PIN could not be saved: nothing is locked.";
                }
                _wrong = 0;
                _openNoted = true;
                _log?.LogInformation("[Installer lock] PIN {What}; locks {Parts}", change ? "changed" : "set", Describe(s.Items));
                return change ? "PIN changed." : $"PIN set. It locks after {OpenMinutes} minutes, at the next start or with Lock Now.";
            case "lock.unlock":
                if (!s.PinSet) return "No PIN is set: nothing is locked.";
                if (open) return null;
                if (now < s.WaitUntilMs)
                    return $"Wait {Math.Ceiling((s.WaitUntilMs - now) / 1000.0):0} s before trying again.";
                if (_salt is null || _hash is null || !CryptographicOperations.FixedTimeEquals(Hash(arg ?? "", _salt, _iterations), _hash))
                {
                    _wrong++;
                    _log?.LogInformation("[Installer lock] Wrong PIN ({Count} in a row)", _wrong);
                    if (_wrong < MaxWrong) return "Wrong PIN.";
                    _state = s with { WaitUntilMs = now + WaitSeconds * 1000L };
                    return $"Wrong PIN. Wait {WaitSeconds} s before trying again.";
                }
                _wrong = 0;
                _openNoted = true;
                _state = s with { OpenUntilMs = now + OpenMs, WaitUntilMs = 0 };
                _log?.LogInformation("[Installer lock] Unlocked");
                return $"Unlocked for {OpenMinutes} minutes.";
            case "lock.lock":
                if (!s.PinSet) return "Set a PIN first.";
                if (!open) return null;
                _state = s with { OpenUntilMs = 0 };
                _openNoted = false;
                _log?.LogInformation("[Installer lock] Locked");
                return "Locked.";
            case "lock.removePin":
                if (!s.PinSet) return null;
                if (!open) return "Unlock with the PIN first.";
                var before = (_salt, _hash);
                _salt = null;
                _hash = null;
                _state = s with { PinSet = false, OpenUntilMs = 0, WaitUntilMs = 0 };
                if (!Save())
                {
                    (_salt, _hash) = before;
                    _state = s;
                    return "The PIN could not be removed: the file was not written.";
                }
                _log?.LogInformation("[Installer lock] PIN removed: nothing is locked");
                return "PIN removed: nothing is locked.";
            case "lock.items":
                if (!open) return "Unlock with the PIN first.";
                var parts = arg.Split('|');
                var info = parts.Length == 2 ? Models.InstallerLock.Find(parts[0]) : null;
                if (info is null || parts[1] is not ("0" or "1")) return null;
                var items = parts[1] == "1" ? s.Items | info.Item : s.Items & ~info.Item;
                if (items == s.Items) return null;
                _state = s with { Items = items, OpenUntilMs = s.PinSet ? now + OpenMs : 0 };
                if (!Save())
                {
                    _state = s;
                    return "The choice could not be saved.";
                }
                _log?.LogInformation("[Installer lock] {Part}: {State}", info.Name, parts[1] == "1" ? "locked with the PIN" : "not locked");
                return null;
        }
        return null;
    }

    /// <summary>Read <see cref="FileName"/>: no file is no PIN and the parts by definition; a file that does not read
    /// is no PIN, said in the log (the lock is not a security boundary, and a fault must not lock an installer out).</summary>
    public void Read()
    {
        OwnerThread.Assert(_host, "Installer lock");
        _salt = _hash = null;
        _keysNotKnown.Clear();
        _wrong = 0;
        var items = Models.InstallerLock.ByDefinition;
        try
        {
            if (File.Exists(FilePath))
            {
                var root = JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) as JsonObject
                           ?? throw new FormatException("not a JSON object");
                if ((string?)root["format"] != Format) throw new FormatException("not an installer lock file");
                if ((int?)root["version"] is not 1) throw new FormatException("a version this build does not read");
                var keys = (root["locks"] as JsonArray ?? new JsonArray()).Select(k => (string?)k ?? "").ToList();
                items = Models.InstallerLock.FromKeys(keys);
                _keysNotKnown.AddRange(keys.Where(k => Models.InstallerLock.Find(k) is null && k.Length > 0));
                if (root["pin"] is JsonObject pin)
                {
                    var salt = Convert.FromBase64String((string?)pin["salt"] ?? throw new FormatException("no salt"));
                    var hash = Convert.FromBase64String((string?)pin["hash"] ?? throw new FormatException("no hash"));
                    int iterations = (int?)pin["iterations"] ?? 0;
                    if (salt.Length < 8 || hash.Length != 32 || iterations < 1000 || iterations > 10_000_000)
                        throw new FormatException("a PIN that does not read");
                    (_salt, _hash, _iterations) = (salt, hash, iterations);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
                                       or InvalidOperationException)
        {
            _salt = _hash = null;
            items = Models.InstallerLock.ByDefinition;
            _log?.LogWarning("[Installer lock] {File} was not read ({Why}): nothing is locked", FileName, ex.Message);
        }
        _state = new InstallerLockState(_hash is not null, items, 0, 0);
        _openNoted = false;
        if (_hash is not null) _log?.LogInformation("[Installer lock] Locked at start: {Parts}", Describe(items));
    }

    /// <summary>The lock in a bug report's <c>system_info.txt</c> ("Installer lock: ..."): never the PIN. Reads the
    /// published state only, so any thread may ask.</summary>
    public string Describe()
    {
        var v = ViewAt();
        if (!v.PinSet) return "no PIN";
        return $"{(v.Locked ? "locked" : "open")}, locks {Describe(v.Items)}";
    }

    private static string Describe(InstallerLockItem items) =>
        items == InstallerLockItem.None ? "nothing" : string.Join(", ", Models.InstallerLock.ToKeys(items));

    private void NoteLockedAgain()
    {
        if (!_openNoted) return;
        _openNoted = false;
        _log?.LogInformation("[Installer lock] Locked again: {Minutes} minutes with no locked part used", OpenMinutes);
    }

    private static byte[] Hash(string pin, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>Write the file aside and put it in place; false (said in the log) when the disk refuses it.</summary>
    private bool Save()
    {
        var s = _state;
        var root = new JsonObject
        {
            ["format"] = Format,
            ["version"] = 1,
            ["locks"] = new JsonArray(Models.InstallerLock.ToKeys(s.Items).Concat(_keysNotKnown)
                .Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
        };
        if (_salt is not null && _hash is not null)
            root["pin"] = new JsonObject
            {
                ["salt"] = Convert.ToBase64String(_salt),
                ["hash"] = Convert.ToBase64String(_hash),
                ["iterations"] = _iterations,
            };
        var aside = FilePath + ".new";
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(aside, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(aside, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[Installer lock] {File} could not be written: {Error}", FileName, ex.Message);
            return false;
        }
    }
}
