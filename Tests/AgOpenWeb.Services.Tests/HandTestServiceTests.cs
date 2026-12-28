// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using AgOpenWeb.Services.HandTests;
using AgOpenWeb.Services.Threading;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The guided hand tests' service (<see cref="HandTestService"/>, Docs/HAND_TESTS.md): the pack kept in the data
/// folder, a test done step by step, its result written to <c>results.jsonl</c> and read back, the state the page
/// is sent, and the bug report's <c>hand_tests.txt</c>. It changes nothing else in the app. Fork only.
/// </summary>
public class HandTestServiceTests
{
    private string _folder = "";
    private DateTimeOffset _now;

    private const string Pack = """
        { "format": "agopenweb-hand-tests", "version": 1, "name": "Pack", "made": "2026-11-30",
          "tests": [
            { "id": 73, "title": "Viragem antes da vala", "group": "Simulador", "minutes": 10,
              "steps": [ { "do": "Toca em Low", "should": "Tracejado castanho" }, { "do": "Conduz" }, { "do": "Mede" } ] },
            { "id": 60, "title": "Sprayer + Wi-Fi", "steps": [ { "do": "Desliga o Wi-Fi" } ] } ] }
        """;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "aow-handtests-" + Guid.NewGuid().ToString("N"));
        _now = new DateTimeOffset(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private HandTestService New()
    {
        var s = new HandTestService(new InlineUiDispatcher(), null, _folder, () => _now);
        s.ReadFolder();
        return s;
    }

    [Test]
    public void With_no_pack_in_the_folder_nothing_is_loaded()
    {
        var s = New();
        Assert.That((s.Pack, s.PackRefusal, s.Running), Is.EqualTo(((object?)null, (string?)null, (object?)null)));
        Assert.That(s.Begin(73), Does.Contain("no test 73"));
    }

    [Test]
    public void A_pack_loaded_is_kept_in_the_folder_and_read_again_at_the_next_start()
    {
        var s = New();
        Assert.That(s.Load(Pack), Is.Null);
        Assert.That(File.ReadAllText(Path.Combine(_folder, HandTestService.PackFile)), Is.EqualTo(Pack));
        Assert.That(File.Exists(Path.Combine(_folder, HandTestService.PackFile + ".tmp")), Is.False);

        var again = New();
        Assert.That(again.Pack!.Tests.Select(t => t.Id), Is.EqualTo(new[] { 73, 60 }));
    }

    [Test]
    public void A_pack_refused_leaves_the_one_in_use()
    {
        var s = New();
        s.Load(Pack);
        Assert.That(s.Load("{ \"format\": \"agopenweb-hand-tests\", \"version\": 1, \"tests\": [] }"), Does.Contain("no tests"));
        Assert.That(s.Pack!.Tests, Has.Count.EqualTo(2));
        Assert.That(File.ReadAllText(Path.Combine(_folder, HandTestService.PackFile)), Is.EqualTo(Pack));
    }

    [Test]
    public void A_damaged_pack_file_in_the_folder_is_said_and_nothing_is_loaded()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, HandTestService.PackFile), "{ \"format\": \"agopenweb-hand-tests\", \"vers");
        var s = New();
        Assert.That(s.Pack, Is.Null);
        Assert.That(s.PackRefusal, Does.Contain("not a hand test pack"));
        Assert.That(Page(s).GetProperty("refusal").GetString(), Does.Contain("not a hand test pack"));
    }

    [Test]
    public void A_test_is_done_step_by_step_and_its_result_written_with_what_was_said_of_each_step()
    {
        var s = New();
        s.Load(Pack);
        Assert.That(s.Begin(73), Is.Null);
        Assert.That(s.Running!.Step, Is.EqualTo(0));

        s.Mark(0, HandTestMark.AsExpected);                    // as expected moves on
        Assert.That(s.Running.Step, Is.EqualTo(1));
        s.Mark(1, HandTestMark.NotAsExpected);                 // not as expected stays, for a note
        Assert.That(s.Running.Step, Is.EqualTo(1));
        s.SetNote("A viragem ficou a 6 m da vala\r\n+ \"longe\"");
        s.GoTo(2);
        s.Mark(2, HandTestMark.AsExpected);                    // the last step stays on the screen
        Assert.That(s.Running.Step, Is.EqualTo(2));
        s.GoTo(0);
        Assert.That(s.Running.Step, Is.EqualTo(0));
        s.GoTo(5);                                             // no such step
        Assert.That(s.Running.Step, Is.EqualTo(0));

        _now = _now.AddMinutes(12);
        var r = s.Finish(passed: false)!;
        Assert.That(s.Running, Is.Null);
        Assert.That((r.Id, r.Outcome, r.Note), Is.EqualTo((73, HandTestOutcome.Failed, "A viragem ficou a 6 m da vala + \"longe\"")));
        Assert.That(r.Marks, Is.EqualTo(new[] { HandTestMark.AsExpected, HandTestMark.NotAsExpected, HandTestMark.AsExpected }));

        var lines = File.ReadAllLines(Path.Combine(_folder, HandTestService.ResultsFile));
        Assert.That(lines, Has.Length.EqualTo(1));
        // As the tester wrote it: accents, "+" and quotes readable in the file.
        Assert.That(lines[0], Does.Contain("\"note\":\"A viragem ficou a 6 m da vala + \\\"longe\\\"\""));
        using var line = JsonDocument.Parse(lines[0]);
        var o = line.RootElement;
        Assert.That(o.GetProperty("test").GetInt32(), Is.EqualTo(73));
        Assert.That(o.GetProperty("outcome").GetString(), Is.EqualTo("failed"));
        Assert.That(o.GetProperty("steps").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "ok", "not", "ok" }));
        Assert.That(o.GetProperty("started").GetString(), Is.EqualTo("2026-11-30T15:00:00.0000000+00:00"));
        Assert.That(o.GetProperty("finished").GetString(), Is.EqualTo("2026-11-30T15:12:00.0000000+00:00"));
        Assert.That(o.GetProperty("build").GetString(), Is.Not.Empty);
    }

    [Test]
    public void A_mark_for_a_step_not_on_the_screen_is_kept_and_does_not_move_the_test_back()
    {
        // Sourcery on fork #405: a tap sent twice, or late after the screen moved on, took the test back a step.
        var s = New();
        s.Load(Pack);
        s.Begin(73);
        s.Mark(0, HandTestMark.AsExpected);
        s.Mark(1, HandTestMark.AsExpected);
        Assert.That(s.Running!.Step, Is.EqualTo(2));
        s.Mark(0, HandTestMark.AsExpected);                    // the first tap again, late
        Assert.That(s.Running.Step, Is.EqualTo(2));
        s.Mark(0, HandTestMark.NotAsExpected);                 // kept, as said
        Assert.That(s.Running.Step, Is.EqualTo(2));
        Assert.That(s.Running.Marks[0], Is.EqualTo(HandTestMark.NotAsExpected));
    }

    [Test]
    public void Results_are_read_back_at_the_next_start_a_damaged_line_left_out()
    {
        var s = New();
        s.Load(Pack);
        s.Begin(73);
        s.Finish(passed: true);
        s.Begin(60);
        s.Stop();
        File.AppendAllText(Path.Combine(_folder, HandTestService.ResultsFile), "{\"test\":60,\"outc\n");

        var again = New();
        Assert.That(again.Results.Select(r => (r.Id, r.Outcome)),
            Is.EqualTo(new[] { (73, HandTestOutcome.Passed), (60, HandTestOutcome.Stopped) }));
        Assert.That(again.Results[0].Marks, Has.Count.EqualTo(3));
    }

    [Test]
    public void Starting_another_test_stops_the_one_being_done()
    {
        var s = New();
        s.Load(Pack);
        s.Begin(73);
        s.Begin(60);
        Assert.That(s.Running!.Id, Is.EqualTo(60));
        Assert.That(s.Results.Single().Outcome, Is.EqualTo(HandTestOutcome.Stopped));
    }

    [Test]
    public void A_new_pack_keeps_the_test_being_done_if_it_has_it_done_the_same_way_and_stops_it_if_not()
    {
        var s = New();
        s.Load(Pack);
        s.Begin(73);
        s.Mark(0, HandTestMark.AsExpected);
        s.Mark(1, HandTestMark.AsExpected);

        // Test 73 reworded and another test changed: what was said of its steps still holds.
        s.Load(Pack.Replace("Viragem antes da vala", "Viragem antes da vala funda").Replace("Desliga o Wi-Fi", "Desliga"));
        Assert.That(s.Running!.Title, Is.EqualTo("Viragem antes da vala funda"));
        Assert.That(s.Running.Marks, Is.EqualTo(new[] { HandTestMark.AsExpected, HandTestMark.AsExpected, HandTestMark.None }));
        Assert.That(s.Running.Step, Is.EqualTo(2));

        // Sourcery on fork #403: test 73's steps changed (one less). The marks were kept by place, said of other steps:
        // it is stopped, with what was said of the steps it had.
        s.Load(Pack.Replace("{ \"do\": \"Conduz\" }, { \"do\": \"Mede\" }", "{ \"do\": \"Conduz\" }"));
        Assert.That(s.Running, Is.Null);
        var stopped = s.Results.Single();
        Assert.That((stopped.Id, stopped.Outcome), Is.EqualTo((73, HandTestOutcome.Stopped)));
        Assert.That(stopped.Marks, Has.Count.EqualTo(3));

        // A step's words changed, at the same place: stopped too.
        s.Load(Pack);
        s.Begin(73);
        s.Mark(0, HandTestMark.NotAsExpected);
        s.Load(Pack.Replace("Tracejado castanho", "Tracejado preto"));
        Assert.That(s.Running, Is.Null);

        s.Begin(60);
        s.Load(Pack.Replace("\"id\": 60", "\"id\": 61"));
        Assert.That(s.Running, Is.Null);
        Assert.That(s.Results.Select(r => (r.Id, r.Outcome)).Last(), Is.EqualTo((60, HandTestOutcome.Stopped)));
    }

    [Test]
    public void A_result_the_disk_refuses_is_kept_said_and_written_with_the_next_one_in_order()
    {
        // Sourcery on fork #403: a result the disk refused was only a warning in the log, shown as done, and lost at the
        // next start. Now it waits, the operator is told (a toast, the window, the bug report) and it is written before
        // the next result.
        var s = New();
        s.Load(Pack);
        var told = new List<string>();
        s.WriteFailed += told.Add;
        var results = Path.Combine(_folder, HandTestService.ResultsFile);
        Directory.CreateDirectory(results);                    // a folder where the file goes: the disk refuses it

        s.Begin(73);
        s.Mark(0, HandTestMark.AsExpected);
        var r = s.Finish(passed: true);
        Assert.That(r, Is.Not.Null);
        Assert.That(s.Results.Single().Id, Is.EqualTo(73));   // shown as done
        Assert.That((s.Unwritten, s.WriteError is not null), Is.EqualTo((1, true)));
        Assert.That(told.Single(), Does.Contain("not saved on the disk").And.Contain("1 waiting"));
        var unsaved = Page(s).GetProperty("unsaved");
        Assert.That(unsaved.GetProperty("count").GetInt32(), Is.EqualTo(1));
        Assert.That(unsaved.GetProperty("why").GetString(), Is.Not.Empty);
        Assert.That(s.Report(), Does.Contain("NOT SAVED ON THE DISK: 1 results"));

        s.Begin(60);
        s.Stop();
        Assert.That(s.Unwritten, Is.EqualTo(2));
        Assert.That(told, Has.Count.EqualTo(2));

        Directory.Delete(results);                             // the disk takes it again
        s.Begin(73);
        s.Finish(passed: false);
        Assert.That((s.Unwritten, s.WriteError), Is.EqualTo((0, (string?)null)));
        Assert.That(Page(s).GetProperty("unsaved").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(s.Report(), Does.Not.Contain("NOT SAVED"));

        var again = New();
        Assert.That(again.Results.Select(x => (x.Id, x.Outcome)), Is.EqualTo(new[]
        {
            (73, HandTestOutcome.Passed), (60, HandTestOutcome.Stopped), (73, HandTestOutcome.Failed),
        }));
    }

    [Test]
    public void A_result_after_a_line_cut_short_is_written_on_a_line_of_its_own()
    {
        // Sourcery on fork #403: a power cut can leave the last line without its line break, and the next result was
        // appended onto it, so both were lost.
        var s = New();
        s.Load(Pack);
        s.Begin(73);
        s.Finish(passed: true);
        var results = Path.Combine(_folder, HandTestService.ResultsFile);
        File.AppendAllText(results, "{\"test\":60,\"outc");     // cut short: no line break
        s.Begin(60);
        s.Stop();

        Assert.That(File.ReadAllText(results), Does.EndWith("}\n"));
        var again = New();
        Assert.That(again.Results.Select(r => (r.Id, r.Outcome)),
            Is.EqualTo(new[] { (73, HandTestOutcome.Passed), (60, HandTestOutcome.Stopped) }));
    }

    private static string ResultLine(int id) =>
        "{\"test\":" + id + ",\"title\":\"Teste " + id + " ção\",\"outcome\":\"passed\",\"note\":\"\",\"started\":\"2026-11-30T15:00:00.0000000+00:00\"," +
        "\"finished\":\"2026-11-30T15:10:00.0000000+00:00\",\"steps\":[\"ok\",\"\"],\"seen\":[\"0:05 step 1: Toast: " + new string('x', 150) + "\"],\"setup\":\"\",\"build\":\"b\"}";

    [Test]
    public void Only_the_newest_results_are_read_from_a_long_file_from_its_end()
    {
        // Sourcery on fork #403: the file keeps every result, and all of it was read on the host loop at each start.
        // Now only the newest ResultsKept are read, back from the end (the file is several blocks long here).
        Directory.CreateDirectory(_folder);
        var lines = Enumerable.Range(1, 1200).Select(ResultLine).ToList();
        lines.Insert(1190, "{\"test\":9999,\"ti");             // a line cut short in the middle
        File.WriteAllText(Path.Combine(_folder, HandTestService.ResultsFile), string.Join("\n", lines) + "\n{\"test\":77,\"tit");
        Assert.That(new FileInfo(Path.Combine(_folder, HandTestService.ResultsFile)).Length, Is.GreaterThan(3 * 64 * 1024));

        var s = New();
        Assert.That(s.Results.Select(r => r.Id), Is.EqualTo(Enumerable.Range(1200 - HandTestService.ResultsKept + 1, HandTestService.ResultsKept)));
        Assert.That(s.Results[^1].Title, Is.EqualTo("Teste 1200 ção"));

        // A file shorter than that is read whole, its last line's break or none.
        File.WriteAllText(Path.Combine(_folder, HandTestService.ResultsFile), ResultLine(1) + "\n" + ResultLine(2));
        Assert.That(New().Results.Select(r => r.Id), Is.EqualTo(new[] { 1, 2 }));
        File.WriteAllText(Path.Combine(_folder, HandTestService.ResultsFile), "\n" + ResultLine(3) + "\n\n");
        Assert.That(New().Results.Select(r => r.Id), Is.EqualTo(new[] { 3 }));
    }

    [TestCase("\"outcome\":\"passed\",", "", "no outcome")]
    [TestCase("\"outcome\":\"passed\",", "\"outcome\":\"maybe\",", "an outcome not known")]
    [TestCase("\"started\":\"2026-11-30T15:00:00.0000000+00:00\",", "\"started\":\"yesterday\",", "a time that does not read")]
    [TestCase("\"started\":\"2026-11-30T15:00:00.0000000+00:00\",", "", "no start")]
    [TestCase("\"steps\":[\"ok\",\"\"],", "", "no steps")]
    [TestCase("\"steps\":[\"ok\",\"\"],", "\"steps\":[\"ok\",\"perhaps\"],", "a mark not known")]
    [TestCase("\"steps\":[\"ok\",\"\"],", "\"steps\":[\"ok\",1],", "a mark that is not text")]
    [TestCase("\"title\":\"Teste 5 ção\",", "\"title\":7,", "a title that is not text")]
    [TestCase("\"test\":5,", "\"test\":\"5\",", "a number in quotes")]
    [TestCase("\"test\":5,", "\"test\":0,", "test 0")]
    [TestCase("\"note\":\"\",", "\"note\":5,", "a note that is not text")]
    [TestCase("\"setup\":\"\",", "\"setup\":true,", "a setup that is not text")]
    public void A_results_line_with_a_field_that_does_not_read_is_left_out(string field, string written, string what)
    {
        // Sourcery on fork #403: such a line was taken, its outcome "stopped", its times the year 1.
        Assert.That(HandTestService.ReadResult(ResultLine(5)), Is.Not.Null);
        var line = ResultLine(5).Replace(field, written);
        Assert.That(line, Is.Not.EqualTo(ResultLine(5)), "the case changes the line");
        Assert.That(HandTestService.ReadResult(line), Is.Null, what);
    }

    [Test]
    public void A_results_line_written_before_the_setup_and_what_was_seen_is_still_read()
    {
        var older = ResultLine(5).Replace(",\"seen\":[\"0:05 step 1: Toast: " + new string('x', 150) + "\"]", "").Replace(",\"setup\":\"\"", "").Replace(",\"build\":\"b\"", "");
        Assert.That(older, Does.Not.Contain("seen").And.Not.Contain("setup").And.Not.Contain("build"));
        var r = HandTestService.ReadResult(older)!;
        Assert.That((r.Id, r.Outcome, r.Seen.Count, r.Setup, r.Build), Is.EqualTo((5, HandTestOutcome.Passed, 0, "", "")));
        Assert.That(r.Marks, Is.EqualTo(new[] { HandTestMark.AsExpected, HandTestMark.None }));
    }

    [Test]
    public void The_page_is_sent_the_pack_the_test_being_done_and_the_results_with_a_new_version_at_each_change()
    {
        var s = New();
        long v0 = s.Snapshot.Version;
        s.Load(Pack);
        Assert.That(s.Snapshot.Version, Is.GreaterThan(v0));
        Assert.That(s.Snapshot.Json, Does.Contain("Sprayer + Wi-Fi"));   // "+" as written

        var page = Page(s);
        var t = page.GetProperty("pack").GetProperty("tests")[0];
        Assert.That(t.GetProperty("title").GetString(), Is.EqualTo("Viragem antes da vala"));
        Assert.That(t.GetProperty("steps")[0].GetProperty("do").GetString(), Is.EqualTo("Toca em Low"));
        Assert.That(page.GetProperty("run").ValueKind, Is.EqualTo(JsonValueKind.Null));

        s.Begin(73);
        s.Mark(0, HandTestMark.NotAsExpected);
        page = Page(s);
        var run = page.GetProperty("run");
        Assert.That(run.GetProperty("id").GetInt32(), Is.EqualTo(73));
        Assert.That(run.GetProperty("marks").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "not", "", "" }));

        long v1 = s.Snapshot.Version;
        s.SetNote("");                                     // the same note: nothing changes
        s.GoTo(0);                                         // the step already shown
        Assert.That(s.Snapshot.Version, Is.EqualTo(v1));

        s.Stop();
        page = Page(s);
        Assert.That(page.GetProperty("results")[0].GetProperty("outcome").GetString(), Is.EqualTo("stopped"));
    }

    [Test]
    public void The_bug_report_says_the_pack_the_test_being_done_and_the_last_results()
    {
        var s = New();
        Assert.That(s.Report(), Does.Contain("Pack: none"));
        s.Load(Pack);
        s.Begin(60);
        s.Finish(passed: true);
        s.Begin(73);
        s.Mark(0, HandTestMark.AsExpected);
        s.Mark(1, HandTestMark.NotAsExpected);
        s.Finish(passed: false);
        s.Begin(73);
        s.Mark(0, HandTestMark.NotAsExpected);
        s.SetNote("vala longe");

        var report = s.Report();
        Assert.That(report, Does.Contain("Pack: \"Pack\" (2026-11-30), 2 tests"));
        Assert.That(report, Does.Contain("Being done: test 73 \"Viragem antes da vala\", step 1 of 3"));
        Assert.That(report, Does.Contain("  step 1: NOT as expected\n    do: Toca em Low\n    should: Tracejado castanho\n  step 2: not said\n    do: Conduz\n"));
        Assert.That(report, Does.Contain("note: vala longe"));
        Assert.That(report, Does.Contain("test 60 passed [-]"), "a step not said");
        Assert.That(report, Does.Contain("test 73 failed [ok not -]"));
    }

    [Test]
    public void The_bug_report_made_after_a_test_fails_has_its_steps_and_what_was_said_of_each()
    {
        // Sourcery on fork #403: a failed test's bug report is made just after it ends, and hand_tests.txt had its marks
        // only ("[ok not -]"), not the steps they were said of.
        var s = New();
        s.Load(Pack);
        s.Begin(73);
        s.Mark(0, HandTestMark.AsExpected);
        s.Mark(1, HandTestMark.NotAsExpected);
        s.Finish(passed: false);

        var report = s.Report();
        Assert.That(report, Does.Contain("Last test ended: test 73 \"Viragem antes da vala\", failed\n"
            + "  step 1: as expected\n    do: Toca em Low\n    should: Tracejado castanho\n"
            + "  step 2: NOT as expected\n    do: Conduz\n"
            + "  step 3: not said\n    do: Mede\n"));

        // The pack loaded since has other steps for it: said, not guessed.
        s.Load(Pack.Replace("{ \"do\": \"Conduz\" }, { \"do\": \"Mede\" }", "{ \"do\": \"Conduz\" }"));
        Assert.That(s.Report(), Does.Contain("(the steps' words are not in the pack loaded now)\n  step 1: as expected\n  step 2: NOT as expected\n"));
    }

    [Test]
    public void A_write_off_the_host_loop_throws_in_a_debug_build()
    {
        var s = new HandTestService(new OtherThread(), null, _folder, () => _now);
#if DEBUG
        Assert.Throws<InvalidOperationException>(() => s.Load(Pack));
#else
        Assert.Pass("The check is compiled in debug builds only");
#endif
    }

    [Test]
    public void The_profiles_to_put_back_are_kept_on_the_disk_while_the_test_runs_and_offered_after_a_restart()
    {
        // Sourcery on fork #406: the pair to put back lived only in memory, so an app stopped during the test left the
        // test's profiles in use and nothing knew the ones before.
        var s = New();
        Assert.That(s.Load(SetupPack), Is.Null);
        s.Begin(9);
        s.SetupBegun();
        s.SetupDone("profiles Puma and Boom loaded", "Old tractor", "Old boom");
        var file = Path.Combine(_folder, HandTestService.PutBackFile);
        Assert.That(File.Exists(file), Is.True, "kept on the disk while the test runs");

        var restarted = New();   // the app stopped during the test, and started again
        restarted.ReadFolder();
        Assert.That(restarted.Stranded, Is.EqualTo(new HandTestPutBack(9, "Ditch", "Old tractor", "Old boom")));
        var stranded = Page(restarted).GetProperty("stranded");
        Assert.That((stranded.GetProperty("test").GetInt32(), stranded.GetProperty("vehicle").GetString(), stranded.GetProperty("tool").GetString()),
            Is.EqualTo((9, "Old tractor", "Old boom")));
        Assert.That(restarted.Report(), Does.Contain("The app stopped during test 9").And.Contain("Old tractor and Old boom"));

        // The next test that loads profiles puts back the ones before test 9, not test 9's own.
        restarted.Begin(9);
        restarted.SetupBegun();
        restarted.SetupDone("profiles Puma and Boom loaded", "Puma", "Boom");
        Assert.That((restarted.Running!.RestoreVehicle, restarted.Running.RestoreTool), Is.EqualTo(("Old tractor", "Old boom")));
        Assert.That(restarted.Stranded, Is.Null);
        Assert.That(File.Exists(file), Is.True);
        restarted.Stop();
        Assert.That(File.Exists(file), Is.False, "put back (or said to be put back by hand) at the end: no longer kept");
        Assert.That(New().Stranded, Is.Null);
    }

    [Test]
    public void Profiles_left_by_a_test_the_app_stopped_during_can_be_left_as_they_are()
    {
        var s = New();
        Assert.That(s.Load(SetupPack), Is.Null);
        s.Begin(9);
        s.SetupBegun();
        s.SetupFailed("The field Farm did not open", "Old tractor", "Old boom");   // a refused setup keeps them too
        var restarted = New();
        restarted.ReadFolder();
        Assert.That(restarted.Stranded, Is.Not.Null);

        restarted.ForgetStranded();
        Assert.That(restarted.Stranded, Is.Null);
        Assert.That(Page(restarted).GetProperty("stranded").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(File.Exists(Path.Combine(_folder, HandTestService.PutBackFile)), Is.False);
    }

    [TestCase("{\"test\":9,\"vehicle\":1,\"tool\":\"Boom\"}")]
    [TestCase("{\"test\":\"9\",\"vehicle\":\"Puma\",\"tool\":\"Boom\"}")]
    [TestCase("{\"test\":9,\"vehicle\":\"\",\"tool\":\"\"}")]
    [TestCase("not json")]
    public void A_put_back_file_that_does_not_read_is_left_alone(string text)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, HandTestService.PutBackFile), text);
        var s = New();
        s.ReadFolder();
        Assert.That(s.Stranded, Is.Null);
        Assert.That(File.Exists(Path.Combine(_folder, HandTestService.PutBackFile)), Is.True);
    }

    [Test]
    public void A_line_told_before_the_steps_were_shown_is_not_put_with_the_test()
    {
        // Sourcery on fork #406: lines are posted to the host loop from other threads; one told before this test's steps
        // were shown (the end of the test before) is not this test's.
        var s = New();
        Assert.That(s.Load(SetupPack), Is.Null);
        s.Begin(2);
        var shown = _now;
        s.Seen("Toast: told before", shown.AddMilliseconds(-5));
        s.Seen("Toast: told during", shown.AddSeconds(3));
        s.Seen("Toast: told now");
        Assert.That(s.Running!.Seen.Select(x => x.What), Is.EqualTo(new[] { "Toast: told during", "Toast: told now" }));
        Assert.That(s.Running.Seen[0].Seconds, Is.EqualTo(3), "timed from when it was told");
    }

    private const string SetupPack = """
        { "format": "agopenweb-hand-tests", "version": 2, "name": "Pack",
          "tests": [
            { "id": 9, "title": "Ditch", "steps": [ { "do": "Drive" }, { "do": "Look" } ],
              "setup": { "needs": ["simulator"], "vehicle": "Puma", "field": "Farm", "copy": "Farm - test 9", "track": "Curve",
                         "obstacles": [ { "name": "Ditch", "circle": [0, 0, 5], "level": "low" } ],
                         "tracks": [ { "name": "Curve", "points": [[0,0],[5,5],[10,5]] } ],
                         "job": "new", "skip": { "mode": "ignoreWorked", "rows": 2 } } },
            { "id": 2, "title": "No setup", "steps": [ { "do": "Look" } ] } ] }
        """;

    [Test]
    public void A_test_with_a_setup_shows_it_first_and_its_steps_only_once_it_is_prepared()
    {
        var s = New();
        Assert.That(s.Load(SetupPack), Is.Null);
        s.Begin(9);
        Assert.That(s.Running!.Setup, Is.EqualTo(HandTestSetupStage.Planned));
        Assert.That(Page(s).GetProperty("run").GetProperty("setup").GetString(), Is.EqualTo("planned"));

        s.Mark(0, HandTestMark.AsExpected);
        s.GoTo(1);
        Assert.That((s.Running.Step, s.Running.Marks[0]), Is.EqualTo((0, HandTestMark.None)), "no step is said before the setup is done");
        Assert.That(s.Finish(passed: true), Is.Null, "nor the test passed");

        s.SetupBegun();
        s.SetupDoing("Opening the field Farm - test 9");
        Assert.That((s.Running.Setup, s.Running.SetupNote), Is.EqualTo((HandTestSetupStage.Preparing, "Opening the field Farm - test 9")));
        s.SetupDone("Field Farm - test 9 open; track Curve chosen", "Old tractor", "Old boom");
        Assert.That(s.Running.Setup, Is.EqualTo(HandTestSetupStage.Ready));
        var run = Page(s).GetProperty("run");
        Assert.That((run.GetProperty("setup").GetString(), run.GetProperty("setupNote").GetString(), run.GetProperty("restore").GetBoolean()),
            Is.EqualTo(("ready", "Field Farm - test 9 open; track Curve chosen", true)));

        s.Mark(0, HandTestMark.AsExpected);
        Assert.That(s.Running.Step, Is.EqualTo(1));
        HandTestRun? ended = null;
        s.Ended += r => ended = r;
        var result = s.Finish(passed: true)!;
        Assert.That(result.Setup, Is.EqualTo("app"));
        Assert.That((ended!.RestoreVehicle, ended.RestoreTool), Is.EqualTo(("Old tractor", "Old boom")), "the profiles to put back go with the end");

        using var line = JsonDocument.Parse(File.ReadAllLines(Path.Combine(_folder, HandTestService.ResultsFile))[0]);
        Assert.That(line.RootElement.GetProperty("setup").GetString(), Is.EqualTo("app"));
        Assert.That(New().Report(), Does.Contain("test 9 passed [ok -] setup: app"), "read back with how it was set up");
    }

    [Test]
    public void A_setup_that_fails_says_why_can_be_tried_again_or_left_to_the_operator()
    {
        var s = New();
        s.Load(SetupPack);
        s.Begin(9);
        s.SetupBegun();
        s.SetupFailed("This test is done with the simulator: turn it on", "Old tractor", "");
        Assert.That((s.Running!.Setup, s.Running.SetupNote), Is.EqualTo((HandTestSetupStage.Failed, "This test is done with the simulator: turn it on")));
        Assert.That(Page(s).GetProperty("run").GetProperty("setup").GetString(), Is.EqualTo("failed"));

        s.SetupBegun();
        Assert.That((s.Running.Setup, s.Running.SetupNote), Is.EqualTo((HandTestSetupStage.Preparing, "")), "Prepare again");
        s.SetupFailed("Still off");
        Assert.That(s.Running.RestoreVehicle, Is.EqualTo("Old tractor"), "a profile loaded by a try before is still put back");

        s.SetupByHand();
        Assert.That(s.Running.Setup, Is.EqualTo(HandTestSetupStage.ByHand));
        s.SetupDone("late", "", "");
        Assert.That(s.Running.Setup, Is.EqualTo(HandTestSetupStage.ByHand), "a setup finishing after the operator took it over changes nothing");
        s.Mark(0, HandTestMark.NotAsExpected);
        Assert.That(s.Finish(passed: false)!.Setup, Is.EqualTo("by hand"));
    }

    [Test]
    public void A_test_stopped_before_its_setup_is_done_says_so_and_one_with_none_has_no_setup()
    {
        var s = New();
        s.Load(SetupPack);
        s.Begin(9);
        Assert.That(s.Stop()!.Setup, Is.EqualTo("not prepared"));
        s.Begin(2);
        Assert.That(s.Running!.Setup, Is.EqualTo(HandTestSetupStage.None));
        s.SetupBegun();
        Assert.That(s.Running.Setup, Is.EqualTo(HandTestSetupStage.None), "nothing to prepare");
        Assert.That(s.Finish(passed: true)!.Setup, Is.Empty);
        Assert.That(Page(s).GetProperty("pack").GetProperty("tests")[1].GetProperty("setup").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public void The_page_is_sent_what_the_app_will_do_for_a_test()
    {
        var s = New();
        s.Load(SetupPack);
        var su = Page(s).GetProperty("pack").GetProperty("tests")[0].GetProperty("setup");
        Assert.That(su.GetProperty("needs")[0].GetString(), Is.EqualTo("simulator"));
        Assert.That((su.GetProperty("vehicle").GetString(), su.GetProperty("tool").GetString(), su.GetProperty("field").GetString(),
                su.GetProperty("copy").GetString(), su.GetProperty("track").GetString()),
            Is.EqualTo(("Puma", "", "Farm", "Farm - test 9", "Curve")));
        var ditch = su.GetProperty("obstacles")[0];
        Assert.That((ditch.GetProperty("name").GetString(), ditch.GetProperty("level").GetString(), ditch.GetProperty("at").GetString(), ditch.GetProperty("tree").GetBoolean()),
            Is.EqualTo(("Ditch", "low", "turn", true)));
        Assert.That(su.GetProperty("tracks")[0].GetString(), Is.EqualTo("Curve"));
        Assert.That(su.TryGetProperty("points", out _), Is.False, "the page is not sent the points: they are drawn in the copy, not on the screen");
        Assert.That((su.GetProperty("job").GetString(), su.GetProperty("skip").GetProperty("mode").GetString(), su.GetProperty("skip").GetProperty("rows").GetInt32()),
            Is.EqualTo(("new", "ignoreWorked", 2)), "the new job and the U-turn skip, so the page lists them before Prepare");
    }

    [Test]
    public void What_the_app_tells_the_operator_is_noted_with_the_test_only_while_its_steps_are_shown()
    {
        var s = New();
        s.Load(SetupPack);
        s.Seen("Toast: before any test");
        s.Begin(9);
        s.Seen("Toast: field opened");                        // the setup's own: not the test's
        s.SetupBegun();
        s.SetupDone("done", "", "");
        _now = _now.AddSeconds(65);
        s.Seen("Toast: AutoSteer off: end of the pass and no U-turn here.\nTurn by hand.");
        s.Mark(0, HandTestMark.AsExpected);
        _now = _now.AddSeconds(10);
        s.Seen("AutoSteer off at 7.2 km/h");
        s.Seen("   ");

        var run = s.Running!;
        Assert.That(run.Seen.Select(x => x.ToString()), Is.EqualTo(new[]
        {
            "1:05 step 1: Toast: AutoSteer off: end of the pass and no U-turn here. Turn by hand.",
            "1:15 step 2: AutoSteer off at 7.2 km/h",
        }), "since the steps were shown, the step on the screen, one line");
        var page = Page(s).GetProperty("run");
        Assert.That(page.GetProperty("seenCount").GetInt32(), Is.EqualTo(2));
        Assert.That(page.GetProperty("seen")[1].GetProperty("what").GetString(), Is.EqualTo("AutoSteer off at 7.2 km/h"));
        Assert.That(page.GetProperty("seen")[1].GetProperty("t").GetInt32(), Is.EqualTo(75));
        Assert.That(s.Report(), Does.Contain("  seen: 1:15 step 2: AutoSteer off at 7.2 km/h"));

        var result = s.Finish(passed: false)!;
        Assert.That(result.Seen, Has.Count.EqualTo(2));
        using var line = JsonDocument.Parse(File.ReadAllLines(Path.Combine(_folder, HandTestService.ResultsFile))[0]);
        Assert.That(line.RootElement.GetProperty("seen")[1].GetString(), Is.EqualTo("1:15 step 2: AutoSteer off at 7.2 km/h"));
        var again = New();
        Assert.That(again.Report(), Does.Contain("Seen by the app during test 9:\n  1:05 step 1: Toast: AutoSteer off"),
            "read back, and in the bug report made just after a failed test");
        s.Seen("Toast: after the test");
        Assert.That(s.Running, Is.Null);
    }

    [Test]
    public void A_test_keeps_the_last_of_what_it_was_told_and_counts_them_all()
    {
        var s = New();
        s.Load(Pack);
        s.Begin(60);
        for (int i = 1; i <= HandTestService.MaxSeen + 5; i++) s.Seen("Toast: " + i + " " + new string('x', HandTestService.MaxSeenText));
        var run = s.Running!;
        Assert.That((run.Seen.Count, run.SeenCount), Is.EqualTo((HandTestService.MaxSeen, HandTestService.MaxSeen + 5)));
        Assert.That(run.Seen[0].What, Does.StartWith("Toast: 6 "));
        Assert.That(run.Seen[^1].What, Has.Length.EqualTo(HandTestService.MaxSeenText));
        Assert.That(s.Report(), Does.Contain("seen by the app: the last 100 of 105"));
    }

    [Test]
    public void The_page_is_sent_where_the_simulator_is_put()
    {
        var s = New();
        s.Load(SetupPack.Replace("\"track\": \"Curve\",", "\"track\": \"Curve\", \"start\": [-400, 120.5, 90],"));
        var start = Page(s).GetProperty("pack").GetProperty("tests")[0].GetProperty("setup").GetProperty("start");
        Assert.That(start.EnumerateArray().Select(x => x.GetDouble()), Is.EqualTo(new[] { -400, 120.5, 90 }));
        Assert.That(Page(s).GetProperty("pack").GetProperty("tests")[1].ValueKind, Is.EqualTo(JsonValueKind.Object));
    }

    private static JsonElement Page(HandTestService s) => JsonDocument.Parse(s.Snapshot.Json).RootElement;

    /// <summary>A host loop the caller is not on.</summary>
    private sealed class OtherThread : AgOpenWeb.Services.Interfaces.IUiDispatcher
    {
        public bool CheckAccess() => false;
        public void Post(Action action, AgOpenWeb.Services.Interfaces.UiDispatcherPriority priority = default) => action();
        public System.Threading.Tasks.Task InvokeAsync(Action action, AgOpenWeb.Services.Interfaces.UiDispatcherPriority priority = default) { action(); return System.Threading.Tasks.Task.CompletedTask; }
    }
}
