# Guided hand tests (fork only)

A tester keeps a list of tests still to do by hand: on the tractor, on a bench, in the simulator. The app can
guide him through them: he loads his list as a **pack** file, picks a test, and one window over the map shows
each step (what to do, what should happen); he says how each step went, and the test's result is kept.

Version 1 of the pack is **words only**: the window shows the steps and records what the operator says. Version 2
adds, for a test that asks for it, a **setup**: what the app prepares before the steps (the profiles, a field or a
copy of it with the test's ditch, trees and lines drawn in it, the track), shown first and done when the operator
says so ([What the app prepares](#what-the-app-prepares-version-2)). Either way the app never turns on AutoSteer,
sections, Bench or Free Drive, never switches the simulator and never changes a steering setting; the operator
drives and does every step himself.

## Using it

- App menu › Simulator › **Hand Tests** opens the window (top right, over the map). **Load Tests…** picks a pack
  file (`.json`, at most 512 kB). The pack is kept in the data folder and read again at the next start.
- The list groups the tests by machine or place, with the minutes each takes and the last result (✅ passed,
  ❌ failed, ⏹ stopped, and the day).
- A tap on a test asks to start it. The window then shows that test: *Test N · step x of y*, **Do** and
  **Should**, and **As Expected** (on to the next step), **Not as Expected** (opens the note box), **◀ Back**,
  **Note…** and **Stop Test**. When the last step is said, or a step went wrong, it asks *Passed* or *Failed*
  (or *Next Step* to go on after a step that went wrong). The list is back when the test ends.
- **Failed** offers a bug report with the title and the description already written: the test, the step it failed
  at (the first said *Not as Expected*), the note, and each step with what was said of it. These texts are in
  English whatever the screen's language, as the dump's files and the log: the report is read by whoever fixes the app. The report has the last minutes of the log, so the
  `[HandTest]` lines sit beside what the app did.
- **Bug Report** opened from the app menu while a test is being done (a step that asks for a Bug Report Dump) has
  that test's title and description written in the same way, at the step it is on (*Hand test N, step x: ...*); a
  sentence the step asks for is added to the description. A note typed and not saved yet is saved first and is in the
  report, as the app keeps it (one line, 2000 characters at most). A step said just before the panel opened reaches
  the page after it, so the report follows the test's step while the panel is open, until *Create Bug Report* is
  pressed; a sentence the tester added at the end of the description stays at the end. *Create Bug Report* pressed
  while a step, a mark or a note is still on its way to the app waits for the app to show it (a second at most), so
  the report names the step the dump has (a step said as expected moves the test on, also when it was said so
  before); when the app has not shown it within that second, nothing is sent and a message asks to press again, and a
  press again waits for it still. A command the app does not take (Back on the first step) is not waited for, and one
  the app has not shown 10 seconds after it was sent (a link lost) no longer is. Two taps on one thing before the app
  shows the first (NOT, then As Expected) wait for the last only, and a report held as another test starts is not
  sent: a message asks to look at its words and press again. A sentence added to a step's report is kept when the
  test then fails and its report is written. With no test being done, a report made from the window's words is cleared from the
  boxes, and so is one the window wrote and nobody asked for (a step's, or a failed test's closed without
  *Create Bug Report*); a report is made once the app says it saved that report's zip (a press it never took, a dump
  that failed, or another report saved meanwhile keeps the words; each press counts on its own, and two reports of one
  title in the same second are two zips, the second `..._2.zip`). A sentence the tester added to a report asked for and
  not made goes on after the next step's description; once made it was in its zip, and the next report starts without
  it. Words typed there by the tester are left as they are. The boxes are the page's and kept their words: a failed
  test's report was still written there when the next test asked for its dump, and that dump was named and
  described as the test before (tests 61 and 62, 6 Dec 2026).
- The window is not a menu panel: tapping the map or opening a menu (a step may need the Boundary menu) leaves it
  where it is. ▾ folds it to its top line.
- **◐** on the top line makes the window see-through (its ground and buttons at 25 %, the words outlined so they read
  over the map) or solid again, in the list and during a test. A group's header (**▾ Simulator 12**) folds its tests
  (**▸**) and unfolds them. Both are this screen's choices, kept by the browser for the next time (Renato, 19 Dec 2026:
  the list was long, and the window hid the map he was testing).
- **Done today** is one line for the tester's chat (`Hand tests 30 Nov: 73 ✅, 60 ❌ (the U-turn was 6 m off)`),
  with **Copy**. A test stopped has no result, so it leaves a verdict given earlier that day.
- The note typed is sent before the step changes and before its box closes (**Note…** again), so it is never left in
  the box. A step said twice, or late (a tap sent again after the screen moved on), is kept and leaves the step
  shown where it is.
- A pack loaded while a test is being done: the test goes on if the new pack has it with the same steps and setup (its
  title may change); otherwise it is stopped, as what was said of each step was said of the old ones.

Only the screen in control can start, mark or end a test, as for every command; an observer sees the window.

**Seen by the app.** While a test's steps are shown, what the app tells the operator is noted with the test: every
toast, alarm sound, module message and dialog (the `[Screen]` lines of the log, the same line again within 30 s
once), and AutoSteer going on and off (with the speed when it goes off). The window shows the last three under the
step (*0:28 · Toast: AutoSteer off: ...*, the time since the steps were shown); the result keeps the last 100, and
a failed test's bug report has the last five in its description and every one kept in `hand_tests.txt`. Each is
noted with the moment it was told, so a line told before the steps were shown (the end of the test before, posted
from another thread) is not put with the test. So a result says what the app did as well as what the operator saw.

## What the app prepares (version 2)

A test with a `setup` starts with a page of its own, *Test N · before the steps*: the list of what the app will
do, and **Prepare** and **I'll Set It Up**. The steps are shown once it is prepared, or once the operator says he
sets it up himself.

**Prepare** does, in order, each told on the screen as it is done:

1. **Checks** what the test needs (`needs`): the simulator on, or the real receiver (the simulator off and
   positions arriving), or RTK fixed. The operator switches these; the app only says what is missing ("This test
   needs the real receiver: turn the simulator off, then Prepare again").
2. **Loads the profiles** (`vehicle`, `tool`), the ones in use saved first, as the profile picker does. The ones
   that were in use are **put back when the test ends** (passed, failed or stopped), with a toast; not while
   AutoSteer is on, the app drives the steering or the real tractor moves, when the toast says to load them by hand.
   A load the picker refuses part way (the vehicle loaded, a tool that does not fit it) stops the setup, and the
   profiles are put back too, as they are when the operator takes the setup over or stops the test while the field
   opens: the pair goes with the test as soon as it is loaded. It is kept on the disk while the test runs (`putback.json`): if the
   app stops during the test, the window says at the next start which profiles were in use before it and offers
   **Put Them Back** (on the same rule) or **Leave Them**; the next test that loads profiles puts those back when it
   ends instead of its own.
3. **Makes the copy** (`copy`) of the field (`field`, found as Field Operations finds it: the exact name first, then
   the same name in other capitals) the first time: a new field folder, made from the field's
   boundary, headland and lines (not its flags, jobs or coverage), with the test's obstacles and tracks drawn in
   it. Then it is used as it is, so what the operator did in it is kept; to start it afresh, delete the copy in
   Field Operations. **Nothing is ever drawn in a real field**, and the field the copy is made from is only read.
4. **Opens the field** (the copy, or `field` when there is no copy), as Field Operations › Open does, and waits
   for it to **finish opening** (its last step done, the busy overlay gone: the field's own steps load its U-turn
   skip and tracks and move the simulator, and would undo the steps below): a field not open within 20 s (the screen
   asking something first) stops the setup, which says to answer it and Prepare again. With `job` the copy is opened
   **with a new job** at every Prepare, as Fields and Jobs › Start New Job does, named *Hand test N* and the time to
   the second, so the test starts with nothing painted; only that job counts (another one started in the copy
   meanwhile, by a screen or by hand, is not it, and the setup stops); the jobs before it are kept, and a screen asking
   whether to save the painted area of a field with no job is answered by the operator.
5. **Sets the U-turn skip** (`skip`): the mode and the rows, by the skip mode and rows buttons' own commands, in the
   copy only. With Fork Extras › *U-turn skip kept per field* on it is saved in the copy, as a tap on the buttons
   saves it; off when the test ends, the skip in use before the test is **put back**, also when the extra was on as the
   test set it (kept, the test's skip would carry over to the next field); not while AutoSteer is on or the real
   tractor moves, nor when the extra was switched on during the test (a tap would then write the skip into the open
   field's own file, which may be another field): a toast says what to set it to.
6. **Chooses the track** (`track`) by its name, as the tracks list does; a field with two tracks of that name stops
   the setup (which one is meant can't be told). A field opened or a track chosen turns
   Auto Track off, as from a screen (AgOpenGPS turns it off with the job and when a track is picked, so the line
   is not swapped for the nearest one); when it was on, the setup says so.
7. **Puts the simulator at the test's start** (`start`), standing, the wheels straight, facing the way given, as
   the simulator's GPS dialog places it. The operator then drives: the guide never speeds it up or steers.

The first step that cannot be done stops it and says why (*⚠ The field Farm - test 9 did not open...*), with what
was done before it; **Try Again** prepares again from the start, and steps already done are not done twice (the copy
is there, the field is open). Nothing is changed while **AutoSteer is on**, nor while the app drives the steering
otherwise (**Free Drive**, the **steer wizard**, the simulator's **Bench**), nor with the real receiver while the
tractor moves faster than 1 km/h: asked at Prepare, again once a field opened or a job started (it took a while) and
before the skip, the track and the start, and when the test ends (`HandTestSetupRules.HoldFor`): AutoSteer put on while
the field opened leaves the test not prepared, even one that only opens a field. A new job, the U-turn skip, obstacles and tracks are only
ever set in a copy: a setup without one that asks for them is refused, by the pack reader and again by Prepare.

The copy is marked as made for the tests by a file in its folder, `handtest.json` (the test, the field it was made
from, when, the obstacles and tracks drawn, and `drawing`, a fingerprint of the field's name and every obstacle and
track with every point). A folder of the copy's name without it, or one whose name differs only in letter case, is
a field of the operator's: it is left alone and the setup stops. Several tests may share a copy when they draw the
same in it; a copy drawn for other obstacles or tracks (or from another field) is not used: the setup stops and says
to delete it, or to give the test a copy of its own. A mark written before the fingerprint was kept is judged by the
field and the obstacles' and tracks' names. The copy is built in a folder of its own (`<name>.handtest-building`),
marked as one first (`handtest-building.json`), and moved into place whole, so a copy cut short is never taken for a
finished one; a building folder left by one cut short is made again, and a folder of that name without the mark is
left alone.

Obstacles are kept to the field as an obstacle drawn on the map is: a ditch drawn past the fence keeps the part
inside. One wholly outside the field, or a tree (a circle) not wholly inside it, stops the setup and no copy is
made.

## Where things are kept

In the data folder, `HandTests/`:

- `pack.json`: the pack last loaded, as it was written.
- `putback.json`: while a test that loaded other profiles runs, the pair in use before it (deleted when it ends).
- `sync.json`: the shared folder chosen on this computer (`{"folder": "G:\\My Drive\\Agopenweb"}`), when there is one.
- `results.jsonl`: one line per test ended, never rewritten:

```json
{"test":73,"title":"U-turn before a low obstacle","outcome":"failed","note":"The U-turn was 6 m from the ditch","started":"2026-11-30T14:45:58.0000000+00:00","finished":"2026-11-30T14:52:10.0000000+00:00","steps":["ok","not","ok"],"seen":["0:28 step 2: Toast: AutoSteer off: end of the pass and no U-turn here. Turn by hand."],"setup":"app","build":"1.0.0+740dc3f"}
```

`outcome` is `passed`, `failed` or `stopped` (Stop Test, another test started, or the test left out of a new
pack); `steps` holds what was said of each step: `ok`, `not`, or `""` for a step not said; `setup` how the test
was set up: `app` (prepared by the app), `by hand`, `not prepared` (stopped before), or `""` for a test with none;
`seen` what the app told the operator (above), each as *minutes:seconds step N: what*. A line that does not
read whole (a power cut while writing, a hand edit: the number, title, outcome, the two times and the steps must be
there and of their kind) is left out, and the next result is written on a line of its own after it. The file keeps
every result; only the newest 500 are read, back from its end, and the window lists them.

A result the disk refuses (a full card, a folder that cannot be written) is still shown, and the operator is told at
once (a toast) and in the window until it is written: it waits in memory and is written before the next result, in
order. One still waiting when the app stops is lost; the bug report says how many wait.

The log has a `[HandTest]` line for each test started, step shown, step said, note, and the end. A bug report has
`hand_tests.txt`: the pack, the test being done with each step's words and what was said of it, the last 30
results, and, with no test being done, the steps of the last test ended (a failed test's report is made just after it).

A test being done is not saved: an app restarted in the middle of one shows the list again.

## The shared folder (a cloud drive)

So that neither the pack nor the results go by hand from one computer to the other (Renato, 19 Dec 2026: "arranja
maneira mais rápida de sincronizar os testes em falta e enviar os resultados"), the window can use a folder that a
cloud drive keeps in step: on the tester's tablet, his Google Drive folder **Agopenweb**, through Google Drive for
desktop (installed once and signed in; a folder shared from another account is reached by a shortcut to it in My
Drive). Under **Shared folder** in the list:

- **Find Drive Folder** looks for a folder named `Agopenweb` (any case) in this computer's Google Drive: a drive
  letter it mounts (its label, or a `My Drive` / `O meu disco` / shortcuts / shared drives folder in its root), or the
  folder it keeps in the home folder (`Google Drive`, `My Drive`; on a Mac `Library/CloudStorage/GoogleDrive-*`), in
  it or one or two folders down. One with a pack in it comes first; the others are named. Never the app's own data
  folder, whose name is the same but for its case. **Folder…** takes a path typed in full instead (`G:\My
  Drive\Agopenweb`), and **No Folder** stops using one. The choice is this computer's: `HandTests/sync.json`.
- The folder is looked at when the list opens with no test being done, after each test ends, when it is chosen, at the
  start, and on **Sync Now**. A look reads the newest `.json` file with `hand-tests` in its name (by the time it was
  last written) and loads it when it is not the pack in use, as **Load Tests…** would; a pack made before the one in
  use (both `made` dates) is left; while a test is being done it waits until it ends. Then this computer's
  `results.jsonl` is copied there whole as `hand-test-results-<computer>.jsonl` (written aside and moved into place,
  only when not the same already: each write is an upload). Nothing else in the folder is read or written.
- The line under the title says the folder, when it was last looked at and what that did (*pack loaded from
  hand-tests.json: 67 tests; 12 results written to hand-test-results-SURFACE.jsonl*), or why not (the folder not there
  with the cloud drive stopped, a pack that does not read). The look runs on a worker: a cloud drive's folder can hold
  a read up while it downloads, and the window and the app never wait for it.

The tester puts the pack in the folder from any computer (or Claude puts it in his Drive), and reads the results
there.

## The pack file

The pack is the tester's data, like a field: it is never shipped with the app nor kept in this repository (it can
name his fields and machines). It is UTF-8 JSON; comments and trailing commas are allowed, fields the app does not
know are left alone.

```json
{
  "format": "agopenweb-hand-tests",
  "version": 2,
  "name": "Example pack",
  "made": "2026-11-30",
  "tests": [
    {
      "id": 1,
      "title": "U-turn before a low obstacle",
      "group": "Simulator (tablet or PC)",
      "minutes": 10,
      "where": "A field with a ditch drawn as an obstacle",
      "setup": {
        "needs": ["simulator"],
        "tool": "Front boom 8 m",
        "field": "Farm",
        "copy": "Farm - test 1",
        "obstacles": [
          { "name": "Ditch", "points": [[-420, 200], [-380, 200], [-380, 204], [-420, 204]], "level": "low", "at": "turn" },
          { "name": "Tree", "circle": [-400, 320, 6], "at": "goRound" }
        ],
        "tracks": [ { "name": "Towards the ditch", "points": [[-400, 100], [-400, 300]] } ],
        "track": "Towards the ditch",
        "job": "new",
        "skip": { "mode": "normal", "rows": 1 },
        "start": [-400, 100, 0]
      },
      "steps": [
        { "do": "In the Boundary menu, tap the ditch's Hard cell until it says Low.",
          "should": "The ditch is drawn with a dark brown dashed line over it." },
        { "do": "Turn on AutoSteer, Auto sections and automatic U-turns, and drive along a pass towards the ditch.",
          "should": "The U-turn is made before the ditch, the implement about the U-turn distance from it." },
        { "do": "In the implement's profile, Tool › Type, turn on Passes over low obstacles, and drive the same pass again.",
          "should": "The U-turn is made nearer the ditch, the boom over its edge and the tyres outside it." }
      ]
    },
    {
      "id": 2,
      "title": "Sections come back after the Wi-Fi returns",
      "group": "Sprayer bench",
      "minutes": 5,
      "where": "Sprayer module on the bench, tablet on Wi-Fi",
      "steps": [
        { "do": "Turn sections on by hand, then turn the router off for 10 seconds.",
          "should": "The module turns every valve off within 2 seconds." },
        { "do": "Turn the router back on.",
          "should": "The module answers again and the sections stay off until you turn them on." }
      ]
    }
  ]
}
```

| Field | | |
|---|---|---|
| `format` | required | `agopenweb-hand-tests` |
| `version` | required | `1` (words only) or `2` (a test may have a `setup`). A pack of a later version is refused ("made for a newer AgOpenWeb"): an app that cannot do what a later version asks must not show a step that says it did. A `setup` in a version 1 pack is refused. |
| `name`, `made` | | Shown above the list: one line of text, up to 200 characters. |
| `tests` | required | 1 to 200 tests. |
| `tests[].id` | required | The tester's own number for the test, 1 to 99999, one per test. Results are kept by it, so keep a test's number when the pack is rewritten. |
| `tests[].title` | required | One line, up to 200 characters. |
| `tests[].group` | | The list's group (the machine or the place), one line, up to 80 characters; `Other` when left out. Groups are shown in the order they first appear. |
| `tests[].minutes` | | 0 to 600. |
| `tests[].where` | | One line on where it is done (field, vehicle, implement), up to 200 characters. |

A text the table calls one line with a line break (or another control character) in it refuses the pack: it is
written as one line of `hand_tests.txt`. A step's `do` and `should` may have several lines.
| `tests[].steps` | required | 1 to 30 steps. |
| `steps[].do` | required | What the operator does, up to 2000 characters. |
| `steps[].should` | | What should happen, up to 2000 characters. |
| `tests[].setup` | | Version 2: what the app prepares, below. |

The `setup` (every field may be left out):

| Field | |
|---|---|
| `needs` | A list of `simulator`, `realGps`, `rtk` (RTK fixed). Checked, never switched. The simulator and a real receiver together are refused. |
| `vehicle`, `tool` | Profile names, up to 80 characters, loaded for the test and put back when it ends. |
| `field` | The field to open, or the field the copy is made from. A name the app could make a folder of. |
| `copy` | The test's copy of `field`, made once (see above). Not the field's own name. |
| `obstacles` | Up to 20, drawn in the copy only: `name` (for the operator), `points` (3 to 500 corners, `[east, north]` in metres from the field's origin, as `field.geojson`'s plane) or `circle` (`[east, north, diameter]`, 0.5 to 100 m: a tree), `level` (`soft`, `low` or `hard`; hard when left out), `at` (`turn`, `goRound` or `driveThrough`; `turn` when left out). |
| `tracks` | Up to 10, drawn in the copy only: `name` (one per track; it takes the place of a track of that name copied from the field) and `points` (2 to 2000, `[east, north]` in metres): two points are an AB line, more a smooth curve through them (as a curve drawn by taps). |
| `track` | The track to choose, by its name: one of `tracks`, or one the field has. |
| `start` | `[east, north, heading]`: where the simulator is put, in field metres, and the way it faces, degrees from north clockwise (0 to 360, as the heading on the screen). Needs `simulator` in `needs` and a `field`. |
| `job` | `"new"`: the copy is opened with a new job at every Prepare, so nothing is painted. Copy only. |
| `skip` | `{ "mode": ..., "rows": ... }`: the U-turn skip set in the copy. `mode` is `normal`, `alternative` or `ignoreWorked` (Ignore worked tracks), `rows` 0 to 9, at least 1 in the two skip modes (as the skip button gives them). Copy only. |

Obstacles, tracks, `job` and `skip` need a `copy` (a real field's jobs and skip are never written), a `copy` and a
`track` need a `field`. Unlike the rest of the pack, a key in a
`setup`, an obstacle or a track that the app does not know is **refused**, not left alone: it would be something a
later app prepares, and the steps would say it was done. The points are field metres: east and
north of the field's origin, the numbers the field's own plane uses (a field's `field.geojson` gives its origin; an
obstacle drawn on the map and read back from the copy shows where a point lands).

A pack with anything wrong in it is refused whole, and the toast says what and where (*Test 73: step 2 says
nothing to do, or too much*), so a pack is used as written or not at all. A refused pack leaves the one in use.

## In the code

| Where | What |
|---|---|
| `Models/HandTests/HandTestPack.cs` | The pack and its reading (`HandTestPack.Parse`) |
| `Models/HandTests/HandTestSetup.cs` | A test's setup (version 2) and its reading |
| `Models/HandTests/HandTestSetupRules.cs` | The setup's rules that need no app: when it holds off (`HoldFor`), the new job's name and whether a job is the one asked for (`IsTheJobAsked`) |
| `Services/HandTests/HandTestFieldCopy.cs` | The test's copy of a field: made once, marked, built aside and moved into place |
| `RemoteWiring/HandTestSetupRunner.cs` | Prepare: the checks, the profiles, the copy, the field opened (with a new job), the U-turn skip, the track chosen, the simulator put at the start; the profiles (and the skip, when not kept per field) put back when the test ends. Host loop, by the paths a screen uses (`ProfilePicker`, `field.openOnly`, `field.startJob`, the skip buttons' commands, `SelectTrackAt`, `SetSimulatorCoordinates`) |
| `Services/Logging/OperatorMessageLog.cs` (`Told`), `RemoteServerWiring.WireHandTests` | Seen by the app: each `[Screen]` line and AutoSteer on and off, posted to the host loop and noted with the test (`HandTestService.Seen`) |
| `Services/HandTests/HandTestService.cs` | The pack in use, the test being done, the results file, the log lines, `hand_tests.txt`; owned by the host loop, its `Snapshot` read by the broadcaster |
| `Services/HandTests/HandTestSharedFolder.cs` | The shared folder's file work, with no state: the newest pack read, the results copied there, the folder found in the cloud drives (run on a worker by the service, applied on the host loop) |
| `RemoteWiring/RemoteServerWiring.HandTests.cs` | The `handtest.*` commands: `load`, `start`, `step`, `mark`, `note`, `finish`, `stop`, `prepare`, `byHand`, `sync`, `findFolder`, `folder` |
| `WireCodec.EncodeHandTests`, `MapBroadcaster.HandTestsProvider` | The HandTests frame (type 100, fork only): the service's state as one JSON object, in the seed and again when it changes |
| `wwwroot/js/hand-tests.js`, `#ht-win` in `index.html`, `map-hud.css` | The window |

Tests: `HandTestPackTests`, `HandTestSetupTests`, `HandTestSetupRulesTests` (Models), `HandTestServiceTests`,
`HandTestFieldCopyTests`, `HandTestSharedFolderTests` (Services), `HandTestsPageTests` (RemoteServer: also that the setup reads AutoSteer and the
simulator and never switches them, waits for the field to finish opening and asks again before each change),
`OperatorMessageLogTests` (its `Told` event).
