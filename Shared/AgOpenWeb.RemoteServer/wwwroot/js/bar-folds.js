// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The left, right and bottom bars folded away, one by one, on a screen smaller than the app is laid out for.

// The screen the app is laid out for, in CSS pixels (Docs/WEB_CLIENT.md, "The screen it is made for"). The device's
// screen is asked, not the window, so a browser's own bars or a window made smaller do not make a tablet a small screen;
// a device's scaling may round a few pixels off.
const DESIGN_SCREEN_LONG = 1280, DESIGN_SCREEN_SHORT = 800, DESIGN_SCREEN_ROUNDING = 8;
function isSmallScreen(w, h) {
  return Math.max(w, h) < DESIGN_SCREEN_LONG - DESIGN_SCREEN_ROUNDING
    || Math.min(w, h) < DESIGN_SCREEN_SHORT - DESIGN_SCREEN_ROUNDING;
}
// Only the view changes, so it needs no control. Kept in this browser (localStorage), shared by no other screen. On a
// screen of the design's size or larger the buttons are not shown and every bar is, whatever was kept.
// The right bar folded keeps its AutoSteer button (css/map-side.css): what stops the machine stays on the screen.
const BAR_FOLD_KEY = 'barFolded.';
const barFolds = { left: false, right: false, bottom: false };
for (const bar in barFolds) try { barFolds[bar] = localStorage.getItem(BAR_FOLD_KEY + bar) === '1'; } catch (_) {}
function setBarFolded(bar, folded) {
  barFolds[bar] = !!folded;
  try { localStorage.setItem(BAR_FOLD_KEY + bar, folded ? '1' : '0'); } catch (_) {}
  // A menu of the bottom bar left open would hang over the map with its button gone.
  if (folded && bar === 'bottom') {
    bnFlags.classList.remove('open');
    document.getElementById('bn-flags').classList.remove('menuopen');
    abFlyoutClose();
  }
  applyBarFolds();
}
function applyBarFolds() {
  const small = isSmallScreen(screen.width, screen.height);
  document.body.classList.toggle('small-screen', small);
  for (const b of document.querySelectorAll('.bar-fold')) {
    const folded = barFolds[b.dataset.fold];
    document.body.classList.toggle('fold-' + b.dataset.fold, small && folded);
    const t = folded ? tr('Show this bar') : tr('Hide this bar');
    b.title = t; b.setAttribute('aria-label', t);
  }
}
for (const b of document.querySelectorAll('.bar-fold'))
  b.addEventListener('pointerdown', e => {
    e.preventDefault(); e.stopPropagation(); // don't pan the map
    setBarFolded(b.dataset.fold, !barFolds[b.dataset.fold]);
  });
addEventListener('resize', applyBarFolds);
applyBarFolds();
