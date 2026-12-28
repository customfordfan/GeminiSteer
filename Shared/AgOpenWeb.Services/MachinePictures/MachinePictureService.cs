// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AgOpenWeb.Models.MachinePictures;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.MachinePictures;

/// <summary>A machine picture imported: its id (the name of its folder), what its <c>machine.json</c> says, the
/// picture's size in pixels and the bytes it takes on the disk.</summary>
public sealed record MachinePicturePack(string Id, MachinePictureInfo Info, int Width, int Height, long Bytes);

/// <summary>What an import did: the pack (imported now, or <see cref="AlreadyThere"/>), or null with why not; the
/// message is for the operator who imported it.</summary>
public sealed record MachinePictureImport(MachinePicturePack? Pack, string Message, bool AlreadyThere = false)
{
    public bool Ok => Pack is not null;
}

/// <summary>
/// Machine pictures users draw themselves (fork only, Docs/MACHINE_PICTURES.md): a .zip per machine with
/// <c>picture.png</c> (a top view, front up) and <c>machine.json</c> (<see cref="MachinePictureInfo"/>), imported from a
/// screen, kept in <c>&lt;data folder&gt;/MachinePictures/&lt;id&gt;/</c> and drawn on the map in place of the app's own
/// picture when a vehicle or tool profile names it (<c>VehicleConfig.ImportedPicture</c>,
/// <c>ToolConfig.ImportedPicture</c>). Drawing only: nothing here reaches guidance, sections, coverage or turns.
/// <para>
/// What it lets in: only the zip's two names, each once, at its top (any other file, folder or path is refused with
/// the reason); their sizes counted as they are unpacked, never taken from the zip (<see cref="MaxZipBytes"/>,
/// <see cref="MaxPictureBytes"/>, <see cref="MachinePictureInfo.MaxJsonBytes"/>); the picture's size read from its
/// header before it is decoded (<see cref="MaxSide"/>) and its pixels written again as a new PNG
/// (<see cref="IPictureRecoder"/>); only the format's fields, checked, written again by the app
/// (<see cref="MachinePictureInfo.ToJson"/>). The folder is named by the app (the first 16 hex digits of the SHA-256 of
/// the two files as kept), never by the user. At most <see cref="MaxPacks"/> packs and <see cref="MaxTotalBytes"/>.
/// </para>
/// <para>
/// Threads: <see cref="Start"/> runs on the backend's start; <see cref="Import"/>, <see cref="Delete"/> and the reads
/// are called from the web server's request threads and the host loop. A change (an import written, a delete) is made
/// under one lock, one at a time; the list is an array replaced whole after each change, with <see cref="Version"/>
/// moved on, so the broadcaster's thread and the request threads read <see cref="Packs"/> without the lock. Reading the
/// zip and writing the picture again happen before the lock (work on the bytes only), the files are written under it.
/// A file read for a screen (<see cref="ReadPicture"/>, <see cref="BuildZip"/>) that a delete takes away meanwhile is
/// not found.
/// </para>
/// </summary>
public sealed class MachinePictureService
{
    public const string FolderName = "MachinePictures";
    public const string PictureFile = "picture.png";
    public const string InfoFile = "machine.json";

    /// <summary>The most a pack's .zip may be.</summary>
    public const int MaxZipBytes = 5 * 1024 * 1024;

    /// <summary>The most the picture may be unpacked, and as the app writes it again.</summary>
    public const int MaxPictureBytes = 4 * 1024 * 1024;
    public const int MaxKeptPictureBytes = 8 * 1024 * 1024;

    /// <summary>The most pixels the picture may have each way.</summary>
    public const int MaxSide = 2048;

    /// <summary>The most packs kept, and the most bytes they may take together.</summary>
    public const int MaxPacks = 50;
    public const long MaxTotalBytes = 100L * 1024 * 1024;

    private const string ImportingPrefix = ".importing-";

    private readonly IPictureRecoder _recoder;
    private readonly ILogger? _log;
    private readonly object _gate = new();
    private volatile MachinePicturePack[] _packs = Array.Empty<MachinePicturePack>();
    private long _version;

    public MachinePictureService(IPictureRecoder recoder, ILoggerFactory? logs = null, string? folder = null)
    {
        _recoder = recoder;
        _log = logs?.CreateLogger("MachinePictures");
        Folder = folder ?? Path.Combine(AppDataRoot.Documents, FolderName);
    }

    /// <summary>The folder the packs are kept in, one folder each.</summary>
    public string Folder { get; }

    /// <summary>The packs kept, by name (any thread; an array replaced whole at each change).</summary>
    public IReadOnlyList<MachinePicturePack> Packs => _packs;

    /// <summary>Moves on at every change of <see cref="Packs"/> (any thread).</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Whether the text is a pack's id as the app makes it: 16 lower-case hex digits.</summary>
    public static bool IsId(string? id) => MachinePictureInfo.IsPackId(id);

    /// <summary>The pack of that id, or null.</summary>
    public MachinePicturePack? Find(string? id) => IsId(id) ? _packs.FirstOrDefault(p => p.Id == id) : null;

    /// <summary>Read the packs kept in the folder (the backend's start). A folder that does not read is left as it is and
    /// said in the log; a folder an import left half made is removed.</summary>
    public void Start()
    {
        var found = new List<MachinePicturePack>();
        try
        {
            if (Directory.Exists(Folder))
            {
                foreach (var dir in Directory.GetDirectories(Folder))
                {
                    string name = Path.GetFileName(dir);
                    if (name.StartsWith(ImportingPrefix, StringComparison.Ordinal))
                    {
                        TryDelete(dir);
                        continue;
                    }
                    if (!IsId(name)) continue;
                    var pack = Load(dir, name, out string? why);
                    if (pack is null) _log?.LogWarning("[MachinePictures] {Folder} was not read: {Why}", name, why);
                    else found.Add(pack);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[MachinePictures] The folder {Folder} could not be read: {Error}", Folder, ex.Message);
        }
        lock (_gate) Publish(found.Take(MaxPacks));
        if (found.Count > 0) _log?.LogInformation("[MachinePictures] {Count} pictures: {Report}", found.Count, Report());
    }

    private static MachinePicturePack? Load(string dir, string id, out string? why)
    {
        why = null;
        try
        {
            var jsonPath = Path.Combine(dir, InfoFile);
            var pngPath = Path.Combine(dir, PictureFile);
            if (!File.Exists(jsonPath) || !File.Exists(pngPath)) { why = "it has no " + (File.Exists(jsonPath) ? PictureFile : InfoFile); return null; }
            var jsonInfo = new FileInfo(jsonPath);
            if (jsonInfo.Length > MachinePictureInfo.MaxJsonBytes) { why = InfoFile + " is too large"; return null; }
            long pngBytes = new FileInfo(pngPath).Length;
            if (pngBytes > MaxKeptPictureBytes) { why = PictureFile + " is too large"; return null; }
            var head = new byte[24];
            using (var f = File.OpenRead(pngPath))
            {
                if (f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) { why = PictureFile + " is not a PNG"; return null; }
            }
            if (!PngHeader.TryReadSize(head, out int w, out int h) || w > MaxSide || h > MaxSide) { why = PictureFile + " is not a PNG the app keeps"; return null; }
            var info = MachinePictureInfo.Parse(File.ReadAllBytes(jsonPath), w, h, out why);
            return info is null ? null : new MachinePicturePack(id, info, w, h, pngBytes + jsonInfo.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Import a pack from its .zip: checked (the class comment says what is let in), its picture written again, kept in
    /// a folder of its own and listed. The same pack again is <see cref="MachinePictureImport.AlreadyThere"/>.
    /// </summary>
    public MachinePictureImport Import(byte[] zip)
    {
        var (png, json, refusal) = ReadZip(zip);
        if (refusal is not null) return Refused(refusal);

        if (!PngHeader.HasSignature(png)) return Refused("picture.png is not a PNG picture.");
        if (!PngHeader.TryReadSize(png, out int w, out int h)) return Refused("picture.png is not a PNG the app reads.");
        if (w > MaxSide || h > MaxSide)
            return Refused($"picture.png is {w} by {h} pixels; it may have at most {MaxSide} each way.");

        var info = MachinePictureInfo.Parse(json, w, h, out refusal);
        if (info is null) return Refused(refusal!);

        var kept = _recoder.RecodePng(png!, MaxSide, out int rw, out int rh, out refusal);
        if (kept is null) return Refused(refusal ?? "picture.png could not be read.");
        if (rw != w || rh != h) return Refused("picture.png is not a PNG the app reads.");
        if (kept.Length > MaxKeptPictureBytes)
            return Refused($"picture.png takes more than {MaxKeptPictureBytes / (1024 * 1024)} MB as the app keeps it: draw it with fewer pixels.");
        var keptJson = info.ToJson();
        string id = IdOf(keptJson, kept);

        lock (_gate)
        {
            var there = _packs.FirstOrDefault(p => p.Id == id);
            if (there is not null) return new MachinePictureImport(there, $"\"{info.Name}\" is already imported.", AlreadyThere: true);
            if (_packs.Length >= MaxPacks) return Refused($"There are already {MaxPacks} machine pictures: delete one first.");
            long bytes = kept.Length + keptJson.Length;
            if (_packs.Sum(p => p.Bytes) + bytes > MaxTotalBytes)
                return Refused($"The machine pictures would take more than {MaxTotalBytes / (1024 * 1024)} MB: delete one first.");

            string target = Path.Combine(Folder, id);
            string temp = Path.Combine(Folder, ImportingPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                File.WriteAllBytes(Path.Combine(temp, PictureFile), kept);
                File.WriteAllBytes(Path.Combine(temp, InfoFile), keptJson);
                // A folder of this id the start could not read (the same two files, by its name) is the app's own: it
                // goes, and this one takes its place.
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                Directory.Move(temp, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(temp);
                _log?.LogWarning("[MachinePictures] \"{Name}\" could not be saved in {Folder}: {Error}", info.Name, Folder, ex.Message);
                return Refused(ex is UnauthorizedAccessException
                    ? "The picture could not be saved: the app may not write in its data folder."
                    : "The picture could not be saved: the disk refused it (full?).");
            }

            var pack = new MachinePicturePack(id, info, w, h, bytes);
            Publish(_packs.Append(pack));
            _log?.LogInformation("[MachinePictures] Imported \"{Name}\" by {Author} ({Kind}, {Width}x{Height} px, {Ppm} px/m, {Kb} KB) as {Id}",
                info.Name, info.Author, MachinePictureInfo.KindWord(info.Kind), w, h,
                info.PixelsPerMetre.ToString("0.##", CultureInfo.InvariantCulture), bytes / 1024, id);
            return new MachinePictureImport(pack, $"\"{info.Name}\" imported.");
        }
    }

    private MachinePictureImport Refused(string why)
    {
        _log?.LogInformation("[MachinePictures] A pack was refused: {Why}", why);
        return new MachinePictureImport(null, why);
    }

    /// <summary>Remove a pack and its folder. False, with why, when there is no such pack or the disk refuses.</summary>
    public bool Delete(string? id, out string message)
    {
        lock (_gate)
        {
            var pack = Find(id);
            if (pack is null) { message = "That machine picture is not there."; return false; }
            try
            {
                string dir = Path.Combine(Folder, pack.Id);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.LogWarning("[MachinePictures] \"{Name}\" ({Id}) could not be deleted: {Error}", pack.Info.Name, pack.Id, ex.Message);
                message = $"\"{pack.Info.Name}\" could not be deleted: the disk refused it.";
                return false;
            }
            Publish(_packs.Where(p => p.Id != pack.Id));
            _log?.LogInformation("[MachinePictures] Deleted \"{Name}\" by {Author} ({Id})", pack.Info.Name, pack.Info.Author, pack.Id);
            message = $"\"{pack.Info.Name}\" deleted.";
            return true;
        }
    }

    /// <summary>The kept picture of a pack, or null.</summary>
    public byte[]? ReadPicture(string? id)
    {
        var pack = Find(id);
        if (pack is null) return null;
        try { return File.ReadAllBytes(Path.Combine(Folder, pack.Id, PictureFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A pack as a .zip again (its two files as kept), to save or give to someone; null when not there.</summary>
    public byte[]? BuildZip(string? id)
    {
        var pack = Find(id);
        if (pack is null) return null;
        try
        {
            byte[] png = File.ReadAllBytes(Path.Combine(Folder, pack.Id, PictureFile));
            byte[] json = File.ReadAllBytes(Path.Combine(Folder, pack.Id, InfoFile));
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(zip, InfoFile, json, CompressionLevel.Optimal);
                Add(zip, PictureFile, png, CompressionLevel.NoCompression);
            }
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void Add(ZipArchive zip, string name, byte[] bytes, CompressionLevel level)
    {
        var e = zip.CreateEntry(name, level);
        using var s = e.Open();
        s.Write(bytes);
    }

    /// <summary>A file name for the pack's .zip, from its name: letters, digits, '-' and '_' kept, the rest '-'.</summary>
    public static string ZipFileName(MachinePicturePack pack)
    {
        var sb = new StringBuilder();
        foreach (char c in pack.Info.Name)
            sb.Append(c < 128 && (char.IsLetterOrDigit(c) || c is '-' or '_') ? c : '-');
        string name = sb.ToString().Trim('-');
        return (name.Length == 0 ? "machine-picture" : name) + ".zip";
    }

    /// <summary>The packs for a bug report's <c>system_info.txt</c>: name, author, kind and size of each (no pictures).</summary>
    public string Report()
    {
        var packs = _packs;
        if (packs.Length == 0) return "none";
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{packs.Length}, {packs.Sum(p => p.Bytes) / 1024} KB");
        foreach (var p in packs)
            sb.Append(CultureInfo.InvariantCulture,
                $"; \"{p.Info.Name}\" by {p.Info.Author} ({MachinePictureInfo.KindWord(p.Info.Kind)}, {p.Width}x{p.Height} px, {p.Info.PixelsPerMetre:0.##} px/m, {p.Bytes / 1024} KB, {p.Id})");
        return sb.ToString();
    }

    private void Publish(IEnumerable<MachinePicturePack> packs)
    {
        _packs = packs.OrderBy(p => p.Info.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
        Interlocked.Increment(ref _version);
    }

    private static string IdOf(byte[] json, byte[] png)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(json);
        sha.AppendData(new byte[] { 0 });
        sha.AppendData(png);
        return Convert.ToHexString(sha.GetHashAndReset(), 0, 8).ToLowerInvariant();
    }

    private void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning("[MachinePictures] {Folder} could not be removed: {Error}", dir, ex.Message);
        }
    }

    /// <summary>
    /// The two files of a pack's .zip, read by their names alone, or why not. Only <c>picture.png</c> and
    /// <c>machine.json</c>, each once and at the top, and nothing else; each counted as it is unpacked and given up past
    /// its limit, whatever the zip says its size is.
    /// </summary>
    public static (byte[]? Png, byte[]? Json, string? Refusal) ReadZip(byte[]? zip)
    {
        if (zip is null || zip.Length == 0) return (null, null, "The file is empty.");
        if (zip.Length > MaxZipBytes) return (null, null, $"The file is larger than {MaxZipBytes / (1024 * 1024)} MB.");
        if (zip.Length < 4 || zip[0] != 'P' || zip[1] != 'K' || zip[2] != 3 || zip[3] != 4)
            return (null, null, "The file is not a .zip. A machine picture is a .zip with picture.png and machine.json in it.");
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
            ZipArchiveEntry? pngEntry = null, jsonEntry = null;
            foreach (var e in archive.Entries)
            {
                string name = e.FullName;
                if (name == PictureFile || name == InfoFile)
                {
                    ref var slot = ref name == PictureFile ? ref pngEntry : ref jsonEntry;
                    if (slot is not null) return (null, null, $"The zip has {name} twice.");
                    slot = e;
                    continue;
                }
                string shown = Shown(name);
                if (name.StartsWith("__MACOSX/", StringComparison.Ordinal))
                    return (null, null, "The zip has __MACOSX in it (a Mac adds it): make the zip again with only picture.png and machine.json.");
                if (name.EndsWith("/" + PictureFile, StringComparison.Ordinal) || name.EndsWith("/" + InfoFile, StringComparison.Ordinal)
                    || name.EndsWith('/') || name.Contains('/') || name.Contains('\\'))
                    return (null, null, $"The zip has a folder or a path in it ({shown}): put picture.png and machine.json at the top of the zip, not in a folder.");
                return (null, null, $"The zip has a file the app does not read: {shown}. A machine picture has only picture.png and machine.json.");
            }
            if (pngEntry is null) return (null, null, "The zip has no picture.png.");
            if (jsonEntry is null) return (null, null, "The zip has no machine.json.");
            var json = Unpack(jsonEntry, MachinePictureInfo.MaxJsonBytes);
            if (json is null) return (null, null, $"machine.json is larger than {MachinePictureInfo.MaxJsonBytes / 1024} KB.");
            var png = Unpack(pngEntry, MaxPictureBytes);
            if (png is null) return (null, null, $"picture.png is larger than {MaxPictureBytes / (1024 * 1024)} MB.");
            return (png, json, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            return (null, null, "The zip can't be read: damaged, locked with a password, or packed in a way the app does not read.");
        }
    }

    private static byte[]? Unpack(ZipArchiveEntry entry, int max)
    {
        using var s = entry.Open();
        using var buf = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int n;
        while ((n = s.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buf.Length + n > max) return null;
            buf.Write(chunk, 0, n);
        }
        return buf.ToArray();
    }

    private static string Shown(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (sb.Length >= 60) { sb.Append('…'); break; }
            sb.Append(char.IsControl(c) ? '?' : c);
        }
        return sb.ToString();
    }
}
