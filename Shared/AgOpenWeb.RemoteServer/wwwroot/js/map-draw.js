// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Skia map layers: lines and tracks, recording and drawing previews, flags, grid (and its step), hitch, vehicle, ground texture, imagery.

// ---- Skia (CanvasKit) render: the vector layers. Works in CSS px (canvas.scale(dpr)),
//      reusing w2s. ----
// CanvasKit 0.41: Path is immutable (no moveTo/reset) — build via MakeFromCmds
// (flat [VERB,x,y,...]) for polylines; drawLine for single segments.
// True when line `a` lies on polyline `b`: its middle point is within 5 cm of it.
function onPolyline(a, b) {
  if (!a || a.length < 2 || !b || b.length < 2) return false;
  const m = a.length === 2
    ? { e: (a[0].e + a[1].e) / 2, n: (a[0].n + a[1].n) / 2 } : a[a.length >> 1];
  for (let i = 0; i + 1 < b.length; i++) {
    const p = b[i], q = b[i + 1], de = q.e - p.e, dn = q.n - p.n, l2 = de * de + dn * dn;
    const u = l2 ? Math.max(0, Math.min(1, ((m.e - p.e) * de + (m.n - p.n) * dn) / l2)) : 0;
    if (Math.hypot(m.e - p.e - u * de, m.n - p.n - u * dn) < 0.05) return true;
  }
  return false;
}
// `paint` may be a list of paints, drawn in order on the one path (a shadow, then the line).
function strokePtsSk(canvas, pts, close, paint) {
  if (!pts || pts.length < 2) return;
  strokePtsSk3D(canvas, pts, close, paint);
}
// strokePtsSk for a line that is never changed in place: the Scene's (the host replaces its
// arrays, the page never edits them) or one made from it once. A long one is drawn from its copy
// without the points that add nothing to the picture (drawnPts). Not for a line being drawn or
// edited on the page (its points move or grow in place, and the copy would not follow).
function strokeFixedPtsSk(canvas, pts, close, paint) {
  if (!pts || pts.length < 2) return;
  strokePtsSk3D(canvas, drawnPts(pts), close, paint);
}
// A long line is drawn from a copy without the points that add nothing to the picture. A curve
// from the host carries a point about every metre: a boundary curve round a 2 km fence has 2,249,
// and its 20 extra guidelines up to 2,200 each, most of them on the straight stretches between
// the fence's corners. Projecting and stroking all of them on every frame took ~110 ms a frame on
// an older PC (Intel HD 4000): the map fell to 7 frames a second, the host's frames waited behind
// the drawing (the screen froze) and the page missed its presence heartbeat (AutoSteer off,
// "presence lost (deadman)"). The copy keeps every point more than 2 mm off the line between its
// neighbours (Douglas-Peucker; 0.4 px at the closest zoom, 200 px/m), so the line looks the same;
// it is made once per array (a WeakMap on the array itself).
const SIMPLIFY_MIN_PTS = 64, SIMPLIFY_TOL_M = 0.002;
const _drawnPts = new WeakMap();
function drawnPts(pts) {
  if (pts.length < SIMPLIFY_MIN_PTS) return pts;
  let s = _drawnPts.get(pts);
  if (!s) { s = simplifyPolyline(pts, SIMPLIFY_TOL_M); _drawnPts.set(pts, s); }
  return s;
}
// Douglas-Peucker: which of the points (xs[i], ys[i]) to keep so that none of the others lies more
// than `tol` from the chord of the stretch it is in; the first and last are always kept.
// Iterative, so a long line can't overflow the stack.
function dpKeep(xs, ys, tol) {
  const n = xs.length, keep = new Uint8Array(n);
  keep[0] = 1; keep[n - 1] = 1;
  const stack = [0, n - 1];
  while (stack.length) {
    const b = stack.pop(), a = stack.pop();
    if (b - a < 2) continue;
    const ax = xs[a], ay = ys[a], dx = xs[b] - ax, dy = ys[b] - ay, len = Math.hypot(dx, dy);
    let worst = -1, wi = -1;
    for (let i = a + 1; i < b; i++) {
      const d = len > 1e-9 ? Math.abs(dx * (ys[i] - ay) - dy * (xs[i] - ax)) / len
        : Math.hypot(xs[i] - ax, ys[i] - ay); // a closed stretch: its end is its start
      if (d > worst) { worst = d; wi = i; }
    }
    if (worst > tol) { keep[wi] = 1; stack.push(a, wi, wi, b); }
  }
  return keep;
}
// {e, n} points without those within `tol` metres of the line through their neighbours.
function simplifyPolyline(pts, tol) {
  const n = pts.length, xs = new Float64Array(n), ys = new Float64Array(n);
  for (let i = 0; i < n; i++) { xs[i] = pts[i].e; ys[i] = pts[i].n; }
  const keep = dpKeep(xs, ys, tol), out = [];
  for (let i = 0; i < n; i++) if (keep[i]) out.push(pts[i]);
  return out;
}
// The same on a screen polyline ([x, y] px), on every frame: a curve's points a metre apart are
// a pixel or less apart when the map is zoomed out, and Skia strokes every one of them (the
// most of a frame's time with a long curve's extra guidelines). A quarter of a pixel is not seen.
const SCREEN_SIMPLIFY_MIN_PTS = 32, SCREEN_SIMPLIFY_TOL_PX = 0.25;
function simplifyScreen(sub) {
  const n = sub.length;
  if (n < SCREEN_SIMPLIFY_MIN_PTS) return sub;
  const xs = new Float64Array(n), ys = new Float64Array(n);
  for (let i = 0; i < n; i++) { xs[i] = sub[i][0]; ys[i] = sub[i][1]; }
  const keep = dpKeep(xs, ys, SCREEN_SIMPLIFY_TOL_PX), out = [];
  for (let i = 0; i < n; i++) if (keep[i]) out.push(sub[i]);
  return out;
}
// Extend a 2-point AB line far past both ends so the reference line spans the field instead of
// being a short stub (issue #37). Curves (>2 points) pass through unchanged. The viewport clip
// in strokePtsSk3D bounds the draw cost of the now-long line. AB_EXTEND covers any field.
const AB_EXTEND = 3000; // metres added beyond each endpoint
function extendAbLine(pts) {
  if (!pts || pts.length !== 2) return pts;
  const a = pts[0], b = pts[1];
  let dx = b.e - a.e, dy = b.n - a.n;
  const len = Math.hypot(dx, dy);
  if (len < 1e-6) return pts;
  dx /= len; dy /= len;
  return [
    { e: a.e - dx * AB_EXTEND, n: a.n - dy * AB_EXTEND },
    { e: b.e + dx * AB_EXTEND, n: b.n + dy * AB_EXTEND },
  ];
}
// Perspective path for strokePtsSk: a vertex behind the tilted camera (w < EPS)
// projects through w2s with a negative w → a mirrored ghost segment (the same bug
// clipNear() fixes for single grid segments). So walk the polyline in WORLD space,
// split it at every near-plane crossing, and stroke each continuous front-facing run
// in screen space — only ever feeding w2s points that are in front of the camera.
// Clip a screen-space polyline to the viewport (+margin) into connected sub-polylines. Under
// tilt a line recedes to the horizon vanishing point, so its PROJECTED length — and a dashed
// stroke's dash count — is effectively unbounded, which collapsed FPS. Clipping bounds the work
// to on-screen length. Cohen–Sutherland per segment, re-joining contiguous pieces. [x,y] arrays.
function clipScreenPolyline(pts, margin) {
  const x0 = -margin, y0 = -margin, x1 = vw + margin, y1 = vh + margin;
  const code = (x, y) => (x < x0 ? 1 : x > x1 ? 2 : 0) | (y < y0 ? 4 : y > y1 ? 8 : 0);
  const out = [];
  let cur = null;
  for (let i = 0; i + 1 < pts.length; i++) {
    let ax = pts[i][0], ay = pts[i][1], bx = pts[i + 1][0], by = pts[i + 1][1];
    let ca = code(ax, ay), cb = code(bx, by), accept = false;
    for (let g = 0; g < 8; g++) {
      if (!(ca | cb)) { accept = true; break; }   // both inside
      if (ca & cb) break;                          // both outside the same edge → reject
      const c = ca || cb; let nx, ny;
      if (c & 8) { nx = ax + (bx - ax) * (y1 - ay) / (by - ay); ny = y1; }
      else if (c & 4) { nx = ax + (bx - ax) * (y0 - ay) / (by - ay); ny = y0; }
      else if (c & 2) { ny = ay + (by - ay) * (x1 - ax) / (bx - ax); nx = x1; }
      else { ny = ay + (by - ay) * (x0 - ax) / (bx - ax); nx = x0; }
      if (c === ca) { ax = nx; ay = ny; ca = code(ax, ay); }
      else { bx = nx; by = ny; cb = code(bx, by); }
    }
    if (!accept) { if (cur) { out.push(cur); cur = null; } continue; }
    if (cur && Math.abs(cur[cur.length - 1][0] - ax) < 0.5 && Math.abs(cur[cur.length - 1][1] - ay) < 0.5)
      cur.push([bx, by]);
    else { if (cur) out.push(cur); cur = [[ax, ay], [bx, by]]; }
  }
  if (cur) out.push(cur);
  return out;
}
function strokePtsSk3D(canvas, pts, close, paint) {
  const cmds = [];
  lineCmds(pts, close, cmds);
  strokeCmdsSk(canvas, cmds, paint);
}
// One path from path commands, stroked with each paint in turn.
function strokeCmdsSk(canvas, cmds, paint) {
  if (!cmds.length) return;
  const path = CK.Path.MakeFromCmds(cmds);
  if (!path) return;
  if (Array.isArray(paint)) for (const p of paint) canvas.drawPath(path, p);
  else canvas.drawPath(path, paint);
  path.delete();
}
// The path commands of a line's parts in front of the camera and on the screen, added to `cmds`
// (a contour each), so several lines can go in one path.
function lineCmds(pts, close, cmds) {
  const EPS = 1.0;
  const n = pts.length;
  const wOf = (p) => pw(p.e, p.n);
  // World point where segment a→b crosses the near plane (a, b straddle it).
  const cross = (a, b, wa, wb) => {
    const t = (EPS - wa) / (wb - wa);
    return [a.e + (b.e - a.e) * t, a.n + (b.n - a.n) * t];
  };
  let run = [];
  const flush = () => {
    // Clip the front-facing screen run to the viewport before stroking — bounds a dashed
    // line's dash flattening (and stroke fill) to on-screen length, the tilt FPS fix.
    if (run.length >= 2) {
      for (const clipped of clipScreenPolyline(run, 48)) {
        if (clipped.length < 2) continue;
        const sub = simplifyScreen(clipped);
        for (let i = 0; i < sub.length; i++)
          cmds.push(i === 0 ? CK.MOVE_VERB : CK.LINE_VERB, sub[i][0], sub[i][1]);
      }
    }
    run = [];
  };
  const segCount = close ? n : n - 1;
  for (let i = 0; i < segCount; i++) {
    const a = pts[i], b = pts[(i + 1) % n];
    const wa = wOf(a), wb = wOf(b);
    const aFront = wa >= EPS, bFront = wb >= EPS;
    if (aFront && bFront) {                       // whole segment in front
      if (run.length === 0) run.push(w2s(a.e, a.n));
      run.push(w2s(b.e, b.n));
    } else if (aFront && !bFront) {               // exits behind: clip end, break run
      if (run.length === 0) run.push(w2s(a.e, a.n));
      const c = cross(a, b, wa, wb);
      run.push(w2s(c[0], c[1]));
      flush();
    } else if (!aFront && bFront) {               // enters from behind: start at clip
      flush();
      const c = cross(a, b, wa, wb);
      run.push(w2s(c[0], c[1]));
      run.push(w2s(b.e, b.n));
    } else {                                      // wholly behind: nothing to draw
      flush();
    }
  }
  flush();
}
// Field flags — filled dot (0.8 m radius, min 4 px) + dark outline,
// coloured by the flag's hex. Skips flags behind the tilted camera (near-plane).
// Live recorded-path markers (Recorded Path → Record). The host streams the points
// captured so far on the RecordedPath frame; draw each as a dot so the path is visible
// as it's driven.
function drawRecordingMarkersSk(canvas) {
  const r = recPath;
  if (!r || !r.recordingPoints || r.recordingPoints.length < 2) return;
  const pts = r.recordingPoints;
  const rad = Math.max(3, 0.4 * pxPerM);
  SKP.flagFill.setColor(ckColor('#FFD040')); // recorded-path yellow
  for (let i = 0; i + 1 < pts.length; i += 2) {
    const e = pts[i], n = pts[i + 1];
    if (pw(e, n) < 1.0) continue; // behind camera
    const xy = w2s(e, n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
  }
}
// Contour mode: the strip being followed, as points — green, yellow when locked
// (AgOpenGPS CContour.DrawContourLine) (#110).
function drawContourRefSk(canvas) {
  const pts = scene && scene.contourRef;
  if (!pts || !pts.length) return;
  SKP.flagFill.setColor(ckColor(scene.contourLocked ? 'rgb(251,235,107)' : 'rgb(77,250,0)'));
  const rad = scene.contourLocked ? 2.5 : 2;
  for (const p of pts) {
    if (pw(p.e, p.n) < 1.0) continue; // behind camera
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
  }
}
// Live drive-around boundary (Boundary → Drive Around): the points captured so far,
// streamed on the Boundary frame. Draw a connecting line + dots so it's visible as it's
// driven.
function drawBoundaryRecordingSk(canvas) {
  const b = boundary;
  if (!b || !b.recordingPoints || b.recordingPoints.length < 2) return;
  const flat = b.recordingPoints;
  const pts = [];
  for (let i = 0; i + 1 < flat.length; i += 2) pts.push({ e: flat[i], n: flat[i + 1] });
  if (pts.length >= 2) strokePtsSk(canvas, pts, false, SKP.boundary);
  const rad = Math.max(3, 0.35 * pxPerM);
  SKP.flagFill.setColor(ckColor('#E05220'));
  for (const p of pts) {
    if ((pw(p.e, p.n)) < 1.0) continue;
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
  }
}
// Extra guidelines — the adjacent passes either side of the followed line,
// when Display.ExtraGuidelines is on, faint green over a shadow, with a zoom gate so the lines
// don't collapse into a band. The host builds them from the reference like the pass itself
// (#450): a curve keeps its shape at corners, and the spacing is width − overlap with the tool
// offset on alternate sides. An AB line's come as two points each and are drawn across the field.
// A guideline that doesn't enter the field is not drawn (fork): round a boundary curve the passes
// on the fence's outer side are rings outside the field, eight of the twenty on Tapada da Casa's.
function drawExtraGuidelinesSk(canvas) {
  const d = config && config.display;
  if (!d || !d.extraGuidelines) return;
  const line = scene && scene.guidanceLine; // the followed pass
  if (!line || line.length < 2) return;
  const toolW = toolWidthM();
  if (toolW < 0.1 || toolW * pxPerM < 3) return; // zoom gate: skip when passes < ~3 px apart
  // All the lines in one path, drawn once with the shadow and once with the green: Skia strokes a
  // path that bends through a mask the size of the path on the screen, and a boundary curve's
  // guidelines each go round the field, a screen-sized mask each, forty a frame with ten each side.
  const cmds = [], outer = outerBoundary();
  for (const gl of scene.guideLines || []) {
    if (!gl || gl.length < 2 || (outer && !entersField(gl, outer))) continue;
    const pts = extendAbLine(gl);
    if (pts && pts.length >= 2) lineCmds(drawnPts(pts), false, cmds);
  }
  strokeCmdsSk(canvas, cmds, [SKP.extraGuideShadow, SKP.extraGuide]);
}
// The tram passes highlighted (fork only; Tool > Tram > Highlight tram passes, TramPassRule on the host): one pass in
// every tram width over the pass width, a few each side of the pass shown, built on the host as the extra guidelines
// are, so they keep a curve's shape. Orange over a dark edge, whether or not the extra guidelines are shown; one that
// doesn't enter the field is not drawn, and none when they come closer than 6 px on the screen.
function drawTramPassesSk(canvas) {
  const lines = scene && scene.tramPasses;
  if (!lines || !lines.length || !scene.guidanceLine) return;
  const apart = toolWidthM() * (scene.tramEvery || 0);
  if (apart * pxPerM < 6) return; // zoom gate
  const cmds = [], outer = outerBoundary();
  for (const tl of lines) {
    if (!tl || tl.length < 2 || (outer && !entersField(tl, outer))) continue;
    const pts = extendAbLine(tl);
    if (pts && pts.length >= 2) lineCmds(drawnPts(pts), false, cmds);
  }
  strokeCmdsSk(canvas, cmds, [SKP.tramPassShadow, SKP.tramPass]);
}
// The pass shown is a tram pass (fork only): a wide orange glow under the line followed, drawn just before it.
function drawTramPassShownSk(canvas) {
  if (!scene || !scene.onTramPass || !scene.guidanceLine) return;
  strokeFixedPtsSk(canvas, extendAbLine(scene.guidanceLine), false, SKP.tramPassShown);
}
// The field's outer boundary ring from the Scene, or null with none (the inner rings follow it).
function outerBoundary() {
  const b = scene && scene.boundaries;
  if (!b || !b.length || b[0].length < 3) return null;
  const k = scene.boundaryKind ? scene.boundaryKind[0] : (scene.boundaryInner && scene.boundaryInner[0] ? 1 : 0);
  return k === 0 ? b[0] : null;
}
// Whether a guideline enters the field. An AB line's (two points, drawn across the field): the
// boundary has corners on both sides of it. A curve's: one of its points is inside the boundary
// (up to 256 of them looked at first, one every few metres round a field), or, with none of those
// inside, one of its pieces crosses the boundary: a pass across a narrow part of the field between
// two points looked at was left out (Sourcery on fork #206). Each piece is tested against the edges
// of the boundary's cells it lies in (`ringGrid`), not every edge. Kept per line (the Scene's arrays
// are replaced, not changed, with the boundary).
const _entersField = new WeakMap();
function entersField(gl, outer) {
  let r = _entersField.get(gl);
  if (r !== undefined) return r;
  if (gl.length === 2) {
    const a = gl[0], b = gl[1], de = b.e - a.e, dn = b.n - a.n;
    let left = false, right = false;
    for (const p of outer) {
      const s = de * (p.n - a.n) - dn * (p.e - a.e);
      if (s > 0) left = true; else if (s < 0) right = true;
      if (left && right) break;
    }
    r = left && right;
  } else {
    const g = ringGrid(outer);
    const step = Math.max(1, Math.ceil(gl.length / 256));
    r = false;
    for (let i = 0; i < gl.length && !r; i += step) {
      const p = gl[i];
      r = p.e >= g.e0 && p.e <= g.e1 && p.n >= g.n0 && p.n <= g.n1 && insideRing(p.e, p.n, outer);
    }
    for (let i = 1; i < gl.length && !r; i++) r = crossesRing(gl[i - 1], gl[i], outer, g);
  }
  _entersField.set(gl, r);
  return r;
}
// The boundary's edges in a grid of cells over its box (up to 64 a side), made once per ring: each
// cell lists the edges whose box overlaps it (an edge by the index of its first point).
const _ringGrid = new WeakMap();
function ringGrid(ring) {
  let g = _ringGrid.get(ring);
  if (g) return g;
  let e0 = Infinity, e1 = -Infinity, n0 = Infinity, n1 = -Infinity;
  for (const p of ring) { e0 = Math.min(e0, p.e); e1 = Math.max(e1, p.e); n0 = Math.min(n0, p.n); n1 = Math.max(n1, p.n); }
  const k = Math.max(1, Math.min(64, Math.ceil(Math.sqrt(ring.length))));
  g = { e0, e1, n0, n1, k, cw: Math.max((e1 - e0) / k, 1e-9), ch: Math.max((n1 - n0) / k, 1e-9), cells: [] };
  for (let c = 0; c < k * k; c++) g.cells.push([]);
  for (let i = 0; i < ring.length; i++) {
    const a = ring[i], b = ring[(i + 1) % ring.length];
    forCells(g, Math.min(a.e, b.e), Math.max(a.e, b.e), Math.min(a.n, b.n), Math.max(a.n, b.n), c => { g.cells[c].push(i); return false; });
  }
  _ringGrid.set(ring, g);
  return g;
}
// Calls f with each cell of the grid that the box overlaps, until f returns true; returns that.
function forCells(g, emin, emax, nmin, nmax, f) {
  if (emax < g.e0 || emin > g.e1 || nmax < g.n0 || nmin > g.n1) return false;
  const cell = (v, v0, w) => Math.min(g.k - 1, Math.max(0, Math.floor((v - v0) / w)));
  const x0 = cell(emin, g.e0, g.cw), x1 = cell(emax, g.e0, g.cw), y0 = cell(nmin, g.n0, g.ch), y1 = cell(nmax, g.n0, g.ch);
  for (let y = y0; y <= y1; y++) for (let x = x0; x <= x1; x++) if (f(y * g.k + x)) return true;
  return false;
}
// Whether the piece a-b crosses an edge of the ring (a crossing, not a touch).
function crossesRing(a, b, ring, g) {
  return forCells(g, Math.min(a.e, b.e), Math.max(a.e, b.e), Math.min(a.n, b.n), Math.max(a.n, b.n), c => {
    for (const i of g.cells[c]) if (piecesCross(a, b, ring[i], ring[(i + 1) % ring.length])) return true;
    return false;
  });
}
function piecesCross(a, b, c, d) {
  const side = (p, q, r) => (q.e - p.e) * (r.n - p.n) - (q.n - p.n) * (r.e - p.e);
  const s1 = side(c, d, a), s2 = side(c, d, b), s3 = side(a, b, c), s4 = side(a, b, d);
  return (s1 > 0 && s2 < 0 || s1 < 0 && s2 > 0) && (s3 > 0 && s4 < 0 || s3 < 0 && s4 > 0);
}
// Even-odd point-in-polygon on a ring of {e, n} points.
function insideRing(e, n, ring) {
  let inside = false;
  for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
    const a = ring[i], b = ring[j];
    if ((a.n > n) !== (b.n > n) && e < (b.e - a.e) * (n - a.n) / (b.n - a.n) + a.e) inside = !inside;
  }
  return inside;
}
// Visible inactive individual finite row paths (#292 / #954), batched in one Skia path.
function drawRowPathsSk(canvas) {
  const rows = scene && scene.rowPaths;
  if (!rows || !rows.length) return;
  const cmds = [];
  for (const r of rows) {
    if (r && r.length >= 2) lineCmds(drawnPts(r), false, cmds);
  }
  if (cmds.length) strokeCmdsSk(canvas, cmds, [SKP.rowPath]);
}
// Synthesized cross-width SureTrack guidance passes and guess-row seams (Phase 4), batched per style. Plain lines.
function drawSureTrackGuidanceSk(canvas) {
  if (!scene) return;
  const guess = scene.guessRowLines;
  if (guess && guess.length) {
    const gCmds = [];
    for (const gl of guess) {
      if (gl && gl.length >= 2) lineCmds(drawnPts(gl), false, gCmds);
    }
    if (gCmds.length) strokeCmdsSk(canvas, gCmds, [SKP.guessRow]);
  }
  const passes = scene.sureTrackPasses;
  if (passes && passes.length) {
    const pCmds = [];
    for (const pl of passes) {
      if (pl && pl.length >= 2) lineCmds(drawnPts(pl), false, pCmds);
    }
    if (pCmds.length) strokeCmdsSk(canvas, pCmds, [SKP.sureTrackPass]);
  }
}
// Live boundary draw-on-map preview — the polygon vertices tapped on the
// satellite imagery so far. Closed white outline + outlined dots; client-side only.
function drawSatBoundarySk(canvas) {
  if (!satBnd || !satPts.length) return;
  if (satPts.length >= 2) strokePtsSk(canvas, satPts, satPts.length >= 3, SKP.boundary);
  const rad = Math.max(4, 0.5 * pxPerM);
  SKP.flagFill.setColor(ckColor('#FFFFFF'));
  for (const p of satPts) {
    if ((pw(p.e, p.n)) < 1.0) continue;
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  }
}
// Live obstacle draw-on-map preview: the corners tapped so far, in the U-turn obstacle's
// yellow (what a drawn obstacle becomes), closed from three corners on; client-side only.
function drawPolyObstacleSk(canvas) {
  if (!polyDraw || !polyPts.length) return;
  if (polyPts.length >= 2) strokePtsSk(canvas, polyPts, polyPts.length >= 3, SKP.boundaryInner);
  const rad = Math.max(4, 0.5 * pxPerM);
  SKP.flagFill.setColor(ckColor('#FFFFFF'));
  for (const p of polyPts) {
    if ((pw(p.e, p.n)) < 1.0) continue;
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  }
}
// An area selected on the map (fork): the corners being tapped, closed from three on, or else the
// area the host has (the Scene's), for every screen.
function drawAreaSelectionSk(canvas) {
  const pts = areaDraw ? areaPts : (scene && scene.areaSelection);
  if (!pts || !pts.length) return;
  if (pts.length >= 2) strokePtsSk(canvas, pts, pts.length >= 3, [SKP.areaSelShadow, SKP.areaSel]);
  if (!areaDraw) return;
  const rad = Math.max(4, 0.5 * pxPerM);
  SKP.flagFill.setColor(ckColor('#FFFFFF'));
  for (const p of pts) {
    if ((pw(p.e, p.n)) < 1.0) continue;
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  }
}
// #40: preview the AB/curve points being drawn as dots — orange A (first),
// blue B (last), white interior — so the placed A point is visible before B is set. The
// host holds the real point list; drawPts is the client's tap echo (preview only).
function drawAbDrawPreviewSk(canvas) {
  if (!drawPts.length) return; // renders for map-tap AND Drive-AB markers (drawMode may be null)
  const rad = Math.max(5, 0.6 * pxPerM);
  for (let i = 0; i < drawPts.length; i++) {
    const p = drawPts[i];
    if (pw(p.e, p.n) < 1.0) continue; // behind the near plane
    const xy = w2s(p.e, p.n);
    SKP.flagFill.setColor(ckColor(abLabelColor(i))); // A orange, B blue, rest white — matches labels
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  }
}
// AgOpenGPS's shadow on the current line (CABLine.DrawABLines): the tool's width along the pass
// shown, so you see where the tool will land. The host sends the pass's centre (the tool offset
// already in it); on a curve it follows the pass, corners rounded as the tractor drives them. One
// path of quads along it, skipping any behind the camera, so a tilted view draws no ghost. Each
// edge point is projected once, and quads off the screen are left out.
function drawToolBandSk(canvas) {
  const c = scene && scene.toolPass;
  const w = toolWidthM();
  if (!c || c.length < 2 || w < 0.1 || !(tick && tick.guidanceActive)) return;
  const { L, R } = toolBandEdges(c, w), n = L.length;
  const ls = new Array(n), rs = new Array(n);
  for (let i = 0; i < n; i++)                    // left empty: behind the camera
    if (pw(L[i].e, L[i].n) >= 1.0 && pw(R[i].e, R[i].n) >= 1.0) { ls[i] = w2s(L[i].e, L[i].n); rs[i] = w2s(R[i].e, R[i].n); }
  const m = 48, x0 = -m, y0 = -m, x1 = vw + m, y1 = vh + m;
  const cmds = [];
  for (let i = 0; i + 1 < n; i++) {
    if (!ls[i] || !ls[i + 1]) continue;
    const q = [ls[i], ls[i + 1], rs[i + 1], rs[i]];
    if (q.every(p => p[0] < x0) || q.every(p => p[0] > x1) || q.every(p => p[1] < y0) || q.every(p => p[1] > y1)) continue; // off the screen
    q.forEach((p, k) => cmds.push(k ? CK.LINE_VERB : CK.MOVE_VERB, p[0], p[1]));
    cmds.push(CK.CLOSE_VERB);
  }
  if (cmds.length) {
    const path = CK.Path.MakeFromCmds(cmds);
    if (path) { canvas.drawPath(path, SKP.toolBand); path.delete(); }
  }
  strokeFixedPtsSk(canvas, L, false, SKP.toolBandEdge);
  strokeFixedPtsSk(canvas, R, false, SKP.toolBandEdge);
}
// The band's two edges, made once per pass the host sends (and tool width), not on every frame;
// a curve's from its drawn copy (drawnPts), so a long pass doesn't put thousands of quads on
// every frame.
let _bandSrc = null, _bandW = 0, _bandEdges = null;
function toolBandEdges(c, w) {
  if (c === _bandSrc && w === _bandW) return _bandEdges;
  let pts = drawnPts(extendAbLine(c));
  if (pts.length === 2) {                  // a straight line: pieces, so the far ones can be skipped
    const [a, b] = pts, len = Math.hypot(b.e - a.e, b.n - a.n), k = Math.max(1, Math.ceil(len / 20));
    pts = Array.from({ length: k + 1 }, (_, i) => ({ e: a.e + (b.e - a.e) * i / k, n: a.n + (b.n - a.n) * i / k }));
  }
  const n = pts.length, half = w / 2, L = new Array(n), R = new Array(n);
  for (let i = 0; i < n; i++) {
    const a = pts[Math.max(0, i - 1)], b = pts[Math.min(n - 1, i + 1)];
    const dx = b.e - a.e, dy = b.n - a.n, len = Math.hypot(dx, dy) || 1;
    const re = dy / len, rn = -dx / len;   // right of the way the line runs
    L[i] = { e: pts[i].e - re * half, n: pts[i].n - rn * half };
    R[i] = { e: pts[i].e + re * half, n: pts[i].n + rn * half };
  }
  _bandSrc = c; _bandW = w;
  return _bandEdges = { L, R };
}
// The active line's A and B, as AgOpenGPS marks them: a red A and a cyan B at its ends (labels
// in renderAbDotLabels), so you see which way A→B runs. Not while a line is being made, nor for a
// SureTrack row or pass (fork only): recorded at planting and driven as it lies, it has no A and B.
const TRACK_TYPE_ROW = 512; // Models TrackType.Row
const ACTIVE_A_COLOR = 'rgb(242,0,0)', ACTIVE_B_COLOR = 'rgb(0,230,242)'; // CABLine pointARed / pointBCyan
// The line in use is a SureTrack row or pass (fork only): drawn as a plain line in its own colour, with no dot,
// number or letter on it and no pass number under the light bar (T, 25 Dec 2026).
function sureTrackLine() {
  return !!(scene && scene.tracks && scene.tracks.length && scene.tracks[0].type === TRACK_TYPE_ROW);
}
function activeAbPoints() {
  if (drawPts.length || abFlow || !scene || !scene.tracks || !scene.tracks.length) return null;
  if (sureTrackLine()) return null;
  const p = scene.tracks[0].points;
  return p && p.length >= 2 ? [p[0], p[p.length - 1]] : null;
}
function drawActiveAbPointsSk(canvas) {
  const ab = activeAbPoints();
  if (!ab) return;
  const rad = Math.max(4, 0.4 * pxPerM);
  ab.forEach((p, i) => {
    if (pw(p.e, p.n) < 1.0) return;
    const xy = w2s(p.e, p.n);
    SKP.flagFill.setColor(ckColor(i ? ACTIVE_B_COLOR : ACTIVE_A_COLOR));
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  });
}
// Tram lines (wheel tracks) generated from the tram systems. Drawn when the tram display is
// on (bottom-nav tram mode > 0) or while the Field Builder Tram tab is open (so you see the
// effect of edits). Orange polylines; the host owns the geometry.
function drawTramLinesSk(canvas) {
  if (!scene || !scene.tramLines || !scene.tramLines.length) return;
  const fbTramOpen = document.getElementById('fieldbuilder').classList.contains('open') && fbTab === 'tram';
  const tramOn = tick && tick.tools && tick.tools.tramMode > 0;
  if (!fbTramOpen && !tramOn) return;
  SKP.tram.setStrokeWidth(Math.max(2, 0.3 * pxPerM));
  for (const line of scene.tramLines) if (line.length >= 2) strokeFixedPtsSk(canvas, line, false, SKP.tram);
}
// Field Builder Headland editor — draw each segment's offset line + overshoot extensions
// (yellow = contributes to the closed headland, red = doesn't yet) ONLY while the Headland
// tab is open, so the operator can watch the lines cross and enclose the area. The built headland polygon draws separately.
function drawHeadlandSegEditLinesSk(canvas) {
  if (!scene || !scene.headlandSegs || !scene.headlandSegs.length) return;
  const fb = document.getElementById('fieldbuilder');
  if (!fb.classList.contains('open') || fbTab !== 'headland') return;
  const w = Math.max(2, 0.4 * pxPerM);
  for (const s of scene.headlandSegs) {
    if (!s.editLine || s.editLine.length < 2) continue;
    const paint = s.effective ? SKP.hlEdit : SKP.hlEditOff;
    paint.setStrokeWidth(w);
    strokePtsSk(canvas, s.editLine, false, paint);
  }
}
// Live headland draw preview (Field Builder stage 2) — the boundary points tapped so far,
// snapped to the nearest boundary vertex. Green (headland colour) dots + connecting line;
// the host builds the real inward-offset segment + headland on finish.
function drawHeadlandDrawSk(canvas) {
  if (!hlFlow || !hlPts.length) return;
  if (hlPts.length >= 2) strokePtsSk(canvas, hlPts, false, SKP.headland);
  const rad = Math.max(4, 0.6 * pxPerM);
  SKP.flagFill.setColor(ckColor('#6BFF6B'));
  for (const p of hlPts) {
    if ((pw(p.e, p.n)) < 1.0) continue;
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  }
}
// Live draw-track preview — the points tapped so far while drawing an AB/curve
// on the map. Client-side only (the host holds the authoritative list); cleared on
// finish/cancel. Cyan line through the points + an outlined dot at each.
function drawDrawingSk(canvas) {
  if (!drawMode || !drawPts.length) return;
  if (drawPts.length >= 2) strokePtsSk(canvas, abFlow === 'curve' ? drawnCurvePreview() : drawPts, false, SKP.track);
  const rad = Math.max(4, 0.5 * pxPerM);
  SKP.flagFill.setColor(ckColor('#40E0FF'));
  for (const p of drawPts) {
    if ((pw(p.e, p.n)) < 1.0) continue; // behind camera
    const xy = w2s(p.e, p.n);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], rad, SKP.flagOutline);
  }
}
function drawFlagsSk(canvas, flags) {
  if (!flags || !flags.length) return;
  const r = Math.max(4, 0.8 * pxPerM);
  for (const fl of flags) {
    if (pw(fl.e, fl.n) < 1.0) continue; // behind camera
    const xy = w2s(fl.e, fl.n);
    SKP.flagFill.setColor(ckColor(fl.color || '#FF0000'));
    canvas.drawCircle(xy[0], xy[1], r, SKP.flagFill);
    canvas.drawCircle(xy[0], xy[1], r, SKP.flagOutline);
  }
}
// Reference grid (procedural, client-side — no wire). Spacing is a tool-width multiple on a
// 1-2-5 series keyed to zoom (#417). One line style, 1 px wide at any
// zoom, no major lines and no coloured axes, as AgOpenGPS (#496).
// ≤1 → 1, then 2, 5, 10, 20 … (no 1.5 step).
function niceStep125(x) {
  if (x <= 1) return 1;
  const pow = Math.pow(10, Math.floor(Math.log10(x)));
  const f = x / pow;
  return (f <= 2 ? 2 : f <= 5 ? 5 : 10) * pow;
}
function drawGridSk(canvas) {
  const disp = config && config.display;
  if (!disp || !disp.gridVisible) return; // honour Display.GridVisible
  const G = 2000;
  let halfW = (vw / 2) / pxPerM, halfH = (vh / 2) / pxPerM;
  halfW = Math.max(halfW, 180); halfH = Math.max(halfH, 180); // see far enough under tilt
  if (mapRotation !== 0) { const d = Math.hypot(halfW, halfH); halfW = d; halfH = d; } // cover rotated corners
  const minE = Math.max(camE - halfW, -G), maxE = Math.min(camE + halfW, G);
  const minN = Math.max(camN - halfH, -G), maxN = Math.min(camN + halfH, G);
  if (minE >= maxE || minN >= maxN) return;
  const toolW = toolWidthM() || 1; // no tool width: plain metres
  // Spacing = tool-width × niceStep125(viewSpan / (toolW·30)).
  const spacing = toolW * niceStep125(Math.max(vw, vh) / pxPerM / (toolW * 30));

  // Draw in WORLD coords under the perspective matrix so Skia GPU-clips at the near
  // plane. (Per-vertex screen projection garbles any line crossing behind a tilted
  // camera.) Every line is 1 CSS px wide at any zoom, as AgOpenGPS's 1 px grid: the width is one
  // pixel in world metres (1 / pxPerM), with no metre floor, so zooming in doesn't thicken it (#496).
  SKP.gridMinor.setStrokeWidth(1 / pxPerM);
  canvas.save();
  canvas.concat(perspM);
  const line = (e1, n1, e2, n2) => {
    const c = clipNear(e1, n1, e2, n2); // returns WORLD coords
    if (c) canvas.drawLine(c[0] - camE, c[1] - camN, c[2] - camE, c[3] - camN, SKP.gridMinor); // camera-relative
  };
  for (let k = Math.ceil(minE / spacing); k * spacing <= maxE; k++)
    line(k * spacing, minN, k * spacing, maxN);
  for (let k = Math.ceil(minN / spacing); k * spacing <= maxN; k++)
    line(minE, k * spacing, maxE, k * spacing);
  canvas.restore();
}
// Implement hitch line: yellow line from the vehicle hitch pivot to the tool, drawn
// under the perspective path so it clips/tilts like the other vectors.
function drawHitchSk(canvas) {
  const tool = renderToolShown(), p = renderPose();
  if (!tool || !p || (!tool.e && !tool.n)) return;
  const veh = config && config.vehicle, tl = config && config.tool;
  if (!veh || !tl) return;
  if (!SKP.hitch) {
    SKP.hitch = new CK.Paint();
    SKP.hitch.setStyle(CK.PaintStyle.Stroke);
    SKP.hitch.setColor(ckColor('#FFFF00'));
    SKP.hitch.setStrokeWidth(3);
    SKP.hitch.setAntiAlias(true);
    SKP.hitch.setStrokeCap(CK.StrokeCap.Round);
  }
  const type = tl.type | 0; // 0 front, 1 rear, 2 TBT, 3 trailing (ToolConfigDto)
  if (type === 3 || type === 2) {
    // Trailing / TBT: a single tongue line from the vehicle hitch pivot to the tool.
    if (tick && tick.hitchE != null && (tick.hitchE || tick.hitchN))
      strokePtsSk(canvas, [{ e: tick.hitchE, n: tick.hitchN }, { e: tool.e, n: tool.n }], false, SKP.hitch);
    return;
  }
  // Mounted (front/rear 3-point): two arms from the tractor mount (rear axle, or
  // wheelbase ahead for front-mount) ± a lateral spread, converging on the tool.
  // spread = trackWidth*0.3; base = pivot (+wheelbase ahead if front).
  const spread = veh.trackWidth * 0.3;
  const front = type === 0;
  const baseE = p.e + (front ? Math.sin(p.heading) * veh.wheelbase : 0);
  const baseN = p.n + (front ? Math.cos(p.heading) * veh.wheelbase : 0);
  const ps = Math.cos(p.heading), pc = -Math.sin(p.heading); // perpendicular
  strokePtsSk(canvas, [{ e: baseE - ps * spread, n: baseN - pc * spread }, { e: tool.e, n: tool.n }], false, SKP.hitch);
  strokePtsSk(canvas, [{ e: baseE + ps * spread, n: baseN + pc * spread }, { e: tool.e, n: tool.n }], false, SKP.hitch);
}
// Pure Pursuit goal marker (#95): where the steering aims — the engaged target, or before
// engaging the point it would chase — as AgOpenGPS's yellow goal square. A lazy (long)
// look-ahead shows as the marker sitting further out. Fixed screen size, drawn over the
// vehicle so a short hold look-ahead under the sprite is still visible.
function drawGoalSk(canvas) {
  const g = sureTrackLine() ? null : renderGoal(); // no dot on a SureTrack line
  if (!g || pw(g.e, g.n) < 1.0) return; // none / behind the near plane
  if (!SKP.goalFill) {
    SKP.goalFill = new CK.Paint();
    SKP.goalFill.setStyle(CK.PaintStyle.Fill);
    SKP.goalFill.setColor(ckColor('#FFD400'));
    SKP.goalFill.setAntiAlias(true);
    SKP.goalOutline = new CK.Paint();
    SKP.goalOutline.setStyle(CK.PaintStyle.Stroke);
    SKP.goalOutline.setColor(ckColor('#000000'));
    SKP.goalOutline.setStrokeWidth(2);
    SKP.goalOutline.setAntiAlias(true);
  }
  const xy = w2s(g.e, g.n), h = 6;
  const r = CK.LTRBRect(xy[0] - h, xy[1] - h, xy[0] + h, xy[1] + h);
  canvas.drawRect(r, SKP.goalFill);
  canvas.drawRect(r, SKP.goalOutline);
}
// Vehicle: the TractorAoG sprite drawn world-sized on the ground (scales with zoom,
// foreshortens under tilt), sized from track-width/wheelbase via fixed
// normalized sprite proportions. Falls back to the screen-space triangle until the
// image/config is ready. Sequence: translate→rotate(-heading)
// →flip Y→draw bitmap into the rear-axle-anchored rect.
const SPR_REAR = 0.245, SPR_FRONT = 0.75, SPR_HALFX = 0.245; // bitmap norm anchors
// Vector line weights: world-metre stroke widths (× 3), so they scale with zoom (no
// per-pixel factor — that's only the grid). We stroke in screen space, so set
// px = worldMetres × pxPerM each frame (min 1 px so lines don't vanish when zoomed far out).
function updateLineWidths() {
  // World-metre widths scaled by zoom, but CAPPED at MAXW px so a line can't balloon when
  // zoomed in and swallow the implement/vehicle (issue #38: a 3 m boundary line covered a
  // 4 m tool). Min 1 px so it stays visible zoomed out.
  // AutoSteer › Line width (AgOpenGPS ABLine.lineWidth, px, default 2) scales the guidance
  // lines, headland/U-turn and saved tracks (#110).
  const k = Math.max(1, (config && config.autosteer && config.autosteer.lineWidth) || 2) / 2;
  const z = pxPerM, MAXW = 3.5 * k, w = (m) => Math.min(Math.max(m * z * k, k), MAXW);
  applyLineSmoothing();
  // Boundaries keep a fixed width, as in AgOpenGPS CFence (not scaled by Line width).
  const wb = (m) => Math.min(Math.max(m * z, 1), 3.5);
  SKP.boundary.setStrokeWidth(wb(3.0));   // boundaryOuter 1 × 3
  SKP.boundaryInner.setStrokeWidth(wb(3.0)); // boundaryInner 1 × 3
  SKP.boundaryGoRound.setStrokeWidth(wb(3.0)); SKP.boundaryDriveThru.setStrokeWidth(wb(3.0));
  SKP.boundaryLow.setStrokeWidth(wb(3.0)); // over a low obstacle's ring (fork only)
  SKP.boundarySel.setStrokeWidth(wb(3.0) + 5);
  SKP.boundaryTicked.setStrokeWidth(wb(3.0) + 7);
  SKP.boundaryOut.setStrokeWidth(3 * 2 * k);  // out of bounds: AgOpenGPS ABLine.lineWidth × 3 (#494)
  SKP.headland.setStrokeWidth(w(3.0));   // headland 1 × 3
  SKP.guidance.setStrokeWidth(w(1.5));   // trackActive 0.5 × 3
  SKP.sureTrackLine.setStrokeWidth(w(1.5)); // the line in use when it is a SureTrack one (fork only)
  SKP.guidanceOutline.setStrokeWidth(w(1.5) * 3); // AgOpenGPS draws the current line over black, 3 × its width
  SKP.reference.setStrokeWidth(w(0.9));  // trackBaseDash 0.3 × 3
  SKP.next.setStrokeWidth(w(1.2));       // trackNext 0.4 × 3
  SKP.uturn.setStrokeWidth(w(3.0));      // youTurn 1 × 3
  SKP.entryOffer.setStrokeWidth(w(2.0)); // the way to the start of the pass, offered (fork only)
  SKP.track.setStrokeWidth(w(1.5));      // saved tracks ~ active weight
  SKP.extraGuide.setStrokeWidth(w(0.9)); // extra guide 0.3 × 3
  SKP.extraGuideShadow.setStrokeWidth(w(1.2));
  SKP.recPath.setStrokeWidth(2 * k); SKP.contourStrip.setStrokeWidth(2 * k);
  SKP.rowPath.setStrokeWidth(2 * k);
  SKP.sureTrackPass.setStrokeWidth(2 * k);
  SKP.guessRow.setStrokeWidth(2 * k);
}
// Screen & Alerts › Smoothing (AgOpenGPS isLineSmooth → GL LineSmooth): anti-aliased
// map lines, or crisp ones when off (#110).
let lineSmoothApplied = null;
function applyLineSmoothing() {
  const on = !(config && config.display && config.display.lineSmoothEnabled === false);
  if (on === lineSmoothApplied || !SKP) return;
  lineSmoothApplied = on;
  for (const key of Object.keys(SKP)) {
    const p = SKP[key];
    if (p && typeof p.setAntiAlias === 'function' && key !== 'lbFill' && key !== 'ground') p.setAntiAlias(on);
  }
}
// Draw a sprite in the vehicle frame (+Y forward) centred on (cx, cy) with half-extents
// (hx, hy), bitmap top row toward +Y — AgOpenGPS Texture2D.DrawCentered with its V flip.
function drawVehSprite(canvas, sk, cx, cy, hx, hy, rotDeg, paint) {
  canvas.save();
  canvas.translate(cx, cy);
  if (rotDeg) canvas.rotate(rotDeg, 0, 0);
  canvas.scale(1, -1);
  canvas.drawImageRectOptions(sk, CK.LTRBRect(0, 0, sk.width(), sk.height()),
    CK.LTRBRect(-hx, -hy, hx, hy), CK.FilterMode.Linear, CK.MipmapMode.None, paint || null);
  canvas.restore();
}
// Vehicle › Machine brand (VehicleConfig.Color, 0xRRGGBB): the body picture's paint is drawn in that
// colour. AgOpenGPS multiplies its whole body texture by setDisplay_colorVehicle, which darkens it by
// the picture's grey and paints the tyres too. Here each picture is scaled by its own paint grey (the
// tractor's bonnet and roof 209-219, the harvester's body 140, the articulated halves 182), so a
// maker's colour picked from the list is the colour the map shows, and the tyres, the lights and the
// reflectors keep the picture's own colours: a pixel darker than VEH_TYRE_MAX inside one of the
// picture's tyre boxes (x0, y0, x1, y1 in a 256 px picture's pixels), and any coloured pixel, is left
// as drawn. Black stays black. White (the default) draws the picture as it is.
const VEH_TYRE_MAX = 90;
const VEH_TINT = {
  tractor: { grey: 214, tyres: [[36, 136, 96, 244], [160, 136, 220, 244]] },
  harvester: { grey: 140, tyres: [[40, 100, 66, 160], [186, 100, 212, 160]] },
  articulatedFront: { grey: 182, tyres: [[0, 74, 74, 126], [0, 126, 30, 182], [182, 74, 256, 126], [226, 126, 256, 182]] },
  articulatedRear: { grey: 182, tyres: [[0, 74, 90, 182], [166, 74, 256, 182]] },
};
const vehTinted = {};
function vehInTyreBox(boxes, x, y) {
  for (const b of boxes) if (x >= b[0] && x < b[2] && y >= b[1] && y < b[3]) return true;
  return false;
}
// The tractor picture's own tail lights (fork only): a red and an amber light in a dark rim (the left pair; the right
// is its mirror), drawn on the tyre behind the mudguard, so from above they stood in the air behind it, and over the
// rolling tyre they floated (a tester, 26 Nov 2026). They are taken out of the picture (left out where its tyres are
// drawn under it, vehTyresDrawn; else painted with the tyre, each pixel between the rows above and below the box) and
// drawn on the mudguards' rear ends by tailLightsSk, as brake lights.
const VEH_LIGHTS = { tractor: [56, 222, 74, 237] };
// The tractor picture's 3-point linkage (its lower links and top link, behind the axle housing): left out when the
// implement's picture draws its own links to its pins (implOwnLinks), so they meet the implement where it hangs.
const VEH_LINKS = { tractor: [98, 206, 158, 239] };
// A tractor's cab roof at its size (Vehicle › Cab roof: vehicle.cabWidth, cabLength, cabBack, metres; fork only). The
// picture's roof (VEH_ROOF, in its 256 px, the outline with it) is 72 % of the track wide and a fifth of the picture long
// whatever the tractor: 1.31 m wide on a tester's 1.81 m track, where his GPS antennas sit on the edges of a roof that is
// wider, so they were drawn beside it (5 Dec 2026). With a width and a length the picture is drawn without its roof, the
// place it had filled with the picture's own rows just behind and just ahead of it, and the roof again over it at that
// size, its back edge cabBack ahead of the rear axle (+ ahead), centred. Width or length 0 (the default): the picture's own.
const VEH_ROOF = [82, 119, 173, 199], VEH_ROOF_CORNER = 12; // its corners' radius, in the picture's px
// Under the roof at its size, the cab's base: where it sits on the mudguards it is a little wider than the roof and goes
// a little further back (the tester, 5 Dec 2026), its front the roof's. CAB_BASE_MARGIN at the sides and back, guessed
// until his measure. Across the roof's old place, before what is carried into it, the rear axle's housings from the
// differential to the wheels (REAR_AXLE_HALF each side of the axle's line), seen where those rows are open, between
// the mudguards and the housing: there the ground showed through and "the rear axle is missing" (the tester).
const CAB_BASE_MARGIN = 0.05, REAR_AXLE_HALF = 0.15;
function rearAxleSk(canvas, old) {
  if (!SKP.rearAxle) SKP.rearAxle = [30, 50, 72].map(g => { const q = new CK.Paint(); q.setAntiAlias(true); q.setColor(CK.Color(g, g, g, 1)); return q; });
  // A cylinder seen from above: darker towards its front and back, lighter along its top.
  [1, 0.6, 0.25].forEach((k, i) => {
    const t = Math.max(-REAR_AXLE_HALF * k, old[1]), b = Math.min(REAR_AXLE_HALF * k, old[3]);
    if (b > t) canvas.drawRect(CK.LTRBRect(old[0], t, old[2], b), SKP.rearAxle[i]);
  });
}
// The roof at its size with its corners round (`m` 0), or the base round it (`m` CAB_BASE_MARGIN, its front the roof's).
function cabOutline(roof, m) {
  const R = VEH_ROOF, rx = VEH_ROOF_CORNER / (R[2] - R[0]) * roof.w + m, ry = VEH_ROOF_CORNER / (R[3] - R[1]) * roof.l + m;
  return CK.RRectXY(CK.LTRBRect(-roof.w / 2 - m, -(roof.back + roof.l), roof.w / 2 + m, -roof.back + m), rx, ry);
}
function cabBaseSk(canvas, roof) {
  if (!SKP.cabBase) { SKP.cabBase = new CK.Paint(); SKP.cabBase.setAntiAlias(true); SKP.cabBase.setColor(CK.Color(34, 34, 34, 1)); }
  canvas.drawRRect(cabOutline(roof, CAB_BASE_MARGIN), SKP.cabBase);
}
function cabRoof(veh) {
  if (!veh || !extraOn(FX.MAP_DRAWINGS)) return null; // Fork Extras › Map drawings off: the picture as it is
  const w = Number(veh.cabWidth) || 0, l = Number(veh.cabLength) || 0;
  return w > 0 && l > 0 ? { w, l, back: Number(veh.cabBack) || 0 } : null;
}
// The loaded picture `img` in the vehicle's colour and, with `roll` (its tyres drawn under it, vehTyresDrawn), without
// its tyres: their dark pixels inside VEH_TYRES' holes are left out, so the tyres drawn under the picture show through.
// Without its own tail lights (VEH_LIGHTS) and, with `noLinks`, without its 3-point linkage (VEH_LINKS).
// Made once per colour, roll and links; null when it would be the picture as it is.
function vehicleTinted(img, kind, roll, noLinks) {
  if (!extraOn(FX.MAP_DRAWINGS)) return null; // Fork Extras › Map drawings off: the picture as it is, as official
  const c = config && config.vehicle && typeof config.vehicle.color === 'number' ? config.vehicle.color & 0xFFFFFF : 0xFFFFFF;
  const spec = c === 0xFFFFFF ? null : VEH_TINT[kind], tyres = roll ? VEH_TYRES[kind] : null;
  const lightBox = VEH_LIGHTS[kind], linkBox = noLinks ? VEH_LINKS[kind] : null;
  if ((!spec && !tyres && !lightBox && !linkBox) || !img || !img.naturalWidth) return null;
  const t = vehTinted[kind];
  if (t && t.rgb === c && t.roll === !!tyres && t.links === !!linkBox && (t.sk || performance.now() < t.retryAt)) return t.sk;
  const w = img.naturalWidth, h = img.naturalHeight;
  const cv = document.createElement('canvas');
  cv.width = w; cv.height = h;
  const g2 = cv.getContext('2d');
  g2.drawImage(img, 0, 0);
  const data = g2.getImageData(0, 0, w, h), px = data.data, src = lightBox && !tyres ? px.slice() : null;
  const kr = spec ? ((c >> 16) & 255) / spec.grey : 1, kg = spec ? ((c >> 8) & 255) / spec.grey : 1;
  const kb = spec ? (c & 255) / spec.grey : 1;
  const holes = tyres && vehTyreBoxes(tyres, 'holes');
  const lights = lightBox ? vehTyreBoxes({ b: lightBox }, 'b') : null, links = linkBox ? [linkBox] : null;
  const sx = 256 / w, sy = 256 / h;
  // The rows just above and below the lights' box, whose colours the tyre under them is painted with.
  const ly0 = lightBox ? Math.max(0, Math.floor(lightBox[1] / sy) - 1) : 0;
  const ly1 = lightBox ? Math.min(h - 1, Math.ceil(lightBox[3] / sy)) : 0;
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      const i = (y * w + x) * 4;
      if (!px[i + 3]) continue;
      if (lights && vehInTyreBox(lights, x * sx, y * sy)) {
        if (tyres) { px[i + 3] = 0; continue; } // the tyre rolls under where they were
        const f = (y - ly0) / (ly1 - ly0), a = (ly0 * w + x) * 4, b = (ly1 * w + x) * 4;
        for (let k = 0; k < 4; k++) px[i + k] = src[a + k] + (src[b + k] - src[a + k]) * f;
      }
      const r = px[i], g = px[i + 1], b = px[i + 2], hi = Math.max(r, g, b);
      if (hi - Math.min(r, g, b) > 16) continue; // a reflector
      if (hi < VEH_TYRE_MAX && links && vehInTyreBox(links, x * sx, y * sy)) {
        px[i + 3] = 0; // a lower link or the top link, drawn by the implement's picture
        continue;
      }
      if (hi < VEH_TYRE_MAX && holes && vehInTyreBox(holes, x * sx, y * sy)) {
        px[i + 3] = 0; // a tyre, drawn rolling under the picture
        continue;
      }
      if (!spec) continue;
      if (hi < VEH_TYRE_MAX && vehInTyreBox(spec.tyres, x * sx, y * sy)) continue; // a tyre
      px[i] = r * kr; px[i + 1] = g * kg; px[i + 2] = b * kb; // clamped to 255 by the array
    }
  }
  g2.putImageData(data, 0, 0);
  if (t && t.sk) t.sk.delete();
  // An image that could not be made (the graphics context lost for a moment) is tried again a second later, not kept
  // as none: the vehicle stayed in the picture's own colour until the colour was changed (Sourcery on fork #334). Not on
  // the next frame, as each try reads every pixel of the picture.
  const sk = CK.MakeImageFromCanvasImageSource(cv) || null;
  vehTinted[kind] = { rgb: c, roll: !!tyres, links: !!linkBox, sk, retryAt: sk ? 0 : performance.now() + 1000 };
  return sk;
}
// The tail lights on the rear ends of the tractor picture's mudguards (fork only), in the picture's 256 px (the left
// pair; the right is its mirror): a dark housing just over the mudguard's rear edge (row 212) with the red light on
// the outside and the amber one inside it, where the picture had them on the tyre behind. The red lights are brake
// lights: lit (brighter, with a glow on the ground behind) while the tractor slows down (brakeLightsLit), else dark.
const TAIL_LIGHT = { housing: [57, 204, 73, 213.5], red: [58, 205, 64.6, 212.6], amber: [65.6, 205, 72, 212.6] };
const TAIL_RED_DARK = [128, 18, 16], TAIL_RED_LIT = [255, 46, 34], TAIL_AMBER = [214, 146, 12];
let tailGlow = null;
function tailLightPaint(key, rgb) {
  const k = 'tail' + key;
  if (!SKP[k]) { SKP[k] = new CK.Paint(); SKP[k].setAntiAlias(true); SKP[k].setColor(CK.Color(rgb[0], rgb[1], rgb[2], 1)); }
  return SKP[k];
}
// x from -half to half and y from top (row 0) down to top - bH: the tractor picture's rectangle in the vehicle frame.
function tailLightsSk(canvas, half, top, bH, lit) {
  const X = (c) => -half + c * half / 128, Y = (r) => top - r * bH / 256, L = TAIL_LIGHT;
  const rect = (b, m) => m ? CK.LTRBRect(X(256 - b[2]), Y(b[3]), X(256 - b[0]), Y(b[1])) : CK.LTRBRect(X(b[0]), Y(b[3]), X(b[2]), Y(b[1]));
  if (lit) {
    if (!tailGlow) {
      tailGlow = new CK.Paint();
      tailGlow.setAntiAlias(true);
      tailGlow.setShader(CK.Shader.MakeRadialGradient([0, 0], 1,
        [CK.Color(255, 40, 24, 0.55), CK.Color(255, 40, 24, 0.22), CK.Color(255, 40, 24, 0)], [0, 0.45, 1], CK.TileMode.Clamp));
    }
    const gr = 0.45; // m: the glow's radius on the ground behind each light
    for (const m of [false, true]) {
      const c = rect(L.red, m);
      canvas.save();
      canvas.translate((c[0] + c[2]) / 2, (c[1] + c[3]) / 2 - 0.12);
      canvas.scale(gr, gr);
      canvas.drawCircle(0, 0, 1, tailGlow);
      canvas.restore();
    }
  }
  const housing = tailLightPaint('Housing', [24, 24, 24]), amber = tailLightPaint('Amber', TAIL_AMBER);
  const red = lit ? tailLightPaint('RedLit', TAIL_RED_LIT) : tailLightPaint('RedDark', TAIL_RED_DARK);
  const hot = lit && tailLightPaint('RedHot', [255, 170, 150]);
  const rr = Math.min(0.025, bH / 256);
  for (const m of [false, true]) {
    canvas.drawRRect(CK.RRectXY(rect(L.housing, m), rr, rr), housing);
    canvas.drawRect(rect(L.red, m), red);
    canvas.drawRect(rect(L.amber, m), amber);
    if (hot) { // the bulb's bright middle
      const c = rect(L.red, m), dx = (c[2] - c[0]) * 0.28, dy = (c[3] - c[1]) * 0.3;
      canvas.drawRect(CK.LTRBRect(c[0] + dx, c[1] + dy, c[2] - dx, c[3] - dy), hot);
    }
  }
}
// Brake lights (fork only; a tester asked, 26 Nov 2026): the red lights light up while the tractor slows down
// (it brakes, or eases off) and are dark while it keeps its speed or speeds up, and off once it stands still. From
// every Tick's speed (m/s, forward or reverse; brakeSample, from onTick, so none is missed between two frames),
// smoothed: slowing down is the smoothed speed falling and BRAKE_DROP below the highest it was in the last
// BRAKE_WINDOW ms; the lights stay on BRAKE_HOLD ms after the last such Tick, so one tap of the simulator's speed
// down (0.5 km/h) shows, unless the tractor stands still (under BRAKE_STOPPED, 0.36 km/h) or speeds up (the smoothed
// speed up BRAKE_RISE in one Tick, 0.3 m/s² at 10 Hz: more than a receiver's noise), which end the hold.
const BRAKE_WINDOW = 500, BRAKE_DROP = 0.1, BRAKE_HOLD = 1000, BRAKE_STOPPED = 0.1, BRAKE_RISE = 0.03;
let brakeSpeed = null, brakeUntil = 0, brakeStill = true;
const brakeHist = [];
function brakeSample(t) {
  const v = Math.abs(t.speed || 0), before = brakeSpeed;
  brakeSpeed = before === null ? v : before + 0.5 * (v - before);
  brakeStill = v < BRAKE_STOPPED;
  brakeHist.push({ t: t.t, v: brakeSpeed });
  while (brakeHist.length && brakeHist[0].t < t.t - BRAKE_WINDOW) brakeHist.shift();
  if (brakeStill) { brakeUntil = 0; return; } // stopped: a later start does not light them again
  if (before !== null && brakeSpeed > before + BRAKE_RISE) { brakeUntil = 0; return; } // speeding up again
  let hi = 0;
  for (const h of brakeHist) if (h.v > hi) hi = h.v;
  if (before !== null && brakeSpeed < before && hi - brakeSpeed >= BRAKE_DROP) brakeUntil = t.t + BRAKE_HOLD;
}
function brakeLightsLit() {
  return !brakeStill && performance.now() < brakeUntil;
}
// The tyres on the map (fork only): with Fork Extras › Map drawings on, each tyre is drawn as a cylinder seen from
// above (rollingTyreSk) under its picture, which leaves its own tyres out (vehicleTinted with roll), and Display >
// Rolling Wheels (display.rollingWheels) only says whether its tread moves as the wheel rolls: off, the same tyre is
// drawn still. Off drew the picture's own tyres, which are not the same (the tractor's had lugs on its sides only and
// a dark block behind each mudguard, beside dual tyres drawn with their tread), so a tester saw the tyres and the
// mudguards change shape as he switched it (6 Dec 2026: "the inner tyres like the outer ones, but not moving").
// VEH_TYRES, in a 256 px picture's pixels, the left tyre (the right one is its mirror, unless `one`): `tyre` its whole
// extent, where the rolling tyre is drawn, `holes` where the picture's dark pixels are left out (the tractor's tail
// lights are drawn on its mudguards, tailLightsSk). The tractor's holes start where its tyre does: from row 134 they
// took away the bottom of the step on the front of each mudguard. The front wheel's picture is 128 px (its tyre is
// 49-80 by 42-81): only the tread in front of its mudguard is a hole, up to the mudguard's edge (row 56: to row 58
// its front edge went too). The harvester's rear wheels are drawn nearly black and stay as they are.
const VEH_TYRES = {
  tractor: { tyre: [41, 140, 89, 238], holes: [36, 140, 92, 242] },
  harvester: { tyre: [50, 109, 78, 147], holes: [46, 104, 80, 150] },
  articulatedRear: { tyre: [41, 78, 82, 177], holes: [41, 74, 84, 181] },
  articulatedFront: { tyre: [41, 78, 82, 177], holes: [41, 74, 84, 181] },
  frontWheel: { tyre: [98, 84, 160, 162], holes: [92, 80, 166, 112], one: true },
};
function vehTyreBoxes(spec, key) {
  const b = spec[key];
  if (!b) return [];
  return spec.one ? [b] : [b, [256 - b[2], b[1], 256 - b[0], b[3]]];
}
// Are the tyres drawn as cylinders (Map drawings on and the big tyres' tread loaded, which every vehicle needs; the
// front wheels only once their own, treadPaint(TREADS.f))? And do they roll (Rolling Wheels on too)?
function vehTyresDrawn() {
  return extraOn(FX.MAP_DRAWINGS) && treadPaint(TREADS.l) && treadPaint(TREADS.r);
}
function vehRolling() {
  return !!(config && config.display && config.display.rollingWheels) && vehTyresDrawn();
}
// The treads the rolling tyres are drawn with, each one period (p rows) of a picture's tyre, repeating along the
// tyre (src: its first column, first row and last column in the picture's own pixels; w = its width): the
// articulated tractor's outer rear tyre, left and its mirror, for the big tyres, and the front wheel's own tread
// for the front wheels, its rows ky times as tall as wide as the front wheel picture is drawn (FW_H / FW_W).
// `flip`: the rows upside down. A drive tyre is mounted with the point of its chevrons leading as the wheel turns, so
// on top of the tyre, seen from above, they point the way the tractor drives; the articulated picture has them the
// other way round, and the big tyres were drawn so (a tester, 6 Dec 2026). The front wheel's point the right way.
const FW_W = 0.378 / 0.27, FW_H = 0.85 / 0.29; // the front wheel picture's size: FrontTireWidth/ContentW, Diameter/ContentH
const TREADS = {
  l: { key: 'treadL', spr: () => artRearSpr.ready && artRearSpr.img, src: [2, 100, 41], w: 39, p: 15, ky: 1, flip: true },
  r: { key: 'treadR', spr: () => artRearSpr.ready && artRearSpr.img, src: [215, 100, 254], w: 39, p: 15, ky: 1, flip: true },
  f: { key: 'treadF', spr: () => frontWheelReady && frontWheelImg, src: [49, 45, 80], w: 31, p: 5, ky: FW_H / FW_W },
};
// The paint of one tread, made once its picture is loaded (false until then).
function treadPaint(t) {
  if (SKP[t.key]) return true;
  const img = t.spr();
  if (!img || !img.naturalWidth) return false;
  const cv = document.createElement('canvas');
  cv.width = t.w; cv.height = t.p;
  const g = cv.getContext('2d');
  if (t.flip) { g.translate(0, t.p); g.scale(1, -1); }
  g.drawImage(img, t.src[0], t.src[1], t.w, t.p, 0, 0, t.w, t.p);
  const sk = CK.MakeImageFromCanvasImageSource(cv);
  const paint = new CK.Paint();
  paint.setAntiAlias(true);
  paint.setShader(sk.makeShaderOptions(CK.TileMode.Clamp, CK.TileMode.Repeat, CK.FilterMode.Linear, CK.MipmapMode.None));
  SKP[t.key] = paint;
  return true;
}
// How far each wheel has rolled, in metres (rollDist, by a name per wheel): every frame the vehicle's move since the
// last one (rollMotion: forward, sideways, the turn in radians, +right) is taken at the wheel, so in a turn the outer
// wheels roll further and the steered ones follow their own heading. A jump (a new position, the simulator reset) is
// not rolled, nor any move with Rolling Wheels off (ROLL_STILL: the tyres stay where they stopped). rollFrame counts
// the map's frames, drawn or not (skFrame in js/frame.js): an implement's wheels roll only from the frame before.
const ROLL_STILL = Object.freeze({ f: 0, l: 0, th: 0 });
let rollLast = null, rollMove = ROLL_STILL, rollFrame = 0;
const rollDistance = {};
function rollMotion(p) {
  rollMove = { f: 0, l: 0, th: 0 };
  if (rollLast) {
    const de = p.e - rollLast.e, dn = p.n - rollLast.n;
    const dth = Math.atan2(Math.sin(p.heading - rollLast.h), Math.cos(p.heading - rollLast.h));
    const sh = Math.sin(rollLast.h), ch = Math.cos(rollLast.h);
    if (Math.hypot(de, dn) < 5 && Math.abs(dth) < 0.5) rollMove = { f: de * sh + dn * ch, l: de * ch - dn * sh, th: dth };
  }
  rollLast = { e: p.e, n: p.n, h: p.heading };
}
// The wheel at (x, y) in the vehicle frame (+X right, +Y forward, the pivot at 0), heading dirDeg (+right).
function rollDist(id, x, y, dirDeg) {
  const d = dirDeg * Math.PI / 180, m = rollMove;
  const roll = (m.l + y * m.th) * Math.sin(d) + (m.f - x * m.th) * Math.cos(d);
  return (rollDistance[id] = (rollDistance[id] || 0) + roll);
}
// The wheel at (x, y) in a part of the vehicle drawn at at.cx, at.cy and turned at.dir degrees (+right): an
// articulated half, a steered front wheel; { cx: 0, cy: 0, dir: 0 } is the vehicle frame itself.
function rollAt(id, x, y, at) {
  const a = at.dir * Math.PI / 180, s = Math.sin(a), c = Math.cos(a);
  return rollDist(id, at.cx + x * c + y * s, at.cy - x * s + y * c, at.dir);
}
// A rolling tyre from x0 to x1 and from yBack to yFront, a cylinder seen from above: the tread (TREADS) is wrapped
// round it at the tyre's width (so a bigger tyre has bigger lugs and they pass slower), the part on top moving
// forward by the distance the wheel has rolled, bunched and darker towards its ends. One mesh of ROLL_N bands.
const ROLL_N = 12;
const rollPos = new Float32Array((ROLL_N + 1) * 4), rollTex = new Float32Array((ROLL_N + 1) * 4);
const rollCol = new Uint32Array((ROLL_N + 1) * 2);
function rollingTyreSk(canvas, x0, x1, yBack, yFront, dist, tread) {
  const w = x1 - x0, R = (yFront - yBack) / 2, yc = (yFront + yBack) / 2;
  if (!(w > 0) || !(R > 0)) return;
  const mpt = w / tread.w * tread.ky; // metres of tyre per texel row
  const v0 = ((dist / mpt) % tread.p + tread.p) % tread.p;
  for (let i = 0; i <= ROLL_N; i++) {
    const th = Math.PI / 2 - i * Math.PI / ROLL_N; // from the front (+90°) over the top to the back (-90°)
    const y = yc + R * Math.sin(th), v = v0 + R * (Math.PI / 2 - th) / mpt;
    const k = i * 4, b = Math.round(255 * (0.55 + 0.45 * Math.cos(th)));
    rollPos[k] = x0; rollPos[k + 1] = y; rollPos[k + 2] = x1; rollPos[k + 3] = y;
    rollTex[k] = 0; rollTex[k + 1] = v; rollTex[k + 2] = tread.w; rollTex[k + 3] = v;
    rollCol[i * 2] = rollCol[i * 2 + 1] = ((255 << 24) | (b << 16) | (b << 8) | b) >>> 0;
  }
  const verts = CK.MakeVertices(CK.VertexMode.TrianglesStrip, rollPos, rollTex, rollCol, null, false);
  const r = Math.min(0.12 * w, R);
  canvas.save();
  canvas.clipRRect(CK.RRectXY(CK.LTRBRect(x0, yBack, x1, yFront), r, r), CK.ClipOp.Intersect, true);
  canvas.drawVertices(verts, CK.BlendMode.Modulate, SKP[tread.key]);
  canvas.restore();
  verts.delete();
}
// The rolling tyres under a body picture drawn from x = -hx to hx and from y = yTop (row 0) down to yTop - 2 hy,
// both sides, in the part at (rollAt: { id, cx, cy, dir }); the wheels named at.id + 'l' and at.id + 'r'.
function bodyTyresSk(canvas, kind, hx, yTop, hy, at) {
  const t = VEH_TYRES[kind].tyre, mx = hx / 128, my = hy / 128;
  const x0 = -hx + t[0] * mx, x1 = -hx + t[2] * mx, yFront = yTop - t[1] * my, yBack = yTop - t[3] * my;
  const y = (yFront + yBack) / 2, xc = (x0 + x1) / 2;
  rollingTyreSk(canvas, x0, x1, yBack, yFront, rollAt(at.id + 'l', xc, y, at), TREADS.l);
  rollingTyreSk(canvas, -x1, -x0, yBack, yFront, rollAt(at.id + 'r', -xc, y, at), TREADS.r);
}
// Vehicle > Wheels (vehicle.dualWheels: 0 single, 1 dual on the drive axle, 2 dual on both axles of a tractor;
// fork only). A second tyre is drawn outside each tyre of the axle, a gap of DUAL_GAP metres out, the soil showing
// between the two: a tractor's rear tyres, a combine's front ones and an articulated half's are in the body picture
// (VEH_DUAL: the left tyre's outer edge, the dual tyre's width and the rows in the picture's 256 px; the right one is
// its mirror), a tractor's front wheels are their own picture. The tyre drawn is the articulated tractor's outer rear
// tyre: its pictures have dual wheels already, their tyres touching, so they are always drawn without their outer
// tyres (ART_SINGLE, the columns kept) and get the second tyre as the others. Drawing only.
const VEH_DUAL = {
  tractor: { edge: 41, w: 48, y0: 140, y1: 238 },
  harvester: { edge: 50, w: 28, y0: 108, y1: 147 },
  articulated: { edge: 41, w: 39, y0: 78, y1: 177 },
};
const DUAL_GAP = 0.08, ART_SINGLE = [41, 215];
function vehDualWheels(veh) { return veh && extraOn(FX.MAP_DRAWINGS) ? Math.max(0, Math.min(2, veh.dualWheels | 0)) : 0; }
// The spacer that joins a pair of dual wheels on their axle, seen from above: a bar DUAL_SPACER wide at the wheels'
// middle (y), across the gap between the two tyres' facing edges xa and xb, in the colour of the tractor picture's
// front axle (grey DUAL_AXLE_GREY, black to the eye) tinted with the vehicle's colour as vehicleTinted tints the axle.
// Drawn before the tyres and DUAL_SPACER_UNDER into each, so the tyres cover its ends: it never lies over a tyre.
const DUAL_SPACER = 0.18, DUAL_SPACER_UNDER = 0.03, DUAL_AXLE_GREY = 44;
function dualSpacerSk(canvas, xa, xb, y) {
  const c = config && config.vehicle && typeof config.vehicle.color === 'number' ? config.vehicle.color & 0xFFFFFF : 0xFFFFFF;
  if (!SKP.dualSpacer || SKP.dualSpacerRgb !== c) {
    if (!SKP.dualSpacer) { SKP.dualSpacer = new CK.Paint(); SKP.dualSpacer.setAntiAlias(true); }
    const k = c === 0xFFFFFF ? 0 : DUAL_AXLE_GREY / VEH_TINT.tractor.grey; // white: the picture as it is
    SKP.dualSpacer.setColor(k ? CK.Color(((c >> 16) & 255) * k, ((c >> 8) & 255) * k, (c & 255) * k, 1)
      : CK.Color(DUAL_AXLE_GREY, DUAL_AXLE_GREY, DUAL_AXLE_GREY, 1));
    SKP.dualSpacerRgb = c;
  }
  const lo = Math.min(xa, xb) - DUAL_SPACER_UNDER, hi = Math.max(xa, xb) + DUAL_SPACER_UNDER;
  canvas.drawRect(CK.LTRBRect(lo, y - DUAL_SPACER / 2, hi, y + DUAL_SPACER / 2), SKP.dualSpacer);
}
// The dual tyres and their spacers beside a body picture drawn from x = -hx to hx and from y = yTop (row 0) down to
// yTop - 2 hy, drawn as the inner tyres are (rollingTyreSk; still with Rolling Wheels off). Drawn before the picture,
// whose tyre is the inner one and covers the spacer's inner end. at: { id, cx, cy, dir } as bodyTyresSk, the duals
// named id + 'l2' and id + 'r2'. Still, they were the articulated picture's tyre while the inner ones were the body
// picture's own, and looked nothing alike (a tester, 6 Dec 2026).
function bodyDualsSk(canvas, spec, hx, yTop, hy, at) {
  const mx = hx / 128, my = hy / 128;
  const edge = -hx + spec.edge * mx, x1 = edge - DUAL_GAP, x0 = x1 - spec.w * mx;
  const yFront = yTop - spec.y0 * my, yBack = yTop - spec.y1 * my, y = (yFront + yBack) / 2;
  dualSpacerSk(canvas, x1, edge, y);
  dualSpacerSk(canvas, -edge, -x1, y);
  const xc = (x0 + x1) / 2;
  rollingTyreSk(canvas, x0, x1, yBack, yFront, rollAt(at.id + 'l2', xc, y, at), TREADS.l);
  rollingTyreSk(canvas, -x1, -x0, yBack, yFront, rollAt(at.id + 'r2', -xc, y, at), TREADS.r);
}
// Vehicle > Wheels › Tyres (vehicle.frontTyre, vehicle.rearTyre: "540/65R38" as the host keeps it, '' for the picture's
// own; fork only): the tyres drawn as wide and as tall as they are. A tractor's front and rear; a combine's front (drive)
// and rear (steering) wheels; an articulated tractor's front and rear half (the tester saw the boxes on those pages,
// 6 Dec 2026, with the tractor's sizes in them: they drew nothing there). The picture's tyres were drawn the size the
// picture gives them whatever the tractor: on a 1.81 m track and a 2.7 m wheelbase the rear ones 0.69 m wide and 2.05 m
// tall and the front ones 0.34 m by 0.89 m, where the tester's 540/65R38 and 440/65R28 are 0.54 by 1.67 and 0.44 by
// 1.28 (the rear too wide, the front too small beside them: the tester, 1 Dec 2026). Each is drawn as the other tyres
// are, under its picture, which leaves its own out; still while Rolling Wheels is off. The width and outside diameter
// in metres of a size the host keeps, null for '' (and the tyres at the picture's size, as before).
const tyreSizes = {};
function tyreMetres(code) {
  if (!code) return null;
  if (code in tyreSizes) return tyreSizes[code];
  const m = /^(\d+)\/(\d+)R(\d+(?:\.\d+)?)$/.exec(code);
  return (tyreSizes[code] = m ? { w: +m[1] / 1000, d: +m[3] * 0.0254 + 2 * m[1] * m[2] / 100000 } : null);
}
// The vehicle's tyres to draw at their size: { front, rear }, each { w, d } or null for the picture's size (none set, or
// Fork Extras › Map drawings off). A tyre drawn as a cylinder needs its tread too (vehTyresDrawn, TREADS.f).
const NO_TYRE_SIZES = Object.freeze({ front: null, rear: null });
function vehTyreSizes(veh) {
  if (!veh || !extraOn(FX.MAP_DRAWINGS)) return NO_TYRE_SIZES;
  return { front: tyreMetres(veh.frontTyre), rear: tyreMetres(veh.rearTyre) };
}
// One axle's tyres at their size t ({ w, d }): each centred half the track out and on the axle (y 0 of the frame they
// are drawn in), with the dual tyres a DUAL_GAP further out and their spacers when duals. at: { id, cx, cy, dir } as
// bodyTyresSk, the same wheel names (still with Rolling Wheels off, rollMove ROLL_STILL).
function sizedAxleTyresSk(canvas, track, t, duals, at) {
  const xc = track / 2, R = t.d / 2;
  const tyre = (x, name, tread) => rollingTyreSk(canvas, x - t.w / 2, x + t.w / 2, -R, R, rollAt(at.id + name, x, 0, at), tread);
  if (duals) {
    const xo = xc + t.w / 2, xd = xo + DUAL_GAP + t.w / 2;
    dualSpacerSk(canvas, -xo - DUAL_GAP, -xo, 0);
    dualSpacerSk(canvas, xo, xo + DUAL_GAP, 0);
    tyre(-xd, 'l2', TREADS.l);
    tyre(xd, 'r2', TREADS.r);
  }
  tyre(-xc, 'l', TREADS.l);
  tyre(xc, 'r', TREADS.r);
}
// An articulated half: its picture without the outer tyres (ART_SINGLE), with its tyres drawn under it when tyres
// (vehTyresDrawn: the picture is then the one without its tyres; kind and id name the half), at their size when sized
// ({ w, d }, centred half the track out on the half's axle, its middle), and the dual tyres beside them when duals.
function artHalfSk(canvas, img, cx, cy, hx, hy, rotDeg, duals, tyres, kind, id, sized, track) {
  if (tyres) {
    canvas.save();
    canvas.translate(cx, cy);
    if (rotDeg) canvas.rotate(rotDeg, 0, 0);
    const at = { id, cx, cy, dir: -rotDeg }; // canvas.rotate turns it left by rotDeg
    if (sized) sizedAxleTyresSk(canvas, track, sized, duals, at);
    else {
      if (duals) bodyDualsSk(canvas, VEH_DUAL.articulated, hx, hy, hy, at);
      bodyTyresSk(canvas, kind, hx, hy, hy, at);
    }
    canvas.restore();
  }
  // Map drawings off: the whole picture, its own dual tyres touching, as official.
  const cols = extraOn(FX.MAP_DRAWINGS) ? ART_SINGLE : [0, 256];
  drawVehSpriteCols(canvas, img, cx, cy, hx, hy, rotDeg, cols[0], cols[1]);
}
// drawVehSprite with only the picture's columns c0 to c1 (of 256) drawn, where they are in the whole picture.
function drawVehSpriteCols(canvas, sk, cx, cy, hx, hy, rotDeg, c0, c1) {
  canvas.save();
  canvas.translate(cx, cy);
  if (rotDeg) canvas.rotate(rotDeg, 0, 0);
  canvas.scale(1, -1);
  const k = sk.width() / 256;
  canvas.drawImageRectOptions(sk, CK.LTRBRect(c0 * k, 0, c1 * k, sk.height()),
    CK.LTRBRect(-hx + c0 * hx / 128, -hy, -hx + c1 * hx / 128, hy), CK.FilterMode.Linear, CK.MipmapMode.None, null);
  canvas.restore();
}
// Harvester / articulated bodies (issue #88), laid out as AgOpenGPS CVehicle.DrawVehicle:
//  harvester  — body 2·tw × 3·wb centred on the pivot; steerable wheels at the REAR axle
//               (−wb), turned the opposite way to a tractor, tinted HarvesterWheelColor.
//  articulated — front/rear halves 2·tw × 1.3·wb centred ±wb/2 about the hinge, each
//               turned by half the steer angle in opposite directions.
// Returns false until the sprites are loaded so the caller falls back to the triangle.
function vehicleBodySk(canvas, p, veh, type) {
  const tw = veh.trackWidth, wb = veh.wheelbase, sizes = vehTyreSizes(veh);
  const steer = tick ? tick.vehicleSteerAngle : 0; // degrees, +right
  if (type === 1) {
    const body = skSprite(harvesterSpr);
    if (!body) return false;
    beginVehicleFrame(canvas, p);
    const wheel = frontWheelReady && (skFrontWheel || (skFrontWheel = CK.MakeImageFromCanvasImageSource(frontWheelImg)));
    if (wheel) {
      if (!SKP.harvesterWheel) {
        SKP.harvesterWheel = new CK.Paint();
        SKP.harvesterWheel.setColorFilter(CK.ColorFilter.MakeBlend(CK.Color(20, 20, 20, 1), CK.BlendMode.Modulate));
      }
      // The steering wheels' picture at its size, or stretched so its tyre (VEH_TYRES.frontWheel) is the rear tyres'.
      const ft = VEH_TYRES.frontWheel.tyre, rs = sizes.rear;
      const hx = rs ? rs.w * 128 / (ft[2] - ft[0]) : 0.25 * tw, hy = rs ? rs.d * 128 / (ft[3] - ft[1]) : 0.5 * wb;
      for (const sx of [1, -1]) drawVehSprite(canvas, wheel, sx * tw / 2, -wb, hx, hy, steer, SKP.harvesterWheel);
    }
    const tyres = vehTyresDrawn(), at = { id: 'h', cx: 0, cy: 0, dir: 0 }, duals = vehDualWheels(veh) > 0;
    // The drive wheels on the front axle, the pivot: at their size, or the picture's.
    if (tyres && sizes.front) sizedAxleTyresSk(canvas, tw, sizes.front, duals, at);
    else if (tyres) {
      if (duals) bodyDualsSk(canvas, VEH_DUAL.harvester, tw, 1.5 * wb, 1.5 * wb, at);
      bodyTyresSk(canvas, 'harvester', tw, 1.5 * wb, 1.5 * wb, at);
    }
    drawVehSprite(canvas, vehicleTinted(harvesterSpr.img, 'harvester', tyres) || body, 0, 0, tw, 1.5 * wb, 0);
  } else {
    const front = skSprite(artFrontSpr), rear = skSprite(artRearSpr);
    if (!front || !rear) return false;
    beginVehicleFrame(canvas, p);
    const tyres = vehTyresDrawn();
    const rearImg = vehicleTinted(artRearSpr.img, 'articulatedRear', tyres) || rear;
    const frontImg = vehicleTinted(artFrontSpr.img, 'articulatedFront', tyres) || front;
    const duals = vehDualWheels(veh) > 0;
    artHalfSk(canvas, rearImg, 0, -wb / 2, tw, 0.65 * wb, steer / 2, duals, tyres, 'articulatedRear', 'ar', sizes.rear, tw);
    artHalfSk(canvas, frontImg, 0, wb / 2, tw, 0.65 * wb, -steer / 2, duals, tyres, 'articulatedFront', 'af', sizes.front, tw);
    // The antennas ride the half they are on (ahead of the hinge the front one, behind it the rear), turned with it about
    // its middle as artHalfSk turns it: drawn in the frame that is not turned, they stayed put while the cab under them
    // articulated (Sourcery on fork #539).
    const ahead = (Number(veh.antennaPivot) || 0) >= 0, cy = ahead ? wb / 2 : -wb / 2;
    canvas.save();
    canvas.translate(0, cy);
    canvas.rotate(ahead ? -steer / 2 : steer / 2, 0, 0);
    canvas.translate(0, -cy);
    gpsAntennasSk(canvas, veh);
    canvas.restore();
    canvas.restore();
    return true;
  }
  gpsAntennasSk(canvas, veh);
  canvas.restore();
  return true;
}
// The vehicle's GPS antennas (fork only; the tester asked for them as on his seed drill, 5 Dec 2026), drawn in the
// vehicle frame where Vehicle › Antenna puts them: *Pivot distance* ahead of the pivot (the map's pose is the pivot: the
// antenna's place is taken out of each fix, AntennaToPivotTransform) and *Offset* right of the centre line. With Dual GPS
// on, the second antenna is drawn as far left as the first is right: side by side, the usual mount and the tester's
// (0.75 m each side); the app has no setting for where the second one is, so with the first on the centre line only it
// is drawn. Less than `dualMin` (5 cm) off it counts as on it: that is a pair fore and aft on the centre line (the other
// usual mount), and mirrored it would be two plates on top of each other where the second antenna is not (Sourcery on
// fork #539). The look is the seed drill's (DrillBody.png): a black antenna on a grey 15 cm plate. The height is not
// drawn: the map is the ground seen from above. Over everything of the vehicle, so a roof picture never hides it.
const GPS_ANTENNA = { plate: 0.15, plateR: 0.012, w: 0.06, l: 0.082, r: 0.016, dualMin: 0.05 };
function gpsAntennaPlaces(veh, gps) {
  if (!veh || !extraOn(FX.MAP_DRAWINGS)) return [];
  const y = Number(veh.antennaPivot) || 0, x = Number(veh.antennaOffset) || 0;
  return gps && gps.isDualGps && Math.abs(x) >= GPS_ANTENNA.dualMin ? [[x, y], [-x, y]] : [[x, y]];
}
function gpsAntennasSk(canvas, veh) {
  const at = gpsAntennaPlaces(veh, config && config.gps);
  if (!at.length) return;
  gpsAntennaPaints();
  for (const [x, y] of at) gpsAntennaAt(canvas, x, y);
}
// The paints are made first and kept together once all are made: one kept while a later one failed would never be
// made (Sourcery on fork #539). Each its own key in SKP, so Screen & Alerts › Smoothing reaches it (applyLineSmoothing).
function gpsAntennaPaints() {
  if (SKP.gpsPlate) return;
  const fill = (rgb, a) => { const q = new CK.Paint(); q.setAntiAlias(true); q.setColor(ckColor(rgb)); if (a < 1) q.setAlphaf(a); return q; };
  const edge = (rgb, w) => { const q = fill(rgb, 1); q.setStyle(CK.PaintStyle.Stroke); q.setStrokeWidth(w); return q; };
  const made = { gpsPlate: fill('#b4bac0', 1), gpsPlateEdge: edge('#4d5258', 0.008), gpsAntenna: fill('#17181a', 1),
    gpsAntennaEdge: edge('#000000', 0.005), gpsShine: fill('#5a5f66', 0.8) };
  Object.assign(SKP, made);
}
// One antenna (the plate, the antenna on it and its shine) centred at x across, y ahead, in the frame set up before.
// The implement's own GPS antenna is drawn with it too (implementGpsSk), so both receivers look alike.
function gpsAntennaAt(canvas, x, y) {
  const A = GPS_ANTENNA, rr = (l, b, r, t, k) => CK.RRectXY(CK.LTRBRect(l, b, r, t), k, k);
  const plate = rr(x - A.plate / 2, y - A.plate / 2, x + A.plate / 2, y + A.plate / 2, A.plateR);
  canvas.drawRRect(plate, SKP.gpsPlate); canvas.drawRRect(plate, SKP.gpsPlateEdge);
  const ant = rr(x - A.w / 2, y - A.l / 2, x + A.w / 2, y + A.l / 2, A.r);
  canvas.drawRRect(ant, SKP.gpsAntenna); canvas.drawRRect(ant, SKP.gpsAntennaEdge);
  canvas.drawRRect(rr(x - 0.018, y + 0.006, x + 0.002, y + 0.03, 0.008), SKP.gpsShine); // its front left catches the light
}
function beginVehicleFrame(canvas, p) {
  canvas.save();
  canvas.concat(perspM);
  canvas.translate(p.e - camE, p.n - camN); // camera-relative (f64) — see buildScreenMatrix
  canvas.rotate(-p.heading * 180 / Math.PI, 0, 0); // vehicle frame: +Y forward, +X right
}
// Svenn arrow (AgOpenGPS CVehicle): a yellow chevron ahead of the front axle that keeps
// its size on screen, so the heading reads at any zoom (#110).
function svennArrowSk(canvas, p) {
  const veh = config && config.vehicle, disp = config && config.display;
  if (!veh || !disp || !disp.svennArrowVisible) return;
  const camDist = vh / pxPerM;                // ~ AgOpenGPS camSetDistance (m)
  const dist = camDist * 0.07, width = dist * 0.22, wb = veh.wheelbase || 3;
  if (!SKP.svenn) { SKP.svenn = new CK.Paint(); SKP.svenn.setStyle(CK.PaintStyle.Stroke); SKP.svenn.setColor(ckColor('rgb(242,242,26)')); SKP.svenn.setStrokeJoin(CK.StrokeJoin.Round); SKP.svenn.setStrokeCap(CK.StrokeCap.Round); lineSmoothApplied = null; }
  const lw = Math.max(1, (config.autosteer && config.autosteer.lineWidth) || 2);
  SKP.svenn.setStrokeWidth(lw / pxPerM);      // px → metres (drawn in the vehicle frame)
  const path = CK.Path.MakeFromCmds([
    CK.MOVE_VERB, width, wb + dist,
    CK.LINE_VERB, 0, wb + width + 0.5 + dist,
    CK.LINE_VERB, -width, wb + dist,
  ]);
  if (!path) return;
  beginVehicleFrame(canvas, p);
  canvas.drawPath(path, SKP.svenn);
  canvas.restore();
  path.delete();
}
function vehicleSk(canvas, p) {
  const veh = config && config.vehicle;
  const type = veh ? Math.max(0, Math.min(2, veh.type | 0)) : 0; // 0 Tractor / 1 Harvester / 2 Articulated
  if (vehRolling()) rollMotion(p); else { rollLast = null; rollMove = ROLL_STILL; } // once a frame, before any wheel is drawn
  // A drawing the user imported for this vehicle type, in place of the app's own (fork only, js/machine-pictures.js;
  // the page's own tests run this file without it).
  if (typeof MachinePictures !== 'undefined' && MachinePictures.drawVehicle(canvas, p)) return;
  if (type !== 0 && veh.trackWidth > 0.01 && veh.wheelbase > 0.01 && vehicleBodySk(canvas, p, veh, type)) return;
  if (type === 0 && tractorReady && veh && veh.trackWidth > 0.01 && veh.wheelbase > 0.01) {
    if (!skTractor) skTractor = CK.MakeImageFromCanvasImageSource(tractorImg);
    if (skTractor) {
      const bW = veh.trackWidth / (2 * SPR_HALFX);
      const bH = veh.wheelbase / (SPR_FRONT - SPR_REAR);
      const half = bW / 2, top = (1 - SPR_REAR) * bH, bot = -SPR_REAR * bH;
      beginVehicleFrame(canvas, p);
      const duals = vehDualWheels(veh), drawn = vehTyresDrawn(), sizes = vehTyreSizes(veh);
      const at = { id: 't', cx: 0, cy: 0, dir: 0 };
      if (drawn && sizes.rear) sizedAxleTyresSk(canvas, veh.trackWidth, sizes.rear, duals > 0, at);
      else if (drawn) {
        if (duals) bodyDualsSk(canvas, VEH_DUAL.tractor, half, top, bH / 2, at);
        bodyTyresSk(canvas, 'tractor', half, top, bH / 2, at);
      }
      // Body sprite (scale 1,-1 = bitmap rows top-down → world N up).
      canvas.save();
      canvas.scale(1, -1);
      const body = vehicleTinted(tractorImg, 'tractor', drawn, implOwnLinks) || skTractor;
      const whole = CK.LTRBRect(0, 0, body.width(), body.height()), place = CK.LTRBRect(-half, -top, half, -bot);
      const roof = cabRoof(veh);
      if (roof) {
        // Flipped, the picture's column c is at x = -half + c * bW / 256 and its row r at y = -top + r * bH / 256.
        const R = VEH_ROOF, kx = body.width() / 256, ky = body.height() / 256;
        // A pixel round the roof too: drawn smooth, the picture's roof outline showed as a line across the fill.
        const old = CK.LTRBRect(-half + (R[0] - 1) * bW / 256, -top + (R[1] - 1) * bH / 256, -half + (R[2] + 1) * bW / 256, -top + (R[3] + 1) * bH / 256);
        canvas.save();
        canvas.clipRect(old, CK.ClipOp.Difference, false);
        canvas.drawImageRectOptions(body, whole, place, CK.FilterMode.Linear, CK.MipmapMode.None, null);
        canvas.restore();
        rearAxleSk(canvas, old);
        // Where the picture's roof was and the roof at its size is not, the picture as it is just behind its roof (the
        // mudguards' inner edges, the housing between them) carried forward to the roof, and ahead of the roof's middle
        // the picture just ahead of it carried back: a flat fill there cut across the mudguards (the tester, 5 Dec 2026).
        const mid = Math.min(Math.max(-(roof.back + roof.l / 2), old[1]), old[3]);
        canvas.drawImageRectOptions(body, CK.LTRBRect((R[0] - 1) * kx, (R[3] + 1) * ky, (R[2] + 1) * kx, (R[3] + 3) * ky),
          CK.LTRBRect(old[0], mid, old[2], old[3]), CK.FilterMode.Linear, CK.MipmapMode.None, null);
        canvas.drawImageRectOptions(body, CK.LTRBRect((R[0] - 1) * kx, (R[1] - 3) * ky, (R[2] + 1) * kx, (R[1] - 1) * ky),
          CK.LTRBRect(old[0], old[1], old[2], mid), CK.FilterMode.Linear, CK.MipmapMode.None, null);
        cabBaseSk(canvas, roof);
        // Cut to its round corners: the picture's mudguards fill the corners of its box behind, red over the base.
        canvas.save();
        canvas.clipRRect(cabOutline(roof, 0), CK.ClipOp.Intersect, true);
        canvas.drawImageRectOptions(body, CK.LTRBRect(R[0] * kx, R[1] * ky, R[2] * kx, R[3] * ky),
          CK.LTRBRect(-roof.w / 2, -(roof.back + roof.l), roof.w / 2, -roof.back), CK.FilterMode.Linear, CK.MipmapMode.None, null);
        canvas.restore();
      } else canvas.drawImageRectOptions(body, whole, place, CK.FilterMode.Linear, CK.MipmapMode.None, null);
      canvas.restore();
      if (body !== skTractor) tailLightsSk(canvas, half, top, bH, brakeLightsLit()); // taken out of the picture
      // Steerable front wheels: one sprite drawn at both front-axle ends, rotated by the
      // live wheel angle (translate ±trackWidth/2, wheelbase −0.05; rotate −steer;
      // scale 1,-1; centred dst).
      if (frontWheelReady && (skFrontWheel || (skFrontWheel = CK.MakeImageFromCanvasImageSource(frontWheelImg)))) {
        const steerDeg = -(tick ? tick.vehicleSteerAngle : 0); // tick angle already in degrees, +right
        const woX = veh.trackWidth / 2, woY = veh.wheelbase - 0.05;
        // The wheel's picture at its size, or stretched so its tyre (VEH_TYRES.frontWheel, in the picture's 256
        // units) is the front tyres' size (vehTyreSizes; its own tread is needed to draw it there).
        const ft = VEH_TYRES.frontWheel.tyre, sized = sizes.front && treadPaint(TREADS.f) ? sizes.front : null;
        const ww = sized ? sized.w * 256 / (ft[2] - ft[0]) : FW_W, wh = sized ? sized.d * 256 / (ft[3] - ft[1]) : FW_H;
        const fw = sized ? sized.w : 0.378; // the tyre's width (FrontTireWidth)
        const wsrc = CK.LTRBRect(0, 0, skFrontWheel.width(), skFrontWheel.height());
        const wdst = CK.LTRBRect(-ww / 2, -wh / 2, ww / 2, wh / 2);
        // Dual front wheels: the same wheel again, a tyre's width and a gap further out, turned with it about the
        // inner wheel's middle; the spacer first, half a tyre's width out, then the gap.
        if (duals === 2) for (const sx of [1, -1]) {
          canvas.save();
          canvas.translate(sx * woX, woY);
          canvas.rotate(steerDeg, 0, 0);
          dualSpacerSk(canvas, sx * fw / 2, sx * (fw / 2 + DUAL_GAP), 0);
          canvas.restore();
        }
        // The tyre is drawn under the picture without it, as the rear ones (still when not rolling).
        const ownTyre = (drawn && treadPaint(TREADS.f)) || !!sized;
        const wheel = (ownTyre && vehicleTinted(frontWheelImg, 'frontWheel', true)) || skFrontWheel;
        for (const sx of duals === 2 ? [1, -1, 2, -2] : [1, -1]) {
          canvas.save();
          canvas.translate(Math.sign(sx) * woX, woY);
          canvas.rotate(steerDeg, 0, 0);
          const out = Math.abs(sx) === 2 ? Math.sign(sx) * (fw + DUAL_GAP) : 0;
          if (out) canvas.translate(out, 0);
          if (ownTyre) {
            const dist = rollAt('f' + sx, out, 0, { cx: Math.sign(sx) * woX, cy: woY, dir: -steerDeg });
            rollingTyreSk(canvas, -ww / 2 + ft[0] / 256 * ww, -ww / 2 + ft[2] / 256 * ww,
              wh / 2 - ft[3] / 256 * wh, wh / 2 - ft[1] / 256 * wh, dist, TREADS.f);
          }
          canvas.scale(1, -1);
          canvas.drawImageRectOptions(wheel, wsrc, wdst, CK.FilterMode.Linear, CK.MipmapMode.None, null);
          canvas.restore();
        }
      }
      gpsAntennasSk(canvas, veh);
      canvas.restore();
      return;
    }
  }
  const xy = w2s(p.e, p.n);
  canvas.save();
  canvas.translate(xy[0], xy[1]);
  canvas.rotate(screenHeading(p.e, p.n, p.heading) * 180 / Math.PI, 0, 0); // degrees; ground-aligned under tilt
  if (skTri) canvas.drawPath(skTri, SKP.vehicle);
  canvas.restore();
}
// Background imagery as an SkImage — decoded once from the loaded <img> and
// cached, re-decoded only when the imagery version changes (same trigger as the
// 2D path's <img> swap). drawImageRectOptions with Linear filtering = the 2D
// path's imageSmoothingEnabled=true.
// Tiled ground texture: a repeating shader over a camera-centred world rect, drawn under
// the perspective matrix so it foreshortens with tilt. One tile = 50 m. CanvasKit's
// makeShaderOptions localMatrix maps texel→local(world), so W texels span 50 m
// when the scale is 50/W. Shader + paint are built once (world-anchored — no per-frame
// rebuild; the tiles stay fixed in the world and scroll under the vehicle).
function drawGroundTextureSk(canvas) {
  const disp = config && config.display;
  if (!disp || !disp.fieldTextureVisible) return;
  if (mapIsDay ? !groundReadyDay : !groundReadyNight) return;
  let skGround = mapIsDay ? skGroundDay : skGroundNight;
  if (!skGround) {
    skGround = CK.MakeImageFromCanvasImageSource(mapIsDay ? groundImgDay : groundImgNight);
    if (!skGround) return;
    if (mapIsDay) skGroundDay = skGround; else skGroundNight = skGround;
    if (!SKP.ground) { SKP.ground = new CK.Paint(); SKP.ground.setAntiAlias(false); }
  }
  const W = skGround.width(), H = skGround.height();
  // We render camera-relative, but the tiles must stay anchored to WORLD. The pattern
  // repeats every 50 m, so only camE,camN MOD 50 affects alignment — using the remainder
  // keeps the shader's local-matrix translation small (f32-safe → no shimmer). texel =
  // (W/50)(P + off) ⇒ texel→local matrix is scale(50/W) then translate(-off).
  // Texture Moves off: the tiles stay fixed to the camera instead of the world (#110).
  const moves = disp.fieldTextureMoveable !== false;
  const offE = moves ? camE - Math.floor(camE / 50) * 50 : 0;
  const offN = moves ? camN - Math.floor(camN / 50) * 50 : 0;
  const lm = [50 / W, 0, -offE, 0, 50 / H, -offN, 0, 0, 1];
  if (SKP.groundShader) SKP.groundShader.delete(); // free last frame's shader (already flushed)
  SKP.groundShader = skGround.makeShaderOptions(
    CK.TileMode.Repeat, CK.TileMode.Repeat, CK.FilterMode.Linear, CK.MipmapMode.Linear, lm);
  SKP.ground.setShader(SKP.groundShader);
  const half = Math.max(Math.max(vw, vh) / pxPerM, 300); // cover the view; see far under tilt
  canvas.save();
  canvas.concat(perspM);
  canvas.drawRect(CK.LTRBRect(-half, -half, half, half), SKP.ground); // camera-relative
  canvas.restore();
}
let skImagery = null, skImageryVer = null, skImageryMult = -1;
function drawImagerySk(canvas) {
  if (!imageryImg || !imageryRect) return;
  if (config && config.display && config.display.imageryVisible === false) return; // Screen & Alerts › Aerial Imagery (#500)
  // Quality button: scale the imagery LOD by DisplayResolutionMultiplier so the background
  // degrades with quality. Ultra = full res; lower quality = downsampled (also a
  // real GPU/memory win on the tablet). Downsample via a 2D canvas (reliable browser scaling).
  const mult = (config && config.display && config.display.resolutionMultiplier) || 1;
  if (skImageryVer !== imageryVer || skImageryMult !== mult || !skImagery) {
    if (skImagery) skImagery.delete();
    let src = imageryImg;
    if (mult > 1.01 && imageryImg.naturalWidth > 0) {
      const w = Math.max(1, Math.round(imageryImg.naturalWidth / mult));
      const h = Math.max(1, Math.round(imageryImg.naturalHeight / mult));
      const cv = document.createElement('canvas');
      cv.width = w; cv.height = h;
      const ctx = cv.getContext('2d');
      ctx.imageSmoothingEnabled = true;
      ctx.drawImage(imageryImg, 0, 0, w, h);
      src = cv;
    }
    skImagery = CK.MakeImageFromCanvasImageSource(src);
    skImageryVer = imageryVer;
    skImageryMult = mult;
  }
  if (!skImagery) return;
  const r = imageryRect;
  drawImageWorldSk(canvas, skImagery, r.minE, r.minN, r.maxE, r.maxN, CK.FilterMode.Linear);
}
// Draw a north-up image over a world rect under the perspective matrix. The image
// (top row = high northing) is placed via a px→world affine, then perspM warps it
// — Skia does perspective-correct sampling AND near-plane clipping on the GPU, so
// it stays correct even when part of the rect falls behind the tilted camera.
function drawImageWorldSk(canvas, img, minE, minN, maxE, maxN, filter, mipMode) {
  const w = img.width(), h = img.height();
  // Map image px → CAMERA-RELATIVE world (minE-camE …): the world−camera offset is done
  // here in f64 so only small coords reach the f32 matrix — no floating-origin jitter on
  // imagery/coverage. See buildScreenMatrix.
  const imgToWorld = [(maxE - minE) / w, 0, minE - camE, 0, -(maxN - minN) / h, maxN - camN, 0, 0, 1];
  // Photo layers (imagery / satellite tiles, Linear filter) recede to the horizon
  // under perspective → heavy minification → shimmer/crawl under motion without a
  // mip chain. Trilinear mipmaps fix it. Callers
  // may override the mip mode: coverage uses Linear sampling but mip-free, so its edges
  // smooth (bilinear) without paying the per-update mip-regen on a multi-MP texture.
  const mip = (mipMode !== undefined) ? mipMode
    : ((filter === CK.FilterMode.Linear) ? CK.MipmapMode.Linear : CK.MipmapMode.None);
  canvas.save();
  canvas.concat(perspM);
  canvas.concat(imgToWorld);
  canvas.drawImageOptions(img, 0, 0, filter, mip, null);
  canvas.restore();
}

// The paint of scene ring bi: the outer boundary, or an obstacle by its choice (boundaryKind
// 1 U-turn, 2 go around, 3 drive through). With Fork Extras › Go around... off a Go around
// obstacle has a U-turn before it, as official, and is drawn so.
function boundaryRingPaint(bi) {
  const k = scene.boundaryKind ? scene.boundaryKind[bi] : (scene.boundaryInner[bi] ? 1 : 0);
  return k === 2 ? (extraOn(FX.OBSTACLES) ? SKP.boundaryGoRound : SKP.boundaryInner)
    : k === 3 ? SKP.boundaryDriveThru : k ? SKP.boundaryInner : SKP.boundary;
}
// The ring selected in the open boundary menu (the list and the rings share their index), or -1.
function boundaryMenuSelectedRing() {
  return boundary && boundary.selectedIndex >= 0 && document.getElementById('boundarymenu').classList.contains('open')
    ? boundary.selectedIndex : -1;
}

// ---- The implement's picture on the map (Tool > Type > Picture on the map; fork only) ----
// A top view drawn to scale at the tool's real hitch points: the tool position the host sends and the
// vehicle's hitches, so the picture sits where AgOpenWeb puts the tool, never on the tractor's wheels.
// Each picture is drawn only with the tool type it is made for; otherwise the section bars and the
// hitch line, as before. Over a picture the section bars shrink to a strip where it works.
const implPics = {}; // loaded the first time a picture is drawn
// A picture that failed to load (a second screen's Wi-Fi dropping the request) is asked for again, not left as none: the
// map drew the section bars for good, with the picture chosen (Sourcery on fork #331). 5 s after the first failure, twice
// as long after each one after it, a minute at most, so a picture the host does not have is not asked for every 5 s by
// every screen; and a request with no answer in 20 s counts as a failure and is made again (a request a Wi-Fi dropped can
// stay pending with no error; Sourcery on fork #496).
const IMPL_PIC_RETRY_MS = 5000, IMPL_PIC_RETRY_MAX_MS = 60000, IMPL_PIC_STALL_MS = 20000;
function implPicWait(fails) { return Math.min(IMPL_PIC_RETRY_MS * 2 ** Math.max(fails - 1, 0), IMPL_PIC_RETRY_MAX_MS); }
function implSprite(src) {
  const now = performance.now();
  let s = implPics[src], fails = 0;
  if (s && !s.ready) {
    const stalled = !s.failedAt && now - s.askedAt > IMPL_PIC_STALL_MS;
    if (stalled || (s.failedAt && now - s.failedAt > implPicWait(s.fails))) {
      s.img.onload = s.img.onerror = null; // a late answer to the request given up is not taken
      fails = s.fails + (stalled ? 1 : 0);
      s = null;
    }
  }
  if (!s) {
    const t = s = implPics[src] = loadSprite(src);
    t.fails = fails;
    t.askedAt = now;
    t.img.onerror = () => { t.fails++; t.failedAt = performance.now(); };
  }
  return skSprite(s);
}
let implementPictureOn = false, implPicFailed = false;
// The widest implement a picture drawn from shapes is made for, m: a twin-disc spreader's 54 m bout; headers,
// rakes, planters and air seeders are under 30 m.
const IMPL_SHAPES_MAX_W = 60;
// The implement's picture drew the tractor's lower links to its own pins this frame (iLowerLinks), so the tractor is
// drawn without the links in its picture (vehicleTinted's noLinks): drawn before the tractor, in the same frame.
let implOwnLinks = false;
let implementStrip = { half: 1.0, ahead: 0 }; // the strip's half depth and its move ahead of the tool point (m)
// The implement's colour (Tool > Type > Colour on the map, tool.pictureColor 0xRRGGBB, red by default; fork only): while a
// picture drawn from shapes is drawn, its paint (the reds, greens and yellows of IC) is drawn in that colour and its
// darker parts in a darker shade of it (ip). Tyres, discs, tines, tanks and frames in grey keep theirs. The pictures
// from photos (the seed drill, the front sprayer) keep their colours; a combine's header takes it, or the combine's
// colour while it is left red (headerColour).
const IMPL_DEFAULT_COLOUR = 0xC8322B; // ToolConfig.DefaultPictureColor
let implRecolour = null;
function implColour(tl) {
  const c = tl && typeof tl.pictureColor === 'number' ? tl.pictureColor : -1;
  return c >= 0 && c <= 0xFFFFFF ? c : IMPL_DEFAULT_COLOUR;
}
function implementPictureSk(canvas) {
  implementPictureOn = false;
  implOwnLinks = false;
  try { implWorkLeft(); } catch (e) { } // the way the work goes, followed with no picture shown too; never the map
  const tl = config && config.tool, veh = config && config.vehicle;
  if (!tl || !veh || !extraOn(FX.MAP_DRAWINGS)) return false; // Map drawings off: the section bars, as official
  // A drawing the user imported for this tool type comes first (fork only, js/machine-pictures.js); one that fails, or
  // is still loading, leaves the app's own picture.
  const saves0 = canvas.getSaveCount();
  let imported = null;
  try { if (typeof MachinePictures !== 'undefined') imported = MachinePictures.drawTool(canvas, tl, veh); }
  catch (e) { if (!implPicFailed) { implPicFailed = true; console.warn('imported implement picture:', e); } }
  finally { canvas.restoreToCount(saves0); }
  if (imported) { implementStrip = imported; implementPictureOn = true; return true; }
  const pic = IMPLEMENT_PICTURES.find(q => q.id === (tl.picture | 0));
  if (!pic || pic.type !== (tl.type | 0) || !pic.vehicles.includes(veh.type | 0)) return false;
  // A picture drawn from shapes has its rows, discs, guards and snouts made from the tool's width on every frame,
  // and a width typed wrong (64 sections of 50 m) made thousands of them a frame and stalled the map: wider than any
  // implement drawn so (IMPL_SHAPES_MAX_W) it is the section bars (Sourcery on fork #333).
  if (!pic.photo && !((tl.totalWidth || 0) <= IMPL_SHAPES_MAX_W)) return false;
  // A picture that fails is left out (the section bars instead), never the whole map: a throw in the frame's
  // draw leaves the map blank.
  const saves = canvas.getSaveCount(), col = implColour(tl);
  let drawn = null;
  implRecolour = pic.photo ? null : { main: col, dark: hdrShade(col, 0.55) };
  try { drawn = pic.draw(canvas, tl, veh); }
  catch (e) { if (!implPicFailed) { implPicFailed = true; console.warn('implement picture:', e); } }
  finally { canvas.restoreToCount(saves); implRecolour = null; }
  if (!drawn) { implOwnLinks = false; return false; }
  implementStrip = drawn;
  implementPictureOn = true;
  return true;
}
// A picture into the rectangle l..r across, t..b along (m, in the frame set up before; y backwards).
function drawImplPic(canvas, sk, l, t, r, b) {
  canvas.drawImageRectOptions(sk, CK.LTRBRect(0, 0, sk.width(), sk.height()), CK.LTRBRect(l, t, r, b),
    CK.FilterMode.Linear, CK.MipmapMode.Linear, null);
}
// A semi-mounted seed drill. The headstock rides on the tractor (its heading), from the lower links to
// the drawbar pin (Vehicle > Hitch); the drill swings about that pin with the tool's heading (the
// host's, from the hitch's movement), so the working line (between the coulter banks) is where the
// map paints. Pictures (DrillBody, DrillHeadstock): metres from the pin, +y backwards.
// The headstock is a casting: its link balls are DRILL_BALLS_TO_PIN ahead of the pin, DRILL_BALL_SPREAD apart
// (a tester's own drill, measured). The tractor's lower links are drawn to those balls (iLowerLinks' way, with no
// top link: a two-point hitch), so they end at the balls wherever Vehicle > Hitch puts the pin: the links in the
// tractor's picture ended about 1 m behind the axle whatever the hitch (the tester, 1 Dec 2026).
const DRILL_BALLS_TO_PIN = 0.50, DRILL_BALL_SPREAD = 0.965;
// The drill's own wheels, where DrillBody.png has them: x from the middle to a wheel's centre (inside the drill's
// sides, just outside the two bars that carry the axle: the tester's photo, 1 Dec 2026), y behind the pin, the
// tyre's width and diameter, metres. They are drawn again over the picture's as the tractor's tyres are (still with
// Rolling Wheels off), and they turn only while no section is on: sowing, the drill is carried on its coulters with the
// wheels off the ground; lifted, it runs on them (the tester asked for it as the sign of which it is).
const DRILL_WHEEL = { x: 1.06, y: 4.15, w: 0.52, d: 0.79 };
// How far an implement's own wheel has rolled (rollDistance, by its name): the move of its place on the ground (e, n)
// since the frame before, along the implement's heading h, counted only while the wheel is on the ground. Not rolled: a
// jump (a new position, the simulator reset, the implement sprung back behind the tractor: 5 m or more, or its heading
// turned half a radian, as rollMotion), nor the way since a frame it was not drawn in (Rolling Wheels off, another
// picture, the map under the card drawer, the page not drawn for a second): the tread took that in one step (Sourcery
// on fork #436 and #494: rollFrame counted only the frames the vehicle was drawn in, so after the drawer the next frame
// still read as the one after).
const implWheelAt = {};
function implWheelRoll(id, e, n, h, onGround) {
  const last = implWheelAt[id], now = { e, n, h, f: rollFrame, t: performance.now() };
  implWheelAt[id] = now;
  let d = rollDistance[id] || 0;
  if (last && onGround && last.f === now.f - 1 && now.t - last.t < 1000) {
    const de = e - last.e, dn = n - last.n, dh = Math.atan2(Math.sin(h - last.h), Math.cos(h - last.h));
    if (Math.hypot(de, dn) < 5 && Math.abs(dh) < 0.5) d += de * Math.sin(h) + dn * Math.cos(h);
  }
  return (rollDistance[id] = d);
}
// Is any section on? The Tick's colour codes: 1 on by hand, 2 on in Auto, 3 on and turning off.
function implSectionOn() {
  const secs = (tick && tick.sections) || [];
  for (let i = 0; i < secs.length; i++) if (secs[i] >= 1 && secs[i] <= 3) return true;
  return false;
}
function seedDrillPictureSk(canvas, tl, veh) {
  const t = renderToolShown(), p = renderPose();
  if (!t || !p || (!t.e && !t.n)) return null;
  const body = implSprite('/icons/DrillBody.png'), head = implSprite('/icons/DrillHeadstock.png');
  if (!body || !head) return null;
  const back = tl.trailingHitchLength + tl.trailingToolToPivotLength; // the pin to the working line
  const pe = t.e + Math.sin(t.heading) * back, pn = t.n + Math.cos(t.heading) * back;
  canvas.save();
  canvas.concat(perspM);
  canvas.translate(pe - camE, pn - camN);
  canvas.rotate(-t.heading * 180 / Math.PI, 0, 0); // the tool's frame: +X right, +Y forward
  canvas.save();
  canvas.scale(1, -1);
  drawImplPic(canvas, body, -1.75, -0.25, 1.75, 5.0);
  canvas.restore();
  if (vehTyresDrawn()) {
    const w = DRILL_WHEEL, sh = Math.sin(t.heading), ch = Math.cos(t.heading), onWheels = vehRolling() && !implSectionOn();
    for (const s of [-1, 1]) {
      const e = pe + ch * s * w.x - sh * w.y, n = pn - sh * s * w.x - ch * w.y; // the wheel's place on the ground
      const dist = implWheelRoll('drill' + s, e, n, t.heading, onWheels);
      rollingTyreSk(canvas, s * w.x - w.w / 2, s * w.x + w.w / 2, -w.y - w.d / 2, -w.y + w.d / 2, dist,
        s < 0 ? TREADS.l : TREADS.r);
    }
  }
  canvas.restore();
  const pin = Math.abs(veh.hitchLength), balls = pin - DRILL_BALLS_TO_PIN;
  implTractorFrame(canvas, p);
  if (balls > 0.35) { // behind the axle housing the links come out from under; a shorter hitch keeps the tractor's own
    for (const s of [-1, 1]) iBar(canvas, s * 0.25, 0.2, s * DRILL_BALL_SPREAD / 2, balls, IC.dark, 0.08);
    implOwnLinks = true;
  }
  drawImplPic(canvas, head, -0.70, pin - 0.60, 0.70, pin + 0.15);
  canvas.restore();
  return { half: 0.09, ahead: 0 };
}
// A front sprayer boom at the working point (Vehicle > Front hitch + Tool > Hitch to working point,
// ahead of the rear axle) and its tank on the rear lower links (Vehicle > Rear 3-point hitch). Both
// ride on the tractor. Pictures: SprayerBoom from the nozzle line, SprayerTank from the lower-link
// pins, metres, +y backwards. The strip is the ground just behind the nozzles.
function frontSprayerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const boom = implSprite('/icons/SprayerBoom.png'), tank = implSprite('/icons/SprayerTank.png');
  if (!boom || !tank) return null;
  beginVehicleFrame(canvas, p);
  canvas.save();
  canvas.scale(1, -1);
  // The lower links to the tank frame's pins (in SprayerTank, 0.415 m either side, on its front bar at y = 0), the
  // top link to that bar's middle; the pins drawn over the links' ends.
  const L = Math.abs(veh.threePointHitchLength);
  iLowerLinks(canvas, L, 0.415, L - 0.025);
  canvas.translate(0, L);
  drawImplPic(canvas, tank, -0.80, -0.12, 0.80, 1.10);
  canvas.restore();
  canvas.translate(0, Math.abs(veh.frontHitchLength) + tl.workingPointFromHitch);
  canvas.scale(1, -1);
  drawImplPic(canvas, boom, -4.10, -0.40, 4.10, 1.10);
  canvas.restore();
  return { half: 0.035, ahead: -0.095 };
}
// A combine's header at the working point (Vehicle > Front hitch + Tool > Hitch to working point), as wide
// as the tool, drawn here rather than from a picture: headers come in every width and the dividers and
// snouts keep their size. Its frame takes the implement's colour or the combine's (headerColour), and a feeder
// house joins it to the combine's body (the harvester picture's front, 1.5 wheelbases ahead of the pivot).
// Metres, the cutter bar (grain) or the stalk rolls (maize) on y = 0, +y forward.
const hdrPaints = {};
function hdrPaint(key, rgb, stroke) {
  let h = hdrPaints[key];
  if (!h) {
    const p = new CK.Paint(); p.setAntiAlias(true);
    p.setStyle(stroke ? CK.PaintStyle.Stroke : CK.PaintStyle.Fill);
    if (stroke) { p.setStrokeWidth(stroke); p.setStrokeCap(CK.StrokeCap.Round); }
    h = hdrPaints[key] = { p, rgb: -1 };
  }
  if (h.rgb !== rgb) { h.p.setColor(CK.Color((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255, 1)); h.rgb = rgb; }
  return h.p;
}
function hdrShade(rgb, k) {
  const c = (v) => Math.max(0, Math.min(255, Math.round(v * k)));
  return (c((rgb >> 16) & 255) << 16) | (c((rgb >> 8) & 255) << 8) | c(rgb & 255);
}
function hdrRect(canvas, l, b, r, t, paint) { canvas.drawRect(CK.LTRBRect(l, b, r, t), paint); }
// Paths from verbs (CanvasKit 0.41 paths are immutable): segs is a list of [x0, y0, x1, y1, ...] runs.
function hdrStroke(canvas, segs, paint) {
  const cmds = [];
  for (const g of segs) { cmds.push(CK.MOVE_VERB, g[0], g[1]); for (let i = 2; i < g.length; i += 2) cmds.push(CK.LINE_VERB, g[i], g[i + 1]); }
  const path = cmds.length ? CK.Path.MakeFromCmds(cmds) : null;
  if (path) { canvas.drawPath(path, paint); path.delete(); }
}
function hdrPoly(canvas, pts, fill, line) {
  const cmds = [CK.MOVE_VERB, pts[0], pts[1]];
  for (let i = 2; i < pts.length; i += 2) cmds.push(CK.LINE_VERB, pts[i], pts[i + 1]);
  cmds.push(CK.CLOSE_VERB);
  const path = CK.Path.MakeFromCmds(cmds);
  if (!path) return;
  canvas.drawPath(path, fill);
  if (line) canvas.drawPath(path, line);
  path.delete();
}
// How far ahead of the pivot the combine's picture ends, in wheelbases: HarvesterAoG.png is drawn 3 wheelbases long
// (vehicleBodySk) but its body starts 66 of its 256 rows down, so its front is 0.73 of a wheelbase ahead. The feeder
// house is drawn from there to the header, so a header set further out is still on the combine: it was drawn from 1.5
// wheelbases, past the picture's front, and the header floated ahead of the combine (a tester, 6 Dec 2026).
const HARVESTER_FRONT = 1.5 * (1 - 2 * 66 / 256);
// A header's colour. Makers paint their headers as their combines (a Claas header green, a New Holland one yellow), so
// a header left in the implement's red (IMPL_DEFAULT_COLOUR) is drawn in the combine's colour, Vehicle › Machine brand
// (asked 6 Dec 2026). A colour picked for it, a header of another make, is kept; a combine with no brand keeps the red.
function headerColour(tl, veh) {
  const c = implColour(tl), v = veh && typeof veh.color === 'number' ? veh.color & 0xFFFFFF : 0xFFFFFF;
  return c === IMPL_DEFAULT_COLOUR && v !== 0xFFFFFF ? v : c;
}
// The header's frame, its auger and the feeder house: shared by both headers. Returns the paints.
function headerFrameSk(canvas, tl, veh, w, back) {
  const frame = headerColour(tl, veh);
  const P = {
    frame: hdrPaint('frame', frame), dark: hdrPaint('dark', hdrShade(frame, 0.55)),
    lightRgb: hdrShade(frame, 1.3), steel: hdrPaint('steel', 0x4A4A4A),
    edge: hdrPaint('edge', 0x1E1E1E, 0.03), flight: hdrPaint('flight', 0x9A9A9A, 0.05),
  };
  // Feeder house to the combine's body.
  const bodyFront = HARVESTER_FRONT * (veh.wheelbase || 3) - (Math.abs(veh.frontHitchLength) + tl.workingPointFromHitch);
  if (bodyFront < back - 0.2) { hdrRect(canvas, -0.7, bodyFront, 0.7, back - 0.2, P.dark); hdrRect(canvas, -0.7, bodyFront, 0.7, back - 0.2, P.edge); }
  // Back wall and auger trough.
  hdrRect(canvas, -w / 2, back - 0.25, w / 2, back, P.frame); hdrRect(canvas, -w / 2, back - 0.25, w / 2, back, P.edge);
  hdrRect(canvas, -w / 2, back, w / 2, back + 0.5, P.steel);
  const fl = [];
  for (let x = -w / 2 + 0.15; x < w / 2 - 0.1; x += 0.3) fl.push([x, back + 0.05, x + 0.18, back + 0.45]);
  hdrStroke(canvas, fl, P.flight);
  return P;
}
function grainHeaderPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const w = Math.max(2, tl.totalWidth || 6), back = -1.75;
  beginVehicleFrame(canvas, p);
  canvas.translate(0, Math.abs(veh.frontHitchLength) + tl.workingPointFromHitch);
  const P = headerFrameSk(canvas, tl, veh, w, back);
  hdrRect(canvas, -w / 2, back + 0.5, w / 2, 0, P.dark);                       // the floor
  for (const s of [-1, 1]) {                                                    // end plates and dividers
    hdrRect(canvas, s * w / 2, back - 0.25, s * (w / 2 + 0.1), 0.05, P.frame);
    hdrPoly(canvas, [s * (w / 2 + 0.1), 0.05, s * (w / 2 + 0.06), 0.85, s * (w / 2 - 0.12), 0.05], P.frame, P.edge);
  }
  const guards = [];                                                            // the knife's guards
  for (let x = -w / 2; x < w / 2 - 0.01; x += 0.15) guards.push([x, 0, x + 0.075, 0.12, x + 0.15, 0]);
  hdrStroke(canvas, guards, P.edge);
  hdrRect(canvas, -w / 2, -0.04, w / 2, 0.02, P.steel);
  // The reel seen from above: its bats across, its arms along.
  const bats = hdrPaint('bat', P.lightRgb, 0.07);
  const reel = [], arms = [], n = Math.max(2, Math.round(w / 3));
  for (let y = 0.1; y > -1.0; y -= 0.22) reel.push([-w / 2 + 0.15, y, w / 2 - 0.15, y]);
  hdrStroke(canvas, reel, bats);
  for (let k = 0; k <= n; k++) { const x = -w / 2 + 0.15 + k * (w - 0.3) / n; arms.push([x, 0.15, x, -0.95]); }
  hdrStroke(canvas, arms, P.edge);
  canvas.restore();
  return { half: 0.05, ahead: -0.12 };
}
function maizeHeaderPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const w = Math.max(1.5, tl.totalWidth || 6), back = -1.5;
  const rows = Math.max(2, Math.round(w / 0.75)), s = w / rows, hw = Math.max(0.08, Math.min(0.3, s / 2 - 0.08));
  beginVehicleFrame(canvas, p);
  canvas.translate(0, Math.abs(veh.frontHitchLength) + tl.workingPointFromHitch);
  const P = headerFrameSk(canvas, tl, veh, w, back);
  hdrRect(canvas, -w / 2, back + 0.5, w / 2, 0.3, P.steel);                    // the row units under the snouts
  for (let i = 0; i < rows; i++) { const c = -w / 2 + (i + 0.5) * s; hdrRect(canvas, c - 0.05, back + 0.5, c + 0.05, 0.3, P.edge); }
  for (let i = 0; i <= rows; i++) {                                             // a snout between each two rows
    const x = -w / 2 + i * s;
    hdrPoly(canvas, [x - hw, back + 0.5, x - hw, 0.2, x, 1.3, x + hw, 0.2, x + hw, back + 0.5], P.frame, P.edge);
  }
  canvas.restore();
  return { half: 0.05, ahead: -0.1 };
}

// ---- Implements drawn from shapes (fork only) ----
// Drawn in metres like the headers, but with y BACKWARDS (x right): from the rear axle for what rides on the
// tractor (implTractorFrame), from the drawbar pin or the swivel for a trailing tool (implTrailFrame). Sizes
// come from the tool's own width and hitch lengths, so the picture fits the settings. The part that works (the
// bodies, the discs, the cutter bar, the beaters) is drawn on the line the map paints, whatever the settings say:
// with the working point set too near, the picture is too near as well, and shows it; frames, arms and wheels fit
// round it. Colours from a tester's own machines where he sent photos (25 Nov 2026), else generic; never a maker's
// name.
const IC = {
  red: 0xC8322B, redD: 0x7D1712, steel: 0xAEB4BA, steelD: 0x5D636A, dark: 0x3D4044, grey: 0x4A4D52,
  tyre: 0x1A1B1D, tread: 0x3A3C40, rim: 0x9AA0A6, white: 0xF4F6F7, edge: 0x1E1E1E, yellow: 0xD4A62A, yellowD: 0x8A6A14,
  green: 0x3B8A3A, greenD: 0x1D4D1C, soil: 0x6A4A2C, soilD: 0x3F2A16, disc: 0xC9CED3,
};
const implPaints = {};
// The paint of the pictures drawn from shapes, and its darker parts: what the implement's colour replaces.
// The rake's tines (0x2F5E2F), the finger wheels (0xD8C27A, 0xB59A45, 0x6E5B22) and the roller's tine bar (0x5B4A2A) too.
const IMPL_PAINT = new Set([IC.red, IC.green, IC.yellow, 0xC0392B, 0xD8C27A, 0xB59A45]),
  IMPL_PAINT_DARK = new Set([IC.redD, IC.greenD, IC.yellowD, 0x2F5E2F, 0x6E5B22, 0x5B4A2A]);
// A fill (no stroke width) or a stroke paint, made once per colour, alpha and width (all constants here).
function ip(rgb, alpha = 1, stroke = 0) {
  if (implRecolour) rgb = IMPL_PAINT.has(rgb) ? implRecolour.main : IMPL_PAINT_DARK.has(rgb) ? implRecolour.dark : rgb;
  const key = rgb + '|' + alpha + '|' + stroke;
  let p = implPaints[key];
  if (!p) {
    p = implPaints[key] = new CK.Paint();
    p.setAntiAlias(true);
    p.setStyle(stroke ? CK.PaintStyle.Stroke : CK.PaintStyle.Fill);
    if (stroke) { p.setStrokeWidth(stroke); p.setStrokeCap(CK.StrokeCap.Round); p.setStrokeJoin(CK.StrokeJoin.Round); }
    p.setColor(CK.Color((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255, alpha));
  }
  return p;
}
const iEdge = () => ip(IC.edge, 1, 0.025);
function iRect(c, l, t, r, b, fill, line = iEdge()) {
  const R = CK.LTRBRect(l, t, r, b);
  c.drawRect(R, fill);
  if (line) c.drawRect(R, line);
}
function iRRect(c, l, t, r, b, rad, fill, line = iEdge()) {
  const R = CK.RRectXY(CK.LTRBRect(l, t, r, b), rad, rad);
  c.drawRRect(R, fill);
  if (line) c.drawRRect(R, line);
}
// A tube from one point to another, w thick, with a dark rim.
function iBar(c, x1, y1, x2, y2, rgb, w, rim = true) {
  if (rim) hdrStroke(c, [[x1, y1, x2, y2]], ip(0x1D1D1D, 1, w + 0.035));
  hdrStroke(c, [[x1, y1, x2, y2]], ip(rgb, 1, w));
}
function iCircle(c, x, y, r, fill, line = iEdge()) {
  c.drawCircle(x, y, r, fill);
  if (line) c.drawCircle(x, y, r, line);
}
// A tyre seen from above: w across, d along, its tread across it.
function iTyre(c, x, y, w, d, rim) {
  iRRect(c, x - w / 2, y - d / 2, x + w / 2, y + d / 2, Math.min(w, d) * 0.22, ip(IC.tyre), ip(0x000000, 1, 0.015));
  const n = Math.max(4, Math.floor(d / 0.09)), segs = [];
  for (let k = 1; k < n; k++) { const yy = y - d / 2 + k * d / n; segs.push([x - w / 2 + w * 0.12, yy, x + w / 2 - w * 0.12, yy]); }
  hdrStroke(c, segs, ip(IC.tread, 1, 0.025));
  if (rim) iRRect(c, x - w * 0.18, y - d * 0.22, x + w * 0.18, y + d * 0.22, 0.02, ip(rim), ip(0x555555, 1, 0.01));
}
// A disc seen from above: a thin oval along the travel, turned deg from it (a gang's angle, its dish).
function iDisc(c, x, y, r, deg, fill = ip(IC.disc), line = ip(0x3C4146, 1, 0.015)) {
  c.save();
  c.translate(x, y);
  c.rotate(deg, 0, 0);
  const R = CK.LTRBRect(-r * 0.2, -r, r * 0.2, r);
  c.drawOval(R, fill);
  c.drawOval(R, line);
  c.restore();
}
// The tractor's lower links from under its axle housing to the implement's pins L behind the rear axle and pin
// either side of the middle, and the top link to topEnd. They take the place of the links in the tractor's picture
// (implOwnLinks), which end where its picture does, not at the pins: drawn under the tractor, they come out from
// under its housing as the picture's did.
function iLowerLinks(c, L, pin = 0.43, topEnd = L - 0.05) {
  for (const s of [-1, 1]) iBar(c, s * 0.25, 0.2, s * pin, L, IC.dark, 0.08);
  iBar(c, 0, 0.2, 0, topEnd, 0x55595E, 0.07);
  implOwnLinks = true;
}
// A 3-point headstock (an A-frame) from the lower-link pins at y = L back to the frame at L + depth.
function iHeadstock(c, L, depth, rgb, rgbD) {
  for (const s of [-1, 1]) {
    iBar(c, s * 0.45, L, s * 0.55, L + depth, rgb, 0.09);
    iCircle(c, s * 0.45, L, 0.05, ip(0xD0D4D8));
  }
  iBar(c, 0, L - 0.05, 0, L + depth, rgb, 0.09);
  iBar(c, -0.45, L + 0.02, 0.45, L + 0.02, rgbD, 0.05, false);
}
// The tractor's drawbar from under its rear axle to the pin (Vehicle > Drawbar pin), for a picture that hangs on that
// pin: without it the tongue ended in the air behind the tractor (a tester, 6 Dec 2026). An articulated tractor's
// pivot is its hinge, so its drawbar starts at the rear axle, half the wheelbase behind it.
function iTractorDrawbar(canvas, veh) {
  const p = renderPose();
  if (!p) return;
  const H = Math.abs(veh.hitchLength || 0), y0 = (veh.type | 0) === 2 ? Math.abs(veh.wheelbase || 3) / 2 : 0;
  if (H < y0 + 0.3) return;
  implTractorFrame(canvas, p);
  iBar(canvas, 0, y0 + 0.1, 0, H, IC.dark, 0.11);
  iRRect(canvas, -0.11, H - 0.12, 0.11, H + 0.12, 0.05, ip(IC.grey));                               // the jaw
  iCircle(canvas, 0, H, 0.05, ip(0xD0D4D8));                                                         // the pin
  canvas.restore();
}
// The tractor's frame, y backwards from the rear axle: for what rides on the tractor.
function implTractorFrame(canvas, p) {
  beginVehicleFrame(canvas, p);
  canvas.scale(1, -1);
}
// The tool's position, or null before there is one (a trailing picture asks first, so it draws neither half).
function implToolPose() {
  const t = renderToolShown();
  return t && (t.e || t.n) ? t : null;
}
// A trailing tool's frame at its pin (the drawbar pin, the swivel or the pivot), y backwards along the tool's
// heading: its wheels at y = Trailing hitch, its working line at Trailing hitch + Pivot distance. False
// without a tool position.
function implTrailFrame(canvas, tl) {
  const t = implToolPose();
  if (!t) return false;
  const back = tl.trailingHitchLength + tl.trailingToolToPivotLength; // the pin to the working line
  const pe = t.e + Math.sin(t.heading) * back, pn = t.n + Math.cos(t.heading) * back;
  canvas.save();
  canvas.concat(perspM);
  canvas.translate(pe - camE, pn - camN);
  canvas.rotate(-t.heading * 180 / Math.PI, 0, 0);
  canvas.scale(1, -1);
  return true;
}
// The middle of the sections across the tool (m, + right): where the tool offset puts the implement.
function implSectionsMiddle(tl) {
  const s = scene && scene.toolSections;
  return s && s.length ? (s[0].left + s[s.length - 1].right) / 2 : (tl.offset || 0);
}

// Which side of the tractor the ground still to work is on, for the implements that change side every pass
// (the reversible plough turns over, the centre-pivot mower swings across). Nothing to set: the pass label
// says which way the tractor drives on the line (↑ A to B, ↓ B to A) and, as the passes change, which way the
// work goes across the field (19R after 18R: to the right of A to B). Until the pass has changed on this track,
// the U-turn arrow's side (the next turn goes towards the ground still to work). During a U-turn the label
// names the pass it lands on, driven the other way, so the implement changes side as the turn starts. A pass
// counts once the tractor has gone 10 m on it without leaving its line (or a U-turn lands on it): crossing passes
// in a turn by hand does not, nor the way to a Tick on the line from one off it, nor a receiver's noise while the
// tractor stands (as the host, ImplementWorkSide). Followed on every Tick, a picture shown or not (implementPictureSk), so one chosen in the
// middle of a job knows the way the work goes; a page loaded then has the U-turn arrow until the pass changes.
// Started again on another track (another index or name) or another field.
const implSide = { tick: null, track: null, pass: null, cand: null, candM: 0, on: false, step: 0, same: true, e: 0, n: 0, f: null, t: 0 };
function implWorkLeft() {
  const k = tick;
  if (k && k !== implSide.tick) {
    implSide.tick = k;
    const act = ((scene && scene.trackList) || []).find(t => t.active);
    const track = ((scene && scene.fieldName) || '') + '\n' + (act ? act.index : '') + '\n' + (k.activeTrackName || '');
    if (track !== implSide.track) { implSide.track = track; implSide.pass = implSide.cand = null; implSide.candM = 0; implSide.step = 0; implSide.on = false; }
    const m = /^([↑↓])?(\d+)([RL])/.exec(k.lineLabel || '');
    const moved = Math.min(5, Math.hypot(k.pose.e - implSide.e, k.pose.n - implSide.n));
    implSide.e = k.pose.e; implSide.n = k.pose.n;
    if (m && k.guidanceActive) {
      implSide.same = m[1] !== '↓';
      const pass = m[3] === 'R' ? +m[2] - 1 : -m[2];
      const near = Math.max(0.5, ((config && config.tool && config.tool.totalWidth) || 2) / 4);
      const onLine = Math.abs(k.crossTrackError || 0) <= near, moving = Math.abs((k.pose && k.pose.speed) || 0) > 0.1;
      if (pass !== implSide.cand || !onLine) { implSide.cand = pass; implSide.candM = 0; }
      else if (implSide.on && moving) implSide.candM += moved;  // from a Tick on this line too
      implSide.on = onLine && moving;
      if ((k.op.executing || implSide.candM >= 10) && pass !== implSide.pass) {
        if (implSide.pass !== null) implSide.step = Math.sign(pass - implSide.pass);
        implSide.pass = pass;
      }
    } else implSide.on = false;
  }
  const same = implSide.same;
  // positive: the work goes towards the passes right of A to B. Before a pass change, from the U-turn arrow
  // (its side is that, seen from the tractor: turnLeft = positive XOR same).
  const positive = implSide.step ? implSide.step > 0 : (!!(k && k.op.turnLeft)) !== same;
  return positive !== same;
}
// How far a plough's or a mower conditioner's work lies from where the tool settings put it, towards the ground still
// to work (m), as the host moves their sections (ImplementWorkSide.Shift), so the picture and the painted strip agree. A
// plough's front body behind the rear tyre in the open furrow (iPloughBodyPlaces): its middle half its width less that
// from the tractor's. The mower swung 25° on its drawbar, as far as its strip still covers its pass line by 30 cm: the
// U-turns and the worked-pass checks read a pass as worked from the coverage on its line (fork only).
const MOWER_SWING = 25 * Math.PI / 180, MOWER_STRIP_OVER_LINE = 0.3;
function implMowerReach(tl) {
  return Math.min(Math.tan(MOWER_SWING) * Math.abs(tl.trailingHitchLength || 0),
    Math.max(0, (tl.totalWidth || 0) / 2 - MOWER_STRIP_OVER_LINE));
}
function implWorkTowards(tl, veh) {
  switch (tl.picture | 0) {
    case 9: case 14: case 15: return (tl.totalWidth || 0) / 2 - ((veh.trackWidth || 1.8) / 2 - 0.3);
    case 6: return implMowerReach(tl);
    default: return 0;
  }
}
// The side the host put the sections on, when it moved them: the picture goes there, so a page opened in the middle of
// a job agrees with the painted strip at once. null when the host did not move them (as followed here, then). The host
// takes the tool offset out of such an implement's sections (it works on its own side, the other one every pass), so
// their middle is the side's own distance from the tractor's middle.
function implHostWorkLeft() {
  const tl = config && config.tool, veh = config && config.vehicle;
  if (!tl || !veh) return null;
  const towards = implWorkTowards(tl, veh), ws = implSectionsMiddle(tl);
  if (Math.abs(towards) < 0.01 || Math.abs(ws) < 0.005) return null;
  return (ws < 0) === (towards > 0);
}
// The side drawn, -1 (right) to +1 (left), moving towards the side of the ground still to work at `rate`
// a second: the plough turns over, the mower swings across. 0 is half way (the plough on edge).
function implSideNow(rate) {
  const host = implHostWorkLeft(), left = host === null ? implWorkLeft() : host;
  const target = left ? 1 : -1, now = performance.now();
  const dt = (now - implSide.t) / 1000;
  implSide.t = now;
  if (implSide.f === null || dt > 2) implSide.f = target; // the first picture, or after a long gap: no swing
  else {
    const d = target - implSide.f, s = rate * dt;
    implSide.f = Math.abs(d) <= s ? target : implSide.f + Math.sign(d) * s;
  }
  return implSide.f;
}

// A one-axle manure spreader on the drawbar pin: an A-frame drawbar, the body with its load, two vertical
// beaters at the back on the working line (Trailing hitch + Pivot distance behind the pin), and the spread
// as wide as the tool, faint, behind them.
function manureSpreaderPictureSk(canvas, tl, veh) {
  if (!implToolPose()) return null;
  iTractorDrawbar(canvas, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const ax = tl.trailingHitchLength, beat = ax + tl.trailingToolToPivotLength;
  const back = beat + 0.2, front = Math.min(Math.max(0.9, ax - 2.85), back - 1), half = 1.0, W = Math.max(2, tl.totalWidth || 10);
  hdrPoly(canvas, [-0.9, back, -W / 2, back + 2.6, 0, back + 3.4, W / 2, back + 2.6, 0.9, back], ip(0x7A5532, 0.16), null);
  for (const s of [-1, 1]) iBar(canvas, 0, 0, s * 0.55, front + 0.05, IC.red, 0.12);
  iRRect(canvas, -0.08, -0.12, 0.08, 0.12, 0.03, ip(0x2A2C2F));
  for (const s of [-1, 1]) iTyre(canvas, s * 1.17, ax, 0.42, 1.15, IC.rim);
  iRRect(canvas, -half, front, half, back, 0.06, ip(IC.red), ip(IC.redD, 1, 0.03));
  iRRect(canvas, -half + 0.1, front + 0.1, half - 0.1, back - 0.35, 0.03, ip(IC.soil), ip(IC.soilD, 1, 0.015));
  const bars = [];
  for (let k = -3; k <= 3; k++) bars.push([k * 0.26, front + 0.12, k * 0.26, back - 0.4]);
  hdrStroke(canvas, bars, ip(0x4A3320, 1, 0.025));
  const lumps = [];
  for (let y = front + 0.35; y < back - 0.5; y += 0.45) lumps.push([-0.7, y, -0.35, y - 0.1, 0, y, 0.35, y + 0.1, 0.7, y]);
  hdrStroke(canvas, lumps, ip(0x83623F, 1, 0.05));
  iRRect(canvas, -half - 0.06, beat - 0.25, half + 0.06, beat + 0.25, 0.05, ip(IC.steel));
  for (const s of [-1, 1]) {
    iCircle(canvas, s * 0.5, beat, 0.36, ip(0x5F6469));
    hdrStroke(canvas, [[s * 0.5, beat - 0.3, s * 0.5 + 0.21, beat - 0.21, s * 0.5 + 0.3, beat, s * 0.5 + 0.16, beat + 0.16, s * 0.5, beat + 0.2, s * 0.5 - 0.12, beat + 0.08, s * 0.5 - 0.12, beat]], ip(0xE8EAEC, 1, 0.05));
  }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A centre-pivot mower conditioner: on the tractor the bar from the lower links to the swivel (Vehicle hitch);
// from the swivel the tongue to the machine, swung 25° to the side still standing (implWorkLeft), the other side
// every pass, across as the U-turn starts. Its wheels Trailing hitch behind the swivel, the cutter bar Pivot
// distance from the wheels (ahead: negative), on the line the map paints, swung as far across as the host moves its
// sections (implMowerReach), so it is drawn over the strip it paints.
function mowerConditionerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  const L = Math.abs(veh.threePointHitchLength), H = Math.max(L, Math.abs(veh.hitchLength));
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iRect(canvas, -0.5, L - 0.08, 0.5, L + 0.08, ip(IC.redD));
  iBar(canvas, 0, L, 0, H, IC.red, 0.14);
  iCircle(canvas, 0, H, 0.1, ip(0xE0E3E6));
  canvas.restore();
  if (!implTrailFrame(canvas, tl)) return null;
  const side = implSideNow(0.6);           // +1: the grass standing on the left
  const a = -side * Math.atan2(implMowerReach(tl), Math.max(0.1, Math.abs(tl.trailingHitchLength || 0)));
  const W = Math.max(1.5, tl.totalWidth || 3.2), half = W / 2;
  const wy = tl.trailingHitchLength, wx = Math.tan(a) * wy, cut = wy + tl.trailingToolToPivotLength;
  iRect(canvas, wx - half - 0.15, cut - 0.35, wx + half + 0.15, cut + 0.3, ip(IC.dark));            // the cutter bar
  for (let x = wx - half + 0.2; x < wx + half - 0.05; x += 0.4) iCircle(canvas, x, cut - 0.1, 0.17, ip(IC.disc), ip(0x333333, 1, 0.015));
  iRect(canvas, wx - half - 0.1, cut - 0.5, wx + half + 0.1, cut - 0.3, ip(IC.white), ip(IC.red, 1, 0.04)); // the front cover
  iRRect(canvas, wx - half, cut + 0.25, wx + half, cut + 1.4, 0.12, ip(IC.red), ip(IC.redD, 1, 0.03)); // the conditioner's hood
  for (const s of [-1, 1]) iRect(canvas, wx + s * half - 0.35, cut + 0.2, wx + s * half + 0.05 * s, cut + 1.45, ip(IC.grey));
  const ribs = [];
  for (let k = 0; k < 6; k++) ribs.push([wx - half + 0.4, cut + 0.42 + k * 0.17, wx + half - 0.4, cut + 0.42 + k * 0.17]);
  hdrStroke(canvas, ribs, ip(IC.redD, 1, 0.025));
  iRect(canvas, wx - half + 0.1, cut + 1.4, wx + half - 0.1, cut + 1.65, ip(IC.grey));              // the swath boards
  iBar(canvas, wx - half + 0.1, wy, wx + half - 0.1, wy, IC.dark, 0.1);
  for (const s of [-1, 1]) iTyre(canvas, wx + s * (half + 0.02), wy, 0.32, 0.72, IC.rim);
  const px = wx, py = cut + 0.55;                                                                    // the centre pivot
  iBar(canvas, 0.1, 0.3, px * 0.95 + 0.1, py - 0.3, 0x2B2D30, 0.06);                                 // the drive shaft
  iBar(canvas, 0, 0, px, py, IC.red, 0.16);                                                          // the tongue
  iCircle(canvas, px, py, 0.13, ip(IC.redD));
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A quick disc harrow on the rear 3-point hitch: two rows of notched discs either side of the working point,
// a row of spring tines and a packer roller behind them, as wide as the tool.
function quickDiscHarrowPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1, tl.totalWidth || 2.7);
  const wc = L + (tl.workingPointFromHitch || 0), f1 = wc - 0.275, f2 = wc + 0.275, ry = wc + 1.1;
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, Math.max(0.1, wc - 0.6 - L), IC.red, IC.redD);
  const fr = ip(IC.red), frD = ip(IC.redD, 1, 0.025);
  iRect(canvas, -W / 2 - 0.1, wc - 0.62, W / 2 + 0.1, wc - 0.45, fr, frD);                       // main beam
  for (const s of [-1, 1]) iRect(canvas, s * (W / 2 + 0.02) - 0.05 + 0.05 * s, wc - 0.62, s * (W / 2 + 0.02) + 0.05 + 0.05 * s, ry + 0.2, fr, frD);
  const n = Math.max(3, Math.round(W / 0.25)), legs = [];
  for (let k = 0; k < n; k++) {
    const x = -W / 2 + (k + 0.5) * W / n;
    legs.push([x, wc - 0.45, x - 0.05, f1]);
    iDisc(canvas, x - 0.06, f1, 0.25, x < 0 ? -18 : 18);
    const x2 = x + W / n / 2;
    if (Math.abs(x2) < W / 2) { legs.push([x2, wc - 0.45, x2 + 0.05, f2]); iDisc(canvas, x2 + 0.06, f2, 0.25, x2 < 0 ? 18 : -18); }
  }
  hdrStroke(canvas, legs, ip(0x5D636A, 1, 0.035));
  iRect(canvas, -W / 2 - 0.1, wc + 0.45, W / 2 + 0.1, wc + 0.58, fr, frD);                        // the tines' beam
  const tines = [];
  for (let x = -W / 2 + 0.1; x < W / 2; x += 0.2) tines.push([x, wc + 0.5, x + 0.03, wc + 0.72, x - 0.02, wc + 0.8]);
  hdrStroke(canvas, tines, ip(IC.redD, 1, 0.03));
  iRRect(canvas, -W / 2, ry - 0.28, W / 2, ry + 0.28, 0.1, ip(0x6D747B));                       // the cage roller
  const bars = [];
  for (let y = ry - 0.2; y < ry + 0.25; y += 0.13) bars.push([-W / 2 + 0.05, y, W / 2 - 0.05, y]);
  hdrStroke(canvas, bars, ip(0xC7CCD1, 1, 0.04));
  for (const s of [-1, 1]) iRect(canvas, s * W / 2 - 0.04, ry - 0.3, s * W / 2 + 0.04, ry + 0.3, fr, frD);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A semi-mounted roller: on the tractor a bar on the lower links to its pivot (Vehicle hitch); from the pivot
// an A-frame to a row of spring tines and the roller on the working line, as wide as the tool.
function rollerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  const L = Math.abs(veh.threePointHitchLength), H = Math.max(L, Math.abs(veh.hitchLength));
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iRect(canvas, -0.55, L - 0.07, 0.55, L + 0.07, ip(IC.dark));
  iBar(canvas, 0, L, 0, H, IC.dark, 0.12);
  canvas.restore();
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(1, tl.totalWidth || 3.2), ry = tl.trailingHitchLength + tl.trailingToolToPivotLength;
  const fr = ip(IC.yellow), frD = ip(IC.yellowD, 1, 0.025), tb = ry - 0.75;
  for (const s of [-1, 1]) iBar(canvas, 0, 0, s * (W / 2 - 0.05), ry - 0.35, IC.yellow, 0.12);  // the A-frame
  iBar(canvas, -W / 4, ry / 2, W / 4, ry / 2, IC.yellow, 0.1);
  iRect(canvas, -W / 2 - 0.05, tb - 0.07, W / 2 + 0.05, tb + 0.07, ip(0x5B4A2A), frD);          // the tines' bar
  const tines = [];
  for (let x = -W / 2 + 0.15; x < W / 2 - 0.05; x += 0.3) { iCircle(canvas, x, tb, 0.06, ip(0x2B2D30), null); tines.push([x, tb, x + 0.02, tb + 0.3]); }
  hdrStroke(canvas, tines, ip(0x2B2D30, 1, 0.025));
  for (const s of [-1, 1]) iRect(canvas, s * (W / 2 + 0.06) - 0.07, ry - 0.45, s * (W / 2 + 0.06) + 0.07, ry + 0.35, fr, frD);
  iRRect(canvas, -W / 2, ry - 0.28, W / 2, ry + 0.28, 0.12, ip(0x8B9198));                      // the roller's rings
  const rings = [], spikes = [];
  for (let k = 1, n = Math.round(W / 0.13); k < n; k++) {
    const x = -W / 2 + k * W / n;
    rings.push([x, ry - 0.27, x, ry + 0.27]);
    spikes.push([x - 0.05, ry - 0.2 + (k % 2) * 0.2, x + 0.05, ry - 0.1 + (k % 2) * 0.2]);
  }
  hdrStroke(canvas, rings, ip(0x5A6067, 1, 0.04));
  hdrStroke(canvas, spikes, ip(0xD3D7DB, 1, 0.03));
  iCircle(canvas, 0, 0, 0.1, ip(0xE0E3E6));
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// Where the bodies of a reversible plough go across (m, + right of the tractor's middle): the front body behind
// the rear tyre in the open furrow, its land side at that tyre's inner edge, the others stepping back towards
// the ground still to plough, w apart. th: the side the soil is thrown to (the land ploughed before, where that
// tyre is). Each body's y along the beam, the bodies' middle at yc, sp apart.
function iPloughBodyPlaces(veh, n, w, th, yc, sp) {
  const edge = (veh.trackWidth || 1.8) / 2 - 0.3, y0 = yc - (n - 1) * sp / 2, xs = [];
  for (let b = 0; b < n; b++) xs.push([th * (edge - w * (b + 0.5)), y0 + b * sp]);
  return xs;
}
// A reversible plough's bodies at xs: each one at work (white, throwing to th) and the one above it, up (grey);
// k their size (1 for 40 cm), X the squeeze across as the plough turns over.
function iPloughBodies(canvas, xs, th, k, X) {
  const body = (x, y, t) => [X(x - t * 0.06 * k), y - 0.5 * k, X(x + t * 0.4 * k), y - 0.08 * k, X(x + t * 0.6 * k), y + 0.4 * k,
    X(x + t * 0.3 * k), y + 0.34 * k, X(x - t * 0.03 * k), y + 0.22 * k];
  for (const [x, y] of xs) {
    hdrPoly(canvas, body(x, y, -th), ip(0xCFD4D8, 0.9), ip(0x6B7177, 1, 0.015));                 // the body up, not working
    hdrPoly(canvas, body(x, y, th), ip(IC.white), ip(0x24282C, 1, 0.025));                        // the body at work
    hdrStroke(canvas, [[X(x + th * 0.02 * k), y - 0.4 * k, X(x + th * 0.3 * k), y - 0.05 * k, X(x + th * 0.52 * k), y + 0.36 * k]], ip(0x9AA1A7, 1, 0.035));
    iRect(canvas, X(x) - 0.07, y - 0.62 * k, X(x) + 0.07, y - 0.28 * k, ip(IC.red), ip(IC.redD, 1, 0.015)); // its leg
    hdrPoly(canvas, [X(x + th * 0.02), y - 0.98 * k, X(x + th * 0.26), y - 0.84 * k, X(x + th * 0.05), y - 0.74 * k], ip(0xF1F3F4), iEdge()); // the skimmer
  }
}
// A reversible plough on the rear 3-point hitch. The bodies at work throw the soil away from the ground still
// to plough, towards the land ploughed before: the front body runs behind the rear tyre that is in the open
// furrow, the others step back towards the ground still to plough. It turns over as each U-turn starts (drawn
// on edge half way: x squeezed by |f|). 2 to 7 bodies (mounted ploughs are made so), about 40 cm each, as many as
// the tool's width takes; the bodies' middle at the working point. On a tractor or an articulated one.
function reversiblePloughPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(0.6, tl.totalWidth || 1.6);
  const n = Math.max(2, Math.min(7, Math.round(W / 0.4))), w = W / n, k = w / 0.4, sp = 0.95 * k;
  const f = implSideNow(0.6), th = f >= 0 ? 1 : -1, sq = Math.max(0.04, Math.abs(f));
  const X = (x) => x * sq;
  const xs = iPloughBodyPlaces(veh, n, w, th, L + (tl.workingPointFromHitch || 0), sp);
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iRRect(canvas, -0.5, L - 0.08, 0.5, L + 0.12, 0.04, ip(IC.redD));                              // the headstock
  iCircle(canvas, 0, L + 0.38, 0.2, ip(IC.grey));                                                  // the turnover head
  iBar(canvas, 0, L + 0.1, 0, L + 0.55, IC.redD, 0.12);
  const fx = xs[0][0] + th * 0.1, fy = Math.max(L + 0.7, xs[0][1] - 0.8), rx = xs[n - 1][0] - th * 0.1, ry = xs[n - 1][1] + 0.25;
  iBar(canvas, 0, L + 0.55, X(fx), fy, IC.red, 0.18);                                              // the arm and the beam
  iBar(canvas, X(fx), fy, X(rx), ry, IC.red, 0.22);
  iCircle(canvas, X(fx), fy, 0.08, ip(IC.redD));
  iPloughBodies(canvas, xs, th, k, X);
  const [lx, ly] = xs[n - 1];
  iBar(canvas, X(rx), ry - 0.05, X(lx - th * 0.55), ly + 0.15, IC.red, 0.07);
  iTyre(canvas, X(lx - th * 0.55), ly + 0.15, 0.28, 0.62, IC.rim);                                 // the depth wheel
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A semi-mounted reversible plough: a headstock on the lower links with the plough's swivel behind it (Vehicle
// hitch), the turnover head and a long beam to 5 to 12 bodies (about 40 cm each, as many as the tool's width
// takes) turning about that swivel, the bodies' middle on the working line (Trailing hitch plus Pivot distance),
// the combined depth and transport wheel behind the last body (or at Trailing hitch, if further back). It turns
// over as each U-turn starts, as the mounted one. On a tractor or an articulated one.
function semiMountedPloughPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  const L = Math.abs(veh.threePointHitchLength), H = Math.max(L + 0.25, Math.abs(veh.hitchLength));
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, H - L, IC.red, IC.redD);
  iCircle(canvas, 0, H, 0.12, ip(0xE0E3E6));                                                       // the swivel
  canvas.restore();
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(2, tl.totalWidth || 4);
  const n = Math.max(5, Math.min(12, Math.round(W / 0.4))), w = W / n, k = w / 0.4, sp = 0.95 * k;
  const f = implSideNow(0.6), th = f >= 0 ? 1 : -1, sq = Math.max(0.04, Math.abs(f));
  const X = (x) => x * sq;
  const xs = iPloughBodyPlaces(veh, n, w, th, tl.trailingHitchLength + tl.trailingToolToPivotLength, sp);
  iBar(canvas, 0, 0, 0, 0.6, IC.redD, 0.16);                                                       // the frame from the swivel
  iCircle(canvas, 0, 0.55, 0.22, ip(IC.grey));                                                     // the turnover head
  const fx = xs[0][0] + th * 0.1, fy = Math.max(1.0, xs[0][1] - 0.8);
  const [lx, ly] = xs[n - 1], wy = Math.max(ly + 0.55, tl.trailingHitchLength), wx = lx - th * 0.7;
  iBar(canvas, 0, 0.6, X(fx), fy, IC.red, 0.22);                                                   // the beam
  iBar(canvas, X(fx), fy, X(lx - th * 0.1), ly + 0.25, IC.red, 0.26);
  iBar(canvas, X(lx - th * 0.1), ly + 0.25, X(wx), wy, IC.red, 0.14);
  iCircle(canvas, X(fx), fy, 0.09, ip(IC.redD));
  hdrStroke(canvas, [[0.12 * th, 0.75, X(fx * 0.6), fy * 0.6 + 0.3]], ip(0x2B2D30, 1, 0.06));          // the turnover ram
  iPloughBodies(canvas, xs, th, k, X);
  iTyre(canvas, X(wx), wy, 0.42, 1.0, IC.rim);                                                     // the depth and transport wheel
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A disc seen from above, its plane along (ux, uy): an oval r long and r·m across, with its hub.
function iDiscAlong(c, x, y, ux, uy, r, m, fill = ip(IC.disc), line = ip(0x3C4146, 1, 0.015)) {
  const pts = [];
  for (let a = 0; a < 24; a++) {
    const t = a * Math.PI / 12, cs = Math.cos(t) * r, sn = Math.sin(t) * r * m;
    pts.push(x + ux * cs - uy * sn, y + uy * cs + ux * sn);
  }
  hdrPoly(c, pts, fill, line);
  iCircle(c, x, y, r * 0.16, ip(0x5D636A), null);
}
// A reversible disc plough on the rear 3-point hitch: a headstock with the turntable that swings the beam across,
// the beam back towards the ground still to plough, 2 to 6 discs of 70 cm (one for every 30 cm or so of the
// tool's width) on their standards, each at 45° to the travel and throwing the soil towards the land ploughed
// before, the discs' middle at the working point, and the furrow wheel behind the last one. It swings across as
// each U-turn starts (x squeezed by |f|). On a tractor or an articulated one.
function discPloughPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(0.5, tl.totalWidth || 1.2);
  const n = Math.max(2, Math.min(6, Math.round(W / 0.3))), w = W / n, sp = 0.8, r = 0.35;
  const f = implSideNow(0.6), th = f >= 0 ? 1 : -1, sq = Math.max(0.04, Math.abs(f));
  const X = (x) => x * sq;
  const xs = iPloughBodyPlaces(veh, n, w, th, L + (tl.workingPointFromHitch || 0), sp);
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, 0.35, IC.red, IC.redD);
  iCircle(canvas, 0, L + 0.45, 0.2, ip(IC.grey));                                                  // the turntable
  const bx = -th * 0.3, [lx, ly] = xs[n - 1];                                                     // the beam beside the discs, over the land side
  const fx = xs[0][0] + bx, fy = Math.max(L + 0.6, xs[0][1] - 0.45);
  const u = 1 / Math.SQRT2, ux = th * u * sq, uy = u, m = Math.hypot(ux, uy) || 1;
  for (const [x, y] of xs) iDiscAlong(canvas, X(x), y, ux / m, uy / m, r, 0.32);                   // the discs at work
  const wx = lx - th * 0.2, wy = ly + 0.75;                                                        // in the last furrow, against its wall
  iDiscAlong(canvas, X(wx), wy, th * 0.26 * sq, 0.97, 0.3, 0.55, ip(IC.tyre), ip(0x000000, 1, 0.015)); // the furrow wheel
  iBar(canvas, 0, L + 0.45, X(fx), fy, IC.red, 0.2);                                               // the beam, over them
  iBar(canvas, X(fx), fy, X(lx + bx), ly + 0.1, IC.red, 0.22);
  for (const [x, y] of xs) iBar(canvas, X(x + bx), y - 0.25, X(x), y - 0.02, IC.redD, 0.1);       // each disc's standard
  iBar(canvas, X(lx + bx), ly + 0.1, X(wx), wy - 0.2, IC.red, 0.1);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// Four gangs of discs in an X about the working line y = yc (the front gangs' inner ends further back, the rear
// gangs' further on, 16° from square), their outer ends g either side of it, under a frame d either side of it, W
// across: a tandem disc harrow seen from above. Each disc square to its gang's axle.
function iDiscGangsX(c, W, yc, d, g = d * 0.62) {
  const fr = ip(IC.red), frD = ip(IC.redD, 1, 0.025), dark = ip(0x8A9096), rim = ip(0x2B2D30, 1, 0.02);
  iRect(c, -W / 2 - 0.1, yc - d, W / 2 + 0.1, yc - d + 0.14, fr, frD);                              // front and rear beams
  iRect(c, -W / 2 - 0.1, yc + d - 0.12, W / 2 + 0.1, yc + d, fr, frD);
  for (const s of [-1, 1]) iRect(c, s * (W / 2 + 0.05) - 0.06, yc - d, s * (W / 2 + 0.05) + 0.06, yc + d, fr, frD);
  const gang = (x0, x1, y, ang) => {
    const tn = Math.tan(ang * Math.PI / 180), m = Math.max(1, Math.floor(Math.abs(x1 - x0) / 0.23));
    hdrStroke(c, [[x0, y, x1, y + (x1 - x0) * tn]], ip(0x202225, 1, 0.07));
    for (let j = 0; j <= m; j++) { const x = x0 + (x1 - x0) * j / m; iDisc(c, x, y + (x - x0) * tn, 0.28, ang, dark, rim); }
  };
  gang(-W / 2 + 0.1, -0.05, yc - g, 16); gang(W / 2 - 0.1, 0.05, yc - g, -16);
  gang(-W / 2 + 0.25, 0.1, yc + g, -16); gang(W / 2 - 0.25, -0.1, yc + g, 16);
  for (const s of [-1, 1]) iRect(c, s * W / 4 - 0.06, yc - d, s * W / 4 + 0.06, yc + d, fr, frD);  // the beams the gangs hang from
}
// A trailed disc harrow on the drawbar pin: an A-frame tongue to a frame over four gangs in an X, its wheels in
// pairs in the gap between the front and the rear gangs (Trailing hitch behind the pin, kept in the gap), the gangs
// about the working line, as wide as the tool; a pair of wheels more every 4 m past 5 m. The gangs' inner ends keep
// clear of the wheels, so the frame is longer the wider the harrow (3.7 m for 4 m).
function discHarrowTrailedPictureSk(canvas, tl, veh) {
  if (!implToolPose()) return null;
  iTractorDrawbar(canvas, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(2, tl.totalWidth || 4), slant = (W / 2 - 0.15) * Math.tan(16 * Math.PI / 180);
  const clear = 0.28 + 0.36 + 0.2, g = slant + clear, d = g + 0.45;  // a disc's radius, a wheel's, room between
  const yc = tl.trailingHitchLength + tl.trailingToolToPivotLength, room = clear - 0.28 - 0.36;
  const wy = Math.max(yc - room, Math.min(yc + room, tl.trailingHitchLength));
  for (const s of [-1, 1]) iBar(canvas, 0.05 * s, 0.35, s * W / 4, yc - d + 0.07, IC.red, 0.13);  // the A-frame tongue
  iBar(canvas, 0, 0, 0, 0.6, IC.red, 0.15);
  iBar(canvas, -W / 8, (yc - d) * 0.7, W / 8, (yc - d) * 0.7, IC.red, 0.08);
  iRRect(canvas, -0.08, -0.12, 0.08, 0.12, 0.03, ip(0x2A2C2F));                                     // the hitch eye
  iDiscGangsX(canvas, W, yc, d, g);
  const pairs = [0.55];
  for (let x = 2.0; x < W / 2 - 0.4; x += 2.0) pairs.push(x);
  iBar(canvas, -pairs[pairs.length - 1] - 0.2, wy, pairs[pairs.length - 1] + 0.2, wy, IC.dark, 0.08);
  for (const x of pairs) for (const s of [-1, 1]) { iTyre(canvas, s * (x - 0.2), wy, 0.26, 0.72, IC.rim); iTyre(canvas, s * (x + 0.2), wy, 0.26, 0.72, IC.rim); }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A disc harrow on the rear 3-point hitch: a headstock tower braced to the frame over four gangs in an X about the
// working point, as wide as the tool, no wheels.
function discHarrowMountedPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1, tl.totalWidth || 2.4), d = 0.9;
  const yc = L + (tl.workingPointFromHitch || 0);
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, Math.max(0.1, yc - d - L), IC.red, IC.redD);
  for (const s of [-1, 1]) iBar(canvas, 0, L + 0.05, s * W / 4, yc + d - 0.06, IC.red, 0.08);    // the braces
  iDiscGangsX(canvas, W, yc, d);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A twin-disc fertiliser spreader on the rear 3-point hitch: the hopper (red, its grey extension and the dark
// cover seen from above) just behind the lower links, its two discs behind it and the spread, faint, as wide as the
// tool. It rides on the tractor wherever the working point (where the product lands) is set; the spread lands there
// when that is behind the discs.
function fertiliserSpreaderPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(3, tl.totalWidth || 18), hw = 1.2;
  const y0 = L + 0.1, y1 = L + 1.4, dy = y1 + 0.08, land = L + (tl.workingPointFromHitch || 0);
  const r = land > dy + 1 ? land - dy : W * 0.2, b = W * 0.12;                                     // to where it lands
  implTractorFrame(canvas, p);
  hdrPoly(canvas, [-0.7, dy, -W / 2, dy + r, -W / 4, dy + r + b * 0.8, 0, dy + r + b, W / 4, dy + r + b * 0.8, W / 2, dy + r, 0.7, dy],
    ip(0xD9D2C3, 0.12), null);                                                                      // the spread
  iLowerLinks(canvas, L);
  iRect(canvas, -0.55, L - 0.06, 0.55, L + 0.2, ip(0x2B2D30));                                     // its frame
  for (const s of [-1, 1]) {                                                                        // the two discs and their vanes
    const x = s * 0.42;
    iCircle(canvas, x, dy, 0.32, ip(0x8A9096), ip(0x2B2D30, 1, 0.02));
    hdrStroke(canvas, [[x - 0.28, dy, x + 0.28, dy], [x, dy - 0.28, x, dy + 0.28]], ip(0x3A3D41, 1, 0.035));
  }
  iRRect(canvas, -hw, y0, hw, y1, 0.08, ip(IC.red), ip(IC.redD, 1, 0.025));                        // the hopper
  iRRect(canvas, -hw + 0.05, y0 + 0.05, hw - 0.05, y1 - 0.05, 0.06, ip(0xB9BEC3), null);          // its extension
  iRRect(canvas, -hw + 0.14, y0 + 0.13, hw - 0.14, y1 - 0.13, 0.05, ip(0x3A3D41), null);          // the cover
  hdrStroke(canvas, [[-hw + 0.2, (y0 + y1) / 2, hw - 0.2, (y0 + y1) / 2]], ip(0x5D636A, 1, 0.03));
  iBar(canvas, -0.95, dy + 0.42, 0.95, dy + 0.42, 0x2B2D30, 0.05);                                 // the guard behind the discs
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A disc mower on the rear 3-point hitch, working beside the tractor: its cutter bar where the tool offset puts
// it (the sections' middle), at the working point, as wide as the tool; an arm with its breakaway spring from the
// headstock to the bar's inner end. With no offset it is drawn behind the tractor, where AgOpenWeb paints.
function rearSideMowerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1, tl.totalWidth || 2.4);
  const cx = implSectionsMiddle(tl), wc = L + (tl.workingPointFromHitch || 0);
  const s = cx >= 0 ? 1 : -1, inner = Math.abs(cx) > 0.5 ? cx - s * W / 2 : 0;
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, 0.35, IC.red, IC.redD);
  const ay = Math.max(L + 0.4, wc - 0.1), sy = Math.max(L + 0.2, wc - 0.35);
  iBar(canvas, s * 0.3, L + 0.35, inner, ay, IC.red, 0.16);                                         // the arm
  iBar(canvas, s * 0.1, L + 0.1, inner * 0.7, sy, 0xC0392B, 0.08);                                 // its spring
  hdrStroke(canvas, [[s * 0.1, L + 0.1, inner * 0.7, sy]], ip(0x7D1712, 1, 0.03));
  iRect(canvas, cx - W / 2 - 0.05, wc - 0.25, cx + W / 2 + 0.05, wc + 0.8, ip(IC.green), ip(IC.greenD, 1, 0.03)); // the cover
  iRect(canvas, cx - W / 2 + 0.1, wc + 0.08, cx + W / 2 - 0.1, wc + 0.38, ip(IC.red), ip(IC.redD, 1, 0.02));     // its top
  const folds = [];
  for (let k = 1; k < 4; k++) folds.push([cx - W / 2 + 0.05, wc - 0.25 + k * 0.26, cx + W / 2 - 0.05, wc - 0.25 + k * 0.26]);
  hdrStroke(canvas, folds, ip(IC.greenD, 0.5, 0.02));
  iRRect(canvas, inner - 0.22, wc - 0.3, inner + 0.22, wc + 0.3, 0.05, ip(IC.red));                // the drive
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A rotary rake's rotor from above at (x, y), r to the tips of its tines: four small carrier wheels under the
// gearbox, a tine arm every 30° or so with its four tines at the end, bent back against the turn (spin +1:
// clockwise from above, the swath to the left; -1 the other way), and the gearbox.
function iRakeRotor(c, x, y, r, spin) {
  const n = Math.max(8, Math.min(16, Math.round(r * 4.5))), arms = [], tines = [];
  for (const sx of [-1, 1]) for (const sy of [-1, 1]) iTyre(c, x + sx * 0.3, y + sy * 0.3, 0.12, 0.3, null);
  for (let k = 0; k < n; k++) {
    const a = (k + 0.5) * 2 * Math.PI / n, ca = Math.cos(a), sa = Math.sin(a), e = Math.max(0.5, r - 0.38);
    const ex = x + ca * e, ey = y + sa * e, tx = -sa * spin, ty = ca * spin;    // the arm's end, the way it turns
    arms.push([x + ca * 0.25, y + sa * 0.25, ex, ey]);
    for (let j = 0; j < 4; j++) {
      const bx = ex - tx * j * 0.09, by = ey - ty * j * 0.09;
      tines.push([bx, by, bx + ca * 0.36 - tx * 0.06, by + sa * 0.36 - ty * 0.06]);
    }
  }
  hdrStroke(c, arms, ip(IC.dark, 1, 0.05));
  hdrStroke(c, tines, ip(0x2F5E2F, 1, 0.025));
  iCircle(c, x, y, 0.3, ip(IC.red));
  iCircle(c, x, y, 0.12, ip(IC.grey), null);
}
// A guard of tube round a rotor, r + 0.15 out, from angle a0 to a1 (radians from the right, + towards the back).
function iRakeGuard(c, x, y, r, a0, a1) {
  const segs = [], n = 12, R = r + 0.15;
  for (let k = 0; k < n; k++) {
    const t0 = a0 + (a1 - a0) * k / n, t1 = a0 + (a1 - a0) * (k + 1) / n;
    segs.push([x + Math.cos(t0) * R, y + Math.sin(t0) * R, x + Math.cos(t1) * R, y + Math.sin(t1) * R]);
  }
  hdrStroke(c, segs, ip(0x1D1D1D, 1, 0.09));
  hdrStroke(c, segs, ip(IC.red, 1, 0.055));
}
// A swath curtain: a white cloth on a frame, from (x, y0) to (x, y1).
function iSwathCurtain(c, x, y0, y1) {
  iRect(c, x - 0.05, y0, x + 0.05, y1, ip(0xEDEFF0), ip(IC.red, 1, 0.04));
}
// The tractor's half of a trailed rake: the lower links and a headstock to the rake's pin (Vehicle hitch, at
// least 25 cm behind the lower-link pins).
function iRakeHitch(canvas, p, veh) {
  const L = Math.abs(veh.threePointHitchLength), H = Math.max(L + 0.25, Math.abs(veh.hitchLength));
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, H - L, IC.red, IC.redD);
  iCircle(canvas, 0, H, 0.1, ip(0xE0E3E6));
  canvas.restore();
}
// A rotary rake with one rotor on the rear 3-point hitch: the headstock, a frame to the gearbox at the working
// point (where the sections are across), the rotor as wide as the tool turning clockwise, a guard round its front
// and right, and the swath curtain on its left, where it lays the swath.
function rakeOneRotorPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), r = Math.max(1, (tl.totalWidth || 3.5) / 2);
  const cx = implSectionsMiddle(tl), yc = L + (tl.workingPointFromHitch || 0);
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iRakeRotor(canvas, cx, yc, r, 1);
  iRakeGuard(canvas, cx, yc, r, -0.85 * Math.PI, 0.3 * Math.PI);
  iHeadstock(canvas, L, 0.3, IC.red, IC.redD);
  iBar(canvas, 0, L + 0.3, cx, yc, IC.red, 0.16);                                                  // the frame to the gearbox
  iBar(canvas, cx - 0.2, yc - 0.3, cx - r - 0.3, yc - 0.5, IC.red, 0.06);
  iSwathCurtain(canvas, cx - r - 0.3, yc - 0.55, yc + 0.95);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A trailed rotary rake with two rotors side by side, centre delivery: a beam from the pin (Vehicle hitch) to the
// chassis wheels (Trailing hitch), the rotors on the working line (Trailing hitch plus Pivot distance) turning in
// towards the middle, where the swath is laid, each half the tool's width, with a guard round its front and side.
function rakeTwinCentrePictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  iRakeHitch(canvas, p, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(3, tl.totalWidth || 6.5), r = W / 4 + 0.05, cx = implSectionsMiddle(tl);
  const yc = tl.trailingHitchLength + tl.trailingToolToPivotLength, wy = Math.max(yc + 0.6, tl.trailingHitchLength);
  for (const s of [-1, 1]) iTyre(canvas, cx + s * 0.55, wy, 0.3, 0.75, IC.rim);                   // the chassis wheels
  iBar(canvas, cx - 0.55, wy, cx + 0.55, wy, IC.dark, 0.08);
  for (const s of [-1, 1]) {
    const x = cx + s * (W / 2 - r);
    iRakeRotor(canvas, x, yc, r, -s);
    iRakeGuard(canvas, x, yc, r, s < 0 ? 0.7 * Math.PI : 0.3 * Math.PI, s < 0 ? 1.6 * Math.PI : -0.6 * Math.PI);
  }
  iBar(canvas, 0, 0, cx, yc - 0.9, IC.red, 0.18);                                                  // the drawbar beam
  iBar(canvas, cx, yc - 0.9, cx, wy, IC.red, 0.2);
  for (const s of [-1, 1]) iBar(canvas, cx, yc - 0.6, cx + s * (W / 2 - r), yc, IC.red, 0.12);     // the arms to the rotors
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A trailed rotary rake with two rotors one behind the other, side delivery: from the pin (Vehicle hitch) a beam
// back and out to the right, the front rotor on the left of the tool's width and the rear one on the right, each
// half of it, both turning anticlockwise: the front one hands its hay to the rear one, which lays the swath on its
// right behind the curtain. The two rotors' middle on the working line, the wheels on the beam at Trailing hitch,
// held between the rotors.
function rakeTwinSidePictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  iRakeHitch(canvas, p, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(3, tl.totalWidth || 6.5), r = W / 4 + 0.15, cx = implSectionsMiddle(tl), d = r * 0.85;
  const yc = tl.trailingHitchLength + tl.trailingToolToPivotLength;
  const f = [cx - W / 2 + r, yc - d], b = [cx + W / 2 - r, yc + d];
  const my = Math.max(f[1] + 0.4, Math.min(b[1] - 0.4, tl.trailingHitchLength)), m = [f[0] + (b[0] - f[0]) * (my - f[1]) / (b[1] - f[1]), my];
  for (const s of [-1, 1]) iTyre(canvas, m[0] + s * 0.45, m[1], 0.26, 0.66, IC.rim);              // the wheels
  iRakeRotor(canvas, f[0], f[1], r, -1);
  iRakeRotor(canvas, b[0], b[1], r, -1);
  iRakeGuard(canvas, f[0], f[1], r, 0.6 * Math.PI, 1.45 * Math.PI);
  iRakeGuard(canvas, b[0], b[1], r, -0.8 * Math.PI, -0.15 * Math.PI);
  iBar(canvas, 0, 0, f[0], f[1], IC.red, 0.18);                                                    // the beam
  iBar(canvas, f[0], f[1], b[0], b[1], IC.red, 0.2);
  iBar(canvas, m[0] - 0.45, m[1], m[0] + 0.45, m[1], IC.dark, 0.08);
  iBar(canvas, b[0] + 0.2, b[1] - 0.3, b[0] + r + 0.3, b[1] - 0.5, IC.red, 0.06);
  iSwathCurtain(canvas, b[0] + r + 0.3, b[1] - 0.55, b[1] + 0.95);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A trailed rotary rake with four rotors, centre delivery: a beam from the pin (Vehicle hitch) to the chassis
// wheels (Trailing hitch), two rotors in front on arms out to the tool's edges and two behind, closer in, all
// turning in towards the middle, where the swath is laid, each with a guard on its outer side; the rotors' middle
// on the working line.
function rakeFourPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  iRakeHitch(canvas, p, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(6, tl.totalWidth || 12.5), r = Math.max(1.2, Math.min(2.0, W * 0.14)), cx = implSectionsMiddle(tl);
  const yc = tl.trailingHitchLength + tl.trailingToolToPivotLength, d = r + 0.1;
  const fx = W / 2 - r, rx = Math.min(fx - r * 0.6, 0.7 + r), wy = Math.max(yc - d + 0.8, Math.min(yc + d - 0.6, tl.trailingHitchLength));
  for (const s of [-1, 1]) iTyre(canvas, cx + s * 0.75, wy, 0.42, 1.0, IC.rim);                    // the chassis wheels
  for (const s of [-1, 1]) {
    iRakeRotor(canvas, cx + s * fx, yc - d, r, -s);
    iRakeRotor(canvas, cx + s * rx, yc + d, r, -s);
    iRakeGuard(canvas, cx + s * fx, yc - d, r, s < 0 ? 0.75 * Math.PI : 0.25 * Math.PI, s < 0 ? 1.55 * Math.PI : -0.55 * Math.PI);
    iRakeGuard(canvas, cx + s * rx, yc + d, r, s < 0 ? 0.7 * Math.PI : 0.3 * Math.PI, s < 0 ? 1.3 * Math.PI : -0.3 * Math.PI);
  }
  iBar(canvas, 0, 0, cx, yc - d - 1.2, IC.red, 0.2);                                               // the main beam
  iBar(canvas, cx, yc - d - 1.2, cx, wy + 0.6, IC.red, 0.24);
  iBar(canvas, cx - 0.75, wy, cx + 0.75, wy, IC.dark, 0.1);
  for (const s of [-1, 1]) {
    iBar(canvas, cx + s * 0.1, yc - d - 1.0, cx + s * fx, yc - d, IC.red, 0.14);                   // the front arms
    iBar(canvas, cx + s * 0.1, yc + 0.2, cx + s * rx, yc + d, IC.red, 0.12);                       // the rear arms
  }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A finger wheel from above at (x, y), its plane along (ux, uy), r to the fingers' tips, a little tilted (m): the
// rim and its spokes, the fingers round it.
function iFingerWheel(c, x, y, ux, uy, r, m) {
  const rim = [], spokes = [], fingers = [], R = r - 0.15;
  for (let k = 0; k < 24; k++) {
    const t = k * Math.PI / 12, cs = Math.cos(t), sn = Math.sin(t);
    const px = x + (ux * cs - uy * sn * m) * R, py = y + (uy * cs + ux * sn * m) * R;
    const qx = x + (ux * cs - uy * sn * m) * r, qy = y + (uy * cs + ux * sn * m) * r;
    rim.push(px, py);
    fingers.push([px, py, qx, qy]);
    if (k % 4 === 0) spokes.push([x, y, px, py]);
  }
  hdrPoly(c, rim, ip(0xD8C27A, 0.35), ip(0x6E5B22, 1, 0.05));
  hdrStroke(c, spokes, ip(0x6E5B22, 1, 0.025));
  hdrStroke(c, fingers, ip(0xB59A45, 1, 0.03));
  iCircle(c, x, y, 0.07, ip(IC.dark), null);
}
// A trailed finger-wheel rake in a V: from the pin (Vehicle hitch) a tongue to the point of the V at the back,
// two arms out to the tool's edges at the front, each with its finger wheels (1.4 m, at most 10) overlapping along it, set
// in towards the middle, where the swath is laid; the carrier wheels at the arms' front ends, the V's middle on
// the working line.
function wheelRakePictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p || !implToolPose()) return null;
  iRakeHitch(canvas, p, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(3, tl.totalWidth || 7), cx = implSectionsMiddle(tl), yc = tl.trailingHitchLength + tl.trailingToolToPivotLength;
  const gap = 0.55, h = (W / 2 - gap) / Math.tan(38 * Math.PI / 180), yf = yc - h / 2, yb = yc + h / 2;
  const m = Math.max(2, Math.min(10, Math.round((W / 2 - gap) / 0.6)));               // wheels a side
  const armX = (t) => W / 2 + 0.35 - (W / 2 - gap) * t;                                          // the arm, outside the wheels
  for (const s of [-1, 1]) iTyre(canvas, cx + s * armX(0), yf - 0.6, 0.22, 0.55, IC.rim);          // the carrier wheels
  iBar(canvas, 0, 0, cx, yb + 0.4, IC.red, 0.16);                                                  // the tongue
  iBar(canvas, cx - armX(0.3), yf + h * 0.3, cx + armX(0.3), yf + h * 0.3, IC.red, 0.08);         // the width bar
  for (const s of [-1, 1]) {
    iBar(canvas, cx + s * armX(0), yf - 0.35, cx + s * armX(1), yb - 0.05, IC.red, 0.13);
    iBar(canvas, cx + s * armX(1), yb - 0.05, cx, yb + 0.4, IC.red, 0.13);
    for (let k = 0; k < m; k++) {
      const t = (k + 0.5) / m, x = cx + s * (W / 2 - (W / 2 - gap) * t), y = yf + h * t;
      const a = 22 * Math.PI / 180;                                                                  // set in towards the middle
      hdrStroke(canvas, [[x, y, x + s * 0.35, y - 0.12]], ip(IC.dark, 1, 0.05));                    // its spring arm to the frame
      iFingerWheel(canvas, x, y, -s * Math.sin(a), Math.cos(a), 0.72, 0.3);
    }
  }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// Seeders. A frame at a world point (e, n), y backwards along heading (radians), for what is not on the tractor or
// on the tool: an air seeder's cart.
function implFrameAt(canvas, e, n, heading) {
  canvas.save();
  canvas.concat(perspM);
  canvas.translate(e - camE, n - camN);
  canvas.rotate(-heading * 180 / Math.PI, 0, 0);
  canvas.scale(1, -1);
}
// Many rectangles [l, t, r, b] in one path: the row units' parts, a few dozen of each.
function iRects(c, rects, fill, line = iEdge()) {
  if (!rects.length) return;
  const cmds = [];
  for (const q of rects) cmds.push(CK.MOVE_VERB, q[0], q[1], CK.LINE_VERB, q[2], q[1], CK.LINE_VERB, q[2], q[3], CK.LINE_VERB, q[0], q[3], CK.CLOSE_VERB);
  const path = CK.Path.MakeFromCmds(cmds);
  if (!path) return;
  c.drawPath(path, fill);
  if (line) c.drawPath(path, line);
  path.delete();
}
// The tractor's hitch on the ground (Vehicle hitch behind the rear axle) at the pose drawn.
function implVehicleHitch(p, veh) {
  const h = Math.abs(veh.hitchLength);
  return { e: p.e - Math.sin(p.heading) * h, n: p.n - Math.cos(p.heading) * h };
}
// An air seeder's tine bar from its pin (y = 0), the openers' middle on the working line yc: an A-frame to the
// front beam, the castor wheels ahead of it, four ranks of tines a row apart (25 cm) staggered across the tool's
// width, a packer wheel behind each tine, the transport wheels at Trailing hitch held within the ranks and the
// distribution towers with the hose from the cart. Returns how far back its rear hitch is.
function iAirDrill(c, tl, W, cx, yc) {
  const n = Math.max(8, Math.min(96, Math.round(W / 0.25))), s = W / n, rank = 0.65, yF = yc - 1.6;
  const ry = (r) => yc + (r - 1.5) * rank;
  for (const sx of [-1, 1]) iBar(c, 0, 0, cx + sx * 1.1, yF, IC.red, 0.14);                       // the A-frame
  iBar(c, 0, 0, cx, yF, IC.red, 0.16);
  const casters = Math.max(2, Math.round(W / 4) + 1);
  for (let k = 0; k < casters; k++) {
    const x = cx - W / 2 + 0.4 + (W - 0.8) * k / (casters - 1);
    iBar(c, x, yF, x, yF - 0.35, IC.redD, 0.06);
    iTyre(c, x, yF - 0.5, 0.26, 0.58, IC.rim);                                                       // the castor wheels
  }
  const fore = [cx - W / 2, cx + W / 2, cx - 1.1, cx + 1.1];
  if (W > 8) fore.push(cx - W / 4, cx + W / 4);
  for (const x of fore) iBar(c, x, yF, x, ry(3) - 0.3, IC.red, 0.12);                                // the frame along
  iBar(c, cx - W / 2, yF, cx + W / 2, yF, IC.red, 0.16);                                             // the front beam
  for (let r = 0; r < 4; r++) iBar(c, cx - W / 2, ry(r) - 0.3, cx + W / 2, ry(r) - 0.3, IC.red, 0.1); // a tube each rank
  const tines = [], tips = [], packers = [], arms = [];
  for (let k = 0; k < n; k++) {
    const x = cx - W / 2 + (k + 0.5) * s, y = ry(k % 4);
    tines.push([x, y - 0.3, x, y - 0.02]);
    tips.push([x, y - 0.04, x, y + 0.04]);
    arms.push([x, y - 0.25, x + 0.07, y + 0.3]);
    packers.push([x + 0.07, y + 0.18, x + 0.07, y + 0.56]);
  }
  hdrStroke(c, arms, ip(IC.dark, 1, 0.035));
  hdrStroke(c, tines, ip(0x2A2C2F, 1, 0.05));
  hdrStroke(c, tips, ip(IC.disc, 1, 0.06));
  hdrStroke(c, packers, ip(IC.tyre, 1, 0.13));
  const wy = Math.max(ry(0), Math.min(ry(3), tl.trailingHitchLength));
  for (const sx of [-1, 1]) iTyre(c, cx + sx * 0.75, wy, 0.4, 1.0, IC.rim);                         // the transport wheels
  const towers = W > 8 ? [cx - W / 4, cx, cx + W / 4] : [cx - W / 6, cx + W / 6];
  for (const x of towers) hdrStroke(c, [[0, 0.3, 0, yF - 0.2, x, yc - 0.2]], ip(0x2E3033, 1, 0.08)); // the hoses
  for (const x of towers) { iCircle(c, x, yc - 0.2, 0.2, ip(0x5A5E63)); iCircle(c, x, yc - 0.2, 0.09, ip(IC.dark), null); }
  return ry(3) + 0.75;
}
// An air seeder's cart from its tongue's tip (y0, at the hitch it is pulled by) to its axles (y1, behind): the
// tongue, two axles of big tyres, the tank in two or three compartments with their lids, the fan and the meter.
function iAirCart(c, y0, y1) {
  const t0 = Math.min(y1 - 1.5, Math.max(y0 + 1.5, y1 - 4.6)), t1 = y1 + 0.9;
  for (const sx of [-1, 1]) iBar(c, 0, y0, sx * 0.8, t0 + 0.1, 0x2E3033, 0.12);                    // the tongue
  iBar(c, 0, y0, 0, t0 + 0.1, 0x2E3033, 0.14);
  for (const sx of [-1, 1]) for (const dy of [-0.65, 0.65]) iTyre(c, sx * 1.27, y1 + dy, 0.55, 1.2, IC.rim);
  iRRect(c, -1.1, t0 + 0.15, 1.1, t1 - 0.1, 0.08, ip(0x3A3D41));                                    // the chassis
  const m = t1 - t0 > 3.6 ? 3 : 2, len = (t1 - t0) / m;
  for (let k = 0; k < m; k++) {
    const a = t0 + k * len;
    iRRect(c, -1.2, a + 0.04, 1.2, a + len - 0.04, 0.35, ip(0xDCDFE2), ip(0x7E8489, 1, 0.03));      // a compartment
    iCircle(c, 0, a + len / 2, 0.28, ip(0x2E3033));                                                  // its lid
  }
  iRect(c, 1.22, t0 + 0.1, 1.42, t0 + 1.3, ip(0x8C9196), ip(0x2E3033, 1, 0.02));                     // the steps
  iCircle(c, -0.85, t0 - 0.1, 0.3, ip(0x5A5E63)); iCircle(c, -0.85, t0 - 0.1, 0.14, ip(IC.dark), null); // the fan
  iRect(c, -0.9, t1 - 0.15, 0.9, t1 + 0.12, ip(0x2E3033));                                           // the meter
}
// An air seeder with its cart between the tractor and the tine bar (a TBT tool): the cart from the tractor's hitch
// to the tank's axle (Tank hitch), the bar turning about that axle (Trailing hitch to its wheels), the openers on
// the working line. The bar is drawn first: its pin is under the cart.
function airSeederCartBetweenPictureSk(canvas, tl, veh) {
  const p = renderPose(), t = implToolPose();
  if (!p || !t) return null;
  const back = tl.trailingHitchLength + tl.trailingToolToPivotLength;
  const pe = t.e + Math.sin(t.heading) * back, pn = t.n + Math.cos(t.heading) * back;          // the tank's axle
  const h = implVehicleHitch(p, veh), L = Math.hypot(h.e - pe, h.n - pn);
  const W = Math.max(4, tl.totalWidth || 12), cx = implSectionsMiddle(tl);
  iTractorDrawbar(canvas, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  iAirDrill(canvas, tl, W, cx, back);
  canvas.restore();
  implFrameAt(canvas, pe, pn, L > 0.5 ? Math.atan2(h.e - pe, h.n - pn) : t.heading);
  iAirCart(canvas, -Math.max(L, 2), 0);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// The cart pulled behind an air seeder's bar, its axles 4.6 m behind the bar's rear hitch, following it as a
// trailer does (the page's own: the host knows the bar only). Put straight behind the bar again when it was not
// drawn in the last half second (another picture, the page hidden) or the bar jumped.
const implCart = { e: 0, n: 0, t: -1e9 };
function airSeederCartBehindPictureSk(canvas, tl, veh) {
  const p = renderPose(), t = implToolPose();
  if (!p || !t) return null;
  const W = Math.max(4, tl.totalWidth || 12), cx = implSectionsMiddle(tl);
  const back = tl.trailingHitchLength + tl.trailingToolToPivotLength;
  iTractorDrawbar(canvas, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const rear = iAirDrill(canvas, tl, W, cx, back);
  iBar(canvas, 0, back + 1.2, 0, rear, IC.red, 0.12);                                               // the rear hitch
  canvas.restore();
  const Lc = 4.6, behind = rear - back;                                                              // the rear hitch, behind the working point
  const re = t.e - Math.sin(t.heading) * behind, rn = t.n - Math.cos(t.heading) * behind;
  let dx = implCart.e - re, dy = implCart.n - rn, d = Math.hypot(dx, dy);
  const now = performance.now();
  if (now - implCart.t > 500 || Math.abs(d - Lc) > 3) { dx = -Math.sin(t.heading); dy = -Math.cos(t.heading); d = 1; }
  implCart.e = re + dx / d * Lc; implCart.n = rn + dy / d * Lc; implCart.t = now;
  implFrameAt(canvas, re, rn, Math.atan2(re - implCart.e, rn - implCart.n));
  iAirCart(canvas, 0, Lc);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// Where a planter's row units are across (m, + right): one on each section when the sections are a row each
// (30 cm to 1 m), else a row every `pitch` across the tool's width.
function iPlanterRows(tl, W, cx, pitch) {
  const s = scene && scene.toolSections;
  if (s && s.length >= 2 && s.length <= 64 && s.every(q => q.right - q.left >= 0.3 && q.right - q.left <= 1.0))
    return s.map(q => (q.left + q.right) / 2);
  const n = Math.max(1, Math.min(48, Math.round(W / pitch)));
  return Array.from({ length: n }, (_, k) => cx - W / 2 + (k + 0.5) * W / n);
}
// A planter's row units on a toolbar at ytb, each seed tube (between its gauge wheels) on the working line yc: the
// parallel arms, the meter with its small hopper, the gauge wheels and the opener discs between them, the closing
// wheels in a V behind.
function iRowUnits(c, xs, ytb, yc, rgb) {
  const arms = [], meters = [], lids = [], gauges = [], discs = [], closers = [];
  const a1 = Math.max(ytb + 0.1, yc - 0.6);
  for (const x of xs) {
    arms.push([x - 0.07, ytb, x - 0.07, a1], [x + 0.07, ytb, x + 0.07, a1]);
    meters.push([x - 0.14, a1 - 0.05, x + 0.14, a1 + 0.33]);
    lids.push([x - 0.1, a1, x + 0.1, a1 + 0.16]);
    gauges.push([x - 0.16, yc - 0.24, x - 0.16, yc + 0.24], [x + 0.16, yc - 0.24, x + 0.16, yc + 0.24]);
    discs.push([x - 0.03, yc - 0.28, x, yc + 0.2], [x + 0.03, yc - 0.28, x, yc + 0.2]);
    closers.push([x - 0.13, yc + 0.42, x - 0.05, yc + 0.72], [x + 0.13, yc + 0.42, x + 0.05, yc + 0.72]);
  }
  hdrStroke(c, arms, ip(IC.dark, 1, 0.05));
  hdrStroke(c, discs, ip(IC.disc, 1, 0.03));
  hdrStroke(c, gauges, ip(IC.tyre, 1, 0.09));
  hdrStroke(c, closers, ip(IC.tyre, 1, 0.07));
  iRects(c, meters, ip(rgb));
  iRects(c, lids, ip(0x2A2C2F), null);
}
// A precision planter on the rear 3-point hitch, its hopper on the tractor's front linkage (Vehicle front hitch):
// the hopper with its fan, the hose along the tractor's right to the distributor on the toolbar, the headstock,
// the toolbar and a row unit on each section (or every 75 cm), the seed on the working line.
function planterFrontHopperPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1.5, tl.totalWidth || 4.5), cx = implSectionsMiddle(tl);
  const yc = L + (tl.workingPointFromHitch || 0), ytb = Math.max(L + 0.25, yc - 0.9);
  const F = Math.max(Math.abs(veh.frontHitchLength || 0), (veh.wheelbase || 2.5) + 0.9), side = (veh.trackWidth || 1.8) / 2 + 0.4;
  implTractorFrame(canvas, p);
  hdrStroke(canvas, [[0.7, -F - 0.2, side, -F + 0.5, side, ytb - 0.5, cx + 0.3, ytb]], ip(0x2E3033, 1, 0.1)); // the hose
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, ytb - L, IC.green, IC.greenD);
  iRect(canvas, cx - W / 2, ytb - 0.08, cx + W / 2, ytb + 0.08, ip(IC.green), ip(IC.greenD, 1, 0.025)); // the toolbar
  iRowUnits(canvas, iPlanterRows(tl, W, cx, 0.75), ytb, yc, IC.green);
  iCircle(canvas, cx + 0.3, ytb - 0.02, 0.16, ip(0x5A5E63));                                         // the distributor
  iBar(canvas, -0.45, -F, 0.45, -F, IC.dark, 0.08);                                                  // the front linkage
  iRRect(canvas, -0.95, -F - 1.3, 0.95, -F - 0.08, 0.12, ip(0xDCDFE2), ip(0x7E8489, 1, 0.03));       // the hopper
  iRect(canvas, -0.95, -F - 0.3, 0.95, -F - 0.08, ip(IC.green), ip(IC.greenD, 1, 0.02));
  iRRect(canvas, -0.6, -F - 1.15, 0.6, -F - 0.5, 0.1, ip(0x2E3033));                                 // its lid
  iCircle(canvas, 0.62, -F - 0.25, 0.2, ip(0x5A5E63)); iCircle(canvas, 0.62, -F - 0.25, 0.09, ip(IC.dark), null); // the fan
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A trailed precision planter (a wide one): a tongue from the drawbar pin (Vehicle hitch) to the centre frame, draft
// bars from the tongue to the wings, two seed tanks on the centre frame, the toolbar with a row unit on each section
// (or every 75 cm), the transport wheels at Trailing hitch held by the toolbar and a gauge wheel at each wing's end.
function planterTrailedPictureSk(canvas, tl, veh) {
  if (!implToolPose()) return null;
  iTractorDrawbar(canvas, veh);
  if (!implTrailFrame(canvas, tl)) return null;
  const W = Math.max(3, tl.totalWidth || 9), cx = implSectionsMiddle(tl);
  const yc = tl.trailingHitchLength + tl.trailingToolToPivotLength, ytb = yc - 0.9;
  const f = Math.max(0.6, ytb - 2.4);
  for (const sx of [-1, 1]) iBar(canvas, 0, 0, cx + sx * 0.9, f, IC.green, 0.14);                   // the tongue
  iBar(canvas, 0, 0, cx, ytb, IC.green, 0.18);
  if (W > 5) for (const sx of [-1, 1]) iBar(canvas, cx, Math.max(0.3, f * 0.45), cx + sx * (W / 2 - 0.3), ytb, IC.green, 0.1); // the draft bars
  const wy = Math.max(ytb - 1.8, Math.min(ytb - 0.3, tl.trailingHitchLength));
  for (const sx of [-1, 1]) iTyre(canvas, cx + sx * 1.45, wy, 0.4, 0.95, IC.rim);                   // the transport wheels
  for (const sx of [-1, 1]) iBar(canvas, cx + sx * 1.45, wy, cx + sx * 1.45, ytb, IC.green, 0.1);
  for (const sx of [-1, 1]) { const x = cx + sx * (W / 2 + 0.15); iBar(canvas, x, ytb, x, ytb - 0.3, IC.greenD, 0.06); iTyre(canvas, x, ytb - 0.45, 0.2, 0.45, IC.rim); }
  iRect(canvas, cx - W / 2, ytb - 0.09, cx + W / 2, ytb + 0.09, ip(IC.green), ip(IC.greenD, 1, 0.025)); // the toolbar
  iRowUnits(canvas, iPlanterRows(tl, W, cx, 0.75), ytb, yc, IC.green);
  for (const sx of [-1, 1]) {
    const a = cx + sx * 0.05, b = cx + sx * 1.2;
    iRRect(canvas, Math.min(a, b), f, Math.max(a, b), ytb - 0.12, 0.3, ip(0xDCDFE2), ip(0x7E8489, 1, 0.03)); // the tanks
    iCircle(canvas, cx + sx * 0.62, (f + ytb) / 2, 0.24, ip(0x2E3033));
  }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// A power harrow's body across W at the working line wc (the frame set up before, y backwards): a pair of blades on a
// rotor every 25 cm, showing ahead of and behind the gear trough over them, the stone guard's bar in front, the side
// plates and the levelling bar behind, the main gearbox on top; with ry, the packer roller ry behind on two arms.
function iPowerHarrow(c, W, wc, ry) {
  const n = Math.max(4, Math.round(W / 0.25)), tines = [], guard = [];
  for (let k = 0; k < n; k++) {
    const x = -W / 2 + (k + 0.5) * W / n, a = (k % 2 ? 0.35 : -0.35) + (k % 3) * 0.2, ux = Math.sin(a) * 0.21, uy = Math.cos(a) * 0.21;
    tines.push([x - ux, wc - uy, x + ux, wc + uy]);
    guard.push([x, wc - 0.3, x, wc - 0.12]);
  }
  hdrStroke(c, tines, ip(0x2B2D30, 1, 0.07));
  hdrStroke(c, tines, ip(0xB8BEC4, 1, 0.04));
  hdrStroke(c, guard, ip(IC.redD, 1, 0.025));
  iBar(c, -W / 2 + 0.04, wc - 0.3, W / 2 - 0.04, wc - 0.3, IC.red, 0.05);                         // the stone guard
  iRect(c, -W / 2, wc - 0.12, W / 2, wc + 0.12, ip(IC.red), ip(IC.redD, 1, 0.025));              // the gear trough
  const bolts = [];
  for (let k = 0; k < n; k++) { const x = -W / 2 + (k + 0.5) * W / n; bolts.push([x - 0.012, wc, x + 0.012, wc]); }
  hdrStroke(c, bolts, ip(IC.redD, 1, 0.04));
  for (const s of [-1, 1]) iRect(c, s * (W / 2 + 0.03) - 0.025, wc - 0.35, s * (W / 2 + 0.03) + 0.025, wc + 0.35, ip(IC.redD)); // side plates
  iBar(c, -W / 2 + 0.05, wc + 0.3, W / 2 - 0.05, wc + 0.3, IC.steelD, 0.05);                      // the levelling bar
  if (ry != null) {
    for (const s of [-1, 1]) iRect(c, s * W / 2 - 0.05, wc + 0.05, s * W / 2 + 0.05, ry + 0.05, ip(IC.red), ip(IC.redD, 1, 0.02)); // its arms
    iRRect(c, -W / 2 + 0.06, ry - 0.24, W / 2 - 0.06, ry + 0.24, 0.1, ip(0x6D747B));             // the packer roller
    const rings = [], teeth = [];
    for (let k = 1, m = Math.round(W / 0.125); k < m; k++) {
      const x = -W / 2 + k * W / m;
      rings.push([x, ry - 0.23, x, ry + 0.23]);
      teeth.push([x - 0.03, ry - 0.12 + (k % 2) * 0.18, x + 0.03, ry - 0.06 + (k % 2) * 0.18]);
    }
    hdrStroke(c, rings, ip(0x454A50, 1, 0.035));
    hdrStroke(c, teeth, ip(0xD3D7DB, 1, 0.025));
    iBar(c, -W / 2 + 0.05, ry + 0.3, W / 2 - 0.05, ry + 0.3, IC.redD, 0.04, false);               // its scrapers' bar
  }
  iRRect(c, -0.32, wc - 0.5, 0.32, wc + 0.06, 0.06, ip(IC.grey), ip(0x44484D, 1, 0.025));         // the main gearbox
  iRRect(c, -0.2, wc - 0.4, 0.2, wc - 0.04, 0.04, ip(0x5A5F65), null);
  iCircle(c, 0, wc - 0.22, 0.07, ip(IC.red));
}
// A power harrow on the rear 3-point hitch: the headstock, the rotors on the working line where the tool offset puts
// them, as wide as the tool, and the packer roller behind.
function powerHarrowPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1, tl.totalWidth || 3), cx = implSectionsMiddle(tl);
  const wc = L + (tl.workingPointFromHitch || 0);
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iBar(canvas, 0, L - 0.3, cx, wc - 0.5, 0x2B2D30, 0.07);                                          // the drive shaft
  iHeadstock(canvas, L, Math.max(0.1, wc - 0.45 - L), IC.red, IC.redD);
  canvas.translate(cx, 0);
  iPowerHarrow(canvas, W, wc, wc + 0.95);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A power harrow and seed drill on the rear 3-point hitch: the harrow in front, the packer roller, the drill's hopper on
// them and its coulters (a row every 12.5 cm) on the working line, the following harrow behind. With the coulters close
// to the links the three are drawn closer together.
function powerHarrowDrillPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1, tl.totalWidth || 3), cx = implSectionsMiddle(tl);
  const wc = L + (tl.workingPointFromHitch || 0), k = Math.min(1, Math.max(0.55, (wc - L - 0.35) / 1.45));
  const wr = wc - 0.62 * k, wh = wr - 0.85 * k;
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iBar(canvas, 0, L - 0.3, cx, wh - 0.5, 0x2B2D30, 0.07);                                          // the drive shaft
  iHeadstock(canvas, L, Math.max(0.1, wh - 0.45 - L), IC.red, IC.redD);
  canvas.translate(cx, 0);
  iPowerHarrow(canvas, W, wh, wr);
  const n = Math.max(2, Math.min(240, Math.round(W / 0.125))), arms = [], discs = [], press = [], tines = [];
  for (let j = 0; j < n; j++) {
    const x = -W / 2 + (j + 0.5) * W / n, y = j % 2 ? wc + 0.06 : wc - 0.06;                        // staggered coulters
    arms.push([x, wr + 0.2, x, y]);
    discs.push([x - 0.02, y - 0.13, x + 0.02, y + 0.13]);
    press.push([x, y + 0.2, x, y + 0.34]);
    tines.push([x + 0.03, wc + 0.42, x - 0.01, wc + 0.6]);
  }
  hdrStroke(canvas, arms, ip(IC.dark, 1, 0.03));
  hdrStroke(canvas, discs, ip(IC.disc, 1, 0.04));
  hdrStroke(canvas, press, ip(IC.tyre, 1, 0.06));
  iBar(canvas, -W / 2, wc + 0.42, W / 2, wc + 0.42, IC.redD, 0.04, false);                          // the following harrow
  hdrStroke(canvas, tines, ip(0x2B2D30, 1, 0.02));
  const hf = wr - 0.35, hb = Math.max(hf + 0.4, wc - 0.1);
  const hx = W / 2 - Math.min(0.3, W * 0.08);
  iRRect(canvas, -hx, hf, hx, hb, 0.08, ip(IC.red), ip(IC.redD, 1, 0.025));                      // the hopper
  iRRect(canvas, -hx + 0.12, hf + 0.1, hx - 0.12, hb - 0.12, 0.05, ip(0x3A3D41), null);           // its lid
  const ribs = [];
  for (let x = -hx + 0.55; x < hx - 0.35; x += 0.6) ribs.push([x, hf + 0.12, x, hb - 0.14]);
  hdrStroke(canvas, ribs, ip(0x55595E, 1, 0.025));
  iRect(canvas, hx - 0.6, hb - 0.02, hx - 0.15, hb + 0.18, ip(IC.grey));                          // the step
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A sprayer on the rear 3-point hitch: its frame and tank on the links, the boom's lift frame behind it and the boom on
// the working line where the tool offset puts it, as wide as the tool, folding at its hinges, a nozzle every 50 cm and
// the spray's mist behind them.
function mountedSprayerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(2, tl.totalWidth || 12), cx = implSectionsMiddle(tl);
  const wc = L + (tl.workingPointFromHitch || 0), tb = Math.max(L + 0.6, wc - 0.3), tf = Math.max(L + 0.1, tb - 1.15);
  implTractorFrame(canvas, p);
  iRect(canvas, cx - W / 2, wc, cx + W / 2, wc + 0.4, ip(0xBFE3F2, 0.22), null);                     // the mist
  iLowerLinks(canvas, L);
  iRect(canvas, -0.82, L - 0.06, 0.82, tb + 0.04, ip(IC.red), ip(IC.redD, 1, 0.025));               // the frame
  iRRect(canvas, -0.75, tf, 0.75, tb - 0.02, 0.28, ip(0xECEEEF), ip(0x8C9298, 1, 0.025));          // the tank
  iCircle(canvas, 0, tf + 0.3, 0.17, ip(0xD4A62A), ip(0x7A5E12, 1, 0.02));                         // its lid
  iRRect(canvas, -0.62, tb - 0.4, -0.2, tb - 0.1, 0.06, ip(0xC9CED3), null);                         // the rinse tank
  const hw = Math.min(0.9, W / 2), half = W / 2;
  iRect(canvas, cx - hw, wc - 0.26, cx + hw, wc - 0.04, ip(IC.red), ip(IC.redD, 1, 0.025));         // the lift frame
  iBar(canvas, 0, tb, cx, wc - 0.26, IC.red, 0.1);
  for (const s of [-1, 1]) {
    const x0 = cx + s * hw, x1 = cx + s * half, segs = [];
    hdrStroke(canvas, [[x0, wc - 0.22, x1, wc - 0.06]], ip(0x1D1D1D, 1, 0.09));                    // the top tube
    hdrStroke(canvas, [[x0, wc - 0.22, x1, wc - 0.06]], ip(IC.red, 1, 0.06));
    const m = Math.max(1, Math.round((half - hw) / 0.8));
    for (let j = 0; j < m; j++) {
      const a = x0 + s * j * (half - hw) / m, b = x0 + s * (j + 1) * (half - hw) / m;
      const ya = wc - 0.22 + 0.16 * (a - x0) / (x1 - x0 || 1), yb = wc - 0.22 + 0.16 * (b - x0) / (x1 - x0 || 1);
      segs.push([a, ya, b, wc], [b, yb, b, wc]);
    }
    hdrStroke(canvas, segs, ip(IC.redD, 1, 0.025));
    const hinge = cx + s * Math.max(hw + 0.3, half * 0.55);
    iRect(canvas, hinge - 0.06, wc - 0.2, hinge + 0.06, wc + 0.04, ip(IC.grey));                    // a hinge
    iRect(canvas, x1 - s * 0.35, wc - 0.1, x1, wc + 0.04, ip(IC.yellow), null);                    // the breakaway tip
  }
  iBar(canvas, cx - half, wc, cx + half, wc, 0x8C9298, 0.03, false);                                // the nozzle pipe
  const noz = [];
  for (let x = cx - half + 0.25; x < cx + half; x += 0.5) noz.push([x, wc, x, wc + 0.05]);
  hdrStroke(canvas, noz, ip(0x2B6FB5, 1, 0.045));
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A disc mower's unit from x0 to x1, its cutter bar on the line yc (the frame set up before, y backwards): the discs
// showing at the front, the rubber curtain behind them, the cover with its rounded ends back from there to depth from
// just ahead of the bar, and the stiffening band along its top.
function iMowerUnit(c, x0, x1, yc, depth = 1.05) {
  const f = yc - 0.1, b = yc - 0.25 + depth, w = x1 - x0, n = Math.max(2, Math.round(w / 0.45)), knives = [];
  for (let k = 0; k < n; k++) {
    const x = x0 + (k + 0.5) * w / n;
    iCircle(c, x, yc - 0.02, 0.2, ip(IC.disc), ip(0x333333, 1, 0.015));
    knives.push([x - 0.17, yc - 0.1, x - 0.1, yc - 0.17], [x + 0.17, yc - 0.1, x + 0.1, yc - 0.17]);
  }
  hdrStroke(c, knives, ip(0x2B2D30, 1, 0.03));
  iRRect(c, x0 - 0.04, f, x1 + 0.04, b, 0.16, ip(IC.red), ip(IC.redD, 1, 0.03));                     // the cover
  iRect(c, x0 + 0.08, f, x1 - 0.08, f + 0.09, ip(0x1E1F21), null);                                    // the curtain
  iRect(c, x0 + 0.25, f + 0.35 * (b - f), x1 - 0.25, f + 0.58 * (b - f), ip(IC.redD), null);         // its band
  const folds = [];
  for (let x = x0 + 0.5; x < x1 - 0.3; x += 0.5) folds.push([x, f + 0.12, x, f + 0.33 * (b - f)]);
  hdrStroke(c, folds, ip(IC.redD, 0.6, 0.02));
}
// A disc mower on the tractor's front linkage, F ahead of the rear axle: the linkage's arms, a frame from them to the
// mower's cover, the mower with its cutter bar on yc from x0 to x1, and its drive. The cover reaches back to 0.15 m
// ahead of the linkage (never under 0.5 m nor over 1.05 m deep). The front mower and a triple mower's front one, so the
// two are drawn alike.
function iFrontMower(c, F, x0, x1, yc) {
  const cx = (x0 + x1) / 2, depth = Math.min(1.05, Math.max(0.5, -F - 0.15 - (yc - 0.25))), back = yc - 0.25 + depth;
  for (const s of [-1, 1]) iBar(c, s * 0.35, -F + 0.35, s * 0.45, -F, IC.dark, 0.08);           // the linkage's arms
  for (const s of [-1, 1]) iBar(c, s * 0.45, -F, cx + s * 0.55, back, IC.red, 0.09);               // the frame
  iBar(c, 0, -F + 0.05, cx, back, IC.red, 0.09);
  iMowerUnit(c, x0, x1, yc, depth);
  iRRect(c, cx - 0.22, back - 0.3, cx + 0.22, back + 0.05, 0.05, ip(IC.red));                      // the drive
}
// A disc mower on the front linkage (Vehicle front hitch): its cutter bar on the working line (the front hitch plus
// Tool > Hitch to working point, ahead of the rear axle) where the tool offset puts it, as wide as the tool.
function frontMowerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const F = Math.abs(veh.frontHitchLength || 0), W = Math.max(1, tl.totalWidth || 3), cx = implSectionsMiddle(tl);
  implTractorFrame(canvas, p);
  iFrontMower(canvas, F, cx - W / 2, cx + W / 2, -(F + (tl.workingPointFromHitch || 0)));
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A triple mower: two disc mowers on the rear 3-point hitch spread out either side, their cutter bars on the working
// line, the tool's width over both (each 36 % of it, as made), on arms from a frame on the headstock; the third (a third
// of the width) on the front linkage (Vehicle front hitch, ahead of the front wheels when it is not set), cutting the
// middle the rear two leave. Each lays its swath behind it: three swaths in each pass, gathered later by a rake.
const TRIPLE_MOWER_REAR = 0.36, TRIPLE_MOWER_FRONT = 0.34; // each rear mower's share of the tool's width, the front one's
const TRIPLE_MOWER_FRONT_AHEAD = 0.7; // the front one's cutter bar ahead of the front linkage, m
// Where a triple mower lays its three swaths across its pass (0 its left edge, 1 its right): one behind each mower.
const TRIPLE_MOWER_SWATHS = [TRIPLE_MOWER_REAR / 2, 0.5, 1 - TRIPLE_MOWER_REAR / 2];
function tripleMowerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(3, tl.totalWidth || 9), cx = implSectionsMiddle(tl);
  const wc = L + (tl.workingPointFromHitch || 0), wu = W * TRIPLE_MOWER_REAR, wf = W * TRIPLE_MOWER_FRONT;
  const F = Math.max(Math.abs(veh.frontHitchLength || 0), (veh.wheelbase || 2.5) + 0.9);
  implTractorFrame(canvas, p);
  iFrontMower(canvas, F, -wf / 2, wf / 2, -F - TRIPLE_MOWER_FRONT_AHEAD);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, 0.35, IC.red, IC.redD);
  const ay = Math.max(L + 0.45, wc - 0.1);
  iRRect(canvas, -0.3, L + 0.2, 0.3, Math.max(L + 0.6, ay - 0.1), 0.06, ip(IC.red), ip(IC.redD, 1, 0.025)); // the frame
  for (const s of [-1, 1]) {
    const inner = cx + s * (W / 2 - wu);
    iBar(canvas, s * 0.25, L + 0.4, inner, ay, IC.red, 0.16);                                       // an arm
    iBar(canvas, s * 0.1, L + 0.25, inner * 0.7, Math.max(L + 0.3, wc - 0.35), 0xC0392B, 0.08);    // its spring
    iMowerUnit(canvas, Math.min(inner, cx + s * W / 2), Math.max(inner, cx + s * W / 2), wc);
    iRRect(canvas, inner - 0.22, wc - 0.3, inner + 0.22, wc + 0.3, 0.05, ip(IC.red));               // its drive
  }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A tedder's rotor from above at (x, y), r to the tips of its tines: a small wheel under it, six arms with a double
// tine at each end bent back against the turn (spin +1 clockwise from above), and the gearbox on top.
function iTedderRotor(c, x, y, r, spin) {
  iTyre(c, x, y + 0.22, 0.13, 0.32, null);
  const arms = [], tines = [], e = Math.max(0.3, r - 0.22);
  for (let k = 0; k < 6; k++) {
    const a = (k + (spin > 0 ? 0.25 : 0.75)) * Math.PI / 3, ca = Math.cos(a), sa = Math.sin(a), tx = -sa * spin, ty = ca * spin;
    const ex = x + ca * e, ey = y + sa * e;
    arms.push([x + ca * 0.12, y + sa * 0.12, ex, ey]);
    for (const j of [0, 1]) {
      const bx = ex - tx * (j * 0.09 - 0.045), by = ey - ty * (j * 0.09 - 0.045);
      tines.push([bx, by, bx + ca * 0.24 - tx * 0.08, by + sa * 0.24 - ty * 0.08]);
    }
  }
  hdrStroke(c, tines, ip(0x1E1F21, 1, 0.035));
  hdrStroke(c, arms, ip(0x1E1F21, 1, 0.075));
  hdrStroke(c, arms, ip(IC.red, 1, 0.045));
  iCircle(c, x, y, 0.16, ip(IC.red), ip(IC.redD, 1, 0.02));
}
// A rotary tedder on the rear 3-point hitch: a rotor every 1.3 m or so of the tool's width (an even number, as made),
// their middles on the working line where the tool offset puts them, each pair turning in towards each other at the
// front, under a beam with a hinge between pairs.
function tedderPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(2, tl.totalWidth || 5.2), cx = implSectionsMiddle(tl);
  const wc = L + (tl.workingPointFromHitch || 0), n = 2 * Math.max(1, Math.round(W / 2.6)), r = W / n / 2 * 1.1;
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  for (let k = 0; k < n; k++) iTedderRotor(canvas, cx - W / 2 + (k + 0.5) * W / n, wc, r, k % 2 ? -1 : 1);
  iHeadstock(canvas, L, Math.max(0.1, wc - 0.12 - L), IC.red, IC.redD);
  iRect(canvas, cx - W / 2 + W / n / 2 - 0.1, wc - 0.17, cx + W / 2 - W / n / 2 + 0.1, wc - 0.07, ip(IC.red), ip(IC.redD, 1, 0.02)); // the beam
  for (let k = 2; k < n; k += 2) {
    const x = cx - W / 2 + k * W / n;
    iRect(canvas, x - 0.06, wc - 0.22, x + 0.06, wc - 0.02, ip(IC.grey));                            // a hinge
  }
  for (let k = 0; k < n; k++) iRRect(canvas, cx - W / 2 + (k + 0.5) * W / n - 0.1, wc - 0.2, cx - W / 2 + (k + 0.5) * W / n + 0.1, wc + 0.02, 0.03, ip(IC.redD), null);
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}
// A subsoiler on the rear 3-point hitch: a leg every 60 cm or so of the tool's width where the tool offset puts them,
// its point and wings on the working line, a cutting disc ahead of each, the legs on a square beam behind the points,
// and a packer roller behind on two arms.
function subsoilerPictureSk(canvas, tl, veh) {
  const p = renderPose();
  if (!p) return null;
  const L = Math.abs(veh.threePointHitchLength), W = Math.max(1, tl.totalWidth || 3), cx = implSectionsMiddle(tl);
  const wc = L + (tl.workingPointFromHitch || 0), yb = wc + 0.35, ry = yb + 0.85;
  const n = Math.max(1, Math.round(W / 0.6));
  implTractorFrame(canvas, p);
  iLowerLinks(canvas, L);
  iHeadstock(canvas, L, Math.max(0.1, yb - 0.08 - L), IC.red, IC.redD);
  canvas.translate(cx, 0);
  for (const s of [-1, 1]) iRect(canvas, s * (W / 2 + 0.05) - 0.05, yb, s * (W / 2 + 0.05) + 0.05, ry + 0.05, ip(IC.red), ip(IC.redD, 1, 0.02)); // the roller's arms
  iRRect(canvas, -W / 2 + 0.02, ry - 0.26, W / 2 - 0.02, ry + 0.26, 0.11, ip(0x8B9198));             // the packer roller
  const rings = [];
  for (let k = 1, m = Math.round(W / 0.2); k < m; k++) rings.push([-W / 2 + k * W / m, ry - 0.25, -W / 2 + k * W / m, ry + 0.25]);
  hdrStroke(canvas, rings, ip(0x5A6067, 1, 0.04));
  for (let k = 0; k < n; k++) {
    const x = -W / 2 + (k + 0.5) * W / n;
    iBar(canvas, x + 0.12, yb, x + 0.12, wc - 0.45, IC.dark, 0.04);                                 // the disc's arm
    iDisc(canvas, x + 0.12, wc - 0.45, 0.24, 0);                                                    // the cutting disc
    iRect(canvas, x - 0.03, wc - 0.02, x + 0.03, yb + 0.1, ip(0x3A3D41), null);                    // the leg
    hdrPoly(canvas, [x - 0.18, wc + 0.18, x, wc - 0.1, x + 0.18, wc + 0.18, x, wc + 0.1], ip(0x2B2D30), null); // its point and wings
  }
  iRect(canvas, -W / 2 - 0.1, yb - 0.08, W / 2 + 0.1, yb + 0.08, ip(IC.red), ip(IC.redD, 1, 0.025)); // the beam
  for (let k = 0; k < n; k++) { const x = -W / 2 + (k + 0.5) * W / n; iRect(canvas, x - 0.07, yb - 0.11, x + 0.07, yb + 0.11, ip(IC.redD), null); }
  canvas.restore();
  return { half: 0.05, ahead: 0 };
}

// The implement pictures, one row each (ToolPicture in ToolConfig.cs): the tool type it is made for (0 front,
// 1 rear, 2 TBT, 3 trailing), the vehicle types it goes on (0 tractor, 1 harvester, 2 articulated), how it is
// drawn, and its name and note in Tool > Type > Picture on the map, whose list shows the pictures of the tool
// and vehicle type chosen (photo: drawn from photos, it keeps its colours; header: a combine's header, in the combine's
// colour while its own is left red, headerColour; work: the texture of the painted area,
// WORK_TEXTURES in js/work-textures.js, null for none yet). A combine carries only its header; an articulated tractor pulls big implements, the
// trailed disc harrow, the ploughs, the four-rotor rake, the air seeders and the trailed planter only so far (a tester, 24 and 25 Nov 2026). A new picture: a ToolPicture value, its icons or draw
// function (returning the section strip) and a row here. swathSide: a rake that lays its swath to one side of it (its
// left or right as it goes), so the raked texture has one windrow for two passes, where they meet, on that side of the
// pass the rake is on (work-textures.js, coverageWayFlip in map-layers.js). swaths: where a mower that lays more than
// one swath lays them across its pass (0 its left edge, 1 its right), so the mown texture has one behind each mower.
const IMPLEMENT_PICTURES = [
  { id: 1, type: 3, vehicles: [0], work: 'seeded', draw: seedDrillPictureSk, photo: true,
    name: () => tr('Seed drill, semi-mounted (3 m, 19 rows)'),
    hint: () => tr('The headstock on the lower links, the drill turning about its pin, drawn to scale. Vehicle › Drawbar pin is the rear axle to that pin: 0.5 m behind the link balls.') },
  { id: 2, type: 0, vehicles: [0], work: 'sprayed', draw: frontSprayerPictureSk, photo: true,
    name: () => tr('Front sprayer boom (8 m) + rear tank (600 L)'),
    hint: () => tr('The boom at the working point, its tank on the rear lower links (Vehicle rear 3-point hitch), drawn to scale.') },
  { id: 3, type: 0, vehicles: [1], work: null, draw: grainHeaderPictureSk, header: true,
    name: () => tr('Grain header (reel)'),
    hint: () => tr('The cutter bar at the working point, as wide as the tool, in the colour picked below.') },
  { id: 4, type: 0, vehicles: [1], work: null, draw: maizeHeaderPictureSk, header: true,
    name: () => tr('Maize header (a row unit every 75 cm)'),
    hint: () => tr('The stalk rolls at the working point, as wide as the tool, in the colour picked below.') },
  { id: 5, type: 3, vehicles: [0], work: 'manure', draw: manureSpreaderPictureSk,
    name: () => tr('Manure spreader, one axle'),
    hint: () => tr('On the drawbar pin (Vehicle hitch), its axle Trailing hitch behind it, the beaters on the working line; spreads as wide as the tool.') },
  { id: 6, type: 3, vehicles: [0], work: 'mown', draw: mowerConditionerPictureSk,
    name: () => tr('Mower conditioner, centre pivot'),
    hint: () => tr('The swivel on the lower links (Vehicle hitch), the mower swung to the side still standing, the other side every pass. It paints the strip it cuts, on that side.') },
  { id: 7, type: 1, vehicles: [0], work: 'harrowed', draw: quickDiscHarrowPictureSk,
    name: () => tr('Quick disc harrow with roller'),
    hint: () => tr('On the rear 3-point hitch: two rows of discs at the working point, spring tines and a packer roller, as wide as the tool.') },
  { id: 8, type: 3, vehicles: [0], work: 'rolled', draw: rollerPictureSk,
    name: () => tr('Roller, semi-mounted'),
    hint: () => tr('Its pivot on a bar on the lower links (Vehicle hitch), a row of spring tines and the roller on the working line, as wide as the tool.') },
  { id: 9, type: 1, vehicles: [0, 2], work: 'ploughed', draw: reversiblePloughPictureSk,
    name: () => tr('Reversible plough, mounted (2 to 7 bodies)'),
    hint: () => tr('On the rear 3-point hitch, a body every 40 cm or so of the tool width. It turns over as each U-turn starts: the bodies throw the soil towards the land ploughed before.') },
  { id: 10, type: 3, vehicles: [0, 2], work: 'harrowed', draw: discHarrowTrailedPictureSk,
    name: () => tr('Disc harrow, trailed'),
    hint: () => tr('On the drawbar pin (Vehicle hitch): four gangs of discs in an X, its wheels between them (Trailing hitch), as wide as the tool.') },
  { id: 11, type: 1, vehicles: [0], work: 'mown', draw: rearSideMowerPictureSk,
    name: () => tr('Disc mower, rear side-mounted'),
    hint: () => tr('On the rear 3-point hitch, the cutter bar where the tool offset puts it: set the offset to the side it mows.') },
  { id: 12, type: 1, vehicles: [0], work: 'harrowed', draw: discHarrowMountedPictureSk,
    name: () => tr('Disc harrow, 3-point'),
    hint: () => tr('On the rear 3-point hitch: four gangs of discs in an X about the working point, as wide as the tool.') },
  { id: 13, type: 1, vehicles: [0], work: 'fertiliser', draw: fertiliserSpreaderPictureSk,
    name: () => tr('Fertiliser spreader, two discs'),
    hint: () => tr('On the rear 3-point hitch: the hopper and its two discs, the spread drawn as wide as the tool.') },
  { id: 14, type: 3, vehicles: [0, 2], work: 'ploughed', draw: semiMountedPloughPictureSk,
    name: () => tr('Reversible plough, semi-mounted (5 to 12 bodies)'),
    hint: () => tr('Its swivel behind the lower links (Vehicle hitch), a body every 40 cm or so of the tool width, the bodies\' middle on the working line (Trailing hitch plus Pivot distance). It turns over as each U-turn starts.') },
  { id: 15, type: 1, vehicles: [0, 2], work: 'ploughed', draw: discPloughPictureSk,
    name: () => tr('Reversible disc plough (2 to 6 discs)'),
    hint: () => tr('On the rear 3-point hitch, a disc every 30 cm or so of the tool width. It swings across as each U-turn starts: the discs throw the soil towards the land ploughed before.') },
  { id: 16, type: 1, vehicles: [0], work: 'raked', draw: rakeOneRotorPictureSk, swathSide: 'left',
    name: () => tr('Rotary rake, one rotor'),
    hint: () => tr('On the rear 3-point hitch: the rotor at the working point, as wide as the tool, the swath laid on its left behind the curtain.') },
  { id: 17, type: 3, vehicles: [0], work: 'raked', draw: rakeTwinCentrePictureSk,
    name: () => tr('Rotary rake, two rotors, centre delivery'),
    hint: () => tr('Its pin behind the lower links (Vehicle hitch): two rotors side by side on the working line, the swath between them, the chassis wheels Trailing hitch behind the pin.') },
  { id: 18, type: 3, vehicles: [0], work: 'raked', draw: rakeTwinSidePictureSk, swathSide: 'right',
    name: () => tr('Rotary rake, two rotors, side delivery'),
    hint: () => tr('Its pin behind the lower links (Vehicle hitch): two rotors one behind the other, stepping out to the right, the swath laid on the right of the rear one; their middle on the working line.') },
  { id: 19, type: 3, vehicles: [0, 2], work: 'raked', draw: rakeFourPictureSk,
    name: () => tr('Rotary rake, four rotors'),
    hint: () => tr('Its pin behind the lower links (Vehicle hitch): two rotors in front out to the edges, two behind closer in, the swath in the middle; the chassis wheels Trailing hitch behind the pin.') },
  { id: 20, type: 3, vehicles: [0], work: 'raked', draw: wheelRakePictureSk,
    name: () => tr('Finger-wheel rake (V)'),
    hint: () => tr('On the drawbar pin (Vehicle hitch): finger wheels in a V open at the front, as wide as the tool, the swath at its point; the V\'s middle on the working line.') },
  { id: 21, type: 2, vehicles: [0, 2], work: 'seeded', draw: airSeederCartBetweenPictureSk,
    name: () => tr('Air seeder, cart between'),
    hint: () => tr('The cart from the tractor\'s hitch to its axle (Tank hitch), the tine bar turning about the axle: a tine every 25 cm with its packer, the openers on the working line.') },
  { id: 22, type: 3, vehicles: [0, 2], work: 'seeded', draw: airSeederCartBehindPictureSk,
    name: () => tr('Air seeder, cart behind'),
    hint: () => tr('The tine bar on the drawbar pin (Vehicle hitch), its transport wheels at Trailing hitch, the openers on the working line; the cart follows behind the bar.') },
  { id: 23, type: 1, vehicles: [0], work: 'planted', draw: planterFrontHopperPictureSk,
    name: () => tr('Precision planter + front hopper'),
    hint: () => tr('The toolbar on the lower links, a row unit on each section (or every 75 cm), the seed on the working line; the hopper on the front linkage (Vehicle front hitch).') },
  { id: 24, type: 3, vehicles: [0, 2], work: 'planted', draw: planterTrailedPictureSk,
    name: () => tr('Precision planter, trailed'),
    hint: () => tr('On the drawbar pin (Vehicle hitch): the tanks on the centre frame, a row unit on each section (or every 75 cm), the seed on the working line.') },
  { id: 25, type: 1, vehicles: [0], work: 'harrowed', draw: powerHarrowPictureSk,
    name: () => tr('Power harrow with packer roller'),
    hint: () => tr('On the rear 3-point hitch: the rotors on the working line, as wide as the tool, the packer roller behind.') },
  { id: 26, type: 1, vehicles: [0], work: 'seeded', draw: powerHarrowDrillPictureSk,
    name: () => tr('Power harrow + seed drill'),
    hint: () => tr('On the rear 3-point hitch: the harrow, the packer roller and the hopper ahead of the coulters, the coulters on the working line.') },
  { id: 27, type: 1, vehicles: [0], work: 'sprayed', draw: mountedSprayerPictureSk,
    name: () => tr('Sprayer, rear 3-point hitch'),
    hint: () => tr('The tank on the lower links, the boom on the working line, as wide as the tool.') },
  { id: 28, type: 0, vehicles: [0], work: 'mown', draw: frontMowerPictureSk,
    name: () => tr('Disc mower, front'),
    hint: () => tr('On the front linkage (Vehicle front hitch), the cutter bar on the working line, as wide as the tool.') },
  { id: 29, type: 1, vehicles: [0], work: 'mown', draw: tripleMowerPictureSk, swaths: TRIPLE_MOWER_SWATHS,
    name: () => tr('Triple mower (front + two rear)'),
    hint: () => tr('Two mowers on the rear 3-point hitch, their cutter bars on the working line, the tool width over both; the third on the front linkage. Three swaths, one behind each mower.') },
  { id: 30, type: 1, vehicles: [0], work: 'tedded', draw: tedderPictureSk,
    name: () => tr('Tedder'),
    hint: () => tr('On the rear 3-point hitch: a rotor every 1.3 m or so of the tool width, on the working line.') },
  { id: 31, type: 1, vehicles: [0], work: 'subsoiled', draw: subsoilerPictureSk,
    name: () => tr('Subsoiler with packer roller'),
    hint: () => tr('On the rear 3-point hitch: a leg every 60 cm or so of the tool width, the points on the working line, the roller behind.') },
];

