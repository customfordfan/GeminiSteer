# SureTrack

**Rows recorded at the first work, steered after.** The rows an implement works are recorded and steered again by every later implement (fork only; from T's GeminiSteer
fork, 21 Dec 2026: a feature like John Deere's AutoPath; called AutoPath here too until T renamed it SureTrack, 23 Dec 2026). **A row** is a track of its own type (`TrackType.Row`, 512,
`Track.IsRow`, `Track.RowMeta`: its row set, row spacing, the pass and the place across it it was recorded on;
`trackType` 512 and `rowSetId` ... in `field.geojson`, Docs/FIELD_FILE_FORMATS.md): open, finite, driven as it lies, with
no offset passes, nudge or U-turn (`IsActiveTrackClosed` counts it). **Recorded** two ways: with a job, by itself
(*Every job keeps its strips*, below); *Row* in the quick-line buttons (`track.recordRow`) is a curve recording whose
Finish makes one row (`track.finishCurve` routed to `SureTrackController.FinishRowRecording`, 2 points enough). **Chosen**: with *auto-select row* on, the row nearest the tractor within the capture distance and
heading (`RowSelectionService`, `track.selectNearestRow`), also as AutoSteer goes on (the screen's button,
`SureTrackController.PrepareEngage`, and any engage by the view model's property change). **AutoSteer goes on from any
distance** and steers onto the line, as on an AB line: with none in reach, the row or pass shown is kept, else the
nearest one within 89° of the heading is taken; only with none at all does AutoSteer stay off and say so. It does not
go off for being far from the line. **Steered across the width** (`SureTrackGuidanceService`, Phase 4): the row sets are put side by side
across the field, the seams between two planter passes (the guess rows) are found, and passes centred for the implement
in use are made (a 12-row combine over 24-row corn), with the alignment, a shift across and stepping pass by pass
(`suretrack.*`, the lateral and cycle buttons while its passes steer, `OwnsSteering`), drawn on the map
(`drawSureTrackGuidanceSk`) from the Scene's tail and set from the Config frame's tail (`SureTrackFrameTests`). The view
model holds none of it: `SureTrackController` (`ViewModels/SureTrack`, registered in `BackendServices`, started and stopped
by `WebBackend`) drives it through the view model's public members, and the finish command takes the row's maker as its
parameter. GeminiSteer's own passive implement steering was not brought. Tests: `SureTrackGuidanceTests`,
`SureTrackRecorderTests`, `FiniteRowPathTests`, `SureTrackFrameTests` (RemoteServer).

**The next pass is looked for ahead of the tractor** (T, 26 Dec 2026: "a bit of look ahead when searching for new lines as
I'm driving along. Maybe the tractor length times 2"). While the passes steer and AutoSteer is off, the pass nearest to a
point two tractor lengths ahead of the rear axle is chosen, not the one nearest the tractor, and AutoSteer goes on onto
that same pass. There is no setting for the tractor's length: it is taken as 1.75 times the wheelbase, the length the map
draws it at (`VehicleConfig.ApproximateLength`), so a 3 m wheelbase looks 10.5 m ahead. A pass driven along is judged by
how far beside it the tractor will be, following the pass's own shape, so the pass does not change to the one beside it
round a bend or before its end (`RowSelectionService.FindNearestRow`). A pass picked by hand is still kept until the
tractor itself is on it, and rows steered one by one (narrower than the look would tell apart) are still the one under the
tractor. Tests: `FiniteRowPathTests`, `SureTrackShowAllLinesTests`.

**Each planted pass has its own line** (T, 23 Dec 2026: "its making a clone beside the original line for me to drive on
... every line is its on unique path"). The lines across the width were made by moving the first row of the set sideways,
so every pass had the first one's shape: beside a pass driven round a bend or a wet spot the line steered was up to 1.5 m
from the pass the tractor was on. Now the line for a pass an implement takes whole is worked out from the rows recorded on
that pass and from no other (`SureTrackPassLines`: at each metre the mean of where its rows say the implement's middle
was, `RowMetadata.RowsInPass`, `rowsInPass` in the field file, saying how many rows it had). A narrower implement takes whole parts of a pass, each from its own rows; one that reaches over two passes, a
different alignment, or rows recorded one by one are laid out across the width as before
(`SureTrackGuidanceService.PlantedPasses.cs`). A row missing or broken in a pass changes nothing, and a gap of more than
3.5 m ends the line there. With more than one row set shown all of them are guided together (`AllRowSetsId`), so the
nearest line is found whichever day it was planted on, and a set hidden or deleted lets go of a line over it, AutoSteer
off first. Tests: `SureTrackOwnPassLineTests`.

**Every job keeps its strips, and any job can be steered along** (T, 26 Dec 2026: "instead of choosing to record SureTrack
lines during the first fieldwork of the season, we just auto steer like normal"). There is no button to record, nothing to
switch on beforehand and no question when a field opens. `JobStripsService` (`Services/Track`, registered in
`BackendServices`, started and stopped by `WebBackend`; host loop, its class comment states its thread) runs
`SureTrackRecorderService` for the job in use whenever a job is open and writes the rows of each pass, as it is finished,
to the job's own `jobs/<task>/strips.geojsonl` (`GeoJsonFieldService.JobStrips`, Docs/FIELD_FILE_FORMATS.md): one row for
each row of the implement, while its section is on. **A calculated implement position is never recorded** (T, 26 Dec
2026: "If there is no implement receiver, record like the old contour strips did"; `ToolPositionImplementPoseSource`):
with Implement GPS off, or a tool that is not trailed, the rows are laid across the tractor's pivot and heading by the
sections, which carry the implement's sideways offset, and the rows' ahead or behind setting is not added. So without a
receiver a towed implement's cut inside a bend or slide down a slope is not in its strips. **The source never changes by
itself** (T, 27 Dec 2026): with Implement GPS on for a trailed implement, the rows are where its receiver measures it,
and while it is not followed (lost, not RTK fixed, or never come up) the rows under way end, nothing is recorded and
nothing is painted; AutoSteer and the sections are held off meanwhile (GPS_RECEIVERS.md, *No work while the receiver is
bad*). To record from the tractor, the operator switches
Implement GPS off. Once the receiver has been RTK fixed only RTK fixes are
recorded; a poor fix leaves a gap and does not begin another pass. A turn driven with the sections on ends the pass where
the turn began. A job gone on with adds to its own strips; *Delete Applied Area* deletes them with the painted area.
**Chosen**: the last button of the Tracks window's row (`#trk-suretrack`) opens *SureTrack Lines* in the place of the AB
lines, with the field's jobs that have strips (`suretrack.jobs`, `openSureTrackLines` in `js/tracks.js`); one tapped
(`suretrack.useJob|name`, `SureTrackController.UseJob`) has its strips read on a worker and steered along
(`SureTrackGuidanceService`), the closest pass chosen. *Stop SureTrack Lines* ends it, *AB Lines* goes back. A job's rows
are not put in the field's line list. The painted area is never used: it says what ground was worked, in cells, not where
the tractor or implement ran. So a job worked before this has no strips and is not listed. Tests: `JobStripsServiceTests`,
`SureTrackFromJobTests` (ViewModels), `SureTrackRecorderTests`, `SureTrackFrameTests`.

**As accurate as an A/B curve** (T, 26 Dec 2026). A row was a point every 0.75 m, not smoothed, thinned to 2 cm. Now every
fix 0.1 m or more on is kept, the row is smoothed over 5 m either side by a parabola through the points
(`CurveProcessing.SmoothAsDriven`), which does not pull a bend to its inside as the A/B curve's moving average does, and
thinned to 1 mm, as is the line steered. A dead straight stretch is then two points however long it is, and the line
of a pass is followed across it whatever its length (`SureTrackPassLines`; it ended at the first point past a stretch
longer than some 30 m: `A_line_runs_to_the_end_of_rows_with_long_straight_pieces`). On the same simulated drives, a receiver's noise of about 1 cm on both
(`StripAccuracyTests`, the root mean square from the true path of the point recorded, 6, 12 and 18 km/h):

| Drive | Before | Strips now | A/B curve |
|---|---|---|---|
| Straight | 7.2 to 7.6 mm | 4.8 to 6.0 mm | 5.0 to 5.8 mm |
| 150 m bend | 9.2 to 10.3 mm | 5.1 to 5.9 mm | 9.8 to 12.8 mm |
| 40 m S | 9.9 to 10.4 mm | 5.9 to 6.9 mm | 26 to 37 mm |
| 15 m bends | 9.9 mm (at 6 km/h) | 8.4 to 9.5 mm | 48 to 70 mm |

**The implement's rows are its sections'** (`ImplementRows` in Models): there is no row count and no row spacing to set.
Tool › Sections › *Rows per section* (`ToolConfig.RowsPerSection`, `tool.rowsPerSection`, 1 to 48, 1 by default, saved
with the tool profile as `rowsPerSection`, last in the Config frame) says how many rows one section works, for a planter
whose clutch drives several; zones can't say it, as they only group sections for the zone buttons and the switch box, and
each section still goes on and off by itself. A row recorded lies evenly in its own section's width
(`SectionControlState.PositionLeft` and `PositionRight`, so sections of other widths and the implement's offset are in
it, and `WorkSideShift`) and is recorded while that section is on. The row set keeps the mean spacing. **Steering along
them** takes as many recorded rows as the implement in use is wide (`ConfigurationStore.ActualToolWidth` over the
recorded rows' own spacing, `ImplementRows.Covered`), so a sprayer or a header needs no rows of its own set; rows
recorded one by one carry no spacing, and it is measured between them (`SureTrackGuidanceService.MeasuredSpacing`). The
page shows the count and the spacing on Tool › Sections, in cm or inches as the units are set (`implementRowsText`). A
tool profile's `autoPath...` settings from before the rename are left unread.

**No A and B on a SureTrack line, and Auto Track refused while its passes steer** (T, 26 Dec 2026: "SureTracks shouldn't
show an A and a B. They aren't ab lines"). The active line's red A and cyan B (`activeAbPoints` in `js/map-draw.js`) are
not drawn for a line of the row type, a pass made from the rows or a row steered by itself; a single row being recorded
has no end dots and no letters, only its trail, and its button says *Record*, then *Stop* (`recButtonText` in
`js/tracks.js`). While the passes steer (`OwnsSteering`) the Auto Track button is dimmed
and a press is refused with *Not available while SureTrack lines are in use*
(`SureTrackController.RefusesAutoTrack`): it picks among the field's lines, and the closest pass is chosen by itself. It
went on and was taken off at the next fix with nothing said. With another line chosen over the passes it works as always.
Tests: `SureTrackNoAbLettersTests` (RemoteServer), `SureTrackAutoTrackTests` (ViewModels).

**A SureTrack line is a plain line** (T, 25 Dec 2026: "no dots, no number, no letters. Just a line"). While the line in
use is a row or a pass made from rows (`sureTrackLine` in `js/map-draw.js`), it is drawn in cyan over black, by day and
by night, so it is told from an AB line or a curve (magenta). It has no A and B, no goal point, no purple reference
under it, is not run on past its ends, and there is no pass number under the light bar. The other passes and the
guess-row seams are plain thin lines, no dashes. Tests: `SureTrackNoAbLettersTests`.

**SureTrack in *Show all lines*** (T, 25 to 30 Dec 2026). The view shows the kind of line in use and no other: with
SureTrack lines in use only those (the passes of the job; the rows saved with the field when one of them is the line
chosen), with an AB line, a curve or contour in use none of them, even with a job still switched on. With SureTrack
lines off there are none: a job is chosen in the SureTrack Lines menu, never by looking. The passes are in no list of the
field's, so `SureTrackLineList` (`ViewModels/SureTrack`) gives them to the view, with an index below 0
(`track.pickAny|-3`; the last list sent says which it is). *Use line* chooses that pass, which is kept until the tractor
is on it (`SureTrackController.SelectPass`; the nearest took its place at the next fix); engaging AutoSteer still takes
the pass under the tractor, so it never swings across to another. No *Delete line* on a pass, as it belongs to its job. A
SureTrack is drawn to where its rows end, not run on as an AB line. Tests: `SureTrackShowAllLinesTests` (ViewModels), `AllLinesTests` (RemoteServer).
