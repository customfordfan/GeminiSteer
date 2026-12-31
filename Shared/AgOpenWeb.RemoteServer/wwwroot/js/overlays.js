// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Per-frame DOM overlays: tool and pose, light bar text, tram lights, pass and headland HUDs, status bar, GPS and field cards, simulator / section / bottom / right nav state, U-turn indicator.

// Section display palette by ColorCode.
const SECTION_COLORS = [
  'rgba(242,51,51,0.85)',  // 0 off          (red)
  'rgba(247,247,0,0.9)',   // 1 manual on    (yellow)
  'rgba(0,242,0,0.85)',    // 2 auto on      (green)
  'rgba(0,222,222,0.85)',  // 3 turning off  (cyan)
  'rgba(255,165,0,0.9)',   // 4 turning on   (orange)
  'rgba(150,150,150,0.5)', // 5 auto off     (gray)
];
// Tool/section footprint: each section is a bar from its left to right edge,
// perpendicular to the tool heading, green when on / grey when off. Section
// spans come from the Scene (static layout); the tool pose comes from the Tick.
// Transform matches SectionControlService.GetSectionWorldPosition:
//   edge = (toolE,toolN) + (sin,cos)(toolHeading + π/2) * span.
// Dead-reckon the tool pose between ticks (same scheme as renderPose for the
// vehicle), so the footprint glides with the tractor instead of snapping to each
// 10 Hz tick. Extrapolate along the tool heading at the reported speed.
function renderTool() {
  const s = sample();
  if (!s || !s.b.tool) return null;
  const pt = s.a.tool || s.b.tool, qt = s.b.tool, f = s.f;
  return {
    e: pt.e + (qt.e - pt.e) * f,
    n: pt.n + (qt.n - pt.n) * f,
    heading: lerpAngle(pt.heading, qt.heading, f),
  };
}
// The implement as drawn (fork only): where its own GPS puts it. The model's implement follows the tractor's pin and
// never slides; with the implement's GPS heard, RTK fixed and paired with the tractor (the Tick's `implementPose`,
// ready 1, under 2 s old) the picture, its hitch line and, when the sections follow that GPS, the section strip are
// drawn at its real working centre and heading, which the Tick gives against the model's. Everything else keeps the
// model's (renderTool): the guidance, the recorded points, the guards. When the GPS comes or goes the drawing eases
// between the two over IMPL_SHOWN_EASE_S instead of jumping a few centimetres at once. A tool that is not trailing has
// no real pose, so it is drawn as before.
const IMPL_SHOWN_EASE_S = 0.4;
let implShownBlend = 0, implShownAt = 0, implShownLast = null; // the last real pose, which the drawing eases away from
function implShownStep(want, nowMs) {
  const dt = implShownAt ? Math.max(0, Math.min(1, (nowMs - implShownAt) / 1000)) : 0;
  implShownAt = nowMs;
  implShownBlend = want ? Math.min(1, implShownBlend + dt / IMPL_SHOWN_EASE_S) : Math.max(0, implShownBlend - dt / IMPL_SHOWN_EASE_S);
  return implShownBlend;
}
// The model's tool pose t moved k (0 to 1) of the way to the real one the Tick's pose ip gives.
function implRealPose(t, ip, k) {
  const hs = Math.sin(t.heading), hc = Math.cos(t.heading);
  return { e: t.e + (hc * ip.across + hs * ip.along) * k, n: t.n + (-hs * ip.across + hc * ip.along) * k,
           heading: t.heading + ip.headingDiff * k * Math.PI / 180 };
}
function renderToolShown() {
  const t = renderTool();
  if (!t) return t;
  const ip = tick && tick.implementPose;
  const want = !!(ip && ip.ready === 1 && ip.age < 2 && (t.e || t.n) && Number.isFinite(ip.across) && Number.isFinite(ip.along)
    && Number.isFinite(ip.headingDiff));
  if (want) implShownLast = { across: ip.across, along: ip.along, headingDiff: ip.headingDiff };
  const k = implShownStep(want, performance.now());
  return k > 0 && implShownLast ? implRealPose(t, implShownLast, k) : t;
}
// Pure Pursuit goal point (#95), interpolated on the same playback timeline as the pose so
// it slides with the vehicle instead of stepping at the Tick rate. Hidden as soon as the
// newest Tick has no goal (track deselected / contour).
function renderGoal() {
  if (!tick || !tick.goal) return null;
  const s = sample();
  if (!s || !s.b.goal) return tick.goal;
  const a = s.a.goal || s.b.goal, b = s.b.goal, f = s.f;
  return { e: a.e + (b.e - a.e) * f, n: a.n + (b.n - a.n) * f };
}
// Shortest-path angular lerp (radians).
function lerpAngle(a, b, f) {
  let d = b - a; d -= 2 * Math.PI * Math.round(d / (2 * Math.PI));
  return a + d * f;
}
// Pick the two buffered poses bracketing the playback head (RENDER_DELAY in the PAST)
// and the fraction between them. The playhead runs on the HOST timeline (client clock
// − clockOffset), so its position relative to the poses' host build-times is jitter-free —
// WiFi arrival jitter only changes WHICH poses are buffered, never the interp rate (that
// rate-warp was the "wiggle"). A 2-pose buffer judders once RENDER_DELAY > the pose
// interval (playhead falls off the old end → clamps); the multi-pose buffer always has a
// bracketing pair. Returns { a, b, f } or null; holds oldest/newest outside the buffer.
function sample() {
  const m = poseBuf.length;
  if (m === 0) return null;
  if (m === 1) return { a: poseBuf[0], b: poseBuf[0], f: 1 };
  const useHost = clockOffset !== null && typeof poseBuf[m - 1].hostT === 'number';
  const key = useHost ? 'hostT' : 't';
  const playhead = useHost
    ? performance.now() - clockOffset - RENDER_DELAY
    : performance.now() - RENDER_DELAY; // legacy receipt timeline (host sent no timestamp)
  if (playhead <= poseBuf[0][key]) return { a: poseBuf[0], b: poseBuf[0], f: 0 };
  const nw = poseBuf[m - 1];
  if (playhead >= nw[key]) {
    // Buffer underrun (WiFi spike / late pose): EXTRAPOLATE the last segment's velocity
    // forward (f>1 → renderPose/renderTool extend prev→nw linearly) instead of HOLDING,
    // which would freeze a frame → stutter. Capped at EXTRAP_CAP_MS so a real dropout
    // settles to a hold rather than flying off.
    const prev = poseBuf[m - 2];
    const span = nw[key] - prev[key];
    if (span <= 0) return { a: nw, b: nw, f: 1 };
    const over = Math.min(playhead - nw[key], EXTRAP_CAP_MS);
    return { a: prev, b: nw, f: 1 + over / span };
  }
  for (let i = 0; i < m - 1; i++) {
    const a = poseBuf[i], b = poseBuf[i + 1];
    if (playhead >= a[key] && playhead < b[key]) {
      const span = b[key] - a[key];
      return { a, b, f: span > 0 ? (playhead - a[key]) / span : 1 };
    }
  }
  return { a: nw, b: nw, f: 1 };
}
function renderPose() {
  const s = sample();
  if (!s) return null;
  return {
    e: s.a.e + (s.b.e - s.a.e) * s.f,
    n: s.a.n + (s.b.n - s.a.n) * s.f,
    heading: lerpAngle(s.a.heading, s.b.heading, s.f),
    speed: s.b.speed,
  };
}
// Cross-track error as "12 cm R" / "5 in R" (R = right of line, +xte). Centimetres
// (inches in imperial) so the magnitude reads at a glance; the lightbar carries the
// live feel.
function xteText(xte) {
  if (xte == null) return '—';
  const side = xte > 0.005 ? 'R' : xte < -0.005 ? 'L' : '·';
  return `${fmtUnit(Math.abs(xte) * 100, 'cm', 0)} ${side}`;
}

// Lightbar readout text → DOM overlay (the LED strip itself is drawn by lightbarSk).
// Updated every frame from the latest tick; hidden when guidance is off.
const lbEl = document.getElementById('lb');
// Arrow + text as two spans, so the arrow can take the colour of the lit cells.
const lbCore = lbEl.appendChild(document.createElement('span'));
lbCore.className = 'lb-core';
const lbArrow = lbCore.appendChild(document.createElement('span'));
const lbText = lbCore.appendChild(document.createElement('span'));
// Light bar style: AgOpenGPS's small yellow figure, a slow average of the error that shows
// while it stays under 15 cm, labelled "avg" (T, 10 Dec 2026: it read as a second distance).
// Beside the distance, not under it: the pass HUD is there.
const lbAvg = lbCore.appendChild(document.createElement('span'));
lbAvg.className = 'lb-avg';
// The widest readout (three digits and the average), so the cells keep their place (#479).
const lbProbe = lbEl.appendChild(document.createElement('div'));
lbProbe.className = 'lb-probe';
const lbProbeCore = lbProbe.appendChild(document.createElement('span'));
const lbProbeAvg = lbProbe.appendChild(document.createElement('span'));
lbProbeAvg.className = 'lb-avg';
let lbProbeKey = '', lbProbeHalfW = 0;
let lbAvgTick = null, lbAvgM = 0.15;
let lbHalfW = 0; // from the centre to the readout's right end (average included), for the cells
let lbCy = 70, steerCy = 84; // screen y of the readout row's and the steer bar slot's centres
let lbSteerH = -1;
const lbSteer = document.getElementById('lb-steer');
const LB_TRAM_W = 38; // a tram dot and its gap from the readout, at HUD scale 1
const LB_LEFT = '#ff7a3d', LB_RIGHT = '#39FF6A'; // as lightbarSk: steer left / steer right, on line
function updateLightbarText() {
  const cfg = config && config.autosteer;
  // AgOpenGPS: On/Off shows or hides the bar, whatever its style; light bar or steer bar
  // is the style, and both show the distance from the line here (#479).
  const shown = !!(tick && tick.guidanceActive && cfg && cfg.guidanceBarOn && cfg.lightbarEnabled);
  document.body.classList.toggle('steerbar', shown && !!cfg.steerBarEnabled);
  document.body.classList.toggle('lightbar', shown && !cfg.steerBarEnabled);
  // The steer bar is drawn into #lb-steer's slot under the readout; open it only for that style.
  const steerH = shown && cfg.steerBarEnabled ? Math.round(24 * hudScale) : 0;
  if (steerH !== lbSteerH) { lbSteerH = steerH; lbSteer.style.height = steerH + 'px'; }
  updateImplementLine(shown);
  if (!shown) { lbEl.style.display = 'none'; lbAvgTick = null; lbAvgM = 0.15; return; }
  // The distance shown: the tick's, or the XTE display filter's 0 for a small one that has not lasted (js/xte-filter.js).
  // The yellow average below keeps the real distance.
  const real = tick.crossTrackError || 0, xte = XteFilter.shown(tick);
  const onLine = Math.abs(xte) < 0.05;
  lbArrow.textContent = (onLine ? '●' : xte > 0 ? '◀' : '▶') + ' '; // arrow = steer direction
  lbArrow.style.color = !onLine && xte > 0 ? LB_LEFT : LB_RIGHT;
  lbText.textContent = fmtUnit(Math.abs(xte) * 100, 'cm', 0);
  // Steering for the implement the tractor is off the line on purpose, so its average is always shown, not held to
  // 15 cm (T, 11 Dec 2026), beside the implement's; otherwise AgOpenGPS's way.
  const both = lbImpl.style.display === 'block';
  if (cfg.steerBarEnabled && !both) lbAvg.style.display = 'none';
  else {
    // Once per tick (AgOpenGPS: once per GPS fix), not per frame.
    if (tick !== lbAvgTick) { lbAvgTick = tick; lbAvgM = lbAvgM * 0.98 + Math.abs(real) * 0.02; if (!both) lbAvgM = Math.min(lbAvgM, 0.15); }
    lbAvg.textContent = tr('avg {d}', { d: fmtUnit(lbAvgM * 100, 'cm', 1) });
    lbAvg.style.display = both || lbAvgM < 0.15 ? 'inline' : 'none';
  }
  lbEl.style.display = 'block';
  alignImplementRow(both);
  // Screen pixels (the canvas isn't zoomed): the readout's reach and its row's centre, for
  // the light bar's cells; the steer bar's slot centre. The reach is the widest readout's, not
  // this one's, so the cells don't jump as the digits or the average come and go; only a
  // distance past three digits pushes them out.
  const key = hudK + unitLabel('cm');
  if (key !== lbProbeKey) {
    lbProbeKey = key;
    lbProbeCore.textContent = '▶ ' + fmtUnit(888, 'cm', 0);
    lbProbeAvg.textContent = tr('avg {d}', { d: fmtUnit(14.9, 'cm', 1) });
    lbProbeHalfW = zoomRect(lbProbeCore).width / 2 + 10 * hudK + zoomRect(lbProbeAvg).width;
  }
  const liveHalfW = zoomRect(lbCore).width / 2 + Math.max(lbAvg.style.display === 'none' ? 0 : 10 * hudK + zoomRect(lbAvg).width,
    lbWho.style.display === 'inline' ? 10 * hudK + zoomRect(lbWho).width : 0);   // "Tractor" on the left (fork only)
  lbHalfW = Math.max(lbProbeHalfW, liveHalfW);
  const row = zoomRect(lbEl);
  lbCy = row.top + row.height / 2;
  if (steerH) { const st = zoomRect(lbSteer); steerCy = st.top + st.height / 2; }
}

// Steering the tractor for the implement (fork only): two distances from the line, so each says whose it is. The big
// readout above stays the tractor's (its arrow the way to steer, as ever) and gets a small "Tractor" beside it; under
// it, in the cyan of the implement's predicted path, the implement's own distance from the line ("Implement: ◀ 3 cm",
// its arrow as the readout's), from the Status frame. Shown with the guidance bar, while the option is on and the implement's place
// against the line is known; otherwise neither, and the readout is as before.
const lbImpl = document.getElementById('lb-impl');
// The implement's line: its distance, and its average beside it in the tractor's average's yellow, hanging off the right
// so the distance stays centred (T, 11 Dec 2026). The host averages every GPS fix on a line (not in a U-turn).
const lbImplCore = lbImpl.appendChild(document.createElement('span'));
lbImplCore.className = 'lb-core';
const lbImplWho = lbImplCore.appendChild(document.createElement('span'));
lbImplWho.className = 'lb-who';
const lbImplText = lbImplCore.appendChild(document.createElement('span'));
const lbImplAvg = lbImplCore.appendChild(document.createElement('span'));
lbImplAvg.className = 'lb-avg';
const lbWho = lbCore.insertBefore(document.createElement('span'), lbArrow);
lbWho.className = 'lb-who';
function implementOffLine() {
  const st = statusBar && statusBar.implementSteer;
  return st && st.on && !st.whyNot && Number.isFinite(st.measured) ? st.measured : null;
}
function updateImplementLine(shown) {
  const m = shown ? implementOffLine() : null;
  if (m === null) {
    if (lbImpl.style.display !== 'none') { lbImpl.style.display = 'none'; lbWho.style.display = 'none'; lbText.style.color = ''; lbText.style.fontWeight = ''; lbText.style.fontSize = lbArrow.style.fontSize = ''; }
    return;
  }
  lbWho.textContent = tr('Tractor');
  lbWho.style.display = 'inline';
  // The tractor's line one size, its label's (T, 10 Dec 2026), a little over the implement's line; its distance in the
  // label's green and weight, the average yellow as it was.
  lbText.style.color = '#2ECC71'; lbText.style.fontWeight = '700';
  lbText.style.fontSize = lbArrow.style.fontSize = 'calc(17px * var(--hud-s))';
  // As short as the tractor's readout (T, 10 Dec 2026: no "right of the line"): its arrow the same way, the way to steer.
  const cm = Math.abs(m) * 100, arrow = cm < 0.5 ? '●' : m > 0 ? '◀' : '▶';
  lbImplWho.textContent = tr('Implement');
  lbImplText.textContent = arrow + ' ' + fmtUnit(cm, 'cm', 0);
  const avg = statusBar.implementSteer.average;
  if (Number.isFinite(avg)) {
    lbImplAvg.textContent = tr('avg {d}', { d: fmtUnit(avg * 100, 'cm', 1) });
    lbImplAvg.style.display = 'inline';
  } else lbImplAvg.style.display = 'none';
  lbImpl.style.display = 'block';
}

// The two rows as a table (T, 11 Dec 2026): the names right-aligned on one edge, the arrows and distances starting on one
// edge, the averages on one edge. Each row's distance is a box as wide as the wider of the two, centred, so its left edge
// is the same; the name hangs off its left and the average off its right.
function alignImplementRow(both) {
  if (!both) { if (lbCore.style.minWidth) lbCore.style.minWidth = lbImplCore.style.minWidth = lbCore.style.textAlign = ''; return; }
  lbCore.style.minWidth = lbImplCore.style.minWidth = '';
  const w = Math.max(lbCore.offsetWidth, lbImplCore.offsetWidth);
  lbCore.style.minWidth = lbImplCore.style.minWidth = w + 'px';
  lbCore.style.textAlign = 'left';
}

// Tram lights (#451): AgOpenGPS's two dots, left and right of the light bar. The host sends
// whether to show them (Tram tab Display, a tram mode on, a tool wider than the wheel track),
// which wheel is on a tram track, and which side is forced on; a tap toggles the force.
const tramLightsEl = document.getElementById('tram-lights');
const tramL = document.getElementById('tram-l'), tramR = document.getElementById('tram-r');
tramL.addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); transport.send('tram.manualLeft'); });
tramR.addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); transport.send('tram.manualRight'); });
function updateTramLights() {
  const b = tick && tick.tools ? tick.tools.tramLights | 0 : 0;
  tramLightsEl.classList.toggle('show', (b & 16) !== 0);
  tramR.classList.toggle('on', (b & 1) !== 0);
  tramL.classList.toggle('on', (b & 2) !== 0);
  tramR.classList.toggle('manual', (b & 4) !== 0);
  tramL.classList.toggle('manual', (b & 8) !== 0);
  // Light bar style: the dots sit between the readout and the cells (lightbarSk leaves room).
  const w = (b & 16) && document.body.classList.contains('lightbar')
    ? Math.round(2 * (lbHalfW + LB_TRAM_W * hudK) / uiZoom) + 'px' : '';
  if (tramLightsEl.style.width !== w) tramLightsEl.style.width = w;
}

// Pass HUD → DOM overlay under the lightbar readout, as AgOpenGPS's DrawTrackInfo: shown
// with any track, whatever the Light bar / Steer bar settings. The host's label is an arrow
// for the way you drive (↑ A→B, ↓ B→A) and the pass: the reference line is the edge between
// two passes (PassGeometry), so each side counts from 1: pass 0 is "1R" (first pass right of
// A→B), pass −1 is "1L". The side is fixed in the field, whichever way you drive. A nudge
// follows, with its side as the nudge window shows it: "<12 cm" left, "12 cm>" right.
const passHud = document.getElementById('pass-hud');
const passHudLbl = document.getElementById('pass-hud-lbl');
const passHudTram = document.getElementById('pass-hud-tram'); // the pass shown is a tram pass (fork only)
function updatePassHud() {
  // No passes on a contour (#110), and no pass number on a SureTrack line (fork only).
  if (!tick || !tick.guidanceActive || !tick.op || tick.op.contour || sureTrackLine()) { passHud.style.display = 'none'; return; }
  const pass = tick.op.passNumber | 0;
  const nudgeM = tick.op.nudgeOffset || 0;
  const nudge = Math.round(Math.abs(nudgeM) * (isMetric() ? 100 : 39.3701));
  const nudgeText = nudge === 0 ? '' : nudgeM < 0 ? ` <${nudge} ${unitLabel('cm')}` : ` ${nudge} ${unitLabel('cm')}>`;
  const label = (tick.lineLabel || (pass >= 0 ? `${pass + 1}R` : `${-pass}L`)) + nudgeText;
  if (passHudLbl.textContent !== label) passHudLbl.textContent = label;
  // Tool > Tram > Highlight tram passes (fork only): the host says when the pass shown is one of them.
  const tram = !!(scene && scene.onTramPass);
  if (passHudTram.hidden === tram) passHudTram.hidden = !tram;
  passHud.style.display = 'block';
}

// Headland-distance HUD → DOM overlay.
// Shown only when Display.HeadlandDistanceVisible is on and a live distance ≥ 0
// (−1 = no headland / not driving). Metric/imperial follows the status bar.
const hlHud = document.getElementById('headland-hud');
function updateHeadlandHud() {
  const on = config && config.display && config.display.headlandDistanceVisible;
  const d = tick ? tick.headlandDist : -1;
  // Hide the HUD while a map-tap creation flow is active (Quick AB / boundary curve / draw / …):
  // the boundary distance isn't needed while placing points, and it would clutter the top-centre
  // instruction pill + toolbar. body.maptap is set by startMapTap for the duration of the flow.
  const creating = document.body.classList.contains('maptap');
  if (!on || creating || d == null || d < 0) { hlHud.style.display = 'none'; return; }
  hlHud.textContent = isMetric() ? fmtUnit(d, 'm', 1) : fmtUnit(d, 'm', 0);
  hlHud.classList.toggle('warn', !!(tick && tick.headlandWarn));
  hlHud.style.display = 'block';
}

// Contour: the line ahead can't be driven as a lap, so the operator should take over before
// it gets there (ContourAheadCheck on the host): it turns back where the field narrows, runs
// onto ground already sprayed, or ends.
const contourAheadHud = document.getElementById('contour-ahead-hud');
function updateContourAheadHud() {
  const op = tick && tick.op;
  const what = op && op.contour ? op.contourAhead | 0 : 0;
  if (!what) { contourAheadHud.style.display = 'none'; return; }
  const m = Math.max(0, op.contourAheadM || 0);
  const dist = fmtUnit(m, 'm', 0);
  const text = what === 1 ? tr('The contour line turns back in {d}: take over', { d: dist })
    : what === 2 ? tr('The contour line runs onto sprayed ground in {d}: take over', { d: dist })
    : tr('The contour line ends in {d}: take over', { d: dist });
  if (contourAheadHud.textContent !== text) contourAheadHud.textContent = text;
  contourAheadHud.style.display = 'block';
}

// Top status bar — DOM overlay: a two-line
// left stack (Fix dot + text + Age on top, a rotating Field/Stats/AB-line below
// with a pause toggle), and a right cluster (aggregate Modules dot + per-module
// popup, then big Speed + unit). Updated each frame from the latest StatusDto plus
// the live tick. Element refs cached once.
const SB = {
  bar: document.getElementById('statusbar'),
  pause: document.getElementById('sb-pause'),
  fixDot: document.getElementById('sb-fixdot'), fix: document.getElementById('sb-fix'),
  age: document.getElementById('sb-age'), hz: document.getElementById('sb-hz'), rot: document.getElementById('sb-rot'),
  speed: document.getElementById('sb-speed'), unit: document.getElementById('sb-unit'),
  hdg: document.getElementById('sb-hdg'),
  modAgg: document.getElementById('sb-modagg'), modBtn: document.getElementById('sb-modbtn'),
  modPop: document.getElementById('sb-modpop'),
  mGps: document.getElementById('sb-gps'), mImu: document.getElementById('sb-imu'),
  mAs: document.getElementById('sb-as'), mMa: document.getElementById('sb-ma'),
  dGps: document.getElementById('sb-gps-d'), dImu: document.getElementById('sb-imu-d'),
  dAs: document.getElementById('sb-as-d'), dMa: document.getElementById('sb-ma-d'),
  // GPS-detail card.
  fixBtn: document.getElementById('sb-fixbtn'), gpsCard: document.getElementById('sb-gpscard'),
  gcLat: document.getElementById('gc-lat'), gcLon: document.getElementById('gc-lon'),
  gcElev: document.getElementById('gc-elev'), gcSats: document.getElementById('gc-sats'),
  gcHdop: document.getElementById('gc-hdop'), gcFix: document.getElementById('gc-fix'),
  gcAge: document.getElementById('gc-age'), gcBase: document.getElementById('gc-base'), gcHdg: document.getElementById('gc-hdg'),
  gcRoll: document.getElementById('gc-roll'), gcFps: document.getElementById('gc-fps'),
  gcSentence: document.getElementById('gc-sentence'),
  // Implement-GPS card (fork only): the implement receiver's own, beside the tractor's.
  implBtn: document.getElementById('sb-implbtn'), implDot: document.getElementById('sb-impldot'),
  implCard: document.getElementById('sb-implcard'),
  // Dev diagnostics line (marker-gated by .show_dev_overlay).
  diagRow: document.getElementById('sb-diag'),
  sbdFps: document.getElementById('sbd-fps'), sbdLink: document.getElementById('sbd-link'),
  sbdCtrl: document.getElementById('sbd-ctrl'), sbdTick: document.getElementById('sbd-tick'),
};
// GPS fix-quality → dot colour.
function fixColor(q) {
  switch (q) {
    case 4: return '#22c55e';  // RTK fixed — green
    case 5: return '#f59e0b';  // RTK float — amber
    case 2: return '#38bdf8';  // DGPS — blue
    case 1: return '#eab308';  // GPS — yellow
    default: return '#ef4444'; // no/invalid fix — red
  }
}
// Aggregate module colour — green only when every CONFIGURED module is present,
// amber if some, red if none (mirrors MainViewModel.ModuleStatusKind).
function moduleAggColor(s) {
  let conf = 0, pres = 0;
  const tally = (c, ok) => { if (c) { conf++; if (ok) pres++; } };
  tally(s.gpsConf, s.gpsOk); tally(s.imuConf, s.imuOk);
  tally(s.autoSteerConf, s.autoSteerOk); tally(s.machineConf, s.machineOk);
  if (conf === 0 || pres === 0) return '#ef4444';
  return pres === conf ? '#22c55e' : '#f59e0b';
}
// Area/rate formatting — matches MainViewModel.FormatArea / WorkRateDisplay.
function fmtArea(m2) { return fmtUnit(m2 * 0.0001, 'ha'); }
function fmtRate(haPerHr) { return haPerHr == null ? '—' : fmtUnit(haPerHr, 'ha', 1) + '/h'; }
// The official app's Rate: the speed (m/s) times the whole implement; null without a tool width (#398).
function officialRateHa() { const tw = toolWidthM(), v = lastTick ? lastTick.speed : 0; return tw > 0 ? v * 3600 * tw / 10000 : null; }
// The Rate shown: the host's, the speed times the width of the sections that are on, so 0 with
// every section off (MainViewModel.WorkRateHaPerHour; fork only). Switched off on the Fork Extras
// page (js/fork-extras.js), the official app's.
function workingRateHa() {
  if (!extraOn(FX.RATE)) return officialRateHa();
  const fd = statusBar && statusBar.fieldData; return fd ? fd.workRateHaPerHour : null;
}
// Workable area (m²) from the Scene the client already has: headland polygon if
// present, else the outer boundary (shoelace) — matches WorkableAreaSqM.
function shoelace(pts) {
  let a = 0;
  for (let i = 0; i < pts.length; i++) { const j = (i + 1) % pts.length; a += pts[i].e * pts[j].n - pts[j].e * pts[i].n; }
  return Math.abs(a / 2);
}
function workableAreaSqM() {
  if (scene && scene.headland && scene.headland.length >= 3) return shoelace(scene.headland);
  if (scene && scene.boundaries && scene.boundaries.length && scene.boundaries[0].length >= 3)
    return shoelace(scene.boundaries[0]);
  return 0;
}
// Done and Left on the Stats page: the ground inside the field painted, and the share of the field
// still to paint, as the host counts them on the coverage map (MainViewModel.FieldProgress; fork).
// Before its first count, and with no boundary, the worked area against the workable area as before,
// held to 0-100: that took every pass painted (headland passes, overlap, outside the fence) from the
// headland's area and went below 0 ("Left -14%").
function fieldStats() {
  const fd = statusBar && statusBar.fieldData, worked = (statusBar && statusBar.workedAreaSqM) || 0;
  if (!extraOn(FX.FIELD_LEFT)) { // switched off on the Fork Extras page: the official app's, the field less the area worked
    const total = fd ? fd.boundaryAreaSqM : 0;
    return { done: worked, leftPct: total > 0 ? Math.max(0, total - worked) * 100 / total : 100 };
  }
  if (fd && fd.boundaryAreaSqM > 0 && Number.isFinite(fd.unpaintedSqM) && Number.isFinite(fd.paintedInsideSqM))
    return { done: fd.paintedInsideSqM, leftPct: Math.min(100, Math.max(0, fd.unpaintedSqM * 100 / fd.boundaryAreaSqM)) };
  const workable = workableAreaSqM();
  return { done: worked, leftPct: workable > 0 ? Math.min(100, Math.max(0, (workable - worked) * 100 / workable)) : 100 };
}
// Hours and minutes, h:mm, of a time in seconds; ∞ when not known.
function fmtHoursMinutes(s) {
  if (!Number.isFinite(s) || s < 0) return '∞';
  const mins = Math.round(s / 60);
  return Math.floor(mins / 60) + ':' + String(mins % 60).padStart(2, '0');
}
// Active track heading (deg, 0 = north) from its first two Scene points.
function activeTrackHeadingDeg() {
  if (!scene || !tick || !tick.activeTrackName) return null;
  const tr = scene.tracks.find(t => t.name === tick.activeTrackName);
  if (!tr || tr.points.length < 2) return null;
  const a = tr.points[0], b = tr.points[1];
  return Math.atan2(b.e - a.e, b.n - a.n) * 180 / Math.PI;
}
// Rotating bottom line — three pages (Field / Stats / AB-line).
let sbPage = 0, sbPaused = false;
function rotatingLineText() {
  const s = statusBar; if (!s) return '';
  if (sbPage === 0) { // Field
    if (!scene || !scene.hasField) return tr('No field');
    return tr('Field: {name}', { name: scene.fieldName || '—' }) + (s.jobName ? '  ' + tr('Job: {name}', { name: s.jobName }) : '');
  }
  if (sbPage === 1) { // Stats
    if (!scene || !scene.hasField) return '—';
    const st = fieldStats();
    return tr('Done {area}  Left {pct}%  Rate {rate}', { area: fmtArea(st.done), pct: st.leftPct.toFixed(0), rate: fmtRate(workingRateHa()) });
  }
  const name = tick && tick.activeTrackName; // AB-line page
  if (!name) return tr('No AB Line');
  const h = activeTrackHeadingDeg();
  if (h == null) return tr('AB Line: {name}', { name });
  const primary = ((h % 360) + 360) % 360, recip = (primary + 180) % 360;
  return tr('AB Line: {name}', { name }) + '  ' + primary.toFixed(1) + '°, ' + recip.toFixed(1) + '°';
}
setInterval(() => { if (!sbPaused) sbPage = (sbPage + 1) % 3; }, 5000); // a page every 5 s
SB.pause.addEventListener('click', () => { sbPaused = !sbPaused; SB.pause.textContent = sbPaused ? '▶' : '❚❚'; });
// Bar interaction must not pan the map (the camera listens on window pointerdown).
SB.bar.addEventListener('pointerdown', e => e.stopPropagation());
// Fullscreen toggle — hides the browser tabs/URL bar on tablets. Works on a user
// gesture over plain HTTP (no PWA install needed). Prefixed fallback for older Android.
// Start Fullscreen (#110): browsers only allow fullscreen from a user gesture, so in a
// plain browser go fullscreen on the first tap after the page loads. The desktop
// launcher window opens fullscreen itself.
// In the desktop launcher (Photino) the web view ignores the Fullscreen API: the button asks
// the launcher over its message channel, which answers with the window's state (#498).
const inLauncher = !!(window.external && typeof window.external.sendMessage === 'function');
// In the Android app the app is full screen from the start, Android's bars hidden, and its web view
// ignores the Fullscreen API: the button shows and hides Android's bars through the app
// (window.agscreen, WebScreenBridge, from Android 11, where the app hides them).
const inAndroidApp = !!(window.agscreen && typeof window.agscreen.showBars === 'function');
// The left bar sits at the screen's edge in the Android app, not beside the camera cut-out (html.android-app, css/panels.css).
document.documentElement.classList.toggle('android-app', inAndroidApp);
document.addEventListener('click', function startFs() {
  document.removeEventListener('click', startFs, true);
  if (inLauncher || inAndroidApp) return;
  if (!(config && config.display && config.display.startFullscreen)) return;
  if (document.fullscreenElement || document.webkitFullscreenElement) return;
  const el = document.documentElement, req = el.requestFullscreen || el.webkitRequestFullscreen;
  if (req) { try { const p = req.call(el); if (p && p.catch) p.catch(() => {}); } catch (_) {} }
}, true);
const fsBtn = document.getElementById('sb-fs');
if (fsBtn) {
  const fsEl = () => document.fullscreenElement || document.webkitFullscreenElement;
  // Use 'click' (not pointerdown): requestFullscreen needs a durable user activation
  // that pointerdown doesn't reliably grant on Android Chrome (entering took 2–3 taps).
  // exitFullscreen needs no activation, so that always worked first tap.
  fsBtn.addEventListener('click', () => {
    if (inLauncher) { window.external.sendMessage('fullscreen|toggle'); return; }
    if (inAndroidApp) { window.agscreen.showBars(!window.agscreen.barsShown()); androidBarsIcon(); return; }
    if (fsEl()) { (document.exitFullscreen || document.webkitExitFullscreen).call(document); return; }
    const el = document.documentElement, req = el.requestFullscreen || el.webkitRequestFullscreen;
    if (req) { try { const p = req.call(el); if (p && p.catch) p.catch(() => {}); } catch (_) {} }
  });
  fsBtn.addEventListener('pointerdown', e => e.stopPropagation()); // don't also pan the map
  const sync = () => {
    const fs = !!fsEl();
    fsBtn.textContent = fs ? '🗗' : '⛶';
    // In fullscreen the OS draws an exit "✕" pill at the top-left (e.g. iPad Safari's
    // Fullscreen-API control) that sits over the RTK fix + rotating info fields. We can't
    // hide OS chrome, so nudge that left stack clear of it — only while fullscreen.
    document.body.classList.toggle('fs-on', fs);
  };
  document.addEventListener('fullscreenchange', sync);
  document.addEventListener('webkitfullscreenchange', sync);
  if (inLauncher && typeof window.external.receiveMessage === 'function') {
    // No OS exit pill over a launcher window, so only the icon follows its state.
    window.external.receiveMessage(m => {
      if (m === 'fullscreen|1' || m === 'fullscreen|0') fsBtn.textContent = m === 'fullscreen|1' ? '🗗' : '⛶';
    });
    window.external.sendMessage('fullscreen|state'); // Start Fullscreen may have opened it so
  }
  // The Android app opens full screen. Its icons are drawn, four corners in to leave full screen and out to go back to
  // it: Android's fonts have no 🗗, which showed as an empty box. While the bars show, the app keeps the page between
  // them (MainActivity.BarsInsetsListener), so the page's own safe-area insets are none then (html.android-bars in
  // css/base.css), or the bars' room was counted twice: a strip of map above the status bar.
  const ANDROID_FS_ICONS = {
    exit: '<svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="2.2" '
      + 'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5"/></svg>',
    enter: '<svg viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" stroke-width="2.2" '
      + 'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/></svg>',
  };
  function androidBarsIcon() {
    const shown = window.agscreen.barsShown();
    document.documentElement.classList.toggle('android-bars', shown);
    fsBtn.innerHTML = ANDROID_FS_ICONS[shown ? 'enter' : 'exit'];
  }
  if (inAndroidApp) androidBarsIcon();
}
SB.modBtn.addEventListener('pointerdown', e => {
  e.stopPropagation();
  SB.modPop.style.display = SB.modPop.style.display === 'block' ? 'none' : 'block';
});
// Fix dot toggles the GPS-detail card (mutually exclusive with the modules popup).
SB.fixBtn.addEventListener('pointerdown', e => {
  e.stopPropagation();
  const show = SB.gpsCard.style.display !== 'block';
  SB.gpsCard.style.display = show ? 'block' : 'none';
  if (show) document.getElementById('sb-fieldcard').style.display = 'none'; // one card at a time
  if (show) SB.modPop.style.display = 'none';
  if (show) SB.implCard.style.display = 'none';
});
// The implement's button: the same card for the implement's own receiver, one card at a time.
SB.implBtn.addEventListener('pointerdown', e => {
  e.stopPropagation();
  const show = SB.implCard.style.display !== 'block';
  SB.implCard.style.display = show ? 'block' : 'none';
  if (show) { SB.gpsCard.style.display = 'none'; SB.modPop.style.display = 'none'; document.getElementById('sb-fieldcard').style.display = 'none'; }
});
addEventListener('pointerdown', () => {
  if (SB.modPop) SB.modPop.style.display = 'none';
  if (SB.gpsCard) SB.gpsCard.style.display = 'none';
  if (SB.implCard) SB.implCard.style.display = 'none';
  document.getElementById('sb-fieldcard').style.display = 'none';
  // Close bottom-nav flyouts on any outside click (clicks inside #bottomnav
  // stopPropagation, so they don't reach here).
  const ff = document.getElementById('bn-flyout-flags'), af = document.getElementById('bn-flyout-ab');
  if (ff) ff.classList.remove('open');
  if (af) af.classList.remove('open');
  document.getElementById('bn-flags')?.classList.remove('menuopen');
  document.getElementById('bn-abmenu')?.classList.remove('menuopen');
  // Left-nav panels now close via the transparent #ln-scrim (which consumes the tap),
  // not this global handler — so a panel dismiss no longer also pans the map.
});

// Field data card (#321), after AgOpenGPS FormFieldData: tap the rotating field line under
// the fix readout. Total / Remaining / Time left / Pace need a boundary.
// Worked counts every pass (overlap included); Actual is the ground covered at least once.
// Remaining is the ground inside the field (less its obstacles) not painted yet, Time left that
// ground at the job's Pace (ha per hour of work, turns included), both from the host (fork).
// Work time is the job's time moving on or near the field (Pace's hours), Sections on its time with
// a section on, both kept in the job (JobPace; fork). Session is the ground painted and the work time since
// AgOpenWeb was opened, over every field and job, counted the same way and never saved (SessionWorkTotals; fork).
const FC = {
  card: document.getElementById('sb-fieldcard'), reset: document.getElementById('fc-reset'),
  name: document.getElementById('fc-name'), total: document.getElementById('fc-total'),
  worked: document.getElementById('fc-worked'), remain: document.getElementById('fc-remain'),
  time: document.getElementById('fc-time'), overlap: document.getElementById('fc-overlap'),
  actual: document.getElementById('fc-actual'), pace: document.getElementById('fc-pace'),
  actRemain: document.getElementById('fc-actremain'), // the official app's row: the fork's extra switched off
  rate: document.getElementById('fc-rate'), tripArea: document.getElementById('fc-triparea'),
  tripDist: document.getElementById('fc-tripdist'),
  workTime: document.getElementById('fc-worktime'), sectionsOn: document.getElementById('fc-sectionson'),
  session: document.getElementById('fc-session'),
  nameField: document.createElement('span'), nameJob: document.createElement('span'),
};
// The title line: the field, then the job. With Fork Extras › fieldCardLook on the card is as wide as its rows, and the
// job goes on the next line when both do not fit (css/fork-extras.css); off, one line as official ("field · job").
FC.nameField.className = 'fc-field'; FC.nameJob.className = 'fc-job';
FC.name.replaceChildren(FC.nameField, FC.nameJob);
// Screen & Alerts › Field Card Background (display.fieldCardOpacity, fork only): how solid the card's
// background is, percent; 100 before the first Config frame.
function fieldCardOpacity() {
  const v = config && config.display ? config.display.fieldCardOpacity : 100;
  return Number.isFinite(v) && v > 0 ? Math.min(100, v) : 100;
}
// The card, and the area panel in its place, let the map show through by that much, their words with a
// halo in the card's colour so they still read (css/fork-extras.css: --fc-bg, body.fc-see). Fork Extras ›
// fieldCardLook off: solid, as official. Every Config frame (core.js).
function applyFieldCardLook() {
  const pct = extraOn(FX.FIELD_CARD_LOOK) ? fieldCardOpacity() : 100;
  document.documentElement.style.setProperty('--fc-bg', pct + '%');
  document.body.classList.toggle('fc-see', pct < 100);
}
SB.rot.addEventListener('pointerdown', e => {
  e.stopPropagation();
  if (!scene || !scene.hasField) return;
  const show = FC.card.style.display !== 'block';
  FC.card.style.display = show ? 'block' : 'none';
  if (show) { SB.gpsCard.style.display = 'none'; SB.implCard.style.display = 'none'; renderFieldCard(); }
  renderAreaPanel(); // the card takes the panel's place
});
FC.card.addEventListener('pointerdown', e => e.stopPropagation());
FC.reset.addEventListener('pointerdown', e => { e.preventDefault(); transport.send('fielddata.resetTrip'); });

// "Unpainted in an area" (fork): the corners of an area are tapped on the map, as an obstacle drawn
// on the map (a double tap on the last corner, or Finish, closes it), and the host counts the ground
// inside it and inside the field (less the obstacles), how much of that is still to paint and the
// time to paint it at the job's pace (MainViewModel.SetAreaSelection). From the third corner each
// tap sends the area, so the numbers come while drawing. The area stays on the map, its numbers
// counted again every 3 s as the work goes on, until Close (or the field closes).
const AREA_DOUBLE_TAP_MS = 500, AREA_DOUBLE_TAP_PX = 32;
let areaDraw = false;   // tapping the corners of an area
let areaPts = [];       // [{e,n}] corners so far (the preview; the host has the area once it has 3)
let areaLastTap = null; // { t, e, n }: to see a double tap
let areaKept = null;    // the area the host had when this drawing started ([{e,n}], or null): put back unless finished
const AP = {
  panel: document.getElementById('area-panel'), inside: document.getElementById('ap-inside'),
  left: document.getElementById('ap-left'), time: document.getElementById('ap-time'),
};
function areaNear(a, b) {
  const p = w2s(a.e, a.n), q = w2s(b.e, b.n);
  return !!p && !!q && Math.hypot(p[0] - q[0], p[1] - q[1]) <= AREA_DOUBLE_TAP_PX;
}
function setAreaHint() {
  hintEl.textContent = areaPts.length < 3
    ? tr('Tap the corners of the area — double-tap the last one to close it')
    : tr('Area: {n} corners — double-tap or Finish to close it', { n: areaPts.length });
}
function sendArea(pts = areaPts) {
  transport.send('area.select|' + pts.map(p => p.e.toFixed(2) + ',' + p.n.toFixed(2)).join(';'));
}
// The area the host had before this drawing back on the host (none: cleared). A redraw sends each outline from its
// third corner, so cancelled, or undone below three corners, it had taken the area away (Sourcery on fork #327).
function sendKeptArea() {
  if (areaKept) sendArea(areaKept); else transport.send('area.clear');
}
function startAreaDraw() {
  if (!scene || !scene.hasField) return;
  // Another drawing on the map has the bar's buttons and Escape first, so the area is not started over it: both
  // stayed on, the area's corners taken and its buttons working the other drawing (Sourcery on fork #327).
  if (abFlow || satBnd || hlFlow || editSession || polyDraw) {
    showToast(tr('Finish or cancel the drawing on the map first'));
    return;
  }
  if (mapTap) endMapTap();
  const sel = scene.areaSelection;
  areaKept = sel && sel.length >= 3 ? sel.map(p => ({ e: p.e, n: p.n })) : null;
  FC.card.style.display = 'none';
  areaDraw = true; areaPts = []; areaLastTap = null;
  showAbBar(false, true, true);           // Undo + Finish + Cancel
  startMapTap({ hint: '', onTap: areaTap });
  setAreaHint();
  renderAreaPanel();
}
function areaTap(e, n, t) {
  const now = t > 0 ? t : performance.now(), tap = { t: now, e, n }, prev = areaLastTap;
  areaLastTap = tap;
  if (prev && now - prev.t <= AREA_DOUBLE_TAP_MS && areaNear(prev, tap) && areaPts.length) {
    // The double tap's first tap placed the last corner (a copy of one already there goes).
    const k = areaPts.length;
    if (k >= 2 && (areaNear(areaPts[k - 1], areaPts[k - 2]) || (k >= 4 && areaNear(areaPts[k - 1], areaPts[0])))) areaPts.pop();
    areaLastTap = null;
    areaFinish();
    return;
  }
  areaPts.push({ e, n });
  if (areaPts.length >= 3) sendArea();
  setAreaHint();
}
function areaUndo() {
  if (!areaPts.length) return;
  areaPts.pop(); areaLastTap = null;
  if (areaPts.length >= 3) sendArea(); else sendKeptArea();
  setAreaHint();
}
function areaFinish() {
  if (areaPts.length < 3) { showToast(tr('An area needs at least three corners')); setAreaHint(); return; }
  sendArea();
  endAreaDraw();
}
function areaCancel() { sendKeptArea(); endAreaDraw(); }
function endAreaDraw() {
  areaDraw = false; areaPts = []; areaLastTap = null; areaKept = null;
  drawBar.classList.remove('show'); endMapTap(); hintEl.classList.remove('show');
  renderAreaPanel();
}
// The panel shows while an area is selected (the Scene's), or being drawn.
function renderAreaPanel() {
  const sel = scene && scene.areaSelection;
  const show = !!(scene && scene.hasField && (areaDraw || (sel && sel.length >= 3)))
    && FC.card.style.display !== 'block'; // the field card opens in its place
  AP.panel.classList.toggle('show', show);
  if (!show) return;
  const fd = statusBar && statusBar.fieldData, has = !!(sel && sel.length >= 3);
  const inside = has && fd ? fd.selInsideSqM : NaN, left = has && fd ? fd.selUnpaintedSqM : NaN;
  AP.inside.textContent = Number.isFinite(inside) ? fmtArea(inside) : '…';
  AP.left.textContent = Number.isFinite(left)
    ? fmtArea(left) + (inside > 0 ? '  (' + Math.min(100, left * 100 / inside).toFixed(0) + '%)' : '') : '…';
  AP.time.textContent = Number.isFinite(left) ? fmtHoursMinutes(fd.selTimeLeftS) : '…';
}
document.getElementById('fc-area').addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); startAreaDraw(); });
AP.panel.addEventListener('pointerdown', e => e.stopPropagation());
document.getElementById('ap-redraw').addEventListener('pointerdown', e => { e.preventDefault(); startAreaDraw(); });
document.getElementById('ap-close').addEventListener('pointerdown', e => {
  e.preventDefault();
  if (areaDraw) endAreaDraw(); // Close: no area, the one before a redraw neither
  transport.send('area.clear');
});
// The share of the field still to paint, per cent: one decimal, or with Fork Extras › fieldCardLook on a whole number
// (one decimal while it reads under 10, so the last of the field never reads 0 %; from 9.95 it reads 10, not 10.0), the
// widest row being Remaining's: the card is as wide as its rows then. A tenth of a per cent is 120 m² on a 12 ha field.
function fmtLeftPct(pct) {
  return extraOn(FX.FIELD_CARD_LOOK) && pct >= 9.95 ? pct.toFixed(0) : pct.toFixed(1);
}
function renderFieldCard() {
  if (FC.card.style.display !== 'block') return;
  const s = statusBar, fd = s && s.fieldData;
  if (!fd || !scene || !scene.hasField) { FC.card.style.display = 'none'; return; }
  const total = fd.boundaryAreaSqM, worked = s.workedAreaSqM || 0;
  // A cell on the tool's edge can count as covered a little before the strip area
  // catches up, so keep Actual within Worked.
  const actual = Math.min(fd.actualAreaSqM, worked);
  for (const r of FC.card.querySelectorAll('.fc-bnd')) r.classList.toggle('fc-hide', !(total > 0));
  FC.nameField.textContent = scene.fieldName;
  FC.nameJob.textContent = s.jobName || '';
  FC.nameJob.hidden = !s.jobName;
  FC.worked.textContent = fmtArea(worked);
  FC.overlap.textContent = (worked > 0 ? (1 - actual / worked) * 100 : 0).toFixed(1) + '%';
  FC.actual.textContent = fmtArea(actual);
  FC.rate.textContent = fmtRate(workingRateHa());
  FC.tripArea.textContent = fmtArea(fd.tripAreaSqM);
  FC.tripDist.textContent = fmtUnit(fd.tripDistanceM, 'm', 0);
  // h:mm, — with no job (the rows are the fork's: hidden with Ground left and time left off).
  FC.workTime.textContent = Number.isFinite(fd.workS) ? fmtHoursMinutes(fd.workS) : '—';
  FC.sectionsOn.textContent = Number.isFinite(fd.sectionsOnS) ? fmtHoursMinutes(fd.sectionsOnS) : '—';
  // The ground painted and the work time since AgOpenWeb was opened (the row is the fork's, hidden with them); — from a
  // host from before it.
  FC.session.textContent = Number.isFinite(fd.sessionSqM) && Number.isFinite(fd.sessionWorkS)
    ? tr('{area} in {time}', { area: fmtArea(fd.sessionSqM), time: fmtHoursMinutes(fd.sessionWorkS) }) : '—';
  if (total > 0 && !extraOn(FX.FIELD_LEFT)) {
    // Switched off on the Fork Extras page: the official app's rows (Actual remaining in Pace's place, by CSS).
    const left = Math.max(0, total - worked), haPerHr = officialRateHa();
    FC.total.textContent = fmtArea(total);
    FC.remain.textContent = fmtArea(left) + '  (' + (left * 100 / total).toFixed(1) + '%)';
    FC.actRemain.textContent = fmtArea(Math.max(0, total - actual));
    // AgOpenGPS: no estimate below 2 km/h.
    FC.time.textContent = (lastTick ? lastTick.speed : 0) * 3.6 > 2 && haPerHr > 0
      ? fmtHoursMinutes(left / 10000 / haPerHr * 3600) : '∞';
  } else if (total > 0) {
    // Until the host has counted the field: the boundary less the ground covered, as before.
    const left = Number.isFinite(fd.unpaintedSqM) ? fd.unpaintedSqM : Math.max(0, total - actual);
    FC.total.textContent = fmtArea(total);
    FC.remain.textContent = fmtArea(left) + '  (' + fmtLeftPct(Math.min(100, left * 100 / total)) + '%)';
    // At the job's pace; before the job has one (its first 2 minutes) at the speed times the
    // whole implement, as AgOpenGPS (none below 2 km/h).
    FC.time.textContent = fmtHoursMinutes(fd.timeLeftS);
    FC.pace.textContent = Number.isFinite(fd.paceHaPerHour) ? fmtRate(fd.paceHaPerHour) : '—';
  }
}

function renderStatusBar() {
  const s = statusBar;
  if (!s) { SB.bar.style.display = 'none'; if (SB.diagRow) SB.diagRow.style.display = 'none'; return; }
  SB.bar.style.display = 'flex';
  // GPS data lost: the host already reports No Fix; grey the dot so it reads as "nothing",
  // not as a live red "no fix" from a receiver that is still talking.
  SB.fixDot.style.background = s.gpsLost ? '#6b7280' : fixColor(s.fixQuality);
  SB.fix.textContent = s.fixText || '—';
  SB.age.textContent = tr('Age {age}', { age: Number.isFinite(s.age) ? s.age.toFixed(1) : '—' }); // NaN: the sentence has no age ($KSXT)
  // The rate the fixes arrive at, as AgOpenGPS shows it; red while the host judges them
  // faulty (gaps or bursts: a link fault, #922). Nothing with the simulator or no GPS.
  const fixes = (s.dataQuality || []).find(q => q.name === 'GPS positions');
  const hz = fixes && !s.simEnabled && !s.gpsLost && fixes.rateHz > 0 ? fixes.rateHz : 0;
  const hzText = hz ? (Math.abs(hz - Math.round(hz)) < 0.05 ? hz.toFixed(0) : hz.toFixed(1)) + ' Hz' : '';
  if (SB.hz.textContent !== hzText) SB.hz.textContent = hzText;
  // Red while any sensor on the receiver's data calls it faulty.
  SB.hz.classList.toggle('bad', !!hz && s.dataQuality.some(q => q.faulty && q.name.startsWith('GPS ')));
  SB.rot.textContent = rotatingLineText();
  renderFieldCard();
  renderAreaPanel();
  // Speed from the live tick (m/s), formatted per the host's unit preference.
  const mps = lastTick ? lastTick.speed : 0;
  SB.speed.textContent = toDisplayUnit(mps * 3.6, 'kmh').toFixed(1);
  SB.unit.textContent = unitLabel('kmh');
  // Modules: aggregate dot + per-module popup rows.
  // All configured modules present = steady green; anything short of that flashes
  // (amber: some missing, red: none), so trouble catches the eye from across the cab.
  const aggColor = moduleAggColor(s);
  SB.modAgg.style.background = aggColor;
  SB.modAgg.classList.toggle('flash', aggColor !== '#22c55e');
  const dot = (el, ok) => { el.style.background = ok ? '#22c55e' : '#6b7280'; };
  dot(SB.mGps, s.gpsOk); dot(SB.mImu, s.imuOk); dot(SB.mAs, s.autoSteerOk); dot(SB.mMa, s.machineOk);
  SB.dGps.textContent = (s.fixText || '—') + (s.sats ? ' ' + tr('({n} sats)', { n: s.sats }) : '');
  SB.dImu.textContent = s.imuIp || tr('Not detected');
  SB.dAs.textContent = s.autoSteerIp || tr('Not detected');
  SB.dMa.textContent = s.machineIp || tr('Not detected');
  // Heading readout (right of speed) — Tick heading is radians (0 = N, CW).
  const hdgDeg = lastTick ? (lastTick.heading * 180 / Math.PI) : null;
  SB.hdg.textContent = hdgDeg != null ? fmtHdg(hdgDeg) : '—';
  // GPS-detail card — populated only while open (the fix dot toggles it).
  if (SB.gpsCard.style.display === 'block') {
    SB.gcLat.textContent = s.lat != null ? s.lat.toFixed(7) : '—';
    SB.gcLon.textContent = s.lon != null ? s.lon.toFixed(7) : '—';
    SB.gcElev.textContent = s.altitude != null ? fmtUnit(s.altitude, 'm', 1) : '—'; // m / ft (#112)
    SB.gcSats.textContent = s.sats != null ? s.sats : '—';
    SB.gcHdop.textContent = Number.isFinite(s.hdop) ? s.hdop.toFixed(2) : '—';
    SB.gcFix.textContent = s.fixText || '—';
    SB.gcAge.textContent = Number.isFinite(s.age) ? s.age.toFixed(1) : '—';
    SB.gcBase.textContent = baseDistanceText(s);
    // Incoming sentence (#157); flagged when Dual GPS is on but there's no dual heading.
    SB.gcSentence.textContent = (s.gpsSentence ? '$' + s.gpsSentence : '—')
      + (s.dualHeadingMissing ? ' ' + tr('(no dual heading)', {}) : '');
    SB.gcSentence.style.color = s.dualHeadingMissing ? 'salmon' : '';
    SB.gcHdg.textContent = hdgDeg != null ? (((hdgDeg % 360) + 360) % 360).toFixed(1) + '°' : '—';
    SB.gcRoll.textContent = (tick && typeof tick.roll === 'number') ? tick.roll.toFixed(1) + '°' : '—';
    SB.gcFps.textContent = fps.toFixed(0);
  }
  renderImplementCard(s);
  // Dev diagnostics line (the marker, or Fork Extras › Diagnostics line, fork only). DOM text only — no canvas overlay — so reading FPS
  // doesn't perturb the frame loop (an overlay/dialog did, hence the status-line approach).
  // Throttled to ~4 Hz; that tick also fires the link probe. FPS = client render rate; LINK =
  // server↔client round-trip (ms, from diag.ping/PONG); CTRL = backend→AiO control-loop
  // latency (GPS receive → PGN send, ms).
  if (s.devOverlay || extraOn(FX.DIAG_LINE)) {
    if (SB.diagRow.style.display !== 'flex') SB.diagRow.style.display = 'flex';
    const nowMs = performance.now();
    if (nowMs - _diagT0 >= 250) {
      _diagT0 = nowMs;
      transport.send('diag.ping|' + nowMs); // link probe; the PONG reply updates linkRttMs
      SB.sbdFps.textContent = fps.toFixed(0);
      SB.sbdLink.textContent = linkRttMs != null ? linkRttMs.toFixed(1) + ' ms' : '—';
      SB.sbdCtrl.textContent = (s.gpsToPgnLatencyMs || 0).toFixed(1) + ' ms';
      // The host control loop's delivered rate against the rate it asks for. Below 90% of the
      // target the phases that count seconds run long: Windows' 15.6 ms timer runs 100 Hz at
      // ~65 Hz, so a 2 s section delay takes ~3 s there. A loop that is running but silent is
      // the worst case of all and says so. With no rate yet — the first second after a start, and
      // always for a hand-driven loop — there is nothing to warn about, so it shows what the dump
      // does: nothing.
      const loopHz = s.controlLoopHz || 0, loopTarget = s.controlLoopTargetHz || 0;
      const loopStalled = !!s.controlLoopStalled;
      const loopMeasured = loopHz > 0 && loopTarget > 0;
      SB.sbdTick.textContent = loopStalled
        ? tr('not ticking')
        : loopMeasured
          ? loopHz.toFixed(1) + '/' + loopTarget.toFixed(0) + ' Hz'
          : '—';
      SB.sbdTick.title = loopStalled
        ? tr('the control loop is running but has not ticked for over 2 s')
        : s.controlLoopWorstMs > 0
          ? tr('worst tick gap {ms} ms', { ms: s.controlLoopWorstMs.toFixed(1) })
          : '';
      SB.sbdTick.style.color = loopStalled || (loopMeasured && loopHz < loopTarget * 0.9)
        ? 'salmon' : '';
    }
  } else if (SB.diagRow.style.display !== 'none') {
    SB.diagRow.style.display = 'none';
  }
}
// The implement receiver's button and card (fork only): the button is there only while the implement GPS is on, the
// card holds what its own receiver sends, as the tractor's card does (Network IO has the rest: the pose, the board's
// settings). While nothing is heard the numbers are dashes and the dot grey.
function renderImplementCard(s) {
  const g = s.implementGps;
  if (SB.implBtn.hidden !== !g) SB.implBtn.hidden = !g;
  if (!g) { SB.implCard.style.display = 'none'; return; }
  SB.implDot.style.background = g.heard ? fixColor(g.fixQuality) : '#6b7280';
  if (SB.implCard.style.display !== 'block') return;
  const num = (v, d) => Number.isFinite(v) ? v.toFixed(d) : '—';
  const ok = g.heard;
  document.getElementById('ic-lat').textContent = ok ? num(g.latitude, 7) : '—';
  document.getElementById('ic-lon').textContent = ok ? num(g.longitude, 7) : '—';
  document.getElementById('ic-elev').textContent = ok && Number.isFinite(g.altitude) ? fmtUnit(g.altitude, 'm', 1) : '—';
  document.getElementById('ic-sats').textContent = ok ? g.sats : '—';
  document.getElementById('ic-hdop').textContent = ok ? num(g.hdop, 2) : '—';
  document.getElementById('ic-fix').textContent = ok ? implGpsFixName(g.fixQuality) : tr('Nothing heard');
  document.getElementById('ic-age').textContent = ok ? num(g.age, 1) : '—';
  document.getElementById('ic-sentence').textContent = ok && g.sentence ? '$' + g.sentence : '—';
  document.getElementById('ic-hdg').textContent = ok && Number.isFinite(g.receiverHeading)
    ? (((g.receiverHeading % 360) + 360) % 360).toFixed(1) + '°' : '—';
  document.getElementById('ic-roll').textContent = ok && Number.isFinite(g.rollUsed) ? g.rollUsed.toFixed(1) + '°' : '—';
  document.getElementById('ic-rate').textContent = ok ? num(g.rateHz, 0) + ' Hz' : '—';
}
// Heading in AgOpen 000.0° form (constant width). Input degrees, any sign.
function fmtHdg(deg) {
  const d = ((deg % 360) + 360) % 360;
  return d.toFixed(1).padStart(5, '0') + '°';
}
// Simulator bar — reflect host sim state onto the bar each frame.
function renderSimBar() {
  const s = statusBar;
  if (!s || s.simPanelVisible === false) return;
  SIM.enable.classList.toggle('on', !!s.simEnabled);
  SIM.tenx.classList.toggle('on', !!s.sim10x);
  // Bench test button: only where it can do something (simulator on, a steer module answering).
  // The host drops the choice when either ends, so it is never on while hidden.
  SIM.drive.classList.toggle('show', !!s.simEnabled && !!s.autoSteerOk);
  SIM.drive.classList.toggle('on', !!s.simDrivesSteering);
  // Steer: reflect the host value unless the user is mid-drag (don't fight them).
  if (!_steerDragging) {
    const lock = applySimSteerLock(), deg = Math.max(-lock, Math.min(lock, s.simSteerAngle || 0));
    SIM.steer.value = deg;
    SIM.steerVal.textContent = deg.toFixed(1) + '°';
  }
  // GPS (teleport) only while sim disabled.
  SIM.gps.disabled = !!s.simEnabled;
  SIM.gps.style.opacity = s.simEnabled ? '0.4' : '1';
}
// Section bar. Rebuild rows when the count changes; ceil(n/16) rows, the top rows get the
// extra when uneven.
let _secCount = -1;
function buildSectionRows(n) {
  sectionBar.innerHTML = '';
  const rows = Math.ceil(n / 16);             // 1..4
  const base = Math.floor(n / rows), rem = n % rows; // first `rem` rows get +1
  let idx = 0;
  for (let r = 0; r < rows; r++) {
    const count = base + (r < rem ? 1 : 0);
    const row = document.createElement('div');
    row.className = 'sec-row';
    for (let k = 0; k < count; k++, idx++) {
      const b = document.createElement('button');
      b.className = 'sec-btn';
      b.dataset.idx = idx;
      b.textContent = idx + 1;                // 1-based section number
      row.appendChild(b);
    }
    sectionBar.appendChild(row);
  }
}
// Zone mode (Tool config → Zones): one button per zone instead of per section, like
// AgOpenGPS's zone buttons (#111). Zone z = sections zoneRanges[z-1]..zoneRanges[z]-1.
function zoneLayout() {
  const t = config && config.tool;
  if (!t || t.isSectionsNotZones !== false || !t.zoneRanges) return null;
  const n = Math.max(1, Math.min(8, t.zones | 0));
  const zones = [];
  for (let z = 1; z <= n; z++) zones.push({ z, start: z === 1 ? 0 : t.zoneRanges[z - 1], end: t.zoneRanges[z] });
  return zones;
}
function buildZoneRow(zones) {
  sectionBar.innerHTML = '';
  const row = document.createElement('div');
  row.className = 'sec-row';
  for (const zn of zones) {
    const b = document.createElement('button');
    b.className = 'sec-btn';
    b.dataset.zone = zn.z; b.dataset.last = Math.max(0, zn.end - 1);
    b.textContent = 'Z' + zn.z;
    row.appendChild(b);
  }
  sectionBar.appendChild(row);
}
// The strip's collapse button: a small arrow at its top right. A tap folds the strip down to its
// coloured bars and a tap opens it again; only the view changes (the master Auto / On buttons are on the
// right bar and work either way). Kept in this browser (localStorage), shared by no other screen.
const SEC_MIN_KEY = 'sectionBarMinimized';
let _secMinimized = false;
try { _secMinimized = localStorage.getItem(SEC_MIN_KEY) === '1'; } catch (_) {}
function setSectionBarMinimized(min) {
  _secMinimized = !!min;
  try { localStorage.setItem(SEC_MIN_KEY, _secMinimized ? '1' : '0'); } catch (_) {}
  applySectionBarMinimized();
}
function applySectionBarMinimized() {
  sectionBar.classList.toggle('minimized', _secMinimized);
  const h = sectionBar.querySelector('.sec-handle');
  if (h) {
    const t = _secMinimized ? tr('Show the section buttons') : tr('Minimize the section buttons');
    h.title = t; h.setAttribute('aria-label', t);
  }
}
function ensureSectionHandle() {
  if (!sectionBar.querySelector('.sec-handle')) { // the rows are rebuilt when the section count changes
    const h = document.createElement('button');
    h.className = 'sec-handle';
    sectionBar.append(h); // after the section buttons, so the bar's first button is section 1 (it is placed by the CSS)
  }
  applySectionBarMinimized();
}
function renderSectionBar() {
  // Whenever a field is open, as AgOpenGPS shows them once a job starts (#681): each section
  // runs by its own state (a tap cycles Off, Auto, On) and the master buttons set them all.
  const secs = tick && tick.sections;
  const visible = !!(scene && scene.hasField && secs && secs.length);
  sectionBar.classList.toggle('open', visible);
  if (!visible) { _secCount = -1; return; } // force a rebuild when it reappears
  const zones = zoneLayout();
  const key = zones ? 'z' + JSON.stringify(zones) : secs.length;
  if (key !== _secCount) { if (zones) buildZoneRow(zones); else buildSectionRows(secs.length); _secCount = key; }
  for (const b of sectionBar.querySelectorAll('button[data-idx]'))
    b.style.background = SECTION_COLORS[secs[+b.dataset.idx]] || SECTION_COLORS[0];
  for (const b of sectionBar.querySelectorAll('button[data-zone]')) // zone colour = its last section
    b.style.background = SECTION_COLORS[secs[+b.dataset.last]] || SECTION_COLORS[0];
  sectionBar.classList.toggle('locked', !iHoldControl); // dim when we can't actuate
  ensureSectionHandle();
  renderIsobusSections();
}
// Under the section buttons: what the ISOBUS implement reports for its own sections
// (PGN 240), so a section that didn't follow its command shows (#312). One cell per
// implement section, which need not be the app's section count.
function renderIsobusSections() {
  const iso = statusBar && statusBar.isobus;
  let row = sectionBar.querySelector('.sec-iso');
  if (!iso || !iso.sections) { if (row) row.remove(); return; }
  if (!row || +row.dataset.n !== iso.reported.length) {
    if (row) row.remove();
    row = document.createElement('div');
    row.className = 'sec-iso'; row.dataset.n = iso.reported.length;
    const label = document.createElement('span');
    label.className = 'sec-iso-label'; label.textContent = 'ISOBUS';
    const cells = document.createElement('div');
    cells.className = 'sec-iso-cells';
    for (let i = 0; i < iso.reported.length; i++) {
      const c = document.createElement('div'); c.className = 'sec-iso-cell'; cells.appendChild(c);
    }
    row.appendChild(label); row.appendChild(cells);
    sectionBar.appendChild(row);
  }
  const cells = row.querySelectorAll('.sec-iso-cell');
  for (let i = 0; i < cells.length; i++) cells[i].classList.toggle('on', !!iso.reported[i]);
}
// Sprayer readout from the machine module: pressure, flow and the sections it has open (PGN 160),
// and the rate, target, pressure for the target, pressure limits and alarms it works out with
// the settings on its own page (PGN 161, sp.moduleChecks). The app has no sprayer settings.
// The alarm turns the strip red; the host sounds it. Shown while the module is heard.
const sprayerBar = document.getElementById('sprayerbar');
const SPRAYER_ALARMS = [ // SprayerAlarms bits, in order
  [1, tr('Low pressure')], [2, tr('High pressure')], [4, tr('Flow too low')], [8, tr('Flow too high')],
  [16, tr('Flow with the sections off')], [32, tr('No data from the sprayer')],
];
// The module's target rate (L/ha) is only shown: the valves are on / off and the pressure is
// set by hand. The actual rate is green within SPRAYER_RATE_TOLERANCE of it, orange outside.
const SPRAYER_RATE_TOLERANCE = 0.10;
// Each section: what the app asks (the section's relay bit) against what the module reports
// open. A small square per section in the section buttons' colours: green open, red closed,
// orange asked on but still closed, cyan asked off but still open. The module answers once a
// second, so the line naming a section it doesn't follow only shows once the difference has
// lasted SPRAYER_SECTION_LAG_MS.
// The relay bit is SectionControlService.IsCommandedOn: on by hand (1), auto on (2), and from
// the first moment of an on request (4, turning on: the look-ahead asks the valve early); off
// from the first moment of an off request (3, turning off) when look-ahead off is set, and
// still on through it when it is 0 (the turn-off delay, which the valve follows).
// With nothing to compare (no tick yet, or the module silent: "No data") the squares are grey
// and no section is named: the last sections a silent module reported are not its state now.
const SPRAYER_SECTION_LAG_MS = 2000;
const SPRAYER_NO_DATA = 32; // SprayerAlarms.NoData
const sprayerDiffSince = []; // per section: when the two started to differ (0 = they agree)
function sprayerSectionAsked(code, earlyOff) {
  return code === 1 || code === 2 || code === 4 || (code === 3 && !earlyOff);
}
function sprayerSections(sp, n) {
  const asked = tick && tick.sections, now = performance.now();
  const states = [], notOpened = [], notClosed = [];
  if (!asked || (sp.alarms & SPRAYER_NO_DATA)) {
    sprayerDiffSince.length = 0;
    for (let i = 0; i < n; i++) states.push('');
    return { states, warn: [] };
  }
  const earlyOff = !!(config && config.tool && config.tool.lookAheadOff > 0);
  for (let i = 0; i < n; i++) {
    const on = sprayerSectionAsked(asked[i], earlyOff), open = ((sp.sections >> i) & 1) === 1;
    states.push(on ? (open ? 's-on' : 's-goingon') : (open ? 's-goingoff' : 's-off'));
    if (on === open) { sprayerDiffSince[i] = 0; continue; }
    if (!sprayerDiffSince[i]) sprayerDiffSince[i] = now;
    if (now - sprayerDiffSince[i] >= SPRAYER_SECTION_LAG_MS) (on ? notOpened : notClosed).push(i + 1);
  }
  const warn = [];
  if (notOpened.length) warn.push(tr('Module did not open section {s}', { s: notOpened.join(', ') }));
  if (notClosed.length) warn.push(tr('Module did not close section {s}', { s: notClosed.join(', ') }));
  return { states, warn };
}
// The target and the pressure hint from the module (PGN 161): the module works out the
// pressure that gives its target at this speed; outside its limits, the speed that gives the
// target at that limit (flow grows with the square root of the pressure, so at a fixed rate
// the speed does too: v = v now × √(limit ÷ needed)).
function sprayerModuleTarget(sp, speed) {
  const rate = sp.targetLha;
  if (!(rate > 0)) return null;
  const head = tr('target {r} L/ha', { r: Math.round(rate) });
  const p = sp.pressureNeededBar;
  if (!(p > 0) || !(speed > 0.3)) return { rate, text: head };
  const kmhAt = limit => speed * 3.6 * Math.sqrt(limit / p);
  let hint;
  if (sp.maxPressureBar > 0 && p > sp.maxPressureBar)
    hint = tr('{p} bar needed, slow down to {v} km/h', { p: p.toFixed(1), v: kmhAt(sp.maxPressureBar).toFixed(1) });
  else if (sp.minPressureBar > 0 && p < sp.minPressureBar)
    hint = tr('{p} bar needed, speed up to {v} km/h', { p: p.toFixed(1), v: kmhAt(sp.minPressureBar).toFixed(1) });
  else hint = tr('set {p} bar', { p: p.toFixed(1) });
  return { rate, text: head + ' · ' + hint };
}
function renderSprayerBar() {
  const sp = statusBar && statusBar.sprayer;
  sprayerBar.classList.toggle('open', !!sp);
  if (!sp) return;
  const n = Math.max(1, Math.min(8, (config && config.tool && config.tool.numSections) || 5));
  if (+sprayerBar.dataset.n !== n) {
    sprayerBar.dataset.n = n;
    sprayerDiffSince.length = 0; // other sections now: a difference being timed was the old ones'
    sprayerBar.innerHTML = '<div class="spr-row"><span class="spr-val" translate="no"></span><div class="spr-cells"></div></div>'
      + '<div class="spr-row"><span class="spr-note"></span></div><div class="spr-warn"></div><div class="spr-msg"></div>';
    const val = sprayerBar.querySelector('.spr-val'); // value + unit pairs; units are symbols, not text
    for (const [cls, unit] of [['spr-p', ' bar  '], ['spr-f', ' L/min  '], ['spr-r', ' L/ha']]) {
      const b = document.createElement('b'); b.className = cls; val.appendChild(b);
      val.appendChild(document.createTextNode(unit));
    }
    const cells = sprayerBar.querySelector('.spr-cells');
    for (let i = 0; i < n; i++) { const c = document.createElement('div'); c.className = 'spr-cell'; cells.appendChild(c); }
  }
  const secs = sprayerSections(sp, n);
  const cells = sprayerBar.querySelectorAll('.spr-cell');
  for (let i = 0; i < cells.length; i++) cells[i].className = 'spr-cell ' + secs.states[i];
  // The module's L/ha (NaN while stopped, or from a module program without PGN 161).
  const speed = lastTick ? lastTick.speed : 0;
  const lha = sp.moduleChecks ? sp.rateLha : NaN;
  sprayerBar.querySelector('.spr-p').textContent = sp.pressureBar.toFixed(1);
  sprayerBar.querySelector('.spr-f').textContent = sp.flowLpm.toFixed(1);
  const rateEl = sprayerBar.querySelector('.spr-r');
  rateEl.textContent = Number.isFinite(lha) ? Math.round(lha) : '—';
  const target = sp.moduleChecks ? sprayerModuleTarget(sp, speed) : null;
  rateEl.classList.toggle('on-target', !!target && Number.isFinite(lha) && Math.abs(lha - target.rate) <= target.rate * SPRAYER_RATE_TOLERANCE);
  rateEl.classList.toggle('off-target', !!target && Number.isFinite(lha) && Math.abs(lha - target.rate) > target.rate * SPRAYER_RATE_TOLERANCE);
  const note = [];
  if (target) note.push(target.text);
  note.push(sp.totalLitres.toFixed(0) + ' L');
  if (!sp.masterOn) note.push(tr('master off'));
  sprayerBar.querySelector('.spr-note').textContent = note.join(' · ');
  sprayerBar.querySelector('.spr-warn').textContent = secs.warn.join(' · ');
  const msgs = SPRAYER_ALARMS.filter(([bit]) => sp.alarms & bit).map(([, text]) => text);
  sprayerBar.querySelector('.spr-msg').textContent = msgs.join(' · ');
  sprayerBar.classList.toggle('alarm', msgs.length > 0);
}
// Bottom nav. Swap icons only on change; reflect Tick toggle state.
function bnIcon(img, name) { const p = '/icons/' + name; if (img && !img.src.endsWith(p)) img.src = p; }
const TRAM_ICONS = ['TramOff.png', 'TramAll.png', 'TramLines.png', 'TramOuter.png'];
function renderBottomNav() {
  applyOnScreenButtons(); // U-Turn / Lateral glyphs follow field-open + display toggles
  const visible = !!(scene && scene.hasField); // only with a field open
  bottomNav.classList.toggle('open', visible);
  if (!visible) { bnFlags.classList.remove('open'); bnAb.classList.remove('open'); renderRefNudge(false); return; }
  // AB-line-dependent buttons appear only with an active track.
  const hasTrack = !!(tick && tick.activeTrackName);
  for (const el of bottomNav.querySelectorAll('.bn-abdep')) el.classList.toggle('hide', !hasTrack);
  renderRefNudge(hasTrack);
  const t = (tick && tick.tools) || {};
  document.getElementById('bn-skipnum').textContent = t.skipRows || 0;
  // Nudge readout (#93): driver-relative offset, cm (metric) / in (imperial), L/R side.
  const nudgeM = (tick && tick.op && tick.op.nudgeOffset) || 0;
  const nudgeAmt = Math.round(Math.abs(nudgeM) * (isMetric() ? 100 : 39.3701));
  document.getElementById('bn-nudgeval').textContent =
    nudgeAmt === 0 ? '0' : nudgeAmt + (nudgeM < 0 ? ' L' : ' R');
  // AgOpenGPS skip-button icons: normal / alternative / ignore worked tracks (#111).
  bnIcon(document.getElementById('bn-skip-ic'), ['YouSkipOff.png', 'YouSkipOn.png', 'YouSkipWorkedTracks.png'][t.skipMode | 0] || 'YouSkipOff.png');
  // Icon shows the PAINTING state, not the raw flag: sectionInHeadland (=Tool.
  // IsHeadlandSectionControl) true means sections AUTO-OFF in the headland (NOT
  // painted) → the "Off" icon; false means sections paint the headland → "On".
  bnIcon(document.getElementById('bn-secheadland-ic'), t.sectionInHeadland ? 'HeadlandSectionOff.png' : 'HeadlandSectionOn.png');
  bnIcon(document.getElementById('bn-headland-ic'), t.headlandOn ? 'HeadlandOn.png' : 'HeadlandOff.png');
  bnIcon(document.getElementById('bn-tram-ic'), TRAM_ICONS[t.tramMode || 0]);
  bottomNav.classList.toggle('locked', !iHoldControl);
}

// Right-nav operational toolbar: live indicators, colour-coded from the Tick's operational
// state; its buttons send the commands (js/control.js).
const RN = {
  root: document.getElementById('rightnav'),
  contourI: document.getElementById('rn-contour-i'), manualI: document.getElementById('rn-manual-i'),
  contourLock: document.getElementById('rn-contourlock'), contourLockI: document.getElementById('rn-contourlock-i'),
  autoI: document.getElementById('rn-auto-i'), youturnI: document.getElementById('rn-youturn-i'),
  isobus: document.getElementById('rn-isobus'), isobusI: document.getElementById('rn-isobus-i'),
  cycle: document.getElementById('rn-cycle'), cycleBack: document.getElementById('rn-cycleback'),
  allLines: document.getElementById('rn-alllines'), autoTrack: document.getElementById('rn-autotrack'), autoTrackI: document.getElementById('rn-autotrack-i'),
  steerI: document.getElementById('rn-steer-i'), readonly: document.getElementById('rn-readonly'),
  fold: document.getElementById('fold-right'),
};
// Swap an icon only when it actually changes (no per-frame churn).
function rnIcon(img, name) { if (img && !img.src.endsWith(name)) img.src = '/icons/' + name; }
function renderRightNav() {
  if (!RN.root) return;
  const op = tick && tick.op;
  if (!op || !scene || !scene.hasField) { RN.root.style.display = 'none'; RN.fold.hidden = true; return; }
  RN.root.style.display = 'flex';
  RN.fold.hidden = false; // shown on a small screen only (js/bar-folds.js)
  // Dim + hint when we don't hold control (buttons are no-ops then; the host also gates).
  RN.root.classList.toggle('locked', !iHoldControl);
  if (RN.readonly) RN.readonly.textContent = iHoldControl ? '' : tr('observing');
  // State carried by the icon image (On/Off/Gray PNGs).
  rnIcon(RN.contourI, op.contour ? 'ContourOn.png' : 'ContourOff.png');
  // Contour lock shows only in contour mode, and U-turn hides then (AgOpenGPS) (#110).
  RN.contourLock.style.display = op.contour ? '' : 'none';
  rnIcon(RN.contourLockI, scene.contourLocked ? 'ColorLocked.png' : 'ColorUnlocked.png');
  RN.youturnI.parentElement.style.display = op.contour ? 'none' : '';
  // Track picking (#336): shown as soon as the field has a line to pick, out of contour mode.
  // AgOpenGPS shows them only with a track active, so with none chosen yet (a field just
  // opened) there was no button to choose one by: two or more visible tracks, or one with
  // none active (the cycle buttons pick it, Auto Track picks the closest).
  const tl = scene.trackList || [];
  const visible = tl.filter(t => t.visible);
  const activeName = tick.activeTrackName || '';
  // Fork (T, 17 Dec 2026): shown whenever a field is open, even with no lines yet, from the first frame.
  const showPick = !op.contour;
  for (const b of [RN.cycle, RN.cycleBack, RN.autoTrack]) b.style.display = showPick ? '' : 'none';
  RN.allLines.style.display = showPick ? '' : 'none'; // show all lines (fork): js/all-lines.js
  allLinesWatch(op);
  rnIcon(RN.autoTrackI, tick.tools && tick.tools.autoTrack ? 'AutoTrack.png' : 'AutoTrackOff.png');
  // Dimmed while the SureTrack passes steer: they pick the closest one by themselves, and a press says so (the
  // host's answer, SureTrackController.RefusesAutoTrack; fork only).
  const sureTrackSteers = !!scene.sureTrackActiveRowSetId && (scene.sureTrackActivePassNumber > 0 || !(scene.tracks || []).length);
  RN.autoTrack.classList.toggle('disabled', sureTrackSteers);
  // Name and "n/total" after a cycle tap, like AgOpenGPS's guidance-line label.
  if (activeName !== rnLastTrack) {
    if (rnLastTrack !== null && Date.now() - rnCycleAt < 2000) {
      const apNum = scene.sureTrackActivePassNumber || 0; // an SureTrack pass: its number of the set's passes
      const n = apNum > 0 ? apNum : (visible.findIndex(t => t.name === activeName) + 1);
      const tot = apNum > 0 ? (scene.sureTrackPassCount || 0) : visible.length;
      flashHint(n > 0 ? activeName + '  ' + n + '/' + tot : activeName);
    }
    rnLastTrack = activeName;
  }
  rnIcon(RN.manualI, op.sectionManual ? 'ManualOn.png' : 'ManualOff.png');
  rnIcon(RN.autoI, op.sectionAuto ? 'SectionMasterOn.png' : 'SectionMasterOff.png');
  rnIcon(RN.youturnI, op.youturn ? 'YouTurnYes.png' : 'YouTurnNo.png');
  // ISOBUS task controller (#312): the button is there while its heartbeat is heard, like
  // AgOpenGPS. Idle = no implement with sections; otherwise section control on / off.
  const iso = statusBar && statusBar.isobus;
  RN.isobus.style.display = iso ? '' : 'none';
  if (iso) {
    rnIcon(RN.isobusI, !iso.sections ? 'IsobusSectionControlIdle.png'
      : iso.sectionControl ? 'IsobusSectionControlOn.png' : 'IsobusSectionControlOff.png');
    const tip = !iso.sections ? tr('ISOBUS: no implement')
      : iso.sectionControl ? tr('ISOBUS section control on ({n} sections)', { n: iso.sections })
      : tr('ISOBUS section control off ({n} sections)', { n: iso.sections });
    if (RN.isobus.title !== tip) RN.isobus.title = tip;
  }
  // U-turn direction + distance-to-trigger now render on-screen (see renderUTurnIndicator).
  // AutoSteer 3-state icon: grey (no track) / off-ready / on-engaged.
  rnIcon(RN.steerI, !op.autoSteerAvail ? 'AutoSteerGray.png' : op.autoSteer ? 'AutoSteerOn.png' : 'AutoSteerOff.png');
  // Engaged but the module isn't steering (kickout / switch / button): red, like
  // AgOpenGPS's steer circle (#126).
  RN.steerI.parentElement.classList.toggle('not-steering', !!(op.autoSteer && op.moduleNotSteering));
}

// Auto-U-turn approach indicator (upper-right): direction arrow + distance to trigger +
// turn-type glyph; shown while auto U-turn is on with a field and a track, except during a
// turn. Green with the distance while a turn is planned; orange with no distance when none is,
// as AgOpenGPS's button, so the direction can still be swapped then (#693). Turn type comes
// from config (Omega / Sagitta); distance honours the metric/imperial unit like the headland HUD.
const UTI = {
  root: document.getElementById('uturn-indicator'),
  arrow: document.getElementById('uti-arrow'),
  dist: document.getElementById('uti-distval'),
  typePath: document.getElementById('uti-typepath'),
};
// A tap on the arrow swaps the planned turn's direction, as in AgOpenGPS (SwapDirection, #411).
// The host replans the turn and the arrow follows the new path's side.
if (UTI.arrow) UTI.arrow.parentElement.addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation(); rnSend('youturn.direction');
});
const UTURN_GLYPH = {
  0: 'M7 34 Q7 20 20 20 Q33 20 33 34',         // Sagitta (default) — flatter rounded arch
  1: 'M9 34 L9 22 A11 11 0 0 1 31 22 L31 34',  // K-turn — squared/tighter inverted-U
  2: 'M15 34 A9 9 0 1 1 25 34',                 // Keyhole — loop centred over a narrow neck
};
function renderUTurnIndicator() {
  if (!UTI.root) return;
  const op = tick && tick.op;
  const planned = !!(op && op.distToTrigger > 0);
  const turning = !planned && !!(scene && scene.uTurnPath && scene.uTurnPath.length);
  const show = !!(scene && scene.hasField && op && op.youturn && tick.activeTrackName) && !turning;
  UTI.root.hidden = !show;
  if (!show) return;
  UTI.root.classList.toggle('none', !planned);
  UTI.dist.textContent = planned ? fmtUnit(op.distToTrigger, 'm', 0) : '—';
  UTI.arrow.classList.toggle('left', !!op.turnLeft);
  // The turn style is the method's before the planner; a planner turn has none, whatever a profile still holds.
  const style = document.body.classList.contains('fs-no-oldturn') ? 0 : (config && config.uturn && config.uturn.style) || 0;
  UTI.typePath.setAttribute('d', UTURN_GLYPH[style] || UTURN_GLYPH[0]);
}
