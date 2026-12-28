// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services.Logging;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The whole day's logs (fork only, <see cref="DayLogService"/>): every GPS cycle and every log line on the disk, a file
/// of each a day, and a report for Renato taking what was written since the last one sent.
/// </summary>
[TestFixture]
public class DayLogServiceTests
{
    private string _dir = null!;
    private GpsDataRecorder _recorder = null!;
    private LogStore _logs = null!;
    private ConfigurationStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "daylog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _recorder = new GpsDataRecorder();
        _logs = new LogStore();
        _store = new ConfigurationStore();
        // The extra is off by definition: switched on here, as an operator does on Fork Extras (the tests of it off
        // switch it off again).
        _store.ForkExtras.Off = ForkExtras.OffByDefault & ~ForkExtra.DayLogs;
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private DayLogService Service(long maxDay = DayLogService.DefaultMaxDayFileBytes, long maxFolder = DayLogService.DefaultMaxFolderBytes,
        long minFree = 0, long reportBytes = DayLogService.DefaultReportBytesPerKind, Func<DateTime>? now = null,
        long zipCap = DayLogService.DefaultReportZipCap) =>
        new(_recorder, _logs, _store, null, _dir, maxDay, maxFolder, minFree, reportBytes, now, zipCap);

    private void Fix(double e, int sats = 20, double hdop = 0.7, double age = 1.0, double hold = 0) =>
        _recorder.Record(new GpsCycleResult
        {
            Easting = e, Northing = 2, FixQuality = 4, Speed = 2, SatelliteCount = sats, Hdop = hdop,
            DifferentialAge = age, RtkHoldM = hold,
        });

    private void Line(string message, DateTime? at = null) =>
        _logs.Add(new LogEntry { Timestamp = at ?? DateTime.Now, Level = LogLevel.Information, Category = "Test", Message = message });

    private static string Today => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private string GpsFile(string day) => Path.Combine(_dir, DayLogService.FolderName, $"gps_{day}.csv");
    private string LogFile(string day) => Path.Combine(_dir, DayLogService.FolderName, $"log_{day}.txt");

    private static string[] Lines(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(f);
        return r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
    }

    private string Report(DayLogService s) => MeasuredReport(s);

    // A report whose day's logs are measured in the zip as they go in, as the bug report makes it; `size` says what the
    // zip holds so far (default: the stream's length).
    private string MeasuredReport(DayLogService s, Func<long, long>? size = null)
    {
        var path = Path.Combine(_dir, "report_" + Guid.NewGuid().ToString("N") + ".zip");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            s.AddToReport(zip, () => size == null ? stream.Position : size(stream.Position));
        return path;
    }

    private static void WaitFor(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            if (DateTime.UtcNow > until) Assert.Fail("Waited 10 s for " + what);
            System.Threading.Thread.Sleep(50);
        }
    }

    private int RowsInFile() => File.Exists(GpsFile(Today)) ? Lines(GpsFile(Today)).Length - 1 : 0;

    private static string Entry(string zip, string name)
    {
        using var a = ZipFile.OpenRead(zip);
        var e = a.GetEntry(name);
        if (e == null) return "";
        using var r = new StreamReader(e.Open());
        return r.ReadToEnd();
    }

    private static string[] EntryLines(string zip, string name) =>
        Entry(zip, name).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

    [Test]
    public void Every_GPS_cycle_and_every_log_line_goes_to_the_days_files()
    {
        var s = Service();
        Line("before the service");
        Fix(1, sats: 23, hdop: 0.71, age: 2.46, hold: 0.4567);
        Fix(2);
        Line("after");
        s.Pass();
        s.CloseFiles();

        var gps = Lines(GpsFile(Today));
        Assert.That(gps[0], Is.EqualTo(GpsDataRecorder.Header), "the columns of gps_data_log.csv first");
        Assert.That(gps, Has.Length.EqualTo(3));
        Assert.That(gps[1].Split(',')[1], Is.EqualTo("1.000"));
        Assert.That(gps[1].Split(',')[^4..], Is.EqualTo(new[] { "2.5", "23", "0.71", "0.457" }), "diff age, satellites, HDOP, RTK hold");
        var log = Lines(LogFile(Today));
        Assert.That(log, Has.Length.EqualTo(2), "the log from its first line, before the service was made too");
        Assert.That(log[0], Does.EndWith("[Information] Test: before the service"));
    }

    [Test]
    public void Each_record_and_line_is_written_once_over_passes()
    {
        var s = Service();
        Fix(1); Line("a");
        s.Pass();
        Fix(2); Line("b");
        s.Pass();
        s.Pass();
        s.CloseFiles();
        Assert.That(Lines(GpsFile(Today)), Has.Length.EqualTo(3));
        Assert.That(Lines(LogFile(Today)), Has.Length.EqualTo(2));
    }

    [Test]
    public void A_second_service_on_the_same_log_goes_on_from_where_the_first_stopped()
    {   // Android and iOS: the process outlives the backend, and the log store with it
        var first = Service();
        Line("a");
        first.Pass();
        first.CloseFiles();
        var second = Service();
        Line("b");
        second.Pass();
        second.CloseFiles();
        Assert.That(Lines(LogFile(Today)).Select(l => l[^1..]), Is.EqualTo(new[] { "a", "b" }));
    }

    [Test]
    public void A_line_is_written_in_the_file_of_its_own_day()
    {
        var s = Service();
        var yesterday = DateTime.Now.AddDays(-1);
        Line("late", yesterday);
        Line("early");
        s.Pass();
        s.CloseFiles();
        Assert.That(Lines(LogFile(yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Single(), Does.EndWith("late"));
        Assert.That(Lines(LogFile(Today)).Single(), Does.EndWith("early"));
    }

    [Test]
    public void Switched_off_nothing_is_written_and_what_came_meanwhile_is_passed_over()
    {
        var s = Service();
        _store.ForkExtras.Off = ForkExtra.DayLogs;
        Fix(1); Line("off");
        s.Pass();
        Assert.That(Directory.Exists(Path.Combine(_dir, DayLogService.FolderName)), Is.False);
        Assert.That(s.Describe(), Does.Contain("off"));

        _store.ForkExtras.Off = 0;
        Fix(2); Line("on");
        s.Pass();
        s.CloseFiles();
        Assert.That(Lines(GpsFile(Today)).Skip(1).Single().Split(',')[1], Is.EqualTo("2.000"));
        Assert.That(Lines(LogFile(Today)).Single(), Does.EndWith("on"));
    }

    [Test]
    public void A_days_file_begun_with_other_columns_is_left_and_the_rows_go_to_a_second()
    {
        Directory.CreateDirectory(Path.Combine(_dir, DayLogService.FolderName));
        File.WriteAllText(GpsFile(Today), "timestamp,easting\n12:00:00.000,1\n");
        var s = Service();
        Fix(3);
        s.Pass();
        s.CloseFiles();
        Assert.That(File.ReadAllText(GpsFile(Today)), Is.EqualTo("timestamp,easting\n12:00:00.000,1\n"));
        var second = Path.Combine(_dir, DayLogService.FolderName, $"gps_{Today}_2.csv");
        Assert.That(Lines(second)[0], Is.EqualTo(GpsDataRecorder.Header));
        Assert.That(Lines(second), Has.Length.EqualTo(2));
    }

    [Test]
    public void A_line_cut_when_the_app_stopped_is_ended_before_the_next()
    {
        Directory.CreateDirectory(Path.Combine(_dir, DayLogService.FolderName));
        File.WriteAllText(LogFile(Today), "[10:00:00.000] [Information] Test: whole\n[10:00:01.000] [Infor");
        var s = Service();
        Line("next");
        s.Pass();
        s.CloseFiles();
        var lines = Lines(LogFile(Today));
        Assert.That(lines, Has.Length.EqualTo(3));
        Assert.That(lines[2], Does.EndWith("Test: next"));
    }

    [Test]
    public void A_days_file_stops_at_its_size_and_says_so()
    {
        var s = Service(maxDay: 2000);
        for (int i = 0; i < 100; i++) Fix(i);
        s.Pass();
        Assert.That(s.Describe(), Does.Contain("full"));
        s.CloseFiles();
        Assert.That(new FileInfo(GpsFile(Today)).Length, Is.LessThanOrEqualTo(2000));
        Assert.That(Lines(GpsFile(Today)).Length, Is.GreaterThan(1));
    }

    [Test]
    public void The_oldest_days_are_deleted_to_keep_the_folder_under_its_size_never_today()
    {
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        var today = new DateTime(2026, 12, 7, 10, 0, 0);
        foreach (var day in new[] { "2026-12-04", "2026-12-05", "2026-12-06", "2026-12-07" })
        {
            File.WriteAllBytes(Path.Combine(folder, $"gps_{day}.csv"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(folder, $"log_{day}.txt"), new byte[1000]);
        }
        File.WriteAllText(Path.Combine(folder, DayLogService.SentFileName), "gps\tgps_2026-12-04.csv\t10\n");
        var s = Service(maxFolder: 4500, now: () => today);
        _store.ForkExtras.Off = ForkExtra.DayLogs; // only the tidy
        s.Pass();
        var left = Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.That(left, Is.EqualTo(new[] { "gps_2026-12-06.csv", "gps_2026-12-07.csv", "log_2026-12-06.txt", "log_2026-12-07.txt", "sent.txt" }));
    }

    [Test]
    public void Nothing_is_written_while_the_disk_is_nearly_full_and_it_is_counted()
    {
        var s = Service(minFree: long.MaxValue);
        Fix(1); Line("a");
        s.Pass();
        Assert.That(File.Exists(GpsFile(Today)), Is.False);
        Assert.That(s.Describe(), Does.Contain("NOT WRITING"));
        Assert.That(s.Describe(), Does.Contain("2 rows and lines not written"));
    }

    [Test]
    public void Rows_held_in_the_writers_buffer_when_the_disk_refuses_the_flush_are_counted_as_not_written()
    {   // Sourcery on fork #646: a failed flush counted one row, and the rows in the buffer with it were lost uncounted
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full")) Assert.Ignore("needs Linux's /dev/full");
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(LogFile(Today), "/dev/full"); // a disk with no room left: every write refused
        var s = Service();
        Line("a"); Line("b"); Line("c");
        s.Pass();
        s.CloseFiles();
        Assert.That(s.Describe(), Does.Contain("3 not written"), s.Describe());
    }

    [Test]
    public void A_days_file_whose_first_line_has_no_end_is_not_read_whole_and_the_rows_go_to_its_second()
    {   // a file filled with zeros by a power cut was read whole into one line to compare its columns
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        using (var f = new FileStream(GpsFile(Today), FileMode.CreateNew)) f.SetLength(64L * 1024 * 1024);
        var s = Service();
        Fix(1);
        s.Pass();
        s.CloseFiles();
        var second = Path.Combine(folder, $"gps_{Today}_2.csv");
        Assert.That(Lines(second).Skip(1).Select(r => r.Split(',')[1]), Is.EqualTo(new[] { "1.000" }));
        Assert.That(new FileInfo(GpsFile(Today)).Length, Is.EqualTo(64L * 1024 * 1024), "left as it is");
    }

    [Test]
    public void Rows_the_ring_passed_over_before_they_were_written_are_counted()
    {
        var s = Service();
        for (int i = 0; i < GpsDataRecorder.BufferSize + 25; i++) Fix(i);
        s.Pass();
        s.CloseFiles();
        Assert.That(s.Describe(), Does.Contain("25 GPS rows gone from the ring"));
        Assert.That(Lines(GpsFile(Today)), Has.Length.EqualTo(GpsDataRecorder.BufferSize + 1));
        Assert.That(Lines(GpsFile(Today))[1].Split(',')[1], Is.EqualTo("25.000"));
    }

    [Test]
    public void A_report_with_nothing_sent_yet_takes_todays_files_and_says_what_it_holds()
    {
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "log_2026-01-01.txt"), "an old day\n");
        var s = Service();
        Fix(1); Line("a");
        s.Pass();
        s.CloseFiles();
        File.AppendAllText(LogFile(Today), "[12:00:00.000] [Infor"); // a line being written: left out
        var zip = Report(s);

        Assert.That(EntryLines(zip, DayLogService.ReportFolder + $"gps_{Today}.csv"), Has.Length.EqualTo(2));
        Assert.That(EntryLines(zip, DayLogService.ReportFolder + $"log_{Today}.txt").Single(), Does.EndWith("Test: a"));
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-01-01.txt"), Is.Empty, "an older day is not today's");
        var ranges = EntryLines(zip, DayLogService.RangesEntry);
        Assert.That(ranges.Select(r => r.Split('\t')[0]), Is.EqualTo(new[] { "gps", "log" }));
        Assert.That(ranges[1].Split('\t')[3], Is.EqualTo((new FileInfo(LogFile(Today)).Length - "[12:00:00.000] [Infor".Length).ToString(CultureInfo.InvariantCulture)));
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain("gps_data_log.csv"));
    }

    [Test]
    public void A_report_sent_moves_the_next_one_on_past_what_it_held_and_the_columns_come_again()
    {
        var s = Service();
        Fix(1); Line("a");
        s.Pass();
        var first = Report(s);
        s.MarkSent(first);
        Fix(2); Line("b");
        s.Pass();
        var second = Report(s);
        s.CloseFiles();

        var gps = EntryLines(second, DayLogService.ReportFolder + $"gps_{Today}.csv");
        Assert.That(gps[0], Is.EqualTo(GpsDataRecorder.Header), "a part from further in gets the columns again");
        Assert.That(gps, Has.Length.EqualTo(2));
        Assert.That(gps[1].Split(',')[1], Is.EqualTo("2.000"));
        Assert.That(EntryLines(second, DayLogService.ReportFolder + $"log_{Today}.txt").Single(), Does.EndWith("Test: b"));
        Assert.That(File.ReadAllText(Path.Combine(_dir, DayLogService.FolderName, DayLogService.SentFileName)), Does.Contain($"gps\tgps_{Today}.csv\t"));
    }

    [Test]
    public void A_report_not_sent_moves_nothing_and_an_older_one_sent_late_moves_nothing_back()
    {
        var s = Service();
        Fix(1);
        s.Pass();
        var older = Report(s);
        Fix(2);
        s.Pass();
        var newer = Report(s);
        _ = Report(s); // made, never sent
        s.MarkSent(newer);
        s.MarkSent(older);
        Fix(3);
        s.Pass();
        var next = Report(s);
        s.CloseFiles();
        var gps = EntryLines(next, DayLogService.ReportFolder + $"gps_{Today}.csv");
        Assert.That(gps.Skip(1).Select(r => r.Split(',')[1]), Is.EqualTo(new[] { "3.000" }));
    }

    [Test]
    public void After_a_day_sent_in_part_the_next_report_takes_its_rest_and_the_later_days()
    {
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "log_2026-12-05.txt"), "one\ntwo\n");
        File.WriteAllText(Path.Combine(folder, "log_2026-12-06.txt"), "three\n");
        File.WriteAllText(Path.Combine(folder, "log_2026-12-04.txt"), "before\n");
        File.WriteAllText(Path.Combine(folder, DayLogService.SentFileName), "log\tlog_2026-12-05.txt\t4\n");
        var s = Service(now: () => new DateTime(2026, 12, 7, 9, 0, 0));
        var zip = Report(s);
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-12-05.txt"), Is.EqualTo("two\n"));
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-12-06.txt"), Is.EqualTo("three\n"));
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-12-04.txt"), Is.Empty);
    }

    [Test]
    public void A_report_takes_the_newest_of_each_kind_up_to_its_room_cut_at_a_line()
    {
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        var older = string.Concat(Enumerable.Range(0, 50).Select(i => $"old line {i:00}\n"));
        var newer = string.Concat(Enumerable.Range(0, 20).Select(i => $"new line {i:00}\n"));
        File.WriteAllText(Path.Combine(folder, "log_2026-12-06.txt"), older);
        File.WriteAllText(Path.Combine(folder, "log_2026-12-07.txt"), newer);
        File.WriteAllText(Path.Combine(folder, DayLogService.SentFileName), "log\tlog_2026-12-06.txt\t0\n");
        var s = Service(reportBytes: newer.Length + 30, now: () => new DateTime(2026, 12, 7, 9, 0, 0));
        var zip = Report(s);
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-12-07.txt"), Is.EqualTo(newer));
        var part = Entry(zip, DayLogService.ReportFolder + "log_2026-12-06.txt");
        Assert.That(part, Is.EqualTo("old line 48\nold line 49\n"), "whole lines, the newest");
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain("Left out of log"));

        s.MarkSent(zip);
        var next = Report(s);
        Assert.That(Entry(next, DayLogService.RangesEntry), Is.Empty, "what was left out is not sent later: the next starts after the newest");
    }

    [Test]
    public void The_implements_GPS_file_goes_with_the_report()
    {
        var folder = Path.Combine(_dir, AgOpenWeb.Services.Implement.ImplementGpsLog.FolderName);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"ImplementGps_{Today}.csv"), "utc,e\n1,2\n");
        var s = Service();
        var zip = Report(s);
        Assert.That(Entry(zip, DayLogService.ReportFolder + $"ImplementGps_{Today}.csv"), Is.EqualTo("utc,e\n1,2\n"));
        Assert.That(EntryLines(zip, DayLogService.RangesEntry).Single(), Does.StartWith("implement\t"));
    }

    [Test]
    public void A_ranges_line_naming_a_path_or_an_unknown_kind_moves_nothing()
    {
        var zip = Path.Combine(_dir, "bad.zip");
        using (var a = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var w = new StreamWriter(a.CreateEntry(DayLogService.RangesEntry).Open()))
            w.Write("gps\t../../x.csv\t0\t10\nother\tgps_2026-12-07.csv\t0\t10\nlog\tlog_2026-12-07.txt\t0\tabc\n");
        Service().MarkSent(zip);
        Assert.That(File.Exists(Path.Combine(_dir, DayLogService.FolderName, DayLogService.SentFileName)), Is.False);
    }

    [TestCase("gps_2026-12-07.csv", "2026-12-07")]
    [TestCase("gps_2026-12-07_2.csv", "2026-12-07")]
    [TestCase("gps_2026-12-07_x.csv", null)]
    [TestCase("gps_2026-13-07.csv", null)]
    [TestCase("gps_.csv", null)]
    [TestCase("log_2026-12-07.csv", null)]
    public void A_days_file_name(string name, string? day) =>
        Assert.That(DayLogService.DayOf(name, DayLogService.GpsPrefix, ".csv"), Is.EqualTo(day));

    [Test]
    public void The_recorder_gives_each_record_once_and_counts_those_the_ring_passed_over()
    {
        var into = new GpsDataRecorder.GpsRecord[10];
        Fix(1); Fix(2);
        Assert.That(_recorder.CopySince(0, into, out long next, out long lost), Is.EqualTo(2));
        Assert.That((next, lost), Is.EqualTo((2L, 0L)));
        Assert.That(_recorder.CopySince(next, into, out next, out _), Is.EqualTo(0));
        for (int i = 0; i < GpsDataRecorder.BufferSize + 3; i++) Fix(10 + i);
        Assert.That(_recorder.CopySince(next, into, out next, out lost), Is.EqualTo(10));
        Assert.That(lost, Is.EqualTo(3));
        Assert.That(into[0].Easting, Is.EqualTo(13));
        Assert.That(next, Is.EqualTo(2 + 3 + 10));
    }

    [Test]
    public void The_log_store_gives_each_line_once_from_both_rings_in_the_order_they_came()
    {
        var into = new List<LogEntry>();
        _logs.Add(new LogEntry { Level = LogLevel.Debug, Message = "d1" });
        _logs.Add(new LogEntry { Level = LogLevel.Information, Message = "i1" });
        _logs.Add(new LogEntry { Level = LogLevel.Debug, Message = "d2" });
        long next = _logs.CopySince(0, into, out long lost);
        Assert.That(into.Select(e => e.Message), Is.EqualTo(new[] { "d1", "i1", "d2" }));
        Assert.That((next, lost), Is.EqualTo((3L, 0L)));
        into.Clear();
        for (int i = 0; i < LogStore.MaxEntries + 5; i++) _logs.Add(new LogEntry { Level = LogLevel.Debug, Message = "x" });
        _logs.Add(new LogEntry { Level = LogLevel.Warning, Message = "w" });
        next = _logs.CopySince(next, into, out lost);
        Assert.That(lost, Is.EqualTo(5));
        Assert.That(into, Has.Count.EqualTo(LogStore.MaxEntries + 1));
        Assert.That(into[^1].Message, Is.EqualTo("w"));
        Assert.That(next, Is.EqualTo(3 + LogStore.MaxEntries + 5 + 1));
    }

    [Test]
    public void The_dumps_log_and_gps_rows_are_as_before()
    {   // the rows and lines are now written by the same code as the day's files
        Fix(1.23456, sats: 7, hdop: 1.5, age: 12.3, hold: 0);
        var row = _recorder.ExportCsv().Split('\n')[1].TrimEnd('\r').Split(',');
        Assert.That(row[1], Is.EqualTo("1.235"));
        Assert.That(row[^4..], Is.EqualTo(new[] { "12.3", "7", "1.50", "0.000" }));
        var sb = new StringBuilder();
        new LogEntry { Timestamp = new DateTime(2026, 12, 7, 9, 8, 7, 6), Level = LogLevel.Warning, Category = "C", Message = "m" }.AppendTo(sb);
        Assert.That(sb.ToString(), Is.EqualTo("[09:08:07.006] [Warning] C: m"));
    }

    // ---- After Sourcery's review of fork #645 ----

    [Test]
    public void The_GPS_cycles_before_the_service_was_made_are_written_too()
    {   // the pipeline can run its first cycles before the backend makes this service
        Fix(1);
        Fix(2);
        var s = Service();
        Fix(3);
        s.Pass();
        s.CloseFiles();
        Assert.That(Lines(GpsFile(Today)).Skip(1).Select(r => r.Split(',')[1]), Is.EqualTo(new[] { "1.000", "2.000", "3.000" }));
    }

    [Test]
    public void A_second_service_on_the_same_recorder_goes_on_from_where_the_first_stopped()
    {   // Android and iOS: the process outlives the backend, and the recorder (GpsDataRecorder.Instance) with it
        var first = Service();
        Fix(1);
        first.Pass();
        first.CloseFiles();
        var second = Service();
        Fix(2);
        second.Pass();
        second.CloseFiles();
        Assert.That(Lines(GpsFile(Today)).Skip(1).Select(r => r.Split(',')[1]), Is.EqualTo(new[] { "1.000", "2.000" }));
    }

    [Test]
    public void A_writer_started_while_another_writes_the_same_files_waits_for_it_to_end()
    {   // a stop waits 2 s for its writer; one the disk held up longer went on beside the next backend's
        var first = Service();
        first.Start();
        var second = Service();
        second.Start();
        Fix(1);
        WaitFor(() => RowsInFile() >= 1, "the first writer's row");
        int firstsPasses = first.PassesMade;
        WaitFor(() => first.PassesMade >= firstsPasses + 2, "two more passes of the first writer");
        Assert.That(second.PassesMade, Is.Zero,
            "the second writer made no pass while the first one wrote (beside it, it made one a second)");
        Assert.That(second.WriterEnded, Is.False);
        first.Stop();
        Assert.That(first.WriterEnded, Is.True);
        Fix(2);
        WaitFor(() => RowsInFile() >= 2, "the second writer's row");
        Assert.That(second.PassesMade, Is.GreaterThan(0));
        second.Stop();
        Assert.That(Lines(GpsFile(Today)).Skip(1).Select(r => r.Split(',')[1]), Is.EqualTo(new[] { "1.000", "2.000" }),
            "each row once: the second writer started after the first ended, from where it got to");
    }

    [Test]
    public void A_service_started_again_after_its_stop_writes_again()
    {
        var s = Service();
        s.Start();
        s.Stop();
        s.Start();
        Fix(1);
        WaitFor(() => RowsInFile() >= 1, "the row");
        s.Stop();
        Assert.That(RowsInFile(), Is.EqualTo(1));
    }

    [Test]
    public void A_days_tenth_file_comes_after_its_second_in_the_report_and_in_what_was_sent()
    {   // by name, gps_..._10.csv came before gps_..._2.csv: the sent mark passed the tenth unsent, or went back
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        string day = "2026-12-07";
        File.WriteAllText(Path.Combine(folder, $"log_{day}_2.txt"), "second\n");
        File.WriteAllText(Path.Combine(folder, $"log_{day}_10.txt"), "tenth\n");
        File.WriteAllText(Path.Combine(folder, DayLogService.SentFileName), $"log\tlog_{day}_2.txt\t7\n");
        var s = Service(now: () => new DateTime(2026, 12, 7, 9, 0, 0));
        var zip = Report(s);
        Assert.That(Entry(zip, DayLogService.ReportFolder + $"log_{day}_10.txt"), Is.EqualTo("tenth\n"));
        Assert.That(Entry(zip, DayLogService.ReportFolder + $"log_{day}_2.txt"), Is.Empty);
        s.MarkSent(zip);
        Assert.That(File.ReadAllText(Path.Combine(folder, DayLogService.SentFileName)), Is.EqualTo($"log\tlog_{day}_10.txt\t6\n"));
        Assert.That(DayLogService.Place($"log_{day}_10.txt", "log_", ".txt"), Is.EqualTo((day, 10L)));
        Assert.That(DayLogService.Place($"log_{day}.txt", "log_", ".txt"), Is.EqualTo((day, 1L)));
    }

    [Test]
    public void A_file_that_cannot_be_read_waits_with_the_ones_after_it_for_the_next_report()
    {   // skipped, a later file sent moved the mark past it for good
        Assume.That(!OperatingSystem.IsWindows(), "a link to nothing stands for a file that can't be read");
        var folder = Path.Combine(_dir, DayLogService.FolderName);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "log_2026-12-05.txt"), "fifth\n");
        File.CreateSymbolicLink(Path.Combine(folder, "log_2026-12-06.txt"), Path.Combine(folder, "gone.txt"));
        File.WriteAllText(Path.Combine(folder, "log_2026-12-07.txt"), "seventh\n");
        File.WriteAllText(Path.Combine(folder, DayLogService.SentFileName), "log\tlog_2026-12-04.txt\t3\n");
        var s = Service(now: () => new DateTime(2026, 12, 7, 9, 0, 0));
        var zip = Report(s);
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-12-05.txt"), Is.EqualTo("fifth\n"));
        Assert.That(Entry(zip, DayLogService.ReportFolder + "log_2026-12-07.txt"), Is.Empty, "not past the file not read");
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain("Could not read log_2026-12-06.txt"));
        s.MarkSent(zip);

        File.Delete(Path.Combine(folder, "log_2026-12-06.txt"));
        File.WriteAllText(Path.Combine(folder, "log_2026-12-06.txt"), "sixth\n");
        var next = Report(s);
        Assert.That(Entry(next, DayLogService.ReportFolder + "log_2026-12-06.txt"), Is.EqualTo("sixth\n"));
        Assert.That(Entry(next, DayLogService.ReportFolder + "log_2026-12-07.txt"), Is.EqualTo("seventh\n"));
    }

    [Test]
    public void The_days_logs_take_only_the_room_the_zip_has_left_the_newest_kept()
    {   // the service takes 50 MB and refuses more: day's logs near their room with a big dump went over it
        var s = Service(zipCap: 64 * 1024 + 60 * 1024);
        for (int pass = 0; pass < 8; pass++)
        {
            for (int i = 0; i < 500; i++) Fix(pass * 500 + i);
            s.Pass();
        }
        s.CloseFiles();
        long whole = new FileInfo(GpsFile(Today)).Length;
        var zip = MeasuredReport(s);
        Assert.That(new FileInfo(zip).Length, Is.LessThan(64 * 1024 + 60 * 1024));
        var range = Entry(zip, DayLogService.RangesEntry).Split('\n')[0].Split('\t');
        Assert.That(range[0], Is.EqualTo("gps"));
        Assert.That(long.Parse(range[2], CultureInfo.InvariantCulture), Is.GreaterThan(0), "the newest rows, not the whole day");
        Assert.That(long.Parse(range[3], CultureInfo.InvariantCulture), Is.EqualTo(whole));
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain("Left out of gps"));
        Assert.That(EntryLines(zip, DayLogService.ReportFolder + $"gps_{Today}.csv").Last().Split(',')[1], Is.EqualTo("3999.000"));
    }

    [Test]
    public void A_part_that_would_take_the_zip_past_its_cap_waits_for_the_next_report()
    {   // the zip's own count is looked at before each part: an estimate under the real size never takes it over
        var s = Service();
        Fix(1); Line("a");
        s.Pass();
        s.CloseFiles();
        int asked = 0;
        var zip = MeasuredReport(s, at => asked++ == 0 ? at : DayLogService.DefaultReportZipCap);
        Assert.That(Entry(zip, DayLogService.RangesEntry), Is.Empty);
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain("Not in this report for its size: gps"));
        s.MarkSent(zip);
        var next = Report(s);
        Assert.That(EntryLines(next, DayLogService.ReportFolder + $"gps_{Today}.csv").Skip(1).Single().Split(',')[1], Is.EqualTo("1.000"));
    }
    [Test]
    public void A_part_that_packs_worse_than_taken_ends_at_a_line_where_the_zip_reached_its_cap()
    {   // the zip's own size is looked at while a part is written too: an estimate under the real packing never takes
        // the report far past the cap, and the rest of the part goes in the next report (Sourcery on fork #646)
        const long cap = 2L * 1024 * 1024;
        Directory.CreateDirectory(Path.Combine(_dir, DayLogService.FolderName));
        var rnd = new Random(11);
        var text = new System.Text.StringBuilder();
        while (text.Length < 8 * 1024 * 1024)
            text.Append("[12:00:00.000] [Debug] Test: ").Append(rnd.NextInt64().ToString("x16", CultureInfo.InvariantCulture))
                .Append(rnd.NextInt64().ToString("x16", CultureInfo.InvariantCulture)).Append('\n');
        File.WriteAllText(LogFile(Today), text.ToString());
        var s = Service(zipCap: cap);
        var zip = MeasuredReport(s);
        Assert.That(new FileInfo(zip).Length, Is.LessThanOrEqualTo(cap), "never past the cap");
        var range = Entry(zip, DayLogService.RangesEntry).Split('\n')[0].Split('\t');
        long end = long.Parse(range[3], CultureInfo.InvariantCulture);
        Assert.That(range[0], Is.EqualTo("log"));
        Assert.That(end, Is.LessThan(text.Length).And.GreaterThan(cap / 2));
        var first = Entry(zip, DayLogService.ReportFolder + $"log_{Today}.txt");
        Assert.That(first.Length, Is.EqualTo(end));
        Assert.That(first, Does.EndWith("\n"), "ended at a line");
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain($"Not in this report for its size: log from log_{Today}.txt byte {end}"));
        s.MarkSent(zip);
        var next = Report(Service());
        Assert.That(first + Entry(next, DayLogService.ReportFolder + $"log_{Today}.txt"), Is.EqualTo(text.ToString()),
            "the next report goes on where this one ended");
    }

    // Lines of random base64: six bits a character, so no deflate packs them under 75 %, where the log is taken to pack to
    // 15 %. Lines of random hex behind a log line's prefix packed to 55 % here and to under 42 % on the CI runner (another
    // zlib), and a whole part the test needs left out fitted there.
    private static string RandomLines(Random rnd, int bytes)
    {
        var text = new System.Text.StringBuilder();
        var line = new byte[48];
        while (text.Length < bytes)
        {
            rnd.NextBytes(line);
            text.Append(Convert.ToBase64String(line)).Append('\n');
        }
        return text.ToString();
    }

    [Test]
    public void A_short_part_that_packs_worse_than_taken_never_takes_the_zip_past_its_cap()
    {   // under 1 MB the zip was never looked at while the part was written, nor after its last read (Sourcery on fork #646)
        const long cap = 256 * 1024;
        Directory.CreateDirectory(Path.Combine(_dir, DayLogService.FolderName));
        string text = RandomLines(new Random(12), 600 * 1024);
        File.WriteAllText(LogFile(Today), text);
        var zip = MeasuredReport(Service(zipCap: cap));
        Assert.That(new FileInfo(zip).Length, Is.LessThanOrEqualTo(cap));
        long end = long.Parse(Entry(zip, DayLogService.RangesEntry).Split('\n')[0].Split('\t')[3], CultureInfo.InvariantCulture);
        Assert.That(end, Is.LessThan(text.Length).And.GreaterThan(cap / 2));
        var first = Entry(zip, DayLogService.ReportFolder + $"log_{Today}.txt");
        Assert.That(first, Has.Length.EqualTo(end).And.EndsWith("\n"));
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain($"Not in this report for its size: log from log_{Today}.txt byte {end}"));
        Service().MarkSent(zip);
        var next = Report(Service());
        Assert.That(first + Entry(next, DayLogService.ReportFolder + $"log_{Today}.txt"), Is.EqualTo(text));
    }

    [Test]
    public void A_line_longer_than_the_room_left_waits_for_the_next_report()
    {   // the line being written was run on to its end past the cap (Sourcery on fork #646)
        const long cap = 256 * 1024;
        Directory.CreateDirectory(Path.Combine(_dir, DayLogService.FolderName));
        var rnd = new Random(13);
        string before = RandomLines(rnd, 20 * 1024);
        string longLine = string.Concat(Enumerable.Range(0, 30 * 1024).Select(_ => rnd.NextInt64().ToString("x16", CultureInfo.InvariantCulture))) + "\n";
        string after = RandomLines(rnd, 20 * 1024);
        File.WriteAllText(LogFile(Today), before + longLine + after);
        var zip = MeasuredReport(Service(zipCap: cap));
        Assert.That(new FileInfo(zip).Length, Is.LessThanOrEqualTo(cap));
        Assert.That(Entry(zip, DayLogService.ReportFolder + $"log_{Today}.txt"), Is.EqualTo(before), "up to the line that does not fit");
        Assert.That(Entry(zip, DayLogService.ReadmeEntry), Does.Contain($"byte {before.Length}"));
        Service().MarkSent(zip);
        var next = Report(Service());
        Assert.That(Entry(next, DayLogService.ReportFolder + $"log_{Today}.txt"), Is.EqualTo(longLine + after), "the next report takes it");
    }
}
