// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Lower-right cluster (roll gauge, camera pad), the clock, charts, the tool panels (roll correction and the tractor's roll zero card, offset fix, import tracks, recorded path, boundary recording), card dragging.

// ---- Lower-right cluster: roll gauge + camera/mode pad + clock ----
const rollBar = document.getElementById('roll-bar');
const rollDeg = document.getElementById('roll-deg');
// The implement's own roll (fork only): a GPS on the implement whose board has a roll sensor (Network IO › Implement
// GPS, its roll after Invert and Zero). Then a cyan bar under the tractor's green one, and the implement's degrees under
// the gauge (the big number stays the tractor's; T, 10 Dec 2026: no second tractor line), the gauge made taller for it (and the corner laid out again). No sensor: the roll the steering borrows
// from the tractor's track, the same way (implementRollNow). Neither (the board not heard, the option off): the tractor's only.
const rollBarImpl = document.getElementById('roll-bar-impl');
const rollLegend = document.getElementById('roll-legend');
const rollLegendI = document.getElementById('roll-legend-i');
const rollGauge = document.getElementById('rollgauge');
let rollImplShown = null;
const rollDot = document.getElementById('roll-dot');
function setRollBar(bar, h) {
  if (!bar) return;
  bar.setAttribute('height', String(h)); bar.setAttribute('y', String(40 - h / 2)); bar.setAttribute('rx', String(h / 2));
}
// With no roll sensor on the implement, the roll the steering for the implement borrows from the tractor's track, shown
// exactly as its own would be (T, 11 Dec 2026: the setup already warns about borrowed roll).
function implementRollNow() {
  const g = statusBar && statusBar.implementGps;
  if (g && g.heard && Number.isFinite(g.rollUsed)) return g.rollUsed;
  const st = statusBar && statusBar.implementSteer;
  if (st && st.on && st.rollBorrowed && Number.isFinite(st.borrowedRoll)) return st.borrowedRoll;
  return null;
}
function renderRoll() {
  const r = (tick && typeof tick.roll === 'number') ? tick.roll : 0;
  if (rollBar) rollBar.setAttribute('transform', 'rotate(' + r.toFixed(2) + ' 100 40)');
  if (rollDeg) rollDeg.textContent = r.toFixed(1);
  if (!rollBarImpl || !rollLegend || !rollGauge) return;
  const ri = implementRollNow(), shown = ri !== null;
  if (shown !== rollImplShown) {
    rollImplShown = shown;
    rollBarImpl.setAttribute('visibility', shown ? 'visible' : 'hidden');
    rollLegend.setAttribute('visibility', shown ? 'visible' : 'hidden');
    rollGauge.setAttribute('height', shown ? '104' : '80');
    rollGauge.setAttribute('viewBox', shown ? '0 0 200 104' : '0 0 200 80');
    // Both bars fine while the two are compared (T, 10 Dec 2026: a small difference between them is easier to see),
    // the centre dot smaller with them; the gauge as before with the tractor's alone.
    // The implement's drawn over the tractor's and half as thick: the same rolls, the cyan line runs inside the green
    // one and both show (drawn the same thickness, the green hid the cyan whenever the two agreed; T, 12 Dec 2026).
    setRollBar(rollBar, shown ? 3 : 4);
    setRollBar(rollBarImpl, shown ? 1.2 : 3);
    if (rollDot) rollDot.setAttribute('r', shown ? '1.5' : '3');
    placeCorner();
  }
  if (!shown) return;
  rollBarImpl.setAttribute('transform', 'rotate(' + ri.toFixed(2) + ' 100 40)');
  rollLegendI.textContent = tr('Implement {deg}°', { deg: ri.toFixed(1) });
}
const cpMode = document.getElementById('cp-mode');
function camModeLabel() { return cameraMode === 1 ? 'H' : cameraMode === 0 ? 'N' : cameraMode === 3 ? 'M' : 'C'; }
// Fork Extras › cameraPad (fork only): the pad folded to zoom − and + with the view button between them, which opens
// the tilt (▲ ▼) and the camera mode for CAMPAD_OPEN_MS after the last press on the pad. Open while the camera is moved
// by hand (cameraMode 2), so its mode button brings the map back to the tractor. The column lays out again when it
// opens or folds: the roll gauge sits lower while the pad is folded (placeCorner keeps them clear of the rest).
const CAMPAD_OPEN_MS = 10000;
let campadOpenUntil = 0, campadOpen = null;
function renderCampad() {
  if (!cpMode) return;
  cpMode.textContent = camModeLabel();          // H / N / M / C
  cpMode.classList.toggle('free', cameraMode === 2);
  const open = !extraOn(FX.CAMERA_PAD) || cameraMode === 2 || performance.now() < campadOpenUntil;
  if (open !== campadOpen) {
    campadOpen = open;
    document.getElementById('campad').classList.toggle('open', open);
    placeCorner();
  }
}
// Camera pad drives the client-owned camera (pitch / zoom / follow) — no host commands.
(function wireCampad() {
  const pad = document.getElementById('campad');
  if (!pad) return;
  pad.addEventListener('pointerdown', e => {
    e.stopPropagation(); // don't pan the map
    // Folded (fork): the view button opens the pad, and every press while it is open keeps it open a while longer.
    if (campadOpen || e.target.closest('#cp-view')) campadOpenUntil = performance.now() + CAMPAD_OPEN_MS;
    renderCampad();
  });
  // Bind on POINTERDOWN, not click: a touch web view doesn't reliably fire
  // `click`, so these camera buttons — notably the mode/heading cycle — did nothing when tapped
  // on the launcher build (issue #56). pointerdown is the same event the rest of the touch UI
  // uses; the pad's stopPropagation above already keeps it from panning the map.
  document.getElementById('cp-tiltup').addEventListener('pointerdown', () => { pitch = Math.max(0, pitch - PITCH_STEP); });
  document.getElementById('cp-tiltdown').addEventListener('pointerdown', () => {
    pitch = Math.min(MAX_PITCH, pitch + PITCH_STEP);
  });
  document.getElementById('cp-zoomin').addEventListener('pointerdown', () => { pxPerM = Math.min(200, pxPerM * 1.2); });
  document.getElementById('cp-zoomout').addEventListener('pointerdown', () => { pxPerM = Math.max(0.2, pxPerM * 0.83); });
  // Center: cycle the four modes H → N → M → C → H; recenter on follow modes.
  document.getElementById('cp-mode').addEventListener('pointerdown', () => {
    cameraMode = cameraMode === 1 ? 0 : cameraMode === 0 ? 3 : cameraMode === 3 ? 2 : 1;
    if (cameraMode !== 2) { const rp = renderPose(); if (rp) { camE = rp.e; camN = rp.n; } }
  });
})();
// ── Diagnostic charts (Tools panel) ─────────────────────────────────────────
// Charts: the host streams the scalar series sources on each Tick (see TickDto chart
// fields); we keep a rolling display buffer per series and redraw the open chart cards
// each frame to a 2D canvas.
const CHART_WINDOW = 20; // seconds (IChartDataService.TimeWindowSeconds default)
const CHARTS = {
  steer: {
    title: tr('Steer'), yLabel: 'deg', minY: -40, maxY: 40, step: 10, auto: false,
    series: [
      // AgOpenGPS FormGraphSteer: set vs actual angle. PWM (0–255) doesn't belong on a
      // ±40° scale (#111).
      { name: tr('Set Angle'), color: '#E05020', pts: [] },
      { name: tr('Actual Angle'), color: '#2080E0', pts: [] },
    ],
  },
  heading: {
    title: tr('Heading'), yLabel: 'deg', minY: 0, maxY: 360, step: 45, auto: true,
    series: [
      // AgOpenGPS FormGraphHeading: GPS fix-to-fix vs IMU-corrected heading (#111).
      { name: tr('GPS Heading'), color: '#0088AA', pts: [] },
      { name: tr('IMU Heading'), color: '#D07020', pts: [] },
    ],
  },
  xte: {
    title: tr('XTE'), yLabel: 'm', minY: -2, maxY: 2, step: 0.5, auto: true,
    series: [{ name: tr('XTE'), color: '#C020C0', pts: [] }],
  },
};
const chartOpen = { steer: false, heading: false, xte: false };

// Buffer the latest Tick into every series (always, even while a card is closed,
// so opening mid-session shows recent history — matches ChartDataService.Start()).
function pushChartData(t) {
  const now = performance.now() / 1000;
  const vals = {
    steer: [t.chartSetSteer, t.chartActualSteer],
    heading: [t.chartGpsHeading, t.chartImuHeading],
    xte: [toDisplayUnit(t.crossTrackError, 'm')],   // plot in the active length unit
  };
  const trim = now - CHART_WINDOW - 2;
  for (const key in CHARTS) {
    const arr = vals[key];
    const series = CHARTS[key].series;
    for (let i = 0; i < series.length; i++) {
      const pts = series[i].pts;
      if (Number.isFinite(arr[i])) pts.push({ t: now, v: arr[i] }); // no IMU → no IMU line
      let cut = 0; while (cut < pts.length && pts[cut].t < trim) cut++;
      if (cut) pts.splice(0, cut);
    }
  }
}

function setChartOpen(key, open) {
  chartOpen[key] = open;
  document.getElementById('chart-' + key).style.display = open ? 'block' : 'none';
  const btn = document.querySelector('.tl-chartbtn[data-chart="' + key + '"]');
  if (btn) btn.classList.toggle('active', open);
}
function toggleChart(key) { setChartOpen(key, !chartOpen[key]); }
// Reflect open/closed state on the Tools fly-out chart buttons when it opens.
function renderToolsPanel() {
  for (const key in chartOpen) {
    const btn = document.querySelector('.tl-chartbtn[data-chart="' + key + '"]');
    if (btn) btn.classList.toggle('active', chartOpen[key]);
  }
}

function chartNiceStep(range, targetLines) {
  const raw = range / targetLines;
  const mag = Math.pow(10, Math.floor(Math.log10(raw)));
  const norm = raw / mag;
  const nice = norm <= 1.5 ? 1 : norm <= 3.5 ? 2 : norm <= 7.5 ? 5 : 10;
  return nice * mag;
}

function drawChart(cv, c) {
  const ctx = cv.getContext('2d');
  const dpr = window.devicePixelRatio || 1;
  const W = 400, H = 150;
  if (cv.width !== Math.round(W * dpr)) { cv.width = Math.round(W * dpr); cv.height = Math.round(H * dpr); }
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, W, H);
  ctx.font = '10px system-ui,sans-serif';
  ctx.textBaseline = 'alphabetic';

  // Background + frame.
  ctx.fillStyle = '#10141d';
  ctx.fillRect(0, 0, W, H);

  const L = 50, R = 10, T = 8, B = 20;
  const cl = L, cr = W - R, ctop = T, cbot = H - B;
  const cw = cr - cl, ch = cbot - ctop;
  if (cw <= 0 || ch <= 0) return;

  // Y range (auto-scale: 10% pad + nice step).
  let minY = c.minY, maxY = c.maxY, step = c.step;
  if (c.auto) {
    let dmin = Infinity, dmax = -Infinity;
    for (const s of c.series) for (const p of s.pts) { if (p.v < dmin) dmin = p.v; if (p.v > dmax) dmax = p.v; }
    if (dmin !== Infinity) {
      let range = dmax - dmin; if (range < 1) range = 1;
      const pad = range * 0.1;
      minY = dmin - pad; maxY = dmax + pad;
      step = chartNiceStep(maxY - minY, 5);
    }
  }
  let yRange = maxY - minY; if (yRange <= 0) yRange = 1;

  const now = performance.now() / 1000;
  const timeStart = now - CHART_WINDOW;

  // Horizontal grid + Y labels.
  ctx.strokeStyle = 'rgba(140,155,180,0.25)'; ctx.lineWidth = 0.5;
  ctx.fillStyle = '#aeb8c8'; ctx.textAlign = 'right';
  const fmt = step >= 1 ? 0 : step >= 0.1 ? 1 : 2;
  const firstY = Math.ceil(minY / step) * step;
  for (let val = firstY; val <= maxY + 1e-9; val += step) {
    const y = cbot - ((val - minY) / yRange * ch);
    ctx.beginPath(); ctx.moveTo(cl, y); ctx.lineTo(cr, y); ctx.stroke();
    ctx.fillText(val.toFixed(fmt), cl - 4, y + 3);
  }

  // Zero line.
  if (minY < 0 && maxY > 0) {
    const zy = cbot - ((-minY) / yRange * ch);
    ctx.strokeStyle = 'rgba(206,214,230,0.5)'; ctx.lineWidth = 1;
    ctx.beginPath(); ctx.moveTo(cl, zy); ctx.lineTo(cr, zy); ctx.stroke();
  }

  // Series polylines (clipped to chart area).
  ctx.save();
  ctx.beginPath(); ctx.rect(cl, ctop, cw, ch); ctx.clip();
  ctx.lineWidth = 1.5;
  for (const s of c.series) {
    if (s.pts.length < 2) continue;
    ctx.strokeStyle = s.color;
    ctx.beginPath();
    let started = false;
    for (const p of s.pts) {
      if (p.t < timeStart) continue;
      const x = cl + ((p.t - timeStart) / CHART_WINDOW * cw);
      const y = cbot - ((p.v - minY) / yRange * ch);
      if (!started) { ctx.moveTo(x, y); started = true; } else ctx.lineTo(x, y);
    }
    if (started) ctx.stroke();
  }
  ctx.restore();

  // Border.
  ctx.strokeStyle = 'rgba(140,155,180,0.4)'; ctx.lineWidth = 1;
  ctx.strokeRect(cl, ctop, cw, ch);

  // Title (top-left of chart area).
  ctx.fillStyle = '#aeb8c8'; ctx.textAlign = 'left';
  ctx.font = '11px system-ui,sans-serif';
  ctx.fillText(I18n.text(c.title), cl + 4, ctop + 11);

  // Legend (top-right, right-to-left).
  ctx.font = '9px system-ui,sans-serif';
  let lx = cr - 8;
  for (let i = c.series.length - 1; i >= 0; i--) {
    const s = c.series[i];
    const name = I18n.text(s.name); // drawn on the canvas, so translated here
    const tw = ctx.measureText(name).width;
    lx -= tw;
    ctx.fillStyle = s.color;
    ctx.textAlign = 'left';
    ctx.fillText(name, lx, ctop + 9);
    ctx.strokeStyle = s.color; ctx.lineWidth = 2;
    ctx.beginPath(); ctx.moveTo(lx - 14, ctop + 6); ctx.lineTo(lx - 4, ctop + 6); ctx.stroke();
    lx -= 22;
  }

  // Time labels (relative seconds, −window … 0).
  ctx.fillStyle = '#aeb8c8'; ctx.textAlign = 'center'; ctx.font = '9px system-ui,sans-serif';
  const labelCount = 5;
  for (let i = 0; i <= labelCount; i++) {
    const frac = i / labelCount;
    const x = cl + frac * cw;
    const rel = Math.round(-CHART_WINDOW + frac * CHART_WINDOW);
    ctx.fillText(rel + 's', x, cbot + 13);
    ctx.strokeStyle = 'rgba(140,155,180,0.25)'; ctx.lineWidth = 0.5;
    ctx.beginPath(); ctx.moveTo(x, ctop); ctx.lineTo(x, cbot); ctx.stroke();
  }
}

function renderCharts() {
  for (const key in chartOpen) {
    if (!chartOpen[key]) continue;
    const cv = document.getElementById('chart-' + key).querySelector('.chart-cv');
    drawChart(cv, CHARTS[key]);
  }
}

// Roll Correction panel: live gauge + offset/invert readouts (only when open).
// As the wizard's roll-cal step; the bar rotates by the live (post-calibration)
// roll the same way the map roll gauge does.
function renderRollCorr() {
  const panel = document.getElementById('rollcorr');
  if (!panel.classList.contains('open')) return;
  const rv = (tick && typeof tick.roll === 'number') ? tick.roll : 0;
  const bar = document.getElementById('rc-roll-bar');
  if (bar) bar.setAttribute('transform', 'rotate(' + rv.toFixed(2) + ' 100 40)');
  const deg = document.getElementById('rc-roll-deg');
  if (deg) deg.textContent = rv.toFixed(1);
  const roll = (config && config.roll) || {};
  const off = document.getElementById('rc-offset');
  if (off) off.textContent = (typeof roll.rollZero === 'number' ? roll.rollZero : 0).toFixed(2) + '°';
  const inv = document.getElementById('rc-invert');
  if (inv) { const on = !!roll.isRollInvert; inv.classList.toggle('on', on); inv.textContent = on ? tr('On') : tr('Off'); }
}

// ---- The tractor's roll zero by turning round: its own card (fork only; a tester asked for the steer wizard's button in
// Tools › Roll Correction too, and in Vehicle › Roll, 12 Dec 2026). Both open #tractorturn, with no scrim so the map shows
// while the tractor is turned round: the checks, the turn and the rear axle's spot as the wizard's Roll step draws them,
// from the Status frame's tail (tractorTurn), one button for both ways and Cancel. The host runs it
// (TractorRollTurnZeroService) and looks at the tractor's fixes only while the card is open on the screen in control,
// which says so about every second (roll.turnRound|watch); closed, it says so at once (close), and a run started here
// stops then, as leaving the wizard's step stops one started there. A zero kept here is saved at once, as Zero Roll's. ----
const TT_WATCH_MS = 1000;   // how often the open card tells the host (it takes it as closed 5 s after the last)
const TT_NO_SERVICE = 255;   // the Status frame's place from a host without the service (TractorRollTurnDto.NoService)
const ttPanel = document.getElementById('tractorturn');
let ttParent = 'rollcorr', ttWasOpen = false, ttWatchSent = -Infinity;
function openTractorTurn(parent) {
  ttParent = parent;
  ttWatchSent = -Infinity;   // told at the first frame
  lnOpen('tractorturn', parent === 'vehiclecfg' ? 'ln-vehicle' : 'ln-tools', renderTractorTurn);
}
document.getElementById('rc-turn').addEventListener('pointerdown', e => { e.stopPropagation(); openTractorTurn('rollcorr'); });
document.getElementById('vc-rollturn').addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation(); openTractorTurn('vehiclecfg');
});
document.getElementById('tt-back').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (ttParent === 'vehiclecfg') lnOpen('vehiclecfg', 'ln-vehicle', () => populateVehicleCfg(true));
  else lnOpen('rollcorr', 'ln-tools', renderRollCorr);
});
document.getElementById('tt-x').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
document.getElementById('tt-go').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const t = statusBar && statusBar.tractorTurn;
  if (!iHoldControl || !t || t.place === TT_NO_SERVICE) return;
  if (t.step === 0) transport.send('roll.turnRound|start');
  else if (t.step === 2) transport.send('roll.turnRound|second');
});
document.getElementById('tt-cancel').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (iHoldControl) transport.send('roll.turnRound|cancel');
});
// Every frame (frame.js): tells the host the card is open or has closed, then draws it while it is open.
function renderTractorTurn() {
  const open = ttPanel.classList.contains('open');
  if (!open) {
    if (ttWasOpen && iHoldControl) transport.send('roll.turnRound|close');
    ttWasOpen = false;
    return;
  }
  ttWasOpen = true;
  const now = performance.now();
  if (iHoldControl && now - ttWatchSent >= TT_WATCH_MS) { ttWatchSent = now; transport.send('roll.turnRound|watch'); }
  // a host without the service (a rig's own backend) sends the place TT_NO_SERVICE: no Start that does nothing (Sourcery
  // on fork #674)
  const sent = statusBar && statusBar.tractorTurn, none = !!sent && sent.place === TT_NO_SERVICE;
  const t = none ? null : sent, step = t ? t.step || 0 : 0;
  const texts = t ? tractorTurnTexts(t) : null;
  const set = (id, text) => { document.getElementById(id).textContent = text; };
  set('tt-step', !statusBar ? '' : none ? tr('This AgOpenWeb has no roll zero by turning round.')
    : !t ? tr('This AgOpenWeb does not send the roll zero by turning round: update it.')
    : t.place === 1 ? tr('Under way in the steer wizard: {s}', { s: texts.step }) : texts.step);
  drawRollTurnBox('tt-', t && tractorTurnBox(t));
  const go = document.getElementById('tt-go');
  go.textContent = texts ? texts.button : tr('Zero by turning round');
  go.classList.toggle('disabled', !iHoldControl || !t || step === 1 || step === 3);
  const cancel = document.getElementById('tt-cancel');
  cancel.hidden = !step;
  cancel.classList.toggle('disabled', !iHoldControl);
  // closing the card stops a run started on it only: one started in the steer wizard goes on there (Sourcery on fork #674)
  set('tt-hint', !texts ? '' : texts.hint + (!step ? ''
    : t.place === 1 ? ' ' + tr('Closing this card does not stop it: it goes on in the steer wizard.')
    : ' ' + tr('Keep this card open until both ways are measured: closing it stops.')));
  const roll = (config && config.roll) || {};
  // where a zero found now is saved, never said as done: a run in the wizard is saved as it ends, and the card's toast
  // says whether a zero found here was (a newer build's vehicle profile is left as it is; Sourcery on fork #674)
  set('tt-zero', tr('Roll zero in use: {z}°', { z: (typeof roll.rollZero === 'number' ? roll.rollZero : 0).toFixed(2) })
    + ' ' + (t && t.place === 1 ? tr('A zero found in the steer wizard is saved when the wizard ends.')
      : tr('A zero found here is saved with the vehicle profile at once: a message says if it could not be.')));
}

// Offset Fix: reflect the live drift offset into the manual inputs (unless the user is
// editing that field). Drift rides the Status frame.
function renderOffsetFix() {
  if (!document.getElementById('offsetfix').classList.contains('open')) return;
  if (!statusBar) return;
  const ns = document.getElementById('of-ns-in'), ew = document.getElementById('of-ew-in');
  if (document.activeElement !== ns) writeUnitInput(ns, statusBar.driftNorthing || 0);
  if (document.activeElement !== ew) writeUnitInput(ew, statusBar.driftEasting || 0);
  const tg = document.getElementById('of-mv-tracks');
  tg.classList.toggle('on', ofMoveTracks); tg.textContent = ofMoveTracks ? tr('On') : tr('Off');
  document.getElementById('of-mv').disabled = !(scene && scene.hasField)
    || Math.hypot(statusBar.driftEasting || 0, statusBar.driftNorthing || 0) < 0.005;
}

// Import Tracks: list the other fields that have saved tracks; tap one to copy its
// tracks into the open field (host ImportTracksFromFieldCommand transforms origins).
function renderImportTracks() {
  const list = document.getElementById('it-list'); list.innerHTML = '';
  const fields = fieldTools ? fieldTools.importFields : [];
  if (!fields || !fields.length) {
    list.innerHTML = '<div class="fj-empty">No other fields with tracks found.</div>';
    return;
  }
  for (const name of fields) {
    const row = document.createElement('div');
    row.className = 'fj-jrow';
    row.innerHTML = '<div class="fj-jtop"><span class="fj-jname"></span></div>';
    row.querySelector('.fj-jname').textContent = name;
    row.addEventListener('pointerdown', ev => {
      ev.stopPropagation();
      transport.send('field.importTracks|' + name);
      lnCloseAll();
    });
    list.appendChild(row);
  }
}

// Recorded Path: GPS-driven record + playback. All state
// comes from the host-driven RecordedPath frame; the name field is local input.
function renderRecPath() {
  const r = recPath || { recFiles: [], isRecording: false, isPlaying: false, hasUnsaved: false, recordedPathInfo: '', resumeModeLabel: 'Start' };
  document.getElementById('rp-tab-rec').classList.toggle('active', recPathTab === 0);
  document.getElementById('rp-tab-play').classList.toggle('active', recPathTab === 1);
  document.getElementById('rp-record').classList.toggle('active', recPathTab === 0);
  document.getElementById('rp-play').classList.toggle('active', recPathTab === 1);
  // Record tab.
  document.getElementById('rp-start').style.display = r.isRecording ? 'none' : '';
  document.getElementById('rp-stop').style.display = r.isRecording ? '' : 'none';
  document.getElementById('rp-recind').style.display = r.isRecording ? 'block' : 'none';
  document.getElementById('rp-saverow').style.display = r.hasUnsaved ? 'flex' : 'none';
  // Auto-fill the Save-as name from the host's generated default, but
  // don't clobber the user mid-edit.
  const nameIn = document.getElementById('rp-name');
  if (document.activeElement !== nameIn && r.recordedPathName) nameIn.value = r.recordedPathName;
  // Playback tab.
  document.getElementById('rp-playimg').src = r.isPlaying ? '/icons/RecPathStop.png' : '/icons/RecPathPlay.png';
  document.getElementById('rp-playlbl').textContent = r.isPlaying ? tr('Stop') : tr('Play');
  document.getElementById('rp-playbtn').classList.toggle('disabled', !iHoldControl);
  document.getElementById('rp-resumelbl').textContent = r.resumeModeLabel || tr('Start');
  const list = document.getElementById('rp-list'); list.innerHTML = '';
  if (!r.recFiles || !r.recFiles.length) {
    list.innerHTML = '<div class="fj-empty">No saved paths.</div>';
  } else {
    for (const name of r.recFiles) {
      const row = document.createElement('div');
      row.className = 'fj-jrow rp-frow' + (name === recSelFile ? ' sel' : '');
      row.innerHTML = '<span class="fj-jname"></span><button class="rp-del" title="Delete">🗑</button>';
      row.querySelector('.fj-jname').textContent = name;
      row.querySelector('.fj-jname').addEventListener('pointerdown', ev => {
        ev.stopPropagation(); recSelFile = name; transport.send('recpath.selectFile|' + name); renderRecPath();
      });
      row.querySelector('.rp-del').addEventListener('pointerdown', ev => {
        ev.stopPropagation();
        showConfirm(tr('Delete Recorded Path'), tr('Delete "{name}"? This cannot be undone.', { name }), () => {
          if (recSelFile === name) recSelFile = null;
          transport.send('recpath.delete|' + name);
        });
      });
      list.appendChild(row);
    }
  }
  document.getElementById('rp-info').textContent = r.recordedPathInfo || '';
}

// Boundary recording menu: the field's boundaries (Outer / Inner N). The outer one shows its
// area and the Hard flag (an obstacle's is Hard, Low or Soft); each obstacle (inner boundary) its size and what the tractor does at
// it: a U-turn, go around, or drive through, one lit cell of three. The obstacles are listed by
// size, smallest first, so the few big ones sit together at the end. Tap a row to select it
// (its obstacle is outlined on the map), a cell to give that obstacle the choice, a column
// title to give it to all of them. The box in front of an obstacle ticks it, for deleting
// several at once (a field's trees drawn again).
const OBSTACLE_ACTIONS = ['turn', 'goRound', 'driveThrough']; // ObstacleAction 0, 1, 2
let bmShownSel = -1;
// The ticked obstacles, by list row, and the list they were ticked on. The rows are numbered
// by place, so when the list changes (a row added or deleted, an obstacle resized or made
// round, another field) every tick goes: a tick never moves onto another obstacle. A choice or
// the Hard flag changed keeps them. The host checks the row count again before it deletes.
const bmTicks = new Set();
let bmTickList = '';
function bmListKey(items) {
  return items.map(i => i.index + ':' + i.boundaryType + ':' + i.sizeM + ':' + i.circleD + ':' + i.areaHa).join(';');
}
function bmTickedRows() {
  const key = boundary ? bmListKey(boundary.items) : '';
  if (key !== bmTickList) { bmTicks.clear(); bmTickList = key; }
  if (!extraOn(FX.OBSTACLES)) bmTicks.clear(); // ticks are one of the obstacle tools (Fork Extras)
  return bmTicks;
}
function bmToggleTick(index) {
  const t = bmTickedRows();
  if (t.has(index)) t.delete(index); else t.add(index);
  renderBoundaryMenu();
}
function renderBoundaryMenu() {
  const b = boundary;
  const list = document.getElementById('bm-list'); list.innerHTML = '';
  const items = b ? b.items.slice() : [];
  const ticks = bmTickedRows();
  renderTickBar(items);
  if (!items.length) { list.innerHTML = '<div class="fj-empty">No boundaries yet — drive around the field to record one.</div>'; return; }
  items.sort((x, y) => (x.isInner - y.isInner) || (x.isInner ? x.sizeM - y.sizeM : 0) || x.index - y.index);
  let selRow = null;
  for (const it of items) {
    const row = document.createElement('div');
    const sel = b && it.index === b.selectedIndex;
    row.className = 'bm-row' + (sel ? ' sel' : '');
    if (sel) selRow = row;
    let tick;
    if (it.isInner) {
      tick = document.createElement('button');
      tick.className = 'bm-tick' + (ticks.has(it.index) ? ' on' : '');
      tick.title = tr('Tick to delete with the others ticked');
      tick.innerHTML = '<span class="bm-box"></span>';
      tick.addEventListener('pointerdown', ev => { ev.stopPropagation(); bmToggleTick(it.index); });
    } else {
      tick = document.createElement('span'); // the outer boundary is never deleted with the obstacles
      tick.className = 'bm-tick';
    }
    const name = document.createElement('span'); name.className = 'bm-name'; name.textContent = it.boundaryType;
    const size = document.createElement('span'); size.className = 'bm-area';
    size.textContent = it.circleD > 0 ? '⌀ ' + fmtUnit(it.circleD, 'm', 1) : it.isInner ? fmtUnit(it.sizeM, 'm', 1) : fmtUnit(it.areaHa, 'ha');
    row.append(tick, name, size);
    // Fork Extras › Go around, low obstacles and the obstacle tools, off: an obstacle chosen as Go around has a U-turn
    // before it and a low one is hard, as official, and is shown so (its choice kept for when it is on again).
    const fx = extraOn(FX.OBSTACLES);
    const at = !fx && it.atObstacle === 1 ? 0 : it.atObstacle, low = fx && it.low;
    if (it.isInner) {
      OBSTACLE_ACTIONS.forEach((act, k) => {
        const c = document.createElement('button');
        c.className = 'bm-choice bm-' + act + (at === k ? ' on' : '');
        const dot = document.createElement('span'); dot.className = 'bm-dot k' + (k + 1);
        c.appendChild(dot);
        c.title = choiceLabel(k);
        c.addEventListener('pointerdown', ev => {
          ev.stopPropagation();
          if (at !== k) transport.send('boundary.atObstacle|' + it.index + ':' + act);
          else transport.send('boundary.select|' + it.index);
        });
        row.appendChild(c);
      });
    } else {
      const none = document.createElement('span'); none.className = 'bm-none'; none.textContent = '--';
      row.appendChild(none);
    }
    // The outer boundary is hard or soft; an obstacle hard, low (a ditch: hard for the tractor, an implement
    // whose tool profile passes over low obstacles may go over it) or soft, a tap giving the next (fork only).
    const hard = document.createElement('span');
    hard.className = 'bm-flag ' + (low ? 'low' : it.hard ? 'on' : 'off');
    hard.textContent = low ? tr('Low') : it.hard ? tr('Hard') : tr('Soft');
    if (it.isInner) hard.title = fx ? tr('Hard, Low (a ditch) or Soft: tap for the next') : tr('Hard or Soft: tap for the other');
    hard.addEventListener('pointerdown', ev => {
      ev.stopPropagation();
      if (!it.isInner) { transport.send('boundary.select|' + it.index); transport.send('boundary.hard'); return; }
      const next = low ? 'soft' : it.hard ? (fx ? 'low' : 'soft') : 'hard';
      transport.send('boundary.level|' + it.index + ':' + next);
    });
    row.appendChild(hard);
    row.addEventListener('pointerdown', ev => { ev.stopPropagation(); transport.send('boundary.select|' + it.index); });
    list.appendChild(row);
  }
  // A row picked on the map comes into view; a re-render for another reason leaves the scroll.
  const selIndex = b ? b.selectedIndex : -1;
  if (selRow && selIndex !== bmShownSel) selRow.scrollIntoView({ block: 'nearest' });
  bmShownSel = selIndex;
  renderCircleBar();
}
// The title's box (all ticked, some, none) and the bar under the list: how many are ticked,
// Untick all and Delete ticked, shown instead of the hint while any is ticked.
function renderTickBar(items) {
  const n = bmTicks.size, inner = items.filter(i => i.isInner).length;
  const all = document.getElementById('bm-tickall');
  all.classList.toggle('on', n > 0 && n === inner);
  all.classList.toggle('some', n > 0 && n < inner);
  document.getElementById('bm-tickbar').style.display = n ? 'flex' : 'none';
  document.getElementById('bm-hint').style.display = n ? 'none' : '';
  document.getElementById('bm-tickcount').textContent = n === 1 ? tr('1 obstacle ticked') : tr('{n} obstacles ticked', { n });
}
// The ticked obstacles, deleted together after one confirmation; the outer boundary stays.
function deleteTickedObstacles() {
  const ticks = bmTickedRows();
  if (!ticks.size || !boundary) return;
  const rows = [...ticks].sort((x, y) => x - y), count = boundary.items.length;
  const msg = rows.length === 1
    ? tr('Delete the ticked obstacle? The outer boundary stays. This cannot be undone.')
    : tr('Delete the {n} ticked obstacles? The outer boundary stays. This cannot be undone.', { n: rows.length });
  showConfirm(tr('Delete obstacles'), msg, () => {
    transport.send('boundary.deleteObstacles|' + count + ':' + rows.join(','));
    bmTicks.clear();
    renderBoundaryMenu();
  });
}
document.getElementById('bm-tickall').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const ticks = bmTickedRows();
  const inner = boundary ? boundary.items.filter(i => i.isInner) : [];
  if (!inner.length) { showToast(tr('The field has no obstacles')); return; }
  if (ticks.size === inner.length) ticks.clear();
  else for (const i of inner) ticks.add(i.index);
  renderBoundaryMenu();
});
document.getElementById('bm-untick').addEventListener('pointerdown', e => { e.stopPropagation(); bmTicks.clear(); renderBoundaryMenu(); });
document.getElementById('bm-delticked').addEventListener('pointerdown', e => { e.stopPropagation(); deleteTickedObstacles(); });
// The rings ticked in the open boundary menu (the list and the rings share their index), outlined
// red on the map. Every frame: the ticks were checked against the list when it last drew.
function boundaryMenuTickedRings() {
  return bmTicks.size && extraOn(FX.OBSTACLES) && document.getElementById('boundarymenu').classList.contains('open') ? bmTicks : null;
}
function choiceLabel(k) { return k === 1 ? tr('Go around') : k === 2 ? tr('Drive through') : tr('U-turn'); }
for (const h of document.querySelectorAll('#boundarymenu .bm-colhdr')) h.addEventListener('pointerdown', e => {
  e.stopPropagation();
  const k = OBSTACLE_ACTIONS.indexOf(h.dataset.all);
  const n = boundary ? boundary.items.filter(i => i.isInner).length : 0;
  if (!n) { showToast(tr('The field has no obstacles')); return; }
  showConfirm(tr('Every obstacle'), tr('Give all {n} obstacles "{choice}"?', { n, choice: choiceLabel(k) }),
    () => transport.send('boundary.atObstacleAll|' + h.dataset.all));
});
// Round obstacles (trees), under the list. The box holds the selected circle's diameter, else
// the diameter for new circles (kept per browser); a new circle takes what the box shows, so
// the next tree gets the size of the one just placed. "+ Circles" stays armed: every tap on the
// map puts a circle centred there, until it is tapped again or the menu closes. "Round" makes
// the selected drawn obstacle the smallest circle that holds it, "Round all" every one up to a
// tree's size, "Size all" every circle up to a tree's size the diameter in the box. A tap on an
// obstacle already there selects it instead of adding a circle on it.
const CIRCLE_D_KEY = 'aow.newCircleDiameter';
const ROUND_ALL_MAX_D = 10; // metres across: the host's ObstacleCircle.MaxRoundAllDiameter
let bmNewD = 6;
try { const v = parseFloat(localStorage.getItem(CIRCLE_D_KEY)); if (v >= 0.5 && v <= 100) bmNewD = v; } catch (_) {}
const bmCircD = document.getElementById('bm-circ-d');
function bmSelItem() {
  return boundary && boundary.selectedIndex >= 0 ? boundary.items.find(i => i.index === boundary.selectedIndex) || null : null;
}
// The circle a Move or a diameter being typed is for, as it was when it began: its row and how many rows the
// list had. It is still that circle while the list has as many rows, that row is still a circle and, unless
// `anySelected`, still the one selected: an obstacle deleted shifts the rows after it, and the row's number
// then names another obstacle (Sourcery on fork #60). Null for no circle (the diameter for new circles).
function bmCircleOf(it, b) {
  return it && b && it.isInner && it.circleD > 0 ? { index: it.index, rows: b.items.length } : null;
}
function bmStillTheCircle(c, b, anySelected) {
  if (!c || !b || b.items.length !== c.rows || (!anySelected && b.selectedIndex !== c.index)) return null;
  const it = b.items.find(i => i.index === c.index);
  return it && it.isInner && it.circleD > 0 ? it : null;
}
// What the diameter box is being typed for, taken as it gets the focus: a circle, or null for new circles.
let bmCircEditing = null;
function renderCircleBar() {
  const it = bmSelItem(), inner = !!(it && it.isInner), circle = inner && it.circleD > 0;
  // Another row selected while the box is being typed in (a tap on the map leaves the box the focus): what was
  // typed goes where it was typed for, and the box then shows the row selected now.
  if (document.activeElement === bmCircD
      && (bmCircEditing ? !bmStillTheCircle(bmCircEditing, boundary) : bmCircleOf(it, boundary) !== null)) bmCircD.blur();
  // A Move whose circle is no longer that row, or no longer selected, ends: its tap would move another one.
  if (mapTap && mapTap.bmTool === 'move' && !bmStillTheCircle(mapTap.circle, boundary)) endMapTap();
  document.getElementById('bm-circ-lbl').textContent = circle ? it.boundaryType : tr('New circles');
  if (document.activeElement !== bmCircD) writeUnitInput(bmCircD, circle ? it.circleD : bmNewD);
  document.getElementById('bm-circ-add').classList.toggle('on', !!(mapTap && mapTap.bmTool === 'add'));
  document.getElementById('bm-circ-move').classList.toggle('on', !!(mapTap && mapTap.bmTool === 'move'));
  document.getElementById('bm-circ-move').disabled = !circle;
  document.getElementById('bm-circ-round').disabled = !inner || circle;
}
function circleDiameterOk(d) { return d >= 0.5 && d <= 100; }
bmCircD.addEventListener('focus', () => { bmCircEditing = bmCircleOf(bmSelItem(), boundary); });
bmCircD.addEventListener('change', () => {
  const d = readUnitInput(bmCircD), editing = bmCircEditing;
  if (!circleDiameterOk(d)) {
    showToast(tr('A circle is {min} to {max} across', { min: fmtUnit(0.5, 'm', 1), max: fmtUnit(100, 'm', 0) }));
    renderCircleBar(); return;
  }
  bmNewD = d;
  try { localStorage.setItem(CIRCLE_D_KEY, String(d)); } catch (_) {}
  // The circle the box held when the typing began, not the one selected now (Sourcery on fork #60): the change
  // comes as the box loses the focus, another row selected by then. A row that is no longer that circle gets nothing.
  const it = bmStillTheCircle(editing, boundary, true);
  if (it && Math.abs(it.circleD - d) > 0.001) transport.send('boundary.circle.diameter|' + it.index + ':' + d);
});
bmCircD.addEventListener('blur', () => { bmCircEditing = null; });
function endCircleTaps() { endMapTap(); renderCircleBar(); }
document.getElementById('bm-circ-add').addEventListener('pointerdown', ev => {
  ev.stopPropagation();
  if (mapTap && mapTap.bmTool === 'add') { endCircleTaps(); return; }
  if (mapTap) endMapTap();
  startMapTap({
    bmTool: 'add', hint: tr('Tap the centre of each tree. Tap "+ Circles" again to stop.'), onCancel: endCircleTaps,
    onTap: (te, tn) => {
      const there = obstacleRingAt(te, tn);
      if (there >= 0) { transport.send('boundary.select|' + there); return; }
      const d = readUnitInput(bmCircD);
      transport.send('boundary.circle.add|' + te.toFixed(2) + ',' + tn.toFixed(2) + ',' + (circleDiameterOk(d) ? d : bmNewD));
    },
  });
  renderCircleBar();
});
// A drawn obstacle ("+ Polygon"): like the boundary drawn on the imagery, the corners are
// tapped on the map and shown as they go; a double tap on the last corner (or Finish on the
// draw toolbar) closes the polygon and sends it, the host adds the obstacle (Hard, U-turn) and
// selects its row. Drawing then goes on with the next obstacle, as AgOpenGPS's field editor,
// until Finish with no corners tapped (or Cancel, Esc), which reopens the boundary menu.
// Client-side point buffer for the preview only; no geometry in JS.
const POLY_DOUBLE_TAP_MS = 500, POLY_DOUBLE_TAP_PX = 32;
let polyDraw = false;    // drawing obstacles on the map
let polyPts = [];        // [{e,n}] corners tapped so far (preview only)
let polySent = 0;        // obstacles closed since "+ Polygon" was tapped
let polyLastTap = null;  // { t, e, n } of the last tap, to see a double tap
function startPolyDraw() {
  polyDraw = true; polyPts = []; polySent = 0; polyLastTap = null;
  lnCloseAll();                           // close the boundary menu
  showAbBar(false, true, true);           // Undo + Finish + Cancel
  startMapTap({ hint: tr('Tap the corners of the obstacle, past the fence where it reaches it — double-tap the last one to close it'), onTap: polyTap });
}
// Two map positions this close on the screen are one place for a double tap.
function polyNear(a, b) {
  const p = w2s(a.e, a.n), q = w2s(b.e, b.n);
  return !!p && !!q && Math.hypot(p[0] - q[0], p[1] - q[1]) <= POLY_DOUBLE_TAP_PX;
}
// t: when the finger lifted (the event's time), not when this runs: on a slow tablet a frame
// being drawn can hold back one of the two taps.
function polyTap(e, n, t) {
  const now = t > 0 ? t : performance.now(), tap = { t: now, e, n };
  const prev = polyLastTap;
  polyLastTap = tap;
  if (prev && now - prev.t <= POLY_DOUBLE_TAP_MS && polyNear(prev, tap) && polyPts.length) {
    // The double tap's first tap placed the last corner; the second closes the polygon. A double
    // tap on a corner already there (the last one, or the first to close the ring) placed a copy
    // of it with its first tap: that copy goes.
    const n0 = polyPts.length;
    if (n0 >= 2 && (polyNear(polyPts[n0 - 1], polyPts[n0 - 2]) || (n0 >= 4 && polyNear(polyPts[n0 - 1], polyPts[0])))) polyPts.pop();
    polyLastTap = null;                   // a third tap starts again
    polyClose();
    return;
  }
  polyPts.push({ e, n });
  setPolyHint();
}
function setPolyHint() {
  hintEl.textContent = polyPts.length === 0
    ? (polySent ? tr('Tap the corners of the next obstacle, or Finish when done') : tr('Tap the corners of the obstacle, past the fence where it reaches it — double-tap the last one to close it'))
    : polyPts.length === 1 ? tr('Obstacle: 1 corner — double-tap or Finish to close it')
    : tr('Obstacle: {n} corners — double-tap or Finish to close it', { n: polyPts.length });
}
function polyUndo() { if (polyPts.length) { polyPts.pop(); polyLastTap = null; setPolyHint(); } }
// Sends the polygon drawn and starts the next one; under three corners it stays open to go on.
function polyClose() {
  if (polyPts.length < 3) { showToast(tr('An obstacle needs at least three corners')); setPolyHint(); return; }
  transport.send('boundary.obstacle.fromMapPoints|' + polyPts.map(p => p.e.toFixed(3) + ',' + p.n.toFixed(3)).join(';'));
  polyPts = []; polySent++;
  setPolyHint();
}
// Finish closes the polygon being drawn; with none being drawn it ends the drawing.
function polyFinish() { if (polyPts.length) polyClose(); else endPolyDraw(); }
function polyCancel() { endPolyDraw(); }
function endPolyDraw() {
  polyDraw = false; polyPts = []; polyLastTap = null;
  drawBar.classList.remove('show'); endMapTap(); hintEl.classList.remove('show');
  lnOpen('boundarymenu', 'ln-fieldtools', renderBoundaryMenu); // back where "+ Polygon" was tapped
}
document.getElementById('bm-poly-add').addEventListener('pointerdown', ev => {
  ev.stopPropagation();
  if (mapTap) endMapTap();
  startPolyDraw();
});
document.getElementById('bm-circ-move').addEventListener('pointerdown', ev => {
  ev.stopPropagation();
  const it = bmSelItem();
  if (!it || !(it.circleD > 0)) return;
  if (mapTap && mapTap.bmTool === 'move') { endCircleTaps(); return; }
  if (mapTap) endMapTap();
  const circle = bmCircleOf(it, boundary);
  startMapTap({
    bmTool: 'move', circle, hint: tr('Tap the new centre of {name}', { name: it.boundaryType }), onCancel: endCircleTaps,
    onTap: (te, tn) => {
      const still = bmStillTheCircle(circle, boundary);
      endCircleTaps();
      if (still) transport.send('boundary.circle.move|' + still.index + ':' + te.toFixed(2) + ',' + tn.toFixed(2));
    },
  });
  renderCircleBar();
});
document.getElementById('bm-circ-round').addEventListener('pointerdown', ev => {
  ev.stopPropagation();
  const it = bmSelItem();
  if (it && it.isInner && !(it.circleD > 0)) transport.send('boundary.circle.round|' + it.index);
});
document.getElementById('bm-circ-all').addEventListener('pointerdown', ev => {
  ev.stopPropagation();
  // There is no undo; a long, thin or big obstacle keeps its shape (the host decides).
  const n = boundary ? boundary.items.filter(i => i.isInner && !(i.circleD > 0)).length : 0;
  if (!n) { showToast(tr('No obstacle to make round')); return; }
  showConfirm(tr('Round obstacles'),
    tr('Make the obstacles up to {d} across round? Each becomes the smallest circle that holds it; long, thin ones and bigger ones keep their shape. This cannot be undone.', { d: fmtUnit(ROUND_ALL_MAX_D, 'm', 0) }),
    () => transport.send('boundary.circle.roundAll'));
});
document.getElementById('bm-circ-size').addEventListener('pointerdown', ev => {
  ev.stopPropagation();
  // Trees only: a bigger circle (a pond, a clump made round) keeps its size, and the diameter is
  // a tree's too, so the trees can be changed again (the host checks both). No undo.
  const d = readUnitInput(bmCircD);
  if (!circleDiameterOk(d)) {
    showToast(tr('A circle is {min} to {max} across', { min: fmtUnit(0.5, 'm', 1), max: fmtUnit(100, 'm', 0) }));
    renderCircleBar(); return;
  }
  const max = fmtUnit(ROUND_ALL_MAX_D, 'm', 0);
  if (d > ROUND_ALL_MAX_D + 0.001) { showToast(tr('Every circle at once: up to {max} across. Set a bigger one on its own', { max })); return; }
  const n = boundary ? boundary.items.filter(i => i.isInner && i.circleD > 0 && i.circleD <= ROUND_ALL_MAX_D + 0.001).length : 0;
  if (!n) { showToast(tr('No circle up to {max} across', { max })); return; }
  showConfirm(tr('Circle size'),
    tr('Give the {n} circles up to {max} across a diameter of {d}? Bigger circles and drawn obstacles keep their size. This cannot be undone.', { n, max, d: fmtUnit(d, 'm', 1) }),
    () => transport.send('boundary.circle.diameterAll|' + d));
});
// The scene ring of the smallest obstacle holding the point (world metres), or -1.
function obstacleRingAt(e, n) {
  if (!scene || !scene.boundaries) return -1;
  let best = -1, bestArea = Infinity;
  for (let i = 0; i < scene.boundaries.length; i++) {
    if (!scene.boundaryInner[i] || !pointInRing(scene.boundaries[i], e, n)) continue;
    const a = shoelace(scene.boundaries[i]);
    if (a < bestArea) { bestArea = a; best = i; }
  }
  return best;
}
// With the boundary menu open, a tap on an obstacle on the map selects its row: the smallest
// obstacle holding the point, else the one whose edge is within reach of the finger (a tree is
// a few pixels across when zoomed out). The rings and the list share their index. True when
// the tap picked one.
function boundaryMenuTap(px, py) {
  if (!document.getElementById('boundarymenu').classList.contains('open') || !scene || !scene.boundaries) return false;
  const w = s2w(px, py); if (!w) return false;
  const reach = 24 / pxPerM; // metres within the finger's reach
  let best = -1, bestScore = Infinity;
  for (let i = 0; i < scene.boundaries.length; i++) {
    if (!scene.boundaryInner[i]) continue;
    const ring = scene.boundaries[i];
    if (pointInRing(ring, w.e, w.n)) {
      const score = -1e9 + shoelace(ring); // inside wins, the smallest first
      if (score < bestScore) { bestScore = score; best = i; }
      continue;
    }
    const d = ringDistance(ring, w.e, w.n);
    if (d <= reach && d < bestScore) { bestScore = d; best = i; }
  }
  if (best < 0) return false;
  transport.send('boundary.select|' + best);
  return true;
}
function pointInRing(r, e, n) {
  let inside = false;
  for (let i = 0, j = r.length - 1; i < r.length; j = i++)
    if ((r[i].n > n) !== (r[j].n > n) && e < (r[j].e - r[i].e) * (n - r[i].n) / (r[j].n - r[i].n) + r[i].e) inside = !inside;
  return inside;
}
function ringDistance(r, e, n) {
  let best = Infinity;
  for (let i = 0, j = r.length - 1; i < r.length; j = i++) {
    const ax = r[j].e, ay = r[j].n, dx = r[i].e - ax, dy = r[i].n - ay, l2 = dx * dx + dy * dy;
    const t = l2 > 0 ? Math.max(0, Math.min(1, ((e - ax) * dx + (n - ay) * dy) / l2)) : 0;
    best = Math.min(best, Math.hypot(ax + t * dx - e, ay + t * dy - n));
  }
  return best;
}

// Boundary player: live drive-around recording controls + point count / area.
// The title says what Stop and save makes: the field's outer boundary or an obstacle. The host
// says which once its recording has started (recordingObstacle); until then, the button that
// opened the window (bpOpening, field-builder.js).
function renderBoundaryPlayer() {
  const b = boundary; if (!b) return;
  const obstacle = b.isRecording || b.isPaused ? b.recordingObstacle : bpOpening === 'obstacle';
  document.getElementById('bp-title').textContent = obstacle ? tr('Record Obstacle') : tr('Record Field Boundary');
  const off = document.getElementById('bp-offset');
  if (document.activeElement !== off) writeUnitInput(off, b.offsetCm || 0);
  document.getElementById('bp-section').classList.toggle('on', b.sectionControlOn);
  document.getElementById('bp-lrimg').src = b.drawRightSide ? '/icons/BoundaryRight.png' : '/icons/BoundaryLeft.png';
  document.getElementById('bp-lrlbl').textContent = b.drawRightSide ? tr('Right side') : tr('Left side');
  document.getElementById('bp-atimg').src = b.drawAtPivot ? '/icons/BoundaryRecordPivot.png' : '/icons/BoundaryRecordTool.png';
  document.getElementById('bp-atlbl').textContent = b.drawAtPivot ? tr('At the antenna') : tr('At the tool');
  document.getElementById('bp-points').textContent = b.pointCount;
  document.getElementById('bp-area').textContent = fmtUnit(b.areaHa || 0, 'ha');
  document.getElementById('bp-recimg').src = b.isRecording ? '/icons/boundaryPause.png' : '/icons/BoundaryRecord.png';
  document.getElementById('bp-reclbl').textContent = b.isRecording ? tr('Pause') : tr('Record');
}

// Drag chart cards by the header (menu panels are docked, but charts are free overlays
// the operator can move out of the way). The VT cards use wireCardDrag too.
// The card touched last is on top of the other cards (29, the cards' layer; the others one
// below it, still above the map's overlays at 20 and under the panels from 30 up).
function raiseCard(card) {
  // Every card each time: one added since (a VT card) starts at the stylesheet's 29 too.
  for (const c of document.querySelectorAll('.chart-card')) c.style.zIndex = c === card ? '29' : '28';
}
function wireCardDrag(card) {
  const hdr = card.querySelector('.chart-hdr');
  let drag = false, sx = 0, sy = 0, ox = 0, oy = 0;
  card.addEventListener('pointerdown', e => { e.stopPropagation(); raiseCard(card); }); // don't pan the map
  hdr.addEventListener('pointerdown', e => {
    raiseCard(card); // the card's own handler doesn't hear it
    if (e.target.closest('button, select')) return;
    e.stopPropagation();
    if (card.classList.contains('in-pane')) return; // the pane places it
    const r = zoomRect(card);
    // zoomRect and clientX are screen pixels; left/top are in the card's own (zoomed)
    // pixels.
    drag = true; sx = e.clientX; sy = e.clientY; ox = r.left / uiZoom; oy = r.top / uiZoom;
    card.style.left = ox + 'px'; card.style.top = oy + 'px'; card.style.right = 'auto';
    try { hdr.setPointerCapture(e.pointerId); } catch (_) {}
  });
  hdr.addEventListener('pointermove', e => {
    if (!drag) return;
    card.style.left = (ox + (e.clientX - sx) / uiZoom) + 'px';
    card.style.top = (oy + (e.clientY - sy) / uiZoom) + 'px';
  });
  const end = e => { drag = false; try { hdr.releasePointerCapture(e.pointerId); } catch (_) {} };
  hdr.addEventListener('pointerup', end);
  hdr.addEventListener('pointercancel', end);
}
for (const id of ['chart-steer', 'chart-heading', 'chart-xte']) wireCardDrag(document.getElementById(id));

// Clock — browser-local 24h HH:MM:SS.
const clockEl = document.getElementById('clock');
function tickClock() {
  if (!clockEl) return;
  const d = new Date(), p = n => String(n).padStart(2, '0');
  clockEl.textContent = p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds());
}
setInterval(tickClock, 1000); tickClock();
