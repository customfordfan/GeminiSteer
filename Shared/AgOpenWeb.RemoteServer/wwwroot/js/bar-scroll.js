// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// A finger that drags the left, right or bottom bar to scroll it presses none of its buttons.

// The bars' buttons act as they are touched (pointerdown), so on a bar longer than the screen the finger that came to
// scroll it switched the U-turns or a section master under it. On such a bar a touch waits: lifted where it came down it
// is the press, given to the button then; moved, it is the scroll. A bar that fits the screen acts at once, as does a
// mouse, and AutoSteer that is on always goes off at once.
const BAR_DRAG_PX = 10;
function barScrolls(bar) { return bar.scrollHeight > bar.clientHeight + 1 || bar.scrollWidth > bar.clientWidth + 1; }
for (const bar of [document.getElementById('leftnav'), document.getElementById('rightnav'), document.querySelector('#bottomnav .bn-bar')]) {
  let touch = null; // the touch waiting: { id, x, y, target }
  bar.addEventListener('pointerdown', e => {
    if (!e.isTrusted || e.pointerType === 'mouse' || !barScrolls(bar) || (tick?.op?.autoSteer && e.target.closest('#rn-steer'))) return;
    e.stopImmediatePropagation(); // to the bar's buttons, and to the map
    touch = touch ? null : { id: e.pointerId, x: e.clientX, y: e.clientY, target: e.target }; // two fingers press nothing
  }, true);
  bar.addEventListener('pointermove', e => {
    if (touch && e.pointerId === touch.id && Math.hypot(e.clientX - touch.x, e.clientY - touch.y) > BAR_DRAG_PX) touch = null;
  }, true);
  bar.addEventListener('pointercancel', () => { touch = null; }, true); // the browser took it for a scroll
  bar.addEventListener('pointerup', e => {
    const t = touch; touch = null;
    if (!t || e.pointerId !== t.id) return;
    t.target.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true, composed: true,
      pointerId: t.id, pointerType: e.pointerType, isPrimary: e.isPrimary, clientX: t.x, clientY: t.y }));
  }, true);
}
