// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AgOpenWeb.Models.HandTests;

namespace AgOpenWeb.Services.HandTests;

/// <summary>What one look at the shared folder found and did, handed back to the host loop.</summary>
/// <param name="FolderThere">The folder was there (a cloud drive not running leaves its folder missing).</param>
/// <param name="PackText">The newest pack file's text, or null for none read.</param>
/// <param name="PackFile">That file's name, or "".</param>
/// <param name="PackError">Why no pack was read from a file that is there, or null.</param>
/// <param name="ResultsFile">The name this computer's results are written under.</param>
/// <param name="ResultsLines">How many results that file holds after this look.</param>
/// <param name="ResultsWritten">The file was written by this look (it was not the same already).</param>
/// <param name="ResultsError">Why the results could not be written, or null.</param>
public sealed record HandTestFolderLook(bool FolderThere, string? PackText, string PackFile, string? PackError,
    string ResultsFile, int ResultsLines, bool ResultsWritten, string? ResultsError);

/// <summary>
/// The shared folder of the guided hand tests (fork only, Docs/HAND_TESTS.md): a folder another program keeps in step
/// with a cloud drive (Google Drive for desktop on the tablet), where the tester's pack is put and the results are
/// written back, so neither goes by hand from one computer to the other. The pack is the newest <c>.json</c> file of
/// the folder with <c>hand-tests</c> in its name; this computer's results are a copy of its <c>results.jsonl</c> named
/// <c>hand-test-results-&lt;computer&gt;.jsonl</c>, written aside and moved into place, never appended to there (the
/// cloud drive uploads a whole file). Nothing else in the folder is read or written.
///
/// Only the file work, with no state: <see cref="HandTestService"/> runs it on a worker (a cloud drive's folder can
/// hold a read up while it downloads, and the host loop must not wait for it) and applies what it found on the host
/// loop. One look at a time in the process (<see cref="Gate"/>): an Android or iOS backend started again while the last
/// one's look still writes would write the same file.
/// </summary>
public static class HandTestSharedFolder
{
    /// <summary>The name the folder is looked for by (any case): the tester's folder on his Drive.</summary>
    public const string FolderName = "Agopenweb";

    /// <summary>A pack file's name holds this (any case) and ends with <c>.json</c>.</summary>
    public const string PackNamePart = "hand-tests";

    /// <summary>The results' file name before the computer's name.</summary>
    public const string ResultsPrefix = "hand-test-results-";

    private static readonly object Gate = new();

    /// <summary>This computer's results file name in the folder: <c>hand-test-results-&lt;computer&gt;.jsonl</c>, the
    /// computer's name kept to letters, digits, '-' and '_' (so it is a file name everywhere).</summary>
    public static string ResultsFileFor(string computer)
    {
        var sb = new StringBuilder();
        foreach (char c in computer ?? "") sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        var name = sb.ToString().Trim('_');
        if (name.Length == 0) name = "computer";
        if (name.Length > 60) name = name[..60];
        return ResultsPrefix + name + ".jsonl";
    }

    /// <summary>
    /// Read the newest pack in <paramref name="folder"/> and write this computer's results there (a copy of
    /// <paramref name="localResults"/>, when that file is there and the copy is not the same already). Never throws: a
    /// file the disk refuses is said in the look.
    /// </summary>
    public static HandTestFolderLook Look(string folder, string localResults, string computer)
    {
        lock (Gate)
        {
            string resultsName = ResultsFileFor(computer);
            if (!Directory.Exists(folder)) return new HandTestFolderLook(false, null, "", null, resultsName, 0, false, null);
            var (packText, packFile, packError) = ReadNewestPack(folder);
            var (lines, written, resultsError) = WriteResults(folder, localResults, resultsName);
            return new HandTestFolderLook(true, packText, packFile, packError, resultsName, lines, written, resultsError);
        }
    }

    // The newest .json file whose name holds "hand-tests", by when it was last written (the cloud drive keeps the time it
    // was changed). Over the pack's limit it is not read.
    private static (string? Text, string File, string? Error) ReadNewestPack(string folder)
    {
        FileInfo? newest = null;
        try
        {
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (!f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || f.Name.IndexOf(PackNamePart, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (newest is null || f.LastWriteTimeUtc > newest.LastWriteTimeUtc) newest = f;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (null, "", "the folder could not be listed: " + ex.Message);
        }
        if (newest is null) return (null, "", null);
        try
        {
            if (newest.Length > HandTestPack.MaxBytes)
                return (null, newest.Name, string.Create(CultureInfo.InvariantCulture, $"{newest.Name} is over {HandTestPack.MaxBytes / 1024} kB"));
            return (File.ReadAllText(newest.FullName, Encoding.UTF8), newest.Name, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (null, newest.Name, newest.Name + " could not be read: " + ex.Message);
        }
    }

    // A copy of the local results, written aside and moved over the one there, only when it is not the same already
    // (each write is an upload). How many results it holds is counted by its lines.
    private static (int Lines, bool Written, string? Error) WriteResults(string folder, string localResults, string name)
    {
        var dest = Path.Combine(folder, name);
        string? tmp = null;
        try
        {
            if (!File.Exists(localResults)) return (0, false, null);
            byte[] mine = File.ReadAllBytes(localResults);
            int lines = mine.Count(b => b == (byte)'\n');
            if (File.Exists(dest) && File.ReadAllBytes(dest).AsSpan().SequenceEqual(mine)) return (lines, false, null);
            tmp = dest + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(tmp, mine);
            File.Move(tmp, dest, overwrite: true);
            tmp = null;
            return (lines, true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (0, false, ex.Message);
        }
        finally
        {
            if (tmp is not null) try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The folders named <see cref="FolderName"/> (any case) in the cloud drives' roots <paramref name="roots"/>: in a
    /// root itself, one level down (My Drive, O meu disco, a shortcut's target in <c>.shortcut-targets-by-id</c>) and two
    /// levels down (a shared drive). Never inside <paramref name="notUnder"/> (the app's own data folder, whose name is
    /// the same but for its case). Never throws: a root that can't be read is passed over.
    /// </summary>
    public static IReadOnlyList<string> Find(IEnumerable<string> roots, string? notUnder)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? mine = notUnder is null ? null : Full(notUnder);
        void Add(string dir)
        {
            var full = Full(dir);
            if (full is null || !seen.Add(full)) return;
            if (mine is not null && (full.Equals(mine, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(mine + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || mine.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return;
            found.Add(full);
        }
        foreach (var root in roots)
        {
            if (Child(root, FolderName) is { } a) Add(a);
            foreach (var top in Children(root))
            {
                if (Child(top, FolderName) is { } b) Add(b);
                foreach (var below in Children(top))
                    if (Child(below, FolderName) is { } c) Add(c);
            }
        }
        return found;
    }

    /// <summary>The roots of this computer's cloud drives where Google Drive for desktop keeps its files: a drive
    /// letter it mounts (Windows), the folder it mirrors or streams to in the user's home (Windows, macOS, Linux).</summary>
    public static IEnumerable<string> DriveRoots()
    {
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { drives = Array.Empty<DriveInfo>(); }
            foreach (var d in drives)
            {
                try
                {
                    if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.Ram) continue;
                    var root = d.RootDirectory.FullName;
                    if ((d.VolumeLabel ?? "").Contains("Google", StringComparison.OrdinalIgnoreCase)
                        || DriveMarkers.Any(m => Directory.Exists(Path.Combine(root, m)))) roots.Add(root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0)
        {
            foreach (var name in new[] { "Google Drive", "My Drive", "O meu disco", "Meu Drive", "GoogleDrive" })
            {
                var p = Path.Combine(home, name);
                if (Directory.Exists(p)) roots.Add(p);
            }
            var cloud = Path.Combine(home, "Library", "CloudStorage");   // macOS: GoogleDrive-<account>
            foreach (var d in Children(cloud))
                if (Path.GetFileName(d).StartsWith("GoogleDrive", StringComparison.OrdinalIgnoreCase)) roots.Add(d);
        }
        return roots;
    }

    // What the root of a drive Google Drive for desktop mounts holds (its "My Drive" in the languages a tester may use,
    // the shortcuts' targets, the shared drives).
    private static readonly string[] DriveMarkers =
    {
        "My Drive", "O meu disco", "Meu Drive", "Mi unidad", "Mon Drive", "Il mio Drive", "Meine Ablage",
        ".shortcut-targets-by-id", "Shared drives", "Drives partilhados", "Drives compartilhados",
    };

    private static string? Full(string dir)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException) { return null; }
    }

    private static IEnumerable<string> Children(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : Array.Empty<string>(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return Array.Empty<string>(); }
    }

    private static string? Child(string dir, string name) =>
        Children(dir).FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
}
