# GPS receivers

How a receiver's position reaches AgOpenWeb, what the app decodes, and how to set a
receiver up. The design and its reasons are in `Plans/GPS_RECEIVER_SENTENCES_PLAN.md`.

## One transport: UDP

The app does not open serial ports on any head. A receiver either has a network port of
its own (Bynav T1-FD, Septentrio mosaic, UB9A0) or sits behind a serial-to-Ethernet
bridge: the AiO board (building `$PANDA` / `$PAOGI`, or in passthrough), a Teensy or ESP32
doing nothing but serial-to-UDP, or the HAT daemon. The app side is the same for all of
them.

The app listens on these UDP ports:

| Port | Use |
|---|---|
| 9999 | The module port: everything an AiO board sends, and a receiver with its own network port |
| 2211 | GPS1 (Ace's convention), for a bridge that keeps two receivers apart |
| 2222 | GPS2 |
| 9990 | Fork only, when switched on: a GPS on a trailed implement ([below](#a-gps-on-a-trailed-implement-fork-only)); steers only by moving the line a little, and places the sections where it really is, each when its option is on |
| 2233 | Fork only, and only while the positions come from another address than this computer's: the corrections a steer module's radio hears, which it shares with the other boards, read for the distance to the base (nothing is sent on) |

The System Data card (Network IO → GPS → More) names the source as `address · port`.

### Bridge contract

For HAT, Teensy and ESP32 firmware that forwards a receiver's serial output:

1. **Receiver → app.** Send to UDP 9999 (or 2211 / 2222) on the app's subnet, broadcast or
   unicast. Each datagram holds one or more **whole** lines, `$…*hh\r\n` (or a `#…*crc`
   log), never a partial line. Preferred: one line per datagram, sent as soon as the line is
   complete, which is what the AiO passthrough does.
2. **App → receiver.** Listen on UDP 2233 and write every datagram's bytes to the receiver's
   serial port unchanged. These are the RTCM corrections: datagrams of at most 512 bytes,
   at least 10 ms apart (`Plans/RTCM_FORWARDING_PLAN.md`), so a 1 KB buffer and a
   460800 baud link are enough.

A bridge that batches an epoch's burst into one datagram is fine. A bridge that cuts a line
across two datagrams is tolerated (the app joins the pieces) but it is a bug in the bridge;
the card's "Lines joined" counter points at it.

## What the app decodes

Every accepted sentence or sentence set yields one fix per receiver epoch. The app only
decides *when* a fix is used, never *what* is in it: nothing is paired across sentences
from different devices on the host (that is AgIO's GGA + IMU-PGN problem, which no
non-real-time host can do deterministically).

| Family | Sentences | From | Heading | Roll | HDOP / age |
|---|---|---|---|---|---|
| AiO | `$PANDA` (single antenna + IMU), `$PAOGI` (dual antenna) | AiO board, Ace Nav | IMU, or dual antenna | IMU, or antenna baseline | yes |
| KSXT | `$KSXT` | Bynav T1-FD, Unicore UM982 (direct or via passthrough) | dual antenna | baseline pitch, when fixed | no: both read "—" |
| Standard set | `GGA` or `GNS`, plus `VTG`, `HPR`, `HDT`, `THS` in any combination | UM982, Septentrio, F9P via a bridge | `HPR`/`HDT`/`THS` from the receiver (`GP`, `GN`…); from an IMU talker (`IN`, `HE`) it is the IMU heading | `HPR` pitch, when fixed | from `GGA`/`GNS` |
| INSPVAX | `#INSPVAXA`, `#INSPVAA` (long header) or `%INSPVAXSA`, `%INSPVASA` (short header) | Unicore UM981 (RTK + INS, single antenna) via a bridge | the INS azimuth | the INS roll | no: both read "—" |

### The standard set: epochs

A receiver printing `GGA`+`VTG`+`HPR` spreads one fix over three sentences. The app groups
them by the receiver's epoch: sentences carrying a UTC (`GGA`, `GNS`, `HPR`) belong to the
epoch with that UTC; sentences without one (`VTG`, `HDT`, `THS`) attach to the open epoch.

- **Warm-up.** For the first three epochs the fix is emitted when the next epoch starts
  (one epoch of lag), while the app learns which sentences the receiver prints per epoch.
- **Learned.** From then on the fix is emitted the moment the last sentence of the set
  arrives: no timer, no lag. The status bar shows the family as the receiver prints it,
  e.g. `GGA+VTG+HPR`.
- **A lost sentence.** If a member never comes, the next epoch's start closes the epoch
  with that member absent: heading invalid, roll 0, speed 0 for that fix (never a value
  carried over from the previous epoch). The card counts it under "Incomplete epochs".
- **Reconfigured.** If the receiver's set changes, it is relearned after three alike epochs.

`VTG`'s true track is only used through the fix-to-fix heading, like a single-antenna
`$PANDA` without an IMU. `HPR`'s pitch is the vehicle's roll with the antennas across the
cab (the AgOpenGPS convention); it is taken only when the heading solution is RTK fixed.

### INSPVAX

The UM981 fuses GNSS and its own IMU and prints one `#INSPVAXA` per epoch: position,
velocity, roll, pitch and azimuth. The app takes it as one fix: azimuth as the heading (no
IMU fusion on the host), speed from the north and east velocities, roll and pitch from the
INS. The fix quality follows the position type (`INS_RTKFIXED` 4, `INS_RTKFLOAT` 5,
`INS_PSRDIFF` 2, `INS_PSRSP` 1), and is none while the INS status is `INS_INACTIVE`. The
frame's CRC-32 is checked; a mismatch counts as a bad checksum.

### What the System Data card shows

| Row | Meaning |
|---|---|
| GPS rate | Fixes per second |
| Missed sentences | Fixes that did not come, judged from the learned rate |
| Not accepted | Lines the parser refused, with how many failed the checksum (a corrupted or mis-split line: look at the bridge) and how many are sentences this build does not decode (look at the receiver's output set) |
| Lines joined | Lines a bridge cut across datagrams and the app joined |
| Bytes dropped | Bytes in GPS text that belonged to no line |
| Incomplete epochs | Standard-set epochs closed with a learned member missing |
| Source | The sender's address and the port |

## When RTK is lost (fork only)

When a receiver leaves RTK fixed (the corrections stopped, or it lost the fix under trees), its
position steps half a metre to two metres sideways at once, and AutoSteer used to pull the tractor
across to it. With *Hold the line when RTK is lost* (Vehicle › GPS › RTK; on by default, saved with
the vehicle) the step is measured against where the tractor would be from its own travel (the last
two fixes, per epoch of the receiver) and taken out of the position (`RtkLossHold`, in
`GpsPipelineService` before the heading fusion), so the tractor stays on its pass. Each further change
of fix quality while held (float to DGPS) is taken out the same way; a position that wanders with no
change of quality is followed. The receiver's own error grows with the minutes, so the hold lasts
3 minutes at most (then the RTK lost sound, if the alarm is on); then, and when RTK fixed is back (its
own step taken out too, so no jump either way), the offset goes to 0 at 5 cm/s. The operator is told
each time in a message, and the fix label says how far the position is held. Steps over 5 m and
fixes more than 1 s apart are followed, not held; the simulator is never held.

## A GPS on a trailed implement (fork only)

The app **models** a trailed implement: it follows the tractor's drawbar pin and never slides sideways. On a slope a
trailed drill slides downhill, and the model cannot know. A second GPS on the implement shows where it really is.

**What it does, and does not.** With Network IO › *Implement GPS* on, the app listens on **UDP 9990**, draws the implement
where it really is (the picture follows its own GPS while the fix is RTK fixed and paired, and the receiver is drawn as an
antenna like the tractor's) and writes every fix to a file. It changes nothing else: sections, coverage and turns still use the model. Three things
more only when asked: the board's WORK input as the work switch, the tractor's line moved so the implement works on the
pass, and the sections and the painted area placed where the implement really is (all below).

**The sender.** An AiO board on the implement, on the tractor's network cable, set to *Settings › Module role ›
Implement* (renatorgr/Boards, firmware README "Implement mode"): one `$PANDA` (F9P / X20P) or `$PAOGI` (UM982, dual F9P)
per fix to UDP 9990, nothing to 9999. Anything else that sends those sentences there works too; a sentence with a wrong
checksum, or of another kind, is counted as refused. For its receiver to get RTK corrections, turn on Network IO ›
*Broadcast corrections*.

**One board only.** The sentences carry no signature (nothing in this protocol does), so the app cannot tell a board
from anything else on the tractor's network that sends them. It follows **one sender at a time**: the first it hears,
until that one is silent for 5 s. A second one (another board left in the Implement role) is not used, and Network IO
says so with its address. The same position arriving twice is taken once, and more than 50 a second are not taken.
If another program already has the port, the app says so and tries again every 5 s.

**The simulator's implement is never the board.** With the simulator the GPS source, its implement's fixes have a
receiver of their own and use no port: they neither keep a real board waiting for the 5 s above nor are taken for one
(each fix says which it is from, `HeardImplementFix.Simulated`, and only those of the GPS source in use steer). They are
written to files of their own, `SimulatorImplementGps_yyyy-MM-dd.csv`, so a day of real work holds real rows only. The
simulated front wheels reach the steering for the implement by one door, `SimulatedWheels.TryRead`
(`Services/Simulation`), which gives nothing with a receiver as the source.

**Is its data fit to use?** Four sensors on the shared data quality monitor (`ImplementGpsSensors`) look at the board as
the tractor's receiver is looked at: *Implement GPS positions* (do they arrive as they are sent), *Implement GPS
position times* (is each newer than the last), *Implement GPS position rate* (as often as the app is set up for, 10 a
second at most) and *Implement GPS sentences* (do they arrive whole). A fault is told once, is in System Data, the log
(`[Data] ...`) and a bug report. They only warn: what the steering can't use stops it by its own rules (below).

**A receiver that drops out is never passed over** (T, 27 Dec 2026). With Implement GPS on, a fifth sensor, *Implement
receiver* (`ImplementReceiverSensor`), asks whether the board's position is heard and, for a trailed implement in an open
field, followed. When it stops (silent for 2 s, not RTK fixed, no fix at the tractor's instant, the port not open) the
operator is told why, once, with the RTK lost alarm, and told again when it has been back for 3 s. A drop-out that
ends before anyone looks is told too, and so is a receiver not usable 10 s after it was meant to be. Another field or
implement letting go of the measures is not a drop-out.

**The recording never changes source by itself** (T, 27 Dec 2026). With Implement GPS on for a trailed implement and the
receiver not followed (lost, not RTK fixed, or never come up), nothing is painted and no SureTrack strips are recorded:
neither is made from the tractor or from the calculated place instead. To record
from the tractor, switch Implement GPS off.

**No work while the receiver is bad** (T, 30 Dec 2026: "we should not be allowed to continue until we either fix it or
change back to Tractor only"). `ImplementReceiverHold` (`Services/Implement`, host loop, its own 10 Hz look) switches
AutoSteer and every section off as soon as the receiver's position is not usable, by the look the sensor above judges by
(`ImplementGpsService.ReceiverLook`), and off again whenever they are switched on. For a trailed implement usable means
followed: RTK fixed, the tractor's receiver too, a fix of both at the same instant in the last second; for any other,
heard and RTK fixed in the last second. With a field open a red box over the map (`#implhold`) says what is wrong and has
*Use tractor only* (`implGps.tractorOnly`), which switches Implement GPS off and saves it. Work may go on once the position
has been used again for 3 s without a break, or with Implement GPS off; nothing comes back on by itself, and Implement GPS
is switched on again in Network IO only. The steer wizard and Free Drive are left alone (set-up, with no implement
behind). Why it is held is the last string of the Status frame. Tests: `ImplementReceiverHoldTests`,
`ImplementReceiverHoldPageTests`.
In the simulator the implement's sentence and the tractor's fix of one step carry the simulator's own clock
(`GpsData.SimulatorTimeCentiseconds`), so they are of the same instant and the implement is followed as a real one; at 10x
it is sent only with a step that is a fix (`IGpsSimulationService.IsBetweenFixes`), and an antenna not measured (0 m behind
the hitch) is simulated at the implement's axle.

**The measures** (the three antenna measures are in Tool › Hitch › *Implement GPS antenna*, with the implement's other settings, shown with Implement GPS on, in the units the app is set to (only that system is shown: one box in metres, or a feet box and an inches box) and kept in metres; the rest are in Network IO › Implement GPS). Switching Implement GPS on in Network IO shows a reminder to set the antenna measures, with a button that opens Tool › Hitch:

| Setting | What |
|---|---|
| Antenna height | The position antenna over the ground |
| Antenna right of centre | How far right of the implement's centre line it is; left is a minus. A dual's first antenna is on the right |
| Antenna behind the tool's hitch | A tow-between tool only: from the tool's hitch on the cart back to the antenna, along the tool's centre line. 0 (not measured) draws nothing |
| Invert roll | When the roll shown is to the wrong side on a slope |
| Zero roll | Press on level ground: the roll read then is "level" |
| Zero by turning round… | No level ground: opens its own card. Lift the implement, stand still and press; turn it round on the same spot (180 ± 5°, its centre line within 0.15 m across and 5 m along: the card shows the turn and the spot as you make them, green when they are taken) and press again. Each way is 10 s of roll, RTK fixed, with the dual's heading ($PAOGI) and standing still, no gap over 2 s; the zero is the mean of the two ways (the board's mounting error reads the same both ways, the ground's roll the other way round), and the message says how much the ground tilts there |

The pin and the working centre are the tool's own (Vehicle › Hitch, Tool › Hitch): a **trailing** or a **tow-between**
tool is solved; a fixed one is not.

**How the place is worked out.** Each implement fix is put beside the tractor's fix of the same receiver time (both
receivers send on the GNSS second; it waits up to 0.5 s for it, else the nearest one is used and said). The implement
is **not drawn** when that cannot be trusted: its receiver has no fix, or the tractor's fix of that instant is missing
and the nearest is more than 0.3 s away (the tractor's GPS silent). Network IO says which; the fix is still written. A trailed
implement's centre line runs through the pin, so its heading is from the antenna to the pin, once the antenna's height
through the roll and its place on the implement are taken out. Its working centre is the model's distance behind the
pin along that heading. A **tow-between** tool (a cart on the pin, the tool on the cart's rear hitch) has two joints, so
the antenna alone does not give the tool's heading: the cart's rear hitch is the place that is the cart's length (Tool ›
Hitch, the tank's hitch length) from the pin and *Antenna behind the tool's hitch* from the antenna's point on the
tool's centre line. Of the two places where those circles meet, the one nearer the model's hitch is taken; the tool's
heading is from the antenna to that hitch, the cart's from the hitch to the pin, and the working centre the tool's
distance behind its hitch. When the two lengths cannot reach (more than 0.5 m short or over, a measure wrong) nothing
is drawn (`chain_apart`); with the antenna's place not set, `antenna_not_placed`. The map draws the line from the pin
to the cart's hitch and on to the tool. Shown: that centre against the model's, across (+ right) and along, and the
heading difference.

**The file.** `<data folder>/ImplementGps/ImplementGps_yyyy-MM-dd.csv`, one row per fix, numbers with a point. It holds
what the implement's GPS sent (`impl_*`: time, fix, position, roll as sent and as used), what was worked out
(`antenna_*`, `centre_*`, `work_*`, `across_cm`, `along_cm`, `heading_diff`), the model's implement (`model_*`), the
tractor (`pin_*`, `pivot_*`, heading, speed, roll, steer angle, `xte_cm`, AutoSteer, the pass), whether the two fixes
were of the same instant (`paired`, `time_diff_s`), the measures used, so it can be worked out again with others, the
tractor's own fix (`tractor_fix`, and `tractor_rtk_hold_m`: how far its position was held when RTK was lost) and, on a
row with nothing worked out, why (`no_pose`: `no_fix`, `not_rtk`, `no_tractor_fix`, `tractor_fix_missing`, `no_plane`,
`not_trailing`, `antenna_on_pin`, `antenna_not_placed`, `chain_apart`). The implement is worked out and drawn only with
its receiver on RTK (fixed, or float drawn pale): plain GPS or DGPS is metres out, and its row says `not_rtk`. After the
WORK input come a tow-between's
measures and the cart's hitch (`tow_between`, `tank_to_hitch`, `antenna_behind_hitch`, `hitch_e`, `hitch_n`,
`tank_heading`; empty for a trailing tool), then, for the field trials of steering the tractor for the implement
(phase 10 of the plan), the working centre's distance from its own pass (`impl_xte_cm`, + right of the way driven: the
pass the tool runs on, as the cycle had it, `PassLateral.RightOf`; empty with no line), how it was steered (`impl_steer`:
`off`, `on` while the setting is on and the planner is not steering, `steering`), the planner's estimate and prediction
of the implement's error (`impl_steer_est_cm`, `impl_steer_pred_cm`), the vehicle and tool profiles (`profiles`,
`vehicle+tool`), why AutoSteer went off (`autosteer_off`, on the first row after it did) and what the operator was told
(`told`: the `[Screen]` lines since the last row, joined by ` | `), and last `tractor_checks` (`ok`, or
`old_corrections` for a tractor fix taken though its corrections are older than Max differential age). Every position heard gets a row; one that could not be written is counted, and
Network IO shows the count. It grows by about 10 MB an hour while the implement's GPS sends, and the app never deletes
these files: turn the setting off when the measuring is done, and delete the old ones by hand. A day's file stops at
512 MB (two days without a stop), and Network IO says so.

**In work or lifted: the board's WORK input.** A trailed drill does not follow the tractor the same way in work (its
wheels off the ground, the discs holding it sideways) and lifted (rolling on its wheels). A sensor on the implement,
wired to the WORK input of the implement's own board (AmpSeal pin 9; an NPN, normally open proximity sensor or a switch
to ground: the firmware README has the wiring), tells which, and the board sends it with each position as one more
field at the end of the sentence: `W1` closed to ground, `W0` open. Network IO shows it and the file has it
(`impl_work_input`: 1, 0, or empty from a board whose firmware does not send it). The board sends its sentences with
no position in them too (no antenna on a bench, the sky lost under trees): nothing is drawn or written then, and the
WORK input is read all the same, so Network IO says *Heard, with no position* with the input under it.

*Its WORK input is the work switch* (Network IO › Implement GPS, off by default) puts that input in the place of the
tractor module's work switch: **Tool › Switches › Work switch** then acts on it (on or off, *Active low (closed)* or
*Active high (open)*, the Auto or the manual sections), so the sections go on when the implement goes into work and off
when it is lifted. While it is on, the tractor module's own work switch is not used. As with any work switch, the app
acts when the input **changes**: the section buttons stay the operator's in between. An input that is not known is
never "in work": with the board silent for 2 s (its power, its cable) or a firmware that does not send the input, it
reads as lifted, the sections go off, and the operator is told once; they come back on when the board is heard in work
again, or by hand. The implement's receiver losing its position is not the board silent: its sentences still come,
and the sections stay with the input (they are placed by the tractor's GPS, not the implement's). Like the tractor
module's switch, it is taken from the network as it comes: with the option on, whatever sends its sentences to UDP
9990 first can switch the sections.

**Checking the measures.** With the implement on flat ground and driven straight both ways, Network IO should read
about 0 across; a constant reading there is a measure to put right (*Antenna right of centre*, *Zero roll*, Tool ›
Offset), not a slope.

**Sections and painting where it really is.** With Implement GPS on (no setting of its own since 17 Dec 2026) the app switches the sections and paints the area where the implement's own GPS puts it, not where the model
puts it: the model's working line turned about the drawbar pin by the angle between the real implement and the model.
It follows the implement's GPS only while both receivers are RTK fixed at the same instant, whatever the angle to the
model; without that for 1 s it goes back to the model's place. Both changes are at once: no limit against the model and
no gentle move (17 Dec 2026), so a step shows in the painted area where a receiver gains or loses RTK.
The safety stops that switch AutoSteer off near a hard fence or a hard obstacle (the look-ahead of the fence guard and the
obstacle guard) look at the implement where its GPS puts it while it is followed, and at the model's place otherwise.
The steering, the U-turns, the fence watch during a turn, the end-of-pass stop and the line are not moved. Network IO says whether the sections follow
the implement's GPS and how far right or left of the model that puts them (the tool's side offset counted). Check the measures first, as for the line
above: a wrong *Antenna right of centre* or roll zero moves the painted area by as much.

A day's file begun by a build with other columns is left as it is: the rows go to `ImplementGps_yyyy-MM-dd_2.csv`.

## The ground ahead (fork only)

Phase 3 of the passive implement steering plan
([Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md](../Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md)). With a field open,
`TerrainSurfaceService` (`Services/Fields`) logs the ground the tractor drives on, makes a map of it and keeps the
tractor's track. The steering for the implement reads the map (*The map preview*, below); the page shows none of it.

- **What is logged.** A point every 0.61 m (2 feet) driven, RTK fixed only, from the tractor's receiver only: the
  ground under the tractor's antenna, taken down the tractor's own up axis through its roll and pitch by the antenna
  height, with the heading, roll and pitch there. It goes into the field's `elevation.bin`
  ([FIELD_FILE_FORMATS.md](FIELD_FILE_FORMATS.md)) every 10 s, and as the field closes or the app stops. *Elevation Log*
  (File / Application Menu) is **on by default**; off, no new ground is written. *Export Elevation* there saves the
  field's points as a spreadsheet file (`GET /elevation.csv`).
- **The same spot** (`GroundRepair`, `Models/ImplementSteer`). A new point more than 0.254 m (10 inches) from every old
  one is added. Nearer than that and about the same, the old one stays and the new one is left out, so a field driven on
  the same lines for years stays as small as after its first time. Nearer and a lot different, the old one goes once
  four new points in a row show the same change: one or two alone are a bad reading. Points are compared by the height
  the old one gives at the new one's own place, carried there by the slopes read at both, so the bank between two passes
  5 feet apart on a terrace is not a change. The old points round a change go with it, each only if it is off the same
  way itself. RTK heights move a few centimetres from day to day: the most common difference between today's points and
  the older ones is taken as the day's shift and taken off first.
- **The map** (`GroundBlend`, `TerrainSurfaceBuilder`): the likeliest smooth ground through the heights and the slopes
  read on them. Between two level passes at one height it is level; a dip between them is drawn only where their tilts
  say there is one. Every place has its own certainty: near a pass it is sure, between passes far apart it is an
  estimate, and the steering relies on it less there. It is worked out on a worker thread within 100 m of the tractor,
  the nearest first, and moved on with it; what is further away is let go. The points themselves stay in memory (20
  bytes each).
- **The tractor's track**: its last 50 m (or twice the antenna-to-antenna distance) with roll and pitch. An
  implement antenna with no roll sensor borrows the roll the tractor had where the implement is now, read at
  the implement's heading. Where the ground's twist changes between the two (a terrace ridge) the borrowed
  roll is wrong by what the tractor saw change; the error it puts on the implement is the antenna height times
  its sine (2.2 m and 7°: 27 cm).
- **A live check of the map**: where the IMU and the map differ by more than 2° for 3 s at walking pace or
  faster, the ground within 3 m of where it happened is taken out of the map. A `[Terrain]` line in the log says where.
- **A tractor whose roll is set up wrong changes nothing** (`MapHealing`, `Models/ImplementSteer`). Ground regraded since
  it was logged and a roll set up wrong look the same to the live check, so points whose roll and pitch disagree with the
  map wait until the tractor's own readings are proved on this job: they agreed with the map over 100 m of ground sloping
  1.5° or more across the tractor, or the RTK heights of today's own driving (places 3 to 20 m apart, 30 pairs) rise by
  what the roll and pitch say, on passes side by side or where passes far apart cross a headland pass, the roll reading
  to neither side by more than 1°. Meanwhile such a point counts for its height alone, and only where the tractor stands
  about level. A roll the wrong way round or its zero 2.5° out is never proved.
- **The simulator's ground stays out of the field's file.** Its fixes (`GpsCycleResult.Simulated`) make their map in
  memory only: nothing driven in the simulator is logged or puts the field's ground right, and when it is switched on or
  off the map is loaded again from the file. Points the simulator wrote before 23 Dec 2026 can't be told from real ones:
  a field driven in it then may need its `elevation.bin` deleted once.

A field's older `elevation.csv` (AgOpenGPS's `Elevation.txt` too, imported as it) is taken into `elevation.bin` once, as
the field opens, and kept zipped as `elevation-original.csv.gz`. On a slow host nothing is switched off: a build step over
2 s is written in the log. The values are tuned on the slide simulator only, until real logs check them
(`Simulators/AgOpenWeb.SlideSimulator/README.md`). Tests: `TerrainSurfaceTests`, `MapHealingTests` (Models),
`TerrainSurfaceServiceTests`, `GroundFileTests`.

## The estimator (fork only)

Phase 4 of the passive implement steering plan
([Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md](../Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md)): where the implement is
now and where it will be in a second, from the two receivers alone (no hitch sensor). It is the maths only, in
`Models/ImplementSteer`, with no service, setting or screen yet: it is wired into the GPS cycle in phase 8, after
the controller that uses it (phases 5 to 7). **It steers nothing.**

- **The chain** (`ChainModel`): the tractor's rear axle and heading, and each trailed body's heading (a trailed
  implement one, a tow-between two: tank, then tool), as the kinematic chain with slip angles (Cariou et al.
  2010). A mounted implement moves with the tractor. Each body's slip is physics from the ground and the motion
  (`SlipCoefficients`: the cross slope, the pull in a curve, the push downhill, the body's own turn) plus a live
  bias the filter learns. In a curve the body behind pulls the hitch at an angle; on the level that is in the curve's
  own numbers, but on a grade it changes: going downhill the load behind pulls less, or pushes, and the axle ahead of it
  slides less into the bend, uphill more (`SlipCoefficients.PullGrade`, by the angle at the hitch, not the curve of the
  path). Only a tow-between counts it (`ChainSlips.For`): one body behind the tractor pulls it far less, and counted it
  steered no better. The tractor also has a curve bias: on a side hill its wheels hold a straight line turned a little
  uphill.
- **The filter** (`ChainEstimator`): an extended Kalman filter run on every fix of either receiver, timed by the
  receivers' own clocks, its Jacobians taken on the chain model itself. It reads the tractor's antenna (its lean
  taken out through roll and pitch), heading and yaw rate, and the implement's antenna (its lean taken out through
  its roll; with no roll sensor, the tractor's roll) and the implement board's heading when it sends one (with a
  slowly drifting offset, so an IMU heading that wanders off north still helps). Faster fixes are each trusted
  less, so 50 Hz is not over-trusted. An implement fix missing 0.3 s is a lost implement (`ImplementLost`); one
  missing fix is bridged by the model.
- **The steering slip η** (`SteeringSlipEstimator`): the yaw rate against what the wheel angle sensor says (never
  the angle asked), the wheels' yaw taken late by the tyres' relaxation length (0.6 m of travel), so a turn being
  steered into or out of reads as a steady one and a tractor that is steered all the time (the planner's, below) is
  read too; a regression over 1.5 s with the tractor turning at 1.5°/s or more; held on straights. It first read
  only with the wheels held still for 1.5 s, and on the sandy strip under the planner it never read (phase 5).
  While the implement is not steered on its line (a U-turn, a turn by hand, the way onto a line and the 30 m after it) η is
  read with more care (23 Dec 2026). The 1 it starts from counts for a little there (`FirstWeight`), for less with every
  reading and for nothing after a second or two of a slow turn (`FirstGoneAfter`: kept, it left η 6.6 % off in sand): from
  half a second of a slow turn as it came onto its pass a tractor read 1.13 where it was 1.0, and wove its drill 7 cm off a
  straight on 1 of 48 fields. A turn that pushes the tractor sideways at over 0.7 m/s² is not read (`MaxSideAcceleration`),
  nor one while it is steered into or out of (`TransitionShare`, a tenth): in a headland turn at 14 km/h the tyres give way on
  firm ground too (0.77), and held on the pass after it the wheels were asked a quarter too much as the drill came onto it.
  On its line (`OnLine`) none of that holds: a curve is read however hard it is driven, a reading taken while the wheels move
  counting less (`HalfAtShareOnLine`). Read there with the same care, a 25 m S-curve at 12 mph had the tow-between seeder's
  worst moments 21 cm off where they had been 16, and a 40 m terrace curve 10 where they had been 7.6.
- **The prediction** (`ChainPredictor`): the chain run on through the model with the angles that will be asked,
  the wheels following them as the vehicle's calibrated steering does (speed, lag, dead time).

The gate (`EstimatorGateTests`, the slide simulator): the implement predicted 1 s ahead within 3 cm on straights
(the path straight from 30 m behind the tractor to 20 m ahead), five runs pooled, on flat ground, an 8° side hill,
a slope that changes sides, a terrace curve in sand and a sandy strip, with a 3-point tool, a drawbar planter and a
tow-between seeder, at 6, 10 and 12 mph and 10, 20 and 50 Hz; and η within 5 % in sand (4.8 % at worst since it
reads moving wheels, 3 % before). A machine with no wheel
angle sensor, no implement roll sensor or no implement heading still holds 3 cm. Known limits: the tow-between's
tool just after a curve in sand at 12 mph (the stretch 15 to 30 m past it) is 4 to 5 cm off; and an implement
antenna height typed wrong puts the implement off by its lean (typed 0 with 2 m: 0.3 m on an 8° hill), which the
filter cannot see: a setup check must (phase 8). Every value (slip coefficients, noises) is simulator-only until
real logs check it. Cost: about 25 µs a fix on a PC for the estimate and a 1 s prediction, nothing allocated
(`ChainEstimatorTests`; the timing: `dotnet test Tests/AgOpenWeb.Models.Tests/ -c Release --filter
FullyQualifiedName~ChainEstimatorTests.Timing`).

## The planner on lines (fork only)

Phase 5 of the passive implement steering plan
([Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md](../Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md)): the tractor steered so the
implement's working centre stays on the line, on slopes, curves and loose ground, by planning the tractor's path
from what the estimator (above) says. Like the estimator it is the maths only, in `Models/ImplementSteer`, with no
service, setting or screen: the GPS cycle runs it (phase 8), off by default.

- **What is planned** (`ImplementLinePlanner`, `LinePlan`): the tractor's path, as its offset to the right of the
  line at 8 knots from the look-ahead on, over a horizon of 3 to 6 s (25 m of travel). The operator's own Pure
  Pursuit follows that path, so what the operator tuned is what steers. A plan is made at any speed forward,
  standing too (T, 8 Dec 2026: no fall back to plain line guidance); none reversing, with the line too short, or two
  solves failed running, and then Pure Pursuit follows the line itself. The plan is made on the estimator's pose and
  Pure Pursuit steers from the tractor's own fix, so the plan is moved by the fix's error from the estimate before it
  is followed (`ImplementLinePlanner.FollowerShift`): the receiver's noise is not corrected twice. There is no limit on how far the path may be off
  the line (T, 7 Dec 2026: the app has none).
- **How** (Gauss-Newton with a Levenberg damping, at most 4 steps, warm-started from the last plan): each try is
  the chain model (phase 4) run forward 0.05 s at a time with the wheels as the Steer Wizard measured them (dead
  time, lag, rate) and a model of the app's Pure Pursuit on the path (`PurePursuitModel`, the same look-ahead as
  `GoalLookAheadDistance` through `PurePursuitTuning`), the implement on the ground the tractor read: its roll from
  the tractor's track (`LinePreview.TakeRollFrom`). The cost: the implement off the line (most of it), the tractor
  off the line, the wheels' rate, a joint near its stop, the implement and both headings at the horizon's end, and
  the path's offset, bend and change from the last plan (`PlannerWeights`, every one simulator-only). The wheels it
  starts from are the steering's own answer to the angles asked, pulled a tenth of the way to the wheel angle sensor
  at each fix (`PlannerMachine.WheelTrust`): the sensor's tenth of a degree of noise turned the plan at every fix.
- **The slips it plans with** (`PlannedSlipBiases`, `BiasDamping`, simulator-only values): the estimator's live slip
  biases, each a mean over 20 s, and each taken only as far as it stands out of what its estimate does on its own.
  On level, straight ground the receivers' wander is read as small slips (a tow-between's tank and implement trade a
  few thousandths of a radian against each other, their net next to nothing); planned with, they made the implement
  weave and the planner was worse than the tractor steered alone on a flat straight (T, 7 Dec 2026: unacceptable).
  The curve and the rear slip are each taken by how far they stand out of their own quick noise (twice it, and at
  least 0.0005 1/m and 0.001 rad); the trailed bodies' biases together by how far they move the working point where
  it settles behind a straight on level ground (3 cm), unless a bend ahead (1/100 m) or a slope (2°) shows them,
  where they hold the implement on the line however small; a single trailed body's also by its own noise. Over every
  course the implement's error is 10 % lower than with the biases as estimated, and flat is better than tractor-only.
- **Planned for a machine that is not quite as assumed** (phase 5b, 8 Dec 2026; `PlannerMachine.RobustShare`): every
  try is rolled out three times, with the slips, the steering's speed and its lateness as assumed, 40 % softer and
  slower, and 40 % stiffer and quicker, and the plan is the best over the three. The steering is the one the Steer
  Wizard measures on the machine. Where no slope or bend shows a slip the plan is handed back to the line
  (`BiasDamping.LevelHandsBack`, `ShownDeadZone`): on level ground the tractor is steered as tractor-only steers it. A
  mounted implement's slips are smoothed over 5 s where they show (`MountedShownSeconds`), and every slip over 2.5 s on
  a slope with the line ahead straight (`SlopeSeconds`: the soil's grip wanders along a side hill). A fix that reaches the
  steering late is carried forward to now by its age with the commands sent since, before the plan is made.
- **What it costs**: three times phase 5's: p99 7360 steps of the chain model a solve (budget 8000; 2560 before the
  three rollouts), about 5 ms on the cloud's PC, nothing allocated (`ImplementLinePlannerTests`). The wall-clock check
  (`A_solve_takes_under_10_ms`) is run on the device the app runs on.

The gate (`ImplementLineGateTests`, the slide simulator; the planner reads only the simulated receivers, IMU and
wheel angle sensor): against tractor-only guidance (the same Pure Pursuit on the line) on an 8° side hill, the
terrace curve, an S-curve, a slope that changes sides, the sandy strip and the SW Iowa terraces' contour pass, with
the 3-point tool, the drawbar planter and the tow-between seeder, at 6, 10 and 12 mph and 10, 20 and 50 Hz, the
implement's error is lower in every one of the 162 runs, mean and 95th percentile: the 95th percentile is 0.22 to
0.23 of tractor-only's (geometric mean). Both receivers take their corrections from one source (T, 8 Dec 2026: the
only set-up supported), so the simulated receivers' wander is mostly common (8 mm, 3 mm of it each receiver's own)
and moves both runs alike. On level ground (a flat straight with no slip, and a flat field's straight with a small
wandering side pull) the planner is never worse than tractor-only: every implement at 6 and 12 mph and 10, 20 and
50 Hz, mean and 95th percentile both lower, 16 seeds pooled (a run's difference there is a millimetre or two, under
the receivers' wander): 0.87 to 1.00 of tractor-only's mean at 10 Hz.

Phase 5b (`HardeningGateTests`, nightly by hand: `slide-hardening.yml`): a second simulated world written apart from the
planner's equations (tyres that saturate, mass and yaw inertia, load transfer, hitch and steering play, ruts), the
machine's physics 40 % softer or 30 % stiffer than the planner assumes, the steering measured 15 % wrong, fixes 50 ms
late with 30 ms of jitter: every course and implement at 12 mph, 4 seeds paired, the planner never worse than
tractor-only (mean and 95th percentile); 0.26 to 0.35 of its mean (geometric mean). A run where tractor-only itself
slides off past 3 m (the tractor's grip gone) is listed, not judged. The simulator README's *Phase 5b* has the targets
met and missed.

## The map preview (fork only)

Phase 6 of the passive implement steering plan: the planner (above) reads the ground ahead from the field's terrain
map (*The ground ahead*), not only from the tractor's track and what it feels now. Phase 5 runs the chain model ahead
with the tractor's roll and pitch held as they are; with the map the planner sees a terrace nose, a cove or a slope
that changes sides before the tractor gets there. Like the planner it is the maths only, in `Models/ImplementSteer`,
run by the GPS cycle (phase 8). Without a map, or with no trust in it, the planner is
phase 5's to the bit (`Solve`'s `mapTrust` 0).

- **What is read** (`LinePreview.TakeGroundFrom`, `GroundAt`): the map's slope (east and north) at every half metre of
  the line ahead, and how much it counts there: less across a wide gap between two passes, where the map is an estimate
  (`TerrainSurface.TrySlope`), and the planner blends back to the ground held by as much. In each step of a rollout the tractor's roll and pitch are the map's half a wheelbase ahead of the
  pivot, at the heading the rollout has there; the implement's roll is the tractor's track first (where the tractor
  drove), then the map, then held; a tow-between's tank reads its own place (`ChainState.TankRollShift`: it was the mean
  of the tractor's and the implement's). A slope the map shows ahead counts as a slope under the tractor for the slips
  planned with (`PlannedSlipBiases.Apply`'s `slopeAheadDeg`). The pitch ahead is used where it changes the steering, in
  a curve on a grade (*The chain*, above): a nose dive into a bend is steered for before the tractor is in it. All three of the robust plan's machines read it alike.
- **The map put right by what the tractor feels**: the difference between what the IMU reads now and what the map says
  under the tractor, as a slope on the ground (east and north, not roll and pitch), is added to the map everywhere
  ahead (`PlannerMachine.MapAnchorMetres`, all the way by definition). A map tilted as a whole (its survey, its datum,
  another year's tillage) is then right ahead whichever way the line turns: with a map tilted 3°, the slope that
  changes sides and the two terraced fields went from 22 % worse than phase 5 on their mean (the difference taken as
  roll and pitch, faded over 15 m) to 4 % better.
- **How far it is trusted** (`MapPreviewTrust`, every value simulator-only): the same difference, measured fix by fix
  under the tractor over the last 20 m of travel. None until 10 m are checked; full while its spread is at most 0.6°,
  none from 1.2°, none while it is over 3° (a map that far off is not this ground). The planner blends from the ground
  held to the map's by the trust. Another field's map is never trusted; a map set up 15 m off is trusted about two
  thirds of the time and is still 3 % better than phase 5 on the whole.
- **Dropped at once** (`MapPreviewTrust.Stopped`; T, 22 Dec 2026: "the tractor can be used to tell if the map is bad.
  And the instant that as soon as it tells it it's bad, it begins to stop using it"). Averaged over 20 m the trust went on
  into ground changed since the map was logged. So the difference is also followed over the last 1.5 m, and where that
  leaves what it was by more than 1.0° nothing more of the map is used from that fix on, until the two have agreed as
  before for 5 m running: past the changed stretch the map is right again. Parted for 300 m, the new difference is taken
  as the map's own and judged afresh. It asks nothing of any other pass: fields of terraces are driven a pass here and a
  pass there, and the map is used from the first one. Nor is the map used where it has no slope under the tractor
  itself: it is lined up with the roll felt there, and without that a map tilted as a whole went in with its whole tilt. A
  place where the ground is not known well enough to be used is still checked by the slope logged nearest there
  (`TerrainSurface.TryCheckSlope`). What it costs: a changed stretch ahead can't be known before the tractor
  is on it, so the plan coming to one is made for what the map promised, for a few metres, until the stretch is repaired.
  T took that (the same day): "If a bad map makes the steering worse for a short period, that's ok, because most of the
  time we should be dealing with good maps".

The gate (`MapPreviewGateTests`, category `MapPreview`, run by `slide-hardening.yml`, about an hour; the planner reads
only the simulated receivers, IMU, wheel angle sensor and a map logged as the elevation log logs it: passes 3 m apart,
four seasons' tillage, a receiver's noise): on a terraced field whose hillside steepens and eases along the contour
(`Courses.IowaTerracesCoves`, coves and spurs, 6 to 12°), the map preview beats phase 5 on both simulated worlds, every
implement at 6 and 12 mph, 4 seeds pooled: 0.89 and 0.94 of phase 5's mean, 0.97 and 0.91 of its 95th percentile
(with phase 5b's quicker slope smoothing, which made phase 5 itself better there; before it 0.90 / 0.94 and 0.95 / 0.92).
The tow-between at 6 mph is 7 to 9 mm worse than phase 5 at its 95th percentile there, its mean no worse (T accepted it,
9 Dec 2026).
On every course (level ground on 16 seeds) it is never worse than tractor-only, and against phase 5 a case may be
at most 2.5 mm worse on its mean and 1 cm on its 95th percentile (T, 8 Dec 2026: "If we lose a couple mm on an easy
scenario, but gain a cm or two on a more difficult scenario that's ok"). The tow-between at 6 mph where the slope changes sides, on the
first world, uses it: 1.1 mm worse on its mean and 4 mm on its 95th percentile (2.4 and 6 mm before phase 5b's quicker
slope smoothing; the slips learnt on one side of the hill planned with across the change, as the plan now sees it
coming). The SW Iowa terraces' contour pass gains only 1 to 3 %: its roll hardly changes along the pass, and its
error is the sandy strip, which no map of slopes shows (phase 7). Wrong maps (`With_a_wrong_map_the_preview_is_no_worse`):
on the side hill, the terrace curve, the slope that changes sides and both terraced fields, never worse than
tractor-only; against phase 5 (mean / 95th percentile, geometric mean, every pass the first over that ground, 22 Dec
2026) set up 15 m off 0.97 / 0.96, tilted 3° as a whole 0.95 / 0.95, another field's 1.00 / 1.00 (never trusted).
Regraded over 200 m since it was logged: levelled 0.99 / 1.00, tilted 5° across one way 0.99 / 1.00 and 5° the other way 0.99 / 1.01, the
worst case 1.3 cm at its 95th percentile (the drawbar planter on the terraces at 12 mph: 15.8 to 17.1 cm, tractor-only
39.8); levelled, it was 1.05 / 1.12 before the map was dropped at once.

## Learning on the job (fork only)

Phase 7 of the passive implement steering plan: the planner learns the ground as the tractor works it. Maths only, in
`Models/ImplementSteer`, run by the GPS cycle (phase 8).

- **The ground's memory** (`GroundLearning`, `SlipMemory`): every fix the tractor's rear axle's slip is read over the
  last second (`TractorSlipReader`: its travel against its heading, from its own fixes), less what physics gives and
  less its slow part (a 30 s mean: a side pull, a bias of the model), and kept where it was as a push on the field (1 m
  cells; read by a pass the other way with its own right, so a push downhill stays downhill). Readings are taken only
  with a good fix, the wheels off their lock, forward above 0.5 m/s and not in the first second of a turn. Soil changes:
  a reading's weight halves every 6 hours and it is not read after 20 (T, 8 Dec 2026: "It could rain overnight, and the
  next day conditions would be completely different"; one setting, `SlipMemory.HalfLifeHours`, to give it more weight
  if field testing shows it pays). The estimator and the planner's rollouts get the push under each trailed body (the
  implement, a tow-between's tank); ahead of the tractor only from earlier passes (cells first read 15 s ago or more).
  It is learned from what the tractor felt, never from the line or a map: a tractor steering badly still slid as it slid.
- **How much the implement feels it** (`MemoryGainLearner`): a gain per tractor and implement, on the soft spots' memory
  (below) from 2.5. Every half second the estimator's state is kept, and 2 s later seven gains (0 to 3) are replayed
  from it along the tractor's actual path and scored against where the estimator, with the implement's GPS, puts the
  working point. A gain replaces the one in use only after beating it by 10 % for 30 s of replays (simulator-only
  values). `MemoryGainState` is what phase 8 keeps with the pair; one learned on the whole memory, before the soft
  spots, is not taken as theirs (`OnSoftSpots`).
- **Soft spots** (`SoftSpots`, 23 Dec 2026): the gain started from 0 on the whole of the ground's memory, and takes some
  30 s of replays to learn, so the first sandy strip on a side hill was crossed with nothing told of it. Now a slide
  clearly past the ground's own (0.3° counts as nothing, from 0.5° on it counts whole), downhill, on a path nearly
  straight, read over 2.7 m of travel, is kept in a memory of its own and given to the trailed bodies with the gain
  above, less where the line ahead bends. For 20 m past the last such reading the tractor's rear bias also walks 5 times
  as fast in the estimator and the plan smooths its biases over 0.3 s. A tractor swinging across its line reads a strong
  slide downhill and then one uphill, and quick biases would feed the swing (a tow-between seeder at 6 mph: 11 to 18 cm
  off), so after a strong reading uphill the biases are followed as everywhere else for 30 m, 60 m once it has swung
  three times. Over 6 mph such a reading must last (1.4 m of travel at 12 mph): there a single one is as often noise, and
  one just before the strip kept the biases slow all across it. On a path planned for the tractor (a U-turn, the way onto a pass) and while the implement settles after
  it, none of this is read or used: there the drill came onto its pass worse than tractor-only (25 cm against 16).
  Simulator-only values. Off, the whole memory with a gain from 0, as before: `GroundLearning.UsesSoftSpots`.
- **The trust gate**: what the memory adds to a body's slip is held to 3° (`ChainModel.MaxMemorySlip`); a gain is only
  replaced by one that beats it; mounted implements learn nothing yet.

The gate (`LearningGateTests`, category `Learning`, run by `slide-hardening.yml`): on the SW Iowa terraces with their
sandy strip, three passes in a row at 12 mph, the gain carried over, the learning beats the whole memory with its gain
set to the truth at the 95th percentile on passes 2 and 3 (drawbar planter 20.7 cm without learning, 14.6 with the
truth, 9.9 learned; tow-between 23.8, 15.0 and 10.8; before the soft spots 17.3 and 16.5 learned); a tractor whose
steering is twice as slow as the planner is told learns the same gain within 0.5; never worse than tractor-only.

With the soft spots, on the SW Iowa terraces' contour pass, the first time over that ground (mean / 95th percentile,
cm, two receiver seeds; tractor-only 16.7 / 39.8 for the planter at 12 mph; 23 Dec 2026):

| Implement, speed | Before | With the soft spots |
|---|---|---|
| 16-row drawbar planter, 12 mph | 3.2 / 16.0 | 2.2 / 8.6 |
| the same, 10 mph | 2.8 / 14.6 | 1.9 / 7.2 |
| the same, 6 mph | 2.3 / 9.1 | 1.8 / 6.6 |
| the same, 12 mph, the second physics | 5.8 / 26.6 | 3.6 / 13.5 |
| tow-between air seeder, 12 mph | 4.4 / 19.2 | 2.8 / 10.1 |
| the same, 12 mph, the second physics | 7.2 / 28.6 | 4.2 / 15.4 |

Over the 126 hill cases and the level ground the mean of the 95th percentiles went from 8.9 to 8.2 cm, none worse than
tractor-only. The largest loss is on plain 8° side hills at 10 mph, where there is no soft ground (12 seeds): the
tow-between 2.2 to 3.2 cm at the 95th percentile (tractor-only 43), the 3-point cultivator 2.2 to 2.8 (12).

## The stronger learning (fork only)

Phase 11 of the passive implement steering plan: a second model, learned in the background, used only where it makes
the implement steer better than phase 7's linear model. `Models/ImplementSteer` (`SparseGp`, `LearnedSlip`,
`SlipFeatures`), trained by `ImplementModelTrainer` (`Services/Implement`).

- **What it learns from**: phase 7's replays (`MemoryGainLearner`, every half second, 2 s along the tractor's actual
  path). For each it keeps the working point's miss with the linear model, how much a little more slip in each quarter
  of the replay moves that miss, and the conditions at the start and in each quarter: the implement's cross slope, the
  grade, the pull in a curve (v² κ), the curve, the speed and η. The joint angle is left out on purpose: in loose ground
  it is the slide's own result.
- **The model** (`SparseGp`): a sparse Gaussian process (48 points at most, squared-exponential kernel), fitted so that
  its change from the conditions now to the conditions ahead, added to the implement's live bias, takes the misses
  away; its length, noise and signal are chosen on the newest quarter of the replays held back. Trained after a minute
  of replays, then every two minutes on the last 4000 (about half an hour), on a thread of its own below normal
  priority; with no pattern left it gives no model. Far from what it was trained on it is not sure and changes
  nothing; it never moves a slip by more than the trust gate's 3°. The planner reads it 2.5 s of travel ahead
  (`LinePreview.TakeLearnedFrom`), what it was trained over, with the roll and the pitch the ground has there: the
  tractor's own reading now and, as far as the map is trusted, the change the map shows from here to there (T, 23 Dec
  2026; the pitch now was used for the whole way ahead).
- **Adopted only when better**, twice over (`LearnedSlip`). Every model is scored on the replays against the linear
  model in each part of the field (straight or curve, level or side hill). Beating it by 10 % for a minute of replays in
  a part earns a **trial** there: the model steers one whole bend (or straight) and not another, in the order off, on,
  on, off, on, off, off, on (with two bends to a pass, turn about would give one bend always to the model; a stay over
  30 s is several turns), coming in and going out over 2 s, and the implement's distance from its line is measured in
  each, over 0.3 m (a pass being joined) left out. So the same places are compared: turns of 10 s, as it was until
  22 Dec 2026, compared one half of a bend with the other, the implement is furthest off where a bend starts and ends,
  and a model that steered 2 cm better lost every trial. After as many turns with it as without, 4 at least: with it
  10 % closer (mean squares) over a minute each way, or 1.3 times closer after 20 s, it is used there; otherwise not, nor
  as soon as it takes the implement both twice as far off as usual there without it and a fifth further than it ever
  was (0.5 s). A part where a trial was lost is tried again only for a model forecasting far better (0.6 of the linear
  model's score), and never after two lost. In use, it stops being used in a part as soon as it
  stops beating the linear model there for 10 s of replays. A newer model replaces the one in use only after beating
  it by 5 % for two minutes of replays (by 40 % while the one in use has won a trial: it is proved on the line, the
  newer one only on its forecasts), and then has its own trials. Why the trial: on the slide simulator a model
  whose 2 s forecasts were twice as good as the linear model's steered worse on the S-curve, as often as it steered
  better elsewhere.
- **Kept per vehicle and tool pair** with phase 7's state (`MemoryGainState.Slip`: the model, where it is used, its
  scores, the trials lost), in `<data folder>/ImplementSteer/<vehicle>+<tool>.json`.

The gate (`StrongerLearningGateTests`, category `StrongerLearning`, run by `slide-hardening.yml`): each of 16 cases (the
first world and the second with the machine 40 % off, S-curve, terrace curve, sandy strip, side hill, the drawbar
planter and the tow-between) driven 30 times at 12 mph: never worse than tractor-only on any pass; over the last 15
passes no case worse than phase 7 by more than 5 mm at the 95th percentile (the worst, the tow-between on the terrace
curve, 12.66 to 12.76 cm and 8.69 to 8.79 cm, the trials' cost), and the drawbar planter on the second world's terrace
curve 10.90 to 7.50 cm, its mean 5.11 to 4.23 cm (22 Dec 2026, with the trials by whole bends). All its values are Simulator-only until real logs (phase 10) check them.

## Steering the tractor for the implement (fork only)

Phase 8 of the passive implement steering plan: what phases 3 to 7 built now steers the tractor, on lines. Network IO ›
Implement GPS › *Steer the tractor for the implement* (`Connections.ImplementSteerEnabled`, `implementSteer.set|1|0`, in
AppSettings, **off by default**). On, with AutoSteer on an AB line or a curve, going forward, the tractor's wheel angle is
the planner's (the implement's working point held on its pass) instead of Pure Pursuit's for the tractor. The
contour pass and a recorded path are steered for the implement too; U-turns, the way onto a pass and the S beside a fence
keep the app's own steering (below, *U-turns and ways onto a pass*).

- **One core, the simulator's.** `ImplementSteerCore` (`Models/ImplementSteer`) is the estimator, the planner, the map
  preview, the ground's memory and the follower the slide simulator's gates passed; the simulator's steerers are thin
  wrappers round it now, and its gates give the same numbers to the last digit. The GPS cycle runs it in
  `ImplementSteerStep` (`Services/Pipeline/Cycle`), given what it needs of a cycle as one `ImplementSteerInput`,
  before the guidance step; `GuidanceStep` takes its wheel angle for
  the line (`IImplementLineSteering.TrySteer`). The line steered is the pass as the cycle has it (offset, nudged, bent
  round Go around obstacles), read round the tractor by `LineWindow`.
- **The machine is the operator's profiles** (`ProfileChain`): the wheelbase, the antenna, the drawbar pin, the
  implement's hitch lengths (a tow-between's cart too), a mounted implement's place, Network IO's implement antenna,
  Max Steer Angle, the wheels' speed (Tune steering's, 15°/s when not measured) and its reaction (Tune steering's
  `reactionS`, at most 0.4 s), Pure Pursuit's look-ahead settings. A measure it needs and does not have is a reason, said
  on the card; nothing is guessed. **Pure Pursuit only**: with Stanley chosen it does not steer (the card says so).
- **Switching it on is refused** (a toast) with AutoSteer on (either way: the steering never changes under the tractor),
  with a measure missing, without a tractor fix in the last 2 s, without the tractor's roll (a dual antenna or an IMU)
  or without RTK fixed (`ImplementSteerService.Set`). Before it goes on the page says what borrowed roll costs (an
  implement with no roll sensor of its own) and reminds that the elevation log feeds the map preview.
- **Switching Implement GPS off switches this off too** (`ImplementSteerService.Tick`, the 5 Hz look): the box is
  unticked, the cycle is not asked to steer for the implement and nothing is told. With AutoSteer on it waits: the
  cycle takes AutoSteer off with its alarm, and the box is unticked at the next look. Switching Implement GPS on again
  does not tick it back.
- **Every stop takes AutoSteer off**, with the alarm, a toast in words and an `[Implement steer]` block of the last 10 s
  in the log (`SteerSupervisor`, `SteerStops`): the implement's fix lost, the implement or the tractor no longer RTK
  fixed, the tractor's roll lost, a roll sensor on the implement gone silent (never swapped for borrowed roll), the
  planner failing twice running, and the wheels not following the angle asked for 2 s (`WheelFollowWatch`: a steering
  fault; judged by how much further from the angle asked they are than wheels of the speed set would be, so wheels quicker
  than that are never a fault). It never falls back to plain line guidance by itself. Each stop is triggered in `ImplementSteerStepTests`.
  **No stop for the implement's distance off its line** (T, 11 Dec 2026): the original program never takes AutoSteer
  off for how far the tractor or the implement is from the line, and a stop for an error that kept growing took it off
  round ordinary bends; the operator watches the distance, and the wheels' own runaway check (`SteerRunawayDetector`)
  still runs.
- **The frame it works in** is the receivers' own: the tractor's fix less the Offset Fix and the RTK hold, so both
  receivers are compared as they were measured. Their times are the receivers' centiseconds when both sentences carry
  them (across midnight too), else the motion clock (the simulator).
- **What a pair learned is kept** (T's note on phase 8): the ground's memory gain (`MemoryGainState`) of each vehicle and
  tool profile pair in `<data folder>/ImplementSteer/<vehicle>+<tool>.json` (each name with `%XX` for a character a file
  can't hold, `%` and `+`), saved every 30 s and at the stop, read back when the pair is used again
  (`ImplementSteerService`, host loop, its own 5 Hz timer). With the simulator as the GPS source the pair learns into
  a file of its own, `<vehicle>+<tool>+simulator.json` (`ImplementSteerService.SimulatorPairName`; no profile name can
  make it, a `+` in a name being `%2B`): the simulated implement slides as the model says, so its lessons are not the
  machine's and never reach the field, and the simulator does not start from the field's (T, 12 Dec 2026).
- **The screen**: the card's line under the switch (steering, settled, map and learning in use, borrowed roll, the
  error now and the one the plan expects, the planner's time) from the Status frame's last field (`ImplementSteerDto`),
  and the working point's predicted path drawn on the map in cyan (`implementSteerPathSk` in `js/map-layers.js`).
  Under the light bar's readout (which stays the tractor's real distance from the line, off it on purpose where the
  implement needs it) the implement's own distance, and beside it its average in the tractor's "avg" yellow
  (`ImplementSteerView.AverageErrorM`: averaged by `ImplementSteerStep` on every fix as the light bar's avg, 98 % of the
  last and 2 % of this fix's, on a line only, not on a planned path; the Status frame's last f32, read only when there).

**AgOpenGPS's elevation files** (T, 9 Dec 2026: "make sure that elevation files logged with AgOpenGPS aren't causing us
any issues accuracy-wise"). AgOpenGPS (`Position.designer.cs`) writes its fix already moved sideways by its roll, the
antenna's altitude less the antenna height straight down, the heading in **radians** and 88888 for no roll, its easting
and northing with thousands separators. They were read as this app's older rows: the place moved sideways a second time
(0.45 m on an 8° side hill with a 3.2 m antenna), the roll laid across a heading read as degrees (every pass taken to
point north), a receiver with no tilt sensor read as level everywhere, and every row more than 999.99 m from the field's
origin left out. The import now marks its rows (`agopengps` in the pitch cell, `Docs/FIELD_FILE_FORMATS.md`) and reads
them as written; older rows imported before the mark are told by their headings (`ElevationLogService.LooksLikeAgOpenGps`).
The gate (`AgOpenGpsElevationGateTests`, category `MapPreview`) builds the same seasons' map through the files and the
app's own import and reading three ways, this app's log, AgOpenGPS's with an IMU, AgOpenGPS's with no roll, and holds
AgOpenGPS's to this app's and to no map (9 Dec 2026, 4 sloped courses, 3 implements, 6 and 12 mph, 4 seeds): with roll
1.001 of this app's own file on the mean and the 95th percentile and never worse than no map (before the fix, up to 1.6 cm
worse than no map on the terrace curve); with no roll the file holds no side slope (each pass is a run of its own), so the
map is not made from it and the implement steers exactly as with no map.

**The full rig** (`ImplementSteerFullRigTests`): the app's realistic simulator (phase 7b's physics, a trailed 6 m drill
on an ordinary field) through the real GPS cycle and the implement receiver's parser, 500 m of pass: the drill 2.4 cm
from its pass on average and 4.0 cm at the 95th percentile, against 5.8 and 8.9 cm with tractor-only guidance.

**U-turns and ways onto a pass** (23 Dec 2026). A path planned for the tractor (a U-turn, the way onto a pass, the way to a
recorded path, the S beside a hard fence) is driven with the app's own steering, so the fence, the headland, the U-turn
radius and every U-turn setting hold as they do without this (T: "tractor-only steering for the U-turn so that all the
existing U-turn settings work fine, and then once we get done with the U-turn, pass it back off to passive implement
steering"). Phase 9 (10 Dec 2026) steered them for the implement; T had that taken out whole, to start afresh if it is
wanted again. The contour pass and a recorded path are the working point's own line, steered as a pass is; where such a
line crosses itself the tractor's place on it is looked for by the part it was on last (`LineWindow`, `SamePartM`), not the
nearest. While a planned path is driven, implement steering's own stops do not fire (they judge what it steers); they do
again as it takes the line over.

*Joining a line.* A way onto a pass ends with the rear axle within 0.5 m of the pass and 15° of its heading, on its last
straight (`ImplementSteerStep.JoinWithinM`, `JoinWithinDeg`), a U-turn where it hands back; from there the tractor is
steered for the implement. With no planned path (AutoSteer put on beside a line or after a turn by hand, another pass chosen)
it is steered for the implement at once, however far from the line it is (T, 23 Dec 2026: no tractor-only steering because the
tractor is off the line), once 10 m have been driven since the receivers were first heard. Until the implement is on the line
(3 cm, now and as far as planned, or 60 m on; `ImplementSteerCore.StartJoining`) the planner joins it
(`ImplementLinePlanner.JoinSide`):
- it looks its whole distance ahead at a slow speed too (up to 15 s: at 5 km/h 6 s are a drill's own length, and it let the
  drill swing past the line beyond its sight);
- far from the line costs more than near, going out again from the nearest it has come 3 times as much more (`GoingOutCost`:
  it pulled a drill in quickly and let it drift out again as the tractor straightened), and past the line 4 times what it
  does on the side the implement comes from (`PastLineCost`);
- once the implement has been past the line all the same, the far side costs only twice the near one (`JoinCrossed`): with
  the 4 times changing side at every crossing, the plans wove at 12 and 14 km/h, the wheels from lock to lock;
- the wheels' rate costs more above 12 km/h, as the speed's square (`JoinRateFromMs`);
- while the implement, just past the line as the tractor straightens, swings out no further tractor-only than as planned, the
  tractor straightens tractor-only.

*What is learned.* Wherever the implement is not steered along its line (a U-turn, a way onto a line, driven by hand, or
being brought onto a line) and for 30 m after, the estimator holds the receivers' wander and its biases, taken back to 2 s
before (`ChainEstimator.OnPlannedPath`): a turn's error is the model's, and learned as wander it was carried onto the next
pass. Driven by hand it was not held before: AutoSteer put on after a turn by hand at 9 km/h held the drill 13 cm beside its
pass on average at worst; now under 1 cm, and at 5 to 19 km/h under 3 cm (tractor-only 7 to 11). How noisy a bias is, is not
judged while it is held (`PlannedSlipBiases.Held`): a bias that does not move read as one with no noise, was planned with whole
as it was let go, and at 5 km/h swung the drill 8 cm off its line again some 30 m on. Nor does its noise count against it round a
bend, where it moves with the bend, and on a real hillside (3 to 6° of roll) it counts only as it becomes known, over the first
half minute: slips are expected there, and held back until then a mounted cultivator ran 3 mm further off its line at 12 mph.

Held, a bias goes with the hill (`SlopeShare`, `ChainEstimator.HeldShift`): after a U-turn on a side hill the ground leans
the other way, and so does the drill's slide. How much of each bias is the hill's (so many degrees for each degree of roll)
and how much the machine's own (it pulls to one side whichever way it goes) is fitted as they come; one pass on a side hill
reads it mostly as the hill's, on the level as the machine's, and a pass each way tells them apart. Held as they were, the
plan had a drill that slides 0.3° a degree slide uphill for the first 45 to 90 m of every pass: in a field job on a 5° side
slope it ran 2.7 cm off its pass on average and 7.8 cm at the 95th percentile (tractor-only 6.6 both), and with it 0.5 and
0.7 cm. On rolling ground, 64 U-turns on 32 fields, the first 40 m of crop after the turn: 2.2 cm on average at 8 km/h
(tractor-only 3.8), 2.4 at 5 (3.8) and 2.8 at 12 (4.4), as near as without it.

*Measured* on the realistic simulator (a trailed 6 m drill), 240 starts from the headland at each speed, the first 40 m of
crop, tractor-only against this in cm, averaged over the starts:

| km/h | mean | 95th percentile | furthest | starts over 1 mm worse: 95th percentile (the most) | furthest (the most) |
|---|---|---|---|---|---|
| 5 | 8.8, 2.9 | 13.0, 5.5 | 17.0, 9.3 | 0 | 1 (0.2) |
| 8 | 9.3, 2.4 | 15.8, 6.6 | 20.8, 12.7 | 0 | 23 (1.1) |
| 12 | 11.0, 4.0 | 24.3, 15.3 | 31.9, 24.3 | 6 (0.6) | 8 (2.7) |
| 14 | 12.7, 5.8 | 30.6, 23.6 | 40.7, 35.5 | 11 (4.9) | 19 (3.5) |

The mean is better from every start. The worst ones at 14 km/h are starts at the edge of the crop with the drill over 1 m off
its pass there whoever steers. Before (steered for the implement from the first metre) 10 of the 14 starts first studied were worse, by up to
6 cm.

AutoSteer put on 0.3 to 2.7 m beside a pass, up to 30° across it (60 joins at each speed), tractor-only against this in cm.
The mean is over the first 60 m and better in every join; the furthest is from 60 to 100 m on, and nearer than tractor-only
in every join:

| km/h | mean, first 60 m | furthest, 60 to 100 m | within 5 cm of its pass from |
|---|---|---|---|
| 5 | 39.6, 30.1 | 7.5, 3.8 | 18 m |
| 8 | 40.7, 31.1 | 7.8, 2.3 | 15 m |
| 12 | 48.3, 40.1 | 8.2, 2.5 | 20 m |
| 14 | 54.1, 46.3 | 8.6, 2.6 | 21 m |

Tractor-only is not within 5 cm at 100 m yet. To pull the drill in the tractor itself swings past the line, the wheels turn
about twice as much, and the drill goes past the line up to 39 cm further than tractor-only. The 95th percentile of the
first 60 m, where the drill still has most of the way to come, is worse in about half of the joins (by up to 6 cm). Up to 75°
across the line it is nearer on average in every join too, and may go up to 60 cm further past. A tractor-only rule for
joins from the side was tried and taken out (T, 23 Dec 2026): the drill was still up to 8 cm off after 60 m.

Straights are as before (48 fields at 9 and at 19 km/h: the mean and the 95th percentile within 0.3 mm of what they were),
curves a little better (25 m radius at 9 km/h: 95th percentile 6.4 cm against 6.8). Tests: `ImplementSteerTurnRigTests`,
`ImplementSteerFullRigTests` (`AutoSteer_put_on_after_a_turn_by_hand_...`), `PlannedSlipBiasesTests`, `ChainEstimatorTests`.

**Round a bend** (11 Dec 2026; T: "the implement always drags to the inside" of his boundary curve in the realistic
simulator at 12 mph). Three changes, measured in `ImplementSteerFullRigTests`' loop (two 200 m straights and two half
circles, the app's real cycle):
- **The tractor's heading the model is given is the body's where the line bends.** With Dual GPS off the app's fused
  heading is the IMU's held to the antenna's course, and on a bend the antenna ahead of the rear axle goes round outside
  the body: 2.7° on a 25 m bend with the antenna 1.2 m ahead. The model took that for the body's heading and put the rear
  axle 4 cm and the implement 2 to 5 cm off where they were. `BodyHeading` (`Models/ImplementSteer`, run by
  `ImplementSteerStep.OnFix`) gives the fused heading as it is going straight and, round a bend, the IMU's turned by the
  offset held from the last straight (the antenna's course read over a 2 m chord, its own sideways swing
  atan2(ω·ahead, v − ω·right) taken off, says which); an IMU heading that does not turn with the tractor is dropped at its
  first turn. The step gives it to the model only while a line steered for the implement bends near the implement
  (`ImplementSteerCore.BendNear`, sharper than a 400 m radius from 20 m behind to 30 m ahead), eased over 2 s, never on a
  planned path: on a straight the model gets the fused heading, so lines steer exactly as before. With Dual GPS the dual
  antennas' own heading (`PoseStep.SentenceHeading` plus its offset) is the body's and is given everywhere.
- **The slips are planned as estimated where the line ahead bends** (`BiasDamping.BendSeconds`, 0): their 20 s mean held
  a drill 5 cm outside a 22 m bend. Not on a real hillside (22 Dec 2026): from 3 degrees of roll the quick mean gives way
  to the slope's own smoothing, whole at 6 (`PlannedSlipBiases.BendSlopeFromDeg`, `BendSlopeWholeDeg`). On the terraced
  coves with the tow-between air seeder at 6 mph it cost 1.6 cm with no map (5.6 to 7.2 cm) and took the ground map's gain
  away (the AgOpenGPS-file gate, `AgOpenGpsElevationGateTests`, failed past T's allowance); now 5.1 cm and the map helps.
- **The steady miss left round a bend is learned** as a gain on the line's curvature (`AimTrim`: the estimator's working
  point against its line, only on a line and round a steady bend; the planner aims `LinePreview.TrimAt`, gain × curvature,
  so nothing on a straight).
- **The steady miss left along a side hill is learned** (`SideHillTrim`, 22 Dec 2026) as a share of the tractor's tilt
  (the sine of its roll), and the aim shifted by it (`LinePreview.SideShift`, 8 cm at most). Only where the line is
  straight, the tilt steady over 25 m and over 1.5°, and the working point close to its line and not swinging: a terrace,
  a bend, a slope that changes and level ground are steered as before. It acts only once a steady miss over 1 cm is
  measured. Tests: `SideHillTrimTests` (Models).

The loop at 9 to 19 km/h, 25 to 100 m bends, the rig's drill and a tester's (discs 1.6 m ahead of the wheels): the
implement nearer its pass than tractor-only, mean and 95th percentile, in every case, with no lasting drag either way
(under 4 cm); before, 2 to 5 cm to one side, and worse than tractor-only with the tester's drill. The slide simulator's
solve budget is 8800 model steps (p99 8080, from 7360). Tests: `BodyHeadingTests` (Models), `ImplementSteerFullRigTests`
(`Round_a_boundary_curves_bends_...`, `At_twelve_mph_...`).

## Recording a line from the tractor or from the implement (fork only)

Quick AB › *Record from* (`track.recordPoint|tractor|implement`, `ImplementGpsService.Recording` and `TryRecordingPoint`, `RecordingPointPicker` in
`Services/Implement`, `ImplementRecordingPlace` in `Models/Track`). The choice is on the dialog only while the implement's
GPS is heard (`statusBar.implementGps.heard`, `renderQabPoint` in `js/tracks.js`) and goes back to *Tractor* when it is
not, and each time the dialog opens. Not saved. *Tractor* is the pivot, as AgOpenGPS records. *Implement* is the
implement's working centre where its own GPS puts it: the model's working centre moved by the pose's across and along
(the way the map draws the magenta line), with the implement's real heading. A+, Drive AB, a recorded curve and a
water pivot's drive-round take the chosen point; the first-pass side still moves the line half a pass from it.

The implement's point is used only from a pose that can be trusted: the implement's receiver RTK fixed and paired with
the tractor's fix of the same instant (`ImplementGpsView.PoseReady` 1), made within the last second. Otherwise the app says
why and takes no point: Drive AB's A or B is not set, a curve does not start, A+ makes no line, and a curve being
recorded leaves no point at that fix (told once, and again after a new gap), never the tractor's point in its place:
a line of mixed points would be neither. A curve's last point at Finish is left out when the implement's is not known
then. The page does not take the Set Point step while the implement's point is not known, so it and the host stay at the
same step.

Departures from AgOpenGPS: none in what the tractor choice does; AutoSteer is never switched off by this. Tests:
`ImplementRecordingPlaceTests` (Models), `RecordingPointPickerTests` (Services), `RecordingPointTests` (ViewModels:
Drive AB, A+, a curve through the real implement GPS service, the implement's GPS lost mid-recording).

## Setting up a receiver

### Bynav T1-FD / Unicore UM982, dual antenna

Reviewed against the Unicore N4 reference manual R1.4 on a T1-FD (2026-10-09):

```
CONFIG HEADING FIXLENGTH
CONFIG HEADING LENGTH 160 20     # baseline in cm, then the tolerance in cm; measure it
CONFIG HEADING OFFSET 90         # antennas across the cab: the receiver applies this itself
CONFIG RTK TIMEOUT 60            # the only stale-corrections guard on $KSXT, which has no age field
KSXT 0.1                         # one sentence per epoch, or:
GPGGA 0.1
GPVTG 0.1
GPHPR 0.1
```

With `HEADING OFFSET` set on the receiver, the app's Dual Heading Offset stays 0. The
receiver's `SMOOTH` settings do their own filtering; the app adds none.

`RTK TIMEOUT` is also how long the receiver keeps RTK fixed on the last corrections when they
stop (a valley with no mobile network): a few minutes takes a tractor through a short gap with
no step at all, the accuracy fading slowly; past it, the receiver falls to a plain fix.

The app holds the dual heading against the way the antenna moves (`GpsHeadingFusionService`,
every 2 m above 2 km/h). An offset 90° out (antennas across the cab with neither offset
set) reads as a tractor driving sideways: AutoSteer won't engage and, if engaged, stops with
the reason. One 180° out (both offsets set, or the antennas swapped) reads as reversing while
the tractor drives forward: AutoSteer won't engage while the dual antenna reads reversing.

### Unicore UM981, single antenna with INS

```
INSPVAXA 0.1
```

Through the AiO passthrough or any bridge; the `#` frame passes unchanged.

### A receiver on a USB or serial port, no board

`Tools/serial-to-udp.py` is the reference bridge: it reads the port, sends each whole line
as one datagram to the app's GPS port, and writes what arrives on 2233 back to the port.
With the app on the same machine:

```
pip install pyserial
Tools/serial-to-udp.py /dev/tty.usbserial-1420 --baud 115200
```

Add `--to 192.168.5.255:9999` when the app runs on another host. `Tools/nmea-capture.py`
beside it records what the receiver prints, which is what a bug report or a new receiver
family needs.

### An AiO board

Nothing to set up: the board builds `$PANDA` (with its IMU) or `$PAOGI` (dual antenna) and
sends one per epoch to 9999. With "GPS-UDP passthrough" on, the board forwards the
receiver's own sentences instead, and the app decodes those as above.

## NMEA out to another device

A third-party display, seed monitor or rate controller that reads NMEA on a serial port is fed as with AgOpenGPS: by
AgOpenGPS's **GPS_Out** program, on the Windows computer the app runs on. Network IO › *Send corrected position*
sends it what AgIO and AgOpenGPS send it (PGN 100, the antenna with its offset and roll applied, on every fix with a
fix; PGN 214, speed, heading and fix quality), on the loopback (17777 and 15555), so GPS_Out needs no AgIO. The heading
is turned 180° while reversing, as the track angle a display reads in `$GPRMC` and `$GPVTG`.

**Started with the app** (fork only, `GpsOutService` in `Services/GpsOut`; Windows only, the card's rows hidden
elsewhere): Network IO › *Start GPS_Out with AgOpenWeb* (`AppSettings.GpsOutAutoStart`, `gpsout.auto|1|0`) starts it
at the backend's start, as AgIO's *Auto run GPS_Out*; *Start GPS_Out now* (`gpsout.start`) at once. The Windows
download carries GPS_Out in a `GPS_Out\` folder beside the app (`deploy/windows/package.sh`: built from AgOpenGPS's
source at a pinned commit, Apache 2.0, its licence beside it; a folder of its own, as it is a .NET Framework 4.8 program
whose libraries must not sit with the app's). The card takes where another one is (`AppSettings.GpsOutPath`,
`gpsout.path|text`): the file or its folder, Windows' "Copy as path" quotes taken off; empty is one beside the app,
else the bundled one (`GpsOutService.BundledFolder`). Only a file named `GPS_Out.exe` is started (the
path comes from a web page, which any screen holding control may send); never a second one while one runs. Starting it
turns *Send corrected position* on and says so. At the stop the GPS_Out the app started is asked to close, as AgIO
closes it on exit; one started by hand is left. The card shows whether it runs (looked at every 2 s) and why it did
not start; the log has `[GPS_Out]` lines. Its state goes in a frame of its own (type 101, JSON). Tests:
`GpsOutServiceTests`.

## Captures and replay

`Tools/nmea-capture.py` records what arrives on the GPS ports, one datagram per line with
its arrival time, which is what a bug report or a new receiver family needs.
`Tools/nmea-replay.py` sends a capture back onto the network, each datagram at the moment
it arrived in the original, so the app sees the reporter's stream with its chunking and
gaps intact. The test fixtures are captures in the same format:

```
Tools/nmea-replay.py Tests/AgOpenWeb.Services.Tests/Fixtures/nmea/um982-gga-vtg-hpr.txt --loop
```

`--to host:port` aims it at another host, `--speed 4` runs it faster, `--speed 0` sends
without pauses. The Source row shows the replaying machine, and the age column shows the
capture's correction ages, not today's.

A receiver family is supported from a capture, not from its manual alone: the manual gives
the field table, the capture gives the output order, the chunking, the empty-field habits
and what the receiver prints without a fix. Families with no capture yet wait for one.
