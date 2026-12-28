// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Guided hand tests (fork only): one window over the map, the pack's tests or the test being done.
// A test with a setup (pack version 2) first shows what the app will prepare, with Prepare and I'll Set It Up.

// The host's HandTestService keeps the pack, the test being done and the results, and sends them whole in the
// HandTests frame (onHandTests). This window shows them and sends what the operator says (handtest.*); it changes
// nothing else in the app. Opened from the app menu it lists the tests; a test started takes the list's place
// until it ends, then the list is back. It is not a menu panel: tapping the map or opening a menu (a step may need
// the Boundary menu) leaves it where it is; it folds to its top line. The pack's words are the tester's data:
// always put in with textContent, never as HTML.
// This screen's own choices, kept in the browser (localStorage), never sent: the groups of the list folded on their ▸,
// and the window see-through (◐: its ground at 25 % so the map shows under it, kept as a test starts and ends). The
// shared folder is the host's (HandTestService.SyncFolder): a cloud drive's folder the pack is read from and the
// results are written to; opened from the menu with no test being done, the window asks the host to look at it.
const HandTests = (() => {
  let state = null;        // the frame: { refusal, pack, run, results }
  let open = false;        // the window shown on this screen (always while a test is being done)
  let folded = false;      // folded to its top line (this screen only)
  let noteOpen = false;
  let lastRunId = null;    // the test shown: another one starts unfolded, its note box closed
  let syncEditOpen = false; // the shared folder's path box shown

  // This screen's choices in the browser; a browser that keeps nothing (private mode) keeps them for the page only.
  const SEE_KEY = 'agopenweb.handTestsSee', FOLDED_KEY = 'agopenweb.handTestsFolded';
  const stored = (key, fallback) => { try { const v = localStorage.getItem(key); return v === null ? fallback : v; } catch (_) { return fallback; } };
  const store = (key, value) => { try { localStorage.setItem(key, value); } catch (_) { /* kept for this page only */ } };
  let see = stored(SEE_KEY, '0') === '1';
  const foldedGroups = new Set((() => { try { const a = JSON.parse(stored(FOLDED_KEY, '[]')); return Array.isArray(a) ? a.map(String) : []; } catch (_) { return []; } })());

  const $ = id => document.getElementById(id);
  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
  const test = id => state && state.pack ? state.pack.tests.find(t => t.id === id) : null;
  const running = () => state && state.run && test(state.run.id) ? state.run : null;

  // The last result of each test, by its number: a test's number is the tester's, kept for good on his list (a test
  // reworded keeps its number and its results), so it is never another test's.
  function lastResults() {
    const by = new Map();
    for (const r of (state && state.results) || []) by.set(r.id, r);
    return by;
  }

  const OUTCOME = { passed: '✅', failed: '❌', stopped: '⏹' };
  const MAX_SEEN = 100; // HandTestService.MaxSeen: what a test keeps of what the app told the operator
  const MAX_NOTE = 2000; // HandTestService.MaxNote
  // The note as the host keeps it (HandTestService.SetNote: one line, MAX_NOTE characters at most), so the report says
  // the note the dump's hand_tests.txt has (Sourcery on fork #618). A tab is a space too: the panel sends the report's
  // description with its tabs as spaces (js/app-menu.js), and the host keeps the note as it is sent. What .NET's Trim
  // takes off the ends is taken off here too (U+0085 is white space there and not in JavaScript), the cut never ends
  // inside a pair of UTF-16 units (the link sends text, and half a pair arrives as another character), and the ends are
  // trimmed again after the cut, so the host keeps exactly what is sent (Sourcery on fork #618's fourth round).
  const trimEnds = s => s.replace(/^[\s\u0085]+|[\s\u0085]+$/g, '');
  const hostNote = s => trimEnds(trimEnds(s.replace(/\r\n|\n|\r|\t/g, ' ')).slice(0, MAX_NOTE).replace(/[\uD800-\uDBFF]$/, ''));
  const localDay = iso => { const d = new Date(iso); return isNaN(d) ? '' : d.toDateString(); };
  const shortDate = d => isNaN(d) ? '' : d.toLocaleDateString(undefined, { day: 'numeric', month: 'short' });

  // One line for the tester's chat: today's results, the newest of each test ("Hand tests 30 Nov: 73 ✅, 60 ❌ (note)").
  // A test stopped is written "with no result" (Stop Test's question), so it leaves a verdict given earlier that day.
  function summary() {
    const today = new Date().toDateString(), seen = new Map();
    for (const r of (state && state.results) || [])
      if (r.outcome !== 'stopped' && localDay(r.finished) === today) seen.set(r.id, r);
    if (!seen.size) return '';
    const parts = [...seen.values()].map(r => r.id + ' ' + OUTCOME[r.outcome] + (r.note ? ' (' + r.note + ')' : ''));
    return tr('Hand tests {date}: {list}', { date: shortDate(new Date()), list: parts.join(', ') });
  }

  function renderList() {
    const info = $('ht-packinfo'), list = $('ht-list');
    list.replaceChildren();
    // Profiles a test loaded before the app stopped during it: the ones in use before that test, offered back.
    const stranded = state && state.stranded;
    $('ht-stranded').hidden = !stranded;
    $('ht-strandedtext').textContent = stranded
      ? '⚠ ' + tr('The app stopped during test {n}, which had loaded other profiles. The ones in use before it were {vehicle} and {tool}.',
          { n: stranded.test, vehicle: stranded.vehicle || '-', tool: stranded.tool || '-' })
      : '';
    const pack = state && state.pack;
    if (!pack) {
      info.textContent = state && state.refusal
        ? tr('The pack in the data folder was not read: {why}', { why: state.refusal })
        : tr('No tests loaded. Load the pack file of tests still to do (Load Tests…).');
    } else {
      info.textContent = tr('{name} · made {made} · {n} tests', { name: pack.name || tr('Hand tests'), made: pack.made || '?', n: pack.tests.length });
      const last = lastResults();
      // Each group once, in the order it first appears in the pack; its tests in the pack's order.
      const groups = new Map();
      for (const t of pack.tests) (groups.get(t.group) || groups.set(t.group, []).get(t.group)).push(t);
      for (const [group, tests] of groups) {
        // The group's header folds its tests (this screen's choice, kept by the group's name).
        const shut = foldedGroups.has(String(group));
        const head = el('button', 'ht-group');
        head.setAttribute('aria-expanded', shut ? 'false' : 'true');
        head.appendChild(el('span', 'ht-tri', shut ? '▸' : '▾'));
        head.appendChild(el('span', 'ht-gname', group));
        head.appendChild(el('span', 'ht-gcount', String(tests.length)));
        head.addEventListener('click', e => { e.stopPropagation(); foldGroup(String(group)); });
        list.appendChild(head);
        if (shut) continue;
        for (const t of tests) {
          const row = el('button', 'ht-test');
          row.appendChild(el('span', 'ht-n', String(t.id)));
          const words = el('span', 'ht-t', t.title);
          const meta = [t.where, t.minutes ? tr('{n} min', { n: t.minutes }) : '', t.steps.length === 1 ? tr('1 step') : tr('{n} steps', { n: t.steps.length })].filter(Boolean).join(' · ');
          words.appendChild(el('span', 'ht-m', meta));
          row.appendChild(words);
          const r = last.get(t.id);
          row.appendChild(el('span', 'ht-r', r ? OUTCOME[r.outcome] + ' ' + shortDate(new Date(r.finished)) : ''));
          row.addEventListener('click', e => { e.stopPropagation(); pick(t); });
          list.appendChild(row);
        }
      }
    }
    $('ht-summary').value = summary();
    renderSync();
  }

  function foldGroup(group) {
    if (foldedGroups.has(group)) foldedGroups.delete(group); else foldedGroups.add(group);
    store(FOLDED_KEY, JSON.stringify([...foldedGroups]));
    render();
  }

  // The shared folder (HandTestService.SyncFolder): where it is, when it was last looked at and what that did.
  const timeOf = iso => { const d = new Date(iso); return isNaN(d) ? '' : d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' }); };
  function renderSync() {
    const sy = (state && state.sync) || {};
    const lines = [];
    if (!sy.folder) lines.push(sy.status || tr('No shared folder: the tests are loaded from a file (Load Tests…) and the results stay on this computer.'));
    else {
      lines.push((sy.busy ? '⏳ ' : '') + sy.folder);
      if (sy.status) lines.push((sy.at ? timeOf(sy.at) + ' · ' : '') + sy.status);
      if (sy.results) lines.push(tr('Your results go there as {file}', { file: sy.results }));
    }
    $('ht-syncline').textContent = lines.join('\n');
    $('ht-syncnow').disabled = !sy.folder || !!sy.busy;
    $('ht-syncfind').disabled = !!sy.busy;
    $('ht-syncedit').hidden = !syncEditOpen;
  }

  function pick(t) {
    showConfirm(tr('Start test {n}: {title}?', { n: t.id, title: t.title }),
      tr('{steps} steps, about {min} minutes. The guide shows each step; you do it and say how it went.', { steps: t.steps.length, min: t.minutes || '?' }),
      () => transport.send('handtest.start|' + t.id));
  }

  // What the app will prepare for a test (pack version 2), one line each, in the order it does them.
  function planLines(su) {
    const lines = [];
    for (const need of su.needs) lines.push(need === 'simulator' ? tr('Check that the simulator is on (you turn it on)')
      : need === 'rtk' ? tr('Check that the receiver has RTK fixed') : tr('Check that the real receiver gives positions'));
    if (su.vehicle) lines.push(tr('Load the vehicle profile {name}', { name: su.vehicle }));
    if (su.tool) lines.push(tr('Load the tool profile {name}', { name: su.tool }));
    if (su.copy) {
      const level = { low: tr('low obstacle'), hard: tr('hard obstacle'), soft: tr('soft obstacle') };
      const at = { turn: tr('U-turn before it'), goRound: tr('go around it'), driveThrough: tr('drive through it') };
      const drawn = su.obstacles.map(o => tr('{name} ({kind}, {at})', { name: o.name, kind: o.tree ? tr('tree') : level[o.level], at: at[o.at] }))
        .concat(su.tracks.map(name => tr('{name} (track)', { name })));
      lines.push(drawn.length
        ? tr('Make the field {copy} from {field} (once), with: {drawn}', { copy: su.copy, field: su.field, drawn: drawn.join(', ') })
        : tr('Make the field {copy} from {field} (once)', { copy: su.copy, field: su.field }));
    }
    if (su.job === 'new') lines.push(tr('Open the field {name} with a new job, so nothing is painted (the jobs before it are kept)', { name: su.copy }));
    else if (su.copy || su.field) lines.push(tr('Open the field {name}', { name: su.copy || su.field }));
    if (su.skip) {
      const mode = { normal: tr('Normal'), alternative: tr('Alternative'), ignoreWorked: tr('Ignore worked tracks') };
      lines.push(tr('Set the U-turn skip to {mode}, rows {rows}', { mode: mode[su.skip.mode] || su.skip.mode, rows: su.skip.rows }));
    }
    if (su.track) lines.push(tr('Choose the track {name}', { name: su.track }));
    if (su.start) lines.push(tr('Put the simulator at the test\'s start, standing, facing {deg}°', { deg: Math.round(su.start[2]) }));
    if (su.vehicle || su.tool) lines.push(tr('Put your profiles back when the test ends'));
    return lines;
  }

  function renderSetup(t, run) {
    $('ht-head').textContent = tr('Test {id} · before the steps', { id: t.id });
    const plan = $('ht-plan');
    plan.replaceChildren(...planLines(t.setup).map(line => el('li', null, line)));
    const note = $('ht-setupnote');
    note.className = run.setup === 'failed' ? 'ht-failed' : run.setup === 'preparing' ? 'ht-doing' : '';
    note.textContent = run.setup === 'failed' ? '⚠ ' + run.setupNote
      : run.setup === 'preparing' ? '⏳ ' + (run.setupNote || tr('Preparing…')) : '';
    $('ht-prepare').hidden = run.setup === 'preparing';
    $('ht-prepare').textContent = run.setup === 'failed' ? tr('Try Again') : tr('Prepare');
  }

  function renderTest(run) {
    const t = test(run.id), n = t.steps.length, s = Math.min(run.step, n - 1), st = t.steps[s], mark = run.marks[s] || '';
    $('ht-title').textContent = t.title;
    const before = t.setup && ['planned', 'preparing', 'failed'].includes(run.setup);
    $('ht-setup').hidden = !before;
    $('ht-steps').hidden = before;
    if (before) {
      renderSetup(t, run);
      $('ht-notebox').hidden = !noteOpen;
      if (!noteOpen) $('ht-note').value = run.note || '';
      return;
    }
    $('ht-setupnote').textContent = '';
    $('ht-prepared').textContent = run.setup === 'ready' ? '✓ ' + tr('Prepared: {what}', { what: run.setupNote })
      : run.setup === 'byHand' ? tr('Set up by you') : '';
    $('ht-head').textContent = tr('Test {id} · step {s} of {n}', { id: t.id, s: s + 1, n });
    $('ht-do').textContent = st.do;
    $('ht-should').textContent = st.should || '';
    $('ht-shouldlbl').hidden = !st.should;
    $('ht-marked').textContent = mark === 'ok' ? tr('You said: as expected') : mark === 'not' ? tr('You said: NOT as expected') : '';
    $('ht-back').disabled = s === 0;
    $('ht-ok').classList.toggle('ht-on', mark === 'ok');
    $('ht-not').classList.toggle('ht-on', mark === 'not');
    // The verdict is asked once the last step is said, or as soon as a step went wrong.
    const last = s === n - 1;
    $('ht-end').hidden = !(mark !== '' && (last || mark === 'not'));
    $('ht-next').hidden = last;
    $('ht-endq').textContent = mark === 'not' && !last ? tr('Go on to the next step, or end the test now?') : tr('How did the test go?');
    renderSeen(run);
    $('ht-notebox').hidden = !noteOpen;
    if (!noteOpen) $('ht-note').value = run.note || '';
  }

  // What the app told the operator during the test (toasts, alarms, AutoSteer on and off), the last three.
  const clock = sec => Math.floor(sec / 60) + ':' + String(sec % 60).padStart(2, '0');
  function renderSeen(run) {
    const seen = run.seen || [];
    $('ht-seenbox').hidden = seen.length === 0;
    $('ht-seenlbl').textContent = tr('Seen by the app ({n})', { n: run.seenCount || seen.length });
    $('ht-seen').replaceChildren(...seen.slice(-3).map(x => el('li', null, clock(x.t) + ' · ' + x.what)));
  }

  function render() {
    const win = $('ht-win'), run = running();
    win.hidden = !(open || run);
    if (win.hidden) return;
    // Results the disk refused: kept on the host and saved with the next one, lost if the app stops before.
    const unsaved = state && state.unsaved;
    $('ht-unsaved').hidden = !unsaved;
    $('ht-unsaved').textContent = unsaved
      ? '⚠ ' + tr('{n} results not saved on the disk ({why}). They are saved with the next result.', { n: unsaved.count, why: unsaved.why })
      : '';
    win.classList.toggle('ht-folded', folded);
    $('ht-fold').textContent = folded ? '▴' : '▾';
    win.classList.toggle('ht-see', see);
    $('ht-see').setAttribute('aria-pressed', see ? 'true' : 'false');
    $('ht-see').title = see ? tr('Make the window solid') : tr('See the map through the window');
    $('ht-close').hidden = !!run;          // a test being done ends with its verdict or Stop Test
    $('ht-listview').hidden = !!run;
    $('ht-testview').hidden = !run;
    if (run) renderTest(run);
    else { $('ht-head').textContent = tr('Hand Tests'); renderList(); }
  }

  // A command that changes the test being done, and what its frame will show once the host took it. A report asked
  // for before that frame is here captures the test after the command (the host takes commands in order), and its
  // title would name the step before: Create waits for the frame (Sourcery on fork #618). Only a command the host takes
  // is waited for, by what tells its frame from the test before it (a step it moves to, a mark that moves the test on,
  // a note changed: `takesStep`, `mark`, saveNote), and every frame is looked at as it comes (set). A held Create goes on
  // once the frames show every command, or is given up after HOLD_MS with the operator told; a press again holds again
  // while a command is still on its way (Sourcery on fork #618's third round: one given up was no longer waited for,
  // and the next press sent the step before). WAIT_MS after a command with no frame showing it (the link lost it), it
  // is no longer waited for, or no report could be made from the window. Each command is still sent with its name
  // written at the send (the tests read every send).
  // A wait is for what its command changes (`what`: the step, a step's mark, the note) in the test it was sent in
  // (`runOf`), and a later command for the same thing takes its place: the host takes commands in order and a frame
  // carries only the last state, so two steps sent before the next frame showed the second only and the first was
  // waited for until WAIT_MS (Sourcery on fork #618's fourth round). A frame of another test ends the waits of the test
  // before (the host took its commands before the test changed), and a Create held then is not let go on that frame.
  const HOLD_MS = 1000, WAIT_MS = 10000;
  // A command that needs no wait (a mark already there as the page last saw it) still ends the wait of the one before
  // it for the same thing (forget), and a note is sent when it is not the one last sent (pendingNote).
  let awaited = [];        // [{ what, run: runOf, shown: run => bool, until: ms, value }]
  const runOf = run => run ? run.id + '|' + (run.started || '') : '';
  const forget = what => { const of = runOf(running()); awaited = awaited.filter(a => a.what !== what || a.run !== of); };
  function awaitFrame(what, shown, value) {
    forget(what);
    awaited.push({ what, run: runOf(running()), shown, until: Date.now() + WAIT_MS, value });
  }
  const pendingNote = run => {
    const a = awaited.find(x => x.what === 'note' && x.run === runOf(run) && x.until > Date.now());
    return a ? a.value : (run.note || '');
  };
  // Every command sent shown by the host's frame, or no longer waited for.
  function settled() {
    const run = running(), of = runOf(run), now = Date.now();
    awaited = run ? awaited.filter(a => a.until > now && a.run === of && !a.shown(run)) : [];
    return awaited.length === 0;
  }
  // The host takes a step, a mark and a note only with the test's steps shown (HandTestService.StepsShown), and a step
  // only one there is and not the one shown (HandTestService.Step).
  const stepsShown = run => !['planned', 'preparing', 'failed'].includes(run.setup);
  const takesStep = (run, n) => !!run && stepsShown(run) && n >= 0 && n < test(run.id).steps.length && n !== run.step;

  // The note typed in the open box, sent if it changed (before a step change, the verdict or a stop).
  function saveNote() {
    const run = running();
    if (!run) return '';
    if (!noteOpen) return run.note || '';
    const note = hostNote($('ht-note').value);
    if (note !== pendingNote(run)) { transport.send('handtest.note|' + note); awaitFrame('note', r => (r.note || '') === note, note); }
    return note;
  }

  // A test's bug report: its title and description already written (the steps and what was said). Failed, the step it
  // failed at is the first one said NOT as expected (the operator may have gone on past it), else the one shown; made
  // while the test is being done (a step that asks for a Bug Report Dump), the step it is on. In English, not tr(): the
  // report is read by whoever fixes the app, like the dump's hand_tests.txt and the log, and the steps are the pack's
  // own words.
  function reportText(t, run, failed) {
    const said = m => m === 'ok' ? 'as expected' : m === 'not' ? 'NOT as expected' : 'not said';
    const firstNot = run.marks.indexOf('not');
    const title = failed ? 'Hand test ' + t.id + ' failed: ' + t.title
      : 'Hand test ' + t.id + ', step ' + (run.step + 1) + ': ' + t.title;
    const at = failed
      ? 'failed ' + (firstNot >= 0 ? 'at step ' + (firstNot + 1) + ', NOT as expected' : 'at step ' + (run.step + 1) + ', no step said NOT as expected')
      : 'being done, report made at step ' + (run.step + 1) + ' of ' + t.steps.length
        + (firstNot >= 0 ? ' (step ' + (firstNot + 1) + ' NOT as expected)' : '');
    const desc = 'Hand test ' + t.id + ' (' + t.title + ') ' + at + '.\n'
      + (run.note ? 'Note: ' + run.note + '\n' : '') + '\n'
      + t.steps.map((st, i) => (i + 1) + '. ' + st.do + ' -> ' + said(run.marks[i])).join('\n')
      + ((run.seen || []).length ? '\n\nSeen by the app (the last ' + run.seen.length + ' of ' + run.seenCount
        + (run.seenCount > run.seen.length ? '; the last ' + Math.min(run.seenCount, MAX_SEEN) + ' in the report\'s hand_tests.txt' : '') + '):\n'
        + run.seen.map(x => clock(x.t) + ' step ' + (x.step + 1) + ': ' + x.what).join('\n') : '');
    return { title, desc };
  }

  // What this window last wrote into the bug report panel's title and description, and what became of it. The panel's
  // boxes are the page's and keep their words until changed: a failed test's report was still written there when the
  // next test asked for a Bug Report Dump, and that dump was named and described as the test before (Renato, tests 61
  // and 62, 6 Dec 2026). So while a test is being done the panel opened from the menu is written for that test, at the
  // step it is on, and with none being done a report made from this window's words, or one it wrote for a test as the
  // panel opened and nobody made, is cleared from the boxes. Words the operator typed there are left alone.
  // kind: 'step' (the test being done, written as the panel opened) or 'failed' (asked for at a failed test's verdict).
  // desc: the description this window wrote, without what the operator added after it. pressed: the host's report
  // status when Create was last pressed with this title (null before); sent: the description then, with what the
  // operator added; made: the host has said since that it saved that report. Made on the press itself, a press the host
  // never took (no link, not in control) or a dump that failed was cleared as made, and the report's words were lost
  // (Sourcery on fork #602); made by a report saved after the press, another report's (another title, another screen)
  // or a press before a failed one counted too, and a sentence the operator added and asked for was taken in as this
  // window's and written over when the panel opened again (Sourcery on fork #618).
  let written = null; // { title, desc, kind, test, pressed, sent, made }
  const brBoxes = () => ({ title: $('br-title').value, desc: $('br-desc').value });
  // What the operator added after this window's description, its title as written: '' with nothing added, null when
  // the boxes were changed otherwise (a word changed in this window's own, another title, emptied).
  function addedByOperator() {
    const b = brBoxes();
    if (!written || b.title !== written.title || !b.desc.startsWith(written.desc)) return null;
    return b.desc.slice(written.desc.length);
  }
  // The boxes as this window wrote them, nothing added.
  const boxesAsWritten = () => addedByOperator() === '';
  // The boxes as they were when Create was last pressed: the report asked for, what the operator added in it.
  function boxesAsSent() {
    const b = brBoxes();
    return !!written && written.sent !== null && b.title === written.title && b.desc === written.sent;
  }
  // The boxes empty, or holding only what this window wrote or a report was asked for with: nothing typed since.
  function boxesAreOurs() {
    const b = brBoxes();
    return (!b.title.trim() && !b.desc.trim()) || boxesAsWritten() || boxesAsSent();
  }
  // The same words again keep what became of them (Sourcery on fork #602): written again as the panel opened, a report
  // already made from them was taken for one not made, and was left in the boxes once the test ended. What the
  // operator added after the description is kept after the new one (added).
  function writeReport(text, kind, id, added = '') {
    if (written && written.title === text.title && written.desc === text.desc && written.kind === kind && addedByOperator() === added) return;
    $('br-title').value = text.title;
    $('br-desc').value = text.desc + added;
    written = { title: text.title, desc: text.desc, kind, test: id, pressed: null, sent: null, made: false };
    for (const id of ['br-title', 'br-desc']) $(id).dispatchEvent(new Event('input'));
  }
  // The host's word on the last Create: "Saved: <the zip>" once a report is written (app.bugReport in
  // RemoteServerWiring.Helpers.cs), "Error: ..." when it is not.
  const hostReportStatus = () => (typeof appInfo !== 'undefined' && appInfo && appInfo.bugReportStatus) || '';
  // The zip's name the host gives a report of this title, as app.bugReport makes it: bugreport_<the title one UTF-16
  // unit at a time, a letter or digit in lower case, anything else '-', 60 at most>_<yyyyMMdd_HHmmss>.zip, and _2, _3...
  // before .zip for another of that name in the same second (DebugDumpService.WriteDump). A unit outside ASCII is any one
  // unit but a path's separator: what is a letter and its lower case is for the host's .NET to say, and JavaScript's
  // tables differ ('İ' is two units in lower case, a final 'Σ' another letter; Sourcery on fork #618). This window's
  // titles start "Hand test <n>", in ASCII.
  function slugPattern(title) {
    const t = title.replace(/\t/g, ' ').trim();
    if (!t) return 'untitled';
    let p = '';
    for (let i = 0; i < Math.min(t.length, 60); i++) {
      const c = t[i];
      p += t.charCodeAt(i) > 0x7f ? '[^\\\\/]' : /[A-Za-z0-9]/.test(c) ? c.toLowerCase() : '-';
    }
    return p;
  }
  const savedAs = (status, title) => status.startsWith('Saved: ')
    && new RegExp('(^|[\\\\/])bugreport_' + slugPattern(title) + '_\\d{8}_\\d{6}(_\\d+)?\\.zip$').test(status.slice(7));
  function madeNow() {
    if (!written) return false;
    if (!written.made && written.pressed !== null) {
      const s = hostReportStatus();
      if (s !== written.pressed && savedAs(s, written.title)) written.made = true;
    }
    return written.made;
  }
  // The note as this window has it: the one typed in the open box (not sent yet), else the host's.
  const noteNow = run => noteOpen ? hostNote($('ht-note').value) : (run.note || '');
  const stepReport = run => reportText(test(run.id), Object.assign({}, run, { note: noteNow(run) }), false);
  // A failed test's report, asked for at its verdict. A sentence the operator added to this test's report of a step,
  // not made, is kept after it (Sourcery on fork #618's fourth round: it was written over).
  function bugReport(t, run) {
    const added = written && written.kind === 'step' && written.test === t.id && !madeNow() ? addedByOperator() || '' : '';
    lnOpen('bugreport', 'ln-filemenu', renderBugReport);
    writeReport(reportText(t, run, true), 'failed', t.id, added);
  }
  // The report this window wrote for the test being done, not asked for yet: it follows the test.
  const following = run => !!run && !!written && written.kind === 'step' && written.test === run.id && written.pressed === null;
  // The panel opened from the app menu (its own listener, in js/app-menu.js, opens it). The note typed in the open box
  // is sent first and is in the report (Sourcery on fork #602: the report and the dump's hand_tests.txt had the note
  // last saved). A report of the test being done with a sentence the operator added is written for the step it is on,
  // the sentence kept after it, and so is a report asked for and not made yet (no word from the host, or it failed):
  // its sentence is the operator's still (Sourcery on fork #618). A report made had it in its zip, and the next one
  // starts without it; one not made whose words of this window the operator changed is left as it is, to ask for again.
  // With no test being done, a report this window wrote and nobody asked for is cleared, a failed test's too (Sourcery
  // on fork #618: only a step's was, and the next report could be named after the failed test), and so is one made.
  function onBugReportOpened() {
    const run = running(), added = addedByOperator();
    if (following(run) && added !== null) { saveNote(); writeReport(stepReport(run), 'step', run.id, added); return; }
    if (!boxesAreOurs()) return;
    if (run) {
      const made = madeNow();
      if (!made && boxesAsSent() && added === null) return;
      saveNote();
      writeReport(stepReport(run), 'step', run.id, made || added === null ? '' : added);
    }
    else if (written && (boxesAsWritten() ? madeNow() || written.pressed === null : madeNow())) writeReport({ title: '', desc: '' }, null, null);
  }
  // A step or a mark sent just before the panel opened reaches the host's frame after it, so the report of the test
  // being done follows the frames while the panel is open, until Create is pressed (Sourcery on fork #602: it described
  // the step before), a sentence the operator added after its description kept after it (Sourcery on fork #618: one
  // added stopped it following).
  function followReport() {
    const run = running(), added = addedByOperator();
    if (!following(run) || !$('bugreport').classList.contains('open') || added === null) return;
    writeReport(stepReport(run), 'step', run.id, added);
  }
  // Create Bug Report pressed: a report is asked for from the boxes. With the title still this window's, a sentence the
  // operator added to the description (a step asks for one) is part of that report, kept apart from this window's own
  // words (sent). Each press is a report of its own, made once the host says it saved it (madeNow), not on the press: a
  // press again after one made, with words changed, kept the first one's made and a dump that failed was taken for made
  // (Sourcery on fork #618).
  function onBugReportMade() {
    const b = brBoxes();
    if (written && b.title === written.title)
      written = Object.assign({}, written, { sent: b.desc, pressed: hostReportStatus(), made: false });
  }
  // Create pressed while a command of this window waits for its frame: held in the capture phase, before the panel's
  // own listener (js/app-menu.js) sends the report and this window's records the press, then let go with the report
  // written for the step the host has (settled, set). Pressed again meanwhile, still one report.
  let createHeld = null, heldIn = '', lettingGo = false;   // heldIn: the test it was held in (runOf)
  const isCreate = t => !!t && (t === $('br-submit') || (typeof t.closest === 'function' && !!t.closest('#br-submit')));
  function holdCreate(e) {
    if (lettingGo || !isCreate(e.target) || settled()) return;
    e.stopPropagation();
    if (createHeld === null) { heldIn = runOf(running()); createHeld = setTimeout(giveUpHold, HOLD_MS); }
  }
  function letCreateGo() {
    clearTimeout(createHeld);
    createHeld = null;
    followReport();
    lettingGo = true;
    try { $('br-submit').dispatchEvent(new Event('pointerdown', { bubbles: true })); } finally { lettingGo = false; }
  }
  // No frame in HOLD_MS (a slow link): the report is not sent from what the page last had, which may not be the test
  // the host writes into the dump (Sourcery on fork #618: it was sent all the same). The boxes follow the host's frames
  // and the operator presses again; the commands are still waited for (settled).
  // Held as another test's frame came (the test ended or another began meanwhile), it is not let go on that frame:
  // the report's words may be the test before's.
  function giveUpHold(otherTest) {
    clearTimeout(createHeld);
    createHeld = null;
    followReport();
    showToast(otherTest === true
      ? tr('The test changed before the report was made: check its words and press Create Bug Report again.')
      : tr('The test has not caught up yet: press Create Bug Report again.'));
  }

  function finish(passed) {
    const run = running();
    if (!run) return;
    const t = test(run.id), note = saveNote();
    transport.send('handtest.finish|' + (passed ? 'passed' : 'failed'));
    noteOpen = false;
    if (passed) { showToast(tr('Test {n} passed', { n: t.id })); return; }
    showConfirm(tr('Test {n} failed', { n: t.id }),
      tr('Make a bug report now? The last minutes of the log are in it, with this test and its steps.'),
      () => bugReport(t, Object.assign({}, run, { note })));
  }

  function wire() {
    const on = (id, f) => $(id).addEventListener('click', e => { e.stopPropagation(); f(); });
    $('fm-handtests').addEventListener('pointerdown', e => {
      e.stopPropagation(); lnCloseAll(); open = true; folded = false; render();
      // The list opened with no test being done: the host looks at the shared folder (a newer pack, the results).
      if (!running() && state && state.sync && state.sync.folder) transport.send('handtest.sync');
    });
    $('fm-bugreport').addEventListener('pointerdown', onBugReportOpened);
    $('br-submit').addEventListener('pointerdown', onBugReportMade);
    document.addEventListener('pointerdown', holdCreate, true);
    on('ht-close', () => { open = false; render(); });
    on('ht-fold', () => { folded = !folded; render(); });
    on('ht-see', () => { see = !see; store(SEE_KEY, see ? '1' : '0'); render(); });
    on('ht-syncnow', () => transport.send('handtest.sync'));
    on('ht-syncfind', () => transport.send('handtest.findFolder'));
    on('ht-syncset', () => {
      syncEditOpen = !syncEditOpen;
      if (syncEditOpen) $('ht-syncpath').value = (state && state.sync && state.sync.folder) || '';
      render();
      if (syncEditOpen) $('ht-syncpath').focus();
    });
    on('ht-syncuse', () => {
      const path = $('ht-syncpath').value.replace(/[\r\n\t]/g, ' ').trim();
      if (!path) return;
      transport.send('handtest.folder|' + path);
      syncEditOpen = false;
      render();
    });
    on('ht-syncnone', () => { transport.send('handtest.folder|'); syncEditOpen = false; render(); });
    on('ht-load', () => $('ht-file').click());
    $('ht-file').addEventListener('change', () => {
      const f = $('ht-file').files[0];
      $('ht-file').value = '';
      if (!f) return;
      if (f.size > 512 * 1024) { showToast(tr('{name} is too large (512 kB at most)', { name: f.name })); return; }
      f.text().then(text => transport.send('handtest.load|' + text), () => showToast(tr('{name} could not be read', { name: f.name })));
    });
    on('ht-copy', () => {
      const box = $('ht-summary');
      if (!box.value) return;
      const done = () => showToast(tr('Copied'));
      if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(box.value).then(done, () => {});
      else { box.focus(); box.select(); try { if (document.execCommand('copy')) done(); } catch { /* left selected, to copy by hand */ } }
    });
    const run = () => running();
    const toStep = n => { const r = run(); transport.send('handtest.step|' + n); if (takesStep(r, n)) awaitFrame('step', x => x.step === n); };
    // As expected on the step shown moves the test on (HandTestService.Mark): its frame is the next step, whatever the
    // step was marked before (Sourcery on fork #618's third round: a step marked again as it was showed at once).
    const mark = (m, s) => {
      const r = run();
      transport.send('handtest.mark|' + s + '|' + m);
      if (!r || !stepsShown(r)) return;
      const moves = m === 'ok' && s === r.step && s + 1 < test(r.id).steps.length;
      if (moves) awaitFrame('mark' + s, x => x.marks[s] === m && x.step !== s);
      else if (r.marks[s] !== m) awaitFrame('mark' + s, x => x.marks[s] === m);
      else forget('mark' + s);
    };
    on('ht-back', () => { if (run()) { saveNote(); toStep(run().step - 1); } });
    on('ht-next', () => { if (run()) { saveNote(); noteOpen = false; toStep(run().step + 1); } });
    // The note typed is sent before anything that changes the step, and before its box closes: never left in the box.
    on('ht-ok', () => { if (run()) { saveNote(); mark('ok', run().step); } });
    on('ht-not', () => { if (run()) { saveNote(); mark('not', run().step); noteOpen = true; render(); } });
    on('ht-notebtn', () => { if (noteOpen) saveNote(); noteOpen = !noteOpen; render(); if (noteOpen) $('ht-note').focus(); });
    on('ht-notesave', () => { saveNote(); noteOpen = false; render(); });
    on('ht-prepare', () => { if (run()) transport.send('handtest.prepare'); });
    on('ht-byhand', () => { if (run()) transport.send('handtest.byHand'); });
    on('ht-putback', () => transport.send('handtest.putBack'));
    on('ht-leave', () => transport.send('handtest.leave'));
    on('ht-passed', () => finish(true));
    on('ht-failed', () => finish(false));
    on('ht-stop', () => {
      if (!run()) return;
      showConfirm(tr('Stop test {n}?', { n: run().id }), tr('It is written as stopped, with no result.'), () => {
        saveNote();
        noteOpen = false;
        transport.send('handtest.stop');
      });
    });
    // The window is over the map: a tap on it is not a tap on the map.
    $('ht-win').addEventListener('pointerdown', e => e.stopPropagation());
  }
  wire();

  return {
    set(s) {
      state = s;
      const id = s && s.run ? s.run.id : null;
      if (id !== lastRunId) { lastRunId = id; folded = false; noteOpen = false; }
      render();
      followReport();
      const caughtUp = settled();
      if (createHeld !== null) { if (runOf(running()) !== heldIn) giveUpHold(true); else if (caughtUp) letCreateGo(); }
    },
  };
})();
