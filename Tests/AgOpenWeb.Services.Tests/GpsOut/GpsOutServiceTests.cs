// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.GpsOut;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.GpsOut;

/// <summary>
/// GPS_Out started with the app, as AgIO's "Auto run GPS_Out" (fork only, T asked 14 Dec 2026: "is there no way to
/// launch gps out from agopenweb"): the path typed, the start with the app, the start by hand, the one already
/// running, Send corrected position turned on, and the one the app started closed at the stop.
/// </summary>
[TestFixture]
public class GpsOutServiceTests
{
    private sealed class FakeProcess : IGpsOutProcess
    {
        public bool Running;
        public bool Fails;
        public readonly List<string> Started = new();
        public int Closed;
        public bool IsRunning() => Running;
        public void Start(string exePath)
        {
            if (Fails) throw new InvalidOperationException("access denied");
            Started.Add(exePath);
            Running = true;
        }
        public void CloseStarted() { Closed++; Running = false; }
    }

    private sealed class Timers : IUiTimerFactory
    {
        public ManualUiTimer? Last;
        public IUiTimer Create() => Last = new ManualUiTimer();
    }

    private string _folder = null!;
    private string _exe = null!;
    private AppSettings _app = null!;
    private ConfigurationStore _store = null!;
    private IConfigurationService _config = null!;
    private FakeProcess _process = null!;
    private Timers _timers = null!;
    private List<string> _told = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "aow-gpsout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _exe = Path.Combine(_folder, GpsOutService.ExeName);
        File.WriteAllText(_exe, "");
        _app = new AppSettings();
        _store = new ConfigurationStore();
        _config = Substitute.For<IConfigurationService>();
        _process = new FakeProcess();
        _timers = new Timers();
        _told = new List<string>();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private GpsOutService Make(bool windows = true, string? appFolder = null)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(_app);
        var s = new GpsOutService(settings, _config, _store, new InlineUiDispatcher(), _timers, _process, windows,
            appFolder ?? Path.Combine(_folder, "elsewhere"));
        s.Notice += _told.Add;
        return s;
    }

    private static JsonElement Page(GpsOutService s) => JsonDocument.Parse(s.Snapshot.Json).RootElement;

    [Test]
    public void Ticked_it_starts_with_the_app_from_the_folder_typed()
    {
        _app.GpsOutPath = _folder;
        _app.GpsOutAutoStart = true;
        var s = Make();
        s.Start();
        Assert.That(_process.Started, Is.EqualTo(new[] { _exe }));
        Assert.That(Page(s).GetProperty("running").GetBoolean(), Is.True);
        Assert.That(_told[^1], Does.StartWith("GPS_Out started."));
    }

    [Test]
    public void Not_ticked_it_does_not_start_with_the_app()
    {
        _app.GpsOutPath = _exe;
        var s = Make();
        s.Start();
        Assert.That(_process.Started, Is.Empty);
        Assert.That(_told, Is.Empty);
    }

    [Test]
    public void Starting_it_turns_send_corrected_position_on_and_says_so()
    {
        _app.GpsOutPath = _exe;
        var s = Make();
        s.Start();
        s.StartNow();
        Assert.That(_store.Connections.SendCorrectedPosition, Is.True);
        Assert.That(_told[^1], Does.Contain("Send corrected position turned on"));
        _config.Received().SaveAppSettings();
    }

    [Test]
    public void One_already_running_is_not_started_a_second_time()
    {
        _app.GpsOutPath = _exe;
        _process.Running = true;
        var s = Make();
        s.Start();
        s.StartNow();
        Assert.That(_process.Started, Is.Empty);
        Assert.That(_told[^1], Is.EqualTo("GPS_Out is already running."));
    }

    [Test]
    public void Only_a_program_named_GPS_Out_exe_is_started()
    {
        string other = Path.Combine(_folder, "cmd.exe");
        File.WriteAllText(other, "");
        var s = Make();
        s.Start();
        s.SetPath(other);
        s.StartNow();
        Assert.That(_process.Started, Is.Empty);
        Assert.That(_told[^1], Does.Contain("only a program named GPS_Out.exe"));
    }

    [Test]
    public void A_path_with_no_file_there_says_where_it_looked()
    {
        var s = Make();
        s.Start();
        s.SetPath(Path.Combine(_folder, "nope", "GPS_Out.exe"));
        s.StartNow();
        Assert.That(_process.Started, Is.Empty);
        Assert.That(_told[^1], Does.Contain("there is no GPS_Out.exe at"));
    }

    [Test]
    public void Empty_it_is_the_one_beside_the_app()
    {
        var s = Make(appFolder: _folder);
        s.Start();
        s.StartNow();
        Assert.That(_process.Started, Is.EqualTo(new[] { _exe }));
    }

    [Test]
    public void A_path_copied_with_its_quotes_is_kept_without_them()
    {
        var s = Make();
        s.SetPath("  \"" + _exe + "\" ");
        Assert.That(_app.GpsOutPath, Is.EqualTo(_exe));
        Assert.That(Page(s).GetProperty("path").GetString(), Is.EqualTo(_exe));
    }

    [Test]
    public void The_start_with_the_app_is_saved()
    {
        var s = Make();
        s.SetAutoStart(true);
        Assert.That(_app.GpsOutAutoStart, Is.True);
        Assert.That(Page(s).GetProperty("auto").GetBoolean(), Is.True);
        _config.Received().SaveAppSettings();
    }

    [Test]
    public void A_start_windows_refuses_is_said()
    {
        _app.GpsOutPath = _exe;
        _process.Fails = true;
        var s = Make();
        s.Start();
        s.StartNow();
        Assert.That(_told[^1], Is.EqualTo("GPS_Out not started: access denied"));
        Assert.That(_store.Connections.SendCorrectedPosition, Is.False);
    }

    [Test]
    public void Off_Windows_nothing_is_started_and_the_card_is_told_so()
    {
        _app.GpsOutPath = _exe;
        _app.GpsOutAutoStart = true;
        var s = Make(windows: false);
        s.Start();
        Assert.That(_process.Started, Is.Empty);
        Assert.That(Page(s).GetProperty("windows").GetBoolean(), Is.False);
        Assert.That(_timers.Last, Is.Null);
    }

    [Test]
    public void The_card_hears_when_GPS_Out_is_closed_by_hand()
    {
        _app.GpsOutPath = _exe;
        _app.GpsOutAutoStart = true;
        var s = Make();
        s.Start();
        long before = s.Snapshot.Version;
        _process.Running = false;
        _timers.Last!.Fire();
        Assert.That(s.Snapshot.Version, Is.GreaterThan(before));
        Assert.That(Page(s).GetProperty("running").GetBoolean(), Is.False);
    }

    [Test]
    public void At_the_stop_the_one_the_app_started_is_asked_to_close()
    {
        _app.GpsOutPath = _exe;
        _app.GpsOutAutoStart = true;
        var s = Make();
        s.Start();
        s.Stop();
        Assert.That(_process.Closed, Is.EqualTo(1));
    }

    [TestCase(@"C:\AgOpenGPS\GPS_Out.exe", @"C:\AgOpenGPS\GPS_Out.exe")]
    [TestCase(@"C:\AgOpenGPS\gps_out.EXE", @"C:\AgOpenGPS\gps_out.EXE")]
    [TestCase(@"C:\AgOpenGPS", @"C:\AgOpenGPS\GPS_Out.exe")]
    [TestCase(@"C:\AgOpenGPS\", @"C:\AgOpenGPS\GPS_Out.exe")]
    public void A_windows_path_is_read_as_the_file_or_its_folder(string typed, string exe)
    {
        var (found, why) = GpsOutService.Resolve(typed, @"C:\AgOpenWeb",
            f => string.Equals(f, exe, StringComparison.Ordinal), d => d.TrimEnd('\\') == @"C:\AgOpenGPS");
        Assert.That(why, Is.Null);
        Assert.That(found, Is.EqualTo(exe));
    }

    [Test]
    public void With_no_path_the_copy_the_windows_download_brings_is_found()
    {
        const string bundled = @"C:\AgOpenWeb\GPS_Out\GPS_Out.exe";
        var (found, why) = GpsOutService.Resolve("", @"C:\AgOpenWeb", f => f == bundled, _ => false);
        Assert.That(why, Is.Null);
        Assert.That(found, Is.EqualTo(bundled));
    }

    [Test]
    public void With_no_path_one_beside_the_app_comes_before_the_bundled_copy()
    {
        const string beside = @"C:\AgOpenWeb\GPS_Out.exe";
        var (found, _) = GpsOutService.Resolve("", @"C:\AgOpenWeb",
            f => f == beside || f == @"C:\AgOpenWeb\GPS_Out\GPS_Out.exe", _ => false);
        Assert.That(found, Is.EqualTo(beside));
    }
}
