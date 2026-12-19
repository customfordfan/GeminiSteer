# Predictive Passive Implement Steering: Plan of Action

Based on *Predictive passive implement steering: plan of action* (Dec 6, 2026).

## Goal and Scope

Steer the tractor so the implement's working point stays on the target path, for any implement and everywhere AutoSteer steers, by looking at the path and the ground ahead and learning the machine on the job.

### Proposed Targets

| Where | Measure | Target |
|---|---|---|
| Simulator, 8° side hill, straight, 12 mph | Working-point error, 95th percentile | 5 cm or less |
| Simulator, terrace curve R 40 m, 8° side hill, 4% downhill, 12 mph | Working-point error, 95th percentile | 10 cm or less |
| Simulator, same curve | Worst error at curve entry and exit | 15 cm or less |
| Simulator, U-turn | Working point off the planned turn | 20 cm or less |
| Field, planting | Guess row to the previous pass | Within 2 in most of the time |

---

## Requirements

### Machines and Sensors
- **Any implement:** mounted rear 3-point or front (no joint), drawbar or semi-mounted (one joint), tow-between tank (two joints).
- **Receiver:** Required on implement for any implement with a joint. Mounted implements do not need one (working point from tractor pose + hitch measurements; if fitted, it is used).
- **Tractor:** RTK and roll correction (dual antenna or IMU) required.
- **Implement roll correction:** Strongly advised. Without a sensor, tractor's roll at the spot the implement is on is borrowed from a 50 m tractor track buffer; operator is warned of accuracy cost.
- **Receiver rate:** Any rate (10, 20, 50 Hz or more), timed by receivers' own inter-fix delta time $dt$.
- **Optional inputs:** Implement roll, pitch, yaw rate, wheel angle sensor, terrain map used automatically when present and healthy.

### Paths
- Works everywhere AutoSteer steers.
- AB lines, curves, recorded paths target the guidance line itself. Contour follows previous pass.

### Learning and Data
- Works out of the box on an undriven field from physics alone.
- Learns during work, kept per vehicle and tool pair (persisted per unique tractor + implement combination, so swapping tools or tractors never contaminates learned steering or slip characteristics).
- Tractor steering misses are never learned as implement slip.
- Learned model is bounded; falls back to physics where unsure.
- Elevation logged from tractor receiver only at ground level using roll and pitch.

### Safety
- Never cover up hardware failure. Lost implement fix (> 0.3 s), lost roll, or runaway error disengages AutoSteer with reason.
- Never falls back to Pure Pursuit / plain line guidance when implement steering fails.
- Existing boundary, obstacle, and fence guards remain active.

---

## Mathematical Model

### Kinematic Motion at Speed $v$ (Cariou et al. 2010)

$$\dot\theta = \eta \frac{v \tan\delta}{L}$$

$$\dot\psi = \frac{v_h}{b} \sin(\theta_h - \psi - \beta_I)$$

- $v_h, \theta_h$: velocity magnitude and direction of the hitch pin.
- $b$: pin-to-implement-axle length.
- $\eta$: steering slip ratio ($\eta = \frac{r_{measured}}{v \tan\delta_{measured} / L}$).
- $\beta_I$: implement sideslip angle.
- $\beta_R$: tractor rear axle sideslip angle.

### Slip from Physics

$$\beta_I \approx k_g \sin\gamma_{cross} + k_c v^2 \kappa + k_p \sin\gamma_{grade} \sin\gamma_{cross} + b_I$$

- $\gamma_{cross}$: cross slope angle (falling left or right).
- $\gamma_{grade}$: longitudinal grade angle (uphill / downhill).
- $\kappa$: path/turn curvature ($1/R$).
- $v$: ground speed.
- $b_I$: hidden soil bias / draft asymmetry.
- $\beta_R$ takes the identical form with tractor-specific coefficients ($k_{g,R}, k_{c,R}, k_{p,R}, b_R$).

---

## Build Phases

| # | Phase | Builds | Gate |
|---|---|---|---|
| **1** | **Clear the ground** *(Done)* | Remove move-the-line option; ground-level elevation logging with roll and pitch. | Tests pass; no trace of move-the-line; simulated side-hill elevation lands under wheels within 2 cm. |
| **2** | **Simulator that slides** *(Done)* | Every implement type sliding (tire and opener side force, gravity, downhill push, loose ground, hidden soil bias); receivers at 10, 20, 50 Hz; with and without implement roll; SW Iowa terrace field; 100x real-time standalone loop. | Simulated slip resembles recorded implement GPS logs and Cariou et al. (2010) dynamics; 45 unit/scenario tests pass; speed multiplier >= 100x. |
| **3** | **Ground ahead** *(Done)* | Terrain surface, tractor-track memory, live map check, borrowed roll. | Map slope within 1° of IMU on 90% of mapped field; borrowed-roll error matches simulator. |
| **4** | **Estimator** *(Done)* | Kalman filter, joint angles from receivers, steering slip. | Implement 1 s ahead within 3 cm on straights; $\eta$ within 5% in sand. |
| **5** | **MPC on lines** *(Done)* | Solver, cost, Pure Pursuit model, curvature and tractor-track preview. | Under 2 ms per solve (zero allocations); beats tractor-only guidance on implement error in every scenario and fix rate; tractor steps uphill/outside curves as physics requires (64 Phase 5 tests pass). |
| **6** | **Map preview & healing** *(Done)* | 3D field map slopes in horizon prediction blended smoothly with tractor wheel-track memory and live IMU across coverage gaps; bump/noise-filtered live terrain self-healing (ignores brief bumps under 1 m while healing sustained ground changes >= 1 m) and CSV persistence so subsequent passes and future field operations use the updated ground profile. | Beats Phase 5 on rolling terrace curves across all 4 implement types and 10/20/50 Hz; no worse with wrong or unmapped field; newly cut terraces, ditches, and filled washouts auto-heal on subsequent passes; < 2 ms solve with zero allocations (52 Phase 6 tests pass; 250 total implement-steer tests pass). |
| **7** | **Learning on the job** *(Done)* | Bounded Bayesian online linear slip model (`OnlineLinearSlipModel`) for implement, tractor rear, and steering baseline $\eta$ anchored to physics priors with prequential skill fallback; steering-decoupled kinematic observer and Trust Gate (`RigSlipLearner`) rejecting hunting oscillations, WAS bias/sluggish actuator transients, and severe washout; real-time 0-allocation sync into `ImplementStateEstimator`, `SteeringSlipEstimator`, and `ImplementLineMpcController`; crash-safe per-`(Vehicle, Tool)` pairing profile persistence (`ImplementSteerPairings/` via `IImplementPairingProfileService` & `ConfigurationService`). | Closes >= 60% of RMS gap to hidden truth across all 4 implement types at 10/20/50 Hz in one simulated field; tractor steering faults leave implement slip model uncorrupted; swapping rigs loads matching pairing profile and uses nominal physics on undriven pairs; < 2 ms solve with zero heap allocations at 50 Hz (31 Phase 7 tests pass: 27 `ImplementSteer` + 4 pairing-profile service tests; 277 total `ImplementSteer` tests pass). |
| **8a** | **Integration on lines — Receiver, supervisor & pipeline core** *(Done)* | Passive-steer `ToolConfig` & `ConnectionConfig` settings + JSON persistence; multi-rate (10/20/50+ Hz) `ImplementReceiverService` UDP/bridge NMEA & INS ingestion (`:2222`, `:2211`, custom UDP port) with data-quality sensors & zero-alloc ring buffer; `PassiveImplementSteerService` supervisor (field open/close terrain grid & `TerrainMapHealer` persistence, per-`(Vehicle, Tool)` pairing load/save/reset, `ImplementStateEstimator` + `RigSlipLearner` + `ImplementLineMpcController`, borrowed-roll warning, and every safety stop with zero fallback to tractor-only guidance); real `GpsPipelineService`, `GuidanceStep`, `ControlTick` / `ToolPositionService`, `BackendServices` DI, and `WebBackend` lifecycle wiring; strict chronological `<` same-timestamp ordering (`tractor` before `implement`) and pooled `TractorTrackSpatialMemory` buckets (`List<long>(32)`). | Desktop build passes (0 warnings, 0 errors); `BackendServicesTests` (2/2), `TrackPassWidthTests` (4/4), and thread/static/lifecycle `ArchitectureTests` (3/3) pass; 61/61 `AgOpenWeb.Services.Tests` (`ImplementSteer|ImplementPairing`) pass in Debug, 33/33 `HotPath|SteadyState` pass in Release with `0 B` steady-state heap allocations; 293/293 `AgOpenWeb.Models.Tests` (`ImplementSteer|TrackPassPosition`) pass in Release. |
| **8b** | **Integration on lines — Settings screen, WireCodec & HUD telemetry** *(Done)* | `Contracts.cs` + `SceneProjector` + `WireCodec` / `transport.js` binary/status projection of `PassiveImplementSteerTelemetry`; `RemoteServerWiring` `config.set` keys & `implsteer.resetLearned` / `passiveSteer.resetLearned` command alias; CanvasKit web UI settings & live diagnostics (`index.html`, `js/config-panels.js`, `js/overlays.js`, `js/network.js`, `css/panels.css`, `i18n/en.json`) for enable toggle, linkage/hitch/antenna mapping, implement receiver port settings, live working-point XTE, joint angle(s), slip/$\eta$, roll/terrain source, explicit borrowed-roll warning, learned pairing status/reset, and disengage reason. | `ImplementSteerWireTests` passes (1/1); `node --check` passes on 31 non-vendor JS files; `Tools/i18n-extract.py --check` passes (1,328 strings); SPDX Apache-2.0 scan passes across 1,307 `.cs` files (0 missing). |
| **8c** | **Integration on lines — Full-rig simulator targets & safety-stop gate** *(Done)* | End-to-end full-rig integration tests (`Phase8LineIntegrationTests`) driving the real `GpsPipelineService` cycle + `ImplementReceiverService` + `PassiveImplementSteerService` + SQP MPC across all 4 linkage types (`FrontMounted`, `RearMounted`, `Trailing`, `TowBetweenTractor`) × all 3 rates (`10/20/50 Hz`) on AB lines (real `$PAOGI` NMEA) and `R = 40 m` terrace curves; automated tests triggering every safety stop & disengage reason (missing receiver, lost implement fix > 0.3 s, missing tractor RTK, lost tractor roll `$PANDA` 65535 sentinel, lost dedicated implement roll, tongue geometry residual, excessive articulation, runaway working-point error, reverse travel, past end of finite curve) with zero tractor-only fallback (`SpyTrackGuidance.CallCount == 0`) plus active boundary, headland lift, inner obstacle GeoStop, deadman/control-loss, and max steering speed guards. | All 12 `GateA` straight cases pass (`<= 5.0 cm` P95 on 8° side hill + 4% downhill at 12 mph); all 12 `GateB` terrace curve cases pass (`<= 10.0 cm` P95 and `<= 15.0 cm` entry/exit peak on `R = 40 m`, 8° side hill, 4% downhill, 12 mph); all safety stops trigger with explicit `DisengageReason`, PGN 254 status bit 0 = 0, and zero fallback (61/61 `Services.Tests` `ImplementSteer|ImplementPairing` pass). |
| **9a** | **Everywhere else — Lead-in & pass acquisition** *(Done)* | Zero-alloc critically-damped spatial lead-in planner (`PassLeadInPlanner`, `PassAcquisitionPhase`, `PassLeadInOptions`) integrated into `ImplementLineMpcController` / `ImplementMpcOptions` with linkage-, speed-, curvature-, and articulation-aware decay, anti-windup integrator decay while acquiring, steep-angle slip-delta guard, Frenet-shifted perturbed references, and proactive hitch articulation soft barrier (`Min(hard - 10°, 0.78 * hard)`, combined `j1 + j2` excess for TBT, weight `2500`); `PassiveImplementSteerService` + `GpsPipelineService` pass/nudge/heading/U-turn transition detection (`isInYouTurn`), live `MaxArticulationAngleDeg` barrier rebuild, skip learning during U-turns, acquisition telemetry (`AcquisitionPhase`, `LeadInReferenceOffsetM`), and closed convergence-corridor `[min(0, e_ref), max(0, e_ref)]` runaway error guard with zero fallback. | All 4 linkage types capture smoothly from lateral (`2.5–3.0 m`), heading (`±30°`), combined (`±25°`), high-articulation (`35°` landing), and `R = 40 m` curve offsets with zero jackknife or false safety trips (`Models.Tests` Release `333/333`, `Services.Tests` Release `103/103` incl. `HotPath`/`SteadyState50Hz` 0 B, `Services.Tests` Debug `74/74`, `ImplementSteerWireTests` `1/1`, Desktop build `0` errors; 2 pre-existing `MainViewModel.cs` `ArchitectureTests` failures noted). |
| **9b** | **Everywhere else — U-turns & S-turns beside fence** *(Done)* | Fixed TBT `TankRearHitchLength` in `ToolGeometry`/`ImplementSweptPath`/`RigGeometry`; added zero-outward-kick `SagittaTurnGeometry.BuildFenceSafeSTurn` (depth `R`); added `ImplementTurnClearance` evaluating standard swept path, working-point-on-path implement corners, and passive-steer tractor/tank outward swing against hard outer boundaries and non-drive-through inner obstacles; added zero-alloc `GuidanceLinePreview.ProjectHeadingAware` / `ProjectMonotonic` for Omega/Keyhole/S-turns; added `ImplementLineMpcController.BeginTurnTracking` + `isTurnPath` mode (bypassed lead-in, integrator/slip-delta decay, low-speed turn horizon, `wTractorNom = 0`, eased `wRate`/`wFfReg`, `wHitchJackknife = 2500` retained); wired `AllowFenceSafeSTurnFallback` (passive-steer only) and `TryFenceSafeSTurnRescue` into `YouTurnCreationService`; added `PassiveImplementSteerService.SolveTurnGuidance` (zero-alloc cached preview, all safety stops, zero fallback) and routed `GuidanceStep` U-turns through it when passive steer is enabled. | Simulator U-turn & Fence-Safe S-turn targets met across all 4 linkage types on flat & `8°` side hills (turn-arc peak WP error `1.43–17.03 cm <= 20 cm`, exit `<= 0.06 cm`, TBT TurnSolve `0.307 ms` mean / `0.431 ms` max / `0 B` alloc); `Models.Tests` Release `399/399`, `Services.Tests` Release `ImplementSteer|ImplementPairing|HotPath` `115/115` and `YouTurn` `630/630` (2 pre-existing skipped), `ImplementSteerWireTests` `1/1`, Desktop build `0` errors, `15/15` SPDX OK (2 pre-existing `MainViewModel.cs` `ArchitectureTests` failures; Debug `Services.Tests` blocked by unrelated concurrent `Phase9dContourIntegrationTests.cs` compile errors). |
| **9c** | **Everywhere else — Recorded paths** *(Done)* | Added zero-alloc `GuidanceLinePreview.GetSegmentStartStationM` & `ProjectMonotonicByDistance`; new `RecordedRoutePreviewAdapter` (5 cm GPS hover filter, Dubins seam trim, pre-start curve tail for mid-route resume, forward direction lock); cached `RecordedRouteGuide.GetPreviewAdapter()` + properties + `FollowCallCount` spy counter; `ImplementLineMpcController.BeginRecordedRouteAcquisition` & `useMonotonicProjection` mode with tight-arc integrator hold (`kappa > 0.04`); `IPassiveImplementSteerService` / `PassiveImplementSteerService` `SolveRecordedPathGuidance` & `UpdateRecordedPathFreeDrivePreview` with `ActiveGuidanceMode` transition resets, shared corridor runaway/borrowed-roll helpers, clean `RecordedPathEndReason` stop, and all safety guards; wired into `GuidanceStep` with zero fallback (`FollowCallCount == 0`) and `recordedPath == null` free-drive guard; added `GpsPipelineService.ActiveRecordedPath`. | All 12 `GateA` straight recorded-route cases pass (`<= 5.0 cm` P95 on 8° side hill + 4% downhill at 12 mph); all 12 `GateB` `R = 40 m` terrace curve cases pass (`<= 10.0 cm` P95, `<= 15.0 cm` entry/exit peak) and beat tractor-only; Dubins handover, off-line 2 m capture/resume, route-end stop, closed-loop lap, all safety stops + borrowed roll warning, inner obstacle GeoStop, headland lift, max speed, passive-disabled parity, and free-drive preview pass (`Models.Tests` Release `Phase9cRecordedPathTests` `15/15`, `ImplementSteer` `361/361`; `Services.Tests` Debug `Phase9c|RecordedPath` `68/68`, `Phase8|Phase9a` `70/70`, Release `HotPath&Phase9c` `1/1` at `0 B` alloc, Release `Phase9c|RecordedPath` `68/68`; `ViewModels.Tests` `RecordedPath` `12/12`; Desktop build `0` warnings / `0` errors; `10/10` SPDX OK). |
| **9d** | **Everywhere else — Contour guidance** *(Done)* | Sliding-window path rebase (`PassLeadInPlanner.ShiftStationOrigin`, `ImplementLineMpcController.RebaseSlidingPath`) preserving MPC warm-start, disturbance observer, and lead-in across 2 s contour rebuilds; `ContourGuidance.LineSameWay` + `_lastSecond` reset on `ClearReference()`; `ContourStep` implement working-point recording (ground-track chord heading, `ToolOffset = 0`, GPS timestamp), immediate initial build near existing strip, metadata (`LineVersion`, `StripNum`, `LineSameWay`), and zero tractor-only steering under passive steer; `PassiveImplementSteerService.SolveContourGuidance` + `UpdateContourFreeDrivePreview` with cached preview, fresh acquisition on engage/mode/direction/strip jump, end-of-line disengage (`ContourEndReason`), acquisition-aware runaway corridor, borrowed-roll warning, and all safety stops with zero fallback; wired through `GpsPipelineService` and `GuidanceStep`. | Straight 8° side-hill + 4% downhill contour planting at 12 mph across all 4 linkages × 10/20/50 Hz (`Gate1` 12/12: Front `0.00–0.01 cm`, Rear `0.17–0.20 cm`, Trailing `0.42–0.76 cm`, TBT `1.22–1.75 cm` P95 vs tractor-only `10.01–58.11 cm`, mid/tail `0.00–0.03 cm`); curved `R = 40 m` terrace contour on 8° side hill + 4% downhill (`Gate2` 4/4: 8 mph P50 `0.07/0.40/0.93/2.65 cm` & P95 `0.26/1.54/3.81/6.59 cm`, 12 mph P95 `0.38/1.81/4.20/6.79 cm` vs tractor-only `10.30–67.30 cm`); multi-pass chain & `+1.5 m` offset (`Gate3` 2/2), off-line lead-in across 2 s rebuilds (`Gate4`), all safety stops/end-of-line/borrowed-roll warning (`Gate5` 10/10), existing guards + `ContourAheadCheck` (`Gate6`), and `50 Hz` `0 B` alloc in Release (`Gate7`); `Phase9d` + existing contour tests `78/78` (incl. 47/47 existing contour), `Phase8|Phase9a|Phase9d` regression `101/101`, `Phase5MpcScenarioTests` Release isolated `57/57`. |
| **10a** | **Field trials — Telemetry dump, replay harness & stop-reason audit** | Structured passive-steer diagnostic dump block (`system_info.txt`) and real NMEA capture replay analyzer auditing every disengage reason, roll source transition, solver timing, and working-point residual. | Every stop path emits and logs a clear operator reason; NMEA capture replay reproduces runs deterministically. |
| **10b** | **Field trials — Flat, 5 mph side-hill & planting-speed validation** | Multi-rate replay/bench validation scenarios and transient safeguards for flat ground, `5 mph` side-hill validation, and `8–12 mph` planting speed passes. | Replay and simulator runs match targets across flat, 5 mph side hill, and planting speed with zero unexplained stops. |
| **10c** | **Field trials — Multi-pass turns, headlands & contour validation** | Full working-day multi-pass scenarios combining lines, curves, headlands, U-turns, contour passes, and field close/reopen persistence checks. | Working-day runs match simulator targets across turns and contour with clean persistence and zero unexplained stops. |
| **11a** | **Stronger learning — Background sparse GP candidate** | Bounded off-hot-path sparse Gaussian process residual slip learner (`SparseGpSlipModel`) trained on Trust-Gate-accepted windows with zero-allocation hot-path evaluation. | Zero hot-path allocations, `< 0.1 ms` lookup, bounded within physics safety envelope. |
| **11b** | **Stronger learning — Prequential out-scoring gate & persistence** | Online prequential skill gate activating sparse GP predictions only in regimes where GP out-scores `OnlineLinearSlipModel`, plus pairing-profile serialization. | Used only where it out-scores linear model; never degrades on linear or noisy fields. |
