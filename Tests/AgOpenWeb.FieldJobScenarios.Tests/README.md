# Field job scenarios: the careful and the careless operator

An end-to-end harness for a whole job: AgOpenWeb drives a field from the first pass to the
last with AutoSteer, automatic U-turns and automatic sections, and the harness measures what
the implement really did on the ground.

The whole backend runs in the test process, as the Desktop head boots it, on a temporary
`AGOPENWEB_DATA` folder, with its real UDP service on port 9999 (the same rig as the machine
module harness). Every step is a command exactly as the web client sends it.

Three things stand around it:

- **A real machine** (`TruthMachine.cs`, from the Vehicle & Tool harness): a bicycle model at
  the pivot axle steered by a motor with its speed and lag, the implement on its real linkage
  (mounted, or trailed on a towed axle), the antenna on the cab. Its RTK fixes go to AgOpenWeb
  at 10 Hz, and the steer angle AgOpenWeb sends the steer module (PGN 254) steers it back.
- **An emulated machine module** (`EmulatedSprayerModule.cs`, the Sprayer_ESP32 firmware's PGN
  handling) on 127.0.0.1:8888: it keeps PGN 235/236/238 in its flash, answers hellos, and opens
  the relays PGN 239 (and 229 above 16 sections) asks for, shutting them 2 s after the last one.
  An implement with more than 16 sections drives relay i from section i, as the Seeder_ESP32.
  Behind each relay is a **valve with its own time**: product reaches the nozzles 1.0 s after
  the relay closes and stops 0.5 s after it opens (`JobSpec.ValveOnS` / `ValveOffS`, AgOpenGPS's
  default look-ahead, which is what it assumes a sprayer takes). Look-ahead is there to cover
  that time, so the careful operator sets it to the valves' (`LookAheadMatchesValves`); C8 and
  C16 don't.
- **The truth coverage** (`TruthGrid.cs`): a 0.2 m grid over the field. Each fix, every section
  whose valve is open sweeps the strip between its previous and current ends into the grid.
  The sweep follows the nozzles, not the relays: since #714 the relays rightly lead the screen
  by the look-ahead. So the grid holds where chemical really went, counted per pass, and knows for each cell
  whether it lies inside the boundary, inside the headland line, or inside an obstacle.

A job (`JobRun.cs`): AgOpenWeb boots fresh; the operator types the Vehicle & Tool settings
and the relay functions, imports the field from KML (the five real field shapes of
`TestData/fields.json`, with or without their obstacles), picks the AB line, makes the headland
from the whole boundary, switches section control in the headland and U-turns on, starts a job,
puts the tractor at the first pass facing in, engages AutoSteer and sets the sections to Auto.
From there AgOpenWeb drives. The run ends when AgOpenWeb reports the end of the field (or
runs out of the field, or never gets there).

At the end (`Jobs.Judge`), the truth grid is compared with the field and with AgOpenWeb's own
coverage map (`ICoverageMapService.IsPointCovered`), and the implement's ends on each pass with
its neighbours':

| Check | Finding |
|---|---|
| Ground never sprayed between neighbouring passes, widest strip (wedges at the pass ends after AgOpenWeb said "Headland too narrow for this U-turn" are a note: the turn leaves its pass inside the headland line) | `MISSED-STRIPS` |
| The field reported done with ground left (inside the worked passes, or on a side of the field / in passes skipped), or never reported done | `FIELD-LEFT-UNDONE`, `FIELD-NOT-FINISHED` |
| No U-turn in the whole job: the operator took over before any (a turn blocked or missed at the first end) and, carrying on by hand, never saw one; whatever the coverage checks say about nothing sprayed | `JOB-NEVER-TURNED` |
| "End of field reached" said, then a U-turn onto another pass after all (the operator drives on) | `END-OF-FIELD-TOO-EARLY` |
| Sprayed outside the boundary, inside an obstacle, inside the headland further past its line than a section's width (a section is in the headland only with both ends in it, as AgOpenGPS, so where a pass meets the line at an angle up to a section's width lands past it; a reversible plough's spray is measured where AgOpenWeb shows the plough, 0.9 m from where it works) | `SPRAYED-OUTSIDE-BOUNDARY`, `SPRAYED-IN-OBSTACLE`, `SPRAYED-IN-HEADLAND` |
| AgOpenWeb's map painted where no valve was open, or blank where one was | `MAP-SHOWS-UNSPRAYED`, `SPRAYED-NOT-ON-MAP` |
| AgOpenWeb's area covered once against the truth | `APP-AREA-OFF` |
| Sprayed twice beyond the overlap asked for | `DOUBLE-SPRAYED` |
| A U-turn that took the tractor past the boundary (an implement end past it is a note: *Distance from boundary* keeps the tractor inside, not the implement, as in AgOpenGPS, kept on purpose) | `TURN-OUTSIDE-BOUNDARY` |
| U-turns missed with room to plan them (the warning came after 5 m or more of the pass with AutoSteer on since the last turn or since AutoSteer came on; one sooner is a pass too short at this end to plan a turn on, and the warning is noted, as it is the right thing to say) or cancelled, AutoSteer dropping out | `TURN-MISSED`, `AUTOSTEER-DROPPED` |
| The first U-turn arrow pointing at the edge the operator started from | `FIRST-TURN-TOWARD-EDGE` |
| The screen's sections and the nozzles disagreeing for more than a second (a stretch in which the module missed PGN 239 frames while online is the runner's, not AgOpenWeb's: a note with the frames missed, `ValveFollowTally`) | `VALVES-NOT-FOLLOWING`, `SECTION-WITHOUT-RELAY` |
| AgOpenWeb found no U-turn that fits and asked the operator to take over with ground left to work: more than 1 % of the cultivated area outside the strips between passes, the pass ends, the boundary and the corners (the operator moves by hand and carries on, below; a refusal with the field done, one that says by how much no turn of this radius fits inside the turn line at this end, or a turn blocked by a hard boundary or an obstacle, is a note) | `TURN-REFUSED` |
| The tractor more than 25 m out of the field with no such warning | `RAN-OFF` |

Two operators:

- **Careful** (`CarefulOperator.cs`): the Case Puma 180 CVX with a UM982 and TM171; the 8 m
  mounted sprayer in 8 sections on Olival (with and without its obstacles), Quinta Torta and
  Tapada da Casa; the trailed 19-section seed drill on Baetas; a trailed 21 m cultivator on
  Couto Ribeira. Headland twice the implement wide, "Off outside boundary" on.
- **Careless** (`CarelessOperator.cs`): the same jobs with one thing wrong or done at the wrong
  moment. C8 sets look-ahead 1 s longer than the valves; C16 sets it to 0 s with the same
  valves (AgOpenWeb's default before it took AgOpenGPS's 1.0 s / 0.5 s).

When AgOpenWeb says "No U-turn fits inside the boundary at this end - take over manually" or
"U-turn blocked: ... take over manually", or that a U-turn was missed ("U-turn missed: ... Take
over manually"; "No U-turn can be made this close to the boundary on this pass. Take over manually at
the end of the field", #761), the operator takes over, as a person would
(`TURN-REFUSED` when no turn fits and ground is left to work, noted when the field was done, and when AgOpenWeb says by how much the turn would come nearer the boundary than the U-turn distance allows: it tried every start along the pass with both its shapes, and the geometry refuses, as it does AgOpenGPS; a blocked turn is the app refusing a swing into a hard boundary
or an obstacle, as it must (#698), noted; a missed turn is `TURN-MISSED` when AgOpenWeb had room
on the pass to plan it, and noted when the pass was too short at this end to plan a turn on, where
the warning is what it must do; silence there is `RAN-OFF`). A warning for "the end of the field" comes mid-pass: the operator
drives the pass to its end (the implement out of the cultivated area with none ahead, or the
tractor at the boundary) and takes over there. A tractor that drives on after such a warning is
AgOpenGPS behaviour (leaving the field does not switch AutoSteer off, #494), so `RAN-OFF` is a
run-off with no warning. AutoSteer switched off by AgOpenWeb with its alarm and a reason ("the implement is
heading across the hard boundary", "Inner 1 ahead and no U-turn before it"), and still off when the tractor
is 25 m out, is the operator taking over at that alarm (the job ends there; `AUTOSTEER-DROPPED` lists the
offs), not `RAN-OFF`: the harness tractor rolls on steered by nobody, which no operator would do. Before, AutoSteer was left to drive on and the job ended as a run-off.

**The field gets worked** (#1077): after a take-over, and when AgOpenWeb reports the end of the field
with ground still to work, the operator of an AB-line job drives by hand to the nearest end of the
nearest stretch of a pass not sprayed for 20 m or more, lines up 12 m before it (before the boundary
where it starts at the headland), switches AutoSteer and the sections on again, and taps the U-turn
arrow toward the side with ground still to work if it points away. The job ends when no such stretch
is left. A stretch gone to by hand and still not worked is not gone to again: it is the ground no one
could work. The report gives the moves by hand (when, from and to which pass, what AgOpenWeb said, the
share sprayed by then), the share sprayed before the first, and the ground no one could work, apart
from what was worked on AutoSteer. A refusal is still `TURN-REFUSED`, with what was left at the end.
The path jobs, the jobs with an operator of their own, and a run from a pass on stop at the take-over
as before; `AGOPENWEB_SCENARIO_STOP_AT_TAKEOVER=1` makes every job stop there.

## Running

```bash
dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ --filter "FullyQualifiedName~FieldJobScenarioTests"
```

A job is a field driven at about 12x real time: a few minutes for the small field, tens of
minutes for the whole set (the careful operator's jobs about 80 minutes on a GitHub runner, J6
with its 82 obstacles most of it). CI only builds it; the full run is nightly on develop
(`.github/workflows/job-scenarios.yml` with the path, rig, turn intervention and imperial jobs, also run by hand from Actions), the careful and the
careless operator as two jobs side by side, each with its own report. The report goes
to `field-job-scenarios-report.md` in the test output folder, or to `AGOPENWEB_SCENARIO_REPORT`.

**One run at a time per machine.** The emulated module binds UDP 8888, so two runs side by side
hear each other's section commands and both measure wrong valves without an error. A second run
of any fixture here (field, path, rig, turn or imperial jobs) fails at once on a lock file
(`agopenweb-field-job-scenarios.lock` in the temp folder) that every fixture takes.

| Variable | Effect |
|---|---|
| `AGOPENWEB_SCENARIO_ONLY=J1,J3` | only these jobs |
| `AGOPENWEB_SCENARIO_OPERATOR=careful` or `careless` | one operator |
| `AGOPENWEB_SCENARIO_STOP_AT_TAKEOVER=1` | the job stops at the first take-over, as before #1077, in place of the operator carrying on by hand |
| `AGOPENWEB_SCENARIO_PACE=8` | real milliseconds per simulated fix (0.1 s): 8 is about 12x. The app and the U-turn planner run on the job's own clock (`PlannerClock`: a search is answered one fix per 1000 poses of it), so the results are the same at any pace. On Windows the harness asks for a 1 ms system timer (`WindowsTimer`, fork only): without it every wait is rounded up to 15.6 ms, and at pace 1 the jobs ran ten times slower than asked. Asked only on Windows 10 2004 and later (for this process alone), given back at the end; a job's steps say when it was refused. Windows 11 can leave that unhonoured for a process with nothing on the screen (the mini PC, 4 Dec 2026: the same jobs 5 times slower after 11:00), so the process opts out of power throttling and the pace waits on a high-resolution waitable timer, which keeps time whatever the system timer is at; on Windows each job's last step says how long all its waits really took, a job that stops at its start too. The working-day harness paces to a deadline (its `Day.PaceAsync`: a wait rounded up is made up by the next ones), so it needs none of this |
| `AGOPENWEB_PLANNER_CLOCK=wall` | the app and the planner on the real clock, as before #1077: the answers then depend on the pace and the machine |
| `AGOPENWEB_SCENARIO_TRACE=path.log` | every step and pass to this file while the run goes |
| `AGOPENWEB_SCENARIO_VERBOSE=0` | quiet console |
| `AGOPENWEB_SCENARIO_EVIDENCE=all` or `0` | evidence for every job, or for none (unset: for each job with a finding) |
| `AGOPENWEB_SCENARIO_DUMP=folder` | a picture of each job (PPM: field, headland, obstacles, sprayed ground, the track) |
| `AGOPENWEB_SCENARIO_DEBUGLOG=YouTurn` | AgOpenWeb's debug log lines of these categories in the timeline |

The tests fail only when the harness itself breaks. The findings are the product: the report
lists each kind once, most serious first, then each job with what was measured and its
timeline.

### Evidence: fix a finding without running the job again

A job with a finding leaves `evidence/<job>.zip` beside the report (the nightly keeps them as the
`job-scenarios-evidence-*` artifacts). It is the app's own bug report dump, as a tester sends,
taken at the end of the job with the field and the job still open: settings, configuration,
runtime state, the log, the field's files, the job's coverage tiles and the last 5 minutes of the
GPS log. The harness adds, under `attachments/`, the GPS log of the whole job
(`gps_data_log_whole_scenario.csv`) and its log (`log_whole_scenario.txt`), every U-turn's path as the app planned it with where the
tractor was (`turns.json`) and the picture of the job (`.ppm`, the cells a Bug check counted in red); `user_notes.txt` has the findings,
what was measured and the timeline.

It also holds what the harness itself measured, so that a finding which turns out to be the
harness's doing can be checked from the zip as well, without a rerun:
- `truth_track.csv`: the harness's machine fix by fix: the real pivot and implement, the module's
  relays and nozzles, the screen's sections, and AgOpenWeb's tool position and sections for the
  same cycle (`JobRun.TruthTrackHeader`).
- `truth_grid.bin` and `truth_grid.json`: the 0.2 m grid the findings are measured on, one byte a
  cell per layer: where the real implement sprayed, the zones, the cells each area check counted
  (`Marks`: `SPRAYED-IN-HEADLAND`, `MISSED-STRIPS`, ...), and what AgOpenWeb's screen and mapping
  swept. The json says the layout and the bits.
- `pass_bins.csv`: each pass as the strip check sees it, in 1 m bins along the job's frame: the
  sprayed width's edges across it, where the tool was on average and its way, the fixes, and
  whether the bin counts as settling or bending (`JobRun.PassBinsHeader`).
- `pass_gaps.csv`: every gap the strip check read between neighbouring passes, + a gap and - an
  overlap, and what it counted as (`settling`, `bend`, `along`; `JobRun.PassGapsHeader`).
- `harness_trace.txt`: the harness's own trace lines (`Journal.Trace`).

The fix is made from that dump and proven by a unit test built from it (the field, the track, the
turn's path, the fixes around the moment), failing on develop and passing on the fix. The harness
is not run again as a gate: the nightly on develop is the check. A short run is for looking into
something the dump does not show, and then the dump should be made to show it.

### Short runs: look into something by hand

A whole job is 5 to 80 minutes. To confirm a fix on the first passes, or on the passes where a
finding was:

```bash
AGOPENWEB_SCENARIO_TURNS=2 AGOPENWEB_SCENARIO_ONLY=J1 AGOPENWEB_SCENARIO_OPERATOR=careful \
  dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ -c Release --filter "FullyQualifiedName~FieldJobScenarioTests"
```

`AGOPENWEB_SCENARIO_TURNS=N` stops each job as its (N+1)th U-turn starts (N turns and the pass after
them worked); `AGOPENWEB_SCENARIO_MINUTES=N` after N simulated minutes (the lap and pivot jobs, which
have no U-turns). The job ends as an early end does: the report says "a short run", and the checks
that need the whole field (finished, left undone) are not made; the rest are judged on the ground
covered so far. J1 with two turns: 43 s.

To rework the passes where a finding was, start there: `AGOPENWEB_SCENARIO_FROM_PASS=28` puts the
tractor at the start of pass 28 (AgOpenWeb's pass number, as the report's turn lines and findings
give it), driven the way the whole job drives it (the passes alternate from the first), with the
passes before it unworked; `AGOPENWEB_SCENARIO_TURNS=4` then stops after pass 32. Rig J8 from pass
-8 with two turns: 42 s. What depends on the passes before (a strip against the pass before 28, the
coverage there) needs the start a pass or two earlier. Jobs whose passes don't alternate one by one
(skip rows) start the right way only on a pass the whole job reaches after an even number of turns. On GitHub, `job-scenarios.yml`'s `only` and `turns` inputs
do the same. Work out a finding with a unit test first; a short run confirms the fix in the real
backend, the whole nightly last.

## Path jobs: curves, laps, a water pivot, contour, a recorded path

`PathJobScenarioTests` runs the same rig on lines that are not straight (`PathJobs.cs`), with
the careful operator, the Case Puma and the 8 m mounted sprayer:

| Job | Field | Line |
|---|---|---|
| P1 | Olival | Boundary Curve: the outer boundary as a closed loop, no headland, worked lap by lap from the outside in |
| P2 | Olival | Bnd. Curve along the west boundary (vertices 20 to 33, the narrow south-western end), headland 16 m, U-turns |
| P3 | Pivot | Water pivot from the tower's lat/lon |
| P4 | Pivot | Water pivot recorded by driving a third of the outer circle |
| P5 | Pivot | Contour: the outer circle by hand, then Contour and AutoSteer |
| P6 | Olival | Contour |
| P7 | Olival | Record Path by hand, then play it back with AutoSteer |

`Pivot` is made up, not a real field: a circle of 150 m round a pivot tower whose 4 m pad is an
obstacle (`ScenarioFields.Pivot`).

Each line has its own pass frame (`PassFrame.cs`: straight, polyline, circle), so the checks
measure across and along the passes as on an AB line. Where AgOpenWeb makes no U-turn (a closed
loop, a pivot, contour) the operator (`PathOperators.cs`) taps "move one pass" (or, on contour,
takes the wheel and moves a width in) at the end of each lap, waits for AutoSteer to settle on
the new pass, and stops when no lap is left: when the ground deep enough for the next lap is
gone, or falls into pieces one closed line cannot go round (`DepthGrid`). What no lap reaches is
counted apart (left for an AB line or by hand), and so are the laps' corners, where an inner lap
pulls away from the outer one. AgOpenWeb's clock runs on the job's simulated time (`SimClock.cs`):
contour rebuilds its line every 2 s of it. When AgOpenWeb warns that the contour line ahead can't
be driven as a lap (it turns back tighter than the rig turns, runs onto ground already sprayed, or
ends: where the field narrows), the operator takes over, drives that stretch of the lap by hand and
engages again past it. Driving by hand, the operator looks ahead on the line that keeps its
distance from every side of the reference, so a sharp corner is driven round, not overshot.

Findings these jobs add:

| Check | Finding |
|---|---|
| The implement off the pass it should be on (the reference offset by whole widths) | `OFF-ITS-PASS` |
| "Move one pass" refused, or AutoSteer never settling on the next lap | `LAP-CHANGE-REFUSED`, `LAP-CHANGE-NOT-SETTLED` |
| The pivot circle away from the tower or the field's edge | `PIVOT-CIRCLE-OFF` |
| AgOpenWeb's lap line running out of the field (checked before each lap, as the operator sees it) | `LAP-LINE-LEAVES-FIELD` |
| Contour not engaging, its line lost, or AutoSteer taking the tractor off the lap it follows | `CONTOUR-NOT-ENGAGED`, `CONTOUR-LINE-LOST`, `CONTOUR-LEFT-THE-LAP` |
| A recorded route not played, not followed, or not finished | `RECORDED-PATH-NOT-PLAYED`, `RECORDED-PATH-NOT-FOLLOWED`, `RECORDED-PATH-NOT-DONE` |
| With no headland, the strip along the boundary never sprayed | `EDGE-NOT-SPRAYED` |

```bash
dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ --filter "FullyQualifiedName~PathJobScenarioTests"
```

About half an hour for the seven jobs; nightly on develop (`.github/workflows/job-scenarios.yml`, its `path` job).
The same variables pick jobs (`AGOPENWEB_SCENARIO_ONLY=P1,P3`), trace and dump; the report goes
to `path-job-scenarios-report.md`, or to `AGOPENWEB_SCENARIO_REPORT`.

## Rig jobs: an implement to one side, a curve driven, skip rows

`RigJobScenarioTests` runs the field job with the rigs and tracks testers use and the jobs above
do not (`RigJobs.cs`), with the careful operator:

| Job | Field | Rig and line |
|---|---|---|
| J8 | Olival | 3 m mower mounted at the back, shifted 2.5 m right; AB line, the first pass along the edge with the mower on the fence side |
| J9 | Olival | 3 m trailed mower, its cutting width 2.5 m left of the drawbar |
| J10 | Quinta Torta | The field's curve driven by hand (Curve > Record going in, Finish going out), then worked from it with the 8 m sprayer |
| J11 | Couto Ribeira | Trailed 21 m cultivator, headland 42 m, radius 10 m, skip rows on (alternative, 1 row) |
| J12 | Olival | J8's mower on the edge pass: the mower in the cultivated area, the tractor in the headland, for one pass |
| J13 | Olival | Renato's Case Maxxum 135 (42°) and 8 m front sprayer in 5 unequal sections (2/1/2/1/2 m), with the suggested-settings page's U-turn values (radius 4 m, distance 6.3 m) |
| J14 | Baetas | The same tractor with a semi-mounted 3 m no-till drill (trailed for AgOpenWeb, the discs ahead of its wheels, a 5 cm gap between passes), Keyhole turns, headland 18 m |
| J15 | Quinta Torta | A combine (pivot on the front axle, rear-wheel steering) with a 6 m header |
| J16 | Olival | A 6 m seed drill towed behind its seed tank (TBT: tractor, tank, drill) |
| J17 | Tapada da Casa | A trailed manure spreader, a 12 m bout centred 4 m behind its axle |
| J18 | Olival | A 5 m trailed disc harrow on wheels in the middle of its frame |
| J19 | Olival | A 6-furrow mounted reversible plough (2.7 m) at 7 km/h: it keeps to one side of the field whichever way it is driven, which AgOpenWeb's tool offset can't say |
| J20 | Olival | The J14 tractor and settings (Keyhole, radius 4.3 m) with a 3.2 m seeding roller towed from a bar on the lift arms, which swings 60° each way before it stops |
| J21 | Baetas | J14's tractor and no-till drill on a field falling 5° to the side, the drill sliding downhill (0.3° of slip for each degree it leans) with a GPS board of its own; steering for the implement off: what the drill does with the tractor on the line. Six U-turns |
| J22 | Baetas | J21 with *Steer the tractor for the implement* on, judged against J21: AutoSteer stays on, the implement is steered for, and the drill runs no further from its pass than in J21, on average and over 95 % of the way |
| J23 | Baetas | J22 with a careless operator: switches it on with the antenna's measure missing (refused, the measure named), and the drill's board loses its power for 20 s in the third pass (AutoSteer off with the reason, never steering on without it) |
| W1 | Baetas | The 8 m sprayer with the skip button on *ignore worked tracks* (the snake order), 1 row: the narrow end leaves passes too short to land on, so the order's next pass sometimes has no room and the nearest open pass is taken |
| W2 | Olival, hard boundary | The same mode on J7's hard fence (some ends fit no turn); a careless operator taps the U-turn arrow mid-pass and the row button (2 rows) after the seventh turn |
| W3 | Olival | J1's sprayer in the same mode with 2 rows from the start: every third pass to one end, each other lane end to end, then the rest of the first lane (#946) |

On these jobs the implement is also measured against the pass it should be on (`OFF-ITS-PASS`,
from 30 s after each turn), and where each U-turn's exit leg put it: with an implement to one side
the tractor's own lines are not evenly spaced (8 m and then -2 m apart for J8), so a turn built
from the wrong side lands beside the pass and AutoSteer pulls the implement across in the headland.

| Check | Finding |
|---|---|
| A U-turn's exit leg more than a quarter of a pass (1 m at least) beside the pass the implement then works | `TURN-EXIT-OFF-PASS` |
| The curve AgOpenWeb keeps away from where the implement was driven | `RECORDED-CURVE-SHIFTED` |
| W1-W3: a U-turn that takes the implement back over ground already worked (more than 10 m of a pass sprayed before), with skip worked passes on; a pass worked in pieces is not worked twice | `TURN-ONTO-WORKED-PASS` |
| W3: the first U-turn not going rows + 1 passes over (the rows chosen not skipped) | `SNAKE-ROWS-IGNORED` |
| On the edge pass, no U-turn: AutoSteer driving on past the boundary with no warning (Safety), or AgOpenWeb's warning and the operator taking over at the pass's end (Bug) | `EDGE-PASS-NO-TURN` |
| A reversible plough shown across from where it works (no setting for an offset that keeps to one side of the field) | `REVERSIBLE-PLOUGH-NO-SETTING` |
| Trailed and TBT, every job of the harness: the hitch angle (tractor to drawbar) reaching the angle where the drawbar touches a rear tyre, from the tractor's hitch, track and tyre size (`RearTyreRadius`, `RearTyreWidth`) and the drawbar's width where it passes the tyres (`DrawbarWidth`, 0.6 m by default for an A-frame), seen from above with the tyre's whole radius; or the implement's own swivel stop (`SwivelStopDeg`) when that comes first | `DRAWBAR-HITS-WHEEL` |

```bash
dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ --filter "FullyQualifiedName~RigJobScenarioTests"
```

About an hour and a half; nightly on develop (`.github/workflows/job-scenarios.yml`, its `rig` job). The report goes to
`rig-job-scenarios-report.md`, or to `AGOPENWEB_SCENARIO_REPORT`.

## Farm jobs: a farmer's own fields and machines (fork only)

`FarmJobScenarioTests` (`FarmJobs.cs`) runs the field job on fields read from the computer it runs on,
never from the repository.

- Each field folder is opened as it was saved (`JobSpec.FieldFolder`): its obstacles keep their Go around
  / U-turn choices, and its headland line, hard boundary and skip mode come with it.
- It is worked on its active AB line (else its first).
- Without the variables it is ignored, so CI and the nightly workflows skip it.

| Variable | |
|---|---|
| `AGOPENWEB_JOB_FIELDS` | The folder of field folders (an AgOpenWeb data folder's `Fields`) |
| `AGOPENWEB_JOB_FIELD_LIST` | The fields to work, `;`-separated; field i's jobs are R*i*1 to R*i*6 |
| `AGOPENWEB_JOB_PROFILES` | Optional: the data folder whose `Vehicles` and `Tools` profiles give the first tractor's and the boom's settings (`AGOPENWEB_JOB_VEHICLE`, `AGOPENWEB_JOB_TOOL` name them) |
| `AGOPENWEB_JOB_SETTINGS` | Optional: settings typed on top of every rig's own, `;`-separated `key:value` (`uturn.trailedTool:2;uturn.frontTool:1`): a choice tried on the whole farm without touching a profile. An entry that is no `key:value` stops the run. The report names what was typed, without the value of a key that may hold a login (`key`, `pass`, `token`, `secret`, `user`, `login` in its name) |
| `AGOPENWEB_JOB_SKIP` | Optional: `mode,rows` for the skip button (`0,2` = Normal, 2 rows), written in the job's own copy of the field in place of the field's saved choice. Mode 0 to 2, rows 0 to 9, anything else stops the run; a skip mode (1, 2) skips at least 1 row, as the app's button |

The rigs (the code's last digit):

- 1: the Puma with the 8 m front boom (2/1/2/1/2 m);
- 2: the Maxxum with the same boom;
- 3 and 4: the two tractors with the semi-mounted 3 m no-till drill;
- 5 and 6: the Puma with a mounted fertiliser spreader at 12 and 20 m in two sections.

Where the operator starts:

- On the first pass from the edge with 80 % of the longest pass's line in the cultivated area and no
  U-turn obstacle at its start (`JobSpec.StartChordOfLongest`, `JobRun.TurnObstacles`), not on a corner
  of short passes beside a hard fence.
- A "take over manually" before the implement first reaches the cultivated area (AutoSteer engaged in the
  headland, facing the field) is reported as `TAKE-OVER-AT-START`, and the operator drives on
  (`JobSpec.DriveOnPastStartWarnings`). On a hard boundary it ended the job before its first turn.

When AgOpenWeb has no room for a U-turn on the next pass ("N passes still to do, but no room on the next
pass at this end", "No U-turn onto the next pass: ..."):

- The operator drives the pass to its end, then by hand to the nearest start of a pass still to do
  (30 m of its line unsprayed in one piece; not one driven to before and not sprayed since; nearest in
  metres, at either end of the stretch of the pass that holds that piece), turns AutoSteer and the sections
  on again, and goes on (`JobSpec.MovesOnAfterNoRoom`, up to 20 times; `JobRun.MoveOnAsync`). The drive
  there sprays nothing, and the module must have shut its sections before they go back to Auto. The other
  harnesses still end the job there.
- Before AutoSteer goes on, the tractor stands there until AgOpenWeb's screen shows the pass it is on, 3 s
  of real time at most (`WaitForPassShownAsync`). AgOpenWeb picks the nearest pass again at most every
  0.66 s of real time, and a run faster than real time was through the fixes before the engage in a tenth of
  that, so AutoSteer was engaged on the pass the tractor had left: on Couto da Ribeira (28 Nov 2026) the job
  ended there with "no room to move onto this line here" and 41 % sown.
- On the way to that end AgOpenWeb may switch AutoSteer off with its alarm (an obstacle on the pass with no
  U-turn before it, the fence). The operator engages again once, after 2 s; when it does not stay on (off
  again within 10 s, or still off 2 s later) he takes over there and drives on by hand from there
  (`JobRun.TakeOverAtAlarm`). The harness tractor rolled on to the end of the pass, steered by nobody,
  through whatever was on it: on Couto da Ribeira started on pass 17 (28 Nov 2026) through a hard obstacle and
  the ditch, with 11 m² sprayed inside them and a `SPRAYED-IN-OBSTACLE` Safety finding that was the harness's
  own. `NO-ROOM-DROVE-ON-BY-HAND` says which times he took over at the alarm, before the end of the pass; with
  every time used up (20) the job ends at the alarm.
- An alarm on any other stretch, with AutoSteer still off 2 s after the operator's try: the job ends there
  ("the operator took over at AgOpenWeb's alarm"). It ended only once the tractor, steered by nobody, had
  rolled 25 m out of the field: in the same job the Maxxum, put by hand at the start of a pass with an obstacle
  just ahead, rolled through it, 4 m² sprayed inside it and half a percent of the field sprayed on the way.
  Not after AgOpenWeb has said the end of the field (the last pass is driven to its end), and only in the
  farm jobs.
- Each time is listed in `NO-ROOM-DROVE-ON-BY-HAND` (Improvement), and the share sprayed at the first one is
  a metric (also when no pass was left to drive to): it is the number the job ended with before. The passes
  driven by hand count in "U-turns / passes".
- Why: on Casa the job ended at the first such end, and that came early or late with the order the passes
  happened to be worked in (56 % one night, 23 % the next, 25-26 Nov 2026), so the share said little.

Also:

- With the skip mode *ignore worked tracks* the snake check of W1/W2 runs too.
- An A+ line whose B is under 1 m from A (imported from AgOpenGPS) is made with B 100 m along its
  heading.

```bash
AGOPENWEB_JOB_FIELDS=~/AgOpenWeb/Fields AGOPENWEB_JOB_FIELD_LIST="Field A;Field B" AGOPENWEB_SCENARIO_ONLY=R11,R21 \
  dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ -c Release --filter "FullyQualifiedName~FarmJobScenarioTests"
```

The report goes to `farm-job-scenarios-report.md`, or to `AGOPENWEB_SCENARIO_REPORT`. It names the
fields, so keep it on that computer.

### The random block (fork only)

The R jobs are the same every night, so two nights' reports can be compared; they never take another way
across a field. `Farm_jobs_random` (`FarmJobs.Random.cs`) adds a few jobs that do, each set up by a seed:

- In this order it draws: the field; the rig (1 to 6, the spreader's width 10 to 28 m in steps of 2);
  the AB line's angle (40 % the field's own, else turned by a whole degree from -90 to 89 about its middle);
  the start (30 % the first pass from the edge, as the R jobs, else any pass a start can be made on,
  along or against A to B); the skip button (30 % the field's own, else mode 0 to 2 with 0 to 2 rows);
  and for each obstacle, one in four, its U-turn / Go around choice swapped (Drive through stays).
- Last, the U-turn tab (`TurnDraw`), typed after the rig's own settings and before `AGOPENWEB_JOB_TYPED`: the
  style (half the rig's, else Sagitta or Keyhole; never the K-turn, whose second half the operator backs and the
  harness's operator does not: driven forward to its end it landed 10-12 m beside the pass), the teardrop at obstacles (40 %), U-turns near the crop
  (40 %), the turn planned for the implement (half: a front implement's centre, or a trailed one's wide exit or
  whole turn, by the rig's tool type; a rear-mounted spreader has no such plan and stays on the tractor's), a way through the headland at a dead end (half Drive,
  else Off) and a new line joined at the start of the pass (30 %, else the nearest point). Never Ask: the
  harness's operator answers no offer. Drawn last, so a seed of a night before them draws the same field, rig,
  line, start, skip and obstacles, now with these choices typed too. The R jobs keep the farmer's profile, so
  these choices were driven on the farm's fields by no job before (2 Dec 2026).
- The changes are made in a copy of the field folder, never in the farmer's: in a new folder of the run's own
  in the system's temp folder, deleted when the run ends. A field list entry that is not a plain folder name
  is not run.
- An implement to one side starts on the boundary side, along A to B, whatever the start's way drawn (as the
  R jobs); the job's steps say the way it started.
- A start mid-field leaves the passes before it unworked: the job is judged as a run from a pass on, as
  with `AGOPENWEB_SCENARIO_FROM_PASS`, except with *ignore worked tracks*, where the snake comes back for
  them and the whole field is judged. The first-turn-to-the-edge check is left out for such a start.
- The jobs are X1 to XN. The seed is in each job's title and story, with everything it drew.

| Variable | |
|---|---|
| `AGOPENWEB_JOB_RANDOM` | How many random jobs (0 to 99). Without it (or `_SEEDS`) the test is ignored |
| `AGOPENWEB_JOB_RANDOM_SEED` | Optional: the night's base; its jobs' seeds are base × 100 + 1 to N. By default today's date (UTC, `yyyyMMdd`), so each night draws other jobs |
| `AGOPENWEB_JOB_RANDOM_SEEDS` | Optional: `,`-separated seeds, run again exactly (in place of the two above) |

The other farm variables are read as for the R jobs; `AGOPENWEB_JOB_SKIP` is used where a job keeps the
field's skip.

```bash
AGOPENWEB_JOB_FIELDS=~/AgOpenWeb/Fields AGOPENWEB_JOB_FIELD_LIST="Field A;Field B" AGOPENWEB_JOB_RANDOM=4 \
  dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ -c Release --filter "FullyQualifiedName~Farm_jobs_random"
# one job again:
AGOPENWEB_JOB_FIELDS=... AGOPENWEB_JOB_FIELD_LIST=... AGOPENWEB_JOB_RANDOM_SEEDS=2026112803 dotnet test ...
```

The report goes to `farm-random-job-scenarios-report.md`, or to `AGOPENWEB_SCENARIO_REPORT`. The seed
needs the same field list, in the same order, to draw the same job. `FarmRandomJobTests` (unit) checks
that a seed always draws the same job and what the field's copy holds.

## Turn interventions: an operator who acts during a U-turn

`TurnInterventionScenarioTests` runs J1 (Olival, the 8 m sprayer) with an operator who does one
thing while a U-turn is planned or under way (`TurnInterventions.cs`), the reporters' pattern:

| Job | What the operator does |
|---|---|
| T1, T2, T3 | Changes the U-turn radius (8 to 12 m), the distance from boundary (2 to 6 m) or the style (Sagitta to Keyhole), 10 s into the second turn |
| T4 | Sets skip rows during a turn (#585): the next turn must skip, onto the side not yet worked |
| T5 | Sets skip rows with the turn already planned (#410, #577): the turn must go two passes over, to the side it was going |
| T6 | Taps the U-turn arrow twice before a turn: the turn must be as it was |
| T7 | Nudges the line 50 cm during a turn (#93) |
| T8 | Reverses 7 m in the middle of a turn (#588), then drives on |
| T9 | Reverses out of a turn just finished (#588) |
| T10 | Switches AutoSteer off half way round a turn and on again (AgOpenWeb drops the turn; re-engaging should build it again) |
| T11 | U-turns off: every turn made with the manual buttons (#272, #163), on a 26 m headland the turn fits in from the headland line; a manual turn that would leave the field is refused (as an automatic one, #698), so one that leaves it is `MANUAL-TURN-LEFT-FIELD` (Safety) |
| T12 | A manual U-turn in the middle of a pass, then automatic turns (the rest of that pass is left on purpose) |

Each turn is watched from the action to 15 s after it ends: the path AgOpenWeb follows, the side
it turns to, the pass the implement lands on.

| Check | Finding |
|---|---|
| The turn dropped, or its path moved more than 1 m within 25 m of the tractor | `TURN-LOST`, `TURN-CHANGED-MID-TURN` |
| The turn going to the other side, or landing on another pass than planned (or than the change asks for); skip rows turning back over passes already worked | `TURN-SIDE-CHANGED`, `TURN-LANDED-ELSEWHERE`, `SKIP-NOT-APPLIED`, `SKIP-TURNS-BACK` |
| Reversing: the turn made again, or the pass lost | `TURN-REPEATED`, `PASS-LOST-REVERSING` |
| Manual turns refused, handing back to the line earlier than the automatic ones (4 m of arc left, more than 10° beyond it), or landing elsewhere | `MANUAL-TURN-REFUSED`, `MANUAL-TURN-ENDS-EARLY`, `MANUAL-TURN-WRONG-PASS` |
| After a manual turn mid-pass, the automatic turns not going on to the next pass | `PATTERN-LOST` |

```bash
dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ --filter "FullyQualifiedName~TurnInterventionScenarioTests"
```

About half an hour; nightly on develop (`.github/workflows/job-scenarios.yml`, its `turn` job). The report
goes to `turn-intervention-scenarios-report.md`.

## Imperial units: the same job typed in feet and inches

AgOpenWeb keeps and sends everything in metric; imperial is a conversion in the web client, made
when a value is typed and when a box is filled (`js/core.js`, #65). `ImperialJobScenarioTests`
(`ImperialJobs.cs`) opens the real web client of the job's own backend in headless Chromium
(Playwright), switches it to imperial in App Settings, and types every setting that has a unit
into its own box, as the box shows values (feet to two decimals, inches to one); the headland in
the field builder's box. Settings without a unit go as config.set, as the page's buttons send them.
The browser is closed before the job starts; the job is then driven as every field job.

| Job | What the operator does |
|---|---|
| U0 | J1 in metric: the reference |
| U1 | J1 typed in feet and inches |
| U2 | J1 in imperial with centimetres typed into the inch boxes (100 for a 1 m section) |

| Check | Finding |
|---|---|
| A value typed in imperial never reaching AgOpenWeb, or kept as another length | `IMPERIAL-VALUE-LOST`, `IMPERIAL-VALUE-OFF` |
| A box showing another number than was typed, once AgOpenWeb has echoed it | `IMPERIAL-BOX-CHANGES` |
| The job typed in imperial not coming out as the metric one (unsprayed share, U-turns, pass spacing, headland, the module's section widths) | `IMPERIAL-JOB-DIFFERS` |
| The machine module's section widths (PGN 235) not the ones AgOpenWeb keeps | `MODULE-WIDTHS-DIFFER` |
| A width in the wrong unit taken with nothing on the screen questioning it | `WRONG-UNIT-ACCEPTED` |

```bash
pwsh Tests/AgOpenWeb.FieldJobScenarios.Tests/bin/Debug/net10.0/playwright.ps1 install chromium   # once
dotnet test Tests/AgOpenWeb.FieldJobScenarios.Tests/ --filter "FullyQualifiedName~ImperialJobScenarioTests"
```

`AGOPENWEB_CHROMIUM=/path/to/chrome` uses another Chromium. About 20 minutes; nightly on develop
(`.github/workflows/job-scenarios.yml`, its `imperial` job). The report goes to `imperial-job-scenarios-report.md`.
