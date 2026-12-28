// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// ---- XTE display filter (fork only; Fork Extras › XTE display filter, off by definition) ----
// The light bar's distance from the line wanders a centimetre or two either side of 0 on a good line, and an
// installer's customers read it as steering that is never still (Derek, 18 Dec 2026; DaneR's AgOpenWeb has this
// filter). With it on, a distance under AutoSteer › Minimum deviation (autosteer.xteFilterMinCm, kept with the
// vehicle) shows as 0 until it has stayed on one side of the line for Deviation duration (xteFilterSeconds); one
// over the minimum shows at once; once shown it is the real distance until it crosses the line. A dead band with a
// hold, not an average: nothing is shown late, and a distance that lasts is shown as it is.
// For the screen only: the light bar's number, its arrow and its lit cells (overlays.js updateLightbarText, map-layers.js
// lightbarSk, the card pane's strip) read XteFilter.shown(tick). The host steers, logs, writes the GPS log and the bug
// report with the real distance; the light bar's slow yellow average, the XTE chart and the plough's side keep it too.
// Off, every reader gets the tick's own distance: the screen is the official one.
const XteFilter = (() => {
  // No tick for longer than this (guidance off, the link lost, the tab hidden): what was shown is forgotten.
  const GAP_MS = 1000;
  function newState() { return { side: 0, since: 0, last: -Infinity, latched: false }; }
  // One step of the rule, pure (the tests run it in node). xte in metres (+ right of the line), now in ms, minCm in cm,
  // seconds in s. Either setting 0 (or not a number) is no filtering. Returns the distance to show.
  function step(st, xte, now, minCm, seconds) {
    if (!(minCm > 0) || !(seconds > 0) || !Number.isFinite(xte)) { st.side = 0; st.last = -Infinity; st.latched = false; return xte; }
    const side = xte > 0 ? 1 : xte < 0 ? -1 : 0;
    if (now - st.last > GAP_MS || side !== st.side) { st.side = side; st.since = now; st.latched = false; }
    st.last = now;
    if (side === 0) return 0;
    if (!st.latched && (Math.abs(xte) * 100 >= minCm || now - st.since >= seconds * 1000)) st.latched = true;
    return st.latched ? xte : 0;
  }

  const st = newState();
  let memoTick = null, memoVal = 0;
  function on() { return extraOn(FX.XTE_FILTER); }
  // The distance the light bar shows for this tick (metres, + right of the line). Each tick is stepped once, when the
  // first reader asks for it (the readout and the card pane's strip read it on the same frame).
  function shown(t) {
    const raw = (t && t.crossTrackError) || 0;
    const cfg = config && config.autosteer;
    if (!t || !cfg || !on()) { st.side = 0; st.last = -Infinity; st.latched = false; memoTick = null; return raw; }
    if (t === memoTick) return memoVal;
    memoTick = t;
    memoVal = step(st, raw, performance.now(), cfg.xteFilterMinCm, cfg.xteFilterSeconds);
    return memoVal;
  }

  // ---- Its panel: opened by a tap on the light bar's number or from Screen & Alerts › Guidance Bar ----
  const panel = document.getElementById('xtefilter');
  const liveEl = document.getElementById('xf-live'), offEl = document.getElementById('xf-off');
  let from = null;       // the panel it was opened from ('screenalerts'), for Back; null: back to the map
  let filled = null, filledMetric = null; // the config frame and the units the sliders were last filled with
  LN_NAV_PANELS.push('xtefilter');
  panel.addEventListener('pointerdown', e => e.stopPropagation());
  wireCfgControls(panel);
  function open(fromPanel) {
    from = fromPanel || null;
    lnOpen('xtefilter', fromPanel === 'screenalerts' ? 'ln-screenalerts' : null, () => { filled = null; render(); });
  }
  panel.querySelector('.xf-back').addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (from === 'screenalerts') lnOpen('screenalerts', 'ln-screenalerts', populateScreenAlerts);
    else lnCloseAll();
  });
  document.getElementById('sa-xtefilter').addEventListener('pointerdown', e => {
    e.stopPropagation();
    open('screenalerts');
  });
  // The light bar's number: a button while the filter is on (lb-core.xf-tap, css/fork-extras.css).
  lbCore.addEventListener('pointerdown', e => {
    if (!on()) return;
    e.stopPropagation();
    open(null);
  });

  function cmText(m) { return fmtUnit(Math.abs(m) * 100, 'cm', 1) + (m > 0.0005 ? ' R' : m < -0.0005 ? ' L' : ''); }
  // Every frame (frame.js): the number a button or not, and the open panel's sliders and its live line.
  function render() {
    const isOn = on();
    lbCore.classList.toggle('xf-tap', isOn);
    if (!panel.classList.contains('open')) return;
    offEl.style.display = isOn ? 'none' : '';
    if (config !== filled || isMetric() !== filledMetric) { filled = config; filledMetric = isMetric(); populateCfgControls(panel, false); }
    const guided = !!(tick && tick.guidanceActive);
    liveEl.textContent = !isOn ? '' : !guided ? tr('No line in use: the distance shows here once a line is.')
      : tr('Real {real} · shown {shown}', { real: cmText(tick.crossTrackError || 0), shown: cmText(shown(tick)) });
  }

  return { step, newState, shown, render, open, GAP_MS };
})();
