// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Help › Check for Updates (fork only): asks GitHub whether the fork's beta is newer than the build this host runs, and
// offers its file for the host's system. Nothing installs by itself: the download opens in the system's browser. An
// installer could not tell from the beta's page whether he had it already.
// The page also asks by itself, every 6 hours (`look`, started in js/frame.js), as the module pages do for their
// firmware: a newer beta puts a green dot on the File menu, on Help and on Check for Updates, and Help then opens with
// it. No sound, no message over the map, and nothing is said when GitHub does not answer.
const UpdateCheck = (() => {
  // This fork's own builds, as the File menu's updater takes (UpdateService.DefaultRepo), never Renato's: his app is
  // another one, without this fork's features. At a sync with Renato keep it.
  const REPO = 'customfordfan/claudesteer', API = 'https://api.github.com/repos/' + REPO + '/';
  const PAGE = 'https://github.com/' + REPO + '/releases/tag/beta';
  // The systems with one file to take; Linux has several, so there the operator picks on the beta's page.
  const FILES = { android: 'agopenweb-android.apk', windows: 'agopenweb-win-x64.zip' };
  const WAIT_MS = 10000;
  // GitHub takes 60 questions an hour from one address, and a look is two: the answer is kept over a page load.
  const LOOK_MS = 6 * 3600e3, AGAIN_MS = 30 * 60e3, KEY = 'agopenweb.betaCheck';

  // GitHub's answer to one question, its body null for an answer that is no good; throws with no internet or no answer
  // in time.
  async function ask(path) {
    const stop = new AbortController(), timer = setTimeout(() => stop.abort(), WAIT_MS);
    try {
      const r = await fetch(API + path, { signal: stop.signal, cache: 'no-store', credentials: 'omit', referrerPolicy: 'no-referrer' });
      return r.ok ? await r.json() : null;
    } finally { clearTimeout(timer); }
  }

  const isCommit = hash => /^[0-9a-f]{7,40}$/i.test(hash || ''); // a build of one's own is "2f47855-dirty", or has none

  // How the build of commit `hash` stands to the beta: 'latest', 'newer' (the beta is), 'older' (the beta is),
  // 'unknown' (a commit GitHub does not know, one that is on another line of work, or that question not answered), or
  // 'failed' (the beta itself could not be asked for). The second page of a comparison leaves out its files' changes,
  // which can be megabytes.
  async function check(hash) {
    const [beta, compared] = await Promise.all([
      ask('releases/tags/beta').catch(() => null),
      isCommit(hash) ? ask('compare/' + hash + '...beta?per_page=1&page=2').catch(() => null) : null,
    ]);
    if (!beta) return { state: 'failed' };
    const state = { identical: 'latest', ahead: 'newer', behind: 'older' }[compared && compared.status] || 'unknown';
    return { state, date: beta.published_at, files: (beta.assets || []).map(a => a.name) };
  }

  // What the panel says of an answer: its line, the file to download (null: none offered) and how to install it. The
  // file is offered only on the device AgOpenWeb runs on: a phone looking at the tractor's tablet would take it itself.
  function told(answer, platform, here) {
    if (answer.state === 'failed') return { line: tr('GitHub did not answer. Is this device connected to the internet?'), file: null, how: '' };
    const d = new Date(answer.date);
    const date = isNaN(d) ? '' : d.toLocaleString(undefined, { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
    const line = answer.state === 'latest' ? tr('You have the latest beta ({date}).', { date })
      : answer.state === 'newer' ? tr('There is a newer beta: {date}.', { date })
      : answer.state === 'older' ? tr('This build is newer than the beta ({date}).', { date })
      : tr('The latest beta is from {date}. This build could not be compared with it.', { date });
    if (answer.state === 'latest' || answer.state === 'older') return { line, file: null, how: '' };
    if (!here) return { line, file: null, how: tr('Download it on the device AgOpenWeb runs on, not on this one.') };
    const file = answer.files.includes(FILES[platform]) ? FILES[platform] : null;
    const how = !file ? tr('Open the beta page and take the file for this device.')
      : platform === 'android' ? tr('Open the downloaded file and tap Update. Your fields and settings stay.')
      : tr('Close AgOpenWeb, then extract the zip over the folder it runs from. Your fields and settings stay.');
    return { line, file, how };
  }

  const at = id => document.getElementById(id);
  let asked = 0;   // the press the answer is waited for: one made before, or before the panel was opened again, is dropped
  let file = null; // the file Download takes

  function show(line, download, how) {
    at('hu-box').hidden = false;
    at('hu-line').textContent = line;
    at('hu-how').textContent = how;
    file = download;
    at('hu-download').hidden = !download;
  }

  function tell(answer) {
    const t = told(answer, appInfo ? appInfo.platform : '', ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname));
    show(t.line, t.file, t.how);
  }

  async function press() {
    const mine = ++asked, hash = appInfo ? appInfo.gitHash : '';
    show(tr('Asking GitHub…'), null, '');
    const answer = await check(hash);
    keep(hash, answer);
    if (mine === asked) tell(answer);
  }

  // The last answer that said how a build stands to the beta, with that build's commit and when it came; a build
  // installed since is another commit, so the answer is not its own.
  let kept = null;
  try { kept = JSON.parse(localStorage.getItem(KEY)); } catch (_) { /* none kept */ }
  const known = () => kept && appInfo && kept.hash === appInfo.gitHash ? kept : null;
  const newer = () => { const k = known(); return k && k.state === 'newer' ? k : null; };

  // No answer, or a build that could not be compared, leaves what was known.
  function keep(hash, answer) {
    if (['latest', 'newer', 'older'].includes(answer.state)) {
      kept = { hash, at: Date.now(), ...answer };
      try { localStorage.setItem(KEY, JSON.stringify(kept)); } catch (_) { /* kept for this page only */ }
    }
    mark();
  }

  // The green dots (css/fork-extras.css).
  function mark() { document.body.classList.toggle('beta-newer', !!newer()); }

  // Called every minute; asks when the answer kept is 6 hours old, and half an hour after a look that got none. Never
  // for a build of one's own (no commit GitHub could know), nor in a browser a program drives: a scenario harness opens
  // more pages an hour than GitHub answers.
  let notBefore = -Infinity;
  async function look() {
    mark();
    const hash = appInfo ? appInfo.gitHash : '', k = known(), age = k ? Date.now() - k.at : -1;
    if (!isCommit(hash) || navigator.webdriver || (age >= 0 && age < LOOK_MS) || performance.now() < notBefore) return;
    notBefore = performance.now() + AGAIN_MS;
    keep(hash, await check(hash));
  }

  // Help opened: a newer beta known of is told at once (it is still newer, whatever came after it); any other answer
  // from before is not shown as today's.
  function reset() {
    asked++; file = null;
    const k = newer();
    if (k) tell(k); else at('hu-box').hidden = true;
  }

  at('hp-updates').addEventListener('pointerdown', e => { e.stopPropagation(); press(); });
  at('hu-page').addEventListener('pointerdown', e => { e.stopPropagation(); openExternal(PAGE); });
  at('hu-download').addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (file) openExternal('https://github.com/' + REPO + '/releases/download/beta/' + file);
  });
  document.getElementById('fm-help').addEventListener('pointerdown', reset);

  return { check, told, press, reset, look };
})();
