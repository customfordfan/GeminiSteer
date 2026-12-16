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
| **8a** | **Integration on lines — Receiver, supervisor & pipeline core** *(In Progress)* | Passive-steer `ToolConfig` & `ConnectionConfig` settings + JSON persistence; multi-rate (10/20/50+ Hz) `ImplementReceiverService` UDP/bridge NMEA & INS ingestion (`:2222`, `:2211`, custom UDP port) with data-quality sensors & zero-alloc ring buffer; `PassiveImplementSteerService` supervisor (field open/close terrain grid & `TerrainMapHealer` persistence, per-`(Vehicle, Tool)` pairing load/save/reset, `ImplementStateEstimator` + `RigSlipLearner` + `ImplementLineMpcController`, borrowed-roll warning, and every safety stop with zero fallback to tractor-only guidance); real `GpsPipelineService`, `GuidanceStep`, `ControlTick` / `ToolPositionService`, `BackendServices` DI, and `WebBackend` lifecycle wiring. | Desktop + shared projects build cleanly; `ArchitectureTests` & `BackendServicesTests` pass; unit tests cover multi-rate receiver ingestion, supervisor lifecycle/persistence, safety stops, and 0 B/fix steady-state hot-path allocations. |
| **8b** | **Integration on lines — Settings screen, WireCodec & HUD telemetry** | `Contracts.cs` + `SceneProjector` + `WireCodec` / `transport.js` binary/status projection of `PassiveImplementSteerTelemetry`; `RemoteServerWiring` `config.set` keys & `passiveSteer.resetLearned` command; CanvasKit web UI settings & live diagnostics (`index.html`, `js/config-panels.js`, `js/overlays.js`, `js/network.js`, `css/panels.css`, `i18n/en.json`) for enable toggle, linkage/hitch/antenna mapping, implement receiver port settings, live working-point XTE, joint angle(s), slip/$\eta$, roll/terrain source, explicit borrowed-roll warning, learned pairing status/reset, and disengage reason. | `WireCodec` round-trip tests pass; `node --check`, `i18n-extract.py --check`, and `license-headers.py --check` pass; `RemoteServer.Tests` & `ArchitectureTests` pass. |
| **8c** | **Integration on lines — Full-rig simulator targets & safety-stop gate** | End-to-end full-rig integration tests driving the real `GpsPipelineService` cycle + `ImplementReceiverService` + `PassiveImplementSteerService` + SQP MPC across all 4 linkage types at 10/20/50 Hz on AB lines and curves; automated tests triggering every safety stop & disengage reason and verifying zero tractor-only fallback plus active boundary, headland, obstacle, deadman, and fence guards. | All line/curve simulator targets met (`8°` side hill straight `12 mph` <= `5 cm` P95; `R=40 m` terrace curve `8°` side hill `4%` downhill `12 mph` <= `10 cm` P95 and <= `15 cm` entry/exit peak); every stop triggered in tests with explicit reason and zero fallback. |
| **9a** | **Everywhere else — Lead-in & pass acquisition** | Smooth implement-aware pass capture / lead-in reference acquisition ("way onto a pass") when engaging off-line or landing from a turn without jackknifing or tripping articulation/runaway bounds. | Smooth capture from lateral/heading offsets across all 4 implement types with zero jackknife or false safety trips. |
| **9b** | **Everywhere else — U-turns & S-turns beside fence** | Implement-aware U-turn and S-beside-fence planning & tracking (`UTurnStep` reference preview + implement swing clearance from boundary/fence so trailing and wide tools stay inside the boundary and land working-point-aligned on the next pass). | Simulator U-turn target met (working point off planned turn <= `20 cm`); existing boundary/headland/fence guards still fire. |
| **9c** | **Everywhere else — Recorded paths** | Passive implement MPC guidance along recorded route playback (`RecordedRouteGuide` preview adapter + route-end disengage + safety guards). | Working point tracks recorded paths on side hills within curve targets and stops cleanly at route end or safety fault. |
| **9d** | **Everywhere else — Contour guidance** | Passive implement MPC guidance in contour mode (`ContourStep` previous-pass implement working-point reference preview, guess-row tracking, and safety stops). | Contour planting guess-row error stays within target (`<= 2 in` / `5 cm` most of the time on side hills); existing guards still fire. |
| **10a** | **Field trials — Telemetry dump, replay harness & stop-reason audit** | Structured passive-steer diagnostic dump block (`system_info.txt`) and real NMEA capture replay analyzer auditing every disengage reason, roll source transition, solver timing, and working-point residual. | Every stop path emits and logs a clear operator reason; NMEA capture replay reproduces runs deterministically. |
| **10b** | **Field trials — Flat, 5 mph side-hill & planting-speed validation** | Multi-rate replay/bench validation scenarios and transient safeguards for flat ground, `5 mph` side-hill validation, and `8–12 mph` planting speed passes. | Replay and simulator runs match targets across flat, 5 mph side hill, and planting speed with zero unexplained stops. |
| **10c** | **Field trials — Multi-pass turns, headlands & contour validation** | Full working-day multi-pass scenarios combining lines, curves, headlands, U-turns, contour passes, and field close/reopen persistence checks. | Working-day runs match simulator targets across turns and contour with clean persistence and zero unexplained stops. |
| **11a** | **Stronger learning — Background sparse GP candidate** | Bounded off-hot-path sparse Gaussian process residual slip learner (`SparseGpSlipModel`) trained on Trust-Gate-accepted windows with zero-allocation hot-path evaluation. | Zero hot-path allocations, `< 0.1 ms` lookup, bounded within physics safety envelope. |
| **11b** | **Stronger learning — Prequential out-scoring gate & persistence** | Online prequential skill gate activating sparse GP predictions only in regimes where GP out-scores `OnlineLinearSlipModel`, plus pairing-profile serialization. | Used only where it out-scores linear model; never degrades on linear or noisy fields. |
