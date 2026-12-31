// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

// Phase 1 wire contract (deliberate, not VM-mirroring). Field-local meters;
// the host sends the field origin once in the Scene, everything else is x=E, y=N.
// Camera is NOT here — it's client-owned (REMOTE_WEB_UI_SPLIT.md §5 rule 3).

namespace AgOpenWeb.RemoteServer;

/// <summary>A field-local point in meters (x = easting, y = northing).</summary>
public record Vec2Dto(double E, double N);

public record TrackDto(string Id, string Name, int Type, IReadOnlyList<Vec2Dto> Points);

/// <summary>One row in the Tracks-manager list: index into the field's track list,
/// name, a display type label (Line/Curve/Path/Contour — derived host-side like native's
/// TracksDialog), and the active/visible flags. Carries NO points (the manager only
/// lists/selects); the render geometry rides SceneDto.Tracks.</summary>
public record TrackInfoDto(int Index, string Name, string Type, bool Active, bool Visible,
    string? RowSetId = null, string? RowSetName = null);

/// <summary>A job of the open field SureTrack lines can be made from; the day it was last worked as yyyy-MM-dd.</summary>
public record SureTrackJobDto(string TaskName, string WorkType, string LastWorked);

/// <summary>Projected cross-width SureTrack guidance overlay for the Scene frame.</summary>
public record SureTrackGuidanceSceneDto(
    string JobInUse,
    int PassCount,
    int ActivePassNumber,
    IReadOnlyList<IReadOnlyList<Vec2Dto>> Passes,
    IReadOnlyList<IReadOnlyList<Vec2Dto>> GuessRowLines,
    IReadOnlyList<SureTrackJobDto> Jobs);

/// <summary>One saved line for the "show all lines" view (fork only): its index in the field's track list (the
/// one <c>track.select</c> takes), name, type, whether it is shown and in use, and its own points as recorded
/// (no offset pass).</summary>
public record AllLineDto(int Index, string Name, int Type, bool Visible, bool Active, IReadOnlyList<Vec2Dto> Points);

/// <summary>The "show all lines" view while SureTrack lines are in use, in place of the AB lines and curves (fork only):
/// the passes (an index below 0, as they are in no list of the field's) and, with <paramref name="SavedRows"/>, the
/// rows saved with the field.</summary>
public record SureTrackLinesDto(IReadOnlyList<AllLineDto> Passes, bool SavedRows = false);

/// <summary>One row in the Field Builder Headland tab: index into the VM's HeadlandSegments
/// list, name, a type label (Line/Curve/Boundary/AlongPasses), the inward offset (m), and Effective
/// (false = the segment doesn't reach the boundary on both ends so it has no effect on the
/// built headland → shown red, mirroring native). Carries NO points; the built headland
/// polygon rides SceneDto.Headland.</summary>
public record HeadlandSegInfoDto(int Index, string Name, string Type, double Offset, bool Effective,
    IReadOnlyList<Vec2Dto> EditLine, // offset line + overshoot extensions, drawn while editing
    Vec2Dto EndA, Vec2Dto EndB,      // the two boundary endpoints (drag handles for on-map edit)
    double Sides = 0);               // AlongPasses: the distance from the boundary at the sides (m); Offset is the ends'

/// <summary>One Field Builder tram system (ConfigStore.Tram.Systems). RefLabel = the
/// reference track name or "(Boundary)"; IsBoundary hides direction/offset client-side
/// (they don't apply to boundary-referenced systems). Mode 0=TrackLine 1=Edge;
/// Direction 0=Symmetric 1=Left 2=Right.</summary>
public record TramSystemDto(int Index, string Name, string RefLabel, double Width, int Mode,
    double Offset, int Direction, int PassCount, bool Enabled, bool IsBoundary);

/// <summary>Static-ish geometry: sent on connect and whenever the fingerprint changes.</summary>
public record SceneDto(
    long Version,
    double OriginLat,
    double OriginLon,
    string FieldName,
    bool HasField,
    IReadOnlyList<IReadOnlyList<Vec2Dto>> Boundaries, // outer ring first, then inner holes
    IReadOnlyList<byte> BoundaryKind, // parallel to Boundaries: 0 = outer, else an obstacle: 1 + its ObstacleAction (1 turn, 2 go round, 3 drive through), with SceneProjector.LowObstacleBit (0x10) for a low one (a ditch; fork only)
    IReadOnlyList<TrackDto> Tracks,
    IReadOnlyList<Vec2Dto>? Headland, // inner headland ring (green line), if any
    IReadOnlyList<Vec2Dto>? GuidanceLine, // the followed offset line (magenta), if guiding
    IReadOnlyList<SectionSpanDto> ToolSections, // section spans (static layout); pose is per-Tick
    IReadOnlyList<Vec2Dto>? UTurnPath, // the planned U-turn arc through the headland (green), if active; or the way to a recorded path being played
    IReadOnlyList<Vec2Dto>? NextTrack, // the next pass to pick up after the turn (cyan), if any
    IReadOnlyList<FlagDto> Flags, // field marker flags (Phase 8 follow-up)
    ImageryDto? Imagery, // background field image world-rect + version (PNG served over HTTP)
    IReadOnlyList<TrackInfoDto> TrackList, // ALL tracks (incl. hidden) for the Tracks manager
    IReadOnlyList<HeadlandSegInfoDto> HeadlandSegs, // Field Builder Headland-tab segment list
    IReadOnlyList<TramSystemDto> TramSystems, // Field Builder Tram-tab system list
    IReadOnlyList<IReadOnlyList<Vec2Dto>> TramLines, // generated tram lines, for the map
    IReadOnlyList<IReadOnlyList<Vec2Dto>> RecordedPaths, // saved recorded paths, when "Rec paths" is on (#110); last, the recorded path in use
    IReadOnlyList<IReadOnlyList<Vec2Dto>> ContourStrips, // saved contour strips (#110)
    IReadOnlyList<Vec2Dto>? ContourRef, // contour mode: the strip being followed (points) (#110)
    bool ContourLocked, // contour lock on
    IReadOnlyList<IReadOnlyList<Vec2Dto>> GuideLines, // a curve's extra guidelines, built by the host (#450)
    IReadOnlyList<Vec2Dto>? ToolPass, // the centre of the pass shown, where the tool runs: the map draws the tool's width along it
    bool HeadlandCanUndo, // the Field Builder's headland edits can be undone (#978)
    IReadOnlyList<Vec2Dto>? EntryPath = null, // the way through the headland to the start of the pass, driven or offered (fork only)
    string? EntryOffer = null, // while EntryPath is offered, not driven: the pass it leads to ("26R"); the operator takes it or not
    IReadOnlyList<Vec2Dto>? AreaSelection = null, // the area selected on the map to see what is left to paint in it (fork only)
    IReadOnlyList<IReadOnlyList<Vec2Dto>>? TramPasses = null, // the tram passes highlighted near the pass shown (fork only, TramPassLines)
    bool OnTramPass = false, // the pass shown is one of them
    int TramEvery = 0, // one pass in how many is (0: none highlighted)
    IReadOnlyList<IReadOnlyList<Vec2Dto>>? RowPaths = null, // visible inactive finite row paths (SureTrack)
    string SureTrackJob = "", // the job whose SureTrack lines are used, "" for none
    int SureTrackPassCount = 0, // synthesized downstream pass count when on
    int SureTrackActivePassNumber = 0, // 1-based active synthesized pass, else 0
    IReadOnlyList<IReadOnlyList<Vec2Dto>>? SureTrackPasses = null, // inactive synthesized downstream passes
    IReadOnlyList<IReadOnlyList<Vec2Dto>>? GuessRowLines = null, // guess-row seams between source passes
    IReadOnlyList<SureTrackJobDto>? SureTrackJobs = null); // the field's jobs lines can be made from

/// <summary>A field flag marker: field-local position (m) + display colour hex + name.</summary>
public record FlagDto(double E, double N, string ColorHex, string Name);

/// <summary>Background-imagery placement: the field-local world rectangle the
/// PNG (fetched from /backpic.png) covers, plus a version that changes per field
/// so the client cache-busts. Null when no enabled imagery.</summary>
public record ImageryDto(double MinE, double MinN, double MaxE, double MaxN, long Version);

/// <summary>One section's signed offsets from the tool centerline (meters; left
/// negative, right positive), perpendicular to the tool heading. Static-ish —
/// changes only with tool/section config.</summary>
public record SectionSpanDto(double Left, double Right);

/// <summary>Vehicle pose. Heading is RADIANS (0 = north, clockwise); Speed is m/s.</summary>
public record PoseDto(double E, double N, double Heading, double Speed);

// --- Coverage (Phase 2). Display layer streamed as RGB cells; init carries the
//     grid geometry, cells carry painted cells (snapshot on connect, deltas after). ---
public record CoverageInitDto(double CellSize, double OriginE, double OriginN, int Width, int Height);

/// <summary>Flat triples: [cellX, cellY, packedRgb, ...] where packedRgb = (R&lt;&lt;16)|(G&lt;&lt;8)|B.</summary>
public record CoverageCellsDto(int[] Cells);
/// <summary>Painted display cells as runs along a row: (x, y, length, argb) per run, the run going east from
/// (x, y). A screen's seed (#1105): a worked field is long runs of one colour, about 60 times smaller than
/// one entry per cell.</summary>
public record CoverageRunsDto(int[] Runs);

/// <summary>~10 Hz dynamic feed the client extrapolates/draws from.</summary>
public record TickDto(
    long SceneVersion,
    PoseDto Pose,
    int Fix,
    byte[] Sections, // per-section SectionControlState.ColorCode: 0 off(red) 1 manual-on(yellow)
                     // 2 auto-on(green) 3 turning-off(cyan) 4 turning-on(orange) 5 auto-off(gray)
    // Guidance HUD: cross-track error (m, +right of line), whether guidance is
    // engaged, the line label ("3L"), and the name of the followed track so the
    // client can highlight it among the Scene tracks. CrossTrackError is only
    // meaningful when GuidanceActive.
    double CrossTrackError,
    bool GuidanceActive,
    string LineLabel,
    string? ActiveTrackName,
    // Tool pose (the section spans in the Scene are drawn relative to this).
    // Matches SectionControlService.GetSectionWorldPosition's frame: world edge =
    // (ToolE,ToolN) + (sin,cos)(ToolHeading + π/2) × span. ToolReady gates drawing.
    double ToolE,
    double ToolN,
    double ToolHeading,
    bool ToolReady,
    // Operational state for the right-nav toolbar (Phase 3). Lives at Tick rate so
    // the autosteer 3-state, U-turn arming and distance-to-trigger stay live.
    bool IsAutoSteerEngaged,
    bool AutoSteerAvailable,   // a track is active → autosteer may engage (else greyed)
    bool IsContourMode,
    bool IsSectionAutoMaster,
    bool IsSectionManualAll,
    bool IsYouTurnEnabled,
    bool TurnIsLeft,
    double DistanceToTrigger,
    bool IsActiveTrackClosed,
    double Roll, // vehicle roll angle (degrees) for the roll gauge
    // Bottom-nav field-tools (Phase 8). Toggle states for the bottom toolbar; the
    // AB-dependent buttons gate on ActiveTrackName client-side. TramMode is the
    // TramDisplayMode enum (0 Off / 1 All / 2 LinesOnly / 3 OuterOnly).
    bool HeadlandOn,
    bool SectionInHeadland,
    bool AutoTrack,
    int SkipRows,
    int SkipMode, // 0 normal, 1 alternative, 2 ignore worked tracks (#111)
    int TramMode,
    // Headland-distance HUD: live distance to the headland (m; -1 = no headland / not
    // driving → HUD hidden) + the proximity warning flag (near → red box). Gated
    // client-side by Display.HeadlandDistanceVisible (Config frame). Mirrors
    // FieldState.HeadlandProximityDistance/…Warning.
    double HeadlandProximityDistance,
    bool HeadlandProximityWarning,
    // Steer-bar value: steer-angle error (the wheels' angle − commanded guidance angle, deg): the
    // module's WAS, or the simulator's angle while it drives and doesn't move the real steering.
    // The web top bar shows this in steer-bar mode (light-bar mode uses CrossTrackError).
    double SteerAngleError,
    // Diagnostic-chart scalars (Tools panel: Steer / Heading / XTE charts). Streamed
    // at Tick rate so the browser keeps its own rolling display buffer — the host
    // IChartDataService stays the native SoT; this is the thin-client display feed,
    // same precedent as SteerAngleError above. ChartSetSteer = commanded guidance
    // angle (deg), ChartActualSteer = WAS wheel angle (deg), ChartPwm = PWM output
    // magnitude (0..255), ChartImuHeading = IMU heading (deg). XTE = CrossTrackError
    // and GPS heading = Pose.Heading (already on this frame).
    double ChartSetSteer,
    double ChartActualSteer,
    double ChartPwm,
    double ChartImuHeading,
    // Hitch pivot on the vehicle (field-local m) — the web draws the implement hitch
    // line from here to the tool. Mirrors IToolPositionService.HitchPosition. f64 for
    // position precision like the pose/tool coords. Meaningful only when ToolReady.
    double HitchE,
    double HitchN,
    // Live front-wheel angle for the steerable front-wheel sprite (deg, +right). Sim
    // slider value when the internal sim drives, else the real WAS reading — mirrors
    // native MainViewModel.ApplyResults (SetVehicleSteerAngle).
    double VehicleSteerAngle,
    // Host monotonic timestamp (ms) when this Tick was built. The client interpolates
    // pose/tool on THIS timeline, not on frame-receipt time — so WiFi arrival jitter
    // (which warped the receipt-delta and made the heading/map wiggle) only shifts the
    // playback buffer, absorbed by RENDER_DELAY, instead of varying the interp rate.
    double HostMs,
    // True while a u-turn arc is executing (mid-turn). The client blocks the on-screen
    // U-turn/Lateral buttons with a hint during this window — snapping/turning mid-arc is
    // ignored by the pipeline (would move the displayed track while the tractor stays
    // committed to the current arc). Mirrors YouTurnState.IsExecuting (issue #50).
    bool IsYouTurnExecuting,
    // Current guidance pass offset from the reference (HowManyPathsAway; 0 = on the reference
    // line). The client draws the purple reference only when this is non-zero (on pass 0 it
    // would overlap the magenta), and shows a 1-based pass label.
    int PassNumber,
    // Accumulated nudge of the guidance line (m), driver-relative: +right / −left from the
    // driver's seat (GuidanceState.NudgeOffset sign-flipped when heading against the track,
    // matching how the nudge intent applies it). Shown on the AB flyout's nudge readout (#93).
    double NudgeOffset,
    // Ref Nudge panel (#489): how far the selected track was moved since the panel opened (m, +right).
    double RefNudgeMoved,
    // ... and whether that move still waits for Save (Undo / Save enable on it).
    bool RefNudgePending,
    // Smooth Curve panel (#929): open on the selected curve, and the amount shown (0 = as saved).
    bool SmoothOpen,
    int SmoothCount,
    // Pure Pursuit goal point (field-local m) — the steering target while engaged, or in
    // free-drive the target it would chase if engaged now. HasGoal gates the map marker (#95).
    bool HasGoal,
    double GoalE,
    double GoalN,
    // Vehicle detected reversing (#125) — reverse indicator.
    bool IsReverse,
    // Engaged, but the steer module reports it isn't steering (#126).
    bool ModuleNotSteering,
    // Heading chart: GPS fix-to-fix heading, degrees (#111).
    double ChartGpsHeading,
    // Tram lights (#451, FieldToolsState.TramLights): bit 0/1 right/left on a tram track,
    // bit 2/3 right/left forced on by hand, bit 4 = show the lights (Tram tab "Display"
    // on, a tram display mode on, and a tool wider than the wheel track).
    int TramLights,
    // The pivot is outside the field (#494, FieldState.IsOutOfBounds): the boundary is drawn
    // thick and red and the map gets an orange frame, as AgOpenGPS.
    bool IsOutOfBounds,
    // Contour: what the line ahead holds (GuidanceState.ContourAhead: 0 clear, 1 the line turns
    // back, 2 it runs over sprayed ground, 3 it ends) and how far ahead (m): the operator should take over.
    int ContourAhead,
    double ContourAheadM,
    // The real implement from its own GPS, against the model's (fork only, UDP 9990); null with none.
    ImplementPoseDto? ImplementPose = null,
    // The implement's roll as used (after its zero, deg, + right side down) while its GPS is heard, for the roll
    // gauge beside the tractor's; NaN with none. Heard with no pose too (fork only). Last.
    double ImplementRollDeg = double.NaN);

/// <summary>Where a trailed implement really is, from a GPS on it (fork only, <c>ImplementGpsService</c>), against
/// the model's working centre and heading: the client draws it from the model's implement as drawn, so it moves with it.</summary>
/// <param name="Ready">1 from the tractor's fix of the same instant with the implement's receiver RTK fixed; 2, drawn pale,
/// from the nearest one (the times did not match) or with the implement's receiver on RTK float.</param>
/// <param name="AcrossM">Its working centre, + right of the model's (m).</param>
/// <param name="AlongM">... + ahead of it.</param>
/// <param name="HeadingDiffDeg">Its heading less the model's.</param>
/// <param name="AntennaAcrossM">The antenna, the same way.</param>
/// <param name="AgeS">How old the fix is.</param>
public record ImplementPoseDto(int Ready, double AcrossM, double AlongM, double HeadingDiffDeg,
    double AntennaAcrossM, double AntennaAlongM, double AgeS,
    double HitchAcrossM = double.NaN, double HitchAlongM = double.NaN);

/// <summary>Top status-bar readouts (Phase 1), sent at a low rate. GPS fix quality
/// + correction age + sat count; the units preference (so the client formats speed
/// itself — speed rides the Tick); and the four module connection states
/// (GPS/IMU/AutoSteer/Machine) with their detected IPs ("" = not detected).</summary>
public record StatusDto(
    int FixQuality,
    string FixQualityText,
    double Age,
    int SatelliteCount,
    bool IsMetric,
    bool GpsOk,
    bool ImuOk,
    bool AutoSteerOk,
    bool MachineOk,
    string ImuIp,
    string AutoSteerIp,
    string MachineIp,
    // Module-configured flags (the aggregate "Modules" dot is green only when every
    // CONFIGURED module is present — mirrors MainViewModel.ModuleStatusKind).
    bool GpsConfigured,
    bool ImuConfigured,
    bool AutoSteerConfigured,
    bool MachineConfigured,
    // Rotating bottom-line inputs the client can't derive from the Scene: the active
    // job's task name and the worked area (m²). Field name, workable area (boundary/
    // headland), tool width and speed the client already has, so it formats + rotates
    // the three pages (Field / Stats / AB-line) itself, matching the native strip.
    string JobName,
    double WorkedAreaSqM,
    // GPS-detail card (Phase 5): lat/lon (degrees), altitude (m) and HDOP for the
    // popup toggled by the strip's fix dot. Rides the ~2 Hz Status — plenty for a
    // readout. (Heading + roll for that card ride the 10 Hz Tick; sats/age/fix are
    // already above.) Lat/lon need f64 precision; alt/hdop go out as f32.
    double Latitude,
    double Longitude,
    double Altitude,
    double Hdop,
    // Simulator panel (Phase 6): enabled + raw speed (kph, before 10×) + steer angle
    // (deg) + 10× toggle. The client applies the 10× multiplier + unit formatting.
    bool SimEnabled,
    double SimSpeedKph,
    double SimSteerAngle,
    bool Sim10x,
    // AutoSteer live telemetry (Phase 9 AutoSteer panel): the steering-sensor /
    // test-mode tabs and Zero-WAS need the module's live readout. ActualSteerAngle is
    // the smoothed wheel angle (deg, from PGN 253); SensorPercent is the WAS position
    // 0..100; SetSteerAngle is the commanded angle; FreeDriveAngle / SteerFreeDrive
    // drive the free-drive test display. Rides the ~2 Hz Status (the panel display is
    // throttled to ~10 Hz native anyway).
    double ActualSteerAngle,
    double SensorPercent,
    double SetSteerAngle,
    double FreeDriveAngle,
    bool SteerFreeDrive,
    // Smart-WAS calibration (the dialog launched from the AutoSteer panel). Live
    // snapshot of the accumulating analysis — mirrors ISmartWasCalibrationService
    // .GetSnapshot(). Offset is degrees; the client multiplies by CountsPerDegree
    // for the counts readout. Rides Status (mostly zero unless collecting).
    bool SmartWasCollecting,
    int SmartWasSamples,
    double SmartWasMean,
    double SmartWasMedian,
    double SmartWasStdDev,
    double SmartWasOffsetDeg,
    double SmartWasConfidence,
    bool SmartWasValid,
    // Network IO panel (Phase 9). The GPS module IP (the other three already ride
    // above), the detected module /24 (from a PGN 203 scan reply), the host's own
    // IPv4 list (newline-separated), the NTRIP connection status line + bytes, and
    // the last "Test Connection" result for the remote NTRIP editor. All slow-moving
    // → Status frame.
    string GpsIp,
    string ModuleSubnet,
    string HostIps,
    bool NtripConnected,
    string NtripStatus,
    double NtripBytes,
    // Where RTCM goes ("" with no session), whether that is the GPS module's own address,
    // and the "always broadcast" setting (Network IO).
    string NtripDestination,
    bool NtripUnicast,
    bool RtcmBroadcast,
    bool NtripEnabled,
    string NtripTestStatus,
    // Simulator panel visibility (persisted in PersistentAppState.SimulatorPanelVisible) —
    // the web sim bar shows/hides from this so the choice survives app restarts.
    bool SimPanelVisible,
    // Field Tools → Offset Fix: the current GPS drift offset (meters) the D-pad nudges
    // and the manual inputs edit. Mirrors ApplicationState.Field.Drift{Easting,Northing}.
    double DriftEasting,
    double DriftNorthing,
    // Unsaved-coverage guard (server-driven). True while CloseFieldCommand has surfaced the
    // "coverage painted with no open job" prompt (DialogType.UnsavedCoverage). The web client
    // renders its own Save/Discard/Cancel prompt off this flag — without it the host opens a
    // dialog nothing renders and the close hangs. Message text is static (client owns it).
    bool UnsavedCoveragePrompt,
    // Dev diagnostics row (marker-gated by .show_dev_overlay): DevOverlay reveals the status
    // bar's taller diagnostics line; GpsToPgnLatencyMs is the host control-loop latency
    // (GPS receive → PGN send, ms) shown there beside the client FPS + transport age.
    bool DevOverlay,
    double GpsToPgnLatencyMs,
    // GPS source (#157): the incoming sentence ("PANDA", "PAOGI", "SIM"; "" before any
    // fix) for the GPS detail card, and DualHeadingMissing — Dual GPS is on and the
    // receiver has a position but no antenna heading, so the single-antenna heading is
    // used. Not raised while the receiver is starting up (#313).
    string GpsSentence,
    bool DualHeadingMissing,
    // What the NTRIP caster is sending, for the Network IO panel (RTCM plan, Phase 5);
    // null with no NTRIP session.
    NtripRtcmDto? NtripRtcm = null,
    // System Data card (Network IO → GPS): what the status frame doesn't already carry.
    SystemDataDto? SystemData = null,
    // No position sentences for a couple of seconds: the host has switched autosteer and
    // the sections off, and the client shows the warning over the map until data is back.
    bool GpsLost = false,
    // ISOBUS task controller (#312); null while none is heard.
    IsobusDto? Isobus = null,
    // Field data card (#321); null with no field open.
    FieldDataDto? FieldData = null,
    // Network IO: PGN 100 (corrected position) is sent (#337).
    bool SendCorrectedPosition = false,
    // Bytes 9–11 of the last scan reply: the subnet the scan came from (#334); "" = none.
    string ScanReplySubnet = "",
    // The NTRIP session: which service is in use, the failover state, the last failure (NTRIP plan).
    NtripSessionDto? NtripSession = null,
    // The operator let the simulator move the real steering (a bench test). False, the steer
    // module is never asked to steer on the simulator.
    bool SimDrivesSteering = false,
    // Sprayer readout from the machine module (PGN 160); null until it is heard.
    SprayerDto? Sprayer = null,
    // Tuning on the line (AutoSteer page); null until the panel is first used. Fork only.
    LineTuneDto? LineTune = null,
    // Modules found on two network links (cable and Wi-Fi to the same router), for Network IO;
    // OnTwoLinks: one is now, nothing from it is used and the client shows why over the map.
    IReadOnlyList<AgOpenWeb.Models.State.SecondLink>? SecondLinks = null,
    bool OnTwoLinks = false,
    // How each stream from the modules arrives (gaps, bursts): the GPS fixes first. null before
    // the first judgement. Last in the fork's frame, after the fork's own fields.
    IReadOnlyList<DataStreamDto>? DataQuality = null,
    // A GPS on a trailed implement, UDP 9990, for Network IO (fork only); null with it off. After DataQuality.
    ImplementGpsDto? ImplementGps = null,
    // Smart WAS (fork): the share of its samples kept taken with a section on (NaN with none) and the samples left out
    // because the tractor's path was not straight around them. Sent in the frame's tail.
    double SmartWasSectionOnShare = double.NaN,
    int SmartWasNotStraight = 0,
    // Smart WAS (fork, 9 Dec 2026): the samples left out for the GPS fix (SmartWasSnapshot.NoFix). The frame's tail.
    int SmartWasNoFix = 0,
    // The implement's own steer angle in work (fork, 9 Dec 2026): what Smart WAS learned of it and what is added now.
    // The frame's tail; null writes "not told apart" and nothing added.
    SteerTrimDto? SteerTrim = null,
    // The tractor's roll zero by turning round for the Tractor Roll Zero card (fork, 12 Dec 2026). The frame's tail, last;
    // null writes TractorRollTurnDto.NoService (255): a host without it. None under way is a DTO with Place 0.
    TractorRollTurnDto? TractorRollTurn = null,
    // The simulator drives with realistic roll, pitch and side draft (phase 7b; fork only): always in the app. In the
    // frame's tail.
    bool SimRealistic = false,
    // Steering the tractor for the implement (phase 8; fork only); null with the setting off. In the frame's tail.
    ImplementSteerDto? ImplementSteer = null,
    // The control loop's delivered rate over its last measured second (Hz), the rate it asks for,
    // and the worst gap between ticks in that second (ms); 0 = not measured yet (or no timer).
    // Windows' default 15.6 ms timer granularity runs a requested 100 Hz at ~65 Hz, which
    // stretches every seconds-based section delay by the same factor — this is that number.
    // In the fork they are the last of the frame's tail (official #1074).
    double ControlLoopHz = 0,
    double ControlLoopTargetHz = 0,
    double ControlLoopWorstMs = 0,
    // Running but not ticking (a subscriber blocking or thrown): 0 Hz would otherwise read as
    // "not measured yet", which is not a fault at all.
    bool ControlLoopStalled = false,
    // The installer lock (fork only): whether a PIN is set, which parts it locks and whether they are locked now. After
    // the control loop's fields.
    InstallerLockDto? InstallerLock = null,
    // The way to the corrections' base (fork only), by NTRIP or by radio; ends the frame's tail.
    BaseDistanceDto? BaseDistance = null,
    // Why AutoSteer and the sections are held off without the implement's receiver (ImplementReceiverHold); null: not.
    string? ReceiverHold = null);

/// <summary>The installer lock (fork only; File › Installer Lock, <c>InstallerLockService</c>): the Status frame's tail,
/// last.</summary>
/// <param name="Flags">Bits: <see cref="PinSetBit"/> a PIN is set, <see cref="LockedBit"/> the parts chosen are locked
/// now, <see cref="WaitingBit"/> too many wrong PINs, no try taken until <paramref name="WaitSeconds"/> have passed.</param>
/// <param name="Items">The parts the installer chose (<c>InstallerLockItem</c> bits), locked or open.</param>
/// <param name="RelockSeconds">Open: the seconds until it locks again by itself; NaN while locked or with no PIN.</param>
/// <param name="WaitSeconds">The seconds still to wait after too many wrong PINs; 0 otherwise.</param>
public sealed record InstallerLockDto(byte Flags, uint Items, float RelockSeconds, float WaitSeconds)
{
    public const byte PinSetBit = 1, LockedBit = 2, WaitingBit = 4;
}


/// <summary>Steering the tractor for the implement, for Network IO and the map (phase 8 of the passive implement
/// steering plan; fork only). Flags: 1 on, 2 steering now, 4 settled, 8 the ground map used, 16 the ground learning used,
/// 32 the implement's roll borrowed from the tractor's track, 64 the tractor has its roll. Errors in metres (+ right of
/// the line; NaN: not known); <see cref="AverageErrorM"/> the implement's average distance from its line, either side
/// (NaN: none yet); <see cref="BorrowedRollDeg"/> the roll borrowed for an implement with no roll sensor (NaN: none, or
/// its own); <see cref="PathE"/>, <see cref="PathN"/>: the implement's working point's predicted path on
/// the field's plane (empty: none).</summary>
public record ImplementSteerDto(int Flags, string WhyNot, double MeasuredErrorM, double PredictedErrorM,
    double Confidence, double MapTrust, double LearnedGain, double SolveMs, float[] PathE, float[] PathN,
    double AverageErrorM = double.NaN, double BorrowedRollDeg = double.NaN);

/// <summary>The tractor's roll zero by turning round, for the Tractor Roll Zero card (fork only; opened from Tools › Roll
/// Correction and Vehicle › Roll; <c>TractorRollTurnZeroService.View</c>). The Status frame's tail.</summary>
/// <param name="Place">Where the run under way was started: 0 none, 1 the steer wizard's Roll step, 2 the card;
/// <see cref="NoService"/> (255) from a host without the tractor's roll zero by turning round (a rig's own backend).</param>
/// <param name="Step">0 not started, 1 the first way measured, 2 waiting for the tractor turned round, 3 the second way.</param>
/// <param name="FirstDeg">The first way's roll as sent; NaN before.</param>
/// <param name="SecondsLeft">The seconds of the way being measured still to go.</param>
/// <param name="Checks">Bits: 1 heard, 2 RTK fixed, 4 the antennas' heading, 8 standing still, 16 turned round, 32 on the
/// first way's spot, 64 its roll read (<c>RollTurnChecks</c>); 0 while neither the card nor the Roll step is shown.</param>
/// <param name="OffRoundDeg">The heading from the first way's turned round (+ right); NaN before the first way.</param>
/// <param name="AcrossM">The rear axle's middle from the first way's, across (+ right); NaN before.</param>
/// <param name="AlongM">The same, along (+ ahead); NaN before.</param>
public sealed record TractorRollTurnDto(byte Place, byte Step, double FirstDeg, double SecondsLeft, byte Checks,
    double OffRoundDeg, double AcrossM, double AlongM)
{
    /// <summary>The place the Status frame carries when the host has no such service: the card says so and offers no
    /// Start.</summary>
    public const byte NoService = 255;
}

/// <summary>The implement's own steer angle in work (fork only; <c>SteerTrimService</c>, Smart WAS's readings told apart
/// by the work switch), for the Smart WAS panel.</summary>
/// <param name="Splits">Smart WAS tells the readings apart by the work switch (SmartWasSnapshot.Splits).</param>
/// <param name="HasValidTrim">The readings in work give an angle Apply would put in the tool profile.</param>
/// <param name="WorkSamples">The readings in work kept.</param>
/// <param name="RecommendedTrimDeg">The angle they give, degrees.</param>
/// <param name="TrimConfidence">How sure, 0 to 100.</param>
/// <param name="Settling">Readings left out just after the implement went in or out of work.</param>
/// <param name="WorkNow">What the work switch says for the steering now (<c>SteerWork</c>: 0 not told apart, 1 lifted,
/// 2 in work, 3 just changed).</param>
/// <param name="AppliedDeg">The angle added to the guidance's now, degrees.</param>
public sealed record SteerTrimDto(bool Splits, bool HasValidTrim, int WorkSamples, double RecommendedTrimDeg,
    double TrimConfidence, int Settling, int WorkNow, double AppliedDeg);

/// <summary>A GPS on a trailed implement, for Network IO › Implement GPS (fork only, <c>ImplementGpsView</c>).</summary>
/// <param name="Why">Why no implement is drawn, as a short name the page puts into words ("no_fix", "silent" ...); "" when one is.</param>
/// <param name="LogFile">The day's file inside the data folder (never the whole path: every browser reads this).</param>
/// <param name="Lost">Fixes heard and not written (too many a second, the app busy, the disk).</param>
/// <param name="OtherSender">A second address sending positions, not used; "" none.</param>
/// <param name="WorkInput">The board's WORK input on its last sentence heard: 0 not known (not sent, nothing heard),
/// 1 open, 2 closed to ground (<c>ImplementWorkInput</c>).</param>
/// <param name="WorkUse">What it does for the sections: 0 the option off, 1 on but Tool › Switches › Work switch off,
/// 2 in work, 3 not in work, 4 not in work because the input is not known (<c>ImplementWorkUse</c>).</param>
/// <param name="TurnStep">The roll zero by turning round: 0 not started, 1 measuring the first way, 2 waiting for the
/// implement turned round, 3 measuring the second way (<c>RollTurnStep</c>). Sent in the frame's tail.</param>
/// <param name="TurnFirstDeg">Its first way's roll as sent; NaN until measured. Sent in the frame's tail.</param>
/// <param name="TurnSecondsLeft">The seconds of the way being measured still to go. Sent in the frame's tail.</param>
/// <param name="TurnChecks">The calibration card's live checks of the last fix, bits (<c>RollTurnChecks</c>: 1 heard,
/// 2 RTK fixed, 4 the antennas' heading, 8 standing still, 16 turned round, 32 on the first way's spot, 64 its roll read).
/// Frame's tail.</param>
/// <param name="TurnOffRoundDeg">How far its heading is now from the first way's turned round exactly (+ right); NaN
/// before the first way. Frame's tail.</param>
/// <param name="TurnApartAcrossM">Its centre line from the first way's now, across (+ right); NaN before. Frame's tail.</param>
/// <param name="TurnApartAlongM">And along (+ ahead); NaN before. Frame's tail.</param>
/// <param name="SectionsOn"><i>Sections and painting where it really is</i> is in use: ticked, with a trailed tool. Sent
/// in the frame's tail.</param>
/// <param name="SectionsByGps">The sections are placed by its GPS now (else the model's place, or going back to it).
/// Sent in the frame's tail.</param>
/// <param name="SectionsAcrossM">Where the sections' working centre is against the model's, metres, + right; 0 the
/// model's. Sent in the frame's tail.</param>
/// <param name="SectionsWhy">With <paramref name="SectionsOn"/> and not <paramref name="SectionsByGps"/>, why
/// (<c>ImplementSectionsWhy</c>: 1 not heard, 2 no pose, 3 a receiver not RTK fixed, 4 the tractor's fix on old
/// corrections or held, 5 not used (was more than 15° off the model), 6 no fix of both at the same instant in the last second); 0
/// otherwise. Sent in the frame's tail, in the sections' byte.</param>
/// <param name="SectionsSet">The option is ticked, as saved, in use or not: what its box shows (bit 5 of the sections'
/// byte).</param>
/// <param name="TowBetween">The tool is a tow-between one (fork only: the implement steering's tow-between pose).</param>
/// <param name="AntennaBehindHitch">A tow-between tool's antenna behind the cart's hitch (m).</param>
public record ImplementGpsDto(
    bool Listening, string Error, string Sender, string Sentence, bool Heard, double RateHz,
    int FixQuality, int Satellites, double AgeS, bool Paired, double TimeDiffS,
    double ReceiverHeadingDeg, double RollRawDeg, double RollUsedDeg,
    bool HasPose, double AcrossM, double AlongM, double HeadingDiffDeg, double ReceiverHeadingDiffDeg,
    string Why, long Refused, string LogFile, long LogRows,
    double AntennaHeight, double AntennaRight, bool RollInvert, double RollZero, double BehindPin, bool Trailed,
    long Lost = 0, long Repeated = 0, string OtherSender = "", long FromOthers = 0,
    int WorkInput = 0, int WorkUse = 0,
    int TurnStep = 0, double TurnFirstDeg = double.NaN, double TurnSecondsLeft = 0,
    int TurnChecks = 0, double TurnOffRoundDeg = double.NaN, double TurnApartAcrossM = double.NaN,
    double TurnApartAlongM = double.NaN,
    bool SectionsOn = false, bool SectionsByGps = false, double SectionsAcrossM = 0, int SectionsWhy = 0,
    bool SectionsSet = false, bool TowBetween = false, double AntennaBehindHitch = 0,
    double Latitude = double.NaN, double Longitude = double.NaN, double Altitude = double.NaN, double Hdop = double.NaN);

/// <summary>Tuning on the line: <c>LineTuneStage</c> (0 Idle, 1 Waiting, 2 Measuring, 3 Result,
/// 4 Accepted, 5 Stopped, 6 Failed), whether it tunes the Stanley gains (else Steer Response),
/// how many values were tried, what is happening now, the outcome and every value tried (one
/// per line); <paramref name="BothModes"/>: it tunes Pure Pursuit and Stanley and proposes the better (fork only),
/// <paramref name="Stanley"/> then the way measured now, or of the value found.</summary>
public record LineTuneDto(int Stage, bool Stanley, int Tried, string Description, string Result, string Measurements,
    bool BothModes = false);

/// <summary>One data quality sensor's judgement (<c>DataReading</c>, <c>DataQualityMonitor</c>).</summary>
/// <param name="Name">"GPS positions", "GPS position times", "Steer module data (PGN 253)", ...</param>
/// <param name="Finding"><c>DataFinding</c>: 0 no data (silent, too little to judge, not looked at), 1 even,
/// 2 gaps, 3 bursts, 4 in order, 5 out of order, 6 at rate, 7 slow, 8 whole, 9 damaged.</param>
/// <param name="Faulty">Not fit to use: the operator was told.</param>
/// <param name="RateHz">Arrivals a second, where the sensor counts them; else 0.</param>
/// <param name="NominalHz">The rate the sender sends at; 0 when not known.</param>
/// <param name="Amount">How much is wrong, in the sensor's measure: per cent missing (gaps), the number in the
/// last minute (out of order).</param>
public record DataStreamDto(string Name, int Finding, bool Faulty, double RateHz, double NominalHz, double Amount);

/// <summary>What the field data card shows beyond the worked area the status frame already
/// carries: the boundary area less inner boundaries (0 = no boundary), the ground covered
/// at least once (overlap counted once), and the trip area and distance. m² and m. The work
/// rate (ha/h) counts only the sections that are on (<c>MainViewModel.WorkRateHaPerHour</c>; fork only).
/// The ground inside the field (boundary less obstacles) painted and still to paint, m², the job's pace
/// (ha/h) and the time to paint what is left (s): NaN when not known (<c>MainViewModel.FieldProgress</c>;
/// fork only). The area selected on the map: its ground inside the field and still to paint, m², and the
/// time to paint it, s; NaN with no selection (fork only). The job's work time (the tractor moving on or near
/// the field) and its time with a section on, s; NaN with no job (<c>JobPace</c>; fork only): on the wire these
/// two end the Status frame's tail, not the field data block. The ground painted (m²) and the work (s) since
/// AgOpenWeb was opened, over every field and job (<c>SessionWorkTotals</c>; fork only): the tail's last two.</summary>
public record FieldDataDto(double BoundaryAreaSqM, double ActualAreaSqM, double TripAreaSqM, double TripDistanceM,
    double WorkRateHaPerHour = 0, double PaintedInsideSqM = double.NaN, double UnpaintedSqM = double.NaN,
    double PaceHaPerHour = double.NaN, double TimeLeftSeconds = double.NaN,
    double SelectionInsideSqM = double.NaN, double SelectionUnpaintedSqM = double.NaN,
    double SelectionTimeLeftSeconds = double.NaN, double WorkSeconds = double.NaN,
    double SectionsOnSeconds = double.NaN, double SessionPaintedSqM = double.NaN,
    double SessionWorkSeconds = double.NaN);

/// <summary>The ISOBUS task controller's heartbeat (PGN 240): whether section control is
/// enabled on the implement, the implement's section count (0 = no implement), how many
/// implements are connected, and the implement's own section states (section 1 in bit 0).</summary>
public record IsobusDto(bool SectionControl, int Sections, int Clients, ulong Reported);

/// <summary>The sprayer readout (PGN 160 from the machine module): bar, L/min, litres, the
/// sections the module has open (section 1 in bit 0), the width (m) they cover and the alarms on
/// (SprayerAlarms bits). With ModuleChecks (PGN 161 from the module, which checks the sprayer with
/// its own settings) the rate and target (L/ha), the pressure for the target and the pressure
/// limits (bar) are the module's; NaN = none.</summary>
public record SprayerDto(double PressureBar, double FlowLpm, double TotalLitres, bool MasterOn, int Sections,
    double OpenWidthM, int Alarms,
    bool ModuleChecks = false, double RateLha = double.NaN, double TargetLha = double.NaN,
    double PressureNeededBar = double.NaN, double MinPressureBar = double.NaN, double MaxPressureBar = double.NaN);

/// <summary>GPS values for the System Data card that ride no other frame: attitude, the
/// heading sources before fusion, the sentence rate and counters, and the latest raw
/// sentences. Headings are degrees; NaN where the source isn't there (no IMU, no dual
/// antenna).</summary>
public record SystemDataDto(
    double Pitch,
    double YawRate,
    double ImuHeading,
    double DualHeading,
    double FixToFixHeading,
    double RateHz,
    long Missed,
    long Rejected,
    IReadOnlyList<GpsSentenceDto> Sentences,
    long BadChecksum = 0,
    long UnknownSentence = 0,
    long JoinedLines = 0,
    long DroppedBytes = 0,
    string Source = "",
    long IncompleteEpochs = 0);

/// <param name="Type">"PANDA", "PAOGI", "KSXT", or "REJECTED" for the last line the parser refused.</param>
public record GpsSentenceDto(string Type, string Text, double AgeSeconds);

/// <summary>The caster's RTCM stream this session: totals, and each message type with how
/// often it comes and how long ago the last one came. The client turns this into the
/// message table and the "no base position" / "no observations" warnings.</summary>
public record NtripRtcmDto(
    double SessionSeconds,
    long Messages,
    long ChecksumFailures,
    long BytesSkipped,
    long NotSent,        // replaced by a newer message before sending, or dropped by the memory guard
    bool Unframed,       // the stream is not RTCM 3 and is forwarded as it comes
    IReadOnlyList<NtripRtcmTypeDto> Types);

/// <summary>The way to the base the corrections come from (fork only; the Status frame's tail, last).</summary>
/// <param name="Metres">From the tractor to the base; NaN while the base's position or the tractor's is not known.</param>
/// <param name="IsVirtual">The network worked the base out near the tractor: there is no station there.</param>
/// <param name="ByRadio">The corrections come by radio, not by NTRIP (<c>RadioCorrectionsService</c>).</param>
public record BaseDistanceDto(double Metres, bool IsVirtual, bool ByRadio);

/// <param name="EverySeconds">Mean spacing; NaN after a single message.</param>
public record NtripRtcmTypeDto(int Type, long Count, double EverySeconds, double LastSeconds);

/// <summary>Which NTRIP service the corrections come from and how the connection is doing, for the
/// Network IO card. State is <c>NtripState</c> (0 Stopped, 1 Connecting, 2 Connected, 3 Streaming,
/// 4 Waiting, 5 GaveUp); LastError is <c>NtripCategory</c>, -1 for none. Notice is the last switch
/// message ("" for none).</summary>
public record NtripSessionDto(
    bool UsingFallback,
    bool MainIsBack,
    bool HasFallback,
    bool ProfilePerField,
    int State,
    int LastError,
    int Attempts,
    double RetryInSeconds,
    string Notice,
    string Profile = "",
    string Service = "");

/// <summary>Config read-frame (Phase 9). A structured projection of
/// ConfigurationStore for the left-nav settings panels — seeded on connect and
/// re-sent when the config fingerprint changes. Grows a section per sub-phase;
/// the wire stays append-only. Vehicle dialog = Vehicle + Gps + Roll; Tool dialog =
/// Tool + Uturn + Tram + Machine. Fork: <c>ForkExtrasOff</c>, the fork's extras switched off on the
/// Fork Extras page (<see cref="AgOpenWeb.Models.ForkExtra"/> bits), and <c>BarButtonsHidden</c>, the buttons hidden
/// on the Bar Buttons page (<see cref="AgOpenWeb.Models.BarButton"/> bits), end the frame's parts; <c>QuickButtons</c>,
/// the quick buttons on the bottom bar (<see cref="AgOpenWeb.Models.QuickButton"/> bits), is in its tail.</summary>
public record ConfigDto(VehicleConfigDto Vehicle, GpsConfigDto Gps, RollConfigDto Roll,
    ToolConfigDto Tool, UturnConfigDto Uturn, TramConfigDto Tram, MachineConfigDto Machine,
    DisplayConfigDto Display, AutoSteerConfigDto AutoSteer, uint ForkExtrasOff = 0, uint BarButtonsHidden = 0,
    IReadOnlyList<MachinePictureDto>? MachinePictures = null, uint QuickButtons = 0);

/// <summary>
/// A machine picture a user imported (fork only, <c>MachinePictureService</c>), listed in the Config frame's tail for
/// the Vehicle and Tool panels and drawn by the map from <c>/machine-pictures/&lt;Id&gt;.png</c>. Kind as
/// <see cref="AgOpenWeb.Models.MachinePictures.MachinePictureKind"/>. A vehicle's A and B are its rear and front axles;
/// an implement's A is its hitch, B its work line (Bx NaN, By the line); WorkWidth NaN for a vehicle. Pixels from the
/// picture's top left corner.
/// </summary>
public record MachinePictureDto(string Id, string Name, string Author, string Licence, int Kind, double PixelsPerMetre,
    double Ax, double Ay, double Bx, double By, double WorkWidth, int Width, int Height);

/// <summary>AutoSteer config panel (ConfigStore.AutoSteer) — the full native 9-tab
/// surface. Grouped by tab: Pure-Pursuit/Stanley, Steering-Sensor, Deadzone/Timing,
/// Gain/PWM, Turn-Sensors, Hardware-Config, Algorithm, Speed-Limits, Display. Mirrors
/// AutoSteerConfig 1:1 so config.set|autosteer.&lt;field&gt; round-trips.</summary>
public record AutoSteerConfigDto(
    // Tab 1 — Pure Pursuit / Stanley
    double SteerResponseHold, double IntegralGain, bool IsStanleyMode,
    double StanleyAggressiveness, double StanleyOvershootReduction,
    // Tab 2 — Steering Sensor
    int WasOffset, double CountsPerDegree, int Ackermann, int MaxSteerAngle,
    // Tab 3 — Deadzone / Timing
    double DeadzoneHeading, int DeadzoneDelay, double SpeedFactor, double AcquireFactor,
    // Tab 4 — Gain / PWM
    int ProportionalGain, int MaxPwm, int MinPwm,
    // Tab 5 — Turn Sensors
    bool TurnSensorEnabled, bool PressureSensorEnabled, bool CurrentSensorEnabled,
    int TurnSensorCounts, int PressureTripPoint, int CurrentTripPoint,
    // Tab 6 — Hardware Config
    bool DanfossEnabled, bool InvertWas, bool InvertMotor, bool InvertRelays,
    int MotorDriver, int AdConverter, int ImuAxisSwap, int ExternalEnable,
    // Tab 7 — Algorithm
    double UTurnCompensation, double SideHillCompensation, bool SteerInReverse,
    // Tab 8 — Speed Limits
    bool ManualTurnsEnabled, double ManualTurnsSpeed, double MinSteerSpeed, double MaxSteerSpeed,
    // Tab 9 — Display
    int LineWidth, int NudgeDistance, double NextGuidanceTime, int CmPerPixel,
    bool LightbarEnabled, bool SteerBarEnabled, bool GuidanceBarOn,
    // Ref Nudge panel step, cm (moves the reference line; NudgeDistance offsets the guidance line).
    int RefNudgeDistance,
    // Fork: the left / right balance (PGN 251 bytes 10, 11), -50..50 each.
    int SideBalance = 0, int SideMinExtra = 0,
    // Fork: how fast the steering turns the wheels, °/s, 0 = not measured (the U-turn slow-down warning); the last of the block.
    double WheelSpeedDegS = 0,
    // Fork: the XTE display filter, cm and s (the light bar's number only). Written in the Config frame's tail, not here.
    double XteFilterMinCm = 1.5, double XteFilterSeconds = 2.0,
    // SureTrack: finite row acquisition, the implement's rows as its sections give them (ImplementRows: how many and how
    // far apart, m; to show, not settings), and cross-width guidance.
    bool IsAutoSelectRowEnabled = false,
    double RowCaptureDistance = 1.5,
    double RowCaptureHeadingDegrees = 30.0,
    int SureTrackRowCount = 1,
    double SureTrackRowSpacing = 1.0,
    double SureTrackRowLateralOffset = 0.0,
    double SureTrackRowLongitudinalOffset = 0.0,
    int SureTrackAlignmentMode = 0,
    bool SureTrackAvoidGuessRows = false,
    int SureTrackRowPhaseShift = 0,
    bool SureTrackShowGuessRows = true);

/// <summary>Screen &amp; Alerts panel (ConfigStore.Display): display toggles, on-screen
/// buttons, alert sounds, plus the App-Settings device flags (keyboard / start
/// fullscreen / elevation log). ResolutionLabel mirrors DisplayResolutionLabel.</summary>
public record DisplayConfigDto(
    bool GridVisible, bool FieldTextureVisible, bool FieldTextureMoveable, bool SvennArrowVisible,
    bool HeadlandDistanceVisible, bool LineSmoothEnabled, bool AutoDayNight, bool HardwareMessagesEnabled,
    bool ExtraGuidelines, int ExtraGuidelinesCount, string ResolutionLabel,
    bool UTurnButtonVisible, bool LateralButtonVisible,
    bool AutoSteerSound, bool UTurnSound, bool HydraulicSound, bool SectionsSound,
    bool KeyboardEnabled, bool StartFullscreen, bool ElevationLogEnabled,
    // Numeric quality multiplier (1.0 Ultra … 6.0 Min). The web scales its imagery LOD by
    // this so the quality button degrades the background like native's Apple composite path.
    double DisplayResolutionMultiplier,
    // Day/Night theme (PersistentAppState.IsDayMode). The web client switches its full
    // light/dark palette + map colours on this; the Day/Night Theme button toggles it.
    bool IsDayMode,
    // UI size in percent (100/115/130/150): the client zooms its controls, not the map.
    int UiScale,
    // The field's aerial imagery shown on the map (#500).
    bool ImageryVisible,
    // Rolling wheels on the map (fork only): the tyres' tread turns as the wheels roll.
    bool RollingWheels = true,
    // How solid the field data card's background is, percent (fork only). On the wire it is the Config frame's
    // tail, not this part: a page from before it reads this part to RollingWheels.
    int FieldCardOpacity = 100);

/// <summary>Tool/Implement tab (ConfigStore.Tool + NumSections). Type: 0 front, 1 rear,
/// 2 TBT, 3 trailing. Arrays fixed-size (16 widths/colours, 9 zone ranges).</summary>
public record ToolConfigDto(
    int Type, int HitchType, double WorkingPointFromHitch, double TrailingHitchLength,
    double TankTrailingHitchLength, double Length,
    double LookAheadOn, double LookAheadOff, double TurnOffDelay,
    double Offset, double Overlap, double TrailingToolToPivotLength,
    bool IsSectionsNotZones, int NumSections, double DefaultSectionWidth,
    IReadOnlyList<double> SectionWidths, int Zones, IReadOnlyList<int> ZoneRanges,
    bool IsMultiColoredSections, IReadOnlyList<int> SectionColors, int SingleCoverageColor,
    bool IsSectionOffWhenOut, bool IsHeadlandSectionControl, int MinCoverage,
    double SlowSpeedCutoff, double CoverageMargin,
    bool IsWorkSwitchEnabled, bool IsWorkSwitchActiveLow, bool IsWorkSwitchManualSections,
    bool IsSteerSwitchEnabled, bool IsSteerSwitchManualSections,
    double TotalWidth,
    // The implement's picture on the map (ToolPicture: 0 none, then one value per picture) and its colour (0xRRGGBB,
    // red by default: ToolConfig.DefaultPictureColor), and how the painted area looks with it (PaintedAreaLook: 0 the
    // work's texture, 1 the coverage colour with the work's pattern, 2 the plain colour); fork only.
    int Picture = 0, int PictureColor = 0xC8322B, int PaintedArea = 0,
    // The implement passes over low obstacles, a ditch (ToolConfig.PassesOverLowObstacles; only a front- or
    // rear-fixed tool does); fork only.
    bool PassesOverLow = false,
    // The largest angle a trailed implement makes with the tractor, degrees; 0 = no limit
    // (ToolConfig.TrailingMaxAngle); fork only.
    double TrailingMaxAngle = 0,
    // The implement's own steer angle in work, degrees (ToolConfig.SteerTrimInWork); fork only. Sent in the Config
    // frame's tail.
    double SteerTrimInWork = 0,
    // The machine picture a user imported, drawn in place of the app's own (ToolConfig.ImportedPicture, a pack's id;
    // "" none); fork only. Sent in the Config frame's tail.
    string ImportedPicture = "",
    // Crop rows in each section (ToolConfig.RowsPerSection). The Config frame's last field.
    int RowsPerSection = 1);

/// <summary>U-Turn tab (ConfigStore.Guidance). Style: 0 Omega, 1 Sagitta.</summary>
/// <param name="MaxTurnLength">The longest U-turn the search planner makes, m (official 2.5a).</param>
/// <param name="GoAroundRadius">The tightest a pass bends round a Go around obstacle, m.</param>
/// <param name="GoAroundMargin">Room kept between the implement and a Go around obstacle, m.</param>
/// <param name="CrossGap">The longest headland gap a pass is driven across instead of turned at, m; 0 = off.</param>
/// <param name="EntryMode">How AutoSteer joins a new line in the headland: 0 nearest point, 1 ask, 2 start of the pass (fork only).</param>
/// <param name="EntryStraight">How far the implement runs straight on the pass before the headland line when it joins at the start, m.</param>
/// <param name="ForFrontTool">U-turns and the way onto a pass are planned for a front implement's centre, not the pivot (fork only).</param>
/// <param name="ForTrailedTool">A U-turn's exit is swung wide so a trailed implement is square on the next pass when the tractor is (fork only).</param>
/// <param name="TrailedOpen">With <paramref name="ForTrailedTool"/>: the whole turn is sized for the trailed implement where the passes are far enough apart (fork only).</param>
/// <param name="DeadEndWay">At a dead end, the way through the headland to a pass still to do: 0 off, 1 ask, 2 drive without asking (fork only).</param>
/// <param name="Teardrop">The teardrop U-turn where an obstacle stops the pass, when it leaves less to do (fork only).</param>
/// <param name="NearCrop">U-turns at the field's edge moved towards the crop, with the sections off in the headland (fork only).</param>
public record UturnConfigDto(int Style, double Extension, int Smoothing, double Radius, double DistanceFromBoundary, double MaxTurnLength,
    double GoAroundRadius, double GoAroundMargin, double CrossGap, int EntryMode = 0, double EntryStraight = 3.0,
    bool ForFrontTool = false, bool ForTrailedTool = false, bool TrailedOpen = false, int DeadEndWay = 1, bool Teardrop = false,
    bool NearCrop = false);

/// <summary>Tram Lines tab (ConfigStore.Guidance tram fields).</summary>
/// <summary>Tram tab. <paramref name="HighlightPasses"/> and <paramref name="HighlightFirstPass"/> (fork only: the tram
/// passes highlighted on the map, TramConfig) go in the Config frame's tail.</summary>
public record TramConfigDto(int Passes, bool Display, int Line, double Width, bool OuterInverted,
    bool HighlightPasses = false, int HighlightFirstPass = 1);

/// <summary>Machine Control tab (ConfigStore.Machine). PinAssignments: 24 PinFunction ints.</summary>
public record MachineConfigDto(
    bool HydraulicLiftEnabled, int RaiseTime, double LookAhead, int LowerTime, bool InvertRelay,
    int User1, int User2, int User3, int User4, IReadOnlyList<int> PinAssignments);

/// <summary>Vehicle &amp; Tool picker hub (Phase 9): available profiles (name + preview)
/// and the active pair. Seeded on connect, re-sent when the list/active/config changes.</summary>
public record ProfilesDto(
    string ActiveVehicle,
    string ActiveTool,
    IReadOnlyList<ProfileEntryDto> Vehicles,
    IReadOnlyList<ProfileEntryDto> Tools);

public record ProfileEntryDto(string Name, string Preview);

/// <summary>Steer Wizard frame (Phase 9) — host-driven: the real SteerWizardViewModel
/// runs on the host and this projects its state each tick while the remote wizard is
/// open. The browser renders a layout per <see cref="StepKind"/> (binding editable
/// values to the existing Config frame + writing via wizard.set) and forwards
/// navigation / actions. The live blob carries the calibration-step dynamics (phase /
/// progress / measured diameter / RTK gating) that aren't in ConfigStore.</summary>
public record WizardDto(
    int StepIndex, int TotalSteps, string StepKind, string Title, string Description,
    bool CanBack, bool CanNext, bool CanSkip, bool IsLast, string Validation,
    // Persistent status bar (live hardware data across every step).
    double StatusWas, double StatusRoll, string StatusGps, double StatusSpeed, int StatusPwm, bool StatusConnected,
    // Per-step live state (zeroed/empty for steps that don't use a field).
    int HardwareLevel,
    double LiveAngle, double LiveRoll, double LiveError,
    string TestPhase, string TestResult, double TestProgress, bool TestActive,
    bool RtkFixed, string FixLabel, double Diameter,
    // Circle-test feedback (#154): why Record can't start / a fix warning, and whether it can.
    string RecordHint, bool CanRecord,
    // A step with more than Start: where it is (the wheel tuning's TuneStage picks the page's
    // buttons) and the choice it runs with (the wanted wheel speed).
    int TestStage = 0, double TestChoice = 0,
    // The host closed the wizard (the screen in control went): no live state, only this.
    bool Closed = false,
    // The Roll step's zero by turning round (fork only): null on another step, or with none.
    WizardRollTurnDto? RollTurn = null)
{
    /// <summary>The wizard the host closed (MainViewModel.SteerWizardClosedByHost).</summary>
    public static readonly WizardDto ClosedByHost = new(
        0, 0, "", "", "", false, false, false, false, "",
        0, 0, "", 0, 0, false, 0, 0, 0, 0, "", "", 0, false, false, "", 0, "", false, Closed: true);
}

/// <summary>The steer wizard's Roll step: the tractor's roll zero by turning round (fork only;
/// <c>TractorRollTurnZeroService.View</c>). The frame's tail, after <see cref="WizardDto.Closed"/>: a byte 1 and these,
/// written only when there is one.</summary>
/// <param name="Step">0 not started, 1 the first way measured, 2 waiting for the tractor turned round, 3 the second way.</param>
/// <param name="FirstDeg">The first way's roll as sent; NaN before.</param>
/// <param name="SecondsLeft">The seconds of the way being measured still to go.</param>
/// <param name="Checks">Bits: 1 heard, 2 RTK fixed, 4 the antennas' heading, 8 standing still, 16 turned round, 32 on the
/// first way's spot, 64 its roll read (<c>RollTurnChecks</c>).</param>
/// <param name="OffRoundDeg">The heading from the first way's turned round (+ right); NaN before the first way.</param>
/// <param name="AcrossM">The rear axle's middle from the first way's, across (+ right); NaN before.</param>
/// <param name="AlongM">The same, along (+ ahead); NaN before.</param>
public record WizardRollTurnDto(byte Step, double FirstDeg, double SecondsLeft, byte Checks, double OffRoundDeg,
    double AcrossM, double AlongM);

/// <summary>Vehicle tab: type / hitch / dimensions / antenna (ConfigStore.Vehicle).</summary>
public record VehicleConfigDto(
    string Name,
    int Type,            // VehicleType: 0 Tractor, 1 Harvester, 2 FourWD
    int HitchType,       // code; index into HitchTypeOptions = HitchType + 1
    double HitchLength,            // drawbar pin behind the rear axle
    double ThreePointHitchLength,  // rear 3-point (lower links) behind the rear axle
    double FrontHitchLength,       // front 3-point ahead of the rear axle; 0 = none
    double Wheelbase,
    double TrackWidth,
    double AntennaPivot,
    double AntennaHeight,
    double AntennaOffset,
    double ImuPivot,
    double ImuHeight,
    double ImuOffset,
    int Color = 0xFFFFFF,          // the vehicle's colour on the map, 0xRRGGBB (fork only)
    int DualWheels = 0,            // dual wheels on the map: 0 single, 1 drive axle, 2 both (fork only)
    string FrontTyre = "",         // the vehicle's tyres as written on them ("540/65R38"), "" the picture's: a tractor's
    string RearTyre = "",          // front and rear, a combine's drive (front) and steering (rear) wheels, an articulated
                                   // tractor's front and rear half (fork only)
    double CabWidth = 0,           // a tractor's cab roof on the map: width, length, back edge ahead of the rear
    double CabLength = 0,          // axle (m); width or length 0 = the picture's roof (fork only)
    double CabBack = 0,
    string ImportedPicture = "");  // a machine picture a user imported, drawn in place of the app's own (a pack's id,
                                   // "" none; fork only; sent in the Config frame's tail)

/// <summary>Data Sources → GPS tab (ConfigStore.Connections).</summary>
public record GpsConfigDto(
    bool IsDualGps,
    double DualHeadingOffset,
    double DualReverseDistance,
    bool AutoDualFix,
    double DualSwitchSpeed,
    double MinGpsStep,
    double FixToFixDistance,
    double HeadingFusionWeight,
    bool ReverseDetection,
    bool RtkLostAlarm,
    int RtkLostAction,   // 0 Warn, 1 Pause AutoSteer
    bool RtkHold);       // hold the line when RTK is lost (fork only)

/// <summary>Data Sources → Roll tab (ConfigStore.Ahrs).</summary>
public record RollConfigDto(
    double RollZero,
    double RollFilter,
    bool IsRollInvert);

/// <summary>The host's pending confirmation or error dialog (#109), so the web can show
/// and answer it. Kind 0 = nothing pending, 1 = confirm (yes/no, optional checkbox),
/// 2 = error (OK only). Seq identifies the prompt; the answer echoes it back. Empty
/// labels mean the client's default captions.</summary>
public record PromptDto(int Seq, int Kind, string Title, string Message,
    string ConfirmLabel, string CancelLabel, string CheckboxLabel, bool CheckboxChecked)
{
    public static readonly PromptDto None = new(0, 0, "", "", "", "", "", false);
}

/// <summary>Remote-actuation authority state (Phase 2). Broadcast on change; the
/// client compares HolderId to its own id (sent once in the Hello frame) to know
/// whether it is the holder. Held=false means no client has control.</summary>
public record ControlStateDto(bool Held, string HolderId, string HolderName);

/// <summary>NTRIP profiles read-frame (Phase 9 Network IO) — the saved caster
/// profiles plus the list of fields they can associate with. Seeded on connect +
/// re-sent when the profile set changes (fingerprint). The browser edits a
/// client-side buffer and writes back via ntrip.* commands. Passwords never go out:
/// a set one is sent as <see cref="Secrets.Mask"/>, and the mask coming back in
/// ntrip.save / ntrip.test means "the stored one" (#397).</summary>
public record NtripProfilesDto(
    IReadOnlyList<NtripProfileDto> Profiles,
    IReadOnlyList<string> AvailableFields);

public record NtripProfileDto(
    string Id, string Name, string CasterHost, int CasterPort, string MountPoint,
    string Username, string Password, bool AutoConnectOnFieldLoad, bool IsDefault,
    IReadOnlyList<string> AssociatedFields,
    NtripFallbackDto? Fallback = null);

/// <summary>A profile's fallback service. Like the profile's own, its password goes out only as <see cref="Secrets.Mask"/>.</summary>
public record NtripFallbackDto(
    string CasterHost, int CasterPort, string MountPoint, string Username, string Password,
    bool AutoSwitch, int SwitchAfterFailures);

/// <summary>The mount points last asked for in the NTRIP profile editor: its own frame, sent when a new
/// list (or a new status) is ready. For is "main" or "fallback"; Status is the sentence to show.</summary>
public record NtripMountpointsDto(int Seq, string For, string Status, IReadOnlyList<NtripMountpointDto> Items);

/// <summary>The web cards' bookmarks (AppSettings.WebCards), in their own frame, with the last
/// "Search the network" from the bookmark editor (ConnectionState.WebPageScan).</summary>
public record WebCardsDto(IReadOnlyList<WebCardDto> Cards, WebPageScanDto Scan);
public record WebCardDto(string Name, string Url);
/// <summary>Status is "" (none yet), "searching", "done" or "partial"; Networks the networks searched; Pages
/// the pages found (Name = the page's title, empty when it has none).</summary>
public record WebPageScanDto(int Seq, string Status, string Networks, IReadOnlyList<WebCardDto> Pages);

/// <param name="DistanceKm">NaN when the position of the mount point or of the receiver is unknown.</param>
public record NtripMountpointDto(string Mount, string Name, string Format, string Systems, string Country,
    double DistanceKm, bool NeedsPosition);

/// <summary>Field Operations read-frame (Phase 9 Field Ops) — the field/job lifecycle
/// lists for the Fields-and-Jobs dialog. Fields = every field on disk (distance enriched
/// when a GPS fix exists); Jobs = ALL jobs across fields (the client filters by the
/// selected field). Seeded on connect + re-sent on a fingerprint change (field/job
/// add/delete/open). IsoXml/Kml lists feed the From-ISO-XML / From-KML creation pickers.</summary>
public record FieldOpsDto(
    IReadOnlyList<FieldEntryDto> Fields,
    IReadOnlyList<JobEntryDto> Jobs,
    IReadOnlyList<string> WorkTypeSuggestions,
    IReadOnlyList<string> IsoXmlFiles,
    IReadOnlyList<string> KmlFiles,
    string ActiveFieldName);

/// <summary>One field row: name + great-circle distance (HasDistance=false → "—") +
/// outer-boundary area (ha). Mirrors NearbyField.</summary>
public record FieldEntryDto(string Name, bool HasDistance, double DistanceKm, double AreaHa);

/// <summary>One job row (mirrors JobSummary). Status: 0 InProgress, 1 Done, 2 Abandoned.
/// LastOpened is a preformatted "yyyy-MM-dd HH:mm" string.</summary>
public record JobEntryDto(
    string FieldName, string TaskName, string WorkType, int Status, string LastOpened, string Notes);

/// <summary>AgShare read-frame (Phase 9 Field Ops) — cloud sync settings + transient action
/// state. Settings come from ConfigStore.Connections; Status/Busy/CloudFields are the live
/// result of the last test/fetch/upload/download (ApplicationState.AgShare). LocalFields are
/// the upload candidates (every field on disk + whether it has a boundary).</summary>
/// <remarks>ApiKey is <see cref="Secrets.Mask"/> when one is set, never the key (#397).</remarks>
public record AgShareDto(
    string ServerUrl, string ApiKey, bool Enabled,
    string Status, bool Busy,
    IReadOnlyList<AgShareLocalFieldDto> LocalFields,
    IReadOnlyList<AgShareCloudFieldDto> CloudFields);

public record AgShareLocalFieldDto(string Name, bool HasBoundary);
public record AgShareCloudFieldDto(string Id, string Name, double AreaHa);

/// <summary>File / Application Menu read-frame (Phase 9). The slow-changing data behind the
/// App Settings / Language / Hotkeys / About / Log Viewer dialogs: app version + git hash,
/// the current + available UI languages, the app directories, the hotkey bindings, the recent
/// in-memory log entries, and the last bug-report submit status. Seeded on connect + re-sent on
/// a fingerprint change (settings/hotkeys/log-growth/bug-report).</summary>
public record AppInfoDto(
    string Version, string GitHash,
    string CurrentLanguage,
    IReadOnlyList<AppLangDto> Languages,
    IReadOnlyList<AppDirDto> Directories,
    IReadOnlyList<AppHotkeyDto> Hotkeys,
    IReadOnlyList<AppLogDto> Logs,
    string BugReportStatus,
    string BugReportSendStatus)
{
    /// <summary>The system this host runs on ("android", "windows", "linux", "macos", "ios"), for the file Help › Check for
    /// Updates offers: the page may be on another device. Fork only; the frame's tail.</summary>
    public string Platform { get; init; } =
        System.OperatingSystem.IsAndroid() ? "android" : System.OperatingSystem.IsWindows() ? "windows"
        : System.OperatingSystem.IsIOS() ? "ios" : System.OperatingSystem.IsMacOS() ? "macos" : "linux";
}

/// <summary>Field Tools read-frame. Grows per sub-increment (append-only). Import
/// Tracks: the other fields on disk that have saved tracks (current field excluded).
/// Re-sent on a fingerprint change (field add/delete/open).</summary>
public record FieldToolsDto(
    IReadOnlyList<string> ImportFields);

/// <summary>Recorded Path read-frame (host-driven, like the Wizard — the panel's UI
/// state lives in the VM, not ApplicationState). RecFiles = names of the saved recorded paths in the
/// active field; the booleans + info/label mirror the live VM. RecordedPathName is the
/// client's own text input, so it isn't projected. Re-sent on a fingerprint change.</summary>
public record RecordedPathDto(
    IReadOnlyList<string> RecFiles,
    bool IsRecording,
    bool IsPlaying,
    bool HasUnsaved,
    string RecordedPathInfo,
    string ResumeModeLabel,
    // Host-generated default name on Stop ("RecPath_<timestamp>") so the browser can
    // pre-fill the Save-as field like native; the browser shows it when its input isn't
    // focused (the user can still edit). Empty unless a recording is awaiting a name.
    string RecordedPathName,
    // Live recording markers: the points captured so far this recording session, as a
    // flat [E,N,E,N,…] (field-local m). Empty when not recording. The browser draws
    // these as dots so the path is visible as it's driven (native shows the same).
    IReadOnlyList<double> RecordingPoints);

/// <summary>Boundary read-frame (host-driven). Items = the field's boundaries for the
/// recording menu (Outer / Inner N, area, drive-thru / hard flags). The Player.* fields
/// mirror the live drive-around recording (State.BoundaryRec + the VM toggles). Re-sent on
/// a fingerprint change. Draw-on-map point drawing is Phase MT and not here.</summary>
// IsInner: an obstacle, with AtObstacle (ObstacleAction: 0 turn, 1 go round, 2 drive through)
// and SizeM, its longest distance across; CircleD, a round obstacle's diameter (0: a drawn shape).
// Low: a low obstacle (a ditch), Hard too (ObstacleLevel.Low; fork only).
public record BoundaryItemDto(int Index, string BoundaryType, double AreaHa, bool DriveThru, bool Hard,
    bool IsInner = false, int AtObstacle = 0, double SizeM = 0, double CircleD = 0, bool Low = false);

public record BoundaryDto(
    IReadOnlyList<BoundaryItemDto> Items,
    int SelectedIndex,
    bool PlayerVisible,
    bool IsRecording,
    bool IsPaused,
    int PointCount,
    double AreaHa,
    double OffsetCm,
    bool DrawRightSide,
    bool DrawAtPivot,
    bool SectionControlOn,
    // Live drive-around markers (field-local m, flat [E,N,…]); empty when idle.
    IReadOnlyList<double> RecordingPoints,
    // The recording under way is an obstacle (an inner boundary), not the field's outer
    // boundary: the recorder's title says which (MainViewModel.IsRecordingObstacle).
    bool RecordingObstacle = false);

public record AppLangDto(string Code, string Name);
public record AppDirDto(string Name, string Path, bool Exists);
public record AppHotkeyDto(string Action, string Key, string Label);
/// <summary>One log line. Level: 0 Trace,1 Debug,2 Info,3 Warn,4 Error,5 Critical (Microsoft LogLevel).</summary>
public record AppLogDto(string Time, int Level, string Message);

/// <summary>Credentials stay on the host (#397): every browser on the LAN receives the read
/// frames, so a stored password or key is sent as a fixed mask, and the mask sent back
/// means "keep the stored one".</summary>
public static class Secrets
{
    public const string Mask = "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022";

    public static string Masked(string? secret) => string.IsNullOrEmpty(secret) ? "" : Mask;
}
