// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Transport adapter — the ONLY file that knows the wire protocol.
//
// Binary WebSocket. Each frame is [u8 type][payload], little-endian, matching
// the server-side WireCodec. The renderer never sees this: it only gets the
// { onScene, onTick, onCoverageInit, onCoverageCells, onStatus } interface and
// plain JS objects (identical shapes to the old SignalR/JSON path), so swapping
// the wire here left the client's scripts untouched. That decoupling is the whole point.

window.RemoteTransport = {
  /**
   * @param {{ onScene?: (scene:object)=>void,
   *           onTick?:  (tick:object)=>void,
   *           onCoverageInit?: (init:object)=>void,
   *           onCoverageCells?: (cells:object)=>void,
   *           onCoverageRuns?: (runs:object)=>void,
   *           onStatusBar?:(status:object)=>void,
   *           onHello?:(clientId:string, features:number)=>void,
   *           onControlState?:(state:object)=>void,
   *           onSound?:(effectId:number)=>void,
   *           onFrame?:()=>void,
   *           onHandled?:(ms:number, isTick:boolean)=>void,
   *           onStatus?:(state:string)=>void }} handlers
   */
  create(handlers) {
    const status = s => handlers.onStatus && handlers.onStatus(s);
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const url = `${proto}//${location.host}/ws`;
    let ws = null, stopped = false;
    // Quiet-link watchdog. The host sends a Tick ten times a second, so a link that has
    // carried nothing for QUIET_MS is dead even though the socket still looks open (Wi-Fi
    // gone silent, tablet out of range: the close can take minutes to come). The page
    // then shows Disconnected instead of a frozen map that still says Operator and
    // AutoSteer ON (the host's deadman has already stopped the steering), drops the socket
    // and connects again. Armed by the first Tick: a large seed (the coverage snapshot is
    // one frame) can take several seconds to arrive on a slow link.
    // Two stages: after QUIET_WARN_MS the page stops claiming the link (status 'quiet': the
    // role no longer says Operator, since the host's deadman gives the seat away at 1.5 s);
    // after QUIET_MS it gives the socket up and connects again.
    const QUIET_WARN_MS = 800, QUIET_MS = 2500, CONNECT_MS = 30000;
    let lastFrameAt = 0, sawTick = false, quietSaid = false;

    // What the page saw of itself and its link, for the host's log: a bug report dump then
    // says why a screen went quiet (the tab hidden or frozen, its timers stopped by the
    // system: App Nap, sleep; the device offline; a link the page gave up or saw closed).
    // Kept until a link is open, so what ended one link reaches the host on the next. Each
    // says how long ago it happened: the page's clock need not agree with the host's.
    const pageId = Math.random().toString(36).slice(2, 8), loadedAt = Date.now();
    const notes = [];
    let links = 0, watchAt = Date.now(), frozenAt = 0;

    // The host's build, from the first Hello (fork only). The host serves the page it was built with, so a
    // link that comes back to another build is a page left open over an update of the host: its frames
    // may have fields this page does not read, and read at the wrong places they draw a wrong field or
    // fail. The page says so in the host's log and loads itself again, reading nothing more from that link.
    let hostBuild = null, reloading = false;
    function reloadForBuild(build) {
      reloading = true; stopped = true;
      note(`the host is another build (${(hostBuild || 'none').slice(0, 8)} -> ${(build || 'none').slice(0, 8)}): the page loads itself again`);
      try { ws && ws.close(); } catch (err) { /* already closing */ }
      location.reload();
    }
    function note(what) {
      notes.push({ at: Date.now(), what });
      if (notes.length > 30) notes.shift();
      flushNotes();
    }
    function flushNotes() {
      if (!ws || ws.readyState !== WebSocket.OPEN) return;
      const now = Date.now();
      while (notes.length) {
        const n = notes.shift(), ago = now - n.at;
        ws.send('diag.page|' + n.what + (ago >= 1000 ? ` (${secs(ago)} ago)` : ''));
      }
    }
    const secs = ms => (ms / 1000).toFixed(1) + ' s';
    document.addEventListener('visibilitychange', () => note(document.hidden ? 'hidden' : 'shown'));
    document.addEventListener('freeze', () => { frozenAt = Date.now(); note('frozen by the browser'); });
    document.addEventListener('resume', () => note('resumed' + (frozenAt ? ` after ${secs(Date.now() - frozenAt)} frozen` : '')));
    window.addEventListener('offline', () => note('the device is offline'));
    window.addEventListener('online', () => note('the device is online'));

    const TYPE = { SCENE: 1, TICK: 2, COVERAGE_INIT: 3, COVERAGE_CELLS: 4, STATUS: 5, CONTROL_STATE: 6, HELLO: 7, CONFIG: 8, PROFILES: 9, WIZARD: 10, NTRIP_PROFILES: 11, FIELD_OPS: 12, AGSHARE: 13, APP_INFO: 14, FIELD_TOOLS: 15, RECORDED_PATH: 16, BOUNDARY: 17, SOUND: 18, PONG: 19, COVERAGE_EDGE: 20, VIEW_PREFS: 21, PROMPT: 22, TOAST: 23, DRIVE_PICK: 24, HW_MSG: 25, VT: 26, VT_IMAGE: 27, NTRIP_MOUNTPOINTS: 28, WEB_CARDS: 29, HAND_TESTS: 100 /* fork only */, GPS_OUT: 101 /* fork only */, ALL_LINES: 102 /* fork only */, RESTORE_POINTS: 104 /* fork only */, COVERAGE_RUNS: 30 };
    const td = new TextDecoder();

    function decode(buffer) {
      const dv = new DataView(buffer);
      let o = 0;
      const u8 = () => dv.getUint8(o++);
      const i32 = () => { const v = dv.getInt32(o, true); o += 4; return v; };
      const i64 = () => { const v = Number(dv.getBigInt64(o, true)); o += 8; return v; };
      const f32 = () => { const v = dv.getFloat32(o, true); o += 4; return v; };
      const f64 = () => { const v = dv.getFloat64(o, true); o += 8; return v; };
      const str = () => { const n = i32(); const s = td.decode(new Uint8Array(buffer, o, n)); o += n; return s; };
      const pts = () => { const n = i32(); const a = new Array(n); for (let k = 0; k < n; k++) a[k] = { e: f32(), n: f32() }; return a; };
      const optPts = () => (u8() ? pts() : null);

      switch (u8()) {
        case TYPE.SCENE: {
          const version = i64(), originLat = f64(), originLon = f64();
          const hasField = !!u8(), fieldName = str();
          // boundaryKind: 0 = outer, else an obstacle, 1 + its choice (1 U-turn, 2 go around, 3 drive through).
          // boundaryLow: a low obstacle (a ditch), the kind's 0x10 bit (SceneProjector.LowObstacleBit; fork only).
          const bc = i32(); const boundaries = new Array(bc); const boundaryInner = new Array(bc); const boundaryKind = new Array(bc);
          const boundaryLow = new Array(bc);
          for (let k = 0; k < bc; k++) {
            const kind = u8(); boundaryKind[k] = kind & 0x0F; boundaryLow[k] = (kind & 0x10) !== 0;
            boundaryInner[k] = boundaryKind[k] > 0; boundaries[k] = pts();
          }
          const tc = i32(); const tracks = new Array(tc);
          for (let k = 0; k < tc; k++) {
            const id = str(), name = str(), type = i32(), points = pts();
            tracks[k] = { id, name, type, points };
          }
          const headland = optPts(), guidanceLine = optPts();
          const sc = i32(); const toolSections = new Array(sc);
          for (let k = 0; k < sc; k++) toolSections[k] = { left: f32(), right: f32() };
          const uTurnPath = optPts();
          const nextTrack = optPts();
          const flagCount = i32(); const flags = new Array(flagCount);
          for (let k = 0; k < flagCount; k++) flags[k] = { e: f32(), n: f32(), color: str(), name: str() };
          const imagery = u8()
            ? { minE: f64(), minN: f64(), maxE: f64(), maxN: f64(), version: i64() }
            : null;
          const tlc = i32(); const trackList = new Array(tlc);
          for (let k = 0; k < tlc; k++)
            trackList[k] = { index: i32(), name: str(), type: str(), active: !!u8(), visible: !!u8(), rowSetId: '', rowSetName: '' };
          const hsc = i32(); const headlandSegs = new Array(hsc);
          for (let k = 0; k < hsc; k++)
            headlandSegs[k] = { index: i32(), name: str(), type: str(), offset: f64(), effective: !!u8(), editLine: pts(), endA: { e: f32(), n: f32() }, endB: { e: f32(), n: f32() }, sides: f64() };
          const tsc = i32(); const tramSystems = new Array(tsc);
          for (let k = 0; k < tsc; k++)
            tramSystems[k] = { index: i32(), name: str(), refLabel: str(), width: f64(), mode: i32(), offset: f64(), direction: i32(), passCount: i32(), enabled: !!u8(), isBoundary: !!u8() };
          const tlc2 = i32(); const tramLines = new Array(tlc2);
          for (let k = 0; k < tlc2; k++) tramLines[k] = pts();
          const rpc = i32(); const recordedPaths = new Array(rpc); // #110
          for (let k = 0; k < rpc; k++) recordedPaths[k] = pts();
          const csc = i32(); const contourStrips = new Array(csc);
          for (let k = 0; k < csc; k++) contourStrips[k] = pts();
          const contourRef = optPts(), contourLocked = !!u8();
          const glc = i32(); const guideLines = new Array(glc); // #450
          for (let k = 0; k < glc; k++) guideLines[k] = pts();
          const toolPass = optPts();
          const headlandCanUndo = !!u8(); // #978
          // The way through the headland to the start of the pass (fork only): offered (entryOffer
          // names the pass it leads to) or driven (entryOffer '').
          const entryPath = optPts(), entryOffer = str();
          // The area selected on the map to see what is left to paint in it (fork only).
          const areaSelection = optPts();
          // The tram passes highlighted near the pass shown (fork only; Tool > Tram), read only when the frame has them.
          let tramPasses = [], onTramPass = false, tramEvery = 0;
          if (o + 9 <= dv.byteLength) {
            const tpc = i32(); tramPasses = new Array(tpc);
            for (let k = 0; k < tpc; k++) tramPasses[k] = pts();
            onTramPass = !!u8(); tramEvery = i32();
          }
          // SureTrack rows (from GeminiSteer), read only when the frame has them: the visible finite row paths and
          // the row set of each entry of the track list.
          let rowPaths = [];
          if (o + 4 <= dv.byteLength) {
            const rwc = i32(); rowPaths = new Array(rwc);
            for (let k = 0; k < rwc; k++) rowPaths[k] = pts();
            if (o + 4 <= dv.byteLength) {
              const rsc = i32();
              for (let k = 0; k < rsc; k++) {
                const id = str(), name = str();
                if (trackList[k]) { trackList[k].rowSetId = id; trackList[k].rowSetName = name; }
              }
            }
          }
          // SureTrack cross-width guidance, read only when the frame has it: the job in use, the passes made from
          // it and the one steered, the passes not steered, the guess-row seams and the field's jobs with lines.
          let sureTrackJob = '', sureTrackPassCount = 0, sureTrackActivePassNumber = 0;
          let sureTrackPasses = [], guessRowLines = [], sureTrackJobs = [];
          if (o + 4 <= dv.byteLength) {
            sureTrackJob = str();
            sureTrackPassCount = i32(); sureTrackActivePassNumber = i32();
            const appc = i32(); sureTrackPasses = new Array(appc);
            for (let k = 0; k < appc; k++) sureTrackPasses[k] = pts();
            const grlc = i32(); guessRowLines = new Array(grlc);
            for (let k = 0; k < grlc; k++) guessRowLines[k] = pts();
            const jobc = i32(); sureTrackJobs = new Array(jobc);
            for (let k = 0; k < jobc; k++)
              sureTrackJobs[k] = { name: str(), workType: str(), lastWorked: str() };
          }
          handlers.onScene && handlers.onScene({
            version, originLat, originLon, fieldName, hasField, boundaries, boundaryInner, boundaryKind, boundaryLow, tracks,
            headland, guidanceLine, toolSections, uTurnPath, nextTrack, flags, imagery, trackList,
            headlandSegs, tramSystems, tramLines, recordedPaths, contourStrips, contourRef, contourLocked,
            guideLines, toolPass, headlandCanUndo, entryPath, entryOffer, areaSelection, tramPasses, onTramPass, tramEvery, rowPaths,
            sureTrackJob, sureTrackPassCount, sureTrackActivePassNumber, sureTrackPasses, guessRowLines, sureTrackJobs,
          });
          break;
        }
        case TYPE.TICK: {
          const sceneVersion = i64();
          const pose = { e: f64(), n: f64(), heading: f32(), speed: f32() };
          const fix = u8();
          const sn = i32(); const sections = new Array(sn);
          for (let k = 0; k < sn; k++) sections[k] = u8(); // ColorCode 0..5 (see SECTION_COLORS)
          const crossTrackError = f32(), guidanceActive = !!u8(), lineLabel = str();
          const atn = str();
          const tool = { e: f64(), n: f64(), heading: f32(), ready: !!u8() };
          // Operational state for the right-nav toolbar.
          const op = {
            autoSteer: !!u8(), autoSteerAvail: !!u8(), contour: !!u8(),
            sectionAuto: !!u8(), sectionManual: !!u8(), youturn: !!u8(),
            turnLeft: !!u8(), distToTrigger: f32(), trackClosed: !!u8(),
          };
          const roll = f32();
          // Bottom-nav field-tools (Phase 8).
          const tools = {
            headlandOn: !!u8(), sectionInHeadland: !!u8(), autoTrack: !!u8(),
            skipRows: u8(), skipMode: u8(), tramMode: u8(),
          };
          const headlandDist = f32(), headlandWarn = !!u8();
          const steerAngleError = f32();
          // Diagnostic-chart scalars (Tools panel charts).
          const chartSetSteer = f32(), chartActualSteer = f32(), chartPwm = f32(), chartImuHeading = f32();
          const hitchE = f64(), hitchN = f64();
          const vehicleSteerAngle = f32();
          const hostMs = f64(); // host monotonic build time — the interp timeline
          op.executing = !!u8(); // #50 — u-turn arc executing (blocks on-screen U-turn/Lateral)
          op.passNumber = i32(); // guidance pass offset (0 = on reference) — reference gate + label
          op.nudgeOffset = f32(); // driver-relative line nudge (m, +right) — AB flyout readout (#93)
          op.refNudgeMoved = f32(); // Ref Nudge panel: track moved since it opened (m, +right) — #489
          op.refNudgePending = !!u8(); // ... and it is not saved yet
          op.smoothOpen = !!u8(); // Smooth Curve panel open on the selected curve (#929)
          op.smoothCount = u8();  // ... and its amount (0 = the curve as saved)
          const hasGoal = !!u8(); const goalE = f64(), goalN = f64();
          const goal = hasGoal ? { e: goalE, n: goalN } : null; // Pure Pursuit target (#95)
          op.reverse = !!u8(); // #125 — vehicle reversing
          op.moduleNotSteering = !!u8(); // #126 — engaged, module reports not steering
          const chartGpsHeading = f32(); // #111 — heading chart, GPS fix-to-fix
          tools.tramLights = u8(); // #451 — bit 0/1 R/L on a tram, 2/3 R/L forced, 4 show
          op.outOfBounds = !!u8(); // #494 — pivot outside the field: red boundary, orange frame
          op.contourAhead = u8();    // contour: 0 clear, 1 the line turns back, 2 runs over sprayed ground, 3 ends
          op.contourAheadM = f32();  // ... that far ahead along the line (m): take over
          // The real implement from its own GPS (fork only, UDP 9990): ready 0 none (no pose without RTK), 1 paired and
          // RTK fixed, 2 nearest fix or RTK float (drawn pale); then
          // its working centre across / along the model's (m, + right, + ahead), its heading less the model's (deg),
          // the antenna the same way, and the fix's age (s). Always sent.
          let implementPose = null;
          if (o < dv.byteLength) {
            const ready = u8();
            const ip = { ready, across: f32(), along: f32(), headingDiff: f32(), antAcross: f32(), antAlong: f32(), age: f32(),
              hitchAcross: NaN, hitchAlong: NaN };
            if (ready) implementPose = ip;
          }
          // ... and its roll for the roll gauge (deg, + right side down; NaN while it is not heard), pose or not.
          // Read only when the frame has it (a host from before it ends with the pose).
          const implementRoll = o + 4 <= dv.byteLength ? f32() : NaN;
          // a tow-between tool's hitch on the cart against the model's working centre (m; NaN otherwise), when the frame
          // has it (fork only, after the roll)
          if (o + 8 <= dv.byteLength) {
            const hitchAcross = f32(), hitchAlong = f32();
            if (implementPose) { implementPose.hitchAcross = hitchAcross; implementPose.hitchAlong = hitchAlong; }
          }
          handlers.onTick && handlers.onTick({
            sceneVersion, pose, fix, sections, crossTrackError, guidanceActive, lineLabel,
            activeTrackName: atn.length ? atn : null, tool, op, roll, tools,
            headlandDist, headlandWarn, steerAngleError,
            chartSetSteer, chartActualSteer, chartPwm, chartImuHeading,
            hitchE, hitchN, vehicleSteerAngle, hostMs, goal, chartGpsHeading, implementPose, implementRoll,
          });
          break;
        }
        case TYPE.STATUS: {
          const fixQuality = i32(), fixText = str(), age = f32(), sats = i32();
          const isMetric = !!u8();
          const gpsOk = !!u8(), imuOk = !!u8(), autoSteerOk = !!u8(), machineOk = !!u8();
          const imuIp = str(), autoSteerIp = str(), machineIp = str();
          const gpsConf = !!u8(), imuConf = !!u8(), autoSteerConf = !!u8(), machineConf = !!u8();
          const jobName = str(), workedAreaSqM = f64();
          const lat = f64(), lon = f64(), altitude = f32(), hdop = f32();
          const simEnabled = !!u8(), simSpeedKph = f32(), simSteerAngle = f32(), sim10x = !!u8();
          const actualSteerAngle = f32(), sensorPercent = f32(), setSteerAngle = f32(),
                freeDriveAngle = f32(), steerFreeDrive = !!u8();
          const swCollecting = !!u8(), swSamples = i32(), swMean = f32(), swMedian = f32(),
                swStdDev = f32(), swOffsetDeg = f32(), swConfidence = f32(), swValid = !!u8();
          // Network IO panel (append-only).
          const gpsIp = str(), moduleSubnet = str(), hostIps = str();
          const ntripConnected = !!u8(), ntripStatus = str(), ntripBytes = f64();
          const ntripDestination = str(), ntripUnicast = !!u8(), rtcmBroadcast = !!u8(), ntripEnabled = !!u8();
          const ntripTestStatus = str();
          const simPanelVisible = !!u8();
          const driftEasting = f32(), driftNorthing = f32();
          const unsavedCoveragePrompt = !!u8();
          // Dev diagnostics row (append-only): overlay gate + host control-loop latency (ms).
          const devOverlay = !!u8(), gpsToPgnLatencyMs = f32();
          // GPS source (append-only, #157): incoming sentence + Dual-on-without-dual-heading.
          const gpsSentence = str(), dualHeadingMissing = !!u8();
          // NTRIP RTCM stream (append-only): totals + per-type rows; null with no session.
          let ntripRtcm = null;
          if (u8()) {
            ntripRtcm = { sessionSeconds: f32(), messages: i32(), checksumFailures: i32(), bytesSkipped: i32(),
                          notSent: i32(), unframed: !!u8(), types: [] };
            for (let k = i32(); k > 0; k--)
              ntripRtcm.types.push({ type: i32(), count: i32(), every: f32(), last: f32() });
          }
          // System Data card (append-only): attitude, heading sources (NaN = none), sentence
          // rate + counters, and the latest raw sentences; null before any GPS data.
          let systemData = null;
          if (u8()) {
            systemData = { pitch: f32(), yawRate: f32(), imuHeading: f32(), dualHeading: f32(), fixToFixHeading: f32(),
                           rateHz: f32(), missed: i32(), rejected: i32(), sentences: [] };
            for (let k = u8(); k > 0; k--)
              systemData.sentences.push({ type: str(), text: str(), age: f32() });
            systemData.badChecksum = i32(); systemData.unknownSentence = i32();
            systemData.joinedLines = i32(); systemData.droppedBytes = i32(); systemData.source = str();
            systemData.incompleteEpochs = i32();
          }
          // GPS data lost (append-only): the host's debounced flag.
          const gpsLost = !!u8();
          // ISOBUS task controller (append-only, #312); null while none is heard.
          // reported = the implement's own section states, one boolean per section.
          let isobus = null;
          if (u8()) {
            const sectionControl = !!u8(), sections = u8(), clients = u8();
            const lo = dv.getUint32(o, true), hi = dv.getUint32(o + 4, true); o += 8;
            const reported = [];
            for (let i = 0; i < sections && i < 64; i++)
              reported.push(((i < 32 ? lo >>> i : hi >>> (i - 32)) & 1) === 1);
            isobus = { sectionControl, sections, clients, reported };
          }
          // Field data card (append-only, #321); null with no field open. m² and m; the work
          // rate of the sections that are on in ha/h; the ground inside the field painted and
          // still to paint (m²), the job's pace (ha/h) and the time left (s); the area selected
          // on the map: inside the field, still to paint (m²), its time left (s); NaN when not
          // known (fork). The job's work time and its time with a section on come in the frame's
          // tail (below).
          let fieldData = null;
          if (u8()) {
            const f64 = () => { const v = dv.getFloat64(o, true); o += 8; return v; };
            fieldData = { boundaryAreaSqM: f64(), actualAreaSqM: f64(), tripAreaSqM: f64(), tripDistanceM: f64(),
              workRateHaPerHour: f64(), paintedInsideSqM: f64(), unpaintedSqM: f64(), paceHaPerHour: f64(),
              timeLeftS: f64(), selInsideSqM: f64(), selUnpaintedSqM: f64(), selTimeLeftS: f64() };
          }
          // Network IO: PGN 100 sent (append-only, #337).
          const sendCorrectedPosition = !!u8();
          // Network IO: the subnet the scan came from (append-only, #334).
          const scanReplySubnet = str();
          // NTRIP session (append-only): null without a client. state: 0 Stopped, 1 Connecting,
          // 2 Connected, 3 Streaming, 4 Waiting, 5 GaveUp; lastError: NtripCategory, -1 none.
          let ntripSession = null;
          if (u8()) {
            ntripSession = { usingFallback: !!u8(), mainIsBack: !!u8(), hasFallback: !!u8(), profilePerField: !!u8(),
              state: u8(), lastError: i32(), attempts: i32(), retrySeconds: f32(), notice: str(), profile: str(), service: str() };
          }
          // The simulator moves the real steering, a bench test (append-only).
          const simDrivesSteering = !!u8();
          // Sprayer readout (append-only): PGN 160 from the machine module; null until heard.
          // alarms = SprayerAlarms bits. moduleChecks: PGN 161 from the module, which checks the
          // sprayer with its own settings; rateLha, targetLha, pressureNeededBar, minPressureBar,
          // maxPressureBar are then its values (NaN = none).
          let sprayer = null;
          if (u8()) {
            const f64 = () => { const v = dv.getFloat64(o, true); o += 8; return v; };
            sprayer = { pressureBar: f32(), flowLpm: f32(), totalLitres: f64(), masterOn: !!u8(), sections: u8(),
                        openWidthM: f32(), alarms: u8(),
                        moduleChecks: !!u8(), rateLha: f32(), targetLha: f32(), pressureNeededBar: f32(),
                        minPressureBar: f32(), maxPressureBar: f32() };
          }
          // Tuning on the line (append-only, fork): null until the panel is first used.
          // stage: 0 idle, 1 waiting, 2 measuring, 3 result, 4 accepted, 5 stopped, 6 failed.
          let lineTune = null;
          if (o < dv.byteLength && u8()) {
            // way: 1 Stanley, 0 Pure Pursuit. "Both ways compared" is the frame's tail (below); the builds between
            // fork #541 and its review's fix put it in this byte's bit 1.
            const stage = u8(), way = u8();
            lineTune = { stage, stanley: !!(way & 1), both: !!(way & 2), tried: u8(), description: str(), result: str(), measurements: str() };
          }
          // Modules found on two network links (append-only): one is now (nothing from it is
          // used), and each found since the start. kind: 0 unknown, 1 cable, 2 Wi-Fi.
          const onTwoLinks = o < dv.byteLength && !!u8();
          const secondLinks = [];
          for (let k = o < dv.byteLength ? u8() : 0; k > 0; k--) secondLinks.push({ module: str(), linkA: str(), kindA: u8(), linkB: str(), kindB: u8(), notUsed: i32(), now: !!u8() });
          // The data quality sensors (append-only, #922). finding: 0 no data, 1 even, 2 gaps,
          // 3 bursts, 4 in order, 5 out of order, 6 at rate, 7 slow, 8 whole, 9 damaged; nominalHz
          // 0 = not known (7: the rate expected); amount: per cent missing (gaps), the number
          // in the last minute (out of order, damaged).
          const dataQuality = [];
          for (let k = u8(); k > 0; k--)
            dataQuality.push({ name: str(), finding: u8(), faulty: !!u8(), rateHz: f32(), nominalHz: f32(), amount: f32() });
          // A GPS on a trailed implement, UDP 9990 (fork only; null with it off): ImplementGpsDto's order.
          let implementGps = null;
          if (o < dv.byteLength && u8()) {
            implementGps = {
              listening: !!u8(), error: str(), sender: str(), sentence: str(), heard: !!u8(), rateHz: f32(),
              fixQuality: i32(), sats: i32(), age: f32(), paired: !!u8(), timeDiffS: f32(),
              receiverHeading: f32(), rollRaw: f32(), rollUsed: f32(),
              hasPose: !!u8(), across: f32(), along: f32(), headingDiff: f32(), receiverHeadingDiff: f32(),
              why: str(), refused: i32(), logFile: str(), logRows: i32(),
              antennaHeight: f32(), antennaRight: f32(), rollInvert: !!u8(), rollZero: f32(), behindPin: f32(), trailed: !!u8(),
              lost: i32(), repeated: i32(), otherSender: str(), fromOthers: i32(),
              workInput: 0, workUse: 0, towBetween: false, antennaBehindHitch: 0,
              turnStep: 0, turnFirst: NaN, turnLeft: 0, turnChecks: 0, turnOff: NaN, turnAcross: NaN, turnAlong: NaN,
              sectionsOn: false, sectionsByGps: false, sectionsAcross: 0, sectionsWhy: 0, sectionsSet: false,
            };
            // Each later group is read only when the frame has it: ImplementGps ends the Status frame, so a page newer
            // than its host (the host updated back, a page kept open) finds the frame ending here, where reading on
            // would run past its end and every Status frame after it would fail.
            // The board's WORK input (0 not known, 1 open, 2 closed) and its use (0 off, 1 Tool's work switch off,
            // 2 in work, 3 not in work, 4 not in work: not known).
            if (o < dv.byteLength) { implementGps.workInput = u8(); implementGps.workUse = u8(); }
            // 10 bytes no longer used (u8, f32, f32, u8), skipped when the frame has them.
            if (o < dv.byteLength) o += 10;
          }
          // The frame's tail (fork only): fields added to parts of the frame older pages already read. Each is read
          // only when the frame has it (a host older than this page ends before it), in WireCodec's order.
          // Tuning on the line compares both ways.
          const lineTuneBoth = o < dv.byteLength && !!u8();
          if (lineTune && lineTuneBoth) lineTune.both = true;
          // The job's work time and its time with a section on, seconds (the field card's rows; NaN with no field).
          if (o + 16 <= dv.byteLength) {
            const workS = f64(), sectionsOnS = f64();
            if (fieldData) { fieldData.workS = workS; fieldData.sectionsOnS = sectionsOnS; }
          }
          // The implement's roll zero by turning round: its step (0 not started, 1 first way, 2 turn round, 3 second
          // way), the first way's roll as sent and the seconds of the way being measured still to go.
          if (o + 9 <= dv.byteLength) {
            const turnStep = u8(), turnFirst = f32(), turnLeft = f32();
            if (implementGps) { implementGps.turnStep = turnStep; implementGps.turnFirst = turnFirst; implementGps.turnLeft = turnLeft; }
          }
          // Its card's live checks (bits: 1 heard, 2 RTK fixed, 4 the antennas' heading, 8 standing still, 16 turned
          // round, 32 on the first way's spot), how far its heading is from the first way's turned round (+ right) and its
          // centre line from the first way's, across and along (NaN before the first way is measured).
          if (o + 13 <= dv.byteLength) {
            const turnChecks = u8(), turnOff = f32(), turnAcross = f32(), turnAlong = f32();
            if (implementGps) Object.assign(implementGps, { turnChecks, turnOff, turnAcross, turnAlong });
          }
          // Where a trailed implement's sections are placed: the option in use (bit 0), by its GPS now (bit 1), with the
          // option in use and its GPS not followed why (bits 2 to 4, ImplementSectionsWhy), the option ticked, in use or
          // not (bit 5: its box), and the working centre against the model's (metres, + right).
          if (o + 5 <= dv.byteLength) {
            const sections = u8(), sectionsAcross = f32();
            if (implementGps) {
              implementGps.sectionsOn = !!(sections & 1); implementGps.sectionsByGps = !!(sections & 2);
              implementGps.sectionsWhy = (sections >> 2) & 7;
              implementGps.sectionsSet = !!(sections & 32);
              implementGps.sectionsAcross = sectionsAcross;
            }
          }
          // Smart WAS: the share of its samples kept taken with a section on (NaN with none) and the samples left out
          // because the tractor's path was not straight around them.
          let swSectionOn = NaN, swNotStraight = 0;
          if (o + 8 <= dv.byteLength) { swSectionOn = f32(); swNotStraight = i32(); }
          // Smart WAS: the samples left out for the GPS fix (turned down for its quality or HDOP, moved by the RTK hold);
          // null from a host from before it.
          let swNoFix = null;
          if (o + 4 <= dv.byteLength) swNoFix = i32();
          // The implement's own steer angle in work (fork): Smart WAS's readings told apart by the work switch (bit 0),
          // the ones in work giving an angle (bit 1), how many, the angle and how sure, those left out just after the
          // implement went in or out, what the work switch says for the steering now (0 not told apart, 1 lifted,
          // 2 in work, 3 just changed) and the angle added now; null from a host from before it.
          let steerTrim = null;
          if (o + 22 <= dv.byteLength) {
            const flags = u8(), workSamples = i32(), trimDeg = f32(), trimConfidence = f32(), settling = i32();
            const workNow = u8(), appliedDeg = f32();
            steerTrim = { splits: !!(flags & 1), valid: !!(flags & 2), workSamples, trimDeg, trimConfidence, settling,
              workNow, appliedDeg };
          }
          // The ground painted (m²) and the work (seconds) since AgOpenWeb was opened, over every field and job (the field
          // card's Session area and Session work time; NaN with no field); not known from a host from before them.
          if (o + 16 <= dv.byteLength) {
            const sessionSqM = f64(), sessionWorkS = f64();
            if (fieldData) { fieldData.sessionSqM = sessionSqM; fieldData.sessionWorkS = sessionWorkS; }
          }
          // The tractor's roll zero by turning round, for the Tractor Roll Zero card: where the run under way was started
          // (0 none, 1 the steer wizard, 2 the card; 255 a host without it), its step (0 not started, 1 first way, 2 turn
          // round, 3 second way), the first way's roll as sent, the seconds to go, the checks (as the implement's card's,
          // 64 its roll read), the heading from turned round (+ right) and the rear axle from the first spot, across and
          // along (NaN before the first way); null from a host from before it.
          let tractorTurn = null;
          if (o + 23 <= dv.byteLength) {
            const place = u8(), step = u8(), first = f32(), left = f32(), checks = u8(), off = f32(), across = f32(), along = f32();
            tractorTurn = { place, step, first, left, checks, off, across, along };
          }
          // The implement GPS's tool is a tow-between one, and its antenna's place behind the cart's hitch (m).
          if (o + 5 <= dv.byteLength) {
            const towBetween = !!u8(), antennaBehindHitch = f32();
            if (implementGps) { implementGps.towBetween = towBetween; implementGps.antennaBehindHitch = antennaBehindHitch; }
          }
          // The simulator drives with realistic roll, pitch and side draft (phase 7b).
          const simRealistic = o < dv.byteLength && !!u8();
          // Steering the tractor for the implement (phase 8): null with it off.
          let implementSteer = null;
          if (o < dv.byteLength && u8()) {
            const flags = u8(), whyNot = str();
            const measured = f32(), predicted = f32(), confidence = f32(), mapTrust = f32(), learnedGain = f32(), solveMs = f32();
            const n = i32(); const path = new Array(n);
            for (let k = 0; k < n; k++) { const e = f32(), nn = f32(); path[k] = [e, nn]; }
            const average = o + 4 <= dv.byteLength ? f32() : NaN; // the implement's average distance, either side
            const borrowedRoll = o + 4 <= dv.byteLength ? f32() : NaN; // the roll borrowed for it (no roll sensor)
            implementSteer = {
              on: !!(flags & 1), steering: !!(flags & 2), settled: !!(flags & 4), mapUsed: !!(flags & 8),
              learningUsed: !!(flags & 16), rollBorrowed: !!(flags & 32), tractorRoll: !!(flags & 64),
              whyNot, measured, predicted, confidence, mapTrust, learnedGain, solveMs, path, average, borrowedRoll,
            };
          }
          // The implement receiver's own fix, for its card on the top bar (fork only; the frame's last part).
          if (o < dv.byteLength && u8() && implementGps) {
            implementGps.latitude = f64(); implementGps.longitude = f64();
            implementGps.altitude = f32(); implementGps.hdop = f32();
          }
          // The host control loop's delivered rate (official #1074; the frame's tail, last): measured Hz, requested Hz,
          // the worst gap between ticks in the last second (ms), and whether it is running but silent. 0 Hz means
          // "not measured yet" unless that last flag says otherwise; 0 from a host from before it.
          let controlLoopHz = 0, controlLoopTargetHz = 0, controlLoopWorstMs = 0, controlLoopStalled = false;
          if (o + 13 <= dv.byteLength) {
            controlLoopHz = f32(); controlLoopTargetHz = f32(); controlLoopWorstMs = f32();
            controlLoopStalled = !!u8();
          }
          // The installer lock (fork only; after the control loop's fields): a PIN set, locked now, waiting after
          // wrong PINs (bits 1, 2, 4), the parts the installer chose (InstallerLockItem bits), the seconds until it locks
          // again (NaN while locked) and the seconds to wait; null from a host from before it (nothing locked).
          let installerLock = null;
          if (o + 13 <= dv.byteLength) {
            const flags = u8(), items = dv.getUint32(o, true); o += 4;
            const relockS = f32(), waitS = f32();
            installerLock = { pinSet: !!(flags & 1), locked: !!(flags & 2), waiting: !!(flags & 4), items, relockS, waitS };
          }
          // The distance to the corrections' base (m; NaN while not known) and whether it is a virtual one, worked out by
          // the network near the tractor (fork only; the frame's tail, last); NaN from a host from before it.
          let baseDistanceM = NaN, baseIsVirtual = false, baseByRadio = false;
          if (installerLock && o + 5 <= dv.byteLength) {
            baseDistanceM = f32(); baseIsVirtual = !!u8();
            if (o < dv.byteLength) baseByRadio = !!u8(); // ... and whether the corrections come by radio
          }
          // Why AutoSteer and the sections are held off without the implement's receiver, '' while they are not (last).
          const receiverHold = installerLock && o < dv.byteLength ? str() : '';
          handlers.onStatusBar && handlers.onStatusBar({
            fixQuality, fixText, age, sats, isMetric,
            gpsOk, imuOk, autoSteerOk, machineOk, imuIp, autoSteerIp, machineIp,
            gpsConf, imuConf, autoSteerConf, machineConf, jobName, workedAreaSqM,
            lat, lon, altitude, hdop,
            simEnabled, simSpeedKph, simSteerAngle, sim10x,
            actualSteerAngle, sensorPercent, setSteerAngle, freeDriveAngle, steerFreeDrive,
            swCollecting, swSamples, swMean, swMedian, swStdDev, swOffsetDeg, swConfidence, swValid, swSectionOn, swNotStraight, swNoFix, steerTrim, tractorTurn,
            gpsIp, moduleSubnet, hostIps, ntripConnected, ntripStatus, ntripBytes, ntripDestination, ntripUnicast, rtcmBroadcast, ntripEnabled, ntripTestStatus,
            simPanelVisible, driftEasting, driftNorthing, unsavedCoveragePrompt,
            devOverlay, gpsToPgnLatencyMs, gpsSentence, dualHeadingMissing, ntripRtcm, systemData,
            gpsLost, isobus, fieldData, sendCorrectedPosition, scanReplySubnet, ntripSession, simDrivesSteering, sprayer,
            lineTune, onTwoLinks, secondLinks, dataQuality, implementGps, simRealistic, implementSteer,
            controlLoopHz, controlLoopTargetHz, controlLoopWorstMs, controlLoopStalled, installerLock,
            baseDistanceM, baseIsVirtual, baseByRadio, receiverHold,
          });
          break;
        }
        case TYPE.NTRIP_PROFILES: {
          const pc = i32(); const profiles = new Array(pc);
          for (let k = 0; k < pc; k++) {
            const id = str(), name = str(), casterHost = str(), casterPort = i32(), mountPoint = str();
            const username = str(), password = str(), autoConnect = !!u8(), isDefault = !!u8();
            const ac = i32(); const associatedFields = new Array(ac);
            for (let j = 0; j < ac; j++) associatedFields[j] = str();
            let fallback = null;
            if (u8()) fallback = { host: str(), port: i32(), mount: str(), username: str(), password: str(), autoSwitch: !!u8(), after: i32() };
            profiles[k] = { id, name, casterHost, casterPort, mountPoint, username, password, autoConnect, isDefault, associatedFields, fallback };
          }
          const af = i32(); const availableFields = new Array(af);
          for (let k = 0; k < af; k++) availableFields[k] = str();
          handlers.onNtripProfiles && handlers.onNtripProfiles({ profiles, availableFields });
          break;
        }
        case TYPE.WEB_CARDS: {
          const n = i32(); const cards = new Array(n);
          for (let k = 0; k < n; k++) cards[k] = { name: str(), url: str() };
          const scan = { seq: i32(), status: str(), networks: str() };
          const np = i32(); scan.pages = new Array(np);
          for (let k = 0; k < np; k++) scan.pages[k] = { title: str(), url: str() };
          handlers.onWebCards && handlers.onWebCards(cards, scan);
          break;
        }
        case TYPE.HAND_TESTS: { // fork only: the guided hand tests, one JSON object (HandTestService)
          let ht = null;
          try { ht = JSON.parse(str()); } catch (e) { console.warn('hand tests frame', e); }
          if (ht) handlers.onHandTests && handlers.onHandTests(ht);
          break;
        }
        case TYPE.GPS_OUT: { // fork only: GPS_Out started with the app, one JSON object (GpsOutService)
          let go = null;
          try { go = JSON.parse(str()); } catch (e) { console.warn('gps out frame', e); }
          if (go) handlers.onGpsOut && handlers.onGpsOut(go);
          break;
        }
        case TYPE.ALL_LINES: { // fork only: every saved line, for the show-all-lines view
          const n = i32(); const lines = new Array(n);
          for (let k = 0; k < n; k++) {
            const index = i32(), name = str(), type = i32(), visible = !!u8(), active = !!u8();
            lines[k] = { index, name, type, visible, active, points: pts() };
          }
          handlers.onAllLines && handlers.onAllLines(lines);
          break;
        }
        case TYPE.RESTORE_POINTS: { // fork only: File › Restore Settings, one JSON object (RestorePointService)
          let rp = null;
          try { rp = JSON.parse(str()); } catch (e) { console.warn('restore points frame', e); }
          if (rp) handlers.onRestorePoints && handlers.onRestorePoints(rp);
          break;
        }
        case TYPE.NTRIP_MOUNTPOINTS: {
          const seq = i32(), forService = str(), status = str();
          const n = i32(); const items = new Array(n);
          for (let k = 0; k < n; k++) items[k] = { mount: str(), name: str(), format: str(), systems: str(), country: str(), km: f32(), needsPosition: !!u8() };
          handlers.onNtripMountpoints && handlers.onNtripMountpoints({ seq, forService, status, items });
          break;
        }
        case TYPE.FIELD_OPS: {
          const fc = i32(); const fields = new Array(fc);
          for (let k = 0; k < fc; k++) fields[k] = { name: str(), hasDistance: !!u8(), distanceKm: f64(), areaHa: f64() };
          const jc = i32(); const jobs = new Array(jc);
          for (let k = 0; k < jc; k++) jobs[k] = { fieldName: str(), taskName: str(), workType: str(), status: i32(), lastOpened: str(), notes: str() };
          const wc = i32(); const workTypes = new Array(wc); for (let k = 0; k < wc; k++) workTypes[k] = str();
          const ic = i32(); const isoFiles = new Array(ic); for (let k = 0; k < ic; k++) isoFiles[k] = str();
          const kc = i32(); const kmlFiles = new Array(kc); for (let k = 0; k < kc; k++) kmlFiles[k] = str();
          const activeField = str();
          handlers.onFieldOps && handlers.onFieldOps({ fields, jobs, workTypes, isoFiles, kmlFiles, activeField });
          break;
        }
        case TYPE.AGSHARE: {
          const serverUrl = str(), apiKey = str(), enabled = !!u8(), status = str(), busy = !!u8();
          const lc = i32(); const localFields = new Array(lc);
          for (let k = 0; k < lc; k++) localFields[k] = { name: str(), hasBoundary: !!u8() };
          const cc = i32(); const cloudFields = new Array(cc);
          for (let k = 0; k < cc; k++) cloudFields[k] = { id: str(), name: str(), areaHa: f64() };
          handlers.onAgShare && handlers.onAgShare({ serverUrl, apiKey, enabled, status, busy, localFields, cloudFields });
          break;
        }
        case TYPE.APP_INFO: {
          const version = str(), gitHash = str(), currentLanguage = str();
          const lc = i32(); const languages = new Array(lc);
          for (let k = 0; k < lc; k++) languages[k] = { code: str(), name: str() };
          const dc = i32(); const directories = new Array(dc);
          for (let k = 0; k < dc; k++) directories[k] = { name: str(), path: str(), exists: !!u8() };
          const hc = i32(); const hotkeys = new Array(hc);
          for (let k = 0; k < hc; k++) hotkeys[k] = { action: str(), key: str(), label: str() };
          const gc = i32(); const logs = new Array(gc);
          for (let k = 0; k < gc; k++) logs[k] = { time: str(), level: i32(), message: str() };
          const bugReportStatus = str(), bugReportSendStatus = str();
          // The frame's tail (fork only): the host's system, for Help › Check for Updates. A host from before it ends here.
          const platform = o < dv.byteLength ? str() : '';
          handlers.onAppInfo && handlers.onAppInfo({ version, gitHash, currentLanguage, languages, directories, hotkeys, logs, bugReportStatus, bugReportSendStatus, platform });
          break;
        }
        case TYPE.FIELD_TOOLS: {
          const ic = i32(); const importFields = new Array(ic);
          for (let k = 0; k < ic; k++) importFields[k] = str();
          handlers.onFieldTools && handlers.onFieldTools({ importFields });
          break;
        }
        case TYPE.RECORDED_PATH: {
          const rc = i32(); const recFiles = new Array(rc);
          for (let k = 0; k < rc; k++) recFiles[k] = str();
          const isRecording = !!u8(), isPlaying = !!u8(), hasUnsaved = !!u8();
          const recordedPathInfo = str(), resumeModeLabel = str(), recordedPathName = str();
          const pc = i32(); const recordingPoints = new Array(pc);
          for (let k = 0; k < pc; k++) recordingPoints[k] = f32();
          handlers.onRecordedPath && handlers.onRecordedPath({ recFiles, isRecording, isPlaying, hasUnsaved, recordedPathInfo, resumeModeLabel, recordedPathName, recordingPoints });
          break;
        }
        case TYPE.BOUNDARY: {
          const ic = i32(); const items = new Array(ic);
          // The Hard byte: 0 soft, 1 hard, 2 low (a ditch), which is hard too (fork only).
          for (let k = 0; k < ic; k++) {
            const it = { index: i32(), boundaryType: str(), areaHa: f64(), driveThru: !!u8() };
            const level = u8(); it.hard = level > 0; it.low = level === 2;
            it.isInner = !!u8(); it.atObstacle = u8(); it.sizeM = f32(); it.circleD = f32();
            items[k] = it;
          }
          const selectedIndex = i32(), playerVisible = !!u8(), isRecording = !!u8(), isPaused = !!u8();
          const pointCount = i32(), areaHa = f64(), offsetCm = f64();
          const drawRightSide = !!u8(), drawAtPivot = !!u8(), sectionControlOn = !!u8();
          const pc = i32(); const recordingPoints = new Array(pc);
          for (let k = 0; k < pc; k++) recordingPoints[k] = f32();
          // The recording under way is an obstacle, not the field's boundary (the recorder's title).
          const recordingObstacle = o < dv.byteLength && !!u8();
          handlers.onBoundary && handlers.onBoundary({ items, selectedIndex, playerVisible, isRecording, isPaused, pointCount, areaHa, offsetCm, drawRightSide, drawAtPivot, sectionControlOn, recordingPoints, recordingObstacle });
          break;
        }
        case TYPE.HELLO: {
          const clientId = str(), features = u8(); // features: SwitchedFeature bits (VT 1, web cards 2, AgShare 4)
          const build = o < dv.byteLength ? str() : ''; // the host's build (WireCodec.BuildId); none from an older host
          if (hostBuild !== null && build !== hostBuild) { reloadForBuild(build); return; }
          hostBuild = build;
          handlers.onHello && handlers.onHello(clientId, features);
          break;
        }
        case TYPE.CONFIG: {
          const vehicle = {
            name: str(), type: i32(), hitchType: i32(), hitchLength: f64(),
            threePointHitchLength: f64(), frontHitchLength: f64(), wheelbase: f64(),
            trackWidth: f64(), antennaPivot: f64(), antennaHeight: f64(), antennaOffset: f64(),
            imuPivot: f64(), imuHeight: f64(), imuOffset: f64(), color: i32(), dualWheels: i32(),
            frontTyre: str(), rearTyre: str(), // as written on the tyres, '' the picture's (fork only)
            cabWidth: f64(), cabLength: f64(), cabBack: f64(), // the cab roof (m), width or length 0 the picture's (fork only)
            importedPicture: '', // fork: a machine picture's pack id, from the frame's tail (below); none from a host before it
          };
          const gps = {
            isDualGps: !!u8(), dualHeadingOffset: f64(), dualReverseDistance: f64(),
            autoDualFix: !!u8(), dualSwitchSpeed: f64(), minGpsStep: f64(), fixToFixDistance: f64(),
            headingFusionWeight: f64(), reverseDetection: !!u8(), rtkLostAlarm: !!u8(), rtkLostAction: i32(),
            rtkHold: !!u8(), // fork only
          };
          const roll = { rollZero: f64(), rollFilter: f64(), isRollInvert: !!u8() };
          const rdF64 = () => { const n = i32(), a = new Array(n); for (let k = 0; k < n; k++) a[k] = f64(); return a; };
          const rdI32 = () => { const n = i32(), a = new Array(n); for (let k = 0; k < n; k++) a[k] = i32(); return a; };
          const tool = {
            type: i32(), hitchType: i32(), workingPointFromHitch: f64(), trailingHitchLength: f64(),
            tankTrailingHitchLength: f64(), length: f64(), lookAheadOn: f64(), lookAheadOff: f64(),
            turnOffDelay: f64(), offset: f64(), overlap: f64(), trailingToolToPivotLength: f64(),
            isSectionsNotZones: !!u8(), numSections: i32(), defaultSectionWidth: f64(),
            sectionWidths: rdF64(), zones: i32(), zoneRanges: rdI32(),
            isMultiColoredSections: !!u8(), sectionColors: rdI32(), singleCoverageColor: i32(),
            isSectionOffWhenOut: !!u8(), isHeadlandSectionControl: !!u8(), minCoverage: i32(),
            slowSpeedCutoff: f64(), coverageMargin: f64(),
            isWorkSwitchEnabled: !!u8(), isWorkSwitchActiveLow: !!u8(), isWorkSwitchManualSections: !!u8(),
            isSteerSwitchEnabled: !!u8(), isSteerSwitchManualSections: !!u8(), totalWidth: f64(),
            picture: i32(), // the implement's picture on the map: 0 none, then one value per picture (fork only)
            pictureColor: i32(), // its colour 0xRRGGBB (fork only)
            paintedArea: i32(), // how the painted area looks with it: 0 the work's texture, 1 the colour with its pattern, 2 plain (fork only)
            passesOverLow: !!u8(), // the implement passes over low obstacles, a ditch (fork only)
            trailingMaxAngle: f64(), // a trailed implement's largest angle to the tractor, degrees; 0 none (fork only)
            // fork: none until the frame's tail says otherwise (below); a host from before the setting has none
            steerTrimInWork: 0,
            importedPicture: '',
          };
          const uturn = { style: i32(), extension: f64(), smoothing: i32(), radius: f64(), distanceFromBoundary: f64(), maxTurnLength: f64(),
            goAroundRadius: f64(), goAroundMargin: f64(), crossGap: f64(), entryMode: i32(), entryStraight: f64(),
            frontTool: u8(),     // U-turns planned for a front implement's centre: 0 the tractor, 1 the implement (fork only)
            trailedTool: u8(),   // U-turns for a trailed implement: 0 the tractor, 1 the exit swung wide, 2 the whole turn sized for it (fork only)
            deadEndWay: u8(),  // at a dead end, the way through the headland: 0 off, 1 ask, 2 drive without asking (fork only)
            teardrop: !!u8(),    // the teardrop U-turn where an obstacle stops the pass (fork only)
            nearCrop: !!u8() };  // U-turns at the field's edge moved towards the crop (fork only)
          const tram = { passes: i32(), display: !!u8(), line: i32(), width: f64(), outerInverted: !!u8(),
            highlight: false, highlightFirst: 1 }; // the last two come in the frame's tail (fork only)
          const machine = {
            hydraulicLiftEnabled: !!u8(), raiseTime: i32(), lookAhead: f64(), lowerTime: i32(), invertRelay: !!u8(),
            user1: i32(), user2: i32(), user3: i32(), user4: i32(), pinAssignments: rdI32(),
          };
          const display = {
            gridVisible: !!u8(), fieldTextureVisible: !!u8(), fieldTextureMoveable: !!u8(), svennArrowVisible: !!u8(),
            headlandDistanceVisible: !!u8(), lineSmoothEnabled: !!u8(), autoDayNight: !!u8(), hardwareMessagesEnabled: !!u8(),
            extraGuidelines: !!u8(), extraGuidelinesCount: i32(), resolutionLabel: str(),
            uTurnButtonVisible: !!u8(), lateralButtonVisible: !!u8(),
            autoSteerSound: !!u8(), uTurnSound: !!u8(), hydraulicSound: !!u8(), sectionsSound: !!u8(),
            keyboardEnabled: !!u8(), startFullscreen: !!u8(), elevationLogEnabled: !!u8(),
            resolutionMultiplier: f64(), isDayMode: !!u8(), uiScale: i32(), imageryVisible: !!u8(), rollingWheels: !!u8(),
            // fork: solid until the frame's tail says otherwise (below); a host from before the setting has no tail
            fieldCardOpacity: 100,
          };
          // AutoSteer config — full 9-tab surface (positional, matches WireCodec).
          const autosteer = {
            steerResponseHold: f64(), integralGain: f64(), isStanleyMode: !!u8(),
            stanleyAggressiveness: f64(), stanleyOvershootReduction: f64(),
            wasOffset: i32(), countsPerDegree: f64(), ackermann: i32(), maxSteerAngle: i32(),
            deadzoneHeading: f64(), deadzoneDelay: i32(), speedFactor: f64(), acquireFactor: f64(),
            proportionalGain: i32(), maxPwm: i32(), minPwm: i32(),
            turnSensorEnabled: !!u8(), pressureSensorEnabled: !!u8(), currentSensorEnabled: !!u8(),
            turnSensorCounts: i32(), pressureTripPoint: i32(), currentTripPoint: i32(),
            danfossEnabled: !!u8(), invertWas: !!u8(), invertMotor: !!u8(), invertRelays: !!u8(),
            motorDriver: i32(), adConverter: i32(), imuAxisSwap: i32(), externalEnable: i32(),
            uTurnCompensation: f64(), sideHillCompensation: f64(), steerInReverse: !!u8(),
            manualTurnsEnabled: !!u8(), manualTurnsSpeed: f64(), minSteerSpeed: f64(), maxSteerSpeed: f64(),
            lineWidth: i32(), nudgeDistance: i32(), nextGuidanceTime: f64(), cmPerPixel: i32(),
            lightbarEnabled: !!u8(), steerBarEnabled: !!u8(), guidanceBarOn: !!u8(), refNudgeDistance: i32(),
            // fork: the left / right balance (PGN 251 bytes 10, 11)
            sideBalance: i32(), sideMinExtra: i32(),
            // fork: how fast the steering turns the wheels, °/s (0 = not measured; the U-turn slow-down warning)
            wheelSpeed: f64(),
            // fork: the XTE display filter, cm and s, from the frame's tail (below); as by default from a host before it
            xteFilterMinCm: 1.5,
            xteFilterSeconds: 2,
            // SureTrack rows (from GeminiSteer): defaults until the frame's tail says otherwise (below)
            isAutoSelectRowEnabled: false, rowCaptureDistance: 1.5, rowCaptureHeadingDegrees: 30,
            sureTrackRowCount: 1, sureTrackRowSpacing: 1, sureTrackRowLateralOffset: 0, sureTrackRowLongitudinalOffset: 0,
            sureTrackAlignmentMode: 0, sureTrackAvoidGuessRows: false, sureTrackRowPhaseShift: 0, sureTrackShowGuessRows: true,
          };
          // fork: the extras switched off on the Fork Extras page (ForkExtra bits), then the buttons hidden on the Bar
          // Buttons page (BarButton bits), the last bytes before the frame's tail
          const forkExtrasOff = i32() >>> 0;
          const barButtonsHidden = i32() >>> 0;
          // The frame's tail (fork only): settings added later, each read only when the frame has it (a host older
          // than this page ends before it), in WireCodec's order.
          // How solid the field card's background is, percent (Screen & Alerts > Field Card Background).
          if (o + 4 <= dv.byteLength) display.fieldCardOpacity = i32();
          // The implement's own steer angle in work, degrees (Tool > Switches; 0 from a host from before it).
          if (o + 8 <= dv.byteLength) tool.steerTrimInWork = f64();
          // Machine pictures users imported (fork only, MachinePictureDto): the vehicle's and the tool's choice (a pack's
          // id or ""), then the packs; a vehicle's a and b are its rear and front axles, an implement's a its hitch and
          // b.y its work line, in the picture's pixels.
          let machinePictures = [];
          if (o + 12 <= dv.byteLength) {
            vehicle.importedPicture = str(); tool.importedPicture = str();
            const pn = i32(); machinePictures = new Array(pn);
            for (let k = 0; k < pn; k++) {
              const id = str(), name = str(), author = str(), licence = str(), kind = u8();
              const ppm = f32(), ax = f32(), ay = f32(), bx = f32(), by = f32(), workWidth = f32();
              const width = i32(), height = i32();
              machinePictures[k] = { id, name, author, licence, kind, ppm, ax, ay, bx, by, workWidth, width, height };
            }
          }
          // The XTE display filter (fork only; the light bar's number only): minimum deviation, cm, and deviation
          // duration, s.
          if (o + 16 <= dv.byteLength) { autosteer.xteFilterMinCm = f64(); autosteer.xteFilterSeconds = f64(); }
          // The tram passes highlighted on the map (Tool > Tram) and the first of them, 1 = 1R.
          if (o + 5 <= dv.byteLength) { tram.highlight = !!u8(); tram.highlightFirst = i32(); }
          // The quick buttons on the bottom bar (QuickButton bits; none from a host from before them).
          const quickButtons = o + 4 <= dv.byteLength ? i32() >>> 0 : 0;
          // SureTrack rows (from GeminiSteer): nearest-row capture, then the implement's rows as its sections
          // give them (count, spacing) and their offsets.
          if (o + 45 <= dv.byteLength) {
            autosteer.isAutoSelectRowEnabled = !!u8(); autosteer.rowCaptureDistance = f64(); autosteer.rowCaptureHeadingDegrees = f64();
            autosteer.sureTrackRowCount = i32(); autosteer.sureTrackRowSpacing = f64();
            autosteer.sureTrackRowLateralOffset = f64(); autosteer.sureTrackRowLongitudinalOffset = f64();
          }
          if (o + 10 <= dv.byteLength) {
            autosteer.sureTrackAlignmentMode = i32(); autosteer.sureTrackAvoidGuessRows = !!u8();
            autosteer.sureTrackRowPhaseShift = i32(); autosteer.sureTrackShowGuessRows = !!u8();
          }
          // The crop rows in each section (Tool > Sections; one from a host from before them).
          tool.rowsPerSection = o + 4 <= dv.byteLength ? i32() : 1;
          handlers.onConfig && handlers.onConfig({ vehicle, gps, roll, tool, uturn, tram, machine, display, autosteer, forkExtrasOff, barButtonsHidden, machinePictures, quickButtons });
          break;
        }
        case TYPE.WIZARD: {
          const stepIndex = i32(), totalSteps = i32(), stepKind = str(), title = str(), description = str();
          const canBack = !!u8(), canNext = !!u8(), canSkip = !!u8(), isLast = !!u8(), validation = str();
          const statusWas = f32(), statusRoll = f32(), statusGps = str(), statusSpeed = f32(),
                statusPwm = i32(), statusConnected = !!u8();
          const hardwareLevel = i32();
          const liveAngle = f32(), liveRoll = f32(), liveError = f32();
          const testPhase = str(), testResult = str(), testProgress = f32(), testActive = !!u8();
          const rtkFixed = !!u8(), fixLabel = str(), diameter = f32();
          const recordHint = str(), canRecord = !!u8();
          const testStage = i32(), testChoice = f32();
          const closed = !!u8(); // the host closed the wizard (the screen in control went)
          // The frame's tail (fork only), read only when the frame has it: the Roll step's zero by turning round (a byte,
          // then its step, the first way's roll as sent, the seconds to go, the checks' bits, the heading from turned round
          // and the rear axle from the first spot across and along; null on another step).
          let rollTurn = null;
          if (o < dv.byteLength && u8() && o + 22 <= dv.byteLength)
            rollTurn = { step: u8(), first: f32(), left: f32(), checks: u8(), off: f32(), across: f32(), along: f32() };
          handlers.onWizard && handlers.onWizard({
            stepIndex, totalSteps, stepKind, title, description,
            canBack, canNext, canSkip, isLast, validation,
            statusWas, statusRoll, statusGps, statusSpeed, statusPwm, statusConnected,
            hardwareLevel, liveAngle, liveRoll, liveError,
            testPhase, testResult, testProgress, testActive, rtkFixed, fixLabel, diameter,
            recordHint, canRecord, testStage, testChoice, closed, rollTurn,
          });
          break;
        }
        case TYPE.PROFILES: {
          const activeVehicle = str(), activeTool = str();
          const rdList = () => { const n = i32(), out = new Array(n); for (let k = 0; k < n; k++) out[k] = { name: str(), preview: str() }; return out; };
          const vehicles = rdList(), tools = rdList();
          handlers.onProfiles && handlers.onProfiles({ activeVehicle, activeTool, vehicles, tools });
          break;
        }
        case TYPE.CONTROL_STATE: {
          const held = !!u8(), holderId = str(), holderName = str();
          handlers.onControlState && handlers.onControlState({ held, holderId, holderName });
          break;
        }
        case TYPE.COVERAGE_INIT: {
          handlers.onCoverageInit && handlers.onCoverageInit({
            cellSize: f64(), originE: f64(), originN: f64(), width: i32(), height: i32(), reset: !!u8(),
          });
          break;
        }
        case TYPE.COVERAGE_CELLS: {
          const n = i32();
          // Flat [cellX, cellY, packedRgb, ...] int32 triples. slice() to get a
          // 4-aligned copy (the payload starts at byte 5, so a direct typed-array
          // view over `buffer` would throw on the alignment requirement).
          const cells = new Int32Array(buffer.slice(o, o + n * 4));
          handlers.onCoverageCells && handlers.onCoverageCells({ cells });
          break;
        }
        case TYPE.COVERAGE_RUNS: {
          // The painted ground as runs, the seed of a connecting screen (fork only): flat
          // [cellX, cellY, length, packedArgb, ...] int32 quads, a run being cells of one row.
          const n = i32();
          const runs = new Int32Array(buffer.slice(o, o + n * 4));
          handlers.onCoverageRuns && handlers.onCoverageRuns({ runs });
          break;
        }
        case TYPE.SOUND: {
          // One-shot alert: payload is a single SoundEffect id. The host already
          // applied the per-sound config gating; the client just plays it.
          handlers.onSound && handlers.onSound(u8());
          break;
        }
        case TYPE.COVERAGE_EDGE: {
          // Crisp worked-area edge: a set of perimeter polylines (field-local metres).
          const pc = i32(); const polylines = new Array(pc);
          for (let k = 0; k < pc; k++) polylines[k] = pts();
          handlers.onCoverageEdge && handlers.onCoverageEdge(polylines);
          break;
        }
        case TYPE.PONG: {
          // Link-latency probe reply: echoes the token (client perf.now()) we sent in
          // diag.ping. RTT = now − token, measured on the one client clock.
          const token = str();
          handlers.onPong && handlers.onPong(token);
          break;
        }
        case TYPE.PROMPT: {
          // Host's pending confirm/error dialog (#109). kind 0 = none, 1 = confirm, 2 = error.
          const seq = i32(), kind = u8(), title = str(), message = str();
          const confirmLabel = str(), cancelLabel = str(), checkboxLabel = str(), checkboxChecked = !!u8();
          handlers.onPrompt && handlers.onPrompt({ seq, kind, title, message, confirmLabel, cancelLabel, checkboxLabel, checkboxChecked });
          break;
        }
        case TYPE.HW_MSG: { // module hardware message, PGN 221 (#110)
          const text = str(), seconds = i32(), warning = !!u8();
          handlers.onHardwareMessage && handlers.onHardwareMessage(text, seconds, warning);
          break;
        }
        case TYPE.VT: {
          // Virtual terminal (VT cards): the terminal (255: the link, for all of them), then one
          // JSON message, as the terminal wrote it.
          const t = u8();
          handlers.onVt && handlers.onVt(JSON.parse(str()), t === 255 ? -1 : t);
          break;
        }
        case TYPE.VT_IMAGE: {
          // A VT picture: id, width, height, then RGBA rows (copied: the buffer is the frame's).
          const id = dv.getUint32(o, true); o += 4;
          const w = i32(), h = i32();
          handlers.onVtImage && handlers.onVtImage(id, w, h, new Uint8Array(buffer.slice(o, o + w * h * 4)));
          break;
        }
        case TYPE.TOAST: {
          // One-shot refusal/failure notification (#109).
          handlers.onToast && handlers.onToast(str());
          break;
        }
        case TYPE.DRIVE_PICK: {
          // Drive In found 2+ fields within 0.5 km (#109): name, distance km, area ha.
          const n = i32(); const fields = new Array(n);
          for (let k = 0; k < n; k++) fields[k] = { name: str(), distanceKm: f64(), areaHa: f64() };
          handlers.onDrivePick && handlers.onDrivePick(fields);
          break;
        }
        case TYPE.VIEW_PREFS: {
          // Persisted web-camera view (issue #35): pitch radians + zoom px/m, sent
          // once in the seed. The client restores its last tilt+zoom from this.
          const pitch = f64(); const zoom = f64(); const mode = u8(); // + follow mode (#176)
          handlers.onViewPrefs && handlers.onViewPrefs(pitch, zoom, mode);
          break;
        }
      }
    }

    function connect() {
      status('connecting…');
      const sock = new WebSocket(url);
      ws = sock;
      lastFrameAt = Date.now(); sawTick = false; quietSaid = false;
      sock.binaryType = 'arraybuffer';
      sock.onopen = () => {
        if (ws !== sock) return;
        status('connected');
        links++;
        sock.send(`diag.page|page ${pageId} loaded ${secs(Date.now() - loadedAt)} ago, link ${links}, ${document.hidden ? 'hidden' : 'shown'}`);
        flushNotes();
      };
      sock.onmessage = e => {
        if (ws !== sock || reloading) return;
        const gap = Date.now() - lastFrameAt;
        // Over the host's deadman (1.5 s), short of giving the link up: the host may have taken
        // control away though the page never lost the link.
        if (sawTick && gap > 1500) note(`no frame from the host for ${secs(gap)}`);
        lastFrameAt = Date.now();
        if (quietSaid) { quietSaid = false; status('connected'); }
        const t0 = performance.now();
        let isTick = false;
        try {
          isTick = new DataView(e.data).getUint8(0) === TYPE.TICK;
          if (isTick) sawTick = true;
          decode(e.data);
        } catch (err) { /* drop a malformed frame */ }
        // How long the page took over this frame, for the bug report dump (js/alerts.js).
        handlers.onHandled && handlers.onHandled(performance.now() - t0, isTick);
        // Every frame, after it is handled: the page is alive and hearing the host. Unlike a
        // timer, this still runs when the window is minimized or the tab is in the background.
        handlers.onFrame && handlers.onFrame();
      };
      sock.onerror = () => { if (ws === sock) status('error'); };
      sock.onclose = e => {
        if (ws !== sock) return;
        note(`the link closed (code ${e.code}${e.reason ? ', ' + e.reason : ''}${e.wasClean ? '' : ', not cleanly'})`);
        status('disconnected');
        if (!stopped) setTimeout(connect, 1000);
      };
    }

    // Give up on a socket that has gone quiet: forget it (a late close or frame from it is
    // ignored), say so, and connect again.
    function abandon(why, what) {
      const sock = ws;
      ws = null;
      note(what);
      status(why);
      try { sock && sock.close(); } catch (err) { /* already closing */ }
      if (!stopped) setTimeout(connect, 1000);
    }
    setInterval(() => {
      // A timer that ran far later than asked: the system stopped the page. A hidden tab's
      // timers run once a minute at worst (the browser's own throttling), so only longer counts there.
      const now = Date.now(), late = now - watchAt;
      watchAt = now;
      if (late > (document.hidden ? 65000 : 5000))
        note(`its timers stopped for ${secs(late)} (${document.hidden ? 'hidden' : 'shown'}): the system paused the page`);
      if (stopped || !ws) return;
      const quiet = now - lastFrameAt;
      if (ws.readyState === WebSocket.OPEN ? quiet > (sawTick ? QUIET_MS : CONNECT_MS)
          : ws.readyState === WebSocket.CONNECTING && quiet > CONNECT_MS)
        abandon('disconnected', ws.readyState === WebSocket.OPEN
          ? `gave the link up: nothing from the host for ${secs(quiet)}`
          : `gave the link up: not connected after ${secs(quiet)}`);
      else if (ws.readyState === WebSocket.OPEN && sawTick && !quietSaid && quiet > QUIET_WARN_MS) {
        quietSaid = true;
        status('quiet');
      }
    }, 200);

    return {
      start() { stopped = false; connect(); },
      stop() { stopped = true; if (ws) ws.close(); },
      // Client→host command: a short text frame carrying a command id.
      send(cmd) { if (ws && ws.readyState === WebSocket.OPEN) ws.send(cmd); },
    };
  },
};
