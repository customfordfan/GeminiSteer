// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The frame: renderSkia, the frame loop and its DOM updates, start.

function renderSkia(canvas, rp) {
  // A frame that threw (skFrame catches it) left its saves on this canvas: start from none, or the next frame's scale
  // and every transform after it would come on top of them (fork only).
  canvas.restoreToCount(1);
  canvas.clear(ckColor(mapIsDay ? MAP_CLEAR.day : MAP_CLEAR.night));
  canvas.save();
  canvas.scale(dpr, dpr); // work in CSS px so w2s + stroke widths match
  updateLineWidths(); // world-metre line weights × current zoom
  drawGroundTextureSk(canvas); // ground backdrop (under everything)
  drawSatelliteSk(canvas); // Bing aerial underlay while drawing a boundary on map
  drawImagerySk(canvas); // imagery overlays the ground where present
  drawCoverageSk(canvas);
  drawCoverageEdgeSk(canvas); // crisp vector perimeter over the raster (server-fed)
  drawGridSk(canvas);
  const outOfBounds = !!(tick && tick.op && tick.op.outOfBounds); // #494
  if (scene) {
    const selRing = boundaryMenuSelectedRing(), ticked = boundaryMenuTickedRings();
    for (let bi = 0; bi < scene.boundaries.length; bi++) {
      if (ticked && ticked.has(bi)) strokeFixedPtsSk(canvas, scene.boundaries[bi], true, SKP.boundaryTicked);
      if (bi === selRing) strokeFixedPtsSk(canvas, scene.boundaries[bi], true, SKP.boundarySel);
      // A low obstacle (a ditch): dark dashes over its colour, so it is told from a hard one (fork only; with
      // Fork Extras › Go around... off it is hard, as official).
      const low = !outOfBounds && scene.boundaryLow && scene.boundaryLow[bi] && extraOn(FX.OBSTACLES);
      strokeFixedPtsSk(canvas, scene.boundaries[bi], true,
        outOfBounds ? SKP.boundaryOut : low ? [boundaryRingPaint(bi), SKP.boundaryLow] : boundaryRingPaint(bi));
    }
    // Headland line shows only when the headland is ON (the bottom-nav headland button).
    if (scene.headland && tick && tick.tools && tick.tools.headlandOn)
      strokeFixedPtsSk(canvas, scene.headland, true, SKP.headland);
    drawExtraGuidelinesSk(canvas); // faint adjacent passes (under the bold lines)
    drawTramPassesSk(canvas); // the tram passes highlighted, orange (fork only)
    drawRowPathsSk(canvas);        // visible inactive individual finite rows (#292 / #954)
    drawSureTrackGuidanceSk(canvas); // cross-width SureTrack passes & guess-row seams (Phase 4)
    for (const l of scene.recordedPaths || []) strokeFixedPtsSk(canvas, l, false, SKP.recPath);   // #110
    for (const l of scene.contourStrips || []) strokeFixedPtsSk(canvas, l, false, SKP.contourStrip);
    drawContourRefSk(canvas);
    // The next pass after the turn. An AB line's is its A and B moved over, so it is drawn across the
    // field as the line steered is (extendAbLine): left as sent it began at A, far from where a turn
    // beyond A comes out.
    if (scene.nextTrack) strokeFixedPtsSk(canvas, extendAbLine(scene.nextTrack), false, SKP.next);
    if (scene.uTurnPath) strokeFixedPtsSk(canvas, scene.uTurnPath, false, SKP.uturn);
    // The way to the start of the pass (fork only): driven, like a turn; offered, dashed.
    if (scene.entryPath) strokeFixedPtsSk(canvas, scene.entryPath, false, scene.entryOffer ? SKP.entryOffer : SKP.uturn);
    // Purple reference (extended across the field). The reference is the edge between passes
    // (PassGeometry), so pass 0 lies half a width from it; only a track driven on the line
    // itself (boundary-follow) puts the magenta guidance on top of it, and then just the one
    // line shows. Matches the host's baseTrack = (display track is the reference) ? null : track.
    drawToolBandSk(canvas); // where the tool will land, under the lines
    const _onRef = scene.guidanceLine && scene.tracks.some(t => onPolyline(scene.guidanceLine, t.points));
    const _st = sureTrackLine(); // a SureTrack row or pass: one plain line, not extended (fork only)
    if (!_onRef && !_st) for (const tr of scene.tracks)
      strokeFixedPtsSk(canvas, extendAbLine(tr.points), false, SKP.reference);
    // Magenta current pass, extended across the field. The host's DisplayLine is only ~track
    // length (a 2-point offset AB); extendAbLine spans it full-field, so an offset pass isn't a
    // short stub. Curves are >2 points and already host-extended, so they pass through unchanged.
    drawTramPassShownSk(canvas); // the line followed is a tram pass: an orange glow under it (fork only)
    if (scene.guidanceLine)
      strokeFixedPtsSk(canvas, _st ? scene.guidanceLine : extendAbLine(scene.guidanceLine), false,
        [SKP.guidanceOutline, _st ? SKP.sureTrackLine : SKP.guidance]);
    drawActiveAbPointsSk(canvas);
    drawFlagsSk(canvas, scene.flags);
  }
  drawAllLinesSk(canvas); // show all lines (fork): js/all-lines.js
  drawRecordingMarkersSk(canvas); // live recorded-path dots (independent of the Scene)
  drawBoundaryRecordingSk(canvas); // live drive-around boundary line + dots
  drawSatBoundarySk(canvas); // live boundary-on-satellite polygon being drawn
  drawPolyObstacleSk(canvas); // live obstacle polygon being drawn
  drawAreaSelectionSk(canvas); // an area selected to see what is left to paint in it (fork)
  drawAbDrawPreviewSk(canvas); // #40 — A/B (orange/blue) dots for the AB/curve being drawn
  drawCurveMarksSk(canvas); // record-curve path dots (Set Point A → B)
  drawBoundaryCurvePreviewSk(canvas); // Bnd. Curve: the chosen way round (#450)
  drawDrawingSk(canvas); // live draw-on-map AB/curve preview
  drawHeadlandDrawSk(canvas); // live headland draw preview (Field Builder stage 2)
  drawHeadlandSegEditLinesSk(canvas); // headland-editor offset lines (yellow/red) while editing
  drawTramLinesSk(canvas); // generated tram lines (orange) when tram display on / editing
  drawEditHandlesSk(canvas); // stage-4 on-map edit handles (drag points to reshape)
  if (!implementPictureSk(canvas)) drawHitchSk(canvas); // the implement's picture, else its hitch line (under the tool footprint)
  toolFootprintSk(canvas);
  implementGpsSk(canvas); // the real implement from its own GPS, beside the model's (fork)
  implementSteerPathSk(canvas); // the implement's predicted path while the tractor is steered for it (fork, phase 8)
  if (rp) { vehicleSk(canvas, rp); svennArrowSk(canvas, rp); }
  drawGoalSk(canvas); // #95 — Pure Pursuit target (over the vehicle)
  lightbarSk(canvas); // screen-space overlay, still inside the dpr scale
  if (outOfBounds) canvas.drawRect(CK.LTRBRect(4, 4, vw - 4, vh - 4), SKP.outFrame); // #494
  canvas.restore();
}
// The single render loop. Window rAF (not surface.requestAnimationFrame) so it
// survives surface recreation on resize and runs even before CanvasKit finishes
// loading (DOM overlays update regardless; the GL map draws once skSurface exists).
// Frame cap (#408): the picture changes with the 10 Hz pose and its extrapolation at field
// speeds, so the map is drawn at 30 fps; drawing at the display's rate (60-120 Hz) only heats
// the tablet. While the operator handles it (a press, a drag or pinch, the wheel, a key) and
// shortly after, every frame is drawn, so panning and zooming stay smooth.
const FRAME_CAP_FPS = 30, FULL_RATE_AFTER_INPUT_MS = 300;
let _frameLast = 0, _fullRateUntil = 0;
// A slow map must not take the page from the host. A frame holds the page's one thread: while it
// draws, nothing else runs, not the host's frames (the tractor, the guidance) nor the presence
// heartbeat that keeps control (control.js: 1.5 s without one and the host turns AutoSteer off).
// On an older PC a boundary curve's map took 110 ms a frame; the page's messages waited behind
// the drawing, the screen froze, and once AutoSteer went off ("presence lost (deadman)"). So a
// frame that took longer than half a 30 fps frame is followed by a third of its time without
// drawing (FRAME_REST): at least a quarter of the time is left for the rest, at any rate (also
// while the map is handled). The host's frames take a millisecond or less each. As long again,
// as it was, halved the frame rate of every screen whose map takes 17 to 33 ms: a tablet's 28 ms
// frames came every 67 ms, 15 a second where 20 fit (a tester's Surface, 3 Dec 2026).
const FRAME_REST = 1 / 3;
let _frameEnd = 0, _frameCost = 0;
function noteInput(e) {
  if (e.type === 'pointermove' && !e.buttons) return; // a hover is not handling the map
  _fullRateUntil = performance.now() + FULL_RATE_AFTER_INPUT_MS;
}
for (const t of ['pointerdown', 'pointermove', 'pointerup', 'wheel', 'keydown'])
  addEventListener(t, noteInput, { capture: true, passive: true });
let _overlayError = '';
// The map as this frame drew it, for the Bug Report's Take Screenshot: read from the GL surface
// right after the draw (a WebGL canvas is cleared once shown, so it can't be read later), as a 2D
// canvas. Nothing runs per frame unless a picture was asked for.
let _mapPictureWaiters = [];
function mapPictureCanvas() {
  return new Promise((resolve, reject) => {
    if (!skSurface || CardPane.coversMap) { reject(new Error('map not drawn')); return; }
    const w = { resolve, reject };
    _mapPictureWaiters.push(w);
    setTimeout(() => { const i = _mapPictureWaiters.indexOf(w); if (i >= 0) { _mapPictureWaiters.splice(i, 1); reject(new Error('map not drawn')); } }, 2000);
  });
}
function giveMapPictures() {
  const waiters = _mapPictureWaiters; _mapPictureWaiters = [];
  let img = null, cv = null;
  try {
    img = skSurface.makeImageSnapshot();
    const width = img.width(), height = img.height();
    const px = img.readPixels(0, 0, { width, height, colorType: CK.ColorType.RGBA_8888,
      alphaType: CK.AlphaType.Unpremul, colorSpace: CK.ColorSpace.SRGB });
    if (px) {
      cv = document.createElement('canvas'); cv.width = width; cv.height = height;
      cv.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(px.buffer, px.byteOffset, px.length), width, height), 0, 0);
    }
  } catch (_) { cv = null; }
  finally { if (img) img.delete(); }
  for (const w of waiters) cv ? w.resolve(cv) : w.reject(new Error('no picture'));
}
// After each frame: the map drawn gives its picture; not drawn (the card drawer went full over it after
// the picture was asked for) the waiters are told at once, not after their 2 s (Sourcery on fork #643).
function answerMapPictures(drawn) {
  if (!_mapPictureWaiters.length) return;
  if (drawn) { giveMapPictures(); return; }
  const waiters = _mapPictureWaiters; _mapPictureWaiters = [];
  for (const w of waiters) w.reject(new Error('map not drawn'));
}
function skFrame(ts) {
  // rAF runs at the display's rate; a frame that comes too soon is skipped whole (map and DOM
  // overlays). _frameLast advances by the interval, so the average holds on any refresh rate
  // (30 on a 144 Hz screen); the 2 ms tolerance absorbs rAF jitter.
  noteRaf();
  if (typeof ts === 'number') {
    if (_frameCost > 500 / FRAME_CAP_FPS && ts - _frameEnd < _frameCost * FRAME_REST) { requestAnimationFrame(skFrame); return; }
    if (ts < _fullRateUntil) _frameLast = ts;
    else {
      const interval = 1000 / FRAME_CAP_FPS, since = ts - _frameLast;
      if (since < interval - 2) { requestAnimationFrame(skFrame); return; }
      _frameLast = since > interval * 2 ? ts : _frameLast + interval;
    }
  }
  // Client render rate over a ~500 ms window (shown on the GPS-detail card).
  const _now = performance.now();
  if (_fpsT0 === 0) _fpsT0 = _now;
  else { _fpsFrames++; const dt = _now - _fpsT0; if (dt >= 500) { fps = _fpsFrames * 1000 / dt; _fpsFrames = 0; _fpsT0 = _now; } }
  noteFrameStart(_now);      // where the frame's time goes, for the bug report dump (alerts.js)
  const rp = updateCamera(); // follow mode + rotation + perspM, once per frame
  maybeSaveView();           // persist tilt/zoom changes (debounced) — issue #35
  sampleCurveMark();         // drop record-curve path dots as the vehicle drives
  renderQabPoint();          // Quick AB's 'Record from' choice, while the implement's GPS is heard (fork only)
  noteCameraMs(performance.now() - _now);
  rollFrame++;               // every frame, the map drawn or not: an implement's wheels roll from the frame before only (fork)
  // Under a full card drawer the map isn't seen, so it isn't drawn (a tablet's battery); the
  // first frame after it opens draws from the latest state.
  const mapDrawn = !!skSurface && !CardPane.coversMap;
  if (mapDrawn) {
    const _t0 = performance.now();
    try { renderSkia(skSurface.getCanvas(), rp); skSurface.flush(); noteDrawMs(performance.now() - _t0); }
    catch (e) { ckStatus = 'render err: ' + (e && e.message || e); }
  }
  answerMapPictures(mapDrawn);
  // DOM overlays (independent of the GL surface). One that throws must not end the frame
  // loop (a page loaded with a field and a line open could do that before CanvasKit was up):
  // the next frame is always asked for, and an error is reported once per message.
  const _o0 = performance.now();
  try {
    CardPane.render();
    updateLightbarText();
    XteFilter.render(); // the light bar's number a button while the XTE display filter is on; its panel's live line
    updateTramLights();
    updatePassHud();
    updateHeadlandHud();
    updateContourAheadHud();
    renderStatusBar();
    renderSimBar();
    renderSectionBar();
    renderBottomNav();
    renderSettings();
    renderRightNav();
    renderUTurnIndicator();
    renderAbDotLabels(); // #40 — letters beside the dropped AB/curve points
    renderRoll();
    renderCampad();
    renderCharts();
    renderRollCorr();
    renderTractorTurn();
    renderOffsetFix();
  } catch (e) {
    const msg = String(e && e.message || e);
    if (msg !== _overlayError) { _overlayError = msg; console.error('[frame] overlay error', e); }
  }
  _frameEnd = performance.now(); _frameCost = _frameEnd - _now;
  noteOverlayMs(performance.now() - _o0);
  requestAnimationFrame(skFrame);
}
// Start the connection and CanvasKit only now, with every script loaded: their callbacks reach into all of them.
transport.start();
// The frame rate test (js/fps-test.js; fork only), only when the address asks for it: http://<host>:5174/?fpstest
if (/[?&]fpstest(?:[=&]|$)/.test(location.search)) startFpsTest();
if (typeof CanvasKitInit === 'function') {
  CanvasKitInit({ locateFile: f => '/vendor/' + f }).then(ck => {
    CK = ck;
    buildSkPaints();
    recreateSkSurface();
    ckStatus = skSurface ? 'ready (Skia WebGL)' : 'no WebGL surface';
  }).catch(e => { ckStatus = 'load error: ' + e.message; });
} else {
  ckStatus = 'loader missing';
}
// How this browser draws (alerts.js, for the bug report dump): once the frame rate has settled,
// then every minute, so a reconnected or long-running page is current too.
setTimeout(sendClientDiag, 10000);
setInterval(sendClientDiag, 60000);
// A newer beta (update-check.js; fork only): a look every 6 hours, which the function itself keeps to.
setTimeout(UpdateCheck.look, 10000);
setInterval(UpdateCheck.look, 60000);
skFrame();
