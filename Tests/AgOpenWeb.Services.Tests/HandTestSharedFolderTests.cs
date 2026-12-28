// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Services.HandTests;
using AgOpenWeb.Services.Threading;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The guided hand tests' shared folder (<see cref="HandTestService.SyncFolder"/>, <see cref="HandTestSharedFolder"/>,
/// Docs/HAND_TESTS.md): a folder a cloud drive keeps in step on the tablet, where the tester's pack is put and this
/// computer's results are written back. Renato, 19 Dec 2026: "arranja maneira mais rápida de sincronizar os testes em
/// falta e enviar os resultados", the Google Drive folder on the tablet chosen. Fork only.
/// </summary>
public class HandTestSharedFolderTests
{
    private string _root = "";
    private string _data = "";      // the app's data folder, named as on the tester's computers
    private string _shared = "";    // the Drive's folder, the same name but for its case
    private DateTimeOffset _now;

    private static string PackJson(string made, params (int Id, string Title)[] tests) => JsonSerializer.Serialize(new
    {
        format = "agopenweb-hand-tests", version = 1, name = "Hand tests", made,
        tests = tests.Select(t => new { id = t.Id, title = t.Title, group = "Simulator", steps = new[] { new { @do = "Do it" } } }),
    });

    private static readonly string Pack = PackJson("2026-12-19 17:00", (73, "Turn before the ditch"), (60, "Sprayer + Wi-Fi"));

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "aow-handtests-shared-" + Guid.NewGuid().ToString("N"));
        _data = Path.Combine(_root, "Documents", "AgOpenWeb");
        _shared = Path.Combine(_root, "Google Drive", "My Drive", "Agopenweb");
        Directory.CreateDirectory(_shared);
        _now = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.Zero);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // The service with its looks run where they are asked (a test's host loop is inline), the computer named.
    private HandTestService New(params string[] driveRoots)
    {
        var s = new HandTestService(new InlineUiDispatcher(), null, Path.Combine(_data, "HandTests"), () => _now)
        {
            RunAside = work => { work(); return Task.CompletedTask; },
            Computer = "SURFACE 4",
            DriveRoots = () => driveRoots,
        };
        s.ReadFolder();
        return s;
    }

    private string SharedFile(string name) => Path.Combine(_shared, name);
    private string Results => Path.Combine(_data, "HandTests", HandTestService.ResultsFile);

    [Test]
    public void The_pack_in_the_shared_folder_is_loaded_and_the_results_go_there_after_each_test()
    {
        File.WriteAllText(SharedFile("hand-tests.json"), Pack);
        var s = New();
        Assert.That(s.SetSyncFolder(_shared), Is.Null);

        Assert.That(s.Pack!.Tests.Select(t => t.Id), Is.EqualTo(new[] { 73, 60 }));
        Assert.That(s.SyncStatus, Is.EqualTo("pack loaded from hand-tests.json: 2 tests; no results to send yet"));
        Assert.That(s.SyncedAt, Is.EqualTo(_now));
        Assert.That(File.ReadAllText(Path.Combine(_data, "HandTests", HandTestService.SyncFile)), Does.Contain("Agopenweb"));

        s.Begin(73);
        s.Finish(passed: true);
        var sent = SharedFile("hand-test-results-SURFACE_4.jsonl");
        Assert.That(File.ReadAllBytes(sent), Is.EqualTo(File.ReadAllBytes(Results)), "a whole copy of this computer's results");
        Assert.That(s.SyncStatus, Is.EqualTo("pack up to date; 1 results written to hand-test-results-SURFACE_4.jsonl"));
        Assert.That(Directory.GetFiles(_shared).Select(Path.GetFileName),
            Is.EquivalentTo(new[] { "hand-tests.json", "hand-test-results-SURFACE_4.jsonl" }), "nothing left aside");

        // Looked at again with nothing changed: nothing written (each write is an upload).
        var written = File.GetLastWriteTimeUtc(sent);
        File.SetLastWriteTimeUtc(sent, written.AddMinutes(-5));
        s.Sync();
        Assert.That(s.SyncStatus, Is.EqualTo("pack up to date; 1 results already in hand-test-results-SURFACE_4.jsonl"));
        Assert.That(File.GetLastWriteTimeUtc(sent), Is.EqualTo(written.AddMinutes(-5)));
    }

    [Test]
    public void The_shared_folder_is_kept_and_looked_at_again_at_the_next_start()
    {
        File.WriteAllText(SharedFile("Renato hand-tests 19 Dec.json"), Pack);
        New().SetSyncFolder(_shared);

        var again = New();
        Assert.That(again.SyncFolder, Is.EqualTo(_shared));
        Assert.That(again.SyncStatus, Is.EqualTo("pack up to date; no results to send yet"), "the pack it loaded is the one kept");
        using var snap = JsonDocument.Parse(again.Snapshot.Json);
        var sync = snap.RootElement.GetProperty("sync");
        Assert.That(sync.GetProperty("folder").GetString(), Is.EqualTo(_shared));
        Assert.That(sync.GetProperty("results").GetString(), Is.EqualTo("hand-test-results-SURFACE_4.jsonl"));
        Assert.That(sync.GetProperty("busy").GetBoolean(), Is.False);
        Assert.That(again.Report(), Does.Contain("Shared folder: " + _shared));
    }

    [Test]
    public void A_new_pack_waits_while_a_test_is_done_and_is_loaded_once_it_ends()
    {
        File.WriteAllText(SharedFile("hand-tests.json"), Pack);
        var s = New();
        s.SetSyncFolder(_shared);
        s.Begin(73);

        File.WriteAllText(SharedFile("hand-tests.json"), PackJson("2026-12-19 18:30", (88, "Field card")));
        s.Sync();
        Assert.That(s.SyncStatus, Does.StartWith("hand-tests.json is waiting: loaded once no test is being done"));
        Assert.That(s.Pack!.Tests.Select(t => t.Id), Is.EqualTo(new[] { 73, 60 }), "the steps on the screen stay");
        Assert.That(s.Running!.Id, Is.EqualTo(73));

        s.Stop();
        Assert.That(s.Pack!.Tests.Select(t => t.Id), Is.EqualTo(new[] { 88 }));
        Assert.That(s.SyncStatus, Does.StartWith("pack loaded from hand-tests.json: 1 tests"));
        Assert.That(File.ReadAllText(SharedFile("hand-test-results-SURFACE_4.jsonl")), Does.Contain("\"outcome\":\"stopped\""));
    }

    [Test]
    public void A_pack_in_the_folder_older_than_the_one_in_use_is_left()
    {
        var s = New();
        s.Load(PackJson("2026-12-19 17:00 Lisbon", (73, "Turn before the ditch"), (60, "Sprayer + Wi-Fi")));   // as the tester's script writes it
        File.WriteAllText(SharedFile("hand-tests.json"), PackJson("2026-12-13 10:20 Lisbon", (212, "Per implement")));
        s.SetSyncFolder(_shared);
        Assert.That(s.SyncStatus, Does.StartWith("hand-tests.json (made 2026-12-13 10:20 Lisbon) is older than the pack in use (made 2026-12-19 17:00 Lisbon): left"));
        Assert.That(s.Pack!.Tests.Select(t => t.Id), Is.EqualTo(new[] { 73, 60 }));

        File.WriteAllText(SharedFile("hand-tests.json"), PackJson("2026-12-19 18:52 Lisbon", (212, "Per implement")));
        s.Sync();                                              // a newer one is loaded
        Assert.That(s.Pack!.Tests.Select(t => t.Id), Is.EqualTo(new[] { 212 }));
    }

    [Test]
    public void Of_several_packs_the_newest_is_read_and_a_pack_that_does_not_read_is_said()
    {
        File.WriteAllText(SharedFile("hand-tests old.json"), Pack);
        File.SetLastWriteTimeUtc(SharedFile("hand-tests old.json"), DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(SharedFile("hand-tests.json"), "{ not a pack");
        File.WriteAllText(SharedFile("notes.json"), Pack);       // not a pack's name: never read
        var s = New();
        s.SetSyncFolder(_shared);
        Assert.That(s.Pack, Is.Null);
        Assert.That(s.SyncStatus, Does.StartWith("hand-tests.json was not read: "));
    }

    [Test]
    public void A_folder_the_cloud_drive_no_longer_shows_is_said_and_the_tests_in_use_stay()
    {
        File.WriteAllText(SharedFile("hand-tests.json"), Pack);
        var s = New();
        s.SetSyncFolder(_shared);
        Directory.Delete(_shared, recursive: true);
        s.Sync();
        Assert.That(s.SyncStatus, Is.EqualTo("the folder is not there (is the cloud drive running?)"));
        Assert.That(s.Pack!.Tests, Has.Count.EqualTo(2));
    }

    [Test]
    public void A_folder_is_refused_unless_it_is_there_named_in_full_and_not_the_apps_own()
    {
        var s = New();
        Assert.That(s.SetSyncFolder("My Drive/Agopenweb"), Does.StartWith("Give the folder's whole path"));
        Assert.That(s.SetSyncFolder(Path.Combine(_root, "nowhere")), Does.StartWith("There is no folder"));
        Directory.CreateDirectory(Path.Combine(_data, "Fields"));
        Assert.That(s.SetSyncFolder(_data), Does.StartWith("That is the app's own data folder"));
        Assert.That(s.SetSyncFolder(Path.Combine(_data, "Fields")), Does.StartWith("That is the app's own data folder"));
        Assert.That(s.SyncFolder, Is.Empty);

        Assert.That(s.SetSyncFolder(_shared), Is.Null);
        Assert.That(s.SetSyncFolder(""), Is.Null, "none: the tests come from a file again");
        Assert.That(s.SyncFolder, Is.Empty);
        Assert.That(File.Exists(Path.Combine(_data, "HandTests", HandTestService.SyncFile)), Is.False);
    }

    [Test]
    public void The_folder_is_found_in_the_cloud_drive_and_never_the_apps_own_of_the_same_name()
    {
        var drive = Path.Combine(_root, "Google Drive");
        var documents = Path.Combine(_root, "Documents");       // holds AgOpenWeb, the app's data folder
        var s = New(documents, drive);
        s.FindSyncFolder();
        Assert.That(s.SyncFolder, Is.EqualTo(_shared));
        Assert.That(s.SyncStatus, Is.EqualTo("no pack in it (a .json file with \"hand-tests\" in its name); no results to send yet"));
    }

    [Test]
    public void No_folder_found_says_how_to_have_one()
    {
        var s = New(Path.Combine(_root, "Documents"));
        s.FindSyncFolder();
        Assert.That(s.SyncFolder, Is.Empty);
        Assert.That(s.SyncStatus, Does.StartWith("no folder named Agopenweb in a Google Drive on this computer"));
    }

    [Test]
    public void The_results_file_is_named_after_the_computer_as_a_file_name_anywhere()
    {
        Assert.That(HandTestSharedFolder.ResultsFileFor("SURFACE 4"), Is.EqualTo("hand-test-results-SURFACE_4.jsonl"));
        Assert.That(HandTestSharedFolder.ResultsFileFor("../x"), Is.EqualTo("hand-test-results-x.jsonl"));
        Assert.That(HandTestSharedFolder.ResultsFileFor(""), Is.EqualTo("hand-test-results-computer.jsonl"));
    }
}
