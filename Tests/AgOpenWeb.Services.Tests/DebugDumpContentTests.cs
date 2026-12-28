// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Bug Report Dumps get attached to public GitHub issues. They must carry the GPS /
/// dual-antenna / IMU / AutoSteer settings needed to diagnose heading and steering reports
/// (#157 had none), and must never carry credentials.
/// </summary>
[TestFixture, NonParallelizable]
public class DebugDumpContentTests
{
    private string _dir = null!;

    [SetUp] public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), "dumptest_" + Guid.NewGuid().ToString("N"));
    [TearDown] public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    private Dictionary<string, string> MakeDump(AppSettings settings, ConfigurationStore store)
    {
        var svc = Substitute.For<ISettingsService>();
        svc.Settings.Returns(settings);
        var zip = DebugDumpService.CreateDump(svc, RuntimeStateCapture.From(new ApplicationState()), store, outputDirectory: _dir);
        using var a = ZipFile.OpenRead(zip);
        return a.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());
    }

    [Test]
    public void Dump_includes_gps_dual_imu_and_autosteer_settings()
    {
        var store = new ConfigurationStore();
        store.Connections.IsDualGps = true;
        store.Connections.DualHeadingOffset = 90;
        store.Connections.AutoDualFix = true;
        store.Connections.DualSwitchSpeed = 1.2;
        store.Ahrs.IsRollInvert = true;
        store.AutoSteer.CountsPerDegree = 142;

        var files = MakeDump(new AppSettings(), store);
        using var cfg = JsonDocument.Parse(files["configuration.json"]);
        var gps = cfg.RootElement.GetProperty("Gps");

        Assert.Multiple(() =>
        {
            Assert.That(gps.GetProperty("IsDualGps").GetBoolean(), Is.True);
            Assert.That(gps.GetProperty("DualHeadingOffset").GetDouble(), Is.EqualTo(90));
            Assert.That(gps.GetProperty("AutoDualFix").GetBoolean(), Is.True);
            Assert.That(gps.GetProperty("DualSwitchSpeed").GetDouble(), Is.EqualTo(1.2));
            Assert.That(cfg.RootElement.GetProperty("Ahrs").GetProperty("IsRollInvert").GetBoolean(), Is.True);
            Assert.That(cfg.RootElement.GetProperty("AutoSteer").GetProperty("CountsPerDegree").GetDouble(), Is.EqualTo(142));
        });
    }

    [Test]
    public void Dump_never_contains_credentials()
    {
        var store = new ConfigurationStore();
        store.Connections.NtripUsername = "farmer-bob";
        store.Connections.NtripPassword = "hunter2-secret";
        store.Connections.AgShareApiKey = "agshare-key-123";
        var settings = new AppSettings
        {
            NtripUsername = "farmer-bob",
            NtripPassword = "hunter2-secret",
            AgShareApiKey = "agshare-key-123",
        };

        var files = MakeDump(settings, store);

        foreach (var (name, text) in files)
            foreach (var secret in new[] { "farmer-bob", "hunter2-secret", "agshare-key-123" })
                Assert.That(text, Does.Not.Contain(secret), $"{secret} leaked into {name}");
        Assert.That(files["appsettings.json"], Does.Contain("REDACTED"));
    }

    [Test]
    public void Empty_credentials_stay_empty()
    {
        var json = DebugDumpService.RedactSecrets("{\"NtripPassword\":\"\",\"AgShareApiKey\":\"\",\"NtripCasterPort\":2101}");
        Assert.That(json, Does.Not.Contain("REDACTED"), "an unset credential should still read as unset");
        Assert.That(json, Does.Contain("2101"));
    }
}

/// <summary>
/// #175: coverage display bugs could not be reproduced from a dump because it carried only
/// the field folder's files, not the job's coverage tiles under <c>jobs/</c>, and not the
/// section widths that set the pass spacing and painted width.
/// </summary>
[TestFixture, NonParallelizable]
public class DebugDumpJobContentTests
{
    private string _dir = null!;

    [SetUp] public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), "dumptest_" + Guid.NewGuid().ToString("N"));
    [TearDown] public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    private static ISettingsService Settings()
    {
        var svc = Substitute.For<ISettingsService>();
        svc.Settings.Returns(new AppSettings());
        return svc;
    }

    [Test]
    public void Dump_includes_the_active_jobs_coverage_tiles_and_nothing_from_other_jobs()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "monte");
        Directory.CreateDirectory(Path.Combine(fieldDir, "jobs", "2026-09-23", "coverage"));
        Directory.CreateDirectory(Path.Combine(fieldDir, "jobs", "other-job", "coverage"));
        File.WriteAllText(Path.Combine(fieldDir, "field.geojson"), "{}");
        File.WriteAllText(Path.Combine(fieldDir, "jobs", "2026-09-23", "job.json"), "{}");
        File.WriteAllBytes(Path.Combine(fieldDir, "jobs", "2026-09-23", "coverage", "tile_0_0.bin"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(fieldDir, "jobs", "other-job", "coverage", "tile_0_0.bin"), new byte[] { 9 });

        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "monte", DirectoryPath = fieldDir };

        var zip = DebugDumpService.CreateDump(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore(),
            outputDirectory: _dir, activeJobTaskName: "2026-09-23");
        using var a = ZipFile.OpenRead(zip);
        var names = a.Entries.Select(e => e.FullName).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(names, Does.Contain("field/field.geojson"));
            Assert.That(names, Does.Contain("field/jobs/2026-09-23/job.json"));
            Assert.That(names, Does.Contain("field/jobs/2026-09-23/coverage/tile_0_0.bin"));
            Assert.That(names.Where(n => n.Contains("other-job")), Is.Empty, "only the active job");
        });
    }

    // The field's background image is several MB of PNG: deflating it again took most of a
    // dump's time on a slow tablet, for nothing. Text still compresses.
    [Test]
    public void Dump_stores_already_compressed_files_and_deflates_text()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "img");
        Directory.CreateDirectory(fieldDir);
        var noise = new byte[200_000];
        new Random(1).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(fieldDir, "background.png"), noise);
        File.WriteAllText(Path.Combine(fieldDir, "field.geojson"), string.Concat(Enumerable.Repeat("{\"type\":\"Feature\"}\n", 5000)));
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "img", DirectoryPath = fieldDir };

        var zip = DebugDumpService.CreateDump(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore(), outputDirectory: _dir);
        using var a = ZipFile.OpenRead(zip);
        var png = a.GetEntry("field/background.png")!;
        var geo = a.GetEntry("field/field.geojson")!;
        Assert.Multiple(() =>
        {
            Assert.That(png.CompressedLength, Is.EqualTo(png.Length), "PNG stored");
            Assert.That(geo.CompressedLength, Is.LessThan(geo.Length / 10), "text deflated");
        });
    }

    // The background image can be 10 MB or more and is rarely what a bug is about: the Bug Report
    // panel leaves it out unless ticked, and a note in the dump says the field had one.
    [Test]
    public void Dump_leaves_the_background_image_out_when_asked()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "photo");
        Directory.CreateDirectory(fieldDir);
        File.WriteAllBytes(Path.Combine(fieldDir, "background.png"), new byte[3 * 1048576]);
        File.WriteAllText(Path.Combine(fieldDir, "field.geojson"), "{}");
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "photo", DirectoryPath = fieldDir };
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore());

        using var with = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "with")));
        using var without = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "without"),
            includeBackgroundImage: false));
        var note = without.GetEntry("field_background_left_out.txt");
        Assert.Multiple(() =>
        {
            Assert.That(with.GetEntry("field/background.png"), Is.Not.Null, "included by default");
            Assert.That(with.GetEntry("field_background_left_out.txt"), Is.Null);
            Assert.That(without.GetEntry("field/background.png"), Is.Null, "left out");
            Assert.That(without.GetEntry("field/field.geojson"), Is.Not.Null, "the rest of the field stays");
            Assert.That(note, Is.Not.Null);
            Assert.That(new StreamReader(note!.Open()).ReadToEnd(), Does.Contain("field/background.png (3.0 MB) was left out"));
        });
    }

    // A field's background placement may name another image than background.png: a field brought in from
    // AgOpenGPS keeps its BackPic.png. Left out by its name too (fork only; Sourcery on the review copy of
    // official #823).
    [Test]
    public void Dump_leaves_out_the_image_the_fields_background_names_when_asked()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "backpic");
        Directory.CreateDirectory(fieldDir);
        GeoJsonFieldService.Save(new Field
        {
            Name = "backpic",
            DirectoryPath = fieldDir,
            Origin = new Position { Latitude = 52.0, Longitude = 5.0 },
        }, tracks: null);
        GeoJsonFieldService.SaveBackground(fieldDir, new FieldBackground("BackPic.png", 52.001, 4.999, 51.999, 5.001, null));
        File.WriteAllBytes(Path.Combine(fieldDir, "BackPic.png"), new byte[2 * 1048576]);
        File.WriteAllBytes(Path.Combine(fieldDir, "Other.png"), new byte[16]);
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "backpic", DirectoryPath = fieldDir };
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore());

        using var with = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "with")));
        using var without = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "without"),
            includeBackgroundImage: false));
        var note = without.GetEntry("field_background_left_out.txt");
        Assert.Multiple(() =>
        {
            Assert.That(with.GetEntry("field/BackPic.png"), Is.Not.Null, "included when asked");
            Assert.That(without.GetEntry("field/BackPic.png"), Is.Null, "the image the field names is left out");
            Assert.That(without.GetEntry("field/Other.png"), Is.Not.Null, "another picture in the folder is not the background");
            Assert.That(without.GetEntry("field/field.geojson"), Is.Not.Null, "the rest of the field stays");
            Assert.That(note, Is.Not.Null);
            Assert.That(new StreamReader(note!.Open()).ReadToEnd(), Does.Contain("field/BackPic.png (2.0 MB) was left out"));
        });
    }

    // With no field.geojson that reads, which image is the background can't be told: every image of the field's
    // folder is left out, and the note says why (taken as none, a background of another name went in; Sourcery on
    // fork #643).
    [Test]
    public void Dump_leaves_out_every_image_when_the_fields_file_does_not_read()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "unread");
        Directory.CreateDirectory(fieldDir);
        File.WriteAllText(Path.Combine(fieldDir, "field.geojson"), "not a field");
        File.WriteAllBytes(Path.Combine(fieldDir, "Aerial.JPG"), new byte[1048576]);
        File.WriteAllBytes(Path.Combine(fieldDir, "background.png"), new byte[16]);
        File.WriteAllText(Path.Combine(fieldDir, "elevation.csv"), "1,2,3");
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "unread", DirectoryPath = fieldDir };
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore());

        using var with = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "with")));
        using var without = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "without"),
            includeBackgroundImage: false));
        var note = without.GetEntry("field_background_left_out.txt");
        Assert.Multiple(() =>
        {
            Assert.That(with.GetEntry("field/Aerial.JPG"), Is.Not.Null, "included when asked");
            Assert.That(without.GetEntry("field/Aerial.JPG"), Is.Null, "an image of another name is left out");
            Assert.That(without.GetEntry("field/background.png"), Is.Null);
            Assert.That(without.GetEntry("field/elevation.csv"), Is.Not.Null, "what is not an image stays");
            Assert.That(without.GetEntry("field/field.geojson"), Is.Not.Null);
            Assert.That(note, Is.Not.Null);
            var text = new StreamReader(note!.Open()).ReadToEnd();
            Assert.That(text, Does.Contain("field/Aerial.JPG (1.0 MB) was left out"));
            Assert.That(text, Does.Contain("field/background.png"));
            Assert.That(text, Does.Contain("which image is the background could not be told"));
        });
    }

    // The image the field names is the file of that spelling where the disk has one: a disk that tells case apart can
    // hold another file whose name differs only by case, and that one is not the background (Sourcery on fork #643).
    [Test]
    public void Dump_leaves_out_the_image_the_field_names_and_not_one_whose_name_differs_only_by_case()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "cases");
        Directory.CreateDirectory(fieldDir);
        GeoJsonFieldService.Save(new Field
        {
            Name = "cases",
            DirectoryPath = fieldDir,
            Origin = new Position { Latitude = 52.0, Longitude = 5.0 },
        }, tracks: null);
        GeoJsonFieldService.SaveBackground(fieldDir, new FieldBackground("BackPic.png", 52.001, 4.999, 51.999, 5.001, null));
        File.WriteAllBytes(Path.Combine(fieldDir, "BackPic.png"), new byte[16]);
        bool tellsCaseApart = !File.Exists(Path.Combine(fieldDir, "BACKPIC.PNG"));
        if (tellsCaseApart)
            File.WriteAllBytes(Path.Combine(fieldDir, "backpic.png"), new byte[16]);
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "cases", DirectoryPath = fieldDir };
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore());

        using var without = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "without"),
            includeBackgroundImage: false));
        Assert.Multiple(() =>
        {
            Assert.That(without.GetEntry("field/BackPic.png"), Is.Null, "the image the field names");
            if (tellsCaseApart)
                Assert.That(without.GetEntry("field/backpic.png"), Is.Not.Null, "another file on a disk that tells case apart");
        });
    }

    // A file only in another case than the name the field gives (Sourcery on fork #643): on a disk that tells case
    // apart the app does not find it under that name, so it is not the background and goes in; on one that does not,
    // it is the background and is left out.
    [Test]
    public void Dump_takes_an_image_spelled_in_another_case_for_the_background_only_where_the_disk_does()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "othercase");
        Directory.CreateDirectory(fieldDir);
        GeoJsonFieldService.Save(new Field
        {
            Name = "othercase",
            DirectoryPath = fieldDir,
            Origin = new Position { Latitude = 52.0, Longitude = 5.0 },
        }, tracks: null);
        GeoJsonFieldService.SaveBackground(fieldDir, new FieldBackground("BackPic.png", 52.001, 4.999, 51.999, 5.001, null));
        File.WriteAllBytes(Path.Combine(fieldDir, "backpic.png"), new byte[16]);
        bool tellsCaseApart = !File.Exists(Path.Combine(fieldDir, "BackPic.png"));
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "othercase", DirectoryPath = fieldDir };
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore());

        using var without = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: Path.Combine(_dir, "without"),
            includeBackgroundImage: false));
        Assert.That(without.GetEntry("field/backpic.png") != null, Is.EqualTo(tellsCaseApart),
            tellsCaseApart ? "not the background where the disk tells case apart" : "the background where it does not");
    }

    // The line's pass and nudge (fork only): a tester's line ran 1 m right of its passes all day, and the dump had
    // to be read through the track file and the GPS log to see it was a nudge (3 Dec 2026).
    [Test]
    public void Runtime_state_has_the_pass_and_the_nudge_the_line_is_on()
    {
        var state = new ApplicationState();
        state.Field.ActiveTrack = new AgOpenWeb.Models.Track.Track { Name = "A+ 15:45", NudgeDistance = -149 };
        state.Guidance.ActiveTrack = new AgOpenWeb.Models.Track.Track { Name = "AB 2" }; // the line before, until a fix
        state.Guidance.HowManyPathsAway = -50;
        state.Guidance.NudgeOffset = 1.0;
        state.Guidance.CurrentLineLabel = "↓50L";
        state.Guidance.IsHeadingSameWay = false;

        using var json = JsonDocument.Parse(RuntimeStateCapture.From(state).Json);
        var guidance = json.RootElement.GetProperty("Guidance");

        Assert.Multiple(() =>
        {
            Assert.That(guidance.GetProperty("HowManyPathsAway").GetInt32(), Is.EqualTo(-50));
            Assert.That(guidance.GetProperty("NudgeOffset").GetDouble(), Is.EqualTo(1.0));
            Assert.That(guidance.GetProperty("CurrentLineLabel").GetString(), Is.EqualTo("↓50L"));
            Assert.That(guidance.GetProperty("IsHeadingSameWay").GetBoolean(), Is.False);
            Assert.That(guidance.GetProperty("Track").GetString(), Is.EqualTo("AB 2"), "the track the pass and the nudge are for");
            Assert.That(json.RootElement.GetProperty("Field").GetProperty("ActiveTrackNudgeDistance").GetDouble(), Is.EqualTo(-149));
        });
    }

    // A tester's drill drawn round to 107° to the tractor and sprung back behind it (3 Dec 2026): the report could not
    // say whether Tool › Hitch › Largest angle to the tractor was set, nor how the work switch was, and the drill's own
    // GPS was not in it.
    [Test]
    public void Dump_carries_the_trailed_implements_largest_angle_the_work_switch_and_the_implements_gps()
    {
        var store = new ConfigurationStore();
        store.Tool.TrailingMaxAngle = 75;
        store.Tool.Length = 0.45;
        store.Tool.IsWorkSwitchEnabled = true;
        store.Tool.IsWorkSwitchActiveLow = true;
        const string rows = "tablet_utc,impl_work_input\n2026-12-03T18:26:50.000Z,1\n";
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()), store,
            implementGpsCsv: rows);

        using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
        using var cfg = JsonDocument.Parse(new StreamReader(a.GetEntry("configuration.json")!.Open()).ReadToEnd());
        var tool = cfg.RootElement.GetProperty("Tool");
        Assert.Multiple(() =>
        {
            Assert.That(tool.GetProperty("TrailingMaxAngle").GetDouble(), Is.EqualTo(75));
            Assert.That(tool.GetProperty("Length").GetDouble(), Is.EqualTo(0.45));
            Assert.That(tool.GetProperty("IsWorkSwitchEnabled").GetBoolean(), Is.True);
            Assert.That(tool.GetProperty("IsWorkSwitchActiveLow").GetBoolean(), Is.True);
            Assert.That(tool.GetProperty("IsWorkSwitchManualSections").GetBoolean(), Is.False);
            Assert.That(new StreamReader(a.GetEntry("implement_gps_log.csv")!.Open()).ReadToEnd(), Is.EqualTo(rows));
        });

        var none = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()), store);
        using var b = ZipFile.OpenRead(DebugDumpService.WriteDump(none, outputDirectory: _dir, filePrefix: "none"));
        Assert.That(b.GetEntry("implement_gps_log.csv"), Is.Null, "no implement GPS: no file");

        // the one-call dump takes it too (Sourcery on fork #476)
        using var c = ZipFile.OpenRead(DebugDumpService.CreateDump(Settings(), RuntimeStateCapture.From(new ApplicationState()),
            store, outputDirectory: _dir, filePrefix: "one_call", implementGpsCsv: rows));
        Assert.That(new StreamReader(c.GetEntry("implement_gps_log.csv")!.Open()).ReadToEnd(), Is.EqualTo(rows));
    }

    // The report shows the state when the button was pressed: Capture reads it on the host loop,
    // and what changes while WriteDump runs in the background doesn't reach the dump.
    [Test]
    public void Dump_carries_the_state_captured_not_the_state_when_written()
    {
        var store = new ConfigurationStore();
        store.AutoSteer.CountsPerDegree = 100;
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()), store);
        store.AutoSteer.CountsPerDegree = 200;

        var zip = DebugDumpService.WriteDump(snap, outputDirectory: _dir);
        using var a = ZipFile.OpenRead(zip);
        using var cfg = JsonDocument.Parse(new StreamReader(a.GetEntry("configuration.json")!.Open()).ReadToEnd());
        Assert.That(cfg.RootElement.GetProperty("AutoSteer").GetProperty("CountsPerDegree").GetDouble(), Is.EqualTo(100));
    }

    // Create pressed twice: two reports of one name in the same second were written to one path from two threads, and
    // the second wrote over the first or failed (Sourcery on fork #618). Each gets a file of its own, whole.
    [Test]
    public void Dumps_of_one_name_written_at_once_are_each_a_whole_file_of_its_own()
    {
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()), new ConfigurationStore());
        using var start = new ManualResetEventSlim();
        var writes = Enumerable.Range(1, 4).Select(i => Task.Run(() =>
        {
            start.Wait();
            return DebugDumpService.WriteDump(snap, additionalNotes: "report " + i, outputDirectory: _dir, filePrefix: "bugreport_same");
        })).ToArray();
        start.Set();
        var zips = Task.WhenAll(writes).GetAwaiter().GetResult();

        var notes = zips.Select(z =>
        {
            using var a = ZipFile.OpenRead(z);
            return new StreamReader(a.GetEntry("user_notes.txt")!.Open()).ReadToEnd();
        }).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(zips.Distinct().Count(), Is.EqualTo(4), string.Join(", ", zips.Select(Path.GetFileName)));
            Assert.That(notes, Is.EquivalentTo(new[] { "report 1", "report 2", "report 3", "report 4" }));
            Assert.That(zips.Select(Path.GetFileName), Has.All.Match(@"^bugreport_same_\d{8}_\d{6}(_\d+)?\.zip$"));
        });
    }

    [Test]
    public void A_name_taken_a_hundred_times_and_more_still_gives_a_file_of_its_own()
    {
        // Sourcery on fork #618's third round: the names stopped at the hundredth and the report was not written.
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "bugreport_full_20261207_120000.zip"), "taken");
        for (var n = 2; n <= 120; n++)
            File.WriteAllText(Path.Combine(_dir, $"bugreport_full_20261207_120000_{n}.zip"), "taken");

        var (path, stream) = DebugDumpService.NewZip(_dir, "bugreport_full_20261207_120000");
        stream.Dispose();

        Assert.That(Path.GetFileName(path), Is.EqualTo("bugreport_full_20261207_120000_121.zip"));
        Assert.That(File.ReadAllText(Path.Combine(_dir, "bugreport_full_20261207_120000_100.zip")), Is.EqualTo("taken"));
    }

    // #922: the dump said "Unix 36.0.0.0, localhost, 8 processors" of an Android tablet, and
    // nothing of how the modules were connected (a USB Ethernet adapter, taken for Wi-Fi).
    [Test]
    public void Dump_carries_the_device_and_what_is_connected_to_it()
    {
        var head = Substitute.For<IDeviceInfoProvider>();
        head.Describe().Returns("Model: Xiaomi 25040RP0AE\nUSB devices:\n  0bda:8153 Realtek USB 10/100/1000 LAN\n");
        string report = DeviceReport.Build(head, _dir);
        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()), new ConfigurationStore());

        using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir, deviceInfo: report));
        string text = new StreamReader(a.GetEntry("device_info.txt")!.Open()).ReadToEnd();

        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Match(@"Memory: this process \d+ MB"));
            Assert.That(text, Does.Match(@"Data folder: \d+ MB free of \d+ MB"));
            Assert.That(text, Does.Contain("Device:\n  Model: Xiaomi 25040RP0AE\n  USB devices:\n    0bda:8153 Realtek USB 10/100/1000 LAN"),
                "the head's lines, under their heading");
            Assert.That(text, Does.Contain("Network interfaces (.NET):"));
            Assert.That(text, Does.Not.Match("(?i)([0-9a-f]{2}[:-]){5}[0-9a-f]{2}"), "no hardware address");
        });
    }

    [Test]
    public void A_head_that_cannot_describe_its_device_leaves_the_rest_of_the_report()
    {
        var head = Substitute.For<IDeviceInfoProvider>();
        head.Describe().Returns(_ => throw new InvalidOperationException("no such service"));

        string text = DeviceReport.Build(head, _dir);

        Assert.That(text, Does.Contain("Device: not read (InvalidOperationException: no such service)"));
        Assert.That(text, Does.Contain("Network interfaces (.NET):"));
    }

    // With no head to ask (the desktop), the make, model and USB devices are read in shared code.
    [Test]
    public void A_desktop_names_its_model_itself()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) Assert.Ignore("not a desktop");
        string text = DeviceReport.Build(null, _dir);
        Assert.That(text, Does.Match(@"Memory: \d+ MB, this process \d+ MB"));
        Assert.That(text, Does.Match(@"Device:\n  Model: \S"));
    }

    // How each browser draws the map ends system_info.txt, so a slow map on a tablet without a
    // GPU driver is seen at once.
    [Test]
    public void System_info_ends_with_the_display_quality_and_the_browsers()
    {
        string SystemInfo(string? browsers)
        {
            var store = new ConfigurationStore();
            store.Display.DisplayResolutionMultiplier = 1.0;
            var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()),
                store, browsersSummary: browsers);
            using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
            return new StreamReader(a.GetEntry("system_info.txt")!.Open()).ReadToEnd();
        }

        Assert.Multiple(() =>
        {
            Assert.That(SystemInfo("Browser (in control, reported 5 s ago):\n  GPU renderer: Mali-G52 (Panfrost)\n"),
                Does.Contain("GPU renderer: Mali-G52 (Panfrost)"));
            Assert.That(SystemInfo(null), Does.Contain("Browsers: none reported"));
            Assert.That(SystemInfo(null), Does.Contain("Display quality: Ultra (coverage resolution multiplier 1)"));
        });
    }

    // A report says which U-turn method made its turns: the planner, or the one before it turned on by name.
    [Test]
    public void System_info_says_which_u_turn_method_runs()
    {
        string SystemInfo()
        {
            var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()), new ConfigurationStore());
            using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
            return new StreamReader(a.GetEntry("system_info.txt")!.Open()).ReadToEnd();
        }

        var before = FeatureSwitches.Enabled;
        try
        {
            FeatureSwitches.Enabled = SwitchedFeature.None;
            Assert.That(SystemInfo(), Does.Contain("U-turn method: search planner"));
            FeatureSwitches.Enabled = SwitchedFeature.OldUTurn;
            Assert.That(SystemInfo(), Does.Contain("U-turn method: the one before the planner"));
        }
        finally { FeatureSwitches.Enabled = before; }
    }

    [Test]
    public void Dump_without_a_job_has_no_job_entries()
    {
        var fieldDir = Path.Combine(_dir, "Fields", "monte");
        Directory.CreateDirectory(Path.Combine(fieldDir, "jobs", "x", "coverage"));
        File.WriteAllBytes(Path.Combine(fieldDir, "jobs", "x", "coverage", "t.bin"), new byte[] { 1 });
        var state = new ApplicationState();
        state.Field.ActiveField = new Field { Name = "monte", DirectoryPath = fieldDir };

        var zip = DebugDumpService.CreateDump(Settings(), RuntimeStateCapture.From(state), new ConfigurationStore(), outputDirectory: _dir);
        using var a = ZipFile.OpenRead(zip);
        Assert.That(a.Entries.Select(e => e.FullName).Where(n => n.StartsWith("field/jobs/")), Is.Empty);
    }

    [Test]
    public void Dump_configuration_carries_section_widths_and_the_actual_tool_width()
    {
        var store = new ConfigurationStore();
        store.Tool.Width = 6;
        store.NumSections = 2;
        store.Tool.SetSectionWidth(0, 600);
        store.Tool.SetSectionWidth(1, 600);

        var zip = DebugDumpService.CreateDump(Settings(), RuntimeStateCapture.From(new ApplicationState()), store, outputDirectory: _dir);
        using var a = ZipFile.OpenRead(zip);
        var cfgText = new StreamReader(a.GetEntry("configuration.json")!.Open()).ReadToEnd();
        using var cfg = JsonDocument.Parse(cfgText);
        var widths = cfg.RootElement.GetProperty("SectionWidthsCm").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(widths, Is.EqualTo(new[] { 600.0, 600.0 }));
            Assert.That(cfg.RootElement.GetProperty("ActualToolWidth").GetDouble(), Is.EqualTo(12));
        });
    }

    [Test]
    public void Dump_carries_the_uturn_settings_and_skip_state()
    {
        // #418: the radius alone doesn't say where a turn goes; the skip picks its target pass.
        var store = new ConfigurationStore();
        store.Guidance.UTurnRadius = 8;
        store.Guidance.UTurnExtension = 25;
        store.Guidance.UTurnDistanceFromBoundary = 3;
        store.Guidance.UTurnStyle = 1;
        store.Guidance.UTurnSmoothing = 9;
        var state = new ApplicationState();
        state.FieldTools.UTurnSkipRows = 2;
        state.FieldTools.IsUTurnSkipRowsEnabled = true;

        var zip = DebugDumpService.CreateDump(Settings(), RuntimeStateCapture.From(state), store, outputDirectory: _dir);
        using var a = ZipFile.OpenRead(zip);
        using var cfg = JsonDocument.Parse(new StreamReader(a.GetEntry("configuration.json")!.Open()).ReadToEnd());
        using var rt = JsonDocument.Parse(new StreamReader(a.GetEntry("runtime_state.json")!.Open()).ReadToEnd());
        var g = cfg.RootElement.GetProperty("Guidance");
        var ft = rt.RootElement.GetProperty("FieldTools");
        Assert.Multiple(() =>
        {
            Assert.That(g.GetProperty("UTurnRadius").GetDouble(), Is.EqualTo(8));
            Assert.That(g.GetProperty("UTurnExtension").GetDouble(), Is.EqualTo(25));
            Assert.That(g.GetProperty("UTurnDistanceFromBoundary").GetDouble(), Is.EqualTo(3));
            Assert.That(g.GetProperty("UTurnStyle").GetInt32(), Is.EqualTo(1));
            Assert.That(g.GetProperty("UTurnSmoothing").GetInt32(), Is.EqualTo(9));
            Assert.That(ft.GetProperty("UTurnSkipRows").GetInt32(), Is.EqualTo(2));
            Assert.That(ft.GetProperty("IsUTurnSkipRowsEnabled").GetBoolean(), Is.True);
        });
    }

    // The control loop's delivered rate belongs in system_info.txt: it is the number that
    // explains "my 2 s section delay takes 3 s" — a requested 100 Hz that Windows' 15.6 ms
    // timer actually runs at ~65 Hz. Invariant formatting, as the whole file.
    [Test]
    public void Dump_carries_the_control_loops_delivered_rate()
    {
        var loop = Substitute.For<ISteerMachineLoopService>();
        loop.MeasuredHz.Returns(64.5);
        loop.FrequencyHz.Returns(100);
        loop.WorstTickMs.Returns(17.1);

        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()),
            new ConfigurationStore(), controlLoop: loop);
        using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
        string text = new StreamReader(a.GetEntry("system_info.txt")!.Open()).ReadToEnd();

        Assert.That(text, Does.Contain("Control loop: 64.5 Hz (requested 100 Hz, worst tick gap 17.1 ms)"),
            "the rate the loop delivered, not the one it asked for, with a dot decimal separator");
    }

    // A dump taken before the loop has measured a full second says nothing rather than "0.0 Hz",
    // and must not call a loop that simply has not measured yet "not ticking".
    [Test]
    public void Dump_with_no_rate_measured_yet_omits_the_line()
    {
        var loop = Substitute.For<ISteerMachineLoopService>();
        loop.MeasuredHz.Returns(0);
        loop.IsRunning.Returns(true);
        loop.IsStalled.Returns(false);
        loop.FrequencyHz.Returns(100);

        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()),
            new ConfigurationStore(), controlLoop: loop);
        using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
        string text = new StreamReader(a.GetEntry("system_info.txt")!.Open()).ReadToEnd();

        Assert.That(text, Does.Not.Contain("Control loop:"));
    }

    // A loop that is running but not ticking steers nothing, and the dump must not read as "fine"
    // by leaving the line out: it says so.
    [Test]
    public void Dump_says_so_when_the_control_loop_is_not_ticking()
    {
        var loop = Substitute.For<ISteerMachineLoopService>();
        loop.MeasuredHz.Returns(0);
        loop.IsRunning.Returns(true);
        loop.IsStalled.Returns(true);
        loop.FrequencyHz.Returns(100);

        var snap = DebugDumpService.Capture(Settings(), RuntimeStateCapture.From(new ApplicationState()),
            new ConfigurationStore(), controlLoop: loop);
        using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
        string text = new StreamReader(a.GetEntry("system_info.txt")!.Open()).ReadToEnd();

        Assert.That(text, Does.Contain("Control loop: not ticking (requested 100 Hz)"));
    }
}
