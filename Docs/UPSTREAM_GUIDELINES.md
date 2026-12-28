# Building fork changes so they can go upstream

Fork only. Build every change in this fork as if it will be a pull request to
[AgOpenGPS-Official/AgOpenWeb](https://github.com/AgOpenGPS-Official/AgOpenWeb), so that sending it
upstream later is a copy, not a rewrite. They hold for the whole project, every thread and every
change, not only the passive steering (T, 23 Dec 2026). The rules come from the official repository as of
23 Dec 2026: its `CONTRIBUTING.md`, `Plans/CONTRIBUTION_GATE_PLAN.md`, the PR template, its CI, the
commit log (2,723 of 3,384 commits on `develop` by chriskinal) and Chris's reviews on PRs #610,
#613, #888, #900/#944, #996 and #1120 (D-T25's passive implement guidance, the feature nearest ours: his
points one by one in *What #1120 shows*, from the comments T pasted on 23 Dec 2026). Renato (renatorgr) is the model: about 45 of his fork's fixes were
merged upstream as small `fix/...-official` branches rebuilt on official `develop`.

## Where code goes

The architecture rules are hard limits, held by tests that fail a PR on their own.

- **A new feature never grows `MainViewModel`.** Its state and logic go in a service of its own,
  registered once in `RemoteWiring/BackendServices.cs`, started in `WebBackend.StartServices`, stopped
  in `StopServices`. The view model keeps a field and a few forwarding lines (`ImplementGpsService`,
  `FieldProgressService`).
- **Inject, never reach for statics.** No new `ConfigurationStore.Instance` or
  `ApplicationState.Instance` users; a service takes the parts of state it reads, not
  `ApplicationState` (`ThreadingModelTests`).
- **Every service states its thread** in its class comment: who owns its state, who reads it, how a
  change crosses. Writes are checked with `OwnerThread` or `IUiDispatcher.CheckAccess`.
- **The GPS cycle is a list of steps** (`Services/Pipeline/Cycle/`): new per-fix logic is a step
  placed where its order is explained, with no allocation per fix (the hot-path budgets count bytes). A step
  owns its state, takes what it needs as declared inputs and hands its result on as a declared output; it
  never reaches into another step, and a call with a long row of arguments is not a declared input (#1120).
- **Settings are written on the host loop only** (#1120). The GPS cycle never writes `ConfigurationStore`:
  what it decides goes out with its snapshot or results, and the host loop applies it.
- **Simulator-only code stays out of the paths a real drive goes through** (#1120): it lives in the
  simulator, or behind a seam the simulator owns.
- **A setting is kept with what it belongs to** (#1120): no copy of vehicle or guidance settings inside the
  tool's; a calibration is a record of its own, keyed to the profile.
- **Pipeline computes, view model coordinates, web client renders.** No geometry in a view model or
  in `wwwroot/js/`. UI commands push intents through `IPipelineIntents`.
- **Everything in `Shared/`** unless it needs a platform API.
- **A field's state lives in the field session**: a new thing a field opens gets an open step and a
  close step, side by side in `MainViewModel.FieldSteps.cs`.
- **Every setting has one rule in `SettingRules`** (finite, range, whole, choices; #1098). A value that is
  not good is refused, the setting keeps the one it had, and nothing is clamped. The page is not trusted to
  check: the store does.
- **New data goes through the shared monitor.** A check on a receiver or a module is an `IDataSensor` read by
  `DataQualityMonitor`, never an alarm, frame or dump of its own (#944).
- **Budgets only go down.** `ArchitectureTests` hold `TestData/ArchitectureBudgets.txt`; never raise a
  budget to pass.
- **Behaviour follows AgOpenGPS** unless there is a stated reason. Name every departure, and every
  place AutoSteer is switched off: Chris decides those explicitly (#613; leaving the field never
  switches AutoSteer off, #494).
- **Warn, don't repair.** The app judges data and tells the operator; it never filters, smooths or
  silently stops (#944, which replaced #900).

## Commits

- Subject `Area: what now holds`, plain words, no `fix:`/`feat:` prefix: `Hard fence: take the rig's
  reach on each side of the pass`.
- Body: the real case that showed it (field, pass, numbers), what the app did, what it does now;
  operator wording in quotes. End with the `Co-Authored-By` line.
- One commit carries the code, its tests and its doc change together.
- One feature per commit series, never mixed with another, so it can be cut out cleanly.
- A staged feature is numbered steps, one PR each (`U-turn planner 2.3b: ...` on
  `planner/2.3b-planned-turns`).

## Tests

- A fix has a unit test that fails without it, built from the bug report dump when a harness found it.
- A feature has unit tests plus a scenario job in the harness for its area (`Docs/HARNESSES.md`),
  including a careless operator ("an operator who does everything wrong", #610).
- Test names are sentences: `Side_hill_points_land_under_the_wheels_within_2_cm`.
- Never skip or quarantine a test to go green.

## Checks upstream CI runs on every PR

The four test projects, `Tools/i18n-extract.py --check`, `Tools/license-headers.py --check`, language
files untouched, client scripts parse, the settings reader map
(`dotnet run --project Tools/settings-readers -- --write`), hot-path and host-loop budgets,
`translations-fit` for `wwwroot` changes, and `claude-md`: only chriskinal may change `CLAUDE.md`
upstream.

## Docs and files

- Update the subject's doc in `Docs/` in the same commit (`UTURN.md`, `FIELD_FILE_FORMATS.md`,
  `GPS_RECEIVERS.md`, `WEB_CLIENT.md`).
- A plan goes in `Plans/` with a `**Status:**` line and an entry in `Plans/README.md`; a done plan
  moves to `Plans/Completed/` with `git mv`.
- New `.cs`/`.js`/`.py`/`.sh` files start with the Apache 2.0 header (`Tools/license-headers.py`).
- UI text in English through `tr('…')`, then commit the regenerated `en.json`; never hand-edit a
  language file.
- Anything on disk or a wire uses `CultureInfo.InvariantCulture`.
- A new field in a wire frame goes last, and a page from before it still reads the frame.

## Fork habits that don't go upstream

- **No Fork Extras switch for new features** (decided 7 Dec 2026). Chris asked #1120 to drop its Fork Extras
  menu: a feature is switched in `FeatureSwitches`, never by a second switch system.
- **Fork tails on the Status and Config frames**: upstream frames have their own order. Keep the
  fork's encoding of a feature in one place so it can be rebuilt on upstream's frame.
- **`CLAUDE.md` as the record of each feature**: upstream CI refuses the change. Put the reasoning in
  the subject's `Docs/` file, the code comments and the PR body too.
- **U-turn changes in `YouTurnCreationService`**: upstream is replacing that code with its U-turn
  planner (`Plans/UTURN_PLANNER_BUILD_PLAN.md`, Phase 2 under way). Avoid building on it.

## Sending a change upstream

From the first sprint after Release 1 a PR is a complete package (`CONTRIBUTING.md`, "Before you open a pull
request", posted 21 Dec 2026; `Plans/CONTRIBUTION_GATE_PLAN.md`). The maintainers' own PRs go by the same
rules. Until Release 1 only defect fixes are merged there.

1. An issue the maintainers have accepted, with its scope; a PR without one is not reviewed. For a large
   steering feature Chris wants a design before code (#610).
2. One whole feature per PR, nothing delivered piecemeal; separate features in separate PRs.
3. Branch from official `develop` (`fix/...-official`, `feat/...`), the change rebuilt there.
   `CLAUDE.md` untouched.
4. The template filled: What changed (with **Why.** the field case, **How.**, **AgOpenGPS.**,
   **Cost.**), Related issue, Pre-submit checklist, Screenshots.
5. A signed clean harness round (upstream's `Docs/HARNESS_ROUND.md`): `pr-harness.yml`, run in our own public
   fork, runs all eleven harnesses on `develop` and on the branch merged into it, about 3 hours. When clean
   it adds `HarnessReports/<fix commit>/` as the last commit. The `harness-report` check fails on a confirmed
   new finding, a round older than 2 days, any commit after the report, or changed harness tooling.
6. We answer Sourcery's and Chris's points ourselves; Chris does not fix a contributor's PR.
7. Expect it to wait for the sprint whose theme it fits (`Plans/SPRINTS_AFTER_R1_PLAN.md`).

## What #1120 shows

Upstream PR #1120 (D-T25, *Passive Implement Guidance*, open, labelled enhancement) is another build of what our
implement steering does. Chris reviewed it on 21 Dec 2026. He called its approach the right one: measure the
implement, shift the tractor's line by a bounded offset, let AutoSteer steer as usual. He settles points 1 and 2
first, as they shape the rest, and offers to look at a sketch of the cycle step before code is moved. His points,
beside ours as read in the code on 23 Dec 2026:

| Chris's point | Ours |
|---|---|
| 1. A declared step in `Services/Pipeline/Cycle/`: its own state, declared inputs and output, its place in the step list explained | **Mostly**: `ImplementSteerStep` owns its state and answers through `IImplementLineSteering`. To do: `OnFix` takes 15 arguments (make them one declared input), and `ProcessCycle`'s step list does not name it; that list expects a tool-steer step after the guidance, ours runs before it and has to say why |
| 2. Settings written on the host loop only | Done: the cycle writes none; stops and what was learned go out through `ImplementSteerLink`, and `ImplementSteerService` applies them |
| 3. One `SettingRules` rule per setting, refused, never clamped (#1098) | Done |
| 4. `FeatureSwitches`, no second switch system | No Fork Extras switch, but a setting (`ImplementSteerEnabled`, off by default). **When sending**: a switch in `FeatureSwitches` |
| 5. The implement GPS (UDP 9990) read by the data-quality monitor: its arrival, fix rate and fix time as `IDataSensor`s | **To do**: `ImplementGpsReceiver` has its own checks and counters only |
| 6. No simulator-only code in the live paths | Mostly: the simulated implement is in `Services/Simulation` and arrives as a board's sentence. **To check when sending**: `GpsData.SimulatorWheelDeg`, read in the cycle, and `ImplementGpsService.TakeSimulated` |
| 7. A comment where the tool offset is set to 0 | Not ours: the offset is not set to 0 |
| 8. No vehicle and guidance settings copied into the tool's | Done: what was learned is a file per tractor and implement pair |
| 9. The licence of code taken from elsewhere confirmed in writing (there, a file in the Twol repository under another licence) | None of its code is known to be in ours; name every source when sending |

**One difference to settle with Chris first.** He approved shifting the tractor's line by a bounded offset. Ours sets
the wheel angle itself, from a model of the tractor and implement. It is not what he approved, so it needs his word,
with a sketch of the step and the measured precision, before a PR.

Also from its thread and code:

- The review is of a complete package: the change, its own tests and the signed clean harness round, at its sprint.
  Paired courses, with the steering on and off, are what he liked. **To do**: no harness drives with ours on.
- Renato's Implement GPS already listens on UDP 9990, as ours does; #1120 uses the same port. Two listeners can't
  share it, so ours can't go in beside #1120 as it is.
- #1120 needs fields in the board's sentence (G, A, D / I) that Renato's v4.5_AiO_WEB does not send. Ours needs none.

## Checklist for every change

- [ ] Its own service under `Shared/`, registered in `BackendServices`, its thread stated;
      `MainViewModel` gains only forwarding lines
- [ ] State injected; no new static `Instance` use
- [ ] A new setting has its rule in `SettingRules`; a new check on data is an `IDataSensor`
- [ ] Per-fix work a pipeline step with declared inputs and output, named in the step list, no allocation per fix
- [ ] No setting written from the GPS cycle; no simulator-only code on a path a real drive goes through
- [ ] Code taken from elsewhere named, its licence confirmed in writing
- [ ] Departures from AgOpenGPS and AutoSteer-off points named in the commit and docs
- [ ] Unit tests with sentence names; a fix's test fails without it
- [ ] A harness scenario job, with a careless operator
- [ ] The subject's `Docs/` file updated in the same commit; a plan in `Plans/` with a Status line
- [ ] Licence headers, `en.json` regenerated, settings reader map current, invariant culture
- [ ] Commits `Area: what now holds`, one feature per series, the real case in the body
- [ ] No Fork Extras switch; fork frame tails kept in one place
