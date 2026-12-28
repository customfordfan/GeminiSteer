// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The installer lock (File / Application Menu › Installer Lock; fork only). The installer sets a PIN and ticks the parts
// it locks; while locked their buttons are hidden on every screen (data-il="key" in index.html) and the host refuses
// their commands (InstallerLockService, the door in RemoteServerWiring). The PIN opens them for 30 minutes after the
// last use. The state comes at the end of the Status frame (statusBar.installerLock); the PIN is only ever sent, never
// kept on the page.

// Each part the lock can hold: its bit and key (InstallerLockItem and InstallerLock.All in AgOpenWeb.Models, the same
// ones, in the same order) and its name.
const IL_ITEMS = [
  { key: 'steerWizard', bit: 1, name: tr('Steer Wizard') },
  { key: 'autoSteer', bit: 2, name: tr('AutoSteer Configuration, Smart WAS and Tune on Line') },
  { key: 'roll', bit: 4, name: tr('Roll Correction and Vehicle › Roll') },
  { key: 'resets', bit: 8, name: tr('Reset All Settings, Reset of a profile and putting back a restore point') },
  { key: 'vehicle', bit: 16, name: tr('Vehicle Configuration') },
  { key: 'tool', bit: 32, name: tr('Tool Configuration (implement, U-turn, machine)') },
  { key: 'profiles', bit: 64, name: tr('New, Rename and Delete of profiles') },
  { key: 'forkPages', bit: 128, name: tr('Fork Extras and Bar Buttons pages') },
];
// The panels each part holds: opened through lnOpen, which asks installerLockRefuses first.
const IL_PANELS = {
  autosteercfg: 'autoSteer', smartwas: 'autoSteer', linetune: 'autoSteer',
  rollcorr: 'roll', tractorturn: 'roll',
  vehiclecfg: 'vehicle', toolcfg: 'tool',
  forkextras: 'forkPages', barbuttons: 'forkPages',
};
const IL_PIN_MIN = 4, IL_PIN_MAX = 8; // InstallerLock.MinPinLength / MaxPinLength

// The parts locked now (bits): none with no PIN, while open, or from a host without the lock.
function installerLockedBits() {
  const il = typeof statusBar !== 'undefined' && statusBar ? statusBar.installerLock : null;
  return il && il.pinSet && il.locked ? il.items >>> 0 : 0;
}
function installerLocked(key) {
  const it = IL_ITEMS.find(x => x.key === key);
  return !!it && (installerLockedBits() & it.bit) !== 0;
}
// Says so and answers true when this panel belongs to a part locked now (lnOpen, openSteerWizard).
function installerLockRefuses(panelId) {
  const key = panelId === 'steerwizard' ? 'steerWizard' : IL_PANELS[panelId];
  if (!key || !installerLocked(key)) return false;
  const it = IL_ITEMS.find(x => x.key === key);
  if (typeof showToast === 'function')
    showToast(tr('Locked by the installer: {name}. Unlock it in File › Installer Lock.', { name: it.name }));
  return true;
}

const InstallerLockPage = (() => {
  const panel = document.getElementById('installerlock');
  const list = document.getElementById('il-list');
  const stateEl = document.getElementById('il-state');
  let lastBits = -1;

  const lockNow = () => (typeof statusBar !== 'undefined' && statusBar && statusBar.installerLock) || null;
  const isOpen = () => panel.classList.contains('open');
  const show = (id, on) => { document.getElementById(id).hidden = !on; };
  const pinOf = id => document.getElementById(id).value.trim();
  const clearPins = () => { for (const el of panel.querySelectorAll('.il-pin')) el.value = ''; };
  const goodPin = p => p.length >= IL_PIN_MIN && p.length <= IL_PIN_MAX && /^[0-9]+$/.test(p);

  // A screen that does not hold control is told so by the host, as for every command.
  function send(cmd) {
    if (connState !== 'connected') return false;
    transport.send(cmd);
    return true;
  }

  // The words of the state line: no PIN, locked, open with the minutes left, or waiting after wrong PINs.
  function stateText(il) {
    if (!il || !il.pinSet) return tr('No PIN set: nothing is locked. Tick what to lock, then set a PIN.');
    if (il.waiting) return tr('Wrong PIN too many times: wait {s} s.', { s: Math.max(1, Math.ceil(il.waitS)) });
    if (il.locked) return tr('Locked. The parts ticked are hidden and refused until the PIN is given.');
    const min = Math.max(1, Math.ceil((Number.isFinite(il.relockS) ? il.relockS : 0) / 60));
    return tr('Open: it locks again {m} min after the last use, at the next start, or with Lock Now.', { m: min });
  }

  function render() {
    const il = lockNow();
    const pinSet = !!(il && il.pinSet), locked = pinSet && il.locked, items = il ? il.items >>> 0 : 0;
    const canEdit = !locked;
    stateEl.textContent = stateText(il);
    stateEl.classList.toggle('il-locked', locked);
    list.innerHTML = '';
    for (const it of IL_ITEMS) {
      const on = (items & it.bit) !== 0;
      const row = document.createElement('div'); row.className = 'il-row';
      const name = document.createElement('span'); name.className = 'il-name'; name.textContent = it.name;
      const btn = document.createElement('button'); btn.className = 'rc-tgl il-tgl' + (on ? ' on' : '');
      btn.textContent = on ? tr('Locked') : tr('Not locked');
      btn.disabled = !canEdit;
      btn.addEventListener('pointerdown', e => {
        e.stopPropagation();
        if (!canEdit) return;
        send('lock.items|' + it.key + '|' + (on ? '0' : '1'));
      });
      row.append(name, btn);
      list.appendChild(row);
    }
    show('il-set', !pinSet);
    show('il-unlock', locked);
    show('il-openbox', pinSet && !locked);
    document.getElementById('il-unlock-go').disabled = !!(il && il.waiting);
  }

  // Every Status frame: the locked parts' buttons hidden or shown when what is locked changes, a panel of a part just
  // locked closed, and the page drawn again while it is open.
  function onStatus() {
    const bits = installerLockedBits();
    if (bits !== lastBits) {
      lastBits = bits;
      for (const it of IL_ITEMS) {
        const locked = (bits & it.bit) !== 0;
        for (const el of document.querySelectorAll('[data-il="' + it.key + '"]')) el.classList.toggle('il-hidden', locked);
        for (const el of document.querySelectorAll('[data-il-note="' + it.key + '"]')) el.classList.toggle('il-hidden', !locked);
      }
      const openLocked = Object.keys(IL_PANELS).some(id => {
        const el = document.getElementById(id);
        return el && el.classList.contains('open') && installerLocked(IL_PANELS[id]);
      });
      if (openLocked) lnCloseAll();
    }
    if (isOpen()) render();
  }

  LN_NAV_PANELS.push('installerlock');
  panel.addEventListener('pointerdown', e => e.stopPropagation());
  document.getElementById('fm-installerlock').addEventListener('pointerdown', e => {
    e.stopPropagation();
    lnOpen('installerlock', 'ln-filemenu', () => { clearPins(); render(); });
  });
  // Set PIN (none set yet) and Change PIN (open): the PIN typed twice, 4 to 8 digits.
  function setPin(a, b) {
    const p = pinOf(a), q = pinOf(b);
    if (!goodPin(p)) { showToast(tr('The PIN must be {min} to {max} digits.', { min: IL_PIN_MIN, max: IL_PIN_MAX })); return; }
    if (p !== q) { showToast(tr('The two PINs are not the same.')); return; }
    if (send('lock.setPin|' + p)) clearPins();
  }
  document.getElementById('il-set-go').addEventListener('pointerdown', e => { e.stopPropagation(); setPin('il-pin1', 'il-pin2'); });
  document.getElementById('il-change-go').addEventListener('pointerdown', e => { e.stopPropagation(); setPin('il-new1', 'il-new2'); });
  document.getElementById('il-unlock-go').addEventListener('pointerdown', e => {
    e.stopPropagation();
    const p = pinOf('il-pin');
    if (!p) return;
    if (send('lock.unlock|' + p)) clearPins();
  });
  document.getElementById('il-pin').addEventListener('keydown', e => {
    if (e.key === 'Enter') document.getElementById('il-unlock-go').dispatchEvent(new PointerEvent('pointerdown'));
  });
  document.getElementById('il-lock-go').addEventListener('pointerdown', e => { e.stopPropagation(); send('lock.lock'); });
  document.getElementById('il-remove-go').addEventListener('pointerdown', e => {
    e.stopPropagation();
    showConfirm(tr('Remove PIN'), tr('Remove the PIN? Nothing is locked until a PIN is set again.'), () => send('lock.removePin'));
  });

  return { onStatus, render };
})();
