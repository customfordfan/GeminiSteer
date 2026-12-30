// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The application menu: settings and tools, language, About, bug report.

// ---- File / Application Menu — settings/tools launcher. Reads ride the AppInfo
// frame + config/status; writes are config.set (App Settings) + app.* (language/reset/
// hotkeys/bug-report). Sub-panels are chain panels (replace the menu; Back reopens it).
document.getElementById('ln-filemenu').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const anyOpen = ['filemenu', 'appsettings', 'language', 'viewsettings', 'logviewer', 'hotkeys', 'help', 'about', 'bugreport', 'forkextras', 'updates'].some(id => document.getElementById(id).classList.contains('open'));
  if (anyOpen) lnCloseAll(); else lnOpen('filemenu', 'ln-filemenu');
});
for (const b of document.querySelectorAll('.fm-back'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('filemenu', 'ln-filemenu'); });
document.getElementById('fm-language').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('language', 'ln-filemenu', renderLanguage); });
document.getElementById('fm-reset').addEventListener('pointerdown', e => { e.stopPropagation(); showConfirm(tr('Reset All Settings'), tr('Reset all settings to their defaults? They are kept as a restore point first: File › Restore Settings puts them back.'), () => transport.send('app.resetSettings')); });
document.getElementById('fm-appsettings').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('appsettings', 'ln-filemenu', renderAppSettings); renderStartWithTablet(); });
document.getElementById('fm-viewsettings').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('viewsettings', 'ln-filemenu', renderViewSettings); });
document.getElementById('fm-logviewer').addEventListener('pointerdown', e => { e.stopPropagation(); logViewerParent = 'filemenu'; lnOpen('logviewer', 'ln-filemenu', renderLogViewer); });
document.getElementById('fm-hotkeys').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('hotkeys', 'ln-filemenu', renderHotkeys); });
document.getElementById('fm-simulator').addEventListener('pointerdown', e => { e.stopPropagation(); transport.send('sim.togglePanel'); lnCloseAll(); });
document.getElementById('fm-help').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('help', 'ln-filemenu'); });
document.getElementById('fm-about').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('about', 'ln-filemenu', renderAbout); });
document.getElementById('fm-bugreport').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('bugreport', 'ln-filemenu', renderBugReport); });

// App Settings: units (status) + device toggles (config.display) + app directories (appInfo).
function renderAppSettings() {
  const metric = isMetric();
  document.getElementById('as-metric').classList.toggle('active', metric);
  document.getElementById('as-imperial').classList.toggle('active', !metric);
  const d = config && config.display;
  if (d) for (const b of document.querySelectorAll('#appsettings .as-tgl')) b.classList.toggle('active', !!d[b.dataset.key.split('.')[1]]);
  const dl = document.getElementById('as-dirs'); dl.innerHTML = '';
  for (const dir of (appInfo ? appInfo.directories : [])) {
    const row = document.createElement('div'); row.className = 'as-dir';
    row.innerHTML = '<div class="as-dirname"></div><div class="as-dirpath"></div>';
    row.querySelector('.as-dirname').textContent = dir.exists ? dir.name : tr('{name} (missing)', { name: dir.name });
    row.querySelector('.as-dirpath').textContent = dir.path;
    dl.appendChild(row);
  }
}
for (const b of document.querySelectorAll('#appsettings .ln-segbtn[data-units]'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); transport.send('config.set|units:' + b.dataset.units); });
for (const b of document.querySelectorAll('#appsettings .as-tgl'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); cfgSend(b.dataset.key, b.classList.contains('active') ? '0' : '1'); });

// Start with the Tablet (fork only): the Android app opens by itself when the tablet is switched on (window.agstart,
// WebStartBridge; none in a browser or on another system, where the setting stays hidden). From Android 10 that needs
// "Display over other apps", which the operator allows in Android's settings: switched on without it, the app opens that
// page, and the line under the button says what is missing until it is given. Read when App Settings opens and when the
// app is on the screen again, not in renderAppSettings, which runs on every frame while the panel is open: each read
// asks Android.
const agStart = window.agstart && typeof window.agstart.setOn === 'function' ? window.agstart : null;
function renderStartWithTablet() {
  if (!agStart) return;
  const on = agStart.isOn(), allowed = agStart.allowed();
  document.getElementById('as-start').hidden = false;
  document.getElementById('as-start-btn').classList.toggle('active', on);
  document.getElementById('as-start-allow').hidden = !on || allowed;
  const hint = document.getElementById('as-start-hint');
  hint.classList.toggle('warn', on && !allowed);
  hint.textContent = !on ? tr('AgOpenWeb opens by itself when this tablet is switched on. AutoSteer is always off at the start.')
    : allowed ? tr('AgOpenWeb opens when this tablet is switched on. With a PIN or a pattern on the tablet, it opens once the tablet is unlocked.')
    : tr('Not working yet: in Android, allow AgOpenWeb - GeminiSteer to display over other apps. Greyed out there? Android Settings › Apps › AgOpenWeb - GeminiSteer › ⋮ › Allow restricted settings, then try again.');
}
if (agStart) {
  document.getElementById('as-start-btn').addEventListener('pointerdown', e => {
    e.stopPropagation();
    const on = !agStart.isOn();
    agStart.setOn(on);
    renderStartWithTablet();
    if (on && !agStart.allowed()) agStart.askToAllow();
  });
  document.getElementById('as-start-allow').addEventListener('pointerdown', e => { e.stopPropagation(); agStart.askToAllow(); });
  // Back from Android's settings, the line says whether it was allowed.
  for (const type of ['focus', 'visibilitychange'])
    (type === 'focus' ? window : document).addEventListener(type, renderStartWithTablet);
  renderStartWithTablet();
}

// Language picker
function renderLanguage() {
  const list = document.getElementById('lang-list'); list.innerHTML = '';
  const cur = appInfo ? appInfo.currentLanguage : 'en';
  for (const l of (appInfo ? appInfo.languages : [])) {
    const b = document.createElement('button'); b.className = 'lang-btn' + (l.code === cur ? ' active' : ''); b.textContent = l.name;
    b.addEventListener('pointerdown', e => { e.stopPropagation(); transport.send('app.setLanguage|' + l.code); });
    list.appendChild(b);
  }
}

// View All Settings — read-only tree rendered from the config frame the client already has.
function renderViewSettings() {
  const box = document.getElementById('vs-tree'); box.innerHTML = '';
  if (!config) { box.textContent = tr('Loading…'); return; }
  const groups = { Vehicle: config.vehicle, GPS: config.gps, Roll: config.roll, Tool: config.tool, 'U-Turn': config.uturn, Tram: config.tram, Machine: config.machine, Display: config.display, AutoSteer: config.autosteer };
  for (const name in groups) {
    const obj = groups[name]; if (!obj) continue;
    const sec = document.createElement('div'); sec.className = 'vs-section';
    const h = document.createElement('div'); h.className = 'vs-group'; h.textContent = name; sec.appendChild(h);
    // Nested objects and arrays (sections, pins, …) are flattened into path keys
    // ("sections[0].width"); a list of plain values stays on one row (#112).
    const addRow = (k, v) => {
      const r = document.createElement('div'); r.className = 'vs-row';
      r.innerHTML = '<span class="vs-k"></span><span class="vs-v"></span>';
      r.querySelector('.vs-k').textContent = k; r.querySelector('.vs-v').textContent = String(v);
      sec.appendChild(r);
    };
    const walk = (prefix, v) => {
      if (v === null || typeof v !== 'object') { addRow(prefix, v); return; }
      if (Array.isArray(v)) {
        if (v.every(x => x === null || typeof x !== 'object')) { addRow(prefix, v.join(', ')); return; }
        v.forEach((x, i) => walk(prefix + '[' + i + ']', x));
        return;
      }
      for (const k in v) walk(prefix ? prefix + '.' + k : k, v[k]);
    };
    walk('', obj);
    box.appendChild(sec);
  }
}

// Log Viewer — filter + list (from AppInfo).
let logFilter = 0;
const LOG_LVL = ['Trace', 'Debug', 'Info', 'Warn', 'Error', 'Crit'];
function renderLogViewer() {
  const list = document.getElementById('log-list'); list.innerHTML = '';
  for (const e of (appInfo ? appInfo.logs : [])) {
    if (e.level < logFilter) continue;
    const r = document.createElement('div'); r.className = 'log-row lvl' + e.level;
    r.innerHTML = '<span class="log-t"></span><span class="log-l"></span><span class="log-m"></span>';
    r.querySelector('.log-t').textContent = e.time;
    r.querySelector('.log-l').textContent = LOG_LVL[e.level] || '';
    r.querySelector('.log-m').textContent = e.message;
    list.appendChild(r);
  }
  list.scrollTop = list.scrollHeight;
}
for (const b of document.querySelectorAll('#logviewer .log-filt'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); logFilter = parseInt(b.dataset.lvl); for (const x of document.querySelectorAll('#logviewer .log-filt')) x.classList.toggle('active', x === b); renderLogViewer(); });

// Hotkeys — list + click-to-capture.
let hkCapture = null;
function renderHotkeys() {
  const list = document.getElementById('hk-list'); list.innerHTML = '';
  for (const hk of (appInfo ? appInfo.hotkeys : [])) {
    const r = document.createElement('div'); r.className = 'hk-row';
    r.innerHTML = '<span class="hk-label"></span><button class="hk-key"></button>';
    r.querySelector('.hk-label').textContent = hk.label;
    const kb = r.querySelector('.hk-key');
    kb.textContent = hkCapture === hk.action ? tr('Press a key…') : (hk.key || '—');
    if (hkCapture === hk.action) kb.classList.add('capturing');
    kb.addEventListener('pointerdown', ev => { ev.stopPropagation(); hkCapture = hk.action; renderHotkeys(); });
    list.appendChild(r);
  }
}
window.addEventListener('keydown', e => {
  if (!hkCapture || !document.getElementById('hotkeys').classList.contains('open')) return;
  e.preventDefault();
  if (e.key === 'Escape') { hkCapture = null; renderHotkeys(); return; } // cancel, don't bind Escape (#111)
  const key = e.key.length === 1 ? e.key.toUpperCase() : e.key;
  transport.send('app.setHotkey|' + hkCapture + ':' + key);
  hkCapture = null;
});
document.getElementById('hk-reset').addEventListener('pointerdown', e => { e.stopPropagation(); showConfirm(tr('Reset Hotkeys'), tr('Reset all hotkeys to their defaults?'), () => transport.send('app.resetHotkeys')); });

// Help — external links open in a new tab.
// External links. Inside the desktop launcher (Photino) window.open can't leave the web view,
// so the page asks its host to open the system browser over Photino's message channel.
// App Settings › Export Elevation: the open field's ground points as a table for a spreadsheet.
document.getElementById('as-elevcsv').addEventListener('click', async () => {
  let there = false;
  try { there = (await fetch('/elevation.csv')).ok; } catch { /* told below */ }
  if (there) openExternal(location.origin + '/elevation.csv');
  else showToast(tr('No elevation logged in an open field yet'));
});
function openExternal(url) {
  if (window.external && typeof window.external.sendMessage === 'function') window.external.sendMessage('open|' + url);
  else window.open(url, '_blank');
}
for (const b of document.querySelectorAll('#help .help-link'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); openExternal(b.dataset.url); });

// About
// Fork only: the fork's line opens Renato's version on GitHub, as Help's links open theirs: on the
// press, and on a click with no pointer (Enter on the focused link, a screen reader), which has no
// pointerdown (Sourcery on fork #659; Space is the simulator's Stop key on every screen, map-input.js).
// A tap's own click (detail 1 or more) opens nothing more.
const abForkLink = document.getElementById('ab-forklink');
abForkLink.addEventListener('pointerdown', e => {
  e.stopPropagation();
  openExternal(abForkLink.dataset.url);
});
abForkLink.addEventListener('click', e => {
  if (e.detail === 0) openExternal(abForkLink.dataset.url);
});
function renderAbout() {
  document.getElementById('ab-version').textContent = appInfo ? tr('Version {version}', { version: appInfo.version }) : '';
  document.getElementById('ab-git').textContent = appInfo ? appInfo.gitHash : '';
}

// Bug Report
// The report is a zip on the host. Download fetches it through the system browser, which saves
// it to this device's Downloads: inside an app shell the web view itself can't save a file.
let brFile = null;
function renderBugReport() {
  const s = appInfo ? (appInfo.bugReportStatus || '') : '';
  document.getElementById('br-status').textContent = s;
  const m = /(bugreport_[^\/\\]+\.zip)$/.exec(s);
  brFile = m ? m[1] : null;
  for (const id of ['br-sendbox', 'br-download'])
    document.getElementById(id).style.display = brFile ? '' : 'none';
  // Send Report state, as BugReportRemote codes it: sending, queued, sent|n|url, accepted, rejected|msg.
  const ss = appInfo ? (appInfo.bugReportSendStatus || '') : '';
  const bar = ss.indexOf('|'), kind = bar < 0 ? ss : ss.slice(0, bar), rest = bar < 0 ? '' : ss.slice(bar + 1);
  const issueUrl = kind === 'sent' ? rest.slice(rest.indexOf('|') + 1) : '';
  document.getElementById('br-sendstatus').textContent =
    kind === 'sending' ? tr('Sending…')
    : kind === 'queued' ? tr('No connection: the report sends by itself when the device is back online.')
    : kind === 'sent' ? tr('Sent as issue #{n}. Thank you!', { n: rest.split('|')[0] })
    : kind === 'accepted' ? tr('Sent. Thank you! The GitHub issue opens shortly.')
    : kind === 'rejected' ? tr('Not sent: {reason}', { reason: rest })
    : '';
  brIssueUrl = issueUrl || null;
  document.getElementById('br-openissue').style.display = brIssueUrl ? '' : 'none';
  brSendKind = kind;
  brSendBusy = ['sending', 'queued', 'sent', 'accepted'].includes(kind);
  if (brFile !== brFilesFor) { brFiles = []; brFilesFor = brFile; renderBrFiles(); }
  document.getElementById('br-attach').disabled = brSendBusy || brAttaching;
  document.getElementById('br-screenshot').disabled = brSendBusy || brAttaching;
  brUpdateSend();
}
// Screenshots and files: each one is posted to the host as it is picked and goes into the
// dump under attachments/ (BugReportAttachments). Only the screen holding control may add.
let brFiles = [], brFilesFor = null, brAttaching = false;
// One change to the report's zip at a time: while a file, a screenshot or the notes go in, Attach,
// Take Screenshot and Send wait (sent then, the report went without what was being added; fork only,
// Sourcery on the review copy of official #824). A file taken out goes through the same gate, and the
// list's ✕ wait with them (brDetach; Sourcery on fork #643).
function brSetAttaching(on) {
  brAttaching = on;
  for (const id of ['br-attach', 'br-screenshot']) document.getElementById(id).disabled = on || brSendBusy;
  renderBrFiles();
  brUpdateSend();
}
const brSize = n => n >= 1048576 ? (n / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(n / 1024)) + ' KB';
function renderBrFiles() {
  const box = document.getElementById('br-files'); box.innerHTML = '';
  for (const f of brFiles) {
    const row = document.createElement('div'); row.className = 'br-filerow';
    const nm = document.createElement('span'); nm.className = 'br-fname'; nm.textContent = f.name; nm.translate = false;
    const sz = document.createElement('span'); sz.className = 'br-fsize'; sz.textContent = brSize(f.size);
    const x = document.createElement('button'); x.className = 'ln-x'; x.textContent = '✕'; x.title = tr('Remove');
    x.disabled = brSendBusy || brAttaching;
    x.addEventListener('pointerdown', e => { e.stopPropagation(); brDetach(f.name); });
    row.append(nm, sz, x); box.appendChild(row);
  }
}
// A file taken out of the report: one change to the zip at a time, as a file going in.
async function brDetach(name) {
  if (!brFile || brSendBusy || brAttaching) return;
  brSetAttaching(true);
  try { await brChangeFiles('detach', name, new Uint8Array(0)); }
  finally { brSetAttaching(false); }
}
// zip: the report the file is for, read before any wait (a report created meanwhile is another one).
async function brChangeFiles(op, name, body, zip = brFile) {
  const st = document.getElementById('br-attachstatus');
  const q = new URLSearchParams({ zip, name, client: myClientId || '' });
  let res, reply = null;
  try {
    res = await fetch('/bugreports/' + op + '?' + q, { method: 'POST', body });
    if (res.ok) reply = await res.json();
  } catch (_) { st.textContent = tr('Could not add {name}', { name }); return false; }
  if (res.status === 403) { st.textContent = tr('View only: another screen has control'); return false; }
  if (res.status === 413) { st.textContent = tr('{name} is too large (20 MB at most)', { name }); return false; }
  if (!reply) { st.textContent = tr('Could not add {name}', { name }); return false; }
  const why = {
    TooLarge: tr('{name} is too large (20 MB at most)', { name }),
    TotalTooLarge: tr('Attachments are limited to 25 MB in all'),
    ReportTooLarge: tr('{name} would make the report larger than the 50 MB the report service takes', { name }),
    TooMany: tr('At most 10 attachments'),
    Empty: tr('{name} is empty', { name }),
    Busy: tr('The report is being sent; try again in a moment'),
  }[reply.refusal];
  // Added to the report it was for; a report created meanwhile keeps its own list.
  if (zip === brFile && reply.refusal !== 'Busy') { brFiles = reply.files; renderBrFiles(); }
  st.textContent = why || brAttachHint();
  return !why;
}
document.getElementById('br-attach').addEventListener('click', e => {
  e.stopPropagation();
  if (brFile && !brSendBusy && !brAttaching) document.getElementById('br-file').click();
});
document.getElementById('br-file').addEventListener('change', async e => {
  const picked = [...e.target.files]; e.target.value = '';
  if (!picked.length || !brFile || brAttaching) return;
  const zip = brFile;
  brSetAttaching(true);
  for (const f of picked) {
    document.getElementById('br-attachstatus').textContent = tr('Adding {name}…', { name: f.name });
    if (f.size > 20 * 1048576) { document.getElementById('br-attachstatus').textContent = tr('{name} is too large (20 MB at most)', { name: f.name }); break; }
    if (!await brChangeFiles('attach', f.name, f, zip)) break;
  }
  brSetAttaching(false);
});
// Take Screenshot: the AgOpenWeb screen as it is now, without this panel, added like a picked
// file (screen-HHMMSS.jpg). html-to-image (vendor/) draws the page; the map's WebGL canvas can't
// be read that way, so the map is drawn first from its own picture (mapPictureCanvas, frame.js)
// and the page, with a see-through background, over it. With the card drawer full over the map
// the map is not drawn, and the page alone is taken: also when the drawer goes full while the map's
// picture is waited for (frame.js then answers at once; Sourcery on fork #643). At the map's own
// pixel ratio (dpr, at most 2): a 3x screen's whole page at its own ratio was canvases of 9 times its size.
async function brScreenshot() {
  let map = null;
  if (!CardPane.coversMap) {
    try { map = await mapPictureCanvas(); }
    catch (e) { if (!CardPane.coversMap) throw e; }
  }
  const rc = ckcv.getBoundingClientRect();
  const panel = document.getElementById('bugreport');
  const page = await htmlToImage.toCanvas(document.body, {
    pixelRatio: dpr, width: innerWidth, height: innerHeight, skipFonts: true,
    style: { background: 'transparent' },
    filter: n => !(n === ckcv || n === panel || n.tagName === 'SCRIPT' || n.tagName === 'IFRAME'
      || (n.nodeType === 1 && n.tagName !== 'IMG' && getComputedStyle(n).display === 'none')),
  });
  const out = document.createElement('canvas'); out.width = page.width; out.height = page.height;
  const g = out.getContext('2d');
  g.fillStyle = getComputedStyle(document.body).backgroundColor;
  g.fillRect(0, 0, out.width, out.height);
  if (map) g.drawImage(map, rc.left * dpr, rc.top * dpr, rc.width * dpr, rc.height * dpr);
  g.drawImage(page, 0, 0);
  return new Promise((ok, fail) => out.toBlob(b => b ? ok(b) : fail(new Error('no picture')), 'image/jpeg', 0.9));
}
document.getElementById('br-screenshot').addEventListener('click', async e => {
  e.stopPropagation();
  if (!brFile || brSendBusy || brAttaching) return;
  const zip = brFile; // the report the screenshot is for, whatever is created while it is taken
  brSetAttaching(true);
  const st = document.getElementById('br-attachstatus');
  st.textContent = tr('Taking a screenshot…');
  try {
    const jpeg = await brScreenshot();
    const d = new Date(), two = n => String(n).padStart(2, '0');
    const name = 'screen-' + two(d.getHours()) + two(d.getMinutes()) + two(d.getSeconds()) + '.jpg';
    st.textContent = tr('Adding {name}…', { name });
    await brChangeFiles('attach', name, jpeg, zip);
  } catch (_) { st.textContent = tr('Could not take a screenshot'); }
  brSetAttaching(false);
});
let brIssueUrl = null, brSendBusy = false, brSendKind = '';
// Send needs what the bug report service checks too: a GitHub username or an email to reply to.
// Create needs nothing: it captures the moment. Fork only: the report goes to Renato's version's
// own service (Tools/bugreport-worker src/fork-reports.js), which needs no title or description (a
// report from a tractor often has no time for words), not the official one, whose 15 and 40
// characters of title and description are not asked for here.
const brOne = id => document.getElementById(id).value.replace(/\t/g, ' ').trim();
function brMissing() {
  const gh = brOne('br-ghuser').replace(/^@/, ''), em = brOne('br-email');
  if (gh && !/^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$/.test(gh)) return tr('Not a GitHub username');
  if (em && !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(em)) return tr('Not an email address');
  if (!gh && !em) return tr('Add your GitHub username or email so we can reply');
  return '';
}
function brUpdateSend() {
  const need = brMissing();
  document.getElementById('br-need').textContent = brSendBusy ? '' : need;
  document.getElementById('br-send').disabled = brSendBusy || brAttaching || !!need;
}
for (const id of ['br-title', 'br-desc', 'br-ghuser', 'br-email'])
  document.getElementById(id).addEventListener('input', brUpdateSend);
try {
  document.getElementById('br-ghuser').value = localStorage.getItem('agopenweb.bugReportGitHub') || '';
  document.getElementById('br-email').value = localStorage.getItem('agopenweb.bugReportEmail') || '';
} catch (_) { }
// Fork only: always to Renato's version's own service (app.bugReport.sendFork), whatever Fork Extras says.
// The official maintainers' service takes only builds of the official repository's own commits (its
// BUILD_BRANCHES, an answer of 403 for any other: Chris, 17 Dec 2026), so this version's reports never go there.
function brSend() {
  if (!brFile || brAttaching || brMissing()) return;
  const gh = brOne('br-ghuser').replace(/^@/, ''), em = brOne('br-email');
  try { localStorage.setItem('agopenweb.bugReportGitHub', gh); localStorage.setItem('agopenweb.bugReportEmail', em); } catch (_) { }
  document.getElementById('br-sendstatus').textContent = tr('Sending…');
  document.getElementById('br-send').disabled = true;
  transport.send('app.bugReport.sendFork|' + [brFile, gh, em, brOne('br-title'), document.getElementById('br-desc').value].join('\t'));
}
document.getElementById('br-send').addEventListener('pointerdown', e => {
  e.stopPropagation();
  brSend();
});
document.getElementById('br-docs').addEventListener('pointerdown', e => {
  e.stopPropagation();
  openExternal('https://docs.agopenweb.org/');
});
document.getElementById('br-openissue').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (brIssueUrl) openExternal(brIssueUrl);
});
document.getElementById('br-download').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (brFile) openExternal(location.origin + '/bugreports/' + encodeURIComponent(brFile));
});
// Who the report goes to (fork only). This build is Renato's version, with changes the official one does not
// have: Send Report goes to his version's own service (app.bugReport.sendFork, brSend: an issue on
// renatorgr/AgOpenWeb, the dump in a private repository). The official maintainers' service refuses this version's
// reports, so the panel no longer asks (it offered them until 17 Dec 2026; a choice kept in a browser's localStorage,
// agopenweb.bugReportTo, is not read). A report that can't be sent (a build of one's own, which the service refuses)
// is saved to the device, the title and description typed now written into it (/bugreports/notes, BugReportNotes).
function brAttachHint() { return tr('Attachments go into the zip with the rest of the report.'); }
// What was last written into the report's notes. Pressed again with nothing changed, Save opens
// the download in the press itself: after waiting for the host, a browser outside the app may
// refuse to open it, and "press again" then always works.
let brNotesWritten = null;
document.getElementById('br-forksave').addEventListener('pointerdown', async e => {
  e.stopPropagation();
  if (!brFile) return;
  const file = brFile, st = document.getElementById('br-forkstatus');
  // One change to the zip at a time: an attachment being added, or this report on its way
  // (read from the disk as it goes), is let finish first.
  if (brAttaching) { st.textContent = tr('An attachment is being added: press again in a moment.'); return; }
  if (brSendKind === 'sending' || brSendKind === 'queued') {
    st.textContent = tr('This report is being sent. Wait until it is sent, or create a new report.');
    return;
  }
  const title = brOne('br-title'), desc = document.getElementById('br-desc').value.trim();
  const notes = [file, title, desc].join('\n');
  let written = true;
  if ((title || desc) && notes !== brNotesWritten) {
    brSetAttaching(true);
    try {
      const q = new URLSearchParams({ zip: file, title, client: myClientId || '' });
      const res = await fetch('/bugreports/notes?' + q, { method: 'POST', body: desc });
      written = res.ok && (await res.json()).written === true;
    } catch (_) { written = false; }
    brSetAttaching(false);
    if (written) brNotesWritten = notes;
  }
  openExternal(location.origin + '/bugreports/' + encodeURIComponent(file));
  st.textContent = (written ? '' : tr('The title and description could not be put in the zip.') + ' ')
    + tr('The zip opens in the browser to be saved on this device (it may ask where to save it). If nothing opened, press Save the Report again.');
});
document.getElementById('br-submit').addEventListener('pointerdown', e => {
  e.stopPropagation();
  // No title needed: the point is to capture the moment. The host names it "untitled".
  // The background image stays out unless ticked: it can be 10 MB or more and is rarely the bug.
  const desc = document.getElementById('br-desc').value.replace(/\t/g, ' ');
  // Fork Extras › Bug report off: the image always in, as official.
  const bg = !extraOn(FX.BUG_REPORT) || document.getElementById('br-bgimage').checked ? '1' : '0';
  document.getElementById('br-status').textContent = tr('Creating bug report…');
  sendClientDiag(); // this browser's GPU and frame rate as they are now, into the dump
  // Fork only: every report is for Renato and takes the whole day's logs not sent yet (Fork Extras › Whole day's logs).
  const dayLogs = extraOn(FX.DAY_LOGS) ? '1' : '0';
  transport.send('app.bugReport|' + brOne('br-title') + '\t' + desc + '\t' + bg + '\t' + dayLogs);
});
