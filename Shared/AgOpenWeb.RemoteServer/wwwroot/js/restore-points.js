// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Restore Settings (File / Application Menu › Restore Settings; fork only). A restore point is a copy of the settings,
// every vehicle and tool profile with its AutoSteer settings, and the NTRIP profiles (RestorePointService). The app
// keeps one before the Steer Wizard opens, before a reset, before putting another back and once a day; the operator
// makes one by hand; the installer keeps one setup of their own, saved or deleted only with the installer lock open,
// put back by anyone. The points come in the RestorePoints frame (onRestorePoints); putting one back or deleting it is
// the installer lock's Resets part (refused by the host while locked, hidden here).
// Kept simple for the operator (Renato, 19 Dec 2026): each point is one line; a tap opens it, asks the host what putting
// it back changes and shows that with Put Back (and Delete, for the installer's setup and a point made by hand: the
// app's own go by themselves) under it, one point open at a time; the newest 10 are listed until Show All.

// The words for each kind of point (RestorePointKind's keys).
const RP_KINDS = {
  installer: tr("Installer's setup"),
  byHand: tr('Made by hand'),
  beforeSteerWizard: tr('Before the Steer Wizard'),
  beforeReset: tr('Before a reset'),
  beforeRestore: tr('Before settings were put back'),
  daily: tr('Daily'),
};

// The Steer Wizard on a steering that is already set up says what it may change and that a restore point is kept
// (openSteerWizard in js/wizards.js). Set up: the WAS zero or the counts per degree are not the defaults. Only with a
// host that keeps restore points (it sends the defaults).
function restoreSteerSetUp() {
  const d = RestorePointsPage.steerDefaults();
  const a = typeof config !== 'undefined' && config ? config.autosteer : null;
  if (!d || !a) return false;
  return a.wasOffset !== d.wasOffset || Math.abs(a.countsPerDegree - d.countsPerDegree) > 1e-6;
}

const RestorePointsPage = (() => {
  const panel = document.getElementById('restore');
  const list = document.getElementById('rsp-list');
  const card = document.getElementById('rsp-installer');
  // The box of the point open, moved under its line: its parts are found now, while it is in the page.
  const diffBox = document.getElementById('rsp-diff');
  const diffRows = document.getElementById('rsp-diff-rows');
  const diffMore = document.getElementById('rsp-diff-more');
  const diffApply = document.getElementById('rsp-diff-apply');
  const diffDelete = document.getElementById('rsp-diff-delete');
  const moreBtn = document.getElementById('rsp-more');
  const LISTED = 10;         // the newest points listed until Show All
  let state = null;          // the host's last RestorePoints frame
  let openId = null;         // the point open (its differences asked for)
  let showAll = false;
  let lockKey = '';          // the lock's state last drawn with (drawn again only when it changes)

  const isOpen = () => panel.classList.contains('open');
  const lockNow = () => (typeof statusBar !== 'undefined' && statusBar && statusBar.installerLock) || null;
  // The installer's setup is saved or deleted only with a PIN set and the lock open (the host checks it too).
  const installerOpen = () => { const il = lockNow(); return !!(il && il.pinSet && !il.locked); };
  // Putting a point back or deleting it is the lock's Resets part: hidden while it is locked (not the installer's setup).
  const resetsLocked = () => typeof installerLocked === 'function' && installerLocked('resets');
  const canPutBack = p => p.kind === 'installer' || !resetsLocked();
  // The app's own points go by themselves, the oldest first (the host refuses to delete one).
  const canDelete = p => p.kind === 'installer' ? installerOpen() : p.kind === 'byHand' && !resetsLocked();
  const when = ms => {
    const d = new Date(ms);
    return isNaN(d) ? '' : d.toLocaleString(undefined, { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
  };
  const allPoints = () => (state ? [state.installer, ...(state.points || [])].filter(Boolean) : []);

  function send(cmd) {
    if (connState !== 'connected') return false;
    transport.send(cmd);
    return true;
  }

  function askPutBack(p) {
    const what = p.kind === 'installer' ? tr("the installer's setup") : tr('the settings of {when}', { when: when(p.when) });
    showConfirm(tr('Put Back'),
      tr('Put back {what}? The settings in use are kept first as a restore point, so this can be undone.', { what }),
      // The differences shown were against the settings before: the point is closed (the host drops them too).
      () => { if (send('restore.apply|' + p.id)) { openId = null; render(); } });
  }

  function askDelete(p) {
    const what = p.kind === 'installer' ? tr("the installer's setup") : tr('the restore point of {when}', { when: when(p.when) });
    showConfirm(tr('Delete'), tr('Delete {what}? It cannot be put back after that.', { what }),
      () => { if (send('restore.delete|' + p.id)) { openId = null; render(); } });
  }

  // A tap on a point's line opens it (what putting it back changes, asked of the host) or closes it.
  function toggle(p) {
    if (openId === p.id) { openId = null; send('restore.diff|'); }
    else { openId = p.id; send('restore.diff|' + p.id); }
    render();
  }

  // One point: its line (what it is, when, the profiles in use then) and, open, the box under it.
  function item(p) {
    const it = document.createElement('div'); it.className = 'rsp-item';
    const r = document.createElement('div'); r.className = 'rsp-row' + (openId === p.id ? ' on' : '');
    const text = document.createElement('div'); text.className = 'rsp-text';
    const head = document.createElement('div'); head.className = 'rsp-head';
    head.textContent = (RP_KINDS[p.kind] || p.kind) + ' · ' + when(p.when);
    const sub = document.createElement('div'); sub.className = 'rsp-sub';
    sub.textContent = (p.vehicle || '-') + ' / ' + (p.tool || '-');
    text.append(head, sub);
    if (p.damaged) {
      const bad = document.createElement('div'); bad.className = 'rsp-bad';
      bad.textContent = tr('Changed outside the app: it is not put back.');
      text.appendChild(bad);
    }
    const mark = document.createElement('div'); mark.className = 'rsp-mark';
    mark.textContent = openId === p.id ? '▾' : '▸';
    r.append(text, mark);
    r.addEventListener('pointerdown', e => { e.stopPropagation(); toggle(p); });
    it.appendChild(r);
    if (openId === p.id) it.appendChild(diffBox);
    return it;
  }

  function renderDiff() {
    const d = state && state.diff;
    const p = openId ? allPoints().find(x => x.id === openId) : null;
    if (!p) { diffBox.hidden = true; openId = null; return; }
    diffBox.hidden = false;
    diffRows.innerHTML = '';
    if (!d || d.id !== p.id) diffMore.textContent = tr('Looking…');
    else if (!d.rows.length) diffMore.textContent = tr('Nothing: the settings in use are the same as this copy.');
    else diffMore.textContent = d.more > 0 ? tr('{n} more not shown.', { n: d.more }) : '';
    if (d && d.id === p.id) {
      for (const x of d.rows) {
        const line = document.createElement('tr');
        for (const v of [x.what, x.key || tr('(the whole file)'), x.now, x.then]) {
          const td = document.createElement('td'); td.textContent = v; line.appendChild(td);
        }
        diffRows.appendChild(line);
      }
    }
    diffApply.hidden = !canPutBack(p);
    diffApply.disabled = !!p.damaged;
    diffApply.onpointerdown = e => { e.stopPropagation(); if (!diffApply.disabled) askPutBack(p); };
    diffDelete.hidden = !canDelete(p);
    diffDelete.onpointerdown = e => { e.stopPropagation(); askDelete(p); };
  }

  function render() {
    const s = state;
    const inst = s && s.installer;
    card.innerHTML = '';
    if (inst) card.appendChild(item(inst));
    else {
      const none = document.createElement('div'); none.className = 'sa-hint';
      none.textContent = tr('Not saved yet.');
      card.appendChild(none);
    }
    const save = document.getElementById('rsp-saveinstaller');
    save.hidden = !installerOpen();
    save.textContent = inst ? tr("Replace the Installer's Setup") : tr("Save the Installer's Setup");
    document.getElementById('rsp-saveinstaller-hint').hidden = installerOpen();
    list.innerHTML = '';
    const points = (s && s.points) || [];
    if (!points.length) {
      const none = document.createElement('div'); none.className = 'sa-hint';
      none.textContent = tr('None yet.');
      list.appendChild(none);
    }
    // The point open stays listed (it may be past the newest 10 only after Show All).
    const listed = showAll ? points : points.filter((p, i) => i < LISTED || p.id === openId);
    for (const p of listed) list.appendChild(item(p));
    moreBtn.hidden = listed.length >= points.length;
    moreBtn.textContent = tr('Show All ({n})', { n: points.length });
    document.getElementById('rsp-kept').textContent = s && s.kept
      ? tr('The newest {a} kept by the app and {b} made by hand are kept.', { a: s.kept.automatic, b: s.kept.byHand }) : '';
    renderDiff();
  }

  LN_NAV_PANELS.push('restore');
  panel.addEventListener('pointerdown', e => e.stopPropagation());
  document.getElementById('fm-restore').addEventListener('pointerdown', e => {
    e.stopPropagation();
    lnOpen('restore', 'ln-filemenu', () => { openId = null; showAll = false; render(); });
  });
  document.getElementById('rsp-make').addEventListener('pointerdown', e => { e.stopPropagation(); send('restore.make'); });
  moreBtn.addEventListener('pointerdown', e => { e.stopPropagation(); showAll = true; render(); });
  document.getElementById('rsp-saveinstaller').addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (!installerOpen()) return;
    const replace = !!(state && state.installer);
    showConfirm(tr("Installer's Setup"),
      replace ? tr("Replace the installer's setup with the settings in use now?")
              : tr("Save the settings in use now as the installer's setup?"),
      () => send('restore.saveInstaller'));
  });

  return {
    set(s) { state = s; if (isOpen()) render(); },
    onStatus() {
      const il = lockNow();
      const key = il ? [il.pinSet, il.locked, il.items].join('|') : '';
      if (key === lockKey) return;
      lockKey = key;
      if (isOpen()) render();
    },
    steerDefaults() { return state && state.steerDefaults ? state.steerDefaults : null; },
    render,
  };
})();
