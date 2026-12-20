// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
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

    [Test]
    public void Dump_includes_passive_implement_steer_block_and_settings_when_active()
    {
        var store = new ConfigurationStore();
        store.Tool.IsPassiveSteerEnabled = true;
        store.Tool.TankRearHitchLength = 1.25;
        store.Tool.ImplementAntennaHeight = 2.4;
        store.Tool.ImplementAntennaBehindAxle = -0.35;
        store.Tool.ImplementAntennaOffset = 0.15;
        store.Tool.HasDedicatedImplementRoll = true;
        store.Tool.ImplementHasDualHeading = true;
        store.Tool.MaxWorkingPointErrorM = 1.8;
        store.Tool.MaxArticulationAngleDeg = 48.0;
        store.Connections.ImplementReceiverSource = 3;
        store.Connections.ImplementReceiverPort = 2230;
        store.Connections.ImplementGpsUpdateRate = 20;

        var svc = Substitute.For<IPassiveImplementSteerService>();
        svc.GetDiagnosticsSnapshot().Returns(new PassiveImplementSteerDiagnostics(
            Telemetry: new PassiveImplementSteerTelemetry(
                IsEnabled: true,
                LinkageType: AgOpenWeb.Models.ImplementSteer.ImplementLinkageType.Trailing,
                ReceiverSourceMode: AgOpenWeb.Models.ImplementSteer.ImplementReceiverSourceMode.CustomUdpPort,
                ReceiverPort: 2230,
                ReceiverConnected: true,
                ImplementFixQuality: 4,
                ImplementFixRateHz: 20.0,
                ImplementFixAgeSec: 0.05,
                HealthStatus: AgOpenWeb.Models.ImplementSteer.EstimatorHealthStatus.Healthy,
                EstimatorValid: true,
                ActiveRollSource: AgOpenWeb.Models.ImplementSteer.ImplementRollSource.Sensor,
                BorrowedRollWarningActive: false,
                MapHealthStatus: AgOpenWeb.Models.ImplementSteer.MapHealthStatus.Healthy,
                TerrainCoveredCells: 420,
                TerrainHealedStamps: 7,
                WorkingPointErrorM: -0.021,
                TractorCrossTrackM: 0.145,
                CommandedSteerAngleDeg: 3.4,
                HitchJointAngleDeg: -2.1,
                SecondHitchJointAngleDeg: 0.0,
                CrabAngleDeg: 2.1,
                TractorSlipDeg: 1.5,
                ImplementSlipDeg: 2.2,
                SteeringEfficiencyEta: 0.96,
                TongueResidualM: 0.008,
                TrustGateStatus: AgOpenWeb.Models.ImplementSteer.TrustGateStatus.Accepted,
                LearnedWindows: 14,
                LearnedDistanceM: 320.5,
                ImplementLearnedTrust: 0.62,
                TractorLearnedTrust: 0.45,
                LearnedSteeringEta: 0.955,
                ActivePairingKey: "Tractor8R + Planter16",
                LastDisengageReason: "AutoSteer disengaged - implement GPS fix lost (> 0.3 s)",
                AcquisitionPhase: AgOpenWeb.Models.ImplementSteer.PassAcquisitionPhase.OnPass,
                LeadInReferenceOffsetM: 0.0),
            HasDedicatedImplementRollConfigured: true,
            ReceiverRemoteAddress: "192.168.5.126",
            ActiveMode: PassiveSteerGuidanceMode.TrackLine,
            UpdateCycleCount: 200,
            CyclesRollSensor: 195,
            CyclesRollBorrowed: 3,
            CyclesRollNone: 2,
            RollTransitionCount: 2,
            TotalDisengageCount: 1,
            SolverTiming: new PassiveSteerSolverTimingStats(180, 150, 10, 12, 8, 0.42, 0.38, 0.35, 0.65, 1.12, 0, 3, 5),
            AllWorkingPointResiduals: new PassiveSteerResidualStats(180, 0.032, 0.024, 0.020, 0.048, 0.110),
            OnPassWorkingPointResiduals: new PassiveSteerResidualStats(160, 0.025, 0.019, 0.018, 0.041, 0.068),
            RecentRollTransitions: new[]
            {
                new PassiveSteerRollTransition(1000, AgOpenWeb.Models.ImplementSteer.ImplementRollSource.None, AgOpenWeb.Models.ImplementSteer.ImplementRollSource.Sensor, AgOpenWeb.Models.ImplementSteer.EstimatorHealthStatus.Healthy, 0.04),
                new PassiveSteerRollTransition(2500, AgOpenWeb.Models.ImplementSteer.ImplementRollSource.Sensor, AgOpenWeb.Models.ImplementSteer.ImplementRollSource.BorrowedFromTractor, AgOpenWeb.Models.ImplementSteer.EstimatorHealthStatus.Healthy, 0.10),
            },
            RecentDisengages: new[]
            {
                new PassiveSteerDisengageEvent(3000, PassiveSteerGuidanceMode.TrackLine, "AutoSteer disengaged - implement GPS fix lost (> 0.3 s)", AgOpenWeb.Models.ImplementSteer.EstimatorHealthStatus.ImplementFixLost, AgOpenWeb.Models.ImplementSteer.ImplementRollSource.Sensor, 0.031, -0.120, 1.8, 0.0, 0.35)
            }));

        var report = AgOpenWeb.Services.ImplementSteer.PassiveImplementSteerReport.Build(svc);
        Assert.That(report, Is.Not.Null);

        var snap = DebugDumpService.Capture(
            Settings(),
            RuntimeStateCapture.From(new ApplicationState()),
            store,
            browsersSummary: "Browser (in control):\n  GPU renderer: TestGPU\n",
            passiveImplementSteerReport: report);
        using var a = ZipFile.OpenRead(DebugDumpService.WriteDump(snap, outputDirectory: _dir));
        string sysInfo = new StreamReader(a.GetEntry("system_info.txt")!.Open()).ReadToEnd();
        using var cfg = JsonDocument.Parse(new StreamReader(a.GetEntry("configuration.json")!.Open()).ReadToEnd());

        Assert.Multiple(() =>
        {
            Assert.That(sysInfo, Does.Contain("Passive implement steer:"));
            Assert.That(sysInfo, Does.Contain("Status: enabled, linkage Trailing, pairing Tractor8R + Planter16"));
            Assert.That(sysInfo, Does.Contain("Receiver: source CustomUdpPort, port 2230, connected, fixQ 4, rate 20.0 Hz, fixAge 0.05 s, remote 192.168.5.126"));
            Assert.That(sysInfo, Does.Contain("Estimator: health Healthy, valid yes, mode TrackLine, phase OnPass"));
            Assert.That(sysInfo, Does.Contain("Kinematics: wpErr -0.021 m, tractorXte 0.145 m"));
            Assert.That(sysInfo, Does.Contain("Slip & learning:"));
            Assert.That(sysInfo, Does.Contain("Terrain & roll:"));
            Assert.That(sysInfo, Does.Contain("Roll cycles: total 200, sensor 195, borrowed 3, none 2, transitions 2"));
            Assert.That(sysInfo, Does.Contain("Solver timing: solves 180 (line 150, turn 10, contour 12, rec 8)"));
            Assert.That(sysInfo, Does.Contain("WP residual (all): n 180"));
            Assert.That(sysInfo, Does.Contain("WP residual (pass): n 160"));
            Assert.That(sysInfo, Does.Contain("Disengages: total 1, lastReason AutoSteer disengaged - implement GPS fix lost (> 0.3 s)"));
            Assert.That(sysInfo, Does.Contain("Roll transitions (oldest first, last 2):"));
            Assert.That(sysInfo, Does.Contain("Disengage events (oldest first, last 1):"));

            // Display quality and Browsers still appear at the end of system_info.txt
            int psIdx = sysInfo.IndexOf("Passive implement steer:", StringComparison.Ordinal);
            int dqIdx = sysInfo.IndexOf("Display quality:", StringComparison.Ordinal);
            int brIdx = sysInfo.IndexOf("Browsers:", StringComparison.Ordinal);
            Assert.That(dqIdx, Is.GreaterThan(psIdx));
            Assert.That(brIdx, Is.GreaterThan(dqIdx));

            // configuration.json carries passive-steer Tool and Gps fields
            var tool = cfg.RootElement.GetProperty("Tool");
            Assert.That(tool.GetProperty("IsPassiveSteerEnabled").GetBoolean(), Is.True);
            Assert.That(tool.GetProperty("TankRearHitchLength").GetDouble(), Is.EqualTo(1.25));
            Assert.That(tool.GetProperty("ImplementAntennaHeight").GetDouble(), Is.EqualTo(2.4));
            Assert.That(tool.GetProperty("ImplementAntennaBehindAxle").GetDouble(), Is.EqualTo(-0.35));
            Assert.That(tool.GetProperty("ImplementAntennaOffset").GetDouble(), Is.EqualTo(0.15));
            Assert.That(tool.GetProperty("HasDedicatedImplementRoll").GetBoolean(), Is.True);
            Assert.That(tool.GetProperty("ImplementHasDualHeading").GetBoolean(), Is.True);
            Assert.That(tool.GetProperty("MaxWorkingPointErrorM").GetDouble(), Is.EqualTo(1.8));
            Assert.That(tool.GetProperty("MaxArticulationAngleDeg").GetDouble(), Is.EqualTo(48.0));

            var gps = cfg.RootElement.GetProperty("Gps");
            Assert.That(gps.GetProperty("ImplementReceiverSource").GetInt32(), Is.EqualTo(3));
            Assert.That(gps.GetProperty("ImplementReceiverPort").GetInt32(), Is.EqualTo(2230));
            Assert.That(gps.GetProperty("ImplementGpsUpdateRate").GetInt32(), Is.EqualTo(20));
        });
    }

    [Test]
    public void Passive_implement_steer_report_returns_null_when_disabled_and_unused()
    {
        var svc = Substitute.For<IPassiveImplementSteerService>();
        svc.GetDiagnosticsSnapshot().Returns(new PassiveImplementSteerDiagnostics(
            Telemetry: default,
            HasDedicatedImplementRollConfigured: false,
            ReceiverRemoteAddress: null,
            ActiveMode: PassiveSteerGuidanceMode.None,
            UpdateCycleCount: 0,
            CyclesRollSensor: 0,
            CyclesRollBorrowed: 0,
            CyclesRollNone: 0,
            RollTransitionCount: 0,
            TotalDisengageCount: 0,
            SolverTiming: default,
            AllWorkingPointResiduals: default,
            OnPassWorkingPointResiduals: default,
            RecentRollTransitions: Array.Empty<PassiveSteerRollTransition>(),
            RecentDisengages: Array.Empty<PassiveSteerDisengageEvent>()));

        Assert.That(AgOpenWeb.Services.ImplementSteer.PassiveImplementSteerReport.Build(null), Is.Null);
        Assert.That(AgOpenWeb.Services.ImplementSteer.PassiveImplementSteerReport.Build(svc), Is.Null);
    }
}
