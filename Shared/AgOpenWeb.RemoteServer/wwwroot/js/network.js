// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Network IO, NTRIP profiles and settings.

// ---- Network IO — modules / scan / subnet / host IPs / NTRIP. Reads ride
// the Status frame; writes are config.set (module-present), net.scan, net.subnet and
// ntrip.* profile CRUD, all needing control. The NTRIP editor keeps its
// editing buffer client-side; Save sends every field at once. ----
const nioPanel = document.getElementById('networkio');
nioPanel.addEventListener('pointerdown', e => e.stopPropagation());
// A new element with its class and text. The text goes in as text, never as markup: what
// the host, a receiver or a caster sends can't add elements or scripts to the page.
function netEl(tag, cls, text, noTranslate) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text != null) e.textContent = text;
  if (noTranslate) e.setAttribute('translate', 'no');
  return e;
}
for (const cb of nioPanel.querySelectorAll('.nio-chk'))
  cb.addEventListener('change', () => cfgSend(cb.dataset.key, cb.checked ? '1' : '0'));
document.getElementById('nio-scan').addEventListener('pointerdown', e => { e.stopPropagation(); transport.send('net.scan'); });
const nioO1 = document.getElementById('nio-o1'), nioO2 = document.getElementById('nio-o2'), nioO3 = document.getElementById('nio-o3');
const nioSubnetBtn = document.getElementById('nio-subnet');
nioSubnetBtn.addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (!iHoldControl) return; // gated; host re-checks
  const o1 = clampOct(nioO1.value), o2 = clampOct(nioO2.value), o3 = clampOct(nioO3.value);
  showConfirm(tr('Change Module Subnet'),
    tr('Set ALL connected modules to subnet {subnet}.x and restart them?', { subnet: o1 + '.' + o2 + '.' + o3 }),
    () => transport.send('net.subnet|' + o1 + '.' + o2 + '.' + o3));
});
document.getElementById('nio-ntprofiles').addEventListener('pointerdown', e => { e.stopPropagation(); openNtripProfiles(); });
function clampOct(v) { let n = parseInt(v); if (!Number.isFinite(n)) n = 0; return Math.max(0, Math.min(255, n)); }
function nioDotColor(configured, ok) { return !configured ? '#6b7280' : (ok ? '#22c55e' : '#ef4444'); }
let _lastModuleSubnet = '';
function renderNetworkIo() {
  const s = statusBar; if (!s) return;
  const setMod = (cfgId, dotId, ipId, configured, ok, ip) => {
    const cb = document.getElementById(cfgId);
    if (document.activeElement !== cb) cb.checked = !!configured;
    document.getElementById(dotId).style.background = nioDotColor(configured, ok);
    document.getElementById(ipId).textContent = ip || '—';
  };
  setMod('nio-gps-cfg', 'nio-gps-dot', 'nio-gps-ip', s.gpsConf, s.gpsOk, s.gpsIp);
  setMod('nio-as-cfg', 'nio-as-dot', 'nio-as-ip', s.autoSteerConf, s.autoSteerOk, s.autoSteerIp);
  setMod('nio-ma-cfg', 'nio-ma-dot', 'nio-ma-ip', s.machineConf, s.machineOk, s.machineIp);
  setMod('nio-imu-cfg', 'nio-imu-dot', 'nio-imu-ip', s.imuConf, s.imuOk, s.imuIp);
  // Seed the subnet octets from the detected /24 when it changes (a PGN 203 reply),
  // unless the operator is editing that box.
  // A module on a subnet this device isn't on (a phone hotspot, #334) can answer a scan
  // but its data never arrives. Offer the subnet to move it to, as AgIO's Auto Set does:
  // the scan reply's bytes 9–11, the subnet the scan came from (AgOpenGPS firmware). AiO
  // v26 repeats the module's own subnet there; then, with this device on exactly one
  // network, offer that network's /24.
  const usable = n => /^\d+\.\d+\.\d+$/.test(n || '') && !n.startsWith('127.') && !n.startsWith('169.254.') && !n.startsWith('0.');
  const hostNets = [...new Set((s.hostIps || '').split('\n')
    .filter(ip => /^\d+\.\d+\.\d+\.\d+$/.test(ip))
    .map(ip => ip.split('.').slice(0, 3).join('.')).filter(usable))];
  const fromScan = usable(s.scanReplySubnet) && s.scanReplySubnet !== s.moduleSubnet ? s.scanReplySubnet : '';
  const offer = fromScan || (hostNets.length === 1 && s.moduleSubnet && hostNets[0] !== s.moduleSubnet ? hostNets[0] : '');
  const elsewhere = !!s.moduleSubnet && (!!offer || (hostNets.length > 0 && !hostNets.includes(s.moduleSubnet)));
  const seed = offer || s.moduleSubnet;
  const mismatch = document.getElementById('nio-subnet-mismatch');
  mismatch.hidden = !elsewhere;
  if (elsewhere) mismatch.textContent = offer
    ? tr('The modules are on {m}.x, this device is on {h}.x. Send moves the modules to {h}.x.', { m: s.moduleSubnet, h: offer })
    : tr('The modules are on {m}.x, which isn\'t one of this device\'s networks.', { m: s.moduleSubnet });
  const seedKey = (s.moduleSubnet || '') + '|' + (seed || '');
  if (s.moduleSubnet && seedKey !== _lastModuleSubnet) {
    _lastModuleSubnet = seedKey;
    const p = seed.split('.');
    if (p.length === 3) {
      if (document.activeElement !== nioO1) nioO1.value = p[0];
      if (document.activeElement !== nioO2) nioO2.value = p[1];
      if (document.activeElement !== nioO3) nioO3.value = p[2];
    }
  }
  if (!nioO1.value && document.activeElement !== nioO1) nioO1.value = 192;
  if (!nioO2.value && document.activeElement !== nioO2) nioO2.value = 168;
  if (!nioO3.value && document.activeElement !== nioO3) nioO3.value = 5;
  // A module heard on two network links (cable and Wi-Fi to the same router): nothing from it is used.
  const two = document.getElementById('nio-second-links');
  const onTwo = (s.secondLinks || []).filter(l => l.now);
  two.hidden = onTwo.length === 0;
  two.textContent = onTwo.map(l => twoLinksWho(l) + ' ' + (twoLinksCableAndWiFi(l)
    ? tr('Not used until the Wi-Fi is off.') : tr('Not used until one is disconnected.'))).join('\n');
  document.getElementById('nio-hostips').textContent = s.hostIps || '—';
  document.getElementById('nio-ntrip-dot').style.background = s.ntripConnected ? '#22c55e' : '#6b7280';
  document.getElementById('nio-ntrip-status').textContent = ntripHeadline(s);
  const who = document.getElementById('nio-ntrip-who'), ns0 = s.ntripSession;
  who.textContent = s.ntripEnabled && ns0 && ns0.state !== 0 ? ntripWho(ns0) : '';
  who.hidden = !who.textContent;
  document.getElementById('nio-ntrip-bytes').textContent = Math.floor((s.ntripBytes || 0) / 1024).toLocaleString() + ' KB';
  // Where the corrections go: the GPS module's own address, or the subnet broadcast.
  document.getElementById('nio-ntrip-dest').textContent = !s.ntripDestination ? ''
    : s.ntripUnicast ? tr('Corrections go to the GPS module at {ip}', { ip: s.ntripDestination })
    : tr('Corrections are broadcast to {ip}', { ip: s.ntripDestination });
  const p100 = document.getElementById('nio-pgn100');
  if (document.activeElement !== p100) p100.checked = !!s.sendCorrectedPosition;
  renderNtripRx(s);
  renderNtripSwitch(s);
  renderImplementGps(s);
  nioSubnetBtn.classList.toggle('disabled', !iHoldControl);
}

// ---- GPS_Out started with the app (fork only, Windows only): the host's GpsOutService sends its state in its own
// frame; the card sends gpsout.path, gpsout.auto and gpsout.start. Hidden when the host is not on Windows. ----
const nioGoBox = document.getElementById('nio-gpsout'), nioGoAuto = document.getElementById('nio-gpsout-auto');
const nioGoPath = document.getElementById('nio-gpsout-path'), nioGoMsg = document.getElementById('nio-gpsout-msg');
nioGoAuto.addEventListener('change', () => transport.send('gpsout.auto|' + (nioGoAuto.checked ? '1' : '0')));
nioGoPath.addEventListener('change', () => transport.send('gpsout.path|' + nioGoPath.value));
nioGoPath.addEventListener('keydown', e => { if (e.key === 'Enter') nioGoPath.blur(); });
document.getElementById('nio-gpsout-start').addEventListener('pointerdown', e => {
  e.stopPropagation();
  transport.send('gpsout.path|' + nioGoPath.value); // a path typed and not yet left counts
  transport.send('gpsout.start');
});
function renderGpsOut(s) {
  nioGoBox.hidden = !s.windows;
  if (document.activeElement !== nioGoAuto) nioGoAuto.checked = !!s.auto;
  if (document.activeElement !== nioGoPath) nioGoPath.value = s.path || '';
  // The host's own words (they name a path); with nothing said, whether it runs.
  nioGoMsg.textContent = s.message || (s.running ? tr('GPS_Out is running.') : '');
}

// ---- A GPS on a trailed implement (fork only): an AiO board in its Implement role sends its positions to UDP 9990.
// The host puts each beside the tractor's fix of the same instant and works out where the implement really is
// (ImplementGpsService); here its numbers and its own measures. The map draws it (implementGpsSk). ----
// The antenna's measures (height, right of centre, behind the hitch) live with the implement's other settings, Tool ›
// Implement GPS (#tc-ia, below): shown and sent in the units the app is set to, stored in metres.
const IA_KEYS = { h: 'conn.implementGpsAntennaHeight', r: 'conn.implementGpsAntennaRight', b: 'conn.implementGpsAntennaBehindHitch' };
const IA_M_PER_IN = 0.0254;
// Metric: one box in metres. Imperial: a feet box and an inches box, so nobody works out the decimal.
// Only the system the app is set to is shown; what is stored and sent is always metres.
function iaFeetInchesToMetres(ftText, inText) {
  const ft = parseFloat(ftText), inch = parseFloat(inText);
  if (!Number.isFinite(ft) && !Number.isFinite(inch)) return NaN;
  const neg = String(ftText).trim().startsWith('-');
  const total = Math.abs(Number.isFinite(ft) ? ft : 0) * 12 + (Number.isFinite(inch) ? inch : 0);
  return Math.round((neg ? -total : total) * IA_M_PER_IN * 1000) / 1000;
}
function iaMetresToFeetInches(m) {
  const neg = m < 0;
  const tenths = Math.round(Math.abs(m) / IA_M_PER_IN * 10) / 10;
  const ft = Math.floor(tenths / 12);
  const inch = Math.round((tenths - ft * 12) * 10) / 10;
  return { ft: (neg ? '-' : '') + ft, inch: String(inch) };
}
const ia = {};
for (const k of Object.keys(IA_KEYS)) {
  ia[k] = { m: document.getElementById('tc-ia-' + k), ft: document.getElementById('tc-ia-' + k + '-ft'), inch: document.getElementById('tc-ia-' + k + '-in') };
  ia[k].m.addEventListener('change', () => { const v = parseFloat(ia[k].m.value); if (Number.isFinite(v)) cfgSend(IA_KEYS[k], String(Math.round(v * 1000) / 1000)); });
  const sendImp = () => { const v = iaFeetInchesToMetres(ia[k].ft.value, ia[k].inch.value); if (Number.isFinite(v)) cfgSend(IA_KEYS[k], String(v)); };
  ia[k].ft.addEventListener('change', sendImp);
  ia[k].inch.addEventListener('change', sendImp);
}
// Switching Implement GPS on reminds the operator to give the antenna's measures (the box is not asked when it goes off).
document.getElementById('nio-impl-on').addEventListener('change', e => {
  if (!e.target.checked || !iHoldControl) return;
  showConfirm(tr('Implement GPS: set the antenna measures'),
    tr('Now go to Tool settings › Implement GPS and enter the implement antenna\'s height, its distance right of the centre line and, for a trailed or tow-between tool, its distance behind the hitch. Steering for the implement needs them.'),
    openImplAntennaSettings, null, tr('Open Tool settings'), tr('Later'));
});
function openImplAntennaSettings() {
  lnOpen('toolcfg', 'ln-vehicle', () => populateToolCfg(true));
  const hitch = document.querySelector('#toolcfg .cfg-tab[data-strip="tc-sub"][data-tab="tcs-implgps"]');
  if (hitch) hitch.dispatchEvent(new Event('pointerdown'));
}
// Tool › Hitch › Implement GPS antenna, drawn every frame while the panel is open (its numbers ride the Status frame).
function renderToolImplAntenna() {
  const g = statusBar && statusBar.implementGps;
  document.getElementById('tc-ia').hidden = !g;
  document.getElementById('tc-ig-roll').hidden = !g;
  document.getElementById('tc-ig-off').hidden = !!g;
  document.getElementById('tc-implgps-tab').hidden = !g;
  if (!g) return;
  renderImplementSettings(g);
  const metric = isMetric();
  for (const [k, v] of [['h', g.antennaHeight], ['r', g.antennaRight], ['b', g.antennaBehindHitch]]) {
    const e = ia[k];
    e.m.parentElement.hidden = !metric;
    e.ft.parentElement.hidden = metric;
    if (!Number.isFinite(v)) continue;
    if (metric) { if (document.activeElement !== e.m) e.m.value = Math.round(v * 1000) / 1000; }
    else if (document.activeElement !== e.ft && document.activeElement !== e.inch) {
      const f = iaMetresToFeetInches(v); e.ft.value = f.ft; e.inch.value = f.inch;
    }
  }
  document.getElementById('tc-ia-bbox').hidden = !g.towBetween && !g.trailed;
  document.getElementById('tc-ia-b-hint').textContent = g.towBetween
    ? tr('A tow-between tool: from the tool\'s hitch on the cart back to the antenna, along the tool\'s centre line. With the cart\'s length (Tool › Hitch) it places the cart and the tool.')
    : tr('A trailed tool: from its hitch pin back to the antenna, along its centre line. Steering for the implement needs it.');
}
document.getElementById('nio-impl-zero').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const g = statusBar && statusBar.implementGps;
  // not while the zero by turning round is under way: its end would put its own zero over this one
  if (!iHoldControl || !g || g.turnStep || !Number.isFinite(g.rollRaw)) return;
  // the roll it reads now is "level": as the host uses it (turned round if set), before the zero
  cfgSend('conn.implementGpsRollZero', (g.rollInvert ? -g.rollRaw : g.rollRaw).toFixed(2));
});
// The roll zero by turning round (ImplementGpsService.RollZeroTurn) has its own card (#rollturn, below): this button
// opens it, any screen (one that only looks sees the checks and the turn too).
document.getElementById('nio-impl-turn').addEventListener('pointerdown', e => { e.stopPropagation(); openRollTurn(); });
// The button's words and the hint under it, for each step. With one antenna (no antennas' heading on the last fix, the
// checks' RT_BYDRIVE bit) the hints say to drive the last 3 m straight onto the spot: that drive gives each way's heading.
function implGpsTurnTexts(g) {
  const num = (v, d) => Number.isFinite(v) ? v.toFixed(d) : '—';
  const left = Math.ceil(g.turnLeft || 0);
  const one = ((g.turnChecks || 0) & RT_BYDRIVE) !== 0;
  switch (g.turnStep) {
    case 1: return { button: tr('Measuring the first way… {s} s', { s: left }),
      hint: tr('Keep still. The implement\'s GPS must stay RTK fixed.') };
    case 2: return { button: tr('Turned round: measure the second way'),
      hint: one
        ? tr('First way: roll {r}° as sent. Turn round and drive the last 3 m straight forwards onto the same spot until the turn and the spot are green, stand still and press.', { r: num(g.turnFirst, 2) })
        : tr('First way: roll {r}° as sent. Turn round on the same spot until the turn and the spot are green, stand still and press.', { r: num(g.turnFirst, 2) }) };
    case 3: return { button: tr('Measuring the second way… {s} s', { s: left }),
      hint: tr('Keep still. First way: roll {r}° as sent.', { r: num(g.turnFirst, 2) }) };
    default: return { button: tr('Zero by turning round'),
      hint: tr('No level ground: lift the implement and stand still with the checks above green, then press. Turn it round on the same spot, stand still and press again. The roll is averaged 10 s each way and the zero is the mean of the two ways, so the ground\'s own roll cancels.')
        + (one ? ' ' + tr('With one antenna, drive the last 3 m straight forwards onto the spot each way: that drive gives the heading, and the IMU shows the implement did not turn.') : '') };
  }
}
// ---- The implement's roll zero by turning round: its own card (fork only; a tester asked for one, 8 Dec 2026: with no
// marks on the ground he could not tell he was turned round within 5°). A sub-panel of Network IO with no scrim, so the
// map shows while the implement is turned round: the checks every fix of a way must pass, then the turn and the spot
// against the first way as they are made (the Status frame's implementGps.turn*, RollTurnZero.Checks), one
// button for both ways and Cancel. The host runs it; the limits are the host's (it sends whether each is met). ----
const RT_HEARD = 1, RT_RTK = 2, RT_HEADING = 4, RT_STILL = 8, RT_ROUND = 16, RT_SPOT = 32, RT_ROLL = 64, RT_BYDRIVE = 128;
const RT_BAR_DEG = 20;   // the bar's half width: 20° either side of turned round exactly
const rtPanel = document.getElementById('rollturn');
function openRollTurn() { lnOpen('rollturn', 'ln-network', () => renderRollTurn(statusBar)); }
document.getElementById('rt-back').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('networkio', 'ln-network', renderNetworkIo); });
document.getElementById('rt-x').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
document.getElementById('rt-go').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const g = statusBar && statusBar.implementGps;
  if (!iHoldControl || !g) return;
  if (g.turnStep === 0) transport.send('implGps.rollZeroTurn|start');
  else if (g.turnStep === 2) transport.send('implGps.rollZeroTurn|second');
});
document.getElementById('rt-cancel').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (iHoldControl) transport.send('implGps.rollZeroTurn|cancel');
});
function renderRollTurn(s) {
  const g = s && s.implementGps, step = g ? g.turnStep || 0 : 0;
  const set = (id, text) => { document.getElementById(id).textContent = text; };
  const turn = g ? implGpsTurnTexts(g) : null;
  set('rt-step', !g ? tr('Implement GPS is off: switch it on in Network IO.')
    : !g.listening ? tr('Port 9990 not open')
    : [tr('Not started'), tr('Measuring the first way'), tr('First way measured: turn round'), tr('Measuring the second way')][step] || '');
  drawRollTurnBox('rt-', g && {
    checks: g.turnChecks || 0, off: g.turnOff, across: g.turnAcross, along: g.turnAlong,
    notHeard: tr('The implement\'s GPS is not heard'),
    spot: (a, l) => tr('From the first spot: {a} cm across (15 at most), {l} m along (5 at most)', { a: rtCm(a), l: rtM(l) }),
    maxAlong: 5, wheels: null,   // RollTurnZero.MaxApartAlongM; its point on the centre line, no wheels drawn
    toSpot: (along, across) => tr('The first spot: {along}, {across}', { along, across }),
  });
  // one button for both ways; Cancel while it is under way
  const go = document.getElementById('rt-go');
  go.textContent = turn ? turn.button : tr('Zero by turning round');
  go.classList.toggle('disabled', !iHoldControl || !g || step === 1 || step === 3);
  const cancel = document.getElementById('rt-cancel');
  cancel.hidden = !step;
  cancel.classList.toggle('disabled', !iHoldControl);
  set('rt-hint', turn ? turn.hint : '');
  set('rt-zero', g ? tr('Roll zero in use: {z}°', { z: Number.isFinite(g.rollZero) ? g.rollZero.toFixed(2) : '—' }) : '');
}
// The spot in a top view (fork only; Renato, 22 Dec 2026: the turn has its bar, the spot had only numbers). The view is
// the driver's own: up is where the vehicle points now. The first way's spot is drawn where it lies from the point
// compared (a tractor's rear axle, an implement's centre line), with the room the host takes as the same spot round it
// (RollTurnZero.MaxApartAcrossM either side and the rule's along) and a tractor's wheel marks at its track, all turned as
// the first way lies against the vehicle now. off, across and along as the box's (across and along in the first way's
// frame, + right and + ahead); maxAlong the rule's along; wheels a tractor's ({ track, wheelbase, nose, w, d, fw, fd },
// metres: the nose ahead of the rear axle, the rear tyres w by d, the front ones fw by fd) or null. The view frames the
// vehicle, a tractor from behind its rear tyres to its nose, and the spot with its room and marks: the point compared is
// drawn at cy, below the middle when the tractor's length asks for it. Zoomed in steps (past the widest, the vehicle
// stays in the view and the spot is drawn at the edge it lies beyond); grid lines 1, 5 or 10 m apart. Null when a
// number is missing.
const RT_VIEW_W = 300, RT_VIEW_H = 240, RT_SAME_ACROSS = 0.15;   // RollTurnZero.MaxApartAcrossM
// a distance in the spot's row, whole centimetres or metres to a decimal ('—' with none)
const rtCm = m => Number.isFinite(m) ? Math.round(Math.abs(m) * 100) : '—', rtM = m => Number.isFinite(m) ? Math.abs(m).toFixed(1) : '—';
function rollTurnSpotView(off, across, along, maxAlong, wheels) {
  if (![off, across, along, maxAlong].every(Number.isFinite)) return null;
  const r = off * Math.PI / 180, sin = Math.sin(r), cos = Math.cos(r);
  // turned round, the vehicle's ahead is the first way's back turned by off (+ clockwise), its right the first way's left
  const ahead = across * sin + along * cos, right = across * cos - along * sin;
  const halfW = RT_VIEW_W / 2, halfH = RT_VIEW_H / 2, edge = 0.15;
  const sideRoom = wheels ? wheels.track / 2 + wheels.w + 0.3 : RT_SAME_ACROSS + 0.3;
  // what must show along, metres ahead of the point compared: the vehicle, and the spot with its room and its marks
  const back = (wheels ? wheels.d / 2 : 0.5) + edge, front = (wheels ? wheels.nose : 2) + edge;
  const room = Math.max(maxAlong, wheels ? wheels.d / 2 : 0) + edge;
  const lo = Math.min(-back, ahead - room), hi = Math.max(front, ahead + room);
  const steps = maxAlong > 2 ? [8, 15, 30, 60] : [2.75, 4, 6, 10, 15, 30];
  let half = 0, mid = (lo + hi) / 2;
  for (const h of steps) {
    if (hi - lo <= 2 * h && (Math.abs(right) + sideRoom) * halfH / h <= halfW * 0.95) { half = h; break; }
  }
  if (!half) {   // past the widest: the vehicle kept in the view
    half = steps[steps.length - 1];
    mid = Math.max(front - half, Math.min(half - back, mid));
  }
  const ppm = halfH / half, cy = halfH + mid * ppm;
  return {
    ahead, right, ppm, half, grid: half <= 6 ? 1 : half <= 15 ? 5 : 10, cy,
    x: Math.max(0, Math.min(RT_VIEW_W, halfW + right * ppm)),
    y: Math.max(0, Math.min(RT_VIEW_H, cy - ahead * ppm)),
    turn: -off,   // the first way's lines on the screen, degrees clockwise: pointing right of turned round turns them left
  };
}
// The checks, the turn and the spot of a roll zero by turning round (RollTurnZero.Checks and Live, the host's limits),
// drawn into the elements whose ids start with p: the implement's card ('rt-', above) and the steer wizard's Roll step
// ('wz-rt-', wzRenderRollTurn in js/wizards.js). t: the checks' bits, the heading from turned round (+ right) and the
// spot compared from the first way's, across and along (NaN before the first way), the words when nothing is heard and
// those of the spot; null hides the checks.
function drawRollTurnBox(p, t) {
  const el = id => document.getElementById(p + id);
  const set = (id, text) => { el(id).textContent = text; };
  const mark = (id, ok) => { const e = el(id); e.classList.toggle('rt-ok', !!ok); e.classList.toggle('rt-bad', !ok); };
  const c = t ? t.checks || 0 : 0;
  el('checks').hidden = !t;
  // the checks every fix of a way must pass, on the last fix heard
  const row = (id, bit, text) => { set(id, text); mark(id, c & bit); };
  if (t && !(c & RT_HEARD)) { row('c1', 0, t.notHeard); set('c2', ''); set('c3', ''); }
  else if (t) {
    // a fix with no roll in it is refused, RTK fixed or not (RollTurnZero.NoRoll): its row is red then too
    if ((c & RT_RTK) && !(c & RT_ROLL)) row('c1', 0, tr('RTK fixed, but no roll in its sentences'));
    else row('c1', RT_RTK, tr('RTK fixed'));
    // one antenna (RollTurnChecks.ByDrive): the heading is that of the last 3 m driven straight onto the spot, the
    // IMU's only showing it did not turn
    if (c & RT_BYDRIVE) row('c2', RT_HEADING, tr('One antenna: the last 3 m driven straight onto the spot, with the IMU\'s heading'));
    else row('c2', RT_HEADING, tr('The antennas\' heading ($PAOGI, a dual receiver)'));
    row('c3', RT_STILL, tr('Standing still'));
  }
  // the turn and the spot against the first way, once it is measured
  const off = t ? t.off : NaN;
  el('turnbox').hidden = !Number.isFinite(off);
  if (!Number.isFinite(off)) return;
  const turned = 180 - Math.abs(off), deg = Math.abs(off);
  set('turned', tr('Turned {n}°', { n: turned.toFixed(1) }));
  mark('turned', c & RT_ROUND);
  set('side', deg < 0.05 ? tr('Turned round exactly') : off > 0
    ? tr('Pointing {n}° right of turned round (5° at most)', { n: deg.toFixed(1) })
    : tr('Pointing {n}° left of turned round (5° at most)', { n: deg.toFixed(1) }));
  const pos = 50 + Math.max(-RT_BAR_DEG, Math.min(RT_BAR_DEG, off)) / RT_BAR_DEG * 50;
  const pin = el('pin');
  pin.style.left = pos.toFixed(1) + '%';
  pin.classList.toggle('rt-bad', !(c & RT_ROUND));
  set('spot', t.spot(t.across, t.along));
  mark('spot', c & RT_SPOT);
  // the spot in a top view, the vehicle pointing up (rollTurnSpotView), and where it lies in words
  const v = rollTurnSpotView(off, t.across, t.along, t.maxAlong, t.wheels || null);
  el('view').hidden = !v;
  if (!v) { set('dir', ''); return; }
  const cm = m => Math.round(Math.abs(m) * 100);
  const aheadText = Math.abs(v.ahead) < 1
    ? (v.ahead >= 0 ? tr('{n} cm ahead', { n: cm(v.ahead) }) : tr('{n} cm behind', { n: cm(v.ahead) }))
    : (v.ahead > 0 ? tr('{n} m ahead', { n: Math.abs(v.ahead).toFixed(1) }) : tr('{n} m behind', { n: Math.abs(v.ahead).toFixed(1) }));
  const sideText = cm(v.right) === 0 ? tr('centred') : v.right > 0 ? tr('{n} cm right', { n: cm(v.right) }) : tr('{n} cm left', { n: cm(v.right) });
  set('dir', t.toSpot(aheadText, sideText));
  const px = n => n.toFixed(1) + 'px';
  const place = (id, left, top, w, h) => {
    const s = el(id).style;
    s.left = px(left); s.top = px(top); s.width = px(Math.max(2, w)); s.height = px(Math.max(2, h));
  };
  const ppm = v.ppm, ok = !!(c & RT_SPOT), wh = t.wheels;
  const gpx = v.grid * ppm;
  const view = el('view').style;
  view.backgroundSize = px(gpx) + ' ' + px(gpx);
  view.backgroundPosition = px((RT_VIEW_W / 2) % gpx) + ' ' + px(v.cy % gpx);
  set('vscale', tr('Grid {n} m', { n: v.grid }));
  // the spot's room, turned as the first way lies, with the marks at the track (a tractor) and its middle
  const zw = 2 * RT_SAME_ACROSS * ppm, zh = 2 * t.maxAlong * ppm;
  place('vzone', v.x - zw / 2, v.y - zh / 2, zw, zh);
  el('vzone').style.transform = 'rotate(' + v.turn.toFixed(1) + 'deg)';
  for (const [id, side] of [['vm1', -1], ['vm2', 1]]) {
    el(id).hidden = !wh;
    if (wh) place(id, zw / 2 + side * wh.track / 2 * ppm - wh.w * ppm / 2, zh / 2 - wh.d * ppm / 2, wh.w * ppm, wh.d * ppm);
    mark(id, ok);
  }
  // the vehicle now, its point compared at cy: a tractor's body from behind its rear axle to its nose, with its rear and
  // front wheels; an implement's point and which way it points
  el('vveh').style.top = px(v.cy);
  el('vdot').style.top = px(v.cy - 5);
  for (const [id, side] of [['vw1', -1], ['vw2', 1]]) {
    el(id).hidden = !wh;
    if (wh) place(id, side * wh.track / 2 * ppm - wh.w * ppm / 2, -wh.d * ppm / 2, wh.w * ppm, wh.d * ppm);
  }
  for (const [id, side] of [['vf1', -1], ['vf2', 1]]) {
    el(id).hidden = !wh;
    if (wh) place(id, side * wh.track / 2 * ppm - wh.fw * ppm / 2, -(wh.wheelbase + wh.fd / 2) * ppm, wh.fw * ppm, wh.fd * ppm);
  }
  const bodyW = wh ? wh.track * 0.55 * ppm : 3, back = wh ? 0.5 : 0, front = wh ? wh.nose : 2;
  place('vbody', -bodyW / 2, -front * ppm, bodyW, (front + back) * ppm);
  mark('vdot', ok);
}
function implGpsFixName(q) {
  return q === 4 ? tr('RTK fixed') : q === 5 ? tr('RTK float') : q === 2 ? tr('DGPS') : q === 1 ? tr('GPS, no corrections') : tr('no fix');
}
// "4 cm right" / "12 cm left": across, + right of the model
function implGpsSide(m) {
  const cm = Math.round(Math.abs(m) * 100);
  return cm === 0 ? tr('0 cm') : m > 0 ? tr('{n} cm right', { n: cm }) : tr('{n} cm left', { n: cm });
}
// Why no implement is drawn: the host sends a short name (ImplementGpsLog.NoPoseName, and the three of the view),
// put into words here so they are translated.
function implGpsWhy(code) {
  switch (code) {
    case 'nothing_yet': return tr('Nothing heard on UDP 9990 yet');
    case 'silent': return tr('Nothing heard for 2 s');
    case 'wait_tractor': return tr('Waiting for the tractor\'s GPS');
    case 'no_tractor_fix': return tr('The tractor\'s GPS gives no position: nothing to put the implement beside');
    case 'tractor_fix_missing': return tr('The tractor\'s position of that instant is missing (its GPS is silent or late): not drawn beside an older one');
    case 'no_fix': return tr('The implement\'s receiver has no fix');
    case 'no_plane': return tr('No field plane yet (the tractor\'s GPS sets it)');
    case 'not_trailing': return tr('The tool is not a trailing or tow-between one: Tool › Type');
    case 'antenna_not_placed': return tr('A tow-between tool: set how far behind the tool\'s hitch the antenna is (below)');
    case 'chain_apart': return tr('The cart\'s length and the antenna\'s place behind the tool\'s hitch do not reach the antenna from the tractor\'s pin: check both measures');
    case 'antenna_on_pin': return tr('The antenna is too near the pin: check the tractor\'s hitch and the antenna');
    case 'not_rtk': return tr('The implement\'s receiver has no RTK (its corrections are not arriving): not drawn, its place is metres out');
    default: return code || '';
  }
}
function renderImplementGps(s) {
  const g = s.implementGps, on = !!g;
  const cb = document.getElementById('nio-impl-on');
  if (document.activeElement !== cb) cb.checked = on;
  document.getElementById('nio-impl').hidden = !on;
  const dot = document.getElementById('nio-impl-dot'), st = document.getElementById('nio-impl-status');
  dot.style.background = !on ? '#6b7280' : g.hasPose && g.fixQuality === 4 ? '#22c55e' : g.heard ? '#eab308' : '#ef4444';
  if (!on) return;
  st.textContent = !g.listening ? tr('Port 9990 not open')
    : !g.heard ? (g.workInput ? tr('Heard, with no position') : tr('Listening on UDP 9990'))
    : g.hasPose ? tr('Implement {side} of where the app expects it (not its distance from the line)', { side: implGpsSide(g.across) })
    : tr('Heard, not drawn');
  const why = document.getElementById('nio-impl-why');
  const whyText = g.error || (g.heard && !g.hasPose ? implGpsWhy(g.why) : '');
  why.hidden = !whyText;
  why.textContent = whyText;
  const num = (v, d) => Number.isFinite(v) ? v.toFixed(d) : '—';
  const lines = [];
  if (g.heard) {
    lines.push(tr('From {ip}: {sentence}, {rate} a second, {fix}, {sats} satellites, correction age {age} s', {
      ip: g.sender || '—', sentence: '$' + g.sentence, rate: num(g.rateHz, 0), fix: implGpsFixName(g.fixQuality), sats: g.sats, age: num(g.age, 1) }));
    const noTractor = g.why === 'no_tractor_fix' || g.why === 'tractor_fix_missing';
    if (noTractor) {
      if (Number.isFinite(g.timeDiffS)) lines.push(tr('The nearest tractor fix is {s} s away', { s: num(g.timeDiffS, 2) }));
    } else lines.push(g.paired ? tr('Same instant as the tractor\'s fix')
      : !Number.isFinite(g.timeDiffS) ? tr('The tractor\'s fix carries no time (the simulator): its latest one is used')
      : tr('Not the same instant as the tractor\'s fix ({s} s apart): the nearest one is used', { s: num(g.timeDiffS, 2) }));
    lines.push(Number.isFinite(g.rollRaw)
      ? tr('Implement roll {used}° (tractor {tractor}°); {raw}° as sent. Its own heading {h}°', {
        used: num(g.rollUsed, 1), tractor: num(tick && tick.roll, 1), raw: num(g.rollRaw, 1), h: num(g.receiverHeading, 1) })
      : tr('No roll sent by the implement\'s board. Its own heading {h}°', { h: num(g.receiverHeading, 1) }));
    lines.push(implGpsWorkLine(g));
    if (g.hasPose) {
      lines.push(tr('Working centre {side}, {along} cm ahead, {deg}° off the model\'s heading', {
        side: implGpsSide(g.across), along: Math.round(g.along * 100), deg: num(g.headingDiff, 1) }));
      if (Number.isFinite(g.receiverHeadingDiff))
        lines.push(tr('Its own heading against the line to the pin: {deg}°', { deg: num(g.receiverHeadingDiff, 1) }));
    }
  } else if (g.listening && g.workInput) {
    // the board's sentences come with no position in them: nothing to draw, and its WORK input is read all the same
    lines.push(tr('From {ip}: no position yet (its receiver sees no satellites, or has no antenna)', { ip: g.sender || '—' }));
    lines.push(implGpsWorkLine(g));
  } else if (g.listening) {
    lines.push(implGpsWhy(g.why) || tr('Nothing heard yet'));
    lines.push(tr('The board: Settings › Module role › Implement, on the tractor\'s network cable.'));
  }
  if (g.trailed) lines.push(tr('Pin to working centre {m} m (the tool\'s own measures)', { m: num(g.behindPin, 2) }));
  if (g.towBetween) lines.push(tr('Tool\'s hitch on the cart to working centre {m} m (the tool\'s own measures)', { m: num(g.behindPin, 2) }));
  if (g.refused > 0) lines.push(tr('{n} sentences refused (checksum, or not a position)', { n: g.refused }));
  if (g.otherSender) lines.push(tr('A second sender, {ip}, is not used ({n} positions): only one board in the Implement role', { ip: g.otherSender, n: g.fromOthers }));
  if (g.repeated > 0) lines.push(tr('{n} positions came twice and were taken once', { n: g.repeated }));
  if (g.lost > 0) lines.push(tr('{n} positions not written (too many a second, the app busy, or the disk)', { n: g.lost }));
  if (g.logFile) lines.push(tr('Written to {file} in the data folder ({n} rows)', { file: g.logFile, n: g.logRows }));
  document.getElementById('nio-impl-lines').textContent = lines.join('\n');
  renderImplementSteer(s, g);
  renderImplementSettings(g);
  document.getElementById('nio-impl-sections-line').textContent = implGpsSectionsLine(g);
}
// Where the sections and the painted area are placed: by the implement's own GPS, going back to the model's place, or the
// model's (with the option on, why: the host's ImplementSectionsWhy)
function implGpsSectionsLine(g) {
  const cm = Math.round(Math.abs(g.sectionsAcross || 0) * 100);
  const side = cm === 0 ? tr('on the model') : g.sectionsAcross > 0 ? tr('{n} cm right of the model', { n: cm })
    : tr('{n} cm left of the model', { n: cm });
  if (g.sectionsByGps) return tr('Sections and painting by its GPS: {side}', { side });
  // ticked and kept, and not used: only a trailed implement turns about the pin
  if (g.sectionsSet && !g.sectionsOn && !g.trailed && cm === 0) return tr('Not used: the tool is not a trailed one');
  const why = g.sectionsOn ? implGpsSectionsWhy(g.sectionsWhy) : '';
  if (cm > 0) return why ? tr('Sections going back to the model\'s place: {side}; {why}', { side, why })
    : tr('Sections going back to the model\'s place: {side}', { side });
  return why ? tr('Sections and painting by the model: {why}', { why }) : '';
}
// Why its GPS is not followed (ImplementSectionsWhy): 1 not heard, 2 no pose (its own line above says why), 3 a receiver
// not RTK fixed, 4 the tractor's fix on old corrections or held since RTK was lost, 5 not used, else no fix of both
// receivers at the same instant in the last second
function implGpsSectionsWhy(why) {
  switch (why) {
    case 1: return tr('no position from its GPS for 2 s');
    case 2: return tr('no pose of the implement');
    case 3: return tr('a receiver is not RTK fixed');
    case 4: return tr('the tractor\'s fix is on old corrections or held since RTK was lost');
    default: return tr('no fix of both receivers at the same instant in the last second');
  }
}
// Steering the tractor for the implement (phase 8; fork only): the switch, why it can't steer, and what it does now.
// The box always shows the host's choice, or the value just asked for while the host's answer is awaited (HOLD_TAP_MS,
// js/sim-bar.js). It kept the page's own value while it had the focus, and a tapped box keeps the focus: switched off
// it stayed ticked, and the next tap, meant to switch it on, sent "off" again and asked nothing.
const nioImplSteer = document.getElementById('nio-impl-steer');
let implSteerAsked = null;               // { on, at }: switching asked of the host, not answered yet
function implSteerAsk(on) {
  implSteerAsked = { on, at: performance.now() };
  transport.send('implementSteer.set|' + (on ? 1 : 0));
}
nioImplSteer.addEventListener('change', () => {
  const want = nioImplSteer.checked;
  nioImplSteer.checked = !want;          // the host's answer sets it (or the ask below, while it is awaited)
  nioImplSteer.blur();
  if (!iHoldControl) return;
  if (!want) { implSteerAsk(false); return; }
  const g = statusBar && statusBar.implementGps;
  const lines = [tr('AutoSteer will steer the tractor so the implement stays on the line. Every fault (the implement\'s GPS lost or not RTK, the tractor\'s roll lost, the steering not following, an error that keeps growing) takes AutoSteer off with the alarm.')];
  if (!g || !Number.isFinite(g.rollRaw)) lines.push(implSteerBorrowedText(g ? g.antennaHeight : NaN));
  if (!(config && config.display && config.display.elevationLogEnabled))
    lines.push(tr('Turn the Elevation Log on (File › App Settings): the ground map it builds lets the steering see side hills before the implement gets there.'));
  showConfirm(tr('Steer the tractor for the implement?'), lines.join('\n\n'), () => implSteerAsk(true));
});
// Tool › Type › Reset implement learning: asked first, and the host refuses it with AutoSteer on.
document.getElementById('tc-implreset-btn').addEventListener('click', () => {
  if (!iHoldControl) return;
  showConfirm(tr('Reset what this implement learned?'),
    tr('The steering forgets everything it learned for this tractor and this implement and starts again from the physics alone. This can\'t be undone. Other implements keep theirs. AutoSteer must be off.'),
    () => transport.send('implementSteer.reset'));
});
// What borrowing the tractor's roll can cost (BorrowedRoll.CostText on the host): the antenna's height times the roll's error.
function implSteerBorrowedText(h) {
  const height = Number.isFinite(h) && h > 0 ? h : 2;
  const cm = deg => Math.round(height * Math.sin(deg * Math.PI / 180) * 100);
  return tr('No roll sensor on the implement: the tractor\'s roll is borrowed. Wherever the implement\'s wheels stand on other ground than the tractor\'s (a terrace ridge, ridged ground, wheels spaced differently) its antenna, {h} m high, is placed {cm2} cm wrong for each 2° of roll difference and {cm5} cm for 5°.',
    { h: height.toFixed(1), cm2: cm(2), cm5: cm(5) });
}
function renderImplementSteer(s, g) {
  const st = s.implementSteer, on = !!st;
  const resetBox = document.getElementById('tc-implreset');
  if (resetBox) resetBox.hidden = !on;   // Tool › Type › Reset implement learning, only while it steers for the implement
  if (implSteerAsked && (implSteerAsked.on === on || performance.now() - implSteerAsked.at > HOLD_TAP_MS)) implSteerAsked = null;
  nioImplSteer.checked = implSteerAsked ? implSteerAsked.on : on;
  const dot = document.getElementById('nio-impl-steer-dot');
  dot.style.background = !on ? '#6b7280' : st.whyNot ? '#ef4444' : st.steering ? '#22c55e' : '#eab308';
  const why = document.getElementById('nio-impl-steer-why');
  const whyText = on && st.whyNot ? tr('Can\'t steer for the implement: {why}', { why: st.whyNot })
    : on && !st.tractorRoll ? tr('The tractor has no roll reading: AutoSteer will not engage for the implement.') : '';
  why.hidden = !whyText;
  why.textContent = whyText;
  const el = document.getElementById('nio-impl-steer-lines');
  el.hidden = !on || !!st.whyNot;
  if (el.hidden) return;
  const cm = v => Number.isFinite(v) ? implGpsSide(v) : '—';
  const mode = !st.mapUsed && !st.learningUsed ? tr('No map, no learning') : !st.mapUsed ? tr('No map')
    : !st.learningUsed ? tr('No learning yet') : tr('Full');
  const lines = [
    st.steering ? tr('Steering for the implement: {mode}', { mode }) : st.settled ? tr('Ready: engage AutoSteer on a line') : tr('Waiting for both GPS to settle'),
    // two distances from the line, each named: the light bar's big number is the tractor's
    tr('Distance from the line: implement {impl}, tractor {tractor}', {
      impl: cm(st.measured), tractor: tick && tick.guidanceActive ? cm(tick.crossTrackError) : '—' }),
    tr('Implement predicted at most {pred} from the line', { pred: cm(st.predicted) }),
    tr('Plan used {p} %, ground map trusted {m} %, learned gain {g}', {
      p: Math.round(st.confidence * 100), m: Math.round(st.mapTrust * 100), g: Number.isFinite(st.learnedGain) ? st.learnedGain.toFixed(2) : '—' }),
  ];
  if (st.rollBorrowed) lines.push(tr('Roll borrowed from the tractor\'s track (no roll sensor on the implement)'));
  el.textContent = lines.join('\n');
}
// The board's WORK input on its last sentence heard, with a position or without one (0 not known, 1 open, 2 closed to
// ground), and with the option on what it means for the sections (2 in work, 3 not in work)
function implGpsWorkLine(g) {
  const input = g.workInput === 2 ? tr('WORK input closed to ground') : g.workInput === 1 ? tr('WORK input open')
    : tr('WORK input not sent (an older firmware on the board)');
  return g.workUse === 2 ? tr('{input}: in work', { input }) : g.workUse === 3 ? tr('{input}: not in work', { input }) : input;
}

// The NTRIP session (NTRIP plan, Phase 4): a plain headline and what to do about it, the
// service in use with the switch, the last switch notice, the checks and the mode. state is
// NtripState (0 stopped, 1 connecting, 2 connected, 3 streaming, 4 waiting, 5 gave up),
// lastError NtripCategory (1 no network, 2 unreachable, 3 login, 4 mount point, 5 busy,
// 6 no corrections, 7 stream lost, 8 not understood; -1 none).
const NT_OPEN = 2, NT_STREAMING = 3, NT_WAITING = 4, NT_GAVE_UP = 5;
function ntripHeadline(s) {
  const ns = s.ntripSession;
  if (!s.ntripEnabled) return tr('Off');
  if (!ns || ns.state === 0) return s.ntripStatus || tr('Not Connected');
  if (ns.state === NT_STREAMING) return ns.usingFallback ? tr('Corrections arriving (fallback)') : tr('Corrections arriving');
  if (ns.state === 1) return tr('Connecting…');
  if (ns.state === NT_OPEN) return tr('Connected, waiting for corrections');
  if (ns.lastError < 0) return s.ntripStatus || tr('Not Connected');
  switch (ns.lastError) {
    case 3: return tr('Login refused');
    case 4: return tr('Mount point not found');
    case 5: return tr('Service is busy');
    case 2: return tr('Cannot reach the service');
    case 1: return tr('No network');
    case 6: return tr('Connected, but no corrections');
    case 7: return tr('Corrections stopped');
    default: return tr('Service not understood');
  }
}
function ntripAdvice(s) {
  const ns = s.ntripSession;
  if (!s.ntripEnabled || !ns || (ns.state !== NT_WAITING && ns.state !== NT_GAVE_UP)) return '';
  const again = ns.state === NT_WAITING ? ' ' + tr('Trying again in {n} s.', { n: Math.round(ns.retrySeconds) }) : '';
  switch (ns.lastError) {
    case 3: return tr('Check the user name and password.') + ' ' + tr('Some casters also answer like this when the mount point is wrong.') + again;
    case 4: return tr('Check the mount point. Capitals matter.') + again;
    case 5: return tr('The service is busy, starting up, or this login is already in use.') + again;
    case 2: return tr('Check the address and the internet connection.') + again;
    case 1: return tr('There is no network connection.') + again;
    case 6: return tr('Some services need the position: check that the GPS has one.') + again;
    case 7: return tr('The connection dropped.') + again;
    default: return tr('Check the address, port and mount point.') + again;
  }
}
// What works and what does not, in the order a connection is made.
function ntripChecks(s) {
  const ns = s.ntripSession, r = s.ntripRtcm, open = ns.state === NT_OPEN || ns.state === NT_STREAMING, err = ns.lastError;
  const newest = pred => r ? r.types.filter(x => pred(x.type)).reduce((m, x) => Math.min(m, x.last), Infinity) : Infinity;
  const obs = newest(rtcmIsObs), base = newest(t => t === 1005 || t === 1006), session = r ? r.sessionSeconds : 0;
  // Nothing yet is "still waiting" until the stream has run for a while; once there is one, it is late when it is old.
  const late = (age, soon, old) => Number.isFinite(age) ? age > old : session > soon;
  const c = (ok, bad, text) => ({ cls: ok ? 'ok' : bad ? 'bad' : 'wait', text });
  return [
    c(open, err === 1 || err === 2, open ? tr('Connected to the service') : err === 1 || err === 2 ? tr('Cannot connect to the service') : tr('Connecting to the service')),
    c(open, err === 3, open ? tr('Logged in') : err === 3 ? tr('Login refused') : tr('Login not checked yet')),
    c(open, err === 4, open ? tr('Mount point found') : err === 4 ? tr('Mount point not found') : tr('Mount point not checked yet')),
    c(obs <= 5, open && (err === 6 || err === 7 || late(obs, 10, 10)),
      obs <= 5 ? tr('Corrections arriving') : open && late(obs, 10, 10) ? tr('No corrections arriving') : tr('Waiting for corrections')),
    c(base <= 60, open && late(base, 30, 60),
      base <= 60 ? tr('Base station position received') : open && late(base, 30, 60) ? tr('No base station position') : tr('Waiting for the base station position')),
    c(Number.isFinite(s.age) && s.age <= 5 && open, open && Number.isFinite(s.age) && s.age > 5,
      Number.isFinite(s.age) ? tr('Correction age {n} s', { n: s.age.toFixed(0) }) : tr('Correction age unknown')),
  ];
}
// The one switch of the Network IO card, only with a fallback. It always asks first: RTK may be lost.
function renderNtripSwitch(s) {
  const ns = s.ntripSession, btn = document.getElementById('nio-svc-switch');
  btn.hidden = !(s.ntripEnabled && ns && ns.hasFallback);
  if (btn.hidden) return;
  btn.textContent = ns.usingFallback ? tr('Switch to main') : tr('Switch to fallback');
  btn.classList.toggle('disabled', !iHoldControl);
}
// The profile and the service in use, as one line: "Home · MOUNT@caster.example:2101".
const ntripWho = ns => [ns.profile, ns.service].filter(Boolean).join(' · ');
function renderNtripSession(s) {
  const ns = s.ntripSession, on = !!s.ntripEnabled && !!ns;
  const advice = document.getElementById('nio-ntrip-advice');
  advice.textContent = ntripAdvice(s);
  advice.hidden = !advice.textContent;

  // Which service is in use (only with a fallback); the switch itself is on the Network IO card.
  const svcText = document.getElementById('nio-svc-text');
  const who = on ? ntripWho(ns) : '';
  svcText.hidden = !(on && (ns.hasFallback || who));
  if (!svcText.hidden) svcText.textContent = (ns.hasFallback ? (ns.usingFallback ? tr('Using the fallback service') : tr('Using the main service')) + (who ? ': ' : '') : '') + who;
  const note = document.getElementById('nio-ntrip-notice');
  const text = ns && ns.mainIsBack && !ns.notice ? tr('The main service answers again.') : (ns ? ns.notice : '');
  note.hidden = !text;
  note.textContent = text;

  const box = document.getElementById('nio-checks');
  const showChecks = on && ns.state !== 0;
  box.hidden = !showChecks;
  if (showChecks) {
    const rows = ntripChecks(s);
    document.getElementById('nio-checks-sum').textContent = tr('Checks: {ok} of {n} fine', { ok: rows.filter(x => x.cls === 'ok').length, n: rows.length });
    if (box.open) document.getElementById('nio-checks-rows').replaceChildren(...rows.map(x => {
      const row = netEl('div', 'nio-chk-row ' + x.cls);
      row.append(netEl('span', 'mark', x.cls === 'ok' ? '✓' : x.cls === 'bad' ? '✕' : '…'), netEl('span', '', x.text));
      return row;
    }));
  }

  const mode = ns && ns.profilePerField ? 1 : 0;
  for (const b of document.querySelectorAll('#nio-mode .cfg-act')) {
    b.classList.toggle('active', +b.dataset.v === mode);
    b.classList.toggle('disabled', !iHoldControl);
  }
  document.getElementById('nio-mode-hint').textContent = mode
    ? tr('A loaded field uses its own profile. The fallback service is not used.')
    : tr('One profile is in use, with its fallback service. Loading a field changes nothing.');
}
document.getElementById('nio-checks').addEventListener('toggle', () => { if (statusBar) renderNtripSession(statusBar); });
document.getElementById('nio-svc-switch').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const ns = statusBar && statusBar.ntripSession;
  if (!iHoldControl || !ns) return;
  const toMain = ns.usingFallback;
  showConfirm(toMain ? tr('Switch to the main service') : tr('Switch to the fallback service'),
    tr('GPS may lose RTK and the position may shift a little.') + ' ' + (toMain ? tr('Switch to the main service?') : tr('Switch to the fallback service?')),
    () => {
      // The service may have changed while the question was open (an automatic switch): then there is nothing left to do.
      const now = statusBar && statusBar.ntripSession;
      if (now && now.usingFallback === toMain) transport.send('ntrip.switch|' + (toMain ? 'main' : 'fallback'));
    });
});
for (const b of document.querySelectorAll('#nio-mode .cfg-act'))
  b.addEventListener('pointerdown', e => { e.stopPropagation(); if (iHoldControl) cfgSend('conn.ntripProfilePerField', b.dataset.v); });


// NTRIP Settings — chain sub-panel of Network IO: the connection in detail, the mode, the options and the
// profiles. The Network IO card keeps only the first lines and the two buttons.
const ntsPanel = document.getElementById('ntripsettings');
function openNtripSettings() { lnOpen('ntripsettings', 'ln-network', renderNtripSettings); }
document.getElementById('nio-ntset').addEventListener('pointerdown', e => { e.stopPropagation(); openNtripSettings(); });
document.getElementById('nts-back').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('networkio', 'ln-network', renderNetworkIo); });
document.getElementById('nts-x').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
for (const cb of ntsPanel.querySelectorAll('.nio-chk'))
  cb.addEventListener('change', () => cfgSend(cb.dataset.key, cb.checked ? '1' : '0'));
function renderNtripSettings() {
  const s = statusBar; if (!s) return;
  document.getElementById('nts-dot').style.background = s.ntripConnected ? '#22c55e' : '#6b7280';
  document.getElementById('nts-status').textContent = ntripHeadline(s);
  renderNtripSession(s);
  renderNtripRtcm(s);
  const bc = document.getElementById('nio-rtcm-bc');
  if (document.activeElement !== bc) bc.checked = !!s.rtcmBroadcast;
  const nen = document.getElementById('nio-ntrip-on');
  nen.textContent = s.ntripEnabled ? tr('NTRIP active') : tr('NTRIP disabled');
  nen.style.borderColor = s.ntripEnabled ? '#22c55e' : '';
}
// Active connects the default profile (even when its auto-connect is off), Disabled drops the connection.
document.getElementById('nio-ntrip-on').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (statusBar) cfgSend('conn.ntripEnabled', statusBar.ntripEnabled ? '0' : '1');
});

// What the caster is sending (RTCM plan, Phase 5): the receiver's fix and correction age,
// a plain warning when the base position or the observations are missing, and the message
// types with how often each comes. The receiver can keep reporting RTK Fixed for minutes
// with no corrections arriving, so the age and these warnings are what show a problem.
const RTCM_SYSTEMS = ['GPS', 'GLONASS', 'Galileo', 'SBAS', 'QZSS', 'BeiDou', 'NavIC'];
const rtcmIsMsm = t => t >= 1071 && t <= 1137 && t % 10 >= 1 && t % 10 <= 7;
const rtcmIsObs = t => (t >= 1001 && t <= 1004) || (t >= 1009 && t <= 1012) || rtcmIsMsm(t);
function rtcmDescribe(t) {
  if (rtcmIsMsm(t)) return tr('{system} observations (MSM{n})', { system: RTCM_SYSTEMS[Math.floor((t - 1070) / 10)] || '?', n: t % 10 });
  if (t >= 1001 && t <= 1004) return tr('GPS observations (legacy)');
  if (t >= 1009 && t <= 1012) return tr('GLONASS observations (legacy)');
  if (t >= 4001 && t <= 4095) return tr('Proprietary');
  switch (t) {
    case 1005: return tr('Base position');
    case 1006: return tr('Base position and antenna height');
    case 1007: case 1008: return tr('Antenna descriptor');
    case 1013: return tr('System parameters');
    case 1019: return tr('GPS ephemeris');
    case 1020: return tr('GLONASS ephemeris');
    case 1033: return tr('Receiver and antenna descriptor');
    case 1042: return tr('BeiDou ephemeris');
    case 1044: return tr('QZSS ephemeris');
    case 1045: case 1046: return tr('Galileo ephemeris');
    case 1230: return tr('GLONASS code-phase biases');
    default: return '';
  }
}
// How far the base of the corrections is (System Data and the GPS card), or a dash while it is not known: no corrections
// heard, or the base has not said where it is. A virtual one is worked out by the network near the tractor, so it is
// said, as is one heard by radio.
function baseDistanceText(s) {
  const m = s.baseDistanceM;
  if (!Number.isFinite(m)) return '—';
  const far = m >= 1000, text = far ? fmtUnit(m / 1000, 'km', m < 100000 ? 1 : 0) : fmtUnit(m, 'm', 0);
  if (s.baseIsVirtual) return tr('{distance} (virtual)', { distance: text });
  return s.baseByRadio ? tr('{distance} (radio)', { distance: text }) : text;
}
// The one thing wrong with the stream that the operator should know about, or ''.
function ntripRtcmWarning(r) {
  if (r.unframed) return tr('This mount point does not send RTCM 3. Its data is forwarded as it comes.');
  const newest = pred => r.types.filter(x => pred(x.type)).reduce((m, x) => Math.min(m, x.last), Infinity);
  const base = newest(t => t === 1005 || t === 1006), obs = newest(rtcmIsObs);
  if (obs === Infinity) return r.sessionSeconds > 10 ? tr('No satellite observations from the caster.') : '';
  if (obs > 10) return tr('No satellite observations for {n} s.', { n: Math.round(obs) });
  if (base === Infinity) return r.sessionSeconds > 30 ? tr('No base position from the caster. The receiver cannot get RTK without it.') : '';
  if (base > 60) return tr('No base position received for {n} s.', { n: Math.round(base) });
  return '';
}
// The receiver's fix and the age of its corrections: the line of the Network IO card.
function renderNtripRx(s) {
  const r = s.ntripConnected ? s.ntripRtcm : null;
  const rx = document.getElementById('nio-ntrip-rx');
  rx.textContent = r ? tr('Receiver: {fix}, correction age {age} s', { fix: s.fixText || '—', age: Number.isFinite(s.age) ? s.age.toFixed(0) : '—' }) : '';
  rx.classList.toggle('nio-aged', !!r && s.age > 5);
}
function renderNtripRtcm(s) {
  const r = s.ntripConnected ? s.ntripRtcm : null;
  const warn = document.getElementById('nio-ntrip-warn');
  const box = document.getElementById('nio-rtcm');
  box.hidden = !r;
  const w = r ? ntripRtcmWarning(r) : '';
  warn.hidden = !w;
  warn.textContent = w;
  if (!r) return;
  document.getElementById('nio-rtcm-sum').textContent =
    tr('{n} messages, {bad} bad checksums, {r} replaced by newer', { n: r.messages.toLocaleString(), bad: r.checksumFailures, r: r.notSent });
  if (!box.open) return;   // the rows are only built while the table is showing
  const secs = v => Number.isFinite(v) ? (v < 10 ? v.toFixed(1) : Math.round(v)) + ' s' : '—';
  // Ephemerides come in bursts, so a mean spacing says nothing about them. A row is marked
  // late only where lateness matters: observations and the base position.
  const bursty = t => t === 1019 || t === 1020 || (t >= 1041 && t <= 1046);
  const late = x => rtcmIsObs(x.type) ? x.last > 5 : (x.type === 1005 || x.type === 1006) && x.last > 60;
  document.getElementById('nio-rtcm-rows').replaceChildren(...r.types.map(x => {
    const row = netEl('tr', late(x) ? 'stale' : '');
    row.append(netEl('td', 'num', x.type, true), netEl('td', '', rtcmDescribe(x.type)),
      netEl('td', 'num', bursty(x.type) ? '—' : secs(x.every), true), netEl('td', 'num', secs(x.last), true));
    return row;
  }));
}
document.getElementById('nio-rtcm').addEventListener('toggle', () => { if (statusBar) renderNtripRtcm(statusBar); });

// System Data — chain sub-panel of Network IO, opened from the GPS line's arrow. The AgIO /
// AgOpenGPS "System Data" forms in one card. Position, fix and speed are the values the
// status bar already has; the rest rides Status as systemData. Refreshed per Status frame
// (~2 Hz) while open.
const sdPanel = document.getElementById('systemdata');
const SD = {};
for (const id of ['lat', 'lon', 'e', 'n', 'alt', 'fix', 'sats', 'hdop', 'age', 'base', 'hz', 'missed', 'rej', 'joined', 'dropped', 'src', 'incomplete',
  'speed', 'roll', 'pitch', 'yaw', 'hdual', 'himu', 'hf2f', 'hused', 'sentences'])
  SD[id] = document.getElementById('sd-' + id);
document.getElementById('nio-gps-more').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('systemdata', 'ln-network', renderSystemData); });
document.getElementById('sd-back').addEventListener('pointerdown', e => { e.stopPropagation(); lnOpen('networkio', 'ln-network', renderNetworkIo); });
document.getElementById('sd-x').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
// The data quality sensors, as the host judged them in the last second: how each stream
// arrives (its rate; gaps: some never came; bursts: held back and delivered together) and
// whether the positions come in order. Red while the host calls it faulty. A new sensor
// gets its name and its finding's text here.
function dataStreamName(name) {
  switch (name) {
    case 'GPS positions': return tr('GPS positions');
    case 'GPS position times': return tr('GPS position times');
    case 'GPS position rate': return tr('GPS position rate');
    case 'GPS sentences': return tr('GPS sentences');
    case 'Steer module data (PGN 253)': return tr('Steer module (PGN 253)');
    case 'Machine module data (PGN 237)': return tr('Machine module (PGN 237)');
    case 'IMU data (PGN 211)': return tr('IMU (PGN 211)');
    case 'ISOBUS task controller data (PGN 240)': return tr('Task controller (PGN 240)');
    case 'Implement GPS positions': return tr('Implement GPS positions');
    case 'Implement GPS position times': return tr('Implement GPS position times');
    case 'Implement GPS position rate': return tr('Implement GPS position rate');
    case 'Implement GPS sentences': return tr('Implement GPS sentences');
    case 'Implement receiver': return tr('Implement receiver');
    default: return name;
  }
}
function dataStreamText(q) {
  const hz = v => v.toFixed(1);
  if (q.finding === 11) return tr('Not used');
  if (q.finding === 10) return tr('In use');
  if (q.finding === 9) return tr('{n} damaged in the last minute', { n: Math.round(q.amount) });
  if (q.finding === 8) return tr('Whole');
  if (q.finding === 7) return tr('{rate} Hz, {nominal} Hz expected', { rate: hz(q.rateHz), nominal: hz(q.nominalHz) });
  if (q.finding === 6) return hz(q.rateHz) + ' Hz';
  if (q.finding === 5) return tr('{n} out of order or repeated in the last minute', { n: Math.round(q.amount) });
  if (q.finding === 4) return tr('In order');
  if (q.finding === 3) return tr('{rate} Hz, in bursts', { rate: hz(q.rateHz) });
  if (q.finding === 2) return tr('{rate} of {nominal} Hz, {n}% missing', { rate: hz(q.rateHz), nominal: hz(q.nominalHz), n: Math.round(q.amount) });
  if (q.finding === 1) return hz(q.rateHz) + ' Hz';
  return '—';
}
let dataStreamsShown = '';
function renderDataStreams(streams) {
  // the implement's rows only while a board is heard: most rigs have none
  const rows = streams.filter(q => q.finding || !q.name.startsWith('Implement '))
    .map(q => [dataStreamName(q.name), dataStreamText(q), q.faulty]);
  const key = JSON.stringify(rows);
  if (key === dataStreamsShown) return;
  dataStreamsShown = key;
  const grid = document.getElementById('sd-streams');
  grid.textContent = '';
  for (const [name, text, faulty] of rows) {
    const row = document.createElement('div'); row.className = 'sd-row';
    const k = document.createElement('span'); k.className = 'sd-k'; k.textContent = name;
    const v = document.createElement('span'); v.className = 'sd-v' + (faulty ? ' sd-bad' : ''); v.textContent = text;
    v.setAttribute('translate', 'no');
    row.append(k, v); grid.append(row);
  }
}
function renderSystemData() {
  const s = statusBar; if (!s) return;
  const d = s.systemData, t = lastTick;
  const num = (v, dec, suffix) => Number.isFinite(v) ? v.toFixed(dec) + (suffix || '') : '—';
  const deg = v => Number.isFinite(v) ? (((v % 360) + 360) % 360).toFixed(1) + '°' : '—';
  const set = (el, text) => { if (el.textContent !== text) el.textContent = text; };
  set(SD.lat, num(s.lat, 7)); set(SD.lon, num(s.lon, 7));
  set(SD.e, t ? fmtUnit(t.e, 'm', 2) : '—'); set(SD.n, t ? fmtUnit(t.n, 'm', 2) : '—');
  set(SD.alt, Number.isFinite(s.altitude) ? fmtUnit(s.altitude, 'm', 1) : '—');
  set(SD.fix, s.fixText || '—');
  set(SD.sats, s.sats != null ? String(s.sats) : '—');
  set(SD.hdop, num(s.hdop, 2));
  set(SD.age, num(s.age, 1, ' s'));
  SD.age.classList.toggle('sd-bad', s.age > 5);
  set(SD.base, baseDistanceText(s));
  set(SD.speed, t ? toDisplayUnit(t.speed * 3.6, 'kmh').toFixed(1) + ' ' + unitLabel('kmh') : '—');
  set(SD.roll, tick && typeof tick.roll === 'number' ? tick.roll.toFixed(1) + '°' : '—');
  set(SD.hused, t ? deg(t.heading * 180 / Math.PI) : '—');
  // A real module is sending when a sentence came in the last few seconds; otherwise the
  // rate and counters describe an old session and read as "—".
  const live = !!d && d.sentences.some(x => x.type !== 'REJECTED' && x.age < 5);
  set(SD.hz, live ? num(d.rateHz, 1, ' Hz') : '—');
  set(SD.missed, d ? String(d.missed) : '—');
  // Why lines were refused: a bad checksum is a corrupted or mis-split line (look at the
  // bridge); an unknown sentence is one this build does not decode (look at the receiver's
  // output set).
  const rejParts = d && d.rejected ? [d.badChecksum ? tr('{n} checksum', { n: d.badChecksum }) : '',
    d.unknownSentence ? tr('{n} unknown', { n: d.unknownSentence }) : ''].filter(Boolean) : [];
  set(SD.rej, d ? String(d.rejected) + (rejParts.length ? ' (' + rejParts.join(', ') + ')' : '') : '—');
  set(SD.joined, d ? String(d.joinedLines) : '—');
  set(SD.dropped, d ? String(d.droppedBytes) : '—');
  set(SD.incomplete, d ? String(d.incompleteEpochs) : '—');
  set(SD.src, d && d.source ? d.source : '—');
  renderDataStreams(s.dataQuality || []);
  set(SD.pitch, d ? num(d.pitch, 1, '°') : '—');
  set(SD.yaw, d ? num(d.yawRate, 1, ' °/s') : '—');
  set(SD.hdual, d ? deg(d.dualHeading) : '—');
  set(SD.himu, d ? deg(d.imuHeading) : '—');
  set(SD.hf2f, d ? deg(d.fixToFixHeading) : '—');
  SD.hdual.classList.toggle('sd-bad', !!s.dualHeadingMissing);
  const ago = v => tr('{n} s ago', { n: v < 10 ? v.toFixed(1) : Math.round(v) });
  const rows = (d ? d.sentences : []).map(x => {
    const head = netEl('div', 'sd-senthead');
    head.append(x.type === 'REJECTED' ? netEl('span', '', tr('Not accepted', {}))
      : netEl('span', '', (x.type === 'INSPVAX' ? '#' : '$') + (x.type == null ? '' : x.type), true), netEl('span', '', ago(x.age)));
    const sent = netEl('div', 'sd-sent' + (x.age > 2 ? ' stale' : ''));
    sent.append(head, netEl('div', 'sd-senttext', x.text, true));
    return sent;
  });
  if (!rows.length) rows.push(netEl('div', 'sa-hint', s.gpsSentence === 'SIM' ? tr('The simulator is supplying the position; no sentence is being received.', {})
    : tr('No sentence has been received from the GPS module.', {})));
  // Leave the block alone while text in it is selected, so a sentence can be copied.
  const sel = window.getSelection && window.getSelection();
  if (!(sel && !sel.isCollapsed && SD.sentences.contains(sel.anchorNode))) SD.sentences.replaceChildren(...rows);
}

// NTRIP Profiles — chain sub-panel of Network IO.
// Chain model: opening REPLACES the parent (lnOpen closes everything else);
// Back reopens the parent fly-out (Network IO); Close → map.
let ntSelId = null;
function openNtripProfiles() { lnOpen('ntripprofiles', 'ln-network', renderNtripList); }
document.getElementById('nt-back').addEventListener('pointerdown', e => { e.stopPropagation(); openNtripSettings(); });
document.getElementById('nt-x').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
document.getElementById('nt-add').addEventListener('pointerdown', e => { e.stopPropagation(); openNtripEditor(null); });
document.getElementById('nt-edit').addEventListener('pointerdown', e => { e.stopPropagation(); const p = selectedNtProfile(); if (p) openNtripEditor(p); });
document.getElementById('nt-del').addEventListener('pointerdown', e => {
  e.stopPropagation(); const p = selectedNtProfile();
  if (p) showConfirm(tr('Delete NTRIP Profile'), tr("Delete NTRIP profile '{name}'?", { name: p.name }),
    () => { transport.send('ntrip.delete|' + p.id); ntSelId = null; });
});
document.getElementById('nt-default').addEventListener('pointerdown', e => {
  e.stopPropagation(); const p = selectedNtProfile(); if (p) transport.send('ntrip.setDefault|' + p.id);
});
let _ntripUseKey = '';
// The profile the client is connected with: by its name, which the host sends with the session.
function ntripProfileInUse(p) {
  const s = statusBar, ns = s && s.ntripSession;
  return !!(s && s.ntripEnabled && ns && ns.state !== 0 && ns.profile && ns.profile === p.name);
}
// Use: connect with the selected profile now. It asks first when a session is running: RTK may be lost.
document.getElementById('nt-use').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const p = selectedNtProfile(), s = statusBar;
  if (!p || !iHoldControl) return;
  if (!s || !s.ntripEnabled) { showToast(tr('NTRIP is disabled. Switch it on in NTRIP Settings first.')); return; }
  if (ntripProfileInUse(p)) return;
  const go = () => transport.send('ntrip.use|' + p.id);
  const ns = s.ntripSession;
  if (ns && ns.state !== 0) showConfirm(tr('Use this profile'), tr('GPS may lose RTK and the position may shift a little.') + ' ' + tr('Connect with {name}?', { name: p.name }), go);
  else go();
});
function selectedNtProfile() { return (ntripProfiles && ntripProfiles.profiles.find(p => p.id === ntSelId)) || null; }
function renderNtripList() {
  const list = document.getElementById('nt-list');
  list.innerHTML = '';
  const profs = ntripProfiles ? ntripProfiles.profiles : [];
  if (!profs.length) { list.innerHTML = '<div style="padding:18px;color:#8294ab;text-align:center">No profiles</div>'; return; }
  for (const p of profs) {
    const row = document.createElement('div');
    row.className = 'nio-ntrow' + (p.id === ntSelId ? ' sel' : '');
    row.innerHTML = '<div><div class="nt-name"></div><div class="nt-mount"></div></div>'
      + '<div class="nt-caster"></div><div class="nt-def">' + (p.isDefault ? '★' : '') + '</div>';
    row.querySelector('.nt-name').textContent = p.name;
    const inUse = ntripProfileInUse(p);
    row.querySelector('.nt-mount').textContent = p.mountPoint + (inUse ? ' · ' + tr('in use') : '');
    if (inUse) row.querySelector('.nt-name').style.color = '#22c55e';
    // With a fallback the column names both services; without one it is just the caster.
    const caster = row.querySelector('.nt-caster');
    const fbHost = p.fallback && p.fallback.host;
    for (const [label, host] of fbHost ? [[tr('Main:') + ' ', p.casterHost], [tr('FB:') + ' ', fbHost]] : [['', p.casterHost]]) {
      const line = document.createElement('div');
      line.textContent = label + host;
      line.title = line.textContent;
      caster.appendChild(line);
    }
    row.addEventListener('pointerdown', ev => { ev.stopPropagation(); ntSelId = p.id; renderNtripList(); });
    list.appendChild(row);
  }
}

// Edit NTRIP Profile — chain sub-panel of the profiles list. Opening REPLACES the list;
// Back reopens the list; Close → map; Save returns to the list. Client-side buffer.
let nteBuf = null, _nteTestActive = false, _nteTestWhich = '';   // which Test button ran: '' main, 'fb' fallback
function openNtripEditor(p) {
  nteBuf = p
    ? { id: p.id, associatedFields: (p.associatedFields || []).slice() }
    : { id: '', associatedFields: [] };
  document.getElementById('nte-title').textContent = p ? tr('Edit NTRIP Profile') : tr('New NTRIP Profile');
  document.getElementById('nte-name').value = p ? p.name : 'New Profile';
  document.getElementById('nte-host').value = p ? p.casterHost : '';
  document.getElementById('nte-port').value = p ? p.casterPort : 2101;
  document.getElementById('nte-mount').value = p ? p.mountPoint : '';
  document.getElementById('nte-user').value = p ? p.username : '';
  document.getElementById('nte-pass').value = p ? p.password : '';
  document.getElementById('nte-auto').checked = p ? !!p.autoConnect : true;
  document.getElementById('nte-default').checked = p ? !!p.isDefault : false;
  const fb = p && p.fallback;
  document.getElementById('nte-fb-host').value = fb ? fb.host : '';
  document.getElementById('nte-fb-port').value = fb ? fb.port : 2101;
  document.getElementById('nte-fb-mount').value = fb ? fb.mount : '';
  document.getElementById('nte-fb-user').value = fb ? fb.username : '';
  document.getElementById('nte-fb-pass').value = fb ? fb.password : '';
  document.getElementById('nte-fb-auto').checked = fb ? !!fb.autoSwitch : false;
  document.getElementById('nte-fb-after').value = fb ? fb.after : 2;
  document.getElementById('nte-teststatus').textContent = '';
  document.getElementById('nte-fb-teststatus').textContent = '';
  _nteTestActive = false;
  _nteTestWhich = '';
  lnOpen('ntripeditor', 'ln-network', renderNteFields);
}
document.getElementById('nte-back').addEventListener('pointerdown', e => { e.stopPropagation(); openNtripProfiles(); });
document.getElementById('nte-x').addEventListener('pointerdown', e => { e.stopPropagation(); lnCloseAll(); });
function renderNteFields() {
  const box = document.getElementById('nte-fields');
  box.innerHTML = '';
  const fields = ntripProfiles ? ntripProfiles.availableFields : [];
  if (!fields.length) { box.innerHTML = '<div style="color:#8294ab;padding:4px">No fields</div>'; return; }
  for (const f of fields) {
    const lbl = document.createElement('label');
    const cb = document.createElement('input'); cb.type = 'checkbox';
    cb.checked = nteBuf.associatedFields.includes(f);
    cb.addEventListener('change', () => {
      if (cb.checked) { if (!nteBuf.associatedFields.includes(f)) nteBuf.associatedFields.push(f); }
      else nteBuf.associatedFields = nteBuf.associatedFields.filter(x => x !== f);
    });
    lbl.appendChild(cb); lbl.appendChild(document.createTextNode(f));
    box.appendChild(lbl);
  }
}
// Find mount points — the host reads the caster's source table and sends it nearest first; a tap fills the
// Mount field of the main service or the fallback.
let _ntmFor = '';
function findMounts(fb) {
  const p = fb ? 'nte-fb-' : 'nte-';
  const host = document.getElementById(p + 'host').value.trim();
  const port = document.getElementById(p + 'port').value || '2101';
  const user = document.getElementById(p + 'user').value, pass = document.getElementById(p + 'pass').value;
  _ntmFor = fb ? 'fallback' : 'main';
  document.getElementById('ntm-filter').value = '';
  if (!host) {
    ntripMounts = { seq: 0, forService: _ntmFor, status: 'error:' + tr('Error: Caster host is required'), items: [] };
  } else {
    ntripMounts = { seq: ntripMounts.seq, forService: _ntmFor, status: 'loading', items: [] };
    // pass is the host's mask for a stored password; the id lets the host use that one (#397)
    transport.send('ntrip.mountpoints|' + [host, port, user, pass, (nteBuf && nteBuf.id) || '', fb ? '1' : '0'].join('\t'));
  }
  renderNtripMounts();
  openDialog('dlg-ntmounts');
}
function renderNtripMounts() {
  const card = document.getElementById('dlg-ntmounts');
  if (!card.classList.contains('open') || ntripMounts.forService !== _ntmFor) return;
  const loading = ntripMounts.status === 'loading';
  const filter = document.getElementById('ntm-filter').value.trim().toLowerCase();
  const items = ntripMounts.items.filter(m => !filter || (m.mount + ' ' + m.name + ' ' + m.country).toLowerCase().includes(filter));
  const MAX_ROWS = 200;   // a big network has over a thousand: the nearest first, the rest through the search
  const shown = items.slice(0, MAX_ROWS);
  const partial = ntripMounts.status === 'partial';   // the list is shown all the same
  const count = items.length > MAX_ROWS ? tr('{n} mount points, showing {m}. Search to narrow it down.', { n: items.length, m: MAX_ROWS })
    : tr('{n} mount points', { n: items.length });
  document.getElementById('ntm-status').textContent = loading ? tr('Loading...')
    : partial ? count + ' ' + tr('Only part of the list arrived.')
    : ntripMounts.status.startsWith('error:') ? ntripMounts.status.slice(6)   // the caster's own reason, as the host worded it
    : count;
  const list = document.getElementById('ntm-list');
  list.innerHTML = '';
  for (const m of shown) {
    const row = document.createElement('button');
    row.className = 'ntm-row';
    const km = Number.isFinite(m.km) ? (m.km < 10 ? m.km.toFixed(1) : Math.round(m.km)) + ' km' : '';
    row.innerHTML = '<span class="ntm-top"><span class="ntm-mount" translate="no"></span><span class="ntm-km" translate="no"></span></span><span class="ntm-sub"></span>';
    row.querySelector('.ntm-mount').textContent = m.mount;
    row.querySelector('.ntm-km').textContent = km;
    row.querySelector('.ntm-sub').textContent = [m.name, m.format, m.systems, m.country, m.needsPosition ? tr('needs your position') : ''].filter(Boolean).join(' · ');
    row.addEventListener('pointerdown', e => {
      e.stopPropagation();
      document.getElementById(_ntmFor === 'fallback' ? 'nte-fb-mount' : 'nte-mount').value = m.mount;
      closeNtripMounts();
    });
    list.appendChild(row);
  }
}
document.getElementById('ntm-filter').addEventListener('input', renderNtripMounts);
// Closing the list also tells the host to drop it: it is not kept, and a client that connects later is not sent it.
function closeNtripMounts() { closeDialog(); transport.send('ntrip.mountpoints.clear'); }
document.getElementById('ntm-close').addEventListener('pointerdown', e => { e.stopPropagation(); closeNtripMounts(); });
document.getElementById('nte-find').addEventListener('pointerdown', e => { e.stopPropagation(); findMounts(false); });
document.getElementById('nte-fb-find').addEventListener('pointerdown', e => { e.stopPropagation(); findMounts(true); });
document.getElementById('nte-test').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const host = document.getElementById('nte-host').value.trim();
  const port = document.getElementById('nte-port').value || '2101';
  const mount = document.getElementById('nte-mount').value.trim();
  const user = document.getElementById('nte-user').value, pass = document.getElementById('nte-pass').value;
  const st = document.getElementById('nte-teststatus');
  if (!host) { st.textContent = tr('Error: Caster host is required'); return; }
  if (!mount) { st.textContent = tr('Error: Mount point is required'); return; }
  _nteTestActive = true;
  _nteTestWhich = '';
  for (const id of ['nte-teststatus', 'nte-fb-teststatus']) document.getElementById(id).textContent = '';
  st.textContent = tr('Testing connection...');
  // pass is the host's mask for a stored password; the id lets the host use that one (#397)
  transport.send('ntrip.test|' + [host, port, mount, user, pass, (nteBuf && nteBuf.id) || '', '0'].join('\t'));
});
document.getElementById('nte-fb-test').addEventListener('pointerdown', e => {
  e.stopPropagation();
  const host = document.getElementById('nte-fb-host').value.trim();
  const port = document.getElementById('nte-fb-port').value || '2101';
  const mount = document.getElementById('nte-fb-mount').value.trim();
  const user = document.getElementById('nte-fb-user').value, pass = document.getElementById('nte-fb-pass').value;
  const st = document.getElementById('nte-fb-teststatus');
  if (!host) { st.textContent = tr('Error: Caster host is required'); return; }
  if (!mount) { st.textContent = tr('Error: Mount point is required'); return; }
  _nteTestActive = true;
  _nteTestWhich = 'fb';
  for (const id of ['nte-teststatus', 'nte-fb-teststatus']) document.getElementById(id).textContent = '';
  st.textContent = tr('Testing connection...');
  transport.send('ntrip.test|' + [host, port, mount, user, pass, (nteBuf && nteBuf.id) || '', '1'].join('\t'));
});
document.getElementById('nte-save').addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (!nteBuf) return;
  const fields = [
    nteBuf.id || '',
    document.getElementById('nte-name').value.trim(),
    document.getElementById('nte-host').value.trim(),
    document.getElementById('nte-port').value || '2101',
    document.getElementById('nte-mount').value.trim(),
    document.getElementById('nte-user').value,
    document.getElementById('nte-pass').value,
    document.getElementById('nte-auto').checked ? '1' : '0',
    document.getElementById('nte-default').checked ? '1' : '0',
    nteBuf.associatedFields.join(','),
    // The fallback service; no host means none (the host removes it).
    document.getElementById('nte-fb-host').value.trim() ? '1' : '0',
    document.getElementById('nte-fb-host').value.trim(),
    document.getElementById('nte-fb-port').value || '2101',
    document.getElementById('nte-fb-mount').value.trim(),
    document.getElementById('nte-fb-user').value,
    document.getElementById('nte-fb-pass').value,
    document.getElementById('nte-fb-auto').checked ? '1' : '0',
    document.getElementById('nte-fb-after').value || '2',
  ];
  transport.send('ntrip.save|' + fields.join('\t'));
  openNtripProfiles(); // back to the list
});

// The roll and work-input settings live in Tool › Implement GPS; drawn from the same numbers as the status above.
function renderImplementSettings(g) {
  const num = (v, d) => Number.isFinite(v) ? v.toFixed(d) : '—';
  const inv = document.getElementById('nio-impl-inv');
  if (document.activeElement !== inv) inv.checked = !!g.rollInvert;
  const levelZero = document.getElementById('nio-impl-zero');
  levelZero.textContent = tr('Zero roll (on level ground)') + (Math.abs(g.rollZero) > 0.005 ? ' · ' + num(g.rollZero, 1) + '°' : '');
  levelZero.classList.toggle('disabled', !iHoldControl || !!g.turnStep);
  // the card's button: where it is, while it is under way
  document.getElementById('nio-impl-turnhint').textContent = g.turnStep ? implGpsTurnTexts(g).button
    : tr('No level ground: the card measures the roll one way and turned round on the same spot, and shows the turn as you make it.');
  const work = document.getElementById('nio-impl-work');
  if (document.activeElement !== work) work.checked = g.workUse !== 0;
  const ww = document.getElementById('nio-impl-workwarn');
  const wwText = g.workUse === 1 ? tr('Work switch is Off in Tool › Switches: nothing follows the input yet.')
    : g.workUse === 4 ? (g.heard ? tr('This board\'s firmware does not send its WORK input: read as not in work. Update the board.')
      : tr('The board is not heard: its WORK input reads as not in work.'))
    : '';
  ww.hidden = !wwText;
  ww.textContent = wwText;
}
