// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The Bar Buttons page (app menu): the buttons of the map's bars the operator never uses, hidden on this computer, and
// up to five quick buttons on the bottom bar, each one tap from a line the Quick AB dialog makes, the Tracks manager or
// a tram pass put where the tractor is (fork only).

// Each button that can be hidden: its bit and key (BarButton and BarButtons.All in AgOpenWeb.Models, the same ones),
// its bar and its name. The buttons themselves are marked data-bb="key" in index.html (a pair, as the nudge arrows,
// shares a key). icon: the row's picture for a button whose bar sets its own only while the bar is drawn (with no
// field open it has none yet). AutoSteer, the section buttons, the U-turn button and the File / Application Menu are
// not here: they always show. The host keeps the choice in AppSettings and sends it at the end of the Config frame
// (config.barButtonsHidden); Fork Extras › Buttons hidden on the Bar Buttons page off shows them all, as official.
const BAR_BUTTONS = [
  { key: 'skipRows', bit: 1, bar: 'bottom', name: tr('U-turn skip rows') },
  { key: 'skipMode', bit: 2, bar: 'bottom', name: tr('U-turn skip mode'), icon: 'YouSkipOff.png' },
  { key: 'mappingColour', bit: 4, bar: 'bottom', name: tr('Section mapping colour') },
  { key: 'resetTool', bit: 8, bar: 'bottom', name: tr('Reset tool heading') },
  { key: 'sectionsInHeadland', bit: 16, bar: 'bottom', name: tr('Section control in headland'), icon: 'HeadlandSectionOn.png' },
  { key: 'headland', bit: 32, bar: 'bottom', name: tr('Headland on/off'), icon: 'HeadlandOn.png' },
  { key: 'flags', bit: 64, bar: 'bottom', name: tr('Flags') },
  { key: 'nudge', bit: 128, bar: 'bottom', name: tr('Nudge line left and right') },
  { key: 'snapToPivot', bit: 256, bar: 'bottom', name: tr('Snap to pivot') },
  { key: 'tramLines', bit: 512, bar: 'bottom', name: tr('Tram lines'), icon: 'TramOff.png' },
  { key: 'abLineMenu', bit: 1024, bar: 'bottom', name: tr('AB line options') },
  { key: 'contour', bit: 2048, bar: 'right', name: tr('Contour'), icon: 'ContourOff.png' },
  { key: 'nextTrack', bit: 4096, bar: 'right', name: tr('Next and previous track') },
  { key: 'autoTrack', bit: 8192, bar: 'right', name: tr('Auto track'), icon: 'AutoTrackOff.png' },
  { key: 'allLines', bit: 8388608, bar: 'right', name: tr('Show all lines') },
  { key: 'screenAlerts', bit: 16384, bar: 'left', name: tr('Screen & Alerts') },
  { key: 'tools', bit: 32768, bar: 'left', name: tr('Tools') },
  { key: 'vehicle', bit: 65536, bar: 'left', name: tr('Vehicle & Tool Configuration') },
  { key: 'autoSteerConfig', bit: 131072, bar: 'left', name: tr('AutoSteer Configuration') },
  { key: 'fieldOps', bit: 262144, bar: 'left', name: tr('Field Operations') },
  { key: 'fieldTools', bit: 524288, bar: 'left', name: tr('Field Tools') },
  { key: 'vt', bit: 1048576, bar: 'left', name: tr('Virtual Terminal') },
  { key: 'webCards', bit: 2097152, bar: 'left', name: tr('Web Cards') },
  { key: 'network', bit: 4194304, bar: 'left', name: tr('Network IO') },
];
const BAR_NAMES = { bottom: tr('Bottom bar'), right: tr('Right bar'), left: tr('Left bar') };

// The quick buttons: their bit and key (QuickButton and QuickButtons.All in AgOpenWeb.Models, the same ones, in the same
// order) and their name. Each is a button marked data-qb="key" on the bottom bar in index.html, after the AB line button;
// a press starts what the Quick AB dialog's button of the same name starts (startQuickTrack in js/tracks.js), the first
// pass on the right, Tracks opens the Tracks manager and Tram pass here makes the pass shown a highlighted tram pass
// (tramPassHere in js/config-panels.js). The straight line is Drive AB (the operator presses A and B):
// never A+, whose B is put by itself (an installer's customers made crooked lines with it, 20 Dec 2026). None by
// definition, QUICK_MOST at most; the host keeps the choice in AppSettings and sends it at the end of the Config frame
// (config.quickButtons). Shown only with Fork Extras › Buttons hidden on the Bar Buttons page on (data-fx).
const QUICK_BUTTONS = [
  { key: 'driveAB', bit: 1, name: tr('Drive AB') },
  { key: 'recordCurve', bit: 2, name: tr('Record a curve') },
  { key: 'boundaryCurve', bit: 4, name: tr('Curve along the boundary') },
  { key: 'boundaryEdge', bit: 8, name: tr('AB line on the longest edge') },
  { key: 'drawStraight', bit: 16, name: tr('Draw a straight line on the map') },
  { key: 'drawCurve', bit: 32, name: tr('Draw a curve on the map') },
  { key: 'tracks', bit: 64, name: tr('Tracks') },
  { key: 'tramHere', bit: 128, name: tr('Tram pass here') },
];
const QUICK_MOST = 5;

const BarButtons = (() => {
  const list = document.getElementById('bb-list');
  let lastHidden = -1, lastOn = null;
  // The rows tapped that no Config frame has shown yet: key -> { hide, at }. A Config frame the host sent before it took
  // the tap draws the row as the tap left it, not back as it was, so the next tap still sends the other way (Sourcery
  // on fork #429). The host's choice is drawn again once a frame says the same, or after PENDING_MS (a tap it did not take).
  const pending = new Map();
  const PENDING_MS = 3000;

  const hiddenNow = () => (config && config.barButtonsHidden) >>> 0;

  function wait(key, hide) {
    const p = { hide, at: performance.now() };
    pending.set(key, p);
    setTimeout(() => {
      if (pending.get(key) !== p) return;
      pending.delete(key);
      if (document.getElementById('barbuttons').classList.contains('open')) render();
    }, PENDING_MS + 100);
  }

  // The button's own picture on the page (an icon, or its words for a text button), as it looks on the bar now; a
  // button whose bar has not been drawn yet (no field open) has its row's icon.
  function picture(b) {
    const el = document.querySelector('[data-bb="' + b.key + '"]');
    const img = el && el.querySelector('img');
    const src = img && img.getAttribute('src') ? img.src : img && b.icon ? '/icons/' + b.icon : '';
    if (src) {
      const i = document.createElement('img'); i.className = 'bb-ic'; i.src = src; i.alt = ''; return i;
    }
    const svg = el && el.querySelector('svg'); // Web Cards and Network IO draw their icons inline
    if (svg) {
      const box = document.createElement('span'); box.className = 'bb-ic bb-svg';
      const copy = svg.cloneNode(true); copy.removeAttribute('class'); box.appendChild(copy); return box;
    }
    const t = document.createElement('span'); t.className = 'bb-ic bb-txt'; t.textContent = el ? el.textContent.trim() : '';
    return t;
  }

  // The quick buttons' rows: the same pending rule as the rows below. A tap that would make a sixth is sent all the
  // same, and the host answers it with a toast; the row is not flipped (nor any row while the link is down or another
  // screen holds control).
  const quick = document.getElementById('bb-quick');
  const quickHead = document.getElementById('bb-quick-head');
  const quickPending = new Map();
  const quickNow = () => (config && config.quickButtons) >>> 0;
  function waitQuick(key, on) {
    const p = { on, at: performance.now() };
    quickPending.set(key, p);
    setTimeout(() => {
      if (quickPending.get(key) !== p) return;
      quickPending.delete(key);
      if (document.getElementById('barbuttons').classList.contains('open')) render();
    }, PENDING_MS + 100);
  }
  function quickShown() {
    const set = quickNow();
    return QUICK_BUTTONS.filter(q => { const p = quickPending.get(q.key); return p ? p.on : !!(set & q.bit); });
  }
  function quickPicture(q) {
    const img = document.querySelector('#bottomnav [data-qb="' + q.key + '"] img');
    const i = document.createElement('img'); i.className = 'bb-ic'; i.alt = ''; if (img) i.src = img.src; return i;
  }
  function renderQuick() {
    quick.innerHTML = '';
    const shown = quickShown();
    quickHead.textContent = tr('Quick buttons on the bottom bar ({n} of {most})', { n: shown.length, most: QUICK_MOST });
    for (const q of QUICK_BUTTONS) {
      let on = shown.includes(q);
      const row = document.createElement('div'); row.className = 'bb-row';
      const name = document.createElement('span'); name.className = 'bb-name'; name.textContent = q.name;
      const btn = document.createElement('button'); btn.className = 'rc-tgl bb-tgl';
      const show = () => { btn.textContent = on ? tr('On the bar') : tr('Off'); btn.classList.toggle('on', on); };
      show();
      btn.addEventListener('pointerdown', e => {
        e.stopPropagation();
        if (connState !== 'connected') return;
        const next = !on;
        transport.send('buttons.quick|' + q.key + '|' + (next ? '1' : '0'));
        if (!iHoldControl || (next && quickShown().length >= QUICK_MOST)) return;
        on = next; show(); waitQuick(q.key, on);
        quickHead.textContent = tr('Quick buttons on the bottom bar ({n} of {most})', { n: quickShown().length, most: QUICK_MOST });
      });
      row.append(quickPicture(q), name, btn);
      quick.appendChild(row);
    }
  }

  function render() {
    renderQuick();
    list.innerHTML = '';
    const hidden = hiddenNow();
    for (const bar of ['bottom', 'right', 'left']) {
      const head = document.createElement('div'); head.className = 'cfg-label bb-bar'; head.textContent = BAR_NAMES[bar];
      list.appendChild(head);
      for (const b of BAR_BUTTONS.filter(x => x.bar === bar)) {
        const p = pending.get(b.key);
        let hide = p ? p.hide : !!(hidden & b.bit);
        const row = document.createElement('div'); row.className = 'bb-row';
        const name = document.createElement('span'); name.className = 'bb-name'; name.textContent = b.name;
        const btn = document.createElement('button'); btn.className = 'rc-tgl bb-tgl';
        const show = () => { btn.textContent = hide ? tr('Hidden') : tr('Shown'); btn.classList.toggle('on', !hide); };
        show();
        // Each tap flips the row at once and sends what it shows now: a second tap before the host's Config frame
        // comes back sends the other way, not the same command again. A tap the host cannot take leaves the row as it
        // was (Sourcery on fork #429): with the link down nothing is sent, and another screen's control drops it (the
        // page says "View only", alerts.js).
        btn.addEventListener('pointerdown', e => {
          e.stopPropagation();
          if (connState !== 'connected') return;
          const next = !hide;
          transport.send('buttons.hide|' + b.key + '|' + (next ? '1' : '0'));
          if (!iHoldControl) return;
          hide = next; show(); wait(b.key, hide);
        });
        row.append(picture(b), name, btn);
        list.appendChild(row);
      }
    }
  }

  // Every Config frame: the buttons hidden and the quick buttons put in force when the choice or the extra changed.
  let lastQuick = -1;
  function onConfig(c) {
    const hidden = (c && c.barButtonsHidden) >>> 0, on = extraOn(FX.BAR_BUTTONS);
    const quickSet = (c && c.quickButtons) >>> 0;
    const now = performance.now();
    for (const [key, p] of pending) {
      const b = BAR_BUTTONS.find(x => x.key === key);
      if (!b || !!(hidden & b.bit) === p.hide || now - p.at > PENDING_MS) pending.delete(key);
    }
    for (const [key, p] of quickPending) {
      const q = QUICK_BUTTONS.find(x => x.key === key);
      if (!q || !!(quickSet & q.bit) === p.on || now - p.at > PENDING_MS) quickPending.delete(key);
    }
    if (hidden !== lastHidden || on !== lastOn) {
      lastHidden = hidden; lastOn = on;
      for (const b of BAR_BUTTONS)
        for (const el of document.querySelectorAll('[data-bb="' + b.key + '"]'))
          el.classList.toggle('bb-hidden', on && !!(hidden & b.bit));
    }
    if (quickSet !== lastQuick) {
      lastQuick = quickSet;
      for (const q of QUICK_BUTTONS)
        for (const el of document.querySelectorAll('#bottomnav [data-qb="' + q.key + '"]'))
          el.classList.toggle('qb-on', !!(quickSet & q.bit));
      document.getElementById('bn-qsep').classList.toggle('qb-on', quickSet !== 0);
      if (typeof placeCorner === 'function') placeCorner(); // the bottom bar is wider or narrower
    }
    if (document.getElementById('barbuttons').classList.contains('open')) render();
  }

  // A quick button's press: what the Quick AB dialog's button of the same name starts, the first pass on the right
  // (as the dialog opens on Right). Not while a line is being made (its own bar is up: finish or cancel it first), and
  // only from the screen in control; Tracks is the Tracks manager, which an observer can look at.
  function pressQuick(key) {
    abFlyoutClose();
    if (key === 'tracks') { openTracksManager(); return; }
    if (!iHoldControl) return;
    if (abFlow) { flashHint(tr('Finish or cancel the line being made first')); return; }
    if (key === 'tramHere') { tramPassHere(); return; }
    startQuickTrack(key, 'right');
  }
  for (const el of document.querySelectorAll('#bottomnav [data-qb]'))
    el.addEventListener('pointerdown', e => { e.stopPropagation(); pressQuick(el.dataset.qb); });

  LN_NAV_PANELS.push('barbuttons');
  document.getElementById('barbuttons').addEventListener('pointerdown', e => e.stopPropagation());
  document.getElementById('fm-barbuttons').addEventListener('pointerdown', e => {
    e.stopPropagation();
    lnOpen('barbuttons', 'ln-filemenu', render);
  });
  document.getElementById('bb-showall').addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (connState !== 'connected') return;
    transport.send('buttons.hide|all|0');
    if (!iHoldControl) return;
    for (const b of BAR_BUTTONS) wait(b.key, false);
    render();
  });

  return { onConfig, render, pressQuick };
})();
