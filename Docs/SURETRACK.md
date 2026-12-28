# SureTrack

**Rows recorded at planting, steered after.** The rows a planter puts down are recorded and steered again by every later implement (fork only; from T's GeminiSteer
fork, 21 Dec 2026: a feature like John Deere's AutoPath; called AutoPath here too until T renamed it SureTrack, 23 Dec 2026). **A row** is a track of its own type (`TrackType.Row`, 512,
`Track.IsRow`, `Track.RowMeta`: its row set, row spacing, the pass and the place across it it was recorded on;
`trackType` 512 and `rowSetId` ... in `field.geojson`, Docs/FIELD_FILE_FORMATS.md): open, finite, driven as it lies, with
no offset passes, nudge or U-turn (`IsActiveTrackClosed` counts it). **Recorded** two ways: *Row* in the quick-line
buttons (`track.recordRow`) is a curve recording whose Finish makes one row (`track.finishCurve` routed to
`SureTrackController.FinishRowRecording`, 2 points enough); the Tracks dialog's row bar records every row of the
implement while its sections are on (`SureTrackRecorderService`: one row per row of the implement, sampled
after each GPS cycle). **Chosen**: with *auto-select row* on, the row nearest the tractor within the capture distance and
heading (`RowSelectionService`, `track.selectNearestRow`), also as AutoSteer goes on (the screen's button,
`SureTrackController.PrepareEngage`, and any engage by the view model's property change; none in reach takes AutoSteer
off and says so). **Steered across the width** (`SureTrackGuidanceService`, Phase 4): the row sets are put side by side
across the field, the seams between two planter passes (the guess rows) are found, and passes centred for the implement
in use are made (a 12-row combine over 24-row corn), with the alignment, a shift across and stepping pass by pass
(`suretrack.*`, the lateral and cycle buttons while its passes steer, `OwnsSteering`), drawn on the map
(`drawSureTrackGuidanceSk`) from the Scene's tail and set from the Config frame's tail (`SureTrackFrameTests`). The view
model holds none of it: `SureTrackController` (`ViewModels/SureTrack`, registered in `BackendServices`, started and stopped
by `WebBackend`) drives it through the view model's public members, and the finish command takes the row's maker as its
parameter. GeminiSteer's own passive implement steering was not brought. Tests: `SureTrackGuidanceTests`,
`SureTrackRecorderTests`, `FiniteRowPathTests`, `SureTrackFrameTests` (RemoteServer).

**Each planted pass has its own line** (T, 23 Dec 2026: "its making a clone beside the original line for me to drive on
... every line is its on unique path"). The lines across the width were made by moving the first row of the set sideways,
so every pass had the first one's shape: beside a pass driven round a bend or a wet spot the line steered was up to 1.5 m
from the pass the tractor was on. Now the line for a pass an implement takes whole is worked out from the rows recorded on
that pass and from no other (`SureTrackPassLines`: at each metre the mean of where its rows say the implement's middle
was, `RowMetadata.RowsInPass`, `rowsInPass` in the field file, saying how many rows it had), within 3 cm of the pass as
driven. A narrower implement takes whole parts of a pass, each from its own rows; one that reaches over two passes, a
different alignment, or rows recorded one by one are laid out across the width as before
(`SureTrackGuidanceService.PlantedPasses.cs`). A row missing or broken in a pass changes nothing, and a gap of more than
3.5 m ends the line there. With more than one row set shown all of them are guided together (`AllRowSetsId`), so the
nearest line is found whichever day it was planted on, and a set hidden or deleted lets go of a line over it, AutoSteer
off first. Tests: `SureTrackOwnPassLineTests`.

**The rows are recorded by themselves with a trusted implement receiver** (T, 23 Dec 2026: "autopath should default to
"ON" if there is a trusted implement receiver connected"; `SureTrackAutoRecord` in `ViewModels/SureTrack`, host loop, a
look each second). *Trusted* is the rule the sections and the painted area go by (`ImplementGpsService.IsReceiverTrusted`: a
trailed implement's own receiver and the tractor's both RTK fixed at the same instant; in the simulator its own implement's
GPS, whose fixes carry no receiver time), for 3 looks in a row. With a field
open, nothing being asked (the saved lines are offered first) and no passes guiding, the recording starts and a toast says
so once. It records only: no line is chosen and AutoSteer is never touched. The rows lie where the implement's receiver
puts the implement (`ToolPositionImplementPoseSource`, the turn the control tick places the sections by); the receiver
lost, the recording goes on at the model's place, so a pass has no gap. *Stop SureTrack* keeps it stopped until the field
is opened again. Guiding along the rows ends the recording it started (driving rows again makes no new ones), and another
implement's rows begin a set of their own; a recording the operator started is left alone. No setting. With no trusted
receiver, nothing starts by itself. Tests: `SureTrackAutoRecordTests`, `SureTrackRecorderTests`.

**Saved rows are offered when a field opens, and the screen is kept small** (fork only; T, 23 Dec 2026). A field that opens
with shown rows asks "SureTrack Lines Available - Use Them?" (`SureTrackController.Ask`, joined to the view model's
confirmation dialog in `WebBackend`; asked once the field has finished opening and no other dialog is shown, never while
AutoSteer steers). *Use them* turns the passes on (`EnableGuidance`) with the closest pass chosen, no distance limit;
*Not now* leaves them to the Tracks screen. Finding the closest line needs no setting: *Auto-select row* is on by default
(`GuidanceConfig.IsAutoSelectRowEnabled`), and the Tracks screen no longer shows it, the capture distance and heading, the
row-set list, Nearest Row, Align, Avoid guess, Guess lines, Shift, Rows or From Tool (their settings keep their
defaults and stay in the files). What is left on the screen: the line list, Record SureTrack and Guide SureTrack; the
pass arrows and the pass status went too (the closest pass is always chosen by itself). Tests:
`SureTrackOfferTests`.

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
