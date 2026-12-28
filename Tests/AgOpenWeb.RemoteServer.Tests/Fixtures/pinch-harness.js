// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Runs js/map-input.js in node with a pretend page and fingers; prints one PASS or FAIL line per check.
// Usage: node pinch-harness.js <path to map-input.js>
const vm = require('vm'), fs = require('fs');
const src = fs.readFileSync(process.argv[2], 'utf8');
const handlers = {};
const ctx = {
  addEventListener: (t, f, o) => { (handlers[t] ||= []).push({ f, capture: o === true || (o && o.capture) }); },
  document: { body: {}, getElementById: () => ({ classList: { remove() {}, add() {}, toggle() {} }, addEventListener() {} }), addEventListener() {} },
  getComputedStyle: () => ({ overflowY: 'visible' }),
  Date, Math, performance: { now: () => 0 },
  pxPerM: 10, mapRotation: 0, cameraMode: 1, editSession: null, editDragIdx: -1, mapL: 0, mapTap: null,
  iHoldControl: true, transport: { send() {} }, showToast() {}, tr: s => s, config: null, statusBar: null,
  renderPose: () => null, w2s: () => null, s2w: () => null, boundaryMenuTap: () => false, editHitTest: () => -1,
  camE: 0, camN: 0, _cosRR: 1, _sinRR: 0, abFlow: null, abLabelEl: null, updateAbCursorLabel() {},
};
vm.createContext(ctx);
vm.runInContext(src, ctx);
function fire(type, e) {
  e = Object.assign({ preventDefault() {}, stopPropagation() {}, stopImmediatePropagation() {}, target: { id: 'ck', closest: () => null }, timeStamp: 1, buttons: 1, pointerType: 'touch' }, e);
  const hs = handlers[type] || [];
  for (const h of hs.filter(h => h.capture)) h.f(e);
  for (const h of hs.filter(h => !h.capture)) h.f(e);
}
const get = n => vm.runInContext(n, ctx);
const set = (n, v) => vm.runInContext(`${n} = ${v}`, ctx);
const results = [];
const ok = (name, cond, extra = '') => { results.push((cond ? 'PASS ' : 'FAIL ') + name + ' ' + extra); if (!cond) process.exitCode = 1; };
const down = (id, x, y) => fire('pointerdown', { pointerId: id, clientX: x, clientY: y });
const move = (id, x, y) => fire('pointermove', { pointerId: id, clientX: x, clientY: y });
const up = (id, x, y) => fire('pointerup', { pointerId: id, clientX: x, clientY: y });

// 1. spread fingers: zoom in by the ratio
down(1, 400, 300); down(2, 500, 300);
move(2, 600, 300);                       // distance 100 -> 200
ok('spreading zooms in x2', Math.abs(get('pxPerM') - 20) < 1e-9, get('pxPerM'));
ok('pure pinch keeps follow mode', get('cameraMode') === 1);
ok('pure pinch keeps rotation', get('mapRotation') === 0);
move(2, 450, 300);                       // distance 50
ok('pinching in zooms out x0.5', Math.abs(get('pxPerM') - 5) < 1e-9, get('pxPerM'));
up(2, 450, 300); up(1, 400, 300);
// 2. clamp
set('pxPerM', 10);
down(1, 400, 300); down(2, 440, 300); move(2, 1400, 300);
ok('zoom is clamped at 200', get('pxPerM') === 200, get('pxPerM'));
move(2, 421, 300);
ok('zoom is clamped at 0.2 min', get('pxPerM') >= 0.2);
up(1, 0, 0); up(2, 0, 0);
// 3. twist: 90 degrees clockwise on screen
set('pxPerM', 10); set('cameraMode', 1); set('mapRotation', 0);
down(1, 400, 300); down(2, 500, 300);
move(2, 400, 400);                       // finger 2 now straight below finger 1: +90 deg (clockwise on screen)
ok('twist enters free mode', get('cameraMode') === 2);
const dead = 8 * Math.PI / 180;
ok('twist turns the map the way the fingers turn (minus the dead zone)', Math.abs(get('mapRotation') - (Math.PI / 2 - dead)) < 1e-9, get('mapRotation'));
ok('twist alone leaves zoom', Math.abs(get('pxPerM') - 10) < 1e-9);
up(1, 0, 0); up(2, 0, 0);
// 4. small wobble is not a twist
set('cameraMode', 1); set('mapRotation', 0);
down(1, 400, 300); down(2, 500, 300); move(2, 500, 310);   // ~5.7 deg
ok('a small wobble does not turn the map', get('mapRotation') === 0 && get('cameraMode') === 1);
up(1, 0, 0); up(2, 0, 0);
// 5. a turn past half a turn goes on
set('cameraMode', 1); set('mapRotation', 0);
down(1, 400, 300); down(2, 500, 300);
const R = 100; let a = 0;
for (let i = 1; i <= 24; i++) { a = i * 10 * Math.PI / 180 * 1.0; move(2, 400 + R * Math.cos(a), 300 + R * Math.sin(a)); }
ok('a 240 degree twist is 240, not -120', Math.abs(get('mapRotation') - (a - dead)) < 1e-6, get('mapRotation'));
up(1, 0, 0); up(2, 0, 0);
// 6. the one-finger pan still works, and a two-finger gesture is no tap/pan
set('cameraMode', 1);
down(1, 100, 100); move(1, 160, 100); move(1, 200, 100);
ok('one finger still pans', get('cameraMode') === 2 && get('camE') !== 0, get('camE'));
up(1, 200, 100);
set('camE', 0); set('camN', 0); set('cameraMode', 1);
down(1, 100, 100); down(2, 200, 100); move(1, 50, 100);
ok('two fingers do not pan', get('camE') === 0 && get('camN') === 0, get('camE'));
up(2, 200, 100); move(1, 20, 100); 
ok('the finger left does not pan', get('camE') === 0);
up(1, 20, 100);
// 7. a mouse never pinches
set('pxPerM', 10);
down(1, 100, 100); fire('pointerdown', { pointerId: 9, pointerType: 'mouse', clientX: 200, clientY: 100 }); fire('pointermove', { pointerId: 9, pointerType: 'mouse', clientX: 400, clientY: 100 });
ok('a mouse does not pinch', get('pxPerM') === 10);
fire('pointerup', { pointerId: 9, pointerType: 'mouse' }); up(1, 100, 100);
// 8. next gesture starts fresh from the new zoom
set('pxPerM', 10);
down(1, 400, 300); down(2, 500, 300); move(2, 600, 300); up(2, 600, 300); up(1, 400, 300);
down(1, 400, 300); down(2, 500, 300); move(2, 600, 300);
ok('a second pinch starts from the zoom it found', Math.abs(get('pxPerM') - 40) < 1e-9, get('pxPerM'));
console.log(results.join('\n'));
