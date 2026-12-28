// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Screen & Alerts, vehicle configuration.

// Units (Screen & Alerts) → config bridge write.
const saPanel = document.getElementById('screenalerts');
// Units + device settings (keyboard/fullscreen/elevation) moved to App Settings (File menu).
// Screen & Alerts toggles → config.set|display.X; action rows (theme/quality) → command.
for (const b of saPanel.querySelectorAll('.sa-tgl[data-key]'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); cfgSend(b.dataset.key, b.classList.contains('active') ? '0' : '1'); });
for (const b of saPanel.querySelectorAll('.sa-act'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); transport.send(b.dataset.cmd); });
// On click, not pointerdown: the panel resizes under the finger once the new size applies.
// VT & Web Cards: this browser's layout, not the host's (CardPane).
for (const b of saPanel.querySelectorAll('.sa-cardlay'))
  b.addEventListener('pointerdown', e => {
    e.stopPropagation();
    CardPane.setLayout(b.dataset.lay);
    for (const x of saPanel.querySelectorAll('.sa-cardlay')) x.classList.toggle('active', x.dataset.lay === CardPane.layout);
  });
for (const b of saPanel.querySelectorAll('.sa-scale[data-scale]'))
  b.addEventListener('click', e => { e.stopPropagation(); cfgSend('display.uiScale', b.dataset.scale); });
// Field Card Background (fork only): how solid the field card's background is, saved by the host.
for (const b of saPanel.querySelectorAll('.sa-fcbg'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); cfgSend('display.fieldCardOpacity', b.dataset.pct); });
// Guidance bar (#479): the vehicle's AutoSteer settings, not display.*. The style buttons
// pick one of two; On/Off is apart from them.
for (const b of saPanel.querySelectorAll('.sa-opt[data-val]'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); cfgSend(b.dataset.key, b.dataset.val); });
const saBarOn = document.getElementById('sa-baron'), saCmpp = document.getElementById('sa-cmpp');
saBarOn.addEventListener('pointerdown', e => { e.stopPropagation(); cfgSend(saBarOn.dataset.key, saBarOn.classList.contains('active') ? '0' : '1'); });
// Screen & Alerts' two number boxes, as the settings' own (wireCfgControls): a box sent with Enter keeps the focus, so
// it is marked sent until typed in again and shows what the host kept (a count of 80 is kept as 50; fork only,
// Sourcery on the review copy of official #1033).
function saSentBox(box, key) {
  box.addEventListener('input', () => { delete box.dataset.sent; });
  box.addEventListener('change', () => { const v = parseInt(box.value); if (Number.isFinite(v)) { box.dataset.sent = '1'; cfgSend(key, v); } });
}
const saShowKept = box => document.activeElement !== box || !!box.dataset.sent;
saSentBox(saCmpp, 'autosteer.cmPerPixel');
// Aerial Imagery (#500): an open field without imagery shows off, and a tap offers to get it
// for the field's boundary; otherwise the button shows and flips the setting.
const saImagery = document.getElementById('sa-imagery');
const fieldLacksImagery = () => !!(scene && scene.hasField) && !scene.imagery;
saImagery.addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (!fieldLacksImagery()) { cfgSend('display.imageryVisible', saImagery.classList.contains('active') ? '0' : '1'); return; }
  showConfirm(tr('Aerial Imagery'), tr('This field has no aerial imagery. Get it for the field boundary now?'), () => {
    if (!config.display.imageryVisible) cfgSend('display.imageryVisible', '1');
    transport.send('boundary.captureImagery');
  });
});
const saExtra = document.getElementById('sa-extracount');
saSentBox(saExtra, 'display.extraGuidelinesCount');
function populateScreenAlerts() {
  if (!config || !config.display) return;
  const d = config.display;
  for (const b of saPanel.querySelectorAll('.sa-tgl[data-key]')) b.classList.toggle('active', !!d[b.dataset.key.split('.')[1]]);
  saImagery.classList.toggle('active', !!d.imageryVisible && !fieldLacksImagery());
  if (saShowKept(saExtra)) saExtra.value = d.extraGuidelinesCount;
  document.getElementById('sa-quality').textContent = d.resolutionLabel || '—';
  for (const b of saPanel.querySelectorAll('.sa-scale[data-scale]')) b.classList.toggle('active', +b.dataset.scale === (d.uiScale || 100));
  for (const b of saPanel.querySelectorAll('.sa-fcbg')) b.classList.toggle('active', +b.dataset.pct === fieldCardOpacity());
  for (const b of saPanel.querySelectorAll('.sa-cardlay')) b.classList.toggle('active', b.dataset.lay === CardPane.layout);
  const a = config.autosteer;
  if (a) {
    for (const b of saPanel.querySelectorAll('.sa-opt[data-val]'))
      b.classList.toggle('active', (b.dataset.val === '1') === !!a.steerBarEnabled);
    saBarOn.classList.toggle('active', !!a.lightbarEnabled);
    if (saShowKept(saCmpp)) saCmpp.value = a.cmPerPixel;
  }
}
// Vehicle config panel (Vehicle/GPS/Roll).
// Generic config controls keyed by data-key="<section>.<field>"; reused by later
// sub-phases. Writes via config.set; Save Profile via profile.save.
const vcPanel = document.getElementById('vehiclecfg'), vcName = document.getElementById('vc-name');
// Hitch-type labels (mirrors ConfigurationViewModel.HitchTypeOptions); value = code =
// index − 1 (code −1 → "Not available").
const HITCH_OPTS = [tr('Not available'), tr('Unknown'), tr('ISO 6489-3 Tractor drawbar'),
  tr('ISO 730 Three-point-hitch semi-mounted'), tr('ISO 730 Three-point-hitch mounted'),
  tr('ISO 6489-1 Hitch-hook'), tr('ISO 6489-2 Clevis coupling 40'), tr('ISO 6489-4 Piton type coupling'),
  tr('ISO 6489-5 CUNA hitch'), tr('ISO 24347 Ball type hitch'), tr('Chassis Mounted - Self-Propelled'),
  tr('ISO 5692-2 Pivot wagon hitch')];
const vcHitchSel = vcPanel.querySelector('.cfg-sel[data-key="vehicle.hitchType"]');
HITCH_OPTS.forEach((label, i) => { const o = document.createElement('option'); o.value = i - 1; o.textContent = label; vcHitchSel.appendChild(o); });
const vcFw = vcPanel.querySelector('.cfg-slider[data-key="gps.headingFusionWeight"]');
// Tabs.
for (const t of vcPanel.querySelectorAll('.cfg-tab'))
  t.addEventListener('pointerdown', e => {
    e.stopPropagation();
    for (const b of vcPanel.querySelectorAll('.cfg-tab')) b.classList.toggle('active', b === t);
    for (const body of vcPanel.querySelectorAll('.cfg-body')) body.hidden = (body.id !== t.dataset.tab);
  });
wireCfgControls(vcPanel);
vcHitchSel.addEventListener('change', () => cfgSend('vehicle.hitchType', vcHitchSel.value));
// The hitch field being typed in picks the hitch picture (the rear 3-point, the drawbar pin or the front 3-point).
let vcHitchKey = null;
for (const k of ['vehicle.threePointHitchLength', 'vehicle.hitchLength', 'vehicle.frontHitchLength']) {
  const el = vcPanel.querySelector('.cfg-num[data-key="' + k + '"]');
  el.addEventListener('focus', () => { vcHitchKey = k; populateVehicleCfg(false); });
  el.addEventListener('blur', () => { if (vcHitchKey === k) vcHitchKey = null; populateVehicleCfg(false); });
}
// Heading fusion = GPS share (0–1), shown like AgOpenGPS: "GPS 30% · IMU 70%" (#112).
const fusionLabel = w => tr('GPS {gps}% · IMU {imu}%', { gps: Math.round(w * 100), imu: 100 - Math.round(w * 100) });
guardSliderTap(vcFw, null); // first: only its thumb moves it, as the other sliders (cfg-controls.js)
vcFw.addEventListener('input', () => { document.getElementById('vc-hfw').textContent = fusionLabel(+vcFw.value); cfgSend('gps.headingFusionWeight', vcFw.value); });
document.getElementById('vc-save').addEventListener('pointerdown', e => { e.stopPropagation(); saveProfile(); });
// Machine brand (vehicle.color, 0xRRGGBB hex; fork only): the makers' own colours for the vehicle
// type chosen (a tester asked for the main makers, 24 Nov 2026), or any colour from the picker beside
// the list. Each is the colour the map shows (vehicleTinted in map-draw.js). Where the maker
// publishes no code the value is the nearest published one, and says so. A maker that paints one
// type in another colour has a line for it (New Holland: blue tractors, yellow combines).
const VEHICLE_COLOURS = [
  // types: 0 tractor, 1 harvester, 2 articulated
  { name: 'Case IH', color: 'a6192e', types: [0, 1, 2] },          // PMS 187 C (Case IH logo rules, dealer brand manual)
  { name: 'Claas', color: '57a639', types: [0, 1] },                // its green: RAL 6018 (paint listing)
  { name: 'Deutz-Fahr', color: '76b824', types: [0, 1] },            // its green (brandcolorcode.com)
  { name: 'Fendt', color: '35682d', types: [0, 1] },                // its green: RAL 6010 (paint listing)
  { name: 'JCB', color: 'fcb026', types: [0, 2] },                // its yellow (brandcolorcode.com)
  { name: 'John Deere', color: '367c2b', types: [0, 1, 2] },       // PMS 364 C, its logo green
  { name: 'Kubota', color: 'e35205', types: [0] },                  // nearest published: no official code
  { name: 'Massey Ferguson', color: 'c71121', types: [0, 1] },       // its red (brandcolorcode.com)
  { name: 'New Holland', color: '1b4f9c', types: [0, 2] },           // nearest published: no official code
  { name: 'New Holland', color: 'ffc72c', types: [1] },              // its combines' yellow: PMS 123 C (brandcolorcode.com)
];
const vcColor = document.getElementById('vc-color'), vcColorSel = document.getElementById('vc-colorsel');
let vcColorType = -1;
function vcColorOptions(type) {
  if (type === vcColorType) return;
  vcColorType = type; vcColorSel.textContent = '';
  const add = (v, label) => { const o = document.createElement('option'); o.value = v; o.textContent = label; vcColorSel.appendChild(o); };
  add('ffffff', tr('No brand (grey)'));
  for (const m of VEHICLE_COLOURS) if (m.types.includes(type)) add(m.color, m.name);
  add('', tr('Another brand: pick its colour'));
}
vcColorSel.addEventListener('change', () => {
  if (vcColorSel.value) cfgSend('vehicle.color', vcColorSel.value);
  else try { vcColor.showPicker(); } catch (_) { /* the picker beside the list */ }
  vcColorSel.blur();
});
vcColor.addEventListener('change', () => { cfgSend('vehicle.color', vcColor.value.slice(1)); vcColor.blur(); });
// Wheels (vehicle.dualWheels: 0 single, 1 dual on the drive axle, 2 dual on both axles of a tractor; fork only):
// the dual wheels some tractors, combines and articulated tractors carry, drawn on the map. Drawing only.
const vcWheelSel = document.getElementById('vc-wheelsel');
let vcWheelType = -1;
function vcWheelOptions(type) {
  if (type === vcWheelType) return;
  vcWheelType = type; vcWheelSel.textContent = '';
  const add = (v, label) => { const o = document.createElement('option'); o.value = v; o.textContent = label; vcWheelSel.appendChild(o); };
  add('0', tr('Single wheels'));
  if (type === 0) { add('1', tr('Dual rear wheels')); add('2', tr('Dual front and rear wheels')); }
  else if (type === 1) add('1', tr('Dual front wheels'));
  else add('1', tr('Dual wheels'));
}
vcWheelSel.addEventListener('change', () => { cfgSend('vehicle.dualWheels', vcWheelSel.value); vcWheelSel.blur(); });
// The tyres as written on them (vehicle.frontTyre, vehicle.rearTyre: "540/65R38", empty for the picture's own; fork
// only): the map draws them that wide and tall (vehTyreSizes in map-draw.js), a tractor's, a combine's (front: drive,
// rear: steering) and an articulated tractor's; each box shows a usual size for the vehicle type as its example
// (TYRE_EXAMPLES). The host keeps a size only: what is not one is refused with a message and the box shows the size
// kept again. Drawing only.
// The examples the boxes show (their placeholder) for each vehicle type, 0 tractor, 1 combine, 2 articulated: usual
// sizes, not defaults (empty draws the picture's own). The tractor's are the tester's Maxxum; a combine's 800/70R32 drive
// and 600/65R28 steering tyres and an articulated tractor's 710/70R42 all round are sizes the makers fit as standard.
// They showed the tractor's on every vehicle's page (the tester, 6 Dec 2026).
const TYRE_EXAMPLES = [['440/65R28', '540/65R38'], ['800/70R32', '600/65R28'], ['710/70R42', '710/70R42']];
const vcTyres = [['vc-fronttyre', 'vehicle.frontTyre', 'frontTyre'], ['vc-reartyre', 'vehicle.rearTyre', 'rearTyre']]
  .map(([id, key, field]) => ({ el: document.getElementById(id), key, field }));
for (const t of vcTyres) {
  const send = () => {
    const v = t.el.value.trim();
    if (v !== ((config && config.vehicle && config.vehicle[t.field]) || '')) cfgSend(t.key, v);
  };
  t.el.addEventListener('change', send);
  t.el.addEventListener('keydown', e => { e.stopPropagation(); if (e.key === 'Enter') t.el.blur(); }); // no hotkeys while typing
}
// Zero Now captures the current roll as the offset, like AgOpenGPS Zero Roll and
// Tools › Roll Correction; it used to clear the offset (that's Remove Offset, #111).
document.getElementById('vc-rollzero').addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); transport.send('roll.zeroCalibrate'); });
// Populate every control from the config frame. force (on open) fills all; otherwise
// skip the focused number input so we don't clobber what the user is typing.
function populateVehicleCfg(force) {
  if (!config || !config.vehicle) return;
  vcName.textContent = config.vehicle.name || '—';
  populateCfgControls(vcPanel, force);
  // Type-dependent measurement diagrams (index by VehicleType 0 Tractor / 1 Harvester / 2 FourWD; '' = no image).
  const ty = Math.max(0, Math.min(2, cfgGet('vehicle.type') | 0));
  const setImg = (id, names) => {
    const el = document.getElementById(id), n = names[ty];
    if (!el) return;
    if (n) { const p = '/icons/' + n + '.png'; if (!el.src.endsWith(p)) el.src = p; el.style.display = ''; }
    else el.style.display = 'none';
  };
  // The hitch picture shows the field being typed in, else the hitch the tool hangs on (#547).
  const hk = vcHitchKey || ({ 0: 'vehicle.frontHitchLength', 2: 'vehicle.hitchLength', 3: 'vehicle.hitchLength' }[cfgGet('tool.type')] || 'vehicle.threePointHitchLength');
  setImg('vc-img-hitch', hk === 'vehicle.hitchLength' ? ['Hitch', '', 'HitchArticulated']
    : hk === 'vehicle.frontHitchLength' ? ['VehicleHitch3ptFront', '', 'VehicleHitch3ptFront']
    : ['VehicleHitch3ptRear', '', 'VehicleHitch3ptRear']);
  setImg('vc-img-wheelbase', ['WheelbaseTractor', 'WheelbaseHarvester', 'WheelbaseArticulated']);
  setImg('vc-img-track', ['TrackWidthTractor', 'TrackWidthHarvester', 'TrackWidthArticulated']);
  setImg('vc-img-antside', ['AntennaTractorTop', 'AntennaHarvesterTop', 'AntennaArticulatedTop']);
  setImg('vc-img-antoffset', ['AntennaTractorOffset', 'AntennaHarvesterOffset', 'AntennaArticulatedOffset']);
  vcHitchSel.value = cfgGet('vehicle.hitchType');
  const col = typeof cfgGet('vehicle.color') === 'number' ? cfgGet('vehicle.color') & 0xFFFFFF : 0xFFFFFF;
  vcColorOptions(ty);
  if (document.activeElement !== vcColorSel)
    vcColorSel.value = [...vcColorSel.options].some(o => o.value && parseInt(o.value, 16) === col) ? hex6(col).slice(1) : '';
  if (document.activeElement !== vcColor) vcColor.value = hex6(col);
  vcWheelOptions(ty);
  const dw = Math.max(0, Math.min(ty === 0 ? 2 : 1, cfgGet('vehicle.dualWheels') | 0));
  if (document.activeElement !== vcWheelSel) vcWheelSel.value = String(dw);
  for (const el of vcPanel.querySelectorAll('[data-vshow="tractor"]')) el.hidden = ty !== 0;
  vcTyres.forEach((t, i) => {
    t.el.placeholder = TYRE_EXAMPLES[ty][i];
    if (force || document.activeElement !== t.el) t.el.value = config.vehicle[t.field] || '';
  });
  // The front 3-point hitch is asked for only with a front-mounted tool (type 0).
  const front = cfgGet('tool.type') === 0;
  for (const el of vcPanel.querySelectorAll('[data-vshow="front"]')) el.hidden = !front;
  const w = cfgGet('gps.headingFusionWeight') || 0;
  vcFw.value = w; document.getElementById('vc-hfw').textContent = fusionLabel(w);
  // Dual-only fields are live only in Dual GPS mode; reverse detection only in single.
  const dual = !!cfgGet('gps.isDualGps');
  const setEn = (key, en) => { const el = vcPanel.querySelector('[data-key="' + key + '"]'); if (el) { el.disabled = !en; el.style.opacity = en ? '1' : '0.4'; } };
  ['gps.dualHeadingOffset', 'gps.dualReverseDistance', 'gps.autoDualFix', 'gps.dualSwitchSpeed'].forEach(k => setEn(k, dual));
  setEn('gps.reverseDetection', !dual);
}
