// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// TEMPORARY (Docs/TEMPORARY_TUNING.md): the tuning page and the live feed's settings, for the first field drives of
// steering for the implement. Delete this file with the rest.
(function () {
  const $ = id => document.getElementById(id);
  const panel = $('tt-panel');
  let timer = null, shape = '', status = null;

  const press = (id, fn) => $(id).addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); fn(); });
  panel.addEventListener('pointerdown', e => e.stopPropagation()); // keep the map from panning
  panel.addEventListener('keydown', e => e.stopPropagation());     // typing is not a hotkey

  press('tt-open', () => { panel.hidden = false; shape = ''; refresh(); timer = setInterval(refresh, 1000); });
  press('tt-close', () => { panel.hidden = true; clearInterval(timer); });
  press('tt-reset', () => showConfirm(tr('Put all numbers back'), tr('Put all the tuning numbers back to the built-in values?'),
    () => transport.send('tuning.reset')));
  press('tt-feed', () => transport.send('tuning.feed|' + (status && status.feed.on ? '0' : '1')));
  press('tt-save', () => {
    fetch('/tuning/place?client=' + encodeURIComponent(myClientId || ''),
      { method: 'POST', body: $('tt-repo').value + '\n' + $('tt-key').value })
      .then(() => { $('tt-key').value = ''; refresh(); });
  });

  function refresh() {
    fetch('/tuning/status', { cache: 'no-store' }).then(r => r.json()).then(render).catch(() => {});
  }

  function step(n, way) {
    const v = Math.min(n.max, Math.max(n.min, Math.round((n.value + way * n.step) * 1e4) / 1e4));
    if (v !== n.value) transport.send('tuning.set|' + n.key + ':' + v);
    setTimeout(refresh, 200);
  }

  function build(numbers) {
    const list = $('tt-numbers');
    list.replaceChildren();
    let group = '';
    numbers.forEach((n, i) => {
      if (n.group !== group) {
        group = n.group;
        const h = document.createElement('div');
        h.className = 'tt-group';
        h.textContent = tr(group);
        list.appendChild(h);
      }
      const row = document.createElement('div');
      row.className = 'tt-row';
      const words = document.createElement('div');
      words.className = 'tt-words';
      const name = document.createElement('b');
      name.textContent = (i + 1) + '. ' + tr(n.name);
      const help = document.createElement('div');
      help.className = 'sa-hint';
      help.textContent = tr(n.help);
      const usual = document.createElement('div');
      usual.className = 'sa-hint';
      usual.textContent = tr('Usual {usual}, from {min} to {max} {unit}', { usual: n.usual, min: n.min, max: n.max, unit: n.unit });
      words.append(name, help, usual);
      const down = document.createElement('button');
      const value = document.createElement('span');
      const up = document.createElement('button');
      down.className = up.className = 'cfg-act tt-step';
      down.textContent = '−';
      up.textContent = '+';
      value.className = 'tt-value';
      value.id = 'tt-v-' + n.key;
      down.addEventListener('pointerdown', e => { e.preventDefault(); step(status.numbers[i], -1); });
      up.addEventListener('pointerdown', e => { e.preventDefault(); step(status.numbers[i], 1); });
      row.append(words, down, value, up);
      list.appendChild(row);
    });
  }

  function render(s) {
    if (!s || !s.numbers) return;
    status = s;
    const now = s.numbers.map(n => n.key).join();
    if (now !== shape) { shape = now; build(s.numbers); $('tt-repo').value = s.feed.repo; }
    for (const n of s.numbers) {
      const v = $('tt-v-' + n.key);
      v.textContent = n.value + ' ' + n.unit;
      v.classList.toggle('changed', n.value !== n.usual);
    }
    const f = s.feed;
    $('tt-key').placeholder = f.hasKey ? tr('saved') : '';
    $('tt-feed').textContent = f.on ? tr('Stop sending') : tr('Start sending');
    $('tt-feedstatus').textContent = !f.on ? tr('Not sending')
      : f.problem ? tr('Not sent: {why}. {n} lines waiting.', { why: f.problem, n: f.waiting })
        : f.sent ? tr('Sending. Last sent at {time}.', { time: new Date(f.sent).toLocaleTimeString() })
          : tr('Sending starts in a few seconds.');
  }
})();
