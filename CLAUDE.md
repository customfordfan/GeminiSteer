# CLAUDE.md - AgOpenWeb3

This file provides guidance to Claude Code when working with this repository.

**Key documentation:**
- **[Docs/ARCHITECTURE.md](Docs/ARCHITECTURE.md)** - Full architecture: services, state management, data flow
- **[CONTRIBUTING.md](CONTRIBUTING.md)** - Contributor guide with cross-platform parity rules
- **[PGN.md](PGN.md)** - UDP packet protocol for hardware communication
- **[Docs/TRANSLATIONS.md](Docs/TRANSLATIONS.md)** - UI strings and Weblate
- **[Docs/GPS_RECEIVERS.md](Docs/GPS_RECEIVERS.md)** - Receivers, sentence families, the bridge contract, per-receiver setup
- **[Docs/WEB_CLIENT.md](Docs/WEB_CLIENT.md)** - The web client's files (`js/`, `css/`), how the scripts load, adding a panel
- **[Docs/ADD_ON_CARDS.md](Docs/ADD_ON_CARDS.md)** - For add-on developers: web cards and VT cards, gateways, discovery
- **[Docs/FIELD_FILE_FORMATS.md](Docs/FIELD_FILE_FORMATS.md)** - `field.geojson`, sidecars and coverage tiles: the spec for tools that read or write fields

## Project Overview

AgOpenWeb3 is a cross-platform agricultural GPS guidance application: a .NET guidance host
with a web UI. It's a clean rewrite of AgOpenGPS with the backend shared across every
platform and the UI a single web client.

**What it does:**
- Real-time GPS guidance for agricultural equipment
- Field boundary management and recording
- Unified track guidance (AB lines and curves use same system)
- U-turn path generation and following
- Section control for sprayers/planters
- NTRIP RTK corrections support
- Configurable keyboard hotkeys
- Integration with AgOpenGPS ecosystem via UDP

## Architecture

**The web client is the only UI.** `AgOpenWeb.RemoteServer` embeds a web server and serves
the `wwwroot` CanvasKit PWA (`index.html`, the client in `js/`, its styles in `css/`, `transport.js`,
`i18n.js`; map in `Docs/WEB_CLIENT.md`). Every head
boots the same guidance backend (`AgOpenWeb.RemoteWiring.WebBackend`: the `MainViewModel`
"brain" on a `HostLoopDispatcher`, plus the embedded `RemoteServerHost`) and shows that page
in the platform's own web view; any browser on the LAN can open `http://<host>:5174` too.
There is no native UI framework in the heads (Avalonia was removed in October 2026; the
`VehicleSimulator` dev tool is the one Avalonia app left).

```
AgOpenWeb3/
├── Shared/                              # Platform-agnostic code
│   ├── AgOpenWeb.Models/            # Data models, geometry, configuration, DTOs
│   ├── AgOpenWeb.Services/          # Business logic, GPS, NTRIP, UDP, audio (.wav embedded)
│   ├── AgOpenWeb.ViewModels/        # MainViewModel: the headless control brain; no native UI
│   ├── AgOpenWeb.RemoteServer/      # Embedded web server + wwwroot web client (the UI)
│   └── AgOpenWeb.RemoteWiring/      # WebBackend host core + RemoteServer↔VM command/projector wiring
│
├── Platforms/                           # Thin web-view shells + platform services
│   ├── AgOpenWeb.Desktop/           # Windows/macOS/Linux: Photino.NET launcher window, or headless daemon
│   ├── AgOpenWeb.iOS/              # iOS/iPadOS: UIApplicationDelegate + WKWebView
│   └── AgOpenWeb.Android/          # Android: Activity + android.webkit.WebView, foreground BackendService
│
├── Simulators/
│   ├── AgOpenWeb.VirtualModules/    # Virtual GPS/steer/machine UDP modules (tests + bench)
│   └── AgOpenWeb.VehicleSimulator/  # Standalone Avalonia dev tool (not shipped)
│
├── Tests/                              # NUnit test projects
│   ├── AgOpenWeb.Models.Tests/     # Geometry, coordinate conversion
│   ├── AgOpenWeb.Services.Tests/   # NMEA parsing, guidance, coverage, pipeline
│   ├── AgOpenWeb.ViewModels.Tests/ # ViewModel/control-brain logic
│   ├── AgOpenWeb.RemoteServer.Tests/ # Web host: satellite tiles, imagery capture
│   └── AgOpenWeb.IntegrationTests/ # Test-support lib: fake settings etc. (used by Services.Tests)
│
├── Tools/                              # Dev scripts (i18n-extract.py, unpack-dump.sh, ...)
├── deploy/                             # Packaging per OS (package.sh, installers, READMEs)
├── TestRunner/                         # Legacy test harness for guidance algorithms
└── AgOpenWeb.sln                    # Solution file
```

### Platform Support

| Platform | Project | Notes |
|----------|---------|-------|
| Windows | AgOpenWeb.Desktop | Launcher window (WebView2) by default, or Windows Service (headless) |
| macOS | AgOpenWeb.Desktop | Launcher window (WKWebView) by default |
| Linux | AgOpenWeb.Desktop | Headless systemd daemon by default; `--launcher` window (WebKitGTK) on real hardware |
| iOS/iPadOS | AgOpenWeb.iOS | Requires Xcode 27.2+ (iOS workload 27.2, workload set 10.0.404); TestFlight |
| Android | AgOpenWeb.Android | APK build, sideload install |

### Desktop modes

`Program.cs` picks the mode: `--headless` (display-less daemon: `HeadlessHost`), `--launcher`
(the Photino.NET window: `Launcher/LauncherEntry`), no flag = launcher on Windows and macOS,
headless on Linux. `--launcher --console` shows the supervisor page (start/stop, LAN URL)
instead of the UI, for a box that only serves other devices. The backend is identical in
every mode (`BackendHost`).

## Build Commands

```bash
# Build and run Desktop (works on Windows, macOS, Linux)
dotnet build Platforms/AgOpenWeb.Desktop/AgOpenWeb.Desktop.csproj
dotnet run --project Platforms/AgOpenWeb.Desktop/AgOpenWeb.Desktop.csproj            # launcher window
dotnet run --project Platforms/AgOpenWeb.Desktop/AgOpenWeb.Desktop.csproj -- --headless   # daemon; UI at http://localhost:5174

# Build iOS (requires macOS with Xcode 27.2+ and the iOS workload from workload set 10.0.404:
#   sudo dotnet workload install ios --version 10.0.404)
dotnet build Platforms/AgOpenWeb.iOS/AgOpenWeb.iOS.csproj -c Debug -f net10.0-ios -r iossimulator-arm64

# iOS on a device: Release signs for the App Store, so for a directly installable optimized build use
dotnet build Platforms/AgOpenWeb.iOS/AgOpenWeb.iOS.csproj -c Release -f net10.0-ios -r ios-arm64 \
  -p:MtouchUseLlvm=false "-p:CodesignKey=Apple Development" -p:CodesignProvision=Automatic
# (LLVM off builds in ~3 min instead of ~15; delete bin/obj for ios-arm64 after switching branches)
xcrun devicectl device install app --device <udid> Platforms/AgOpenWeb.iOS/bin/Release/net10.0-ios/ios-arm64/AgOpenWeb.iOS.app

# Build Android APK
dotnet build Platforms/AgOpenWeb.Android/AgOpenWeb.Android.csproj

# Build entire solution
dotnet build AgOpenWeb.sln

# Run tests
dotnet test Tests/AgOpenWeb.Models.Tests/ ; dotnet test Tests/AgOpenWeb.Services.Tests/ ; dotnet test Tests/AgOpenWeb.ViewModels.Tests/ ; dotnet test Tests/AgOpenWeb.RemoteServer.Tests/
```

## Key Design Decisions

### Rendering: the web client
The map is drawn by the web client with CanvasKit (Skia compiled to WebAssembly, bundled in
`wwwroot/vendor` for offline cab use). The host sends state over a WebSocket as compact binary
frames (`WireCodec` on the host, `transport.js` on the client): a 10 Hz `Tick` (pose, cross-track,
sections), the `Scene` (tracks, boundary, imagery extent), `Config`, `Status`, coverage as an
init + incremental cell deltas, and smaller frames for dialogs, prompts, sounds and toasts.
Position between ticks is extrapolated client-side (`RENDER_DELAY`); the pose estimator on the
host does the same for the 100 Hz control loop.
Long lines cost the most to draw: Skia strokes a bent, anti-aliased path through a CPU mask the
size of the path on the screen, so a curve that goes round the field costs a screen-sized mask.
Lines from the `Scene` are drawn with `strokeFixedPtsSk` (`js/map-draw.js`: a copy without the
points that add nothing, made once per array; the host replaces its arrays, the page never edits
them); a line the page draws or edits uses `strokePtsSk`. Lines in one style share one path
(`strokeCmdsSk`), as the extra guidelines do.
An extra guideline that never enters the field is not drawn (`entersField`; fork only: round a boundary curve the
passes outside the fence are rings outside the field): an AB line with the boundary's corners on both sides of it, a
curve with a point inside the boundary or, after Sourcery's review of fork #206 (6 Dec 2026), a piece that crosses it
(`crossesRing`, the boundary's edges kept in a grid of cells once per ring, `ringGrid`): a pass across a narrow part of
the field between two of the points looked at was left out. Tests: `GuidelinesInFieldTests` (the page's functions run in
node).
**Frame rate on a slow tablet** (a tester's Surface, 7 to 10 fps, 3 Dec 2026; the edge mesh, the snapshot let go first and
the light bar's five paths are official since #1150, `FRAME_REST` and the work's texture on the edge are fork only): the painted area's crisp edge
(`drawCoverageEdgeSk`) is one triangle mesh in screen pixels (`drawVertices`: the 0.6 m band laid on the ground each side
of its line, mitred at a gentle bend and rounded at a sharp one, taken to the screen by perspM, its sides faded over a device
pixel, its square ends too, as the stroke's anti-aliased butt end), drawn in one call with no mask; a line is left out
only when every vertex of its band is off the screen (the band is wider near the camera), and cut a side's reach in
front of the near plane, so neither side is behind it (Sourcery on fork #499). Stroked, each line was a mask the size of its box on the screen; in pieces of 8
points (3 Dec) it was a mask per piece, and the edge of a job painted live grows with the job: in an olive grove (sections
off round the trees, 4 Dec 2026, a tester's sprayer on an Intel HD 520) the map fell to 3 or 4 fps in the turns with much
of the field painted; in SwiftShader 1,000 edges of 18 m took a 3D frame to 233 ms in pieces, 1.4 ms as the mesh. A frame over 16.7 ms is followed by a third of its time without drawing
(`FRAME_REST` in `js/frame.js`), not as long again, which halved the rate of every screen drawing in 17 to 33 ms. While new
cells are painted onto the coverage target the last snapshot is let go first: held, Skia copied the whole target (48 MB on
a 0.1 m grid) on every frame that painted. The light bar's 14 cells are five paths, not 56. Tests: `MapDrawCostTests`
(official's, with the fork's stand-ins for the texture and the XTE filter).

### Control authority
Several browsers may be connected; only one holds control (`ControlAuthority`, deadman model).
Every command is dropped unless the sender holds fresh control: the others are observers, who
see everything and change nothing (#397). `ObserverIds` lists the few requests an observer may
send. A client can't take control from a live operator, only fill an empty seat.
The deadman (1.5 s without the holder's presence) runs on a timer of its own. The page sends
presence on a timer and on every frame from the host (`sendPresence` in `js/control.js`): a
minimized window or a background tab gets its timers throttled but still hears the host (#766). When control
ends, `MainViewModel.OnBrowserControlEnded` turns off AutoSteer, Free Drive, the sections (every
one whose own button is not Off: On by hand, or left in Auto with neither master on) and the steer wizard, and the
next screen to take control is told why.
`WebSocketHub` gives each browser its own outgoing queue: a broadcast never waits on a socket,
and a browser that stops reading for 15 s is cut off (it reconnects and gets a fresh seed).
The page drops a link that has carried no frame for 2.5 s and reconnects (`transport.js`).
The app's log (a dump's `logs.txt`) says why a screen went: each browser arriving and leaving with the reason
(closed by the page, cut off, link failed), a deadman with the state of its link, and what the page saw of itself
(`diag.page`: hidden, frozen, its timers stopped by the system, offline, a link given up), sent on its next link.
What a page writes there (its note, the reason it gave for closing) goes in on one line (`WebSocketHub.OneLine`): any
browser may send it, an observer too, and a line break in it wrote lines of its own in the log. Fork only. The logger
does the same for every message (`InMemoryLogger`: CR and LF written as `\r` and `\n`, an exception on its own lines
below), so a track or NTRIP profile named on a screen, or a gateway's name on the network, can't add lines either
(official PR #912, reworked).

### Section control timing
`SectionControlService` runs every section by its own button state (Off / Auto / On); the master
buttons only set them all, as AgOpenGPS. In Auto the look-ahead asks for on/off early: the
**module** gets that request at once (`IsCommandedOn` → PGN 239/229 bits), while `IsOn` and the
coverage map wait the look-ahead time, so the valve acts at the edge and the map paints where
the product lands (#707). With look-ahead off at 0 the turn-off delay is a plain overrun of both. Look-ahead
installs at AgOpenGPS's 1.0 s on / 0.5 s off (`ToolConfig.DefaultLookAheadOn/Off`): the time it
assumes a sprayer's valves take; saved profiles keep their own.
The control loop sends the PGNs at 100 Hz, PGN 229 every tick with a field open, whatever the section count (the
ISOBUS task controller reads sections from 229 only, and takes the first one for a field opened: none goes with no field,
and one with every section off when it closes, official #1164; the field's name goes to it in PGN 243).
**PGN 229's tip speeds** (fork only): bytes 13 and 14 (Lspeed, Rspeed) are the implement's left and right tips' speed in
tenths of m/s, as AgOpenGPS's `tool.farLeftSpeed` / `farRightSpeed`, for a rate controller's or planter drive's turn
compensation. `ControlTick` samples the left edge of section 1 and the right edge of the last section where the tick
placed the sections (`ToolTipSpeeds`, Models/Sections: the way over 0.1 s of the motion clock, at most 1.62 times the
tractor's speed, backwards or under 0.1 m/s told as 0.1, 0.3 of each sample taken in, a gap over 1 s started afresh) and
hands them to AutoSteer (`SetToolTipSpeeds`). Both bytes were the
tractor's speed in km/h × 10: the same on both sides in a bend and 3.6 times AgOpenGPS's figure (a tester's turn
compensation, 16 Dec 2026; official develop the same). After Sourcery's review of fork #689 (16 Dec 2026): the tips are
given as their distances across the implement (section 1's left edge and the last one's right edge plus `WorkSideShift`),
and a distance changed (a plough changing side, the widths or the offset changed) starts again from there, never read as
speed; a look that is no number, or no sections, tells 0 (`Reset`); the speed told is never under 0.1 m/s once a sample
is taken (AgOpenGPS's average starts at 0, so its first seconds standing send 0); and the two bytes are one `ushort`,
written and read once, so the GPS cycle's loopback copy never sends one tick's left with another's right. After its second
review: the `ushort` is AutoSteer's own field (`_toolTipSpeedTenths`, given to `PgnBuilder.BuildSection64Pgn`), not in
`VehicleState`, which a receiver's sentence parsed aside while the simulator is the source copies and puts back whole (it
put back the pair from before a tick written in between); the first sample after a start again (a gap, a tip moved across,
the first of all) is taken whole, nothing of the speeds before blended in; a tick with no pose resets them; and a sample is
due a microsecond early (looks 0.1 s apart read 0.3 - 0.2 as under 0.1 s and put every other sample off a look). Tests:
`ToolTipSpeedsTests` (Models), `ToolTipSpeedPgnTests`.
A section away from the fence is "all inside" without the edge tests: `PolygonClearGrid` (10 m cells,
built with the polygon's index) holds, for each cell inside the polygon, how many whole cells lie
between it and the nearest cell an edge runs through, and the quick answer of
`BoundaryPolygon.GetSegmentBoundaryStatus` is given when that is at least the section's half width.
The bounding box moved in 50 m was used before: a notch in the fence, or the missing corner of an
L-shaped field, is deep inside the box, so with *Off outside boundary* off and no headland the
sections stayed on outside the field (a tester's field, the simulator steered by hand across a
60 m notch: 464 m² sprayed outside). Tests: `PolygonClearGridTests`, `SectionInFenceNotchTests`
(Models), `SectionsOffInFenceNotchTests`. Fork only.

### A boundary edit keeps the job's worked area
`MainViewModel.SetCurrentBoundary` gives the coverage map the outer boundary's box (plus 50 m) at every boundary
edit (an obstacle's choice, one added or deleted, another outer boundary). `CoverageMapService.SetFieldBounds`
made a new, empty grid whenever that box was not the grid's, and the grid is not the box once it has grown
(painting within 50 m of its edge adds 250 m, a job's tiles reaching further do the same on loading): the map
went blank and the next autosave deleted every tile of the job. A tester's sprayer job lost the day's passes to
one obstacle deleted (Couto da Ribeira, 20 Nov 2026). With worked area on the grid, `SetFieldBounds` now grows
the grid to hold the box too and keeps what is painted (`GrowBoundsToHold`, `ResizeKeepingCoverage`, the copy
painting near the edge uses); an empty grid takes the box as before, and a field closing clears the bounds first
(`ClearFieldBounds`), so another field starts empty. The last boundary deleted with worked area on the map keeps
the grid as well. Tests: `CoverageBoundaryEditTests`, `DeleteFieldAndBoundaryTests`.
What the threads that take no lock read (the U-turn step's worked passes, `IsPointCovered`) is one object replaced whole
once the grown grid has the worked area in it (`_readGrid`, `CoverageBits`): read field by field, a GPS cycle in the middle of a
growth read painted ground as not painted, or past the end of the bits, and was lost (the beta robot, simulator, 23 Dec 2026;
official develop the same). Tests: `CoverageReadWhileGrowingTests`.

### The elevation log is the ground under the tractor
`ElevationLogService` (fork only, 7 Dec 2026; phase 1 of the plan for steering a passive implement) writes each row of a
field's `elevation.csv` as the ground under the tractor: the antenna taken back down the tractor's up axis by its
height through the roll and the pitch (`GroundPoint` in `Models/GPS`: + roll right side down, as
`AntennaToPivotTransform`; + pitch nose up; a roll or pitch over 45° or not a number is 0), its latitude, longitude,
easting and northing too, with a `pitch` column last. It was the antenna's place less its height straight down: on an
8° side hill with a 3.2 m antenna, 0.45 m beside the ground it stood over. The tractor's receiver only, never the
implement GPS. Older rows (an empty pitch: written before the column) are read by
`ElevationLogService.Read` corrected from their own roll, pitch 0, and marked `Older`; AgOpenGPS's `Elevation.txt` rows are
imported marked (`agopengps` in the pitch cell: its fix already moved sideways by the roll, its heading radians, 88888 no
roll, its coordinates past 999.99 m with a thousands separator) and read as written, older ones imported before the mark
told by their headings (`LooksLikeAgOpenGps`; phase 8, `AgOpenGpsElevationGateTests`); a file with the older header gets
the column, empty on its rows, the first time rows are added. The reminder to switch elevation recording on with
passive implement steering waits for that setting (phase 8). Docs/FIELD_FILE_FORMATS.md. Tests: `GroundPointTests`
(Models), `ElevationLogServiceTests` (`Side_hill_points_land_under_the_wheels_within_2_cm`).

### Data quality: one monitor, many sensors
AgOpenWeb runs on many set-ups (a tablet on a cable, a board with the app on it, a phone as a second
screen), so it judges the data it is given instead of trusting the set-up: the data is fit to use or it is
not, whatever the cause. Everything is in `Services/DataQuality`. A **sensor** (`IDataSensor`) watches one
thing and says what it found (`DataReading`, `DataFinding`); it never repairs, drops or smooths data. The
**monitor** (`DataQualityMonitor`, built in `MainViewModel.DataQuality.cs`) reads every sensor once a second
and does the rest the same for all of them: the operator is told once when a sensor goes faulty (a toast,
and once more when it is good again), the log says `[Data] ...`, the status frame carries every sensor (the
status bar's fix rate goes red, System Data lists them under Data quality) and the bug report's
`system_info.txt` has a `Data quality` block. **A new check is a new sensor**: implement `IDataSensor`, add
it where its data passes (`GpsSentenceMonitor.DataSensors`, `IUdpCommunicationService.DataSensors`), and give
its name and finding a text in `js/network.js`; no new alarm, frame or dump code.

The sensors:
- `StreamQualityMonitor`: does a periodic stream arrive as it is sent? The GPS fixes, PGN 253, 211 and 240
  (PGN 237 is measured only). Over 10 s the usual wait is the median and the mean is the window over the
  count: equal when nothing is lost, the median staying at the sender's interval when packets are lost (the
  share missing is `1 - median / mean`), and falling to nothing when they come in bursts (Wi-Fi). 10 %
  missing for 15 s is a fault, under 5 % for 15 s ends it (#922).
- `FixTimeSensor`: is every position newer than the one before? It reads the receiver's own time on each
  position sentence (PANDA, PAOGI, KSXT, GGA, GNS, HPR; each kind against its own last one). A position
  that comes a second time or late reads as a reverse and takes AutoSteer off; it is what a module heard on
  two links looks like (cable and Wi-Fi, #900), and it does not show in how the fixes arrive. A good link
  gives none, so 5 in a minute is a fault and a minute without any ends it. A sender that emulates a
  receiver must put an advancing time on its sentences (the scenario rigs do).
- `FixRateSensor`: does the receiver send as often as the app is set up for (`Connections.GpsUpdateRate`,
  10 Hz)? It takes the sender's own rate from the arrival sensor (the usual wait, so not what a link
  loses): a stream at half the rate arrives "evenly". Under 80 % of the expected rate for 15 s is a fault.
- `RefusedSentenceSensor`: do the sentences arrive whole? A sentence the app decodes that fails its checksum
  or whose fields do not read was damaged between receiver and module. 5 in a minute is a fault (the rule
  the counting sensors share, `RecentEvents`). A kind the app does not decode is not counted.

One message per cause: a sensor may name another that sees the cause of what it sees (`ExplainedBy`), and
is not reported while that one is faulty. A damaged sentence is also a position that did not arrive, so the
GPS arrival sensor yields to `RefusedSentenceSensor`.

**A warning only for now**: nothing is switched off, and nothing is repaired. Faulty data is put right where
it comes from (the cable, the set-up), never filtered or smoothed in the app.

### The simulator never steers the module
The steer module stays on the network while the simulator runs. While the simulator is the chosen GPS
source (`GpsPipelineService.SetSimulatorEnabled`, from the moment it is chosen) `VehicleState.SimulatorHoldsSteering`
is set (`IAutoSteerService.SetSimulatorHoldsSteering`) and `PgnBuilder.BuildAutoSteerPgn` sends status 0:
the module would open the lock valve and steer a parked tractor to a simulated line. AutoSteer stays
engaged in the app, so the simulator follows the line, and the red "module not steering" button is not
shown. Turning the simulator on or off (the receiver's fix arriving does it too) takes AutoSteer off
first. Free Drive is the operator's own test of the steering and still sends status 1; PGN 239/229
(sections, lift) still go to the machine module, as a bench test of a sprayer needs. The hold is the
app's simulator, not the label on a fix: the scenario rigs feed their own fixes as
`GpsSentenceType.Simulator` with the simulator off, and are steered.

**Bench choice** (a steering motor on the desk): the sim bar's *Bench* button (`sim.driveSteering|1|0`,
`MainViewModel.IsSimulatorDrivingSteering`, `GpsPipelineService.SetSimulatorSteersModule`) lets AutoSteer
on the simulator send status 1. Shown only with the simulator on and a steer module answering, asked
before it goes on, red while on (`statusBar.simDrivesSteering`). From a screen it is taken only with a steer module
answering then (`MainViewModel.RequestSimulatorDrivesSteering`). Never saved; dropped when the simulator
is turned off and when the steer module goes silent; a change takes AutoSteer off first. The web client
harness reads PGN 254 on the simulator, so its rig makes this choice (`WebClientRig`). Fork only.

### The steer module's switch
With the steer switch / button set (`AutoSteer.ExternalEnable`), PGN 253's steer bit turns AutoSteer on and off
(`ModuleCommunicationService.CheckSwitches`, as AgOpenGPS). The module's bit also follows the engage the app sends
it, so for `MainViewModel.ModuleAnswerSeconds` (1 s) after the app took AutoSteer off for a reason of its own (a
guard, the screen button), the module reporting "steering" is its answer to that engage, not the operator
(`IsModuleAnsweringTheApp`): a guard going off as AutoSteer went on was followed by 13 s of on and off, two sounds
each time (Button, a bench module with the simulator driving it). After the module's own stop (its button, a
kickout) the next press counts at once. Fork only.

**A stop that answers the app's own pause** (fork only): while reversing with Steer in reverse off, or while a single
antenna can't yet tell the direction, the cycle pauses the steering (PGN 254 status 0, AutoSteer still on), and a
module with its switch set to Button or None takes status 0 for the screen's button: the AiO latches its switch off
(`steerOffByProgram`, its log "Autosteer OFF: by the program") and reports "not steering". The app said "Steer module
stopped steering (kickout, switch or button)", and a tester looked at his hands and his button twice with the pressure
at 12 % (an olive grove, 4 Dec 2026). The cycle now gives the cause (`IAutoSteerService.SetSteerPaused(SteerPause)`),
the service keeps it for `ModuleSteeringStop.PauseAnswerSeconds` (1 s) after it was last asked (`RecentSteerPause`:
the module answers on its next PGN 253), and a stop within it is named by `ModuleSteeringStop.Why`
(`Services/AutoSteer`, pure): "AutoSteer off: reversing (Steer in reverse is off)" with Button, nothing said and no
sound with None (it steers again when the app asks), and as before with Switch (the module reads its own pin). A press
of the module's button while reversing is told as the pause too: the module can't tell them apart. After Sourcery's
review of fork #504 (5 Dec 2026): with the kickout sensor in use at its trip point the stop is the module's own kickout,
pause or no pause (`ModuleSteeringStop.SensorTripped`, the rule the app's own kickout goes by: named as the pause, a
module with no switch said nothing), and the pause's cause and the time it was last asked for are one word
(`AutoSteerService.PauseStamp`: two fields read one after the other could give one pause's cause with the next one's
time). Tests: `ModuleSteeringStopTests` (the rule, the second, the real cycle reversing and what PGN 254 says then),
`AutoSteerOffReasonTests`.

### A module heard on two network links
An installation fault (a tablet on cable and on Wi-Fi to the modules' router): every broadcast comes once per link,
the Wi-Fi copy late (1.49-1.73 s, 8 every 205 ms, half lost, measured on a tester's router 22 Nov 2026), and on a
tester's Puma (20 Nov 2026) late fixes read as reverses took AutoSteer off over and over. The app refuses to work
with it, as Chris asked on official #900: `UdpCommunicationService` asks each socket but the loopback one for the
link a datagram came in on (IP_PKTINFO, `BeginReceiveMessageFrom`), and `TwoLinkDetector` (`Services/Network`)
finds a module on two links (10 datagrams in a row on each, no gap over 1 s; never one stray datagram). While it
is, nothing from that module is used and `MainViewModel.UpdateSecondLinks` holds the control-ended safe state
(`OnBrowserControlEnded`); the page shows a box over the map (`#twolinks`) naming both links, and on cable and
Wi-Fi only "turn the Wi-Fi off and keep the cable" (`SecondLink.CableAndWiFi`: module data needs the cable). It
clears 1 s after one link goes quiet. Where the system does not give the link, everything is used, as before.
After Sourcery's review of fork #328 (6 Dec 2026): one detector serves every socket that gives the link (the module
port and the GPS ports, `UdpCommunicationService._linkDetector`: one per socket, a module heard on two links through two
sockets was never found), only what the app uses counts (`TwoLinkDetector.IsModuleData`: a PGN with its header or a GPS
text line, so a stranger's datagrams on two links never stop the app), a module is followed on up to 4 links
(`MaxLinks`: on a third, two of them were one record), a run counts up to the 10 a finding needs and stays there, and
with 64 senders followed the quietest one never found gives its place (`ForgetOne`; the list was cleared, and a module
held back was used again); the hold never leaves the 100 ms module loop (a failure is logged and tried again at the next
tick: the loop's catch is outside its `while`, so a throw there stopped it, the GPS-lost check with it), and asking for
the links allocates nothing with none found.
Docs/ARCHITECTURE.md has the rule, the measurements and the Linux checks. Tests: `TwoLinkDetectorTests`,
`TwoLinksTests`. Fork only: the code of official PR #900 (branch `fix/udp-second-link-copies`), which Chris closed
on 25 Nov 2026 in favour of official #944 (*Data quality: one monitor, many sensors*, above): there `FixTimeSensor`
only warns when positions come a second time or late, and nothing is stopped. The fork keeps the stop (Renato,
25 Nov 2026) and runs #944's sensors beside it: a module on two links is held by `TwoLinkDetector` first, so the
sensors see only the datagrams that are used. It replaced the fork's `LinkCopyFilter` (#296, #316), which dropped
the copies and kept working. Fork status frame: the two-link fields come after `LineTune`, #944's `DataQuality`
after them, the implement's GPS (`ImplementGps`, below) after that, and the frame's tail last (one field after another,
always written, a new one last; the page reads each only when the frame has it: `LineTuneFrameTests`); at a sync keep the
fork's stop, its detector and this order. The tail so far: "both ways compared" (u8), then the job's work time and its time
with a section on (f64 each), then the implement's roll zero by turning round (u8, f32, f32) and its card's live checks, turn
and spot (u8, f32, f32, f32), then where a trailed implement's sections are placed (u8, f32), then Smart WAS's share with a
section on and its samples left out, not straight and for the GPS fix (f32, i32, i32), then the implement's own steer angle in
work (u8, i32, f32, f32, i32, u8, f32: *Each implement's own steer angle in work*, below), then the ground painted and the
work time since the app was opened (f64, f64: *The field card's Session row*, below), then the tractor's roll zero card
(u8, u8, f32, f32, u8, f32, f32, f32: *The tractor's roll zero by turning round*, its card, below), then the 100 Hz
control loop's delivered rate (f32, f32, f32, u8: official #1074's fields, the dev line's TICK; official writes them right
after `DataQuality`), then the installer lock (u8, u32, f32, f32: *The installer lock*, below), then the
way to the base (f32, u8 virtual, u8 by radio: *RTCM forwarding*, below). **The Config frame has a tail too**
(5 Dec 2026, after the buttons hidden; so far the field card's background, i32, then the tool's steer angle in work, f64, then the machine pictures: the vehicle's and the tool's chosen pack, two strings, and the packs, i32 count and one entry each, then the XTE display filter's minimum deviation and deviation duration, f64 each, then Tool › Tram's tram passes highlighted and the first of them, u8 and i32, then the quick buttons on the bottom bar, u32): a setting added from then on goes there, last, whatever part of the frame it belongs to. Fork #568
first wrote those inside the field data block and the Display part, and a page from before it (a tab left open over an
update of the host) read every field after them from the wrong place (Sourcery on fork #568; `FieldCardFrameTests`).

### The simulator's wheels stop at the lock
The simulated tractor steers no further than AutoSteer › *Max Steer Angle* (`VehicleConfig.MaxSteerAngle`; fork only).
The sim bar's slider went to 40° and its L / R keys further, whatever the tractor's own lock, so the simulator turned
tighter than the tractor can and a trailed implement folded onto it (a tester's seed drill, 1 Dec 2026). The rule is
`GpsSimulationService.LimitSteerAngle` (never past 80°, where the tangent runs away; 40° with no usable setting), at
four doors: the simulator's own step (`Tick`, the store given by injection, its smoothed angle too, so a lock set lower
under a turn holds from the next step; a simulator built without one, a test's own, is not limited), the view model's
`SimulatorSteerAngle` (the slider, the keys, guidance, and the lock set lower, so raising it again does not swing the
wheels back to the angle asked before: the number kept is the number driven; the operator's own angle kept while guidance
steers is held too, `_simManualSteerAngle`, so AutoSteer going off after the lock went down and up again does not bring it back), the screens' copy (`SceneProjector.SimulatorWheels`: the front wheels drawn and the sim bar's number, right
also when the lock is set under an angle already steered) and the slider's range on the page (`applySimSteerLock` in
`js/sim-bar.js`, from the Config frame). Tests:
`GpsSimulationSteerLimitTests`, `GuidanceTests` (`SimulatorSteerAngle_IsHeldToTheTractorsLock`, `Sim_LockSetLowerWhileGuidanceSteers_...`),
`SimulatorWheelsOnScreenTests` (RemoteServer).

**The simulator drives the tractor in the vehicle profile** (fork #573, 5 Dec 2026; Renato: "the simulator must use the
values entered, not arbitrary ones"). AgOpenGPS's CSim turned every tractor as one of a 2 m wheelbase with its degrees 5 %
short, its wheels up to 180°/s, and moved the GPS fix as if it were the rear axle: the Maxxum (2.7 m, 23°) turned on 5.0 m
in the simulator and on 6.4 m in the field. Given the store, `GpsSimulationService` simulates the rear axle, turns it on
Vehicle › Wheelbase at the true angle, turns the wheels no faster than AutoSteer › wheel speed (15°/s when not measured)
and sends the fix where Vehicle › Antenna puts the antenna (`AntennaAt`), which the GPS cycle takes back to the axle;
without one (a test's own) it is CSim's. With Dual GPS off the app takes the heading from the antenna's travel, on the
simulator as on a tractor. After Sourcery's review of fork #573 (5 Dec 2026): the wheelbase is held to the setting's range
(`Wheelbase`, 0.5 to 20 m: next to nothing in a profile file turned the tractor thousands of times round in a step), a
heading is brought into one turn by the remainder (`NormalizeHeading`: the loop never ended for an infinite one), a step's
time that is no number or negative is no time passed and a speed that is no number moves nothing (the fix still sent), and
the wheels shown start straight when the simulator is turned on again (`State.Simulator.WheelAngle`). Tests:
`GpsSimulationProfileTests`, `SimulatorFixThroughGpsCycleTests` (the simulator's fixes through the real GPS cycle),
`SimulatorTests` (ViewModels).

### Realistic roll, pitch and side draft in the simulator
The sim bar's tick box *Add realistic roll, pitch and side draft* (`sim.realistic|1|0`, `IGpsSimulationService.IsRealistic`,
`SimulatorState.IsRealistic`, the Status frame's last byte; not saved, no settings; fork only, phase 7b of the passive implement
steering plan, T asked it be one tick box and average conditions only, 8 Dec 2026). Ticked, `GpsSimulationService.Tick` runs
`RealisticSimulation` (`Services/Simulation`) instead of CSim: phase 5b's `DynamicRig` (the slide simulator's physics, moved to
`Models/SlideWorld` with their namespace `AgOpenWeb.SlideSimulator`) built from the vehicle and tool profiles, on an
`AverageField` (gentle side hills, swells and bumps, 2 to 3° of roll, seeded by the field's place to 0.01°, so the same place has
the same ground), at 2 ms steps with the time owed carried from tick to tick. The fix is the antenna's, leaning with the roll and
following the ground's height; the IMU roll and pitch are the rig's. A trailed or TBT implement sends its own `$PANDA` (no time,
`W1`) ten times a second through `ImplementSentence` to `ImplementGpsService.TakeSimulated`, as a board on UDP 9990 from the
loopback: that opens the listener without Network IO's setting and lets it go 2 s after the last one, and at 10x the sentences
are spaced 25 ms. Unticked, or with no profile, the simulator is CSim as before. Tests: `RealisticSimulatorTests`,
`ImplementGpsServiceTests` (`The_simulators_implement_...`), `AverageFieldSignatureTests` (SlideSimulator), the frame tests.
**The simulator's turn and its wheels** (10 Dec 2026): each simulator fix carries the tractor's yaw rate
(`SimulatedGpsData.YawRateDegS`, the heading's own turn over the step; the rig's with the tick box) as the IMU's
(`GpsData.ImuYawRate`), and its front wheels as `GpsData.SimulatorWheelDeg`, which the steering for the implement takes in
place of the steer module's wheel angle (`GpsPipelineService`, step 10b; a module answering with the simulator on reads a
parked tractor's wheels). It had a yaw rate of 0 and no wheels, and the implement's model drove every bend as a straight:
T saw the simulator miss the precision reported, a 6 m drill 15 cm off a 60 m bend against tractor-only's 6, 29 against
19 on a 25 m one; with both, 0.9 and 3.3 cm. Tests: `ImplementSteerFullRigTests` (`Round_a_bend_...`),
`RealisticSimulatorTests` (`Each_fix_says_how_fast_the_tractor_turns_...`).
**The implement's GPS without the tick box** (11 Dec 2026; T: "it says no implement GPS when I try to engage AutoSteer in
the simulator"): only the realistic simulation sent the implement board's sentences, so unticked, steering for the
implement had no implement fix and took AutoSteer off as it went on. With Network IO › Implement GPS on, CSim's tractor now
pulls the profiles' implement too (`SimulatedImplementGps`, `Services/Simulation`: the app's own chain, `ChainModel` from
`ProfileChain.From`, trailed, TBT or mounted, on firm level ground with no slip; the tractor's place and heading CSim's at
every step) and sends its `$PANDA` ten times a second, as the realistic one does (`SimulatedImplementGps.Panda`, which both
use). The realistic rig puts a trailed implement's antenna where Network IO says (it was at the implement's axle whatever
the measure), and gives a mounted one a receiver with Implement GPS on. Tests: `ImplementSteerFullRigTests`
(`Without_the_realistic_tick_box_...`: a 25 m bend 2.6 cm mean against tractor-only's 32.6).

### Steering the tractor for the implement
Network IO › Implement GPS › *Steer the tractor for the implement* (`Connections.ImplementSteerEnabled`,
`implementSteer.set|1|0`, AppSettings, **off by default**; fork only, phase 8 of the passive implement steering plan). On
an AB line or a curve, AutoSteer on, going forward, the wheel angle is the planner's, holding the implement's working
point on its pass (`ImplementSteerCore` in `Models/ImplementSteer`, the slide simulator's validated core, which its
steerers now wrap: the gates' numbers unchanged). The cycle runs it in `ImplementSteerStep` (`Services/Pipeline/Cycle`,
step 10b before the guidance; its stop check, 11b, after) and `GuidanceStep` takes its angle through
`IImplementLineSteering`. **Phase 9** (10 Dec 2026): every other path AutoSteer drives with Pure Pursuit is steered for the implement too, through `TrySteerPath` (`GuidanceStep.SteerForImplement`): the contour pass and a recorded route as the working point's own line, and a path planned for the tractor's rear axle (a U-turn, the way onto a pass, the way to a recorded route) as the path the working point draws behind the tractor driving it (`PlannedPathTarget`: built once per path, read onto the planner's line as a target beside it, `LinePreview.SetTarget`; on a straight it is exactly 0 and the line is read as one, to the last digit; once the path ends its last stretch is read onto the pass's line, `FillOnto`, so the implement still settling from the turn is not taken for an error of the line). The line is read from where the tractor is on it (`LinePreview.Anchor`), not its start: a U-turn's two legs lie a pass apart. The path's own guidance still says where it ends and what the guards read (the angle steered is the one they follow). **The S beside a hard fence keeps the app's own steering**: held to the working point's path behind it, the drill swung 11 cm over the fence after it against tractor-only's 3. On a planned path steered for the implement and for 30 m after it (`ChainEstimator.OnPlannedPath`, `HoldWanderAfterMetres`), the estimator holds the receivers' wander and its biases (a Schmidt update), taken back to 2 s before the path began: a U-turn's error is the model's, and learned as wander it was carried onto the next pass. Lines and curves are never held, however tight (a hold by tightness caught the gates' 25 m S-curves and moved them by up to 1.9 cm), and give phase 8's numbers to the last digit. The error-growing stop is fed on a planned path the error beyond what the planner predicted (`ImplementSteerStep.GrowingMeasure`: joining a pass from the headland it expects the first 0.8 m). The rigs (`ImplementSteerTurnRigTests`, the realistic simulator, a 6 m trailed drill): a keyhole U-turn 34 cm mean and 69 cm at the 95th percentile from the implement's planned path against tractor-only's 37 and 88, the next pass's 95th percentile 4.0 cm against 7.8; the way onto a pass, the first 40 m of crop 6.8 cm mean and 15.0 p95 against 10.4 and 16.1; the S beside the fence and the pass after it as phase 8 (T: U-turns need not be precise; never at the cost of lines and curves).
Pure Pursuit only. The machine is the profiles (`ProfileChain`; a measure missing is a reason, never a guess). Switching
on is refused with AutoSteer on, a measure missing, no fresh tractor fix, no tractor roll or no RTK
(`ImplementSteerService.Set`, `Services/Implement`, host loop, its own 5 Hz timer). Every stop (`SteerStop`: implement fix
lost, implement or tractor not RTK, tractor roll lost, implement roll lost, planner failed twice, wheels not following for
2 s, error growing) takes AutoSteer off with the alarm, a toast and an `[Implement steer]` block of the last 10 s; it never
falls back to plain line guidance. Coming onto a line (AutoSteer on, another pass, a planned path
ended) *error growing* is judged against the plan's forecast made 2 s before for now, and against the nearest the implement has
been plus the tractor's turning radius and the rig's length, until the implement is within 0.3 m and expected to stay there
(`ImplementSteerStep.GrowingMeasure`): a drill swung round by a turn by hand goes on further off for seconds as planned, and it
took AutoSteer off 10 to 12 m after it went on (T, 10 Dec 2026). Tests: `ImplementSteerFullRigTests`
(`AutoSteer_put_on_after_a_turn_by_hand_...`), `ImplementSteerStepTests` (`A_steering_that_turns_the_wrong_way_...`). The host loop and the cycle meet only through `ImplementSteerLink` (settings and view
replaced whole, fixes and stops queued; the implement receiver hands it each fix as heard, `ImplementGpsReceiver.Heard`).
What each vehicle and tool pair learned (`MemoryGainState`) is kept in `<data folder>/ImplementSteer/<vehicle>+<tool>.json`; with the simulator as the GPS source in
`<vehicle>+<tool>+simulator.json` (`ImplementSteerService.SimulatorPairName`, `IGpsPipelineService.IsSimulatorEnabled`), so
the simulator's lessons never reach the field (`ImplementSteerServiceTests`).
**Reset implement learning** (Tool › Type, `implementSteer.reset`, `ImplementSteerService.ResetLearning`; T asked 17 Dec 2026): the
button shows only while the setting is on, asks first, and deletes the file of the pair in use (the simulator's own while it
drives; no backup, no other pair touched), empties the live copy and starts the cycle again with nothing learned. Refused
with AutoSteer on or the setting off, with a toast. The host loop replaces the settings, then moves `ImplementSteerLink.Resets`
on; the cycle reads the count before the settings, rebuilds on a new count and keeps what it learns only while its count is
current (`TryKeepLearned`), so a copy made just before the reset is never written back. The ground map is not touched.
Tests: `ImplementSteerServiceTests` (`Reset_...`), `ImplementSteerStepTests` (`A_reset_makes_the_cycle_...`).
The Status frame ends with `ImplementSteerDto` (after the simulator's realistic byte); the map draws the predicted path
(`implementSteerPathSk`). **Which distance is whose** (10 Dec 2026, T: "how do I know which number is the implement's and which the tractor's"): with it on and the implement's distance from the line known, the light bar's big readout gets a small green *Tractor* on its left (`lb-who`) and, under it, the implement's own distance in the predicted path's cyan (`#lb-impl`, "Implement: ◀ 3 cm", its arrow the way to steer as the big readout's; `updateImplementLine` in `js/overlays.js`); Network IO names both. **The implement's roll** on the roll gauge: with a board that sends roll, a cyan bar under the tractor's green one and the implement's degrees under the gauge (the gauge's own number is the tractor's) (`renderRoll` in `js/hud-tools.js`, from `implementGps.rollUsed`); no roll sensor, the gauge as before. AgOpenGPS's `Elevation.txt` rows are read as AgOpenGPS wrote them (*The elevation log is the
ground under the tractor*). Docs/GPS_RECEIVERS.md. Tests: `ImplementSteerStepTests` (every stop), `ImplementSteerPipelineTests`,
`ImplementSteerFullRigTests` (the realistic simulator through the real cycle: 2.4 cm mean against tractor-only's 5.8),
`ImplementSteerServiceTests`, `ProfileChainTests`, `LineWindowTests` (Models), `AgOpenGpsElevationGateTests` (slide simulator).

**The stronger learning** (fork only, phase 11, 10 Dec 2026): beside phase 7's linear model (`MemoryGainLearner`), a sparse
Gaussian process (`SparseGp`, `Models/ImplementSteer`) fitted to the same 2 s replays' misses, as a change of the
implement's live bias with the conditions ahead (`SlipFeatures`: cross slope, grade, v²κ, curve, speed, η; read 2.5 s
ahead, `LinePreview.TakeLearnedFrom`, held to 3°). `LearnedSlip` keeps the replays, starts trainings (every 2 minutes,
on `ImplementModelTrainer`'s low-priority thread: registered in `BackendServices`, joined to the cycle by
`ImplementSteerLink.Trainer` in `WebBackend.WireCrossServices`, started and stopped by `WebBackend`; a rig without it
trains in the cycle) and decides where a model steers: beating the linear model on the replays in a part of the field
(straight or curve, level or side hill) earns an on/off trial there (`Steered`, 10 s turns), and only a trial won makes
it used. Its state goes with `MemoryGainState.Slip`. Docs/GPS_RECEIVERS.md. Tests: `StrongerLearningTests` (Models),
`ImplementModelTrainerTests`, `StrongerLearningGateTests` (slide simulator, category `StrongerLearning`).

### Field trials of steering for the implement
Phase 10 of the passive implement steering plan (fork only). The implement GPS day file ends with the columns a trial is
judged by (`ImplementGpsLog.Header`: `impl_xte_cm`, the working centre against its own pass, `PassLateral.RightOf` on
`GuidanceSnapshot.ToolPass`; `impl_steer`, `impl_steer_est_cm`, `impl_steer_pred_cm` from `ImplementSteerLink`;
`profiles`; `autosteer_off`, the cycle's `DisengageReason`, and `told`, the `[Screen]` lines through
`ImplementGpsService.Told`, each on one row only: `ImplementTrialColumns`). The slide simulator reads a day
(`FieldTrial.cs`: `FieldTrial.From`, `TrialReplay`, `TrialJudge`; `--trial day.csv`), drives each stretch again on the
ground the tractor's roll gives and judges it: matches the simulator, never worse than tractor-only on the same pass,
every stop with a reason. Tests: `PassLateralTests` (Models), `ImplementGpsTrackerTests`
(`The_file_measures_the_implement_against_its_pass...`), `ImplementGpsServiceTests` (`The_days_file_says_how...`),
`FieldTrialTests` (SlideSimulator).

### The simulator's 10x is a time-lapse
The sim bar's 10x (`IsSimulatorSpeed10x`) runs time ten times faster at the speed shown, not the tractor
ten times faster: at 100-250 km/h the look-ahead, the U-turn trigger and the simulator's steering failed,
and the simulator drove on through the fence (official issue #726). `MotionClock` (`Models/Timing`) is
`Clock.Current` run `SimulatorTimeLapse.Scale` times faster while the simulator and 10x are both on
(`MainViewModel.ApplySimulatorTimeLapse`), and only the vehicle's motion reads it: the estimator's stamp
on each fix (`GpsData.MotionTimestamp`, else `MotionClock.GetTimestamp()`), the 100 Hz control loop's
tick and the render pull's pose (its `RenderPoseMs` stays real: the web client's timeline). NTRIP, RTCM,
module silence and logs stay on real time. `SimulatorTimeLapse.Advance` drives the simulator up to the
motion clock's now in its own 1/30 s steps (`IGpsSimulationService.Tick(steer, dt)`), every third step a
fix stamped with its instant; the pipeline processes those fixes inline, none skipped
(`IGpsPipelineService.SetSimulatorTimeLapse`), and the VM applies each result inline
(`OnGpsCycleCompleted`), so the steps after a fix are steered by it, as at 1x. The section timers count
control ticks, so `SectionControlService.TickHz` is the loop's rate / 10. More than 2 s behind (a slow
PC) the tractor waits instead of jumping. A new backend and `StopBackgroundLoops` put the clock back to
real time (the process outlives the backend on Android and iOS). Tests: `SimulatorTimeLapseUTurnTests`
(the same U-turn at 1x and 10x; the old 10x drove 1.7 km on past the fence), `SimulatorTimeLapseTests`,
`MotionClockTests`. Fork only: at a sync keep the fork side in the simulator files. Fork Extras › *The simulator's 10x
is a time-lapse* switches it off (10x then drives ten times faster, as official; *The Fork Extras page*, below).

### The pose between two fixes
The 100 Hz control loop (`MainViewModel.OnControlLoopTicked`) reads the pose from `PositionEstimator.GetPose`: the
last fix moved on by its speed and turned on by a yaw rate the estimator derives from the heading change between
two fixes (the sentence's own yaw rate field is not used). That pose places the implement (`ToolPositionService`):
the sections, the coverage and the hard fence and hard obstacle guards read it. The time between two fixes is the
receiver's own (`GpsData.FixTimeCentiseconds`, the time of day on the fix's position sentence, set by
`AutoSteerService` for every fix: `FixTimeSensor.TimeOfDay` of a one-sentence fix, and for a fix of several
sentences its own epoch's, `NmeaEpochAssembler.LastFixTimeCentiseconds`, since an epoch can be closed by the first
sentence of the next one, which carries the next time; `PoseSnapshot.FixTimeCentiseconds`), not the time between their
arrivals: two fixes that reach the app together (a Wi-Fi link that holds packets back, a harness feeding fixes
faster than real time) are still a tenth of a second of driving apart. Over the arrivals a 7 deg/s bend read as
some 450 deg/s, and the pose predicted until the next fix turned an 8 m front boom 23 degrees round: the hard
obstacle guard read its end 0.85 m "in" an obstacle the boom was 1 m clear of and took AutoSteer off (the farm job
harness on Couto da Ribeira, pass 21, 26 Nov 2026; its fixes come ten at a time). The receiver's time is used only
after `PositionEstimator.TimedFixesToTrust` (10) fixes in a row each came with a newer time than the one before
(`FixInterval`): a fix with no time (the simulator, whose time-lapse stamps its own instants), the same time again
(a module heard twice, a receiver that writes its time to the whole second), an older one or one more than 2 s on
(`MaxFixIntervalCentiseconds`: a receiver that sets its clock, fixes lost) starts the count
again, and until then the time between arrivals is used, as before; the first rate by the receiver's time starts
the rate's filter afresh. A Unicore log (`#INSPVAXA`) has no time of day read from it, so its fixes keep the
arrivals. Tests: `PositionEstimatorTests`,
`GpsPipelinePositionEstimatorTests` (`Fixes_that_reach_the_cycle_together_in_a_bend...`), `GpsIngestTests`. Fork only.

### A GPS on a trailed implement
Network IO › *Implement GPS* (`Connections.ImplementGpsEnabled`, `conn.implementGps*`, in AppSettings, **off by default**;
fork only). The app models a trailed implement: it follows the tractor's pin and never slides. On a slope a trailed drill
slides downhill, and the model cannot know. A second AiO board on the implement, set to its *Implement* role
(renatorgr/Boards, firmware README "Implement mode"), sends its `$PANDA` / `$PAOGI` to **UDP 9990** and nothing to the
modules' 9999, so the steering never hears it. `ImplementGpsReceiver` (`Services/Implement`) listens there only while the
setting is on (`ImplementGpsService.SyncListener`, on the service's own 5 Hz timer; a port that could not be opened is
tried again every 5 s) and queues the fixes (`ImplementGpsSentence.TryParse`, `Models/GPS/ImplementGps.cs`). The
sentences carry no signature (nothing in this protocol does), so what it keeps out is counted and shown: **one sender
at a time** (the first heard, until silent 5 s; a second board in the role would be one implement jumping between two
places), the same fix a second time, and more than 50 fixes a second. On the host loop (`ImplementGpsService`, below)
each is put beside the **tractor's fix of the same receiver time** (`ImplementGpsTracker`: the tractor's last 40 fixes
kept, an implement fix waits up to 0.5 s for its own, else the nearest one, marked unpaired;
`GpsCycleResult.FixTimeCentiseconds`, and `DriftEasting/Northing` so the Offset Fix moves it as the tractor; the RTK
hold is **not** added, it takes out the tractor receiver's own step; a tractor fix the fix checks turn down only for its corrections, older than Max differential age, is taken too, as the app steers by it: on a tester's field with poor mobile signal the file lost the tractor for a minute at each NTRIP drop, ten times in 34 minutes, 3 Dec 2026; its quality is in the file's `tractor_fix`, and `tractor_checks` says `old_corrections`; no slip is taken beside it, `SlipTrusted`; one turned down for its fix quality or its HDOP is not taken: Sourcery on fork #467, any fix above quality 0 was). **Every fix heard is written; a pose is only
made when it can be trusted**: none without RTK on the implement's receiver (fix 4, or 5 drawn pale: `ImplementGpsTracker.HasRtk`, `not_rtk`; plain GPS after an NTRIP drop drew a tester's drill 1.5 m aside and turned 36°, Couto da Ribeira, 8 Dec 2026), beside a tractor fix more than 0.3 s off
(the tractor's GPS silent: it would be drawn where it is not), with no tractor fix, no plane, or a tool that is not
trailing (`ImplementGpsNoPose`, the file's `no_pose`, sent to the page as that short name and put into words there); the newest fix by its receiver's time is the one shown, with its reason, and an older one drained after it is only written (it measures no slip for the line shift either,
nor does a second fix of the same instant; older however far back while the newest was taken in the last 2 s, any time once
none newer has come for 2 s: a clock set back, another board; `ImplementGpsService.ReceiverTimeOrder`: a copy by a second
link drew the implement where it was a moment ago, Sourcery on fork #655).
It is then solved (`ImplementGpsGeometry.Solve`): a
trailed implement's centre line runs through the pin, so its heading is from the antenna to the pin (the model's hitch
point, placed by the tractor's GPS), after the antenna's height through the roll and its place on the implement are
taken out (*Antenna height*, *Antenna right of centre*, *Invert roll*, *Zero roll*); its working centre is the model's
distance behind the pin (`RigGeometry.ToolBehindPivot`) along that heading, and the result is that centre against the
model's: across (+ right), along, heading difference. A trailing tool only (not TBT, not fixed): otherwise the fixes are
heard and written with no pose. **It changes nothing the model does**: turns still use the model, and so do sections
and coverage unless the implement's GPS is trusted, and then they follow it with no setting to switch on (*Sections and painting where it really is*, below); steering the
tractor for the implement is a setting of its own (*Steering the tractor for the implement*, above). Upstream's *Move the
line so the implement stays on it* is not in this fork: the passive implement steering plan's phase 1 took it out, as it
works against the implement steering. It is drawn where it really is (the Tick ends with `ImplementPose`, relative to the model's implement
so it moves with it): the implement's picture and its hitch line are drawn at its real working centre and heading
(`renderToolShown` in `js/overlays.js`, eased in and out over 0.4 s; the model's place with no fix that is RTK fixed,
paired and under 2 s old, `ImplementGpsView.PoseReady`), and its receiver is an antenna drawn as the tractor's are
(`implementGpsSk` in `js/map-layers.js`, `gpsAntennaAt`; fainter when not paired or on RTK float; no line over the
implement; a plain dot with Map drawings off); the section strip is drawn there too only while the sections follow its GPS;
tests `ImplementShownOnMapTests` (17 Dec 2026, T asked), shown in Network IO (the Status frame's
`ImplementGps`, after `DataQuality` and before the frame's tail; `renderImplementGps` in `js/network.js`) and written, one row per fix, to
`<data folder>/ImplementGps/ImplementGps_yyyy-MM-dd.csv` (`ImplementGpsLog`: on a worker of its own, numbers with a
point; the columns in `ImplementGpsLog.Header`, raw and solved, so it can be solved again with other measures; a row
counts as written once flushed, one that is not is counted and shown; a day's file stops at 512 MB; switching the
setting off writes what was heard and lets the file go without the host loop waiting for the disk; the page gets the
file's name in the data folder, never the whole path). Its `xte_cm` and `pass` are the cycle's guidance while it has a line (`GuidanceSnapshot.HasGuidance`):
taken from the snapshot's `IsGuidanceActive`, which the cycle never sets, they were empty all day (the same drill, 3 Dec 2026).
With AutoSteer off the light bar's distance to the pass shown is written too, and the pass is written only beside a
distance to it (`GuidanceSnapshot.XteToPass`, set by `GuidanceStep`), as named, without the label's arrow: a U-turn's, a
way's, contour's or a recorded route's distance is to its own path (Sourcery on fork #477). Made to
measure how far a tester's no-till drill is from the model on his slopes before deciding what to do about it (steering the tractor
so the implement stays on its path is the work planned from it). At a sync keep the
fork's Tick and Status endings. Docs/GPS_RECEIVERS.md. Tests: `ImplementGpsTests` (Models), `ImplementGpsTrackerTests`.

**The implement's roll on the roll gauge** (7 Dec 2026; a tester asked how to see his drill's tilt beside the tractor's):
while the implement's GPS is heard (a fix in the last 2 s, `ImplementGpsView.Heard`, pose or not) the Tick ends with its
roll as used, after its zero (`ImplementRollDeg`, f32, + right side down, NaN while it is not heard; after
`ImplementPose`, read by the page only when the frame has it: `RemoteServerHost.ImplementRollProvider`, wired in
`RemoteServerWiring`). The gauge (`#rollgauge` in `index.html`, `renderRoll` in `js/hud-tools.js`) draws it as a thinner
orange bar over the tractor's green one and its value under them, smaller and orange (`roll-bar-impl`, `roll-deg-impl`,
hidden by their `display` attribute, so `placeCorner` leaves them out while hidden, and is run again when they show or
hide: a side card open over the gauge was measured without them, Sourcery on fork #648). Drawing only. Tests:
`ImplementRollGaugeTests` (RemoteServer: the frame, `transport.js` and `renderRoll` run in node).

**The implement receiver's card on the top bar** (17 Dec 2026; T asked for the tractor's GNSS card again for the implement):
a button (`#sb-implbtn`, "Impl") sits right after the tractor's fix button, shown only while Implement GPS is on, and opens
`#sb-implcard` (`renderImplementCard` in `js/overlays.js`): position, height, satellites, HDOP, fix, age, sentence, heading, roll
and rate of the implement's own receiver; dashes and a grey dot while nothing is heard; one card open at a time. The position,
height and HDOP are the Status frame's last part (u8 there, f64, f64, f32, f32: `ImplementGpsDto.Latitude` ...), read only when
the frame has it. Tests: `ImplementReceiverCardTests`.

**The implement's roll zero by turning round** (8 Dec 2026; a tester has no level place long enough for his tractor
and seed drill, and the drill rolls on its own about a horizontal pin at the tractor's arms, so only the spots its own
wheels stand on matter): Network IO › Implement GPS › *Zero by turning round* (`implGps.rollZeroTurn|start|second|cancel`,
routed by `RemoteServerWiring.ApplyImplementGpsCommand`, after the switched features' gates and before the wiring's switch, to `ImplementGpsService.RollZeroTurn`, host loop). The implement lifted and standing still,
its wheels' spots marked, the first press measures the roll as sent for 10 s; turned round with its wheels on the same
marks, the second press measures it again. The board's mounting error reads the same both ways and the ground's roll with
one sign each way, so the zero is the mean of the two (after *Invert roll*) and half their difference is the ground's
roll. The rule is `RollTurnZero` (`Models/GPS`, pure; fed every fix heard in `Drain`, looked at on the 5 Hz
tick): each way 10 s by the fixes' arrival, at least 50 fixes, none more than 2 s after the one before (the first, after the press), every one RTK
fixed (a dual's roll reads 0 without it) and with the antennas' heading (a `$PAOGI`; without it the turn and the spot
can't be checked, and an IMU's drifts), under 0.5 km/h (a speed below 0 is not) and within 5° of the way's first
heading, the roll's standard deviation at most 0.3° (0.03 to 0.07° on the tester's drill standing RTK fixed); the second
way's heading 180 ± 5° from the first's (off round, the ground's slope along the way leaks into the zero by half the
sine: 0.22° from a 5° slope at 5°, 0.86° at the 20° first allowed), the implement's centre line (the
antenna less *Antenna right of centre*) within 0.15 m across and 5 m along (an antenna ahead of the wheels moves twice that
far), the zero within the setting's 20°. A way refused (not RTK fixed, moved, silent 2 s, unsteady, too few) starts the
first way again or measures the second again with the first kept, as do the wrong heading or spot; the second way not
measured within 30 minutes starts again; a zero over the 20° starts again from the first way. The longitudes are taken across ±180. What belongs to the implement itself (a
tyre softer, its wheels or discs set deeper on one side) turns round with it and stays in the zero, so a zero on the wheels
and one on the discs may differ (the tester's question; hand test 238 compares them). After Sourcery's review of fork #651
(8 Dec 2026): a start while it is under way (a second press, another screen) is refused and what is measured kept; with the
port not open it says so; it is held to the board of the first fix the first way takes (a fix queued before the press, from a
board followed then, pins nothing; another board followed later, the first silent 5 s, stops it: two boards' mounting errors
are not one zero; each fix by the board it came from, kept with it in the receiver's queue); *Antenna right of centre* and
*Invert roll* are taken at its start for both ways, and they or the zero changed under it (a settings reset) stop it, the
zero then as set; a screen's change
of those two or of the zero is refused while it is under way (`ApplyImplementGpsCommand`, any screen); its record goes to the vehicle profile in use when it started (`CalibrationRecord.Vehicle`,
following a rename); a way refused at its first fix is kept too; the second way is not started after the 30 minutes;
*Zero roll (on level ground)* waits while it is under way; and AgOpenWeb closed between the ways ends it with its record, before
the calibration history stops (`ImplementGpsService.EndRollZeroTurn`, first in `WebBackend.StopServices`, on the host
loop: the history's stop hands a later record only to a next backend, and a desktop's exit has none; an end the host loop
had not begun when the stop's 2 s ran out never runs, as its record would be in no file, and one it had begun is waited
for up to as long again, then the stop goes on, and a start queued behind it is refused; once the stop has ended it or gone
on without it, nothing more of it is told, kept or recorded, not even the record of a zero whose telling was held
up then (`CloseTurnRecords`: the gate each record is added under), as a tick queued behind a host loop held up would after the
history stopped); each press marks the receiver's queue (`ImplementGpsReceiver.Queued`, the number of the last fix
queued; each fix numbered and queued in one step) and only a fix queued after it is that way's, whatever time it carries, not even one heard in the press's own
millisecond; another tool profile in use (loaded, renamed or saved under another name) stops it, as the two ways may be two
implements; its record keeps the antenna height of its start; the settings it goes by changed are looked for on the 5 Hz look
too, so a reset with no fix coming does not leave them refused until one comes; Implement GPS switched off stops it before the fixes still queued are
taken, so they never end it with a zero kept (a stop never keeps one); a zero kept that can't be saved (the save's own answer, `IConfigurationService.TrySaveAppSettings`, or with
no settings service) is told so and recorded all the same, in
force until AgOpenWeb closes. The card drawn and
its buttons pressed are run in node (`renderRollTurn`, `renderImplementGps`, the handlers). The zero kept goes into `Connections.ImplementGpsRollZero`, saved
(`IConfigurationService`, injected), told as a toast (`ImplementGpsService.Notice`, joined to `ShowToast` in the wiring)
and logged; every end with something measured is a calibration record (`CalibrationKinds.ImplementRollZero`: both ways'
roll, sd, count and heading, the zero before and after, the ground's roll, the turn, the distances, a way refused so far;
never the place). The button and its hint follow the step (`implGpsTurnTexts` in `js/network.js`); the step, the first
way's roll and the seconds to go end the Status frame's tail (u8, f32, f32 after the job's two times; `transport.js` reads
them only when the frame has them). *Zero roll (on level ground)* stays as it was.
**Its own card** (the same tester, 8 Dec 2026: with no marks on the ground, how does he know he is within 5°?): Network IO's
*Zero by turning round…* opens `#rollturn` (`renderRollTurn` in `js/network.js`, drawn every frame from `renderSettings`; a
sub-panel of Network IO with no scrim, so the map shows while the implement is turned round; any screen opens it, one that
only looks sees it), which holds the button for both ways and Cancel. It shows the checks every fix of a way must pass on
the last fix heard (heard in the last 2 s, RTK fixed with its roll read, the antennas' heading, standing still) and, once the first way is
measured, the turn in degrees, a bar from 20° left to 20° right of turned round with the 5° taken in green, and the
implement's centre line from the first way's spot across and along, each red or green by the end's own rule
(`RollTurnZero.Checks` and `Live`, the same `RollTurnLive` the end judges by; the static `IsRtkFixed`,
`HasDualHeading` and `IsStill` are `Add`'s). The service looks on the last fix the queue gave (`_liveFix`, not the paired
sample, which waits for the tractor) at each view, with the settings the run started with while it is under way; the
view's `TurnChecks`, `TurnOffRoundDeg`, `TurnApartAcrossM` and `TurnApartAlongM` end the Status frame's tail (u8, f32, f32,
f32, after the step; NaN before the first way, 0 and NaN with Implement GPS off). Tests: `ImplementRollTurnZeroTests`
(Models: the card's checks and turn too), `ImplementRollTurnZeroServiceTests` (ViewModels), `ImplementRollTurnZeroFrameTests`
(RemoteServer: the frame, `transport.js`, the card drawn and its buttons, in node).
**The tractor's roll zero by turning round** (8 Dec 2026; the same tester: ground that looks level may not be, and the
drill's way worked well): the steer wizard's Roll step has *Zero by turning round* beside *Zero Roll*
(`wizard.action|TurnRoundStart`, `TurnRoundSecond`, `TurnRoundCancel` on `RollCalibrationStepViewModel`), the same rule
(`RollTurnZero`, which was `ImplementRollTurnZero`; a fix of either is a `RollTurnFix`) on the tractor's own fixes: RTK fixed,
the antennas' heading (the receiver's, plus *Dual heading offset*), standing still, 10 s each way, then turned round 180 ± 5°.
The spot compared is the rear axle's middle (the antenna less *Antenna offset* right and *Antenna pivot* ahead), within 0.15 m
across and **0.25 m** along (`RollTurnZero.MaxApartAcrossM`, `TractorMaxApartAlongM`; the rule's `MaxAlongM`, the implement's 5 m): the rear
wheels go back on the marks, swapped, since the front axle oscillates. The roll is the one the app uses after *Roll zero*
and *Invert roll* (`GpsData.ImuRoll`, the sentence's roll or a fresh IMU roll; `GpsData.RollRead` false when there is none,
refused as no roll), so the zero is taken back out to the roll as sent; the zero kept is the mean of the two ways, put in
`Ahrs.RollZero` at once and saved by the wizard as its *Zero Roll* is (the step counts it as touched). All of it is
`TractorRollTurnZeroService` (`Services/AutoSteer`, registered in `BackendServices`, started by `WebBackend.StartServices`
after Implement GPS and stopped by `StopServices` after the implement's, its end and record on the host loop; its class
comment states its thread): the fixes from `IGpsService.GpsDataUpdated` (the receive thread) go to the rule under its gate,
its news is told on the host loop, the step's command delivers what is waiting first, so a zero is never lost; it looks
only while the Roll step is shown (`Watch`), and leaving the step, another vehicle profile, *Invert roll*, the zero, the
antenna's place or the dual offset changed under it stop it. The wizard gets the service at `wizard.open`
(`SteerWizardViewModel.RollTurn`; MainViewModel unchanged). Every end with something measured is a calibration record
(`CalibrationKinds.RollZeroTurned`, never the place). The Wizard frame ends with it on that step only
(`WizardRollTurnDto`: a byte 1, step, first way, seconds, checks, off round, across, along; the closed flag is the last
byte of any other frame), the page draws the box with the implement card's `drawRollTurnBox` (`wzRenderRollTurn` in
`js/wizards.js`). After Sourcery's review of fork #656 (8 Dec 2026): a zero found by the last fix (receive thread) and told
on the host loop after another vehicle profile, *Invert roll*, the zero or the antenna's place changed is not kept (it
ends as stopped, recorded); until it is told the run is under way, and the step's *Zero Roll* tells what waits first
(`Deliver`), so it is never put over a zero pressed after it; the zero kept and its record go in together under the gate
the stop closes, and a stop whose end the host loop had not begun leaves the run with what it measured in the log (one
begun is waited for again, as the implement's); a zero the same as the one before still counts as done; the IMU's roll is
kept as sent and calibrated as each fix is published (`AutoSteerService.FixRoll`: calibrated as it came, a fix within a
second of a settings change carried the old settings' roll); a `$PAOGI` roll field that does not read is no roll (it was a
roll of 0), and the tools' parser (`NmeaParserServiceFast.ParseSpan`) gives the sentence's roll and `RollRead` too. Tests:
`ImplementRollTurnZeroTests` (Models: the tractor's spot), `TractorRollTurnZeroTests` (Services: through the step),
`ImuRollTests` (the roll a fix carries, read or not), `TractorRollTurnFrameTests` (RemoteServer: the frame, `transport.js`,
the box and the page's `renderWizard` in node).
**The tractor's own card** (12 Dec 2026; the same tester: the button belongs beside the other zeros too, not only in the
wizard): Tools › Utilities › Roll Correction's *Zero by turning round…* (`#rc-turn`, beside *Zero Roll*) and Vehicle › Roll's
(`#vc-rollturn`, beside *Zero Now*) open the Tractor Roll Zero card (`#tractorturn`, `renderTractorTurn` in
`js/hud-tools.js`, drawn every frame from `js/frame.js`; a sub-panel with no scrim, so the map shows while the tractor is
turned round; Back goes to the panel it was opened from), which runs the same service with its own place
(`TractorRollTurnPlace`: `SteerWizard`, `RollCard`; `roll.turnRound|watch|close|start|second|cancel`,
`RemoteServerWiring.ApplyTractorRollTurnCommand`). The card open on the screen in control says so every second
(`watch`, `TractorRollTurnZeroService.WatchCard`), and the service looks at the fixes while the Roll step or the card is
shown; a run stops when the place it was started in goes (the step left, the card closed with `close`, or not heard from
for `CardWatchMs`, 5 s: a screen gone without closing it; a `watch`, `start` or `second` that comes after that, before the
5 Hz look, stops it first), not when the other one does, and a start in one place while a
run of the other is under way is refused. A zero kept by a run started on the card is saved with the vehicle profile at
once (`IConfigurationService.SaveProfiles`, injected, as *Zero Now* saves, on the host loop as every profile save; one that can't be saved is said so, and so is a vehicle profile of a newer build's format, which the save leaves as it is: `ProfilesSaveOutcome.VehicleProfileNotSaved`, this save's own answer (`IConfigurationService.SaveProfiles` with an outcome, never a property every save shares: Sourcery's sixteenth review), from the vehicle profile's own save, `IVehicleProfileService.Save` false; a save that throws after the vehicle profile was written is told as saved, with what failed: Sourcery on fork #674) and told as
a toast (`Ended` with its `Place`); one started in the wizard is saved when the wizard ends, and the wizard's step takes a
zero kept on the card into its own, so its end never puts the older one back. The record says where (`onTheCard`). Roll
Correction's *Zero Roll* and Vehicle's *Zero Now* (`roll.zeroCalibrate`, `TractorRollTurnZeroService.ZeroNow`: commands
stay thin; both commands go through one door, `ApplyRollCommand`, which the tests drive through the wiring's handler; a
backend without the service, a rig's own, refuses them, `RemoteServerWiring.NoRollZeroService`, as nothing there hears the
roll as sent) wait for a run under way, as the wizard's does (a zero found by the last fix is
told first, one under way is not put over), and now keep a calibration record (`ZeroNowRecord`: the roll read, the zero
before and after, *Invert roll*, the roll as sent and how many fixes gave it), and say when the zero was not saved (a toast; saved, nothing more is said, as before). A
save that failed is told by its kind (`TractorRollTurnZeroService.WhyNotSaved`: no permission, the disk refused it, an
error), never the exception's own text, which can name the data folder and goes to every screen, an observer too; the
log has the whole exception. A vehicle profile not written leaves `ConfigurationStore.HasUnsavedChanges` as it was
(`SaveProfiles`), and `ProfileSaved` is still raised: its subscribers read the settings in use, never whether a file was
written (`IConfigurationService.ProfileSaved`). After Sourcery's fifth review of fork #674 (12 Dec 2026): a zero set (Zero
Now, a zero kept by turning round) marks the settings changed (`ConfigurationStore.MarkChanged`), so one the save did not
write still shows unsaved; Zero Now while the wizard's Roll step is shown is the step's zero too (`ZeroNowSet`), as a zero
kept on the card is, so leaving the step never puts its older zero back; a fix heard before the card or the step was shown
again (its thread held up) is let go under the gate (`_watchFromMs`; the rule takes none heard before its way's press
either); and a host without the service sends the card's place as `TractorRollTurnDto.NoService` (255), so the card says
so and offers no Start. After its sixth review (12 Dec 2026): Zero Now or the step's Zero Roll pressed as a run's first
way is told says the run is under way (it said nothing). After its seventh review (12 Dec 2026): a save that threw after
every file was written (a subscriber of its notice) is told as a save (`ProfilesSaveOutcome.ProfilesWritten`; it was
told as the tool profile or the AutoSteer settings not saved). After its eighth review (12 Dec 2026): a card not heard from for `CardWatchMs` gives its run no more fixes, before the 5 Hz look stops it (`OnFix` reads the lease under the gate: a last fix kept a zero and saved it with the card gone), and Zero Now or the step's Zero Roll pressed as a refusal or a stop is told sets its own zero after it (`Deliver(out bool zeroKept)`: only a zero kept by turning round is not put over; the press was dropped). After its ninth review (12 Dec 2026): a run is started only by the wizard or the card (`Begin` throws for any other place: `None` was taken for the wizard's, and neither place let its run go), and the roll's commands are tested through the handler the wiring registers on the web server, on the backend the heads build (`TractorRollZeroCommandHandlerTests`: a test reading its lines did not hold). After its tenth to twelfth reviews (12 Dec 2026): Zero Now and the wizard step's Zero Roll take the zero from the roll as
the receiver or the IMU sent it, before *Invert roll* and the zero (`GpsData.RollSent`, kept as each fix is published:
`VehicleState.RollSent`, set by `NmeaParserServiceFast.CalibrateRoll` before `ApplyAhrsRollCalibration`, and the IMU's raw
roll in `AutoSteerService.FixRoll`): the service keeps the last fixes' (`KeepRollSent`, on the receive thread under its own
lock, added up by the 10 ms they were measured in, `LevelRollStretchMs`, so the whole second is there at any fix rate,
Sourcery's seventeenth review) and the zero is the one that makes their mean over the last second read 0° (`TryLevelRoll`, `LevelRollWindowMs`,
1 s; a roll kept by when it was measured, a steer module's or an IMU module's carried by the fixes after it going by its own age, `GpsData.RollSentAgeMs`, and each kept roll judged on its own with the clock read under the lock, Sourcery's sixteenth review; `LevelZero`: the roll as sent, or its opposite with *Invert roll*). The run by turning round
takes each fix's roll as sent too (`FixOf`: taken back from the calibrated roll with the run's settings, a fix calibrated
with the settings before a change was another roll), a snapshot's roll is none once the last fix is a second old
(`AutoSteerService.FixRoll`: the state kept the last sentence's roll, and a PGN 253 switch change with the GPS silent read
it as now), and the snapshots are numbered and read in one step (`NotifyStateUpdated`, so a higher number read the state
later; Sourcery's seventeenth review; its eighteenth: a test holds one there while the GPS thread publishes, through
`AutoSteerService.SnapshotNumbered` (its twentieth: only once the GPS thread has come to its own, `SnapshotWanted`, and is seen blocked there), and the rolls' ages go by `AutoSteerService.RollClock`, which the tests move on
instead of sleeping; its nineteenth: a snapshot takes the roll the last fix was published with, put down with its time as
the fix is published, never the state the parser is writing, and the IMU's roll with its time, under one gate,
`AutoSteerService.PutFixRoll`, `_rollGate`; every sentence that gives a fix sets or clears its own roll). It was the roll the screen showed added to the zero,
so a double tap, a command sent again, a roll the screen read with the zero or *Invert roll* before a change, a fix
calibrated with the settings before it, or a GPS gone silent added a roll twice or an old one (a count of the fixes heard
since a change, then a wait of 1.5 s, were tried first and each left a way in). Now a second press gives the same zero,
and with no roll heard in the last second it is refused (`NoRollHeard`) and nothing changes; the wizard's Roll step follows a
roll zero or Invert roll set in the settings by anything else while it is shown (a profile loaded), so leaving it never
writes its older value back, and without the service (a rig's own) its Zero Roll waits for a roll read with the roll zero
and *Invert roll* in force and adds it, as official (a state update whose fix carried no roll is none: `VehicleStateSnapshot.RollRead`,
Sourcery's thirteenth review; one calibrated with the settings before, made before a change and handed over after it, is none
either: its roll as sent beside its roll says which settings they were, `VehicleStateSnapshot.RollSent`, the fourteenth; one made before the state kept, handed over after it by another of the threads that make them, is left out by its number, `VehicleStateSnapshot.Number`, the fifteenth; a newer state with no roll is kept as none, and a
roll read is taken only within a second of when it came, `RollFreshMs`, the nineteenth, when it came being when it was measured, the state's age of it taken off, `VehicleStateSnapshot.RollAgeMs`, the twenty-first); closing the card says it stops only a run started on it (one started in the wizard goes on there). The card's line under the box says where a zero found now is
saved (the wizard's run: when the wizard ends), never that it was. The card's view ends the
Status frame's tail (`TractorRollTurnDto`: where the run was started, the step, the first way's roll, the seconds to go,
the checks, off round, across, along), shared with the wizard's box (`tractorTurnTexts`, `tractorTurnBox` in
`js/wizards.js`, `drawRollTurnBox`). Tests: `TractorRollTurnZeroTests` (Services: the card's run, saved at once, closed,
each place its own), `TractorRollZeroCardWiringTests` (ViewModels: a whole run by the commands, *Zero Now* waiting, its record, not saved), `TractorRollZeroCommandHandlerTests` (the wiring's handler),
`TractorRollTurnCardTests` (RemoteServer: the tail, `transport.js`, the card drawn and its buttons in node).

**With one antenna and an IMU** (21 Dec 2026; Renato: "o zero by turning round só pode ser feito em sistemas de duas
antenas? só com uma e imu não é viável?", and "sim, também merecem essa possibilidade"): the tractor's and the implement's
zero by turning round also take a receiver with one antenna and an IMU (a `$PANDA`, or a fix with `GpsData.ImuValid` and
`ImuHeading` and no dual heading). An IMU's heading drifts and has a north of its own, so it can't say how far round the
tractor turned; the antenna's own travel can. Each way's heading is that of the **last 3 m driven straight forwards onto
the spot** (`RollTurnZero.ApproachM`): the rule keeps a trail of the fixes heard (`RollTurnZero.Track`, every fix, measured
or not, the card shown or not: `TractorRollTurnZeroService.TrackDrive` on the receive thread, `ImplementGpsService.Drain`;
a point every 0.1 m, the last 64; a fix with the antennas' heading, not RTK fixed, with no IMU heading or a silence over 2 s
starts it again) and the way's heading is the bearing from the newest trail point 3 m or more back to the way's mean place
(`Approach`). The IMU only shows the tractor did not turn: its heading over those 3 m and through the 10 s standing within
2° of where the drive ended (`MaxApproachTurnDeg`), and the drive no more than 2 minutes before the press
(`ApproachMaxAgeMs`). A way's kind is its first fix's: one of the other kind refuses it (`NoHeading`). Refused, as any first
way: no drive (`no_approach`: "the last 3 m must be driven forwards onto the marks just before"), not straight or turned
after it (`not_straight`). The rest of the rule is the same (180 ± 5°, the same spot, sd 0.3°, 10 s each way). Reversing onto
the spot reads the heading the wrong way round: one way reversed is refused as not turned round, both ways reversed as not
the same spot when the antenna is ahead of the point compared (the tractor's rear axle). The checks byte
has `ByDrive` (128, `RT_BYDRIVE`) and `Heading` (4, was `DualHeading`) set once the drive gives a heading; the card's second
row and its hints say so (`drawRollTurnBox`, `implGpsTurnTexts`, `tractorTurnTexts`); the frames are unchanged. The record
keeps each way's IMU heading, the drive's length and how far the IMU turned (`firstWayImuHeadingDeg`, `firstWayDriveM`,
`firstWayDriveImuStrayDeg`). Official develop has no zero by turning round (issue #1059). Tests: `OneAntennaRollTurnZeroTests`
(Models), `TractorRollTurnZeroTests` and `ImplementRollTurnZeroServiceTests` (`With_one_antenna_...`),
`TractorRollTurnFrameTests` and `ImplementRollTurnZeroFrameTests` (the page in node).

**The spot in a top view** (22 Dec 2026; Renato: the turn has its bar, the spot where the wheels go back had only two
numbers): under the spot's row the three boxes (the implement's card `rt-`, the tractor's card `tt-`, the wizard's Roll step
`wz-rt-`) draw the first way's spot as a parking aid, in the driver's own frame with the vehicle pointing up
(`rollTurnSpotView` in `js/network.js`: across and along turned by the heading off round, ahead = across sin + along cos,
right = across cos - along sin), its room in green (0.15 m across, the rule's along: 0.25 m a tractor, 5 m an implement) turned
as the first way lies, and a line in words ("The marks: 92 cm behind, 30 cm left"). A tractor's rear wheels and their marks
are drawn at Vehicle › track and the rear tyre's size (`tractorTurnBox`, `tyreMetres`; 1.8 m and 0.5 by 1.6 m with none
set), the tractor whole (Renato, the same day: longer, with its front wheels): its front wheels the wheelbase ahead at the
front tyre's size (0.4 by 1.15 m with none set), its body 55 % of the track wide from 0.5 m behind the rear axle to the nose,
0.9 m past the front axle or the front 3-point hitch if further (held to 2.5 m past the axle); an implement is its point
and a bar ahead of it. The view frames the vehicle and the spot's room together, the point compared drawn below the
middle when the tractor's length asks for it (`cy`); zoomed in steps (2.75, 4, 6, 10, 15, 30 m either way, an implement 8
to 60 m), past the widest the vehicle kept in the view and the spot at the edge; a grid 1, 5 or 10 m apart. DOM elements placed in pixels (`.rt-view` in `css/fork-extras.css`), no canvas. The frames are unchanged. Tests: `RollTurnSpotViewTests` (RemoteServer: the view's numbers, the tractor's card, every copy's
elements, in node), `ImplementRollTurnZeroFrameTests` (`The_card_shows_the_first_spot_in_a_top_view_without_wheels`).
**The spot held closer** (the same day; Renato: "is 0.5 m and 1 m close enough?"): across 0.15 m (it was 0.5 m) and a
tractor's rear axle 0.25 m along (it was 1 m); an implement's 5 m along stays, as its antenna moves twice its distance from
the wheels when turned round. A wheel 1 cm higher on one side of a 1.81 m track rolls the tractor 0.32°, half of it in the
zero, and on a rough field half a metre to a metre off puts one or two centimetres under a wheel; tighter than about 10 cm
would refuse a good spot for an antenna's place set a few centimetres off (it shows twice when turned round). The card's
row says a tractor's along in cm. Tests: `ImplementRollTurnZeroTests` (`A_tractor_s_rear_axle_30_cm_along_...`).

**The implement board's WORK input** (30 Nov 2026): a trailed drill moves differently in work (wheels off the ground)
and lifted (on its wheels), so a sensor on the drill is wired to the WORK input of its own board, which sends it with
each position as one more field after the yaw rate, `W1` closed to ground or `W0` open
(`ImplementGpsFix.WorkInput`, `ImplementWorkInput`: Unknown from a firmware that does not send it; read by its letter in
any field from the 15th on). It is shown in Network IO and written to the file's last column (`impl_work_input`: 1, 0 or
empty; a day's file begun with other columns is left alone and the rows go to `..._2.csv`, `ImplementGpsLog.FileOfDay`).
Network IO › Implement GPS › *Its WORK input is the work switch* (`Connections.ImplementGpsWorkSwitch`,
`conn.implementGpsWorkSwitch`, AppSettings, **off by default**) puts it in the place of the tractor module's work switch:
`MainViewModel.UpdateModuleSwitches` gives `ModuleCommunicationService.WorkSwitchHigh` the implement's level
(`ImplementGpsService.WorkSwitchHigh`) instead of PGN 253's bit, so Tool › Switches › Work switch (on, active low or high, Auto or
manual sections) acts on it and nothing else changes; the tractor module's switch is then not used. The rule is
`ImplementWorkSwitch` (`Services/Implement`, pure): **an input that is not known is never in work**, whatever active low
or high says: the board silent for 2 s (`SilentMs`), the listener off, or no field in the sentence read as lifted, and
when that takes the implement out of work the operator is told once (`ReportFailure`; not when the input was not the
work switch just before, the option, the listener or Tool's work switch off: `StatusTick` makes a later look start
afresh). The input is taken as each sentence is heard, not when it is paired with a tractor fix: it does not go by the
fixes' queue, the receiver keeps what the sender followed last said (`ImplementGpsReceiver.WorkInputAt`), but not from
a copy that came late (heard by a second network link up to 2 s after: the receiver's time on it is older than on
the sentence the input was taken from, `KeepWork`; more than 10 s back is a clock set and is taken, and another board's
clock is not compared; a sentence with no time is not taken within 3 s of one with a time, `LateCopyMs`, and once one
is taken the next time is not compared with the one before), or the sections went off and on again at each lowering. **A sentence with no position still
gives it**: the board sends its `$PANDA` / `$PAOGI` with the latitude and longitude empty while its receiver sees no
satellites (no antenna on a bench, the sky lost), `ImplementGpsSentence.TryParse` refuses those as fixes and its
`workWithNoPosition` says the input they end with, so the implement's GPS dropping out does not switch the sections
off (they are placed by the tractor's GPS); a position that is there and does not read, or half of one, is a fault,
and nothing is taken from that sentence. Such a sentence keeps its sender followed and never takes the place of
one that is heard; a sender that gives no positions gives way at once to one that does (`Follows`). The Status
frame's `ImplementGps` ends with `WorkInput` and `WorkUse` (u8 each; `ImplementWorkUse`: what the card says; the card
reads "Heard, with no position" from `heard` false with a `WorkInput`). With the option on, UDP 9990 can switch the
sections, as the tractor module's PGN 253 can on 9999: one sender at a time still holds. Tests: `ImplementGpsTests`
(`The_boards_WORK_input_is_one_more_field_after_the_yaw_rate`, the sentence with no position),
`ImplementGpsTrackerTests` (the rule, the column, the second file, the receiver's WORK input and its senders),
`ImplementWorkSwitchTests` (ViewModels: the whole chain to the section master).

**A service of its own** (30 Nov 2026, the rules of *MainViewModel is the control brain* below): all of it is
`ImplementGpsService` (`Services/Implement`), which was the view model's part `MainViewModel.ImplementGps.cs` (17 fields,
295 lines). It takes `ConfigurationStore`, the host loop and its timers by injection, and not `ApplicationState` (a
service takes none, `ThreadingModelTests`): the one field fact it needs, the plane, is pushed by the view model when it
changes (`SetLocalPlane`, beside the pipeline's push). It is registered in `BackendServices` (and in each scenario rig's
own list, beside `RenderPose`), started by `WebBackend.StartServices` after the map's pose pull and stopped by
`StopServices` first of the services (its port and its day's file closed from the stopping thread, never opened again by
that backend). Its class comment states its thread: the host loop owns its state (`StatusTick` on its own 5 Hz timer,
`SetLocalPlane`, `OnCycle`, `WorkSwitchHigh`, each checked with `OwnerThread`), the receiver's task only queues, the
file's worker only writes, and `View` (one object replaced whole) is what the web server's threads read
(`RemoteServerWiring` takes the service from the container, not from the view model). The view model keeps one field and
four lines: the plane pushed, each cycle's tractor fix forwarded (`_implementGps.OnCycle(result)` in `ApplyResults`), the
work switch's level asked in `UpdateModuleSwitches`, and the service's `FailureReported` shown as a toast. A new part of
this feature goes in the service, not in the view model. Tests: `ImplementGpsServiceTests` (the timer, the setting, the
stop, the plane, the thread check), `BackendStartStopTests` (its place in the order).

**Ten bytes of the Status frame no longer used** (7 Dec 2026): the Status frame's `ImplementGps` ends with the WORK
input's two bytes, then 10 bytes written as zeros (u8, f32, f32, u8), which `transport.js` skips when the frame has them;
the frame's tail follows them, so a page on either side of an update still reads the tail where it was. Another tool
profile in use (`ConfigurationStore.ActiveToolProfileName`) forgets the tractor fixes kept for pairing
(`ImplementGpsService.ForgetTractorFixesOfAnotherTool`, each fix and on the 5 Hz look): the model's implement in them is
the last profile's. Tests: `ImplementGpsServiceTests` (`Another_tool_profile_forgets_the_tractor_fixes_kept_for_pairing`).

**Sections and painting where it really is** (8 Dec 2026, phase 2 of the drill GPS; Network IO › Implement GPS ›
always on with Implement GPS on (17 Dec 2026, T: "we don't need the option"; it was `Connections.ImplementGpsSections`,
`conn.implementGpsSections`, off by default: the setting, its tick box and its saved key are gone, a settings file still
holding it is read as before and the key ignored; the Status frame keeps its bit 5, now always set; fork only). The model follows the pin and never slides, so on a slope the drill sowed
4 to 6 cm off the strip the map painted, 1 to 2 cm more a degree of roll (a tester's drill, 3 and 5 Dec 2026). With
Implement GPS on, the control tick switches the sections and paints the coverage where the implement's own GPS puts it: both
turn about the same pin, so its working centre and heading are the model's turned about the pin
(`IToolPositionService.HitchPosition`) by the difference of their headings (`ImplementGpsPose.HeadingDiffDeg`,
`ImplementSectionPlacement.TurnAboutPin`, Models/GPS, pure), and `ControlTick` gives `SectionControlService.Update` that
place and heading in place of the model's. Nothing else moves: the tool's position (the guidance, the guards, the U-turns,
the line shift's own measure against the model, the section bars while the option is off) stays the model's; the picture
shows where the drill is. **When its GPS is followed** (`ImplementGpsService.SectionsTrusted`): a pose of the two fixes of
the same instant, both receivers RTK fixed, the tractor's fix taken by the fix checks (not kept for its corrections' age
alone) and not held off its receiver (`RtkHoldM`); moving or not, in work or not, whatever its angle to the model (T, 17 Dec 2026: the 15° limit,
`MaxDiffDeg`, is gone). The mean of the fixes
drained between two tractor fixes is followed while one was taken in the last second of the tractor receiver's time
(`FreshMs`, the time of day on the fixes the implement's are paired with, so a host loop late with them changes nothing;
the day's end taken across); else the model. **No easing** (T, 17 Dec 2026: the gentle move, `RateDegPerM`, is gone): the heading used is the
one measured, or the model's, at once, in the follower (`Step`) and on the control tick (`ImplementSectionHeading.Place`).
The 1 s a measure stays fresh is kept: with nothing trusted to follow the model is all there is, and a step shows in the
painted area where a receiver gains or loses RTK. **The safety stops look where the receiver puts the implement too**:
`GpsPipelineService.ImplementHeading` (set by `WebBackend`) is the holder the tick places by, and the hard fence guard's
look-ahead (`HeadingOut`) and the hard obstacle guard (`In`, `HeadingIn`) take the model's place turned about the pin by
`PlacedRad` (`guardPos`, `guardHeading`, after step 8); with no trusted fix that turn is 0 and they look at the model's
place, as before. The same place is used by the fence-in-turn watch (a start for each source, kept while the other is followed: *Only a turn keeps the implement off a hard outer boundary*, under *U-Turn System*), the outside-the-fence stop, the line-in-the-headland look and the implement-in-headland test (lift, tram lights); the cycle result's tool place (`ToolEasting`, which the line shift measures the receiver against), the U-turn planning and the guidance stay the model's (17 Dec 2026, T: use the trusted receiver everywhere possible). A tool that is not trailed, or another tool profile in use
(`ForgetMeasuresOfAnotherTool`), goes back to the model at once with every measure forgotten. The rule is
`ImplementSectionPlacement` (pure); following it fix by fix is `ImplementSectionFollower` (`Services/Implement`, the
service's own: state is a service's, CONTRIBUTING.md). **Threads**: the host loop
steps it once per tractor fix (`StepSections`, after `StepLineShift` in `OnCycle`, with the listener off too) from the
fixes each drain trusted (`TakeSectionHeadings`, after the drain's loop) and hands the turn to `ImplementSectionHeading`
(`Services/Implement`, registered in `BackendServices`, taken by the service and by `ControlTick` as an optional last
parameter: one object replaced whole, volatile, no allocation on the tick); a turn not set again for 2 s (`StaleMs`: the
host loop held up) is none, and the tick uses the model (no easing since 17 Dec 2026). A scenario rig that registers no
holder runs the model as before. After Sourcery's review of fork #654 (8 Dec 2026; the easing parts below are gone since 17 Dec 2026): the tick follows the host loop's turn at
the same 3° a metre the pin moves, and only another implement (`Forget`, a generation) puts it in place at once
(`ImplementSectionHeading.Place`: a turn gone stale dropped the sections back to the model in one tick, a step in the
painted area); standing is the tractor under 0.2 m/s (`ImplementSectionPlacement.Driven`, `MovingMps`: a receiver's
noise added up to metres driven while parked), and a step over 5 m or another plane is no way driven (`JumpM`); the
measure's time is the newest taken, a time more than a second older being a clock set (a fix that came late made it
older and the following stopped); another implement forgets the measures taken and not yet stepped whatever was shown
(they were the last implement's); and how far right or left of the model is told with the tool's offset in it
(`ImplementGpsService.SectionsAcrossM`). After its second review (8 Dec 2026): each turn is set with the tool profile in
use, and the tick places by it only while that profile is still in use (`ImplementSectionHeading`'s `Turn.Tool`, compared
on the tick: a profile loaded put the sections back on the model only once the host loop had looked, up to a fifth of a
second), and a new implement's turn is eased in from the model's place, never put in place at once; another implement is
seen at each tractor fix before the fix is kept or anything drained (`OnCycle`), and a board fix queued before it is
written but not measured (`ImplementGpsSample.Number`, the receiver's queue number, against `_sectionsFromNumber`: one
waiting for its tractor fix was paired with the next and followed); another field puts the sections on the model at once
with every measure forgotten (`SetLocalPlane`: a turn measured against the last field's north was handed to the tick);
*On* is told only with a trailed tool (a fixed one read as looking for fixes RTK fixed); and Network IO reads the view at
the time it is sent (`ImplementGpsService.SectionsViewAt`: with the host loop held up it said "by its GPS" while the tick
had eased back). After its third review (8 Dec 2026): a GPS cycle's result names the plane its metres are in
(`GpsCycleResult.Plane`), and one of another plane than the service's is left out (a cycle that started before another
field's plane was pushed finished after it, and was paired with the board's fix of its instant solved in the new plane);
only a fix the fix checks take (or turn down for its corrections' age alone) measures the way the sections are eased by;
Implement GPS switched off, or on again, forgets the sections' measures and keeps the turn to ease back from
(`ImplementSectionFollower.ForgetMeasures`: a measure still fresh by its receiver's time was followed again); the tick puts
the sections on the model's place as soon as the tool in use is not trailed (the profile's own type changed in place); and
a view the host loop has not published for 2 s says the turn the tick places by (`ImplementSectionHeading.PlacedRad`,
`ImplementSectionsView.AsPlaced`), not the last offset published. After its fourth review (8 Dec 2026): a result that
names no plane (a cycle that had none yet) is left out once the service has one; a holder the control tick does not read
is never made: built without the registered one (a scenario rig that registers none, whose tick is given none either), the
service places nothing and Network IO never says the sections follow; *On* is told as the settings are, at the 5 Hz look
too with no tractor fix coming and in a stale view (switched off with the receiver silent, it still said On and
following); no measure is taken with a tool that is not trailed; and the place told across has the section control's
shift to the side the implement works in it (`ISectionControlService.WorkSideShift`, injected: a semi-mounted plough's
sections turn about the pin with it). After its fifth review (8 Dec 2026): another field also leaves out the board's fixes heard before it (`_sectionsFromNumber`, as for another implement: one waiting for its tractor fix was paired with the new field's next and followed); the host loop's turn back at 0 is set for the tool profile in use too (`ImplementSectionHeading`'s `_zero`: set for none, the tick still easing back eased the last implement's turn out on the next profile loaded); and a board fix more than a second older than the newest measure is not taken (`ImplementSectionFollower.Take`: a copy by a second link, up to 1.7 s late, was taken as the receiver's clock set back and let the GPS go), a clock set back being told by the tractor's own fix (`Step`: one fix not followed). After its sixth review (8 Dec 2026): why its GPS is not followed is told, not one sentence for every cause (`ImplementSectionsWhy`: no position for 2 s of the tractor receiver's time, no pose, a receiver not RTK fixed, the tractor's fix on old corrections or held, past 15°, else no fix of both at the same instant in the last second; the newest fix looked at decides, `SectionsRefusal`), in Network IO and the log; and `BackendServicesTests` holds that the control tick the container makes gets the registered holder (`ControlTick.ImplementHeading`). After its seventh review (8 Dec 2026): the board's fixes queued while the tool is not trailed, or as it becomes trailed again, are left out as for another implement (`ForgetMeasuresOfAnotherTool` moves `_sectionsFromNumber` then); the tick measures no way across a `Forget` (`ImplementSectionHeading`'s count of them: another field's pin a few metres from the last field's read as metres driven); "not heard" goes by the newest fix's own receiver time, not the cycle's (a fix drained long after it came read as heard just now); and the box shows the option as ticked, in use or not (`ImplementGpsView.SectionsSet`, bit 5 of the sections' byte: ticked with a fixed tool it read unticked; the line says it is not used then). After its eighth review (8 Dec 2026): the option not in use hands the tick the model's place, 0, at every tractor fix and at the 5 Hz look, and the tick eases back to it by its own 3° a metre (`PublishSections`, `RefreshSectionsView`: switched off with no tractor fix coming, the tick kept the last turn until it went stale, 2 s later), the follower's own turn still eased fix by fix for a switch back on, and Network IO says then where the tick places them (`SectionsViewAt`); and a GPS cycle left out for its plane is said in the log, its first and how many once one is taken again, and a warning after 50 in a row (`LeaveCycleOut`, `CyclesLeftOutWarnAt`: a result that names no plane, every cycle left out, said nothing). After its ninth review (8 Dec 2026): Network IO tells the turn and the place across the control tick gives the sections (`ImplementSectionHeading.PlacedRad`, `ImplementSectionsView.AtPlace`), not the host loop's turn it eases towards, and reads whether the option is in use from the settings as they are (a view still fresh said On with the option switched off); and the reason told is the newest fix's (`DecidesWhy`: a copy come late, older than the fix that gave the last reason, in the same drain or a later one, gives none). After its tenth review (8 Dec 2026): a fix of the board heard twice (a copy by a second link within the second the receiver's check of the fix before it does not reach) is in the mean once (`ImplementSectionFollower`: each instant taken once, the last `InstantsKept` remembered, forgotten with a receiver's clock set back); and a view published for another tool profile than the one in use is not following (`ImplementSectionsView.Tool`, `IsFor`: the tick places the model for it). After its eleventh review (8 Dec 2026): each turn carries the count of Forgets before it was set, read in the one object with it (`ImplementSectionHeading`'s `Turn.Forgotten`: read from a field of its own, a tick could take the next field's turn with the last field's count and the pin's step across the change as metres driven); the real GPS cycle is held to naming the plane its metres are in (`CycleInputsTests`); and the tick box is pressed in node (`Ticking_the_box_...`). Shown in Network IO (its tick
box and a line: by its GPS and how far right or left of the model, going back to the model's place, or the model's and
why; `implGpsSectionsLine` in `js/network.js`), from the Status frame's tail (u8: bit 0 in use, bit 1 by its GPS, bits 2 to 4 why not, bit 5 ticked; f32: the
working centre against the model's, + right; `transport.js` reads them only when the frame has them), and logged when it
starts and stops following (`[ImplementGps] Sections and painting by the implement's GPS ...`). The day's file is as
before (its `across_cm` is the slip it follows). Tests: `ImplementSectionPlacementTests` (Models: the rule),
`ImplementSectionFollowerTests` (Services: followed fix by fix, a copy come late, a clock set back), `ImplementSectionsControlTickTests` (Services: the place
given to the sections, a stale turn against a fresh one over the same metre, another tool profile, a turn back at 0 then another profile, a tool made fixed in place, a stale view, the strip painted on the real services),
`ImplementGpsSectionsTests` (ViewModels: followed and eased, Implement GPS off, a receiver not RTK fixed, not heard, past
15°, standing, a receiver's noise standing, a jump, another field, switched off, not trailed and another implement, a
measure taken as it comes into use, a board fix queued before it, the offset in what is told, a tractor fix of the last plane, a fix turned down, switched off and on again, the side the implement works, a fix in no plane,
switched off with no fix coming, built without the tick's holder, a board fix heard before another field), `ImplementSectionsFrameTests`
(RemoteServer: the tail, `transport.js` and the card in node).

### The ground left to paint and the time left
The status bar's Stats page ("Done ... Left ...%") and the field data card's Remaining and Time left come from the
host (fork only). `CoverageMapService.MeasureCoverage` counts the coverage map's 0.1 m cells inside the field's
boundary less its obstacles, and how many are painted (`CoverageAreaCount`: a row of cells at a time, the bits a word
at a time; a 15 ha field in a few milliseconds), every 3 s on a worker thread (`FieldProgressService`, below). Done
is the ground inside painted, Left what is still to paint: the page took every pass painted (headland passes, overlap,
paint outside the fence) from the headland's area and read "Left -14%" (Tapada da Casa, simulator, 23 Nov 2026). The
time left is that ground at the job's pace (`JobPace`): the ground painted for each second of work, work being the
tractor moving faster than 1 km/h within 30 m of the field, turns included, stops and trips off the field not;
kept in `job.json` (`workSeconds`, `workPaintedSqM`), so a job opened again goes on at its own pace. Its first 2
minutes the speed times the implement stands in, as AgOpenGPS. The instant speed times the width swung by 13 minutes
at 8 km/h ± 1 with 10 ha to do; the job's pace by seconds (`JobPaceTests`). A step of more than 5 s between two
samples is a gap (the host held up, a tablet asleep), judged on the real clock, while the work is the motion clock's
step (`JobPace.Sample`'s `realSeconds`): in the simulator's time-lapse a real second is ten seconds of work. Held to 5 s
on the motion clock, a job driven at 10x never got its pace (5 Dec 2026); held to the faster of the motion clock's rates
at the two samples (the first fix), a real pause just after the 10x went off was work (Sourcery on fork #561). The
service's timer gives a sample for each second of the motion clock (a tenth of a real second at 10x,
`FieldProgressService.IntervalFor`), so a stop or a trip off the field is judged second by second at 10x as at 1x; the
count stays every 3 real seconds. Tests: `CoverageAreaCountTests`, `JobPaceTests`, `FieldProgressTests`.

**Unpainted in an area** (the field card's button; fork only): the operator taps the corners of an area on the map
(`startAreaDraw` in `js/overlays.js`, as an obstacle drawn on the map: a double tap or Finish closes it), and from
the third corner each tap sends it (`area.select|e,n;...`, `FieldProgressService.SetAreaSelection`, kept in
`FieldToolsState.AreaSelection` and drawn from the Scene's `AreaSelection` on every screen). It is counted with the
field, kept to the field (`MeasureCoverage`'s clip: the boundary less its obstacles): its ground in the field, how
much of that is still to paint and the time to paint it at the job's pace, in a panel in the field card's place,
counted again every 3 s as the work goes on, until Close (`area.clear`) or the field closes. Not saved. After Sourcery's review of
fork #326, #327 and #329 (6 Dec 2026): a selection with no field open, or wider or taller than 20 km
(`FieldProgressService.MaxSelectionSpanM`), is no selection (one that came as the field closed was drawn with no field;
with no boundary a selection that size was counted row by row over all of it); a redraw keeps the area it replaces until
Finish (Cancel, Escape or Undo below three corners put it back, `areaKept`; Close clears it), and is not started over
another drawing on the map (a toast); Delete Applied Area puts the painted ground of the field and the selection at
nothing on the card at once and drops a count running then (`AppliedAreaDeleted` moves the count's generation on); every
`job.json` is read and written one at a time in the process (`JobJsonService`'s lock: the coverage autosave writes the
job from its worker, the host loop when a job ends); the gauge and the pad are placed again when the bar's bottom moves
the card (`placeHud` calls `placeCorner`) and only where they stay on the screen across (`underSideCard`). Tests:
`FieldProgressTests` (`A_selection_with_no_field_open_or_larger_than_any_field_is_no_selection`,
`The_applied_area_deleted_shows_nothing_painted_at_once_and_a_count_running_then_is_dropped`), `JobJsonServiceTests`
(`JobJson_SavedFromTwoThreadsWhileRead_IsAlwaysOneWholeFile`).

**A service of its own** (5 Dec 2026, the rules of *MainViewModel is the control brain* below): all of it is
`FieldProgressService` (`Services/Fields`), which was the view model's part `MainViewModel.FieldProgress.cs` (10 fields,
300 lines). It takes the coverage map, the job service, `ConfigurationStore`, the host loop and its timers by injection,
and the three parts of the application's state it reads, not the whole (`FieldState`, `VehicleState`, `FieldToolsState`:
a service takes no `ApplicationState`, `ThreadingModelTests`; `BackendServices.FieldProgress` gives them, and each
scenario rig registers it through that). Its class comment states its thread: the host loop owns its state (`Open`,
`Close`, `SetAreaSelection`, its timer, and the two hooks the tests drive, `SampleJobPace` and `CountNow`), the count
runs on a worker and writes five numbers the web server's threads read. After Sourcery's review of fork #559 and #561
(5 Dec 2026): the service reads the application's state on the host loop only, so the web server's threads get the speed
times the width as the last sample took it (`_instantSqMPerSecond`), not a read of the tractor's speed and the
implement's sections of their own; a count's result is checked and written in one step with what puts it out of date
(`_publishGate`: `Forget`, `SetAreaSelection`), where a count that ended as the field closed could show as the next
field's; `Stop` waits for a tick already at work, and after it nothing is sampled, counted or started (`_stopped`,
`_tickGate`: a field opened as the backend stopped started a timer after the stop); and one timer serves every field
(`HostLoopDispatcher` keeps each timer it makes until the backend goes, so a new one for each field opened was one more
left behind). The view model keeps one field and two lines: its field session's open step calls `Open` once the coverage is
loaded, its close step `Close` (`MainViewModel.FieldProgress.cs`). `RemoteServerWiring` takes the service from the
container for the field card's numbers and for `area.select` / `area.clear`; `WebBackend.StopServices` stops its timer.
A new part of this feature goes in the service, not in the view model. It is what official issue #542 asks for (the
average work rate of a job), kept ready for its sprint.

**Work time and Sections on** (the field card's rows under Pace; fork only; a tester asked for the time spent working,
5 Dec 2026): the job's work time (`JobPace.WorkSeconds`, the pace's own hours) and its time with at least one section
on (`JobPace.SectionsOnSeconds`, from `ISectionControlService.IsAnySectionOn` at each 1 s sample, wherever the tractor
is and moving or not, the same gaps over 5 s left out), as h:mm. Both are kept in `job.json` (`workSeconds`,
`sectionsOnSeconds`: `JobPace.Start(job)` and `CopyTo(job)`) and start again with the pace when the applied area is
deleted. The card reads them from the service (`FieldProgressService.JobWorkSeconds`, `JobSectionsOnSeconds`, written
by the host loop after each sample as its pace is; the view model gets no member): they end the Status frame's tail
(not the field data block, which older pages read). Hidden with Fork Extras › *Ground left, time left and work time* off. In the simulator's 10x both
count the motion clock's time, ten seconds for each real one, with a gap judged on the real clock, as the pace does
(`JobPace.Sample`'s `realSeconds`). After Sourcery's review of fork #568 (5 Dec 2026): what a sample leaves in the job is
one object put in its place in one write (`Job.Work`, `JobWorkTotals`: the three properties read and write through it,
`JobPace.CopyTo` replaces it, `JobJsonService` takes it once), as the coverage autosave writes `job.json` from a worker
thread and could keep the work time of one sample beside the painted ground of the next; the pace is one job's
(`FieldProgressService._paceJob`: another job in use, or none, starts it again from what that one kept, so no job gets
another's work; with no job the pace and the two times are the work since the field opened, kept nowhere); and Delete
Applied Area says so itself (`FieldProgressService.AppliedAreaDeleted`, called by `RemoteServerWiring` after the view
model's delete, with a field open): a job with nothing painted yet showed no fall of the painted area, and its time with
a section on stayed. Tests: `JobPaceTests`, `FieldProgressTests`, `JobJsonServiceTests`
(`JobJson_SavedWhileThePaceIsSampled_...`), `FieldCardFrameTests` (RemoteServer).

**The field card see-through and compact** (fork only; the same tester, whose card covered much of the map at UI size
115 % and 150 %): Screen & Alerts › *Field Card Background* (`DisplayConfig.FieldCardOpacity`, `display.fieldCardOpacity`,
percent, 10 to 100, 100 by default, in AppSettings; the Config frame's tail, an i32 after the buttons hidden, which a
page reads only when the frame has it, solid otherwise) sets how solid the card's background is: `applyFieldCardLook` in `js/overlays.js` (every Config frame)
sets `--fc-bg` and `body.fc-see`, and `css/fork-extras.css` draws the card and the area panel with
`color-mix(in srgb, var(--panel) var(--fc-bg), transparent)` (a browser without it keeps the solid one), their words
with an outline and a halo in the panel's colour, the row names in the full text colour, and their buttons solid. Its rows and rules are closer and its two buttons side by side
(`.fc-btns`: `display: contents` with the extra off, so they are laid out as official's; the row asks no width of the
card), their height still the status bar's 40 px for a finger: at UI size 150 % the card is 377 × 445 px with the two
new rows where it was 404 × 530. What a see-through card still covers (the roll gauge and the camera pad where
`underSideCard` found no room under it, the clock) would show between its rows, so `coveredBySideCard`
(`js/skia-setup.js`, from `placeCorner`) marks it `fc-covered` and `body.fc-see .fc-covered` hides it until the card
is closed, as a solid card hid it. Fork Extras › *Field card see-through and compact* (`fieldCardLook`, the page only) off: solid and spaced
as official, the setting hidden (`data-fx`) and kept.
**As wide as its rows** (the same extra; the tester, 12 Dec 2026: "the card is wide for the text in it"): the card and the
area panel had a `min-width` of 230 px whatever they held, so at every UI size there was room left beside the numbers
(1368 × 840: 252, 290, 327 and 377 px at 100, 115, 130 and 150 %). With the extra on they are as wide as their widest row
(`min-width: 160px`, what the two buttons need side by side, in the card's own pixels, so it follows the UI size with the
words), their rows 10 px apart across, the title asks no width (`#fc-name` in two spans, the field's and the job's name,
`replaceChildren` and `textContent`; the job's goes on the next line when both do not fit, each cut with … when longer than
the card) and Remaining reads whole per cent (`fmtLeftPct`, one decimal while it reads under 10: from 9.95 % it reads 10): 204, 234, 264 and 305 px.

**The field card's Session row** (the trip block's first row, a fork row with Work time; the tester asked for a count of
the area and the time worked that starts again each time the app is opened, 12 Dec 2026): "0.29 ha in 0:12", the ground
painted for the first time and the work time since AgOpenWeb was opened, over every field and job
(`FieldProgressService.Session`, `SessionWorkTotals`: one object put in place whole). Each 1 s sample of the job's pace
adds what it added to the job (`JobPace.StepNewSqM`: the ground Actual grew by, working or not, no gap, no coverage
loading; `JobPace.StepWorkSeconds`: Work time's seconds), and the area is kept within what the strips added
(`JobPace.StepWorkedSqM`, `SessionWorkTotals.PaintedSqM`), as the card keeps Actual within Worked (a cell on the
implement's edge counts before its strip: with no overlap the cells alone read some 3 % over), so for a job worked since
the app opened it reads as Actual and Work time; a sample after another job or a field opened is that job's first and adds nothing, and a step down (the
applied area deleted) takes nothing away. Kept nowhere: a new backend starts it from nothing, a field closing does not.
It ends the Status frame's tail (`FieldDataDto.SessionPaintedSqM`, `SessionWorkSeconds`; NaN with no field). After
Sourcery's review of fork #671 (12 Dec 2026): the area is kept within the strips job by job (`SessionWorkTotals.NextJob`,
at each start of the job's pace: another job or field, a field closing, the applied area deleted), as one job's overlap let
another job's edge cells past the limit when summed over the session; and the strips' total is read and written whole
(`CoverageMapService.TotalWorkedArea`, `Volatile`: the host loop samples it while the cycle thread paints, and a double is
not read in one piece on a 32-bit Android device). Tests: `JobPaceTests`, `FieldProgressTests` (`The_session_counts_...`,
`The_applied_area_deleted_leaves_the_session_...`, `The_sessions_ground_is_kept_within_each_jobs_own_strips`),
`SessionCountFrameTests` (RemoteServer: the frame, `transport.js` in node, the row and the card's width rules).

### Host ↔ client commands
The client sends `id|arg` strings (`transport.send('track.select|0')`). `RemoteServerWiring`
(in `RemoteWiring`) switches on the id and calls the VM; `RemoteServerWiring.Helpers.cs` holds
the `config.set|key:value` table. Projectors (`SceneProjector`, `CoverageProjector`) build the
DTOs in `Contracts.cs`, `WireCodec` encodes them, `MapBroadcaster` schedules the sends.
A command may be longer than the socket's read buffer (a boundary or an obstacle drawn on the map,
a curve's points saved from the map editor, a bug report's text): `WebSocketHub` joins the pieces of
one message before it is dispatched, up to `MaxCommandBytes` (1 MB; a longer one is dropped whole and
logged). It read into 1024 bytes and took each piece as a command of its own, so a command over
1024 bytes was cut there (the last number too, in the middle) and its other pieces were unknown
commands: an outer boundary of 325 points sent as *Draw on map* sends it became 68 points, 1.36 ha
for 13.24 (Couto da Ribeira, 21 Nov 2026). Tests: `WebSocketHubTests`.

**A page left open over an update of the host** (fork only; Sourcery on fork #60): the host serves the page it was
built with, but a tab left open while the host is updated (a restart with a new build, a tablet's browser on another
machine's host) connects again with the old page, which reads a frame given a new field at the wrong places: a wrong
field drawn, or every frame of that kind failing. The Hello frame ends with the host's build (`WireCodec.BuildId`: the
module version id of `AgOpenWeb.RemoteServer`, which holds the page and the wire codec; the build is deterministic, so
the same sources give the same id and a restart of the same build changes nothing), and `transport.js` keeps the build
of the first Hello: a link that comes back to another build (or to a host from before the build was sent) says so in
the host's log (`diag.page`), reads nothing more from that link and loads the page again (`reloadForBuild`). A page
from before this does not do it, so the first update after it still needs a reload by hand. A field added to a frame
still goes last, for that update. Tests: `HostBuildReloadTests` (the page's `transport.js` run in node on the frames
`WireCodec` writes).

### The Vehicle & Tool picker's lists
The picker's lists (`fillHubList`, `refreshHub` in `js/wizards.js`) start on the profiles in use each time it opens, and
go to the one in use again when it changes while it is open (a profiles frame: another screen, a hand test's setup, New, a
rename); a name picked stays picked only while the profile in use is the one shown. *Configure Vehicle…* and *Configure
Tool…* load the name picked (`profile.configureVehicle` / `profile.configureTool`, `ProfilePicker`), and a name picked on
an earlier visit stayed picked: a hand test set up with the sprayer's boom was driven with the seed drill the app had
started with (6 Dec 2026), and after New the list stayed on the profile before it. Every pair the picker loads is in the
log (`[Profile] profile.configureTool: Puma 180 / Gaspardo Diretta loaded (was Puma 180 / Barra pulverizador)`), as the
pair in use after it: a tool profile that does not read leaves the tool before it in use (the tool is read best-effort),
and the log and the operator say so (Sourcery on fork #598), by the load's own answer (`IConfigurationService.LastToolProfileNotRead`:
asked for the tool already in use, its name is the one asked for either way; Sourcery on fork #618); after a vehicle
profile of the older combined kind (v1, AgOpenGPS XML), which sets the tool as it is read, they say the tool settings in
use are that vehicle profile's (`LastToolSettingsFromVehicle`, `IVehicleProfileService.LastLoadCarriedTool`). The wiring's door is
`RemoteServerWiring.ApplyProfileCommand`. Tests: `VehicleToolHubPageTests`, `ProfilePickerTests` (`A_pair_loaded_by_the_picker_...`,
`A_tool_profile_that_does_not_read_...`, `The_tool_in_use_asked_for_again_...`),
`ProfileCommandLogTests` (ViewModels: through the wiring). Fork only.
**A new tool by its implement** (24 Dec 2026, an installer's idea: choosing the implement gives the profile its name; fork
only, as official has no implement pictures): the list above the tool's name box (`#vth-implement`, `fillHubImplements`)
holds the rows of `IMPLEMENT_PICTURES` for the vehicle type in use, under the tool type each is made for. The one chosen
puts its name in the box (`implementProfileName`: up to the first comma or bracket, nothing a file name can't hold, a number
after it when a tool has that name), for the operator to change; a name typed before is left. New then sends
`profile.new|tool\t<name>\t<picture>\t<type>` and `ProfilePicker` makes the tool with that picture and that type (an
implement there is not, or one behind a combine, is refused and nothing changes); its measures are the tool in use's, as
for any new tool, and the status says to set its width and hitch. With nothing chosen, New is as before. The list goes back to
its first row when the hub opens, a profile is picked or another tool is in use; hidden with Fork Extras › *Map drawings* off
and with New locked by the installer lock. Tests: `ProfilePickerTests` (`New_tool_made_for_an_implement_...`,
`New_tool_for_...`), `VehicleToolHubPageTests` (the page in node; every implement's name in every language can name a profile).

### A recorded path played back, on the map
The way from the tractor to a recorded path being played (the Dubins approach, `State.RecordedPath.DubinsApproachPath`
while `IsFollowingDubinsToPath`) is the Scene's `UTurnPath` (while a path plays no U-turn is planned, and a turn left
from before Play is not drawn), and the path in use (`RecordedPoints`: picked in the Playback list, reversed, just
recorded, played) is the last of its `RecordedPaths`, whatever *Rec paths* shows, as AgOpenGPS draws them
(`CRecordedPath.DrawDubins`, `DrawRecordedLine`; the same green and yellow). The VM gave them only to `IMapService`,
which is `NullMapService` on every head, so AutoSteer followed lines the map did not show. While a path plays it is the
route the pipeline was given at Play, so it is not replaced until playback stops: picking another path and starting a
recording are refused ("Stop the recorded path first", `RefusedWhilePlaying`), and opening the panel no longer reloads
it from the file (which lost a Reverse), as AgOpenGPS disables Pick and Record while it drives a path
(`btnPathGoStop_Click`). `SceneProjector`; tests: `RecordedPathOnMapTests` (RemoteServer), `RecordedPathMapStateTests`.
Fork first, proposed to the official repo (25 Nov 2026).

### Tram passes highlighted
Tool › Tram › *Highlight tram passes* (`TramConfig.HighlightPasses`, `tram.highlight`, and *First highlighted pass*,
`TramConfig.HighlightFirstPass`, `tram.highlightFirst`, 1 to 999 with 1 = 1R; saved with the tool profile as
`tram.highlight` / `tram.highlightFirst`; **off by definition**, also in an older profile and an AgOpenGPS one; a normal
setting, not a Fork Extra; fork only). Derek, an installer (20 Dec 2026): AgOpenGPS's tram lines are complicated, and the
makers' way is to mark every Nth pass, the one the sprayer's tyres will follow (a 3 m drill and a 24 m sprayer: one pass in
8). N is the tram width over the pass width (`TramPassRule.Every`: `TramConfig.TramWidth` over the implement's width less
its overlap, rounded, from 2; a remainder over 2 % of a pass is said on the Tool page, the marked passes drifting off the
tram tracks), counted from the first highlighted pass (`TramPassRule.IsTramPass`, pass index 0 = 1R, -1 = 1L). Not Tram ›
*First tram pass* (`tram.line`), which counts in sprayer passes for the tram systems. The GPS cycle makes the lines of the
tram passes within `TramPassRule.Reach` (3) tram widths either side of the pass shown, as it makes the extra guidelines
(`GuidanceStep.TramPasses`, the shared `AddPassLines`: the pass's own line with the nudge, the implement's side shift and
the pass offset, a curve's offset reference; cached by pass, track and settings, so nothing is made per fix), leaves the
pass shown out of them and says whether it is one (`TramPassLines`, `GuidanceSnapshot.TramPasses`). The Scene gets them
from the wiring, not the view model (`RemoteServerWiring`'s `TramPassesProvider`, the last cycle's, kept as each cycle
ends; `SceneProjector` draws none while no pass is shown, a field closed or guidance stopped), and ends with them (the lines
as the guidelines, then u8 on a tram pass, i32 N); the Config frame's tail ends with the two settings (u8, i32);
`transport.js` reads each only when the frame has it. The page draws them orange over the extra guidelines
(`drawTramPassesSk` in `js/map-draw.js`), an orange glow under the guidance line on a tram pass (`drawTramPassShownSk`) and
*Tram pass* beside the pass label (`#pass-hud-tram`, `updatePassHud` in `js/overlays.js`). The Tram tab shows the setting,
the first pass, *Use the pass shown* (sends the first highlighted pass that makes the pass shown one,
`tramFirstFor` in `js/config-panels.js`; the quick button *Tram pass here* does the same from the map) and a line saying one pass in N and which (`tcTramHint`). Drawing only: the tram
systems, the tram lights and sections, the steering and the sections are as before. Official develop has nothing like it.
Tests: `TramPassRuleTests` (Models), `TramPassHighlightTests` (the cycle), `ToolProfileUTurnTramTests` (the profile),
`TramPassesWiringTests` (ViewModels: a real cycle through the wiring), `TramPassFrameTests` (RemoteServer: the frames,
`transport.js` and the Tram tab's functions in node, the page).

### MainViewModel is the control brain
`MainViewModel` has no view. It runs on the single `HostLoopDispatcher` thread (the "UI
thread" stand-in, `IUiDispatcher`), coordinates services, and is driven only through
`RemoteServerWiring`. The refactor of November 2026 (`Plans/Completed/MAINVIEWMODEL_REFACTOR_PLAN.md`)
set where it is going: **the VM is a consumer of the application, not the application**. The rules
that follow from it:
- **A new feature does not add to MainViewModel.** Its state and logic go in a service of its own
  (built by DI, its config and state injected: no new `ConfigurationStore.Instance` or
  `ApplicationState.Instance` users); the VM only forwards the web command to it, until the
  commands move to the services themselves.
- **The backend owns lifetimes.** Services are registered once in `RemoteWiring/BackendServices.cs`
  (a head adds only its own few), joined in `WebBackend.WireCrossServices`, started by
  `WebBackend.StartServices` in a stated order and stopped in reverse by `StopServices`. The VM
  constructor only subscribes; it starts nothing.
- **A field's state lives in the field session.** `FieldSessionData` (flags, headland segments,
  boundary list, tracks) is made new on every open and close. Opening and closing are each one
  declared list of steps with the reason for each place (`MainViewModel.FieldSession.cs`); each
  domain's open sits beside its close (`MainViewModel.FieldSteps.cs`). A new domain adds both;
  `BusyFieldLifecycleTests` (a busy field on the real services, then closed) shows what a missing
  close leaves. Work that finishes after the field changed is dropped: the field's NTRIP switch
  carries the session number, the boundary imagery the field it was started in.
- **Every service states its thread.** Who owns its state, who reads it from where, and how a
  change crosses (a post, a snapshot, an intent); writes are checked with `OwnerThread` /
  `IUiDispatcher.CheckAccess` in debug and test builds. The VM's own are in `MainViewModel.Threads.cs`;
  the 100 Hz tick is `ControlTick`, the 30 Hz render pull `RenderPose`.
- **The GPS cycle is its list of steps** (`GpsPipelineService.RunCycle`, on the pipeline's
  worker thread): `PoseStep`, `UTurnStep`, `GuidanceStep`, `ContourStep`, `HeadlandStep`,
  `AutoSteerRules` (`Services/Pipeline/Cycle/`), each owning its state. The host loop's changes are
  taken at the cycle's start (intents in, the snapshot the one way out). A new step goes in the list
  where its order is explained, and adds no allocation per fix.
- `MainViewModelSurfaceTests` lists the public members the rest of the app uses; change it on
  purpose, never as a side effect.
- `ArchitectureTests` hold these rules against `TestData/ArchitectureBudgets.txt`: MainViewModel's
  lines and fields may not grow, no new uses of the static instances, no service built or started
  by the view model, and a new service states its thread. Counts only go down; a change the file
  should take is made on purpose (`AGOPENWEB_UPDATE_ARCHITECTURE=1`) and its diff reviewed.

It is a partial class split by domain:

| File | Domain |
|------|--------|
| `MainViewModel.cs` | Core state, constructor, DI, properties |
| `MainViewModel.Commands.Track.cs` | Track/AB line commands |
| `MainViewModel.Commands.Boundary.cs` | Boundary, headland, AgShare commands |
| `MainViewModel.Commands.Fields.cs` | Field open/close/create, jobs |
| `MainViewModel.Commands.Navigation.cs` | View settings, camera, day/night |
| `MainViewModel.Commands.Hotkeys.cs` | Hotkey configuration and dispatch |
| `MainViewModel.Commands.Settings.cs` | App directories, language, reset settings |
| `MainViewModel.Commands.Simulator.cs` | Simulator controls |
| `MainViewModel.Commands.Configuration.cs` | Vehicle/tool configuration |
| `MainViewModel.Commands.Wizards.cs` | Setup wizards |
| `MainViewModel.YouTurn.cs` | U-turn path generation and following |
| `MainViewModel.Guidance.cs` | Guidance algorithm orchestration |
| `MainViewModel.GpsHandling.cs` | GPS data processing |
| `MainViewModel.SectionControl.cs` | Section on/off logic |
| `MainViewModel.BoundaryRecording.cs` | Boundary recording state |
| `MainViewModel.Ntrip.cs` | NTRIP connection management |
| `MainViewModel.Simulator.cs` | GPS simulator state |
| `MainViewModel.ViewSettings.cs` | Display/view settings |
| `MainViewModel.FieldData.cs` | Field data card: trip distance, boundary area |
| `MainViewModel.FieldSession.cs` | The field session: its number, its data, the open and close steps in order |
| `MainViewModel.FieldSteps.cs` | Each domain's open step beside its close step |
| `MainViewModel.Threads.cs` | The control-path glue and the thread each handler is raised on |
| `MainViewModel.*.Remote.cs` | Web-client-only flows (field builder edits, headland, KML, tram) |

**Since the official refactor** (#977, merged 27 Nov 2026, `Plans/Completed/MAINVIEWMODEL_REFACTOR_PLAN.md`): the services are
registered once in `Shared/AgOpenWeb.RemoteWiring/BackendServices.cs` (a head keeps only its own: logging, network,
battery, device report, VT), so a new service goes there, not in the three heads. Opening and closing a field are
declared steps (`MainViewModel.FieldSession.cs`, each with the reason for its place; the bodies in
`MainViewModel.FieldSteps.cs`, each domain's open beside its close): a new thing a field starts gets an open step and
a close step there. The fork's own steps are listed there too (obstacle choice notice, field progress, U-turn skip)
with their methods in the fork's files (`MainViewModel.Obstacles.Remote.cs`, `.FieldProgress.cs`, `.YouTurn.cs`). Flags,
headland segments and tracks are the field session's (`FieldFlags`, `FieldHeadland`, `HeadlandSegmentBuilder` with the
fork's Along the Passes, `TrackFile`). The characterization tests and `Tools/settings-readers/settings-readers.txt` hold
the fork's data: at a sync remake them (their update switches) and check every difference is a fork feature.
So do the architecture budgets (`TestData/ArchitectureBudgets.txt`, official #997): MainViewModel's lines and fields
with the fork's features, and the fork's own service files whose doc comment states no thread (the field move, the
sprayer, the U-turn's front tool, go-around bend, line entry, obstacles and trailed turns): remake them with
`AGOPENWEB_UPDATE_ARCHITECTURE=1` and check every new line is a fork file.
Rounds 4 and 5 (#981, #983, merged 28 Nov 2026): the 100 Hz tick is `ControlTick` (`Services/Pipeline`, wired in
`WebBackend.WireCrossServices`) and the render pull `RenderPose.OnRenderPullTick`, with the fork's time-lapse lines (the
pose at the motion clock's now, `RenderPoseMs` real time). The GPS cycle is its list of steps (`ProcessCycle`'s header;
`Services/Pipeline/Cycle`: `PoseStep`, `UTurnStep`, `AutoSteerRules`, `ContourStep`, `GuidanceStep`, `HeadlandStep`), each
with its own state, and the fork's parts are in the step they belong to: the RTK hold in `PoseStep`; the U-turn's stamps
(a moved line, the spacing, the reaches, the trailed swing), the gate for a way onto the line and the switch-off log in
`UTurnStep`; Go around bends, the front implement's line and follower, a closed pass that does not fit, passes outside a
hard fence, the line tune's gains and the ways onto a line (`FollowWay`) in `GuidanceStep`. The line entry and the side
step stay in the pipeline and reach the guidance through `GuidanceStep.Working`, `ForgetSteering`, `TellPass` and
`OffsetPasses`. The fork's AutoSteer guards (obstacles, the end of a pass, outside or across a hard fence, the side step)
run in the cycle just after `ApplyAutoSteerRules`, as they ran after its speed limits; one that switches AutoSteer off
then drops the turn and the ways onto the line, as the rules do. At a sync keep them there.

### ConfigurationStore
`ConfigurationStore` is a reactive singleton holding all runtime configuration (vehicle, tool, guidance, hotkeys, etc.). It syncs to/from `AppSettings` JSON via `ConfigurationService`.
A new service takes it (and `ApplicationState`) by injection; `ConfigurationStore.Instance` is only for the code that already uses it.

```csharp
ConfigStore.Vehicle.AntennaHeight    // Vehicle config
ConfigStore.Tool.ToolWidth           // Tool/implement config
ConfigStore.Hotkeys.GetActionForKey("A")  // Hotkey lookup
```

### Unified Track Architecture
**Key insight from AgOpenGPS creator Brian:** "An AB line is just a curve with 2 points."

All guidance track types use a single `Track` model (`Shared/AgOpenWeb.Models/Track/Track.cs`):

```csharp
public class Track
{
    public string Name { get; set; }
    public List<Vec3> Points { get; set; }  // AB lines have 2 points, curves have N
    public TrackMode Mode { get; set; }
    public bool IsVisible { get; set; }
    public double NudgeDistance { get; set; }

    // Computed properties
    public bool IsABLine => Points.Count == 2;
    public bool IsCurve => Points.Count > 2;
}
```

**A track's pass and nudge between sessions** (fork only): `Track.NudgeDistance` is the pass worked times the pass
width (the implement's width less its overlap) plus the operator's nudge, and `Track.PassWidth` the width it was counted
in (`passWidth` in `field.geojson`, set by `SaveTracksToFile` and Swap A/B, copied with the track). Selecting a track reads
the pair in that width (`TrackPassPosition.Read`, the `SelectedTrack` setter): with another implement the nudge stays
what it was and the pass is the one of the new width nearest where the old one ran. A track with no width kept (older
files, imports) is given one as the field's tracks load (`TrackFile.Load`, `TrackPassPosition.CountedWidth`): the width in
use when its number is whole passes of it, else the widest tool profile's pass width it is whole passes of
(`ToolProfilePassWidths`, every profile in the data folder), else none and it is read in the width in use, as before (and
as official); the next save keeps it. A tester's lines saved with his 8 m sprayer before the width was kept opened with
his drill nudged -0.656, +1.408 and -0.540 m (Couto da Ribeira, 5 Dec 2026). Read in the new width, a track left on pass -16
with an 8 m boom (-128 m) opened with a 3 m drill as pass -43 and a nudge of +1 m nobody made: the pass label read
"100 cm>" and every pass of a day's sowing ran 1 m right of where the line puts it (a tester's field, 3 Dec 2026).
Until a cycle has taken a track chosen anew, `State.Guidance` (the cycle's mirror) still holds the last track's pass and
nudge, so a push before then (`SyncGuidanceStateToPipeline`, with `State.Guidance.ActiveTrack` not the track) reads the
track's own pair again, not the mirror's, and Swap A/B mirrors that pair: the line cycle button pushed twice and gave the
next line the last one's pass and nudge (a tester's line opened 66 cm off, Couto da Ribeira, 5 Dec 2026). Tests: `TrackPassPositionTests`
(Models), `TrackPassWidthTests`, `ToolProfilePassWidthsTests`, `GeoJsonFieldServiceTests` (`..._TheWidthATracksPassWasCountedIn_...`).
After Sourcery's review of fork #478 (6 Dec 2026): the nudge is kept beside the number too (`Track.Nudge`, `nudge` in
`field.geojson`, written with `passWidth`; `TrackPassPosition.Keep`, `Reset`, `Mirror`): one number cannot tell a nudge of
half a pass or more (the half-pass nudge buttons, the snap to the tractor) from the nudge the other way on the next pass
(pass 1 and +4 m with an 8 m boom is 12 m, as is pass 2 and -4 m), the same lines with that implement and lines 1 m apart
with a 3 m drill; a number that is not a whole number of passes from the nudge kept (written without it) is read as
before. A track copied to another field keeps `NoPassOffset` (`TrackCopierService`): left out, a boundary-follow curve's
copy had its passes half a pass off its line (official develop the same). Tests: `TrackPassPositionTests`
(`A_nudge_of_half_a_pass_or_more_...`), `GeoJsonFieldServiceTests` (`..._TheNudgeKeptBesideTheNumber_...`),
`TrackCopierServiceTests` (`..._KeepsABoundaryFollowTrackOnItsLine_...`).
After Sourcery's review of fork #615 (7 Dec 2026, the copy of official #1022's nudge commit): `Keep`, `Reset` and `Mirror`
are pure (`TrackPassPosition.Kept`, the three set together by the view model); A and B swapped with no width mirror the
distance (a width under `MinWidth` is none, as `Read` counts it) and keep no nudge; what a track keeps, `field.geojson`
writes and it reads go by one rule (`TrackPassPosition.IsKeptWidth`: over 0.1 m and under 1000 m; `IsKeptNudge`: finite,
under 1000 m either way; a nudge of a kilometre was written and dropped on reading), and a `nudge` is read only beside
its `passWidth` (alone, `TrackFile.Load` gave it the width it works out: Sourcery on fork #619). The width Swap A/B
mirrors in, `Mirror`'s own test and the width `CountedWidth` gives a track as its field loads go by the same rule (a
track holding 1.5 km was mirrored in it, 1.5 km off and with no width kept; the next round of both reviews). A save between Reset
nudge and the next cycle writes the old nudge back (it reads the cycle's copy), as for any nudge, and as official
develop: not changed. Tests: `TrackPassPositionTests` (`..._with_no_width_...`, `The_helpers_...`,
`What_is_kept_is_what_the_field_file_keeps`), `GeoJsonFieldServiceTests` (`..._OfAKilometreOrMore_...`,
`Load_ANudgeWithoutItsPassWidth_...`), `TrackPassWidthTests` (`Swap_AB_of_a_track_with_a_width_not_kept_...`).
After Sourcery's review of the copy of official #1043 (7 Dec 2026): the pipeline takes a track with its pass and nudge
in one step, at the cycle's start (`GpsPipelineService._cycleTrack`, from `_pendingTrack` in `TakeHostChanges`). The
track was set at once and its pass and nudge only at the next cycle's start, so a track pushed while a cycle ran was
steered and reported in that cycle with the last track's pass and nudge, and the view model then took that pair as the
new track's (official develop the same). Tests: `TrackPushedMidCycleTests`; `TrackPassWidthTests` mirror the cycle
through `ApplyGpsCycleResult`, not by writing `State.Guidance`.
**A line whose width is not known is asked about** (7 Dec 2026): where `CountedWidth` finds none (the tool profile that
made the line is not in the data folder), the remainder is still read as a nudge, and the next save keeps it as the
operator's. A tester copied his fields to a tablet with only the drill's profile: a line left 2 passes of his 8 m boom
out (-16 m) opened with the 2.956 m drill 1.22 m off its passes, told only by a toast (Monte). `LineNudgeQuestionService`
(`Services/Track`, host loop, given `FieldState` and `UIState`, registered in `BackendServices`, joined and started by
`WebBackend.StartServices` after the per-implement service, so its headland offer goes first) watches the active track: a
line with no width kept chosen with a nudge that shows (`NudgeNobodyMayHaveMade`: 5 mm or more) is asked about once the
field is open (`UIState.IsBusy` off) and no dialog is shown (the view model has one at a time), on the confirmation
dialog. As it is asked the line is given the width in use beside its number, as a save keeps it (its pass and nudge read
the same): *Remove the nudge* runs the view model's `ResetNudgeCommand` (the AB line options' reset), *Keep it* (or a tap
beside the dialog) leaves it as the operator's, not asked again whichever line is chosen before the save (the save
writes the active line's width only). Nothing is asked or removed while AutoSteer is on: a toast says the line will be
asked about, and it is at the first GPS cycle with AutoSteer off (`IGpsPipelineService.CycleCompleted`, a flag read on
the cycle's thread). After Sourcery's review of fork #649 (7 Dec 2026): a line chosen with AutoSteer on was marked asked
and never was. A safety fix: no Fork Extras switch. Official develop reads every line so (it keeps no width). Tests:
`LineNudgeQuestionTests` (the service, and through the view model).

**Auto Track** (the right bar's button, `track.autoTrack`; fork only in its rule for closed tracks): while AutoSteer
is off, the track the tractor drives along (`AutoTrackPicker` in `Services/Track`, run on every fix by
`MainViewModel.UpdateAutoTrackSelection`), as AgOpenGPS's newer `CTrack.UpdateAutoTrack`: a 20° heading gate for every
track, the heading taken 4 wheelbases ahead along the track the way the tractor drives it (`lookAheadM`, a curve by its
heading there), then of the tracks that fit the one whose centre line (the line as drawn, not a pass) is nearest (T,
18 Dec 2026: the nearest-pass measure kept a parallel curve in use for 300 m on a 160-acre test field, `AutoTrackFieldTests`);
the one in use kept unless another is 1 m better or
its heading clearly fits better, held standing still, and a better pass taken after 2 m driven. The search runs every 0.5 s while the tractor is not on a line, and the line last engaged gets a slight preference (0.5 m of score) until another line is engaged or picked by hand (`AutoTrackPicker.Sync`, `LastEngagedBonusM`). A closed track (the
boundary curve, a pivot's circle) is a candidate only within 1.5 pass widths of its first lap: measured to its reference
it was nearer than the AB lines and curves over much of every field, and Auto Track brought up the boundary line only (T,
17 Dec 2026). With no track chosen it picks none, unless its button has just turned it on: then the best fit at once
(`AutoTrackPicker.PickFirst`, a field just opened; fork only). Tests: `AutoTrackPickerTests`, `AutoTrackSwitchTests`.

**Single guidance service** (`TrackGuidanceService`) handles both Pure Pursuit and Stanley algorithms for all track types. This replaced 4 separate guidance services and reduced ~2,100 lines of duplicated code.

**Shared utilities** in `GeometryMath.cs`:
- `Distance()`, `DistanceSquared()` - various overloads for Vec2/Vec3
- `ToDegrees()`, `ToRadians()` - angle conversion
- `IsPointInPolygon()` - boundary checks
- `PIBy2`, `twoPI` - common constants

### File Format Philosophy
AgOpenWeb may use different/improved formats from AgOpenGPS when it benefits code simplicity or features. Provide **one-way import** from AgOpenGPS formats rather than maintaining full backwards compatibility.

- **Formats**: a field is `field.geojson` (origin, boundaries, headland, tracks, flags, headland lines, background image placement) beside `background.png`, `contours.geojson`, `recorded-paths.geojson` and `elevation.csv`; a job's coverage is world-anchored tiles under `jobs/<task>/coverage/`. Profiles are JSON; the spec for other programs is `Docs/FIELD_FILE_FORMATS.md` (keep it in step with the code).
- **A file held for a moment** (Windows: an antivirus or the indexer opens a file just written, and a move over it is refused): a file written aside goes into its place with `AtomicJsonFile.MoveIntoPlace` (tried again for half a second, the refusal names the file), never a bare `File.Move`. The field, flags, coverage tiles, U-turn skip and settings files use it. Tests: `HeldFileSaveTests`.
- **Migration**: AgOpenGPS files found in a field folder are imported once (on open) and **deleted**; AgOpenWeb never writes AgOpenGPS formats. AgOpenGPS 6.8.2+ profiles copied into the data folder (`VehicleProfiles/`, `ToolProfiles/`, `Environment/environment.xml` or, on a fresh 6.8.2+ install, `DefaultEnvironment.xml`, as AgOpenGPS reads them) and AgIO's NTRIP caster (`AgIO/*.xml`; not the one AgIO ships with, and the default only if NTRIP was on there) are converted at start the same way (`AgOpenGpsProfileImport`, one mapping in `AgOpenGpsSettings`, which turns AgOpenGPS's signs and units into AgOpenWeb's; `NtripProfileService.ImportAgIoCastersAsync`), a profile of the same name left alone. An AB line under 10 m (AgOpenGPS's A+ line puts B 1 m from A) is read with B 100 m out along its heading (`Track.LengthenShortABLine`, from `field.geojson`, `TrackLines.txt` and `ABLines.txt`): an offset pass leaves out every point within 1 m of the one before, so it had no pass but the line itself. No compatibility code for files from older AgOpenWeb builds (no installed base yet). See `Plans/Completed/FILE_FORMAT_MODERNIZATION_PLAN.md`.

### Moving a field's drawing
Offset Fix › *Move the field instead* (`field.move|dE,dN,tracks`, `MainViewModel.RemoteMoveFieldAsync`,
`GeoJsonFieldService.MoveField`; fork only) keeps the offset in the field, for a field drawn on a photo
that is off the ground: everything drawn (boundary, obstacles, a tree's circle centre, headland, headland
lines and segments, the background photo with its Mercator box, the tracks unless left out) moves by the
opposite of the offset on the field's plane, the origin stays, and the offset goes back to 0, so the map
looks the same. What the GPS recorded (flags, recorded paths, contours, coverage) stays. The field is
closed (saved), moved on disk and opened again with its job, the simulator put back where it was; refused
with AutoSteer on, a boundary being recorded, or more than 50 m. The Offset Fix itself is not saved: a
restart puts it back to 0. After Sourcery's review of fork #192 (6 Dec 2026): the field is saved first, still open,
and one that can't be saved is not moved (the close logs a save that fails and goes on, and the field as it was on the
disk was moved and opened again); refused also while a path is recorded (the close keeps the saved tracks only) and
while a field is being saved or opened (`State.UI.IsBusy`: another move or an open ran into it), all asked again once
the coverage question is answered (`WhyNotMoveField`); a field opened meanwhile is the operator's and is left alone;
the files move all or nothing (`GeoJsonFieldService.PutInPlace`: `field.geojson`, `HeadlandSegments.json` and
`PerImplement.json` written aside as `.moving`, then put in place, the ones before kept as `.before-move` and put back
when one can't be); a field that does not open again with its boundary is told so, not as moved (the offset still moves
with the drawing on the disk). Tests: `MoveFieldTests`, `FieldMoveAllOrNothingTests`.

### A headland along the passes
Field Builder › Headland › Add › *Along the Passes* (`headland.alongPasses|ends,sides`,
`MainViewModel.RemoteCreateHeadlandAlongPasses`, `HeadlandAlongPasses` in `Models/Headland`; fork only): a headland
wide only where the passes end. The crop is every point with at least *Ends* m of field ahead and behind along the
active line's passes and at least *Sides* m from the boundary any way, so an end square to the passes gets the ends'
width, a side along them the sides', a slanted edge the ends' times the sine of its angle to the passes, and a spike
too narrow for a turn is all headland. Worked out on a grid in the passes' frame (0.25 m, coarser past 8 million
cells; marching squares, the largest ring, thinned to 5 cm; under 0.1 s on a tester's 2 km boundary). A segment of type
`AlongPasses`: `Offset` is the ends, `SideOffset` the sides, `PassHeading` the line's when it was made (an AB line, or
an open curve from its first point to its last; with none active, the field's only open line; refused with none). Saved
in `HeadlandSegments.json`, recomputed when the field opens and rebuilt when the boundary changes, as Whole Boundary; it
takes the place of a whole-boundary or along-the-passes segment, and lines drawn per edge stay. The list shows both
widths and changes them (`headland.setOffset` the ends, `headland.setSides`); not point-edited. The pane starts at 3
tool widths for the ends and 1 for the sides. Made because one width all round lost crop at the sides of a tester's
irregular fields, and lines drawn per edge (run straight on past their ends) cut half a field off at a step in its
boundary. Tests: `HeadlandAlongPassesTests` (Models), `HeadlandAlongPassesVmTests`.

### A headland, U-turn skip and line per implement
Each implement (tool profile, by name) keeps its own headland, U-turn skip choice and chosen line in each field (fork only;
Fork Extras › *Headland, U-turn skip and line kept per implement*, `ForkExtra.PerImplement`). A tester sowed with his 3 m
drill on the headland made with the 8 m sprayer (24 m at the ends, 8 m at the sides: 2 2/3 drill passes at the sides, the
south end poor; Eucaliptal, 3 Dec 2026). The field's own files still hold one of each, the implement's in use
(`HeadlandSegments.json` and `field.geojson`'s headland line; `UTurnSkip.json`, only while *U-turn skip kept per field* is
on: off, the skip stays in memory, as official, and is not touched; `ActiveTrack.txt`), so the view model, the pipeline and
other programs read them as before; `PerImplement.json` beside them keeps a copy for each implement and names the one the
files hold (`fieldHolds`; `PerImplementFile`, `Docs/FIELD_FILE_FORMATS.md`). The lines themselves are the field's, for
every implement: only which one is chosen is the implement's (the pass and nudge are read in the implement's width,
*A track's pass and nudge between sessions*). Nothing is watched while the headland is edited, the skip pressed or a line
chosen: at each switch (the field opened with another implement, another tool profile loaded with the field open:
`ConfigurationStore.ActiveToolProfileName`) and when the field closes, the files' are kept as their holder's (the one the
file names, else the implement in use until then), then the new implement's own are written in and the view model reads
them again (`MainViewModel.ReloadForImplement`) with one toast naming what changed. An implement with none of its own yet
keeps the ones in use. A profile loaded while AutoSteer is on never changes the line under the tractor
(`IGpsPipelineService.IsAutoSteerEngaged`): the line in use is kept, the toast says so, and it becomes that implement's.
An implement with no headland of its own is offered one, when the one in use is one segment along the passes or round the
whole boundary, in whole passes of its width (`HeadlandForImplement.Offer`: the ends the U-turn distance from boundary plus
twice the U-turn radius, rounded up to whole passes; the sides one pass; the drill at 8 m radius and 2 m: 18 m and 3 m) on
the host's confirmation dialog, after the field's other notices (`MainViewModel.FieldFullyLoaded`); a headland of lines
drawn per edge is kept with a toast. All of it is `PerImplementService` (`Services/Headland`, registered in
`BackendServices`, joined and started by `WebBackend.StartServices`, stopped by `StopServices`; host loop, its class
comment states the thread): the view model only reads the files again. `PerImplement.json` moves with the field (Offset
Fix › *Move the field instead*) and is copied with its headland. A tool profile renamed or saved under another name is
another implement. After Sourcery's review of fork #480 and #481 (6 Dec 2026): a switch that fails part way (a file the
disk refuses) puts back what the field's files held, the last write first (`PutInField`'s undo list), so the file's
holder still holds them; one that can't be put back either is in the log and told ("the field's may be mixed"). An
implement's own headland that does not read whole (segments or points not there or not read) is none of its own, kept
anew from the field's files at the next switch (`PerImplementFile.Headland`: read as empty, it took the headland's
place), and what this build does not read of it is kept when it is written (`SetHeadland`). The same headland is the
same segments, points, headings and distance (`Same`: another distance read as the same). The extra switched with a field
open (`OnExtrasChanged`): off, the files' are kept as their holder's and the file names no holder, so what is edited
while it is off is the field's, not the last implement's; on, what the field holds is the implement's in use. An
implement's own line renamed or deleted since is not put in (`LineInField`): the line in use is kept, the toast says so
and the name is forgotten (the operator was told the drill's line was put in, and the view model kept the one in use). A
field copied with its headland and its lines takes the line chosen (`ActiveTrack.txt`) with `PerImplement.json`, which
names the implement whose line the field's file holds. Tests: `PerImplementTests` (ViewModels: the whole chain),
`PerImplementFileTests`, `FieldCopyServiceTests`, `FieldMoveTests`, `HeadlandForImplementTests` (Models).

### Replacing a field's outer boundary
The boundary menu's *Drive around field*, *Draw on map* and *Build from tracks* each give the field its outer
boundary, and with one there already they took its place without a word (only the KML import asked). On a tester's
field (Couto da Ribeira, 20 Nov 2026) two obstacles driven round with the field's button, which sits beside the
obstacle's, each became the outer boundary: an 11.6 ha field 0.09 ha on the screen, the headland and the turn line
rebuilt on it. With an outer boundary in the field the page now asks first (`askReplaceOuter` in
`js/field-builder.js`: "Replace the outer boundary?", before a recording or a drawing starts) and names the
obstacle buttons; with none it goes on as before. AgOpenGPS asks before its one deliberate replacement, Build from
tracks ("A boundary already exists. Do you want to remove it?", `FormBoundary.cs:438-443`), then clears every
boundary, the inner ones too (`FormBuildBoundaryFromTracks.cs:711`), and its boundary tool clears them all without
asking (`FormBndTool.cs:585`); its drive around, draw on map and KML add to the list, the first entry the outer
boundary and any later one an inner (`FormBoundaryPlayer.cs:140`, `FormMap.cs:193`, `FormBoundary.cs:372`). Asking
before a drive around or a drawing, and keeping the obstacles, are ours. Every new outer boundary is in the log
with what the field had (`MainViewModel.SetOuterBoundary`: `[Boundary] Outer boundary replaced by a drive-around
recording: was 213 points, 11.60 ha; now 39 points, 0.05 ha`), so a bug report says it. The host does not refuse the
command: the scenario harnesses redraw boundaries with it. Tests: `OuterBoundaryReplacedLogTests`. Official since #903.
The menu's buttons and the recorder's have their words under the icon (*Drive round field*, *Drive round obstacle*,
...): they were icons whose words were a title, which a tablet never shows. The recorder's title is *Record Field
Boundary* or *Record Obstacle*, from the host once its recording has started (`MainViewModel.IsRecordingObstacle`,
the Boundary frame's last byte; before that, the button that opened it), where both said "Stop Record Pause
Boundary". Tests: `BoundaryRecorderKindTests`, `BoundaryRecorderPageTests` (Docs/WEB_CLIENT.md, "The screen it is
made for").

### The implement's picture on the map
Tool › Type › *Picture on the map* (`ToolConfig.Picture`, `ToolPicture`, `tool.picture`, saved with the tool profile;
fork only) draws a top view of the implement instead of the 2 m section bars and the hitch line, to scale and at the
tool's real hitch points: *Seed drill* (a trailing tool: the headstock on the tractor from the lower links to the
drawbar pin, Vehicle › Hitch; the drill turning about that pin with the tool's heading, so its working line is where
the map paints) and *Front sprayer* (a front-fixed tool: the boom at the front hitch plus the working point, its tank
on the rear lower links, Vehicle › Rear 3-point hitch). A picture is drawn only with the tool type it is made for;
otherwise, and with *Sections only* (the default), the map is as before. The setting is a list of the pictures made for
the tool type chosen (`IMPLEMENT_PICTURES` in `js/map-draw.js`, one row per picture: its type, draw function, name and
note), so a type with several implements lists them all; a new picture is a `ToolPicture` value, its icons, its draw
function and a row there. Over a picture the sections are a thin strip
where it works (`implementStrip`). Drawing: `implementPictureSk` in `js/map-draw.js`, the strip in `toolFootprintSk`
(`js/map-layers.js`); the pictures are `icons/DrillBody.png`, `DrillHeadstock.png`, `SprayerBoom.png` and
`SprayerTank.png` (200 px per metre, each one's extent in metres in its draw call). Another user's build drew its
implements over the rear tyres; these two are a tester's own machines, drawn from their measures and photos
(24 Nov 2026). A picture is also made for vehicle types (`vehicles` in its row): the drill and the sprayer for a
tractor; a combine carries only its header, *Grain header* or *Maize header* (`grainHeaderPictureSk`,
`maizeHeaderPictureSk`: drawn, not pictures, as wide as the tool and in the implement's colour, a row unit every 75 cm,
a feeder house to the combine's body; a header left in the default red is drawn in the combine's colour, `headerColour`,
as makers paint their headers, and its colour list names that red *The combine's colour*: asked 6 Dec 2026);
an articulated tractor pulls big implements, the trailed disc harrow, the ploughs, the four-rotor rake, the air seeders
and the trailed planter only so far.
A tool profile made with the picker's New, no implement chosen (*A new tool by its implement*), starts with *Sections only* and no imported drawing (`ProfilePicker`'s
`profile.new`): New copies the tool in use, and a manure spreader made with the seed drill in use was drawn as the
drill, both trailed (Renato, 21 Dec 2026). Its other measures are still copied as a start.
Tests: `ToolPictureProfileTests`, `ImplementPictureListTests` (one row per `ToolPicture` value, RemoteServer),
`ProfilePickerTests` (`New_tool_starts_with_sections_only_...`).

**Implements drawn from shapes** (fork only, 25 Nov 2026): a manure spreader, a centre-pivot mower conditioner, a quick
disc harrow, a semi-mounted roller, a reversible plough, a trailed and a 3-point disc harrow, a rear side disc mower, a
twin-disc fertiliser spreader, a semi-mounted reversible plough, a reversible disc plough and five rakes (one, two side by side,
two one behind the other, four rotors, and finger wheels in a V; `iRakeRotor`), two air seeders (a tine bar with the cart
between it and the tractor, a TBT tool, the cart from the tractor's hitch to the tank's axle; or the cart behind the bar,
following it as a trailer in the page, `implCart`) and two precision planters (mounted with a hopper on the front linkage, and
a wide trailed one; a row unit on each section when the sections are a row each, `iPlanterRows`) and an NH3 toolbar whose two-tank cart follows behind it as a trailer (`iNh3Bar`, `iNh3Cart`; the cart followed as the air seeder's, `implCart`) (`ToolPicture` 5 to 25), drawn in `js/map-draw.js` from rectangles, bars and paths like the
headers, sized from the tool's width and hitch lengths, in metres with y backwards (`implTractorFrame`: what rides on the
tractor, from the rear axle; `implTrailFrame`: a trailing tool from its pin). The part that works (bodies, discs, cutter
bar, beaters, openers, seed tubes) is always on the line the map paints, frames, arms and wheels fitting round it: clamped to look right, the
plough and the mower conditioner were drawn 0.5 m behind the strip at a tester's settings. Colours from the tester's own machines where
he sent photos, else generic; never a maker's name (the mower conditioner's above all). A tool wider than 60 m (`IMPL_SHAPES_MAX_W`: a width typed wrong made thousands of shapes a frame and stalled the map) gets the section bars instead, and Tool › Type says so where the picture's note would be (Sourcery on fork #333, #498). The rear side mower is drawn where
the tool offset puts it (`implSectionsMiddle`), as are the rakes' rotors and wheels. A plough has as many bodies as its width takes at about 40 cm each (a disc
plough a disc every 30 cm), within what is made: 2 to 7 bodies mounted, 5 to 12 semi-mounted, 2 to 6 discs; the front one
behind the rear tyre in the open furrow (`iPloughBodyPlaces`), so the work is 15 to 20 cm off the tractor's middle towards
the ground still to plough on a four-body plough, as on the ground. **The plough and the mower change side by themselves** (`implWorkLeft`): the
side of the ground still to work, from the pass label (↑ A to B, ↓ B to A) and the way the passes last changed (a pass
counts after 10 m on it without leaving a quarter of the tool's width of its line, so a turn by hand that loops over a pass does not,
or at once when a U-turn lands on it; before any change on the track, the U-turn arrow's side; followed on every Tick, a
picture shown or not, and started again on another track or field).
During a U-turn the label names the pass it lands on, driven the other way, so the ploughs turn over (the disc plough's
beam swings across) and the mower swings across as the turn starts (`implSideNow`, eased over about 3 s). **They paint
where they work** (a tester, 6 Dec 2026: "the ploughs do not paint the area really worked"): the host follows the same
side (`ImplementWorkSide` in `Services/Section`, once a GPS cycle after the guidance, from the pass the label names, the
way it is driven, the passes counted and the next U-turn's side) and moves every section that way
(`ISectionControlService.WorkSideShift`, + right of the tool, added in `GetSectionWorldPosition` and to the Scene's
section spans): the coverage, the sections' on and off and the tool's corners go with it; the line, the steering, the
U-turns and every check made from the passes do not. A plough's middle is half its width less 30 cm inside the rear tyre
from the tractor's (its front body's land side); the mower conditioner swings 25° on its drawbar, but only as far as
its strip still covers its own pass line by 30 cm (`MowerStripOverLineM`): the U-turns and the worked-pass checks read a
pass as worked from the coverage on its line, and a strip over the next pass's line would make it look worked. The
picture takes the host's side when the host moved the sections (`implHostWorkLeft`, so a page opened in the middle of a
job agrees at once) and the mower its swing from the same reach (`implMowerReach`); the texture's tile moves with the
strips (`coverageWorkShift`). Only with the picture drawn (its tool type, vehicle type and width) and Fork Extras › Map
drawings on: off, the sections are where the tool settings put them, as official. After Sourcery's review of fork #579
and #580 (6 Dec 2026): only the way between two fixes on the pass's line counts towards its 10 m, each a fix the app takes
with the tractor moving (`ImplementWorkSide.Update`'s `travelCounts`: the way from a fix off the line, to or from a fix
turned down and a receiver's noise while the tractor stands added up, the page the same with the Tick's speed); another
field starts again (its plane, so a copy of a field with the same lines too); the tool offset is taken out of such an
implement's shift (the same side every pass, while the implement changes side: the picture draws it from the tyre or
the drawbar, so the sections had the offset on top; `implHostWorkLeft` reads the sections' middle as the side's own);
one control update reads the shift once for every section (`SectionWorldPosition`); and the texture's way of each pass
(`covWay`, `covShift`) is not taken in reverse and is let go with another field, line or pass width, which also makes the
tile's frame again (`coverageWorkFrame`). Tests: `ImplementWorkSideTests`, `CoverageWorkWayTests` (RemoteServer: the
page's functions run in node).

**The vehicle's colour on the map** (Vehicle › *Machine brand*, `VehicleConfig.Color` 0xRRGGBB, `vehicle.color` as hex,
saved with the vehicle profile, the Config frame's i32 after the IMU offset; fork only): the body picture of every vehicle
type has its paint drawn in that colour (`vehicleTinted` in `js/map-draw.js`: the picture recoloured once per colour on a
canvas, each pixel scaled by the picture's own paint grey, `VEH_TINT`, so the colour picked is the colour the map shows;
AgOpenGPS multiplies its body texture by `setDisplay_colorVehicle`, which darkens it). The tyres stay black: a pixel darker
than `VEH_TYRE_MAX` inside one of the picture's tyre boxes is left as drawn, as is any coloured pixel (lights, reflectors);
the colour matrix used first painted the articulated tractor's tyres too (the tester, 24 Nov 2026). White, the default,
leaves the picture as it is. The setting is a list of the makers' colours for the vehicle type chosen (`VEHICLE_COLOURS` in
`js/settings-panels.js`, each with where its value comes from) and a picker for any other. A tester's three tractors are
red and he asked for the makers' own colours (24 Nov 2026). A maker that paints one vehicle type in another colour has a
line of its own for that type: New Holland's tractors and articulated tractors are blue, its combines yellow (PMS 123 C,
asked 6 Dec 2026). Tests: `VehicleColorProfileTests`.

**Dual wheels on the map** (Vehicle › *Wheels*, `VehicleConfig.DualWheels` 0 single, 1 dual on the drive axle, 2 dual on
both axles of a tractor; `vehicle.dualWheels`, saved with the vehicle profile, the Config frame's i32 after the colour;
fork only): a second tyre is drawn outside each tyre of the axle, `DUAL_GAP` (8 cm) out with the soil showing between
the two (`bodyDualsSk` in `js/map-draw.js`, drawn as the inner tyres are, below), joined to it by a spacer at the wheels' middle (`dualSpacerSk`: a bar only
across the gap, drawn before the tyres so it never lies over one, the colour of the tractor picture's front axle tinted
as the vehicle; the tester asked for all of it): a tractor's rear tyres, a combine's front ones and an articulated
half's are in the body picture (`VEH_DUAL`: the left tyre's outer edge, the dual's width and rows in its 256 px), a
tractor's front wheels are drawn again a tyre's width further out, turned with the inner one. The tyre drawn is the
articulated tractor's outer rear tyre: its pictures have dual wheels already, their tyres touching, so its halves are
always drawn without their outer tyres (`ART_SINGLE`, the columns kept) and get the second tyre as the others.
The list offers what each type carries (tractor: rear, front and rear; combine: front; articulated: dual). Drawing only:
the track width stays as set. A tester asked for it (25 Nov 2026). Tests: `VehicleWheelsProfileTests`.

**The tyres at their size** (Vehicle › Wheels › *Tyres, as written on them*, Front and Rear: `VehicleConfig.FrontTyre`,
`RearTyre`, `vehicle.frontTyre` / `vehicle.rearTyre`, saved with the vehicle profile, the Config frame's two strings after
the dual wheels; "" by default; fork only): the tractor picture drew its tyres the size the picture gives them whatever
the tractor (on a 1.81 m track and a 2.7 m wheelbase the rear ones 0.69 m wide and 2.05 m tall, the front ones 0.34 by
0.89 m, where the tester's 540/65R38 and 440/65R28 are 0.54 by 1.67 and 0.44 by 1.28: the rear too wide, the front too
small beside them, 1 Dec 2026). A size is read as it is written on the tyre (`TyreSize` in `Models/Configuration`: width
mm / side % R rim inches; a prefix such as IF and the load and speed after the rim are left out, a space may stand for
the slash) and kept as `540/65R38`; anything else is refused with a message (`VehicleToolLimits.Check`) and the setting
keeps what it had. The map (`vehTyreSizes`, `sizedAxleTyresSk` in `js/map-draw.js`) draws each tyre of a driven axle that
wide and that tall, centred half the track out on the axle, as the other tyres are drawn (the picture without its own),
and a dual tyre a `DUAL_GAP` beside it: a tractor's rear tyres, a combine's front (drive) ones, an articulated half's (Front
the front half, Rear the rear one); a tractor's front wheel picture and a combine's rear steering wheel picture are
stretched so their tyre is that size. Empty, the picture's own, as before. Each box shows a usual size for the vehicle
type as its example (`TYRE_EXAMPLES` in `js/settings-panels.js`: the tester's Maxxum, a combine's 800/70R32 and
600/65R28, an articulated tractor's 710/70R42); the boxes were shown on every type's page with the tractor's sizes and
drew nothing on the others (`.vc-colourrow`'s `display: flex` beat `hidden`, so the cab roof's showed too; the tester,
6 Dec 2026). AgOpenGPS, an older profile and a new one have none. Drawing only. Tests: `TyreSizeTests` (Models), `VehicleWheelsProfileTests`,
`TyreSizeConfigSetTests` (ViewModels: a value refused leaves the size kept), `MapTyresPageTests` (RemoteServer: each
type's sizes on its own wheels, the page's drawing run in node; Sourcery on fork #606).

**A tractor's cab roof at its size** (Vehicle › *Cab roof*, Width, Length and Back edge ahead of the rear axle:
`VehicleConfig.CabWidth`, `CabLength`, `CabBack`, metres, `vehicle.cabWidth` / `cabLength` / `cabBack`, saved with the vehicle
profile, the Config frame's three f64 after the tyres; 0 by default; fork only): the picture's roof is 72 % of the track
wide and a fifth of the picture long whatever the tractor, 1.31 m wide on a tester's 1.81 m track, and his GPS antennas,
on the edges of a wider roof, were drawn beside it (5 Dec 2026). With a width and a length (`cabRoof` in `js/map-draw.js`)
the picture is drawn without its roof (`VEH_ROOF`, clipped out; where the roof at its size does not reach, its place is
the picture's own rows just behind the roof carried forward, the mudguards' inner edges and the housing between them, and
the rows just ahead of it carried back: a flat dark fill cut across the mudguards, the tester asked; under them the rear
axle's housings, `rearAxleSk`, seen between the mudguards and the housing, where the ground showed: "the rear axle is
missing") and its roof again over it at that size, centred, its back edge that far ahead of the rear axle, cut to its
round corners, over the cab's base (`cabBaseSk`: dark, `CAB_BASE_MARGIN` wider at the sides and further back, its front
the roof's; where the cab sits on the mudguards it is a little bigger than the roof, the tester said, 5 Dec 2026, the
margin guessed until his measure); width or length 0 is the picture's own. A tractor only; AgOpenGPS, an older profile
and a new one have none. Drawing only. Tests: `VehicleWheelsProfileTests`.

**Rolling wheels on the map** (Screen & Alerts › *Rolling Wheels*, `DisplayConfig.RollingWheels`, `display.rollingWheels`,
in AppSettings, on by default; the Display part of the Config frame ends with it; fork only): the tyres' tread moves as
the wheels roll (`js/map-draw.js`). With Fork Extras › *Map drawings* on, each tyre is drawn under its picture as a
cylinder seen from above (`rollingTyreSk`: one `drawVertices` mesh of 12 bands, the tread repeating along it, bunched and
darker towards its ends; `vehTyresDrawn`) and the picture leaves its own tyres out (`vehicleTinted` with roll: the dark
pixels in `VEH_TYRES` holes), the setting on or off: it only says whether they roll (`vehRolling`; off, `rollMove` is
`ROLL_STILL` and each tyre stays where it stopped). Off drew the picture's own tyres, which are not those (the tractor's
lugs on its sides only and a dark block behind each mudguard, beside dual tyres drawn with their tread; the holes from
row 134 took the bottom of the step on each mudguard, and the front wheel's to row 58 its mudguard's edge), so the tyres
and the mudguards changed as it was switched (the tester, 6 Dec 2026). The top of a tyre moves forward by the distance its wheel rolled (`rollDist`: each frame's
move taken at the wheel, so outer and steered wheels roll further in a turn, a jump of 5 m or 0.5 rad not rolled), and
the tread is drawn at the tyre's width, so a big rear tyre's lugs pass slower than a front's. The big tyres use the
articulated outer tyre's tread turned upside down (`flip`: a drive tyre's chevrons point the way it drives on top of the
tyre, and that picture has them the other way; the tester, 6 Dec 2026), the front wheels their own (`TREADS`); the
combine's rear wheels stay as they are. A tester asked for it (25 Nov 2026). Tests: `RollingWheels_OnByDefault_AndForSettingsSavedBeforeIt`,
`MapTyresPageTests` (the same tyres on or off, still while off and no jump when on again, the seed drill's wheel too).

**The tractor's tail lights and brake lights** (fork only, `js/map-draw.js`): the tractor picture has its red and amber
lights on the tyre behind each mudguard, so from above they stood in the air behind it, and over a rolling tyre they
floated (the tester, 26 Nov 2026). They are taken out of the picture (`VEH_LIGHTS`: left out where its tyres are drawn
under it, else painted with the tyre round them) and drawn on the mudguards' rear ends (`tailLightsSk`, `TAIL_LIGHT` in the picture's
pixels). The red ones are brake lights (`brakeSample` on every Tick's speed, smoothed; `brakeLightsLit`): lit, with a
glow on the ground behind, while the tractor slows down (the speed falling and 0.1 m/s under the highest of the last
0.5 s, held 1 s after, so one tap of the simulator's speed down shows), dark at a steady speed, off as soon as it
speeds up again (0.03 m/s in one Tick) and below 0.1 m/s. The
simulator's Stop stops at once, so it lights nothing. Drawing only. **The 3-point links**: an implement drawn on the
lower links (`iLowerLinks`: the shapes' headstocks, the front sprayer's rear tank) draws the links from under the
tractor's axle housing to its own pins, and the tractor is drawn without the links in its picture (`VEH_LINKS`,
`implOwnLinks`): they ended about 1 m behind the rear axle whatever the Rear 3-point hitch, short of the tank's pins
at 1.2 m (the tester's sprayer, 26 Nov 2026), and showed beside the shapes' own links. **The seed drill's headstock**
is a casting: its link balls are 0.50 m ahead of the pin the drill turns about and 0.965 m apart (`DRILL_BALLS_TO_PIN`,
`DRILL_BALL_SPREAD`, the tester's measures), so Vehicle › *Drawbar pin* (`vehicle.hitchLength`) is the rear axle to that pin
(the balls plus 0.50 m: 1.70 m with the balls at 1.20 m), and the drill draws the tractor's two lower links to its balls itself (no top link: a two-point
hitch): the links in the tractor's picture ran on past the balls (the tester's marks, 1 Dec 2026). With a hitch too short
for links (the balls less than 0.35 m behind the axle) the tractor keeps its own. The drill's picture has his machine's
handrail the whole width, its beacon at the centre and a GPS antenna on a plate at each top corner (*A GPS on a trailed
implement*, above); the pictures are made by a generator kept with the tester's files, not in the repository.
**The seed drill's own wheels** are 1.06 m from its middle (`DRILL_WHEEL`), inside its sides, not flush with them (the
tester, 1 Dec 2026). They are drawn again over the picture as the tractor's tyres are (still with *Rolling Wheels* off)
(`rollingTyreSk`, `implWheelRoll`: the distance the wheel's place on the ground moved along the drill's heading, from
the frame before only, a jump of 5 m or 0.5 rad not rolled, as the tractor's; `rollFrame` counts every frame in
`skFrame`, the map drawn or not, so the way driven under the card drawer is not rolled in one step), and
they turn only while no section is on (`implSectionOn`: the Tick's codes 1 to 3): sowing, the drill is carried on its
coulters with the wheels off the ground; lifted, it runs on them, and the tester asked for that as the sign of which it is.
**The vehicle's GPS antennas** (fork only; the tester asked for them as on his drill, 5 Dec 2026): drawn over every
vehicle picture where Vehicle › Antenna puts them (`gpsAntennasSk` in `js/map-draw.js`, in the vehicle frame: *Pivot
distance* ahead of the pivot, *Offset* right of the centre line; the map's pose is the pivot, so that is where the antenna
is), with the drill's look (a black antenna on a grey 15 cm plate). With Dual GPS on the second is drawn as far left as
the first is right (`gpsAntennaPlaces`: side by side, the usual mount and the tester's, 0.75 m each side); the app has no
setting for where it is, so with the first on the centre line only one is drawn. The height is not drawn (the map is
seen from above). Drawing only.

**The implement's colour on the map** (Tool › Type › *Colour on the map*, shown with a picture chosen; `ToolConfig.PictureColor`
0xRRGGBB, red by default (`ToolConfig.DefaultPictureColor`), `tool.pictureColor` as hex, saved with the tool profile, the
Config frame's i32 after the picture; fork only): every picture drawn from shapes is drawn in it, its paint (`IC.red`,
`IC.green`, `IC.yellow`, the rake's tines, the finger wheels) in that colour and its darker parts (`IC.redD`, ...) in a shade
of it (`implRecolour`, applied in `ip`); tyres, discs and grey frames and tanks keep theirs. A combine's header takes it
too. The seed drill and the front sprayer are pictures from photos and keep theirs: the panel shows a note in place of
the list. The list is plain colours by name, no maker's name (`IMPLEMENT_COLOURS` in `js/config-panels.js`), and a picker
for any other. A new tool profile, one saved without a colour and one saved with the old "own colours" (-1) have red: no
"own colours", as implements are not one colour (a tester, 25 Nov 2026). Tests: `ToolPictureProfileTests`.

**The painted area's texture** (Tool › Type › *Painted area*, shown with a picture chosen; `ToolConfig.PaintedArea`,
`PaintedAreaLook`: the work's texture (the default), the coverage colour with the work's pattern, or the plain colour;
`tool.paintedArea`, saved with the tool profile, the Config frame's i32 after the picture's colour; fork only): each
picture's row names the work it does (`work` in `IMPLEMENT_PICTURES`: ploughed, harrowed, rolled, seeded, planted,
sprayed, fertiliser, manure, mown, raked; none for a combine's header), and the painted area is drawn with that work's
texture. `js/work-textures.js` makes the tile on a canvas once per work and pass width (the tool's width less the
overlap): a pass wide (two for rolled) and 4 m along, its furrows, rows, tramline and swath fitted to the pass so tiles
meet without a seam. `drawCoverageWorkSk` (`js/map-layers.js`) draws the coverage image through an SkSL RuntimeEffect
with two children, the coverage (its alpha; its colour for the pattern) and the tile (Repeat, mipmapped: zoomed out the
field fades to the work's mean colour), laid along the passes of the line in use (`scene.toolPass`; on a curve from its
first point to its furthest, so the pattern keeps one direction), its edge on a pass edge. The crisp edge along
each side of a pass (`drawCoverageEdgeSk`, 0.6 m) carries the same tile, taken to the screen by the ground's projection
(perspM's x, y and w rows): in a plain colour it hid the texture on more than half of a 2 m pass. Tilted, the band is
0.6 m on the ground everywhere, each side laid on the ground and then projected. The stroke it was before had 0.6 m
times pxPerM in pixels at every depth, and far from the camera it covered metres past the painted area and the field's
edge (a tester's Android tablet, the fps test's 3D views, 25 Nov 2026). A screen that draws the
map on the CPU (`drawnByCpu` in `js/alerts.js`: no WebGL context, or llvmpipe, SwiftShader...) keeps the plain colour:
on SwiftShader the texture cost a fifth of the frame rate with the painted area filling the screen (20 to 16 fps on
Tapada da Casa, the whole field the same), on a GPU it is two lookups a pixel. The texture is the tool's now, for the
whole job (a job is one work). Asked by the tester (25 Nov 2026) after the ploughs' pictures. Tests:
`ToolPictureProfileTests`, `ImplementPictureListTests` (every work a texture, every texture a work).
**A sharp edge on the painted area** (`drawCoverageSharpSk` and the cut in `COV_WORK_SKSL`, `js/map-layers.js`; official since #1087 in a shader of its own, `COV_SHARP_SKSL`, the fork's cut kept in `COV_WORK_SKSL` at the sync of 15 Dec 2026, with official's fallback below): each
cell of the coverage image holds the share of it painted as its alpha (`GetDisplayCellAlpha255`: an edge cell under 1, one
75 % painted whole), and drawn with bilinear sampling the painted area faded out over one to two cells along every edge. The
cell grows with the field (0.2 m and more past 25 ha, more on a tablet's quality), so every side of a pass had a blurred band
about half a metre wide, and the crisp stroke above covers only its inner half and only in a job painted since it opened (a
tester's drill in the simulator, 1 Dec 2026). The shader now cuts the painted area where the ground is half painted
(`COV_HALF`, the host's alpha for a cell half painted), smoothed over about one device pixel at the zoom (`covEdgeSoftness`),
in the texture, the colour with the pattern and the plain colour (mode 2, its own draw), live and in a job opened again. A
screen that draws on the CPU keeps the bilinear fade (a shader over the painted area costs it frames). Sharp, the edge shows
the small steps the map painted in a tight turn, which the fade hid. Both shader draws put the canvas back and delete their shaders in a
`finally`, and a shader not made this frame or a draw that throws gives the bilinear image, said once (official #1087's
fallback, `covShaderFailure`), and `renderSkia` starts each frame from no saves (skFrame draws the next frame on the same canvas after a throw).
Tests: `PaintedAreaEdgeTests` (the page's cut is the host's half-painted alpha, and the page's own shader, run in SkiaSharp,
cuts there in every look).
**The painted area ends at the implement's edge** (official #1162, #1163): a cell the implement painted in part showed up to
most of a cell past the swept edge, soft bumps outside the crisp edge. The host sends each edge line with the unworked side on
its left, and the page cuts the painted cells off past it (`clipOutsideCoverageEdges`, a clip kept while the lines are the
same). The fork's texture is drawn inside the same clip. Tests: `CoverageEdgeClipTests`, `CoveragePerimeterTests`.
**The frame rate test** (`js/fps-test.js`, started by `js/frame.js` only with `?fpstest` in the address, `http://<host>:5174/?fpstest`; fork only): a panel with Start; the camera is moved through seven views (top at 40, 12 and 4 px/m, the whole painted area, tilted 60° and 65°, zooming 2-60 px/m) and each is drawn in the three looks for 5 s, the frame cap off, then the table (fps and draw time per view and look, frames over 50 ms, texture against plain) on the screen, in the log as `[Browser] ... page: FPS test:` lines (`diag.page`, observers too) and as a text file. The look is changed on that page only (a copy of `config`), the camera put back; any screen, a tablet's browser on another machine's host too.

## Technology Stack

- **.NET 10.0** - Target framework
- **Web client** - HTML/JS, CanvasKit (Skia WASM); no framework
- **Photino.NET 4** - Desktop launcher window (WebView2 / WKWebView / WebKitGTK)
- **WKWebView / android.webkit.WebView** - the iOS and Android shells
- **CommunityToolkit.Mvvm** - ObservableObject/RelayCommand in the control brain
- **Microsoft.Extensions.DependencyInjection / Hosting** - DI, daemon lifetime (systemd, Windows Service)
- **SkiaSharp 3.119.4** - server-side imagery work (`BoundaryImageryCapture`, `/backpic.png`); each head references its native package
- **NUnit 4 + NSubstitute** - Testing

## Key Files Reference

| File | Purpose |
|------|---------|
| `Shared/AgOpenWeb.ViewModels/MainViewModel.cs` | Control brain, constructor, DI |
| `Shared/AgOpenWeb.RemoteWiring/WebBackend.cs` | Boots the backend every head uses: joins, starts and stops the services |
| `Shared/AgOpenWeb.RemoteWiring/BackendServices.cs` | The one registration of the services all three heads share |
| `Shared/AgOpenWeb.Services/Pipeline/GpsPipelineService.cs` | The GPS cycle: its steps (`Pipeline/Cycle/`) in order |
| `Shared/AgOpenWeb.Services/Pipeline/ControlTick.cs` | One 100 Hz control tick: tool, sections, PGN 254/239 |
| `Shared/AgOpenWeb.RemoteWiring/RemoteServerWiring.cs` | Web command → VM routing |
| `Shared/AgOpenWeb.RemoteServer/RemoteServerHost.cs` | Embedded web server, routes, static assets |
| `Shared/AgOpenWeb.RemoteServer/SceneProjector.cs` | Host state → DTOs |
| `Shared/AgOpenWeb.RemoteServer/WireCodec.cs` | Binary wire encoding (pair with `wwwroot/transport.js`) |
| `Shared/AgOpenWeb.RemoteServer/wwwroot/js/` | The web client, one classic script per feature (`Docs/WEB_CLIENT.md`) |
| `Shared/AgOpenWeb.RemoteServer/wwwroot/i18n.js` | Client-side translation |
| `Shared/AgOpenWeb.Models/Track/Track.cs` | Unified track model (AB lines + curves) |
| `Shared/AgOpenWeb.Models/Base/GeometryMath.cs` | Shared geometry utilities |
| `Shared/AgOpenWeb.Models/Configuration/ConfigurationStore.cs` | Reactive config singleton |
| `Shared/AgOpenWeb.Services/Track/TrackGuidanceService.cs` | Pure Pursuit + Stanley guidance |
| `Shared/AgOpenWeb.Services/YouTurn/YouTurnStateMachine.cs` | U-turn planning and following |
| `Shared/AgOpenWeb.Services/Coverage/CoverageMapService.cs` | Coverage detection + display grids, tiles |
| `Shared/AgOpenWeb.Services/Ntrip/NtripSession.cs` | NTRIP connection: request, reply, retry, timeouts, status |
| `Shared/AgOpenWeb.Services/NtripClientService.cs` | NTRIP RTK corrections: frames the stream, forwards it to the GPS module |
| `Shared/AgOpenWeb.Services/ConfigurationService.cs` | AppSettings ↔ ConfigurationStore sync |
| `Platforms/AgOpenWeb.Desktop/Program.cs` | Desktop mode selection |
| `Platforms/AgOpenWeb.Desktop/Launcher/LauncherEntry.cs` | Photino window: all-in-one app or `--console` supervisor |
| `Platforms/AgOpenWeb.iOS/LauncherViewController.cs` | iOS head: WKWebView over WebBackend |
| `Platforms/AgOpenWeb.Android/MainActivity.cs` | Android head: WebView, Back/Exit, startup probe |

## Service Interfaces

Services use interface-based design in `Shared/AgOpenWeb.Services/Interfaces/`:
- `ITrackGuidanceService` - Unified guidance (Pure Pursuit + Stanley) for all track types
- `IGpsService` - GPS data processing and position updates
- `IUdpCommunicationService` - UDP communication with AgOpenGPS modules
- `INtripClientService` - NTRIP caster connections for RTK
- `INetworkWatcher` - the one place that notices network changes (plus a 30 s heartbeat); UDP discovery, NTRIP retry and the bug report outbox subscribe in that order
- `IFieldService` - Field loading/saving/management
- `IBoundaryRecordingService` - Recording field boundaries
- `IMapService` - Historical map hook; every head registers `NullMapService` (the web client renders)
- `IConfigurationService` - AppSettings ↔ ConfigurationStore sync, vehicle profiles
- `IVehicleProfileService` - Vehicle profile CRUD
- `INtripProfileService` - NTRIP profile CRUD
- `IAutoSteerService` - Zero-copy GPS→steering pipeline
- `ISettingsService` - AppSettings JSON persistence
- `ICoverageMapService` - Worked area tracking
- `ISectionControlService` - Automatic section on/off based on coverage/boundaries
- `IUiDispatcher` / `IUiTimerFactory` - the host-loop thread the VM runs on (`HostLoopDispatcher`)

## Platform-Specific Code

Platform projects contain only what **must** differ per platform: the process entry, the web
view shell, DI setup, and platform services (battery, data root, imagery capture process).
Everything else lives in `Shared/`.

### Desktop
- `Program.cs` - mode selection (see above); the imagery-capture child process entry
- `HeadlessHost.cs` / `BackendHost.cs` - daemon lifetime; the backend used by both modes
- `Launcher/` - `LauncherEntry` (Photino window), `WebViewLauncher` (all-in-one), `ConsolePage` (`--console` HTML supervisor), `ScreenAwake`
- `ImageryCaptureProcess.cs` - Skia imagery compositing in a throwaway child process (crash isolation)
- `DependencyInjection/ServiceCollectionExtensions.cs` - DI setup

### iOS
- `AppDelegate.cs` - window, landscape lock, saves on background/terminate
- `LauncherViewController.cs` - WKWebView, startup + retry, external links to Safari, keep screen on
- `IosImageryCapture.cs` - imagery capture in-process
- `Services/IOSBatteryService.cs`, `DependencyInjection/`, `Info.plist`

### Android
- `AndroidApp.cs` - `Application`; `AndroidDataRoot` init; holds `Services`
- `MainActivity.cs` - WebView, probe-and-retry startup (#73), Back → "Exit AgOpenWeb?", immersive mode, keep screen on
- `LauncherWebClients.cs` - navigation policy, external links, console → logcat
- `BackendService.cs` - foreground service owning the backend (survives backgrounding)
- `WebKeyboardBridge.cs` - `window.agnative.hideKeyboard()`

What each shell must provide to the web UI (JS + WASM, audio without a gesture, `window.open`
to the system browser, keep the screen awake, localhost HTTP) is listed in
`Plans/Completed/AVALONIA_REMOVAL_PLAN.md`.

## Common Tasks

### Adding a web command
1. In the feature's file in `js/`, send it: `transport.send('mything.do|' + arg)`.
2. Route it in `RemoteServerWiring.cs` (or a `config.set` key in `RemoteServerWiring.Helpers.cs`) to a VM method or command.
3. It needs control automatically; add it to `ObserverIds` only if it changes nothing.

### Showing new state in the client
1. Add it to the DTO in `Contracts.cs`, fill it in `SceneProjector` (or the relevant projector).
2. Encode it in `WireCodec.cs` and decode it in the same order in `transport.js`.
3. Render it in the feature's file in `js/`. Frames are versioned by content hash where that matters (`SceneProjector`).

### Adding UI text
Write it in English; `index.html` needs nothing more, and strings in `js/` use `tr('…')`
(`tr('Pass {n}', { n })` for values). Then run `Tools/i18n-extract.py` and commit `en.json`.
See `Docs/TRANSLATIONS.md`.

### Verifying a change in the running app
Run the Desktop head `--headless` with `AGOPENWEB_DATA=<dir>` and drive it from a browser or
Playwright: wait for `iHoldControl === true`, then `transport.send(...)`; read `tick`,
`lastTick`, `scene`, `statusBar`, `config`. Kill any older instance first, or you test the
old build on `:5174`.

## NTRIP Connection Format
`NtripSession` (`Services/Ntrip/`) makes the connection and asks with NTRIP 2.0:
```
GET /mountpoint HTTP/1.1
Host: caster.example.com:2101
Ntrip-Version: Ntrip/2.0
User-Agent: NTRIP AgOpenWeb
Authorization: Basic base64(username:password)
Ntrip-GGA: $GPGGA,...
Connection: close
```
A caster that did not understand it (a reply that is no NTRIP or HTTP reply, or HTTP 400 or 505) gets the
NTRIP 1.0 request (`GET /mountpoint HTTP/1.0`, no Host or version header, the position sent right after
the answer) once; never after a 401, 403, 404, an error text or a source table. The version that delivered
corrections is remembered per service. `NtripResponse.Classify` sorts every reply into an `NtripCategory`
(wrong login and unknown mount point end the session, the rest is retried after 1, 2, 4, 8, 15 s, and a
network change ends the wait, and ends a stream that then stays quiet for 3 s, as on a move from Wi-Fi to the phone's hotspot); `NtripConnectionTester` (the Test button) opens its connection the same way.
Every wait has a timeout (`NtripTimeouts`). Design: `Plans/Completed/NTRIP_MAIN_FALLBACK_PLAN.md`.

**Main and fallback service.** Two exclusive modes (`Connections.NtripProfilePerField`, `config.set|conn.ntripProfilePerField`).
The default is one profile (the default profile) with an optional fallback service (`NtripProfile.Fallback`): a field load
changes nothing. With the setting on, a loaded field switches the profile and the fallback is not used. The client
(`NtripClientService`, rules in `NtripFailover`) switches to the fallback by itself only with the profile's Auto-switch on:
after `SwitchAfterFailures` failed attempts, or at once for a wrong login or mount point. The operator switches in both
directions at any time (`ntrip.switch|main|fallback`, `INtripClientService.SwitchToAsync`). It **never goes back by itself**:
while the fallback is in use after a failure, the main service is tried slowly in the background and a `MainBack` notice
says when it answers; not when both are one login on one caster. Every switch raises `Notice` and says that RTK may be lost.
In the web client the Network IO card keeps to the first lines and the switch; NTRIP Settings (`renderNtripSettings` in
`js/network.js`: headline, advice, checks, the mode) shows the rest, from the `NtripSessionDto` that ends the Status frame;
`ntrip.use|id` connects with a profile now (`MainViewModel.UseNtripProfileAsync`; the default too in the one-profile mode); the session frame carries
the profile name and the service in use (`ConnectionState.NtripProfileName/MainText/FallbackText`). A new default profile connects at once; the
*NTRIP active / disabled* button (`conn.ntripEnabled`) connects the default profile even with its auto-connect off. `ntrip.mountpoints` asks the caster for its
source table (`NtripSourcetable`), answered in its own frame; a profile's fallback ends its entry in the profiles frame; `ntrip.save` carries it (`NtripProfileFields`), `ntrip.test` can test it. A switch is a toast, "the main service
is back" is the host's confirmation dialog.

### RTCM forwarding
`NtripClientService` frames the caster's stream into RTCM 3 messages (`RtcmFramer`, after
`ChunkedDecoder` if the reply is chunked) and queues whole messages (`RtcmQueue`): 256-byte
datagrams about 25 ms apart, never closer than 10 ms; on a backlog the newest observation
epoch and newest station data win, and nothing is cut mid-message. Datagrams go to the GPS
module's own address when its position sentences have been heard in the last 10 s, else to
the subnet broadcast (or always, with Network IO → "Broadcast corrections"). Network IO shows
the receiver's correction age, warnings and a message table; bug report dumps carry
`ntrip_rtcm.txt`. Design, bench results and open checks: `Plans/RTCM_FORWARDING_PLAN.md`;
bench scripts: `Tools/rtcm-bench`.
**The distance to the base** (fork only; Derek, an installer, 22 Dec 2026): `RtcmBasePosition` reads the station's position out
of its 1005 or 1006 message (`RtcmStreamSnapshot.Base`: the newest one of the session, gone with it), and `SceneProjector` works
out the way to it from the tractor's position. Shown in System Data (*RTK base*) and on the GPS card (*Base*), with
"(virtual)" when the message says the network worked the station out near the tractor (a VRS: that distance says little); a dash
while no base is known. The bug report does not carry the base's position. Tests: `RtcmBasePositionTests` (Services: the RTCM
standard's own 1005), `DistanceToBaseTests` (RemoteServer).
**By radio too** (24 Dec 2026; Renato's own mobile base, its corrections by an XBee on the AiO, straight to the receiver): the
tractor's AiO shares its radio's RTCM with the other boards, each whole message as one datagram to the subnet's UDP 2233 from its
own port 2233 (renatorgr/Boards #244, `zUdpNtrip.ino`, for a second receiver on the implement; held back while NTRIP's arrive),
and `RadioCorrectionsService` (`Services/Gps`, registered in `BackendServices`, started and stopped by `WebBackend`; its class
comment states its thread) reads the base's position there, with an `RtcmStreamStats` of its own. It only listens. The port is
open only while the position sentences come from another address than this computer's (`ModuleToHear`, a 1 Hz look on the host
loop): 2233 is where a bridge or another guidance program on this computer listens, and it is left to them; one that can't be
opened is tried again every 5 s. Only that module's address, from port 2233, is taken (the app's own NTRIP datagrams go to 2233
too, from another port), and another module starts afresh. Not heard for 15 s (`SilentSeconds`), there is no base by radio.
`SceneProjector.BuildBaseDistance` takes NTRIP's base while the caster delivers (a message in the last 15 s), else the radio's
while it is heard, else NTRIP's last; the page says "(radio)". The log says when the radio is first heard and goes silent, never
where the base is. A tractor's AiO firmware of before 12 Dec 2026, or another make's, shares nothing: a dash. Tests:
`RadioCorrectionsServiceTests` (Services), `DistanceToBaseTests`.

### Holding the line when RTK is lost
`RtkLossHold` (`Services/Gps`; fork only), run by `GpsPipelineService` on the plane position before the
heading fusion: when the fix quality leaves 4 (RTK fixed) the step of the receiver's position against
its own travel (the last fix-to-fix step, counted in the receiver's epochs) is taken out as an offset,
as is each change of quality while held and the step when RTK fixed is back (never on the second fix after
a start or a gap, when the travel is not known yet); held 3 min at most, then
(and after RTK is back) eased to 0 at 5 cm/s. Setting `Connections.RtkHold` (`gps.rtkHold`, on by default,
in the vehicle profile and the Config frame after `rtkLostAction`); never with the simulator; reset on a
new plane. Told by `GpsCycleResult.RtkHoldNotice` (a toast), shown in the fix label from
`GpsCycleResult.RtkHoldM` (`VehicleState.FixQualityText`: "GPS Fix, held 0.9 m"). Docs/GPS_RECEIVERS.md.

### GPS_Out started with the app
Network IO › *Start GPS_Out with AgOpenWeb*, a path to `GPS_Out.exe` and *Start GPS_Out now* (`GpsOutService`,
`Services/GpsOut`, registered in `BackendServices`, started and stopped by `WebBackend`; Windows only; fork only; T asked
14 Dec 2026): AgIO's *Auto run GPS_Out*, for NMEA out to a third-party device. Only a file named `GPS_Out.exe` is
started, starting it turns *Send corrected position* on, and the one the app started is closed at the stop. Its own
frame (type 101). The Windows zip carries GPS_Out in `GPS_Out\`, built from AgOpenGPS's source at the commit pinned in
`deploy/windows/package.sh` (`GPS_OUT_COMMIT`; T asked 17 Dec 2026); an empty path finds it (`BundledFolder`).
Docs/GPS_RECEIVERS.md, "NMEA out to another device". Tests: `GpsOutServiceTests`.
## Two antennas: the antennas' heading lost
A bug fix, the official app's (#1152, issue #1151), and its code (`GpsHeadingFusionService`; at a sync take official's).
With Dual GPS on, a fix with no antennas' heading (trees over one antenna, the second antenna's cable, a receiver starting
up) is steered as with one antenna, and that was started from nothing: the first move after it was taken as forwards.
- **The antennas' last heading goes on** (`KeepDualHeading`): such a fix within `DualKeptGapSeconds` (2 s) of one that had
  the heading, from the same position source, keeps the heading and the reverse state, and sets the IMU's offset on it.
  After a longer silence, or from another source (`IGpsHeadingFusionService.AnotherSource`, called by `PoseStep` when the
  simulator is switched on or off), the heading is learned again, as before.
- **The antennas' heading standing in for the IMU** (*Auto dual fix*) is the first heading itself, and is not read with an
  offset learned for the real IMU.
Tests: `DualHeadingLostTests`.

**Not in this fork: forwards or reverse known at the start with one antenna** (T, 24 Dec 2026: "Don't add this part").
Renato's fork has it (his #738 and the one-antenna rules of the commit after it: `StartDirectionService`, `ParkedHeading`,
`BendDirection`, `HeadingKnownBy`, `TurnRound`, Fork Extras › `startDirection`, bit `1u << 29`). With one antenna the first
movement after a start is taken as forwards, as official. At a sync leave it out, and take official's heading fusion.

## Features switched off
The work is on the foundation and navigation first. The VT cards, web cards (with the card pane) and AgShare
are built but switched off (`FeatureSwitches` in `AgOpenWeb.Models`, `Default` none): the host doesn't register
the VT service (no terminal, no gateway browsing) and refuses `vt.*`, `webcard.*`, `agshare.*` and the
`conn.agShare*` settings; the page starts with them hidden (`fs-no-*` classes on the body, `css/base.css`)
and the Hello frame's feature byte shows the ones the host runs. Settings made for them are kept.
`AGOPENWEB_FEATURES=vt,webcards,agshare` (or `all`) turns them on for development. The U-turns are the search
planner's (`Plans/UTURN_PLANNER_BUILD_PLAN.md`, Phase 2; official #1078, 12 Dec 2026); `oldturn` (not in `all`) goes back to
the method before it, with its settings (turn style, Smoothing), until that code is removed (`SwitchedFeature.OldUTurn`,
the Hello frame's bit 8: the page hides the old method's settings, `fs-oldturn`, unless it runs). An AgShare
re-download keeps what the operator chose for a hole that is still where the field has one (`FieldFileWriter.SameHole`;
AgShare stores outlines only, and a hole it brings new is drive-through; fork only). The ISOBUS task
controller's section control (#312) is not hidden.
**In this fork they are on** (`FeatureSwitches.Default` is `All`, which leaves `oldturn` off, as official): the sprayer and seed drill modules' own
pages are web cards. At a sync keep the fork's default and its test.
**The fork follows the official app: the planner makes the U-turns by definition** (Renato, 12 Dec 2026, when official #1078
switched it on for everyone: "Sim, com volta atrás"). Fork Extras › *U-turns by the search planner* (`uTurnPlanner`,
`ForkExtra.UTurnPlanner`, **on by default**, at the next start; its key and bit kept from when it was off by default, so a
settings file that named it on keeps it on) switched off goes back to the method before it, as `oldturn` does, which also
keeps it off. `BackendServices` registers `TurnPlannerService` always, as none (null) unless `UTurnPlannerAtStart` says so:
decided once, when the pipeline is made after the settings are loaded (`ForkExtras.PlannerAtStart`: the extra on and no
`oldturn` in `AGOPENWEB_FEATURES`, read afresh). `ForkExtrasService` takes the same planner and sets the Hello frame's
old-method bit when there is none (`FeatureSwitches.Enabled`), so the page (`fs-no-planner`, `fs-no-oldturn`, official's
lines in `js/core.js`) shows what the pipeline runs. At a sync keep the fork's registration in place of official's
`if (FeatureSwitches.UTurnPlanner)`. The fork's U-turn settings that only the method before the planner reads (the headland
gap, the dead end's way, U-turns planned for a front or trailed implement, the teardrop, U-turns near the crop) are hidden
with it (`fs-oldturn` on their rows in the U-turn tab); joining a new line works with both and stays. **Two of the fork's
AutoSteer guards read the planner's answer** (Renato's choice, 13 Dec 2026): the U-turn obstacle ahead with no turn before it
and the line joined in the headland that runs out of the field. They judge the old method's turns and crop
(`ObstacleAheadWithoutTurn`, `LineAheadLeavesField`), so from 7 Dec they stood aside with the planner (they stopped its own
tests, `PlannedTurnTests`, G08 and Tapada da Casa), and the tractor came within 1 m of a soft obstacle with no way round
with AutoSteer still on, and one engaged facing a hard fence was stopped only by the fence guard 3 m before it. With the planner and automatic U-turns on they now stop
only where the planner says there is no turn (`GpsPipelineService.PlannerSaysNoTurn`: its end `NoTurn` or `FieldDone`, or the
tractor past the end of its stretch or on no stretch), or where it has not answered after a short wait (below): the obstacle ahead is the first one not driven through that the
planner's pass ahead comes within the rig's reach of, within the old guard's reach (`PlannerObstacleWithoutTurn`, 0.5 m at a
time; the planner's place on it, `UTurnPlannerLink.Here`), and the line facing out of the field
stops at once when the planner already has no turn, else it is watched (`_plannerFaceOutWatch`): AutoSteer goes off when the
planner says no turn, or after twice the way the planner's answer time takes at the speed (at least 1 m,
`SearchOptions.DrivenInAnswerTime`) with no turn planned; a turn laid out (its path: a turn the planner finds is laid out on
the same fix, `PlannedDrive.Accept`) holds the wait at its start (dropped before it is driven, it is waited for again no
longer than that), and a turn driven, a way onto a pass, another pass or the crop ends the watch. The stop before the fence on a line along the headland (`_headlandPassWatch`)
is held to the same answer: a pass in the headland band the planner has a stretch on is turned at its end, as the planner
plans. With automatic U-turns off (or the method before the planner) both guards work as before. A Go around obstacle
reaches the planner as an obstacle (`PlannerInputsFromApp`: every inner boundary not driven through), and the planner drives
round any obstacle on a pass itself (the stretch that ends at it is followed by the rest of the pass, `PassOrder`), so with
automatic U-turns on no open pass is bent round it (*Going around obstacles*, *With the search planner*, below). After
Sourcery's review of fork #678 (13 Dec 2026): the obstacle ahead is looked for along the way the tractor goes as segments,
not points (`ObstacleNearSegment`: an end inside, an edge crossed, or an edge within what the rig keeps from it: half the
implement and its offset, or half the track and 0.3 m if wider, from a hard one, `ObstacleDetour.KeepOutFor`; the wheels' half track
and 0.3 m from a soft one; nothing allocated), so a strip narrower than a step and an obstacle beside the pass the wheels
or the implement run into count; on no stretch it is looked for along the line steered (`SteeredLineNow`), else straight
ahead. The wait for the planner's answer counts its time by the way driven over the speed (`PlannerAnswerWait`, at least
0.2 m/s), so slowing down never puts it off. Facing out of the field, a watch whose planner goes (U-turns switched off, the
planner let go) looks at the line again as without the planner at once (a stop, or the watch along the headland). Near the
fence on a line along the headland, a planner still asking is given the same wait, after which AutoSteer goes off. After its
second review: a fix with the tractor under 0.1 m/s adds nothing to the wait (`HardFenceGuard.MovingSpeed`: a receiver's
noise while it stands is no way driven); the look past an open pass's end goes on straight along its last heading (the
planner's line stops at its end). After its third review: the stretch ahead ending at an obstacle within the guard's reach
while the planner has not yet answered for that end is given the same wait, after which AutoSteer goes off with the planner
still asking (`PlannerObstacleStillAsked`); on a pass with no stretch the line steered is looked at past its end straight on,
and a tractor more than 0.3 m off it has its way onto it looked at too (from the tractor to the line's point 3 times as far
along, at least 4 m, `ObstacleAlongLine`); and facing out of the field the line is looked at again as it is before
AutoSteer goes off (turned round on the pass, it no longer faces out). After its fourth review: before or past a stretch
the way onto the pass is looked at too, as on a pass with no stretch (`ObstacleOnPassAhead`); and a new question, the
planner made again after its inputs changed or the stretch ending at another place, is given its own answer time from where
it is asked (`PlannerAnswerWait.Restart`), the waits since the first together never more than three answer times
(`PlannerAnswerMostWaits`), so a planner made again and again is never waited for to the obstacle or the fence. After
its fifth review: on a stretch that ends at an obstacle the pass is walked ahead as before or past one, not the obstacle
named at the stretch's end (the planner ends a stretch where the tractor comes within the U-turn distance of an obstacle,
or the implement over it as over a hard one: a low obstacle the implement passes over, or one beside the pass the rig keeps
clear of, took AutoSteer off with the wheels' way clear), also once the planner's answer was waited for. After its sixth
review: a turn laid out holds each wait at its start and keeps what was waited for before it (`PlannerAnswerWait.Hold`:
started afresh each time a turn was laid out, a planner that kept laying out turns and dropping them was never waited for to
the end); under 0.1 m/s the way is counted once it is 0.5 m from the last place counted (`PlannerCreepCountM`: a tractor
creeping was never waited for), and a step is timed at 54 km/h at most and a speed that is no number as standing; the
obstacle wait starts in the gap before a stretch ending at an obstacle too; the walk is held to 100 m
(`PlannerObstacleMostReachM`: a speed read wrong made its pieces without end); and an obstacle whose box is nowhere near a
piece is left out before its edges are looked at (`BoundaryPolygon.BoxOverlaps`). After its seventh review: the face-out
and headland waits tell a new question by the end asked for too, not by the planner alone (`PlannerQuestion`: the planner
and the end of the stretch ahead as a place along the pass, as the obstacle wait had it: the same planner asked for another
end kept the time waited for the last one); and a position that is no number counts nothing and leaves the last place as it
was (it made the way and the time waited no number, and the wait was never over). After its eighth review: a measure of the
rig that is no number is none in the keep-outs (`PlannerKeepOuts`: a tool offset that was no number made them no number,
and no obstacle was ever near); at a point of the line steered the walk takes the piece on either side more along the
tractor's heading (at a sharp bend the piece behind was taken); a tractor past the line's end is looked ahead of from where
it is, not from the end behind it; the pass ahead is looked at a run at a time, the pieces within 1 cm of one straight line
(`RunAhead`: a big obstacle's outline was walked for every 0.5 m piece; a run that meets one is walked piece by piece, so
the first along the pass is named); and leaving the headland lets the fence's wait go. After its ninth review: a stretch
with no end is the same question at every fix (its end at infinity, and infinity less infinity is no number); of two
obstacles a piece of the way meets, the one nearest where it starts is named (the first in the list was); and a place or a
heading that is no number takes AutoSteer off, the first obstacle not driven through named (`FirstObstacleThatCounts`:
every box test was false, so no obstacle was ever near). After its tenth review: backing up nothing is looked at, as the
fence and hard obstacle guards look only going forward (a soft obstacle in front of a tractor backing away from it took
AutoSteer off); on a pass with no stretch the line steered is looked at whatever the planner is doing (a manual turn asked
and not answered, `ManualAsked`, took the look to the wait for an end such a pass never has, and AutoSteer stayed on into
the obstacle); of several obstacles a piece of the way meets, the one it meets first is named (`FirstContact`,
`CapsuleEntry`: where the piece first comes within the keep-out of an edge, not the nearest edge to its start); and two
ends are one question only within a millimetre (`PlannerSameEndM`: within 0.5 m, a stretch ending 0.3 m further on
kept the time waited for the last). After its twelfth review: on a lap (a closed track, bent round its obstacles whoever
makes the turns) the obstacle ahead is looked for by this method's own guard, as laps always had (the planner's look walks
open passes only: with no room either side of a lap and no turn before it, the tractor drove on into the obstacle with
AutoSteer on); and a point of the planner's pass, or its heading where the look goes on past the line's end, that is no
number takes AutoSteer off, the first obstacle that counts named (`IsFinitePoint`: every box test with it was false). After
its thirteenth review: a line joined again on the same pass of the same track (a lateral move refused at the field's edge,
the line's points replaced by an edit) keeps the watch running for it and its wait (joined again at every fix, the wait
started afresh each time and was never over); the end of the planner's pass is where its point no longer moves
(`PlannerPointStillM`), and only if the furthest point of the walk is there too: a step that came out short at a sharp
bend or a hairpin was taken for the end, and the bend was looked past straight on; and a track width under 0 is none in the
keep-outs (a profile file is not held to the screen's 0.2 to 20 m). After its fourteenth review: a line steered with no
point that is a number, or one that is not ahead within the reach, and an obstacle with a corner that is not a number,
take AutoSteer off rather than pass as clear (`BoundaryPolygon.IsFinite`: such an outline overlaps every box, the guard
counts it as met, and no grid or inside index is built for it, as an infinite corner made the grid's loop run without
end; the app's own inputs never give one); and on a pass with no stretch no turn is laid out (the planner asks an end only
for a stretch, and refuses a manual turn there, the rig not fitting), so the line steered is still looked at. After its
fifteenth review: a point of the line steered that is no number anywhere on it takes AutoSteer off (looked at only ahead
within the reach, a gap behind the tractor let the nearest piece be one past it); the wait counts the way only once the
tractor is half a metre from the last place counted, whatever the speed reads (over 0.1 m/s every step was counted, and a
receiver's noise standing still with a speed read a little over it ended the wait), a turn laid out keeping what was
driven since that place; and the planner makes the turns only once its place for the fix is found (`UTurnStep`: the
planner, made on its worker between the place and the check, had no place to look from, and neither guard looked that
fix). After its sixteenth review: the guards walk the pass with the planner the place was found with
(`UTurnStep.HerePlanner`: read on either side of `Follow`, none for a fix where the service published another between, so a
newer planner's pass is never walked from an older one's place); and past the end of the pass's line the look goes on for
the reach less the way walked to the end, not one step more (an obstacle half a metre past the reach took AutoSteer off
where the end lay on a point of the walk). After its seventeenth review: the wait times each fix's own way at its own
speed (`PlannerAnswerWait`: what the fix gains on the furthest the tractor has been from the last place counted, kept until
the half metre is counted; timed at the speed of the fix that completed it, a tractor slowing down or speeding up within it
was waited for too long or not long enough); and a line steered whose points are all at one place names the first obstacle
that counts, the way at a point of the line being to its next point at another place (`WayAlong`: a point repeated at the
line's end gave no way, and nothing was looked at past it). After its eighteenth review: a question asked anew or a turn
laid out part way through a half metre keeps the part of it driven before out of its own wait (it counts towards the
waits together only), and the way not yet counted is looked at too, so a wait is over where it is (`PlannerAnswerWait`:
the new question was waited for up to half a metre less than its answer time); and where the line steered crosses itself
near the tractor, the branch walked is a piece clearly more along the tractor's heading, hardly further than the nearest
(`ObstacleAlongLine`: the nearest piece, on the other branch, was walked, and an obstacle on the tractor's way missed).
After its nineteenth review: backing up, the look laps keep (this method's own) is not made either, as the planner's
(it looks along the way the tractor faces: on a lap a tractor backing away from an obstacle in front of it was stopped).
Tests:
`PlannedGuardsTests` (a soft obstacle with no turn, one the planner turns at, U-turns off; engaged facing the fence with no
turn, while the planner still asks, where it has a turn, a planner that never answers, U-turns switched off while it asks; a
pass in the headland band, U-turns off, the planner still asking near the fence; an obstacle beside the pass, a narrow strip
across it; a soft obstacle ahead with a planner that never answers; the line looked at past its end and on the way onto it, before or past a stretch too; a new question's own
answer time, the waits together bounded; a low obstacle beside the pass the implement passes over; a turn laid out and
dropped again and again, a tractor creeping, a speed read wrong, the walk held to its most; a position that is no number,
the same planner asked for another end; a measure that is no number, a sharp bend, past the line's end, a straight pass in
one run; a stretch with no end, the nearer of two obstacles on one piece, a place that is no number; backing up with an
obstacle in front, a pass with no stretch with a manual turn asked, the first met of two obstacles, two ends half a metre
apart, the wait's length held; a point of the pass that is no number, the planner's answer taken before the wait is over;
facing the fence and in the headland band with the line joined again at every fix, a pass bent sharply or a hairpin, a
track width under 0; a line or an obstacle with a point that is no number, a manual turn refused on a pass with no stretch;
a point that is no number behind the tractor or past the reach, a receiver's noise with a speed read over 0.1 m/s, a turn
laid out at every other fix; a pass that ends on a point of the walk or between two, looked at no further than the reach;
speeds that change within each half metre, a line with its points at one place or its end repeated; a question asked or
a turn laid out part way through a half metre, a line that crosses itself at the tractor),
`PointInPolygonTests` (`An_outline_with_a_corner_that_is_no_number_...`),
`ClosedLapGoAroundTests` (`With_the_search_planner_making_the_turns_...`, `On_a_lap_backing_away_...`).
Tests: `ForkExtrasTests`, `ForkExtrasServiceTests` (`The_U_turn_planner_changes_at_the_next_start_...`), `BackendServicesTests`.

## The Fork Extras page
File / Application Menu › *Fork Extras* (`js/fork-extras.js`, `css/fork-extras.css`; fork only) switches some of the
fork's extras off on this computer: off, the app runs the official way at that point. The list is `ForkExtras.All`
(`Shared/AgOpenWeb.Models/ForkExtras.cs`, one `ForkExtra` bit and key each; the page's `FORK_EXTRAS` has the same keys and
bits, in the same order, `ForkExtrasPageTests`). **The page shows them in groups** (Renato, 7 Dec 2026: the list of 27 had
grown in no order, and a tablet showed six): `FX_GROUPS` in `js/fork-extras.js` (Steering, U-turns, Field, headland and
obstacles, Field card, Map and screen, Simulator, Bug reports, logs and diagnostics, Cards and AgShare), each row naming its
`group`, a group's rows together in the groups' order and `ForkExtras.All` in the same order (named in its comments). Each
group is a header with how many of its extras are on (`fxGroupCount`: "all on", or "2 of 4 on" in orange), folded until
tapped; all are folded when the page is opened from the menu, and a Config frame drawing the page again keeps the ones open.
A new extra goes in the group it belongs to. The order changes nothing saved or sent: the bits and keys stay. Every extra is on by default but those marked `ForkExtraInfo.OffByDefault` (the official
app's way until switched on, `ForkExtras.OffByDefault`); AppSettings names only the ones switched away from that
(`ForkExtrasOff` and `ForkExtrasOn`, keys; `ForkExtras.FromSaved`, `ToSavedOff`, `ToSavedOn`), so an extra added later
starts as by default and a key no extra has is left out; the page's rows carry `offByDefault` too, so `extraOn` answers
before the first Config frame. The store's `ForkExtras.Off`
(`ForkExtrasConfig`) ends the Config frame's parts (i32, after the fork's left / right balance; `config.forkExtrasOff`; only the buttons hidden and the frame's tail after it). The
page sends `extras.set|key|0` or `|1`, routed by `RemoteServerWiring` to `ForkExtrasService` (`Services/Extras`, not the
view model; registered in `BackendServices`, started by `WebBackend.StartServices`), which saves, logs
(`[Fork extras] ...`) and passes the official switched features on to `FeatureSwitches.Enabled`: web cards and AgShare
at once, following the store however its choice changes (a settings reset too), the virtual terminal at the next start (the heads register it before the settings are read, so the fork
starts it in `RemoteServerWiring` only when `FeatureSwitches.VirtualTerminal`). The bug report's `system_info.txt` says
`Fork extras: as by default` or the ones switched off, and on (`ForkExtras.Describe`). **One `if` at the door of each extra**: the Go around and the U-turn slow-down warnings in
`GuidanceStep`; on the page `extraOn(FX.…)` in `workingRateHa` and `fieldStats`/`renderFieldCard` (`js/overlays.js`,
the official ways kept beside: `officialRateHa`, the Actual remaining row), the field card's place and those rows by
`body.fx-off-<key>` classes (`css/fork-extras.css`), and "kph" by `I18n.setKph` (every text on the page) and
`UNIT_DEFS.kmh.metric`. Safety, bug fixes and log lines have no switch. **The steering extras** (`ForkExtraInfo.OnlyWithAutoSteerOff`):
*A front implement round bends* (`frontBends`, the door in `GuidanceStep` before `FrontToolSteered`: off, the pivot
steers the pass itself and `FrontToolFollower` is not used) and *An S onto a line beside a hard fence* (`sideStep`, the
door in `GpsPipelineService.UpdateSideStep`: off, no S and no "no room for the S" stop). `ForkExtrasService` refuses a
change to either while the pipeline says AutoSteer is on (`IGpsPipelineService.IsAutoSteerEngaged`), with a toast, so
the line steered never changes under the tractor; the page says so on their rows. *U-turn skip kept per field*
(`uTurnSkipPerField`, the doors in `MainViewModel.OpenUTurnSkip` and `SaveUTurnSkipToField`: off, no `UTurnSkip.json` is
read or written, and the choice stays in memory and carries to the next field, as official). *Headland, U-turn skip
and line kept per implement* (`perImplement`, the door in `PerImplementService`: off, the field has one headland, one skip
choice and one line whatever the implement, as official, and `PerImplement.json` is neither read nor written). *The simulator's 10x is a
time-lapse* (`timeLapse`, the door in `ApplySimulatorTimeLapse`; off, `UpdateSimulatorSpeed`, `SimulatorSpeedDisplay` and
the sim bar's readout in `js/overlays.js` take ten times the speed set, as official): switched only with the 10x off
(`ForkExtraInfo.OnlyWithSimulator10xOff`, the wiring passes `IsSimulatorSpeed10x` to `ForkExtrasService.Set`), as the
10x in force is put in place when it is pressed. *Diagnostics line (FPS, LINK, CTRL)* (`diagLine`, **off by default**:
official shows Chris's dev strip under the status bar only with the `.show_dev_overlay` marker read at start,
`DevOverlayMarker`, which still works; the door in `renderStatusBar`, `js/overlays.js`, `s.devOverlay ||
extraOn(FX.DIAG_LINE)`, at once, the page only: the host sends the latency and answers `diag.ping` either way).
*Go around, low obstacles and the obstacle tools* (`obstacles`, switched only with AutoSteer off): off, the official
app's reading of the fork's file, by `isDriveThrough` and `isHard`: a Go around obstacle has a U-turn before it and a
low one is hard. The GPS cycle's door, after it takes the boundary, gives it `ObstaclesAsOfficial` (`Services/Extras`):
a copy whose Go around and low obstacles are copies sharing their outline, made again only when the boundary or an
obstacle changes (nothing allocated per fix), the field's own boundary and the operator's choices left as they are.
`LowObstacleService` tells nothing about low obstacles. The page draws them as U-turn and hard (`boundaryRingPaint`,
the low dashes in `js/frame.js`), lists them so (`renderBoundaryMenu`: no Go around column, Hard or Soft only, no
ticks) and hides the circles strip, the Go around settings and *Passes over low obstacles*; the host refuses the
circle and polygon tools and the Go around and Low choices (`ForkExtras.OwnerOf`, by the command's argument: U-turn,
drive through, hard, soft and deleting are official and still taken). **An element marked
`data-fx="key"` is hidden while that extra is off**, by its rule in `css/fork-extras.css` (`ForkExtrasPageTests` holds
every key to an extra and a rule). The view model's doors are lines changed in place: it gets no line.
*The U-turn tab's extras* (`uTurnExtras`, switched only with AutoSteer off): off, the tab is official's (style,
extension, smoothing, radius, distance) and its fork settings are kept and not used, each at the one place it is read:
the gap to drive across is 0 (`BuildCreationInput`'s `MaxGapCrossing`), a new line is joined at the nearest point and no
pass still to do is chosen from the headland (`UpdateLineEntry`), a dead end has no way through the headland
(`UpdateHeadlandWay`), turns are planned for the tractor (`FrontToolPlanFor`, `SwingsExitForTrailedTool`, so the whole
turn and every manual turn and way too), no teardrop is made (`TeardropOn`) and no turn is moved towards the crop
(`NearCropOn`). A turn planned and not yet driven is
planned again when it changes (the plan's reach and swing stamps, `EndKey` with `ForkExtras.Off`). The page hides those
settings (`data-fx="uTurnExtras"`).
*Field card see-through and compact* (`fieldCardLook`, the page only): off, the field card and the area panel are solid
and spaced as official (`applyFieldCardLook` puts `--fc-bg` at 100 %), and Screen & Alerts hides *Field Card
Background* (`data-fx`; *The ground left to paint and the time left*, above).
*Field tools: move the field, Along the Passes, unpainted in an area* (`fieldTools`): off, the page hides Offset Fix ›
*Move the field instead*, Headland › *Along the Passes* and the field card's *Unpainted in an area* with its panel, and the
host takes none of their commands: **an extra's commands are refused at one door** (`ForkExtras.OwnerOf`, the map of a
command to its extra, asked by `RemoteServerWiring` through `ForkExtrasService.Takes` beside `FeatureSwitches.Allows`), so
an old page or a second screen can't reach them. Switched off, the area being looked at is cleared (the wiring's
`extras.set`) and one being drawn ends (`js/fork-extras.js`). A headland already made along the passes stays the field's
headland.
*Steering tests: Tune steering, Tune on Line, Bench* (`steerTests`, switched only with AutoSteer off): off, the Steer
Wizard leaves out its Tune steering step (`TuneSteeringStepViewModel.ShouldSkip`), the page hides Tune on Line (its button
and panel) and the sim bar's Bench, and `ForkExtras.OwnerOf` refuses `linetune.start`, `linetune.accept` and
`sim.driveSteering` (stop and discard are still taken). Switched off, a line tune running stops and Bench goes off (the
wiring's `extras.set`). Tests: `SteerTestsExtraTests` (ViewModels).
*Map drawings: implement pictures, colours, texture, wheels and lights* (`mapDrawings`, the page, and one door on the
host for the green path): off, the map is
drawn as official's: `implementPictureSk` draws no picture (the section bars and the hitch line, no links of its own),
`vehicleTinted` gives the picture as it is (no colour, the tractor's own tail lights and links, so `tailLightsSk` draws
no brake lights), `vehRolling` and `vehDualWheels` say none, `gpsAntennaPlaces` gives no antenna, `cabRoof` gives the picture's roof, an articulated half is drawn whole (`artHalfSk`) and the
painted area has the plain colour (`coverageWork` in `js/map-layers.js`). Their settings are hidden and kept.
The green path of a U-turn and of a way onto a pass is then drawn as planned, for the pivot, not where a front or a
trailed implement goes (`SceneProjector.WhereTheToolGoes`, its door `PathsDrawnForTheTool`, which is in the scene's
fingerprint too, so the switch draws a path already on the map again; drawing only: nothing steered or checked changes).
It acted by itself with no way off (the audit of 5 Dec 2026, Renato's choice). Tests: `FrontToolPathOnMapTests` and
`TrailedToolPathOnMapTests` (`Switched_off_...`).
*Bug report: screenshot and field image* (`bugReport`, the page only): off, the bug report is made as official's: no Take
Screenshot and the field's background image always in (`app.bugReport`'s third field 1). Send Report still goes to Renato's
version's own service (`brSend` in `js/app-menu.js`; `app.bugReport.sendFork` belongs to no extra): the official
maintainers' service takes reports only from the official repository's builds (*Debugging Tips*, 5, *Who it goes to*).
*Whole day's logs kept, and sent with a report to Renato* (`dayLogs`, the door in `DayLogService.Pass` and the page's
`br-submit`): off, nothing is written to `DayLogs/` and a report has the last 5 minutes, as official (*Debugging Tips*, 5).
*SIM button on the map only while the simulator is on* (`simButton`, the page only): the sim bar's launcher chip
(`#sim-launch`, shown while the bar is closed) is hidden while the simulator is off; the bar is opened from File /
Application Menu › *Simulator*. With the simulator on it still shows (`applySimBarVisible` marks it `sim-on` on every
Status frame), so a simulator left running is seen and one tap from its Stop. Off, it shows whenever the bar is closed,
as official. One rule in `css/fork-extras.css` (`body:not(.fx-off-simButton) #sim-launch:not(.sim-on)`): before the
first Config frame it is hidden, as by default. A tester asked for it (1 Dec 2026).
*Tilt and view buttons folded away until asked for* (`cameraPad`, the page only): the camera pad (`#campad`, the map's
lower-right corner) is folded to zoom − and + with a view button between them (`#cp-view`, an eye); the view button opens
the whole pad, tilt ▲ ▼ and the camera mode H / N / M / C, for 10 s after the last press on it (`CAMPAD_OPEN_MS`,
`renderCampad` in `js/hud-tools.js`, the class `open`), and the pad stays open while the map is moved by hand (camera mode
2), so its mode button brings the map back to the tractor. The column lays out again as it folds or opens
(`placeCorner`): folded, the roll gauge sits lower, and on a 1280 × 800 tablet the two fit under the right nav; open, the
pad is where it always was. Zoom stays out, as a touch screen has no other zoom (a pinch is swallowed, `js/map-input.js`).
Off, as official: the pad always open, the view button hidden (`data-fx`). A tester asked for it (1 Dec 2026).
*Buttons hidden on the Bar Buttons page* (`barButtons`, the page shows it; the host keeps the choice): File / Application
Menu › *Bar Buttons* (`#barbuttons`, `js/bar-buttons.js`) lists the buttons of the map's bottom, right and left bars an
operator may never use (tram lines, flags, contour, the nudge arrows, the left bar's pages...), each with its own picture
and Shown / Hidden; `buttons.hide|key|1` hides one, `|0` shows it, `all|0` shows them all (`ForkExtrasService.SetButton`,
saved as `AppSettings.BarButtonsHidden`, keys, and logged `[Bar buttons] Hidden: ...`). The list is `BarButtons.All`
(`Shared/AgOpenWeb.Models/BarButtons.cs`, one `BarButton` bit and key each; the page's `BAR_BUTTONS` has the same, and
each button on the bars is marked `data-bb="key"`, `BarButtonsPageTests`); the store's `ForkExtras.HiddenButtons`
comes after it in the Config frame (u32 after `ForkExtrasOff`, `config.barButtonsHidden`; the frame's tail follows), so every screen hides the same ones, and
a bug report's `system_info.txt` names them. **AutoSteer, the section buttons (manual, auto, ISOBUS), the U-turn
button and File / Application Menu are never in the list**: what starts or stops the machine stays on the screen, and so
does the way back to the page. Off, every button shows, as official, and the choice is kept. A tester asked for it
(his tram lines, 1 Dec 2026).
**Quick buttons on the bottom bar** (the same page and extra; an installer, 20 Dec 2026: his customers find a line three
taps away in Quick AB, and his Claas screen has up to five buttons of his own): the page's first list picks up to five
(`QuickButtons.MostShown`) of `QuickButtons.All` (`Shared/AgOpenWeb.Models/QuickButtons.cs`, one `QuickButton` bit and key
each: Drive AB, Record a curve, Curve along the boundary, AB line on the longest edge, Draw a straight line, Draw a curve,
Tracks, Tram pass here; the page's `QUICK_BUTTONS` the same, `QuickButtonsPageTests`), none by definition. They stand on the bottom bar
after the AB line button, past a thin divider (`data-qb="key"`, `#bn-qsep`, shown with `qb-on`, all hidden with the extra
off by `data-fx`), and a press starts what the Quick AB dialog's button of the same name starts (`startQuickTrack` in
`js/tracks.js`, which the dialog now calls too), the first pass on the right, as the dialog opens on Right; Tracks opens
the Tracks manager. Not while a line is being made (`abFlow`: a hint says to finish or cancel it), and only from the screen
in control. **No A+**: a line in one press takes the heading of that moment, and the installer's customers made crooked
lines with it; the straight one is Drive AB, where the operator presses A and then B. `buttons.quick|key|1` or `|0`
(`ForkExtrasService.SetQuickButton`: a sixth is refused with a toast, saved as `AppSettings.QuickButtons`, keys in the
bar's order, five at most read, logged `[Bar buttons] Quick buttons: ...`; the installer lock's *Fork pages* part). The
store's `ForkExtras.QuickButtons` ends the Config frame's tail (u32, `config.quickButtons`), and `system_info.txt` names
them beside the buttons hidden. *Tram pass here* (the same installer, 24 Dec 2026: "a quick access nudge tramline button
would be good") is Tool › Tram › *Use the pass shown* in one tap from the map (`tramPassHere` in `js/config-panels.js`, *Tram
passes highlighted* above): the pass shown becomes a highlighted tram pass and the others move with it, the highlighting
switched on if it was off, saved with the tool profile at once and told ("Tram pass: 5R, one pass in 8"); with no pass shown,
or a tram width of less than two passes, nothing changes and the message says why. The Longest Edge and Bnd. Curve buttons, here and in Quick AB, got pictures of their own,
and Draw straight a pencil drawing a straight line (`Tools/quick-button-icons.py`: `ABTrackLongestEdge.png`,
`ABTrackBoundaryCurve.png`, `ABDrawStraight.png` from `ABDraw.png`, `TramPassHere.png`). Official develop has nothing like it. Tests:
`QuickButtonsTests` (Models), `ForkExtrasServiceTests` (`A_quick_button_...`), `ConfigurationServiceMappingTests`
(`QuickButtons_...`), `QuickButtonsPageTests` (RemoteServer: the frame and `transport.js`, the press and each line's start
in node).
*XTE display filter* (`xteFilter`, **off by default**, the page only; 18 Dec 2026: an installer's customers read the
light bar's distance wandering a centimetre or two either side of 0 as steering never still, and DaneR's AgOpenWeb has
this filter, which he asked for): a dead band with a hold, not an average. A distance under AutoSteer's *Minimum
deviation* (`AutoSteerConfig.XteFilterMinCm`, `autosteer.xteFilterMinCm`, 0 to 5 cm, 1.5 by definition) shows as 0 until
it has stayed on one side of the line for *Deviation duration* (`XteFilterSeconds`, `autosteer.xteFilterSeconds`, 0 to 5 s,
2 by definition); one over the minimum shows at once; once shown it is the real distance until it crosses the line (no
3, 2, 0, 1 as it comes back); no tick for a second starts it again; 0 in either is no filtering (`XteFilter.step` in
`js/xte-filter.js`, pure). Kept with the vehicle's AutoSteer settings beside the light bar's own and saved at once
(`SaveAutoSteerDisplaySettings`), as how much the number wanders is that tractor's steering and receiver; the Config
frame's tail ends with them (f64, f64). The light bar's number, its arrow and its lit cells, on the map and in the card
pane's strip, read `XteFilter.shown(tick)` (each tick stepped once, by the first reader of a frame); the yellow average,
the XTE chart, the plough's side and everything on the host (steering, PGNs, the GPS log, the day's logs, a bug report)
keep the real distance. Its panel (`#xtefilter`) opens from a tap on the light bar's number (a button only while the
extra is on, `lb-core.xf-tap`, a finger's size by its `::before`, so the readout keeps its place) and from Screen & Alerts
› Guidance Bar › *XTE Display Filter…* (`data-fx`), with a live line, real against shown. Its two settings are sliders
from 0 to 5 with − and + (`as-valrow`, `cfg-slider`, as AutoSteer's Steer Response), not number boxes: a tap on a box
brought up the tablet's keyboard, which Android makes hard to put away (Derek, 20 Dec 2026). The value box beside each can
still be tapped to type a value; the minimum's slider keeps cm and shows and takes cm or inches as the units are
(`fmtRo`'s `cm`, `sliderTyped` / `sliderFromTyped` in `js/cfg-controls.js`). Off, every reader gets the
tick's own distance and the number is no button, as official. Before the first Config frame the elements of an extra off
by definition are hidden too (`fork-extras.js` adds their `fx-off-` classes as it loads). Tests: `XteDisplayFilterTests`
(RemoteServer: the rule, the page and the frame in node), `XteFilterSettingTests` (Models), `XteFilterConfigSetTests`
(ViewModels), `AutoSteerDisplaySaveTests` (`DisplaySave_WritesTheXteFilter_...`).
*A background behind the light bar's number* and *The full screen button shows and hides Android's bars* were extras
(19 Dec 2026, an installer's asks) until the official app took both (#1107, #1110, the sync of 20 Dec 2026): official
draws the background always (`#lb .lb-core::after` in `css/map-hud.css`) and the Android app's ⛶ always shows and hides
Android's bars (`inAndroidApp`, `androidBarsIcon` in `js/overlays.js`, `html.android-bars` in `css/base.css`,
`MainActivity.ShowSystemBars`, `WebScreenBridge`), so their switches went. Their bits were `1u << 29` and `1u << 30` (both free),
and a saved key of theirs is left out on reading. Tests: `XteReadoutBackgroundTests`, `AndroidBarsButtonTests` (official's),
`ForkExtrasTests` (`The_extras_the_official_app_took_...`).
*Colours on the Steer Response slider* (`steerResponseColours`, **off by default**, the page only; the same installer, 19 Dec
2026: "numbers are often confusing to some"): AutoSteer Configuration's Steer Response (Pure Pursuit, `autosteer.steerResponseHold`,
1 to 10) has a band under its slider, red from 1 to 2 (too aggressive), green from 2 to 3.5 (the values most used),
orange from 3.5 to 10 (too slow), and a legend under the row (`.sr-bands`, `.sr-legend` in `index.html`, drawn by
`css/fork-extras.css`). The slider sits in `.sr-slider`, a row with `.as-valrow`'s gap that `wireSliderNudge`'s − and +
go in too, so the row is as official's (with the extra off, pixel for pixel); the band is placed 50 px in from each side
of it, under the thumb's travel (the − button, the gap, the slider's margin and half the thumb: a change to those moves
it). Fast and Slow above it lose their green and red while it shows. A guide only: the value stays the operator's,
nothing is refused or moved. The bands are the installer's from AgOpenGPS, whose Look Ahead Hold is this same number
(`GoalPointLookAheadHold`, 3 by definition in both): 0 to 1.5 too aggressive, 2 to 3.5 usable, 3.5 to 5 very slow. It is
the **last of the 32 bits** (`1u << 31`): the next extra takes one of the two free bits above (`1u << 29`, `1u << 30`),
then `ForkExtra` and the Config frame's field are made wider. Official develop the same (the slider alone). Tests:
`SteerResponseColoursTests`.
*U-turns by the search planner* (`uTurnPlanner`, on by default, at the next start): off, the U-turn method before the
official search planner, with its settings and the U-turn tab's extras (*Features switched off*, above). Its row says when
the host runs another choice than the page's (`runs`, from the Hello frame), as the virtual terminal's does.
When the official app takes an extra, its switch goes at that sync. Tests: `ForkExtrasTests` (Models),
`ForkExtrasServiceTests`, `GoAroundSpeedRigTests` (switched off: no warning, the same steering), `FrontToolCurveTests`
and `SideStepPipelineTests` (switched off: the wheels of a rear implement on the same lap, and of a move where no S is
made), `UTurnSkipKeptPerFieldTests` and `SimulatorTimeLapseTests` (switched off: the official app's), `ForkExtrasPageTests`,
`ConfigurationServiceMappingTests` (`ForkExtras_LoadAndSave_...`), `ObstaclesAsOfficialTests`, `HardObstacleGuardPipelineTests`
(`Switched_off_...`: the drive cycle by cycle that of the obstacle chosen U-turn, or hard), `ObstacleLevelTests` (`Switched_off_...`),
and for the U-turn tab `TeardropTurnPlanTests`, `FrontToolTurnPlanTests`, `TrailedToolTurnPlanTests`, `HeadlandGapCrossingTests`,
`LineEntryPipelineTests`, `NearestOpenPassEntryTests` and `HeadlandWayPipelineTests` (each `Switched_off_...`: the official app's).

## Check for updates (Windows)
File / Application Menu › *Check for Updates* (fork only; T asked 17 Dec 2026; no automatic check, no Fork Extras switch).
`UpdateService` (`Services/Update`, registered in `BackendServices`; its class comment states the thread) asks GitHub for the
`beta` and `stable` releases only when the button is pressed (`/update/status`, `/update/check`, `/update/install`; control
needed to change anything), tells each as newer, same, older, different or not published (GitHub's compare of the two commits),
downloads the Windows zip of the one picked, checks its SHA-256 against the `digest` GitHub keeps (no digest, never offered),
unpacks it safely and starts `apply-update.ps1` (`UpdateScript`), which waits for the program to end, backs the program folder
up, lays the new files over it, starts the new version and puts the backup back if its page does not answer in 40 s. Only the
Windows launcher gives the service an exit (`WebViewLauncher.CloseForUpdateAsync`); refused with AutoSteer on. `publish = stable`
in `build-deploy-bundles.yml` refreshes the rolling `stable` release. Docs/UPDATES.md. Tests: `UpdateRulesTests`, `UpdateServiceTests`.
**Android** (T asked 18 Dec 2026): the same page and checks; with `UpdateService.DownloadOpener` set by the Android head
(`AndroidBackendHost`) the check looks at `agopenweb-android.apk` in the release, and Update opens its address in the phone's
browser (an ACTION_VIEW intent), which downloads it for the person to tap and Install; the update only takes if signed with the
same key. The app downloads and installs nothing itself and has **no `REQUEST_INSTALL_PACKAGES`**: the first version (its own
PackageInstaller session) added it, and Play Protect then warned "this app may be harmful" on the sideloaded file, the
manifest line the only change between the two builds (T, 17 Dec 2026). Do not add it back. Tests: `UpdateServiceTests`
(`On_Android_...`). Untested on a real phone.
The helper script is untested on a real Windows PC.

## The fork's name
The app says it is Renato's fork (renatorgr/AgOpenWeb): once open, nothing in it told the fork's build from the official
one, where About showed only the version and the commit (Renato, 9 Dec 2026). About has *Fork: renatorgr/AgOpenWeb
(implements-extras)*, a link to the branch on GitHub (`#ab-forklink`, opened by `openExternal` in `js/app-menu.js` on the
press, and on a click with no pointer, `detail` 0: Enter on the focused link, a screen reader; styled in
`css/fork-extras.css`), and *With changes not in the official version*. Every title says
`AgOpenWeb (fork)`: the page's `<title>` (a browser tab on another device), the desktop window's
(`LauncherEntry.WindowTitle`), the desktop supervisor page's title and heading (`ConsolePage`), the Android app's name under
its icon and in the recent apps (`MainActivity`'s `Label`; the Android csproj's `ApplicationTitle` is left as official's, as
it sits on the line beside the version a release bumps, and the daily sync would conflict there), the Android host's
notification and its channel (`BackendService`), the iOS app's name
(`ApplicationTitle` in `AgOpenWeb.iOS.csproj`, two lines from its version) and the installed page's names
(`manifest.webmanifest`, read as JSON by the test). It has no Fork Extras switch:
it says which build this is, whatever is switched off. At a sync keep the fork's on those lines. Tests: `ForkNameTests`.

**Check for Updates** (Help; 24 Dec 2026, an installer's ask: he could not tell whether his build was the newest, and the
button opened the official releases, whose app is another one). On the press the page asks GitHub
(`js/update-check.js`, `UpdateCheck`) for the fork's `beta` release and how the host's commit stands to it (the `compare`
answer's `status`, its second page, which leaves the files out), waits 10 s at most and says so under the button: the
latest beta, a newer one, a build newer than it, or one that can't be compared (a build of one's own). *Download* opens
the beta's file in the system's browser for Android and Windows, only with a newer beta or a build that can't be compared,
and only on the device the host runs on (the page on localhost): the host tells its system in the App Info frame's tail
(`AppInfoDto.Platform`), which `transport.js` reads only when the frame has it. *Beta Page* opens the release anywhere.
Nothing is installed by the app. Nothing of the host or the operator is sent but the commit asked about. Help › *GitHub
Repository* opens the fork's too. At a sync keep the fork's buttons. Tests: `UpdateCheckTests`, `ForkNameTests`.
**It also asks by itself** (Renato, 24 Dec 2026: told as the module pages tell a newer firmware): 10 s after the page loads
and then every 6 hours (`UpdateCheck.look`, called every minute from `js/frame.js`, two questions each; GitHub answers 60 an
hour to one address, so the answer is kept in the browser with the build's commit and used over a page load), and half an
hour after a look that got no answer. A newer beta puts a green dot on the File menu's button, on Help and on Check for
Updates (`body.beta-newer`, `css/fork-extras.css`), and Help opens with it said and its *Download*. No sound and no message
over the map, and no internet says nothing. The dots go once the host runs that beta (another commit: the answer kept is not
its own). Never for a build of one's own (`-dirty`, no commit) nor in a browser a program drives (`navigator.webdriver`: the
scenario harnesses open more pages an hour than GitHub answers).

**About's version on Android and iOS** (19 Dec 2026; Renato's tablet: "Version" with nothing after it): About read the
version from the process's entry assembly, which an Android app does not have (no managed `Main`), and the Android and iOS
heads' assemblies were 1.0.0. `AppBuild` (`Shared/AgOpenWeb.RemoteServer`, from `SceneProjector.BuildAppInfo`) takes the
entry assembly, or with none the loaded head by its name (`HeadNames`), and cuts a commit written whole (the 40 characters
the .NET build adds) to 7; the two heads' csprojs give the assembly the app's version (`<Version>$(ApplicationDisplayVersion)</Version>`,
in a group of its own). Official develop the same. Tests: `AppBuildTests`.

**The Android app is an app of its own** (17 Dec 2026): `ApplicationId` `com.agopenweb.android.fork` and `ApplicationTitle`
`AgOpenWeb (fork)`, in a `PropertyGroup` of their own after the official one in `AgOpenWeb.Android.csproj` (MSBuild takes
the last value; the official lines sit beside the version a release bumps, so the daily sync merges them untouched). With
the official app's ID, and signed with the runner's throwaway debug key (the fork had no `ANDROID_KEYSTORE_BASE64`
secret), the fork's APK would not install over the official app, and a tester was told to uninstall it, which deletes its
folder with every field; nor would one beta install over the one before. Now the fork's app installs beside the official
one with its own folder (`Android/data/com.agopenweb.android.fork/files/AgOpenWeb`; fields come across by copying the
folder from a computer), and the fork's beta is signed with the fork's own key (secrets `ANDROID_KEYSTORE_BASE64` and
`ANDROID_KEYSTORE_PASSWORD`, alias `agopenweb`): `build-deploy-bundles.yml` stops in this repository when they are not set,
rather than ship an APK that would not install over the last one, and so does a key that is not the fork's (the certificate's SHA-256 is pinned in the job, `FORK_CERT_SHA256`, and checked on the keystore before the build and on the APK after it; a key replaced on purpose is a change of that line: Sourcery on fork #694, another valid keystore in the secret would have shipped), and CI checks the APK's ID (`build-and-release.yml`,
*The APK is the fork's own app*, and the beta's own build): the whole ID, read from the manifest's `package`
(`Tools/apk-package-id.py`), never a piece of it (Sourcery on fork #694: `com.agopenweb.android.fork.debug` passed).

**The fork's app icon** (20 Dec 2026; Renato: the fork's app, installed beside the official one, should be told apart at a
glance, "com o pino vermelho, escusa ter o trator"): the logo with its pin turned Case red (#a6192e), the fields, the sun
and the white as they are, on every head. The official side is official PR #1112 (branch `fix/app-icon-official`, merged
here: the logo on Android, macOS, Linux and the web app, made by `Tools/app-icons.py` from the iOS icon); the fork's own is
`Tools/fork-app-icon.py`, which takes the official logo (the iOS icon on `origin/develop`), turns its pin red, writes the iOS
icon and Windows' `agopenweb.ico` (16 to 256 px) and runs `Tools/app-icons.py` for the rest. At a sync keep the fork's
icon files and the fork's `AssertIsTheLogo` in `AppIconTests` (the official one asks for the green pin); if the official
logo changes, run `Tools/fork-app-icon.py` again. The Android notification's small icon is left as official. Drawing only.
Tests: `AppIconTests` (`Windows_and_iOS_icons_are_the_forks_logo` too).

**The logo while the app starts** (20 Dec 2026; a tester: AgOpenGPS's Android app shows its logo while it loads): every head
showed only "Starting AgOpenWeb…" on the dark blue until the page loaded (official develop the same). Now the app's logo,
240 dp / pt / CSS px (180 looked small on a tablet: Renato), sits 24 above the text, "Starting AgOpenWeb (fork)…"
(`StartupSplash.StartingText`, *The fork's name*), and above why it could not start, when it could not: `StartupSplash`
(`Shared/AgOpenWeb.RemoteServer`) reads `wwwroot/icons/startup-logo.png` from its assembly: the app icon's logo, the fork's red
pin here, **with the pin whole** (Renato, 20 Dec 2026: "usa o pino inteiro, não o cortes"). The icon's square cuts the pin's
point off, so `Tools/app-icons.py` draws it on as it makes the icons (`whole_pin`: the pin's straight sides over its last 240
rows carried on until they meet, the point rounded to 14 px, each row below coloured as the last rows are across the pin, its
rim kept at its width) and writes it on a transparent square; made again with the icons, never drawn by hand.
The desktop window's page is `StartupSplash.Html` (the logo inline as a data URI: no server is up yet); Android
(`MainActivity.BuildContent`, a `LinearLayout` with an `ImageView` over the `TextView`) and iOS (`LauncherViewController`,
a `UIStackView`) decode `StartupSplash.Logo` into their own views. A logo that can't be read or decoded leaves the text alone;
the app starts as before. The iOS launch screen (`LaunchScreen.storyboard`) and Android 12's system splash (the launcher
icon) are as they were. Drawing only. Official since #1119 (its logo has the green pin, its text no "(fork)"): at a sync keep the
fork's `startup-logo.png` and `StartingText`. Tests: `StartupSplashTests`.

**The Android app opened by itself when the tablet is switched on** (24 Dec 2026; fork only; an installer whose Windows
tablets start with AgOpenGPS open asked for the same on Android): File / Application Menu › App Settings › *Start with the
Tablet* (`#as-start`, `renderStartWithTablet` in `js/app-menu.js`), off until switched on, shown by the Android app only
(`window.agstart`, `WebStartBridge`). The choice is `StartWithTablet`'s own enabled state (a `BroadcastReceiver` of
`BOOT_COMPLETED`, disabled in the manifest), which Android keeps over restarts and updates: no setting of the host's, and
with it off nothing of the app runs at start. From Android 10 a window opened from the background needs *Display over other
apps* (`SYSTEM_ALERT_WINDOW`, `StartWithTablet.Allowed`): switched on without it the app opens Android's page for it, and
the line under the button says what is missing (from Android 15 an app installed by hand first needs *Allow restricted
settings*). Without it the receiver opens nothing, the host neither. It opens as from its icon: no field, AutoSteer off.
Read when the panel opens and when the app is on the screen again, not on every frame. No Fork Extras switch (off by
definition, and its 32 bits are used). Official develop has nothing of it. Tests: `StartWithTabletTests`. On that
installer's Galaxy Tab S7 FE it opened, but so late that he wondered whether it would (24 Dec 2026): Android gives
`BOOT_COMPLETED` to one app after another and each waits for the one before, so the receiver now asks for the highest
priority an app may have (999), and its window, *Starting AgOpenWeb (fork)…*, shows at once. Just after the start the
tablet's storage may not be there yet (`GetExternalFilesDir` gives nothing): the data folder was then the app's own
internal one for as long as the process lived, empty, so no fields and the default steer settings.
`AndroidDataRoot.Initialize` now says whether the folder is there and can be asked again, and `BackendService` waits for it
(`WaitForDataFolderAsync`, 60 s) before it builds the host, whoever started it; not there by then, the window says so and
the next start tries again. How long the tablet takes was not measured.

**A steering wheel on the AutoSteer Configuration button** (19 Dec 2026; fork only): `icons/AutoSteerConf.png`, the left
bar's `#ln-autosteer` and the steer wizard's AutoSteer card, came from AgOpenGPS as a blank glass tile (AgOpenGPS wrote the
steer angle over that button), so the button was a grey square an installer could not find the steering settings by. It
is the Steer tab's wheel (`ST_SteerTab.png`) with the Settings button's small blue gear (`Settings48.png`), 64 × 64, a
clear gap round the gear so it reads on the day and the night bar. Drawing only. At a sync keep the fork's file unless
official gives the button a picture of its own (official develop has the same blank tile). Tests: `AutoSteerConfigIconTests`.

**Icons sharp on big screens, and lit at night** (21 Dec 2026; Renato on a Windows screen at 150 %: blurred icons, the Steer
Wizard button's squashed, dark ones on the night theme). The icons the page shows larger than their pixels (the steer
wizard's 96 px cards, the 68 px edit bars, the tool and vehicle pages' diagrams) are drawn again 4 times larger, each with
its original's ratio, so every place that sizes them is unchanged (`Tools/hires-icons.py`: 15 icons, `AutoSteerConf.png`
now 256 px; and the AutoSteer page's four teal tabs, Hardware, Algorithm, Speed Limits and Display, in colours like
the tabs beside them); the 72 × 48 wheels in square boxes are cropped, not squashed (`#bm-drivearound img`, `#as-wizard`'s inline
style); icons drawn dark for AgOpenGPS's light buttons are lit up on the night theme only (`css/base.css`, by
`img[src$=...]`); and the vehicles' side pictures say AgOpenWeb on the bonnet, not AgOpenGPS (`Tools/agopenweb-decals.py`,
run once). Found by measuring every icon in headless Chromium at 150 % and 200 %. **The map bars' icons** (the same day; Renato:
beside the ones drawn again they looked small, being only blurred) are made 4 times larger with the same drawing
(`Tools/hires-bar-icons.py`: 50 icons of the left, right and bottom bars, Real-ESRGAN's anime video model on the CPU, then
corrected until a 4 × 4 average of the result gives back the original's pixels within a third of a colour step; the model
is fetched from its release, checked by SHA-256, and is not in the repo; `IsobusSectionControlIdle.png` is left as it was,
its letters' pixels on or off came out beaded), and the AutoSteer page's gauge tab with them; that page's three 72 × 48 tab
pictures are cropped to their 38 px square (`.as-tabrow .cfg-tab img`, `css/panels.css`), and the Steer Wizard button's
is 30 px: fitted whole their drawings were some 20 px tall beside the 38 px bar icons. The bar icons still dark on the night theme's buttons (dark greens, reds and blues, Contour off's greys: Section Master, the U-turn button, ISOBUS SC, Headland sections, B++ / B--, ...) are brighter at night only (`filter: brightness(1.45) saturate(1.15)` in `css/base.css`; no halo, which blurs their edges), as are the Track menu's and quick buttons' pictures, Auto Track, AutoSteer on and the nudge arrows; the skip button's grey lines take `brightness(1.8)` (their white halo of the same day is gone); the grey AutoSteer wheel is left as drawn, as grey says it can't be used. Official since #1123, #1124, #1125 and #1138 but for the fork's own icons, kept at a sync: `AutoSteerConf.png` (`Tools/hires-icons.py`), `ABDrawStraight.png` (`Tools/hires-bar-icons.py`) and the two quick buttons' pictures, brighter at night by `css/fork-extras.css`. Drawing only. Tests: `IconSharpnessTests`, `VehicleDecalTests`, `AutoSteerConfigIconTests`.

## The installer lock
File / Application Menu › *Installer Lock* (fork only; Derek, an installer, 19 Dec 2026: "the amount of people that press
the steer wizard after a well setup system and reset everything"; Renato chose a PIN, with the installer choosing what it
locks). Not a Fork Extra (its 32 bits are used): it is off until a PIN is set. The parts are `InstallerLock.All`
(`Shared/AgOpenWeb.Models/InstallerLock.cs`, one `InstallerLockItem` bit and key each: the steer wizard, AutoSteer
Configuration with Smart WAS and Tune on Line, the roll (Roll Correction, Vehicle › Roll, its card by turning round), the
resets (Reset All Settings, a profile's Reset, and putting back or deleting a restore point other than the installer's
setup: *Restore points*, below), Vehicle and Tool Configuration, New / Rename / Delete of profiles, the Fork
Extras and Bar Buttons pages); ticked by definition: the steer wizard, AutoSteer, the roll and the resets
(`InstallerLock.ByDefinition`). **The host refuses, the page hides**: `InstallerLock.Owner(cmd, arg)` names the part a
command belongs to and whether it is a door (`wizard.open`, `config.set` of the part's keys, a save, a zero, an Apply, a
start, a reset) or what runs behind one (`wizard.cancel`, `linetune.stop`, Free Drive, `roll.turnRound|close`: always
taken, so a run already going can be stopped); `config.set` goes by the key's first word (`autosteer.`, `roll.`,
`vehicle.` and `gps.`, `tool.` `uturn.` and `machine.`), and the AutoSteer settings that are only how the guidance is
shown (those `config.set` saves with `SaveAutoSteerDisplaySettings`: the light bar, the guidance bar, the nudge step, the
XTE display filter, `InstallerLock.NotTheSteering`) are never locked, every other `autosteer.` key is, a new one too.
Driving, loading a profile, the sections, the lines and every setting of no part are never locked.
`InstallerLockService` (`Services/InstallerLock`, registered in `BackendServices`, its file read by
`WebBackend.StartServices`; host loop, its class comment states its thread) keeps `<data folder>/InstallerLock.json`
(`format` `agopenweb-installer-lock`, version 1, `locks` keys (a key of a later build kept), `pin` as a salt and a
PBKDF2-SHA256 hash of 10 000 rounds: never the PIN, in the file or the log); a file that does not read is no PIN, said in
the log (the lock is not a security boundary, and a fault must never lock an installer out). The PIN is 4 to 8 digits; set
or given, the lock is open for 30 minutes after the last use of a part it holds (each command of such a part renews it,
`Refusal`), locks again then, at every start and with *Lock Now*; 5 wrong PINs in a row make each next try wait 60 s. The
door in `RemoteServerWiring` (`ApplyInstallerLock`, after the hand tests' and before every other, the Fork Extras page's
included): the lock's own commands (`lock.setPin`, `lock.unlock`, `lock.lock`, `lock.removePin`, `lock.items|key|0|1`,
the screen in control only: not in `ObserverIds`) answered with a toast, then a door of a part locked refused with "Locked
by the installer: <part>. Unlock it in File › Installer Lock." (a `config.set` refused sends the Config again, so the box
shows the value kept); the refusal is logged at most every 10 s a part. The Status frame ends with it (`InstallerLockDto`:
u8 PIN set / locked / waiting, u32 the parts, f32 seconds to the lock, NaN while locked, f32 seconds to wait; 0, 0, NaN, 0
from a host without it), after the control loop's fields; `transport.js` reads it only when the frame has it. The page
(`js/installer-lock.js`, `IL_ITEMS` the same keys, bits and order): every button of a part locked is marked
`data-il="key"` in `index.html` and hidden while it is locked (`il-hidden`; Vehicle › Roll keeps its IMU position open and
shows a note, `data-il-note`), a panel of a part locked is refused by `lnOpen` and `openSteerWizard`
(`installerLockRefuses`, `IL_PANELS`) and closed when the part locks; the lock's page lists the parts (Locked / Not locked,
changed only while open), Set PIN (typed twice), Unlock (the button or Enter), Lock Now, Change PIN and Remove PIN. A new
button of a locked part gets its `data-il` mark. A bug report's `system_info.txt` says `Installer lock: no PIN` or
`locked|open, locks <keys>`. Official develop has no lock. Tests: `InstallerLockTests` (Models), `InstallerLockServiceTests`,
`InstallerLockPageTests` (RemoteServer: the frame, `transport.js`, the page in node, the marks, the keys left open against
the settings table, the door's place).

## Restore points
File / Application Menu › *Restore Settings* (fork only; Renato, 19 Dec 2026, after the installer lock: rather than only
locking, warn and keep a way back, and "toda a configuração a ser guardada pelo instalador, de forma a poder ser
recuperada em caso de necessidade", protected from being deleted or changed without leave). A restore point is a copy
of the settings (`appsettings.json`), every vehicle profile with its AutoSteer settings, every tool profile and the NTRIP
profiles (`*.json` at the top of `Vehicles/`, `Tools/`, `NtripProfiles/`; the `.bak` and `.corrupt.*` files, the fields
and the jobs are not), in `<data folder>/RestorePoints/<id>/` with `restore-point.json` (`format`
`agopenweb-restore-point`, version 1, the kind, the time, the profiles in use, each file's path, SHA-256 and size;
`RestorePoint` in `Shared/AgOpenWeb.Models/RestorePoints`: a manifest of a later version is refused, and its paths may
only be those files, so one written by hand puts nothing anywhere else). `RestorePointService` (`Services/RestorePoints`,
registered in `BackendServices`, started by `WebBackend.StartServices` after the installer lock, stopped by
`StopServices`; host loop, its class comment states its thread) keeps them. **The app makes one** before the Steer Wizard
opens (`wizard.open`), before Reset All Settings and a profile's Reset (`KeepRestorePointBefore` in
`RemoteServerWiring.RestorePoints.cs`, after the installer lock's door, so a refused command keeps none), before another
is put back, and once a local day (at the start and an hourly look); one holding the same files as the newest automatic
point is not made again; the newest 30 automatic and 20 made by hand are kept (`AutomaticKept`, `ByHandKept`). **Put
back** (`restore.apply|id`): every file's size and SHA-256 checked first (a copy changed outside the app, or missing a
file, is refused and shown so, `damaged`), the settings in use saved and kept as a point (*Before settings were put
back*: so it can be undone), each file written aside (`.restoring`) and moved into place, the ones before put back if one
can't be; then the settings, the profiles in use then (if their files are there, else the ones in use now) and the NTRIP
profiles are read again and the Config is sent again (`Restored`). A file made since is left as it is. Refused with
AutoSteer on or the Steer Wizard open. *Differences* (`restore.diff|id`) shows what putting a point back changes, setting
by setting (`RestorePoint.AddDifferences`: at most 300 rows, a value cut at 80 characters, a password, secret, token, key
or PIN shown only as differing). **The installer's setup** (id `installer`): saved or replaced (`restore.saveInstaller`)
and deleted only with a PIN set and the installer lock open (`InstallerLockService.ViewAt`); put back by anyone, locked
or not (`InstallerLock.Owner` gives it no part); never pruned. Putting back or deleting any other point is the lock's
Resets part. The files can still be deleted from the computer's own file manager: the lock is not a security boundary.
Commands `restore.make`, `restore.saveInstaller`, `restore.delete|id`, `restore.diff|id`, `restore.apply|id` (the screen
in control only). The page gets the points as JSON in a frame of its own (`WireCodec.RestorePoints`, 101, in the seed and
when its version changes, `MapBroadcaster.RestorePointsProvider`; `onRestorePoints` in `transport.js`). The page
(`js/restore-points.js`, `#restore`): the installer's setup first, then the points newest first, the newest 10 until
*Show All*. Kept simple (Renato, 19 Dec 2026: "é de simplificar o cartão?"): each point is one line with no buttons; a
tap opens it, asks the host what putting it back changes (`restore.diff|id`; tapped again, `restore.diff|` lets it go)
and shows that with Put Back and Delete under it (the box `#rsp-diff` moved there), one point open at a time. Put Back is
hidden while the lock holds Resets (not for the installer's setup); Delete is offered for the installer's setup with the
lock open and for a point made by hand, never for one the app made, which goes by itself (the host refuses it too,
`RestorePointService.Delete`); both asked first. The installer's setup's Save or Replace shows only with the lock open. The Steer Wizard on a steering already set up (the
WAS zero or counts per degree not the defaults the host sends, `restoreSteerSetUp`) asks first and says a restore point
is kept; Reset All Settings says so too. A bug report's `system_info.txt` has a `Restore points:` line. Official develop
keeps only the `.bak` of the last save (`MainViewModel.SettingsRecovery.cs`), no restore menu. Tests: `RestorePointTests`
(Models), `RestorePointServiceTests`, `RestorePointsPageTests` (RemoteServer: the frame, `transport.js`, the page in node).

## ISOBUS virtual terminal (VT card)
The VT cards show ISOBUS implements' own screens. `Shared/AgOpenWeb.VirtualTerminal`
(`IVirtualTerminalService`) runs SharpIsoTerm's terminal stack on the implement bus through
an AOW link gateway (`AppSettings.VtGateway`, port 2323; the HAT's `aow-linkd`) or an slcan USB
adapter on the device itself (`AppSettings.VtAdapter`, a CANable; not on iOS). Gateways announcing
themselves by DNS-SD (`_aowlink._tcp`) are listed in the card's gear by name (`AowLinkBrowser`); one
picked from the list is kept by name too (`VtGatewayName`) and followed to a new address. One to four
terminals (`AppSettings.VtCount`), as displays in one cab, each implement choosing its terminal in
its own menu, one card each. Their messages and pictures go to the browsers as `Vt` (with the
terminal) and `VtImage` frames (`VirtualTerminalRemote`), the painter is in `js/vt.js`, and each
card sends `vt.*` commands naming its terminal. Every head has it (iOS: device builds). SharpIsoTerm
comes as its NuGet package from its GitHub release, pinned by version and SHA-256 in
`Shared/AgOpenWeb.VirtualTerminal/AgOpenWeb.VirtualTerminal.csproj` and fetched by the build into
`nuget-local/` (a package source in `nuget.config`); to take a new SharpIsoTerm, change both to its
release's. To work on SharpIsoTerm itself, build against a checkout instead:
`dotnet build Platforms/AgOpenWeb.Desktop/AgOpenWeb.Desktop.csproj -p:SharpIsoTermDir=$HOME/Code/SharpIsoTerm`
(an absolute path; its native libraries built with its `native/build.sh`). The service
is disposed with the backend: on Android and iOS the process outlives it, and the library allows
one stack per process.

## Web cards and the card pane
**Web cards** show an add-on's own web page (the HAT's pages, a rate controller's) in a card, picked
from a bookmark list kept on the host (`AppSettings.WebCards`, `webcard.save` / `webcard.delete`,
the `WebCards` frame; ⚙ › *Search the network*, `webcard.scan`, has the host first ask the network by
mDNS for the pages announcing themselves (DNS-SD `_http._tcp`, listed at once by the name they give:
`MdnsHttpBrowser`; asked three times, from its own port and from port 5353 shared with the system, as
modules answer one or the other), then ask each address of its own private networks (at most the /24
around it) for a page on port 80, listed with its title (`WebPageScanner`); a module found there but
not by mDNS is asked for its name at its own address (`MdnsHttpBrowser.AskHostsAsync`), and what was
asked and who answered goes to the log (`WebCardSearch` in a bug report's `logs.txt`); a page found
both ways is listed once);
`{host}` in a URL is the AgOpenWeb host as the browser reaches it. The page
loads from the add-on on its own origin, never through AgOpenWeb; observers get a cover over it.
Which cards are open, where, and each page's zoom are the browser's (`localStorage`); the zoom lays
the page out at 1/zoom of the card and scales it to fit, so a page shows more or bigger with nothing
done by the add-on. Where CSS zoom reaches a frame's page (Chromium) the frame is zoomed, not scaled
by a transform: Chromium runs a page from another site in a process of its own and opened a scaled
page's `<select>` lists where the control would be unscaled, off the card. Fork only. `WebCards` in `js/web-cards.js`; plan: `Plans/ADD_ON_CARDS_PLAN.md`.
After Sourcery's review of fork #41, #42, #45, #49 and #183 (6 Dec 2026): an instance's TXT (its `path=`) is asked for
until it comes, also once its host is known, and a goodbye (time to live 0) of its SRV, TXT or address takes that out
(`MdnsHttpBrowser.Answers`); a module asked directly that answered is asked what its answer left out (the hosts not asked
again are those that answered that question), from every network of the host's that holds its address; a socket or a
send refused is in the log line (`; failed: ...`); a swept page is named by mDNS only with a page announced on its own
address and port (`Unnamed`), and is listed once with the pages announced on its server, whatever their path
(`WebPageScanner.Merge`; `Join` for two announced lists: the server in any case, the path as written); each address's
answer, its page too, is given 3 s (`ProbeAsync`: a page kept open held the search to its end) and read up to the end of
its title; the sweep's pages stay when the direct questions fail, a search with a half that failed ends `partial`, and
only the last search started is shown (`ScanWebPagesAsync`'s `Show`). The page: Add is off while the page is being added
(5 s, `searchAddState`) and at the host's 20 bookmarks, a page with no title is named by its address cut to 40
characters, a tap on the zoom redraws only the zoom (`applyZoom`: the bookmark editor kept what was typed) and reads the
zooms again before it writes them, another tab's zoom followed (`storage`). The sounds are unlocked by the first tap or
key heard on its way down (capture), so a button that stops its event does not keep the first alert silent (`js/alerts.js`;
official has the same). Tests: `MdnsHttpBrowserTests`, `WebPageScannerTests`, `WebCardSearchPageTests` (RemoteServer).

**Card pane** (#456): Screen & Alerts › VT & Web Cards sets Floating (the default), Left or Right,
per browser. In a split layout the open VT and web cards sit in a pane on that side, two to a
tab, and the map has the rest of the window (`CardPane` in `js/card-pane.js`; cards call `track`, `shown`
and `untrack`). The map's area is set by `setMapArea(l, r)`; what that means for new code:
- An overlay on the map keeps clear of the pane through `--sal` / `--sar` (the map's insets: the
  pane's width on its side, else the safe area), a full-width bar uses `--map-l` / `--map-r`, and
  one centred with `left: 50%` adds `var(--map-dx)`. Something spanning the window (a menu panel,
  a dialog) uses `--win-sal` / `--win-sar`.
- `vw` is the map's width, not the window's, and the canvas starts at `mapL`: a pointer's
  `clientX` is `clientX - mapL` on the map (`s2w`, hit tests), and a DOM label placed from `w2s`
  adds `mapL`.
- A card moved in the page reloads its iframe, so the pane hides and shows cards on a tab switch
  and moves them only when the layout changes.
- The pane is a **drawer**: Closed (the handle on the window's edge, with the count of open
  cards), Split (⅓ to ½) or Full (over the map, which the frame loop then doesn't draw:
  `CardPane.coversMap`; a guidance strip along the top keeps speed, distance from the line,
  AutoSteer and sections, plus the light/steer bar above walking pace). Only the operator moves
  it (a drag of the handle snaps on release, a tap toggles Closed); above 2 km/h it can't be
  pulled to Full; it appears Closed when the first card opens and never closes by itself. Full sets both map insets, so everything on the
  map is off-screen. Plan: `Plans/ADD_ON_CARDS_PLAN.md`.
- A card's header wraps when the card is narrow (fork: its finger-sized buttons, fork #39), so a card's `fit` sets
  the card's width first and reads the header's height after it (a VT card, whose width its mask sets, sizes the
  mask again while the header comes out taller than it was sized for), and the buttons wrap within the header
  rather than run off the card (`.card-btns` in `css/cards.css`; Sourcery on fork #39, 6 Dec 2026). Read before
  the width, the header's old height was taken: the UI size set to 150 % with the drawer open and two web cards
  stacked left the second one's bottom 107 px below the window, and on a window 800 px wide Close was cut off.

## Debugging Tips

1. **iOS simulator issues**: Use `xcrun simctl` commands directly if `dotnet build -t:Run` fails
2. **iOS device**: `xcrun devicectl device process launch --console --terminate-existing com.agopenweb.ios` streams the app's console; its web server is reachable from the Mac over the USB link
3. **Android**: Debug builds enable WebView debugging (`chrome://inspect`); `adb forward tcp:5599 tcp:5174` reaches the host
4. **A client shows something a fresh connection doesn't**: compare the incremental stream with the full snapshot (coverage deltas vs `Snapshot()`)
5. **Bug Report Dump** (main menu) zips settings, state, the device (`device_info.txt`: make and model, memory, disk, the network interfaces with an address, USB devices; on Android also the web view, power saving and how each network is carried; `DeviceReport`, a head's part in its `IDeviceInfoProvider`), the field (its background image only with *Include the field's background image* ticked, off by default; `field_background_left_out.txt` says it was left out; the image `field.geojson`'s background names is left out too, whatever its name, an AgOpenGPS `BackPic.png` for one: `DebugDumpService.BackgroundImageOf`, Sourcery on the copy of official #823; with a `field.geojson` that is not there or does not read every image of the folder is left out, and a name is matched as the disk matches it, `FileOnDisk`: Sourcery on fork #643), the active job's coverage tiles and the last 5 minutes of the GPS log (10 Hz; includes the sentence type, its pre-fusion heading and the receiver's differential age); with NTRIP in use, `ntrip_rtcm.txt` lists the RTCM messages the caster sent by type and `ntrip_session.txt` what the connection did and why it failed (no login in it; `system_info.txt` has an `NTRIP:` line with the same outcome). `system_info.txt` ends with each browser's GPU renderer, texture limit, canvas, frame rate, draw time and where the rest of a frame's time goes, for now and for the slowest stretch since the page loaded (`diag.client`, `ClientDiagnostics`; `js/alerts.js`), flagged `SOFTWARE RENDERING` when the renderer is the CPU (llvmpipe, SwiftShader): such a device will not draw the map smoothly whatever the app does. What the operator was told is in `logs.txt` as `[Screen]` lines (`OperatorMessageLog` in `Services/Logging`, set on `RemoteServerHost.OperatorLog` and `MainViewModel.OperatorLog`): each toast the host sends, alarm sound (not the section, lift and AutoSteer on/off clicks), module message (PGN 221) and host dialog with its title and the button pressed, the same line again within 30 s written once; a notice the page gives by itself and the menus' panels are not in it. After Sourcery's review of fork #282 and #310 (6 Dec 2026): one sent with no screen connected says so (`No screen connected:`, `RemoteServerHost.ScreenConnected`), the toast a screen without control is given is written (`RefusalFor`), the answer names its dialog and the caption the page showed (Yes and No when the dialog has none), a dialog already up when the log is joined is written then (the start-up recovery prompt, `RemoteServerWiring.LogDialogAlreadyUp`), writing is best-effort (a log or a listener that throws never stops the operator being told), and every control character is written as its escape (`OperatorMessageLog.OneLine`: ESC and the C1 controls too, which a terminal acts on). `calibrations.txt` has every value the calibrations measured on the vehicle profile in use (*Every value a calibration measures is kept*). With *Implement GPS* on, `implement_gps_log.csv` has the last 5 minutes of its rows as the day's file has them, every one this run of the app heard (`ImplementGpsService.RecentCsv`, `ImplementGpsRecentRows`: the implement's real place, its angle to the tractor, its board's WORK input; up to 50 fixes a second, aged by the monotonic clock, not the time of day; not read from the file, which the host loop never waits for; the fixes heard since the host loop's last look taken first, and room for every fix the receiver can take in five minutes, its one-second windows, its queue and the fixes waiting for their tractor fix counted, `ImplementGpsRecentRows.MaxRows`, Sourcery on fork #521), and `configuration.json`'s Tool has the trailed implement's largest angle to the tractor and the work switch's settings: a tester's report of his drill drawn round to 107° and sprung back behind the tractor could say neither (3 Dec 2026). The background image, the `[Screen]` lines, `calibrations.txt` and `implement_gps_log.csv` are fork only
   **Who it goes to** (fork only): official's *Send Report* queues the dump for the official bug report service (`BugReportOutbox.DefaultEndpoint`, `Tools/bugreport-worker`, `GITHUB_REPO` AgOpenGPS-Official/AgOpenWeb), which takes reports only from builds of the official repository's own commits (`BUILD_BRANCHES` "develop,main", 403 `UNKNOWN_BUILD` for any other, after the whole dump went up; Chris asked for reports from the official version only, 17 Dec 2026), and a report from this fork was about code only the fork has. So the fork's Send Report always sends to Renato's version's own service (`brSend` in `js/app-menu.js`: `app.bugReport.sendFork`, `BugReportRemote.ForkEndpoint`, `AGOPENWEB_FORK_BUGREPORT_URL` for a test run; the outbox keeps each report's service, `BugReportOutbox.Entry.Endpoint`, so a retry after a restart goes there too; taken with Fork Extras › *Bug report* off too), with the GitHub/email fields and no title or description needed (`brMissing`). The panel also offered the official maintainers until 17 Dec 2026 (`#br-to`); the host refuses `app.bugReport.send` (a page from before) and takes every report an earlier build queued for the official service out of the outbox, sending nothing (`BugReportRemote.NotForOfficial`, the outbox's `whyNotToOwnService`). After Sourcery's review of fork #693 (17 Dec 2026): the outbox writes and removes a sidecar under one lock (`Files`, every outbox in the process), and a pass removes or rewrites one only while it is still the one it read (`RemoveIfStill`, `SaveIfStill`: the same zip sent again to Renato as an earlier build's entry for the official service was refused was taken out with it, never sent; one whose text did not read as an entry is compared by its text, and one whose text could not be read goes only while it still cannot be); one pass at a time in each reports folder, whichever outbox runs it (`Gates`: on Android and iOS the next backend's outbox started its pass while the last one's was still sending, and both sent the report); an old page's refusal is told only of the report the panel shows, and leaves a send of it on its way or done as it is told (`SendUnderWayOrDone`); a report a pass is sending is not queued again until its entry is removed or holds its next try (`Sending`, `Enqueue` false: its contact.txt was written again under the upload, and the service, which tells a report by its zip's end, took the next try for another report), and the panel is told how that send went (which report it shows is asked on the host loop); an earlier build's entry for the official service is taken out at the first pass, due or not; and the test of a screen without control drives the web server's hub with the rule the wiring gives it. That service is `Tools/bugreport-worker/src/fork-reports.js` (`wrangler.fork.toml`, deployed to Renato's Cloudflare account by `.github/workflows/fork-bugreport-deploy.yml`, the worker's README "Renato's version"): the issue on renatorgr/AgOpenWeb, the dump a file of the month's release in the private repository renatorgr/AgOpenWeb-Reports (R2 and Cloudflare Access ask for a payment method even on the free plan), never on the public issue. The same zip sent again is the same report: its dump is not sent up again and the issue made for it, also one GitHub made without answering, is answered instead of a second one; a dump whose issue was not made stays up for the send again (it was taken back, and an issue made with its answer lost kept a dead link). An entry of the zip is inflated a piece at a time and given up past its limit, and a `meta` over 1 MB is not read (Sourcery on fork #510; the worker's README says what is not done). Below it, for a report that can't be sent (a build of one's own: the service takes only builds of commits on implements-extras), the panel hides Download (`#br-download` in `css/panels.css`) and shows *Save the Report* (POST `/bugreports/notes?zip=&title=&client=` with the description as the body: `BugReportNotes` rewrites the dump's `user_notes.txt` the way Create writes it, the screen holding control only; then the download; refused while an attachment is being added or the report is on its way, both of which use the zip; pressed again with nothing changed it opens the download in the press, as a browser outside the app may refuse a download opened after a wait, `brNotesWritten`); the Telegram chat it was sent in before is gone (Renato, 4 Dec 2026). Attachments go into the zip. At a sync keep the fork's send box, its strings, `/bugreports/notes`, `app.bugReport.sendFork`, the outbox's `Endpoint` and its refusal of the official service; the fork's worker files are its own (`fork-reports.js`, `wrangler.fork.toml`, `test/fork.test.js`) and use `reports.js`'s `cleanMeta` and `buildCommit` and `github.js`: a change to those is run by `test/fork.test.js`. Tests: `BugReportNotesTests`, `BugReportOutboxTests` (`OwnService_...`), `ForkExtrasTests`, `BugReportToRenatoCommandTests` and `OfficialReportRefusalTests` (ViewModels), `BugReportPanelPageTests` (RemoteServer: the press in node), `Tools/bugreport-worker/test/fork.test.js`.
   **Saved, not sent** (customfordfan/claudesteer only, 17 Dec 2026; T: bug reports are to reach T, with no server): the panel's Send Report controls (`#br-send`, the GitHub and email boxes, status, Open Issue) are hidden (`.br-nosend` in `css/panels.css`) and *Save the Report* is the main button; the tester emails or messages the saved zip to whoever gave them the build. Nothing else changed: `brSend`, `app.bugReport.sendFork`, `BugReportRemote.ForkEndpoint` and the outbox stay in the code, so Renato's way can be switched on again by removing that rule and the hidden wrapper in `index.html`; the descriptions of Send Report above are Renato's and no longer what the panel does here. With nothing sent, `DayLogs/sent.txt` never moves, so each report carries the newest day's logs again. Test: `BugReportPanelPageTests` (`The_send_controls_are_hidden_and_Save_the_Report_is_shown`). Never put T's email address in the app. At a sync with Renato keep this.
   **The whole day's logs** (fork only; Renato, 7 Dec 2026: he does not always make his report within 5 minutes, nor in every job, and a job is looked at whole afterwards): `DayLogService` (`Services/Logging`, registered in `BackendServices`, started last of the fork's services by `WebBackend.StartServices` and stopped last by `StopServices`; its writer task owns the files) writes every GPS cycle to `<data folder>/DayLogs/gps_yyyy-MM-dd.csv` (the columns and rows of `gps_data_log.csv`, `GpsDataRecorder.Header` / `AppendRow`) and every log line to `DayLogs/log_yyyy-MM-dd.txt` (as `logs.txt`, `LogEntry.AppendTo`, Debug lines too), a file of each a local day. Nothing is added to the GPS cycle: once a second the writer copies what is new from the recorder's ring and the log store (`GpsDataRecorder.CopySince`, `LogStore.CopySince`: under their locks, into its own array made once; what a ring passed over is counted), formats it into one reused builder and flushes. A day's file stops at 256 MB, the folder is kept under 2 GB by deleting whole days (never today's), nothing is written under 512 MB free; a day begun with other columns goes on in `..._2`, a line cut by a stop is ended first. A report (every one goes to Renato; Fork Extras › *Whole day's logs kept, and sent with a report to Renato*, `dayLogs`, on by default: the page's `app.bugReport` fourth field 1) gets `day_logs/` (`DayLogService.AddToReport`, through `DebugDumpService.WriteDump`'s `moreParts`): the GPS rows, the log lines and the implement's GPS (`ImplementGps/`) written since the last report sent, each up to its last whole line, the newest 48 MB of each (96 MB of GPS rows, some 14 hours; a full report is some 40 MB zipped, the service takes 50), with `ranges.txt` and a README; with none sent yet, today's. When the outbox has sent it (`BugReportRemote.ReportSent` → `DayLogService.MarkSent`) `DayLogs/sent.txt` moves on to where it ended, never back (a report that waited in the outbox), so the next report starts there. No report goes to the official service (*Who it goes to*, above). The GPS rows end with `sats`, `hdop` and `rtk_hold_m` (the dump's too): a receiver with a long RTK timeout (Renato's UM982, 600 s) keeps fix 4 under trees on old corrections. Official develop has the same 5-minute ring and no day's file. After Sourcery's review of fork #645 (7 Dec 2026): the day's logs are measured in the zip as they go in (`moreParts` is told its size) and take it to 40 MB at most (`DefaultReportZipCap`, each kind's share by how it packs, the newest kept, the older left out for good, as a kind's room leaves it; whole lines only, never past the cap less `ZipTail` for the README, the ranges and the zip's directory: `Copy` flushes what it wrote into the zip and reads its size again whenever the next lines could take it past by `MostPacked`, the most they can take unpacked, so the lines that do not fit wait for the next report however they pack, the last read, a short part and a line longer than the room left too; `AddToReport` takes the zip's size always, Sourcery on fork #646), and an attachment that would take a report past 49 MB is refused (`BugReportAttachments.Refusal.ReportTooLarge`, near the limit by the size it packs to: the service refuses over 50 MB and the outbox drops it), and a report over 50 MB is refused before it is queued, for either service, measured again once the email is in it (`BugReportOutbox.MaxSentBytes`, the dump alone too: it went up whole and was turned away; official develop the same); a day's files go in the order they were written (`_10` after `_2`, `DayLogService.Place`); a file that can't be read ends its kind there and waits, with the ones after it, for the next report (skipped, a later one sent moved the mark past it); a writer starts only after the one before it on the same files has ended, from where that one got to (a stop waits 2 s, and one the disk held up longer went on beside the next backend's), and the first one in the process writes the cycles made before it was; a send under way when the backend stops still moves `sent.txt` on; the satellites and HDOP a sentence does not carry are empty (KSXT no HDOP, INSPVAX neither); every whole number of the row is written with the invariant culture (a pass left of the line took the language's minus sign; official develop the same). Two reports made before either is sent, and a stop between the service's answer and `MarkSent`, give the next report the same rows again, never fewer. A writer held up by the disk for good holds the next one back (a second writer on the same files would be held up too), and rows the disk refused are counted in the report's `Describe` line and not written again, by one writer or the next. After Sourcery's review of fork #646 (7 Dec 2026): a report queued for the official service is asked again before each try (`BugReportOutbox`'s `whyNotToOwnService`, `BugReportRemote.WhyNotOfficialAt`; since 17 Dec 2026 every one is taken out of the outbox, not sent); the lines in the writer's buffer when a write or its flush fails are counted as not written with it (one was), and what was not written is said in the app's log once a minute and as the writer ends (`[DayLog] N GPS rows not written to the day's file (...)`), so it outlasts a restart; a day's file is read only as far as its columns go (one filled with zeros by a power cut was read whole as its first line). Tests: `DayLogServiceTests`, `GpsDataRecorderTests`, `BugReportAttachmentsTests`, `OfficialReportRefusalTests` (ViewModels).
6. **iOS Release builds hang in CI**: Use Debug configuration (Release triggers AOT compilation that hangs on runners). Simulator builds run on the interpreter (`MtouchInterpreter=all` in the csproj), so they skip AOT altogether; device builds keep it
7. **The line moved to another pass, or nudged**: a lateral move (the blue arrows under the U-turn buttons, *Pass >* in the line menu) is logged (`[Guidance] Lateral move right: pass 19R -> 18R`, also refused or ignored mid-turn) and told as a toast (`GpsCycleResult.PassNotice`); so is every nudge and its reset, with the nudge after it as the pass label shows it (`[Guidance] Nudge right 20 cm: 1.000 -> 1.200 m (+ right of A to B), pass 50L`, "Line nudged 20 cm right: now 120 cm>"; `GuidanceStep.TellNudge`, the snap to the tractor too), and a line chosen anew is logged with the pass and nudge it opens with, told only when it opens nudged (`GuidanceStep.TrackChosen`, named by `GpsPipelineService.SetActiveTrack` when the track is another object, not pushed again). A tester's line ran 1 m right all day (3 Dec 2026) and nothing said so: a nudge read with another implement's width (fixed by #478). The dump's `runtime_state.json` has the pass, its label, the nudge and the track's `NudgeDistance`. The log keeps its last 2000 Debug lines apart from up to 10000 of the others (`LogStore`, two rings merged in the order the lines came in): in one ring of 2000 the U-turn planner's Debug lines pushed the rest out, and that tester's dumps reached back 19 to 35 minutes. The AB line's debug heading is logged only when it changes. After Sourcery's review of fork #479 (6 Dec 2026): every note of one cycle is told, joined in the order it came (`GuidanceStep.TellPassNotice`; one slot told only the last: a line chosen nudged and a lateral move, a nudge and a reset); a nudge in a note is the pass label's, from the driver's seat (the sides the other way round on a line driven B to A; a line chosen is worded when its notes are taken, with that cycle's way along it), in inches with the display imperial, rounded as the page rounds the float it is sent (`NudgeText`, `NudgeShown`); and `runtime_state.json`'s Guidance says the track its pass and nudge are for (`Track`: until the next fix, the line steered before `Field.ActiveTrack` was chosen). Fork only
8. **A steering setting changed by itself**: every change of what goes to the steer module (PGN 251/252) and of Max Steer Angle is logged with the value before and after, whatever made it (`[Steer settings] Ackermann 90 -> 0`, `SteerSettingsLog`; a profile load too), and an AutoSteer card edit from a web screen says so just before (`[Config] From a web screen: autosteer.ackermann = 0`; a line break in it is written as `\n`, so a screen can't add lines of its own). A settings slider moves only by its thumb, the heading fusion slider too: a press on its bar changes nothing, and a release off the slider is heard (`guardSliderTap` in `js/cfg-controls.js`; one tap on the bar had set Ackermann 0 and Max Steer Angle 61 on a tractor), and Ackermann under 50 is asked first, and any lower value once under 50 (`cfgAskFirst`). Fork only
9. **A steering runaway after good steering**: the runaway check (`SteerRunawayDetector`, official #767) takes AutoSteer off when
   the wheels move away from the steer angle while the motor drives, and told the operator to check Invert Motor and
   Invert WAS. On a tractor in an olive grove (2026-12-04) it went off beside a tree, after an hour of good steering, as
   the tractor tipped 9°: wired the wrong way, the loop never holds the wheels on the set point, so after 10 s of them
   within 2° of it in all (`HasSteeredWell`; gaps over 0.5 s not counted, forgotten when Invert Motor or Invert WAS
   changes and at every runaway, so a motor the wrong way round never adds up to it) the message says to leave them as
   they are and look for a bump, a hand on the wheel or a loose wheel angle sensor. The detector is as strict as
   before. Each runaway writes the module's readings of its last 0.6 s to the log (`[AutoSteer] Runaway: ...`, the
   seconds before, wheels/asked, PWM): the dump had only the two angles of the last one, and the GPS log has no
   wheel angle. After Sourcery's review (fork #487, 5 Dec 2026): only the time between two readings both within 2°
   counts, and the wheels must also have closed 3 gaps of 3° or more by moving 1° or more towards the set point
   (`GapsClosedNeeded`: near a set point that never moves they show nothing of the direction, and a set point coming
   back to still wheels closes nothing); another vehicle profile loaded forgets it too, the time across the change
   with it; the PGN 253 receive threads (a listener each) take turns at the detector (`_runawayLock`, the kickout
   outside it); the log line also says the time near the set point and the gaps closed. After Sourcery's review of fork #526
   (5 Dec 2026): a steering set up anew also forgets the readings kept for the judging (another profile's sensor
   zero moved the angle read with the wheels still, and the jump was judged as a runaway); a runaway found takes
   AutoSteer off there, under the detector's lock, so one runaway is one kickout; a gap left open as AutoSteer goes
   off or is paused is forgotten (`NotSteering`: a hand closes it then, not the steering); with AutoSteer on and the
   module's PWM 0 a reading near the set point closes the gap (`AddAtRest`: the motor comes to rest as the wheels
   get there), and one away from it forgets the gap (a module that is not steering). Tests: `SteerRunawayTests`.
   Fork only

## Code Style

- **Cross-platform parity is mandatory.** All code MUST go in `Shared/` unless it requires platform-specific APIs. Platform projects contain only the shell, DI setup and platform services. See `CONTRIBUTING.md`.
- The web client is plain HTML/JS: no framework, no build step. Keep its idioms (DOM overlays for text, CanvasKit for the map). Its scripts are classic scripts sharing one scope: code that runs while loading uses only earlier files, and anything asynchronous starts in `js/frame.js` (`Docs/WEB_CLIENT.md`).
- Use dependency injection for services
- Use shared `GeometryMath` utilities instead of duplicating distance/angle calculations
- Anything written to disk or a wire uses `CultureInfo.InvariantCulture` (see `CONTRIBUTING.md`)
- New `.cs`/`.js`/`.py`/`.sh` files start with the Apache 2.0 header (`// SPDX-License-Identifier: Apache-2.0`, see `CONTRIBUTING.md`); `Tools/license-headers.py` adds it, CI checks it

## Before a PR
Every PR follows the rules in `CONTRIBUTING.md` ("Before you open a pull request"), the maintainers' included:
an accepted issue first, the whole feature in one PR, its own tests (a fix's test fails on develop), no budget
raised, and the author fixes what review finds. After Release 1 a PR also carries a signed, clean harness round
as its last commit (`Docs/HARNESS_ROUND.md`). An agent working for a contributor tells its user
these rules before it opens a PR.

## Testing

```bash
dotnet test Tests/AgOpenWeb.Models.Tests/
dotnet test Tests/AgOpenWeb.Services.Tests/
dotnet test Tests/AgOpenWeb.ViewModels.Tests/
dotnet test Tests/AgOpenWeb.RemoteServer.Tests/

# Legacy guidance algorithm test harness
dotnet run --project TestRunner/TestRunner.csproj
```

**Test projects:**
- `AgOpenWeb.Models.Tests` - GeometryMath, GeoConversion, boundary/curve utilities
- `AgOpenWeb.Services.Tests` - NMEA parsing, TrackGuidanceService, coverage, pipeline, U-turn (uses the virtual UDP modules in `Simulators/AgOpenWeb.VirtualModules`)
- `AgOpenWeb.ViewModels.Tests` - ViewModel / control-brain logic
- `AgOpenWeb.RemoteServer.Tests` - web host: Bing tile replies, boundary imagery capture
- `AgOpenWeb.IntegrationTests` - test-support library (fake settings etc.); not a standalone test run
- `AgOpenWeb.VehicleToolScenarios.Tests` - Vehicle & Tool scenarios: a simulated machine (steering, implement linkage, antenna on a slope, the Boards simulator's GPS/IMU/motor) drives the whole backend; a careful operator on five vehicles and their implements, a careless one with wrong measures, signs, units, roll setup and profiles, and a settings sweep (every guidance/AutoSteer/tool/vehicle setting flipped: did the steer angle, a PGN or the sections change?); a findings report; the rig reports no network interfaces, so its PGNs go to 127.0.0.1 only and never reach a module on the LAN; CI only builds it (and runs its host-loop budget), `vehicle-tool-scenarios.yml` runs it nightly (its `README.md`)
- `AgOpenWeb.FieldScenarios.Tests` - end-to-end field scenarios: the whole backend in-process, a careful and a careless operator on five real field shapes, a findings report; about 4 minutes, so CI only builds it and `field-scenarios.yml` runs it nightly (its `README.md`)
- `AgOpenWeb.SteerWizardScenarios.Tests` - end-to-end steer wizard scenarios: the whole backend in-process, an emulated AiO steer module (firmware P controller on its 25 ms loop, WAS formula, locks, either motor wiring) and a moving tractor, a careful and a careless operator, the wheel tuning step on a late PWM valve, a Keya and a wheel motor, a safety watch on the wheels at 50 Hz, a findings report; about 20 minutes, so CI only builds it and `steer-wizard-scenarios.yml` runs it nightly (its `README.md`)
- `AgOpenWeb.MachineModuleScenarios.Tests` - an emulated Sprayer_ESP32 machine module on the real UDP: sections vs valves, settings reaching the module, restarts and outages (`machine-module-scenarios.yml`)
- `AgOpenWeb.GpsNtripScenarios.Tests` - receivers, sentence families and an NTRIP caster on the loopback: corrections, network changes, dual heading (`gps-ntrip-scenarios.yml`; one scenario needs Linux's 127.0.0.2)
- `AgOpenWeb.FieldJobScenarios.Tests` - whole jobs on real fields with AutoSteer, U-turns and auto sections, measuring where product really went on a 0.2 m grid (`FieldJobScenarioTests`, the careful and the careless operator); its `PathJobScenarioTests` do the same on curves, the boundary as a loop, a water pivot, contour and a recorded path; `RigJobScenarioTests` with the testers' rigs: an implement shifted to one side, a curve recorded by driving, a wide implement skipping rows, the snake order (skip worked passes, W1-W2); `TurnInterventionScenarioTests` with an operator who acts during a U-turn, and manual U-turns; `ImperialJobScenarioTests` the job typed in feet and inches through the real web client, headless Chromium. One engine (`JobRun`), so one nightly, `job-scenarios.yml`: the six side by side, then one combined report listing each finding once with every harness and job it was seen in (`Tools/combine-job-reports.py`). **Short runs:** `AGOPENWEB_SCENARIO_TURNS=N` stops each job at its (N+1)th U-turn, `AGOPENWEB_SCENARIO_MINUTES=N` after N simulated minutes, `AGOPENWEB_SCENARIO_FROM_PASS=K` starts on pass K (rework passes 28-32 of a finding: `FROM_PASS=28 TURNS=4`) (a job of a few passes in under a minute, not 5-80), with the whole-field checks skipped; `AGOPENWEB_SCENARIO_ONLY=J1,J8` picks jobs; the workflow's `only`, `turns`, `from_pass` and `minutes` inputs do the same on GitHub. **The harnesses run overnight; they are not a gate for a fix.** A job with a finding leaves the app's own bug report dump beside the report (`evidence/<job>.zip`, `Tests/ScenarioShared/Evidence.cs`: with the whole job's GPS log and every U-turn's planned path), as a tester's report does: make the fix from it, prove it with a unit test built from it (failing on develop, passing on the fix), then merge; the nightly on develop is the check the next morning. A short run is for looking into what the dump does not show (then make the dump show it) and for a change to a harness itself (`FROM_PASS` works on AB lines and curves)
- `AgOpenWeb.IsobusScenarios.Tests` - an emulated AOG-TaskController and its implements (`isobus-scenarios.yml`)
- `AgOpenWeb.WebClientScenarios.Tests` - the real web client in headless Chromium (Playwright) on the screen target, a 10" tablet in landscape (1280×800 CSS px, the Panasonic FZ-G1; other screens are out of scope, `Docs/WEB_CLIENT.md`), a second tablet as observer, and the operator's screen going away while working (tab closed, Wi-Fi silent or cut, tablet asleep, Free Drive, a section on by hand), read at the module port; and the operator's flows done by taps and typing (tracks made every way but the water pivot, boundary and headland, tram lines, fields and jobs, the section bar, the U-turn and lateral buttons) with a careful and a careless operator (`web-client-scenarios.yml`)
- `AgOpenWeb.UpdateScenarios.Tests` - settings, profiles, casters, fields and a job made on older releases (their Linux bundles, SHA-256 checked) then read back by this build, a rollback; on this build a restart, a power cut, damaged and leftover files, a moved data folder, a comma-decimal locale, AgOpenGPS fields and a whole AgOpenGPS 6.8.6 folder; about 15 minutes (`update-scenarios.yml`)
- `AgOpenWeb.WorkingDayScenarios.Tests` - an eight-hour working day in one process (fields, refills, lunch, a tablet and a phone that drop, stall and reconnect, the next morning): memory baselines, heap census, cycle and tick times, the deadman with a second browser; about 45 minutes (`working-day-scenarios.yml`)
- `AgOpenWeb.DumpReplayScenarios.Tests` - the bug report dumps attached to public issues, replayed on this build: the reporter's settings, field, job and track, their GPS log fed back through the pipeline and compared with what their build did, then a machine of their shape taken over with AutoSteer and U-turns; the bug report service's dumps only in a local run (`AGOPENWEB_REPLAY_PRIVATE=1`), never in CI (`dump-replay-scenarios.yml`)

**Running the harnesses:** on the harness host, never on a development machine (`Tools/harness-runner`: a Docker image run on the `runner` context; `runner-compare.sh` runs a fix and its base side by side and lists the findings new, gone and in both for each report, `Tools/compare-reports.py`; it exits 1 when a side did not pass or a report is missing). Name the jobs (`AGOPENWEB_SCENARIO_ONLY`, exact codes) and keep the run short (`TURNS`, `FROM_PASS`): the jobs named run one per container on each side at about 50× real time (`AGOPENWEB_SCENARIO_PACE=2`; a shard that lags the fixes fails the comparison), so the wait is the longest job, and the base side and the build are cached by commit and settings, so a second fix against the same develop runs its own side only (its `README.md`). Every harness stops at the start when another process holds UDP 9999 or 8888 (`Tests/ScenarioShared/PortGuard.cs`, linked into each): an app left running shares the packets and the findings are noise. A harness hears its own computer only (`ILocalNetworkInfoProvider.LoopbackOnly`, true in every rig's `NoNetworkInterfaces`: the UDP ports are opened on 127.0.0.1 alone; fork only): a board left on near the harness computer sent its positions into a night's jobs (23 Dec 2026, the field jobs did 0 to 6 %). A new rig says it too (`UdpGpsPortsTests`). Before rerunning, read the saved report, pictures and traces; one confirming run per fix.

CI also runs `Tools/i18n-extract.py --check` so `en.json` stays current, `Tools/license-headers.py --check` for the licence headers, and `Tools/i18n-limits.py --check` (job `translations-fit`, only when a change touches `wwwroot/`, the check, its baseline or the workflow; otherwise skipped, which counts as passed) so every translated label fits the English layout.

**Hot-path budgets** (job `hot-path-budgets`, `Tests/AgOpenWeb.Services.Tests/Performance`): a 300 × 500 m field, with a headland and with only the outer boundary, is driven through the real GPS cycle and the 100 Hz control tick, and every cycle is held to a budget of `WorkCounters` (polygon edges, coverage lookups, offset points, bytes allocated). Counts don't depend on the machine, so CI can enforce them. A failure means new work runs every cycle: do it once and keep the result. `HotPathBudgetTests.Report` (explicit) prints the counts. Run locally: `dotnet test Tests/AgOpenWeb.Services.Tests/ -c Release --filter TestCategory=HotPath`. The same job holds the host loop and the 10 Hz broadcast to a budget with a field open (`HostLoopBudgetTests` in the Vehicle & Tool harness: the whole backend, 41 fields on the disk, a pass driven; the test runs each `MapBroadcaster.BroadcastOnceAsync` itself and the rig's dispatcher counts every host-loop item, files read included, #604/#169): `dotnet test Tests/AgOpenWeb.VehicleToolScenarios.Tests/ -c Release --filter TestCategory=HotPath`.

## U-Turn System

The search planner makes the turns (`Services/YouTurn/Planner`, `PlannedDrive`; `Plans/UTURN_PLANNER_BUILD_PLAN.md`;
official #1078). What follows is the method before it, which runs with Fork Extras › *U-turns by the search planner* off,
with `AGOPENWEB_FEATURES=oldturn`, and for a manual turn with no field to plan in (*Features switched off*, above).
U-turns are planned by `YouTurnStateMachine` (automatic turns at the turn line, and manual
turns from the on-screen buttons) with paths built by `YouTurnCreationService`:
- **The turn line, not the headland**, as AgOpenGPS (`CYouTurn` uses only `turnLine`, `CTurn.BuildTurnLines`): the fence moved in by the U-turn distance from boundary. The automatic turn's trigger, zones and landing checks read it (`GpsPipelineService`: `turnLine`, the turn area of the out-of-bounds test too), with a headland or without, on or off. The headland is for the sections, the hydraulic lift and the drawing, and for the "Headland too narrow" warning (`TickContext.WorkHeadlandLine`). A pass inside the headland band turns like any other (#694: a boundary curve's outer passes).
- Automatic: entry leg, arc, exit leg back to the next track; triggered when the tractor reaches the turn start, with an approach alarm 20 m out.
- The first turn on a track goes the way the work is (`WorkSideForFirstTurn`, the normal and the alternate-skip modes): with a headland, the side whose next pass has at least the landing length (20 m) inside the area it encloses; the pass along the edge the operator started beside has a sliver in it (15 m, J20) or lies in the headland band inside the turn line (J11), and counting it sent the first turn at the edge. Without a work area, or no such pass either side, the turn line decides. With room both sides (a first turn from a pass in the middle of the field: U-turns switched on mid-job, the earlier ends turned by hand), the side whose next pass is still to do at this end wins, by the job's map (`UnworkedSideForFirstTurn`: the snake's tests, `IsPassWorked` with `IsPassOpenAtThisEnd`, else `HasCropLeft` and not `IsPieceDoneAtThisEnd`); with no map, both sides to do or both done, the side away from the AB line, as before. A tester's olive grove (4 Dec 2026, an 8 m front boom) turned from 1 onto 2, sprayed, with 0 beside it still to do, and from 3 onto 4 the same. Fork only. The side picked with the U-turn arrow for a turn not yet started is kept when AutoSteer goes off (`UTurnStep.ClearAsAutoSteerGoesOff`) and goes into the turn planned once it is on again on the same track, pass and way along it; anywhere else it is forgotten. Dropped with the turn (`ClearState`), the pressure sensor's kickout as he pressed the arrow sent the turn planned 10 s later back onto the sprayed pass (the same grove). Tests: `FirstTurnSideTests`, `UTurnArrowKeptPipelineTests` (the same pass, another pass, and turned round with AutoSteer off: the way along the pass is found again in every cycle). Fork only.
- Rows wider than twice the turn radius (a wide spreader, skipped rows) get AgOpenGPS's wide turn (`CreateCurveWideTurn`): a quarter circle out of the pass, tangent to the turn line, the turn line itself, a quarter circle into the next pass, so the distance from the boundary holds on an angled headland (#544). The omega turn (one shape square to the track) is the fallback when it can't be built. It is also tried before a wide turn of no U-turn's shape is refused (`YouTurnCreationInput.NoWideTurn`): where the next pass runs on far past the end of the tractor's (a pass that ends at a notch of the fence the next one runs by), the wide turn ran round the field along the turn line to that far end. Fork only. The turn line between the two arcs is walked the shorter way (`WalkTurnLineForward`): AgOpenGPS reads the way from the turn line's heading where the pass crosses it, and where the field ends in an acute corner the first arc, seated back, meets the side's turn line instead; walked the way read at the end's, the turn ran 27 m into the tip and straight back (a tester's field, 25 Nov 2026, 5 rows skipped; the fork then made the omega, leaving 30 m of the pass). Test: `WideTurnAcuteCornerTests`. Fork only. The turn line is walked with its outside corners rounded to the U-turn radius (`WalkedTurnLine`, `PolygonOffsetService.RoundOutsideCorners`: shrunk by the radius and grown back, so it only moves inward, and only at a corner tighter than the radius; an obstacle's line is walked as it is; where a neck narrower than twice the radius splits the outer one, each piece is rounded on its own and the walk takes the piece both arcs meet; with no piece both meet, the line is walked as it is; the arcs are seated against the line as it is, so an arc that reaches into a corner the rounding cuts off ends outside the rounded line and the line as it is is walked from there too; any walk of the outer turn line that bends tighter than 0.9 of the radius, an arc's last and first point with it, makes no wide turn, the omega is tried: a 90° tip at a 5.4 m radius bent at 1.75 m, Sourcery on fork #399; nor does one whose joins with the arcs, on any turn line (an obstacle's too, Sourcery on fork #455), measured once the legs along the two passes are on, with the arcs and the legs round them for the 2 m chords, bend tighter than half the radius or can't be measured, `FrontToolLine.TightestBendAt`, `JoinBendShare`: the slice measured left the joins out and a walk under 4 m had no point measured, Sourcery on fork #454; the raw joins of turns the smoothing drives read 0.71 to 0.84 of the radius, an obstacle's 0.76 to 1.06): walked corner to corner round a tip of the field (a side fence nearly along the passes meeting the end at 45°), the path turned 135° in 2 m, the tractor ran on more than 4 m off it, the turn was taken as done ("Guidance reached end of turn path") with the next pass 45 m across, and AutoSteer went off at the hard fence (a 20 m spreader three passes over, the farm job harness on a tester's field, 30 Nov 2026). On that field a neck narrower than twice the radius elsewhere first left the whole line unrounded, and the same corner was walked (the night of 30 Nov). Test: `WideTurnRoundTipTests` (with a neck, an arc into a corner the rounding cuts off, and a walk round an obstacle's corner). Fork only.
- Manual: a Dubins path at the configured `UTurnRadius` from 4 m ahead of the tractor to the point abreast on the target pass (an omega when the radius exceeds half the pass offset), laid out along the track's local heading (the curve's heading at the nearest point); the path's first point is the tractor itself. Like AgOpenGPS `BuildManualYouTurn`.
- Beside a hard outer boundary a manual turn keeps the implement the `UTurnDistanceFromBoundary` from the fence, unless the implement is already nearer than that at the press (a pass along the fence): then it only has to stay inside the fence, and one already across it may go no further across (`ManualTurnClearsHardBoundary`; the turn "from here" the app starts by itself keeps the whole distance, `startedByTheApp`). Before, a turn away from the fence was refused for where the implement already stood. Each corner of the implement is held to its own place at the press (`SweepKeepsToFence`): judged by the worst corner alone, one across the fence let another, inside then, cross it in the turn. AgOpenGPS's manual turn checks nothing. Fork only.
- The state machine's `StatusMessage` is not sent to the web client. What the operator must see is marked `YouTurnEffects.TellOperator` and shown as a toast (`GpsCycleResult.YouTurnNotice` → `ReportFailure`): a manual U-turn that was refused (every way out of `TriggerManual` but a started turn; with no line to turn on, no track, contour or a recorded path, the pipeline answers: `YouTurnEffects.NoLineForManualTurn`), and a turn that can't be made or was missed, once, with its sound (`SoundMissed`, `SoundCreationFailed`).
- The skip button's mode (Normal, Alternative, Ignore worked tracks) and the operator's row count are the field's own: `UTurnSkip.json` in the field folder (`UTurnSkipFileService`), written at each tap and when the field is saved (close, exit), read when it opens. A field without it opens in Normal with no rows skipped, so the last field's choice doesn't carry over. It is read as soon as the field is the active one (the open step after *active field*, `MainViewModel.FieldSession.cs`): read after the coverage, an opening that failed before it left the last field's choice in memory, and the close-save wrote it to this field (Sourcery on fork #195; `UTurnSkipKeptPerFieldTests`). Fork Extras › *U-turn skip kept per field* switched off: no file read or written, the choice in memory only, as official.
- The turn hands back to line guidance with 4 m of arc remaining (`EarlyCompletionLookahead`).
- While a turn is driven (`IsExecuting`) the pass shown is the one it lands on (`GpsPipelineService.TurnTargetPass`): the highlighted line, the tool's band, the guidelines and the pass label, as AgOpenGPS, which moves to the next pass when the turn starts (`CYouTurn.YouTurnTrigger`). The pass worked (`HowManyPathsAway`: the worked-pass mark, the snake order, a turn backed out of, #588) still moves on in `CompleteTurn`.
- A turn that loops (the next pass closer than twice the radius) is moved in to stay inside the turn line, as AgOpenGPS; when the headland is narrower than the loop is deep it leaves its pass inside the headland line, still working, and the status says "Headland too narrow for this U-turn" with how far before the line (`TurnStartInsideHeadlandLine`).
- Obstacles (inner boundaries) chosen as *U-turn* (`AtObstacle == Turn`) get a turn line of their own, the obstacle offset outward by `UTurnDistanceFromBoundary` (`YouTurnCreationService.Obstacles.cs`; the box round the obstacle grown by that distance when the outline cannot be grown, `GrownBox`), like AgOpenGPS with Drive thru = No, a hard one by the implement's reach (half its width, the sections' total `ActualToolWidth`, not the stored `Tool.Width`, plus its offset, `HardReach`) more, so the pass itself keeps the implement that distance from a wall or a ditch: the turn-area test returns -1 outside the outer turn line, 0 in the workable area, k inside obstacle turn line k. A turn at an obstacle has no simple fallback and is never "turned from here" when missed; a hard obstacle keeps the implement outside. *Drive through* obstacles are driven through. A planned turn is planned again when the obstacles change (`YouTurnCreationService.ObstacleStamp`: each one's choice, Hard and every corner, `BoundaryPolygon.OutlineStamp`), a manual turn that would cross a U-turn obstacle, or land within 20 m of one (`ExitReach`, as the automatic turn), is refused, as is the simple fallback (`FallbackResult`; `LeavesField` keeps it out of the obstacles themselves only), and with AutoSteer on, a U-turn obstacle within 10 m plus 2 s of travel ahead with no turn planned before it takes AutoSteer off with the alarm (`ObstacleAheadWithoutTurn`: a turn lost, missed or aborted there, or U-turn off); an obstacle changed under a turn being driven (another choice, Hard, added, moved), with the rest of the turn or the 20 m after it running into it, does the same (`ObstacleChangedUnderTurn`: a turn being driven is not planned again). A turn's 20 m of exit keep the tractor outside every turn line and the implement the safety margin off every hard fence (`ClearsTurnObstacles`). The generator seats its arc and slides it to the turn line by a test that also blocks the room round every Go around obstacle (`IsPointBlockedForTurn`), and an arc that slides on without touching the line (seated inside a bend, sliding along the bend's heading) is seated further back (`MoveTurnInsideTurnLine`'s bound), so a turn at an obstacle just past a tree the pass goes round is made before the tree, not 127 m away. A turn lands on a straight stretch of the next pass: one whose arc lands on a bend round a Go around obstacle is seated further back (`LandsOnBend`, 4 m steps), as is one whose legs or exit meet an obstacle, up to 60 m back (`MaxObstacleSetback`; the hard fence's own clearance keeps 30 m unless an obstacle seated it back first, and a turn seated more than 30 m back must still start ahead of the tractor). 30 m was the most, and a Go around tree 47 m from a hard fence beside the next pass left no turn at that end (a tester's field, the farm job harness: the job stopped there with 9.5 % sprayed). Seated back for an obstacle, the end of the pass before the turn is left to do, and the operator is told how much once, as a toast (`TurnPathResult.ObstacleSetback`, `YouTurnStateMachine.PassEndLeftMessage`: "U-turn made early to keep clear of Inner N: about M m of this pass is left to do at this end", the crop before the headland line along the pass, or before the obstacle the turn is made at when that comes first, `PassLeftAhead`, or with no headland the setback; in place of "Headland too narrow"; measured to the headland line through the obstacle, a turn 20 m before Inner 1 read "about 266 m", Couto da Ribeira, 27 Nov 2026). The notice is its own (`YouTurnEffects.PassEndNotice`), told only while that turn is still the one planned: a turn planned late is triggered in the same cycle. Tests: `TurnAtGoAroundBendTests` (`A_tree_near_the_end_of_the_next_pass_seats_the_turn_before_it`, `The_pass_left_before_an_obstacle_the_turn_is_made_at_ends_at_the_obstacle`). Fork only. **Judged where the arc lands** (fork only): a turn whose arc lands where the bend has not yet taken the next pass off the straight one (within 0.3 m of both the bent pass and the straight one) and whose smoothed path joins it there no tighter than half the turn radius (`LandsBeforeBend`, `JoinBendShare`, measured 4 m either side) is made where it is: its exit leg follows the bent pass round the tree, as the line is steered after the turn, its shape is judged with the bend's angle at its end (`endDeviation`), and the path from the landing on is held to the exit's rules along the bend (`ClearsTurnObstacles`' `exitAlong`), as is a turn whose exit leg ends on the straight stretch just before the bend (`BendJustPast`); the exit past any turn's end is looked at along the next pass as it is steered (`ExitLineFor`), not straight on into the tree. Judged by the end of its 20 m exit leg, a tree on the next pass 20 m before the turn line seated every turn onto it 8.5 m back and left 20 m of the pass to do, the headland strip included (a tester's field, Eucaliptal, 3 Dec 2026: a 3 m trailed drill, U-turn radius 8 m, four rows skipped); on the test field an 8 m front boom's turn was seated 8 to 37 m back for a tree 28 to 44 m before the turn line. After Sourcery's review (fork #472, 5 Dec 2026): the turn's own heading is added up only to where the arc lands (the bend after it is the pass's), a turn planned for a front implement is split there on the pivot's path (`PivotWhenToolIsAt`), the result says where (`TurnPathResult.ExitOnBendFrom`), and the exit past the path's end walks the bent pass from where the end lies on it and goes straight on past its end (`OnAlong`): held at the line's last point, the implement's sweep there pointed north and a tree 28 m before the turn line seated the turn 32 m back. Tests: `TurnLandsBeforeGoAroundBendTests`, `TurnAtGoAroundBendTests` (`A_tree_further_from_the_end_of_the_next_pass_lets_the_turn_land_before_its_bend`), each exit leg's headings and the exit's past its end held to the bent pass (`TurnExitHeadingTests`, `ExitLegHeadings`: a heading north there passed the tests of places, Sourcery on fork #518). In a turn a Go around obstacle gets a ditch's room (`GoAroundRoom`: half the track plus the larger of the Go around margin and the U-turn distance), the implement the U-turn distance off a hard one along the path and the safety margin while the rig settles on the next pass (8 m plus twice a trailed hitch). The entry leg before the arc is the pass itself, bent round its Go around obstacles with the Go around margin, and is not held to that room (`ClearsTurnObstacles`' `arcFrom`). A turn seated on a bend of its own pass (seated back from a hard fence near the end of a pass with a tree on it) starts at the bend's heading and lands on the next pass at that pass's heading (`ArcFromBend` in `YouTurnCreationService.GoAroundBend.cs`, `SagittaTurnGeometry.BuildToLine`: a counter-arc and the main arc, or, with the next pass further than two radii, an arc, a straight and a quarter circle), seated as far on as it fits; its shape is judged against 180° less the bend's angle to the pass, `LandsOnBend` is asked before the shape, and a turn on a bent pass that is still malformed is seated further back before it is refused. Built at the bend's heading, the arc ended up to 45° off the next pass and was refused as malformed: on a tester's field (a tree 33 m before a slanted hard fence, an 8 m front boom) every job stopped at its first turn with "U-turn blocked: implement would swing into a hard boundary". Near a hard fence a turn not built, or not of a U-turn's shape, now says "No U-turn fits inside the boundary at this end" (`TurnPathResult.NoTurnBuilt`), and the tractor at the turn line or past it "Too late for a U-turn at this end" (`TurnFailure.TooLate`); the swing message is the implement's clearance only. An obstacle added or moved onto the entry leg of a turn being driven (the bent pass, not held to a turn's room) stops it when the leg's pivot comes within what the bend keeps from it less its margin: half the implement and its offset, or half the track if wider (`EntryLegRunsInto`, `ObstacleDetour.KeepOutFor`). No crossing of the turn line ahead counts as too late only with the tractor within 3 m of it (`NoCrossingFailure`). The U-turn obstacle ahead of a turn (`ObstacleAhead`) is looked for once the pass has been in the workable area, as its end is: from outside the turn line at the start of a job it was not seen. Fork only. Tests: `TurnAtGoAroundBendTests`, `SagittaTurnToLineTests` (Models). New obstacles are Hard (`Boundary.AddNewObstacle`). An obstacle drawn on the map (*+ Polygon*, `RemoteAddObstacleFromMapPoints`; the Boundary menu's *Draw obstacle*, official #1083, goes through it too) is kept to the field (`ObstacleDrawing.InField`, a Clipper2 intersection): wet ground at the end of the passes is drawn round from beyond the fence, not along it inside, and each part inside is an obstacle of its own, but a sliver under a tenth of the largest part (caught where the outline is drawn close to a fence that bends in and out) is left out and said; an outline that crosses itself is each loop it encloses (non-zero); one wholly outside, or drawn with no outer boundary, is refused (a tester's field, 24 Nov 2026; official #624 too). A field whose obstacles had no choice in its file (AgOpenGPS, or saved before) says once on opening how many now get a U-turn.
- Obstacles chosen as *Go around* (`AtObstacle == GoRound`; a new circle's default) bend the pass round them (`ObstacleDetour`: the obstacle grown by half the implement plus the Safety margin, the offset limited to 45° and rounded to the Curve radius, both settings on the U-turn tab and in the tool profile). One `GoAroundPasses` singleton serves the pipeline (steering, display, light bar) and the U-turn planner (the current pass walked to the turn, the next pass the exit lands on), so a turn is never planned from a line the tractor does not drive; it pins the side of each obstacle while the tractor is beside it and over on that side, so a nudge or snap never rebuilds the bend across the tree (the pin is let go when the tractor gets to the other side, as a U-turn next to the tree does; once the obstacle is behind the tractor it holds the pass driven only, *A pin after its obstacle is passed* below). An obstacle with no room on the allowed side is promoted to a U-turn obstacle for that pass (toast "No room to go around Inner N on this pass: U-turn before it"); a turn keeps the tractor out of every Go around obstacle and the implement off a hard one; and with AutoSteer on, a Go around obstacle within 10 m plus 2 s straight ahead while the tractor is more than 1.5 m off the steered line takes AutoSteer off with the alarm. The margin is never under 0.3 m on a 6 m bend and more on a tighter one (`GoAroundPasses.MinMarginFor`), and the radius never under the tractor's minimum turning radius (`GoAroundPasses.Radius`), with a front implement h ahead never under √(r² + h²), the bend its pivot can keep the implement on (fork only: 5 m bends took a 4.5 m-ahead boom 1.35 m off the pass on a tester's field). A bend never moves the line more than two implement widths (never under 20 m) off the pass (`ObstacleDetour.MaxOffset`): a tree, or a row of trees, needing more is a U-turn obstacle for that pass. Design: `Plans/OBSTACLE_GO_AROUND_PLAN.md`; scenarios: `Tests/AgOpenWeb.Services.Tests/YouTurn/ObstacleScenarioTests.cs` (`GoAroundLegs`).
- A pass that leaves the turn area and comes back within `UTurnCrossGap` metres (U-turn settings, "Drive across a headland gap up to"; 0 = off), across the headland only (inside the boundary, outside the headland line and every obstacle not driven through, and never through an obstacle's turn area, which is turned at as without the setting), is not turned at the gap: `GapCrossingEnd` in `YouTurnCreationService` walks on past it in both crossing searches, the turn is planned at the far end and the pass is driven through the gap with the sections off by headland section control (a narrow tip of the field, a notch in its edge). The next pass is taken from abreast of the gap's end (`gapResumeIndex`), since abreast of the tractor it can be outside the field. Since official #850 the tractor's own pass is driven through any stretch outside the turn line that stays inside the fence, whatever this setting (`PassEnds.Find`, *One end of a pass* below), but never into a U-turn obstacle's turn area; the setting still decides for the next pass (`FindCurveOutTurnPoint`). A setting that is no length (not a number, infinite, negative) is 0 (every "longer than the setting" test is false for one that is not a number), and `config.set` takes only finite numbers for every setting (`D` in `RemoteServerWiring.Helpers.cs`; fork only).
- **One end of a pass** (`PassEnds.Find`): walking the pass from the tractor's point, the first point outside the turn line after the pass was inside, as AgOpenGPS (`CYouTurn.FindCurveTurnPoint`). The state machine's distance to the turn (`DistanceToHeadland`, measured along the pass, the pass and its end cached per pass: `DistanceToPassEnd`), the turn builder's arc start (`YouTurnCreationInput.TurnLineEndIndex`, set by `BuildCreationInput`), the retry with the turn line moved in and the fallback turn all use that end; the pass they walk is `YouTurnCreationService.PassForTurn` (the track offset, then extended). Not a straight ray along the heading (on a curve it left the field early on the outside of a bend, J10) and not the crossing driven in over at the start of a job. A stretch outside the turn line that stays inside the fence, the pass back inside the turn line after it, is driven through, not turned at: the end of a pass is the turn-line crossing that the fence's crossing follows (J19: pass -18 runs along a slanted edge 1.2–2.1 m inside the fence for 26 m with 180 m of field beyond; turned there, it landed 11 m short of the next pass's end and the job stopped; AgOpenGPS turns at the first point outside the turn line). The turn line is a margin for turning, not for driving along an edge. The next pass's end is found the same way (`FindCurveOutTurnPoint`, `PassEnds.IsDrivenThrough`, `YouTurnCreationInput.IsPointDrivenThrough`): taken to end at the first point outside the turn line, walking from abreast of the tractor, it "ended" where it runs past a bulge of the fence nearer than the U-turn distance, and the wide turn ran along the turn line all the way back to it (Tapada da Casa with an 8 m front boom, radius 5.4 m, 6.3 m from the boundary, one row skipped: 300 m round a corner, refused as malformed at pass -8 with 88.6 % sprayed; 94.3 % with both fixes and no turn refused; on a soft boundary the 200 m turn was driven). Test: `WideTurnNextPassEndTests`. Fork only. In this fork the turn line of a U-turn obstacle is never driven through that way: a point inside it is an end, as at the fence (fork only). Beside a hard fence the stretch is driven through only where the rig fits (`PassEnds.RigFits`, asked for each piece of the stretch, from the last point inside the turn line before it to the first one after it: the band from as far as the rig reaches on the left of the pass to as far as it reaches on the right, `PassEnds.RigSides`, lies inside the fence, its two edges and the bar across each end; on each side the further of the implement, half its width less the 0.5 m the hard fence guard lets an end go over a fence round its own line, and the tractor's wheels, half the track round the tractor's line, with the implement's offset between the two lines: the pass walked is the tool's own line where the end is watched and the tractor's where a turn is planned. A 6 m implement offset 3 m right with a 1.9 m track reaches 5.5 m right and 0.95 m left of the tractor's line; one band of the offset plus the half on both sides, as before, ended a pass early beside a tip of the fence on the side the implement is not, Chris's follow-up on official #996); where it does not, the pass ends, as where it leaves the fence, and the next pass of a turn is asked the same, walked against the way it will be driven, so its sides change places (`YouTurnCreationInput.RigFitsBetween`, `RigReach.Mirrored`). On a tester's field (Tapada da Casa, a 3 m no-till drill, 27 Nov 2026) pass 2 runs 0.7 m from the tip of a bay of the fence, 60 m from its north end and 500 m from its south end: its line stays inside, so it was driven through, and the hard fence guard took AutoSteer off 2 s before the tip, where the drill's end would be 0.8 m over the fence; every job with the drill ended on that pass (the farm job harness). A soft fence is judged by the pass's line alone, as before, and so is a stretch inside the turn line (an implement wider than twice the U-turn distance from boundary beside a spike: the guard's). Tests: `PassEndRigFitsTests`, `PassEndAtFenceTipPipelineTests`. Fork only. When no real turn fits, the simple fallback (a semicircle) is seated back along the pass until it keeps `UTurnDistanceFromBoundary` from the fence: to the headland crossing and up to 30 m into the field past it, starting ahead of the tractor (`SimpleFallback`, fork only: renatorgr/AgOpenWeb#130, #135). Only on a straight pass: the fallback runs straight from the tractor, so on a curve it is seated nowhere (as official) and built again as the tractor comes closer; seated to fit 190 m away on a boundary curve, it was never joined and the missed turn was made "from here". It is then used only if every point of it stays in the field, outside obstacles a turn may not drive through (`LeavesField`, #698); otherwise no turn, the creation-failed sound and "No U-turn fits inside the boundary at this end - take over manually". A hard boundary refuses a turn that would start under or behind the tractor.
- A turn tried again with the turn lines moved in (the implement over a hard fence, a landing on a bend, an obstacle in its legs: `CreateTurnPath`'s setback loop, which moves the whole fence in) is seated back from the end of the pass the first try found: walking back from that end, at the moved line's crossing nearest to it (`YouTurnCreationInput.TurnLineEndIndex`, `TurnLineEndOnRetry`; not after a gap crossed). Moved in, the fence's turn line also crossed the pass where the fence bulges in beside it, and the first crossing ahead was taken: on Tapada da Casa an 8 m front boom near the north fence moved the line in 5 m and the turn was made 260 m early, beside the east bulge, landing on the next pass inside its crop and leaving a strip of it unsprayed. Test: `TurnSetbackStaysAtEndTests`. Official since #828; not after a gap crossed is fork only.
- A try with the turn lines moved in that builds no turn is made again **along the pass** (`PassSeatWall`; fork only). The lines moved in are the side fences' too, so on a pass nearer a side fence than the U-turn distance plus the setback the moved line took the whole pass: "Pass N does not leave the turn area ahead of the tractor", no crossing, and as the tractor's own point was outside the moved line the operator read "Too late for a U-turn at this end" with the end 40 m ahead (a tester's fields, the farm job harness started mid-field, 28 Nov 2026: Eucaliptal, a pass 10 m from the side fence, the turn seated back 12 m for an obstacle on the passes it lands on; Quinta Torta, a pass beside the east fence, the boom's clearance asking 12.9 m). The pass the turn lands on was taken the same way where that one runs beside a side fence (4 m from it, a 6 m implement, 1 m from boundary: moved in the 3.2 m the implement's clearance from the end fence asked, the line was past it): "No U-turn fits inside the boundary at this end". The same setback is then tried with every turn line where it is and the turn area cut off at a line square to the pass, the setback before the end the first try found (the wall: `PassSeatWall.At`, `Cut` with Clipper2, the ring's headings along the wall `HeadingsAlongWall`), and the tries after it go on along the pass: the obstacles keep their own turn lines, the obstacle the turn is made at is the first try's, and every check a turn is held to is the same. Only where the wall still stands ahead of the tractor, otherwise as before (a tractor at the turn line still reads "Too late"); a try that builds a turn with the lines moved in is as before too. On the stretch of the pass that starts at the tractor's nearest point the wall is judged by where the tractor is, 2 m ahead of it at least (a curve drawn by taps has a point every 20 m, and that stretch is most of the way to its end). Where the pass is outside the turn line at the wall (a stretch driven through) the wall is tried half a metre further back, asked of the first try's turn area with nothing built. Along the pass with no turn, the reason is what seated it back (`RefusedSeatedBack`: an obstacle, "No room for a U-turn before the obstacle"; the implement's clearance, "U-turn blocked"), and a turn an obstacle seated back that would start behind the tractor beside a hard fence is told as the obstacle. A fence beside the pass is as near the implement wherever the wall stands: a try along the pass that leaves the implement no nearer to clear than the one before is the last (`wallIntrusion`; each try is a turn built, inside the GPS cycle; with two more tries allowed, no turn was found at any end of the 20 jobs below where this stopped them, the implement as far inside the margin on every try or further in). The farm job harness on the tester's fields, started mid-field (28 Nov 2026, 20 jobs with the fix beside the same jobs without): on Eucaliptal the Maxxum's boom job, stopped at 80.9 % sprayed by "Too late" 40 m before the end, runs to its end (85.4 %), and the Puma's drill job goes on from 90.7 to 92.7 % sown, the snake turning onto its own next pass where it took the one after (the turn onto its own was not built); four jobs stop where they did and say why (Quinta Torta: the boom's clearance from a fence beside the pass, the same on every try; Casa: an obstacle in the turn's exit at every seat up to 60 m back) where they said "Too late" or "No U-turn fits"; the other 14 are the same to the last turn. Tests: `TurnSeatedBackBesideFenceTests`; `LineEntryPipelineTests`' line along the headland runs 9.5 m inside the fence with U-turns on (`BandTrackWithoutUTurn`: at 10 m the U-turn onto the pass beside it is now made).
- **Moved in, the line of an obstacle beside the tractor does not move out with them** (fork only). The setback loop
  moves every U-turn obstacle's turn line out by the setback too (`TurnObstacles`' `grownBy`), so the line of an
  obstacle beside the pass took in the pass and the tractor: met first on that try (`ObstacleAhead`), it was named as
  the obstacle the turn is made at, and the obstacle the pass runs into was held to its whole turn area instead of the
  arc's tolerance (`ClearsTurnObstacles`' `turnedAt`). The turn, laid along that obstacle's line, was refused and seated
  back 4 m more on every try, each moving the line out again: made 40 m back for a bend that asked 12 m, refused as
  starting behind the tractor, or told "before" the obstacle beside the pass with the end of the pass left to do
  measured to the headland (Quinta Torta's pass 8: "about 318 m of this pass is left to do", 48 m with the fix). Now a line that would take in the tractor once moved out stays where it is (`notGrown`,
  `BuildCreationInput`), the obstacle the turn is made at is the one the first try met (`obstacleAtEnd`), and its line
  always moves. Moving only that one obstacle's line was tried and dropped: the others' lines moving out is what seats a
  turn clear of an obstacle in its legs, and on Casa the boom's job fell from 45.6 to 25 %. The farm job harness on
  29 Nov 2026 (whole jobs, the tester's boom and drill settings typed): Quinta Torta, the obstacle test field, boom 31.2 to
  43.9 %, Casa boom 45.6 to 47.2 %, the other 12 jobs the same within 0.3 %. Tests: `TurnSeatedBackBesideFenceTests`
  (`A_turn_seated_back_at_the_fence_is_not_told_as_one_at_an_obstacle_beside_the_pass`,
  `A_turn_seated_back_before_an_obstacle_is_told_as_the_one_the_pass_runs_into`).
- **Moved in, a turn walked far back along the pass is seated along it instead** (fork only). With the turn lines moved
  in, every U-turn obstacle's line moves out by the setback (the bullet above), and one beside the *next* pass takes in a
  long stretch of it: the generator's arc walk (the sagitta's `stopIfWayOut`, the wide turn's run along the turn line)
  slid the turn back along the pass until it fitted, where it could meet another obstacle's line moved out. On a random
  farm job (X5: Casa, the Maxxum's 8 m front boom, radius 8 m, 29 Nov 2026) a turn seated back 16 m for a tree on the
  next pass was made 90 m before the end of the pass. A try with the lines moved in for an obstacle (`obstacleSetback`)
  whose turn leaves the pass further back than the first try's by more than the setback, two radii and 4 m
  (`ArcBackFromEnd`, `SlidAllowance`) is not taken: the same setback is tried along the pass instead (`PassSeatWall`,
  every line where it is). Along the pass with no turn, the turn with the lines moved in is planned on from that try
  (`SlidTry`, the loop's state there; the tries before it are not made again): never no turn where there was one (a simple
  fallback found along the pass is kept when that turn has no path, `AfterResume`; only the pivot's own plan makes
  that fallback, `MakesSimpleFallback`: a turn planned for the implement that is not made goes on to the pivot's, and
  its fallback kept would stand in for a pivot's turn refused on purpose; how far back a turn leaves the pass is
  measured on the pass's stretch, `AlongPassTo`, not at its nearest point, which was out by up to half a stretch). A
  setback for the implement's clearance alone is left as it was: the fence beside the pass is as near along it, and those
  tries were turns built for nothing. Dropped: going along the pass for good (the boom's first turn on Couto da Ribeira
  found none there, the job fell from 87.7 to 0.5 %), and stopping along the pass at the setback the slid turn came to
  (Eucaliptal lost its gain: a turn seated 32 m back along the pass left 16 m of the pass to do, the slid one 25 m). X5
  still ends where it did: along the pass two real obstacles block every turn up to 57 m back. The farm job harness (16
  whole jobs and 8 random ones, the tester's settings typed, against the same jobs without): Eucaliptal boom 92.2 to 92.7 %
  and 92.5 to 92.8 %, the Maxxum's job running to its end; Casa boom 47.2 to 48.3 %; Casa drill (Maxxum) 14.7 to 15.0 %;
  Couto drill (Puma) 79.4 to 79.5 %; X3 (Casa, a drill) 17.9 to 23.6 %; the rest the same, nothing new outside the field or
  in an obstacle. The cost: a planning call near obstacles builds more turns (the longest in a job's last 2000 log lines
  0.2-0.4 s to 0.3-0.8 s in the cloud). Tests: `TurnSeatedBackBesideFenceTests`
  (`A_turn_is_not_walked_back_past_an_obstacle_beside_the_next_pass`).
- The next pass must have room at this end: at least 20 m of it inside the cultivated area back from the end ahead (`IsPathLandable` / `LandingLength`), not just any piece of it inside the field; otherwise no turn, and the operator is told why and takes over at the end of the pass: "No U-turn onto the next pass: only 15 m of it at this end, 20 m needed", or, when the next pass runs on but nearer the fence than the U-turn distance after a short piece, "16 m in, it runs 1.0 m from the boundary, 2.0 m needed" (#712; `YouTurnPathingService.NoLandingMessage`; J9 and J18 on Olival, where no tractor fits between the pass and the fence). A curve with points far apart (drawn by taps: a point every tenth of the way between two taps, 20 m with taps 200 m apart) is walked a metre at a time in these tests (`YouTurnPathingService.WalkedPass`: the landing, the gap ahead, the length inside the area); asked at its points only, a pass with 22 m at this end and one point in them had no landing. Fork only. "End of field reached" is said only when no pass is left in the field. With skip worked passes the snake keeps its own message with the passes still to do (`SnakeNoRoomMessage`, fork only). In this fork, when no pass has room but the current pass goes on inside the field past the headland ahead (a corner the headland clips off it, a gap), there is no turn and AutoSteer drives on across it: "No room to turn at this headland - driving on across it" (`GapAhead` / `DrivesOnAcrossGap`, renatorgr/AgOpenWeb#129; upstream left it out until after the v1.0 freeze). The pass must run on at least 10 m inside past the gap (`MinRunAfterGap`): a sliver or spike of the headland line is not more field. Never across where the rig does not fit beside a hard fence (`GapAhead`'s `rigFits`, the test the end of the pass is found with, `PassEnds.RigFits`; asked for each metre across and for the 10 m after, on the pass as nudged, `guidance.NudgeOffset`, the pass its end was found on): the gap looked at the pass's line alone, so with no pass with room at the end by the tip of a bay it "drove on across" to the tip, and the hard fence guard took AutoSteer off there. Such an end with no turn is an end of the pass like any other: the no-room message, and AutoSteer off a metre into the headland ("end of the pass and no U-turn here", `PassLeavesFieldAhead`'s `rigFits` from `EndOfPassWithoutTurn`), with room to turn by hand. On Tapada da Casa (the 3 m no-till drill, the night of 27 Nov 2026, the first with the rig test) both drill jobs still ended on pass 2, at 37 % sown: landed on its 60 m north piece with every pass beside it done, "No room to turn at this headland - driving on across it", and the guard 14 s later. Tests: `GapPastFenceTipTests`, `NoDriveOnPastFenceTipPipelineTests`.
- **The next pass must not end again just after the landing** (fork only). The landing test above measures the next
  pass's crop from the end at this end, so beside a hard fence a turn could land in a pocket of the next pass, a few
  metres before a bump of the fence the implement does not fit past (where the pass ends, `PassEnds.RigFits`): the
  turn at that end was refused ("would start 3.4 m behind the tractor") and AutoSteer went off 0.06 s after the
  hand-back (the farm job harness on a tester's field, 1 Dec 2026, an 8 m front boom in the normal skip mode: the
  job stopped at 4.6 %). A turn built is now walked on along the pass it lands on, the way it is driven after the
  turn, to that pass's next end (`YouTurnStateMachine.RunAfterLanding`, `PassEnds.Find` with the rig test of a hard
  fence); less than the landing length (`MinLandingLength`, 20 m) there and the turn is not made
  (`TurnPathResult.PassEndsAfterLanding`): "No U-turn onto the next pass: it ends again 19 m after the turn, with no
  room for the next one - take over manually" (`PassEndsAfterLandingMessage`), at the end of the pass the tractor is
  on. In `BuildTurnPath`, so the snake (*Ignore worked tracks*) goes on to another pass still to do. Beside a hard
  fence only: a soft one lets a turn land near the end of a short pass in a corner, as before (`WideTurnOnGraemesFieldTests`). Tests: `TurnLandsInPocketPipelineTests`.
- Skip worked passes (the snake order): the order skips the rows the operator chose, as the other two modes (`SwathOrderingService.SkipAndFillFrom`, a step of the rows plus one, at least 2): the passes fall into lanes of every step-th pass, and the tractor's lane is worked from its pass to one end, each other lane end to end, out and back (at each end the lane whose first pass is nearest), then the rest of the tractor's lane; with 1 row it is the snake as before (0, 2, 4, 6, 8, 7, 5, 3, 1, turned to start on the tractor's pass). It was that snake whatever the count, so the row button did nothing in this mode and every tap planned the same turn again (a tester's field, 25 Nov 2026). Test: `SnakeSkipRowsTests`. Fork only. When the order's next pass has no room at this end, or its turn does not build, the turn goes onto the nearest pass still to do that has room, first on the side the order is going, then on the other side (one turn built per side; a pass at least the skip away before a nearer one; none further than twice the skip's step, else "N passes still to do, but no room on the next pass at this end" (`YouTurnStateMachine.SnakeNoRoomMessage`; "End of field reached" was read as the field done with 23 passes left; fork only) and the operator decides), never against the side the operator picked with the U-turn arrow, whichever way the order goes and when the end is tried again 1.5 s later (`TriedJustNow` gives the arrow back from `YouTurnWorkingState.HeldDirectionLeft`, in every mode; an arrow pointing the order's way was forgotten and the turn went to the other side, and in the normal mode the retry turned the default way; official #888, Chris's review) (`TurnOntoNearestOpenPass`; AgOpenGPS's `GetNextNotWorkedTrack` only steps outward on the turn's side past worked tracks, so the other side, passes nearer than the skip and the room and build checks are ours); the order is planned again from where it lands. After a turn the U-turn arrow sent to the other side (off the order), the order planned again goes on the way that turn went (`YouTurnWorkingState.SnakeOrderWay`, set on landing, used once; `SwathOrderingService.SkipAndFillFrom`'s `way`): planned the way with the shorter moves across the field, from the pass landed on it went back towards the side just turned away from, and the arrow had to be pressed at every end (a tester's field, Eucaliptal, 3 Dec 2026, four rows skipped: from 32L onto 25L, then back towards 30L). After Sourcery's review (fork #474, 5 Dec 2026): a turn counts as the arrow's only when it went to the arrow's side (`TurnStartsOnArrowSide`: an arrow refused leaves the planned turn), a pass landed on past the end of the range goes on from that end into the field, and the view model's copy of the turn (`YouTurnState`) keeps both only for the shape the two share (`YouTurnWorkingStateTests`), never given their values. Tests: `DirectionSwapTests` (`Snake_AfterASwappedTurn_TheNextTurnsGoOnTheWayTheArrowSentIt`, the turn started through the state machine; `Snake_AnArrowRefused_LeavesATurnThatIsNotTheArrows`, and landed off the order it sets no way, `Snake_AnArrowRefused_ThatLandsOffTheOrder_SetsNoWayForTheNextOrder`, Sourcery on fork #519), `SnakeSkipRowsTests` (`AWayAskedFor_...`). Fork only. The same nearest pass is tried first when the order's next pass still to do is further than twice the skip's step (`MaxFallbackStep`; the passes in between worked before), from any pass nearer than the order's, either side: the turn went from 17R to 7R along the headland, 80 m, with 16R and 14R open beside the tractor (a tester's field, simulator), and on 21R, with the order's 8R 13 passes over, 15R six over was never looked at and the turn onto 8R did not build, so there was no turn; with none of them taking a turn, the order's pass is turned onto as before. Fork only. With the operator's headland on and the sections off in it (`Tool.IsHeadlandSectionControl`), a pass the snake turns onto (the order's or a nearest one) must also have that room in the crop, inside the headland line (`SnakeLandable`; the U-turn arrow's swap too, official #887): the turn line is the fence moved in by the U-turn distance, so a pass lying in the headland band had room there and nothing to work, and unpainted it was still to do (a tester's field, simulator: 13L, 12 m of crop, and 15L, none, in a corner of the headland, before 12L). The order and its worked-pass test are then made for the crop too (`SnakeArea`): a pass lying only in the band is not in the order, since unpainted until the headland is worked it stayed "to do" for ever, and next in the order it hid the passes still to do beyond it ("End of field reached" with a pass 13 over left). Fork only. An end where no turn was made is remembered (`_failedEnd`) and tried again every 1.5 s (AgOpenGPS's wait before it builds again, `makeUTurnCounter`), silently, the operator having been told once, and at once when the pass, the direction of travel, the nudge, the order, the field or headland, the skip, the U-turn arrow or a turn setting changes. The normal and alternative modes remember such an end the same way (`TriedJustNow`, the field's stamp also counting the fence made hard or soft and the obstacles, the key the mode, the gap to drive across, the Go around settings and the track width; fork only): rebuilt on every cycle, a turn that could not be made (the tractor parked with AutoSteer on) filled a bug report's 2000 log lines in 13 s. It is forgotten when a turn is planned or driven, or after 1.5 s of not looking for one (off the line, out of the creation window); a shorter spell keeps it, so a heading flickering at the edge of the 20° the turn is looked for within does not build it every other cycle. Test: `FailedEndRetryTests`. The 1.5 s are 15 GPS cycles times the simulator's time-lapse (`TickContext.TimeLapse`), and the tractor must also have gone on a tenth of the way to the end, 2 m at least (`RetryAfterMoving`): turns are looked for from 2 km before the end, a try where none fits beside obstacles took 0.33 s on the mini PC, and tried every 15 cycles from 300 m out the simulator's 10x ran at 2.6x (Couto da Ribeira, 24 Nov 2026); parked, it is not tried again. What a try again writes in the log is held (`YouTurnLog`, the planner's three loggers) and left out when it makes no turn again, one line saying so ("Tried the end again 31 m on: still no turn"): each try wrote 140 lines, and the dump reached back 11 s. The zone line near an end with no turn is written when it changes or every 10 m. Fork only. The order is also planned again when the headland line or the outer boundary changes (`SnakeFieldStamp`: every point of each to the centimetre; four points of each were read, and a corner moved elsewhere kept the old order), and forgotten with what was found about each pass when the line moves or the passes are laid at another spacing (`ForgetPassStatus`: Reference Line Nudge, an end trimmed, the implement's width or the overlap changed; a turn planned but not yet driven is planned again; the moved line's pass N is another strip, and the old answers turned the snake past clean passes on Tapada da Casa). With the passes where they were but the implement reaching further to one side or less far (its offset changed, or its width and the overlap by the same amount: `YouTurnCreationService.HardReach`), only the turn planned but not yet driven is planned again: it was kept clear of a hard fence or a hard obstacle by the old reach. In the headland the snake looks for its next turn only heading out of the field (no cultivated ground ahead on the pass): a turn that ends in the headland leaves the tractor facing the field on its new pass, which is not the end of that pass. Fork only: a pass worked on the whole (half covered, `IsPassWorked`) is still to do at the end ahead when less than half of its 20 m inside the cultivated area next to that end is covered (`YouTurnPathingService.IsPassOpenAtThisEnd`, asked in `WorkedPasses` when a turn is planned, once per end): on a tester's field a pass 71 % covered, with its last 100 m at that end left, was turned past. Such a pass is turned onto only when the turn built gets to what is left: at least 5 m of unworked crop along the turn's last 20 m and 20 m on past it (`YouTurnPathingService.TurnReachesUnworkedGround`); otherwise the turn is dropped and the pass counts worked at this end (`TurnMissesOpenEnd`). A turn lands abreast of where it leaves the tractor's pass, and the next pass's end can lie beyond that (a slanting headland, a turn seated back from a fence or a tree): on a tester's field the turn from 1L onto 2R, seated back 12.5 m, drove the whole of 2R a second time and its end stayed as it was. Fork only: with the job's map, worked means the map (half covered), never `Track.WorkedPaths`, which a section on anywhere along the pass sets (the mark is used only with no map); and a pass still to do on the whole is worked at the end ahead when the piece a turn there lands on (from that end back until the pass leaves the cultivated area) is at least half covered (`IsPieceDoneAtThisEnd`): a bay cuts the pass and its short piece is done. On Baetas (official #815, the job harness) the short pieces below a bay marked their passes worked and the main pieces were never turned onto, "End of field reached" with 53 % undone; a pass with no bay is one piece, so one done only at this end is still turned onto here. A manual U-turn with *Ignore worked tracks* steps over the passes the same map test calls worked (`WorkedPasses` into `ComputeNextTrack`), not the mark: it stepped over a pass with only a short piece done. Fork only. A turn the snake builds that lands where a turn landed before in the job (the same pass, going the same way, its end within 30 m) on ground already worked (`TurnReachesUnworkedGround`) is not made, and that pass counts worked at this end (`TurnRepeatsLanding`, the last 8 landings, forgotten with the track, a moved line or another field): those tests judge a pass from its end to the headland line, through an obstacle the pass turns at, so a pass whose piece before the obstacle was done still looked to do, and the beta robot's snake went back and forth between two passes for the rest of the job (simulator: 280 turns between 4R and 6R, 689 between 8R and 10R). Ground left unpainted (sections off) is turned onto again, but not a third time in a row on the same unworked ground: each landing keeps where the unworked crop the turn reached lies (`YouTurnPathingService.UnworkedPointsReached`, a point a metre), and after two landings there with not a point of it worked between and no other unworked ground reached (5 m more than 2 m from it: `FruitlessLandingsAllowed`, `NoneOfItWorked`, judged point by point, not by the metres left) the pass counts worked at this end; the landings are forgotten when the outer boundary, the obstacles or the line where the crop ends change (`ForgetLandingsOfAnotherField`). The turn at the far end of a short piece, made early for an obstacle, left the same 15 m unworked each time, a turn onto the piece always reached it, and the farm job harness's snake made 1080 turns between two passes (Casa, the front boom, 27 Nov 2026). Test: `SnakeRepeatLandingTests`. Fork only. These end tests (`IsPassOpenAtThisEnd`, `IsPieceDoneAtThisEnd`, `YouTurnPathingService.EndStretch`; a curve with long bare stretches, drawn with a few taps, is walked a metre at a time) cut a pass at a U-turn obstacle's turn line as at the headland line (`TurnObstacleCuts`: the obstacle grown by the distance from boundary, and the implement's reach for a hard one), so the piece between an obstacle and the headland is judged on its own: judged through the obstacle, six such pieces done looked to do at both ends, and the beta robot's snake turned round them for the rest of the job (simulator, about 150 turns, landings more than 30 m apart). Test: `SnakeObstaclePieceTests`. Fork only. With the operator's headland on, a snake turn at the field's edge (not at an obstacle) that drives more than 10 m over the crop of the passes between the two it joins (inside the headland line, more than a pass from both: `YouTurnPathingService.CropCrossed`, `MaxCropCrossed`) is not made (`TurnCrossesCrop`): the next pass still to do is looked at, else the no-room message and the operator turns by hand. The omega, square to the passes and touching the turn line at one point, runs into the crop where the turn line bends away beside it: out of a pocket under a spike of the fence, onto a pass 13 over (the wide turn did not build, that pass meeting a U-turn obstacle's turn line first), it crossed 40-57 m of worked crop and landed in the middle of the pass (the beta robot, simulator). Test: `SnakeTurnAcrossCropTests`. Fork only. Nor is a snake turn made that ends on a piece of a pass with no crop to drive to (`TurnLandsOffTheCrop`: driven on from the turn's last point, the pass leaves the fence before it comes into the area the snake works, `YouTurnPathingService.LandingLength`'s `landsAt`): the room on a pass is asked before its turn is built, where a turn of that step is taken to land, and for a step of more than twice the radius that is where a wide turn lands, on the next pass's first piece ahead of the tractor; a wide turn of no U-turn's shape is replaced by the omega, which lands abreast of the end, where nobody had asked. On Couto da Ribeira (the farm job harness and the cloud, 28 Nov 2026) passes 15 to 21 run on through a neck 21 m wide into the plot west of the path, which the headland line (one ring) leaves out, and the passes beside them have a second piece there, cut off from their first by ground outside the fence: at the plot's end of pass 21 the snake turned onto pass 25, the omega landed on its piece in the plot, and the job ended there with 18 % sown (37 % with the Maxxum, from 19 onto 23). The next pass still to do is looked at instead, as for a turn across the crop. Test: `SnakeTurnLandsOffCropTests`. Fork only. Nor is a snake turn made onto a pass still to do whose piece there is worked (`TurnLandsOnWorkedPiece`): from where the turn built ends to where the tractor would next turn on that pass (`YouTurnPathingService.PieceAheadOfTurn`, a metre at a time along the pass as it is steered after the turn, its run-on past each end with it, `YouTurnCreationService.LastDestinationPass`: to the fence, a U-turn obstacle's turn line, or the same line before a Go around obstacle with no room to go round on that pass, the crop from there to the obstacle left out, `PieceCover.Setback`) at least half of the crop is covered, as on a pass worked on the whole, and so are the 20 m where the turn lands, as far as the pass stays in the crop (`PieceCover.IsWorked`, `IsOpenAtLanding`), or the turn lands with no crop ahead but what lies before that obstacle; the pass counts worked at this end and the next one still to do is looked at. The crop is the end tests' (`TickContext.WorkEndLine`). It is `IsPieceDoneAtThisEnd`'s rule asked of the turn as built: that test judges a pass from its end at the headland and cuts it only at the obstacles chosen as U-turn, and `TurnRepeatsLanding` keeps the last 8 landings. On Couto da Ribeira (the farm job harness in the cloud, 28 Nov 2026, the job going on past the plot with the fix above) the ditch, a Go around obstacle 166 m long across the passes, leaves 40 to 60 m of crop before the north headland: with that piece sown and each pass's 300 m south of the ditch still to do, every turn from inside it landed inside it, and going round ten passes the same landing came back after nine others: 988 turns until the time ran out, 44.5 % sown (126 turns and 92 % with the rule). With every pass of the order worked at this end but crop left elsewhere, the snake says "N passes still to do, but no room on the next pass at this end" (`PassesWithCropLeft`, `YouTurnPathingService.HasCropLeft`), not "Field complete — all tracks worked", which was also said with a pass's piece beyond a bay still to do. Test: `SnakeWorkedPieceTests`. Fork only.
- **The snake's search in a live cycle** (fork only): the snake builds a turn onto each pass it tries (the order's, the nearest still to do on each side, the next one when a turn is dropped), inside the GPS cycle and before the cycle steers. Near obstacles and a hard fence a build took 0.1 to 0.5 s on a tester's Surface Pro 4 and one search built eight: cycles of 1.0 to 1.24 s took AutoSteer off with "no GPS/guidance update for over 1 s" (#169) four times in 16 minutes (Couto da Ribeira, 23 Nov 2026). A live cycle (`GpsPipelineService.ProcessCycle`'s `live`: a receiver, or the simulator at 1x) gives the search `YouTurnStateMachine.LiveCyclePlanningBudget` (250 ms, `TickContext.PlanningBudget`): once it has built one turn and used that time it stops before the next build and goes on in the next cycle where it stopped (`StartSearch`, `GoOnNextCycle`; the passes built onto give the same answer, `_searchNotBuilt`, `_searchCrossesCrop`), nothing said or sounded and no next line drawn until it ends. A search not gone on with in the very next cycle starts again. A GPS cycle with no U-turn tick (AutoSteer off, U-turns off, no line, a way onto a pass driven) is a cycle too (`UTurnStep` calls `YouTurnStateMachine.CycleWithoutTick`): counted by the tick alone, a search stopped before AutoSteer went off went on with what it had found when it came on again, wherever the tractor had been driven since (Sourcery on fork #324). Tests' synchronous cycles and the time-lapse have no budget: the whole search in one call, as before (`GpsPipelineService.LastCyclePlanningBudget`, `LiveCyclePlanningBudgetTests`). Test: `SnakeSearchOverCyclesTests` (a gap after each cycle of a search, AutoSteer off between two, the U-turn arrow kept over cycles).
  **One build over cycles too** (1 Dec 2026): one build is many tries (a front implement's centre, then the pivot, each
  seated back a few metres at a time, along the pass, the teardrop), and the first turn after AutoSteer went on at Couto
  da Ribeira's 28R before Inner 1 (the Puma's 8 m front boom planned for, the snake) took 1.7 s in one cycle in the cloud
  (0.9 s for the boom, 0.8 s for the pivot): AutoSteer off with #169's message. A build is a list of steps
  (`YouTurnCreationService.StartTurnBuild`, `TurnBuild`, `YouTurnCreationService.Build.cs`: the planner's methods are
  iterators that yield between two tries, the last item the result), run by `TurnBuild.RunUntil(deadline)`: at least one
  try, then it stops between two tries once the deadline has passed. The service's working fields of a build (the input,
  the destination passes and their ends, the failure, the slid try, the teardrop's turning) are put aside while it is
  stopped (`Scratch`), so another build can run between its tries. `CreateTurnPath` is `RunToEnd()`, the same turn. The
  state machine's `BuildTurnPath` runs it to the search's deadline (`BuildDeadline`) and keeps a stopped build
  (`_pendingBuild`, for the search's end, the pass aimed at, the side and the offset), gone on with in the very next cycle
  when the search comes to the same turn, else dropped; a stopped build is `Search.OutOfTime` for the snake. The normal and
  alternative modes search too (`StartSearch` with their one build), and no failed end is remembered while a build goes on.
  A turn is built from where the tractor was when its build started; one whose arc is behind the tractor by the time it is
  taken is turned from here or said missed, as any. **The first time is slow**: .NET compiles code when it first runs and
  again, quicker, once it is used a lot, and that turn took 1.88 s cold and 0.36 s in the same app a second time (its
  omega try along the pass 0.48 s and 0.14 s). `YouTurnWarmUp` (started once per process by `WebBackend.StartServices`, a
  background thread below normal priority, its own configuration store, services and fields, the planner's log nowhere)
  plans sixteen turns twice at start: the Sagitta turn for the front boom and for the pivot, the K-turn and the keyhole,
  each in the snake and the normal mode by a side fence, before an obstacle (two rows skipped: a wide turn, whatever the
  style but the K-turn) and onto the pass beside (each style's own shape, the boom's own plan). After Sourcery's review
  (fork #415, 3 Dec 2026): its start never throws (a thread that cannot be made is a line in the log), a turn that throws
  is said in the app's log and the next one is planned, and one line says how many turns it planned and how long it took
  (`[YouTurn] Warm-up: 32 turns planned in 0.7 s`: both rounds). After Sourcery's review of #470 (5 Dec 2026): nothing leaves its
  thread (`RunGuarded`: an exception left on a thread ends the process), a rig that cannot be set up is left out as a
  turn that throws, the app's log is written best-effort, a thread that could not be started is tried again at the next
  backend start, and its test holds each style to its own shape (the K-turn's 2.2 rad, the keyhole not the Sagitta); its
  tests name every turn made, the 16 of a round and the 12 with the 4 before the obstacle throwing, and throw past `Run`
  into the guard (`RunGuarded` takes its body; Sourcery on fork #517). It does not hold the start up: the first turn is looked for well after
  the start (a field opened, AutoSteer on, the end of a pass near), and a cold build still stops between its tries (the
  longest cycle on 28R without the warm-up, 0.58 s). On 28R from a fresh start (the cloud, 1 Dec 2026): before, one cycle of 1.76 s and AutoSteer off;
  with the build over cycles, the longest 0.58 s and the turn planned 3.6 s after AutoSteer went on; with the warm-up too,
  0.35 s and 1.3 s (teardrop on: 0.35 s, 2.3 s). Tests: `TurnBuildStepsTests` (a build stopped after every try, with other
  builds between its tries, makes the turn it makes in one call; over cycles in the state machine), `SnakeSearchOverCyclesTests`,
  `YouTurnWarmUpTests`.
- The end of a pass at a hard outer boundary with no turn planned or driven there ("End of field reached", no turn that fits, U-turns off): as the pivot gets 1 m into the headland from the cultivated area (`HeadlandEntryCheckAfter`), on the line and heading out (the pass leaves the outer boundary within 300 m with no 10 m of field on it first, `YouTurnPathingService.PassLeavesFieldAhead`), AutoSteer goes off with the alarm, "AutoSteer off: end of the pass and no U-turn here. Turn by hand." (`YouTurnStateMachine.EndOfPassWithoutTurn`, step 5b'''' in `GpsPipelineService`; once per entry; fork only). With automatic U-turns switched off the operator drives the headland on the line as far as a turn would have taken the tractor: the look waits until the pivot, or the implement's working centre (a front implement gets there first; `IToolPositionService.HasPosition`, as a fixed tool is never "ready"), leaves the turn line, and still at least the metre in ("AutoSteer off: end of the pass and automatic U-turns are switched off"); with the turn line nearer the fence than the fence guard's 2 s of travel the guard stops it first. A metre into a 24 m headland, AutoSteer went off with 130 m of the pass still to the fence (Couto da Ribeira, 20 Nov 2026, U-turns off on purpose to follow the line to the end of the field). A turn planned or driven there puts the look off, not away: lost in the headland with no other planned within `HeadlandEntryTurnWait` cycles (one not yet driven as U-turns are switched off, the obstacles changed, a turn that no longer fits), the end is looked at then; one planned again at once (a nudge, the skip, the arrow) is not a turn lost. Left on, AutoSteer steered on along the line through the fence (as AgOpenGPS, which only sends geoStop): on Tapada da Casa the simulator drove on 2.8 km. Heading into the field, a headland strip with field past it, or a soft boundary do not count. This stop, the line facing out of the field below and a pass still open at this end measure from the headland line, where the crop ends, not from the turn line the U-turn uses (`TickContext.PassEndLine`, the line the pipeline arms them on: from the turn line a headland more than 10 m wider than the U-turn distance never stopped AutoSteer). On a pass bent round Go around obstacles, "on the line" and the pass walked ahead are the bend's (`GoAroundPasses.Current`): a bend leaves the crop up to 45° off the pass, and measured against the pass the stop took the tractor for one turning by hand (Tapada da Casa, simulator: 3R bent round two trees in the headland left the crop 36° off, and AutoSteer steered on along the bend for 40 m until the fence guard stopped it with the 8 m boom over the fence).
- **The automatic U-turn switch** (the right-hand U-turn button, `youturn.toggle`, beside AutoSteer and acting on touch;
  not saved) is logged with its cause (`[YouTurn] Automatic U-turns off: U-turn button`, `MainViewModel.SwitchYouTurn`;
  a turn it drops too), is in a bug report's `runtime_state.json` (`Operation`), and switched off with AutoSteer on it is
  told at once (a toast). The obstacle-ahead and end-of-pass stops say "automatic U-turns are switched off" instead of
  "no U-turn before it / here": a Couto da Ribeira report (20 Nov 2026) had the turn before an obstacle dropped with no
  line in the log, and four AutoSteer stops read as no room to turn. A closed track turns them off (#421); an open track
  chosen after it turns them back on, with a toast, when they were on before it (`TurnYouTurnsBackOnAfterClosedTrack`),
  unless the U-turn button was pressed or guidance stopped (no track) in between; the cycle button still turns them off
  when they are on and it goes to another open track, as AgOpenGPS, and going to a closed track turns them off as the
  closed track does, remembered (`TurnYouTurnsOffForClosedTrack`), so the way back by the same button gives them back
  too (it turned them off as a plain track change, the closed track found them off, and they stayed off: hand test 55,
  25 Nov 2026). They stayed off: on Eucaliptal (22 Nov 2026) the AB
  line chosen again after the Boundary Curve stopped AutoSteer twice at the end of the pass. After Sourcery's review of
  fork #297 (6 Dec 2026): switched off, the pipeline is told before the screens (a screen's handler of the toast that
  threw left the pipeline turning), and the toast is said only with AutoSteer on a pass of an open track (in contour, or
  with no track, there is no end of a pass to turn at). Tests: `YouTurnSwitchLogTests`, `CycleTracksTests`. Fork only.
  **Switched off in a U-turn being driven** (23 Dec 2026, Chris's answer: switched off means no further turns, and AutoSteer
  is a function of its own that stays on): the turn is finished onto the next pass, and no other is planned
  (`UTurnStep.OnYouTurnSwitch`: only a turn planned and not yet driven is dropped, or one nothing can finish, `canFinish`:
  AutoSteer off, contour on, a recorded path; the planner's turn goes on in `PlannedDrive.Tick` with `automatic` false, as a
  manual turn does, the method's before it in `TickExecutingTurn`; the toast says this U-turn is finished). The switch dropped
  it, official too, and as the pass worked moves on only when a turn completes (#588) the line went back to the pass the turn
  had left: the beta robot (Quinta Torta, 22 Dec 2026) pressed the button in two planner turns to passes 15 and 19 over, and
  AutoSteer drove the tractor back 83 m and 125 m across the headland, the second time stopped only by the obstacle guard.
  Fork #741 took AutoSteer off with the alarm there for a few hours, before Chris's answer. Tests:
  `UTurnSwitchedOffInTurnTests` (the planner's turn at a soft and at a hard fence, the method's before it), `YouTurnSwitchLogTests`.
  Official since #1149 (issue #1147, `UTurnSwitchedOffMidTurnTests`); a turn nothing can finish dropped, the log lines and the
  toast are fork only.
- A turn planned for the end the tractor was heading to is dropped when the tractor turns round on the pass (by hand, or the simulator's turn-around), and the turn at the end ahead is planned (TURNED ROUND in `YouTurnStateMachine.Tick`, `_plannedSameWay`; AgOpenGPS drops a created turn once the pivot leaves the turn area without it, `ResetCreatedYouTurn`). Kept, the headland stop and the fence guard below took it for a turn planned at the other end and left AutoSteer on (Tapada da Casa, simulator). Fork only.
- Only a turn keeps the implement off a hard outer boundary. With none driven, AutoSteer on, going forward, the tractor inside the fence, an end of the implement (half `ActualToolWidth` either side of its centre, the offset across from the tool's point, as the sections are laid; half the width plus the offset either side put an offset implement's end on the side it is not, and stopped a pass driven past a tip of the fence there) heading out across the fence, more than 0.5 m out and further than now within 2 s of travel, takes AutoSteer off with the alarm (`HardFenceGuard`, step 5b'''' in `GpsPipelineService`; fork only). With a turn planned ahead the 2 s stop at its start (`HardFenceGuard.AheadOf`), which the turn keeps clear: the guard ran only with no turn planned, so it was off for every pass with its turn planned at the far end, and a pass driven through a stretch outside the turn line took a 12 m boom's end 1.1 m over a spike of the fence (the beta robot on Quinta Torta, simulator; `HardFenceGuardTurnAheadTests`); such a stretch is now the end of the pass where the implement does not fit (`PassEnds.RigFits`, *One end of a pass* below), and the guard is what is left beside a pass that stays inside the turn line. The look stops at a turn's start only while the tractor can join that turn (`GpsPipelineService.LookToTurnToJoin`: going the way the turn sets off, within 45° (`JoinWithinDeg`: further round, its way crosses the turn's way in and runs on past it), the pivot before the turn's start along its way in and the start ahead, and the pivot within 1.5 m of the turn's way in, the line through its start the way it sets off: a turn is joined only within 1.5 m of its path and leaves its pass along it, so a start further beside the tractor is on another pass; the start as near the tractor's way ahead, the line along its heading, so a tractor going away from the turn's way in leaves the look whole; never stopped under the guards' least look, 1 m, while the whole look reaches it; the turn alone is asked, as it is this cycle, never a line kept from the last cycle, which another pass, nudge, way along it, radius or an edit can make out of date before the guards run; the hard obstacle guard's look on the line the same): with the search planner a turn driven wide (wheels slower than it asks) was handed back up to 17 m off the next pass, or facing back the way the tractor came, the planner laid the next turn out at once, and the look stopped at that turn's start, behind the tractor or far beside it, looked nowhere; the tractor was steered back towards its pass, or along it the wrong way, across the fence, the implement up to 3.9 m over it before the tractor was outside (the beta robot on 7ed828ed, 13 Dec 2026, 71 cases; `PlannedTurnFenceTests`, the corpus rig's wheels held to 10 or 15°/s). AutoSteer joining a line from a corner with the line moved five passes swung an 8 m front boom 0.9 m over the fence. The 2 s are along the curve steered, not straight ahead: the implement's ends turn with the tractor about its turning centre, from the last cycle's steer angle (the one the line asked for when AutoSteer has just gone on; a cycle with no line steered before it waits for the next). **The wheels turn over the look-ahead as fast as the steering turns them** (22 Dec 2026): the look starts from the wheel angle that drives the curvature the tractor is driving now, measured on its own fixes (`DrivenCurvature`: the heading's turn over the last 0.5 m or more of the way, the newest 32 fixes kept, started again by a step over 2 m, a heading turned more than 1 rad, a place that is no number or backing up), and turns it towards the angle asked at AutoSteer › wheel speed (15°/s when not measured) over the tractor's speed (`HardFenceGuard.Steering.Towards`, `GpsPipelineService.GuardSteering`; the pivot driven on 0.1 m at a time, `RigSweep.DrivePivot`); before a curvature is measured (just engaged, a jump) the angle asked alone, as before; the hard obstacle guard's look the same. Measured on the way, not read from the module or the simulator: the module's angle is the parked tractor's while the simulator runs, and the simulator's is the view model's. Looked at along the angle asked, wheels still turned the other way were taken to be there at once: the beta robot (Eucaliptal, simulator, the night of 21 Dec 2026) engaged AutoSteer 45° off a line near a hard fence, sped the tractor up to 15.5 km/h with the wheels still right while the line asked hard left, and an 8 m front boom's end went 1.4 m over the fence with AutoSteer on (`FenceGuardSlowWheelsTests`: on a line heading 10° off it with the wheels 30° right at 14 km/h, the boom 1.33 m over before, stopped before the fence now; with wheels as quick as the line asks the same join is driven on; its explicit `Scan` of 192 joins: the boom less far over in 77, further in none, more than 0.5 m over with AutoSteer on in 2 where it was in 38 (those 2 stopped at once, as before); `DrivenCurvatureTests`). Straight ahead leaves a bend: on a boundary curve's first lap (the boom's end on the fence) it took AutoSteer off at a bend with the tractor on the line (`HardFenceGuardPipelineTests`). Joining a line sideways beside the fence is an S that keeps the implement inside (*Stepping onto a line beside a hard fence*). **Three gaps closed** (24 Dec 2026, a review T asked for): **a slid implement** (trailed, its own GPS trusted) is looked at both pulled back in line behind the pin and held at the slide its GPS finds (`HardFenceGuard.Trail.SlideRad`, the worse taken, the hard obstacle guard the same): on a slope it does not come back in line, and taken to, a drill 10° slid went 1.3 m over the fence with AutoSteer on. **The tractor's own wheels** (half the track either side of the rear and the front axle, `TractorHeadingOut`, any implement) are looked at the same way while the tractor joins a line (`GuidanceStep.FollowsTheLine`: not once it is within 0.5 m and 10° of it, where the end of the pass turns or stops it and this look took AutoSteer off some 4 m before the turn line), "AutoSteer off: the tractor is heading across the hard boundary. Steer by hand.": a towed implement is 5 to 8 m behind the tractor, and in 554 of 844 simulated joins of a line near the fence a wheel went more than 0.5 m over it (up to 1.3 m with a TBT tool) before the implement's end came near; none now. The price is an earlier stop for a rear or towed implement: with 1.5 m to spare past the furthest reach, 5 % to 7 % of those joins are stopped, where a front boom's are in 16 %. In a U-turn the pivot is watched beside the implement (below, `_tractorInTurn`, `TractorFenceInTurnReason`). Tests: `ImplementGpsFenceGuardTests` (`A_drill_held_slid_...`, `A_tractor_about_to_cross_...`), `HardFenceGuardTests` (`An_obstacle_a_drill_held_slid_...`), `HardObstacleGuardPipelineTests` (`A_U_turn_driven_wide_takes_AutoSteer_off_for_the_tractor_...`). Driving along the fence a little over it, back in, or below walking pace (`MinLookAhead`) does not count. **While a U-turn is driven** the guard is off (the turn was planned to keep the implement inside), so a turn driven wide of its path had nothing to stop it: an implement more than the 0.5 m margin further over a hard fence than it was when the turn started (with AutoSteer on) takes AutoSteer off with the alarm, "AutoSteer off: the U-turn is taking the implement over the hard boundary. Steer by hand." (`FenceInTurnWatch`: `HardFenceGuard.OverEach`, a point every 0.25 m across the implement as `In` for an obstacle, each point held to how far over it was itself when the turn started, so an end inside may not cross by more than the margin whatever the other end did, and a turn started with one end over may go on as long as no point goes further out; nothing looked at ahead, as the hard obstacle check in a turn; `GpsPipelineService.FenceInTurnReason`; not measured while reversing, the start kept). The margin is the fence guard's own: a place measured moves a few centimetres from fix to fix. The start is measured afresh when the fence changes (its `OutlineStamp`: another outline, or another list of points put in its place; an outline in use is replaced, never moved point by point), when the implement's width changes (a width with as many points too: each point is somewhere else across it), and each time AutoSteer comes on in a turn: the pipeline counts the times it comes on (`_engagements`, off to on in `SetAutoSteerEngaged`, never the same state pushed again), so a switch off and on between two cycles counts, by a screen or by another guard of the cycle (which writes the field, so no reset is pending) with a screen switching it on before the next cycle. A fence corner, a place or a heading that is no number, or a tool offset that is not a finite number (taken as 0 before: the implement was measured where an offset of 0 puts it), takes AutoSteer off too, "AutoSteer off: the implement's place against the hard boundary can't be read in this U-turn. Steer by hand." (`FenceInTurnUnreadReason`; read as inside, it was never stopped), and so does a width that is no number, under 0 or wider than any implement the settings take (`HardFenceGuard.MostReach`, half of 64 sections of 50 m: looked at its centre alone it passed, at a point every 25 cm it stalled the cycle); a width of 0 is its centre. With no tool position yet (before the tool's first update) nothing is measured, as by every guard here. AutoSteer switched off and on again by a screen while the cycle runs (after the cycle took its state, before the check switches it off) is not switched off for the time it was on before: the count is looked at and AutoSteer switched off in one step under the pipeline's lock, and the new engagement is measured from its own start by the next cycle (a place that can't be read stops it whatever the count). The implement's place and heading are read from one update of the tool's position (`IToolPositionService.Pose`, `ToolPose`): read one after the other, a place of one update with the heading of the next put every point elsewhere. The cycle reads it once, at its tool step, and every check of the cycle goes by that one read (whether there is a position too: read apart, a check could find a position and then read a pose of none). The pose is the 100 Hz control loop's (the one writer, as official): no working state of the cycle holds it. The points are measured 32 at a time (`HardFenceGuard.OverEach`, `BlockPoints`, the watch's own `OverScratch`, nothing allocated per cycle): the outline is walked once from the block's middle, and each point outside is measured only against the edges that can be its nearest (within the middle's nearest distance and the block's length together), each to the last bit the distance it has measured alone against the whole outline; walked for every point outside, the widest implement across a fence of 2 000 corners measured some 20 million edges in one cycle. A reach wider than any implement the settings take is no number in `HardFenceGuard` itself (`MostReach`), so `Over` never gives the distance of two points far apart for it. A setting that places the implement on the tractor changed in a turn (its offset, its hitch) moves every point at once, and that move is not the turn's: each pose carries the stamp of the settings it was worked out with (`ToolPose.Rig`: `RigGeometry.Stamp` read as the update starts and again after it, so a setting changed while the control loop works out a place gives a stamp of its own), the watch is given that stamp with the tool's offset the pipeline adds as it looks, and the start is measured afresh from the first place worked out with the new settings, however many cycles the control loop is late with it (stamped from the settings at the look, the stamp changed before the place did, and a place of the old settings three cycles late became the new start). A fence that can't be measured (a corner that is no number) is said only while it is the fence whose stamp the look read: replaced since by one that can be, the look gives nothing and the next measures the new one. A fence replaced while a look measures it (its stamp read before and after the measure, and not the same) gives nothing from that look and a new start at the next: held to the old fence's start, or kept as a start under the new fence's stamp, the end of a boom that had not moved read a metre further over. The alarm is played best-effort (`GpsPipelineService.PlayStopAlarm`): the audio service raises the sound to its listeners on the cycle's thread, and one that threw ended the cycle before its result reached the screens, AutoSteer off in the pipeline and on on every screen. A stop whose result the host loop applies after a screen switched AutoSteer on again switches that engagement off with the reason given, as every stop of the cycle does (the official ones too): kept as it is. AutoSteer switched off by a screen while the cycle runs, and not on again, is the operator's own stop: nothing is said for it, no reason and no alarm (the check stops only an engagement still on). A fence of more corners than one look measures (`HardFenceGuard.MostEdgesPerLook`, 4 million edges; the widest implement across a fence of 2 000 corners measures under a million) leaves the points it did not measure no number, so the look can't be read and AutoSteer goes off; a fence of more corners than the whole limit is not walked at all, nor its room made (`OverEach` turns it away first). The points are 0.25 m apart and a point's distance outside the fence changes by no more than the way it moves, so a point between two looked at is at most half a step (0.125 m) further over than the nearer of them: the stop comes at most a step past the margin, and a notch of the fence narrower than a step puts no point more than 0.125 m over. The fence's stamp takes each corner to the centimetre: a corner moved by less keeps the start, and moves no point's distance by more than 1.5 cm, under a thirtieth of the margin. After Sourcery's reviews of fork #686 (16 Dec 2026). The beta robot (Tapada da Casa, simulator, 15 Dec 2026, an 8 m front boom) had a planner turn driven wide take the boom 2.3 m over the fence with AutoSteer on, until the turn was handed back and the guard stopped it; in the test rig the same turn with the wheels turning 45 % of the angle asked went 1.74 m over and is now stopped at 0.53 m (`HardObstacleGuardPipelineTests`, `A_U_turn_driven_wide_over_a_hard_fence_...`, `AutoSteer_off_and_on_again_between_two_cycles_...`, `AutoSteer_off_by_a_guard_of_the_cycle_and_on_again_...`, `AutoSteer_off_and_on_again_while_the_cycle_runs_...`, `An_alarm_that_cannot_be_played_...`, `AutoSteer_switched_off_by_a_screen_while_the_cycle_runs_...`, `A_setting_that_places_the_implement_changed_in_the_turn_...`, `A_setting_changed_in_the_turn_is_measured_from_the_first_place_...`, `A_tool_offset_that_is_not_a_finite_number_in_a_turn_...`; `FenceInTurnWatchTests` (`A_fence_moved_by_less_than_a_centimetre_...`); `HardFenceGuardTests`: `OverEach_gives_each_point_...`, `A_point_whose_nearest_edge_is_far_...` (each also against a distance worked out by hand, apart from `HardFenceGuard`), `OverEach_does_not_walk_...`, `A_fence_of_more_corners_than_one_look_measures_...` (both), `A_notch_of_the_fence_between_two_points_looked_at_...`; `ToolPositionServiceConcurrencyTests`: `Pose_...`). **The implement's own GPS coming and going in a turn** (24 Dec 2026): the model's place and the receiver's each have a start of their own (`FenceInTurnWatch.Look`'s `byReceiver`), kept while the other is followed, and the one that comes second starts with what the first had already gone over taken off. One start measured afresh at each change let the implement creep over the fence with AutoSteer on (1.6 m with its GPS in and out every 0.2 s, never stopped). Tests: `FenceInTurnWatchTests` (`The_implements_GPS_...`), `HardObstacleGuardPipelineTests` (`..._with_the_implements_GPS_coming_and_going`). Every guard here works with the tractor inside the fence, so AutoSteer on with the pivot and the implement's centre (its side offset too) both more than 1 m outside a hard fence goes off with the alarm unless the line ahead comes into the field within 30 m (`YouTurnPathingService.PassComesIntoFieldAhead`, `OutsideFenceReach`; engaged just outside and steered in, as the farm job harness starts 12 m out, is left alone; the line as steered, with the nudge, the implement's side shift, a Go around bend and a front implement's move, walked a metre at a time on a curve too, against the field's own fence, not an open curve's end opening; the bent or moved line is last cycle's and is walked only for the pass it was made for, `SteeredLineNow`, as the end-of-pass stop and the line facing out of the field walk it): "AutoSteer off: the tractor is outside the field and the line does not lead into it. Drive into the field by hand." (`GpsPipelineService.OutsideFenceReason`). The beta robot on Baetas (simulator) rolled 2 m past the fence where the field's edge slants across the passes and engaged there: AutoSteer drove up pass 12R, outside the field all the way, until it was 34 m from the fence. Test: `AutoSteerOutsideHardFenceTests`. Fork only.
- Beside a hard obstacle chosen as *U-turn* the turn before it keeps the implement out of it, on the pass. Two ways round that turn take AutoSteer off with the alarm (fork only). **Off the line** (more than 1.5 m: engaged off it, moved a pass, another track), going forward with no turn driven, a point of the implement (every 0.25 m along it, half `ActualToolWidth` plus the offset either side) heading more than 0.3 m into a hard obstacle not driven through, and further in than now, within 2 s of travel along the curve steered: "AutoSteer off: the implement is heading into Inner N. Steer by hand." (`HardFenceGuard.HeadingIn`, `GpsPipelineService.HardObstacleReason`, step 5b''''). The line moved a pass over beside a hard obstacle took the end of a 12 m boom 4.5 m ahead of the pivot 1.2 m into it, the tractor crossing 50° off the passes and going by the obstacle itself (the beta robot, simulator). On the line the look-ahead would see a tree before the pass bends round it, so there the pass and its turn keep the implement out. **With a turn planned**, `ObstacleAheadWithoutTurn` took the turn to be before the obstacle; with the tractor already inside the obstacle's turn line and the obstacle itself straight ahead it is not (a turn keeps the tractor outside every turn line), and AutoSteer engaged on the pass 7 m short of a hard obstacle, the turn at the far end planned, drove through it (`TurnObstacleAhead`'s `insideOnly`). **On the line too, for a hard obstacle the pass turns at** (chosen as U-turn, or with no room to go round on this pass): the same look-ahead, stopped where a turn planned ahead starts, and an implement already more than 0.3 m in it, "AutoSteer off: the implement is in Inner N. Steer by hand." (`HardFenceGuard.In`, `HardObstacleInReason`). AutoSteer engaged inside the obstacle's turn line on a pass that goes by beside it has no turn there and nothing ahead of the tractor: a 6 m implement was driven 50 m with its end 2 m inside a hard obstacle a metre beside the pass (the beta robot on Quinta Torta, simulator). A Go around obstacle is still left to its bend on the line. **Off the line** an implement already more than 0.3 m in a hard obstacle counts whatever was chosen at it, and a tractor moving (over 0.1 m/s) looks at least 1 m ahead (`HardFenceGuard.MinLookAhead`, `MovingSpeed`): two seconds of travel at 1 km/h are 0.56 m, under the least the look-ahead looked at, so pulling away nothing was looked at. Put by hand beside a hard Go around obstacle 4.5 m off the line and engaged at 0.28 m/s, a 12 m implement was 1.2 m in it with AutoSteer on for 7 s (the beta robot on Casa, simulator). **Wherever the tractor is from the line**, an implement already more than 0.3 m in a hard obstacle takes AutoSteer off, a Go around one too: its bend gives the implement the safety margin, "off the line" starts at 1.5 m, and between the two nothing looked. Engaged 0.45 m off the pass at 1 km/h and heading away from it, the tractor got 1.3 m off before it came back and a 12 m implement was 0.4 m in a hard Go around obstacle (margin 0.5 m) with AutoSteer on (the beta robot on Olival, simulator). The look-ahead is still not used for a Go around obstacle on the line. **In a U-turn too**, an implement already more than 0.3 m in a hard obstacle takes AutoSteer off (nothing is looked at ahead: the turn was planned to keep it out): the guard ran only with no turn driven, and a turn driven wide (the wheels turning 45 % of the angle asked) took a 12 m front boom 0.9 m into a hard obstacle beside it with AutoSteer on. The implement is looked at every 0.25 m, across it and along the look-ahead (`HardFenceGuard.ObstacleStep`; a box round each obstacle leaves out the places far from it): a metre apart, a hard strip 0.6 to 1.6 m across, or a narrow obstacle across the way, could lie between two points with neither 0.3 m in it. A trailed or TBT implement is pulled along the curve steered (`HardFenceGuard.Trail`: the tool position's model, the implement following its pin a tenth of a metre at a time, the drawbar's largest angle held), in this guard and the fence guard: turned with the tractor as one piece, its working line was 1.3 to 2.8 m from where it goes after 2 s on a 6 m bend. Off the line the look is not stopped at a planned turn's start: the turn is joined only within 1.5 m of its path (`YouTurnStateMachine.OnPathLateralMeters`), so off the line it is made again from where the tractor is, or missed. After Sourcery's review of fork #317, #308, #315 and #291 (6 Dec 2026). **In a U-turn too** an implement already more than 0.3 m in a hard obstacle takes AutoSteer off (nothing is looked at ahead there: the turn was planned to keep it out); a turn driven wide (the wheels turning 45 % of the angle asked) took an 8 m boom 0.97 m into a hard obstacle beside it with AutoSteer on (Sourcery on fork #317). The implement is looked at every 0.25 m across it and along the look-ahead (`HardFenceGuard.ObstacleStep`, a box round each obstacle skipping the far ones): a metre apart, a hard strip under 1.6 m across could lie between two points with neither 0.3 m in it (Sourcery on fork #291, #308, #317). A trailed or TBT implement is pulled along the curve in the look-ahead (`HardFenceGuard.Trail`, `RigSweep`: the pin, the wheels, a TBT's tank), in this guard and the hard fence guard: turned with the tractor, a drill in a hard turn was looked at swung away from a tree it went on into (Sourcery on fork #291). Off the line the look-ahead still goes past where a planned turn starts: a turn takes over only with the tractor within 1.5 m of its path. Tests: `HardObstacleGuardPipelineTests`, `HardFenceGuardTests`, `ObstacleUTurnTests`.
- Joining a new line in the headland (U-turn settings, `GuidanceConfig.LineEntryMode`: Nearest point, the default and AgOpenGPS's; Ask; Start of the pass; `uturn.entryMode`, `uturn.entryStraight`, saved with the tool profile; fork only): when AutoSteer is engaged, the line moved a pass or another track chosen, with the tractor in the headland (inside the field, outside the headland line), going forward, on an open track, `GpsPipelineService.UpdateLineEntry` asks `YouTurnCreationService.PlanLineEntry` for the way to the start of the pass: where the pass, driven either way, enters the cultivated area nearest the tractor (not behind it, no more than 100° from where it faces, 150 m at most; with none there, the tractor faces out of the field and the way turns it round, if it fits), reached by the shortest Dubins path at the U-turn radius from 3 m ahead (`DubinsPathService.GeneratePaths`) that keeps the pivot in the headland until it is on the pass `LineEntryStraight` (plus a front implement's reach) before the headland line, inside the field, the implement off a hard fence (`ManualTurnClearsHardBoundary`) and clear of turn obstacles (`ClearsTurnObstacles`). Start of the pass drives it like a turn (`FollowLineEntry`, the auto U-turn waits; it ends on the pass a little inside the crop, where the line takes over); Ask offers it (`GpsCycleResult.LineEntryOfferPass`, the scene's `entryOffer` and dashed `entryPath`, the approach sound, `youturn.entryTake` / `youturn.entryKeep`, 30 s) while the nearest point is steered, and plans it again from where the tractor is when taken. No way through says so once (`LineEntryNotice`, a toast) and the nearest point is used. A way or an offer is dropped by AutoSteer off, a pass, nudge or track change (the track's points replaced by an edit too), a manual U-turn or reverse; an answer counts only for the offer that was on the screen when it was given, not for one made in the same cycle. The way starts with a point every step over its first 3 m, so the tractor is steered onto it from where it stands. In any mode, AutoSteer joining a line in the headland facing out of the field (the line, driven the way the tractor faces, reaches a hard outer boundary before any crop, within `YouTurnPathingService.FaceFieldReach`, 50 m: `YouTurnStateMachine.LineAheadLeavesField`) with no way driven or offered goes off at once with the alarm, "AutoSteer off: the line ahead runs out of the field. Turn the tractor to face the field." (step 5b'''' in `GpsPipelineService`); it steered the tractor to the fence (Tapada da Casa). With the fence further ahead (up to 300 m) the line runs along the headland and is driven: AutoSteer goes off with the alarm when the fence is `HeadlandPassStopReach` (20 m) ahead on it, "AutoSteer off: the fence is near ahead on this line. Turn by hand." (`_headlandPassWatch`; not while a U-turn, a way onto a pass or an S is planned or driven; ended by another pass or 10 m in the crop), and a sliver of crop on it is not taken for the end of a pass. Refused at any distance, pass 13L on Tapada da Casa (23 Nov 2026), in the headland band along the west fence with the north fence 155 m ahead, could not be sprayed with AutoSteer. Tests: `LineEntryPipelineTests` (`A_line_along_the_headland_...`). With Ask, an offer answered with *keep*, left unanswered for its 30 s, or that cannot be planned again when taken leaves the nearest point steered, so the same look is made then (`_lineEntryOfferUntaken`). Tests: `LineEntryPlannerTests`, `LineEntryPipelineTests`. With the skip mode *Ignore worked tracks*, AutoSteer engaged in the headland joins the nearest pass still to do (the snake's tests, `YouTurnStateMachine.IsPassToJoin`: not worked on the whole, and its piece from the end the way enters it at not done, a bay cutting the pass) that the way reaches straight, whatever the mode (Ask offers it), a toast naming it (`NearestOpenPassEntry`: the pass under the tractor, then one either side and so on up to 8, of two the shorter way; one the way can't reach is passed over); a lateral move or another track is left alone. So is the pass the tractor is lined up on (`LinedUpOnPass`, `YouTurnCreationService.IsLinedUpOn`: within a pass width of the line shown, heading within 45° of it, the crop ahead within 150 m), worked or not: the rest goes on as without the skip mode. Lined up 23 to 36° off the next pass, 6 to 10 m before the crop, no way in fitted at the 8 m radius and AutoSteer joined a pass 1 to 6 over; the operator steered back and engaged again, several times (Tapada da Casa, 15 Dec 2026). Tests: `NearestOpenPassEntryTests` (`Lined_up_at_an_angle_...`, `Lined_up_on_a_worked_pass_...`, `More_than_45_degrees_...`). A pass that never enters the crop within reach (one in the headland band along a fence) is kept when the tractor is on it heading along it (`PlanLineEntry` looks for that before it says `NoStart`, and says `NotNeeded`; not on an open curve's run-on past the end of the line guidance steers (the curve run on 200 m, as `GuidanceStep` extends it), `passRunOn`, where AutoSteer would go off, nor far before the line's start; a start of the pass on that run-on is not taken either): lined up on such a pass, AutoSteer engaged and jumped four passes over to the nearest one entering the crop, 12 m across (Couto da Ribeira, 10 Dec 2026); it is then driven as any line along the headland, and goes off before the fence. Tests: `NearestOpenPassEntryTests` (`Lined_up_on_a_pass_in_the_headland_band_...`), `LineEntryPlannerTests` (`On_a_pass_in_the_headland_band_...`, `Past_an_open_curves_end_...`, `Before_an_open_curves_line_...`, `A_start_on_the_run_on_...`).
- An open curve whose ends face each other (a boundary curve made the long way round, A and B with an opening between them): A and B are the line's ends, no run-on past them, and the opening is a virtual boundary (`CurveEndOpening`, a strip of twice the U-turn radius plus the distance from boundary past A and B): the U-turn turns there into the next pass as at the field's edge. A turn that would hand over past the end of the next pass's line (the inner passes, whose two ends meet in a V, with a skip) is not made (`TurnLanding.PastLineEnd`). Past an open curve's end with no turn to take over, AutoSteer goes off ("past end of curve", AgOpenGPS `CABCurve`) instead of steering back (#694).
- **The teardrop U-turn at an obstacle** (U-turn tab › *Teardrop U-turn at obstacles*, `GuidanceConfig.UTurnTeardrop`,
  `uturn.teardrop`, saved with the tool profile as `youTurn.teardrop` (off in an AgOpenGPS profile read in), the Config
  frame's byte after the trailed implement's; **off by default**; fork only). A turn before a U-turn obstacle, or one an
  obstacle seated back, leaves the end of its pass to do: onto the pass beside, the usual turn reaches well past where it
  leaves the pass (12.7 m with 8 m passes and a 5.4 m radius), and the obstacle's turn line stops its top. The teardrop
  (`TeardropTurnGeometry`, Models) turns away from the next pass by 180° plus an angle at the U-turn radius, runs a straight
  of at least half a radius, and turns that angle back onto the next pass (the largest angle with that straight: about
  105-125°), so it reaches one radius past its start, loops two radii out on the free side, crosses its own pass behind
  and lands behind where it left it (`LandsBehind`). Only onto a pass nearer than twice the radius (a front implement's
  √(R² + h²) when the turn is planned for it). Asked by a tester from a drawing of his field (Couto da Ribeira, 27 Nov 2026:
  pass 28R before Inner 1, the free room by Inner 6). **Only where an obstacle stops the pass** (his choice, 30 Nov 2026):
  `CreateTurnPath` plans the turn as before, then, with the setting on and the turn made at an obstacle or seated back for
  one (not the simple fallback, not a K-turn), builds the teardrop (`TeardropInstead`, `YouTurnCreationService.Teardrop.cs`:
  the generator's own walk and seat, `YouTurnCreationInput.Teardrop`, no omega in its place, never on a Go around bend; the
  runaway guard allows its whole turn, `_teardropTotalTurn`; no exit swing) and takes it when it leaves less of the two
  passes to do (`TurnPathResult.UnworkedAtEnds`: along this pass from where the work leaves it, and along the next from
  where the path joins it back towards this end, each to the turn area's edge, 100 m at most) by `TeardropMinGain` (2 m),
  or when no turn was built. It is held to every check a turn is held to. **Both ends near the obstacle** (the tester, 1 Dec
  2026: the plain teardrop came back across its own pass a radius below where it left it and landed on 27R 15.6 m below
  the obstacle's turn line, a piece to go back for): a shape may first veer into the free side and run on along it before
  it loops (`TeardropTurnGeometry.Shape`: `Veer`, `Run`, `Angle`; the loop then turns half a turn less the veer plus the
  angle, the straight back is at least half a radius), so the loop is made where the obstacle's turn line opens away and
  the way back crosses the pass near its end. `SeatTeardrop` seats the plain teardrop and a grid of shapes (`Shapes`: veer
  30/55/80°, run 0.5/1.25/2 radii, angle back 95/120/145°), the generator's walk and slide for each, refines the best
  (`Neighbours`, two rounds, steps halved) and keeps the one whose start and landing are furthest on along the pass
  (`SeatTeardropShape`: a walk stops once it can't beat the best, and 100 m back), 60 shapes at most. On the tester's field
  in the cloud simulator (28R onto 27R, his 8 m front boom 4.7 m ahead planned for, R 7.16; 36 shapes seated, 20 ms): veer
  60°, run 8.9 m, angle back 120°; the boom stops 3.8 m before Inner 1's turn line on 28R and starts 6.3 m below it on
  27R, 10.5 m of the two passes left where the plain teardrop left 20.0 m and the usual turn 25.5 m, driven with AutoSteer
  within 0.2 m of the plan on average. The last arc onto the next pass rises about a radius, so it can't start much nearer. On `TeardropTurnPlanTests`' field (a 6 m
  implement, R 6, the obstacle's face going away at 45° on the free side) 5.5 m of the two passes left (the plain teardrop
  11.0 m, the usual turn 21.5 m); with the face square all along the loop runs under it on the free side, 11.0 m against
  20.0 m; with no room there (an obstacle along the free side) the usual turn stays. **The snake** (skip worked passes): the order's next pass and the nearest pass still to do are
  further over than a teardrop reaches, so after a turn onto either is built (or not) at an obstacle, the nearest pass
  still to do on that side within `TeardropReach` with room at this end (`SnakeLandable`; one with none is passed over
  for the next) is built too (`YouTurnStateMachine.PassBesideInstead`), held to the
  snake's checks (one whose turn is not built or is dropped is passed over for the next too, in this cycle or a later one
  of the search: `_searchNotBuilt`, `_searchCrossesCrop`; at most `MaxOpenPassesLookedAt` passes looked at, the look
  stopped when the cycle's time is up and gone on with in the next, the passes with no room kept, `_searchNotLandable`;
  Sourcery on fork #468), and taken when it leaves less to do (`SnakeTeardropBesideTests`: 7.5 m against 15.5 m); otherwise the first
  turn is taken again as built. On his field the snake on 28R, with no turn onto the order's 31R, turned onto 24R seated
  back 20 m and never looked at 27R. A build within the live cycle's budget, as every snake build (`_searchTurnsMade`
  keeps a turn built when the time runs out before the pass beside). With the teardrop off, a turn onto the order's pass seated back for an obstacle
  (`ObstacleSetback`) is weighed the same way against a usual turn onto any pass still to do nearer than the order's
  (`UnworkedAtEnds` is measured for every turn built): on Casa (the farm job harness, 3 Dec 2026, an 8 m front boom) the
  turn from -6 onto the order's -10 was seated back 41 m for Inner 29, 117 m of -6 left to do, where the turn onto -9 is
  made 3.7 m back (fork #472 had made the seated-back turn buildable; the jobs fell from 46 to 25 %). Test:
  `SnakeTeardropBesideTests` (`With_the_setting_off_and_the_order_s_turn_seated_back...`). A turn onto the pass beside that
  lands where a turn landed before in the job (`LandingAt`: the same pass, the same way, within 30 m) is not weighed against
  the first: it leaves the same ground to do as then, so it is taken only with no turn onto the order's pass (Casa, the farm
  job harness, a 3 m drill, 5 Dec 2026: 40, 39, 40, 39, each turn onto the pass beside landing where the last had and
  leaving the same 67.5 m; `A_pass_beside_where_a_turn_landed_before_is_not_taken_again_over_the_order_s_pass`).
  **After Sourcery's review** (fork #413, 3 Dec 2026):
  a turn made for the trailed implement (its exit swung or the whole turn sized for it, *U-turns planned for*) is kept
  and no teardrop tried in its place (the teardrop is a tractor's turn: the drill would come onto the next pass at an
  angle); a teardrop that would hand over past the end of an open curve's next line (`TurnLanding.PastLineEnd`, refused
  by the state machine) does not take the place of the turn planned (`Weighed`); and a turn planned and not yet driven
  is planned again when the setting or the U-turn tab's extras change (`UTurnStep`'s `_youTurnTeardrop`). Tests:
  `TeardropTurnGeometryTests` (Models), `TeardropTurnPlanTests`, `SnakeTeardropBesideTests`, `ToolProfileUTurnTramTests`,
  `YouTurnTrackSwitchTests` (`TheTeardropSwitchedOnOrOff_PlansTheTurnAgain`).
- **U-turns near the crop** (U-turn tab › *U-turns near the crop*, `GuidanceConfig.UTurnNearCrop`, `uturn.nearCrop`,
  saved with the tool profile as `youTurn.nearCrop` (off in an AgOpenGPS profile read in), the Config frame's byte after the
  teardrop's; **off by default**; only with the sections off in the headland, `Tool.IsHeadlandSectionControl`; fork only).
  A turn at the field's edge is made at the turn line, the fence moved in by the U-turn distance from boundary: with the
  sections off in the headland the drive from the headland line out to the turn line and back is time for nothing. Renato
  asked for the turn as near the crop as can be, "as long as it goes into the area to paint straight" (Couto da Ribeira,
  1 Dec 2026). `CreateTurnPath` plans the turn as before, then (`NearCropInstead`, `YouTurnCreationService.NearCrop.cs`)
  moves it back along its pass, the turn area cut square to the pass and every turn line where it is (`PassSeatWall`, the
  slid try's `AlongPass`), built the way the turn planned was (for the pivot, a front implement's centre or sized for a
  trailed implement), as far as `CropEdgeRoom` (Models) allows: the implement's working width (`ImplementSweptPath`, its
  centre and its heading) off the crop (the operator's headland line, `TickContext.WorkHeadlandLine`) wherever it is not
  straight on a pass (its centre within 0.15 m of its own line and its heading within 3°), and straight on the next pass
  the line entry's straight (`LineEntryStraight`) before it comes onto the crop, with `NearCropMargin` (0.5 m) to spare; up
  to five turns built (`NearCropMaxTries`), each held to every check a turn is held to. The room is measured on the path
  planned and on the path as steered, the smaller (Sourcery on fork #431): Pure Pursuit aims ahead, so it starts the turn
  early and comes onto the next pass gradually, and the path is driven in the U-turn speed warning's model
  (`UTurnSpeed.Run` with its `driven` track, `UTurnSpeed.TractorOf`: the app's own U-turn steering, the operator's
  look-ahead and gains, the wheels 0.2 s late at the measured wheel speed) at the tractor's speed plus 1 km/h
  (`NearCropSpeedHeadroomKmh`), at least `NearCropDriveKmh` (8 km/h), kept with the turn (`TurnPathResult.NearCropKmh`):
  a turn moved near the crop and not yet started is planned again once the tractor goes faster than that (the state
  machine's `_nearCropPlanned`; Sourcery on fork #466: faster, Pure Pursuit starts the turn earlier); a drive the model
  loses moves no turn. Measured on the plan alone, the 8 m rear boom's turn
  was moved 14.4 m, and steered at 8 km/h the boom was 4.0 m over the crop while it turned and came back over it 4.3 m
  before it was straight. The width is looked at every 0.5 m and at every corner of the crop ahead of it, and a width that
  crosses the crop's edge is over it (a tongue of crop between two points was missed), and so is the ground the width
  sweeps from one point of the path to the next, from the last one straight on the pass (`SweepRoom`: an end's track
  across an edge of the crop, or a corner of the crop between the two widths; the path's points can be metres apart,
  Sourcery on fork #466); behind a trailed implement the
  pivot is driven on five times its trailing lengths, 40 m at least (`CropEdgeRoom.TailFor`: a big trailed sprayer 10 to
  12 m behind its pin was never straight within 40 m). Taken when it leaves the pass
  `NearCropMinGain` (1 m) or more earlier (`TurnPathResult.NearCropGain`, a `[YouTurn] Near the crop` log line with the
  rooms as planned and as steered); otherwise,
  and at an obstacle, for a turn an obstacle seated back, the teardrop, a K-turn and the simple fallback, the turn as
  planned. A turn planned and not yet driven is planned again when the setting, the headland section control or the
  straight change, or anything the room is measured with: the tractor and its U-turn steering as the model drives it
  (`UTurnSpeed.TractorOf`), the implement's place (`RigGeometry.Stamp`) and width (`EndKey`, `UTurnStep`'s
  `_youTurnNearCrop`, `NearCropStamp`: the straight too, which it missed, and the rest, Sourcery on fork #466). On the
  test field (a 24 m headland, the turn line 1.5 m from the fence, R 5.4 m): an 8 m rear boom's turn leaves the pass
  6.3 m earlier (as steered, the boom comes onto the next pass gradually: 14.4 m measured on the plan alone), a trailed
  drill's 3.7 m; a front boom
  4.7 m ahead, planned for its centre, comes onto the next pass at an angle and is straight only about 12 m on, so a 24 m
  headland leaves it no room (the turn stays at the turn line) and a 36 m one 6.7 m. In the cloud simulator on Couto da
  Ribeira (Renato's 8 m front boom 4.7 m ahead, planned for its centre, the 24 m headland, 8 km/h; before the path as
  steered was measured): 10R onto 8R the boom
  leaves its pass 2.8 m past the crop where it left it 10.1 m past, and 8R onto 6R, in the north-west arm where the passes
  meet the fence at a slant, 60 m past where it was 103 m; 13R onto 15R (a fence's bump beside 15R) and 6R onto 4R (an S)
  stay as they were. As driven the boom starts to turn a metre or two before the plan: on 10R its end was 0.8 m over the
  crop's slanted edge for half a second, turned 1°. After Sourcery's review of fork #514 (5 Dec 2026): between two
  points of the path the implement is turned about the one centre that takes it from one to the next, 2° at a time
  (`CropEdgeRoom.SweepBetween`, `MaxSweepTurn`): its ends draw arcs, and an end 10 m from the centre, turned 45° between
  two points, was 0.76 m outside the straight line looked at; the turn as planned at the turn line is kept with the turn
  moved (`TurnPathResult.NearCropAsPlanned`), and when the tractor goes faster than the turn was measured at less than
  20 m before the turn starts or 30 m before the end of the pass (`NearCropReplanRoom`), it takes the moved turn's place
  instead of being planned again (dropped within the last 10 m, no turn was planned again and it was missed), as it does
  for a turn built over GPS cycles that the tractor sped up during (`BuildTurnPath`). Tests: `NearCropTurnPlanTests`,
  `CropEdgeRoomTests` (Models), `YouTurnTrackSwitchTests` (`TurnsNearTheCrop_...`), `ToolProfileUTurnTramTests`.

Key parameters:
- `UTurnDistanceFromBoundary` - the turn line's distance in from the fence: the turn keeps the tractor inside it (not the implement, as AgOpenGPS). Never negative (the setter makes it 0: a negative one put the turn line outside the field), and a value that is no number is the default, 2 m
- `UTurnRadius` - the operator's turning radius (never filled in from the tractor). **Never tighter than AutoSteer steers** (fork only; the Maxxum, 5 Dec 2026: a 4.3 m radius with Max Steer Angle 23° on a 2.7 m wheelbase, 6.4 m, ran 2.8 m wide): under wheelbase / tan(Max Steer Angle), no automatic or manual turn is made and the operator is told the radius that is (`YouTurnStateMachine.RadiusTighterThanSteered`). After Sourcery's review of fork #572 (5 Dec 2026): Max Steer Angle 0 or less, or no number, turns no wheels and refuses every turn (it read as no limit); a turn planned and not yet driven is dropped, and planned again or refused, when the radius, the wheelbase or Max Steer Angle change (`SteeringStamp`, `_plannedSteering`; a turn being driven is left alone; `EndKey` holds the two); a manual turn refused drops the automatic turn planned before it. After Sourcery's review of fork #574 (5 Dec 2026): the stamp is the steering as the cycle first read it (`_cycleSteering`), before the radius is checked and the turn built: the settings are changed from another thread and a build takes up to a quarter of a second, so stamped once built, a turn built while a setting changed was kept as made for the new one; the turn as planned put in a near-crop turn's place keeps the stamp of its build; and the steering is looked at once more as a turn starts (`DropTurnOfAnotherSteering`: on its path, made from here, or by the button, which then says to press again), as a turn being driven is left alone. Tests: `UTurnRadiusTighterThanSteeredTests`, `NearCropTurnPlanTests` (`The_turn_as_planned_is_not_taken_for_a_steering_changed_since_it_was_built`)
- `UTurnExtension` - the legs' length into and out of the arc
- The headland's width plays no part in the turn: with a headland narrower than the turn is deep, the turn leaves its pass inside the headland line, still working ("Headland too narrow for this U-turn").

## A front implement round a bend
AutoSteer steers the pivot on the line; an implement fixed `h` ahead of it (`ToolMount.FrontFixed`,
`RigGeometry.AttachX`: the vehicle's front hitch plus the tool's working point from it) runs outside a bend of radius R by √(R² + h²) − R. `FrontToolLine.Steered` moves each point of
the line steered (after the Go around bend; a closed pass's points one for one, so `PassUnfit` still lines up; an
open pass first gets a point every metre near both ends of each straight stretch, all along a short one, `WithPointsNearStretchEnds`:
a pass bent round Go around trees is straight between its bends, and moved one for one the stretch after a bend ran
slanted, the tractor and the boom 0.40 m beside the pass for 100 m on a tester's field) towards the
bend's centre by R − √(R² − h²), the pivot's bend never tighter than `Vehicle.MinTurningRadius`; R is measured over
`max(h, 3 m)` either side of the point half way to the implement, headings over 2 m chords (a loop's ends overlap a
little where it starts). That is a closed pass's line. An open pass's line is the one the implement's pull draws
(`FrontToolLine.TowedShifts`): the implement walked along the pass in the way it is driven, the pivot following it
as a trailer follows its hitch, `h` behind; on a steady bend that is the same √(R² − h²), and it also holds through a
short S, which the window above averaged out: round a Go around tree (out of the pass at 45° and back, 6 m bends) the
Maxxum's boom 4.8 m ahead cut the first bend by 1.5 m and sprayed 3 m² inside the tree (the farm job harness on a
tester's field). Back on a straight stretch the pivot comes onto the pass as e^(−s/h). The pivot's own turn in the pull
is held to `Vehicle.MinTurningRadius`: on a bend tighter than √(r² + h²) (a recorded curve's S; Go around bends for a
front implement are never that tight) the pull alone had the pivot turn on the spot, down to a 1.5 m bend on a 6 m S;
held, the implement leaves the pass as little as the tractor allows. A pass that doubles back tighter than that (a
hairpin at the turning radius) still loops, and an open line bending under 0.9 of the turning radius anywhere
(`FrontToolLine.TightestBend`, over 2 m chords) is not used: the pass is steered as it is. Cached per pass and per way it is driven in
`GpsPipelineService.FrontToolSteered`; a line with no bend (an AB line no tree bends) is steered as it is. The pass shown, the
implement's band and U-turn, line-entry and S paths are not moved. Rear and trailed implements are not changed.
Tests: `FrontToolLineTests` (`Round_a_go_around_tree_the_implement_stays_on_the_bend`, `An_open_pass_is_never_steered_tighter_than_the_tractor_turns`), `FrontToolCurveTests`. Fork only.

**The U-turn and the way onto a pass, drawn for the implement** (fork only). Those paths (the Scene's `UTurnPath`
and `EntryPath`: a U-turn, the way to the start of a pass driven or offered, the S onto a line beside a fence) are
planned and driven for the pivot. With a front implement (a combine's header too) the map draws them where the
implement's working centre goes: each point `RigGeometry.FrontToolReach` ahead along the path's own direction, and the
tool's offset to its side (`RigGeometry.PathOfPointAhead`, from `SceneProjector.WhereTheToolGoes`; the scene's
fingerprint holds both values, not rounded), so the line starts at the implement
and runs outside every bend of the pivot's path (4.7 m ahead on a 5.4 m turn: a 7.2 m circle, 1.8 m outside). Drawn
for the pivot, the green line ran through the rear axle and the boom's centre was beside it all the way round (a
tester's simulator, Couto da Ribeira, 26 Nov 2026: "the line drawn is not the boom's centre"). Only the drawing: the
path steered, its checks and `GpsCycleResult` are the pivot's, and the way to a recorded path is drawn as it is.
In the simulator (the tester's field, a turn from 22R onto 20R at 7.5 km/h) the boom's centre ran 0.28 m from the path
drawn on average and 0.85 m at worst, where the turn starts (the steering's own error in a tight turn, times the 4.7 m
to the boom); from the rear axle's track, 0.90 m and 2.13 m. Tests: `PathOfPointAheadTests` (Models), `FrontToolPathOnMapTests` (RemoteServer).
**A trailed or TBT implement** is drawn the same way (fork only; a tester sowing with a semi-mounted drill asked for
"the implement's working line, not the tractor's", 26 Nov 2026): the paths are drawn where its working centre goes,
`ImplementSweptPath.Compute`'s `ToolCenter` for the pivot's path (the model the U-turn's own checks follow the
implement with: in line behind the path's first point, then pulled from point to point; the tank first for a TBT tool,
the tool's offset to its side), so the line starts at the implement, runs inside every bend and comes onto the next
pass gradually. His drill (wheels 4.15 m behind the pin, discs 1.6 m ahead of the wheels, the pin 1.54 m behind the
rear axle): 1.1 m inside a 6 m turn. The scene's fingerprint holds the hitch, the tool's and the tank's lengths and
the offset. An implement fixed behind the tractor is drawn as planned. Only the drawing: the turn is planned for the
tractor, unless its exit is swung for the implement (*The U-turn's exit swung wide for a trailed implement*, below).
Tests: `TrailedToolPathOnMapTests` (RemoteServer). Fork Extras › *Map drawings* off: both are drawn as planned, for the
pivot, as official (*The Fork Extras page*, above).
**A drawbar of no length is refused** (*Trailing hitch*, *Tank trailing hitch*: 0.1 m at least, `SettingRules`, as official):
0 was taken, and the implement was then placed some 4 m from where it is (the harness round of 24 Dec 2026). Test:
`SettingRefusalCommandTests` (`A_drawbar_of_no_length_is_refused`).
**A trailed implement's largest angle to the tractor** (Tool › Hitch › *Largest angle to the tractor*, shown with a
trailing or TBT tool; `ToolConfig.TrailingMaxAngle`, degrees, `tool.trailingMaxAngle`, saved with the tool profile as
`trailingMaxAngle`, the Config frame's f64 after *Passes over low obstacles*; 0, the default, is no limit, as before,
and 0 in an AgOpenGPS profile read in; otherwise 10 to 100°; fork only): where the drawbar touches a rear tyre. The
tool's position holds the implement's heading there (`RigGeometry.HoldTrailedAngle`, in `ToolPositionService` after
AgOpenGPS's jackknife spring-back, which still acts on a jump of the heading; a TBT tool's tank against the tractor),
as the tyre pushes the real one round with the tractor, and `ImplementSweptPath` holds it the same (`ToolGeometry.MaxAngle`), so the
U-turn's checks and the paths drawn for the implement follow what the map shows, and so does the way through the
headland (`RigFootprint`'s `Advance` and `ImplementPoints`); a trailed turn's open arc is widened where the implement
would settle past it (`TrailedOpenTurn.OpenRadius`, `SteadyAngle`: the drawbar kept off the tyre, within the arc's most);
`RigGeometry.Stamp` and the scene's fingerprint hold it (Sourcery on fork #439). On full lock the model went past it: with the tester's drill (pin 1.70 m behind the axle, wheels
4.15 m behind the pin) on a 2.7 m wheelbase at 35° the angle settles near 104°, so the drill was drawn folded over the
tractor (1 Dec 2026); in a U-turn at the turn radius it stays far under (about 57° at 6 m). Tests:
`TrailedMaxAngleTests` (Models), `TrailedMaxAngleToolPositionTests`, `TrailedMaxAngleProfileTests`.

**The U-turn planned for a front implement's centre** (U-turn tab › *U-turns planned for*: The tractor / The front
implement, shown with a front tool; `GuidanceConfig.UTurnForFrontTool`, `uturn.frontTool`, saved with the tool profile
as `youTurn.forFrontTool` (an AgOpenGPS profile read in has it off, `AgOpenGpsSettings.ApplyToStore`), the last byte of the Config frame's U-turn part; **off by default**; fork only). With it on and
a front-fixed tool 0.5 m or more ahead (`YouTurnCreationService.FrontToolPlanFor`, `FrontToolPlan`,
`YouTurnCreationService.FrontTool.cs`), the automatic turn's shape (the legs along the two passes, the arc, a wide turn's
run along the turn line) is the path of the point `h` ahead on the tractor's centre line, at √(R² + h²), the radius of its
circle when the tractor turns at the U-turn radius R: the generator is given that point as its position and that radius
(`BuildCreationInput`), so the implement's centre is held to the turn line and goes from one pass onto the next along
them. The pivot's path is the one that takes the implement along it (`RigGeometry.PivotPathBehind`: the pivot follows
the point as a trailer follows its hitch, never tighter than R, into a bend and out of it gradually), a point for a
point. That path is the one steered, checked (the implement's sweep against a hard fence, the obstacles, the start
ahead of the tractor) and kept as `TurnPath`, so the guards, the state machine and the map read it as before
(`PathOfPointAhead` of it is the implement's path again). `ArcStart` is where the pivot leaves the pass,
`TurnPathResult.ToolLeavesPassAt` where the implement does (the "Headland too narrow" test and the end of the pass left
to do read that one). After the implement's arc the tractor is still at an angle to the next pass (41° with h 4.7 m and
R 5.4 m; 16° a reach on, 6° two reaches on, under 2.5° three), so the exit leg is at least `FrontToolPlan.MinExitLeg`
(3.5 h + 6 m), and the exit looked at past the path's end is shorter by what the path runs on further
(`ExitReachFor`: the same place on the next pass). A manual U-turn (`ManualArcPathFor`: the implement's Dubins path at
that radius, from 4 m ahead of the tractor or half a metre ahead of the implement if that is further on, to the next
pass, and on along it for `SettleLeg`, 3 h + 4 m) and the way to the start of a pass (`EntryWay`: the implement's centre
joins the pass where the tractor's way would, a reach more before the crop, and runs on until the tractor is on the
pass too) are planned the same way. **Never no turn where there was one**: where no such turn is made (it does not fit,
a hard fence or an obstacle stops it, the implement's centre would leave the field, or the tractor could not drive the
pivot's path: a bend under 0.9 R, the tolerance `FrontToolLine.TightestBend` is read with, or more than 0.5 m beside the pass where the path ends, `PivotPathFor`), the turn is
planned for the pivot, as without the choice, and the log says so (`CreateTurnPath`, `CreateManualArcPath` and
`PlanLineEntry` each try the implement first). **Not onto a short pass** either: the implement's turn goes on along the
next pass further than the pivot's (7 m on the tester's rig), and the turn at the other end of that pass must still start
ahead of the tractor. An automatic or manual turn is the implement's only with `FrontToolPlan.NextTurnRoom` (the U-turn
radius plus the 30 m a turn may be seated back from a hard fence, `MaxExtraSetback`: 35.4 m) of the next pass left
inside the turn area past the end of its path (`PassLeftAfter`, the turn lines where they are; a manual turn: from the
fence and the obstacles, the U-turn distance more); on a shorter pass, for the pivot. On a tester's field (Eucaliptal,
the farm job harness, 26 Nov 2026) the turn onto a very short pass handed over to the line later than the pivot's does,
the next turn would have started 3.3 m behind the tractor (2 m ahead is the least), and the job stopped with "U-turn
blocked", where with the choice off both turns were made. A K-turn, the simple fallback and the S onto a line beside a fence are
planned for the pivot. Rows wider than twice the implement's radius get the wide turn (`PlannedTurnRadius`). An implement
shifted to one side is planned by the point ahead on the tractor's centre line (the pass lines are the tractor's): its
own centre runs beside that path by its offset and lands on its own pass (the passes are laid with the offset), and on
a turn away from the side it is shifted to it goes that much past the turn line; the hard fence is checked with the real
implement. A turn planned and not yet driven is planned again when the choice or the reach changes (`_youTurnFrontReach`:
the plan's reach, 0 for the pivot; `EndKey`); a way to the start of a pass being driven is not, as a turn being driven.
What changes on the ground (a tester's sprayer: an 8 m boom 4.7 m ahead, R 5.4 m, the turn line 1.5 m from the fence):
planned for the pivot, the boom's centre went 1.75 m past the turn line (over the fence) and 1.7 m past the next pass,
and came back to it at a 41° kink the steering can't follow; planned for the implement it stays inside the turn line and
never crosses the next pass. The cost: the tractor turns off the pass a reach before the implement leaves it (a turn has
to be planned a reach earlier), rows nearer than twice the implement's radius (14.3 m) take a wider bulb, and the boom
comes square to the next pass over about three reaches (14 m), where planned for the pivot it is square from the arc's
end. Tests: `PivotPathBehindTests` (Models), `FrontToolTurnPlanTests`, `FrontToolManualTurnTests`,
`ToolProfileUTurnTramTests`.

**The U-turn's exit swung wide for a trailed implement** (U-turn tab › *U-turns planned for*: The tractor / Implement:
wide exit / Implement: whole turn (the paragraph below), shown with a trailing or TBT tool; `GuidanceConfig.UTurnForTrailedTool`,
`uturn.trailedTool` 1, saved with the
tool profile as `youTurn.forTrailedTool` (off in an AgOpenGPS profile read in, as the front implement's), the Config frame's byte after the front implement's; **off by default**; fork
only). A turn ends where the tractor is on the next pass; a trailed implement cuts inside the turn and is then still at
an angle to the pass, which it joins as e^(−s/L) (the tester's drill, wheels 4.15 m behind the pin: within 5 cm of the
pass 16.5 to 18.7 m past the top of the turn, within 2 cm 20 to 22 m). With the choice on, `CreateTurnPathFor` finds the
turn exactly as before (the same seat, every check), then `ExitSwingFor` (`YouTurnCreationService.TrailedTool.cs`)
replaces its exit by the one a driver makes with a trailer (`TrailedExitSwing.Apply`, Models): the path is kept up to
the top of its last arc; from there a straight, the arc carried on past the pass's direction by the swing angle and a
counter-arc of that angle back onto the pass, all at the U-turn radius (the tractor never turns tighter than planned),
then at least 6 m of the pass (`LegAfter`). The straight follows from the angle (the counter-arc must end on the pass;
from a top square to the passes it is 2R(1 − cos swing), which is also how far the tractor goes past the pass), and the
angle is the one that leaves the implement's heading on the pass's where the counter-arc ends (a trailer has one state,
its heading, so one number is enough), found by a scan and a bisection with the implement followed along the path at
0.1 m (`ToolHeadingAt`: at the path's own half metre the following is a degree or two out). That drill at a 4.3 m
radius: a swing of 39 to 42°, the tractor 2.0 to 2.2 m past the next pass, the drill on the pass (within 5 cm, square)
5.2 to 5.7 m past the top of the turn. An omega's own counter-arc is taken off first; a turn that already swings as
much (a keyhole onto the neighbouring pass at that radius: 48°), or needs under 5° (`MinSwing`) or over 60°, is left
alone. The new exit is held to the turn's rules: the tractor in the workable part of the turn area
(`IsPointInsideTurnArea` 0 and not `IsPointBlockedForTurn`; where the tail from the arc's top leaves it, at a slanted
turn line, it is tried from further round the arc), its leg within 0.3 m of the next pass as steered
(`_bentDestination`: a curve or a Go around bend there is joined as planned), not past the end of the next line
(`TurnLanding.PastLineEnd`), the implement the distance from a hard fence and from a hard obstacle the turn is made at
(`TurnClearance`, given to `Apply` as `fits`: a swung exit that takes the implement nearer is tried from further round
the arc too, where the straight heads away from the fence; refused outright, the Sagitta turn at Couto da Ribeira's hard
fence stayed as planned), and `ClearsTurnObstacles` with the exit looked at as far along the pass as the planned turn's
(`SwingExitReach`). **Never no turn where there was one, and never a turn seated elsewhere**: where the swung exit
breaks a rule the turn stays as planned for the tractor, and the log says why. `TurnPathResult.ExitSwing` holds what was
done. A turn planned and not yet driven is planned again when the choice, the implement's lengths or the U-turn radius
(the swing's arcs are made at it) change (`TrailedSwingStamp`, `_youTurnTrailedSwing`; `EndKey`). A K-turn, the simple fallback, a manual U-turn and the way to
the start of a pass are planned for the tractor. The map draws the implement's line from the swung path (the paragraph
above). In the simulator (Couto da Ribeira, a hard fence, 60R onto 62R at 6 km/h, that drill): the drill within 5 cm of
the next pass 16.5 m past the top of a keyhole turn as planned for the tractor and 7.1 and 9.0 m swung (two drives),
18.7 m and 8.3 m on a Sagitta turn; the tractor 1.3 to 1.6 m past the pass (2 m planned: the simulated steering cuts
the swing), the largest angle between tractor and drill 83° and 75° (keyhole), 80° and 69° (Sagitta). Not driven on a
tractor yet. Tests: `TrailedExitSwingTests` (Models), `TrailedToolTurnPlanTests`, `ToolProfileUTurnTramTests`,
`YouTurnTrackSwitchTests`.

**The whole U-turn sized for a trailed implement** (the same row's third choice, *Implement: whole turn*;
`GuidanceConfig.UTurnTrailedOpen` with `UTurnForTrailedTool`, `uturn.trailedTool` 2, saved with the tool profile as
`youTurn.trailedOpen` (off in an AgOpenGPS profile read in), the Config frame's same byte, 2; **off by default**; fork
only). The swung exit leaves the turn itself as planned for the tractor: the tractor on the U-turn radius drags the
implement round a much tighter circle (the tester's drill, the tractor on 4.3 m: the discs on 2.5 m, the drawbar up to
85° to the tractor on a long arc, beside the rear tyre). The tester saw it in the drawing and gave the rule (26 Nov
2026): the implement does the work, so the implement commands the turn and the tractor drives what that takes. With
this choice the U-turn radius is read as the implement's. In a steady turn every part of the rig runs on a circle about
one centre (the pin √(pivot² + hitch²) from it, the implement's wheels √(pin² − drawbar²), its working centre √(wheels²
+ its distance from them²)), so the tractor's arc is opened to the radius that puts the working centre on the U-turn
radius (`TrailedOpenTurn.OpenRadius`, Models; that drill: 5.55 m; never more than 1.5 times the U-turn radius,
`MaxOpenShare`; opened by under 0.25 m, `MinOpen`, it is not used), and the swing back onto the pass is part of the
turn. By how far apart the passes are (`TrailedOpenPlanFor`, `YouTurnCreationService.TrailedOpen.cs`):
- **Up to twice the open radius, one shape** (`TrailedOpenTurn.Solve`, `Shape`): a quarter circle out of the pass, a
  straight along the top when the passes are further apart than the arcs reach, the arc on round to the pass's
  direction and the swing past it, and a counter-arc of that angle at the U-turn radius onto the pass. The counter-arc
  must end on the pass, which gives the arc's radius for a swing s, (d + R(1 − cos s)) / (1 + cos s), held to the open
  radius (the rest is the top straight); the swing is the one that leaves the implement's heading on the pass's where
  the counter-arc ends, found by a scan and a bisection with the implement followed at 0.1 m. The scan starts at the
  least swing that fits (the arc at the U-turn radius itself), then every whole degree: started at the first whole
  degree, a swing within a degree of the least one was missed and those passes had "no shape" (the farm's Puma, 5.4 m,
  with that drill and two rows skipped, 9.15 m: none, with a shape at 9.10 and at 9.20 m; the farm job harness, 27 Nov
  2026; the shape missed is the tractor's own arc opened by under 5 cm, so the turn made was nearly the same). The generator seats that
  shape as it seats its own arc (`YouTurnCreationInput.OpenShape`, `CreateCurveSagittaTurn`: slid to the turn line, no
  omega in its place, not started on a Go around bend), with the exit leg shorter by how far the shape runs on along
  the pass (`Shape.RunsOn`, in `AddCurveSequenceLines`, never under `TrailedExitSwing.LegAfter`; from the operator's
  extension or, with none set, from the leg the generator works out): the path ends where the planned turn's does.
- **Further apart, the wide turn** made at the open radius (`TurnRadius`), its exit swung by `ExitSwingFor` with the
  last arc carried on at the open radius and the counter-arc at the U-turn radius (`TrailedExitSwing.Apply`'s
  `counterRadius`).
- **Nearer than the shape exists** (the implement would be past square at the end of every such turn; that drill:
  under 6.3 m, so the neighbouring 3 m pass and one row skipped; the Puma at 5.4 m: under 9.05 m): the turn as with *wide exit*. A keyhole opened
  to that radius would be about 4 m deeper (12.6 m against 8.9 m with one row skipped), so none is made.

**Never no turn where there was one**: `CreateTurnPath` tries the open turn first (`CreateTurnPathFor`'s `open`: held to
every check a turn is held to, its refusals logged as detail, not as warnings); with none (it fits nowhere, a hard
fence, an obstacle, the wide turn not built or its swing refused, a hand-over past the end of the next line, a turn of
no U-turn's shape, a path whose smoothing leaves a bend under 0.9 of the U-turn radius, `OpenTurnBendsTooTight`, read
as a front implement's turn is) the turn is planned as with *wide exit*, and that failing, for the tractor.
`TurnPathResult.OpenRadius` and `OpenShape` hold what was done. `PlannedTurnRadius(config, offset)` is the radius of the
turn made for passes that far apart (the landing's wide-turn test: the open radius only where the open turn exists for
them, else the U-turn radius, as nearer than the shape exists or with an implement no swing squares up), and without an
offset the widest (the opening's room); the shape sized for a spacing is kept (`OpenShapeFor`, by implement, U-turn
radius and spacing: sizing one follows the implement along some eighty shapes, and the landing test asks on every look
at a pass). The two flags are set together by `GuidanceConfig.SetUTurnForTrailedTool`, in the order that leaves the
choice in force the old one or the new one at every moment (the GPS cycle reads them while a screen sets them). A side
offset of the implement is left out of the open radius on purpose (the drawbar's angle does not depend on it). A turn
planned and not yet driven is planned again when the choice changes (`TrailedSwingStamp`, `EndKey`). A
K-turn, the simple fallback, a manual U-turn and the way to the start of a pass are planned for the tractor.
As planned (the planner's tests, a synthetic field, that drill at 4.3 m): two rows skipped (9 m), the largest angle
between tractor and drill 76° for the tractor, 77° with the exit swung, 66° whole turn, the drill on the pass 18.3, 5.4
and 7.1 m below the turn's top; three rows skipped, 74° swung and 61° whole turn. The cost: the turn leaves the pass
about 1.1 m earlier, and the drill is on the pass 1 to 2 m later than with the exit swung alone. As driven in the
simulator (Couto da Ribeira, a hard fence, from 60R at 6 km/h, that drill; the whole turn seated 1 m further in, the
drill kept the distance from the fence): two rows skipped, keyhole and Sagitta alike, 71°, 65° and 65°, the drill
within 5 cm of the pass 18.5, 8.0 and 7.2 m past the top, the tightest 2 m of the tractor's track 3.7, 3.7 and 4.8 m
(the simulated steering rounds the swung exit off, so there the two choices differ in the bend the tractor has to
make, not in the angle); three rows skipped, the swung exit alone was refused at that fence (61°, 19.4 m, as for the
tractor) and the whole turn was made: 54°, 8.7 m, the tightest 5.0 m against 3.9 m. Not driven on a tractor yet. Tests:
`TrailedOpenTurnTests` (Models), `TrailedOpenTurnPlanTests`, `ToolProfileUTurnTramTests`, `YouTurnTrackSwitchTests`.

**Following the moved line** (`FrontToolFollower` in `Services/Track`, applied after `CalculateGuidance` in
`GpsPipelineService.CalculateTrackGuidance`; fork only). Pure Pursuit aims at a goal the look-ahead ahead, so it starts
each bend early and leaves it early: a few centimetres at the pivot, but the implement h ahead swings out by h times
the heading taken early. On the curve of `FrontToolFollowerTests` (a straight, a quarter bend right, a straight, a
quarter bend left) an 8 m boom 4.9 m ahead (the Puma) ran 9 to 12 cm off the pass where a 20 m bend starts and ends,
and a 35 ft combine header 3.56 m ahead (a tester's combine) 25 cm round a 10 m bend, the middle of each bend on the
pass. On a line moved for a front implement, with Pure Pursuit, going forward and no U-turn driven, the wheels are set
for the line's own curvature at the pivot, taken `LeadSeconds` (0.2 s) of travel on as the wheels answer late, less the
pivot's distance off over L² and 2 sin(heading off) over L, L the look-ahead the operator tuned at no cross-track
(`GoalLookAheadFor(speed, 0)`: critically damped over Steer Response), plus the side-hill term, within Max Steer Angle;
the integral is not used. It is blended with Pure Pursuit's angle: alone within 0.5 m and 10° of the line, Pure
Pursuit alone past 1 m or 20° (joining a line, a pass moved: as before). On the same curve: 2 to 4 cm and 9 cm; a
receiver's noise (2 cm, 0.5°) moves the wheels about 10 % more from one fix to the next; joining from 2 m beside the
line is the same. `GoAroundSpeed`'s model of Pure Pursuit is cautious for a front implement since. A line not moved (an
AB line no tree bends, a rear or trailed implement) is steered by Pure Pursuit as before. `FrontToolFollowerEnabled`
(on) is there for the tests that compare the two. Tests: `FrontToolFollowerTests`, `FrontToolFollowerUnitTests`.

## Show all lines
The right bar's *Show all lines* button (`#rn-alllines`, `js/all-lines.js`, a Bar Buttons entry `allLines`; fork only; T asked
17 Dec 2026) shows every saved AB line and curve of the field at any zoom, each as recorded (no offset pass), so a screen
zoomed out can pick any line by a tap. Pressing it sends `lines.request`; the host answers every screen with the AllLines frame
(type 102, `WireCodec.EncodeAllLines`, `SceneProjector.BuildAllLines`: every guidance track, hidden ones too, never a recorded
path or contour strip, the index the field list's, as `track.select` takes) and the page then draws them
(`drawAllLinesSk`: the shown ones in one path, hidden ones grey and dashed in another, the picked one thick yellow, so 20 long
curves are three strokes; drawn from `drawnPts`' copy, an AB line from `extendAbLine`). A tap picks the nearest line within
32 px on the screen (`allLinesTap`, hidden ones too), and a box names it: *Use line*, or *Unhide* for a hidden one (it unhides and, with AutoSteer off, uses it), and
*Cancel* (the highlight goes, the view stays). Use sends `track.pickAny|index[,1]`: the host shows a hidden line when asked, then
chooses it as the Tracks list does (`SelectTrackAt`). **With AutoSteer on the view works for looking and tidying** (T, 21 Dec 2026): the lines are sent, drawn and picked out as always; *Use line* is dimmed and says "Turn AutoSteer off to use a line" (`alSteering`, `js/all-lines.js`), and the host still refuses `track.pickAny`. *Delete line* and *Unhide* (a hidden line's button, sending `track.setVisible|index,1` only) work for any line but the one engaged on: the host refuses `track.delete` and `track.setVisible` for the active or selected line while AutoSteer is on, with the toast "Can't change the line you're steering on". The view closes only when the field changes or the screen loses control. **A far AB line can be
picked from any view** (same day): `allLinesScreenDist` cuts each piece at the camera's near plane in the world before projecting;
an AB line goes 3 km past its ends and, in a tilted view, one end is behind the camera, so the whole piece was dropped and the line
could not be tapped. The button shows whenever a field is open, outside contour, even with no line (then it says so); the cycle and auto-track buttons the same, from the first frame (T, 17 Dec 2026).
Speed (a field of 20 curves of 2,000 points and 6 AB lines, headless Chromium on SwiftShader, the CPU drawing worst case):
24 frames a second with the view off, 21 on, 18 to 21 zoomed out. Tests: `AllLinesTests`, `BarButtonsPageTests`.

## Going around obstacles
Inner boundaries chosen as *Go around* (`ObstacleAction.GoRound`) bend the pass round them
(`ObstacleDetour` in `Services/Track`). Each is grown by half the implement (and its offset, or half
the tractor's track if wider) plus the safety margin, and the pass is moved sideways as far as the
grown outline reaches across it, on the side needing the smaller move; obstacles close together
along the pass are gone round together, on one side. The sideways offset rises no steeper than 45°
and is rounded (Lasry-Lions: parabolas of 2R over it, then of R under it) so the bend is as short
as the curve radius allows and never less than the obstacle needs. The radius and the margin are
U-turn settings saved with the tool profile (`GuidanceConfig.GoAroundRadius` / `GoAroundMargin`,
`uturn.goAroundRadius` / `uturn.goAroundMargin`; 6 m and 1 m by default; 1-50 m and 0.3-10 m, held to
that when a profile is read too). A trailing or TBT
tool adds how far its working centre settles inside a curve of that radius (`ObstacleDetour.TrailedCutIn`,
the `ToolPositionService` geometry) to the margin, since round the obstacle the inside is its side. A
bend that enters another grown obstacle, a *U-turn* obstacle, or comes closer to the field's edge
tries the other side; with no room either way the obstacle is driven through and the operator gets a
toast (`GpsCycleResult.ObstacleNotice`). A bend also keeps the implement out of every *U-turn* obstacle
it passes (never nearer than half the implement, unless the pass itself already runs nearer), and an
obstacle whose outline could not be grown and lies across the pass is told as one with no room. The bend
is built once per pass and cached (the key holds every corner of every obstacle and of the field's edge,
`BoundaryPolygon.OutlineStamp`); it is the line
steered (`CalculateTrackGuidance`), the line shown and the light bar's line, AutoSteer on or off.
U-turn planning and pass numbering keep the straight pass.

**One answer for a pass, whoever asks** (fork only). The pipeline asks for an AB pass's bend with its two points,
the U-turn planner with a point every 2 m across the field, and each gets a bend of its own. The stations along the
pass (every `SampleStep`, 0.25 m) were counted from the first point given, so the two sets lay up to 0.25 m apart,
and where the answer hangs on one point they differed. On a tester's field (Couto da Ribeira, 26 Nov 2026, the
simulator, an 8 m front boom) pass 25R clips 3 m of one obstacle and, 14 m before the fence, the tip of another: the
second one's bend was 4.7 mm off the pass at a station 14 mm outside the fence for the pipeline (a bend out of the
field: no room, and no room on the other side) and back on the pass there for the planner. The pipeline steered the
pass straight, the planner had a bend round both and planned no U-turn before them, and the hard obstacle guard took
AutoSteer off ("the implement is heading into Inner 1"). Three changes in `ObstacleDetour`: a straight pass is
measured from a fixed place on its own line (`Frame.StraightStart`), so both get the same stations and the same
bend; a bent point within 5 cm of its place on the pass is on the pass for the field's edge (`EdgeTail`: the last of
a bend's rounding where the pass itself leaves the field); and an obstacle with no room on its other side either is
not gone round, it alone, the obstacles going round with it keeping their side (sent to the other side with it, the
first obstacle had no room there and was not gone round either). Tests: `ObstacleDetourTests`
(`A_straight_pass_gets_the_same_bend_whatever_points_it_is_given_by`,
`A_bend_ending_at_the_fence_is_judged_the_same_whatever_points_the_pass_is_given_by`,
`A_bend_back_on_the_pass_at_the_fence_but_for_its_last_millimetres_is_made`,
`An_obstacle_with_no_room_either_side_does_not_take_away_the_bend_round_the_one_before_it`).

**A pin after its obstacle is passed** (fork only). A pin (the side the tractor is going round an obstacle,
`GoAroundPasses`) held every pass until the tractor was further from the grown obstacle than its bend reaches
(`RoundedObstacle.Reach`: the bend's lead plus 2 m), and was let go only after the pipeline had asked for its bend.
On a tester's field (Couto da Ribeira, 26 Nov 2026, the simulator, an 8 m front boom) the bend round Inner 5 on
pass 19 reaches 84 m: the U-turn at the end of the pass handed over 67 m past the obstacle, on pass 17, which runs
through the middle of the same obstacle with room only on the other side (the pinned side needs more than
`ObstacleDetour.MaxOffset`). Pass 17 was "blocked": "No room to go around Inner 5 on this pass: U-turn before it",
the turn made before the obstacle and 319 m of the pass left to do. Now a pin whose obstacle the tractor has driven
on past (`Pin.Passed`: all of the grown obstacle behind the pivot along the pass, the way the tractor goes, by
`PassedSlack`, 2 m, plus how far the rig reaches behind the pivot, `RigBehind`; measured along the way the pass
runs by the obstacle, `PassHeadingBy`; going forward only: backing up, what trails is the tractor's front and a front
implement, so the pipeline gives no heading then and nothing is passed) holds only the pass being driven (the line
steered now, followed through its nudges and snaps: one within half a pass of the last), so the line under the tractor
never changes. It holds no other pass: the planner's next pass is bent on
its own side, and the pin is dropped when another pass is steered. `GoAroundPasses.LetGo` is called by the pipeline
before it asks for the bend it steers, so the first bend on another pass is made without the pins let go there, as
the planner's is. An obstacle already behind the tractor is not pinned; backed up until the rig is beside it again, it
is not passed any more. A turn started before the obstacle is passed keeps the pin, as before. A pin is kept by its
obstacle's place in the field's list, with the obstacle's outline (`Pin.Outline`): an obstacle deleted, added before
it, drawn again or given another choice puts another obstacle at that place, and the pin is let go at the next bend
asked for (`DropPinsOfOtherObstacles`) instead of giving its side to that one. **One object for both**: the pipeline
takes the planner's `GoAroundPasses` (`YouTurnStateMachine.GoAround`) when the host gives it none. The heads give one
to both (a host that gives the pipeline another gets a warning in the log); every scenario rig gave none, so each made
its own, the planner never saw a pin, and on the harness host the same pass 17 was steered straight (blocked) and
planned bent: no turn before the obstacle, and AutoSteer taken off by the hard obstacle guard 24 s on. Tests:
`GoAroundPassesTests` (`A_pin_of_an_obstacle_driven_past_holds_the_pass_driven_and_no_other`,
`A_pin_of_an_obstacle_driven_past_still_holds_a_snap_of_the_pass_driven`,
`An_obstacle_is_not_passed_while_the_rig_is_still_beside_it`, `An_obstacle_already_behind_the_tractor_is_not_pinned`,
`A_pin_is_let_go_when_another_obstacle_takes_its_place_in_the_field_s_list`), `GoAroundPinAfterObstaclePipelineTests`.

**Slowing down before a bend** (fork only). With AutoSteer on the line (Pure Pursuit), a bend round a Go
around obstacle within 6 s of travel ahead (15 m at least) that the tractor is too fast for is told once each time
it comes to it, with a sound (`SoundEffect.GoAroundSlowDown`): "Slow down to N km/h for the bend round Inner X"
(`GoAroundSpeedWarning` in `Services/Pipeline`, `GpsCycleResult.SlowDownNotice`, a `[Go around]` log line
with the numbers). Only a warning: nothing steers or slows. Too fast is cutting the bend into the obstacle grown
by the keep-out by more than the safety margin in force less 10 cm (`GoAroundSpeed.Allowed`), worked out by
driving the line steered in a model of the app's own steering (`GoAroundSpeed.Cut`: the Pure Pursuit goal the
look-ahead ahead, as `GoalLookAheadFor` on the line, the wheels 0.2 s late and at most 15°/s, a bicycle of the
wheelbase), once per line, obstacle, way and half km/h. N is the fastest whole km/h that keeps within it; none
from 2 km/h up: "Slow right down ... (raise the margin)". What cuts a bend is the look-ahead, which grows with
the speed and with Steer Response: on the obstacle rig a 5 m bend lost 0.2 m of its margin from 4 to 12 km/h
with Steer Response 3 and twice that with 4, while wheels turning at 15, 25 or 35°/s changed it by under a
centimetre. Stanley is not looked at. After Sourcery's review of fork #321 (6 Dec 2026): off the line the model
takes the look-ahead the pipeline would (`GoalLookAheadDistance.Of`: the hold times the Acquire Factor from 0.4 m off),
but only a factor above 1, which lengthens it and cuts the bend more; one under 1 (0.9 by definition) would tell a faster
speed, and with it the obstacle rig's 8 m front boom was told 11 km/h for a 5 m bend and kept 4 mm less than allowed.
The safe speed is looked for from the tractor's speed (from that less the tolerance a speed was missed), never from
over `GoAroundSpeed.FastestKmh` (60 km/h: a speed read wrong ran the model once for every km/h under it); on a lap the place along
it goes on across its seam (`GoAroundSpeed.Nearest`, `IsClosed`); an obstacle driven past is forgotten both ways, so
coming back the other way it is told again. Tests: `GoAroundSpeedTests`, `GoAroundSpeedRigTests` (its explicit `Table`
compares the speed told with the rig's own clearance by radius, margin, Steer Response and implement).

**Slowing down before a U-turn** (fork only; Fork Extras › *Slow down before a U-turn*, `ForkExtra.UTurnSlowDownWarning`).
Slow steering goes wide in a U-turn: wheels turning at 12°/s took the obstacle rig's tractor 1.8 m past a 6 m turn at
12 km/h, toward the fence, where the turn line keeps only the U-turn distance from boundary. With AutoSteer on, an
automatic U-turn planned and the tractor within 8 s of its start (25 m at least, `UTurnSpeedWarning`), the turn is
driven in a model of the app's own U-turn steering (`UTurnSpeed.Run`: the real `YouTurnGuidanceService` from the
turn's first point, a bicycle of the wheelbase, the wheels 0.2 s late at the tractor's wheel speed, the look-ahead of
the speed), once per turn and half km/h. Too fast is going past the turn's far end by more than the U-turn distance from
boundary less 0.1 m (`UTurnSpeed.Room`), or handing the turn back more than 1 m off the next pass (`LandTolerance`), or
losing it; then "Slow down to N km/h for the U-turn" (the fastest whole km/h driven well) with the Go around sound,
once for each pass end, and a `[U-turn]` log line with the numbers. Only a warning: nothing steers or slows; a manual
turn starts at once and has none. The wheel speed is the vehicle profile's `AutoSteerConfig.WheelSpeedDegS`
(`autosteer.wheelSpeed`, the AutoSteer page's Speed Limits tab and the Tune steering step's rows; 0 to 90, 0 not
measured, taken as 15°/s, the log says so), saved by Tune steering's *Use these values* from what it measured, the
Config frame's f64 after `SideMinExtra`. The model is a little wider than the rig (0.1 to 0.3 m past the turn), so it
warns a little early; with wheels at 24-25°/s (the tester's tractors) it says nothing at any speed AutoSteer steers at.
After Sourcery's review (3 Dec 2026): nothing is driven under 2 km/h (`UTurnSpeed.LowestKmh`: the model's time grows as
the speed falls) nor for a K-turn (it backs up; the model drives forward; a turn the search planner made has no style, whatever the profile still holds, `UTurnSpeed.TractorOf`'s `plannerTurn`: with a K-turn kept in the profile a planner turn was never looked at, Sourcery on fork #675); the safe speed is looked for from the speed
itself (from the speed less the tolerance, 10.4 km/h was told 9 with 10 driven well); the drives are made again when
the look-ahead's settings change (`Tractor.LookAhead`); a turn planned again at an end already told is told again only
when it asks for a slower speed; a bend and a U-turn told in one cycle are both told (`GuidanceStep.JoinNotices`); a
cycle that took AutoSteer off says nothing; a drive allocates only once per turn (its stations).
After Sourcery's review of fork #508 (5 Dec 2026): both warnings forget what they told in every cycle that ends with
AutoSteer off, a warning found or not (`GuidanceStep.TakeSlowDownNotice`; the Go around one only its told bends,
`GoAroundSpeedWarning.ForgetTold`, its line's analysis kept), so a bend or a turn told, AutoSteer off and on again
before it, is told again; AutoSteer taken off while the cycle ran counts too (`IsAutoSteerEngaged` read at the
cycle's end); a warning left by a cycle that threw is dropped at the next cycle's start, never told late
(`DropUntoldSlowDown`); and `UTurnSpeed.Tractor` takes its look-ahead settings always (left out, a drive was steered
with a look-ahead of nothing).
Tests: `UTurnSpeedTests`, `UTurnSpeedRigTests` (its explicit `Table`: rig and model by wheel speed, radius, distance from
boundary and speed), `WheelSpeedSettingTests` (Models).

**A boundary curve's laps** (closed tracks) are bent too (fork only). They were not: on a tester's field
(Eucaliptal, 22 Nov 2026, the real tractor, an 8 m front boom) lap 2 was shown and steered straight through two
hard Go around obstacles. A lap steered is bent as a loop (`ObstacleDetour.Compute`'s `loop`, asked by
`GoAroundPasses.For` with `Lap.Whole`): started at the vertex furthest from every Go around obstacle
(`FromSeam`), so no bend is cut at the lap's seam, and a bend that would reach round the whole lap is not made
(the obstacle is blocked). The piece of a lap shown beside a neck (`FitPieceShown`) is bent as an open line
(`Lap.Piece`); the U-turn planner asks with `Lap.None` and gets no bend, as before (laps have no U-turns). A front
implement's line on a bent lap is the implement's pull round the loop (`FrontToolLine.TowedLoop`: the lap three
times, the middle one kept), not steered when it bends tighter than the tractor turns anywhere round the lap, its seam
too (`FrontToolLine.TightestBendRound`: closed at its first point, the 2 m either side of it were not measured;
Sourcery on fork #318). The neck check (`PassUnfit`) is made on the unbent lap. An obstacle with no room
either side on a lap is a blocked obstacle: AutoSteer goes off 10 m plus 2 s before it, with the toast "No room
to go around Inner N on this lap: steer round by hand". Tests: `ClosedLapGoAroundTests`, `ObstacleDetourTests`
(`A_lap_is_bent_as_a_loop...`), `GoAroundPassesTests`.
The obstacle ahead with no turn before it (`ObstacleAheadWithoutTurn`) looks straight ahead of the tractor, and a lap is a
bend: what it finds on a lap is looked at again along the lap steered (`GpsPipelineService.ObstacleOnLapAhead`,
`GuidanceStep.LapNow`, across the lap's seam), and only an obstacle the rig meets there takes AutoSteer off. Moving onto the
last circle round a water pivot, the pad in the middle, which the circle goes round, took it off with the boom some 2 m clear
of it (the harness round of 24 Dec 2026). Tests: `ClosedLapGoAroundTests` (`Moving_over_onto_the_last_circle_...`).

**A corner of a hard fence the implement does not fit past** is gone round as a tree is (fork only). A pass that runs
past a spike or a bay of a hard fence with the rig over it ended there (`PassEnds.RigFits`, *One end of a pass*): the
U-turn was made at the spike and the rest of the pass was left to do (a tester's field, Eucaliptal, 3 Dec 2026, a 3 m
trailed drill: pass 39L crosses a spike that comes 0.9 m over its line for 14 m, with 150 m of the pass past it; he
asked for the pass to go round it by itself). `FenceCorners.Find` (`Services/Track`, pure geometry) takes the ground
outside the fence within the rig's reach of the pass's line (`GoAroundPasses.FenceCornerReach`: the longer side of
`PassEnds.RigSides`, plus 5 cm), joins the pieces nearer than `RoomEachSide` (20 m, a landing) along the pass, and keeps
a group no longer than 60 m (`MaxLength`: longer is a fence along the pass) with 20 m of the pass clear of the fence's
ground on each side, so the end of a pass, and a spike near it, is never one. A straight pass is measured as one line
across the field's box however it is given (the pipeline's two points, the planner's point every 2 m), so every caller
gets the same corners. `GoAroundPasses.For` gives them to `ObstacleDetour` as hard Go around obstacles of that pass,
after the field's own (`WithFenceCorners`: a copy of the boundary, cached by the pass, the field's outlines and the
rig's reach), with a hard fence, an open track and Fork Extras › *Go around, low obstacles and the obstacle tools* on;
so the bend keeps half the implement and the margin off the fence, and everything that reads the bend (the line
steered and shown, the planner's passes, the guards) goes round the corner. The U-turn state machine walks the bent
pass for the end ahead (`DistanceToPassEnd`) and for the run after a landing (`RunAfterLanding`), through
`GoAroundPasses.BentAtFenceCorners`. A corner with no room to go round (the bend nearer another part of the fence, or
more than `ObstacleDetour.MaxOffset`) is not told and gets no U-turn before it: the synthetic obstacles are left out of
the bend's `Blocked` and `Rounds` (`WithoutCornerEntries`), and the pass ends there as before. Tests:
`FenceCornersTests` (Track), `PassEndAtFenceTipPipelineTests` (`The_pass_goes_round_the_tip...`,
`With_no_room_round_the_tip...`); the tests of the end at a tip (`PassEndAtFenceTipPipelineTests`,
`HardFenceGuardTurnAheadTests`, `NoDriveOnPastFenceTipPipelineTests`, `TurnLandsInPocketPipelineTests`) switch the
extra off. After Sourcery's review (fork #475, 5 Dec 2026): the state machine walks the implement's own line, so it looks
for corners as far as the rig reaches from that line (`BentAtFenceCorners`' `onToolLine`, `FenceCornerReachFrom`): with
the implement shifted to one side the tractor's wheels reach the shift further, and a narrow implement's pass ended at a
spike over the wheels' track while the pipeline steered round it. A corner's rounds are kept apart from `Rounds`
(`Bend.FenceCornerRounds`) for the warning to slow down before its bend ("... for the bend round a corner of the fence",
`GoAroundSpeedWarning`), which had none. A pass that leaves the field across a bay is a corner by its ground but has no
bend inside the field, so it still ends there. Tests: `FenceCornersTests` (`From_the_implements_own_line_...`,
`A_bend_round_a_corner_gets_the_warning_to_slow_down`, `A_pass_that_leaves_the_field_across_a_bay_still_ends_there`). After Sourcery's review of fork #520 (5 Dec 2026): a corner is numbered by its place in the pass's list, so a
corner told about and then changed (the fence edited, the rig's reach) left its number told, and another corner that took
it was never told; the warning now keeps a bend told only while the line has the same obstacle at that number
(`GoAroundSpeedWarning.ForgetToldOfOtherZones`, its grown outline compared point by point), and the test of the tool's
line holds every stretch of the bend past the spike to the rig's fit. Tests: `FenceCornersTests`
(`A_corner_that_takes_the_number_of_one_told_about_is_told_too`, `From_the_implements_own_line_...`).

**With the search planner** (fork only; 13 Dec 2026, after official #1078 made the planner the U-turn method). The planner
drives round an obstacle on a pass itself, whatever its choice (`PassOrder.Next`: a stretch whose end ahead is an obstacle is
followed by the rest of the same pass), and its way round hands back to the pass beyond it; the bend round a Go around
obstacle was the line steered after that hand-back, the guidance aimed at the bend on the obstacle's other side, 7.8 to
19.8 m off, and the wheels went to full lock (40°), and with a 12 m wide tree the bend had moved the tractor 0.41 m off the
pass before the way round began. So with the planner making the turns and automatic U-turns on
(`GoAroundPasses.ByThePlanner`, set by the pipeline every cycle) no open pass is bent, neither round a Go around obstacle nor
round a corner of a hard fence (the planner turns at a fence tip the implement does not fit past, `PassTable.Cut`, and the
rest of the pass is a stretch of its own); a boundary curve's laps are still bent (they have no U-turns), and with automatic
U-turns off every pass is bent, as before. U-turns switched on while the tractor is going round an obstacle keep the bend
until that obstacle is passed (`GoAroundPasses.SteeringRoundAnObstacle`: a pin not yet passed), so the line under the tractor
never jumps back onto the pass beside the tree. After Sourcery's review of fork #677 (13 Dec 2026): only while the planner
can make the turn, as `UTurnStep` hands it the cycle's turns (it has its inputs and is made, not still being made after an
edit or refused, and there is a turn line), or while a turn of the planner is driven; with no planner made the pass is bent
as with U-turns off (with neither a bend nor a planner's turn, the tractor was steered straight on into a soft obstacle).
After its second review: set again from what the U-turn step did once it has ticked (`UTurnStep.PlannerMakesTheTurns`, the
planner read once before its drive ticks), as the tick starts the planner again after an edit and the fix's guidance left
the pass straight; and a pin of an obstacle no longer in the field as it was holds nothing
(`SteeringRoundAnObstacle(boundary)` lets it go first). After its third review: only on a track the planner turns on,
and only a turn path the planner's drive left is stamped (`UTurnStep.TurnsByTheDrive`: a turn of the method before it, the
planner's link there, stamps its own as it is built). A
hard Go around obstacle on an open pass is then one the pass turns at for
the hard obstacle guard (`turnedAt` in the guard's loop): the guard looks ahead along the pass for it, so where no way round
fits (the planner says "No turn fits") AutoSteer goes off before the implement is in it, not once it is; the obstacle ahead
with no turn (*Features switched off*, above), which reads the planner's answer, takes it off first, 10 m plus 2 s before it,
for a soft one too. **A turn of the
planner is stamped with the obstacles as it is planned** (`YouTurnStateMachine.PlannerTurnPlanned`, from the pipeline the
cycle its path is first seen): the fork's check for an obstacle changed under a turn (5b''', `ObstacleChangedUnderTurn`)
compared the obstacles with a stamp only the method before the planner set, so with any hard obstacle in the field AutoSteer
went off with "Inner 1 changed under the turn" as the planner's first way round began; stamped as it started (the first
fix), an obstacle edited after the turn was planned and before it started was taken as one it was made with (Sourcery on
fork #677), where now the rest of the turn is held to the obstacles as they are when it starts. Only the obstacles changed since, and those with no room to go round on the pass, are judged then (`YouTurnCreationService.ChangedObstacles`, each obstacle's own stamp kept with the turn, `ObstacleStamps`; 16 Dec 2026, the sync of official #1090): its way round a hard obstacle has no loop and keeps near it, so judged by this method's rules the obstacle being driven round was named when one was added elsewhere. **The fix a turn of the
planner ends on is the planner's** (13 Dec 2026, the farm jobs after fork #678): its link finds no place for that fix (a
turn was being driven as it began), so it counted as a fix with no planner, the pass was bent round the Go around obstacles
for it, and the pin of the bend round the next one kept it bent until that one was passed (`SetGoAroundByThePlanner`): the
tractor was steered along the bend while the planner turned at the end of its stretch, the planner's next turn was passed
by ("past the end of this pass, at an obstacle"), and the net under a bend (a Go around obstacle straight ahead with the
tractor 1.5 m off the line) took AutoSteer off just after a way round (Couto da Ribeira's drill job ended at 39.8 %).
`UTurnStep.PlannerMakesTheTurns` counts that fix for the planner that made the turn (`turnEndedHere`), and the net is not
used with the planner's look (`plannersLook`: no bend to be off). Tests:
`PlannedGoAroundTests` (the same drive with the tree chosen Go around or U-turn, U-turns off, switched on beside the tree,
too near for a way round, a hard tree driven round, an obstacle changed under the planner's turn or added before it starts,
the planner being made again, six trees driven through several turns), `GoAroundPassesTests` (`With_the_search_planner_no_open_pass_is_bent_and_a_closed_lap_still_is`),
`FenceCornersTests` (`With_the_search_planner_a_corner_of_the_fence_is_not_gone_round`).

**Round obstacles in the boundary menu** (*+ Circles*, *Move*, *Round*, the diameter box; `js/hud-tools.js`,
`MainViewModel.ObstacleCircles.Remote.cs`, `ObstacleCircle`; fork only). A command names its obstacle by its row in the
list, and an obstacle deleted shifts the rows after it. A *Move* armed for a circle ends when the list no longer has as
many rows, or another row is selected (`bmStillTheCircle`): its tap moved the obstacle that took the row's number. The
diameter box is for the circle it held when it got the focus (`bmCircEditing`), and lets go of the focus when another
row is selected (a tap on the map leaves it the focus): typed, then another circle selected, the size went to that one
(Sourcery on fork #60). Tests: `ObstacleCirclePageTests` (RemoteServer, the page's functions run in node).

## Low obstacles (a ditch)
An obstacle has a level (`BoundaryPolygon.Level`, `ObstacleLevel`; fork only): soft, low or hard, set in the boundary
list's Hard cell (a tap gives the next: hard, low, soft; `boundary.level|row:soft|low|hard`,
`RemoteServerWiring.SetObstacleLevel`, nothing on a host without the service; `LowObstacleService.SetLevel` in `Services/Fields`, the view model only loading and saving the field for it,
`MainViewModel.RemoteEditObstacle`: by the refactor's rule the feature holds nothing in the view model). The outer
boundary stays hard or soft (`boundary.hard`). Low is a ditch or a
drain: a fact about the ground, set once, never per field job. A low obstacle is hard (`IsHard` true, `IsLow` true
only with it: a soft obstacle is never low, and the hard toggle never makes one low), so every check that reads
`IsHard` keeps the tractor and the implement out of it as before; in the file `isHard` stays true and `isLow` says
low (`Docs/FIELD_FILE_FORMATS.md`), so a reader without it keeps everything out. The map draws a low obstacle's ring
in its choice's colour with dark brown dashes over it (`SceneProjector.LowObstacleBit` in its ring's kind,
`scene.boundaryLow`, `SKP.boundaryLow`); the Boundary frame's hard byte is 0 soft, 1 hard, 2 low. An AgShare
re-download keeps the level of a hole that is still there. Asked by a tester (28 Nov 2026): a hard ditch kept a
sprayer's whole boom out though the boom passes over it, high above the ground.

**An implement that passes over them** (Tool › Type › *Passes over low obstacles*, `ToolConfig.PassesOverLowObstacles`,
`tool.passesOverLow`, saved with the tool profile as `passesOverLowObstacles`, the Config frame's byte after the painted
area; **off by definition**: a new profile, one saved without it, an old combined (v1) profile and an AgOpenGPS profile read in; asked first when
switched on, `cfgAskFirst`). The tester's rule: the choice is the implement's, in its profile, so a change of job is a
change of profile and nothing is switched in the field to be forgotten. Only a front- or rear-fixed tool does
(`ToolConfig.MayPassOverLowObstacles`; the setting is shown for those only): a trailed or TBT tool's wheels run on the
ground, whatever its profile says, and a profile marked both fixed and trailed or TBT keeps out too. For such an implement a low obstacle is soft and every other one as it was
(`BoundaryPolygon.IsHardForImplement`): every read of an obstacle's hardness that is about the implement asks that
(the implement's reach added to a U-turn obstacle's turn line, `HardReach`, in `TurnObstacles`, `ObstacleTurnedAt`,
`TurnObstacleCuts`, the piece ahead of a turn; the implement's clearance in a turn, `ClearsTurnObstacles`; the swung
exit's; the hard obstacle guard in the pipeline), and the tractor's own checks are left as they were (the turn lines
by the U-turn distance, a Go around obstacle's room in a turn, the obstacle ahead without a turn). A turn planned and
not yet driven is planned again when the choice changes (`_youTurnPassesOverLow`, `EndKey`, and `ObstacleStamp` holds
each obstacle's level). The operator is told when the implement loaded passes over the low obstacles of the open
field (each field opened, the same one again too), and when it no longer does (`LowObstacleService.Tick`, on its own 5 Hz timer started and stopped by the
backend, its `Notice` joined to the view model's toast in `WebBackend.StartServices` and let go in `StopServices`: a field opened, another profile,
an obstacle made low). On the tester's front boom (8 m wide, 4.5 m ahead) the U-turn before a low obstacle comes to
the U-turn distance from it, where a hard one keeps 8 m. **Round a low Go around obstacle** such an implement passes
over, the pass keeps the tractor's room alone (`GoAroundPasses.LowKeepOut`, `ObstacleDetour.TractorKeepOutFor`: half the
track, 0.3 m, how far the tractor's wheels leave the line on a bend of the Go around radius, `TractorOffLineOnBend`, and
the margin; never more than the usual keep-out), where any other obstacle keeps half the implement and the margin
(`ObstacleDetour.Compute`'s `lowKeepOut`, NaN when the implement keeps out of low obstacles; the bend's cache holds it).
The wheels' allowance: with a front implement h ahead the line is the implement's and the pivot runs inside a bend of R
by R − √(R² − h²) (2 m with h 4.5 m and R 6 m); otherwise the line is the pivot's and the front wheels run outside it
by √(R² + wheelbase²) − R. A turn's entry leg bent round it is held to the same (`EntryLegRunsInto`). The field's edge
and a U-turn obstacle beside the bend keep what they did. A front boom 12 m wide beside a ditch 5 m from the pass: the
pass is no longer bent and the boom goes 1 m over it; a ditch across the pass is gone round 6.2 m off it, not 9 m.
Tests: `ObstacleLevelTests` (Models, ViewModels), `LowObstacleOnScreenTests`, `AgShareDownloadTests`,
`LowObstacleToolProfileTests`, `LowObstacleGoAroundTests`, `HardObstacleGuardPipelineTests` (`ALowObstacle...`,
`TheUTurnBeforeALowObstacle...`, `BesideALowGoAroundObstacle...`, `AGoAroundObstacleAcrossThePass...`).

## A closed track's pass across a neck
On a closed track (a boundary curve) the offset leaves out the points too near the reference and joins what
is left, so where the field is narrower than twice a pass's offset the pass runs across the gap along the
fence (a tester's field: the second lap 0.1 m from the fence of a bump, an 8 m boom). `CurveProcessing.PassUnfit`
marks the points nearer the reference than the offset by more than half a pass (never under 0.5 m; a bend
opened to the turn radius is let off by how far it moved, judged against the pass as offset), worked out once
per pass (`OffsetPassCache.Unfit`, `GpsPipelineService.PassUnfit`). The pass shown, the implement's band and
the guidelines leave that stretch out (the stretch nearest the tractor: `FitPieceShown`, `CurveProcessing.FitPieces`),
and with AutoSteer on, such a stretch within 10 m plus 2 s of travel ahead on the pass steered
(`CurveProcessing.UnfitAhead`, from `CalculateTrackGuidance`) takes AutoSteer off with the alarm
(`GpsPipelineService.PassDoesNotFitReason`). An implement shifted to one side runs on the pass's centre, the
tool offset beside the line steered: its own line is looked at too, since across a neck the tractor's line can
fit where the implement's does not. Tests: `ClosedPassFitTests` (Models), `ClosedPassNeckTests`. Fork only.

**The seam.** A closed track's last point repeats its first, so `CreateOffsetCurveWithInfo` offset the seam's
point twice (along the last stretch's normal and the first's); on the inside of the bend there the second copy
lay behind the first, the pass ran 0.2 m on past the seam and back (a 26 m lap), and a tractor engaged 0.4 m off
the line at the seam was steered to a goal behind it and turned round. On the inside the repeat is left out (on
the outside it starts the seam's arc, as before). The arc round the seam goes through the collision test like any
other: untested, a seam at the tip of a narrow slot into the field (a tester's field, its slot reaching the far fence)
put the whole arc round the tip into the lap, out across the fence beyond it (8.7 m on a 12 m lap), and the lap
crossed itself coming back, so AutoSteer engaged near the crossing could take the other leg. Tests:
`ClosedPassSeamTests` (Models), `ClosedPassSeamPipelineTests`. Fork only (the official code has both).

## Stepping onto a line beside a hard fence
AutoSteer joining a line sideways (engaged off it, moved a pass, another track; `UpdateSideStep` in
`GpsPipelineService`, after the line entry) with a hard outer boundary: a front implement swings out ahead of the
pivot as the tractor straightens onto the line (a point h ahead on a curve of radius R goes past it by about
h²/2R), and on a tester's field the lateral move onto the lap 4 m from the fence took an 8 m front boom (4.5 m
ahead) across it until `HardFenceGuard` stopped AutoSteer. `SideStep.Plan` makes the way onto the line: an arc at
the U-turn radius (or the tractor's turning radius, if larger) bringing a steep heading round to 20°, 10° or 0°
from the line's, then a quintic S in the line's own measure (offset, heading and bend matched at both ends),
the shortest from 10 to 150 m along the line that bends no tighter and along which the implement's ends (a rigid
model: `SideStepTool`, the working centre ahead of or behind the pivot, a trailed implement at the hitch) stay
inside the fence or no further out than the line itself puts them plus 0.1 m, and the fence guard's own check
(2 s of travel at the speed, at least 2 m/s) would not fire more than on the line. Planned only when an end comes
within 2 m (plus the implement's distance ahead or behind) of the fence on the shortest such way, the tractor more
than 1 m off the line and heading within 75° of it, and not near an obstacle (a corner or an edge of it within 2 m
of the S: the pass may bend round it), nor in the cycle a manual U-turn is asked for (the operator's move). On an
open pass with U-turns the S and the 20 m after it stay in the cultivated area once in it (U-turns are not planned
while it is driven). Driven like the way to the start of the pass (`_sideStepPath`, drawn as `LineEntryPath`),
the line taking over at its end; dropped when the line or the pass changes, AutoSteer goes off, a manual U-turn is
asked for, or the tractor reverses. No S fits, or beside the fence the line ends or every S bends too tight before
one could: AutoSteer off with the alarm (`SideStepNoRoomReason`). The fence
guard keeps running on the S. Tests: `SideStepTests`, `SideStepPipelineTests`. Fork only.

## A way through the headland at a dead end
U-turn tab › *Dead end: no U-turn fits* (`GuidanceConfig.DeadEndWay`, `DeadEndWayMode`: Off, Ask, Drive without asking;
`uturn.deadEndWay`, saved with the tool profile as `youTurn.deadEndWay`, the Config frame's byte after the trailed
implement's; **Ask by definition**; fork only). Where no U-turn is made at the end of the pass ahead
(`YouTurnStateMachine.NoTurnMadeAtThisEnd`: every shape refused, the snake's passes with no room, a landing too short) the
operator turned by hand: AutoSteer went off a metre into the headland. Now, from `HeadlandWaySearchFrom` (80 m) before
the crop's end on the pass, a forward-only way is looked for (`HeadlandWayStep` in `Services/Pipeline/Cycle`, run by
`GpsPipelineService.UpdateHeadlandWay` after the U-turn step): on along the pass past the crop's end, through the
headland and onto a pass still to do (the snake's test, `IsPassToJoin`, in any skip mode; up to
`HeadlandWayPassReach`, 8, passes either side, each way, at its start nearest where the way starts, the line-entry
straight and a front implement's reach before the crop; a pass further over costs 5 m more). The search is a hybrid A*
(`Services/PathPlanning`: `HybridAStar`, forward only, steps of 1.5 m on five curvatures up to the U-turn radius, 72
headings, a Dubins shot to the goal tried as it goes, `DubinsCurve`) on a grid of the field (`FreeSpaceGrid`: 0.5 m
cells, 1 m past 3 million; the crop, the fence's distance and the obstacles as a turn keeps out of them) with the real
rig at every step (`RigFootprint`, the swept implement of `ImplementSweptPath`: the implement off the fence by the
U-turn distance on a hard one, out of every obstacle not driven through, never over the crop still to do; the pivot outside a
U-turn obstacle's turn line and a Go around obstacle's room). It is made for the U-turn radius, 600 m at most, in
3 s at most; the way found is checked again on the real outlines on the cycle's thread (`HeadlandWayFits`: off the
crop between the two passes, `LeavesField`, `ManualTurnClearsHardBoundary`, `ClearsTurnObstacles`). **Ask** offers it
as the way to the start of a pass is offered (drawn dashed from the crop's end, the approach sound, the scene's
`entryOffer` as `deadend|<pass>`: "No U-turn here. Drive through the headland to pass N?", *Stop at the end* /
*Through the headland*, `youturn.entryTake` / `entryKeep`) until the tractor is where the end of the pass stops
AutoSteer (`OfferEndsAlong`); **Drive** takes it 3 s of travel (20 m at least) before it leaves the pass, with a
toast. Taken, it is the pipeline's way onto a line (`_lineEntryPath`, `_lineEntryChosen`), from the tractor on (the
pass behind it left out: the follower steers to the nearest point of its path, and the way's end beside the tractor's
pass took it back onto that pass), for the tractor's pass until it leaves it, then for the pass it leads to
(`Action.SwitchPass`: `HowManyPathsAway` and the way), and the line takes over at its end. Not taken, none found
("No way through the headland to a pass still to do - AutoSteer stops at the end of the pass", once), Off, a U-turn
planned meanwhile, the pass, nudge, field or a turn setting changed: as before. An obstacle, the boundary, the headland
or a setting the search was made for (`SettingsStamp`) changed under a way driven takes AutoSteer off with the alarm
(`HeadlandWayStep.FieldChangedReason`). After Sourcery's review (fork #412, 4 Dec 2026): the implement and the rear
wheels are kept off the crop by the four cells round each point (`FreeSpaceGrid.NearCrop`: a cell is crop by its
centre, and by its own cell a point could be half a cell's diagonal over it), and checked again on the real headland
line and the map (`RigOverCrop`, 0.1 m allowed for the rig followed in other steps); an answer is not taken in the
cycle a manual U-turn is asked; the grid's build looks at the cancel and its time comes out of the 3 s; an AgOpenGPS
profile read in gets *Ask*. After Sourcery's review of fork #486 (5 Dec 2026): the ground the implement sweeps is looked at every 0.25 m across it and along each point's track before a way is given (`HeadlandWaySearch.ImplementOverCrop`, on the search's thread: the search and the cycle's check look at its points a metre apart, and a narrow tongue of crop between two was crossed); a way driven when the setting is switched Off takes AutoSteer off (`SwitchedOffReason`); the field's stamp mixes every point of the headland line (FNV-1a, `HeadlandWayStep.FieldStamp`: a weighted sum missed two points moved by amounts that cancel); the settings stamp holds the implement's whole width beside the pass spacing; and the grid's build stops inside its fills and distances when the search is cancelled or out of its time (a build past the 3 s says so). After Sourcery's review of fork #525 (5 Dec 2026): that close look also follows the two sides of an implement with a body (its front edge to its rear one, `RigFootprint.HasBody`) from pose to pose and looks at the ground under the body where the way starts (crop between the two edges' tracks, under the body at the start or come over from the side as the implement swings, was missed); it takes the goal's pose too (`HeadlandWaySearch.WayOverCrop`: the search holds the rig off the crop there, only the run into the crop after it is the pass's), and stops at the next pose when the search is cancelled (600 m of way with a 24 m implement: 0.03 s beside the crop, 0.3 s all over worked crop). The guards (the hard fence, hard obstacles) still watch it. Threads: the cycle owns
the step; the search runs on the thread pool on an immutable `HeadlandWayInput`, **always**: in the cycle only for
the tests that ask for it (`GpsPipelineService.HeadlandWayInline`). Run in the cycle in every synchronous one (the
scenario harnesses) and in the simulator's time-lapse (on the host loop), it held the cycle up to its whole 3 s, and
"GPS data lost" took AutoSteer off, again each time the operator engaged it (the farm job harness on Tapada da Casa,
1 Dec 2026). An end the search found no way from is not searched again until another pass, track or field
(`_failedKey`), or until what the search is made for changes (the nudge, the field, a setting, the Go around obstacles
with no room round them on the pass, `View.Blocked`, compared one by one: the way keeps out of those as U-turn
obstacles); a search that ran out of its time is made once more 5 m on before it counts as no way, AutoSteer off and on
again between the two too, and a search after one that found the way gets its own second try (`_timedOutKey`,
`_timedOutAt`, `HeadlandWaySearch.TimedOut`: the first search in a process runs on code not yet compiled to its
quickest; Sourcery on fork #414 and #456), and a pass still to do is a goal only with the rig fitting straight where its run onto the pass ends
(a pass along a hard fence was searched for until the time ran out). Where the pass leaves the crop at a slant or
runs on along its edge, the way starts further on along it, up to 40 m and never with the wheels nearer the fence than
they keep (`HeadlandWayInput.Beyond`), where the pivot is clear of the crop's room on the grid and the implement off the
crop, as a U-turn leaves its pass at the turn line: half a metre past the crop's end, every search at the dead ends of
the farm job harness on Tapada da Casa stopped at its first pose (1 Dec 2026; an 8 m front boom's end was over the crop
for the first 25 m of a pass running on along the crop's edge), and a search that cannot leave its start now says what
stops it ("no way on from where it starts: ...", `HybridAStar`). It does not help where the pass ends at a
U-turn obstacle in the field (the way starts at the headland line): every job of the farm job harness on Couto da
Ribeira ends so. The farm job harness types it from the tester's profile. Tests:
`HeadlandWaySearchTests` (Dubins words, the grid, the search on its own: a dead end, the cheaper goal, no room, a front
boom, a trailed drill, a pass with no room for the rig, a way that cannot leave its start, cancelled; worked crop on the
grid, the way over passes worked, the headland kept when that is not much shorter),
`HeadlandWayPipelineTests` (the real cycle: asked and taken, not answered, refused, driven, off, no way, an obstacle
changed under it, the search in the background, a dead end not searched again, a pass leaving the crop at a slant; over
passes worked driven and offered, nothing worked no way), `HeadlandWayStepTests` (the step on its own with a search that
answers as told: no way kept, out of time once more, a new blocked set searched again; the check again with the map).

**Over passes already worked** (phase 2, 3 Dec 2026; Renato's choice of 30 Nov, "the headland now, the passes done
next", and his idea of 14 Nov, a pass already done driven as a pass; fork only). With no way in the headland (a narrow
one at the sides, trees along it) the way may also cross the crop already worked, never the crop still to do. The cycle
gives the search the coverage map's detection bits as they are (`ICoverageMapService.DetectionBits`, `CoverageBits`:
the map's own array, which it only sets bits in and replaces when it grows or a job starts; the search reads it on the
thread pool, so the way is checked again on the cycle's thread), in `HeadlandWayInput.Worked`. A cell of the grid's crop
with 15 of its 25 points painted (`WorkedGround.OnTheGrid`) is worked: free for the pivot and the implement
(`FreeSpaceGrid.OnWorked`, `WorkedCells`); the rest is still to do (`InCrop`, the pivot keeping `CropRoom` from it), and a
strip 0.2 m wide painted (a pass's overlap) is never a pass worked. The tractor's four wheels (half the track either side
of the pivot and of the front axle) keep off the crop still to do too, but the front ones may be on the pass the way leads
onto (`RigFootprint.OnPassOf`: from a wheelbase before its goal pose to a wheelbase past it, half the implement or the
track across, 1 m more): in a turn the front wheels run about 1.5 m outside the pivot's track, and only the rear ones were
looked at (Sourcery on fork #461). A metre over worked crop
costs twice (`HybridAStar.WorkedFactor`: the wheel marks on the crop done, so the headland is taken while it is not twice
as long there), the holonomic estimate counts a cell all worked the same, and the 600 m are the way's own length. The
check again on the cycle's thread (`HeadlandWayFits`, `isPointCovered`: the live map) wants 10 of 25 points painted within
0.5 m of each point of the way inside the headland line (`WorkedGround.UnderThePivot`: a strip left between two passes is
still a pass worked), else "it crosses crop still to do at E,N" (a new job meanwhile). The map's `WorkedGeneration` changes
when the worked area is cleared or replaced (a new job, its tiles loaded, the field closed; not painting, nor a grid grown
with its worked area): an end with no way is searched again, a way offered is dropped and searched again, and a way being
driven is checked again on the live map and taken off with the alarm when it no longer fits
(`HeadlandWayStep.WorkedChangedReason`; Sourcery on fork #461). After Sourcery's review of fork #509 (5 Dec 2026): a way
taken with the tractor along the pass before it keeps its goal's place in the path it is cut to (`StartDriving`: the
check again read the path past its goal, or past its end and threw in the cycle), only the way still ahead of the
tractor is judged on the crop then (`HeadlandWayFits`' `judgeFrom`, the rig followed from the start: the crop already
crossed was worked when it was crossed, and a way with the rest in the headland was stopped), and every coverage map
gives its own `WorkedGeneration` (no default of 0, which would never check a way again). The offer says it
(`deadend|<pass>|worked`, `GpsPipelineService.DeadEndOverWorked`: "No U-turn here. Drive through the headland and over
passes already worked to pass N?"), as do the toast and the log (`... 158 m over passes already worked (grid 204x412,
0.44 ha of the crop worked, in 38 ms)`). Without a job's map it is the headland only, as before. Speed: a Dubins shot to
a goal is walked on the pivot's grid first, the rig followed only along one that stays on free ground, and stops once its
worked metres make it dearer than the best way found: shots were nine tenths of the time. On the pipeline tests' field
with the east headland open, the search over passes worked went from 3.1 s (out of time) to 0.12 s and the headland's own
from 2.7 s to 1.1 s; with it closed (the tests), over the passes worked in 0.7 to 1.1 s, where the headland alone has
no way.

**Back along one pass already worked** (phase 2b, 3 Dec 2026; Renato's idea of 14 Nov at Casa, "podia ser 2R"; fork only).
The way over worked ground keeps the implement off the crop still to do, so it cannot run back along a single pass done
exactly the implement's width (its ends hang over the passes beside). Such a pass is a goal of its own
(`YouTurnCreationService.BackAlongGoals`): the tractor's pass and those up to 8 either side, entered at this end the other
way, not still to do there and painted, each with a pass still to do at its far end for the U-turn there (`FarEndTarget`:
the nearest to the tractor's pass, entered at that end). They are searched for **only when no way to a pass still to do
was found**, in a search of their own with its own 3 s (`HeadlandWaySearch.Run`; in one search, with no way to a pass
still to do, it went round every corner of the headland and ran out of time before it got to the pass done), the hard
fence kept no less than the implement has on that pass (a pass along the fence was driven so). Offered as
`deadend|<pass>|then|<pass>` ("No U-turn here. Drive back along pass N, already worked, and turn onto pass M at its far
end?"), told and logged the same. Taken, the pass's line steers back along it (`HeadlandWayStep`'s `SwitchPass` with
`HeadlandWayFound.Then`) and `YouTurnStateMachine.DriveBackAlong` has the U-turn at its far end aimed at that pass,
whatever the skip mode (`TurnAtEndOfBackAlong`, as the snake aims one, `CreateTurnToPath`); not made there, the skip
mode's turn is looked for, and a way from that end never goes back along another pass (`OnPassDrivenBackAlong`): two dead
ends would send the tractor back and forth over the passes done. The plan goes with the turn, another pass or track, and
the U-turn arrow (the operator's side). Sections in Auto stay off on it: it is painted. **A way that comes back
over itself is cut behind the tractor** (`HeadlandWayStep.CutBehind`: once off the tractor's pass, every 10 m, 3 m left
behind, the tractor followed only 8 m ahead of where it was): the follower steers to the nearest point of its path, and
taken 70 m before the end of the pass, the pass before the way lay under the tractor coming back down: the anti-tangent
guard steered it straight on, 4 m off the pass and across the fence. **After Sourcery's review** (fork #463, 4 Dec 2026):
a pass is a goal only when worked nearly end to end (`WorkedAlong`: 90 % of its metres from this end to the far end,
`BackAlongWorkedShare`), as "not still to do at this end" is also a pass half painted or only its piece here; the fence is
kept per pass (`BackMargin`: each pass done searched with the clearance its own implement has, the passes further from the
fence first), and the check again on the cycle's thread holds the way to the implement's clearance on that pass less
0.35 m for the grid (`OnPassFenceClear`, `ManualTurnClearsHardBoundary`'s `keep`), where it held every way to the U-turn
distance and refused the way the search found onto a pass along the fence; a search whose way to a pass still to do ran
out of time does not look back along a pass done (it may find a pass still to do made once more), the search made once
more does (`HeadlandWayInput.BackAlongAfterTimeOut`, set by `HeadlandWayStep`); and the pass the U-turn at the far end
goes onto is asked again of the job's map before each turn is built onto it (`ToDoAtThisEnd`): worked meanwhile, the
skip mode's turn is looked for. Tests: `HeadlandWayPipelineTests` (the bay: driven with the implement's ends off the crop
and inside the fence, asked, nothing painted no way, a pass done only at this end no way, a pass along the fence, the
pass to turn onto worked meanwhile), `HeadlandWayStepTests` (`The_search_once_more_also_looks_back_along_...`).
**After Sourcery's review of fork #511** (5 Dec 2026): the lower clearance of a pass done along the fence holds only on the
ground its implement covers on that pass (`HybridAStar.Goal.NearFenceMargin`, `RigFootprint.InPassBand`: from a wheelbase
before where the way joins it to the pass's far end, the rig's reach across), and the rest of the way keeps the request's
(the U-turn distance): with one clearance for the whole search the way could squeeze through a neck elsewhere. The check
again holds it the same (`OffThePassDoneKeepsFence`: off the pass, each corner the U-turn distance, or no further across
than at the start). The pass driven back along is asked again of the live map in that check (`HeadlandWayFound.BackLine`,
`WorkedAlong`: no longer worked end to end, or no job's map, and the way is not taken or is stopped), and the pass at its
far end in every cycle a turn onto it is built (`TurnAtEndOfBackAlong`: with no job's map it is not turned onto). Tests:
`HeadlandWaySearchTests` (`A_goal_s_own_fence_clearance_...`), `HeadlandWayPipelineTests` (`The_check_again_...`,
`The_pass_to_turn_onto_worked_meanwhile_...`).

## Passes outside a hard fence
A pass lying wholly outside a hard outer boundary is never worked, so it is never shown or moved onto
(`HardFencePasses`; fork only). With AutoSteer off the pass picked is the nearest one not wholly outside
(`UpdateDisplayTrack`), and a lateral move onto one is refused with a toast (`GpsCycleResult.PassNotice`). An AB
line's pass is outside when every corner of the fence is on one side of it; a curve's is looked at as its
reference moved sideways every 2 m (a closed track's stretch back to its first point too) without the offset's clean-up (a corner it crosses into the field counts as
inside), an open curve's with its 200 m run-on past each end. Worked out once per pass and kept until the track,
the fence, the width or the nudge change. On a tester's field the simulator drove on out of the field after
AutoSteer went off, and the lap outside the fence of the boundary curve was shown. A soft boundary changes
nothing. Tests: `HardFencePassesTests`.

## A short AB line, and a pass with no line
AgOpenGPS's A+ line keeps B about 1 m from A, and an offset pass leaves out every point within 1 m of the one
before it, so every pass of such a line but the line itself had one point and no line to steer: on Couto da
Ribeira (the beta robot, simulator) AutoSteer held the wheels straight through the hard fence 24 times,
since the pipeline steered 0 with AutoSteer left on and the hard fence guard needs a line. An AB line under 10 m
is read with A where it was and B 100 m out along its heading (the stored one when it agrees with A to B within
5°, as AgOpenGPS keeps it more exactly than the rounded points; `Track.LengthenShortABLine`, from `field.geojson`,
`TrackLines.txt` and `ABLines.txt`), and AutoSteer on a pass with no line goes off with the alarm
(`GpsPipelineService.NoLineReason`). Tests: `ShortABLineTests` (Models), `ShortABLineLoadTests`,
`NoLineAutoSteerOffTests`. The reading is official since #847; AutoSteer off on a pass with no line is fork only.

## The fallback U-turn
The simple fallback (`SimpleFallback`, a semicircle, used with a soft boundary when no real turn fits) is seated
with the path as it is driven: smoothed at each step (`TurnPathSmoothing.Smooth`, which pulls an 8 m arc about
0.2 m inwards, a tighter one more), so the distance from the fence and `LeavesField` are held by the smoothed
path; checked unsmoothed, a notch of the fence inside the bend was 0.95 m from the path with 1.5 m asked. The
last step is the limit itself (the headland crossing plus 30 m, or the tractor): a step past it skipped a turn
that fitted only there. When the U-turn arrow is refused ("U-turn direction not changed", `RefuseDirectionSwap`)
in the cycle where no turn builds, the operator reads why there is no turn (`ReportNoTurn`), not the arrow's
refusal with the failure sound. Tests: `FallbackTurnInsideBoundaryTests`, `FailedEndRetryTests`. Fork only.

## Steer wizard: tuning the wheels
The Steer Wizard's *Tune steering* step (`TuneSteeringStepViewModel`, after the Ackermann circle and before the
gains page; arithmetic in `SteerTuneMath`; fork only) finds the three settings of the module's own loop,
Minimum To Move, Max Limit and Proportional Gain, by moving the wheels a few degrees through Free Drive, standing
still or at walking pace (not above 6 km/h to start, 10 km/h stops it; wheels within 8° of straight). In order:
- **Stop check**: before anything moves by itself the operator stops the module once with the stop the tractor
  has (`StopKindFor`: steer switch or button, a turn sensor or a pressure/current sensor with a trip point, else
  the page's Stop button, and the page says that is the only stop), and the step sees it stop. A turn sensor set to
  trip at 0 counts lets go at once, so the step says that before anything moves.
- **Minimum To Move**, each side: the module's PWM raised quickly, then slowly, until the wheels move; then that
  PWM less one is held and must leave the wheels still (a steering that answers late reads high on any rise). The
  setting is a little under the easier side.
- **Max Limit**: the PWM that turns the wheels at the speed chosen (15, 25 or 35°/s, `wizard.set|TargetWheelSpeed`).
  When the wheels stop getting faster before that (a valve fully open, a motor at its top speed), the lowest PWM
  that gives 90 % of the fastest they turned (`SteerTuneMath.Knee`, `KneeShare`), and the result says above which
  PWM they turn hardly any faster: on a tester's proportional valve (17 Nov 2026) the step took PWM 162 for 2°/s
  more than at 103, 3.9 A on a coil rated 2.5 A. It is never under 50 (the module's lowest) nor close to Minimum
  To Move: held there, a quick steering turns faster than chosen, and the result says how fast
  (`SteerTuneMath.SpeedAtPwm`).
- **Never above the operator's Max Limit**, in any part of the run nor in the result (`PwmCap`; the app can't
  know what a valve's coil or a motor takes): the first-movement search stops there, the speed levels stop there,
  and a result held there says so. A Max Limit under 50 refuses the start (`ModuleLowestMaxPwm`): PGN 252 sends 50
  whatever it is set to, and the run measured under a cap the module never drove at (Sourcery on fork #275).
- **Proportional Gain**: 4° turns up a ladder of gains; the lowest gain that settles as fast as the best one
  without swinging, then checked with an 8° turn.

*Use these values* also keeps the wheel speed it measured (`FoundWheelSpeed`, °/s) as `AutoSteerConfig.WheelSpeedDegS`,
which the warning to slow down before a U-turn reads (*Slowing down before a U-turn*). The test values are in the settings only while it runs. Every way out (Stop, ✕, Next, Back, the browser lost, the
steer switch, a kickout, wheels held, wheels moving while only held or the wrong way, too fast) lets go of the
module and puts the operator's values back; the values found are used only after *Use these values* and saved with
the profile on Finish. With no kickout sensor the step itself notices a hand on the wheel (wheels that stop
answering; the wheel taken at every tenth of a second of a run on three simulated steerings is let go within 2.5 s). Web client: `case 'tune'` in `js/wizards.js` (buttons shown by
`testStage`; the result's `Measurements:` tail is folded away). Tests: `SteerWizardTuneTests` on a simulated
steering (`FakeSteering`); the tuning stories of the steer wizard harness (`TuneScenarios.cs`). First run on a
tractor 17 Nov 2026 (a load-sensing valve block, standing still): Minimum To Move and the gain looked right; the Max
Limit rules above came from it.

**Each side its own** (fork only; asked by Renato 30 Nov 2026 after Travis's single-rod cylinder, official #954's
tester). A single-rod cylinder turns the wheels faster one way at the same PWM (the rod's side holds less oil), and a
valve can need more PWM to open one way. Two settings of the vehicle profile (`AutoSteerConfig.SideBalance`,
`SideMinExtra`, -50 to 50, 0 by definition; the Config frame's last two i32) go to the module in PGN 251 bytes 10 and
11, signed, where AgOpenGPS sends 0: +n the right side, -n the left. The Gain tab and the step's rows show Minimum To
Move Right and Left (`autosteer.minPwmRight` / `minPwmLeft`, `AutoSteerConfig.SetSideMinPwm`: MinPwm is the lower, which
PGN 252 carries, the extra the difference, the side set held within 50 of the other and the lower at most 200, so the
other goes to 250, `SideMinPwmRange`; the sliders take that range as the page fills them, `cfgSideRange`, so a dragged
slider never asks for a value the host would not keep; Travis found "one side" with an arrow hard to read) and Slow the Faster Side (`autosteer.sideBalance`, its readout "Left 12" / "Right 12"). The balance drives that side at (100 - n) % above its Minimum To Move, the extra adds n to
that side's Minimum To Move; renatorgr/Boards' AiO_WEB (30 Nov 2026, `AutosteerPID.ino` `steerSideMin`,
`steerSidePct`) reads them, the side being where the wheels go, whatever Invert Motor says; other firmware leaves them
unread. The step finds both (`SteerTuneMath.Balance`: the median over the Max Limit levels of each side's speed for
each PWM above that side's first movement, a balance only past 10 %; `SideExtraFor`: the difference of the two first
movements, from 3 PWM and 5 % of the lower), judges the Max Limit by the slower side, and before using them checks the
module takes each of them (`CheckSidesAsync`, each by the PWM the module reports in PGN 253: a drive each way with the
balance and no extra, each side's PWM the highest read at least twice (`SteerTuneMath.DrivenPwm`), the faster side driven no
higher than halfway between the slower side's PWM and its share above Minimum To Move, `JudgeBalance`; and a hold 0.75° to
the side with the extra at gain 2 and no balance, under what moves that side so the wheels stay still, gain × error taken
off each PWM read, which leaves the Minimum To Move the module drove with, `SteerTuneMath.MinToMoveSeen`, `JudgeMinExtra`).
Until 8 Dec 2026 the wheels' speeds judged the balance and the extra was read with the set point half a degree ahead of
wheels that moved on towards it: with a valve that answers late a short run's speed is read low, the faster run's the
most, and a tester's Maxxum (7 Dec 2026, its firmware taking both) and the emulated module with 60 to 100 ms of dead time
and lag (four runs of five) were told to update the firmware. After Sourcery's review of fork #652 (8 Dec 2026): each
check gives a verdict (`SideCheck`): Taken, NotTaken, Other (driven otherwise than AiO_WEB of 30 Nov drives: the faster
side lowered by more than half as much again as the balance asks, or not above Minimum To Move; the side driven with
a Minimum To Move more than one and a half times the extra above the setting; the other way round: the slower side
lowered, the extra taken off its side, or, not taken on its side, found on the other side by a second hold there
(`SideCheckOtherSideDeg`, 2°: that side moves at less than the extra adds, so the wheels go towards the set point while
it is read); the faster side read at PWM 0 twice with the slower side driven (`DrivenPwm` is -1 when no value is read
twice, so a side not read is told from a side not driven); `OtherFirmwareText`)
or NotChecked (`NotCheckedText`: the values kept as found, never "update the firmware"). A PGN 253 counts once (its
arrival: the data and the time it came read as one, `IAutoSteerService.LastSteerReading`, written and read under the
service's lock, no default in the interface, `ReadModule`; read one after the other, a PGN 253 between the two paired
one reading's PWM with the next one's time; each socket has a receive loop of its own, so one that came off its socket
before the one kept is dropped whole, not written into the vehicle state, given to Smart WAS nor judged by the runaway
detector either, and is not the module heard for the settings sent again after a silence, `UdpDataReceivedEventArgs.ReceivedTicks`, its time when it came, not when it was handled; its age is
judged by that monotonic stamp, never the time of day, which a clock set back made look just come), only once it came after the
set point (after
150 ms for the hold), and a run with under 3 such readings is not checked: the module's last reading read again and
again, its data stopped, was judged before. A change the module's PWM display cannot show is not checked either: half
the PWM the balance takes off, or half the extra, within half a PWM, or within the steps of a Danfoss valve's display
(`DanfossEnabled`: |display - 128| × 4, the drive within 3 of it: 6 for the balance's two readings, 3 for the extra).
Each value is checked whatever the other's verdict and kept or left out by its own (`SidesNotes`): NotTaken or Other, that
value stays 0 and the other is kept (`PartlyTakenText`); both left out, the result says why (`OldFirmwareText` when
neither was taken); the gain search runs as before. The record says whether values were found and what they were
(`sidesFound`, `sideBalanceMeasured`, `sideMinExtraMeasured`, written as soon as they are found, so a run stopped after
it says them too: the extra with each side's first movement before the Max Limit is measured, the balance after it) and whether each was taken only where its check could tell (`sideCheckTaken`, `sideCheckMinTaken`, and
`sidesTaken` by `SidesTaken`: false when one was refused, true when every one checked was taken, left out when none was
found or a check could not tell: not checked is no refusal; each check's verdict is its `sideCheck...Verdict`); a check
stopped part way keeps what it read until then (`sideCheckStopped`, `KeepBalanceReadingsSoFar`, `KeepHoldReadingsSoFar`). A
balance not taken also has the Max Limit judged again by the mean of the two sides, as with no balance
(`MaxLimitWithoutBalance`, the levels measured and the run's rules, `MaxLimitFrom`): judged by the slower side, the module
drove the faster one half as fast again as wanted (Sourcery on fork #407). A balance held to 50 says how much faster
the faster side still turns at the Max Limit (`SteerTuneMath.FasterAtPwm`: each side at the PWM the module drives it at
there, its speed read from the levels; Sourcery on fork #464), not that both answer alike, and a side too slow there to
read says so, with no estimate in its place (`BalanceNote`; Sourcery on fork #513). The gain search runs with
them (`SideGain`, `SideMin`, `ModulePwm`). Leaving the step puts the operator's five values back at once
(`PutOperatorValuesBack`): Cancel or a lost screen saves the profile before the run's own clean-up runs. A vehicle
profile renamed takes its AutoSteer file with it (`ConfigurationService.MoveAutoSteerConfig`: left under the old name,
the renamed profile loaded the defaults; the official app the same), deletes a deleted profile's left under the new name
when it has none of its own, is put back when the file can't follow, and refuses a name that is not a file in the folder
(Sourcery on fork #464). After Sourcery's review of fork #513 (5 Dec 2026): the new name is held to what a screen lets a
profile be called (`ProfileNames.WhyNot`: not `Puma.AutoSteer`, not `a/../b`), a rename by letter case alone deletes a
deleted profile's file under the new name too, the disk's refusal is thrown with what it said and the picker shows it
(it read as a name taken), and a rename that can't be put back is followed (the active pointer and the calibration
history to the new name, the message saying where the AutoSteer file stayed). Tests:
`SteerWizardTuneTests` (`A_single_rod_cylinder...`, `A_side_that_starts_later...`, `An_older_firmware...`,
`A_late_valve_is_judged_by_what_the_module_drives`, `The_balance_is_taken_when...`, `The_minimum_to_move_the_module_drove_with...`,
`The_extra_minimum_to_move_is_taken_from_halfway...`, `The_pwm_a_run_drove_at...`, `A_module_whose_data_stops_coming...`,
`A_balance_the_module_does_not_take...`, `A_module_that_takes_the_balance_and_not...` (each keeps the one it takes), `A_module_that_reads_the_left_right_values_the_other_way_round...`,
`The_notes_say_which_left_right_value_is_left_out...`, `A_sample_reads_the_modules_data_and_the_time_it_came_as_one`,
`Leaving_the_step_puts_the_operators_values_back_at_once`, `A_run_stopped_in_the_left_right_check_keeps_what_it_had_read`, `A_run_stopped_while_the_Max_Limit_is_measured_keeps_the_sides_extra_minimum_to_move`, `A_check_that_could_not_tell_is_not_recorded_as_a_value_refused`),
`SteerSideBalanceTests` (Models),
`SteerConfigSideBalanceTests`, `SteerSidesConfigFrameTests` (RemoteServer: each pair of values its own Config frame
fingerprint), `ProfileRenameDeleteTests` (`RenameVehicleProfile_TakesItsAutoSteerSettingsWithIt`),
`AutoSteerSteerSwitchChainTests` (`A_pgn253_handed_over_after_a_later_one_is_not_kept_as_the_last`),
`AutoSteerConfigEmitTests` (`A_pgn253_older_than_the_one_kept_neither_sends_the_settings_nor_puts_them_off`); `FakeSteering` and
`EmulatedSteerModule` (`TakesSides`; `FakeSteering.SidesReversed`, the sides the other way round) follow the firmware's rule.

**What the tests found goes to the log** (`SwitchGatedWizardStep.Log` / `LogLines`, wired by
`MainViewModel.NewSteerWizard`; fork only): the three steps that move the wheels (motor test, maximum steering
angle, tune steering) write every result or refusal the page shows as `[Steer wizard] <step title>: ...` lines, a
line of the page a log line, so the tune's `Measurements:` (first movement per side, wheel speed per PWM, each gain
tried) are in a Bug Report Dump. Tune steering also logs its start (wheel angle, speed, the three values in use,
the stop the tractor has) and, when a run is stopped, what it had measured by then; the max angle test logs the
start angle with the two pushes. Before this a dump showed only `[Steer settings]` changes, and reading a tractor
run (18 Nov 2026) needed a screenshot of each result and the tester's typed readings. A new result text of these
steps needs nothing more: it is logged when `PhaseResult` changes. After Sourcery's review of fork #287 (6 Dec 2026): the log is
best-effort (`LogLines` catches a log that throws, line by line: the stop check's start, logged before its `try`, left the
step running), a push the wrong way writes the readings found so far before the step returns, and the maximum angle's
result and its refusals are written with a point whatever the computer's language (`CultureInfo.InvariantCulture`).

## Steer wizard: wheels that stop short of a lock
The *Maximum Steering Angle* step (`MaxSteeringAngleStepViewModel`) takes no reading under 20° either side as the
lock (`ShortLockDeg`): most steering turns 30° or more each way, and wheels that stop that short ran out of push or
turned too slowly for its plateau test (under 2°/s). On a tester's load-sensing block with its relief valve still at
the lowest (17 Nov 2026) the wheels stopped at 12° right and 3.6° left standing, 36° by hand, and 90 % of 3.6 became
the Max Steer Angle every line was steered with. Such a result, and wheels that turn one way only, keep the setting
and end with what to check (`WhatToCheckHeader`, `WeakSteeringChecks`: the AutoSteer block's relief valve a quarter
turn at a time, never the tractor's own nor past the rated pressure; the hoses and LS line; a Keya: the engine
running, the current trip (standing still the steering wheel is at its heaviest), a slipping mount; Max Limit within
the coil's rating), which the page folds away (`data-fold="howto"` in `js/wizards.js`, as the
tune step's measurements) and sets out as a list (`wzHowTo`: one point a line, "• " a case, "– " a kind of steering,
"1. " a step, "· " a point; as running text the tester could not find his own steering's part). The motor test's stalled reading points there too. A result line that starts with
`WizardStepViewModel.WarningMark` ("⚠ ") is shown in an amber box (`wzResult`, `.wz-warn`): in the same font as the
rest of the result, the tester read past it. "Turned right but hardly left" is said only when the side that went
reached 20° or more from the start (`LockMovementError`): the left reading is taken after the right one and the start
is anywhere between the two stops, so with too little push one reading lands beside it. The same block read start 1.9°,
right 7.7°, left 0.7° (18 Nov 2026), and the one-side wording sent the tester looking for a fault on the left; such
readings now say how far the wheels moved in all and where they stopped each way. A push whose 6 s ran out with the
wheels still moving at its last reading and 1° or more further on than a second before (`StillTurningDeg`) read no
lock either (wheels that stopped just before the time ran out, too few steady readings for a plateau, read their lock:
the approach alone is still in the last second; official #882, Sourcery): the result
says which side ran out of time (`StillTurningNote`) and the setting is kept. The left push starts from the right lock,
so a steering slower than 12°/s over 36° locks read the left side short, and 90 % of that was saved (36° right, 25° left
at 10°/s: 22). Every amber result of this step leaves Max Steer Angle as it was. After Sourcery's review of fork #279
and #285 (6 Dec 2026): a plateau's five readings must also move under 1°/s across them (`PlateauMostMoveDeg`), and wheels
still moving 1°/s at the time's end are still turning, whatever the plateau's 0.2° a reading says (wheels crawling to the
lock at 1 to 2°/s read as stopped a degree from the centre); each run starts with nothing found (a run again after one
that set the angle left that angle to be saved on leaving, the page saying "not changed"); its numbers are written with
a point in any language (they go to the calibration history too). Tests: `MaxSteeringAngleStepTests`. Fork only.

## Steer wizard: closed by the host
When the screen in control goes away (its link quiet for the deadman's 1.5 s, its socket dropped) the host closes
the steer wizard (`MainViewModel.OnBrowserControlEnded`), and a page that comes back from that can still have the
wizard on it: the window covered by another, a tablet that slept. Its buttons then did nothing, the host having no
wizard to take them (a tester's tractor, 18 Nov 2026: a tuning run's values on the screen, no way to take them or to
leave the step). The host says it closed it: `MainViewModel.SteerWizardClosedByHost` (set there, cleared when the
wizard is closed from a screen or opened again) puts `WizardDto.ClosedByHost` in the Wizard frame (its last byte,
`Closed`), sent once (`MapBroadcaster.WizardToSend`) and in the seed of a screen that connects again. The page
(`wzHostClosed` in `js/wizards.js`) then shows that the wizard was closed and why, a tuning run's values found and
not taken (the lines of the last result before "Not in use yet"), and Close as the only button (`wzShowGone`,
`.wz-overlay.gone`; `wzGoneReset` clears that message, or a wizard opened again showed it until its first frame);
Close from the screen in control sends `wizard.cancel`, which clears the flag. Before official #883 (Chris's review)
the page counted Ticks with no Wizard frame, which was a guess the host can answer. The host writes why control
ended and what it turned off in the log (`[Control] The screen in control is gone (...); turned off: ...`), and a
tuning run's values lost with the wizard (`[Steer wizard] Closed with the tuning values found and not taken: ...`):
a bug report had neither. Tests: `SteerWizardSafetyTests` (`Browser_lost_says_in_the_log...`,
`Browser_lost_with_tuning_values_not_taken...`, `Browser_lost_with_the_wizard_open_tells_the_screens...`),
`WizardFrameTests` (RemoteServer). Fork only.

## Steer wizard: the motor test's minimum PWM
The *Auto Motor Calibration* step (`AutoMotorCalibrationStepViewModel`) holds a 5° Free Drive target, raises the
gain and reads the module's PWM where the wheels come to rest: the minimum that moves them. The module's PWM is the
gain times the error plus its minimum PWM, so the ramp runs on a minimum PWM of its own (`RampMinPwm`, 5, or the
operator's if lower; the operator's is put back unless a new one is saved): on the operator's value nothing under it
can be read, and with 64 set (saved while a block's relief valve was too low) a valve that moves from 48 read 64 on
every run (a tester's tractor, 18 Nov 2026). A reading of two thirds of Max Limit or more is a stall and is not saved
(`IsStalledReading`, `StalledShare`). It was half: a proportional valve held to its coil's current works between about
45 and 90 to 105, so its true minimum (42 to 48 on two tractors) read as stalled. Standing still the tyres hold the
wheels (57 standing, 48 at walking pace on that tractor), and the refusal says to run the test at walking pace.
Leaving the step mid-ramp puts the operator's gain and minimum PWM back at once (`RestoreOperatorSettings`): Cancel
or a lost screen leaves the step and saves the profile straight away (`EndRemoteSteerWizard`), and the ramp's
finally runs only on the host loop's next turn, so the ramp's own values (gain 5 to 200, minimum PWM 5) were saved
(official #881, Sourcery). A reading saved that was taken under 1 km/h (`StandingStillKmh`, from the vehicle state)
says so and to run the test again at walking pace, and the speed is kept with the reading (`speedKmh`; Sourcery on fork
#286). Tests: `AutoMotorCalKpRampTests`. Fork only.

## Tuning on the line
The AutoSteer page's *Tune on Line* panel (Full view, beside Smart WAS; `LineTuneViewModel` over
`LineTuneRun` in `ViewModels/LineTune`; fork only) tunes the guidance gains with AutoSteer on a straight
line at 3-20 km/h: for each value tried the line is nudged 0.30 m right through the nudge intent
(`IPipelineIntents.RequestGuidanceNudge`) and back, and the run times how fast the cross-track error
settles, how far past it goes and how often it swings. Pure Pursuit: Steer Response (look-ahead hold) down
or up a ladder from the operator's own value; Stanley: Aggressiveness, then two Overshoot Reduction trials.
The value tried steers through `IGpsPipelineService.SetGuidanceGainsOverride` (the pipeline reads the
override instead of `GuidanceConfig`), so the settings change only on *Use these values* (saved with the
vehicle profile). A value that runs away (0.25 m past where it started, half the step past the line, three
swings) is cut at once: a calm value steers back to the moved line before the line moves back. AutoSteer
off, a speed change, a turn or the headland near, no RTK, contour, reverse or a hand nudge or snap pause or end
the run, with the line moved back and the operator's values steering again; a steering setting changed (the
integral gains too, and what the module and the guidance take from the AutoSteer and vehicle settings: the module's
gain and PWM limits, WAS zero and counts, Ackermann, wheelbase, Max Steer Angle, the antenna's place), another vehicle profile loaded or the browser in control gone ends it, and a result waiting
to be taken is dropped by such a change (`LineTuneRun.DropResult`): it was found for other settings. Only a nudge
that is exactly the run's own move is the run's (a hand nudge in the same cycle ends it), and a move that never
shows on the line is taken out of what the run still has to move back. The calm value steering back is never
quicker than the operator's own (`RescueFor`). The override is for the line only: a U-turn and contour steer
with the operator's gains. State rides the Status frame (`LineTuneDto`, `statusBar.lineTune`), commands
`linetune.start|stop|accept|discard`, client in `js/config-panels.js`. Tests: `LineTuneRunTests` on a simulated
tractor with the real `TrackGuidanceService` and a steering with dead time, rate limit and lag (`LineTuneSim`).
After Sourcery's review of the copy of official #805 (7 Dec 2026): the dead zones (heading and delay), the tool's
offset, width and overlap and another tool profile in use end a run too, and drop a result waiting; closing the panel
(✕, Back, another panel) stops a run measuring or joining (`lnStopLineTune` in `js/left-nav.js`: hidden, it went on
moving the line 30 cm); `Measurements` is a list made at each value's end, never one being added to while the web
server reads it. Tests: `LineTuneViewModelTests` (`A_dead_zone_or_a_tool_change_...`), `LineTunePanelPageTests`.

Rules from the first runs on tractors (17 and 18 Nov 2026, 3.3 to 6 km/h; keep them at any change):
- **No value starts while the tractor is on its way to the line**, however early Start was pressed: further
  than `JoinNearM` (0.5 m) the run only waits, with no time limit; near the line it waits for the operator's own
  values to hold it for `JoinHoldS`. If they never do within `JoinTimeoutS` at the line (a tractor that goes further
  than `JoinNearM` from it starts that count anew when back: Sourcery on fork #284) the value starts all the same (it is a
  value to measure); if they keep swinging the tractor across the line (`JoinSwingM` out on one side, then the
  other, `JoinSwingTurns` times running), the calm value steers first. Once across is a tractor joining at an
  angle (one went 1.95 m past, engaged in a turn): it is left alone, and a change of pass starts the wait anew.
  A value put in while AutoSteer was still joining the line was blamed for the join.
- **Every wait for the guidance is as long in metres at any speed** (`TimeFactor` = `FullSpeedKmh` 8 / the speed, never
  under 1): the guidance takes about as far, not as long, to come onto a line. The 3 s after a turn (`AfterTurnS`) are
  not one: they are for the pass to change, and the join wait after them is stretched. The run measures at the speed driven, the
  panel says to drive at the speed worked at, and the result names the speed it was found at.
- **The speed is a mean of `SpeedMeanS`** (1 s): a receiver at a steady 6 km/h reads 5.0 to 7.3 from one reading
  to the next, and one reading out of the band dropped a value.
- **Where the tractor rests is not where it was**: with slack in the steering it rests 4 to 9 cm from where it was
  before a move. The quick way to settle is unchanged (back within the band of where it was); when the time is up
  and the tractor rests steady within `SteadyMaxM` of where it was, the move counts, measured again against where
  it rests (`MeasureAgainst`). Never take a steady stretch earlier than that for a rest: the turning point of a
  slow swing looks like one. A rest is seen, not guessed: readings more than `MaxReadingGapS` (1 s) apart start a
  move's hold again, and a rest the time-up looks at has no such gap (a gap as long as the hold left one reading, taken
  for a rest; Sourcery on fork #284, 6 Dec 2026).
- **No clean value is still an answer**: when none is good, the value that came back both ways and went past the
  line the least is proposed (`LineTuneLevel.CameBack`), and the result says it may be slack (play, Minimum To Move)
  or wheels that answer late (`LineTuneRun.NotCleanAdvice`: the run sees that every value went past the line, not why).
  With Stanley that value is tried with more Overshoot Reduction too, as a good one is, and a trial that goes clearly
  less far past the line (`LeastPastSlackM`) is taken. The calm value after a cut has only to calm the tractor, anywhere beside the line.
- **What the run did goes to the log** (`LineTuneRun.Log`, `[Line tune] ...` lines): one line per value and move,
  with the numbers, so a bug report tells what happened without reading the positions.
- `LineTuneSim` with the steering a Steer Wizard measured (24 deg/s, 0.19 s late) matches a tractor at 3 to 4 km/h
  and is far too pessimistic at 6: do not read field advice from it.

**Both ways compared** (the panel's *Try both modes* tick, `linetune.start|both`, `LineTuneViewModel.StartBothCommand`;
a tester asked "can it test Pure Pursuit and Stanley and suggest the better?", 5 Dec 2026). `LineTuneBothModes` runs the
operator's own way first, as a run of its own (`LineTuneRun.OwnMode`), then the other way from his values for it, at the
speed the first measured at (`LineTuneRun.MeasureAtKmh`), on the same line or the next pass; it starts the second only
once the first's last move back shows on the line (`ExpectedNudge`, `MoveBackDueS`: taken for a hand, it stopped the
second run). Every value tried carries its way in the override (`GuidanceGainsOverride.Stanley`), and the cycle steers
the line by it (`GuidanceStep.LineStanley`: the line guidance, the front implement's follower and the Go around speed
check; a U-turn, the way onto a pass, contour and a recorded path keep the operator's way); the integral is one number in
each way's own units, so it starts from 0 when the way changes. The other way's first value goes in only once the
operator's own way holds the line (the join wait), so the way changes with the tractor on it, and its hold is not
counted as that value's. The choice (`LineTuneBothModes.Choose`): a value good on both moves beats one that only came
back, which beats none; between two good ones the clearly quicker (the share and slack a run chooses values with), then
the one less past the line by more than 2 cm, then fewer swings; between two that only came back, less past the line
first; otherwise the operator's way stays (`Tie`). Stopped while the other way is measured, the first way's value is
offered, said as its only. *Use these values* sets the way too (`GuidanceConfig.IsPurePursuit`) with its values; the
other way's settings are left as they were. Each way's run keeps its record, and the comparison one more (the best of
each way, `bestOfEachMode`, and why). The Status frame's way byte is a flag (1 Stanley), as before the comparison;
"both ways" is the first byte of the frame's tail. Tests:
`LineTuneBothModesTests`, `LineTuneViewModelTests` (`Both_modes_...`), `LineEntryPipelineTests`
(`A_tuning_runs_way_of_steering_steers_the_line`, `..._does_not_steer_the_way_onto_the_pass`).
After Sourcery's review of fork #541 (5 Dec 2026): the cycle takes the run's override once (`GuidanceStep._cycleGains`):
read at each use, a value swapped by the host loop part way through a cycle steered the line by one way's gains and the
other's formula. Between the two ways a nudge that is not the first run's own is a hand at once, and ends the comparison
with the first way's value (only the first run's last move back, still on its way and the line where it was before that
move, is waited for; `LineTuneRun.NudgeBeforeLastMove`): waited for, a hand nudge was taken into the second run's line. A
steering setting changed or another vehicle profile loaded while the other way is measured offers nothing
(`ILineTuneSession.Invalidate`; `Stop` then `DropResult` ended the comparison with the first way's value, found for other
settings, and the drop then found nothing to drop). A comparison that ended with no value says the operator's own way
(`LineTuneBothModes.Stanley`; it said the other way's, and the panel and the record with it). The comparison's record is
kept when a way has a value begun and not finished (stopped part way through its first value, it was left out beside the
run's own record). "Both ways" had been put in bit 1 of the way byte, which the page of an older build reads as a whole
byte (`!!u8()`: Stanley whatever the way); it is now the tail's byte, and a page of the builds in between reads no
comparison, as with one way. Tests: `LineTuneBothModesTests` (the wait between the two ways, reached with the wheels held
straight on the first way's last value), `LineTuneViewModelTests`, `LineTuneFrameTests` (RemoteServer), `LineEntryPipelineTests`
(`A_tuning_run_that_swaps_its_gains_part_way_through_a_cycle_...`).

## Smart WAS: only where the tractor drives straight
The AutoSteer page's Smart WAS (`SmartWasCalibrationService`, `SmartWasViewModel`) learns the wheel angle sensor's zero
from the angle the wheels hold with AutoSteer on the line. Fork only (official develop has the same code without these
rules). On a tester's Maxxum (7 Dec 2026) it was applied four times in 17 s on short runs on a slope with the seed drill
lifted (WAS offset 3 -> 210, 1.5°), and sowing the next day the tractor ran 9 to 10 cm left of its line both ways,
steering +1.4°: each Apply shifted the samples it had by the offset and offered Apply again at once, and the samples
included the way back onto the line. Now:
- **A sample counts only where the tractor drives straight**: it waits until 10 m have been driven past it
  (`StraightHalfM`) and is kept only if the pivot's path from 10 m before it to 10 m after it stays within 5 cm of the
  chord (`StraightToleranceM`), the chord at least 0.9 of the 20 m (reversing folds it). The path is every fix of the
  GPS cycle (`AddPosition`, from `AutoSteerService.ProcessSimulatedPosition`, points 0.25 m apart in a ring of 512);
  a step over 1 m between two fixes (`PathGapM`: fixes lost, a jump; 36 km/h at 10 Hz; between two fixes 1 m apart a
  tractor at its tightest that left their chord and came back on it was at most 1.25 cm off it, at 2 m the whole 5 cm), or more than a second between
  them (`PathGapS`, the monotonic clock: fixes lost while the tractor turned and came back near the last one), starts it
  again and drops the samples waiting, as the path between is not seen. So does a fix the cycle's fix checks turned down
  for its quality or HDOP (the cycle goes on and steers with it), one the RTK hold moves (more than 5 mm) or the first
  after the Offset Fix changed (every place moved by its step, `_pathDriftE`), and no sample is taken until a fix that is
  none of them (`ProcessSimulatedPosition`'s `measuredBy`, Sourcery on fork #657). A fix turned down only for its
  corrections' age (older than Max differential age, its quality and HDOP passing and 4 satellites or more, as a fix is
  valid by: `GpsFixQualityValidator.TurnedDownOnlyForCorrectionsAge`, which allocates no message on the cycle, the rule
  the implement's GPS takes the tractor's fix by too) is measured by (9 Dec 2026: a tester's tablet lost the internet
  11 s before AutoSteer went on, every fix of the next 90 s was RTK fixed on corrections 13 to 103 s old, and every
  reading was left out; replayed, about half were straight). Curves, U-turns, the way onto the line, a lateral move and
  Tune on Line's 30 cm moves are left out; how many is told (`NotStraight`, the panel's *Left out, not straight*: the
  readings dropped at a gap or by a full queue too, and those that came with no path seen, told at the next fix; Apply's
  record counts the readings still waiting, which it lets go). Those left out for a fix the checks turned down itself
  (waiting at such a fix, or come while the last fix was one: `ProcessSimulatedPosition`'s `poorFix`) are counted apart
  (`NoFix`, the panel's *Left out, poor GPS fix*, hidden with a host from before it; `leftOutNoFix` in Apply's record), so
  the operator sees why none counts; at a place the RTK hold or the Offset Fix moved they are not straight (Sourcery on
  fork #660: those were told as a poor fix too).
- **Apply starts again with no samples** (`TakeForApply`, in place of official's `ApplyOffsetCorrection`: the
  calibration handed over and the samples let go in one step, so a second press finds nothing), so Apply is offered
  again only after 200 samples taken with the new zero; the path starts again too, so a reading of the first 10 m after
  it, which the module may have measured with the zero before, is never kept.
- **One steering set-up**: the samples are of the vehicle and tool profiles (their names and files), WAS offset, counts
  per degree, Ackermann and Invert WAS in use when they were taken (`Setup`); another one (a profile loaded, another file
  under the same name, the WAS zero set by hand or by the wizard) starts again with nothing at once, on the thread that
  made the change (the store's and the AutoSteer settings' PropertyChanged, `SetupChanged`: with no fix or reading coming,
  Apply was still offered), and Apply refuses a calibration of another set-up; the one it takes is turned into counts by
  its own set-up's counts per degree (`SmartWasSnapshot.CountsPerDegree`). Every change is counted as it is made
  (`_setupChanges`, in the stamp each reading, fix and Apply compares), so one changed and put back between two looks
  starts again too, with the readings taken meanwhile.
- **The record keeps what the samples were taken in**: the share with a section on (`sectionOnShare`, from
  `ISectionControlService.IsAnySectionOn` at each sample; the panel's *With a section on*), the mean speed
  (`meanSpeedKmh`), the samples left out (`leftOutNotStraight`) and the tool profile in use (a note): the angle the
  wheels need to go straight changes with the implement's load. The panel says to do it while working, on long straight
  passes.
Threads: `AddSample` on the PGN 253 receive thread (under the AutoSteer service's lock), `AddPosition` on the GPS
cycle's, the commands on the host loop; all its state under `_dataLock` (whether it collects also read without it, a
volatile field, as a quick look made again under the lock); a second Start while it collects changes nothing; a snapshot carries a version that only grows
(`SmartWasSnapshot.Version`), and the view model leaves one older than the one it shows (each is published outside the
lock, from three threads: a late one brought back Apply on the samples let go); Start and Stop publish one at once, as
do a gap and a full queue that leave readings out; each subscriber is told on its own and one that throws is written to
the log, never reaching the GPS cycle or the receive thread (`Publish`). Sourcery on fork #657. The three numbers end the
Status frame's tail (f32, i32, i32). Replayed on the tester's day logs: 5 Dec (zero 3, sowing) gave about 0; 7 Dec's short runs gave 48 samples,
no Apply; 8 Dec gave -1.45°, back near the zero of 5 Dec. Tests: `SmartWasCalibrationServiceTests`,
`SmartWasPathFromCycleTests`, `SmartWasApplyTests` (ViewModels), `SmartWasFrameTests` (RemoteServer).

## Each implement's own steer angle in work
Tool › Switches › *Steer angle in work* (`ToolConfig.SteerTrimInWork`, `tool.steerTrimInWork`, degrees, ±5, saved with
the tool profile, 0 in a new one, one saved before it and an AgOpenGPS one; fork only; Fork Extras › *Each implement's own
steer angle in work*, `steerTrim`, on, switched with AutoSteer off). A no-till drill in work pulls the tractor's rear to one
side: on a tester's Maxxum the wheels went straight at 0.15° lifted and at 1.4° sowing (Monte, 9 Dec 2026; replayed from
his day logs), so a WAS zero learned either way left the tractor about 9 cm beside its line the other way. The WAS zero
stays the tractor's own (set with the implement lifted); each tool profile keeps the angle it needs in work, added to the
guidance's while the work switch says in work.
- **The rule** is `SteerTrim` (`Models/Tool`, pure): the work switch must say the other thing for 0.5 s before the state
  changes (the same drill's sensor dropped to lifted for a tenth of a second five times in a few seconds at 5.5 km/h), the
  angle then moves to its new value at 1°/s (a step over 0.5 s, a host loop held up, is taken as 0.5 s), and for 5 s after
  a change a Smart WAS reading is neither lifted nor in work (`SteerWork.Settling`: the pull is still changing). With the
  extra off or the tool's work switch off it is "not told apart" at once and the angle eases out. After Sourcery's review
  of fork #662 (9 Dec 2026) a reading is also neither while the work switch says the other thing and is held, while the
  angle added moves (a setting changed, or easing out with the extra off: then left out even when not told apart), and
  while the work switch is not heard; one not heard is not in work (as `ImplementWorkSwitch` reads the board's), so the
  angle eases out, and heard again it settles as a change does. `Reset` puts it back to nothing.
- **`SteerTrimService`** (`Services/AutoSteer`, registered in `BackendServices` with `ISteerTrimState`, started and stopped
  by `WebBackend`; its class comment states its thread): on the host loop, its own 10 Hz timer steps the rule from the work
  switch's level the view model sets at each GPS cycle (`IModuleCommunicationService.WorkSwitchHigh`, from PGN 253 or the
  implement's own GPS board) read as Tool › Switches reads it (in work = level != active low), and hands the angle to
  `IAutoSteerService.SetSteerTrim`. Whether the work switch is heard: the board's input
  (`ImplementGpsService.WorkInputHeard`) when the board owns the switch, else a new PGN 253 in the last 2 s
  (`LastSteerReading.ReceivedTicks`, timed by the service's clock): with no steer module the level stays where it was,
  which read active low is in work. `AutoSteerService.UpdateGuidanceResults` adds it (GPS cycle thread) while AutoSteer is
  on, not paused and not reversing, and not to a result with no line (`PgnBuilder.NoLineDistance`: the cycle switching
  AutoSteer off), the sum held to Vehicle › Max Steer Angle, before the deadzone; the runaway check and the chart compare
  the wheels with the angle sent. Engaged in work it is added at once, not eased in: driven by hand the wheels already hold
  it to go straight. The simulator follows the guidance's own angle (`GuidanceStep.SimulatorSteerAngle`, before it: it
  has no load to pull it), Free Drive is not touched. The service's stop puts it back to 0 and resets the rule.
- **Smart WAS learns both** (`SmartWasCalibrationService`, given `ISteerTrimState`): each reading is kept with what the
  work switch said at its moment, lifted to the tractor's samples (the WAS zero), in work to the implement's
  (`_workHistory`: `SmartWasSnapshot.WorkSampleCount`, `WorkMedian`, `RecommendedTrim` = the median in work less the lifted
  median, shown against the zero in use until the lifted ones give one; `HasValidTrim` only with the lifted ones valid
  too, confidence over 40 (its size scored against the setting's ±5°) and within ±5°), settling left out and counted
  (`Settling`). The angle in work is a difference of two medians taken with one zero, so a later WAS zero leaves it alone;
  taken alone against a zero only assumed right, a later Apply of the zero left it off by as much (Sourcery on fork #662),
  so it is never applied alone. Whether they are told apart, and how the work switch is read (active low, the board's
  input or the module's), is part of the steering set-up (`Setup.Splits`, `WorkActiveLow`, `WorkFromBoard`): changed, it
  starts again. Apply (`SmartWasViewModel`) takes the WAS offset from the lifted ones and, when valid too,
  `SteerTrimInWork` rounded to 0.01° into the tool profile in use, both saved, and the record keeps both (`wasZeroApplied`, `trimApplied`,
  `workSamples`, `recommendedTrimDeg`, `trimBeforeDeg`, `trimDeg`, `leftOutSettling`). Off, or with no work switch, every
  reading is the tractor's, as before.
- **The page**: the setting under Tool › Switches with the work switch (`data-fx="steerTrim"`), and in Smart WAS a card
  *Implement in work* (now lifted, in work or just changed; its samples, angle, confidence, left out; the angle set and
  the angle added now), the statistics titled *Tractor (implement lifted)* and the advice for driving both, shown while
  they are told apart. The Status frame's tail ends with it (`SteerTrimDto`: u8 bits told apart / valid, i32 samples in
  work, f32 angle, f32 confidence, i32 left out settling, u8 the work state now, f32 the angle added now;
  `SceneProjector.SteerTrimProvider`, wired from the service), the Config frame's tail with the tool's setting (f64);
  `transport.js` reads each only when the frame has it.
Tests: `SteerTrimTests` (Models), `SteerTrimServiceTests` (the angle in PGN 254, lifted, in work, reverse, paused, no
line, the lock, off, a steer module not heard, started again),
`SmartWasSplitByWorkTests`, `SteerTrimProfileTests`, `SmartWasApplyTests` (ViewModels), `SteerTrimFrameTests`
(RemoteServer).

## Every value a calibration measures is kept
Renato's rule (30 Nov 2026; fork only): a calibration keeps every value it measures, with the date, on the vehicle
profile, even one nothing reads yet, whether the setting was changed from it or not. A value thrown away has to be
measured on the tractor again when a later feature needs it (the Max Steering Angle step kept only 90 % of the smaller
lock; the circles' diameters, Tune steering's first movement each side, wheel speed at each PWM and gains tried, and
Tune on Line's numbers for each value tried were in the log only, for 2000 lines). Each step builds a
`CalibrationRecord` (`Models/Calibration`: its kind, its outcome (set, not set, found, taken, kept old, stopped), a
summary, the numbers by name with the unit in it (`rightDeg`, `diameterM`), tables (one row per PWM, gain or value
tried) and its own lines) and adds it to `ConfigurationStore.Calibrations` (`CalibrationLog`, stamped with the time and
the vehicle profile in use; a line tune run ended by another profile loaded names the one it was measured on).
`CalibrationHistoryService` (`Services/Calibration`, registered in `BackendServices`, started and stopped by
`WebBackend`, host loop; not the view model) writes each as one JSON line of `<data folder>/Calibrations/<vehicle
profile>.jsonl` as it comes, puts that vehicle's history back in the store when another profile is in use, moves the
file with a rename (`IConfigurationService.VehicleProfileRenamed`), never deletes it (a profile deleted and made again
finds its history), and writes the bug report's `calibrations.txt` (every value of the newest 100, newest first, and
the other vehicles with a history). What keeps a record: Roll zero, WAS zero (the wizard and the AutoSteer page), the
motor test's ramp, Maximum Steering Angle (both locks, the start, still turning), the CPD and Ackermann circles (the
diameter, the path, the angle held, the measures used, the value before), Tune the Wheel Response (each side's first
movement, the wheel speed table, the left / right check, each gain tried, then taken or kept old), Smart WAS's Apply,
and Tune on Line (each value tried, out and back, then taken or kept old). A new calibration adds its record where it
has its result; `CalibrationLog.Latest(kind)` is how a later feature reads one. Tests: `CalibrationLogTests` (Models),
`CalibrationHistoryServiceTests`, and the steps' own (`MaxSteeringAngleStepTests`, `CircleTestFeedbackTests`,
`SteerWizardTuneTests`, `LineTuneViewModelTests`, `AutoMotorCalKpRampTests`, `WasCalibrationStepViewModelTests`,
`RollCalibrationStepViewModelTests`).

**Nothing measured is lost on the way to the disk** (Sourcery on fork #422, 4 Dec 2026; #492, 5 Dec). A record waits
in the service's `Unwritten` until it is on the disk (every one, however many: they are made by hand), not in the
model: `CalibrationLog` holds data only. One the disk refused is written before the next record and at the next start
(`Flush`, the warning says how many wait). Each backend has a store of its own (`BackendStateLease`), so at `Stop` what
waits, and a record added to that store after it (a run that ends as the backend stops), is handed on to the next
service started on the same folder (`HandOn`, `TakeHandedOn`, a static list by folder): on Android and iOS the process
outlives the backend. A record is appended in one write as a line of its own (`Append`): after the start of one whose
write failed part way, it goes on a new line, the part left as a line reading leaves out. A vehicle's file name is its
name with `%XX` for each character a file name cannot hold or a leading or trailing space or dot, `%` itself too
(`SafeName`, `NameOf`; "" is `%`), so two names never share a file (`A:B` and `A_B` did). A history kept under the
name the first build (1 Dec) gave the file is read and moved to it where it is certainly that vehicle's: the first build
kept the name as it was and no name leads there now (`FirstSafeName`, `FirstNameFile`: "50%" was `50%.jsonl`). A
rename moves the history through `<new>.jsonl.moving` (the old file and any move half done merged in, then onto the new
name), so a rename by letter case alone keeps it on a disk that ignores case; a history already under the new name is
merged in time order (`Merge`, by `When`, the same line once); a move the disk refuses is read from both files and tried
again with the next record (`_moves`, kept in `renames-not-made.json` for the next start), and a `.moving` file left by a
stop is finished at the next start (`FinishMoves`). A record not written yet goes with the rename. Only the newest 500
records of a file are read (`ReadNewest`), a line in two files once (a merge whose source could not be deleted; two
spellings of one file on a disk that ignores case are read once, `ThereByExactName`), in time order, and
`calibrations.txt` counts every line. A run stopped part way keeps what it had: the circles ("Stopped before the circle
was complete", or the step left; not while Ackermann 100 settles before a circle, when what the run holds is the circle
before), Maximum Steering Angle (the push made, a push stopped part way with its last reading, `rightPartWay`, a push
the wrong way with the reading that stopped it, `rightWrongWay`), Tune the Wheel Response's `reactionS` whatever its
outcome. The motor test's ramp keeps a row per gain tried (`ramp`: pass, kp, movedDeg, modulePwm) and `minPwmFound`;
Tune on Line keeps the look-ahead settings it ran with (`LineTuneRun.SpeedFactor`, `AcquireFactor`, `MinLookAhead`),
not those of a profile loaded while it ran. A circle's refusal is written with a point in any language (`CircleRun`,
`MeasurementError`). After Sourcery's review of fork #530 (5 Dec 2026): a line repeated in one file is as many records
(two readings can be the same to the last digit), and across the files read, or merged, a line is one file's record again
only as often as that file has it (`ReadNewest`, `Merge`: a count per line, not a set), wherever in the file it is, so
the report's total is right with files longer than the newest 500. A record handed on after the next service's start is
written at once (`Following`, the service on each folder, `TakeLate` posted to its host loop): it waited for that
service's next record. A rename is kept in `renames-not-made.json` from before its history is moved until it is
(`OnVehicleRenamed`), and the old name's history still under the first build's name goes with it (`MoveHistory`, read
from there meanwhile). The renames file not as `_moves` says (its write or its delete refused) is tried again with
every flush and at the stop (`_renamesNotKept`): a rename made whose entry stayed on the disk was made again at the
next start, taking the history a new profile of the old name had by then. The file is written aside (`.new`) and put in
its place whole: one written aside and whole that a stop kept from its place is read at the next start in the file's
stead (the newer), and both go once every rename is made. Tests: `CalibrationHistoryServiceTests` (the eight under
*Sourcery on fork #530*).

## Guided hand tests
App menu › Simulator › *Hand Tests* (fork only; `Docs/HAND_TESTS.md`): the tester's list of tests still to do by hand,
loaded as a pack file (`HandTestPack`, `Models/HandTests`: JSON, `format` `agopenweb-hand-tests`, version 1 words
only, version 2 with a test's `setup`; refused whole with the reason when anything in it is wrong, and a later version
refused by this one). One window over the map (`#ht-win`, `js/hand-tests.js`): the list, then the test
being done step by step (Do, Should, As Expected / Not as Expected, a note, Passed / Failed / Stop Test), then the list
again; not a menu panel, so a tap on the map or a menu leaves it; a failed test offers a bug report with the steps
written in, and Bug Report opened from the menu while a test is being done is written for that test at its step (a
report made from the window's words is cleared once no test is being done; words the tester typed are left alone:
`onBugReportOpened` in `js/hand-tests.js`; test 62's dump was named as test 61, 6 Dec 2026; after Sourcery's review of
fork #602: the note typed is saved first and is in the report, the report follows a step that reaches the page after the
panel opened until Create is pressed, a report counts as made only once the host says `Saved:` after the press, and the
same words written again keep that; after Sourcery's review of fork #618: the note in the report is the host's (one line,
`MaxNote`), a sentence the tester added after the description is kept there as the report follows the step
(`addedByOperator`), Create pressed while a step, mark or note is on its way waits for its frame, a second at most
(`holdCreate`, capture phase), and a report is made only by the host's `Saved:` naming its own zip, each press on its own
(`savedAs`, the slug `app.bugReport` gives the title); after Sourcery's second review of fork #618: a hold with no frame
in its second sends nothing and asks to press again (`giveUpHold`), a failed test's report nobody asked for is cleared
too, the sentence of a report asked for and not made goes on with the next step (`sent`, kept apart from the window's
`desc`), the zip's name is matched with any one unit for a character outside ASCII (`slugPattern`: .NET's lower case is
not JavaScript's) and a `_2` after a second report of one name in the same second (`DebugDumpService.WriteDump` makes
each dump a file of its own, `NewZip`: the second wrote over the first; official develop the same), and a tab in the
note is a space; after its third: only a command the host takes is waited for, by what tells its frame from the test
before (a mark that moves the test on is its next step, `takesStep`), every frame is looked at as it comes, a press after
a hold given up waits for the command still, which is no longer waited for 10 s after it was sent (`WAIT_MS`), and
`NewZip` tries every name taken; after its fourth: a wait is for what its command changes in the test it was sent in, a
later command for the same thing taking its place (a frame carries only the last state; a mark already there ends the
wait too, and a note is sent when it is not the one last sent, `forget`, `pendingNote`), a frame of another test ends
the waits of the test before and gives up a held Create, the note is trimmed as .NET trims (U+0085) and never cut
inside a pair of UTF-16 units, and a failed test's report keeps the sentence added to that test's step report;
`HandTestsPageTests` runs the script in node). `HandTestService` (`Services/HandTests`, registered in `BackendServices`, started in
`WebBackend.StartServices`, owned by the host loop, not the view model) keeps the pack and `results.jsonl` in
`<data folder>/HandTests/`, writes `[HandTest]` log lines and a bug report's `hand_tests.txt`, and publishes its state
as one JSON snapshot that `MapBroadcaster` sends as the HandTests frame (type 100, kept clear of the official numbers)
in the seed and when its version changes. Commands `handtest.*` (`RemoteServerWiring.HandTests.cs`). **It guides and
records; it changes nothing else**: the window sends only `handtest.*` (`HandTestsPageTests` holds it), never
AutoSteer, sections, Bench, Free Drive or a setting. Packs are the tester's data (field and machine names): never in
the repo. **A test's setup** (version 2, `HandTestSetup`): shown first (*before the steps*), done on *Prepare*
(`handtest.prepare`) by `HandTestSetupRunner` (`RemoteWiring`, host loop, not the view model; by the paths a screen
uses): it checks what the test needs (simulator, real receiver, RTK: checked, never switched), loads the vehicle and
tool profiles (`ProfilePicker`; the ones in use put back when the test ends, `HandTestService.Ended`), makes the test's
copy of a field once (`HandTestFieldCopy`: the field only read, the test's obstacles and tracks drawn in the copy only,
marked by `handtest.json`, built aside and moved into place; a folder of that name without the marker is never
written), opens it (`field.openOnly`), chooses the track (`SelectTrackAt`) and puts the simulator at the test's start,
standing (`start`, `SetSimulatorCoordinates`); nothing while AutoSteer is on or a real tractor moves; the first step that cannot be done stops it with the reason, *Try Again* or *I'll Set It Up*
(`handtest.byHand`). The steps are refused until it is prepared or set up by hand; the result says which (`setup` in
`results.jsonl`). **Seen by the app**: while the steps are shown, every `[Screen]` line (`OperatorMessageLog.Told`) and
AutoSteer on and off are noted with the test (`HandTestService.Seen`, posted to the host loop), shown under the step and
kept in the result (`seen`), `hand_tests.txt` and a failed test's bug report. Tests: `HandTestPackTests`, `HandTestSetupTests`, `HandTestServiceTests`, `HandTestFieldCopyTests`,
`HandTestsPageTests`.

## CI/CD

GitHub Actions workflows, split by purpose:

- **`build-and-release.yml`** ("CI") — on every push / PR to `main`: runs the test suite plus a
  compile-check of the Desktop and Android heads. No packaging, no releases. macOS and iOS are no longer built
  (official #1161, 23 Dec 2026: GitHub's macOS runners held up checks and releases; the jobs are commented out; the official
  repository builds its `.dmg` and checks iOS once a day on a Blacksmith runner, #1173; here those two jobs are skipped, as
  with no such runner they would hold the beta up).
- **`build-deploy-bundles.yml`** — the single packaging + release publisher. Runs the
  `deploy/{linux,windows,macos}/package.sh` scripts + builds the signed Android APK on clean runners:
  - on a **`v*` tag** (or manual dispatch with a tag) → publishes one complete Release, marked
    prerelease so it never shows as "Latest" (the beta is the build users run), with every
    artifact: Linux daemon (x64/arm64) + desktop launcher (x64/arm64) tarballs, Windows zip
    (launcher + service installer) and the Android APK (no macOS `.dmg` since #1161); its notes end with every
    PR merged since the previous version tag (GitHub's generated notes, `.github/release.yml`);
  - on a **daily schedule** → refreshes a rolling `beta` prerelease with the same artifacts, only
    when `develop` has moved on since the beta was built (otherwise the run builds nothing);
  - on a manual dispatch, by its `publish` input: `beta` (default) refreshes the rolling
    beta from `develop` right away (title carries build time + commit; fork only: its page lists the PRs merged since the beta it replaces,
    step *Changes since the previous beta*, made before that beta's tag is deleted); `release` publishes
    the Release named by `release_tag`; `none` builds + uploads artifacts only (dry run).

- **`pr-harness.yml`** and **`harness-report.yml`** — a PR's harness round, run in the author's fork, and the check of its
  signed report on PRs into the official `develop` (`Docs/HARNESS_ROUND.md`); not on this fork's own PRs.

- **Scenario harnesses, nightly** — eleven workflows, each running its harness on `develop` (when it has a
  commit from the last 25 hours) or by hand, keeping its findings report as an artifact and in the run's
  summary; PR CI only builds them. GitHub's own schedule started them 5–8 hours late every day, so the bug
  report Worker starts them (`Tools/bugreport-worker`, `NIGHTLY_CRON` 05:07 UTC, 23:07 US Central, `NIGHTLY_WORKFLOWS`
  in its `wrangler.toml`: a change there needs `wrangler deploy`) as a `workflow_dispatch` with `nightly=true`, which keeps the 25-hour check;
  side by side, each on its own runner: `field-scenarios.yml`, `steer-wizard-scenarios.yml` (also fails when its safety watch saw the
  wheels move when they shouldn't), `vehicle-tool-scenarios.yml`, `machine-module-scenarios.yml`,
  `gps-ntrip-scenarios.yml`, `job-scenarios.yml` (the five job harnesses, up to about 80 min, one combined report), `isobus-scenarios.yml`,
  `web-client-scenarios.yml`, `update-scenarios.yml`, `working-day-scenarios.yml`, `dump-replay-scenarios.yml`.
  The slow ones that rarely change (the Vehicle & Tool settings sweep, working day, update, dump replay) run only when a
  commit of the last 25 hours touched what they cover, and every Sunday whatever changed (`.github/scripts/nightly-fresh.sh`,
  the paths in each workflow; add a path there when a harness starts covering more). Each harness's `README.md` says what it covers.

To cut a release (about weekly, so each one stays small): bump `sys/version.h` and the three heads' display versions, then push a tag — `git tag v26.7.x && git push origin v26.7.x`. A summary on top of the generated list goes in with `gh release edit`.

## Legacy Code

- `ABLine.cs` - Marked `[Obsolete]`, retained only for AgOpenGPS file I/O compatibility
- Use `Track` model for all new guidance code
- `TestRunner/` - Legacy console test harness, superseded by NUnit test projects in `Tests/`
- `Simulators/AgOpenWeb.VehicleSimulator` - Avalonia desktop dev tool, kept as is
