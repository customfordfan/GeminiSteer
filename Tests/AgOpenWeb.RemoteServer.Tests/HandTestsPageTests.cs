// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The guided hand tests on the page (fork only, Docs/HAND_TESTS.md): the HandTests frame carries the service's JSON
/// as written, the page decodes it with the same type number, and the one window (list, then the test being done) is
/// in the page with every element its script reaches. The pack's words are the tester's: the script puts them in with
/// textContent only.
/// </summary>
[TestFixture]
public class HandTestsPageTests
{
    [Test]
    public void The_frame_is_its_type_and_the_json_as_utf8_after_its_length()
    {
        const string json = "{\"pack\":{\"name\":\"Viragem + vala\"}}";
        var frame = WireCodec.EncodeHandTests(json);
        var bytes = Encoding.UTF8.GetBytes(json);
        Assert.Multiple(() =>
        {
            Assert.That(frame[0], Is.EqualTo(WireCodec.HandTests));
            Assert.That(BitConverter.ToInt32(frame, 1), Is.EqualTo(bytes.Length));
            Assert.That(Encoding.UTF8.GetString(frame, 5, frame.Length - 5), Is.EqualTo(json));
        });
    }

    [Test]
    public void The_page_decodes_the_frame_with_the_same_type_number()
    {
        var transport = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        Assert.That(transport, Does.Contain("HAND_TESTS: " + WireCodec.HandTests + " "));
        Assert.That(transport, Does.Contain("case TYPE.HAND_TESTS:"));
        Assert.That(transport, Does.Contain("handlers.onHandTests(ht)"));
        Assert.That(File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js")), Does.Contain("onHandTests(s) { HandTests.set(s); }"));
    }

    [Test]
    public void Every_element_the_window_s_script_reaches_is_in_the_page()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js"));
        var ids = System.Text.RegularExpressions.Regex.Matches(js, @"\$\('([a-z0-9-]+)'\)").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.That(ids, Does.Contain("ht-win").And.Contain("fm-handtests").And.Contain("ht-ok"));
        foreach (var id in ids)
            Assert.That(html, Does.Contain("id=\"" + id + "\""), id);
        Assert.That(html, Does.Contain("<script src=\"/js/hand-tests.js\"></script>"));
    }

    [Test]
    public void The_testers_words_are_put_in_as_text_never_as_html()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js"));
        Assert.That(js, Does.Not.Contain("innerHTML").And.Not.Contain("insertAdjacentHTML").And.Not.Contain("outerHTML"));
    }

    [Test]
    public void The_window_sends_only_hand_test_commands()
    {
        // It guides and records; it changes nothing else in the app (no AutoSteer, sections, Bench, settings).
        var sent = Sent(File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js")));
        Assert.That(sent, Is.Not.Empty);
        Assert.That(sent, Has.All.StartsWith("handtest."));
    }

    [Test]
    public void A_send_in_any_quotes_is_read_and_one_by_a_name_alone_is_refused()
    {
        // Sourcery on fork #403: single quotes alone let a command in double quotes or a template through the test above.
        var quoted = Sends("transport.send('handtest.a|' + x); transport.send(\"autosteer.on\"); transport.send( `sim.x|${y}`);");
        Assert.That(quoted.Read, Is.EqualTo(new[] { "handtest.a", "autosteer.on", "sim.x" }));
        Assert.That(quoted.All, Is.EqualTo(3));
        var byName = Sends("const c = 'autosteer.on'; transport.send(c);");
        Assert.That((byName.All, byName.Read.Count), Is.EqualTo((1, 0)), "a send not read is counted, and Sent fails on it");
    }

    [Test]
    public void The_note_typed_is_sent_before_its_box_closes_and_the_bug_report_names_the_step_said_not_as_expected()
    {
        // Sourcery on fork #403: closing the note box put the saved note back over the one typed, and a failed test's
        // bug report named the step on the screen, not the one said NOT as expected.
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js"));
        Assert.That(js, Does.Contain("on('ht-notebtn', () => { if (noteOpen) saveNote();"));
        Assert.That(js, Does.Contain("on('ht-ok', () => { if (run()) { saveNote();"));
        Assert.That(js, Does.Contain("on('ht-not', () => { if (run()) { saveNote();"));
        Assert.That(js, Does.Contain("const firstNot = run.marks.indexOf('not');"));
        // Results the disk refused are said in the window until they are written.
        Assert.That(js, Does.Contain("$('ht-unsaved').hidden = !unsaved;"));
    }

    [Test]
    public void The_bug_report_opened_from_the_menu_is_the_test_s_being_done_never_the_test_before()
    {
        // Renato, tests 61 and 62 (6 Dec 2026): test 61's failed report stayed written in the panel's boxes, and test
        // 62's Bug Report Dump step made a dump named and described as test 61.
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js"));
        var menu = File.ReadAllText(Path.Combine(WwwRoot(), "js", "app-menu.js"));
        // The menu's own listener opens the panel; the window's, on the same button, writes its boxes.
        Assert.That(menu, Does.Contain("document.getElementById('fm-bugreport').addEventListener('pointerdown'"));
        Assert.That(js, Does.Contain("$('fm-bugreport').addEventListener('pointerdown', onBugReportOpened);"));
        Assert.That(js, Does.Contain("$('br-submit').addEventListener('pointerdown', onBugReportMade);"));
        // While a test is being done: its own report, at the step it is on, with the note typed; with none, a report
        // made, or one written for a test as the panel opened and never asked for, is cleared; words the operator typed
        // are left alone (what each does: the tests below, the page's script run in node).
        Assert.That(js, Does.Contain("if (!boxesAreOurs()) return;"));
        Assert.That(js, Does.Contain("writeReport(stepReport(run), 'step', run.id, made || added === null ? '' : added);"));
        Assert.That(js, Does.Contain("else if (written && (boxesAsWritten() ? madeNow() || written.pressed === null : madeNow())) writeReport({ title: '', desc: '' }, null, null);"));
        // A sentence added to the description of a report asked for is part of it, kept apart from the window's words;
        // each press is made once the host says it saved that report.
        Assert.That(js, Does.Contain("written = Object.assign({}, written, { sent: b.desc, pressed: hostReportStatus(), made: false });"));
        // Create waits, in the capture phase, for a command of the window still on its way.
        Assert.That(js, Does.Contain("document.addEventListener('pointerdown', holdCreate, true);"));
        // The note as the host keeps it.
        Assert.That(js, Does.Contain("const MAX_NOTE = " + AgOpenWeb.Services.HandTests.HandTestService.MaxNote + "; // HandTestService.MaxNote"));
        // The failed test's report goes through the same writer, so the next opening knows it.
        Assert.That(js, Does.Contain("writeReport(reportText(t, run, true), 'failed', t.id, added);"));
    }

    // Sourcery on fork #602 (7 Dec 2026), each point as the page does it: hand-tests.js run in node over a page of
    // stand-in elements, the app menu's own listener opening the panel as js/app-menu.js does.

    [Test]
    public void The_note_typed_and_not_saved_is_in_the_report_and_sent_first()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            $('ht-notebtn').click();
            $('ht-note').value = 'the list kept the sprayer';
            press('fm-bugreport');
            press('br-submit');                                // Create before the note's frame (Sourcery on fork #618)
            const before = sent.slice();                       // and nothing asked for until it is here (its fourth round)
            HandTests.set(frame(run(62, 0, [], 'the list kept the sprayer')));
            out({ before, sent, desc: $('br-desc').value });
            """);
        Assert.That(r, Does.Contain("\"before\":[\"handtest.note|the list kept the sprayer\"]"));
        Assert.That(r, Does.Contain("\"sent\":[\"handtest.note|the list kept the sprayer\",\"app.bugReport|Hand test 62, step 1: Drill on the map\"]"));
        Assert.That(r, Does.Contain("Note: the list kept the sprayer"));
    }

    [Test]
    public void A_step_that_reaches_the_page_after_the_panel_opened_is_the_step_in_the_report_until_it_is_asked_for()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            const first = $('br-title').value;
            HandTests.set(frame(run(62, 1, ['ok'], '')));
            const followed = $('br-title').value;
            press('br-submit');
            HandTests.set(frame(run(62, 0, ['ok'], '')));
            const asked = $('br-title').value;
            out([first, followed, asked]);
            """);
        Assert.That(r, Is.EqualTo("[\"Hand test 62, step 1: Drill on the map\",\"Hand test 62, step 2: Drill on the map\",\"Hand test 62, step 2: Drill on the map\"]"));
    }

    [Test]
    public void A_report_the_host_never_saved_is_kept_and_one_it_saved_is_cleared_once_no_test_is_being_done()
    {
        var r = RunPage("""
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_map-froze_20261206_180000.zip';
            HandTests.set(frame(run(61, 1, ['ok', 'not'], '')));
            $('ht-failed').click();                       // the verdict: failed, and a bug report now
            HandTests.set(frame(null));
            const failed = $('br-title').value;
            press('br-submit');                           // asked for, and the host never says it is saved
            press('fm-bugreport');
            const kept = $('br-title').value;
            appInfo.bugReportStatus = 'Error: the disk is full';
            press('fm-bugreport');
            const keptAfterError = $('br-title').value;
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-61-failed--vehicle-and-tool-picked_20261206_190000.zip';
            press('fm-bugreport');
            out([failed, kept, keptAfterError, $('br-title').value, $('br-desc').value]);
            """);
        Assert.That(r, Is.EqualTo("[\"Hand test 61 failed: Vehicle and tool picked\",\"Hand test 61 failed: Vehicle and tool picked\",\"Hand test 61 failed: Vehicle and tool picked\",\"\",\"\"]"));
    }

    [Test]
    public void A_report_written_again_with_the_same_words_keeps_what_became_of_it()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            press('br-submit');
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-62--step-1--drill-on-the-map_20261206_191700.zip';
            press('fm-bugreport');                        // opened again on the same step: the same words
            HandTests.set(frame(run(62, 1, ['ok'], ''))); // made: a step after it does not write it again
            const made = $('br-title').value;
            HandTests.set(frame(null));
            press('fm-bugreport');
            out([made, $('br-title').value]);
            """);
        Assert.That(r, Is.EqualTo("[\"Hand test 62, step 1: Drill on the map\",\"\"]"));
    }

    [Test]
    public void A_report_opened_for_a_test_and_never_asked_for_is_cleared_and_the_operator_s_words_never_are()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            HandTests.set(frame(null));
            press('fm-bugreport');
            const cleared = $('br-title').value;
            $('br-title').value = 'Map froze';
            HandTests.set(frame(run(61, 0, [], '')));
            press('fm-bugreport');
            out([cleared, $('br-title').value]);
            """);
        Assert.That(r, Is.EqualTo("[\"\",\"Map froze\"]"));
    }

    // Sourcery on fork #618 (7 Dec 2026), each point as the page does it.

    [Test]
    public void A_report_counts_as_made_only_by_the_host_s_word_on_its_own_zip()
    {
        var r = RunPage("""
            HandTests.set(frame(run(61, 1, ['ok', 'not'], '')));
            $('ht-failed').click();
            HandTests.set(frame(null));
            press('br-submit');
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_map-froze_20261207_101500.zip'; // another report
            press('fm-bugreport');
            const keptForAnother = $('br-title').value;
            appInfo.bugReportStatus = 'Saved: C:\\AgOpenWeb\\BugReports\\bugreport_hand-test-61-failed--vehicle-and-tool-picked_20261207_101502.zip';
            press('fm-bugreport');
            out([keptForAnother, $('br-title').value]);
            """);
        Assert.That(r, Is.EqualTo("[\"Hand test 61 failed: Vehicle and tool picked\",\"\"]"));
    }

    [Test]
    public void Each_press_is_a_report_of_its_own_made_once_the_host_saves_it()
    {
        var r = RunPage("""
            HandTests.set(frame(run(61, 1, ['ok', 'not'], '')));
            $('ht-failed').click();
            HandTests.set(frame(null));
            press('br-submit');
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-61-failed--vehicle-and-tool-picked_20261207_101500.zip';
            $('br-desc').value += '\nThe tool list showed the drill.';
            press('br-submit');                               // asked for again, with a sentence added
            press('fm-bugreport');                            // the save before that press does not make it (its fourth round)
            const keptBeforeAnswer = $('br-desc').value.endsWith('The tool list showed the drill.');
            appInfo.bugReportStatus = 'Error: the disk is full';
            press('fm-bugreport');
            const keptAfterError = $('br-desc').value.endsWith('The tool list showed the drill.');
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-61-failed--vehicle-and-tool-picked_20261207_101530.zip';
            press('fm-bugreport');
            out([keptBeforeAnswer, keptAfterError, $('br-desc').value]);
            """);
        Assert.That(r, Is.EqualTo("[true,true,\"\"]"));
    }

    [Test]
    public void A_sentence_the_operator_added_is_kept_and_the_report_still_follows_the_step()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            $('br-desc').value += '\nThe drill was drawn red.';
            HandTests.set(frame(run(62, 1, ['ok'], '')));     // a step that reaches the page with the panel open
            const followed = [$('br-title').value, $('br-desc').value.endsWith('\nThe drill was drawn red.'), $('br-desc').value.includes('1. Open the picker -> as expected')];
            $('bugreport').classList.remove('open');            // closed, and opened again at the next step
            HandTests.set(frame(run(62, 0, ['ok'], '')));
            press('fm-bugreport');
            out([followed, $('br-title').value, $('br-desc').value.endsWith('\nThe drill was drawn red.')]);
            """);
        Assert.That(r, Is.EqualTo("[[\"Hand test 62, step 2: Drill on the map\",true,true],\"Hand test 62, step 1: Drill on the map\",true]"));
    }

    [Test]
    public void Create_pressed_before_a_step_s_frame_waits_for_it_and_names_the_step_the_host_has()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            $('ht-ok').click();                                // as expected: the host moves the test to step 2
            press('br-submit');                                // pressed before that frame is here
            const held = sent.filter(c => c.startsWith('app.bugReport')).length;
            HandTests.set(frame(run(62, 1, ['ok'], '')));
            out([held, sent.filter(c => c.startsWith('app.bugReport'))]);
            """);
        Assert.That(r, Is.EqualTo("[0,[\"app.bugReport|Hand test 62, step 2: Drill on the map\"]]"));
    }

    [Test]
    public void Create_held_for_a_frame_that_does_not_come_sends_nothing_and_pressed_again_waits_for_it_still()
    {
        // Sourcery on fork #618's own review: after the second it sent the report all the same, from the words the page
        // last had, which may not be the test the host writes into the dump; and its third round: pressed again after
        // that, nothing was waited for and the report named the step before.
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            $('ht-ok').click();
            press('br-submit');
            press('br-submit');                                // pressed again while held: nothing more
            setTimeout(() => {
              const after = [sent.filter(c => c.startsWith('app.bugReport')).length, toasts.length];
              press('br-submit');                              // pressed again once told: the step is still on its way
              const heldAgain = sent.filter(c => c.startsWith('app.bugReport')).length;
              HandTests.set(frame(run(62, 1, ['ok'], '')));    // its frame
              out([after, heldAgain, sent.filter(c => c.startsWith('app.bugReport'))]);
            }, 1300);
            """);
        Assert.That(r, Is.EqualTo("[[0,1],0,[\"app.bugReport|Hand test 62, step 2: Drill on the map\"]]"));
    }

    // Sourcery on fork #618's own review (7 Dec 2026, its third round).

    [Test]
    public void A_step_marked_as_expected_again_is_waited_for_until_the_host_moves_the_test_on()
    {
        // Gone back to a step said as expected and said so again: the mark was there already, so the wait ended at
        // once and the report named the step the host had just left.
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, ['ok'], '')));
            press('fm-bugreport');
            $('ht-ok').click();
            press('br-submit');
            const held = sent.filter(c => c.startsWith('app.bugReport')).length;
            HandTests.set(frame(run(62, 1, ['ok'], '')));
            out([held, sent.filter(c => c.startsWith('app.bugReport'))]);
            """);
        Assert.That(r, Is.EqualTo("[0,[\"app.bugReport|Hand test 62, step 2: Drill on the map\"]]"));
    }

    [Test]
    public void Each_frame_is_looked_at_as_it_comes_and_a_command_the_host_does_not_take_is_not_waited_for()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            $('ht-ok').click();
            HandTests.set(frame(run(62, 1, ['ok'], '')));    // the mark's frame: step 2
            $('ht-back').click();
            HandTests.set(frame(run(62, 0, ['ok'], '')));    // and Back's
            press('fm-bugreport');
            press('br-submit');                                // nothing on its way
            $('ht-back').click();                              // on the first step: the host takes no step before it
            press('br-submit');
            out(sent.filter(c => c.startsWith('app.bugReport')));
            """);
        Assert.That(r, Is.EqualTo("[\"app.bugReport|Hand test 62, step 1: Drill on the map\",\"app.bugReport|Hand test 62, step 1: Drill on the map\"]"));
    }

    [Test]
    public void A_command_no_frame_shows_for_ten_seconds_is_no_longer_waited_for()
    {
        // The link lost it: waited for on every press, no report could be made from the window.
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            $('ht-ok').click();
            const then = Date.now;
            Date.now = () => then() + 10500;
            press('br-submit');
            out(sent.filter(c => c.startsWith('app.bugReport')));
            """);
        Assert.That(r, Is.EqualTo("[\"app.bugReport|Hand test 62, step 1: Drill on the map\"]"));
    }

    [Test]
    public void The_note_in_the_report_is_the_note_the_host_keeps()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            $('ht-notebtn').click();
            $('ht-note').value = 'first line\r\nsecond\tline\n' + 'x'.repeat(2100);   // a tab too: the panel sends it as a space
            press('fm-bugreport');
            const kept = ('first line second line ' + 'x'.repeat(2100)).slice(0, 2000);
            out([sent[0] === 'handtest.note|' + kept, $('br-desc').value.includes('Note: ' + kept + '\n')]);
            """);
        Assert.That(r, Is.EqualTo("[true,true]"));
    }

    // Sourcery on fork #618's own review (7 Dec 2026, its fourth round).

    [Test]
    public void A_sentence_added_to_a_step_s_report_is_kept_in_the_failed_test_s_report()
    {
        var r = RunPage("""
            HandTests.set(frame(run(61, 1, ['ok', 'not'], '')));
            press('fm-bugreport');
            $('br-desc').value += '\nThe tool list showed the drill.';
            $('ht-failed').click();                            // the verdict: failed, and a bug report now
            out([$('br-title').value, $('br-desc').value.includes('failed at step 2'), $('br-desc').value.endsWith('\nThe tool list showed the drill.')]);
            """);
        Assert.That(r, Is.EqualTo("[\"Hand test 61 failed: Vehicle and tool picked\",true,true]"));
    }

    [Test]
    public void The_note_sent_is_the_one_the_host_keeps_whatever_white_space_or_pair_of_units_ends_it()
    {
        // .NET's Trim takes U+0085 off the ends and JavaScript's does not; a cut inside a pair of UTF-16 units arrives
        // as another character; a space left at the end of the cut is trimmed by the host. Each made the note waited
        // for differ from the host's, and Create waited for it until WAIT_MS.
        var r = RunPage("""
            const note = s => {
              HandTests.set(frame(run(62, 0, [], '')));
              $('ht-notebtn').click(); $('ht-note').value = s; sent.length = 0; $('ht-notesave').click();
              HandTests.set(frame(run(62, 0, [], sent[0].slice('handtest.note|'.length))));   // the app's frame with it
              return sent[0];
            };
            out([
              note('wheel slips\u0085'),
              note('x'.repeat(1999) + '\uD83D\uDE9C more').length,
              note('x'.repeat(1999) + ' y'),
            ]);
            """);
        Assert.That(r, Is.EqualTo("[\"handtest.note|wheel slips\"," + ("handtest.note|".Length + 1999) + ",\"handtest.note|" + new string('x', 1999) + "\"]"));
        // HandTestService.SetNote keeps each of those as it was sent.
        foreach (var kept in new[] { "wheel slips", new string('x', 1999) })
            Assert.That(kept.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim(), Is.EqualTo(kept));
        Assert.That("wheel slips\u0085".Trim(), Is.EqualTo("wheel slips"), ".NET's Trim takes U+0085 off");
    }

    [Test]
    public void Two_commands_for_the_same_thing_before_the_next_frame_wait_for_the_last()
    {
        // NOT then as expected on one step: the host takes both in order and its frame shows the second only; the
        // first was waited for until WAIT_MS and Create gave up.
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            $('ht-not').click();
            $('ht-ok').click();
            press('br-submit');
            const held = sent.filter(c => c.startsWith('app.bugReport')).length;
            HandTests.set(frame(run(62, 1, ['ok'], '')));      // the one frame, after both
            out([held, sent.filter(c => c.startsWith('app.bugReport')), toasts]);
            """);
        Assert.That(r, Is.EqualTo("[0,[\"app.bugReport|Hand test 62, step 2: Drill on the map\"],[]]"));
    }

    [Test]
    public void A_mark_or_a_note_put_back_before_the_next_frame_is_sent_and_not_waited_for()
    {
        // On the last step, said as expected before: NOT, then as expected again (already there as the page last saw
        // it); and a note typed, saved, then put back as it was before the app showed it. The app ends as the page
        // last saw the test, so Create goes at once, and the note put back is sent.
        var r = RunPage("""
            HandTests.set(frame(run(62, 1, ['ok', 'ok'], '')));
            press('fm-bugreport');
            $('ht-not').click();
            $('ht-ok').click();
            $('ht-note').value = 'wheel slips';
            $('ht-notesave').click();
            $('ht-notebtn').click();
            $('ht-note').value = '';
            $('ht-notesave').click();
            press('br-submit');
            out([sent.filter(c => c.startsWith('handtest.note')), sent.filter(c => c.startsWith('app.bugReport')), toasts]);
            """);
        Assert.That(r, Is.EqualTo("[[\"handtest.note|wheel slips\",\"handtest.note|\"],[\"app.bugReport|Hand test 62, step 2: Drill on the map\"],[]]"));
    }

    [Test]
    public void A_frame_of_another_test_ends_the_waits_of_the_test_before_and_does_not_let_a_held_report_go()
    {
        // The test done again from the start: its frame has the step and mark the test before waited for.
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '', '2026-12-07T10:00:00Z')));
            press('fm-bugreport');
            $('ht-ok').click();
            press('br-submit');                                // held for the mark's frame
            HandTests.set(frame(run(62, 1, ['ok'], '', '2026-12-07T10:05:00Z')));
            const onOther = [sent.filter(c => c.startsWith('app.bugReport')).length, toasts.length];
            press('br-submit');                                // pressed again: nothing on its way in this test
            out([onOther, toasts[0].startsWith('The test changed'), sent.filter(c => c.startsWith('app.bugReport'))]);
            """);
        Assert.That(r, Is.EqualTo("[[0,1],true,[\"app.bugReport|Hand test 62, step 2: Drill on the map\"]]"));
    }

    // Sourcery on fork #618's own review (7 Dec 2026, its second round).

    [Test]
    public void A_failed_test_s_report_nobody_asked_for_is_cleared_once_no_test_is_being_done_and_one_with_words_added_is_not()
    {
        var r = RunPage("""
            HandTests.set(frame(run(61, 1, ['ok', 'not'], '')));
            $('ht-failed').click();                            // a bug report now: the panel opens with it
            HandTests.set(frame(null));
            $('bugreport').classList.remove('open');           // closed with no Create
            press('fm-bugreport');                             // the next report, with no test being done
            const cleared = [$('br-title').value, $('br-desc').value];
            HandTests.set(frame(run(62, 1, ['ok', 'not'], '')));
            $('ht-failed').click();
            $('br-desc').value += '\nThe drill was drawn red.';
            HandTests.set(frame(null));
            $('bugreport').classList.remove('open');
            press('fm-bugreport');
            out([cleared, $('br-title').value, $('br-desc').value.endsWith('\nThe drill was drawn red.')]);
            """);
        Assert.That(r, Is.EqualTo("[[\"\",\"\"],\"Hand test 62 failed: Drill on the map\",true]"));
    }

    [Test]
    public void A_sentence_in_a_report_asked_for_and_not_made_goes_on_with_the_next_step_and_one_made_does_not()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            press('fm-bugreport');
            $('br-desc').value += '\nThe drill was drawn red.';
            press('br-submit');
            appInfo.bugReportStatus = 'Error: no link';        // not made
            $('bugreport').classList.remove('open');
            HandTests.set(frame(run(62, 1, ['ok'], '')));
            press('fm-bugreport');                             // opened again a step on
            const notMade = [$('br-title').value, $('br-desc').value.endsWith('\nThe drill was drawn red.')];
            press('br-submit');
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-62--step-2--drill-on-the-map_20261207_110000.zip';
            $('bugreport').classList.remove('open');
            HandTests.set(frame(run(62, 0, ['ok'], '')));
            press('fm-bugreport');                             // made: the sentence was in its zip
            out([notMade, $('br-title').value, $('br-desc').value.includes('drawn red')]);
            """);
        Assert.That(r, Is.EqualTo("[[\"Hand test 62, step 2: Drill on the map\",true],\"Hand test 62, step 1: Drill on the map\",false]"));
    }

    [Test]
    public void A_report_saved_as_the_second_of_its_name_in_one_second_counts_as_made()
    {
        // DebugDumpService.WriteDump names it <name>_2.zip (two of one name in the same second wrote one file).
        var r = RunPage("""
            HandTests.set(frame(run(61, 1, ['ok', 'not'], '')));
            $('ht-failed').click();
            HandTests.set(frame(null));
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-61-failed--vehicle-and-tool-picked_20261207_101500.zip';
            press('br-submit');
            appInfo.bugReportStatus = 'Saved: /data/BugReports/bugreport_hand-test-61-failed--vehicle-and-tool-picked_20261207_101500_2.zip';
            press('fm-bugreport');
            out($('br-title').value);
            """);
        Assert.That(r, Is.EqualTo("\"\""));
    }

    [Test]
    public void A_report_of_a_title_outside_ascii_counts_as_made_by_the_name_the_host_gives_it()
    {
        // JavaScript's lower case and letters are not .NET's ('İ' is two units in lower case, a final 'Σ' another
        // letter), so the page's name for the zip missed the host's and the words stayed.
        var wiring = File.ReadAllText(Path.Combine(Shared(), "AgOpenWeb.RemoteWiring", "RemoteServerWiring.Helpers.cs"));
        Assert.That(wiring, Does.Contain("new string(title.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());"));
        Assert.That(wiring, Does.Contain("if (slug.Length > 60) slug = slug.Substring(0, 60);"));
        var zip = System.Text.Json.JsonSerializer.Serialize(
            "Saved: /data/BugReports/bugreport_" + HostSlug("Hand test 63 failed: " + UnicodeTitle) + "_20261207_120000.zip");
        var r = RunPage($$"""
            HandTests.set(frame(run(63, 1, ['ok', 'not'], '')));
            $('ht-failed').click();
            HandTests.set(frame(null));
            const title = $('br-title').value;
            press('br-submit');
            appInfo.bugReportStatus = {{zip}};
            press('fm-bugreport');
            out([title, $('br-title').value]);
            """);
        Assert.That(System.Text.Json.JsonSerializer.Deserialize<string[]>(r), Is.EqualTo(new[] { "Hand test 63 failed: " + UnicodeTitle, "" }));
    }

    private const string UnicodeTitle = "İzmir ΣΑΣ – 3° ok 🚜";

    // app.bugReport's name for a report's zip (RemoteServerWiring.Helpers.cs, held to it above).
    private static string HostSlug(string title)
    {
        var slug = string.IsNullOrWhiteSpace(title) ? "untitled"
            : new string(title.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
        return slug.Length > 60 ? slug.Substring(0, 60) : slug;
    }

    // Renato, 19 Dec 2026: "cria um triangulo à frente de cada grupo de testes para permitir simplificar o menu. cria um
    // botão para que a janela tenha 25 ou 100 % de opacidade, mesmo durante os testes. arranja maneira mais rápida de
    // sincronizar os testes em falta e enviar os resultados" (the shared folder: a Google Drive folder on the tablet).

    private const string TwoGroups = """
        const twoGroups = { name: 'Hand tests', made: '19 Dec', tests: [
          { id: 61, title: 'Vehicle and tool picked', group: 'Profiles', steps },
          { id: 62, title: 'Drill on the map', group: 'Profiles', steps },
          { id: 70, title: 'Opacity', group: 'Window', steps }] };
        const listOf = () => $('ht-list').children.map(c => c.className === 'ht-group'
          ? c.children[0].textContent + ' ' + c.children[1].textContent + ' ' + c.children[2].textContent
          : String(c.children[0].textContent));
        """;

    [Test]
    public void A_group_folds_on_its_triangle_and_stays_folded_in_this_browser()
    {
        var r = RunPage(TwoGroups + """
            HandTests.set({ pack: twoGroups, run: null, results: [] });
            press('fm-handtests');
            const before = listOf();
            $('ht-list').children[0].click();                 // the Profiles group's header
            const folded = listOf();
            const kept = localStorage.getItem('agopenweb.handTestsFolded');
            HandTests.set({ pack: twoGroups, run: null, results: [] });
            const again = listOf();
            $('ht-list').children[0].click();
            out({ before, folded, kept, again, open: listOf(), sent });
            """);
        Assert.That(r, Does.Contain("\"before\":[\"▾ Profiles 2\",\"61\",\"62\",\"▾ Window 1\",\"70\"]"));
        Assert.That(r, Does.Contain("\"folded\":[\"▸ Profiles 2\",\"▾ Window 1\",\"70\"]"));
        Assert.That(r, Does.Contain("\"kept\":\"[\\\"Profiles\\\"]\""));
        Assert.That(r, Does.Contain("\"again\":[\"▸ Profiles 2\",\"▾ Window 1\",\"70\"]"), "a new frame keeps it folded");
        Assert.That(r, Does.Contain("\"open\":[\"▾ Profiles 2\",\"61\",\"62\",\"▾ Window 1\",\"70\"]"));
        Assert.That(r, Does.Contain("\"sent\":[]"), "folding sends nothing: it is this screen's");
    }

    [Test]
    public void A_group_folded_before_the_page_loaded_starts_folded()
    {
        var r = RunPage(TwoGroups + """
            HandTests.set({ pack: twoGroups, run: null, results: [] });
            press('fm-handtests');
            out(listOf());
            """, "localStorage.setItem('agopenweb.handTestsFolded', JSON.stringify(['Window']));");
        Assert.That(r, Is.EqualTo("[\"▾ Profiles 2\",\"61\",\"62\",\"▸ Window 1\"]"));
    }

    [Test]
    public void The_window_is_see_through_or_solid_on_its_button_during_a_test_too_and_kept()
    {
        var r = RunPage("""
            HandTests.set(frame(null));
            press('fm-handtests');
            const solid = $('ht-win').classList.contains('ht-see');
            $('ht-see').click();
            const see = [$('ht-win').classList.contains('ht-see'), $('ht-see').getAttribute('aria-pressed'), localStorage.getItem('agopenweb.handTestsSee')];
            HandTests.set(frame(run(62, 0, [], '')));          // a test starts: still see-through
            const inTest = $('ht-win').classList.contains('ht-see');
            $('ht-see').click();                               // and solid again during it
            const solidInTest = $('ht-win').classList.contains('ht-see');
            out({ solid, see, inTest, solidInTest, stored: localStorage.getItem('agopenweb.handTestsSee'), sent });
            """);
        Assert.That(r, Is.EqualTo("{\"solid\":false,\"see\":[true,\"true\",\"1\"],\"inTest\":true,\"solidInTest\":false,\"stored\":\"0\",\"sent\":[]}"));
    }

    [Test]
    public void The_window_starts_see_through_when_it_was_left_so()
    {
        var r = RunPage("""
            HandTests.set(frame(run(62, 0, [], '')));
            out($('ht-win').classList.contains('ht-see'));
            """, "localStorage.setItem('agopenweb.handTestsSee', '1');");
        Assert.That(r, Is.EqualTo("true"));
    }

    [Test]
    public void The_window_starts_solid_where_the_browser_keeps_nothing()
    {
        // Private mode: the storage throws; the window works and keeps the choice for the page only.
        var r = RunPage("""
            HandTests.set(frame(null));
            press('fm-handtests');
            $('ht-see').click();
            out($('ht-win').classList.contains('ht-see'));
            """, "globalThis.localStorage = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); } };");
        Assert.That(r, Is.EqualTo("true"));
    }

    [Test]
    public void The_shared_folder_is_looked_at_when_the_list_opens_and_on_its_buttons()
    {
        var r = RunPage("""
            const sync = { folder: 'G:\\My Drive\\Agopenweb', status: 'pack up to date; 12 results already in hand-test-results-SURFACE.jsonl',
              at: '2026-12-19T17:30:00Z', busy: false, results: 'hand-test-results-SURFACE.jsonl' };
            HandTests.set({ pack, run: null, results: [], sync });
            press('fm-handtests');
            const onOpen = sent.splice(0);
            const line = $('ht-syncline').textContent;
            $('ht-syncnow').click();
            $('ht-syncfind').click();
            $('ht-syncset').click();
            const box = [$('ht-syncedit').hidden, $('ht-syncpath').value];
            $('ht-syncpath').value = '  D:\\Drive\\Agopenweb\n';
            $('ht-syncuse').click();
            $('ht-syncset').click();
            $('ht-syncnone').click();
            const buttons = sent.splice(0);
            HandTests.set({ pack, run: run(62, 0, [], ''), results: [], sync });
            press('fm-handtests');                             // a test being done: its steps are the pack's, no look
            out({ onOpen, line, box, buttons, inTest: sent });
            """);
        Assert.Multiple(() =>
        {
            Assert.That(r, Does.Contain("\"onOpen\":[\"handtest.sync\"]"));
            Assert.That(r, Does.Contain("G:\\\\My Drive\\\\Agopenweb\\n"), "the folder");
            Assert.That(r, Does.Contain("pack up to date"));
            Assert.That(r, Does.Contain("Your results go there as hand-test-results-SURFACE.jsonl"));
            Assert.That(r, Does.Contain("\"box\":[false,\"G:\\\\My Drive\\\\Agopenweb\"]"), "the path box opens with the folder in use");
            Assert.That(r, Does.Contain("\"buttons\":[\"handtest.sync\",\"handtest.findFolder\",\"handtest.folder|D:\\\\Drive\\\\Agopenweb\",\"handtest.folder|\"]"));
            Assert.That(r, Does.Contain("\"inTest\":[]"));
        });
    }

    [Test]
    public void With_no_shared_folder_the_list_opens_without_a_look_and_says_how_the_tests_come()
    {
        var r = RunPage("""
            HandTests.set({ pack, run: null, results: [], sync: { folder: '', status: '', at: null, busy: false, results: 'hand-test-results-PC.jsonl' } });
            press('fm-handtests');
            out({ sent, line: $('ht-syncline').textContent, now: $('ht-syncnow').disabled });
            """);
        Assert.That(r, Is.EqualTo("{\"sent\":[],\"line\":\"No shared folder: the tests are loaded from a file (Load Tests…) and the results stay on this computer.\",\"now\":true}"));
    }

    // hand-tests.js, as the page loads it, over stand-in elements made as they are asked for; app-menu.js's listener
    // on the menu's button (it opens the panel) is in before it, as the page loads the two.
    private static string RunPage(string body, string beforeLoad = "")
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js"));
        var script = new StringBuilder("""
            class Ev { constructor(type) { this.type = type; this.stopped = false; } stopPropagation() { this.stopped = true; } preventDefault() {} }
            globalThis.Event = Ev;
            class Classes {
              constructor() { this.s = new Set(); }
              add(c) { this.s.add(c); } remove(c) { this.s.delete(c); } contains(c) { return this.s.has(c); }
              toggle(c, on) { if (on === undefined) on = !this.s.has(c); if (on) this.s.add(c); else this.s.delete(c); return on; }
            }
            class El {
              constructor() { this.value = ''; this.textContent = ''; this.hidden = false; this.className = ''; this.disabled = false; this.classList = new Classes(); this.on = {}; this.files = []; this.children = []; this.attrs = {}; this.title = ''; }
              setAttribute(k, v) { this.attrs[k] = String(v); } getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
              addEventListener(type, f) { (this.on[type] = this.on[type] || []).push(f); }
              // The document's capture listeners first, then the element's own unless one stopped it there.
              dispatchEvent(e) {
                e.target = this;
                for (const f of capture[e.type] || []) f(e);
                if (e.stopped) return true;
                for (const f of this.on[e.type] || []) f(e);
                return true;
              }
              appendChild(c) { this.children.push(c); return c; } replaceChildren(...c) { this.children = c; } focus() {} select() {}
              click() { this.dispatchEvent(new Ev('click')); }
            }
            const els = new Map(), capture = {};
            globalThis.document = {
              getElementById: id => { if (!els.has(id)) els.set(id, new El()); return els.get(id); },
              createElement: () => new El(),
              addEventListener: (type, f, useCapture) => { if (useCapture) (capture[type] = capture[type] || []).push(f); },
            };
            const sent = [];
            const transport = { send: c => sent.push(c) };
            const tr = (s, v) => s.replace(/\{(\w+)\}/g, (_, k) => v && k in v ? String(v[k]) : '');
            const toasts = [], showToast = t => toasts.push(t);
            const showConfirm = (title, text, yes) => yes(), lnCloseAll = () => {}, renderBugReport = () => {};
            const lnOpen = id => document.getElementById(id).classList.add('open');
            let appInfo = { bugReportStatus: '' };
            document.getElementById('fm-bugreport').addEventListener('pointerdown', () => lnOpen('bugreport'));
            // The panel's Create (js/app-menu.js): the report asked for from the boxes.
            document.getElementById('br-submit').addEventListener('pointerdown',
              () => sent.push('app.bugReport|' + document.getElementById('br-title').value));
            // The browser's storage, this screen's choices (the groups folded, see-through).
            const stash = new Map();
            globalThis.localStorage = { getItem: k => stash.has(k) ? stash.get(k) : null, setItem: (k, v) => stash.set(k, String(v)) };

            """);
        script.AppendLine(beforeLoad);
        script.AppendLine(js);
        script.AppendLine("""
            const $ = id => document.getElementById(id);
            const press = id => $(id).dispatchEvent(new Ev('pointerdown'));
            const steps = [{ do: 'Open the picker', should: 'The pair in use' }, { do: 'Load it', should: 'Loaded' }];
            const pack = { name: 'Hand tests', made: '7 Dec', tests: [
              { id: 61, title: 'Vehicle and tool picked', group: 'Profiles', steps },
              { id: 62, title: 'Drill on the map', group: 'Profiles', steps },
              { id: 63, title: '__UNICODE__', group: 'Profiles', steps }] };
            const run = (id, step, marks, note, started) => ({ id, step, marks, note, seen: [], seenCount: 0, started });
            const frame = r => ({ pack, run: r, results: [] });
            const out = v => process.stdout.write(JSON.stringify(v));
            """.Replace("'__UNICODE__'", System.Text.Json.JsonSerializer.Serialize(UnicodeTitle)));
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-hand-tests-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script.ToString());
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("node", path)
                { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            System.Diagnostics.Process p;
            try { p = System.Diagnostics.Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
            Assert.That(p.ExitCode, Is.Zero, stderr);
            return stdout.Result;
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void Every_command_the_window_sends_is_one_the_host_takes()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hand-tests.js"));
        var wiring = File.ReadAllText(Path.Combine(Shared(), "AgOpenWeb.RemoteWiring", "RemoteServerWiring.HandTests.cs"));
        var sent = Sent(js);
        Assert.That(sent, Does.Contain("handtest.prepare").And.Contain("handtest.byHand"));
        foreach (var cmd in sent)
            Assert.That(wiring, Does.Contain("case \"" + cmd + "\":"), cmd);
    }

    [Test]
    public void The_setup_reads_AutoSteer_and_the_simulator_but_never_switches_them()
    {
        // It prepares by the paths a screen uses (profiles, field, track) and stops while AutoSteer steers or the app
        // drives the steering otherwise; the simulator, AutoSteer, the sections, Bench and Free Drive are the operator's.
        var runner = Code("HandTestSetupRunner.cs");
        Assert.That(System.Text.RegularExpressions.Regex.IsMatch(runner,
            @"\.(IsAutoSteerEngaged|IsSimulatorEnabled|IsSimulatorDrivingSteering|IsFreeDriveMode|IsInFreeDriveMode)\s*=[^=]"), Is.False);
        foreach (var never in new[] { "ToggleAutoSteer", "EngageAutoSteer", "SetSimulatorEnabled", "EnableFreeDrive",
                     "DisableFreeDrive", "StopFreeDrive", "ToggleFreeDrive", "SetFreeDriveAngle", "RequestSimulatorDrivesSteering",
                     "Section", "Delete(", "transport" })
            Assert.That(runner, Does.Not.Contain(never), never);
    }

    [Test]
    public void The_setup_holds_off_by_the_rule_tested_in_Models_and_asks_it_before_every_change()
    {
        // Sourcery on fork #406: the test only looked for the property's name, so a guard turned round would pass. The rule
        // is HandTestSetupRules.HoldFor (every case tested in Models: AutoSteer on, the steering driven, a real tractor
        // moving); here the runner hands it the app's own state as it is, nothing turned round, and asks it at Prepare
        // (WhyNotNow), once the field is open (Opened), at the end (PutBack) and before profiles left by a stopped app.
        var runner = Code("HandTestSetupRunner.cs");
        Assert.That(runner, Does.Contain(
            "HandTestSetupRules.HoldFor(_vm.IsAutoSteerEngaged, SteeringDriven(), _vm.IsSimulatorEnabled, _vm.SpeedKmh)"));
        Assert.That(runner, Does.Contain("_autoSteer.IsInFreeDriveMode || _vm.AutoSteerConfigViewModel?.IsFreeDriveMode == true"));
        Assert.That(runner, Does.Contain("|| _vm.IsSteerWizardOpen || _vm.IsSimulatorDrivingSteering;"));
        Assert.That(System.Text.RegularExpressions.Regex.Matches(runner, @"HandTestSetupRules\.HoldFor\(").Count, Is.EqualTo(1),
            "one place reads the app's state for the rule");
        foreach (var method in new[] { "string? WhyNotNow(", "void Opened(", "void PutBack(", "void PutSkipBack(", "void PutBackStranded(" })
        {
            int at = runner.IndexOf(method, StringComparison.Ordinal);
            Assert.That(at, Is.GreaterThan(0), method);
            int next = runner.IndexOf("\n    private ", at + method.Length, StringComparison.Ordinal);
            int nextPublic = runner.IndexOf("\n    public ", at + method.Length, StringComparison.Ordinal);
            if (next < 0 || (nextPublic > 0 && nextPublic < next)) next = nextPublic;
            var body = next < 0 ? runner[at..] : runner[at..next];
            Assert.That(body, Does.Contain("Hold()"), method + " asks the hold");
            Assert.That(body, Does.Not.Contain("!Hold()").And.Not.Contain("== HandTestHold.None)\n        {\n            _toast"), method);
        }
        // A hold is never taken for none: each place goes on only when the rule says None.
        Assert.That(runner, Does.Contain("if (changes && HoldText(Hold()) is { } hold) return hold;"));
        Assert.That(System.Text.RegularExpressions.Regex.Matches(runner, @"Hold\(\) is var hold && hold != HandTestHold\.None").Count, Is.EqualTo(3));
    }

    private static string Code(string file) => string.Join("\n",
        File.ReadAllLines(Path.Combine(Shared(), "AgOpenWeb.RemoteWiring", file))
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));   // the code, not what its comments say

    [Test]
    public void The_setup_waits_for_the_field_to_finish_opening_and_asks_again_before_each_change()
    {
        // Sourcery on fork #433. The field's own open steps load its U-turn skip and its tracks and move the simulator
        // after it counts as open: the setup sets them once the open is announced and the busy overlay gone, the new
        // job only when it is the one asked for, and nothing while AutoSteer is on or a real tractor moves, at Prepare,
        // once the field is open and when the test ends (HandTestSetupRules, tested in Models).
        var runner = string.Join("\n", File.ReadAllLines(Path.Combine(Shared(), "AgOpenWeb.RemoteWiring", "HandTestSetupRunner.cs"))
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.That(runner, Does.Contain("FieldFullyLoaded += OnFieldLoaded").And.Contain("_state.UI.IsBusy"));
        Assert.That(runner, Does.Contain("HandTestSetupRules.IsTheJobAsked(").And.Contain("setup.NeedsACopyFor"));
        string Method(string name)
        {
            var body = runner[runner.IndexOf("private void " + name + "(", StringComparison.Ordinal)..];
            return body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
        }
        Assert.That(Method("Opened"), Does.Contain("Hold()"));
        Assert.That(Method("PutBack"), Does.Contain("Hold()"));
        // Put back by what was true when the test set the skip; kept per field since (the Fork Extra switched on during
        // the test), not put back at all, as a tap would write the open field's own file (Sourcery on fork #488).
        // The behaviour: HandTestSetupWaitTests (ViewModels).
        var skipBack = Method("PutSkipBack");
        Assert.That(skipBack, Does.Contain("was.PerField").And.Contain("Hold()"));
        int perFieldNow = skipBack.IndexOf("_store.ForkExtras.IsOn(ForkExtra.UTurnSkipPerField)", StringComparison.Ordinal);
        Assert.That(perFieldNow, Is.GreaterThan(0).And.LessThan(skipBack.IndexOf("ToggleUTurnSkipRowsCommand", StringComparison.Ordinal)));
    }

    // The command of every transport.send in the script: each must start with the command written in quotes (' " or `),
    // so a send these tests cannot read (a command in a variable) fails them rather than passing unseen.
    private static List<string> Sent(string js)
    {
        var (all, read) = Sends(js);
        Assert.That(read, Has.Count.EqualTo(all), "every transport.send starts with its command in quotes");
        return read.Distinct().ToList();
    }

    private static (int All, List<string> Read) Sends(string js) =>
        (System.Text.RegularExpressions.Regex.Matches(js, @"transport\.send\s*\(").Count,
         System.Text.RegularExpressions.Regex.Matches(js, @"transport\.send\s*\(\s*(['""`])([^'""`|$]+)").Select(m => m.Groups[2].Value).ToList());

    [Test]
    public void Profiles_a_refused_load_changed_are_put_back_and_Auto_Track_turned_off_is_said()
    {
        // Sourcery on fork #405: a load that changed the vehicle and then refused the tool left the profiles to put back
        // unrecorded. They are kept before the load (PutBack does nothing where they already are).
        var runner = string.Join("\n", File.ReadAllLines(Path.Combine(Shared(), "AgOpenWeb.RemoteWiring", "HandTestSetupRunner.cs"))
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        int kept = runner.IndexOf("_restoreVehicle = _store.ActiveVehicleProfileName;", StringComparison.Ordinal);
        int load = runner.IndexOf("ProfilePicker.Apply(", StringComparison.Ordinal);
        Assert.That(kept, Is.GreaterThan(0).And.LessThan(load));
        Assert.That(runner, Does.Contain("_restoreTool = _store.ActiveToolProfileName;"));
        Assert.That(runner, Does.Contain("if (_autoTrackWas && !_vm.IsAutoTrackEnabled)"));
    }

    private static string Shared() => Path.GetDirectoryName(Path.GetDirectoryName(WwwRoot()))!;

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "the repository's wwwroot");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
