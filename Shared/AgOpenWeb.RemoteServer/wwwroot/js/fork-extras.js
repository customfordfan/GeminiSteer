// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The Fork Extras page (app menu): the fork's extras switched on or off on this computer (fork only).

// Each extra the host can switch off: its bit and key (ForkExtra and ForkExtras.All in AgOpenWeb.Models, the same
// ones), what the fork does with it on, and what the app does with it off: the official app's way at that point.
// The host keeps the choice in AppSettings and sends the extras switched off at the end of the Config frame
// (config.forkExtrasOff); each extra asks extraOn() at its one door. The page shows them in groups (FX_GROUPS).
// 536870912 and 1073741824 are free: the official app took those two extras (#1107, #1110) and does them always.
const FX = { VT: 1, WEB_CARDS: 2, AGSHARE: 4, FIELD_CARD: 8, RATE: 16, FIELD_LEFT: 32, GO_AROUND_SLOW: 64, KMH: 128, UTURN_SLOW: 256,
  FRONT_BENDS: 512, SIDE_STEP: 1024, TIME_LAPSE: 2048, SKIP_PER_FIELD: 4096, DIAG_LINE: 8192,
  OBSTACLES: 16384, UTURN_EXTRAS: 32768, FIELD_TOOLS: 65536,
  STEER_TESTS: 131072, MAP_DRAWINGS: 262144, BUG_REPORT: 524288, SIM_BUTTON: 1048576,
  CAMERA_PAD: 2097152, BAR_BUTTONS: 4194304, PER_IMPLEMENT: 8388608, FIELD_CARD_LOOK: 16777216,
  UTURN_PLANNER: 33554432, DAY_LOGS: 67108864, STEER_TRIM: 134217728, XTE_FILTER: 268435456,
  STEER_RESPONSE_COLOURS: 2147483648 };
// The page's groups, in the page's order, each folded until it is tapped (all folded when the page is opened from the
// menu). Every extra's row names its group, and the rows of a group come together, in this order: ForkExtras.All
// lists the extras in the same order (ForkExtrasPageTests). A new extra goes in the group it belongs to.
const FX_GROUPS = [
  { id: 'steering', name: tr('Steering') },
  { id: 'uTurns', name: tr('U-turns') },
  { id: 'field', name: tr('Field, headland and obstacles') },
  { id: 'fieldCard', name: tr('Field card') },
  { id: 'map', name: tr('Map and screen') },
  { id: 'simulator', name: tr('Simulator') },
  { id: 'reports', name: tr('Bug reports, logs and diagnostics') },
  { id: 'cards', name: tr('Cards and AgShare (off in the official app)') },
];
const FORK_EXTRAS = [
  { key: 'frontBends', bit: FX.FRONT_BENDS, group: 'steering', name: tr('A front implement round bends'),
    on: tr('Round a bend the tractor steers inside it, so a front implement (a front boom, a combine header) runs on the pass, and near the line the wheels follow its bend.'),
    off: tr('The tractor steers the pass itself, and a front implement runs outside it round a bend.'), autoSteerOff: true },
  { key: 'sideStep', bit: FX.SIDE_STEP, group: 'steering', name: tr('An S onto a line beside a hard fence'),
    on: tr('Moving onto a line beside a hard fence, AutoSteer drives an S that keeps the implement inside it, or goes off when none fits.'),
    off: tr('The line is joined as anywhere else: a front implement can swing over the fence as the tractor straightens onto the line.'), autoSteerOff: true },
  { key: 'steerTests', bit: FX.STEER_TESTS, group: 'steering', name: tr('Steering tests: Tune steering, Tune on Line, Bench'),
    on: tr('The Steer Wizard measures Minimum To Move, Max Limit and the gain, the AutoSteer page tunes the guidance on a line, and the sim bar\'s Bench lets the simulator move the real steering.'),
    off: tr('The wizard has no Tune steering step and the two buttons are hidden. A line tune running stops and Bench goes off.'), autoSteerOff: true },
  { key: 'steerTrim', bit: FX.STEER_TRIM, group: 'steering', name: tr('Each implement\'s own steer angle in work'),
    on: tr('Each implement keeps the steer angle it needs in work to drive straight (Tool, Switches), added while the work switch says in work and eased in and out. Smart WAS learns it from the readings in work, and the tractor\'s zero from the others.'),
    off: tr('One WAS zero for every implement, nothing added in work, and Smart WAS takes every reading for the WAS zero. The setting is hidden, and kept for when it is switched on again.'), autoSteerOff: true },
  { key: 'steerResponseColours', bit: FX.STEER_RESPONSE_COLOURS, group: 'steering', name: tr('Colours on the Steer Response slider'),
    on: tr('AutoSteer Configuration shows a band under Steer Response: red too aggressive (1 to 2), green the values most used (2 to 3.5), orange too slow (3.5 to 10). A guide only: the value stays yours.'),
    off: tr('The slider and its number only.'), offByDefault: true },
  { key: 'uTurnExtras', bit: FX.UTURN_EXTRAS, group: 'uTurns', name: tr('The U-turn tab\'s extras'),
    on: tr('Driving across a headland gap, joining a new line at the start of the pass, the way through the headland at a dead end, U-turns planned for a front or trailed implement, the teardrop U-turn at obstacles, and U-turns near the crop. All but joining a new line act only with the U-turn method before the planner, and are hidden while the planner makes the turns.'),
    off: tr('Turned at the first crossing, the nearest point of a new line, AutoSteer off at a dead end, U-turns planned for the tractor, no teardrop, U-turns at the turn line. Those settings are hidden, and kept for when it is switched on again.'), autoSteerOff: true },
  { key: 'uTurnSlowDown', bit: FX.UTURN_SLOW, group: 'uTurns', name: tr('Slow down before a U-turn'),
    on: tr('A sound and the speed to slow down to, when the steering would take the U-turn ahead too wide at this speed (from the wheel speed Tune steering measured).'),
    off: tr('No warning. The U-turn is steered the same.') },
  { key: 'uTurnSkipPerField', bit: FX.SKIP_PER_FIELD, group: 'uTurns', name: tr('U-turn skip kept per field'),
    on: tr('Each field keeps its own U-turn skip mode and rows, also after AgOpenWeb is closed; a field with none opens in Normal.'),
    off: tr('The choice is kept until AgOpenWeb closes, and the next field opened gets the last one used.') },
  { key: 'uTurnPlanner', bit: FX.UTURN_PLANNER, group: 'uTurns', name: tr('U-turns by the search planner'),
    on: tr('The official app\'s search planner makes the automatic and manual U-turns, as in the official app. Two AutoSteer guards (an obstacle ahead with no turn before it, a line joined in the headland that runs out of the field) take AutoSteer off only when it has no turn there or has not answered after a short wait (a second\'s driving, 1 m at least), and with automatic U-turns on it drives round an obstacle on the pass itself, Go around or not: the pass is not bent round it then (with U-turns off, and on a boundary curve\'s laps, it still is).'),
    off: tr('The U-turn method before the planner makes them, with its turn style, Smoothing and the U-turn tab\'s extras (all but joining a new line, which works with both).'), atNextStart: true,
    runs: () => !document.body.classList.contains('fs-no-planner') },
  { key: 'obstacles', bit: FX.OBSTACLES, group: 'field', name: tr('Go around, low obstacles and the obstacle tools'),
    on: tr('An obstacle can be gone around (the pass bends round it) or marked Low, a ditch an implement may pass over; the boundary list adds circles for trees, obstacles drawn on the map, Round all, Size all, and ticks to delete several.'),
    off: tr('An obstacle chosen as Go around gets a U-turn before it and a low one is hard. Those choices and tools are hidden, and kept for when it is switched on again.'), autoSteerOff: true },
  { key: 'goAroundSlowDown', bit: FX.GO_AROUND_SLOW, group: 'field', name: tr('Slow down before a Go around bend'),
    on: tr('A sound and the speed to slow down to, when the tractor is too fast for a bend round a Go around obstacle ahead.'),
    off: tr('No warning. The bend is steered the same.') },
  { key: 'fieldTools', bit: FX.FIELD_TOOLS, group: 'field', name: tr('Field tools: move the field, Along the Passes, unpainted in an area'),
    on: tr('Offset Fix can move the field\'s drawing, a headland can be made along the passes, and the field card shows what is left to paint in an area drawn on the map.'),
    off: tr('Those three tools are hidden. A headland already made along the passes stays the field\'s headland.') },
  { key: 'perImplement', bit: FX.PER_IMPLEMENT, group: 'field', name: tr('Headland, U-turn skip and line kept per implement'),
    on: tr('Each implement keeps its own headland, U-turn skip and chosen line in each field: loading another implement puts its own in the field. One with no headland of its own yet keeps the one in use and is offered one in whole passes of its width.'),
    off: tr('The field has one headland, one U-turn skip and one chosen line, whatever the implement.') },
  { key: 'fieldCard', bit: FX.FIELD_CARD, group: 'fieldCard', name: tr('Field card beside the buttons'),
    on: tr('The field data card opens beside the buttons on the right, clear of the map ahead of the tractor.'),
    off: tr('It opens under the fix readout, over the map.') },
  { key: 'fieldCardLook', bit: FX.FIELD_CARD_LOOK, group: 'fieldCard', name: tr('Field card see-through and compact'),
    on: tr('The field card\'s background is as solid as Screen & Alerts, Field Card Background, sets, its words with a halo so they still read over the map, and its rows and buttons closer together.'),
    off: tr('The card is solid, its rows and buttons spaced as before.') },
  { key: 'rate', bit: FX.RATE, group: 'fieldCard', name: tr('Rate counts the sections on'),
    on: tr('Rate is the speed times the width of the sections that are on: 0 with every section off.'),
    off: tr('Rate is the speed times the whole implement.') },
  { key: 'fieldLeft', bit: FX.FIELD_LEFT, group: 'fieldCard', name: tr('Ground left, time left and work time'),
    on: tr('Remaining is the ground inside the field still to paint, Time left that ground at the job\'s pace, and Pace shows it. Work time is the job\'s time moving on the field, Sections on its time with a section on, both kept with the job. Session is the ground painted and the work time since AgOpenWeb was opened, over every field and job.'),
    off: tr('Remaining is the boundary less the area worked, Time left at the speed times the whole implement, and Actual remaining shows. No work time and no Session.') },
  { key: 'mapDrawings', bit: FX.MAP_DRAWINGS, group: 'map', name: tr('Map drawings: implement pictures, colours, texture, wheels and lights'),
    on: tr('The implement drawn as a picture in its colour, the painted area with the texture of the work, the vehicle in its maker\'s colour, dual and rolling wheels, and brake lights. The green path of a U-turn and of the way onto a pass is drawn where a front or a trailed implement goes. A reversible plough and a centre-pivot mower paint the side where they work each pass.'),
    off: tr('The section bars, the plain coverage colour and the vehicle pictures as they are, the green path of a U-turn and of the way onto a pass drawn where the tractor goes, and every implement painting where the tool settings put it. Those settings are hidden, and kept for when it is switched on again.') },
  { key: 'cameraPad', bit: FX.CAMERA_PAD, group: 'map', name: tr('Tilt and view buttons folded away until asked for'),
    on: tr('Only zoom − and + show, with an eye between them: the eye shows the tilt and view mode buttons for 10 seconds after the last press. While the map is moved by hand they stay, to bring it back to the tractor.'),
    off: tr('The tilt, zoom and view mode buttons always show.') },
  { key: 'barButtons', bit: FX.BAR_BUTTONS, group: 'map', name: tr('Buttons hidden on the Bar Buttons page'),
    on: tr('The buttons you hide in File / Application Menu, Bar Buttons, are not on the bars.'),
    off: tr('Every button shows on the bars; the ones chosen are kept for when this is on again.') },
  { key: 'kmh', bit: FX.KMH, group: 'map', name: tr('Speeds in km/h'),
    on: tr('Speeds read km/h.'),
    off: tr('Speeds read kph.') },
  { key: 'xteFilter', bit: FX.XTE_FILTER, group: 'map', name: tr('XTE display filter'),
    on: tr('A small distance from the line shows as 0 on the light bar until it has stayed on one side for the time set; a larger one shows at once. The lights and the arrow follow the number. Tap the number to set it (Screen & Alerts too). The steering, the logs and a bug report keep the real distance.'),
    off: tr('The light bar shows the real distance from the line.'), offByDefault: true },
  { key: 'timeLapse', bit: FX.TIME_LAPSE, group: 'simulator', name: tr('The simulator\'s 10x is a time-lapse'),
    on: tr('10x runs time ten times faster at the speed shown, so guidance, U-turns and sections work as at 1x.'),
    off: tr('10x drives the simulated tractor at ten times the speed set.'), sim10xOff: true },
  { key: 'simButton', bit: FX.SIM_BUTTON, group: 'simulator', name: tr('SIM button on the map only while the simulator is on'),
    on: tr('With the simulator off there is no SIM button on the map: open the simulator from File / Application Menu, Simulator. With it on and its bar closed, SIM shows, to bring the bar back.'),
    off: tr('SIM shows on the map whenever the simulator bar is closed.') },
  { key: 'bugReport', bit: FX.BUG_REPORT, group: 'reports', name: tr('Bug report: screenshot and field image'),
    on: tr('Take Screenshot, and the field\'s background image left out unless ticked.'),
    off: tr('No screenshot button, and the background image always in. Send Report still sends the report to Renato: the official maintainers take reports only from the official AgOpenWeb.') },
  { key: 'dayLogs', bit: FX.DAY_LOGS, group: 'reports', name: tr('Whole day\'s logs kept, and sent with a report to Renato'),
    on: tr('Every GPS position and every line of the app\'s log are kept on this computer, a file a day in the DayLogs folder (2 GB at most, the oldest days deleted first). A report sent to Renato takes everything written since the last one sent, the implement\'s GPS too: send one at the end of each job and it has the whole job.'),
    off: tr('Nothing is kept: a report has the last 5 minutes of GPS positions and the last lines of the log.'), offByDefault: true },
  { key: 'diagLine', bit: FX.DIAG_LINE, group: 'reports', name: tr('Diagnostics line (FPS, LINK, CTRL)'),
    on: tr('A line under the status bar: this screen\'s frame rate (FPS), the time to the host and back (LINK), and from a GPS fix to the steering command sent (CTRL).'),
    off: tr('Shown only when the .show_dev_overlay file is in the AgOpenWeb folder as AgOpenWeb starts.'), offByDefault: true },
  { key: 'webCards', bit: FX.WEB_CARDS, group: 'cards', name: tr('Web cards'),
    on: tr('The modules\' own pages (sprayer, seed drill) open in cards, with the card pane.'),
    off: tr('No web cards.') },
  { key: 'vt', bit: FX.VT, group: 'cards', name: tr('ISOBUS virtual terminal'),
    on: tr('VT cards, and the search for gateways on the network.'),
    off: tr('No virtual terminal.'), atNextStart: true },
  { key: 'agShare', bit: FX.AGSHARE, group: 'cards', name: tr('AgShare'),
    on: tr('Fields sent to and fetched from AgShare.'),
    off: tr('No AgShare.') },
];

// The extras off until they are switched on (the host's ForkExtraInfo.OffByDefault).
const FX_OFF_BY_DEFAULT = FORK_EXTRAS.reduce((off, x) => x.offByDefault ? off | x.bit : off, 0);
// Before the first Config frame the elements of an extra off by definition (data-fx) are hidden, as its door is shut
// (extraOn); the first frame then sets every extra's class (ForkExtras.onConfig).
for (const x of FORK_EXTRAS) if (x.offByDefault) document.body.classList.add('fx-off-' + x.key);
// Is this extra on? Before the first Config frame, as by default: on, but those off until switched on.
function extraOn(bit) { return config ? !((config.forkExtrasOff >>> 0) & bit) : !(FX_OFF_BY_DEFAULT & bit); }
// A group's header: how many of its extras are on ("all on", or "2 of 4 on" with some off).
function fxGroupCount(group) {
  const rows = FORK_EXTRAS.filter(x => x.group === group);
  const on = rows.filter(x => extraOn(x.bit)).length;
  return { allOn: on === rows.length,
    text: on === rows.length ? tr('all on') : tr('{n} of {m} on', { n: on, m: rows.length }) };
}

const ForkExtras = (() => {
  const list = document.getElementById('fx-list');
  let lastOff = -1;

  // The virtual terminal the host runs is the one it started with (the Hello frame's fs-no-vt), whatever the choice;
  // the U-turn planner too (fs-no-planner): an extra that waits for the next start says what it runs (its runs()).
  const vtRuns = () => !document.body.classList.contains('fs-no-vt');

  // The groups open on the page; every Config frame draws the page again and keeps them open.
  const opened = new Set();
  // Each group's header as last drawn: the header the focus was on keeps it when the page is drawn again (opened or
  // folded from the keyboard, or a Config frame).
  const heads = new Map();

  // A group's header opens or folds it. A tap acts as the finger comes down, as the page's other buttons do; Enter on
  // the header the focus is on (or a screen reader's press) comes as a click with no pointer (detail 0). Space is the
  // simulator's Stop key on every screen (map-input.js), which takes it from the buttons.
  function toggle(id) {
    if (opened.has(id)) opened.delete(id); else opened.add(id);
    render();
  }

  function render() {
    let focusedGroup = null;
    for (const [id, h] of heads) if (h === document.activeElement) focusedGroup = id;
    list.innerHTML = '';
    heads.clear();
    for (const g of FX_GROUPS) {
      const open = opened.has(g.id), count = fxGroupCount(g.id);
      const box = document.createElement('div'); box.className = 'fx-group' + (open ? ' open' : '');
      box.dataset.group = g.id;
      box.innerHTML = '<button class="fx-ghead"><span class="fx-garrow"></span><span class="fx-gname"></span>'
        + '<span class="fx-gcount"></span></button>';
      box.querySelector('.fx-garrow').textContent = open ? '▾' : '▸';
      box.querySelector('.fx-gname').textContent = g.name;
      const c = box.querySelector('.fx-gcount');
      c.textContent = count.text;
      c.classList.toggle('some-off', !count.allOn);
      const head = box.querySelector('.fx-ghead');
      head.setAttribute('aria-expanded', open ? 'true' : 'false');
      head.addEventListener('pointerdown', e => { e.stopPropagation(); toggle(g.id); });
      head.addEventListener('click', e => { if (e.detail === 0) toggle(g.id); }); // a tap's own click is detail 1
      heads.set(g.id, head);
      if (open) {
        const rows = document.createElement('div'); rows.className = 'fx-grows';
        for (const x of FORK_EXTRAS) if (x.group === g.id) rows.appendChild(rowOf(x));
        box.appendChild(rows);
      }
      list.appendChild(box);
    }
    if (focusedGroup) heads.get(focusedGroup).focus();
  }

  // One extra's row: its name and switch, what it does on and off (the one in force marked), and its notes.
  function rowOf(x) {
    const on = extraOn(x.bit);
    const row = document.createElement('div'); row.className = 'fx-row';
    row.dataset.key = x.key;
    if (x.bit === FX.KMH) row.dataset.keepKmh = ''; // its own words keep "km/h" with the switch off (i18n.js)
    row.innerHTML = '<div class="fx-head"><span class="fx-name"></span><button class="rc-tgl fx-tgl"></button></div>'
      + '<div class="fx-what fx-on"><b></b> <span></span></div><div class="fx-what fx-off"><b></b> <span></span></div>'
      + '<div class="fx-wait"></div><div class="fx-note"></div>';
    row.querySelector('.fx-name').textContent = x.name;
    const btn = row.querySelector('.fx-tgl');
    btn.textContent = on ? tr('On') : tr('Off');
    btn.classList.toggle('on', on);
    btn.addEventListener('pointerdown', e => {
      e.stopPropagation();
      transport.send('extras.set|' + x.key + '|' + (on ? '0' : '1'));
    });
    row.querySelector('.fx-on b').textContent = tr('On:');
    row.querySelector('.fx-on span').textContent = x.on;
    row.querySelector('.fx-off b').textContent = tr('Off:');
    row.querySelector('.fx-off span').textContent = x.off + ' ' + tr('(official)');
    row.querySelector(on ? '.fx-on' : '.fx-off').classList.add('cur');
    if (x.autoSteerOff) row.querySelector('.fx-note').textContent = tr('Switched only with AutoSteer off: it changes the steering.');
    if (x.sim10xOff) row.querySelector('.fx-note').textContent = tr('Switched only with the simulator\'s 10x off.');
    if (x.offByDefault) row.querySelector('.fx-note').textContent = tr('Off until it is switched on here, as official.');
    if (x.atNextStart && on !== (x.runs ? x.runs() : vtRuns()))
      row.querySelector('.fx-wait').textContent = on
        ? tr('On the next time AgOpenWeb starts.') : tr('Off the next time AgOpenWeb starts.');
    return row;
  }

  // Every Config frame: the page's extras put in force when the choice changed.
  function onConfig(c) {
    const off = (c && c.forkExtrasOff) >>> 0;
    if (off !== lastOff) {
      lastOff = off;
      for (const x of FORK_EXTRAS) document.body.classList.toggle('fx-off-' + x.key, !!(off & x.bit));
      // Web cards and AgShare follow the switch at once, as the host's FeatureSwitches do.
      document.body.classList.toggle('fs-no-webcards', !!(off & FX.WEB_CARDS));
      document.body.classList.toggle('fs-no-agshare', !!(off & FX.AGSHARE));
      // Switched off, the open cards are closed, so their pages stop (WebCards.disable).
      if (!(off & FX.WEB_CARDS)) WebCards.enable(); else WebCards.disable();
      // The field tools switched off while an area is being drawn: the drawing ends (the host clears the area).
      if ((off & FX.FIELD_TOOLS) && areaDraw) endAreaDraw();
      // km/h or kph: the unit label, and every text on the page that says it (i18n.js).
      UNIT_DEFS.kmh.metric = off & FX.KMH ? 'kph' : 'km/h';
      applyUnits();
      I18n.setKph(!!(off & FX.KMH));
    }
    if (document.getElementById('forkextras').classList.contains('open')) render();
  }

  LN_NAV_PANELS.push('forkextras');
  document.getElementById('forkextras').addEventListener('pointerdown', e => e.stopPropagation());
  document.getElementById('fm-forkextras').addEventListener('pointerdown', e => {
    e.stopPropagation();
    lnOpen('forkextras', 'ln-filemenu', () => { opened.clear(); render(); });
  });

  return { onConfig, render };
})();
