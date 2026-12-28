// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Tool configuration, AutoSteer, Smart WAS calibration.

// ---- Tool config panel ----
const tcPanel = document.getElementById('toolcfg'), tcName = document.getElementById('tc-name');
const tcHitchSel = tcPanel.querySelector('.cfg-sel[data-key="tool.hitchType"]');
HITCH_OPTS.forEach((label, i) => { const o = document.createElement('option'); o.value = i - 1; o.textContent = label; tcHitchSel.appendChild(o); });
const tcSingleColor = document.getElementById('tc-singlecolor');
wireCfgControls(tcPanel);
wireTabStrip(tcPanel, 'tc-top');
wireTabStrip(tcPanel, 'tc-sub');
wireTabStrip(tcPanel, 'tc-mac');
tcHitchSel.addEventListener('change', () => cfgSend('tool.hitchType', tcHitchSel.value));
// The picture list is rebuilt for the tool type unless it has the focus (open): give it back once picked.
document.getElementById('tc-picsel').addEventListener('change', e => e.target.blur());
// The picture list is not made again while it has the focus (it may be open). A Config frame that changed what it is
// made for meanwhile (the tool or vehicle type, or the picture chosen, from another screen or a profile loaded) has it
// made again on the next frame once the focus goes, so it never keeps offering the pictures of the type before; the
// next frame, so a choice made in it is sent first (Sourcery on fork #332).
document.getElementById('tc-picsel').addEventListener('blur', e => {
  if (config && config.tool && e.target.dataset.madeFor !== tcPicListKey(config.tool)) configDirty = true;
});
function tcPicListKey(t) { return (t.type | 0) + ':' + (cfgGet('vehicle.type') | 0) + ':' + (t.picture | 0); }
// The implement's colour on the map (tool.pictureColor, 0xRRGGBB hex; red by default; fork only): a few plain colours by
// name (no maker's name), or any colour from the picker beside the list. A combine's header left red is drawn in the
// combine's colour (headerColour in map-draw.js), so for a header on a combine with a brand the red is named so.
const IMPLEMENT_COLOURS = [
  ['c8322b', () => tr('Red')], ['9b1b1e', () => tr('Dark red')], ['e0661b', () => tr('Orange')], ['e3b505', () => tr('Yellow')],
  ['7ab800', () => tr('Light green')], ['3b8a3a', () => tr('Green')], ['1f5a2a', () => tr('Dark green')],
  ['3a8dde', () => tr('Light blue')], ['1b4f9c', () => tr('Blue')], ['c7ccd1', () => tr('Silver')], ['8a9096', () => tr('Grey')],
  ['2a2c2f', () => tr('Black')], ['f4f6f7', () => tr('White')],
];
const tcPicCol = document.getElementById('tc-piccol'), tcPicColSel = document.getElementById('tc-piccolsel');
function tcPicColOptions(combineColour) {
  const add = (v, label) => { const o = document.createElement('option'); o.value = v; o.textContent = label; return o; };
  tcPicColSel.replaceChildren(...IMPLEMENT_COLOURS.map(([v, n], i) => add(v, combineColour && !i ? tr('The combine\'s colour') : n())),
    add('', tr('Another colour: pick it')));
}
tcPicColSel.addEventListener('change', () => {
  if (tcPicColSel.value) cfgSend('tool.pictureColor', tcPicColSel.value);
  else try { tcPicCol.showPicker(); } catch (_) { /* the picker beside the list */ }
  tcPicColSel.blur();
});
tcPicCol.addEventListener('change', () => { cfgSend('tool.pictureColor', tcPicCol.value.slice(1)); tcPicCol.blur(); });
tcSingleColor.addEventListener('change', () => cfgSend('tool.singleCoverageColor', tcSingleColor.value.slice(1)));
document.getElementById('tc-resetpins').addEventListener('pointerdown', e => { e.stopPropagation(); cfgSend('machine.resetPins', '1'); });
document.getElementById('tc-save').addEventListener('pointerdown', e => { e.stopPropagation(); saveProfile(); });
// The tram passes highlighted on the map (Tool > Tram > Highlight tram passes; fork only). The same rule as the host's
// TramPassRule (Models/Guidance): one pass in every tram width over the pass width to the nearest whole number (none under
// 2), whole when within 2 % of a pass, a pass numbered as the guidance counts it (0 = 1R, -1 = 1L).
const TRAM_WHOLE_TOLERANCE = 0.02;
function tramEvery(tramWidth, passWidth) {
  if (!(tramWidth > 0) || !(passWidth > 0) || !Number.isFinite(tramWidth) || !Number.isFinite(passWidth)) return 0;
  const n = Math.round(tramWidth / passWidth);
  return n >= 2 && n <= 999 ? n : 0;
}
function tramPassLabel(q) { return q >= 0 ? (q + 1) + 'R' : (-q) + 'L'; }
// The first highlighted pass (1 = 1R) that makes pass q (0 = 1R) one: the smallest.
function tramFirstFor(q, every) { return every < 2 ? 1 : (((q % every) + every) % every) + 1; }
// What the Tram tab says under the setting: how many passes apart and why, a few of the passes on each side, or why
// nothing is highlighted.
function tcTramHint(tramWidth, passWidth, first) {
  const every = tramEvery(tramWidth, passWidth);
  if (!every) return { text: tr('Nothing to highlight: the tram width is less than two passes ({tram} ÷ {pass}).',
    { tram: fmtUnit(tramWidth, 'm', 1), pass: fmtUnit(passWidth, 'm', 2) }), warn: true };
  const f = (first | 0) - 1, right = [], left = [];
  for (let q = f, k = 0; k < 3; q += every) if (q >= 0) { right.push(tramPassLabel(q)); k++; }
  for (let q = f, k = 0; k < 2; q -= every) if (q < 0) { left.push(tramPassLabel(q)); k++; }
  let text = tr('One pass in {n}: tram width {tram} ÷ pass width {pass}. Highlighted: {right} … {left} …',
    { n: every, tram: fmtUnit(tramWidth, 'm', 1), pass: fmtUnit(passWidth, 'm', 2), right: right.join(', '), left: left.join(', ') });
  const whole = Math.abs(tramWidth / passWidth - every) <= TRAM_WHOLE_TOLERANCE;
  if (!whole) text += ' ' + tr('The tram width is not a whole number of passes: the highlighted passes drift off the tram tracks.');
  return { text, warn: !whole };
}
document.getElementById('tc-tram-here').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (!config || !config.tram || !tick || !tick.op) return;
  const t = config.tool || {};
  const every = tramEvery(config.tram.width, (t.totalWidth || 0) - (t.overlap || 0));
  if (every) cfgSend('tram.highlightFirst', String(tramFirstFor(tick.op.passNumber | 0, every)));
});
// The quick button Tram pass here (js/bar-buttons.js; fork only): Use the pass shown in one tap from the map, the
// highlighting switched on if it is off, saved with the tool profile at once (no page is closed after it to save it), and
// told which pass it was. With no pass shown, or a tram width of less than two passes, nothing changes and it says why.
function tramPassHere() {
  if (!config || !config.tram) return;
  if (!tick || !tick.guidanceActive || !tick.op || tick.op.contour) { showToast(tr('Choose a line first: no pass is shown')); return; }
  const t = config.tool || {}, pass = tick.op.passNumber | 0;
  const every = tramEvery(config.tram.width, (t.totalWidth || 0) - (t.overlap || 0));
  if (!every) { showToast(tr('The tram width is less than two passes: set it in Tool › Tram')); return; }
  if (!config.tram.highlight) cfgSend('tram.highlight', '1');
  cfgSend('tram.highlightFirst', String(tramFirstFor(pass, every)));
  saveProfile();
  showToast(tr('Tram pass: {pass}, one pass in {n}', { pass: tramPassLabel(pass), n: every }));
}
// PinFunction enum labels (as the host's PinFunction).
const PIN_FUNCS = ['None', 'Sec1', 'Sec2', 'Sec3', 'Sec4', 'Sec5', 'Sec6', 'Sec7', 'Sec8', 'Sec9', 'Sec10',
  'Sec11', 'Sec12', 'Sec13', 'Sec14', 'Sec15', 'Sec16', 'HydUp', 'HydDown', 'TramRight', 'TramLeft', 'GeoStop'];
const _tcBuilt = { sw: -1, ze: -1, sc: false, pins: false };
function tcDynInput(parent, idx, label, type, onChange, unit, step) {
  const c = document.createElement('div'); c.className = 'tc-cell';
  const sp = document.createElement('span'); sp.textContent = label;
  const inp = document.createElement(type === 'pin' ? 'select' : 'input');
  if (type === 'pin') PIN_FUNCS.forEach((l, fi) => { const o = document.createElement('option'); o.value = fi; o.textContent = l; inp.appendChild(o); });
  else { inp.type = type; if (type === 'number') inp.step = step || '1'; }
  if (unit) inp.dataset.unit = unit;   // stored-unit tag → applyUnits() re-steps it
  inp.dataset.idx = idx;
  inp.addEventListener('change', () => onChange(inp));
  c.appendChild(sp); c.appendChild(inp); parent.appendChild(c);
}
function tcShow(name, on) { for (const el of tcPanel.querySelectorAll('[data-show="' + name + '"]')) el.hidden = !on; }
function hex6(v) { return '#' + ((v >>> 0) & 0xFFFFFF).toString(16).padStart(6, '0'); }
function populateToolCfg(force) {
  // Harvester: front-mounted tool only, like AgOpenGPS ConfigTool (#111).
  const harvester = (cfgGet('vehicle.type') | 0) === 1;
  for (const b of document.querySelectorAll('.cfg-typebtn[data-key="tool.type"]'))
    b.hidden = harvester && b.dataset.val !== 'front';
  if (!config || !config.tool) return;
  const t = config.tool;
  tcName.textContent = tr('Tool: {name}', { name: profiles ? profiles.activeTool : '—' });
  populateCfgControls(tcPanel, force);
  if (document.activeElement !== tcHitchSel) tcHitchSel.value = t.hitchType;
  const hi = document.getElementById('tc-img-hitch');
  // A fixed tool is measured from the tractor's lower-link pins (the vehicle has the pins' distance
  // from the rear axle, #547); a trailed one from the drawbar pin to its wheels.
  const hp = '/icons/' + (['ToolHitch3ptFront', 'ToolHitch3ptRear', 'ToolHitchPageTBT', 'ToolHitchPageTrailing'][t.type] || 'ToolHitch3ptRear') + '.png';
  if (!hi.src.endsWith(hp)) hi.src = hp;
  // The pivot picture shows the choice, as AgOpenGPS's buttons do: the tool ahead of its wheels,
  // or behind them (also for Zero).
  const pi = document.getElementById('tc-img-pivot');
  const pp = '/icons/ToolHitchPivotOffset' + (cfgGet('tool.pivotSide') === 'ahead' ? 'Pos' : 'Neg') + '.png';
  if (!pi.src.endsWith(pp)) pi.src = pp;
  // Conditional visibility by tool type (0 front, 1 rear, 2 TBT, 3 trailing).
  const trailing = t.type === 3, tbt = t.type === 2, trailtbt = trailing || tbt;
  tcShow('rigid', !trailtbt); tcShow('trailtbt', trailtbt); tcShow('tbt', tbt); tcShow('notrailtbt', !trailtbt);
  // U-turns planned for the front implement's centre (fork only): a front tool's choice.
  tcShow('fronttool', t.type === 0);
  // The implement's picture on the map (fork only): the list holds the pictures made for this tool type
  // and vehicle type (a combine's headers, a tractor's implements).
  const picSel = document.getElementById('tc-picsel');
  if (document.activeElement !== picSel) {
    const vt = cfgGet('vehicle.type') | 0, fits = q => q.type === t.type && q.vehicles.includes(vt);
    const picNow = t.picture | 0, cur = IMPLEMENT_PICTURES.find(q => q.id === picNow);
    // The picture chosen stays in the list for another type too, so the list never shows a blank.
    const pics = IMPLEMENT_PICTURES.filter(q => fits(q) || q === cur);
    picSel.replaceChildren(...[{ id: 0, name: () => tr('Sections only') }].concat(pics).map(q => {
      const o = document.createElement('option'); o.value = q.id; o.textContent = q.name(); return o;
    }));
    picSel.value = String(picNow);
    picSel.dataset.madeFor = tcPicListKey(t);
    document.getElementById('tc-pichint').textContent = cur && !fits(cur)
      ? tr('The picture chosen is for another tool or vehicle type: the map shows the section bars.')
      : !pics.some(fits) ? tr('No picture for this tool and vehicle type yet: the map shows the section bars.')
      // A picture drawn from shapes is not drawn for a tool wider than any made (IMPL_SHAPES_MAX_W in map-draw.js):
      // say so, or the hint promises a picture as wide as the tool that the map never shows (Sourcery on fork #498).
      : cur && !cur.photo && !((t.totalWidth || 0) <= IMPL_SHAPES_MAX_W)
        ? tr('Wider than {width}: the map shows the section bars instead of this picture.', { width: fmtUnit(IMPL_SHAPES_MAX_W, 'm', 0) })
      : cur ? cur.hint()
      : tr('Pick the implement to see it on the map, drawn to scale at its hitch points.');
  }
  // Its colour: shown with a picture chosen; the list is made again unless it is open, as the picture list (its names
  // follow the language).
  document.getElementById('tc-piccolrow').hidden = !(t.picture | 0);
  const picRow = IMPLEMENT_PICTURES.find(q => q.id === (t.picture | 0));
  // A picture from photos keeps its colours: the note instead of the list.
  const photo = !!(picRow && picRow.photo);
  document.getElementById('tc-piccolhint').hidden = !photo;
  document.querySelector('#tc-piccolrow .vc-colourrow').style.display = photo ? 'none' : '';
  const pcol = typeof t.pictureColor === 'number' && t.pictureColor >= 0 ? t.pictureColor & 0xFFFFFF : 0xC8322B;
  if (document.activeElement !== tcPicColSel) {
    const vc = config.vehicle && typeof config.vehicle.color === 'number' ? config.vehicle.color & 0xFFFFFF : 0xFFFFFF;
    tcPicColOptions(!!(picRow && picRow.header) && vc !== 0xFFFFFF);
    tcPicColSel.value = IMPLEMENT_COLOURS.some(([v]) => parseInt(v, 16) === pcol) ? hex6(pcol).slice(1) : '';
  }
  if (document.activeElement !== tcPicCol) tcPicCol.value = hex6(pcol);
  // How the painted area looks (fork only): the list is filled by populateCfgControls (tool.paintedArea); the note
  // names the work, or says why the painted area keeps the plain colour (as coverageWork decides), the list hidden
  // when it can't change anything.
  const picFits = !!picRow && picRow.type === t.type && picRow.vehicles.includes(cfgGet('vehicle.type') | 0);
  const work = picFits && picRow.work, look = t.paintedArea | 0;
  document.getElementById('tc-paintsel').hidden = !work;
  document.getElementById('tc-painthint').textContent = picRow && !picFits
    ? tr('The picture chosen is for another tool or vehicle type: the painted area keeps the plain colour.')
    : !work ? tr('No texture for this implement yet: the painted area keeps the plain colour.')
    : look === 2 ? tr('The colour chosen under Sections, as without a picture.')
    : drawnByCpu() ? tr('This screen draws the map without a graphics card: the painted area keeps the plain colour here.')
    : covWorkFx === null ? tr('This screen could not make the texture: the painted area keeps the plain colour here.')
    : look === 1 ? tr('The colour chosen under Sections, with the pattern of the work ({work}) over it.', { work: workName(work) })
    : tr('Texture: {work}. It lies along the passes of the line in use (on a curve, along its general direction).', { work: workName(work) });
  // A fixed tool hangs on the tractor's 3-point hitch (the vehicle's): the sum says where its
  // working point is from the rear axle (#547).
  if (!trailtbt) {
    const front = t.type === 0;
    const hitch = (front ? cfgGet('vehicle.frontHitchLength') : cfgGet('vehicle.threePointHitchLength')) || 0;
    const total = hitch + (t.workingPointFromHitch || 0);
    document.getElementById('tc-hitchsum').textContent = front
      ? tr('Front hitch {h} (vehicle) + {d} = {t} ahead of the rear axle', { h: fmtUnit(hitch, 'm', 2), d: fmtUnit(t.workingPointFromHitch || 0, 'm', 2), t: fmtUnit(total, 'm', 2) })
      : tr('Rear 3-point hitch {h} (vehicle) + {d} = {t} behind the rear axle', { h: fmtUnit(hitch, 'm', 2), d: fmtUnit(t.workingPointFromHitch || 0, 'm', 2), t: fmtUnit(total, 'm', 2) });
  }
  tcShow('individual', t.isSectionsNotZones); tcShow('zones', !t.isSectionsNotZones);
  tcShow('multicolor', t.isMultiColoredSections); tcShow('singlecolor', !t.isMultiColoredSections);
  tcShow('worksw', t.isWorkSwitchEnabled); tcShow('steersw', t.isSteerSwitchEnabled);
  // Tool > Tram: the tram passes highlighted (fork only).
  const tram = config.tram || {};
  tcShow('tramhl', !!tram.highlight);
  if (tram.highlight) {
    const hint = tcTramHint(tram.width, (t.totalWidth || 0) - (t.overlap || 0), tram.highlightFirst);
    const el = document.getElementById('tc-tram-hint');
    if (el.textContent !== hint.text) el.textContent = hint.text;
    el.classList.toggle('warn', hint.warn);
  }
  const wsi = document.getElementById('tc-img-worksw');
  wsi.src = '/icons/' + (t.isWorkSwitchActiveLow ? 'SwitchActiveClosed' : 'SwitchActiveOpen') + '.png';
  // Dynamic lists — rebuild on count change, fill values (skip the focused control).
  const nSec = Math.max(1, Math.min(64, t.numSections)); // ToolConfig.MaxSections — backend supports 64
  if (_tcBuilt.sw !== nSec) {
    const g = document.getElementById('tc-sectionwidths'); g.innerHTML = '';
    for (let i = 0; i < nSec; i++) tcDynInput(g, i, 'S' + (i + 1), 'number', inp => { const v = readUnitInput(inp); if (Number.isFinite(v)) cfgSend('tool.sectionWidth', i + ',' + v); }, 'cm', '0.1');  // 0.1 cm: 30" = 76.2 cm (issue #89)
    _tcBuilt.sw = nSec;
    applyUnits();   // freshly built boxes need the active unit's step
  }
  for (const inp of document.querySelectorAll('#tc-sectionwidths input')) if (force || document.activeElement !== inp) writeUnitInput(inp, t.sectionWidths[+inp.dataset.idx]);
  const nZone = Math.max(1, Math.min(8, t.zones));
  if (_tcBuilt.ze !== nZone) {
    const g = document.getElementById('tc-zoneends'); g.innerHTML = '';
    for (let i = 1; i <= nZone; i++) tcDynInput(g, i, tr('Zone {n}', { n: i }), 'number', inp => { const v = parseInt(inp.value); if (Number.isFinite(v)) cfgSend('tool.zoneEnd', i + ',' + v); });
    _tcBuilt.ze = nZone;
  }
  for (const inp of document.querySelectorAll('#tc-zoneends input')) if (force || document.activeElement !== inp) inp.value = t.zoneRanges[+inp.dataset.idx];
  if (_tcBuilt.sc !== nSec) { // rebuild on count change; one swatch per section (was capped at 16)
    const g = document.getElementById('tc-sectioncolors'); g.innerHTML = '';
    for (let i = 0; i < nSec; i++) tcDynInput(g, i, 'S' + (i + 1), 'color', inp => cfgSend('tool.sectionColor', i + ',' + inp.value.slice(1)));
    _tcBuilt.sc = nSec;
  }
  for (const inp of document.querySelectorAll('#tc-sectioncolors input')) if (document.activeElement !== inp) inp.value = hex6(t.sectionColors[+inp.dataset.idx]);
  if (document.activeElement !== tcSingleColor) tcSingleColor.value = hex6(t.singleCoverageColor);
  if (!_tcBuilt.pins) {
    const g = document.getElementById('tc-pins'); g.innerHTML = '';
    for (let i = 0; i < 24; i++) tcDynInput(g, i, tr('Pin {n}', { n: i + 1 }), 'pin', sel => cfgSend('machine.pin', i + ',' + sel.value));
    _tcBuilt.pins = true;
  }
  for (const sel of document.querySelectorAll('#tc-pins select')) if (document.activeElement !== sel) sel.value = config.machine.pinAssignments[+sel.dataset.idx];
  document.getElementById('tc-totalwidth').textContent = tr('Total width: {width}', { width: fmtUnit(t.totalWidth || 0, 'm') });
  document.getElementById('tc-rows').textContent = implementRowsText(config.autosteer);
}

// The implement's rows as its sections give them (Tool > Sections, and the Tracks dialog's SureTrack bar).
function implementRowsText(a) {
  const n = a.sureTrackRowCount;
  return n > 1 ? tr('{n} rows, {spacing} apart', { n, spacing: fmtUnit((a.sureTrackRowSpacing || 0) * 100, 'cm', 1) }) : tr('1 row');
}

// ---- AutoSteer config panel — 9 tabs + live Test Mode ----
// Field edits ride the generic config bridge (config.set|autosteer.*). Hardware-push
// actions (Send&Save / Zero-WAS / Reset / free-drive) are gated autosteer.* commands —
// routed through AutoSteerConfigViewModel host-side so PGN/free-drive logic isn't dupd.
const asPanel = document.getElementById('autosteercfg');
const asResetConfirm = document.getElementById('as-resetconfirm');
wireCfgControls(asPanel);
wireTabStrip(asPanel, 'as-left');   // left pane: 4 tabs
wireTabStrip(asPanel, 'as-right');  // right pane: 5 tabs
function hideAsResetConfirm() { asResetConfirm.hidden = true; }
// Generic gated action buttons (Zero-WAS, Send&Save, OK, free-drive) → send only while
// we hold control; the host re-checks (IsRestrictedCommand).
for (const b of asPanel.querySelectorAll('.rn-gated[data-cmd]'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); rnSend(b.dataset.cmd); });
// OK (green check) = Send&Save then close the panel.
document.getElementById('as-apply').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
document.getElementById('as-close').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
// Expand / collapse: collapsed = left pane only.
document.getElementById('as-expand').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const exp = asPanel.classList.toggle('expanded');
  e.currentTarget.textContent = exp ? tr('◀ Less') : tr('▶ Full');
});
// Reset → inline confirm bar.
document.getElementById('as-reset').addEventListener('pointerdown', e => { e.stopPropagation(); asResetConfirm.hidden = false; });
document.getElementById('as-reset-no').addEventListener('pointerdown', e => { e.stopPropagation(); hideAsResetConfirm(); });
document.getElementById('as-reset-yes').addEventListener('pointerdown', e => { e.stopPropagation(); hideAsResetConfirm(); rnSend('autosteer.reset'); });
// Algorithm mode switch (Pure Pursuit ↔ Stanley): one tap-to-toggle button on the
// Algorithm tab.
document.getElementById('as-modeswitch').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (config && config.autosteer) cfgSend('autosteer.isStanleyMode', config.autosteer.isStanleyMode ? '0' : '1');
});
// Satellite-dialog launchers — defined by their own sub-phases (Smart-WAS / Wizard).
document.getElementById('as-smartwas').addEventListener('pointerdown', e => { e.stopPropagation(); if (typeof openSmartWas === 'function') openSmartWas(); });
document.getElementById('as-linetune').addEventListener('pointerdown', e => { e.stopPropagation(); if (typeof openLineTune === 'function') openLineTune(); });
document.getElementById('as-wizard').addEventListener('pointerdown', e => { e.stopPropagation(); if (typeof openSteerWizard === 'function') openSteerWizard(); });

function asSetText(id, t) { const el = document.getElementById(id); if (el) el.textContent = t; }
// Dim/disable gated controls when this browser doesn't hold control.
function updateAsGated() {
  for (const el of asPanel.querySelectorAll('.rn-gated')) el.classList.toggle('disabled', !iHoldControl);
}
function populateAutoSteer(force) {
  if (!config || !config.autosteer) return;
  const a = config.autosteer;
  populateCfgControls(asPanel, force);
  // Mode title + tab icon track Pure Pursuit / Stanley.
  asSetText('as-modetitle', a.isStanleyMode ? tr('Stanley') : tr('Pure Pursuit'));
  const modeIc = document.getElementById('as-modetab-ic');
  if (modeIc) modeIc.src = a.isStanleyMode ? '/icons/ModeStanley.png' : '/icons/ModePurePursuit.png';
  const msw = document.getElementById('as-modeswitch');
  if (msw) { msw.textContent = a.isStanleyMode ? tr('Stanley') : tr('Pure Pursuit'); msw.classList.toggle('stanley', a.isStanleyMode); }
  // Conditional sections (data-show): shown or enabled by another setting.
  const show = (name, on) => { for (const el of asPanel.querySelectorAll('[data-show="' + name + '"]')) el.style.display = on ? '' : 'none'; };
  show('purepursuit', !a.isStanleyMode);
  show('stanley', a.isStanleyMode);
  show('turnsensor', a.turnSensorEnabled);
  show('pressuresensor', a.pressureSensorEnabled);
  show('currentsensor', a.currentSensorEnabled);
  updateAsGated();
}
// Live steer telemetry — the status bar (Set/Act/Err) + Test-mode angle + free-drive
// button state. Refreshed every status frame.
function renderAutoSteerLive() {
  if (!statusBar) return;
  const set = statusBar.setSteerAngle || 0, act = statusBar.actualSteerAngle || 0;
  asSetText('as-stat-set', set.toFixed(1) + '°');
  asSetText('as-stat-act', act.toFixed(1) + '°');
  asSetText('as-stat-err', (set - act).toFixed(1) + '°');
  asSetText('as-live-angle', act.toFixed(1) + '°');
  const fdBtn = document.getElementById('as-fd-toggle'), fdIc = document.getElementById('as-fd-ic');
  if (fdBtn) {
    const on = !!statusBar.steerFreeDrive;
    fdBtn.classList.toggle('on', on);
    if (fdIc) fdIc.src = on ? '/icons/SteerDriveOn.png' : '/icons/SteerDriveOff.png';
  }
}

// ---- Smart WAS Calibration — chain sub-panel of AutoSteer (watch-the-tractor; no
// scrim, map stays interactive). Live stats ride the Status frame; Start/Stop/Reset/
// Apply are gated smartwas.* cmds. Opening REPLACES AutoSteer; ← Back reopens it
// (sw-back), ✕ → map (sw-x carries .ln-closex → generic close).
const swPanel = document.getElementById('smartwas');
function openSmartWas() { lnOpen('smartwas', 'ln-autosteer', populateSmartWas); }
document.getElementById('sw-back').addEventListener('pointerdown', e => {
  e.stopPropagation();
  lnOpen('autosteercfg', 'ln-autosteer', () => populateAutoSteer(true));
});
for (const b of swPanel.querySelectorAll('.rn-gated[data-cmd]'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); rnSend(b.dataset.cmd); });
function populateSmartWas() {
  if (!statusBar) return;
  const collecting = !!statusBar.swCollecting;
  asSetText('sw-status', collecting ? tr('Collecting') : tr('Stopped'));
  asSetText('sw-samples', tr('{n} / 200 min', { n: statusBar.swSamples || 0 }));
  asSetText('sw-mean', (statusBar.swMean || 0).toFixed(2) + '°');
  asSetText('sw-median', (statusBar.swMedian || 0).toFixed(2) + '°');
  asSetText('sw-stddev', (statusBar.swStdDev || 0).toFixed(2) + '°');
  // What the samples were taken in (fork): the share with a section on (– with none, or a host from before it) and
  // the samples left out because the tractor's path was not straight around them.
  const on = statusBar.swSectionOn;
  asSetText('sw-sectionon', Number.isFinite(on) ? Math.round(on * 100) + '%' : '–');
  asSetText('sw-notstraight', String(statusBar.swNotStraight || 0));
  // The samples left out for the GPS fix (a fix poorer than the fix checks allow, the RTK hold), so the operator sees
  // why none counts; the row hidden with a host from before it.
  const noFix = statusBar.swNoFix;
  const noFixRow = document.getElementById('sw-nofix-row');
  if (noFixRow) noFixRow.hidden = noFix == null;
  asSetText('sw-nofix', String(noFix || 0));
  const cpd = (config && config.autosteer && config.autosteer.countsPerDegree) || 0;
  const counts = Math.round((statusBar.swOffsetDeg || 0) * cpd);
  asSetText('sw-offset', tr('{deg}° ({n} counts)', { deg: (statusBar.swOffsetDeg || 0).toFixed(2), n: counts }));
  asSetText('sw-confidence', Math.round(statusBar.swConfidence || 0) + '%');
  // The implement's own steer angle in work (fork): with the samples told apart by the work switch the statistics are
  // the tractor's (lifted) and a card shows the implement's; the advice says how to drive for both.
  const st = statusBar.steerTrim;
  const splits = !!(st && st.splits);
  asSetText('sw-stats-title', splits ? tr('Tractor (implement lifted)') : tr('Statistics'));
  document.getElementById('sw-work-card').hidden = !splits;
  document.getElementById('sw-work-info').hidden = !splits;
  document.getElementById('sw-info').hidden = splits;
  if (splits) {
    const now = [tr('Not told apart'), tr('Lifted'), tr('In work'), tr('Just lowered or lifted')][st.workNow] || '–';
    asSetText('sw-worknow', now);
    asSetText('sw-worksamples', tr('{n} / 200 min', { n: st.workSamples || 0 }));
    asSetText('sw-trim', (st.trimDeg >= 0 ? '+' : '') + (st.trimDeg || 0).toFixed(2) + '°');
    asSetText('sw-trimconf', Math.round(st.trimConfidence || 0) + '%');
    asSetText('sw-settling', String(st.settling || 0));
    const set = Number((config && config.tool && config.tool.steerTrimInWork) || 0);
    asSetText('sw-trimnow', tr('{set}° set, {now}° added now', { set: set.toFixed(2), now: (st.appliedDeg || 0).toFixed(2) }));
  }
  // Button enable: gated by control + per-button state (start when stopped, stop when
  // collecting, apply when a valid calibration exists: the tractor's zero, which the implement's angle in work comes with).
  const gate = (id, ok) => { const el = document.getElementById(id); if (el) el.classList.toggle('disabled', !(iHoldControl && ok)); };
  gate('sw-reset', true);
  gate('sw-start', !collecting);
  gate('sw-stop', collecting);
  gate('sw-apply', !!statusBar.swValid);
}

// ---- Tune on the line (fork) — chain sub-panel of AutoSteer, watch-the-tractor like Smart WAS
// (no scrim). The host's LineTuneViewModel runs it; its state rides the Status frame
// (statusBar.lineTune, null until first used). Buttons keep their places (no button appears
// where another was), so a double tap never presses the next one.
const ltPanel = document.getElementById('linetune');
function openLineTune() { lnOpen('linetune', 'ln-autosteer', populateLineTune); }
document.getElementById('lt-back').addEventListener('pointerdown', e => {
  e.stopPropagation();
  lnOpen('autosteercfg', 'ln-autosteer', () => populateAutoSteer(true));
});
// "Try both modes": Start tunes Pure Pursuit and Stanley and proposes the better (linetune.start|both). The tick
// is this browser's (localStorage), as the panel's other choices are not settings.
const ltBoth = document.getElementById('lt-both');
const LT_BOTH_KEY = 'agopenweb.lineTuneBoth';
try { ltBoth.checked = localStorage.getItem(LT_BOTH_KEY) === '1'; } catch (_) { /* storage off: unticked */ }
ltBoth.addEventListener('pointerdown', e => e.stopPropagation());
ltBoth.addEventListener('change', () => { try { localStorage.setItem(LT_BOTH_KEY, ltBoth.checked ? '1' : '0'); } catch (_) { /* kept for this page only */ } });
for (const b of ltPanel.querySelectorAll('.rn-gated[data-cmd]'))
  b.addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (b.classList.contains('disabled')) return;
    rnSend(b.id === 'lt-start' && ltBoth.checked ? b.dataset.cmd + '|both' : b.dataset.cmd);
  });
function populateLineTune() {
  const lt = statusBar && statusBar.lineTune;
  const stage = lt ? lt.stage : 0;
  const names = [tr('Ready'), tr('Waiting'), tr('Measuring'), tr('Done'), tr('In use'), tr('Stopped'), tr('No value found')];
  asSetText('lt-status', names[stage] || '');
  const stanley = lt ? lt.stanley : !!(config && config.autosteer && config.autosteer.isStanleyMode);
  const active = stage === 1 || stage === 2;
  // Both modes: while it runs the mode measured now; with a result, the mode of the value found.
  asSetText('lt-mode', lt && lt.both
    ? (active ? (stanley ? tr('(both modes: Stanley now)') : tr('(both modes: Pure Pursuit now)'))
              : stage === 3 || stage === 4 ? (stanley ? tr('(both modes: Stanley chosen)') : tr('(both modes: Pure Pursuit chosen)'))
    : tr('(both modes)'))
    : stanley ? tr('(Stanley)') : tr('(Pure Pursuit)'));
  // The tick is for the next Start: it can't change a run under way, nor a result waiting for an answer.
  ltBoth.disabled = active || stage === 3;
  ltBoth.parentElement.classList.toggle('disabled', active || stage === 3 || !iHoldControl);
  asSetText('lt-desc', active ? (lt.description || '')
    : stage === 0 ? tr('Press Start with AutoSteer on.')
    : stage === 3 ? tr('Look at the result below, then choose.')
    : tr('Press Start to measure again.'));
  asSetText('lt-result', lt ? (lt.result || '') : '');
  asSetText('lt-meas', lt ? (lt.measurements || '') : '');
  document.getElementById('lt-resultcard').style.display = lt && (lt.result || lt.measurements) ? '' : 'none';
  const gate = (id, ok) => { const el = document.getElementById(id); if (el) el.classList.toggle('disabled', !(iHoldControl && ok)); };
  gate('lt-start', !active && stage !== 3);
  gate('lt-stop', active);
  gate('lt-accept', stage === 3);
  gate('lt-discard', stage === 3);
}
