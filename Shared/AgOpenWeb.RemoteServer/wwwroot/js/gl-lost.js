// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The map's graphics surface taken away (fork only). The map, the coverage and the lines are painted on a WebGL
// surface of the graphics card; the driver or Windows can take it away (a driver reset, a display change, memory
// short), and then everything painted on it is gone: a dark map with only the page's own text (the A and B
// letters, the buttons) left, and nothing in the page ever made it again (a tester's tractor, 17 Dec 2026: the
// coverage was safe in the host and came back at once on a restart). Every image the map holds belongs to the lost
// surface, so the page loads itself again: the host then sends the field, the lines and the coverage afresh.
// The host's log says it (diag.page) so a bug report shows how often it happens. A page that loses the surface
// again and again does not reload for ever: GlLost.MAX_RELOADS in GlLost.WINDOW_MS, then it only says so.
const GlLost = (() => {
  const MAX_RELOADS = 3, WINDOW_MS = 120000, KEY = 'agopenweb.glLostReloads', WAIT_MS = 1000;
  // env: { reload(), say(text), storage (sessionStorage-like), now(), later(fn, ms) }
  function watch(canvas, env) {
    let pending = false;
    function recent() {
      let list = [];
      try { list = JSON.parse(env.storage.getItem(KEY) || '[]'); } catch (e) { list = []; }
      const t = env.now();
      return list.filter(x => typeof x === 'number' && t - x >= 0 && t - x < WINDOW_MS);
    }
    function lost(ev) {
      // Not preventing the default would keep the surface lost for good; prevented, the browser may restore it.
      if (ev && ev.preventDefault) ev.preventDefault();
      if (pending) return;
      const list = recent();
      if (list.length >= MAX_RELOADS) {
        env.say(`the map's graphics surface was lost again (${list.length} times in ${WINDOW_MS / 1000} s): the page does not load itself again`);
        return;
      }
      pending = true;
      list.push(env.now());
      try { env.storage.setItem(KEY, JSON.stringify(list)); } catch (e) { /* no storage: it still reloads once per loss */ }
      env.say("the map's graphics surface was lost (the graphics driver or the display reset): the page loads itself again");
      env.later(() => env.reload(), WAIT_MS); // the line above reaches the host's log first
    }
    canvas.addEventListener('webglcontextlost', lost, false);
    return { lost };
  }
  return { watch, MAX_RELOADS, WINDOW_MS };
})();
if (typeof ckcv !== 'undefined' && typeof transport !== 'undefined' && typeof sessionStorage !== 'undefined') {
  GlLost.watch(ckcv, {
    reload: () => location.reload(),
    say: text => { try { transport.send('diag.page|' + text); } catch (e) { /* link down: the reload still happens */ } },
    storage: sessionStorage, now: () => Date.now(), later: (fn, ms) => setTimeout(fn, ms),
  });
}
