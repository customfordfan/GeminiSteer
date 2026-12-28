// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.RestorePoints;
using AgOpenWeb.Services.InstallerLock;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.RestorePoints;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Restore points (<see cref="RestorePointService"/>, fork only; Derek, an installer: customers press the Steer Wizard
/// on a good setup and reset everything; Renato, 19 Dec 2026: "Toda a configuração a ser guardada pelo instalador, de
/// forma a poder ser recuperada em caso de necessidade. Teria de ficar protegida para não ser apagada ou alterada sem
/// autorização."): a copy of the settings and profiles is made and put back whole, the settings before it kept so it can
/// be undone, a copy changed outside the app is refused, automatic points that change nothing are not made again, the
/// oldest are pruned, and the installer's setup is saved and deleted only with the installer lock open.
/// </summary>
[TestFixture]
public class RestorePointServiceTests
{
    private string _data = null!;
    private Host _host = null!;
    private ConfigurationStore _store = null!;
    private IConfigurationService _config = null!;
    private INtripProfileService _ntrip = null!;
    private DateTimeOffset _now;

    [SetUp]
    public void SetUp()
    {
        _data = Path.Combine(Path.GetTempPath(), "restorepoints_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_data);
        _host = new Host();
        _store = new ConfigurationStore { ActiveVehicleProfileName = "Maxxum", ActiveToolProfileName = "Drill" };
        _config = Substitute.For<IConfigurationService>();
        _ntrip = Substitute.For<INtripProfileService>();
        _ntrip.LoadProfilesAsync().Returns(Task.CompletedTask);
        _now = new DateTimeOffset(2026, 12, 19, 16, 30, 0, TimeSpan.Zero);
        Put("appsettings.json", """{ "Display": { "IsMetric": true } }""");
        Put("Vehicles/Maxxum.json", """{ "Wheelbase": 2.7, "TrackWidth": 1.81 }""");
        Put("Vehicles/Maxxum.AutoSteer.json", """{ "WasOffset": 210, "CountsPerDegree": 118.5 }""");
        Put("Tools/Drill.json", """{ "Width": 3.0 }""");
        Put("NtripProfiles/rtk.json", """{ "Name": "RTK", "Password": "secret1" }""");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_data)) Directory.Delete(_data, recursive: true);
    }

    private void Put(string rel, string text)
    {
        var path = Path.Combine(_data, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string rel) => File.ReadAllText(Path.Combine(_data, rel.Replace('/', Path.DirectorySeparatorChar)));

    private RestorePointService New(InstallerLockService? installerLock = null)
    {
        var s = new RestorePointService(_host, _store, _config, _ntrip, installerLock, timers: null, logs: null,
            dataRoot: _data, now: () => _now);
        s.Start();
        _host.RunAll();
        return s;
    }

    private InstallerLockService Lock()
    {
        var l = new InstallerLockService(_host, folder: _data, clockMs: () => 1_000_000);
        l.Start();
        _host.RunAll();
        return l;
    }

    [Test]
    public void The_day_s_point_is_made_at_the_start_with_every_settings_file_and_nothing_else()
    {
        Put("Vehicles/Maxxum.json.bak", "{}");
        Put("Tools/Drill.json.corrupt.20261219", "{");
        Put("InstallerLock.json", "{}");
        Put("Fields/Couto/field.geojson", "{}");
        var s = New();
        var p = s.Points.Single();
        Assert.Multiple(() =>
        {
            Assert.That(p.Kind, Is.EqualTo(RestorePointKind.Daily));
            Assert.That(p.Id, Is.EqualTo("20261219-163000-daily"));
            Assert.That(p.Vehicle, Is.EqualTo("Maxxum"));
            Assert.That(p.Tool, Is.EqualTo("Drill"));
            Assert.That(p.Files.Select(f => f.Path), Is.EquivalentTo(new[]
            {
                "appsettings.json", "Vehicles/Maxxum.json", "Vehicles/Maxxum.AutoSteer.json", "Tools/Drill.json",
                "NtripProfiles/rtk.json",
            }));
            Assert.That(File.Exists(Path.Combine(s.Folder, p.Id, RestorePoint.ManifestFile)), Is.True);
        });
        // a second start the same day makes none
        _host.RunAll();
        var again = New();
        Assert.That(again.Points, Has.Count.EqualTo(1));
    }

    [Test]
    public void An_automatic_point_that_holds_the_same_files_as_the_newest_is_not_made_again()
    {
        var s = New();
        _now = _now.AddMinutes(5);
        var same = s.Make(RestorePointKind.BeforeSteerWizard, out var why);
        Assert.That(why, Is.Null);
        Assert.That(same!.Kind, Is.EqualTo(RestorePointKind.Daily), "the newest is kept as it is");
        Assert.That(s.Points, Has.Count.EqualTo(1));

        Put("Vehicles/Maxxum.AutoSteer.json", """{ "WasOffset": 3, "CountsPerDegree": 110 }""");
        _now = _now.AddMinutes(5);
        var made = s.Make(RestorePointKind.BeforeSteerWizard, out _);
        Assert.That(made!.Kind, Is.EqualTo(RestorePointKind.BeforeSteerWizard));
        Assert.That(s.Points, Has.Count.EqualTo(2));
    }

    [Test]
    public void A_point_put_back_restores_the_files_keeps_the_settings_before_it_and_reads_them_again()
    {
        var s = New();
        var daily = s.Points.Single();
        // the steer wizard ran and the reset came: the WAS zero gone, a new vehicle made, the settings reset
        Put("Vehicles/Maxxum.AutoSteer.json", """{ "WasOffset": 3, "CountsPerDegree": 110 }""");
        Put("Vehicles/New tractor.json", """{ "Wheelbase": 2.5 }""");
        Put("appsettings.json", "{}");
        _now = _now.AddHours(1);

        Assert.That(s.Restore(daily.Id, out var why), Is.True, why);
        Assert.Multiple(() =>
        {
            Assert.That(Read("Vehicles/Maxxum.AutoSteer.json"), Does.Contain("210"));
            Assert.That(Read("appsettings.json"), Does.Contain("IsMetric"));
            Assert.That(File.Exists(Path.Combine(_data, "Vehicles", "New tractor.json")), Is.True, "a file made since is left as it is");
            Assert.That(Directory.EnumerateFiles(_data, "*.restoring", SearchOption.AllDirectories), Is.Empty);
        });
        _config.Received(1).LoadAppSettings();
        _config.Received(1).LoadProfiles("Maxxum", "Drill");
        _ntrip.Received(1).LoadProfilesAsync();
        _config.Received().SaveProfiles("Maxxum", "Drill"); // the settings in use saved into the point kept first

        var before = s.Points.Single(p => p.Kind == RestorePointKind.BeforeRestore);
        // undone: the point kept before puts the reset settings back
        Assert.That(s.Restore(before.Id, out why), Is.True, why);
        Assert.That(Read("Vehicles/Maxxum.AutoSteer.json"), Does.Contain("\"WasOffset\": 3"));
    }

    [Test]
    public void A_copy_changed_outside_the_app_is_refused_and_nothing_is_changed()
    {
        var s = New();
        var daily = s.Points.Single();
        var copied = Path.Combine(s.Folder, daily.Id, "Vehicles", "Maxxum.AutoSteer.json");
        File.WriteAllText(copied, """{ "WasOffset": 999, "CountsPerDegree": 118.5 }""");
        Put("Vehicles/Maxxum.AutoSteer.json", """{ "WasOffset": 3 }""");

        Assert.That(s.Restore(daily.Id, out var why), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(why, Does.Contain("changed outside the app"));
            Assert.That(Read("Vehicles/Maxxum.AutoSteer.json"), Is.EqualTo("""{ "WasOffset": 3 }"""));
            Assert.That(s.Points, Has.Count.EqualTo(1), "no point kept before a restore that did not happen");
            Assert.That(JsonNode.Parse(s.Snapshot.Json)!["points"]![0]!["damaged"]!.GetValue<bool>(), Is.True);
            Assert.That(s.Describe(), Does.Contain("changed outside the app"));
        });
        _config.DidNotReceive().LoadAppSettings();
    }

    // Renato, 19 Dec 2026: the card was simplified. The app's own points go by themselves, the oldest first, so the page
    // offers no Delete for them and the host refuses one from an older page; a point made by hand is still deleted.
    [Test]
    public void A_point_the_app_made_is_not_deleted_by_hand_and_one_made_by_hand_is()
    {
        var s = New();
        var daily = s.Points.Single();
        Assert.That(s.Delete(daily.Id, out var why), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(why, Does.Contain("go by themselves"));
            Assert.That(Directory.Exists(Path.Combine(s.Folder, daily.Id)), Is.True);
        });

        Put("Tools/Drill.json", "{ \"Width\": 4 }");
        var byHand = s.Make(RestorePointKind.ByHand, out why);
        Assert.That(byHand, Is.Not.Null, why);
        Assert.That(s.Delete(byHand!.Id, out why), Is.True, why);
        Assert.That(s.Points.Any(p => p.Id == byHand.Id), Is.False);
    }

    [Test]
    public void A_copy_missing_a_file_is_refused()
    {
        var s = New();
        var daily = s.Points.Single();
        File.Delete(Path.Combine(s.Folder, daily.Id, "Tools", "Drill.json"));
        Assert.That(s.Restore(daily.Id, out var why), Is.False);
        Assert.That(why, Does.Contain("missing a file"));
    }

    [Test]
    public void The_oldest_points_are_pruned_and_the_installer_s_setup_never()
    {
        var installerLock = Lock();
        installerLock.Command("lock.setPin", "2468");
        var s = New(installerLock);
        Assert.That(s.SaveInstaller(out var why), Is.Not.Null, why);
        for (int i = 0; i < RestorePoint.AutomaticKept + 5; i++)
        {
            Put("Tools/Drill.json", "{ \"Width\": " + (3 + i) + " }");
            _now = _now.AddMinutes(1);
            s.Make(RestorePointKind.BeforeReset, out _);
        }
        for (int i = 0; i < RestorePoint.ByHandKept + 3; i++)
        {
            _now = _now.AddMinutes(1);
            s.Make(RestorePointKind.ByHand, out _);
        }
        Assert.Multiple(() =>
        {
            Assert.That(s.Points.Count(p => p.Automatic), Is.EqualTo(RestorePoint.AutomaticKept));
            Assert.That(s.Points.Count(p => p.Kind == RestorePointKind.ByHand), Is.EqualTo(RestorePoint.ByHandKept));
            Assert.That(s.Points.Count(p => p.Kind == RestorePointKind.Installer), Is.EqualTo(1));
            Assert.That(s.Points[0].Kind, Is.EqualTo(RestorePointKind.Installer), "the installer's setup first");
            Assert.That(Directory.EnumerateDirectories(s.Folder).Count(), Is.EqualTo(s.Points.Count));
        });
    }

    [Test]
    public void The_installer_s_setup_is_saved_and_deleted_only_with_the_lock_open_and_put_back_by_anyone()
    {
        var installerLock = Lock();
        var s = New(installerLock);
        Assert.That(s.SaveInstaller(out var why), Is.Null);
        Assert.That(why, Does.Contain("Set an installer PIN first"));

        installerLock.Command("lock.setPin", "2468");          // set: open
        Assert.That(s.SaveInstaller(out why), Is.Not.Null, why);
        Assert.That(File.Exists(Path.Combine(s.Folder, RestorePoint.InstallerId, RestorePoint.ManifestFile)), Is.True);

        installerLock.Command("lock.lock", "");
        Assert.Multiple(() =>
        {
            Assert.That(s.SaveInstaller(out why), Is.Null);
            Assert.That(why, Does.Contain("Unlock the installer lock"));
            Assert.That(s.Delete(RestorePoint.InstallerId, out why), Is.False);
            Assert.That(why, Does.Contain("Unlock the installer lock"));
            Assert.That(Directory.Exists(Path.Combine(s.Folder, RestorePoint.InstallerId)), Is.True);
        });

        // locked, the customer still puts the installer's setup back
        Put("Vehicles/Maxxum.AutoSteer.json", """{ "WasOffset": 3 }""");
        Assert.That(s.Restore(RestorePoint.InstallerId, out why), Is.True, why);
        Assert.That(Read("Vehicles/Maxxum.AutoSteer.json"), Does.Contain("210"));

        installerLock.Command("lock.unlock", "2468");
        Assert.That(s.Delete(RestorePoint.InstallerId, out why), Is.True, why);
        Assert.That(s.Points.Any(p => p.Kind == RestorePointKind.Installer), Is.False);
    }

    [Test]
    public void The_installer_lock_holds_putting_back_and_deleting_points_under_its_resets_part()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Models.InstallerLock.Owner("restore.apply", "20261219-163000-daily"),
                Is.EqualTo((Models.InstallerLockItem.Resets, true)));
            Assert.That(Models.InstallerLock.Owner("restore.delete", "20261219-163000-daily"),
                Is.EqualTo((Models.InstallerLockItem.Resets, true)));
            Assert.That(Models.InstallerLock.Owner("restore.apply", RestorePoint.InstallerId),
                Is.EqualTo((Models.InstallerLockItem.None, false)), "anyone puts the installer's setup back");
            Assert.That(Models.InstallerLock.Owner("restore.make", ""), Is.EqualTo((Models.InstallerLockItem.None, false)));
            Assert.That(Models.InstallerLock.Owner("restore.diff", "x"), Is.EqualTo((Models.InstallerLockItem.None, false)));
        });
        var installerLock = Lock();
        installerLock.Command("lock.setPin", "2468");
        installerLock.Command("lock.lock", "");
        Assert.That(installerLock.Refusal("restore.apply", "20261219-163000-daily"), Does.StartWith("Locked by the installer"));
        Assert.That(installerLock.Refusal("restore.apply", RestorePoint.InstallerId), Is.Null);
    }

    [Test]
    public void The_differences_say_what_putting_a_point_back_changes_and_hide_passwords()
    {
        var s = New();
        var daily = s.Points.Single();
        Put("Vehicles/Maxxum.AutoSteer.json", """{ "WasOffset": 3, "CountsPerDegree": 118.5 }""");
        Put("NtripProfiles/rtk.json", """{ "Name": "RTK", "Password": "other" }""");
        Put("Tools/Sprayer.json", """{ "Width": 8 }""");

        Assert.That(s.ShowDifferences(daily.Id, out var why), Is.True, why);
        var diff = JsonNode.Parse(s.Snapshot.Json)!["diff"]!;
        var rows = diff["rows"]!.AsArray().Select(r => (What: (string)r!["what"]!, Key: (string)r["key"]!, Now: (string)r["now"]!, Then: (string)r["then"]!)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That((string)diff["id"]!, Is.EqualTo(daily.Id));
            Assert.That(rows, Does.Contain(("AutoSteer Maxxum", "WasOffset", "3", "210")));
            Assert.That(rows, Does.Contain(("NTRIP rtk", "Password", "(hidden)", "(hidden, differs)")));
            Assert.That(rows, Does.Contain(("Tool Sprayer", "", "made since", "left as it is")));
            Assert.That(s.Snapshot.Json, Does.Not.Contain("secret1").And.Not.Contain("other"));
        });
        s.ShowDifferences(null, out _);
        Assert.That(JsonNode.Parse(s.Snapshot.Json)!["diff"], Is.Null);
    }

    [Test]
    public void A_point_left_half_written_by_a_stop_is_cleared_at_the_next_start_and_a_folder_of_another_name_is_left_alone()
    {
        var folder = Path.Combine(_data, RestorePoint.FolderName);
        Directory.CreateDirectory(Path.Combine(folder, "20261218-100000-byHand.new"));
        Directory.CreateDirectory(Path.Combine(folder, "My copy"));
        File.WriteAllText(Path.Combine(folder, "My copy", "keep.txt"), "mine");
        var s = New();
        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(Path.Combine(folder, "20261218-100000-byHand.new")), Is.False);
            Assert.That(File.Exists(Path.Combine(folder, "My copy", "keep.txt")), Is.True);
            Assert.That(s.Points.Select(p => p.Kind), Is.EqualTo(new[] { RestorePointKind.Daily }));
        });
    }

    [Test]
    public void The_snapshot_tells_the_steering_defaults_for_the_steer_wizard_s_warning()
    {
        var s = New();
        var d = JsonNode.Parse(s.Snapshot.Json)!["steerDefaults"]!;
        var defaults = new AutoSteerConfig();
        Assert.That(d["wasOffset"]!.GetValue<int>(), Is.EqualTo(defaults.WasOffset));
        Assert.That(d["countsPerDegree"]!.GetValue<double>(), Is.EqualTo(defaults.CountsPerDegree));
    }

    private sealed class Host : IUiDispatcher
    {
        private readonly Queue<Action> _waiting = new();
        public bool CheckAccess() => true;
        public void Post(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default) => _waiting.Enqueue(action);
        public Task InvokeAsync(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default)
        {
            _waiting.Enqueue(action);
            return Task.CompletedTask;
        }
        public void RunAll()
        {
            while (_waiting.TryDequeue(out var a)) a();
        }
    }
}
