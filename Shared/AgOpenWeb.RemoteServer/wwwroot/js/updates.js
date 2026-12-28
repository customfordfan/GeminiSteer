// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The app menu's Check for Updates (fork only). Nothing is looked up by itself: Check asks the host, which
// asks GitHub for the "beta" and "stable" releases and says which hold something new; Update on one downloads
// it, checks it and swaps the program's files (UpdateService). The page only asks /update/status every
// second while the panel is open and sends the two commands; it holds no rule of its own.

const Updates = (() => {
  let last = null, timer = null, askedError = '';

  const NAMES = { beta: tr('Beta'), stable: tr('Stable') };

  async function poll() {
    try {
      const res = await fetch('/update/status', { cache: 'no-store' });
      if (res.ok) last = await res.json();
    } catch (_) { /* host busy: the next poll */ }
    render();
  }

  async function post(path) {
    try {
      const res = await fetch(path + (path.includes('?') ? '&' : '?') + 'client=' + encodeURIComponent(myClientId || ''), { method: 'POST' });
      if (res.status === 403) return tr('View only: another screen has control');
      if (!res.ok) return tr('The host did not answer.');
      return (await res.json()).error || '';
    } catch (_) { return tr('The host did not answer.'); }
  }

  function mb(bytes) { return (bytes / 1048576).toFixed(0) + ' MB'; }

  function relationText(c) {
    switch (c.relation) {
      case 'NotPublished': return tr('Nothing has been published here yet.');
      case 'Same': return tr('You have the latest update.');
      case 'Older': return tr('Your version already has everything in this one.');
      case 'Failed': return c.error || tr('Could not be checked.');
      case 'Different': return tr('A different build from yours. Installing it replaces yours.');
      default: return tr('There is a newer update available.');
    }
  }

  // The place updates come from (Claudesteer or GeminiSteer): the host keeps the choice and forgets what
  // an earlier check found; the page only shows the list the host gives and sends the pick.
  function renderSources(s, canAsk, busy) {
    const box = document.getElementById('up-src-box');
    const list = (s && s.sources) || [];
    box.style.display = list.length > 1 ? '' : 'none';
    const holder = document.getElementById('up-sources');
    holder.replaceChildren();
    for (const src of list) {
      const b = document.createElement('button');
      b.className = 'fo-btn';
      if (src.id === s.source) { b.style.borderColor = '#39FF6A'; b.style.borderWidth = '2px'; }
      b.textContent = (src.id === s.source ? '\u2713 ' : '') + src.name;
      b.disabled = !canAsk || busy;
      b.addEventListener('pointerdown', async e => {
        e.stopPropagation();
        if (src.id === s.source) return;
        askedError = await post('/update/source?id=' + encodeURIComponent(src.id));
        poll();
      });
      holder.append(b);
    }
  }

  function sourceName() {
    const s = last;
    const m = s && (s.sources || []).find(x => x.id === s.source);
    return m ? m.name : '';
  }

  function render() {
    const panel = document.getElementById('updates');
    if (!panel.classList.contains('open')) return;
    const s = last;
    document.getElementById('up-version').textContent = s
      ? tr('You have version {v}', { v: s.version + (s.commit ? ' (' + s.commit.slice(0, 7) + ')' : '') }) : '';
    document.getElementById('up-unsupported').style.display = s && !s.supported ? '' : 'none';
    const busy = !!s && s.state !== 'idle' && s.state !== 'failed';
    const canAsk = !!s && s.supported && iHoldControl;
    const check = document.getElementById('up-check');
    check.disabled = !canAsk || busy;
    let text = askedError;
    if (s && s.message) text = s.message;
    if (!s || !s.supported) text = text || '';
    else if (!iHoldControl) text = tr('View only: another screen has control');
    document.getElementById('up-status').textContent = text;
    const bar = document.getElementById('up-bar');
    bar.style.display = s && s.state === 'downloading' ? '' : 'none';
    document.getElementById('up-barfill').style.width = (s ? s.percent : 0) + '%';

    renderSources(s, canAsk, busy);
    const list = document.getElementById('up-list');
    list.replaceChildren();
    if (!s) return;
    for (const c of s.channels) {
      const row = document.createElement('div');
      row.style.marginTop = '12px';
      const head = document.createElement('div');
      head.className = 'cfg-label';
      head.textContent = NAMES[c.channel] || c.channel;
      row.append(head);
      const note = document.createElement('div');
      note.className = 'sa-hint';
      const big = c.relation === 'Same' || c.relation === 'Newer';
      if (big) {
        note.style.fontSize = '1.3em';
        note.style.fontWeight = 'bold';
        note.style.color = c.relation === 'Same' ? '#2e9e44' : '#e08a00';
        note.textContent = (c.relation === 'Same' ? '\u2713 ' : '\u2191 ') + relationText(c);
        row.append(note);
        if (c.name) {
          const det = document.createElement('div');
          det.className = 'sa-hint';
          det.textContent = c.name + (c.size ? ' \u00b7 ' + mb(c.size) : '');
          row.append(det);
        }
      } else {
        note.textContent = relationText(c) + (c.name ? ' ' + c.name + (c.size ? ' \u00b7 ' + mb(c.size) : '') : '');
        row.append(note);
      }
      if (c.relation === 'Newer' || c.relation === 'Different') {
        const b = document.createElement('button');
        b.className = 'fo-btn';
        b.style.marginTop = '6px';
        b.textContent = c.relation === 'Newer' ? tr('Update to this {name} version', { name: NAMES[c.channel] || c.channel })
                                               : tr('Install this {name} version', { name: NAMES[c.channel] || c.channel });
        b.disabled = !canAsk || busy;
        b.addEventListener('pointerdown', e => { e.stopPropagation(); install(c.channel); });
        row.append(b);
      }
      list.append(row);
    }
  }

  async function install(channel) {
    const from = sourceName();
    showConfirm(from ? tr('Update from {source}', { source: from }) : tr('Update AgOpenWeb'),
      tr('The program will close and open again by itself. On Android, your browser opens the GitHub download page: download the Android APK file there, then tap it and Install. Make sure AutoSteer is off and nothing is being worked.'),
      async () => {
        askedError = await post('/update/install?channel=' + channel);
        poll();
      });
  }

  async function check() {
    askedError = await post('/update/check');
    poll();
  }

  function start() {
    last = null; askedError = '';
    poll();
    clearInterval(timer);
    timer = setInterval(() => {
      if (!document.getElementById('updates').classList.contains('open')) { clearInterval(timer); timer = null; return; }
      poll();
    }, 1000);
  }

  LN_NAV_PANELS.push('updates');
  document.getElementById('updates').addEventListener('pointerdown', e => e.stopPropagation());
  document.getElementById('up-check').addEventListener('pointerdown', e => { e.stopPropagation(); check(); });
  document.getElementById('fm-updates').addEventListener('pointerdown', e => {
    e.stopPropagation();
    lnOpen('updates', 'ln-filemenu', start);
  });
  return { render };
})();
