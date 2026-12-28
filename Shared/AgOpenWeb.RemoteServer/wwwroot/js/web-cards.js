// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// Web cards.

// ---- Web cards ----
// Add-ons' own web pages in cards (Plans/ADD_ON_CARDS_PLAN.md), apart from the VT cards. The
// bookmarks (name + URL) are the host's, the same on every browser; which cards are open, their
// page, size and place, and each page's zoom, are this browser's (localStorage). {host} in a URL
// is the AgOpenWeb host as this browser reaches it. The page loads from the add-on itself, on its
// own origin. A browser without control sees the page under a cover that takes the taps (#397).
const WebCards = (() => {
  const tpl = document.getElementById('web-card-tpl'), navBtn = document.getElementById('ln-web');
  const SIZES = [[480, 320], [640, 420], [800, 520], [1000, 640]], MAX = 4, KEY = 'web.cards';
  // Page zoom, per page (URL): the page is laid out in a frame 1/zoom the card's size and scaled
  // to fit, so it shows more (below 100) or bigger (above) with nothing done by the add-on.
  const ZOOMS = [67, 80, 100, 125, 150], ZKEY = 'web.zoom';
  let bookmarks = [], cards = [], shown = false, zooms = {};
  // The zooms as this browser keeps them: read again before one is changed, so a zoom changed in another tab
  // is not written over (Sourcery on fork #41). Kept as they were when the browser cannot read them.
  function readZooms() {
    try {
      const z = JSON.parse(localStorage.getItem(ZKEY) || '{}');
      return z && typeof z === 'object' ? z : {};
    } catch (_) { return zooms; }
  }
  zooms = readZooms();
  const zoomOf = url => (ZOOMS.includes(zooms[url]) ? zooms[url] : 100);
  // Whether CSS zoom on a frame reaches its page (Chromium: the page's devicePixelRatio follows
  // it). Then the frame is zoomed rather than scaled, so the page's own pop-ups (a <select>'s list)
  // open at the control: a scaled frame from another site opened them off the card. Asked once,
  // of a hidden blank frame, after a layout (the zoom reaches it there).
  let zoomReaches = null;
  function zoomReachesPage() {
    if (zoomReaches !== null) return zoomReaches;
    zoomReaches = false;
    try {
      const f = document.createElement('iframe');
      f.style.cssText = 'position: fixed; left: 0; top: 0; width: 10px; height: 10px; border: 0; visibility: hidden; zoom: 0.5';
      document.body.appendChild(f);
      f.getBoundingClientRect();
      zoomReaches = Math.abs(f.contentWindow.devicePixelRatio - window.devicePixelRatio / 2) < 0.01;
      f.remove();
    } catch (_) {}
    return zoomReaches;
  }

  const resolve = url => url.split('{host}').join(location.hostname);
  function save() {
    try {
      localStorage.setItem(KEY, JSON.stringify({ shown, cards: cards.map(c => c.state) }));
    } catch (_) {}
  }

  function makeCard(state) {
    const card = tpl.content.firstElementChild.cloneNode(true);
    const n = cards.length;
    card.style.top = state.y != null ? state.y + 'px' : 'calc(' + (70 + n * 36) + 'px + var(--sat))';
    card.style.left = state.x != null ? state.x + 'px' : 'calc(' + (80 + n * 36) + 'px + var(--sal))';
    tpl.parentNode.insertBefore(card, tpl);
    wireCardDrag(card);
    raiseCard(card);
    const q = s => card.querySelector(s);
    const pick = q('.web-pick'), frame = q('iframe'), cover = q('.web-cover'), msg = q('.web-msg'), editEl = q('.web-edit');
    const zoomBtn = q('.web-zoom'), body = q('.web-body');
    const c = { card, state, editing: false, editIx: null };
    const applySize = () => {
      const [w, h] = SIZES[state.size] || SIZES[1];
      card.style.setProperty('--ww', w + 'px'); card.style.setProperty('--wh', h + 'px');
    };
    applySize();
    // In the card pane the page fills the card's share of it.
    c.pc = CardPane.track(card, {
      name: () => (state.url && pick.selectedOptions[0] ? pick.selectedOptions[0].textContent : tr('Web')),
      isOpen: () => cards.includes(c),
      fit(w, h) {
        if (w == null) { applySize(); return; }
        // The width first: the header and the hint wrap by it (fork), so their heights are read after it.
        card.style.setProperty('--ww', Math.floor(w - 2) + 'px');
        const hdr = card.querySelector('.chart-hdr').offsetHeight || 30;
        const hint = card.querySelector('.web-hint').offsetHeight;
        card.style.setProperty('--wh', Math.floor(h - hdr - hint - 2) + 'px');
      },
    });

    // The page's zoom alone: a tap on the zoom redraws only this in every card.
    c.applyZoom = () => {
      const z = zoomOf(state.url);
      zoomBtn.style.display = state.url ? '' : 'none';
      zoomBtn.textContent = z + '%';
      body.classList.toggle('zoomed', z !== 100);
      body.classList.toggle('zoom-css', z !== 100 && zoomReachesPage());
      body.style.setProperty('--wz', String(z / 100));
    };
    c.render = () => {
      // The picker: the bookmarks, the card's page chosen.
      const opts = [['', tr('Choose a page')]].concat(bookmarks.map(b => [b.url, b.name]));
      const sig = JSON.stringify(opts);
      if (pick.dataset.sig !== sig) {
        pick.dataset.sig = sig; pick.innerHTML = '';
        for (const [v, t] of opts) { const o = document.createElement('option'); o.value = v; o.textContent = t; pick.appendChild(o); }
      }
      pick.value = bookmarks.some(b => b.url === state.url) ? state.url : '';
      const src = state.url ? resolve(state.url) : '';
      if (frame.dataset.src !== src) { frame.dataset.src = src; frame.src = src || 'about:blank'; }
      msg.textContent = !bookmarks.length ? tr('No pages yet. Add one with ⚙.') : tr('Choose a page above.');
      msg.style.display = state.url ? 'none' : '';
      cover.classList.toggle('show', !iHoldControl);
      q('.web-add').style.display = cards.length < MAX ? '' : 'none';
      q('.web-ext').style.display = state.url ? '' : 'none';
      c.applyZoom();
      q('.web-hint').hidden = !state.url;
      if (c.editing && !iHoldControl) c.editing = false;
      editEl.classList.toggle('show', c.editing);
      if (c.editing) renderEdit(c, editEl);
    };

    pick.addEventListener('change', () => { state.url = pick.value; save(); c.render(); CardPane.renamed(); });
    // Another card, a little below and right of this one, so both headers can be reached. It
    // opens on top: the event stops here, or this card's header and card handlers would raise
    // this card back over it.
    q('.web-add').addEventListener('pointerdown', e => {
      e.preventDefault(); e.stopPropagation();
      const r = zoomRect(card);
      add({ url: '', size: state.size, x: r.left / uiZoom + 36, y: r.top / uiZoom + 36 });
    });
    q('.web-ext').addEventListener('pointerdown', e => { e.preventDefault(); if (state.url) window.open(resolve(state.url), '_blank'); });
    // The page's zoom, the next step each tap; any other card on the same page follows. Only the zoom is
    // redrawn: rendered whole, a card's bookmark editor lost what was typed in it (Sourcery on fork #41).
    zoomBtn.addEventListener('pointerdown', e => {
      e.preventDefault();
      if (!state.url) return;
      zooms = readZooms();
      const z = ZOOMS[(ZOOMS.indexOf(zoomOf(state.url)) + 1) % ZOOMS.length];
      if (z === 100) delete zooms[state.url]; else zooms[state.url] = z;
      try { localStorage.setItem(ZKEY, JSON.stringify(zooms)); } catch (_) {}
      for (const x of cards) x.applyZoom();
    });
    q('.web-size').addEventListener('pointerdown', e => {
      e.preventDefault(); state.size = ((state.size | 0) + 1) % SIZES.length; applySize(); save();
    });
    q('.web-gear').addEventListener('pointerdown', e => {
      e.preventDefault();
      if (!iHoldControl) return; // the bookmarks change for every browser
      c.editing = !c.editing; c.editIx = null; c.render();
    });
    q('.web-x').addEventListener('pointerdown', e => {
      e.preventDefault();
      card.remove(); cards = cards.filter(x => x !== c);
      CardPane.untrack(c.pc);
      if (!cards.length) shown = false;
      save(); render();
    });
    // Where the card was dragged to (wireCardDrag sets left/top in the card's own pixels).
    q('.chart-hdr').addEventListener('pointerup', () => {
      const x = parseFloat(card.style.left), y = parseFloat(card.style.top);
      if (Number.isFinite(x) && Number.isFinite(y) && (x !== state.x || y !== state.y)) { state.x = x; state.y = y; save(); }
    });
    return c;
  }

  // The bookmark editor over the card's page: the list, and a form for a new or changed one.
  function renderEdit(c, el) {
    el.innerHTML = '';
    const btn = (text, fn) => {
      const b = document.createElement('button'); b.textContent = text;
      b.addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); fn(); });
      return b;
    };
    bookmarks.forEach((b, i) => {
      const row = document.createElement('div'); row.className = 'web-row';
      const t = document.createElement('span'); t.textContent = b.name + ' ';
      const u = document.createElement('small'); u.textContent = b.url; t.appendChild(u);
      row.append(t,
        btn(tr('Edit'), () => { c.editIx = i; c.render(); }),
        btn(tr('Delete'), () => showConfirm(tr('Delete Bookmark'), tr('Delete "{name}"?', { name: b.name }),
          () => transport.send('webcard.delete|' + i))));
      el.appendChild(row);
    });
    const editing = c.editIx != null ? bookmarks[c.editIx] : null;
    const name = document.createElement('input'); name.placeholder = tr('Name'); name.maxLength = 40;
    const url = document.createElement('input'); url.placeholder = 'http://{host}/'; url.maxLength = 500;
    url.autocapitalize = 'off'; url.spellcheck = false; url.setAttribute('translate', 'no');
    if (editing) { name.value = editing.name; url.value = editing.url; }
    const sub = document.createElement('div'); sub.className = 'web-sub';
    sub.textContent = tr('{host} is this AgOpenWeb\'s own address, for an add-on on the same computer.');
    const row = document.createElement('div'); row.className = 'web-row';
    row.append(
      btn(editing ? tr('Save') : tr('Add'), () => {
        if (!name.value.trim() || !url.value.trim()) return;
        transport.send('webcard.save|' + (editing ? c.editIx : -1) + '\t' + name.value.trim().replace(/\t/g, ' ') + '\t' + url.value.trim());
        c.editIx = null; name.value = ''; url.value = '';
        document.activeElement?.blur(); // the list redraws when the host sends it back
      }),
      btn(editing ? tr('Cancel') : tr('Done'), () => { if (editing) c.editIx = null; else c.editing = false; c.render(); }));
    el.append(name, url, sub, row);
    renderSearch(el, btn);
  }

  // "Search the network": the host first asks the network for the pages that announce themselves
  // (mDNS, about a second: they are listed while the search goes on), then asks every address of its
  // own networks for a page and reads its title; each page found can be added as a bookmark with one
  // tap. The host's last search: status '' (none yet), 'searching', 'done' or 'partial' (a half of it
  // failed, its log says why), and the pages found so far.
  let scan = { seq: 0, status: '', networks: '', pages: [] };
  const BOOKMARKS_MAX = 20, NAME_MAX = 40;   // the host's WebCardBookmarks.MaxCount and MaxName
  // A URL to compare: no final slash, its scheme and server in lower case and its path as written (a server
  // may tell /A from /a; Sourcery on fork #49).
  const bare = u => u.trim().replace(/\/+$/, '').replace(/^[a-z][a-z0-9+.-]*:\/\/[^/]*/i, m => m.toLowerCase());
  // The pages being added from the search, by address, with when the Add was tapped: its button stays off
  // until the bookmarks come back with it, so a second tap before then does not add it twice (Sourcery on
  // fork #45); after 5 s it is on again (the host refused it, and said why).
  const adding = new Map();
  // What a page the search found offers: 'added' (a bookmark already), 'adding', 'full' (as many bookmarks
  // as the host keeps: one must go first; Sourcery on fork #45) or 'add'.
  function searchAddState(url, now) {
    const k = bare(url);
    if (bookmarks.some(b => bare(b.url) === k)) return 'added';
    if ((adding.has(k) ? adding.get(k) : -Infinity) > now - 5000) return 'adding';
    return bookmarks.length >= BOOKMARKS_MAX ? 'full' : 'add';
  }
  function renderSearch(el, btn) {
    const searching = scan.status === 'searching', partial = scan.status === 'partial';
    const done = scan.status === 'done' || partial;
    const nets = scan.networks;
    const head = document.createElement('div'); head.className = 'web-row web-search';
    const note = document.createElement('span');
    note.textContent = searching ? tr('Searching {nets}…', { nets })
      : !done ? tr('Find the pages of the modules on this network.')
      : partial ? (scan.pages.length ? tr('The search did not finish. Found so far:') : tr('The search did not finish. Try again.'))
      : scan.pages.length ? (nets ? tr('Found on {nets}:', { nets }) : tr('Found:'))
      : !nets ? tr('No network to search.')
      : tr('No pages found on {nets}.', { nets });
    const go = btn(searching ? tr('Searching…') : tr('Search the network'), () => {
      if (scan.status === 'searching') return;
      document.activeElement?.blur(); // the editor redraws with the answer only while nothing in it has focus
      transport.send('webcard.scan');
    });
    go.disabled = searching;
    head.append(note, go);
    el.appendChild(head);
    if (!done && !searching) return;
    if (bookmarks.length >= BOOKMARKS_MAX && scan.pages.some(p => searchAddState(p.url, Date.now()) === 'full')) {
      const full = document.createElement('div'); full.className = 'web-sub';
      full.textContent = tr('{n} pages at most: delete one to add another.', { n: BOOKMARKS_MAX });
      el.appendChild(full);
    }
    for (const p of scan.pages) {
      const addr = resolve(p.url).replace(/^https?:\/\//, '').replace(/\/$/, '');
      // A page with no title is named by its address, cut to a bookmark name's length: a long host name
      // was refused by the host (Sourcery on fork #45).
      const name = (p.title || addr).slice(0, NAME_MAX).trim();
      const row = document.createElement('div'); row.className = 'web-row';
      const t = document.createElement('span'); t.textContent = name + ' ';
      const u = document.createElement('small'); u.textContent = p.url; t.appendChild(u);
      const st = searchAddState(p.url, Date.now());
      const b = btn(st === 'added' ? tr('Added') : st === 'adding' ? tr('Adding…') : tr('Add'), () => {
        if (searchAddState(p.url, Date.now()) !== 'add') return;
        adding.set(bare(p.url), Date.now());
        b.disabled = true; b.textContent = tr('Adding…');
        transport.send('webcard.save|-1\t' + name.replace(/\t/g, ' ') + '\t' + p.url);
      });
      b.disabled = st !== 'add';
      row.append(t, b);
      el.appendChild(row);
    }
  }

  function add(state) {
    if (cards.length >= MAX) return;
    const c = makeCard(state);
    cards.push(c); shown = true;
    save(); render();
    CardPane.shown(c.pc, true);
  }

  function render() {
    navBtn.classList.toggle('active', shown && cards.length > 0);
    for (const c of cards) c.render();
  }

  // A zoom changed in another tab of this browser: this one follows (Sourcery on fork #41).
  window.addEventListener('storage', e => {
    if (e.key !== ZKEY) return;
    zooms = readZooms();
    for (const c of cards) c.applyZoom();
  });

  function setBookmarks(list, found) {
    bookmarks = list;
    if (found) scan = found;
    // An editor open on a bookmark that moved or went: back to the list.
    for (const c of cards) if (c.editIx != null && c.editIx >= list.length) c.editIx = null;
    for (const c of cards) if (!c.editing || document.activeElement?.closest('.web-edit') !== c.card.querySelector('.web-edit')) c.render();
    CardPane.renamed(); // the tabs show the pages' names
  }

  // The nav button: hides every web card when any is open, else brings back the last ones.
  navBtn.addEventListener('pointerdown', e => {
    e.preventDefault(); e.stopPropagation();
    if (shown && cards.length) {
      shown = false;
      save(); // kept for the next tap
      for (const c of cards) { c.card.remove(); CardPane.untrack(c.pc); }
      cards = [];
      render();
      return;
    }
    let last = [];
    try { last = (JSON.parse(localStorage.getItem(KEY) || '{}').cards) || []; } catch (_) {}
    if (!last.length) last = [{ url: '', size: 1 }];
    for (const s of last.slice(0, MAX)) add(s);
  });

  // Cards that were open when this browser last left, once the host says it runs web cards
  // (the Hello frame: they can be switched off, and then none open).
  let restored = false;
  function enable() {
    if (restored) return;
    restored = true;
    try {
      const st = JSON.parse(localStorage.getItem(KEY) || '{}');
      if (st.shown) for (const s of (st.cards || []).slice(0, MAX)) add(s);
    } catch (_) {}
  }

  // Web cards switched off on the Fork Extras page (fork only): the open cards are closed, their pages unloaded, and
  // the list of those open is left as this browser saved it, so they come back when web cards are switched on again.
  function disable() {
    for (const c of cards) { c.card.remove(); CardPane.untrack(c.pc); }
    cards = [];
    restored = false;
    render();
  }

  return { setBookmarks, render, enable, disable };
})();
