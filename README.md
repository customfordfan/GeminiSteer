# AgOpenWeb: passive implement steering fork

This is a fork of [renatorgr/AgOpenWeb](https://github.com/renatorgr/AgOpenWeb) (Renato's fork), which is itself a fork of [AgOpenGPS-Official/AgOpenWeb](https://github.com/AgOpenGPS-Official/AgOpenWeb). It is kept at [customfordfan/claudesteer](https://github.com/customfordfan/claudesteer). Everything in Renato's fork is here too; Renato's changes are described below, and what this fork adds on top of them comes first.

**Beta build of this fork:** [customfordfan/claudesteer releases › beta](https://github.com/customfordfan/claudesteer/releases/tag/beta)

## What is different from Renato's fork

This fork's goal is the best precision the system can reach when the implement is pulled behind the tractor and is not steered itself (a "passive" implement, such as a trailed seed drill), and never worse than steering the tractor alone. The main additions:

- **A GPS on the implement.** A second receiver on the implement (Network IO › Implement GPS, off by default) tells where the implement really is, including when it slides downhill on a slope. Its settings are in Tool, the setup wizard has a step for it, and it has its own card on the top bar. The implement is drawn where its GPS puts it, and its roll shows on the roll gauge beside the tractor's.
- **Sections and painting follow the implement.** With the implement's GPS trusted, the sections switch and the map paints where the implement really is, and the fence and obstacle safety stops look there too.
- **Steering the tractor for the implement.** An optional setting (off by default) that steers the tractor so the implement's working point stays on the line, on AB lines, curves, contour passes and U-turns. It learns each tractor and implement pair as it works, and Tool › Type has a *Reset implement learning* button. Every stop it makes takes AutoSteer off with an alarm and a message; it never falls back to plain line guidance.
- **Which distance is whose.** The light bar shows the tractor's distance from the line and, under it, the implement's.
- **Realistic simulator.** A tick box on the simulator bar adds roll, pitch and side draft on average ground, and the simulator can send an implement GPS, so this can be tried without a tractor. The simulator never steers a real steer module.
- **Data written for field trials.** The implement GPS day file records how far the implement is from its pass, so trials can be judged afterwards.
- **Zeroing the roll by turning round**, for the implement and for the tractor.
- **Show all lines**, **Quick AB** recording from the tractor or the implement, **Check for Updates** (Windows) that installs this fork's beta or stable release.
- **Documentation:** this fork's `CLAUDE.md` and the pages in `Docs/` describe each of these in detail. A plain-language explanation of every feature follows [just below](#the-features-this-fork-adds-in-plain-words).

## The features this fork adds, in plain words

Everything below is on top of Renato's fork. Where it lives in the app is given for each one, and "off by default" means you switch it on yourself. Most of this has been tried in the simulator; features marked "not tried on a tractor yet" in the longer notes in `CLAUDE.md` should be tested carefully before you rely on them.

### Knowing where the implement really is

**A GPS on the implement** (Network IO › Implement GPS, off by default). A second receiver on a trailed implement, such as a seed drill, tells the app where the implement really is. A trailed implement normally follows the tractor's hitch and the app assumes it never slides; on a hillside it does slide downhill, and the map used to show it in the wrong place. With this on, the implement is drawn where its own GPS says it is. The receiver's own page (a small card on the top bar, button "Impl") shows its position, satellites, fix quality and roll. Only one board is listened to at a time, and the app ignores copies of the same reading. How to use it: fit the second receiver, set it to its "Implement" role, switch Implement GPS on in Network IO, and fill in its height and sideways position in the same panel.

**The implement's work switch.** The same board can have a sensor wired to its WORK input (for example one that tells whether the drill is lifted). An option in Network IO lets that sensor act as the work switch for the sections, instead of the tractor module's switch. If the app can't tell the state, it treats the implement as not working, so sections never stay on by accident.

**Sections and painting follow the implement.** When the implement's GPS can be trusted (both receivers have their best, "RTK fixed" quality and the readings are fresh), the sections switch on and off, and the map paints, where the implement really is rather than where the tractor's hitch says. The safety stops at the field fence and at obstacles look at that same place. If the implement's GPS is lost, the app quietly goes back to the normal calculation. This is always on once Implement GPS is on; there is no extra setting.

**The implement's roll on the roll gauge.** If the implement's board measures tilt, the roll gauge on the map shows it as a thinner orange bar over the tractor's green bar, with the implement's number under the gauge. If the implement has no tilt sensor, the tractor's roll is shown as "borrowed" so you are never misled.

**Which distance is whose.** With steering for the implement on, the light bar's big number is the tractor's distance from the line, marked with a small green "Tractor", and under it is the implement's own distance, in the colour of the predicted path. An arrow shows which way to steer. The distance sits on a background so it can be read over the guidance line in day mode.

**Zero the roll by turning round** (Network IO › Implement GPS › "Zero by turning round…", and the tractor's version in the steer wizard's Roll step and under Tools › Roll Correction). You rarely have perfectly level ground to calibrate tilt on. Instead you stand still for ten seconds, turn the machine a half turn on the same spot, and stand still for ten more. The app takes the average of the two readings as the "zero", and half of the difference is how much the ground leans. A card shows live checks (still enough, good GPS, turned about 180°, standing on the same spot) in green and red, so you know the result is trustworthy. Every result is kept in the calibration history.

**Where the implement was recorded.** With Implement GPS on, one line per reading is written to a daily file in the data folder (`ImplementGps/`), including how far the implement was from its pass. It is for judging field trials afterwards and goes into bug reports (last five minutes).

### Steering the tractor so the implement stays on the line

**The full story:** [what we tried for passive implement steering, what worked and what did not, in plain language](Docs/PASSIVE_STEERING_HISTORY.md).

**Steer the tractor for the implement** (Network IO › Implement GPS › "Steer the tractor for the implement", off by default). Normally AutoSteer keeps the tractor on the line, and a trailed drill wanders off it on slopes and in bends. With this on, the app steers the tractor so that the working point of the implement stays on the line instead. It works on AB lines, curves, contour passes, recorded paths and U-turns (U-turns only need to be about 10–15 cm accurate). It needs the machine's measurements in the vehicle and tool profiles, RTK on both receivers, and the tractor's roll.

**It learns.** For each tractor and implement pair, the app learns how the drill slips on different slopes and keeps what it learned (in the data folder, separately for the simulator so the simulator's lessons never reach a real field). Tool › Type has **Reset implement learning**, which asks first and wipes what was learned for the pair in use.

**Safe by design.** Whenever the app can no longer trust the situation (implement GPS lost, no RTK, roll lost, steering that isn't following, the error growing), AutoSteer is switched off with an alarm and a message, and a short record of the last 10 seconds is saved in the log. It never quietly falls back to ordinary line steering. It cannot be switched on while AutoSteer is on, and is refused if a measurement is missing.

**Where the steering looks.** The planned path of the implement is drawn on the map. Its hard-fence and obstacle guards also look where the real implement is, including during a U-turn.

**How it works, in plain words.** The app works out where the implement is now and where it will be a second from now, using the two receivers alone (no sensor on the hitch). It then plans the tractor's path for the next few seconds so that the implement, not the tractor, ends up on the line, and it corrects that plan on every GPS reading. It takes the slope of the ground ahead from the field's height map (see "Reading the ground" below), so it can lean into a side hill before the tractor feels it. On a bend the steering allows for the implement cutting inside the curve and for the tractor's heading being slightly off its body on a curve. When the tractor is joining a line (AutoSteer put on beside it, another pass picked, after a turn by hand) the implement is joined to the line however far off the tractor is, and the app looks further ahead at slow speed so it does not overshoot.

**A stronger learning, only where it helps.** Besides the simple learning, a second kind of learning runs quietly in the background and learns how the drill behaves in particular conditions (slope across, slope along, bend, speed). It is used in a part of the field only after it has been shown on a trial, on and off, to make the implement steer better there. Nothing is learned while the implement is lifted, and learning starts from walking pace (0.5 m/s).

**Never worse than tractor-only.** This was the rule for every step: on level ground, on side hills, terraces, bends, and in tests of the steering with noise and sliding, the implement must stay at least as near its pass as plain tractor-only guidance, on both the average and the worst few per cent. If a test showed otherwise it was fixed before going on. With the setting off, nothing changes at all.

**Seeing how well it is doing.** Under the light bar's implement distance the app shows the implement's average distance from the line, in the same yellow "avg" style as the tractor's. A short run on a field is judged afterwards from the implement's daily file against the simulator ("field trials"). When the implement is a little off its line the app does not stop for that alone; it stops only when the error is really growing.

**A temporary tuning page and live feed** (Network IO › Temporary tuning page; for the first field drives only and to be removed afterwards, see `Docs/TEMPORARY_TUNING.md`). Thirteen of the learning's numbers can be changed by hand with − and + (never with AutoSteer on). A read-only live feed, off until you switch it on, can send the implement, tractor and learning numbers (without any map position) to a private repository so they can be looked at from far away.

### Reading the ground

**A slope map of the field ("Ground ahead").** With a field open, the app builds a 1 m map of how the ground slopes, from the field's recorded heights and from the tractor's own fixes once they are 20 seconds old. It records the tractor's last 50 m with roll and pitch too. An implement antenna with no tilt sensor borrows the tractor's roll from this track. If the tractor's tilt sensor and the map disagree by more than 2° for 3 seconds, those cells are dropped. Terrace ridges are marked as poor fits and get no slope. It steers nothing on its own.

**A small, better height file.** The field's heights are now stored in a compact file (`elevation.bin`, about 3 bytes a point instead of 90): one point every two feet, RTK-fixed only, always the ground under the tractor's wheels, never the simulator's ground. A point replaces an old one only after four in a row show the same change (a day's height shift is taken off first, and terrace passes 5 ft apart do not count as a change), so changed ground is put right by itself. *Export Elevation* gives you the table back, and an old `elevation.csv` is taken in once. On a slope the map also gives the steering the pitch ahead in curves.

**How the existing elevation maps help the implement learn.** A field's recorded heights (from this app, or an `Elevation.txt` logged earlier by AgOpenGPS, which is imported as it is) are turned into the 1 m slope map. When the steering is on, the map tells it how the ground leans and rises along the line ahead, up to about 100 m from the tractor. So on a side hill or a terrace it can lean into the slide before the tractor feels it, and the learning starts from what the ground says instead of from nothing. The learning keeps what it learns on top of that, per field cell, so a pass the other way reads it the right way round. The map also says how sure it is; where the heights are few or disagree with the tractor's tilt sensor, the steering relies on it less, and with no map it steers as it does without one. Tests show an AgOpenGPS-logged field costs no precision against one logged by this app. In the simulator this made the implement's average error on terraced and graded ground smaller than with no map (for example 12 to 14 % less on a 14 % grade with a tow-between air seeder), never worse than tractor-only.

### Setting it up

**One place for the implement GPS settings.** Tool › Implement GPS holds the antenna measures (height, sideways position), *Invert roll*, both zero buttons and the WORK-input option, all in one tab, and the Steer Wizard has a matching "Implement GPS" step after Antenna Position (skipped unless Implement GPS is on). Switching Implement GPS on reminds you what to fill in, and switching it off also switches off steering for the implement.

### Trying it without a tractor

**Realistic simulator.** The simulator bar has a tick box "Add realistic roll, pitch and side draft". Ticked, the simulated tractor leans and slips on gentle, average side hills like a real one, and a trailed implement sends its own GPS readings just like a real second board. Without the tick box, the simulator still sends an implement GPS if Implement GPS is on. The simulator also stops turning its wheels at the tractor's own steering lock, uses the real wheelbase and antenna position of the vehicle profile, and never steers a real steer module (a "Bench" button is the one exception, for a steering motor on a desk).

**The 10x button is a time-lapse.** At 10x the simulator runs time ten times faster at the speed shown, instead of driving the tractor ten times faster, so a whole field can be worked in a tenth of the time with the same U-turns and sections.

### SureTrack:

This is the biggest feature that is not about the implement GPS. It is brought over from T's GeminiSteer fork and works the way John Deere's AutoPath does: the rows a planter puts down are **recorded while planting**, and every later machine (sprayer, harvester, cultivator) is **steered along those same rows**, even if it is a different width.The long design notes are in `Docs/SURETRACK.md`. How a farmer uses it:

- **Recording happens by itself.** When the implement has its own trusted GPS receiver (both receivers on their best "RTK fixed" quality at the same moment), the app records the rows whenever the sections are on and tells you once with a message. Nothing is chosen for you and AutoSteer is never touched by the recording. If you prefer, the Tracks screen has **Record SureTrack** to start it yourself and **Stop SureTrack** to keep it stopped until the field is opened again. With no trusted receiver nothing starts by itself.
- **Every planted pass keeps its own line.** The line for a pass is worked out from the rows recorded on that pass only, so a pass that was driven round a wet spot or a bend is followed exactly as it was driven. It is not copied from the straight pass beside it. The line is within about 3 cm of the pass as driven, and a missing or broken row in a pass changes nothing.
- **The app offers the saved rows when you open a field.** When a field with saved rows opens, it asks "SureTrack Lines Available - Use Them?". Say yes and the closest pass is chosen for you with no setting to adjust, and AutoSteer follows it. Say "Not now" and they wait on the Tracks screen.
- **Steered across the whole width, whatever implement you pull.** The recorded rows are laid side by side across the field. A different implement gets passes centred for its own width, so a 12-row combine header can run down the middle of 24-row corn. You can shift across a little, and the lateral and cycle buttons step from pass to pass. The passes are drawn on the map.
- **The rows come from the implement's sections.** There is no separate "number of rows" to type in. In Tool › Sections there is one setting, *Rows per section* (1 to 48), for planters where one clutch drives several rows. Each row is recorded at its own place across its section, so sections of different widths and an offset implement are handled.
- **The Tracks screen is kept small.** It shows the line list, *Record SureTrack* and *Guide SureTrack*; the many old row settings are hidden but kept.

### Lines and tracks

**Show all lines** (button on the right bar). Shows every saved AB line and curve of the field on screen at any zoom, hidden ones in grey. Tap one to pick it, then choose *Use line* (or *Unhide*, or *Delete line* with a confirmation). With AutoSteer on you can look and delete or Unhide lines, but not use or change the line you are steering on.

**Auto Track** (button on the right bar). With AutoSteer off, the app chooses for you the line the tractor is driving along: it compares the tractor's heading (looked at a few metres ahead) with the lines in the field and picks the nearest one that fits. It holds on to the chosen line and doesn't flip between parallel lines. A boundary curve counts only near its first lap.

**Line buttons from the start.** On a field you have just opened, the right bar now shows *next line*, *previous line* and *Auto Track* straight away, even before any line is picked. With nothing picked, next / previous choose the first / last line and Auto Track picks the line the tractor is facing. Before, they only appeared once a line was already picked, so there was nothing to press to pick the first one. Auto Track also searches every 1.5 seconds and slightly prefers the line you last engaged, so it does not jump to a neighbour.

**Quick AB: record from the tractor or the implement.** In the Quick AB dialog, when the implement's GPS is heard, you can choose "Record from: Tractor / Implement" to put point A, point B or a curve where the implement works, not where the tractor drives. If that position isn't good enough, the app says so instead of using the tractor's.

### Machine and tablet

**Check for Updates** (File / Application Menu). On Windows, press it to see whether the newer beta or stable build of this fork is available; if so, it downloads it, checks it, closes the app, installs it and starts the new version (and puts the old one back if the new one doesn't come up). On Android it opens the new APK download in the phone's browser for you to install. A green dot says a newer beta exists. Nothing is checked until you press it (the dot aside).

**Choose where updates come from.** The Check for Updates panel has a *Get updates from* choice: Claudesteer (the default) or GeminiSteer. Beta and Stable are listed for whichever you pick, and the choice is remembered. Picking the other one forgets what the last check found, so a version from one place is never installed as if it came from the other. It tells you plainly when you already have the latest version.

**GPS_Out started with the app** (Network IO, Windows only). Starts the GPS_Out program with AgOpenWeb, as AgIO's "Auto run GPS_Out" does, so a third-party device gets its NMEA position; the Windows download carries GPS_Out.
**Reading the screen.** The map accepts two-finger pinch to zoom and twist to turn; the section buttons strip can be folded down to a thin bar with a small arrow; the map bars' icons are sharp on big screens and brighter at night; the start-up screen shows the app's logo; and the distance to the RTK base is shown in System Data and on the GPS card, also when corrections arrive by radio.

**Fixes that came from using it in the field.**
- *Reversing with a John Deere GreenStar 2630:* while backing up, the position sent out to the display (PGN 100) now turns the heading round 180°, so the display's trailed implement no longer flicks to one side when you drive forward again.
- *The Windows program tells you why it did not start.* Starting a second copy, or an early crash, now shows a message box instead of doing nothing; crash details go to a file in the temporary folder.
- *The map no longer stays dark.* If the tablet's graphics surface is taken away (after a lift and turn, for example), the page loads itself again a second later, up to three times in two minutes, and the host's log says so.
- *Big jobs no longer cut the screen off.* A job with millions of painted cells used to make a connecting screen get too much data at once, so it kept reconnecting ("another screen has control", "no connection"). The painted ground is now sent in compact runs (about 37 KB for a job that was 74 MB).
- *Tick boxes show the real state.* Network IO › "Steer the tractor for the implement" and the simulator's realistic tick box now show the tap and the host's answer right, instead of staying ticked or flickering back.
**Bug reports are saved, not sent.** "Save the Report" writes the dump as a zip that you send to whoever gave you the build; no server is involved.

### Writing it down

`CLAUDE.md` and the pages in `Docs/` describe every feature above in detail for programmers. The longer lists of what Renato's fork adds follow below.

## From Renato's fork

The rest of this README is Renato's fork, which this one builds on.

> [!TIP]
> **Easier to read:** [Renato's documentation site](https://renatorgr.github.io/AgOpenWeb-Fork-Doc/) explains his fork's changes in short pages, with pictures. It does not cover what this fork adds.

- It adds a **sprayer readout**: boom pressure, flow and alarms from the sprayer's machine module, shown in a strip above the section buttons.
- It also carries [some changes that the official version doesn't have yet](#other-changes-in-this-fork).
- Everything else is the official AgOpenWeb `develop`, brought in by a pull request each day.

The official README follows [below](#agopenweb).

## Sprayer readout

What it shows:

- The pressure (bar), the flow (L/min), the actual rate (L/ha), and one small square per section in the section buttons' colours.
- An alarm, with a sound, for low or high pressure, for a flow that doesn't match the open nozzles, and for flow with every section closed.
- A warning when the module doesn't open or close a section that AgOpenWeb asked for.
- With a target rate set, the pressure that gives that rate at the current speed. It only advises: nothing is regulated.
- The strip only appears while a sprayer module is sending data.

Where the settings are:

- The settings (target rate, nozzles, pressure limits, flow tolerance) are on the module's own web page ([Sprayer_ESP32](https://github.com/renatorgr/Boards/tree/main/Sprayer/Sprayer_ESP32) 0.10 and newer, Settings tab), not in AgOpenWeb.
- The module works out the rate, the pressure for the target and the alarms; AgOpenWeb shows and sounds what it sends, as the official AgOpenWeb leaves the rate settings to the rate controllers.
- The section widths stay in AgOpenWeb (Tool tab).

What the module sends:

- PGN 160 to port 9999 once a second, then (Sprayer_ESP32 0.10 and newer) PGN 161 with ISOBUS process data (DDIs), see [Docs/PGN.md](Docs/PGN.md#sprayer-readout).
- An older program sends PGN 160 only: the strip shows its pressure, flow and sections, without a rate, a target or alarms.
- Firmware is in [renatorgr/Boards](https://github.com/renatorgr/Boards/tree/main/Sprayer): Sprayer_ESP32 for an ESP32 relay board, and the older Sprayer_Nano for an Arduino Nano with a relay board.

The readout was proposed to the official project in [AgOpenGPS-Official/AgOpenWeb#390](https://github.com/AgOpenGPS-Official/AgOpenWeb/issues/390). The maintainers would rather handle sprayer data the ISOBUS way, so it lives in this fork for now.

## Other changes in this fork

Most of these have been offered to the official project too. When one is merged there, it comes off this list. The same changes, with pictures: [the fork's documentation site](https://renatorgr.github.io/AgOpenWeb-Fork-Doc/).

### Switching the extras off

**Fork Extras page.** File / Application Menu › *Fork Extras* switches some of this fork's extras off on this computer. An extra switched off works the official way at that point, so you can try without it on the tractor without installing another build. Every extra is on by default but one (below). The choice is kept on this computer (not in the vehicle or tool profile), written in the log, and listed in a bug report. The two that change the steering (a front implement round bends, the S onto a line beside a hard fence) are switched only with AutoSteer off. The U-turn skip kept per field can be switched off (the choice then stays in memory and carries to the next field, as in the official app), and so can the simulator's 10x time-lapse (10x then drives ten times faster, as in the official app; switched only with the 10x off). One extra is off until you switch it on, as in the official app: the diagnostics line under the status bar (FPS, LINK, CTRL), which the official app shows only with the `.show_dev_overlay` file in the AgOpenWeb folder (that still works). With *Go around, low obstacles and the obstacle tools* off (switched only with AutoSteer off), an obstacle chosen as Go around gets a U-turn before it and a low one is hard, as the official app reads the field, and the Go around column, Low, the circles, drawing and ticking tools and their settings are hidden; the choices stay in the field for when you switch it on again. With *The U-turn tab's extras* off (switched only with AutoSteer off), the U-turn tab has only the official settings: no driving across a headland gap, a new line joined at its nearest point, AutoSteer off at a dead end with no way through the headland, U-turns planned for the tractor, no teardrop and U-turns at the turn line; those settings are hidden and kept. With *Field tools* off, Offset Fix's *Move the field instead*, the headland *Along the Passes* and the field card's *Unpainted in an area* are hidden and not taken (a headland already made along the passes stays). With *Steering tests* off (switched only with AutoSteer off), the Steer Wizard has no Tune steering step and Tune on Line and the sim bar's Bench are hidden; a line tune running stops and Bench goes off. With *Map drawings* off, the map is drawn as in the official app: the section bars instead of the implement's picture, the plain coverage colour, and the vehicle pictures as they are (no maker's colour, no dual or rolling wheels, no brake lights), and the green path of a U-turn drawn where the tractor goes, not where a front or a trailed implement goes; those settings are hidden and kept. With *Bug report* off, the bug report is made as in the official app: no Take Screenshot and the field's background image always in. Reports are saved as a zip, not sent (*Who a bug report goes to*, below).

- *Field card beside the buttons*, *Field card see-through and compact*, *Rate counts the sections on*, *Ground left, time left and work time*, *Slow down before a Go around bend*, *Speeds in km/h*: the extras of the same names below.
- *Web cards*, *AgShare*, *ISOBUS virtual terminal*: the official app has them built but switched off until its v1.0; this fork runs them. The virtual terminal changes the next time AgOpenWeb starts.
- The safety stops, the bug fixes and the log lines have no switch: with every extra off this is still not the official app.

### Obstacles and U-turns

**Obstacles.** In the boundary list, each obstacle gets its own choice: a U-turn before it, Go around (the pass bends round it), or Drive through.

- Trees can be added as circles with "+ Circles".
- Other shapes are drawn with "+ Polygon": tap the corners on the map, double-tap the last one to close it. Drawing goes on with the next obstacle until Finish with no corners tapped, or Cancel.
- Small obstacles can be made round: "Round all" rounds every obstacle up to 10 m across; a bigger one keeps its shape.
- "Size all" gives every circle up to 10 m across the diameter in the box.
- Obstacles ticked in the list (the box in front of each, or the one in the title for all) are outlined red on the map and deleted together with one confirmation. The outer boundary is never deleted that way.
- The Go around curve radius and safety margin are on the U-turn tab.
- Go around is still being tested: don't use it with AutoSteer on a real tractor yet.

**Go around beside the fence.** A pass that clipped one obstacle and, a few metres before the fence, the tip of another was steered straight through both, while the U-turn was planned as if the pass went round them. So there was no turn before the first obstacle, and AutoSteer went off with the alarm in front of it.

- Now the line steered and the U-turn get the same bend for a pass.
- A bend that is back on the pass at the fence but for its last millimetres is made.
- An obstacle with no room on either side no longer takes away the bend round the obstacle before it.
- Simulator only, not tried on a tractor yet.

**Go around after a U-turn.** After going round an obstacle on one pass, the U-turn at the end could land on a pass that runs through the same obstacle. The app then said "No room to go around Inner N on this pass: U-turn before it", turned before the obstacle and left the rest of the pass to do.

- The side the tractor went round an obstacle now counts only for the pass being driven, once the obstacle is behind the tractor.
- The next pass goes round the obstacle on its own best side.
- Simulator only, not tried on a tractor yet.

**Headland gaps.** With "Drive across a headland gap up to" set on the U-turn tab, a pass that crosses a narrow tip of the field is driven on with the sections off, and the turn is made at the far end.

**U-turns with no room.**

- When no proper turn fits, the simple turn is moved back into the field instead of crossing the boundary.
- Where the headland clips a corner off the pass, AutoSteer drives on across it and says so (a thin spike of the headland line doesn't count).

**U-turn beside a fence that comes in.** With a hard boundary, a turn sometimes had to be moved back to keep the implement off the fence at the end of the pass.

- It could then be made far too early instead, where the fence comes in beside the pass: it landed on the next pass inside its crop and left a strip of it unsprayed.
- Now it is moved back from the end of the pass only.

**Skip worked passes.**

- A pass more than half done but left short of the end the tractor is at (its 20 m next to that end mostly not covered) counts as still to do there, so the turn can go onto it.
- When the order's next pass is more than four passes over (the ones in between were done before), the turn goes onto the nearest pass still to do instead of along the headland to it, and the order starts again from there.
- A pass counts as done by what is painted on the map, not by a section having been on somewhere on it.
  - Where a bay cuts the passes, doing the short piece no longer marks the whole pass done, and the long piece gets its turn from the other end.
- With the headland on and its sections off, a pass lying only in the headland band is left to the headland laps. It no longer hides the passes still to do (that gave "End of field reached" with crop left).
- A manual U-turn and AutoSteer joining a pass from the headland count done passes the same way.
- The number of rows skipped now counts in this mode too: with 3 rows the turn goes four passes over, and the passes left are done on the way back. Before, it always skipped 1 row, so changing the number did nothing.
- (The turn onto the nearest pass with room is official since #807.)

**Manual U-turn beside a hard boundary.** With the implement already nearer a hard boundary than the U-turn distance (a pass along the fence), the manual U-turn button did nothing, even to turn away from the fence.

- Now the turn is made as long as the implement stays inside the boundary.
- (The message saying why a U-turn was refused or missed is official since #804.)

**U-turn skip kept per field.** The skip button's mode (Normal, Alternative, Ignore worked tracks) and the number of rows are saved with each field.

- They come back when it opens, also after AgOpenWeb was closed.
- A field never changed opens in Normal.

### AutoSteer and hard boundaries

**AutoSteer and a hard boundary.**

- At the end of a pass with no U-turn there (no pass with room at this end, no turn that fits, U-turn off), AutoSteer goes off with the alarm a metre into the headland.
  - So there is the headland to turn by hand. Before, it steered on through the fence.
- This also works on a pass bent round trees in the headland (Go around), which leaves the crop at an angle.
- With no U-turn planned, when an end of the implement is heading out across a hard boundary (AutoSteer joining a line from a corner, for example), AutoSteer goes off with the alarm.
- It looks along the curve the tractor is steering, so on the first lap of a boundary curve it no longer goes off at a bend with the tractor on the line.
- A U-turn planned for one end is dropped when the tractor turns round on the pass, so these still work at the other end.

**The implement's place between two GPS readings.** The app works out where the implement is 100 times a second, between the 10 GPS readings, from how fast the tractor is turning.

- That turning speed was measured over the time between two readings arriving. Two readings that arrived together (a Wi-Fi link that holds data back) looked like a very fast turn.
- In a bend the implement was then placed turned round by many degrees until the next reading, and AutoSteer could go off with "the implement is in Inner N" with the implement clear of the obstacle.
- The time between two readings is now the GPS receiver's own, written on each reading.
- Found in a simulated job on a field with obstacles; not seen on a tractor.

**AutoSteer flickering on and off.** With the steer switch / button set to Button, the app sometimes took AutoSteer off just as it went on (a hard boundary warning, for example).

- The steer module's answer to the engage turned it on again, and it went on and off for seconds with the alarm.
- The app now ignores the module's "steering" for 1 s after it takes AutoSteer off itself.

**No line outside a hard boundary.**

- A pass that lies wholly outside a hard boundary (a lap of a boundary curve outside the fence, say) is no longer shown when the tractor is outside the field with AutoSteer off: the nearest pass inside is shown.
- Moving the line onto such a pass is refused with a message.

**Moving onto a line beside a hard boundary.** This is for AutoSteer turned on, or the line moved or changed, with the tractor off the new line and the implement near a hard boundary.

- AutoSteer now drives a smooth S onto the line that keeps the implement's ends inside the fence.

- A front implement swings out ahead of the tractor as it straightens, so its S is longer: an 8 m front boom 4.5 m ahead, moving one pass at 8 km/h, about 60 m; a rear implement about 20 m.
- A tractor already heading steeply towards the line is first turned along it.
- The S is drawn on the map.
- When no S fits (the end of the field is too near), AutoSteer goes off with the alarm and says to move over by hand.
- Checked by replaying a simulator drive, then used in the field on a tractor with an 8 m front boom.

**Joining a new line from the headland.** U-turn tab › "Joining a new line in the headland": Nearest point (as before), Ask, or Start of the pass. It acts when AutoSteer is turned on, or the line is moved or changed, with the tractor in the headland facing the field.

- **Start of the pass** drives along the headland to where the pass begins and puts the tractor straight on it a set distance before the crop (3 m by default).
- **Ask** draws that way, sounds and shows two buttons, and keeps the nearest point until one is pressed.
- The way stays in the headland at the U-turn radius, keeps the implement off a hard boundary and out of obstacles. When it doesn't fit, a message says so and the nearest point is used.
- With the tractor facing out of the field, Start of the pass and Ask turn it round through the headland when there is room.
- In any mode, AutoSteer turned on in the headland facing a hard boundary, with the line ahead running out of the field, goes off at once and says to turn the tractor to face the field.
- Tested on the simulator, not on a tractor yet.

### Boundary curves and front implements

**Boundary laps through a narrow part.** On a closed boundary curve, an inner lap that can't keep its distance from the fence where the field narrows (a neck narrower than twice the lap's distance) was joined straight across, along the fence.

- Now that stretch isn't drawn, and AutoSteer goes off with the alarm 10 m plus 2 s before it, so an outer lap can be taken there or the tractor steered by hand.
- A passage only a little too narrow, where the lap stays nearer its own place than the next lap out's, is driven as before.
- Not tried on a tractor yet.

**Boundary laps at the seam.** Where a closed boundary curve starts and ends, an inner lap ran 20 cm past the seam and back, so a tractor a little off the lap there could be turned round by AutoSteer.

- The lap now goes straight on through the seam.
- Where the seam is at the tip of a narrow strip cut into the field, the lap also no longer goes out across the fence round the tip and crosses itself.

**A front implement round bends.** AutoSteer steers the tractor's rear axle on the line, so an implement fixed ahead of the tractor ran outside the line on every bend.

- 4.5 m ahead: 0.2 m on a 50 m bend, 0.5 m on a 20 m bend, 1.3 m on an 8 m bend. That left gaps on the inside and overlaps on the outside.
- Now, with a front-fixed implement, the tractor steers a little inside each bend so the implement runs on the line. Never tighter than the tractor can turn.
- Checked by replaying a simulator drive, then used in the field on a tractor with an 8 m front boom. It can still be improved.

**A front implement where a bend starts and ends.** With the tractor steering inside each bend, the implement still ran 10 to 25 cm off the line where a bend starts and where it ends. AutoSteer aims at a point ahead, so it starts each bend a little early and comes out of it early, and an implement ahead of the tractor swings out by that.

- Now, once the tractor is on the line (within 1 m and 20°), AutoSteer sets the wheels for the bend where the tractor is, plus a small correction back to the line.
- In the simulator: an 8 m front boom 4.9 m ahead went from 9 to 2 cm off at the start and end of a 20 m bend; a 35 ft combine header round a 10 m bend from 25 to 9 cm.
- Joining a line from the side is steered as before. A rear or trailed implement is not changed.
- Simulator only, not tried on a tractor yet.

**The green path with a front implement.** The green path of a U-turn, and of the way onto a pass, was drawn where the tractor's rear axle goes. An implement fixed ahead of the tractor swings wider in the turn, so the path on the map was not where the implement went.

- Now, with a front-fixed implement (a front boom, a combine's header), the green path is drawn where the middle of the implement goes. An 8 m boom 4.7 m ahead on a 5.4 m turn: 1.8 m further out.
- Only the drawing changed. The turn is still worked out for the rear axle, unless the setting below is on.
- A rear-mounted implement is drawn as before.
- Fork Extras › *Map drawings* switched off draws the path where the tractor goes again, as the official app does.
- Simulator only, not tried on a tractor yet.

**The green path with a trailed implement.** A trailed implement cuts inside the tractor's turn and comes onto the next pass only some metres after the tractor does. The green path was the tractor's, so it did not show that.

- Now, with a trailed implement (a drill, a trailed sprayer, a tool behind a tank), the green path is drawn where the implement's working line goes.
- A drill with its discs 2.5 m behind the hitch pin runs 1.1 m inside a 6 m turn.
- Only the drawing changed. The turn is still worked out for the tractor, unless the setting for a trailed implement below is on.
- Fork Extras › *Map drawings* switched off draws the path where the tractor goes again, as the official app does.
- Not tried on a tractor yet.

**U-turns worked out for a front implement.** A U-turn is worked out for the tractor's rear axle. An implement fixed ahead of the tractor then swings outside the turn: past the turn line, past the next pass, and back onto it with a sudden change of direction the steering can't follow.

- New setting on the U-turn tab, shown with a front implement: *U-turns planned for* The tractor (as before, and the default) or The front implement.
- With The front implement, the turn is the path of the middle of the implement. It stays inside the turn line and goes from one pass onto the next without crossing it. The tractor follows behind and never turns tighter than the U-turn radius.
- The manual U-turn and the way to the start of a pass are worked out the same way.
- What it costs: the tractor starts turning sooner, about the implement's distance ahead of the rear axle earlier. Rows closer together than the implement's turning circle get a wider turn. The implement comes square to the next pass over about three times that distance.
- Where such a turn does not fit (too close to a fence or an obstacle), the turn is worked out for the tractor as before, so there is never no turn where there was one. A K-turn is always worked out for the tractor.
- Onto a short pass too: the implement's turn uses more of the next pass, and the turn at the other end of it still needs room to start. With less than about 35 m of the next pass left after the turn, the turn is worked out for the tractor.
- In the simulator, an 8 m boom 4.7 m ahead on a 5.4 m turn: worked out for the tractor, the middle of the boom went 1.75 m past the turn line and 1.7 m past the next pass; worked out for the boom, it stays inside both.
- Simulator only, not tried on a tractor yet. Off unless you turn it on.

**U-turns worked out for a trailed implement.** A U-turn ends where the tractor is on the next pass. A trailed implement cuts inside the turn, so it is still crooked then and comes onto the pass only many metres later. A drill with its wheels 4 m behind the hitch pin: about 17 m past the top of the turn.

- New setting on the U-turn tab, shown with a trailed implement: *U-turns planned for* The tractor (as before, and the default), Implement: wide exit, or Implement: whole turn.
- With Implement: wide exit, the turn is found as before and then its way out is opened: the tractor goes about 2 m past the next pass and comes back onto it, as a driver does with a trailer. It never turns tighter than the U-turn radius.
- The implement is then on the pass, and square to it, when the tractor is. That drill, driven in the simulator: 7 to 9 m past the top of the turn.
- Where the wider way out does not fit (the turn line, a hard boundary, an obstacle, a next pass that bends there), the turn stays as it was, so there is never no turn where there was one.
- A K-turn, a manual U-turn and the way to the start of a pass are still worked out for the tractor.
- Simulator only, not tried on a tractor yet. Off unless you turn it on.

**The whole U-turn sized for a trailed implement.** With the wide exit the turn itself is still the tractor's: the tractor turns at the U-turn radius and drags the implement round a much tighter circle, the drawbar close to the rear tyre.

- Third choice of the same setting: Implement: whole turn. The implement commands the turn, and the tractor drives what that takes.
- The U-turn radius is then the implement's. The tractor turns on a wider arc (that drill at 4.3 m: about 5.5 m), and the swing back onto the next pass is part of the turn.
- It needs passes far enough apart. That drill, 3 m wide: from two rows skipped. Onto nearer passes the turn is the wide exit's.
- Where it does not fit, the turn is worked out as with the wide exit, and if that does not fit either, for the tractor. There is never no turn where there was one.
- In the simulator, two rows skipped: the tractor's tightest bend was 4.8 m in place of 3.7 m, and the drill was on the pass 7 m past the top of the turn (8 m with the wide exit, 18 m for the tractor). The angle between tractor and drill was the same as with the wide exit, 65° (71° for the tractor).
- Three rows skipped, beside a hard boundary: the wide exit alone did not fit there; the whole turn did, with 54° in place of 61°.
- The cost: the turn leaves the pass about 1 m earlier.
- Simulator only, not tried on a tractor yet. Off unless you turn it on.

### Fields

**Closing a field.**

- It also stops a recorded path that is being driven or recorded.
- With no field open, the section buttons, their hotkeys and the work switch do nothing, so no section can come on with no buttons on the screen to turn it off.

**Moving a field.** A field drawn on a satellite photo is often a metre or two off the ground.

1. Line the tractor up with the drawing with GPS Offset Fix.
2. Press "Move the field instead".
3. The boundary, obstacles (a tree stays a circle), headland, photo and, if chosen, the tracks move by the opposite of the offset. The offset goes back to 0 and the field is saved that way.

Flags, recorded paths and the worked area stay where the GPS put them.

### Simulator and tuning

**Bench button.** For a bench test (a steering motor on the desk) the simulator bar has a **Bench** button, shown while a steer module answers.

- It asks first, turns red, and lets AutoSteer on the simulator move the steering.
- It is never saved and goes off with the simulator or when the module stops answering.
- The official project keeps the simulator from steering, without the button.

**Simulator 10x is time, not speed.** The simulator bar's 10x now runs time ten times faster at the speed shown.

- So a field is worked in a tenth of the time with the same U-turns, guidance and sections as at 1x.
- Before, it drove the tractor ten times faster (100-250 km/h), and the U-turns were not made.
- Proposed to the official project in [#726](https://github.com/AgOpenGPS-Official/AgOpenWeb/issues/726).

**Holding the line when RTK is lost.** Without corrections (no mobile network in a valley) the receiver's position jumps half a metre to two metres sideways, and AutoSteer pulled the tractor across.

- Now the jump is measured and taken out, so the tractor stays on its pass for up to 3 minutes.
- When RTK is back, the line goes back to the true position slowly, with no pull on the steering.
- The fix label shows how much is held ("GPS Fix, held 0.9 m").
- Vehicle › GPS › "Hold the line when RTK is lost", on by default.
- Tried on a tractor with RTK cut on purpose (18 Nov 2026): the tractor stayed on its pass.

**Steer Wizard: tuning the wheels.** A new step after the Ackermann circle finds Minimum To Move, Max Limit and Proportional Gain by itself.

- It first checks that the stop works, then moves the wheels a few degrees while the tractor stands still.
- Nothing changes until "Use these values" is pressed.
- Run on a tractor on 17 and 18 Nov 2026, standing still and at walking pace. The Max Limit rules came from those runs.

**Tuning on the line.** AutoSteer page › Full › "Tune on Line".

- With AutoSteer on a long straight line at the speed you work at, it moves the line 30 cm to the right and back for each value it tries, and times how fast the tractor gets onto it without swinging past.
- Start can be pressed early: the first value starts by itself once AutoSteer holds the line.
- It proposes Steer Response (Pure Pursuit) or Aggressiveness and Overshoot Reduction (Stanley), and says the speed they were found at: measure again when you work faster.
- The values tried steer only while it measures; the settings change only on "Use these values".
- Run on two tractors at 3 to 6 km/h; what was changed after those runs is tested on the simulator only.

### Screen

**Long curves on an older PC.** With a boundary curve and its extra guidelines, the map drew 7 frames a second on an older PC (Intel HD 4000): the screen froze, and once AutoSteer went off ("presence lost").

- Long lines are now drawn with only the points that show, and the guidelines all in one go.
- A slow map always leaves time for the messages from AgOpenWeb.
- An extra guideline that doesn't enter the field (round a boundary curve, the rings outside the fence) is not drawn.

**Web cards.** ⚙ › "Search the network" finds the modules' web pages.

- First the ones that announce themselves by mDNS, then by asking each address on the local network.
- A module found that way is then asked for its own name, so it is listed by name even where the network loses mDNS on its way to the Wi-Fi.
- Each page has a zoom button, and the card's header buttons are big enough to hit in a moving cab.

**Field data card beside the right buttons.** The card that opens from the field line in the top bar (Total, Worked, Remaining... Reset trip):

- opens next to the buttons on the right, just under the U-turn arrow, not over the map ahead of the tractor;
- the U-turn arrow and its distance stay where they are and in sight;
- with a bigger UI size or a short screen, where it would cover the roll gauge and the zoom buttons, those go under it while it is open (side by side if one above the other does not fit).

**Field card see-through and compact.** Screen & Alerts › *Field Card Background* (100 %, 75 %, 50 %, 25 %) sets how solid the field data card's background is, so the map shows through it:

- its words keep an outline and a halo in the card's own colour, so they still read over the map, and its buttons stay solid;
- its rows are closer together and Reset trip and Unpainted in an area sit side by side, so the card is shorter and narrower at UI size 115 % and 150 % (at 150 %: 404 × 530 px before, 377 × 445 px with two more rows);
- where it still covers the roll gauge, the zoom buttons or the clock (150 % on a short screen), those are hidden while a see-through card is open, as a solid card hid them;
- the area panel of "Unpainted in an area", in the card's place, looks the same;
- 100 % is the card as it was. Switched off on the Fork Extras page: solid and spaced as in the official app.

**Work time on the field data card.** Under Pace, *Work time* is the job's time moving on or near the field and *Sections on* its time with at least one section on, in hours and minutes:

- Work time counts the turns, not the stops (a refill, a word with someone) or a trip off the field: it is the time the Pace is worked out from;
- Sections on counts wherever the tractor is, moving or not: a section on is product going out;
- both are kept with the job (`job.json`), so a job opened again goes on from them, and both start again when the job's applied area is deleted.

**Session on the field data card.** The trip block starts with *Session*, the ground painted and the work time since AgOpenWeb was opened ("0.29 ha in 0:12"):

- it counts over every field and job worked since the app was opened, and starts again from nothing the next time it is opened;
- each part reads as the job's Actual and Work time do, so for one job worked since the app opened it is those two;
- closing a field, opening another job or deleting a job's applied area takes nothing away from it; it is kept nowhere.

**A narrower field card.** With *Field card see-through and compact* on, the card is as wide as its widest row: 204, 234, 264 and 305 px at UI size 100, 115, 130 and 150 % on a 1368 × 840 screen, where it was 252, 290, 327 and 377 px. Its title puts the job's name on a second line when the two names do not fit, and Remaining reads whole per cent (one decimal while it reads under 10 %: from 9.95 % it reads 10).

**Rate on the field data card counts the sections that are on.** The card's Rate (and the Rate in the field line) is the speed times the width of the sections that are on.

- So it reads 0 while every section is off (red, or Auto and off in the headland) and half with half the boom on.
- Before, it was always the whole implement, as in AgOpenGPS, even with nothing being worked.
- Trip area already counted only the ground painted by sections that are on.
- Time left still uses the whole implement.

**Speeds in km/h.** Speeds, and the messages that mention one, read "km/h" as they did before the official project changed them to "kph" (#275). Their translations still apply.

### Bug reports and the log

**Who a bug report goes to.** In this fork nothing is sent from the app. "Create Bug Report" makes the zip, and "Save the Report" writes your title and description into it and opens it in the browser to be saved on the device. Then email or message the zip to whoever gave you this version. (In the official app "Send Report" goes to the official maintainers, and in Renato's fork to Renato; this fork's panel hides that button.)

- Screenshots and files added in the panel go into the zip.
- The whole day's logs go into each report, as the last 48 MB of each kind, since nothing marks them as sent.
- A problem that is in the official AgOpenWeb too can be reported to the official maintainers from the official app.

**Screenshot in a bug report.** After "Create Bug Report", "Take Screenshot" adds a picture of the whole AgOpenWeb screen as it is at that moment to the report as a JPEG, without the Bug Report panel over it.

**Smaller bug reports.** The Bug Report panel leaves the field's background photo out of the report unless "Include the field's background image" is ticked.

- It can be 10 MB or more and is rarely what a bug is about.
- A note in the report says it was left out.

**What the operator was told, in the log.** Each of these is written to the log as a "[Screen]" line, so a bug report says what was on the screen and what sounded:

- each message the app sends to the screens ("[Screen] Toast: RTK lost: the 0.3 m jump..."), and the one a screen without control gets when it is pressed;
- each alarm sound: RTK lost, U-turn, boundary, headland, sprayer ("[Screen] Sound: RtkLost");
- each module message;
- each of the app's questions and error boxes, with the button pressed ("[Screen] Dialog answered: Delete Field: Yes").

One sent while no screen was connected starts "No screen connected". A warning the page gives by itself (a value refused as it is typed) and the menus' panels are not in it. The same line again within 30 s is written once.

**Steer wizard results in the log.** The steer wizard's motor test, maximum steering angle test and Tune steering write what they found to the log as "[Steer wizard]" lines:

- the PWM that first moves each side;
- the wheel speed at each PWM;
- each gain tried;
- the locks reached.

So a bug report holds the numbers without a screenshot of each result, with a point for decimals whatever the computer's language, and the readings of a push that went the wrong way too.

**Network links in the log.** The log names the computer's network links and their addresses when AgOpenWeb starts and each time they change ("[Network] links now: Ethernet 192.168.5.10/24 (were: ...)"). So a bug report says which link dropped when the modules' data stopped and came back.

## Download

Get the [Beta build of this fork](https://github.com/customfordfan/claudesteer/releases/tag/beta).

- It has the official Beta's files for Windows, Linux and Android (see "Download & run" below), but no macOS `.dmg`. The macOS row of that table is for the official build only: on a Mac, build this fork from source (see "Building from source" below).
- Its title shows when it was built and from which commit.
- Links below that point to AgOpenGPS-Official give you the official build, without the changes above.

The beta is not rebuilt on a schedule. To build a new one from `implements-extras`, go to Actions › Build Deployment Bundles › Run workflow, and keep "publish" on `beta`. Its page lists the pull requests merged since the beta before it.

## Branches and tags

| Branch | What it holds |
|---|---|
| `Main` (default) | This fork: Renato's fork plus the changes described at the top. All work on this fork goes here. |

Renato's changes are brought in by hand, by T, when wanted. There is no daily automatic update in this repository.

Tags:

- The `beta` tag belongs to the beta release: leave it alone.
- Don't push `v…` tags to this fork from a computer: a `v…` tag pushed here starts a release build.

---

# AgOpenWeb

[![CI](https://github.com/AgOpenGPS-Official/AgOpenWeb/actions/workflows/build-and-release.yml/badge.svg?branch=develop)](https://github.com/AgOpenGPS-Official/AgOpenWeb/actions/workflows/build-and-release.yml)
[![Translation status](https://hosted.weblate.org/widget/agopengps/agopenweb/svg-badge.svg)](https://hosted.weblate.org/projects/agopengps/agopenweb/)

[![Beta build](https://img.shields.io/github/release-date-pre/AgOpenGPS-Official/AgOpenWeb?label=beta%20build&style=for-the-badge&color=brightgreen)](https://github.com/AgOpenGPS-Official/AgOpenWeb/releases/tag/beta)

> **🛠️ Contributing? Read [the rules for a pull request](CONTRIBUTING.md#before-you-open-a-pull-request) first.**
> A change starts as an issue the maintainers have accepted. The PR delivers the whole change and its own tests, and the author fixes what review finds.
> After Release 1, every PR also carries the report of a clean harness round, run in the author's fork ([how](Docs/HARNESS_ROUND.md)). A PR without one is not reviewed.

> **⬇️ Download the [Beta build](https://github.com/AgOpenGPS-Official/AgOpenWeb/releases/tag/beta). It is rebuilt from `develop` as fixes land and has all the latest fixes. Please install it, and check the problem still happens on it, before you open an issue.**

Cross-platform agricultural GPS guidance — a rewrite of [AgOpenGPS](https://github.com/farmerbriantee/AgOpenGPS) using HTML/JS, .NET 10, and C#. The UI is a web page served up by the backend host and shown in each platform's own web view.

## Download & run

Get the [**Beta**](../../releases/tag/beta) build. It is rebuilt from `develop` on demand and
daily when there are changes, and it is the build to use and report issues against. Everything is a self-contained app (no .NET install needed). Pick the set that matches how you'll run it — in
every mode the host also serves `http://<host>:5174` on the LAN, so cab phones/tablets connect
in a browser.

**🖥️ Desktop** — a window with the guidance UI (host runs in-process):

| OS | Download | Run |
|---|---|---|
| Windows x64 | `agopenweb-win-x64.zip` | run `AgOpenWeb.Desktop.exe` |
| macOS (Apple silicon) | `agopenweb-macos-arm64.dmg` | drag to Applications, launch |
| Linux x64 / arm64 | `agopenweb-launcher-linux-<arch>.tar.gz` | `./run.sh` |

**🛰️ Headless** (Linux + Windows) — no window; UI in a browser at `http://<host>:5174`, auto-starts
on boot (for an in-cab mini-PC / SBC):

| OS | Download | Install |
|---|---|---|
| Linux x64 / arm64 | `agopenweb-linux-<arch>.tar.gz` | `sudo ./install.sh --from app` (systemd) |
| Windows x64 | `agopenweb-win-x64.zip` | `install-service.cmd` → Run as administrator (Windows Service) |

**📱 Mobile** — all-in-one (host + UI on the device):

| Device | Download | Install |
|---|---|---|
| Android, most phones and tablets | `agopenweb-android-small.apk` | sideload |
| Android, any device | `agopenweb-android.apk` | sideload |

Each download's bundled `README` lists the prerequisites (e.g. the WebView2 Runtime on Windows,
WebKitGTK on Linux).

## Platforms

- Windows x64
- macOS x64 / ARM64
- Linux x64 / ARM64
- Android
- iOS (sideload)

## Tech stack

- **UI:** HTML/JS web client with CanvasKit (Skia WebAssembly); shown in WebView2 / WKWebView / WebKitGTK on desktop (Photino.NET), WKWebView on iOS, WebView on Android
- **Control brain:** `MainViewModel` with CommunityToolkit.Mvvm, driven by the web client
- **Runtime:** .NET 10
- **Architecture:** shared backend on every platform; the platform projects are thin web-view shells
- **Testing:** NUnit, NSubstitute

## Building from source

Prerequisites: .NET 10 SDK

```bash
# Desktop (Windows/macOS/Linux)
dotnet build Platforms/AgOpenWeb.Desktop
dotnet run --project Platforms/AgOpenWeb.Desktop

# Android
dotnet build Platforms/AgOpenWeb.Android

# Run tests
dotnet test
```

See [BUILD.md](BUILD.md) for platform-specific setup, and `deploy/{linux,windows,macos}/` for the
packaging scripts that produce the release bundles above.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for the architecture overview, feature list, and how to get
started.

To help translate the UI, no code is needed: join in on [Weblate](https://hosted.weblate.org/projects/agopengps/agopenweb/). See [Docs/TRANSLATIONS.md](Docs/TRANSLATIONS.md).

## License

[Apache License 2.0](LICENSE.md)
