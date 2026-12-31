# The web client

The web client is the whole UI: plain HTML, CSS and JavaScript in
`Shared/AgOpenWeb.RemoteServer/wwwroot`, served by the host and shown by every head's web view
(or any browser on the LAN). There is no framework and no build step: the browser loads the
files as they are in the repo.

```
wwwroot/
├── index.html      the page: every panel's markup, then the scripts in load order
├── css/            the styles, one file per area
├── js/             the client, one file per feature
├── transport.js    the WebSocket and the binary frames (pairs with WireCodec.cs)
├── i18n.js         the translation loader; i18n/<lang>.json the strings
├── vendor/         CanvasKit (Skia in WebAssembly) and html-to-image (the Bug Report screenshot), bundled for offline use
├── icons/, sounds/
└── manifest.webmanifest
```

## The screen it is made for

A 10" tablet in landscape: the reference is the Panasonic Toughpad FZ-G1 (10.1", 1920×1200 at
150% scaling, so 1280×800 CSS pixels). Layout is judged and fixed on that screen and larger
landscape ones; smaller screens, portrait and phones are out of scope. A handheld screen would
want a layout of its own with fewer, larger controls, not this one made smaller. The web client
harness checks the target screen (`Tests/AgOpenWeb.WebClientScenarios.Tests`, S1).

What a smaller screen does get is room for the map (`js/bar-folds.js`): the left, right and bottom bars each have a tab,
48 px for a finger and drawn narrower, that folds the bar away and brings it back. The device's screen decides
(`isSmallScreen`: its longer side under 1280 or its shorter one under 800 CSS px), not the window; on the target screen
and larger there are no tabs and every bar shows. The choice is the browser's own (`localStorage`). The right bar
folded keeps its AutoSteer button: what stops the machine is never folded away. Test: `BarFoldTests`.

A bar with more buttons than the screen has room for scrolls under a finger, and the finger that scrolls it presses
nothing (`js/bar-scroll.js`): the bars' buttons act on `pointerdown`, so on such a bar a touch is held and given to the
button as the finger lifts where it came down. AutoSteer that is on still goes off at once. Test: `BarScrollTests`.

It is used with a finger. A `title` (a tooltip) shows only under a mouse, never on a tablet, so
the words of a button go on the button (an icon with its words under it), and its title only
says more. The boundary menu and its recorder had icons with titles only, and the recorder had
one title for the field's boundary and an obstacle: on a tester's field (20 Nov 2026) obstacles
driven round with the field's button replaced its boundary. They have their words now, and the
recorder's title says which it records, from the host (`MainViewModel.IsRecordingObstacle`, the
Boundary frame's last byte). Test: `BoundaryRecorderPageTests`.

## Where things are

| File | Holds |
|---|---|
| `js/core.js` | The map canvas and its area, the model the transport feeds (`scene`, `tick`, `config`, `statusBar`…), units, render and camera state, the transport wiring, the tool width |
| `js/alerts.js` | Host prompts and failure notices, alert sounds |
| `js/gl-lost.js` | The map's graphics surface taken away (driver reset, display change): the page logs it and loads itself again, at most 3 times in 2 minutes |
| `js/operator-text.js` | A host message of sentences with values (`OperatorText`): each sentence translated, a length in the operator's units |
| `js/skia-setup.js` | Map theme, UI scale, the placement of the corner pad, panels and HUD, the Skia paints |
| `js/map-input.js` | Camera controls (pan, wheel zoom, two-finger pinch zoom and twist, tilt), map-tap capture, simulator drive keys, configured hotkeys |
| `js/sim-bar.js` | The simulator bar |
| `js/dialogs.js` | The dialog host and its cards: simulator coordinates, the lat/lon line, the shared confirm |
| `js/osk.js` | The on-screen keyboard; the numeric-field filter |
| `js/bars.js` | Unsaved-coverage guard, section bar, bottom nav, the on-screen U-turn / lateral buttons |
| `js/cfg-controls.js` | The config controls every settings panel uses (`cfgGet`, `cfgSend`, `wireCfgControls`, `populateCfgControls`…) |
| `js/tracks.js` | Flags, Ref Nudge, AB line creation, drawing on the map, the tracks manager |
| `js/left-nav.js` | The left nav and its menu panels (`lnOpen`, `lnCloseAll`, chain panels) |
| `js/field-builder.js` | Field Builder (tracks, headland, tram), KML boundary, offset fix |
| `js/settings-panels.js` | Screen & Alerts, vehicle configuration |
| `js/config-panels.js` | Tool configuration, AutoSteer, Smart WAS |
| `js/network.js` | Network IO, NTRIP profiles and settings |
| `js/fields.js` | Field Operations (fields and jobs), AgShare |
| `js/app-menu.js` | The application menu: settings and tools, language, About, bug report |
| `js/update-check.js` | Help › Check for Updates: asks GitHub whether the fork's beta is newer than this build and offers its file; asks every 6 hours by itself too, a newer beta putting a green dot on the File menu, Help and the button (`UpdateCheck`; fork only) |
| `js/hand-tests.js` | The guided hand tests' window: the pack's list, then the test being done step by step (fork only, `Docs/HAND_TESTS.md`) |
| `js/fork-extras.js` | The Fork Extras page: the fork's extras switched on or off on this computer (`extraOn`, `FX`), in groups that fold (`FX_GROUPS`), their page-side doors (fork only) |
| `js/bar-buttons.js` | The Bar Buttons page: the buttons of the map's bars hidden on this computer (`data-bb`, `BAR_BUTTONS`), and the quick buttons on the bottom bar (`data-qb`, `QUICK_BUTTONS`; fork only) |
| `js/machine-pictures.js` | Machine pictures imported by the operator (a `.zip` with `picture.png` and `machine.json`): the choice in Vehicle and Tool › Type, import, save and delete, the notes when the drawing's measures differ from the profile's, and the picture drawn on the map at its own scale (`MachinePictures`; fork only, `Docs/MACHINE_PICTURES.md`) |
| `js/wizards.js` | Steer wizard, vehicle and tool picker |
| `js/control.js` | Control authority (operator / observer, #397) and the right nav's actions |
| `js/projection.js` | The screen matrix, `w2s` / `s2w` |
| `js/bar-scroll.js` | A finger that scrolls the left, right or bottom bar presses none of its buttons |
| `js/bar-folds.js` | The left, right and bottom bars folded away on a screen smaller than the app is laid out for |
| `js/overlays.js` | The per-frame DOM overlays: light bar text, HUDs, status bar, GPS and field cards, the bars' state, U-turn indicator |
| `js/xte-filter.js` | The XTE display filter: the distance the light bar shows (a small one as 0 until it lasts), the tap on its number and its panel (`XteFilter`; fork only, Fork Extras › XTE display filter, off by definition) |
| `js/hud-tools.js` | Lower-right cluster, the clock, charts, the tool panels (roll correction, offset fix, import tracks, recorded path, boundary recording), card dragging |
| `js/card-pane.js` | The card pane (split layout, #456) and its drawer: Closed / Split / Full, the guidance strip |
| `js/vt.js` | The VT painter and VT cards |
| `js/web-cards.js` | Web cards |
| `js/map-draw.js` | Skia map layers: lines and tracks, previews, flags, grid, hitch, vehicle, ground, imagery |
| `js/all-lines.js` | Show all lines: the right bar's button, every saved line drawn, a tap picks the nearest, the Use / Cancel box |
| `js/work-textures.js` | The painted area's textures, one per kind of work (fork only) |
| `js/map-layers.js` | Satellite tiles, coverage (plain or with its work's texture), tool footprint, light bar and steer bar |
| `js/fps-test.js` | The frame rate test, started by frame.js only with `?fpstest` in the address (`startFpsTest`): views and looks of the painted area, fps and draw time (fork only) |
| `js/frame.js` | `renderSkia`, the frame loop and its DOM updates; the start |

The styles follow the same areas: `css/base.css` (safe areas, the map's area, the theme
palette), `map-hud.css`, `panels.css`, `dialogs.css`, `map-side.css`, `cards.css`,
`tool-panels.css`, and the fork's `fork-extras.css`. `index.html` starts with a contents comment for the markup.

Each file starts with a line saying what it holds. To find where something is handled, search
for the element's `id` or the command id (`transport.send('…`) across `js/`.

## How the scripts load

The files in `js/` are **classic scripts**, listed in `index.html` in load order. They share
one global scope: a top-level `function`, `const` or `let` in one file is visible in all the
others, and from the browser console (`transport`, `config`, `tick`, `iHoldControl`). There are
no ES modules, no `import` and no workers; CI checks that (`CodePathContinuityTests`).

Two rules follow from loading several files in order:

1. **Code that runs while the page loads may only use what earlier files declare.** A function
   *called* later (from a listener, a timer, the frame loop) can live in any file. A function
   declaration may move to an earlier file at any time; moving one later needs a check that
   nothing earlier calls it while loading.
2. **Anything asynchronous starts in `js/frame.js`**, at the end, before the first frame: the
   connection (`transport.start()`), CanvasKit, the frame loop. Between two script files the
   browser may run a callback (a WebSocket message, a timer, a promise), and that callback would
   find later files not loaded yet. In one big file this couldn't happen; at the end of the last
   file it still can't.

A new file goes in `js/` with a lower-case name, the licence header and its one-line purpose,
and a `<script src="/js/<name>.js">` in `index.html` at its place in the order. CI fails if a
file in `js/` or `css/` isn't loaded by `index.html`, or if `index.html` loads one that
doesn't exist.

## Adding a panel

1. **Markup** in `index.html`, beside the panels it belongs with: a `<div class="ln-panel">` for
   a menu panel (`ln-hdr` header with title and ✕), written in English.
2. **Style** in the `css/` file for that area (`panels.css` for a menu panel). The page has one
   typeface, `system-ui` (the body sets it, buttons and boxes inherit it): give a rule a size and a
   weight, not a font of its own; numbers in boxes are `ui-monospace` (`.cfg-num`), words under an
   icon 12 px, menu titles 16 px bold. Text with no font of its own was in the browser's serif
   (Times New Roman) and buttons in its Arial before the body set one (Roll Correction, GPS Offset
   Fix, Recorded Path, the chart titles). Test: `PageFontTests`.
   `.ln-panel`'s max-width and max-height keep a panel on the screen at a bigger UI size, and it
   scrolls: give it no `overflow: hidden` and no max-height of its own. A panel with bars that
   must stay (AutoSteer's title and Set/Act/Err bars) scrolls the part between them (`.as-body`).
   Test: `PanelFitTests`.
   A button on a bar worked by a finger is 44 px wide or more: the section bar's fold arrow (28 px) was pressed
   by mistake beside section 1. It is the last button in the bar, so the bar's first is section 1; the CSS places it on
   the left. Test: `SectionBarMinimizeTests` (fork only).
   A long explanation of a setting starts folded (fork only): the orange `.cfg-note` gets an `id` and
   `hidden`, and its label a `?` button, `<button class="cfg-why" data-why="<the note's id>"
   aria-expanded="false" aria-label="What it does">?</button>`, in a label marked `cfg-whyrow` with its
   words in a `<span>`; `wireCfgControls` wires it (a tap or Enter shows or hides the note). Keep the note
   to a sentence or two. The U-turn tab's notes made it scroll by more than half its height (a tester,
   12 Dec 2026). Test: `UTurnTabNotesTests`.
3. **Code** in the `js/` file for that feature, or a new one: open it with
   `lnOpen('<id>', '<nav button id>', populate)`, fill it from `config` / `statusBar` / `scene`,
   send changes with `cfgSend('<section>.<key>', value)` (a `config.set`) or
   `transport.send('<command>|<arg>')`.
4. **Host:** a new command is routed in `RemoteServerWiring` (see `CLAUDE.md`, "Adding a web
   command"); new state comes in a frame (`Contracts.cs`, `WireCodec.cs` / `transport.js`).
   A command is one text message, of any length up to 1 MB (`WebSocketHub.MaxCommandBytes`:
   a boundary drawn on the map or a curve's points are tens of kB); a longer one is dropped
   whole and logged.
5. **Text:** `tr('…')` for strings the script builds; then `Tools/i18n-extract.py` and commit
   `en.json` (`Docs/TRANSLATIONS.md`).

Every command needs control: an observer (a browser without control) sees everything and
changes nothing (#397).

A tick box or button **whose state the host keeps** is drawn from the host's frame on every
frame, so after a tap it shows the host's old value until the host's answer comes (a Status frame
is up to half a second away). Keep the value tapped until a frame agrees or `HOLD_TAP_MS` (3 s,
`js/sim-bar.js`) has gone by, as Network IO's *Steer the tractor for the
implement* (`implSteerAsked`) does, and the Bar Buttons page's `PENDING_MS`. Never keep the page's own value because the box has the focus
(`document.activeElement`): a tapped box keeps the focus, so it shows its own value until the
operator taps somewhere else, and a tap the host refused or reversed is never put right (the
steering switch stayed ticked after it was switched off). Test: the web client harness's S3.

## Checking a change

- `node --check` on the files you changed (CI runs it on all of them).
- `python3 Tools/i18n-extract.py --check` if you added text.
- Run the Desktop head `--headless` and open `http://localhost:5174` (see `CLAUDE.md`,
  "Verifying a change in the running app"); the browser console shows load errors with the file
  and line.
- On a tablet over WiFi if the change touches loading or start-up.
