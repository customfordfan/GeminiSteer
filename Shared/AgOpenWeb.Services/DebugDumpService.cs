// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Logging;

namespace AgOpenWeb.Services;

/// <summary>
/// Creates a debug dump zip containing logs, settings, field data, and runtime state.
/// For bug reporting and diagnostics.
/// </summary>
public class DebugDumpService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    /// <summary>
    /// The live parts of a dump, read at one moment: settings, configuration, runtime state,
    /// logs and the GPS recorder, as text. <see cref="Capture"/> reads them on the host loop,
    /// where that state lives; <see cref="WriteDump"/> does the slow part (field files, coverage
    /// tiles, compression) on any thread, so making a report doesn't stall the loop, the
    /// simulator or guidance (a dump held a slow tablet's loop for 1-4 s and set off GPS lost).
    /// </summary>
    public sealed class DumpSnapshot
    {
        internal List<(string Name, string Text)> Entries { get; } = new();
        internal string? FieldDirectory { get; init; }
        internal string? ProfileName { get; init; }
    }

    /// <summary>Read the dump's live parts (see <see cref="DumpSnapshot"/>). Quick; call it on the host loop.</summary>
    public static DumpSnapshot Capture(
        ISettingsService settingsService,
        RuntimeStateCapture runtime,
        ConfigurationStore configStore,
        string? ntripRtcmReport = null,
        string? ntripSessionReport = null,
        string? ntripSummary = null,
        string? browsersSummary = null,
        IReadOnlyList<AgOpenWeb.Models.State.SecondLink>? secondLinks = null,
        string? dataQualityReport = null,
        string? handTestsReport = null,
        string? calibrationsReport = null,
        string? implementGpsCsv = null,
        ISteerMachineLoopService? controlLoop = null,
        string? machinePicturesReport = null,
        string? installerLockReport = null,
        string? restorePointsReport = null)
    {
        string? profileName = null;
        try { profileName = configStore.ActiveVehicleProfileName; } catch { }
        var snap = new DumpSnapshot { FieldDirectory = runtime.FieldDirectory, ProfileName = profileName };
        var entries = snap.Entries;

        // 1. System info
        double? quality = null;
        try { quality = configStore.Display.DisplayResolutionMultiplier; } catch { }
        // The fork's extras switched off on this computer (fork only): a report says which way the app ran.
        string? forkExtras = null;
        try
        {
            forkExtras = ForkExtras.Describe(configStore.ForkExtras.Off)
                + "; bar buttons hidden: " + BarButtons.Describe(configStore.ForkExtras.HiddenButtons)
                + "; quick buttons: " + QuickButtons.Describe(configStore.ForkExtras.QuickButtons);
        }
        catch { }
        entries.Add(("system_info.txt", BuildSystemInfo(ntripSummary, browsersSummary, quality, secondLinks, dataQualityReport, forkExtras, controlLoop,
            machinePicturesReport, installerLockReport, restorePointsReport)));

        // The guided hand tests (fork only): the pack, the test being done and the last results.
        if (handTestsReport is not null)
            entries.Add(("hand_tests.txt", handTestsReport));

        // What the calibrations measured on this vehicle, every value and when (fork only).
        if (calibrationsReport is not null)
            entries.Add(("calibrations.txt", calibrationsReport));

        // 2. App settings
        try
        {
            var settingsJson = RedactSecrets(JsonSerializer.Serialize(settingsService.Settings, JsonOptions));
            entries.Add(("appsettings.json", settingsJson));
        }
        catch (Exception ex)
        {
            entries.Add(("appsettings_error.txt", ex.ToString()));
        }

        // 3. Configuration store snapshot
        try
        {
            entries.Add(("configuration.json", BuildConfigSnapshot(configStore)));
        }
        catch (Exception ex)
        {
            entries.Add(("configuration_error.txt", ex.ToString()));
        }

        // 4. Runtime state snapshot
        try
        {
            entries.Add(("runtime_state.json", runtime.Json));
        }
        catch (Exception ex)
        {
            entries.Add(("state_error.txt", ex.ToString()));
        }

        // 5. Log entries
        try
        {
            entries.Add(("logs.txt", BuildLogDump()));
        }
        catch (Exception ex)
        {
            entries.Add(("logs_error.txt", ex.ToString()));
        }

        // 5a. What the NTRIP caster sent, by RTCM message, and the receiver's differential age.
        if (!string.IsNullOrEmpty(ntripRtcmReport))
            entries.Add(("ntrip_rtcm.txt", ntripRtcmReport));

        // 5a2. What the NTRIP connection did and why it failed (no login in it).
        if (!string.IsNullOrEmpty(ntripSessionReport))
            entries.Add(("ntrip_session.txt", ntripSessionReport));

        // 5b. GPS data recorder (last 5 minutes of position/guidance/YouTurn/heading inputs)
        try
        {
            var gpsCsv = Logging.GpsDataRecorder.Instance.ExportCsv();
            if (gpsCsv.Length > 50) // more than just the header
                entries.Add(("gps_data_log.csv", gpsCsv));
        }
        catch (Exception ex)
        {
            entries.Add(("gps_data_log_error.txt", ex.ToString()));
        }

        // 5b2. The implement's GPS beside the tractor's, the last 5 minutes of its day's file (fork only): where the
        // implement really was, its angle to the tractor and its board's WORK input.
        if (!string.IsNullOrEmpty(implementGpsCsv))
            entries.Add(("implement_gps_log.csv", implementGpsCsv));

        // 5c. Last observed YouTurn path — forensic sidecar so we can
        // replay the exact production omega geometry in a test fixture
        // when diagnosing drive-over. The recorder retains the most recent
        // non-null TurnPath; if the operator captured the dump during or
        // immediately after a U-turn, that path is the offender.
        try
        {
            var lastPath = Logging.GpsDataRecorder.Instance.GetLastTurnPath();
            if (lastPath != null && lastPath.Count > 0)
            {
                var pathDtos = new object[lastPath.Count];
                for (int i = 0; i < lastPath.Count; i++)
                {
                    var p = lastPath[i];
                    pathDtos[i] = new { e = p.Easting, n = p.Northing, h = p.Heading };
                }
                entries.Add(("turn_path.json", JsonSerializer.Serialize(pathDtos, JsonOptions)));
            }
        }
        catch (Exception ex)
        {
            entries.Add(("turn_path_error.txt", ex.ToString()));
        }

        return snap;
    }

    /// <summary>
    /// Create a debug dump zip file containing all diagnostic information.
    /// Returns the path to the created zip file.
    /// </summary>
    public static string CreateDump(
        ISettingsService settingsService,
        RuntimeStateCapture runtime,
        ConfigurationStore configStore,
        string? additionalNotes = null,
        byte[]? screenshotPng = null,
        string? outputDirectory = null,
        string filePrefix = "debug_dump",
        IReadOnlyList<string>? userAttachments = null,
        string? activeJobTaskName = null,
        string? ntripRtcmReport = null,
        string? ntripSessionReport = null,
        string? ntripSummary = null,
        IReadOnlyList<AgOpenWeb.Models.State.SecondLink>? secondLinks = null,
        string? dataQualityReport = null,
        string? implementGpsCsv = null) =>
        WriteDump(Capture(settingsService, runtime, configStore, ntripRtcmReport, ntripSessionReport, ntripSummary,
                secondLinks: secondLinks, dataQualityReport: dataQualityReport, implementGpsCsv: implementGpsCsv),
            additionalNotes, screenshotPng, outputDirectory, filePrefix, userAttachments, activeJobTaskName);

    /// <summary>
    /// The file name of the image the field's background placement names (field.geojson), null with none. A
    /// field brought in from AgOpenGPS keeps its <c>BackPic.png</c>, and another program may name any file:
    /// compared with the default name only, the image went into a report made with it left out (fork only;
    /// Sourcery on the review copy of official #823). <paramref name="known"/> is false when there is no
    /// field.geojson or it does not read: the image can then be any of the folder's, and every image is left
    /// out (taken as none, a background of another name went in; Sourcery on fork #643).
    /// </summary>
    private static string? BackgroundImageOf(string fieldDir, out bool known)
    {
        try
        {
            var image = GeoJson.GeoJsonFieldService.LoadBackground(fieldDir)?.ImageFile;
            known = true;
            return string.IsNullOrEmpty(image) ? null : Path.GetFileName(image);
        }
        catch (Exception) { known = false; return null; }
    }

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff"];

    /// <summary>
    /// The folder's file a name stands for, as it is spelled on the disk: the same spelling where there is
    /// one; else, where the disk finds the name in another case (one that does not tell case apart), that
    /// file; else none. Compared without case, a disk that tells case apart could have a file of another
    /// case left out that the name is not (Sourcery on fork #643).
    /// </summary>
    private static string? FileOnDisk(string dir, IReadOnlyList<string> names, string? name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        var same = names.FirstOrDefault(n => string.Equals(n, name, StringComparison.Ordinal));
        if (same != null)
            return same;
        if (!File.Exists(Path.Combine(dir, name)))
            return null;
        return names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Write a captured dump to its zip with the field's files, the active job's coverage tiles,
    /// the screenshot, notes and attachments. Reads only the disk and the snapshot: any thread.
    /// With <paramref name="includeBackgroundImage"/> off the field's background image (it can be
    /// 10 MB or more, and is rarely what a bug is about) is left out and a note says so.
    /// <paramref name="moreParts"/> adds entries of its own after the attachments (the whole day's logs, fork only:
    /// <c>DayLogService.AddToReport</c>), told how many bytes the zip has so far; one that throws leaves the rest of
    /// the report as it is, with a note.
    /// Returns the path to the created zip file.
    /// </summary>
    public static string WriteDump(
        DumpSnapshot snapshot,
        string? additionalNotes = null,
        byte[]? screenshotPng = null,
        string? outputDirectory = null,
        string filePrefix = "debug_dump",
        IReadOnlyList<string>? userAttachments = null,
        string? activeJobTaskName = null,
        bool includeBackgroundImage = true,
        string? deviceInfo = null,
        Action<ZipArchive, Func<long>>? moreParts = null)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var dumpDir = outputDirectory
            ?? Path.Combine(Path.GetTempPath(), "AgOpenWeb", "dumps");
        Directory.CreateDirectory(dumpDir);
        var (zipPath, newZip) = NewZip(dumpDir, $"{filePrefix}_{timestamp}");

        using var zipStream = newZip;
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);

        // 1-5c. The live parts, as captured.
        foreach (var (name, text) in snapshot.Entries)
            AddTextEntry(archive, name, text);

        // The device and what is connected to it (DeviceReport), read by the caller off the
        // host loop: it starts the system's tools on a desktop.
        if (!string.IsNullOrEmpty(deviceInfo))
            AddTextEntry(archive, "device_info.txt", deviceInfo);

        // 6. Current field files (if a field is open)
        try
        {
            var fieldDir = snapshot.FieldDirectory;
            if (!string.IsNullOrEmpty(fieldDir) && Directory.Exists(fieldDir))
            {
                var files = Directory.GetFiles(fieldDir);
                var names = files.Select(f => Path.GetFileName(f)).ToList();
                var background = BackgroundImageOf(fieldDir, out bool placementKnown);
                var backgroundFile = FileOnDisk(fieldDir, names, background);
                var defaultFile = FileOnDisk(fieldDir, names, FieldBackground.DefaultImageFile);
                var leftOut = new StringBuilder();
                foreach (var file in files)
                {
                    var fileName = Path.GetFileName(file);
                    // Skip large binary files
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext == ".bin" && new FileInfo(file).Length > 5_000_000)
                        continue;

                    if (!includeBackgroundImage
                        && (string.Equals(fileName, defaultFile, StringComparison.Ordinal)
                            || string.Equals(fileName, backgroundFile, StringComparison.Ordinal)
                            || (!placementKnown && ImageExtensions.Contains(ext))))
                    {
                        var mb = new FileInfo(file).Length / 1048576.0;
                        leftOut.Append(string.Create(CultureInfo.InvariantCulture,
                            $"field/{fileName} ({mb:0.0} MB) was left out: \"Include the field's background image\" was off.\n"));
                        continue;
                    }

                    AddFileEntry(archive, $"field/{fileName}", file);
                }
                if (leftOut.Length > 0)
                {
                    if (!placementKnown)
                        leftOut.Append("field.geojson is not there or did not read, so which image is the background could not be told: every image of the field's folder was left out.\n");
                    AddTextEntry(archive, "field_background_left_out.txt", leftOut.ToString());
                }
            }
        }
        catch (Exception ex)
        {
            AddTextEntry(archive, "field_error.txt", ex.ToString());
        }

        // 6b. The active job's folder: its coverage tiles (worked area) and job file,
        // so coverage display bugs can be reproduced from the dump (#175). The caller
        // saves coverage first; the tiles on disk are otherwise up to an autosave old.
        try
        {
            var fieldDir = snapshot.FieldDirectory;
            if (!string.IsNullOrEmpty(fieldDir) && !string.IsNullOrWhiteSpace(activeJobTaskName))
            {
                var jobDir = Path.Combine(fieldDir, "jobs", activeJobTaskName);
                if (Directory.Exists(jobDir))
                {
                    foreach (var file in Directory.GetFiles(jobDir, "*", SearchOption.AllDirectories))
                    {
                        if (new FileInfo(file).Length > 20_000_000) continue;
                        var relative = Path.GetRelativePath(fieldDir, file).Replace('\\', '/');
                        AddFileEntry(archive, $"field/{relative}", file);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AddTextEntry(archive, "job_error.txt", ex.ToString());
        }

        // 7. Current vehicle profile
        if (!string.IsNullOrEmpty(snapshot.ProfileName))
            AddTextEntry(archive, "active_profile_name.txt", snapshot.ProfileName);

        // 8. Screenshot
        if (screenshotPng != null && screenshotPng.Length > 0)
        {
            try
            {
                var entry = archive.CreateEntry("screenshot.png", CompressionLevel.NoCompression);
                using var entryStream = entry.Open();
                entryStream.Write(screenshotPng, 0, screenshotPng.Length);
            }
            catch (Exception ex)
            {
                AddTextEntry(archive, "screenshot_error.txt", ex.ToString());
            }
        }

        // 9. User notes
        if (!string.IsNullOrEmpty(additionalNotes))
        {
            AddTextEntry(archive, "user_notes.txt", additionalNotes);
        }

        // 10. User-attached files (screenshots, videos, logs, etc.)
        if (userAttachments != null)
        {
            foreach (var filePath in userAttachments)
            {
                try
                {
                    if (File.Exists(filePath))
                        AddFileEntry(archive, $"attachments/{Path.GetFileName(filePath)}", filePath);
                }
                catch (Exception ex)
                {
                    AddTextEntry(archive, $"attachments/{Path.GetFileName(filePath)}_error.txt", ex.ToString());
                }
            }
        }

        // 11. What the caller adds (fork only: the whole day's logs).
        if (moreParts != null)
        {
            try { moreParts(archive, () => zipStream.Position); }
            catch (Exception ex) { AddTextEntry(archive, "more_parts_error.txt", ex.ToString()); }
        }

        return zipPath;
    }

    /// <summary>
    /// Append user-supplied notes and attachments to an existing dump zip,
    /// then move it to its final location with a title-based filename.
    /// Used by the Bug Report flow so the state-snapshot zip can be created
    /// the moment the operator presses the Bug Report button (capturing app
    /// state at the time the bug occurred), and only the user-visible parts
    /// are appended after they finish typing in the dialog.
    /// </summary>
    /// <param name="sourceZipPath">Path to the existing dump zip (typically
    /// from <see cref="CreateDump"/> with no notes/attachments). Deleted on
    /// success; left in place if any step throws.</param>
    /// <param name="outputDirectory">Final destination folder. Created if
    /// missing.</param>
    /// <param name="filePrefix">Final file's prefix; the timestamp suffix
    /// is added here, not taken from the source zip's name.</param>
    /// <param name="notes">Optional user-typed notes (becomes
    /// <c>user_notes.txt</c> inside the zip).</param>
    /// <param name="userAttachments">Optional list of file paths to attach
    /// under <c>attachments/</c> inside the zip.</param>
    /// <returns>The final zip path.</returns>
    public static string FinalizeBugReport(
        string sourceZipPath,
        string outputDirectory,
        string filePrefix,
        string? notes,
        IReadOnlyList<string>? userAttachments)
    {
        Directory.CreateDirectory(outputDirectory);
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var finalPath = Path.Combine(outputDirectory, $"{filePrefix}_{timestamp}.zip");

        File.Copy(sourceZipPath, finalPath, overwrite: false);

        using (var zipStream = File.Open(finalPath, FileMode.Open, FileAccess.ReadWrite))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Update))
        {
            if (!string.IsNullOrEmpty(notes))
                AddTextEntry(archive, "user_notes.txt", notes);

            if (userAttachments != null)
            {
                foreach (var filePath in userAttachments)
                {
                    try
                    {
                        if (File.Exists(filePath))
                            AddFileEntry(archive, $"attachments/{Path.GetFileName(filePath)}", filePath);
                    }
                    catch (Exception ex)
                    {
                        AddTextEntry(archive, $"attachments/{Path.GetFileName(filePath)}_error.txt", ex.ToString());
                    }
                }
            }
        }

        try { File.Delete(sourceZipPath); } catch { /* best-effort temp cleanup */ }
        return finalPath;
    }

    // A file of its own for each dump: two reports of one name in the same second (Create pressed twice) were written
    // to one path from two threads, and the second wrote over the first or failed (Sourcery on fork #618; official
    // develop the same). CreateNew fails when the file is there, so taking a name and making the file are one step:
    // the second is <name>_2.zip, and so on. Every name taken is a file there, so the next is tried however many there
    // are (Sourcery on fork #618: it stopped at the hundredth and the report was not written); a name that fails for
    // another reason (the folder refused) is the error it is.
    internal static (string Path, FileStream Stream) NewZip(string dir, string name)
    {
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(dir, n == 1 ? name + ".zip" : name + "_" + n.ToString(CultureInfo.InvariantCulture) + ".zip");
            try { return (path, new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) when (File.Exists(path)) { /* taken: the next name */ }
        }
    }

    private static string BuildSystemInfo(string? ntripSummary, string? browsersSummary = null, double? displayQuality = null,
        IReadOnlyList<AgOpenWeb.Models.State.SecondLink>? secondLinks = null,
        string? dataQualityReport = null, string? forkExtras = null,
        ISteerMachineLoopService? controlLoop = null, string? machinePictures = null, string? installerLock = null,
        string? restorePoints = null)
    {
        var sb = new StringBuilder();

        // App version + git hash from AssemblyInformationalVersion
        var assembly = typeof(DebugDumpService).Assembly;
        var infoVersion = assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "unknown";
        var fileVersion = assembly
            .GetCustomAttribute<System.Reflection.AssemblyFileVersionAttribute>()
            ?.Version ?? "unknown";

        // Diagnostic dump is consumed by us / shared in bug reports —
        // pin every interpolation to InvariantCulture so timestamps and
        // numbers are unambiguous across reporters' locales.
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine(inv, $"App Version: {fileVersion}");
        sb.AppendLine(inv, $"Build Info: {infoVersion}");
        sb.AppendLine(inv, $"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(inv, $"OS: {Environment.OSVersion}");
        sb.AppendLine(inv, $"Runtime: {Environment.Version}");
        sb.AppendLine(inv, $"64-bit OS: {Environment.Is64BitOperatingSystem}");
        sb.AppendLine(inv, $"64-bit Process: {Environment.Is64BitProcess}");
        sb.AppendLine(inv, $"Machine: {Environment.MachineName}");
        sb.AppendLine(inv, $"Processors: {Environment.ProcessorCount}");
        sb.AppendLine(inv, $"Working Set: {Environment.WorkingSet / 1024 / 1024}MB");
        // Which method made the turns of this report: the two have different rules and different faults.
        sb.AppendLine(FeatureSwitches.UTurnPlanner
            ? "U-turn method: search planner"
            : "U-turn method: the one before the planner (AGOPENWEB_FEATURES=oldturn)");
        // The 100 Hz control loop's delivered rate. A host whose timer cannot keep the 10 ms
        // period (Windows' default 15.6 ms granularity: ~65 Hz) stretches every seconds-based
        // section delay by the same factor — the one number a report of "2 s takes 3 s" needs.
        if (controlLoop is { IsStalled: true } stuck)
            // Running but not ticking: a subscriber is blocking or threw, or the loop's task never
            // got a thread, and the steer, section and PGN work behind it is not happening at all.
            // Silence would read as "fine".
            sb.AppendLine(inv,
                $"Control loop: not ticking (requested {stuck.FrequencyHz:0.#} Hz)");
        else if (controlLoop is { MeasuredHz: > 0 } loop)
            sb.AppendLine(inv,
                $"Control loop: {loop.MeasuredHz:0.0} Hz (requested {loop.FrequencyHz:0.#} Hz, worst tick gap {loop.WorstTickMs:0.0} ms)");
        // No line before the first second has been measured: nothing to report yet, not a fault.
        if (!string.IsNullOrEmpty(ntripSummary)) sb.AppendLine(inv, $"NTRIP: {ntripSummary}");
        if (!string.IsNullOrEmpty(forkExtras)) sb.AppendLine(inv, $"Fork extras: {forkExtras}");
        // The machine pictures users imported (fork only): name, author, kind and size of each, never the pictures.
        if (!string.IsNullOrEmpty(machinePictures)) sb.AppendLine(inv, $"Machine pictures: {machinePictures}");
        // The installer lock (fork only): whether a PIN is set and what it locks, never the PIN.
        if (!string.IsNullOrEmpty(installerLock)) sb.AppendLine(inv, $"Installer lock: {installerLock}");
        // The restore points (fork only): how many, the installer's setup, the newest; never their settings.
        if (!string.IsNullOrEmpty(restorePoints)) sb.AppendLine(restorePoints);
        // A module found on two network links: nothing from it was used while it was.
        foreach (var link in secondLinks ?? Array.Empty<AgOpenWeb.Models.State.SecondLink>())
            sb.AppendLine(inv, $"Two network links: {link}");
        // How the modules' data arrived (gaps, bursts): a faulty link is told apart from a slow
        // app at a glance.
        if (!string.IsNullOrEmpty(dataQualityReport))
        {
            sb.AppendLine();
            sb.Append(dataQualityReport);
        }
        // How each browser draws the map (GPU or software, frame rate): a slow map on a weak
        // tablet is told apart from a slow app at a glance.
        sb.AppendLine();
        if (displayQuality is { } q)
            sb.AppendLine(inv, $"Display quality: {AgOpenWeb.Models.Configuration.DisplayConfig.QualityLabel(q)} (coverage resolution multiplier {q:0.##})");
        sb.Append(string.IsNullOrEmpty(browsersSummary) ? "Browsers: none reported\n" : browsersSummary);
        return sb.ToString();
    }

    private static string BuildConfigSnapshot(ConfigurationStore store)
    {
        var snapshot = new
        {
            Vehicle = new
            {
                store.Vehicle.Name,
                store.Vehicle.Wheelbase,
                store.Vehicle.TrackWidth,
                store.Vehicle.AntennaHeight,
                store.Vehicle.AntennaPivot,
                store.Vehicle.AntennaOffset,
                store.Vehicle.MaxSteerAngle,
                store.Vehicle.HitchLength,
                store.Vehicle.ThreePointHitchLength,
                store.Vehicle.FrontHitchLength
            },
            Tool = new
            {
                store.Tool.Width,
                store.Tool.Overlap,
                store.Tool.Offset,
                // The working point from the tractor's hitch (format 3, #547), and from the rear axle
                // as format 2 had it (what older dumps carry as HitchLength).
                store.Tool.WorkingPointFromHitch,
                HitchLength = AgOpenWeb.Models.Tool.RigGeometry.AxleToWorkingPoint(store.Vehicle, store.Tool),
                store.Tool.TrailingHitchLength,
                // Where the working line is (#679: a placement report needs these, and they were missing).
                store.Tool.TrailingToolToPivotLength,
                store.Tool.TankTrailingHitchLength,
                store.Tool.IsToolFrontFixed,
                store.Tool.IsToolTrailing,
                store.Tool.IsToolRearFixed,
                store.Tool.IsToolTBT,
                store.Tool.IsMultiColoredSections,
                // When the sections switch, and how wide coverage is painted.
                store.Tool.LookAheadOnSetting,
                store.Tool.LookAheadOffSetting,
                store.Tool.TurnOffDelay,
                store.Tool.SlowSpeedCutoff,
                store.Tool.CoverageMargin,
                store.Tool.MinCoverage,
                // A trailed implement's largest angle to the tractor (0: none, it springs back behind at 109°), its
                // length, and the work switch (fork only: a report of the drill drawn round to 107° and back could
                // not say whether the angle was set, nor one of paint gaps how the work switch was set).
                store.Tool.TrailingMaxAngle,
                store.Tool.Length,
                store.Tool.IsWorkSwitchEnabled,
                store.Tool.IsWorkSwitchActiveLow,
                store.Tool.IsWorkSwitchManualSections,
                // The steer angle the implement needs in work, added while the work switch says in work (fork only).
                store.Tool.SteerTrimInWork,
                store.Tool.RowsPerSection
            },
            Guidance = new
            {
                store.Guidance.GoalPointLookAheadHold,
                store.Guidance.StanleyHeadingErrorGain,
                store.Guidance.StanleyDistanceErrorGain,
                // Where and how a U-turn is laid out (#418: only the radius was here).
                store.Guidance.UTurnRadius,
                store.Guidance.UTurnExtension,
                store.Guidance.UTurnDistanceFromBoundary,
                store.Guidance.UTurnCrossGap,
                store.Guidance.LineEntryMode,
                store.Guidance.LineEntryStraight,
                store.Guidance.UTurnForFrontTool,
                store.Guidance.UTurnForTrailedTool,
                store.Guidance.UTurnTrailedOpen,
                store.Guidance.DeadEndWay,
                store.Guidance.UTurnTeardrop,
                store.Guidance.UTurnNearCrop,
                store.Guidance.UTurnStyle,
                store.Guidance.UTurnSmoothing,
                store.Guidance.UTurnCompensation,
                store.Guidance.GoAroundRadius,
                store.Guidance.GoAroundMargin,
                store.Guidance.MaxTurnLength
            },
            // GPS / dual-antenna / heading settings (#157: a heading bug report had none of
            // these). ConnectionConfig also holds NTRIP and AgShare credentials — listed
            // field by field so those can never ride along.
            Gps = new
            {
                store.Connections.IsDualGps,
                store.Connections.DualHeadingOffset,
                store.Connections.DualReverseDistance,
                store.Connections.AutoDualFix,
                store.Connections.DualSwitchSpeed,
                store.Connections.GpsUpdateRate,
                store.Connections.UseRtk,
                store.Connections.MinGpsStep,
                store.Connections.FixToFixDistance,
                store.Connections.HeadingFusionWeight,
                store.Connections.ReverseDetection,
                store.Connections.HeadingSource,
                store.Connections.MinFixQuality,
                store.Connections.RtkLostAlarm,
                store.Connections.RtkLostAction,
                store.Connections.RtkHold,
                store.Connections.MaxDifferentialAge,
                store.Connections.MaxHdop
            },
            Ahrs = store.Ahrs,
            AutoSteer = store.AutoSteer,
            NumSections = store.NumSections,
            // Pass spacing and coverage width come from these, not Tool.Width.
            SectionWidthsCm = store.Tool.SectionWidths.Take(Math.Max(0, store.NumSections)).ToArray(),
            ActualToolWidth = store.ActualToolWidth,
            IsMetric = store.IsMetric,
            ActiveProfile = store.ActiveVehicleProfileName,
            ActiveToolProfile = store.ActiveToolProfileName
        };
        return JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    /// <summary>
    /// Bug reports get attached to public issues: blank out anything credential-shaped
    /// (NTRIP user/password, AgShare API key, …) that's set. Empty values stay empty so
    /// the report still shows whether one was configured.
    /// </summary>
    internal static string RedactSecrets(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        if (node is not System.Text.Json.Nodes.JsonObject obj) return json;
        foreach (var key in new List<string>(obj.Select(kv => kv.Key)))
        {
            bool secret = key.Contains("Password", StringComparison.OrdinalIgnoreCase)
                || key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
                || key.Contains("Token", StringComparison.OrdinalIgnoreCase)
                || key.Contains("Secret", StringComparison.OrdinalIgnoreCase)
                || key.Equals("NtripUsername", StringComparison.OrdinalIgnoreCase);
            if (secret && obj[key] is System.Text.Json.Nodes.JsonValue v
                && v.TryGetValue<string>(out var str) && !string.IsNullOrEmpty(str))
                obj[key] = "REDACTED";
        }
        return obj.ToJsonString(JsonOptions);
    }

    private static string BuildLogDump()
    {
        var sb = new StringBuilder();
        var entries = LogStore.Instance.GetSnapshot();
        foreach (var entry in entries)
        {
            entry.AppendTo(sb);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    // Already compressed: deflating these again takes the most time in a dump (a field's
    // background image is several MB) and saves nothing.
    private static readonly HashSet<string> StoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".zip", ".gz", ".mp4", ".mov", ".webm",
    };

    private static void AddFileEntry(ZipArchive archive, string name, string path)
    {
        var level = StoredExtensions.Contains(Path.GetExtension(path)) ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
        var entry = archive.CreateEntry(name, level);
        using var entryStream = entry.Open();
        using var fileStream = File.OpenRead(path);
        fileStream.CopyTo(entryStream);
    }

    private static void AddTextEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content);
    }
}
