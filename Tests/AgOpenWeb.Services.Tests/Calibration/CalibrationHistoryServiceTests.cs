// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Calibration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Calibration;

/// <summary>Each vehicle profile's calibration history on the disk and in the bug report (fork only).</summary>
[TestFixture]
public class CalibrationHistoryServiceTests
{
    private string _dir = null!;
    private ConfigurationStore _store = null!;
    private IConfigurationService _config = null!;
    private CalibrationHistoryService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-calibrations-" + Guid.NewGuid().ToString("N"));
        _store = new ConfigurationStore { ActiveVehicleProfileName = "Puma" };
        _store.Calibrations.Clock = () => new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);
        _config = Substitute.For<IConfigurationService>();
        _config.Store.Returns(_store);
        _service = new CalibrationHistoryService(_store, new InlineUiDispatcher(), _config, folder: _dir);
        _service.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _service.Stop();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static CalibrationRecord Locks(double right, double left) =>
        new CalibrationRecord(CalibrationKinds.MaxSteeringAngle, CalibrationOutcomes.Set, "locks")
            .Value("rightDeg", right).Value("leftDeg", left);

    [Test]
    public void Each_record_is_one_line_of_the_vehicles_file_as_it_comes()
    {
        _store.Calibrations.Add(Locks(36, -34));
        _store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Stopped, "Stopped.")
            .Row("wheelSpeed", new[] { "pwm", "rightDegS", "leftDegS" }, 80, 12.5, double.NaN));

        var lines = File.ReadAllLines(Path.Combine(_dir, "Puma.jsonl"));
        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines[0], Does.Contain("\"kind\":\"maxSteeringAngle\"").And.Contain("\"rightDeg\":36").And.Contain("2026-12-01T10:30:00"));
        var back = CalibrationHistoryService.FromLine(lines[1])!;
        Assert.That(back.Tables["wheelSpeed"].Rows[0][2], Is.NaN, "a value not measured reads back as not measured");
    }

    [Test]
    public void Another_vehicle_profile_gets_its_own_history_and_the_first_is_kept()
    {
        _store.Calibrations.Add(Locks(36, -34));

        _store.ActiveVehicleProfileName = "Maxxum";
        Assert.That(_store.Calibrations.Records, Is.Empty);
        _store.Calibrations.Add(Locks(40, -38));

        _store.ActiveVehicleProfileName = "Puma";
        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
        Assert.That(File.Exists(Path.Combine(_dir, "Maxxum.jsonl")), Is.True);
    }

    [Test]
    public void A_line_cut_short_is_left_out_and_the_rest_read()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "Maxxum.jsonl"),
            CalibrationHistoryService.ToLine(Locks(40, -38)) + "\n{\"kind\":\"cpdCirc\n");

        _store.ActiveVehicleProfileName = "Maxxum";

        Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_renamed_vehicle_profile_takes_its_history_with_it()
    {
        _store.Calibrations.Add(Locks(36, -34));

        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));

        Assert.That(File.Exists(Path.Combine(_dir, "Puma.jsonl")), Is.False);
        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
    }

    [Test]
    public void A_renamed_vehicle_profile_by_case_alone_keeps_its_history()
    {
        // Sourcery on fork #422: on a disk that ignores case (Windows, macOS) "Puma" and "puma" are one file, which was
        // added to itself and deleted. The move now takes the history out of the old name's way first.
        _store.Calibrations.Add(Locks(36, -34));

        _store.ActiveVehicleProfileName = "puma";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "puma"));

        Assert.That(Directory.GetFiles(_dir).Select(Path.GetFileName), Is.EqualTo(new[] { "puma.jsonl" }));
        Assert.That(File.ReadAllLines(Path.Combine(_dir, "puma.jsonl")), Has.Length.EqualTo(1));
        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
    }

    [Test]
    public void A_history_already_under_the_new_name_is_merged_in_time_order()
    {
        // Sourcery on fork #422: the old history was added after the one under the new name, so the newest record
        // could be read as an older one.
        Directory.CreateDirectory(_dir);
        var later = Locks(40, -38);
        later.When = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero);
        later.Vehicle = "Puma 2";
        File.WriteAllText(Path.Combine(_dir, "Puma 2.jsonl"), CalibrationHistoryService.ToLine(later) + "\n");
        _store.Calibrations.Add(Locks(36, -34)); // 10:30

        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));

        Assert.That(_store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 40 }));
        Assert.That(_store.Calibrations.Latest(CalibrationKinds.MaxSteeringAngle)!.Get("rightDeg"), Is.EqualTo(40));
        Assert.That(Directory.GetFiles(_dir).Select(Path.GetFileName), Is.EqualTo(new[] { "Puma 2.jsonl" }));
    }

    [Test]
    public void A_rename_the_disk_refuses_is_read_from_both_files_and_made_with_the_next_record()
    {
        // Sourcery on fork #422: a move that failed left the renamed profile with no history.
        _store.Calibrations.Add(Locks(36, -34));
        string blocker = Path.Combine(_dir, "Puma 2.jsonl.moving");
        Directory.CreateDirectory(blocker); // the disk refuses the move's first step

        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));

        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36), "read from the old name's file");
        Assert.That(_service.Report(), Does.Contain("Not moved yet with a rename: Puma -> Puma 2"));

        Directory.Delete(blocker);
        _store.Calibrations.Add(Locks(40, -38));

        Assert.That(File.Exists(Path.Combine(_dir, "Puma.jsonl")), Is.False);
        var lines = File.ReadAllLines(Path.Combine(_dir, "Puma 2.jsonl"));
        Assert.That(lines.Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 40 }));
        Assert.That(_service.Report(), Does.Not.Contain("Not moved yet"));
    }

    [Test]
    public void A_move_left_half_way_is_finished_at_the_next_start()
    {
        _service.Stop();
        Directory.CreateDirectory(_dir);
        var older = Locks(30, -30);
        older.When = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(_dir, "Puma.jsonl.moving"), CalibrationHistoryService.ToLine(older) + "\n");
        var newer = Locks(36, -34);
        newer.When = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(_dir, "Puma.jsonl"), CalibrationHistoryService.ToLine(newer) + "\n");

        _service.Start();

        Assert.That(Directory.GetFiles(_dir).Select(Path.GetFileName), Is.EqualTo(new[] { "Puma.jsonl" }));
        Assert.That(_store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 30, 36 }));
    }

    [Test]
    public void A_run_s_record_kept_as_its_profile_is_renamed_goes_with_the_history()
    {
        // A line tune run names the vehicle it started on, and a rename ends it (the profile name changes before the
        // rename is told): its record is written under the old name, then moved with the rest.
        _store.Calibrations.Add(Locks(36, -34));
        _store.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConfigurationStore.ActiveVehicleProfileName) && _store.ActiveVehicleProfileName == "Puma 2")
                _store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.LineTune, CalibrationOutcomes.Stopped, "renamed") { Vehicle = "Puma" });
        };

        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));

        Assert.That(_store.Calibrations.Latest(CalibrationKinds.LineTune)?.Summary, Is.EqualTo("renamed"));
        Assert.That(File.ReadAllLines(Path.Combine(_dir, "Puma 2.jsonl")), Has.Length.EqualTo(2));
    }

    [Test]
    public void Two_names_never_share_a_file()
    {
        // Sourcery on fork #422: "A:B" and "A_B" both wrote A_B.jsonl, one history for two vehicles.
        _store.ActiveVehicleProfileName = "A:B";
        _store.Calibrations.Add(Locks(36, -34));
        _store.ActiveVehicleProfileName = "A_B";
        _store.Calibrations.Add(Locks(40, -38));
        _store.ActiveVehicleProfileName = "A:B";

        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
        Assert.That(File.Exists(Path.Combine(_dir, "A%3AB.jsonl")), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(CalibrationHistoryService.SafeName("Puma 180"), Is.EqualTo("Puma 180"), "an ordinary name is itself");
            Assert.That(CalibrationHistoryService.SafeName("Puma/7"), Is.EqualTo("Puma%2F7"));
            Assert.That(CalibrationHistoryService.SafeName("50%"), Is.EqualTo("50%25"));
            Assert.That(CalibrationHistoryService.SafeName(""), Is.EqualTo("%"));
            Assert.That(CalibrationHistoryService.SafeName(".."), Is.EqualTo("%2E%2E"));
            Assert.That(CalibrationHistoryService.SafeName(" Puma"), Is.Not.EqualTo(CalibrationHistoryService.SafeName("Puma")));
            foreach (var name in new[] { "A:B", "A_B", "50%", "", "..", " Puma.", "Puma/7", "A%3AB" })
                Assert.That(CalibrationHistoryService.NameOf(CalibrationHistoryService.SafeName(name)), Is.EqualTo(name));
        });
    }

    [Test]
    public void A_record_the_disk_refused_is_written_before_the_next_and_kept_meanwhile()
    {
        // Sourcery on fork #422: it was kept in memory only, and lost at the next vehicle profile.
        string blocker = Path.Combine(_dir, "Puma.jsonl");
        Directory.CreateDirectory(blocker); // the disk refuses the Puma's file
        _store.Calibrations.Add(Locks(36, -34));
        Assert.That(_service.LastWriteError, Is.Not.Null);

        _store.ActiveVehicleProfileName = "Maxxum";
        _store.ActiveVehicleProfileName = "Puma";
        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36), "still the Puma's");
        Assert.That(_service.Report(), Does.Contain("Not written to the disk yet: 1"));

        Directory.Delete(blocker);
        _store.Calibrations.Add(Locks(40, -38));

        var lines = File.ReadAllLines(blocker);
        Assert.That(lines.Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 40 }));
        Assert.That(_service.LastWriteError, Is.Null);
        Assert.That(_service.Unwritten, Is.Empty);
    }

    [Test]
    public void Only_the_newest_records_are_read_and_the_report_counts_them_all()
    {
        // Sourcery on fork #422: a long history was read whole, and the report counted only those in memory.
        Directory.CreateDirectory(_dir);
        File.WriteAllLines(Path.Combine(_dir, "Maxxum.jsonl"), Enumerable.Range(0, CalibrationLog.Kept + 100).Select(i =>
            CalibrationHistoryService.ToLine(new CalibrationRecord(CalibrationKinds.WasZero, CalibrationOutcomes.Set,
                i.ToString(System.Globalization.CultureInfo.InvariantCulture)))));

        _store.ActiveVehicleProfileName = "Maxxum";

        Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(CalibrationLog.Kept));
        Assert.That(_store.Calibrations.Records[0].Summary, Is.EqualTo("100"));
        Assert.That(_service.Report(), Does.StartWith("Calibrations measured on the vehicle profile \"Maxxum\": 600 "));
        _store.Calibrations.Add(Locks(40, -38));
        Assert.That(_service.Report(), Does.StartWith("Calibrations measured on the vehicle profile \"Maxxum\": 601 "));
    }

    [Test]
    public void The_bug_report_lists_every_value_newest_first_and_the_other_vehicles()
    {
        _store.ActiveVehicleProfileName = "Maxxum";
        _store.Calibrations.Add(Locks(40, -38));
        _store.ActiveVehicleProfileName = "Puma";
        _store.Calibrations.Add(Locks(36, -34));
        _store.Calibrations.Add(new CalibrationRecord(CalibrationKinds.TuneSteering, CalibrationOutcomes.Found, "Found Max Limit 90.")
            .Row("gains", new[] { "kp", "settleS" }, 40, 0.42).Note("first movement right: PWM 31"));

        string report = _service.Report();

        Assert.Multiple(() =>
        {
            Assert.That(report, Does.StartWith("Calibrations measured on the vehicle profile \"Puma\": 2 (file Calibrations/Puma.jsonl)."));
            Assert.That(report, Does.Contain("Other vehicle profiles with a calibration history: Maxxum"));
            Assert.That(report.IndexOf("Tune the Wheel Response: found", StringComparison.Ordinal),
                Is.LessThan(report.IndexOf("Maximum Steering Angle: set", StringComparison.Ordinal)), "newest first");
            Assert.That(report, Does.Contain("2026-12-01 10:30:00 UTC"));
            Assert.That(report, Does.Contain("rightDeg 36, leftDeg -34"));
            Assert.That(report, Does.Contain("gains: kp | settleS\n    40 | 0.42"));
            Assert.That(report, Does.Contain("· first movement right: PWM 31"));
        });
    }

    [Test]
    public void After_stop_nothing_more_is_written_until_the_next_start()
    {
        // Sourcery on fork #422: a run that ended after the backend's stop was kept in memory only. On Android and iOS
        // the process outlives the backend, and the next one writes it.
        _service.Stop();
        _store.Calibrations.Add(Locks(36, -34));
        Assert.That(File.Exists(Path.Combine(_dir, "Puma.jsonl")), Is.False);

        _service.Start();

        Assert.That(File.ReadAllLines(Path.Combine(_dir, "Puma.jsonl")), Has.Length.EqualTo(1));
        Assert.That(_store.Calibrations.Records, Has.Count.EqualTo(1), "read once, not twice");
    }

    // ── Sourcery on fork #492 ──

    [Test]
    public void A_record_cut_short_on_the_disk_is_left_as_a_line_of_its_own()
    {
        // A write that failed part way left the start of a record with no line's end; the record written again after
        // it made one line of the two, which reads as nothing.
        Directory.CreateDirectory(_dir);
        string file = Path.Combine(_dir, "Puma.jsonl");
        string whole = CalibrationHistoryService.ToLine(Locks(30, -30));
        File.WriteAllText(file, whole + "\n" + whole[..20]);

        _store.Calibrations.Add(Locks(36, -34));

        var lines = File.ReadAllLines(file);
        Assert.That(lines, Has.Length.EqualTo(3));
        Assert.That(lines[1], Is.EqualTo(whole[..20]), "the part, left alone");
        Assert.That(_service.Read("Puma").Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 30, 36 }));
    }

    [Test]
    public void A_rename_the_disk_refused_is_made_after_a_restart()
    {
        // The rename was kept in memory only: a restart before it was made left the renamed profile with no history.
        _store.Calibrations.Add(Locks(36, -34));
        string blocker = Path.Combine(_dir, "Puma 2.jsonl.moving");
        Directory.CreateDirectory(blocker);
        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));
        Assert.That(File.Exists(Path.Combine(_dir, CalibrationHistoryService.RenamesFileName)), Is.True);
        _service.Stop();

        // The next start, the disk still refusing: read from the old name's file.
        var (store, service) = Restart("Puma 2");
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
        service.Stop();

        // And once it takes it, the history is moved.
        Directory.Delete(blocker);
        (store, service) = Restart("Puma 2");
        Assert.Multiple(() =>
        {
            Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
            Assert.That(File.Exists(Path.Combine(_dir, "Puma.jsonl")), Is.False);
            Assert.That(File.ReadAllLines(Path.Combine(_dir, "Puma 2.jsonl")), Has.Length.EqualTo(1));
            Assert.That(File.Exists(Path.Combine(_dir, CalibrationHistoryService.RenamesFileName)), Is.False);
        });
        service.Stop();
    }

    [Test]
    public void What_a_backend_could_not_write_is_written_by_the_next_backends_service()
    {
        // On Android and iOS the process outlives the backend, and each backend has a store of its own: a record the
        // disk refused, or one added after the stop, was lost with the first store.
        string blocker = Path.Combine(_dir, "Puma.jsonl");
        Directory.CreateDirectory(blocker);
        _store.Calibrations.Add(Locks(36, -34));
        _service.Stop();
        _store.Calibrations.Add(Locks(38, -36)); // a run that ended as the backend stopped
        Directory.Delete(blocker);

        var (store, service) = Restart("Puma");

        Assert.That(File.ReadAllLines(blocker).Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")),
            Is.EqualTo(new double?[] { 36, 38 }));
        Assert.That(store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 38 }));
        Assert.That(service.Unwritten, Is.Empty);
        service.Stop();
    }

    [Test]
    public void Every_record_the_disk_refused_is_kept_until_it_is_written()
    {
        // At most 500 were kept, the oldest let go.
        string blocker = Path.Combine(_dir, "Puma.jsonl");
        Directory.CreateDirectory(blocker);
        for (int i = 0; i < CalibrationLog.Kept + 10; i++)
            _store.Calibrations.Add(Locks(i, -i));
        Assert.That(_service.Unwritten, Has.Count.EqualTo(CalibrationLog.Kept + 10));

        Directory.Delete(blocker);
        _store.Calibrations.Add(Locks(36, -34));

        var lines = File.ReadAllLines(blocker);
        Assert.That(lines, Has.Length.EqualTo(CalibrationLog.Kept + 11));
        Assert.That(CalibrationHistoryService.FromLine(lines[0])!.Get("rightDeg"), Is.EqualTo(0));
    }

    [Test]
    public void A_rename_takes_the_records_not_written_yet_with_it()
    {
        string blocker = Path.Combine(_dir, "Puma.jsonl");
        Directory.CreateDirectory(blocker);
        _store.Calibrations.Add(Locks(36, -34));

        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));
        _store.Calibrations.Add(Locks(40, -38));

        var lines = File.ReadAllLines(Path.Combine(_dir, "Puma 2.jsonl"));
        Assert.That(lines.Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 40 }));
    }

    [Test]
    public void A_record_in_two_files_is_read_once()
    {
        // A merge put the old name's records under the new name and could not delete the old file: both were read.
        _service.Stop();
        Directory.CreateDirectory(_dir);
        var older = Locks(30, -30);
        older.When = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        var newer = Locks(36, -34);
        newer.When = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(_dir, "Puma 2.jsonl"),
            CalibrationHistoryService.ToLine(older) + "\n" + CalibrationHistoryService.ToLine(newer) + "\n");
        File.WriteAllText(Path.Combine(_dir, "Puma.jsonl"), CalibrationHistoryService.ToLine(older) + "\n");
        File.WriteAllText(Path.Combine(_dir, CalibrationHistoryService.RenamesFileName), "[{\"old\":\"Puma\",\"new\":\"Puma 2\"}]");
        Directory.CreateDirectory(Path.Combine(_dir, "Puma 2.jsonl.moving")); // the move still refused

        var (store, service) = Restart("Puma 2");

        Assert.That(store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 30, 36 }));
        Assert.That(service.Report(), Does.StartWith("Calibrations measured on the vehicle profile \"Puma 2\": 2 "));
        service.Stop();
    }

    [Test]
    public void A_history_kept_under_the_first_builds_name_is_read_and_moved_where_it_is_certainly_this_vehicles()
    {
        // The first build (1 Dec 2026) named the file by the profile's name with what a file name can't hold as "_";
        // since 4 Dec a "%" is written %25, so "50%"'s history was no longer found.
        _service.Stop();
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "50%.jsonl"), CalibrationHistoryService.ToLine(Locks(36, -34)) + "\n");
        File.WriteAllText(Path.Combine(_dir, "A%3AB.jsonl"), CalibrationHistoryService.ToLine(Locks(40, -38)) + "\n");

        var (store, service) = Restart("50%");
        Assert.Multiple(() =>
        {
            Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
            Assert.That(File.Exists(Path.Combine(_dir, "50%25.jsonl")), Is.True);
            Assert.That(File.Exists(Path.Combine(_dir, "50%.jsonl")), Is.False);
        });

        // "A%3AB" kept its own name then, and A%3AB.jsonl is "A:B"'s now: whose it is can't be told, it is left alone.
        store.ActiveVehicleProfileName = "A%3AB";
        Assert.That(store.Calibrations.Records, Is.Empty);
        store.ActiveVehicleProfileName = "A:B";
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(40));
        service.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(CalibrationHistoryService.FirstNameFile(_dir, "Puma 180"), Is.Null, "the same name then and now");
            Assert.That(CalibrationHistoryService.FirstNameFile(_dir, "Puma:7"), Is.Null, "the first build made it Puma_7, maybe another's");
            Assert.That(CalibrationHistoryService.FirstNameFile(_dir, " Puma"), Is.Null, "trimmed then: Puma's");
            Assert.That(CalibrationHistoryService.FirstNameFile(_dir, "Puma."), Is.EqualTo(Path.Combine(_dir, "Puma..jsonl")));
        });
    }

    // ── Sourcery on fork #530 ──

    [Test]
    public void A_line_repeated_in_one_file_is_as_many_records()
    {
        // A line read before was left out, in the same file too: two readings the same to the last digit were one.
        _service.Stop();
        Directory.CreateDirectory(_dir);
        string twice = CalibrationHistoryService.ToLine(Locks(36, -34)) + "\n";
        string other = CalibrationHistoryService.ToLine(Locks(40, -38)) + "\n";
        File.WriteAllText(Path.Combine(_dir, "Puma.jsonl"), twice + twice + other);
        File.WriteAllText(Path.Combine(_dir, "Puma 2.jsonl"), twice); // a profile of that name deleted: one of them

        var (store, service) = Restart("Puma");
        Assert.That(store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 36, 40 }));
        Assert.That(service.Report(), Does.StartWith("Calibrations measured on the vehicle profile \"Puma\": 3 "));

        // Read from two files (a rename not made yet), Puma 2's one is one of Puma's two, and they are still two.
        string blocker = Path.Combine(_dir, "Puma 2.jsonl.moving");
        Directory.CreateDirectory(blocker);
        store.ActiveVehicleProfileName = "Puma 2";
        _restartConfig.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_restartConfig, new VehicleProfileRename("Puma", "Puma 2"));
        Assert.That(store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 36, 40 }));
        Assert.That(service.Report(), Does.StartWith("Calibrations measured on the vehicle profile \"Puma 2\": 3 "));

        // And the merge keeps a line as often as the file that has it most.
        Directory.Delete(blocker);
        store.Calibrations.Add(Locks(44, -42));
        Assert.That(File.ReadAllLines(Path.Combine(_dir, "Puma 2.jsonl")).Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")),
            Is.EqualTo(new double?[] { 36, 36, 40, 44 }));
        service.Stop();
    }

    [Test]
    public void A_record_in_two_files_is_counted_once_wherever_in_them_it_is()
    {
        // Only the newest 500 lines of each file were looked at for a record read before, and every line counted: a
        // merge whose source could not be deleted, both files longer than that, and the report's total was too high.
        _service.Stop();
        Directory.CreateDirectory(_dir);
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < CalibrationLog.Kept + 100; i++)
        {
            var r = Locks(i, -i);
            r.When = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i);
            sb.Append(CalibrationHistoryService.ToLine(r)).Append('\n');
        }
        File.WriteAllText(Path.Combine(_dir, "Puma 2.jsonl"), sb.ToString());
        File.WriteAllText(Path.Combine(_dir, "Puma.jsonl"), sb.ToString());
        File.WriteAllText(Path.Combine(_dir, CalibrationHistoryService.RenamesFileName), "[{\"old\":\"Puma\",\"new\":\"Puma 2\"}]");
        Directory.CreateDirectory(Path.Combine(_dir, "Puma 2.jsonl.moving")); // the move still refused

        var (store, service) = Restart("Puma 2");

        Assert.That(store.Calibrations.Records, Has.Count.EqualTo(CalibrationLog.Kept));
        Assert.That(store.Calibrations.Records[^1].Get("rightDeg"), Is.EqualTo(CalibrationLog.Kept + 99));
        Assert.That(service.Report(), Does.StartWith(
            FormattableString.Invariant($"Calibrations measured on the vehicle profile \"Puma 2\": {CalibrationLog.Kept + 100} ")));
        service.Stop();
    }

    [Test]
    public void A_record_added_to_a_stopped_store_after_the_next_service_started_is_written_at_once()
    {
        // Handed on after the next service's start, it waited in memory for that service's next record, which may
        // never come.
        _store.Calibrations.Add(Locks(36, -34));
        _service.Stop();
        var (store, service) = Restart("Puma");

        _store.Calibrations.Add(Locks(38, -36)); // a run in the stopped backend that ended after the next one started

        string file = Path.Combine(_dir, "Puma.jsonl");
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllLines(file).Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")),
                Is.EqualTo(new double?[] { 36, 38 }));
            Assert.That(store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EqualTo(new double?[] { 36, 38 }),
                "shown with the vehicle in use's");
            Assert.That(service.Unwritten, Is.Empty);
        });

        // With no service following the folder, it waits for the next one, as before.
        service.Stop();
        _store.Calibrations.Add(Locks(40, -38));
        Assert.That(File.ReadAllLines(file), Has.Length.EqualTo(2));
        (store, service) = Restart("Puma");
        Assert.That(File.ReadAllLines(file), Has.Length.EqualTo(3));
        service.Stop();
    }

    [Test]
    public void A_history_still_under_the_first_builds_name_goes_with_a_rename()
    {
        // Its move to the name's file now refused, a rename moved only that file: the history stayed under the first
        // build's name, which the renamed profile does not read.
        _service.Stop();
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "50%.jsonl"), CalibrationHistoryService.ToLine(Locks(36, -34)) + "\n");
        Directory.CreateDirectory(Path.Combine(_dir, "50%25.jsonl.moving")); // the disk refuses the move to the name's file now
        var (store, service) = Restart("50%");
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36), "read from the first build's file");

        string blocker = Path.Combine(_dir, "Puma 3.jsonl.moving");
        Directory.CreateDirectory(blocker); // and the rename's own move
        store.ActiveVehicleProfileName = "Puma 3";
        _restartConfig.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_restartConfig, new VehicleProfileRename("50%", "Puma 3"));
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36), "read from there until the rename is made");
        Assert.That(service.Report(), Does.Contain("Not moved yet with a rename: 50% -> Puma 3"));

        Directory.Delete(blocker);
        store.Calibrations.Add(Locks(40, -38));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(_dir, "50%.jsonl")), Is.False);
            Assert.That(File.ReadAllLines(Path.Combine(_dir, "Puma 3.jsonl")).Select(l => CalibrationHistoryService.FromLine(l)!.Get("rightDeg")),
                Is.EqualTo(new double?[] { 36, 40 }));
            Assert.That(service.Report(), Does.Not.Contain("Not moved yet"));
        });
        service.Stop();
    }

    [Test]
    public void A_rename_is_kept_on_the_disk_from_before_its_history_is_moved_until_it_is()
    {
        // It was kept only once the disk had refused the move: a stop in the middle of the move found no word of it.
        _store.Calibrations.Add(Locks(36, -34));
        string renames = Path.Combine(_dir, CalibrationHistoryService.RenamesFileName);
        var deleted = new System.Collections.Generic.List<(string Path, bool Moved)>();
        _service.DeleteRenamesFile = path =>
        {
            deleted.Add((path, File.Exists(Path.Combine(_dir, "Puma 2.jsonl"))));
            File.Delete(path);
        };

        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));

        Assert.That(deleted, Is.EqualTo(new[] { (renames, true) }), "there while the history was moved, gone once it was");
        Assert.That(File.Exists(renames), Is.False);
        Assert.That(_store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
    }

    [Test]
    public void A_rename_made_whose_word_the_disk_would_not_delete_is_not_made_again_for_another_vehicle()
    {
        // The delete refused was not tried again: at the next start the rename was, and the history a new profile of
        // the old name had by then went to the renamed one.
        _store.Calibrations.Add(Locks(36, -34));
        string renames = Path.Combine(_dir, CalibrationHistoryService.RenamesFileName);
        _service.DeleteRenamesFile = _ => throw new IOException("in use by another program");
        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));
        Assert.That(File.Exists(renames), Is.True, "the disk kept it");
        Assert.That(_service.Report(), Does.Not.Contain("Not moved yet"));

        _service.DeleteRenamesFile = File.Delete;
        _store.ActiveVehicleProfileName = "Puma"; // a new profile under the old name
        _store.Calibrations.Add(Locks(40, -38));
        Assert.That(File.Exists(renames), Is.False, "tried again with the next record");
        _service.Stop();

        var (store, service) = Restart("Puma");
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(40), "the new Puma's own");
        store.ActiveVehicleProfileName = "Puma 2";
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
        service.Stop();
    }

    [Test]
    public void A_renames_file_the_disk_would_not_delete_is_tried_again_at_the_stop()
    {
        _store.Calibrations.Add(Locks(36, -34));
        string renames = Path.Combine(_dir, CalibrationHistoryService.RenamesFileName);
        _service.DeleteRenamesFile = _ => throw new IOException("in use by another program");
        _store.ActiveVehicleProfileName = "Puma 2";
        _config.VehicleProfileRenamed += Raise.Event<EventHandler<VehicleProfileRename>>(_config, new VehicleProfileRename("Puma", "Puma 2"));
        Assert.That(File.Exists(renames), Is.True);

        _service.DeleteRenamesFile = File.Delete;
        _service.Stop();

        Assert.That(File.Exists(renames), Is.False);
    }

    [Test]
    public void A_renames_file_written_aside_and_not_yet_in_its_place_is_read_at_the_next_start()
    {
        // A stop between the two steps of its write left the renames in the file written aside, which no start read.
        _store.Calibrations.Add(Locks(36, -34));
        _service.Stop();
        string renames = Path.Combine(_dir, CalibrationHistoryService.RenamesFileName);
        string aside = renames + CalibrationHistoryService.RenamesAsideExtension;
        File.WriteAllText(aside, "[{\"old\":\"Puma\",\"new\":\"Puma 2\"}]");

        var (store, service) = Restart("Puma 2");
        Assert.Multiple(() =>
        {
            Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36));
            Assert.That(File.Exists(Path.Combine(_dir, "Puma.jsonl")), Is.False);
            Assert.That(File.Exists(aside), Is.False);
            Assert.That(File.Exists(renames), Is.False);
        });
        service.Stop();

        // Written aside and whole, it is the newer one: the file has a rename made since. One cut short is not read.
        File.WriteAllText(Path.Combine(_dir, "Maxxum.jsonl"), CalibrationHistoryService.ToLine(Locks(30, -30)) + "\n");
        File.WriteAllText(renames, "[{\"old\":\"Maxxum\",\"new\":\"Puma 2\"}]");
        File.WriteAllText(aside, "[]");
        (store, service) = Restart("Puma 2");
        Assert.That(store.Calibrations.Records.Single().Get("rightDeg"), Is.EqualTo(36), "the Maxxum's is not moved in");
        Assert.That(File.Exists(aside) || File.Exists(renames), Is.False);
        service.Stop();

        File.WriteAllText(renames, "[{\"old\":\"Maxxum\",\"new\":\"Puma 2\"}]");
        File.WriteAllText(aside, "[{\"old\":\"Max");
        (store, service) = Restart("Puma 2");
        Assert.That(store.Calibrations.Records.Select(r => r.Get("rightDeg")), Is.EquivalentTo(new double?[] { 30, 36 }));
        Assert.That(File.Exists(aside) || File.Exists(renames), Is.False);
        service.Stop();

        File.WriteAllText(aside, "[{\"old\":\"Max");
        (store, service) = Restart("Puma 2");
        Assert.That(File.Exists(aside), Is.False, "one cut short and no file: cleared away");
        service.Stop();
    }

    private IConfigurationService _restartConfig = null!;

    private (ConfigurationStore Store, CalibrationHistoryService Service) Restart(string vehicle)
    {
        var store = new ConfigurationStore { ActiveVehicleProfileName = vehicle };
        store.Calibrations.Clock = _store.Calibrations.Clock;
        var config = Substitute.For<IConfigurationService>();
        config.Store.Returns(store);
        _restartConfig = config;
        var service = new CalibrationHistoryService(store, new InlineUiDispatcher(), config, folder: _dir);
        service.Start();
        return (store, service);
    }
}
