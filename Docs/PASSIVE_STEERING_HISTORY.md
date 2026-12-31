# Passive implement steering: what we tried, what worked, what did not

*Written for T, 24 Dec 2026, in plain language, from the plans, notes and code history, and from our project chat threads. Everything here was tried in the simulator (the slide simulator and the
app's own simulator). Nothing in this document has been proved on a real tractor yet. Where a number is quoted it is a
simulator number, and the code marks every tuned value as "simulator only" until real field logs check it.*

## The idea in one paragraph

A tractor with AutoSteer keeps **the tractor** on the line. The thing that matters is where the **implement** (the drill,
planter or sprayer behind or in front of it) is. On a side hill a pulled drill slides downhill, so a tractor sitting
exactly on the line leaves the drill off the line. "Passive implement steering" means: do not move the implement
ourselves, but steer the tractor a little differently so that the implement ends up where it should be. To do that the
app has to know where the implement really is, predict where it is going, and plan the tractor's path to suit.

**The rules we hold ourselves to** (from you, T): the best precision the system can reach; never worse than ordinary
tractor-only steering in any situation, including a flat straight field; no quiet fall-back to plain steering when
something is wrong (it stops and tells you instead); U-turns only need to be about 10 to 15 cm right.

**How we measure.** Mostly two numbers, both in centimetres, of how far the implement is from its line: the **average**
(how far off it is on a typical metre) and the **95th percentile** (the distance it stays inside 95 % of the time; the
bad moments). "Tractor-only" is the comparison: the same steering without any of this.

---

## The phases, in order

### Phase 1. Clear the ground (worked)

**What:** Remove the older "move the line so the implement stays on it" option, and start logging the height of the
ground properly (the spot under the tractor's wheels, not the antenna on the roof).

**Why it worked:** Moving the line works against this whole idea. If the line itself keeps sliding sideways, the new
steering has nothing steady to aim at, and it hid the real problem instead of solving it. Taking it out gave a clean
start. Logging the ground under the wheels (correcting for how much the tractor leans) put the height points within
2 cm of where they should be on an 8-degree hill. Before that, they were about 45 cm off to the side on that hill.

*(Later, on 24 Dec, a fix was still being made to that old option for people who keep using it: it was mistaking the
swing out of a U-turn for a slide. That is a side note, not part of the new steering.)*

### Phase 2. A simulator that slides (worked, but waiting for real data)

**What:** A computer model of a tractor and implement on ground that makes them slide: tyres that grip less on loose
or wet soil, gravity pulling sideways on a slope, the implement's own side pull, five kinds of implement (rear
3-point, front boom, drawbar planter, semi-mounted drill, tow-between seeder), receivers at 10, 20 and 50 times a
second, and a field modelled on SW Iowa terraces.

**What worked:** It produces logs in the same format as the app's real implement GPS file, so the same analysis works on both.

**What is missing:** The plan's test for this phase says the simulated slide should look like real recorded logs. We do
not have real logs yet, so that test is switched off until we do. Everything after this stands on the simulator being
believable, which is the biggest open risk in the project.

### Phase 3. Knowing the ground ahead (worked)

**What:** The app builds a map of how tilted the ground is, from the heights the tractor logged on earlier passes, and
remembers the tractor's own track behind it. It also lends the tractor's lean to an implement that has no lean sensor.

**What worked:** The map's slope agreed with the tractor's tilt sensor to within 1 degree on 93 % of the places it had
data for (the target was 90 %). Later, on 23 Dec, we made the map say how **sure** it is at each spot: where it is sure it
is right within 1 degree 99.8 % of the time, and across the gaps between passes it is no more wrong than it claims 98 % of
the time. The planner trusts it less in those gaps.

**What did not work as well:** Lending the tractor's lean to the implement is only good on a gentle hill. On a hill it
adds under 2 cm of error, but on the nose of a terrace it adds about 23 cm. So the app warns when the lent lean is in use.

**A fix along the way (22 Dec):** A wrong map was being believed for too long, because it was judged over 20 metres of
driving. Now, the moment the tractor's own tilt sensor disagrees with the map by more than 1 degree, the map is dropped at
once and used again only after it agrees for 5 metres. The cost: for a few metres the steering can be a little worse
before the map is dropped. You accepted that ("most of the time we should be dealing with good maps").

### Phase 4. Working out where the implement is (worked)

**What:** A filter that combines the tractor's GPS, the implement's GPS, the tilt sensors and the wheel angle to keep a
running picture of where each part of the machine is, including how much the tractor's steering is slipping.

**What worked:** It could say where the implement would be one second later to within 3 cm on every course, implement,
speed and GPS rate tried. It also found how much the soil was letting the tyres slip, in sandy ground, to within 5 %.
It still managed 3 cm when we took away the wheel sensor, the implement's tilt sensor and its heading.

**What did not work:** If the implement's antenna height is typed in wrong (for example 0), the filter cannot tell. On the
side hill it put the implement 30 cm off. Nothing can fix that from the numbers alone, so we decided it is the operator's
job to type it correctly, and a later setup check asks for it.

### Phase 5. The planner (worked, the heart of the project)

**What:** A planner that looks ahead along the line, tries many possible tractor paths on a simplified model of the
machine, and picks the one that puts the implement on the line. The ordinary Pure Pursuit steering then follows that path.

**What worked:** In all 162 simulated runs (six courses, three implements, three speeds, three GPS rates) it beat
tractor-only on both the average and the 95th percentile. The 95th percentile came out about a fifth of tractor-only's.
Each plan takes under 2 ms to work out.

**What went wrong on the way, and why:**
- **The implement weaved on a flat straight.** The planner read the receivers' tiny random wander as real slide and
  tried to correct it. On level ground it was worse than tractor-only. You called that unacceptable (7 Dec). The fix: the
  planner only uses a slide estimate when it clearly stands out above the noise, or when a slope or bend ahead explains it.
- **A trailed implement swung at 12 mph.** Fixed by making the planner pay a price for quick wheel movements.

### Phase 5b. Hardening: a second, tougher simulator (mostly worked)

**What:** A second simulated world built separately from the planner's own equations (so the planner is not tested on a
world it was made for): heavier and lighter machines, tyres that saturate, play in the hitch, ruts, steering that is
slow and a bit late, GPS fixes that arrive late. Also tests where the planner's assumptions are 30 to 40 % wrong.

**What worked:**
- **Planning for a softer and a stiffer machine too.** The planner tries each plan three ways (as assumed, softer and
  slower, stiffer and quicker) and picks the one that does best across all three. Without it the 3-point cultivator on a
  sandy strip at 12 mph was 2.5 times worse than tractor-only when the machine was 40 % off. With it, it was better than
  tractor-only. It costs three times the computing (about 5 ms a plan on a PC), and we accepted that.
- **Handing level ground back.** Where nothing ahead suggests a slide, the plan is only followed as far as something
  shows. On a level straight the tractor is then steered exactly as tractor-only steers it (equal to the millimetre).
- **Smoothing the slide estimate over time.** Over 5 seconds for mounted implements, over 2.5 seconds on a slope with a
  straight line ahead. On a side hill the soil's grip wanders along the pass, and a longer average lagged behind it.
- **Moving a late GPS fix forward to "now".** Without it a late fix made the 3-point cultivator 2.2 times worse than
  tractor-only on the sandy strip; with it, better.

**What we tried and did not keep:**
- A watchdog that handed back to plain steering when the planner's predictions missed. No gain.
- Following the plan only partly on level ground. No gain.
- Using the raw (unsmoothed) slide estimate for mounted implements. Worse.
- A small "integral trim" on the line. No gain.
- Having the planner send wheel angles directly instead of Pure Pursuit following its path. About the same, and worse on
  the S-curve at 12 mph.
- A slide estimate that follows the tilt reading. Worse.
- More computing: more solver steps or a finer time step changed less than half a centimetre. Not kept.
- **Looking further ahead** (40 m instead of 25 m). It helped the first simulated world (the tow-between on the side
  hill went from 6.3 to 2.7 cm) but made the second, harder world worse (the drawbar from 7.9 to 9.4 cm). The reason is
  simple: the further the plan looks ahead, the more a wrong guess about the machine costs you. Not kept.
- A moving-window estimator (a heavier kind of filter) was listed but never tried.

**Where it ended (8 Dec):** Never worse than tractor-only in any case tried. The targets (5 cm on an 8-degree side hill,
10 cm on the terrace curve, 15 cm at its entry and exit) were met by most implements, but missed by a few:
- The tow-between seeder on the second world's side hill (6.7 to 7.2 cm against 5).
- The 3-point cultivator when 40 % off (6.9 cm).
- **The 3-point cultivator on the terrace curve (14 to 20 cm).** You accepted that on 9 Dec: a 3-point implement is almost
  never used on more than a gentle curve, so no more work went into it.
- A case where the tractor itself loses its grip and slides far off (the 3-point on the terrace nose at 12 mph) is
  listed, but not counted against the steering. It is the machine going too fast for the ground.

### Phase 6. Map preview (worked)

**What:** Let the planner use the ground map's slopes ahead, so it steers for a hill before the tractor is on it.

**What worked:** On terraced ground where the hillside steepens and eases, it came out better than without the map: about
0.91 to 0.95 of the average error and 0.95 to 0.97 of the 95th percentile. It was never worse than tractor-only on any
course. A map that is wrong (15 m off, tilted by 3 degrees, from a different field, or regraded since) never made it worse
than tractor-only either, because the tractor's own tilt sensor puts the map right and a map that disagrees too much is
not trusted. The one real weakness is a stretch that was regraded: that is only discovered when the tractor gets there.

**What did not work (earlier version):** Treating the map error as simple roll and pitch faded out over 15 metres. A map
tilted as a whole came out 22 % worse than without a map. Treating the difference as a slope on the ground everywhere
ahead made it 4 % better. Also, at 6 mph the tow-between was 7 to 9 mm worse in its bad moments. You accepted that
("a couple of millimetres on an easy case for a centimetre or two on a hard one is fine").

### Phase 7. Learning on the job (worked, with limits)

**What:** The system learns, field by field, how much extra the ground makes the tractor's rear slide, and how much of
that each implement feels.

**What worked:** On the SW Iowa terraces, learning closed 55 % of the gap to a perfect answer for the drawbar planter
(20.6 down to 17.4 cm, against 14.7 if the true value were known) and 81 % for the tow-between (23.8 down to 16.5,
against 14.8). A tractor whose steering speed was told wrongly by a factor of two learned the same answer. The memory
fades by half every 6 hours and is gone after 20 hours, because "it could rain overnight".

**What did not work along the way:**
- **Treating the ground as "looser by a percentage".** It gained next to nothing even when given the true answer. The
  extra slide in sand is not simply the normal slide scaled up.
- **A single fixed amount for every implement.** The right amount differs a lot (2.7 for the drawbar planter, 1.2 for the
  tow-between, about zero on a side hill). A fixed value of 1 made the tow-between worse on a side hill (3.1 to 4.3 cm), so
  each implement now learns its own amount, starting at zero.
- **Starting the practice runs from the raw estimate.** The scoring then favoured "no slide" everywhere, even where the
  real drive showed slide on the Iowa field. Starting from the smoothed values the planner actually used fixed that.
- **Reading the tractor's slide during the first second of a turn.** About nine readings in ten were refused because the
  path's curve changes quickly there.

Mounted implements (3-point, front) learn nothing yet, because nothing scores them.

### Phase 7b. A realistic simulator inside the app (worked)

**What:** One tick box on the app's simulator bar, "Add realistic roll, pitch and side draft", and nothing else, as you
asked. It adds gentle side hills, bumps, and a sliding implement that sends its own GPS, so you can watch all of this in
the app without a tractor.

**What worked:** Rolls stayed within about 2.6 degrees, which is what an average field looks like. A drawbar planter
slid 1.75 to 1.90 cm per degree of tilt, against 1.84 on the slide simulator's own side hill, so the two agree.

**Later fix (10 to 11 Dec):** The app's simulator originally reported no turning rate and no wheel angle for the tractor,
so the steering for the implement treated every bend as a straight. Once both were passed along the error on a 60 m bend
for a 6 m drill went from 15 cm to under 1 cm, and from 29 to 3 cm on a 25 m bend. It also did not send the implement's
GPS unless the tick box was on, so steering for the implement stopped as soon as it was engaged. Both are fixed.

### Phase 8. Putting it in the app (worked, on lines)

**What:** The same planner now runs in the app's GPS cycle, on straight lines and curves, with AutoSteer on, going
forward. It is switched off by default (Network IO > Implement GPS > "Steer the tractor for the implement"). Every
reason to stop (implement GPS lost, no RTK, tilt lost, planner failed twice, wheels not following, error growing) turns
AutoSteer off with an alarm, a message, and a log of the last 10 seconds. It never quietly falls back to plain steering.

**What worked:** In the app's own realistic simulator, a 6 m trailed drill was 2.4 cm off on average and 4.0 cm at the
95th percentile, against 5.8 and 8.9 with tractor-only. What each tractor-and-implement pair learned is saved. The
simulator saves into a separate file, so simulator lessons never reach a real field.

**What went wrong first:** Height files written by AgOpenGPS (its older format) were being read wrongly: the sideways
shift was applied twice, angles in radians were read as degrees, "no roll" was read as level, and rows past 999.99 m
were dropped. A file with roll made the implement up to 1.6 cm worse than having no map. Reading it as written fixed
that. A file with no roll cannot tell the app anything about side slope, so the map is simply not made from it.

### Phase 9. Everywhere else: U-turns, joining a line, contour (partly worked, then pulled back)

This one changed direction, so it is told in order.

**First attempt (10 Dec).** Steer for the implement everywhere: contour passes, recorded routes, U-turns and the way
onto a pass. U-turns were planned to put the implement on its landing line, then driven that way. It worked on paper
(the first 40 m after a turn were better than tractor-only on average), but it fought with the app's own U-turn, fence
and headland logic. Beside a hard fence it also swung the drill 11 cm over the fence after an S-shaped move, against 3 cm
for tractor-only, so that case was left on the app's own steering.

**What did not work, once it was measured carefully (23 Dec).** Over 14 ways of joining a pass from the headland, steering
for the implement was twice as good on average over the first 40 m, but in 10 of the 14 the bad moments were worse than
tractor-only (by up to 6 cm), and a join from the side with no planned path was 27.6 cm against 9.7. Pulling the drill in
sideways makes the tractor itself swing past the line by up to 39 cm. A special rule for joins from the side was tried and
taken out: the drill was still up to 8 cm off after 60 m.

**Your decision (23 Dec):** keep the original developers' U-turn, boundary and headland work in charge, take the implement's
U-turn steering out completely (start with a clean sheet if it is wanted again), and hand over to implement steering as the
tractor straightens onto the pass.

**What it is now:** U-turns, the way onto a pass, the way to a recorded path and the S beside a fence are driven by the
app's own steering. Implement steering takes over once the rear axle is within 0.5 m of the line and within 15 degrees of
its direction. Contour passes and recorded paths are still steered for the implement.

**What worked:** On 240 starts from the headland at each of 5, 8, 12 and 14 km/h, the first 40 m of crop was better on
average than tractor-only from every start, 3.1 cm against 9.3 at 8 km/h. The bad moments were worse in 26 of 960 cases,
by at most 0.9 cm. Straights are unchanged to within 0.3 mm. AutoSteer put on after a turn by hand used to leave the
drill 13 cm off its pass on average. It is now under 1 cm, because the estimator no longer mistakes the swing out of the
turn for a slide.

**Joining a line from any distance (24 Dec):** With no planned path (AutoSteer switched on beside a line, or after a turn by
hand, or another pass chosen), the tractor is now steered for the implement straight away, wherever it is. Joining from
further off showed some side problems, now fixed: the estimator holds its learned values while the implement is brought
on to the line; a held value is no longer treated as a clean reading (the drill had swung 8 cm at 5 km/h); and the steering
slip is not read from a turn hard enough to make the tyres give way.

**Not yet measured:** recorded routes, contour in a full test rig, and a front implement.

### Phase 10. Field trials (tools built, trials waiting)

**What:** The implement GPS day file now records how far the implement was from its pass, how it was being steered, and why
AutoSteer went off. A test tool can take a real day, cut it into stretches, drive each again on the simulator and judge it:
does the simulator match the field, was steering for the implement ever worse than tractor-only on the same pass, and was
every stop explained?

**Status:** The tools are built and tested on simulator days. The field trials themselves have not happened. This is the
point where the simulator finally meets reality.

### Phase 11. Stronger learning (worked in a limited way)

**What:** A more flexible learner (a statistical model called a sparse Gaussian process) trained in the background on the
simple learner's mistakes, to catch patterns the simple learner misses.

**What worked:** Its forecasts were much better, between a third and nine tenths of the simple learner's squared error.

**What did not work, and what we did about it:** Better forecasts did not mean better steering. On the slide simulator, a
model whose 2-second forecasts were twice as good as the simple one's steered worse on the S-curve as often as it steered
better elsewhere. So the rule "use it only when it is better" is checked twice. First by forecast, then by a real trial:
the app steers with the model and without it in turns and keeps it only where the implement ends up at least 10 % closer to
its line. A model that does badly is ended at once and not tried again in that kind of place without a much better case.

**An early flaw (22 Dec):** The trial swapped over every 10 seconds by the clock, so it was comparing one half of a bend
with the other half and lost trials it should have won. Now it steers a whole bend with the model and the next one
without, ignores places far off the line, and only lets a better model replace a winning one by a wide margin. The planter
on the second world's terrace curve went from 10.90 to 7.50 cm at the 95th percentile, and no case was more than 0.1 cm worse.

---

## Things tried after the main phases (22 to 24 Dec)

### Learning the leftover miss round a bend (worked)

The planner's model leaves a small steady miss round a steady bend. The app now learns that as a share of the line's
curvature (the tighter the bend, the more it leans) and aims slightly off to cancel it. It acts only round steady bends,
never on straights, and only moves the aim by a limited amount. On a straight, nothing changes.

An earlier version of the bend rule used a quick average of the slide. On real hillside (the terraced coves) that cost
1.6 cm for the tow-between at 6 mph and took away the ground map's gain. So from 3 degrees of tilt the slope's smoother
averaging takes over, and from 6 degrees completely.

### Learning the leftover miss on a side hill (worked, carefully)

A small steady miss is also left along a straight side hill. The app learns it as a share of how much the tractor leans and
shifts the aim by it (never more than 8 cm). It acts only where the line is straight, the lean is steady over 25 m and over
1.5 degrees, the working point is close to the line and not swinging, and the measured miss is over 1 cm. In 96 simulator
drives in two worlds, none was worse than before; flat ground is identical. *(A rougher version used for experiments in the
sandbox and bend studies, in files kept with the project, is throwaway test code and is not in the app.)*

### Soft spots (worked)

A sandy strip the contour pass crosses was the biggest source of error left: the drawbar planter at 12 mph on the SW Iowa
terraces was 15.8 cm off at the 95th percentile (tractor-only 39.8). The tractor slides there first, but how much more the
implement slides had to be learned, which took about 30 seconds of driving. Now a clearly strong downhill slide of the
tractor on a nearly straight path is kept as a "soft spot" and given to the trailed implement at once, with a starting
amount of 2.5 that the learner then adjusts. It is not used in a bend, while the tractor swings across its line, or just
after a planned path.

First time over the ground, that planter went from 3.2 average and 16.0 at the 95th percentile to 2.4 and 10.0. At 10 mph
2.8 and 14.6 became 1.9 and 7.6. In the harder second world 5.8 and 26.6 became 4.1 and 15.6. The tow-between seeder at
12 mph went from 4.4 and 19.2 to 3.3 and 13.1. None of the 126 hill cases or the level ones was worse than tractor-only.

*What went wrong at first:* A single rough reading just before the strip made the app hold the slide estimates slow for 30
to 60 m, right across the strip. Above 6 mph a single reading is as often noise as truth. It now has to last 1.4 m of travel
at 12 mph. That took the planter from 10.0 down to 8.6 cm.

### Slide from a grade only for the tow-between (worked)

A hill's slope changes how hard a load pulls on the tractor, but only matters much for a tow-between (a tank pulled between
tractor and implement). For a single body behind the tractor, counting the grade steered it no better (about 1 mm in a
curve down a 14 % grade), while a drill coming onto a pass from the headland got up to 3 cm worse in its bad moments. So only
the tow-between counts the grade.

### Held slide estimates through a U-turn (worked, 24 Dec)

The estimator keeps its slide estimates through a U-turn. But the hill leans the other way after the turn, so a drill that
slides downhill was planned to slide uphill for the first 45 to 90 m of every pass. On a test job the drill was 2.7 cm off on
average and 7.8 cm at the 95th percentile, against 6.6 for tractor-only. The held values now go with the roll, so what is
carried over follows the hill. The error dropped to 0.5 and 0.7 cm.

### A curve that is itself the line (worked, 24 Dec)

The app reads the steering slip carefully during a turn that is not the line (a U-turn, a turn by hand, the way onto a line).
Applied to a curve that is the line, it made the tow-between seeder's worst moments 21 cm off a 25 m S-curve at 12 mph where
they had been 16, and 10 cm off a 40 m terrace curve where they had been 7.6. On its own line a curve is now read normally
and from its first moment.

### Judging fairly (24 Dec)

One drive over the sandy strip with the ground map can be 5 mm better or worse than one without it, just by chance. The gate's
four drives sometimes read 2.5 mm worse where the map really helps. A case that close is now driven 16 times and judged on
those. The tow-between at 12 mph read 4.5 mm worse over 4 drives and is 1.6 mm better over 64.

### A temporary tuning page and live feed (built to be removed, 22 Dec)

Thirteen of the learning's numbers can be changed by hand (never with AutoSteer on); with none changed the steering is the
same. A read-only feed writes the implement, tractor and learning numbers (no map position) to a private place while
switched on. Both are meant to be removed after the first field drives, once we know what the real numbers want to be.

### Trying an AI-trained model for the learning (not adopted, 22 Dec)

A trial compared four ways of learning the leftover miss, on the first-set and second-set simulator courses (16 cases each,
two kinds of implement, two speeds, five courses including flat): today's method with the new trim (`todaytrim`), today's
method before the trim (`todayold`), a trained neural network used live (`nettrim`), and the same network with its learning
frozen (`frozentrim`). All four were far better than tractor-only (about 4.5 to 4.8 times better in the 95th percentile).

- On the first set the trained network was slightly better than today's (average 95th percentile 12.1 down to 11.3 cm).
- On the second set it was better on the 95th percentile (19.6 to 16.4 cm) but not clearly on the average.
- On a harder, different set of cases ("D" cases), the trained network was about 22 % worse than today's method (average
  95th percentile 11.5 up to 14.4 cm), and worse in 11 of 16 cases. The frozen network was worse too.
- On flat ground all four were identical.

**Why it was not adopted:** the network did not beat today's method reliably, and on the harder set it was clearly worse,
which breaks your rule that the system must not get worse anywhere. It is also harder to explain, test and make
predictable than a simple formula that learns a small number. The trial could be repeated with real logs later.

---

## What our project chats add (6 to 24 Dec)

The sections above come from the plans, notes and code history. This part comes from reading back through our project
threads. It fills in where the idea came from, the questions you asked along the way, and the times you decided to wait.

### Where the idea started (6 Dec)

Before any building, we studied another program's version of "passive toolsteer" (the Twol project). It has no motor on the
implement. A GPS on the implement measures how far the implement is off the line, and the program then moves the
**tractor's aim point sideways** by that amount, so the tractor steers slightly off the line and the implement lands on it.
Two things are added up: a sideways push on bends (the tractor swings wide where a trailed implement cuts inside) and a
running total of the implement's distance from the line, capped at one metre. What we took from it: the idea of using an
implement GPS to steer the tractor. What we did not copy: it needs two antennas on the implement, it only works with one
steering style (Pure Pursuit), and it measures against a rough line shift rather than a planned path. That is why we
built a planner (phase 5) instead of a running-total correction.

### Plan first, then phases (7 to 8 Dec)

The plan was rewritten on 7 Dec so that **the rules you set** sit in one list ("Requirements") and the **how it works** sits
in a separate part. Any new idea has to pass the rules list before it goes in, and anything about how the old method
behaved was removed so the plan only says what we will build. A separate review thread (8 Dec) checked the plan was
feasible, and your new rules plus phase 5b were added to it. One small hiccup: a "solve in under 2 thousandths of a second"
test kept failing on GitHub's shared computers because they are slower than ours. It was a measuring problem, not a
steering problem, so the test was made fairer.

### How we compare with the big brands (8 Dec)

You asked how close John Deere and others get on curves. Short answer from the research: **nobody publishes a number for
passive implement steering on curves.**
- John Deere (Implement Guidance): no numbers. They say it works on straights, curves and side hills.
- Trimble (TrueGuide, also sold under Case IH and New Holland): the only figure is "typically reduces the drift of the
  implement by more than 50 %" compared with steering the tractor alone.
- Ag Leader: no numbers.
- Independent tests: none found for implement steering on curves. The nearest were tractor-only tests, with curves held
  to about 2 to 11 cm.
- Ours, in the simulator: on the hardest terrace curve (8 degree side slope, 12 mph) the drawbar planter and the
  tow-between seeder stayed within about 4 to 8.5 cm. Overall the implement drifted about **65 to 75 % less** than with the
  tractor alone. The 3-point cultivator was the weak one at about 14 to 20 cm.
- The catch, as always: their numbers are from real fields and ours are from a simulator.

### Bugs and fixes found along the way

- **No implement GPS in the simulator (10 to 11 Dec).** The app's simulator only made an implement GPS signal when the
  "realistic roll, pitch and side draft" box was ticked. Unticked, the app saw no implement GPS and switched AutoSteer off
  at once. Now it always sends one when Implement GPS is on, works for 3-point implements too, and puts the antenna where
  your measurement says. With the box unticked (flat, firm ground) a 6 m drill held 0 cm on a straight, 0.3 cm on a wide
  bend and 3 to 4 cm on a tight 25 m bend, against 33 to 42 cm for tractor-only on that tight bend. Unticked is easier than
  a real field, so those numbers flatter us.
- **Implement dragged to the inside on bends (11 Dec).** Three small things added up on every bend: the app's idea of the
  tractor's heading was 2 to 3 degrees off, the learning of how much the implement slides was too slow to keep up, and a
  small steady miss was left uncorrected. The fix used the tractor's true heading on bends and learned the leftover miss.
  Results with your drill: 12 mph on a 40 m bend, 1.5 cm against 17.5 cm for tractor-only; 12 mph on a tight 25 m bend,
  3.8 against 6.4 cm; the pass beside a boundary curve at 9 mph, 2.4 against 2.9 cm (it had been 5 cm to the inside
  before). Better than tractor-only in all 15 bend tests.
- **Line lost after a planner U-turn (17 Dec).** The new turn planner hands the tractor to the next line at a slant. The
  implement's "where it should settle" guess then jumped by metres, the steering chased it, and the drill swung about
  60 cm past the line (95 cm at worst) where tractor-only stayed within 8 cm. The fix: when the settling path arrives at
  such a slant, do not use it; steer onto the new line the ordinary way. After the fix the drill was 9.1 cm off 20 to 60 m
  after the turn, against 7.8 cm for tractor-only (5.7 against 7.9 with a row skipped). That 1.3 cm shortfall was
  reported honestly, because it breaks the "never worse" rule on that one case. The neighbouring-line grab you saw in the
  field we could not reproduce in the simulator.
- **The ground map costing precision (22 Dec).** A long test found the map was 0.28 cm worse than no map for the air seeder
  at 6 mph on terraced ground. The cause was traced to the 11 Dec bend fix above: its two helpers (a learned bend
  correction and smoothing of the slide readings on a bend) cost about 0.6 and 1.5 cm on long gentle terrace curves. The
  fix switched those two helpers on only for the tight, steady bends they were built for. You approved it and it was
  merged. (An earlier look on 17 Dec had called the same result "luck of the draw", because with only 4 runs a case
  swings between 5 and 9 cm; with 24 runs the map was a tie. You told us to change nothing then. The later, repeatable
  test is what led to the real cause.)
- **Planter on terraces at 12 mph (23 Dec).** The miss fell from about 16.0 to about 8.6 cm (tractor-only 39.8) by reacting
  as soon as the tractor feels itself sliding, instead of waiting to learn it first. At 10 mph, 14.6 down to 7.2; at 6 mph,
  9.1 down to 6.6. Never worse than tractor-only on any slope, speed or implement tested, except one case about 1 mm
  behind. A few plain-hillside cases give up to about 1 cm.
- **Joining a line by itself, however far off (24 Dec).** The old "stay tractor-only until you are close to the line"
  rule was taken out, so implement steering takes over by itself when joining. The simulators then caught problems that were
  fixed first: fast tight curves, side hills, terraces, sandy patches, and U-turns on a side slope. What to watch in the
  field: headland starts at 12 km/h and faster, and how far the drill swings past the line when joining from the side.

### Times you said "wait", and times you made a call

- **Ground map "worse than no map" at 6 mph (17 Dec):** you said change nothing. (It came back properly on 22 Dec, above.)
- **The straights test missing by 3 cm (17 Dec):** air seeder, terrace curve in sand, harder simulated world, 10 mph: 3.7 to
  4.3 cm against a 3 cm target. On the plan's own first world every case passed at 2.1 to 2.8 cm. You suggested relying on
  the implement's own heading (a dual antenna, or one antenna with a tilt-and-heading sensor). We tried a stronger link
  to that heading and it made the miss worse (4.6 to 5.1 cm). We then dug in. Antenna lean and position maths were
  exact, to under 1 mm. The cause turned out to be the app's picture of how the seeder and its cart swing back after a
  slide of nearly 2 m: the app assumes the machine reacts instantly, while the harder simulated world has weight and tyres
  that take a moment to grip, worth about 5 cm in a second. A real fix means a change to the core machine model, and every
  test would have to run again. You said on 17 Dec to wait until more real-world testing is done, so **this is left as a
  known shortfall**.
- **Sand terrace turning limit (22 Dec):** we trialled a turning limit so implement steering slides less in loose sand on
  a side-slope bend. You chose not to adopt it for now, and the trial copy was removed. Advice that came out of it: in loose
  sand on a side-slope bend, stay at **8 mph or below** with the planter or air seeder when steering for the implement.
  The cultivator slid badly there at every speed from 3 mph up.

---

## The whole project, from the first commit to now

This part steps back from passive steering and looks at everything we have done in the repo and in the project chats. It was put together on 24 Dec by reading every commit and every project thread's report. All numbers are from the simulator unless it says otherwise.

### Where the code came from

- **The official AgOpenWeb project** (Chris Kinal and others) began on 5 Nov 2026. About 1,000 of the roughly 1,600 commits in our repo are theirs and come from keeping up with them.
- **Renato's fork ("implements-extras")** added many extras on top: implement pictures, U-turn guards, the Smart WAS rules, roll zero by turning round, the installer lock, restore points and more.
- **Our repo** (`customfordfan/claudesteer`, earlier called `AgOpenWeb` and `AgOpenWeb-Renatogr`) started its own work on 6 Dec. Since then there are about 590 commits of ours. 17 Dec (86 commits) and 21 Dec (76) were the busiest days.
- **`geministeer`** is a separate small repo made on 11 Dec "to play around with AI". It holds one closed pull request and nothing else of note.

### The timeline

- **6 Dec. Starting point.** First job: check whether the app already fixed the heading when reversing (it did, except for the flip when the tractor goes backwards). That became pull request 1, ready to try on a John Deere 2630 display. The same day Twol's way of doing passive steering was reviewed and set aside, and six design ideas were compared. A predictive planner was recommended.
- **7 to 8 Dec. The plan and the first phases.** The plan was written, then reorganised into "rules" and "how". Phase 1 removed the old "move the line" idea. Phase 2 built the slide simulator. Phases 3 and 4 gave the system a slope map and an estimate of where the implement is.
- **8 to 9 Dec. The planner and its hardening.** Phase 5 built the planner; three cases still lost to tractor-only, so phase 5b was made to fix them (two small misses stay, see below). Phase 6 added the map preview. Phase 7 added learning on the job, and 7b the realistic simulator tick box.
- **9 to 10 Dec. Into the app.** Phase 8 put implement steering on lines and curves. Phase 9 extended it to U-turns, joins and contour. Phase 10 built the field-trial tools and phase 11 the stronger learning.
- **10 to 12 Dec. Making the simulator honest.** The simulator was given the tractor's turning and wheel angle, and the implement's GPS. Without them it had been treating every bend as a straight. The simulator also got its own learning file so practice never changes what the real tractor learns.
- **13 to 19 Dec. A big feature stretch.** Check for Updates (Windows and Android), Auto Track, Show all lines, pinch zoom, quick AB buttons, GPS_Out started with the app, Implement GPS settings in the Tool page, a top-bar card for the implement's receiver, drawing the implement where its GPS puts it, a reset-learning button, and a rule that learning stops while the implement is lifted. We also kept in step with Renato and the official project several times.
- **20 to 22 Dec. AutoPath, tuning and sharpening.** AutoPath was added (later renamed SureTrack). A temporary tuning page and live feed were built so that your brother could tune the learning numbers on a real drive. Learning the leftover miss round bends and on side hills was added, soft spots too. The AI-trained model idea was tested and not adopted.
- **23 Dec. Elevation maps.** We measured how saved elevation maps help (5 to 10 % on hilly ground, nothing on flat ground, never worse than tractor-only). The overhaul in pull request 90 followed: small files, saved while driving, changed ground fixed, gaps filled, and hills ahead used in the steering. Starting a pass from the headland was found to be worse than tractor-only in its worst moments, so it was handed to its own thread.
- **24 Dec. Joining from the headland and the project rules.** Implement steering now joins a line by itself from any distance, and U-turns keep the app's own steering (pull request 91). A check of the whole project against your rules found four things to check and three to fix (pull request 95). We also merged Renato's latest work along with three fixes to the fence stop (pull request 97). A plain-language history of all of this is this document.
- **26 Dec. SureTrack from any job.** The Record button, the automatic recording and the question at field opening are gone. Every job now saves its own strips in the background, and the SureTrack lines menu lets you pick any of those jobs later. The strips were also made as accurate as an A/B curve.

### The other pull requests, grouped

Beyond passive steering, our pull requests fall into these groups. Each was merged unless noted.

- **Passive steering phases 1 to 11 and their follow-ups** (pull requests 2 to 31 and 74 to 95): the work described above. Follow-ups include: coming onto a line is not a "growing error"; the tractor's and implement's distances shown side by side; the implement's roll on the gauge; the simulator carrying yaw rate and wheels; no stop for the implement's distance off its line; round-a-bend holding its pass; learning into the simulator's own file; ground map fixes; the planter terrace fix; the elevation map overhaul; and the checks after the project-rules review.
- **Making the tools usable** (pull requests 32 to 72): Check for Updates, Delete line, Show all lines (including far AB lines), Auto Track rules, pinch zoom, quick AB, GPS_Out, the implement's antenna measures in Tool, an Implement GPS wizard step, the top-bar implement card, Android update handling, the bug report saved as a zip.
- **Keeping in step with others:** about ten pull requests that bring in Renato's and the official project's changes, fix the checks they break, and keep our own parts. We deliberately left out one of Renato's features (knowing forwards or reverse at the start with one antenna), and we kept our own removal of the "move the line" feature.
- **Housekeeping:** README, licence headers, branch cleanup, test fixes, the beta build from `develop`.
- **Not merged:** one pull request (73, a default for the implement GPS port) was closed. The NH3 toolbar picture was added then removed.

### What the chats add to the timeline

- **Plan before code.** Every phase was written down first, each had its own thread, and each ended with a review against your rules.
- **Your calls that shaped the work:**
  - Never accept anything worse than tractor-only, including flat straights.
  - Copying Twol does not work in real life, and a simple line shift is not robust.
  - Start phase 5b in a new thread to get rid of the three cases that still lost.
  - The 3-point terrace-curve miss is low priority and accepted for sharp curves.
  - Stanley steering stays off; implement steering works with Pure Pursuit only.
  - U-turns only need 10 to 15 cm.
  - No new fork for an AI-trained model.
  - "Don't change anything" when a result looked surprising and needed explaining first.
  - Fix the side hill without hurting terraces, and fix the headland starts, each in a new thread.
- **Things the chats found that the commits alone do not show:**
  - A one-fix failure at a long test (a ground-map test that missed by 0.3 cm at one commit, 7.43 against 7.15).
  - A flat pass right beside a fence was about 1 mm worse than tractor-only in phase 8. It is the main known case of "tied rather than better".
  - The side-hill trim that helped side hills but made one terrace test (12 to 19 cm in the worst moments at 12 mph) clearly worse, so it was shelved.
  - A regraded stretch of field can cost up to 10 % in the worst case with a saved map. We accepted it as an edge case.
  - AgOpenGPS's own elevation files help as much as ours if they carry the roll; files with no roll are simply ignored.

### Where we are now (24 Dec evening)

**In place and tested in the simulator:**

- Implement steering on lines and curves, on straight lines and curves (checked in the simulator), and switched on for contour and recorded routes too (not yet measured), with the planner, estimator, slope map, map preview, and on-the-job learning (ground memory, per-implement response, soft spots, and the stronger learner where a trial proves it).
- Joining a line from any distance with implement steering; U-turns and fence logic on the app's own steering.
- The simulator with the tractor's real turning, the realistic ground, and the implement's own GPS.
- The elevation map overhaul (merged to `develop` on 23 Dec).
- The temporary tuning page and live feed, ready for your brother to use.
- Field-trial tools, and a hand-test pack in the project files.

**Not yet in a beta, and not yet driven on a tractor:** the elevation overhaul, the new headland joining, the changes from the project-rules review, and the three fence-stop fixes merged on 24 Dec. The tuning page has not been tried with a real storage key either.

**Still open and honest about it:**

1. The first real-tractor drive. Nothing here has been proved on a real machine.
2. Headland starts: in most of 14 test starts the average is about twice as good as tractor-only, but the worst moments were worse by up to 6 cm and one start was far worse (27.6 against 9.7 cm). The change on 24 Dec was aimed at this; we still need field results, especially at 12 km/h and faster, and on how far the drill swings past the line when joining from the side.
3. The air seeder on a sand terrace curve (3.7 to 4.3 cm against 3 cm) and the tow-between on a side hill (about 7 cm against 5 cm) in the harder simulated world.
4. The 3-point cultivator on sharp curves (accepted).
5. A flat pass right beside a fence, where implement steering and tractor-only are tied to within about a millimetre.
6. A saved map after a regrade (up to 10 % worse in the worst moment, accepted).
7. The ground-map test that missed once by 0.3 cm in a long run; its cause has not been looked into.
8. The side-hill trim that helps side hills but hurts one terrace case; being worked on in its own thread.
9. Not yet measured: recorded routes and contour in a full rig, a front-mounted implement, and Stanley.
10. The step beside a hard fence is left on the app's normal steering because steering it for the implement swung the drill 11 cm over the fence (tractor-only: 3 cm).

**Being checked right now:** a whole-project robot test round on `develop` against the official project (11 groups, 59 parts, about 3 hours). It is meant to show whether we broke anything ordinary. It does not measure implement steering precision. At last report 45 of 59 parts were done and the screen-test group stopped early on our side; the comparison and a repeat of the differences are still to come.

**Open pull requests:** 98 (another thread's README change) and 99 (this history).

---

## What has worked, in one list

1. Planning the tractor's path from a simple model of the machine, with the ordinary steering following it.
2. Combining the two GPS receivers, tilt sensors and wheel angle to know where everything is and what is slipping.
3. A map of the ground's slope, checked all the time against the tractor's own tilt sensor, and dropped at once when they disagree.
4. Planning for a softer and a stiffer machine as well as the expected one, so a wrong guess does not hurt.
5. Handing ordinary steering back on level ground, so a flat field is no worse than before.
6. Learning on the job: the ground's memory, then each implement's own response to it, then a soft-spot rule for sandy strips.
7. Using the stronger learner only where a real trial proves it better.
8. Keeping the app's own U-turn and fence logic and handing over to implement steering as the tractor straightens onto the pass.
9. Clear stops with a reason, instead of quietly going back to plain steering.

## What has not worked (or was dropped)

1. Moving the line to follow the implement (removed in phase 1; it fights the steering).
2. Using the receivers' wander as if it were slide on level ground (the flat-straight weave; fixed by only using slides that stand out).
3. A fixed "looseness" or fixed gain for every implement. Each implement needs its own.
4. Looking further ahead (40 m): better on one world, worse on the harder one.
5. More computing power alone (more solver steps, finer steps): under half a centimetre of change.
6. Sending wheel angles straight from the planner: no better than Pure Pursuit following it.
7. A watchdog handing back to plain steering when predictions miss; partial following on level ground; an integral trim on the line; a slide following the roll reading.
8. Steering U-turns and joins for the implement from the first metre: worse in the bad moments, and it fought the app's own U-turn, fence and headland logic. Taken out whole on 23 Dec.
9. A special rule for joins from the side: the drill was still up to 8 cm off after 60 m.
10. Trusting a better forecast on its own: it can steer worse. Hence trials.
11. An AI-trained model in place of the simple learner: not reliably better, worse on the harder cases.
12. Treating the ground as "looser by a percentage": nothing gained.

## Known gaps and open risks

- **Nothing is proved on a real tractor.** The simulator is believable but unchecked against real implement GPS logs.
- **The 3-point cultivator on sharp curves** is accepted as weaker (14 to 20 cm), as it is rarely used there.
- **A tractor that loses its grip** on very steep ground at speed is not graded; it is the machine going too fast.
- **The tow-between on a side hill in the harder simulated world** misses its 5 cm target (6.7 to 7.2 cm).
- **A wrong implement antenna height** cannot be detected; the operator must enter it correctly.
- **The air seeder on a sand terrace curve in the harder simulated world** misses its 3 cm target (3.7 to 4.3 cm at 10 mph); a fix would change the core machine model, and was put on hold on 17 Dec.
- **Loose sand on side-slope bends:** stay at 8 mph or below with the planter or air seeder; the cultivator slides there at any speed.
- **A regraded stretch of field** is only noticed once the tractor is on it.
- **Joins from the side** are still not within 5 cm at 100 m for tractor-only, and for implement steering the bad moments can still be a little worse in some starts (26 of 960 by at most 0.9 cm).
- **Not yet measured:** recorded routes, contour in a full rig, a front implement, and Stanley steering (Pure Pursuit only so far).
- **Next real step:** the field trials in phase 10, then replacing simulator-only numbers with real ones.

## Where to find the details

- The plan and how each phase stands: `Plans/PASSIVE_IMPLEMENT_STEERING_PLAN.md`
- The simulator and its tests, phase by phase: `Simulators/AgOpenWeb.SlideSimulator/README.md`
- How each part works inside the app (more technical): `Docs/GPS_RECEIVERS.md`, sections "A GPS on a trailed implement",
  "The ground ahead", "The estimator", "The planner on lines", "The map preview", "Learning on the job", "The stronger
  learning" and "Steering the tractor for the implement"
