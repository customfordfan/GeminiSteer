// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Contour;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Headland;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.YouTurn;
using AgOpenWeb.Services.YouTurn.Planner;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// Orchestrates the GPS processing pipeline on a background thread.
/// Subscribes to <see cref="IGpsService.GpsDataUpdated"/>, runs all heavy computation
/// off the UI thread, and fires <see cref="CycleCompleted"/> with an immutable result snapshot.
/// </summary>
public sealed class GpsPipelineService : IGpsPipelineService
{
    // Lookahead time (seconds) used for auto-track-select in free-drive mode.
    // Matches AgOpen's setAS_guidanceLookAheadTime default. See #261.

    // An obstacle chosen as U-turn this far ahead (plus ObstacleStopSeconds of travel) with no
    // turn planned before it takes AutoSteer off.
    internal const double ObstacleStopDistance = 10.0;
    internal const double ObstacleStopSeconds = 2.0;
    // Heading into a Go around obstacle counts only this far off the steered line (5b'').
    private const double GoAroundOffLine = 1.5;

    // ── Dependencies ────────────────────────────────────────────────────
    private readonly IGpsService _gpsService;
    private readonly IToolPositionService _toolPositionService;
    private readonly ISectionControlService _sectionControlService;
    // The side a reversible plough or a centre-pivot mower works (fork only): the cycle's thread only.
    private readonly ImplementWorkSide _workSide = new();
    private readonly ICoverageMapService _coverageMapService;
    // The coverage test the U-turn planner reads worked passes from; one delegate, not one per cycle.
    private readonly Func<double, double, bool> _isPointCovered;
    private readonly IAutoSteerService _autoSteerService;
    private readonly IAudioService _audioService;
    private readonly IPipelineIntents _intents;
    // Where the fix puts the vehicle: plane, heading, reversing, roll, pivot, with their own state (PoseStep).
    private readonly PoseStep _poseStep;
    // The contour (#110): its strips, line and steering, its own state (ContourStep).
    private readonly ContourStep _contourStep;
    // Out of bounds, the steering speed limits and the RTK alarm, with their own state (AutoSteerRules).
    private readonly AutoSteerRules _autoSteerRules;
    // The tool in the headland, the hydraulic lift and the headland distance, with their own state (HeadlandStep).
    private readonly HeadlandStep _headlandStep;
    private readonly ILogger<GpsPipelineService> _logger;
    private readonly ConfigurationStore _configStore;

    // ── Events ──────────────────────────────────────────────────────────
    public event Action<GpsCycleResult>? CycleCompleted;

    /// <summary>
    /// Fired inside ProcessCycle just after the canonical pose is published
    /// to <see cref="IPositionEstimator"/>, before the cycle reads section
    /// state to build <see cref="GpsCycleResult"/>. Argument is the timestamp
    /// of the publish (matches the snapshot's TimestampTicks).
    ///
    /// Production: no subscriber — the host control loop runs on its own
    /// thread and ticks at a fixed cadence regardless of GPS arrivals.
    /// Tests: subscribe a synchronous control-loop tick so GpsCycleResult.
    /// SectionStates reflects the section state at this GPS frame's pose
    /// (no one-frame lag).
    /// </summary>
    public event Action<long>? PoseEstimatorUpdated;

    // ── Re-entrancy guard ───────────────────────────────────────────────
    private int _processing; // 0 = idle, 1 = processing

    // ── Subscription tracking ───────────────────────────────────────────
    private bool _isStarted;

    // ── Operational state (written from UI thread, read from background) ─
    private readonly object _stateLock = new();

    private bool _autoSteerEngaged;
    // How many times AutoSteer has come on (off to on in SetAutoSteerEngaged): the in-turn fence check measures a turn
    // AutoSteer came on again in from then, also after a guard of the cycle switched it off (it writes the field, so
    // no reset is pending) and a screen switched it on again before the next cycle (fork only).
    private long _engagements;
    private Models.Track.Track? _activeTrack;

    // Going round obstacles chosen as Go around: the pass bent round them (GoAroundPasses), one
    // object for the U-turn planner, the guidance (GuidanceStep: the line steered and shown) and
    // the guards here. Fork only.
    private readonly Track.GoAroundPasses _goAround;
    /// <summary>The bent passes and pins steered by: the U-turn planner's own object (for tests).</summary>
    internal Track.GoAroundPasses GoAround => _goAround;
    // Phase D D3: passNumber / nudgeOffset live on _guidance.Working as the single
    // source of truth. The separate _passNumber / _nudgeOffset fields used to be
    // pushed here by SetActiveTrack; that path now writes directly to the
    // working state (still UI-thread under lock — retires fully in D4/D5/D6
    // when snap / nudge / set-active-track all become intents).

    private bool _youTurnEnabled;
    // One-shot direction override for the next armed automatic turn. The UI
    // toggle pre-flips this while idle; the cycle mirrors it into
    // _youTurn.NextUTurnDirectionLeftOverride and the state machine consumes
    // and clears it during turn creation. Mirrors legacy SwapDirection.
    private bool? _nextUTurnDirectionLeftOverride;
    private int _uTurnSkipRows;
    private bool _isSkipWorkedMode;
    private bool _isAlternateSkipMode; // AgOpenGPS SkipMode.Alternative (#111)
    private double _headlandCalculatedWidth;
    private double _headlandDistanceConfig;
    private List<Vec3>? _headlandLine;
    private Boundary? _boundary;
    private readonly Extras.ObstaclesAsOfficial _obstaclesAsOfficial = new(); // the cycle's, with the obstacles extra off (fork only)
    private double _driftE;
    private double _driftN;
    private bool _hasActiveField;
    // The UI's committed LocalPlane (State.Field.LocalPlane), pushed by SetLocalPlane whenever
    // it changes: field open, the cycle's own first-fix / re-anchor commits, field close.
    private LocalPlane? _committedLocalPlane;
    private bool _simulatorEnabled;
    private bool _simulatorSteersModule;
    private bool _headlandOn;
    // Set by SetYouTurnConfig when the skip pattern changes, so the cycle drops the snake
    // sequence and the next turn rebuilds it for the new pattern.
    private bool _snakeResetPending;

    // ── YouTurn + Guidance working state (Phase C) ──────────────────────
    // POCOs mirroring State.YouTurn and the subset of State.Guidance that
    // the YouTurn state machine reads/writes. Single-writer contract —
    // only mutated on the cycle worker thread, via state-machine Tick /
    // TriggerManual / ClearState. ApplyGpsCycleResult mirrors back to the
    // observable State.* on the UI thread.
    // The U-turn: its working state, the turn line and a curve's opening, its own (UTurnStep).
    private readonly UTurnStep _uTurnStep;
    // The planner itself, for the fork's checks that ask it outside the U-turn step: the way
    // onto a pass, the end-of-pass, obstacle and outside-fence stops. Fork only.
    private readonly YouTurnStateMachine _youTurnStateMachine;
    private List<Vec3>? _plannerStampedPath; // cycle thread: the turn path whose obstacles were last stamped (fork only)
    // The guidance: its working state, the steering's memory and the lines shown, its own (GuidanceStep).
    private readonly GuidanceStep _guidance;
    private Implement.ImplementSteerLink? _implementSteerLink; // Claudesteer UI/receiver bridge link
    private readonly IPassiveImplementSteerService? _passiveImplementSteerService;
    private double _lastImplViewTimeS = double.NegativeInfinity;
    private double _implAvgAbsErrM = double.NaN;
    private bool _lastImplSteering;
    private readonly float[] _implPredEBuf = new float[32];
    private readonly float[] _implPredNBuf = new float[32];

    /// <summary>The turn a trailed implement's own GPS gives its place about the pin (fork only; the holder the control tick
    /// places the sections by). The fence and obstacle guards look at the implement where its receiver puts it while that
    /// receiver is trusted (<see cref="ImplementSectionHeading.PlacedRad"/> not 0), and at the model's place otherwise. Set
    /// once, before the first fix, by the backend; null: always the model's.</summary>
    public Implement.ImplementSectionHeading? ImplementHeading { get; set; }

    /// <summary>
    /// Steering the tractor for an implement with its own GPS (passive implement steering, fork only): the link the
    /// cycle shares with <c>ImplementSteerService</c> (its settings in, the implement's fixes, the view, the stops and
    /// what was learned out). Set once, before the first fix, by the backend; null: not in this app.
    /// </summary>
    public Implement.ImplementSteerLink? ImplementSteer
    {
        set => _implementSteerLink = value;
    }

    /// <summary>Tests only: the guidance asks this for the implement's angle instead of the link's step.</summary>
    internal IImplementLineSteering? ImplementSteeringForTests { set => _guidance.ImplementSteer = value; }

    /// <summary>Currently active recorded path guide, or null when no recorded route is loaded.</summary>
    internal PathPlanning.RecordedRouteGuide? ActiveRecordedPath => Volatile.Read(ref _recordedPath);

    private void PublishImplementSteerView(Implement.ImplementSteerLink implLink, bool steeringNow, bool hasTractorRoll)
    {
        var t = _passiveImplementSteerService!.GetTelemetrySnapshot();
        var mpc = _passiveImplementSteerService.LastMpcResult;
        bool hasPredPath = steeringNow && mpc.IsValid;
        float[]? pathE = null;
        float[]? pathN = null;
        if (hasPredPath)
        {
            int count = _passiveImplementSteerService.CopyPredictedWorkingPath(_implPredEBuf, _implPredNBuf);
            if (count >= 2)
            {
                pathE = new float[count];
                pathN = new float[count];
                Array.Copy(_implPredEBuf, pathE, count);
                Array.Copy(_implPredNBuf, pathN, count);
            }
        }

        double predErr = mpc.IsValid
            ? Math.Max(Math.Abs(mpc.PredictedWorkingPointError1sM), Math.Abs(mpc.PredictedTerminalWorkingPointErrorM))
            : double.NaN;
        double measuredErr = t.EstimatorValid ? t.WorkingPointErrorM : double.NaN;
        bool mapUsed = mpc.UsedTerrainMapPreview && mpc.MapPreviewTrustWeight >= 0.5;
        bool learningUsed = t.LearnedWindows > 0 && (t.ImplementLearnedTrust > 0.0 || t.TractorLearnedTrust > 0.0);
        bool rollBorrowed = t.ActiveRollSource == Models.ImplementSteer.ImplementRollSource.BorrowedFromTractor;
        double borrowedRollDeg = double.NaN;
        if (rollBorrowed && _passiveImplementSteerService.CurrentEstimatorSnapshot is { IsValid: true } snap)
            borrowedRollDeg = snap.ImplementRollDeg;
        double confidence = t.EstimatorValid ? (steeringNow ? 1.0 : 0.5) : 0.0;
        double learnedGain = Math.Max(t.ImplementLearnedTrust, t.TractorLearnedTrust);
        string? whyNot = !string.IsNullOrEmpty(implLink.Settings.WhyNot)
            ? implLink.Settings.WhyNot
            : (!string.IsNullOrEmpty(t.LastDisengageReason) ? t.LastDisengageReason : null);

        implLink.View = new Implement.ImplementSteerView(
            On: true,
            Steering: steeringNow,
            WhyNot: whyNot,
            Settled: t.EstimatorValid,
            MapUsed: mapUsed,
            LearningUsed: learningUsed,
            RollBorrowed: rollBorrowed,
            TractorRoll: hasTractorRoll,
            MeasuredErrorM: measuredErr,
            PredictedErrorM: predErr,
            Confidence: confidence,
            MapTrust: mpc.MapPreviewTrustWeight,
            LearnedGain: learnedGain,
            SolveMs: mpc.SolveTimeMs,
            PathE: pathE,
            PathN: pathN,
            AverageErrorM: _implAvgAbsErrM,
            BorrowedRollDeg: borrowedRollDeg);
    }

    // ── Joining a new line at the start of the pass (fork only) ─────────
    // GuidanceConfig.LineEntryMode: the way through the headland to the start of the pass, driven
    // (_lineEntryPath, for the pass and nudge it was planned on) or offered to the operator
    // (_lineEntryOffer, until its time runs out). Cycle-owned.
    private List<Vec3>? _lineEntryPath;
    private int _lineEntryPass;
    private double _lineEntryNudge;
    private List<Vec3>? _lineEntryOffer;
    private int _lineEntryOfferPass;
    private double _lineEntryOfferNudge;
    private long _lineEntryOfferUntilMs;
    // The offer ended in this cycle with AutoSteer still steering the nearest point: the operator
    // chose to keep it, did not answer in time, or the way could not be planned again.
    private bool _lineEntryOfferUntaken;
    private string? _lineEntryNotice;
    private bool _lineEntryWasEngaged;
    private Models.Track.Track? _lineEntryTrack;
    private List<Vec3>? _lineEntryTrackPoints; // the track's points then: an edit replaces the list
    // The way being driven is to the pass AutoSteer chose itself as the nearest still to do
    // (NearestOpenPassEntry): kept whatever the entry mode, as the pass was not the operator's.
    private bool _lineEntryChosen;

    /// <summary>How long the way to the start of the pass stays offered (Ask), ms.</summary>
    internal const long LineEntryOfferMs = 30_000;

    // ── Stepping onto a line beside a hard fence (fork only) ────────────
    // The S that keeps the implement inside the fence (SideStep), for the pass, nudge and track it
    // was planned on. Cycle-owned.
    private List<Vec3>? _sideStepPath;
    private int _sideStepPass;
    private double _sideStepNudge;
    private Models.Track.Track? _sideStepTrack;

    // ── A hard fence while a U-turn is driven (fork only) ───────────────
    // How far each point of the implement was over the hard outer fence when the U-turn now driven
    // started with AutoSteer on (FenceInTurnWatch); forgotten with no turn driven, AutoSteer off
    // (also off and on again between two cycles: TakeHostChanges) or no hard fence. Cycle-owned.
    private readonly FenceInTurnWatch _fenceInTurn = new();
    private readonly FenceInTurnWatch _tractorInTurn = new(); // the tractor's pivot, as the implement

    /// <summary>The curvature the tractor is driving, from its own fixes: where the fence and hard obstacle guards'
    /// look-ahead starts (<see cref="GuardSteering"/>). The cycle's worker. Fork only.</summary>
    private readonly DrivenCurvature _driven = new();

    // ── The way through the headland at a dead end (fork only) ──────────
    // No U-turn at the end of the pass ahead: a way on through the headland to a pass still to do,
    // looked for in the background, offered or driven (HeadlandWayStep). Driven, it is the way onto
    // a line above (_lineEntryPath). Cycle-owned.
    private readonly HeadlandWayStep _headlandWay;
    private readonly Func<HeadlandWayInput?> _prepareHeadlandWay;

    /// <summary>AutoSteer off when a U-turn driven wide of its path takes the implement more than
    /// <see cref="HardFenceGuard.Margin"/> further over a hard fence than it was at the turn's start.</summary>
    public const string FenceInTurnReason =
        "AutoSteer off: the U-turn is taking the implement over the hard boundary. Steer by hand.";

    /// <summary>As <see cref="FenceInTurnReason"/>, for the tractor's pivot.</summary>
    public const string TractorFenceInTurnReason =
        "AutoSteer off: the U-turn is taking the tractor over the hard boundary. Steer by hand.";

    /// <summary>AutoSteer off when, in a U-turn beside a hard fence, how far the implement is over it can't be measured
    /// (a fence corner, a place or a heading that is no number).</summary>
    public const string FenceInTurnUnreadReason =
        "AutoSteer off: the implement's place against the hard boundary can't be read in this U-turn. Steer by hand.";

    /// <summary>AutoSteer off when it joins a line beside a hard fence and no S onto it keeps the implement inside.</summary>
    public const string SideStepNoRoomReason =
        "AutoSteer off: no room to move onto this line here without the implement crossing the fence. Move over by hand.";

    /// <summary>Why AutoSteer went off with the tractor outside a hard fence on a line that stays outside.</summary>
    internal const string OutsideFenceReason =
        "AutoSteer off: the tractor is outside the field and the line does not lead into it. Drive into the field by hand.";

    /// <summary>How far outside a hard fence the pivot and the implement must both be before
    /// <see cref="OutsideFenceReason"/> is looked at: driving along the fence a little over it is not outside.</summary>
    internal const double OutsideFenceMargin = 1.0;

    // End of a pass with no U-turn at a hard boundary (fork only): armed while the pivot is in the
    // cultivated area, looked at once as it gets HeadlandEntryCheckAfter metres into the headland.
    private bool _headlandEntryArmed;
    private Vec2? _headlandEntryAt;
    // A turn was planned or driven since the entry: the end is looked at when that turn is gone
    // and no other has taken its place for HeadlandEntryTurnWait cycles.
    private bool _headlandEntryTurnSeen;
    private readonly PolygonIndexCache _headlandEntryTurnLineIndex = new(); // the turn area, with U-turns off
    private int _headlandEntryNoTurnCycles;

    // A line joined in the headland that runs along it, out of the field with no crop on it, the
    // fence further than YouTurnPathingService.FaceFieldReach ahead (fork only): watched until the
    // fence is HeadlandPassStopReach ahead, then AutoSteer off. Kept for that pass of that track,
    // with AutoSteer on, until the tractor has been MinRunAfterGap in the crop.
    private bool _headlandPassWatch;
    private Models.Track.Track? _headlandPassWatchTrack;
    private int _headlandPassWatchPass;
    private Vec2? _headlandPassCropFrom;
    // The fence near ahead on that line with the search planner still asking (fork only): its answer waited for
    // (PlannerAnswerWait), then AutoSteer off as with no turn.
    private bool _headlandPassWaiting;
    private PlannerAnswerWait _headlandPassWait;
    private PlannerQuestion _headlandPassAsked;

    // A line joined in the headland facing out of the field with the search planner and automatic U-turns on, while
    // the planner has not yet answered (fork only): AutoSteer off with the alarm as soon as it says it has no turn,
    // kept for that pass of that track until the tractor leaves the headland or stops being steered. The planner is
    // given its answer time twice over (_plannerFaceOutWait): a turn not found by then is none for this guard; a turn
    // laid out holds the wait at its start, so one dropped before it is driven is waited for no longer than that.
    private bool _plannerFaceOutWatch;
    private Models.Track.Track? _plannerFaceOutTrack;
    private int _plannerFaceOutPass;
    private PlannerAnswerWait _plannerFaceOutWait;
    // The question the face-out wait is for (PlannerQuestion: the planner and the end of the stretch ahead): another
    // one (the planner made again after its inputs changed, the stretch ahead ending at another place) is asked anew
    // and given its own answer time (PlannerAnswerWait.Restart; Sourcery's fourth and seventh reviews of fork #678).
    private PlannerQuestion _plannerFaceOutAsked;

    // The stretch ahead ending at an obstacle within the obstacle guard's reach while the search planner has not yet
    // answered for that end (fork only): its answer waited for (PlannerAnswerWait), then AutoSteer off as with no turn.
    // Kept for that pass of that track, the way it is driven; let go when the planner answers, the end goes out of
    // reach or the guard is not looked at (Sourcery's third review of fork #678).
    private bool _plannerObstacleWaiting;
    private Models.Track.Track? _plannerObstacleTrack;
    private int _plannerObstaclePass;
    private Along _plannerObstacleWay;
    private PlannerAnswerWait _plannerObstacleWait;
    // The planner and the end (its place along the pass) the obstacle wait is for: another of either is a new question.
    private PlannerQuestion _plannerObstacleAsked;

    /// <summary>
    /// The least the planner is given to answer, metres driven, when a guard waits for it (fork only): at a walk,
    /// twice its answer time is a few centimetres.
    /// </summary>
    internal const double PlannerAnswerMinWaitM = 1.0;

    /// <summary>
    /// The slowest speed a fix's step is timed at by <see cref="PlannerAnswerWait"/>, m/s: below it a receiver's
    /// noise standing still would read as hours.
    /// </summary>
    private const double PlannerAnswerSlowestMps = 0.2;

    /// <summary>
    /// The fastest speed a fix's step is timed at by <see cref="PlannerAnswerWait"/>, m/s (54 km/h): a speed read
    /// wrong, far over what a tractor drives, timed every step at next to nothing, and the wait was never over
    /// (Sourcery's sixth review of fork #678).
    /// </summary>
    internal const double PlannerAnswerFastestMps = 15.0;

    /// <summary>
    /// How far from the last place counted the tractor must be before <see cref="PlannerAnswerWait"/> counts the way,
    /// metres, whatever the speed reads: a receiver's noise standing still never gets that far, a tractor creeping does
    /// (Sourcery's sixth review of fork #678: every step under <see cref="HardFenceGuard.MovingSpeed"/> was left out,
    /// and a tractor creeping towards the obstacle was never waited for to the end). Over that speed every step was
    /// counted until its fifteenth review: a receiver's noise standing still, with a speed that read a little over it,
    /// added up to the wait's way and time, and AutoSteer went off with the tractor standing.
    /// </summary>
    internal const double PlannerCreepCountM = 0.5;

    /// <summary>
    /// A fork guard's wait for the search planner's answer (fork only): twice its answer time
    /// (<see cref="SearchOptions.AnswerTime"/>), and at least <see cref="PlannerAnswerMinWaitM"/> driven. The time is
    /// added up fix by fix as each step driven over the speed then (never under
    /// <see cref="PlannerAnswerSlowestMps"/>), so a tractor that slows down while the planner asks waits no more than
    /// that: a distance fixed from the speed the wait began at (Sourcery on fork #678) was a longer wait once it
    /// slowed, nearer the fence. Standing still, no time passes: the tractor comes no nearer the fence, and a fix
    /// with the tractor under <see cref="HardFenceGuard.MovingSpeed"/> adds nothing, so a receiver's noise while it
    /// stands is never metres driven (Sourcery's second review of fork #678).
    /// A new question (the planner made again after its inputs changed, another end) is given its own answer time
    /// from where it was asked (<see cref="Restart"/>; it inherited the time waited for the question before, Sourcery's
    /// fourth review of fork #678), but the waits since <see cref="Start"/> together never take more than
    /// <see cref="PlannerAnswerMostWaits"/> answer times: a planner made again and again is never waited for to the
    /// obstacle or the fence. A turn laid out holds the wait at its start (<see cref="Hold"/>) and keeps what was
    /// waited for before it: started afresh each time a turn was laid out, a planner that kept laying out turns and
    /// dropping them was never waited for to the end (Sourcery's sixth review of fork #678); the way driven since the
    /// last place counted is kept across it, only the way of the fix it is laid out at left out. The way is counted once
    /// the tractor is <see cref="PlannerCreepCountM"/> from the last place counted, whatever the speed reads (over
    /// <see cref="HardFenceGuard.MovingSpeed"/> each step was until its fifteenth review), and a speed that is no number counts as standing: its way counted so, timed at the slowest
    /// speed, the wait ends after its least way rather than never (ending sooner only takes AutoSteer off sooner).
    /// After its seventh review: a position that is no number counts nothing and leaves the last place as it was.
    /// After its seventeenth: each fix's own way is timed at its own speed (what it gains on the furthest the tractor
    /// has been from the last place counted, so a receiver's noise standing still adds next to nothing), the time kept
    /// until the half metre is counted. The whole half metre was timed at the speed of the fix that completed it, and a
    /// tractor that slowed down or sped up within it was waited for too long or not long enough.
    /// After its eighteenth: a question asked anew (<see cref="Restart"/>) or a turn laid out (<see cref="Hold"/>) part way
    /// through a half metre keeps the way and time of that half metre driven before it out of its own wait (they count
    /// towards <see cref="PlannerAnswerMostWaits"/> only), and the way not yet counted is in the look at whether a wait
    /// is over, so a wait is over where it is, never at the next half metre. The new question was given the part
    /// driven before it was asked, up to half a metre less than its answer time.
    /// </summary>
    internal struct PlannerAnswerWait
    {
        private Vec2 _last; // the last place the way was counted from
        private Vec2 _prev; // the last fix's place
        private double _reachM;       // the furthest the tractor has been from the last place counted since it was counted
        private double _reachSeconds; // the time that took: each fix's gain on it over that fix's own speed
        private double _questionFromM;       // of that reach, what was driven before this question (Restart, Hold)
        private double _questionFromSeconds; // and its time: both left out of this question's own wait
        private double _drivenM;
        private double _seconds;
        private double _totalDrivenM;
        private double _totalSeconds;

        /// <summary>Starts the wait again at this place, nothing waited for before it counted.</summary>
        public void Start(Vec2 at)
        {
            _last = at;
            _prev = at;
            _reachM = 0;
            _reachSeconds = 0;
            _questionFromM = 0;
            _questionFromSeconds = 0;
            _drivenM = 0;
            _seconds = 0;
            _totalDrivenM = 0;
            _totalSeconds = 0;
        }

        /// <summary>The fix at this place and speed (m/s) counted; true once the wait is over.</summary>
        public bool Step(Vec2 at, double speedMps)
        {
            var (m, sec) = Advance(at, speedMps);
            _drivenM += m;
            _seconds += sec;
            // The way not yet counted is looked at too (the furthest from the last place counted, so a receiver's noise
            // standing still adds no more than its own size): the wait is over where it is, not at the next half metre.
            return Over(_drivenM + Math.Max(0, _reachM - _questionFromM), _seconds + Math.Max(0, _reachSeconds - _questionFromSeconds), 1)
                || TotalOver();
        }

        private bool TotalOver() => Over(_totalDrivenM + _reachM, _totalSeconds + _reachSeconds, PlannerAnswerMostWaits);

        /// <summary>
        /// A turn laid out at this fix: the wait held at its start, the way since the last fix not counted (the planner
        /// has a turn), what was waited for before it still counted towards <see cref="PlannerAnswerMostWaits"/>.
        /// </summary>
        public void Hold(Vec2 at)
        {
            // The way since the last fix taken out (the place counted from moved with it), what was driven since the
            // last place counted kept: the way is counted half a metre at a time (PlannerCreepCountM), and set to this
            // place at every turn laid out, a planner that laid out a turn every few fixes was never waited for
            // (Sourcery's fifteenth review of fork #678).
            if (IsFinite(at) && IsFinite(_prev) && IsFinite(_last))
                _last = new Vec2(_last.Easting + (at.Easting - _prev.Easting), _last.Northing + (at.Northing - _prev.Northing));
            else if (IsFinite(at))
            {
                _last = at;
                _reachM = 0;
                _reachSeconds = 0;
            }
            if (IsFinite(at)) _prev = at;
            // The wait held at its start: the part of the half metre driven before it is not its own (it counts towards
            // PlannerAnswerMostWaits only), so a turn laid out and dropped gives the next wait its whole answer time
            // (Sourcery's eighteenth review of fork #678).
            _questionFromM = _reachM;
            _questionFromSeconds = _reachSeconds;
            _drivenM = 0;
            _seconds = 0;
        }

        private static bool IsFinite(Vec2 v) => double.IsFinite(v.Easting) && double.IsFinite(v.Northing);

        /// <summary>
        /// A new question asked at this fix: its own answer time from here, the way to this fix counted only towards
        /// <see cref="PlannerAnswerMostWaits"/>. True when the waits together are over.
        /// </summary>
        public bool Restart(Vec2 at, double speedMps)
        {
            Advance(at, speedMps);
            // The part of the half metre driven before the question is not its own: given to it, a question asked part
            // way through one was waited for up to half a metre less than its answer time (Sourcery's eighteenth review
            // of fork #678).
            _questionFromM = _reachM;
            _questionFromSeconds = _reachSeconds;
            _drivenM = 0;
            _seconds = 0;
            return TotalOver();
        }

        private (double M, double Seconds) Advance(Vec2 at, double speedMps)
        {
            // A position that is no number is no fix: nothing counted and the last place kept, so the totals never
            // become no number (Over would then never be true: Sourcery's seventh review of fork #678); a last place
            // that is no number (a wait started at one) is taken from the next fix that is one.
            if (!IsFinite(at)) return (0, 0);
            _prev = at;
            if (!IsFinite(_last))
            {
                _last = at;
                _reachM = 0;
                _reachSeconds = 0;
                _questionFromM = 0;
                _questionFromSeconds = 0;
                return (0, 0);
            }
            double step = GeometryMath.Distance(_last, at);
            double speed = double.IsFinite(speedMps) ? Math.Abs(speedMps) : 0;
            // This fix's own way, timed at its own speed: what it gains on the furthest the tractor has been from the
            // last place counted. Timed when the half metre is counted at the speed of the fix that completed it, a
            // tractor slowing down or speeding up within it was mistimed (Sourcery's seventeenth review of fork #678);
            // by each fix's step from the one before, a receiver's noise standing still would add up to time.
            if (step > _reachM)
            {
                _reachSeconds += (step - _reachM) / Math.Clamp(speed, PlannerAnswerSlowestMps, PlannerAnswerFastestMps);
                _reachM = step;
            }
            // Counted once that far from the last place counted, whatever the speed reads: a receiver's noise standing
            // still never is, however a noisy speed reads (Sourcery's fifteenth review of fork #678: over
            // HardFenceGuard.MovingSpeed every step was counted, the noise too).
            if (!(step >= PlannerCreepCountM)) return (0, 0);
            _last = at;
            double sec = _reachSeconds;
            _totalDrivenM += step;
            _totalSeconds += sec;
            // This question's own share: what was driven before it was asked (Restart, Hold) left out.
            double ownM = Math.Max(0, step - _questionFromM), ownSeconds = Math.Max(0, sec - _questionFromSeconds);
            _reachM = 0;
            _reachSeconds = 0;
            _questionFromM = 0;
            _questionFromSeconds = 0;
            return (ownM, ownSeconds);
        }

        private static bool Over(double drivenM, double seconds, int waits) =>
            drivenM >= waits * PlannerAnswerMinWaitM && seconds >= waits * 2 * SearchOptions.AnswerTime;
    }

    /// <summary>
    /// The most answer waits a guard gives the planner since it began to wait, however often the question is asked
    /// anew (<see cref="PlannerAnswerWait.Restart"/>; fork only).
    /// </summary>
    internal const int PlannerAnswerMostWaits = 3;

    /// <summary>
    /// What a guard waits for the search planner's answer to (fork only): the planner asked and the end of the stretch
    /// ahead it is asked for, as a place along the pass the way it is driven (NaN with no stretch ahead). Another
    /// planner (one made again after its inputs changed) or another end (more than <see cref="PlannerSameEndM"/> away)
    /// is a new question, given its own answer time (<see cref="PlannerAnswerWait.Restart"/>). The obstacle wait told
    /// them apart from Sourcery's fourth review of fork #678; the face-out and headland waits only by the planner, so the
    /// same planner asked for another end there kept the time waited for the last one (its seventh review). Two ends
    /// within the obstacle walk's step (0.5 m) were one question until its tenth review: another stretch's end that near
    /// kept the time waited for the last one.
    /// </summary>
    internal readonly record struct PlannerQuestion(ITurnPlanner? Planner, double EndS)
    {
        /// <summary>
        /// Whether <paramref name="planner"/> asked for the end at <paramref name="endS"/> is this question. The same
        /// end is the same question whatever it is: no stretch ahead (NaN) and a stretch with no end (infinite) too,
        /// whose difference is no number (Sourcery's ninth review of fork #678: a wait on a stretch with no end was
        /// asked anew at every fix).
        /// </summary>
        public bool Is(ITurnPlanner? planner, double endS) => ReferenceEquals(planner, Planner)
            && (endS.Equals(EndS) || Math.Abs(endS - EndS) <= PlannerSameEndM);
    }

    /// <summary>
    /// How far apart two ends asked for can be and still be the same end, metres (<see cref="PlannerQuestion"/>): only
    /// the rounding of the tractor's place along the pass added to its distance to the end (the planner's
    /// <c>Place</c>: the end is the place plus the distance to it, the same end to well under a millimetre wherever the
    /// tractor is). Two stretches' ends are never that close.
    /// </summary>
    private const double PlannerSameEndM = 0.001;

    /// <summary>
    /// GPS cycles without a planned turn before a turn lost in the headland counts as lost: one
    /// dropped by a nudge, the skip or the arrow is planned again within a cycle or two.
    /// </summary>
    internal const int HeadlandEntryTurnWait = 5;

    /// <summary>
    /// How far into the headland the tractor is when the end of its pass is looked at: the turn
    /// the snake order makes in the headland is planned on the first cycle there.
    /// </summary>
    internal const double HeadlandEntryCheckAfter = 1.0;


    // ── Logging throttle ────────────────────────────────────────────────
    private int _cycleCounter;

    private readonly IPositionEstimator? _positionEstimator;

    public GpsPipelineService(
        IGpsService gpsService,
        IToolPositionService toolPositionService,
        ITrackGuidanceService trackGuidanceService,
        ISectionControlService sectionControlService,
        ICoverageMapService coverageMapService,
        IAutoSteerService autoSteerService,
        YouTurnGuidanceService youTurnGuidanceService,
        YouTurnStateMachine youTurnStateMachine,
        IAudioService audioService,
        IPipelineIntents intents,
        IGpsHeadingFusionService headingFusion,
        ILogger<GpsPipelineService> logger,
        ConfigurationStore configStore,
        IPositionEstimator? positionEstimator = null,
        TurnPlannerService? turnPlanner = null,
        Track.GoAroundPasses? goAround = null,
        IPassiveImplementSteerService? passiveImplementSteerService = null)
    {
        _gpsService = gpsService;
        // One set of bent passes and pins for the pipeline and the U-turn planner: given by the
        // host, else the planner's own. Each made its own when the host gave none (every scenario
        // rig), so the planner never saw a pin and planned from a pass the pipeline did not steer.
        _goAround = goAround ?? youTurnStateMachine?.GoAround ?? new Track.GoAroundPasses(configStore, new PolygonOffsetService());
        _toolPositionService = toolPositionService;
        _sectionControlService = sectionControlService;
        _coverageMapService = coverageMapService;
        _isPointCovered = coverageMapService.IsPointCovered;
        _autoSteerService = autoSteerService;
        _passiveImplementSteerService = passiveImplementSteerService;
        _guidance = new GuidanceStep(configStore, trackGuidanceService, youTurnGuidanceService, autoSteerService, logger,
            audioService, _goAround, passiveImplementSteerService); // fork only: its alarms, and the bent passes shared with the planner
        // The search planner is given only when it is switched on (BackendServices registers it then).
        _uTurnStep = new UTurnStep(youTurnStateMachine, audioService, configStore, _isPointCovered, logger,
            turnPlanner is null ? null : new UTurnPlannerLink(turnPlanner, configStore, _isPointCovered, () => coverageMapService.TimesCleared));
        _youTurnStateMachine = youTurnStateMachine; // fork only
        _headlandWay = new HeadlandWayStep(youTurnStateMachine, logger); // fork only
        _prepareHeadlandWay = PrepareHeadlandWay; // one delegate: the cycle makes none (Sourcery on fork #412)
        _audioService = audioService;
        _contourStep = new ContourStep(configStore, sectionControlService, _isPointCovered, audioService);
        _autoSteerRules = new AutoSteerRules(configStore, audioService);
        _headlandStep = new HeadlandStep(configStore, sectionControlService);
        _intents = intents;
        _poseStep = new PoseStep(configStore, headingFusion);
        _logger = logger;
        if (youTurnStateMachine?.GoAround is { } planners && !ReferenceEquals(_goAround, planners))
            _logger.LogWarning("[Go around] The pipeline and the U-turn planner were given two sets of bent passes: the planner does not see the sides the pipeline holds round an obstacle");
        _configStore = configStore;
        _positionEstimator = positionEstimator;
    }

    // ══════════════════════════════════════════════════════════════════════
    // Lifecycle
    // ══════════════════════════════════════════════════════════════════════

    public void Start()
    {
        if (_isStarted) return;
        _isStarted = true;
        _gpsService.GpsDataUpdated += OnGpsDataUpdated;
        _logger.LogInformation("GpsPipelineService started");
    }

    public void Stop()
    {
        if (!_isStarted) return;
        _isStarted = false;
        _gpsService.GpsDataUpdated -= OnGpsDataUpdated;
        _logger.LogInformation("GpsPipelineService stopped");
    }

    // ══════════════════════════════════════════════════════════════════════
    // Operational state setters (called from UI thread)
    // ══════════════════════════════════════════════════════════════════════

    public void SetAutoSteerEngaged(bool engaged)
    {
        lock (_stateLock)
        {
            if (engaged && !_autoSteerEngaged) _engagements++;
            _autoSteerEngaged = engaged;
            // Reset guidance state when disengaging so we do global search on next engage.
            // The cycle's own state: the cycle resets it at its next start (TakeHostChanges).
            if (!engaged) _steeringResetPending = true;
        }
    }

    public void SetActiveTrack(Models.Track.Track? track, int passNumber, double nudgeOffset)
    {
        // A single row (SureTrack) has no passes beside it and no nudge.
        if (track is { IsRow: true })
        {
            passNumber = 0;
            nudgeOffset = 0;
        }
        lock (_stateLock)
        {
            // A track chosen anew (not the same one pushed again) is named, so the cycle logs what it opens with
            // and tells a nudge kept on it (fork only); a push of the same track before that cycle keeps the name.
            string? chosen = track == null ? null
                : !ReferenceEquals(track, _activeTrack) ? track.Name : _pendingTrack?.Chosen;
            _activeTrack = track;
            // The pass, the nudge and the guidance's memory are the cycle's: it takes them at its
            // next start (TakeHostChanges), so a cycle under way finishes on the track it began.
            _pendingTrack = (track, passNumber, nudgeOffset, chosen);
        }
    }

    // What the host loop changed in the cycle's own state, taken by the next cycle at its start.
    // Under _stateLock.
    private (Models.Track.Track? Track, int PassNumber, double NudgeOffset, string? Chosen)? _pendingTrack;
    // The track whose pass and nudge the cycle took last (TakeHostChanges): the cycle reads this one, not the track
    // last pushed. Read after the pair was taken, a track pushed between the two was steered, and named in the
    // result, with the last track's pass and nudge; the view model, taking that for the new track's own pair, pushed
    // it back (a U-turn completed then, or any push before the next cycle), and the new line opened on the old one's
    // pass (fork only; Sourcery on the review copy of official #1043). Cycle thread, under _stateLock.
    private Models.Track.Track? _cycleTrack;
    private bool _steeringResetPending;
    private bool _fieldOpenedPending;

    /// <summary>
    /// The host loop's changes to the cycle's own state, applied at the start of a cycle, before
    /// anything in it reads that state. Applied in the middle of a cycle, they were undone by it
    /// or mixed with it: a reset of the guidance's memory overwritten by that cycle's guidance,
    /// a track's pass reported with the previous track. Caller holds _stateLock.
    /// </summary>
    private void TakeHostChanges()
    {
        if (_pendingTrack is { } t)
        {
            _cycleTrack = t.Track;
            _guidance.TrackChosen(t.PassNumber, t.NudgeOffset, t.Chosen);
            _pendingTrack = null;
        }
        if (_steeringResetPending)
        {
            _guidance.ForgetSteering();
            _steeringResetPending = false;
        }
        if (_fieldOpenedPending)
        {
            _poseStep.FieldOpened();
            _fieldOpenedPending = false;
        }
    }

    public void SetYouTurnEnabled(bool enabled)
    {
        lock (_stateLock) _youTurnEnabled = enabled;
    }

    /// <summary>
    /// One-shot direction override for the *next* armed automatic U-turn. The
    /// UI's direction toggle invokes this while idle; the cycle mirrors the
    /// flag into <see cref="YouTurnWorkingState.NextUTurnDirectionLeftOverride"/>,
    /// the state machine consumes it during the next turn-creation tick, and
    /// then clears it. <c>null</c> means no override.
    /// </summary>
    public void SetNextUTurnDirectionLeftOverride(bool? leftOverride)
    {
        lock (_stateLock) _nextUTurnDirectionLeftOverride = leftOverride;
    }

    /// <summary>
    /// Push YouTurn configuration values (skip-rows, skip-worked mode,
    /// headland geometry). Phase C C4 adds this so the cycle worker's
    /// YouTurn tick can build its own TickContext without reaching into
    /// the MVM.
    /// </summary>
    public void SetYouTurnConfig(int uTurnSkipRows, bool isSkipWorkedMode, double headlandCalculatedWidth, double headlandDistance,
        bool isAlternateSkipMode = false)
    {
        lock (_stateLock)
        {
            // A new skip pattern invalidates a snake sequence built for the old one.
            if (uTurnSkipRows != _uTurnSkipRows || isSkipWorkedMode != _isSkipWorkedMode
                || isAlternateSkipMode != _isAlternateSkipMode)
                _snakeResetPending = true;
            _uTurnSkipRows = uTurnSkipRows;
            _isSkipWorkedMode = isSkipWorkedMode;
            _isAlternateSkipMode = isAlternateSkipMode;
            _headlandCalculatedWidth = headlandCalculatedWidth;
            _headlandDistanceConfig = headlandDistance;
        }
    }

    private static bool SameLine(IReadOnlyList<Vec3> a, List<Vec3> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < b.Count; i++)
            if (a[i].Easting != b[i].Easting || a[i].Northing != b[i].Northing || a[i].Heading != b[i].Heading) return false;
        return true;
    }

    public void SetHeadlandLine(IReadOnlyList<Vec3>? headlandLine)
    {
        lock (_stateLock)
        {
            // The same line given again (the host loop gives it with every sync of the guidance state, so after
            // every turn) keeps the list the cycle has: the planner's link takes another list for another headland
            // and makes the planner again, forgetting what was driven.
            if (headlandLine != null && _headlandLine != null && SameLine(headlandLine, _headlandLine)) return;
            // Copy to our own list so caller can mutate theirs safely
            _headlandLine = headlandLine != null ? new List<Vec3>(headlandLine) : null;
        }
    }

    /// <summary>
    /// The alarm of a stop the cycle has already put in its result, best-effort: the audio service raises its sound to
    /// its listeners on this thread, and one that threw ended the cycle before its result was published, so the screens
    /// never heard that AutoSteer went off or why (Sourcery on fork #686). The failure is logged. Fork only.
    /// </summary>
    private void PlayStopAlarm(SoundEffect sound)
    {
        try { _audioService.Play(sound); }
        catch (Exception ex) { _logger.LogWarning(ex, "[AutoSteer] The alarm {Sound} could not be played", sound); }
    }

    public void SetBoundary(Boundary? boundary)
    {
        lock (_stateLock) _boundary = boundary;
    }

    public void SetDriftCompensation(double driftE, double driftN)
    {
        lock (_stateLock) { _driftE = driftE; _driftN = driftN; }
    }

    // Recorded route playback (P7): the line AutoSteer follows while a route plays, set from
    // the UI thread, followed by the cycle.
    private PathPlanning.RecordedRouteGuide? _recordedPath;

    public void SetRecordedPathGuidance(IReadOnlyList<Vec3>? approach, IReadOnlyList<Vec3>? route, int routeStartIndex) =>
        Volatile.Write(ref _recordedPath, route is { Count: >= 2 } ? new PathPlanning.RecordedRouteGuide(approach, route, routeStartIndex) : null);

    // The contour's switch, lock and strips, from the host loop (ContourStep).
    public void SetContourMode(bool on) => _contourStep.SetContourMode(on);
    public bool ToggleContourLock() => _contourStep.ToggleContourLock();
    public void LoadContours(IEnumerable<List<Vec3>> strips) => _contourStep.LoadContours(strips);
    public void ResetContours() => _contourStep.ResetContours();
    public List<List<Vec3>> TakeContoursToSave() => _contourStep.TakeContoursToSave();

    public void SetHasActiveField(bool hasActiveField)
    {
        lock (_stateLock)
        {
            // Reset the one-shot warning latch on the false->true transition so
            // re-opening (or opening a different) field gets a fresh shot at
            // the warning.
            if (hasActiveField && !_hasActiveField)
                _fieldOpenedPending = true; // the latch is the cycle's: reset at its next start
            _hasActiveField = hasActiveField;
        }
        // The control loop's PGN 229 goes only with a field open (#1164).
        _autoSteerService.SetFieldOpen(hasActiveField);
    }

    /// <summary>
    /// The UI's committed LocalPlane. The cycle converts WGS84 against it, drops its own
    /// first-fix cache once this matches it, and runs the origin guard on it.
    /// </summary>
    public void SetLocalPlane(LocalPlane? localPlane)
    {
        lock (_stateLock) _committedLocalPlane = localPlane;
    }

    /// <summary>Whether the internal simulator is the GPS source (no steer speed limits then, #106).
    /// It does not steer the real module (<see cref="HoldSteeringOnTheSimulator"/>).</summary>
    public bool IsSimulatorEnabled { get { lock (_stateLock) return _simulatorEnabled; } }

    public void SetSimulatorEnabled(bool enabled)
    {
        lock (_stateLock) _simulatorEnabled = enabled;
        HoldSteeringOnTheSimulator();
    }

    /// <summary>The operator let the simulator move the real steering, for a bench test. Off, a
    /// simulated drive never asks the steer module to steer (the default).</summary>
    public void SetSimulatorSteersModule(bool steers)
    {
        lock (_stateLock) _simulatorSteersModule = steers;
        HoldSteeringOnTheSimulator();
    }

    // The simulator's time-lapse (sim 10x, fork only): fixes processed inline, in order.
    private volatile bool _simulatorTimeLapse;

    public void SetSimulatorTimeLapse(bool on) => _simulatorTimeLapse = on;

    /// <inheritdoc />
    /// <remarks>A tuning run's gains (Steer Response, Stanley), read by the line's guidance only
    /// (GuidanceStep). Fork only.</remarks>
    public void SetGuidanceGainsOverride(Models.Pipeline.GuidanceGainsOverride? gains) => _guidance.SetGainsOverride(gains);

    /// <summary>A front implement's line is followed by <see cref="Track.FrontToolFollower"/> near it
    /// (true, the default); false leaves it to Pure Pursuit, as before, for tests that compare the two.
    /// Fork only.</summary>
    public bool FrontToolFollowerEnabled
    {
        get => _guidance.FrontToolFollowerEnabled;
        set => _guidance.FrontToolFollowerEnabled = value;
    }

    /// <summary>
    /// The simulator does not steer the real module. The steer module stays on the network
    /// while the simulator runs; PGN 254 status 1 with the simulator's speed made it open the
    /// lock valve and drive the steering valve of a parked tractor. So the status stays 0
    /// while the simulator is the chosen source, from the moment it is chosen and not from the
    /// next fix (the receiver's first fixes arrive before the simulator's timer notices them
    /// and stops), unless the operator let it move the steering for a bench test. AutoSteer
    /// stays engaged in the app, so the simulator follows the line.
    /// </summary>
    private void HoldSteeringOnTheSimulator()
    {
        bool hold, simulator;
        lock (_stateLock) { simulator = _simulatorEnabled; hold = simulator && !_simulatorSteersModule; }
        _autoSteerService.SetSimulatorHoldsSteering(hold);
        _autoSteerService.SetSimulatorIsSource(simulator);
    }

    /// <summary>The headland toggle: the distance HUD and the hydraulic lift follow it (#106).</summary>
    public void SetHeadlandOn(bool on)
    {
        lock (_stateLock) _headlandOn = on;
    }

    // ══════════════════════════════════════════════════════════════════════
    // Read-back properties
    // ══════════════════════════════════════════════════════════════════════

    public bool IsAutoSteerEngaged { get { lock (_stateLock) return _autoSteerEngaged; } }
    /// <summary>The search planner's link (UTurnStep); null with the planner switched off.</summary>
    internal UTurnPlannerLink? PlannerLink => _uTurnStep.Planner;
    /// <summary>The drive with the search planner (UTurnStep), for tests that read its state; null with the planner off.</summary>
    internal YouTurn.PlannedDrive? PlannerDrive => _uTurnStep.Drive;

    // GoAroundPasses.ByThePlanner, on the cycle's thread: off at once, on only once the tractor is not being steered
    // round an obstacle beside it (a pin not yet passed, of an obstacle still in the field as it was), so the line
    // under it never jumps back across the obstacle. Fork only.
    private void SetGoAroundByThePlanner(bool byThePlanner, Boundary? boundary)
    {
        if (byThePlanner == _goAround.ByThePlanner) return;
        if (byThePlanner && _goAround.SteeringRoundAnObstacle(boundary)) return;
        _goAround.ByThePlanner = byThePlanner;
    }

    /// <summary>
    /// The search planner has no turn for the tractor (fork only): the end of the stretch ahead has none and the
    /// operator was told why, or nothing is left to turn onto, or the tractor is past the end of its stretch where
    /// the pass leaves the field or crosses an obstacle, or on a pass with no stretch. The fork's guards that stood
    /// aside with the planner stop only then (Renato, 13 Dec 2026): while it is asking, or has a turn, or the pass
    /// runs on to a stretch ahead, they leave the planner to it.
    /// </summary>
    /// <summary>
    /// The face-out watch's wait for the planner counted at this fix (fork only): another question since it began (a
    /// planner made again after its inputs changed, the stretch ahead ending at another place) is asked anew and given
    /// its own answer time (<see cref="PlannerAnswerWait.Restart"/>, <see cref="PlannerQuestion"/>).
    /// </summary>
    private bool FaceOutWaitOver(Vec2 here, double speedMps)
    {
        var asked = PlannerAskedNow();
        if (_plannerFaceOutAsked.Is(asked.Planner, asked.EndS)) return _plannerFaceOutWait.Step(here, speedMps);
        _plannerFaceOutAsked = asked;
        return _plannerFaceOutWait.Restart(here, speedMps);
    }

    /// <summary>
    /// The question the search planner is asked now (fork only): the planner, and the end of the stretch ahead of the
    /// tractor as a place along its pass the way it is driven, NaN with none (<see cref="PlannerQuestion"/>).
    /// </summary>
    private PlannerQuestion PlannerAskedNow()
    {
        var link = _uTurnStep.Planner;
        var way = _guidance.Working.IsHeadingSameWay ? Along.WithTrack : Along.AgainstTrack;
        double endS = link?.Here is { Kind: PlaceKind.OnStretch or PlaceKind.BeforeStretch } here
            ? here.S + (int)way * here.ToEnd : double.NaN;
        return new PlannerQuestion(_uTurnStep.HerePlanner, endS);
    }

    private bool PlannerSaysNoTurn => _uTurnStep.Drive is { } drive
        && (drive.End is EndOutcome.NoTurn or EndOutcome.FieldDone
            || drive.State is PlannedDriveState.PastEnd or PlannedDriveState.OnNoStretch);

    /// <summary>
    /// With the search planner and automatic U-turns on (fork only): an obstacle the pass runs into within
    /// <paramref name="reach"/> ahead while the planner has no turn before it (<see cref="PlannerSaysNoTurn"/>). The
    /// planner goes round an obstacle on a pass with a turn of its own; with none (no turn fits, too late) it tells
    /// the operator to take over and the pass is steered on into the obstacle, a soft one too, which no other guard
    /// watches. On a stretch, before one or past the last (engaged inside an obstacle's turn line, or the end driven
    /// past with no turn): an obstacle the planner's pass, walked ahead from the tractor, comes within the rig's reach
    /// of (<see cref="ObstacleOnPassAhead"/>, <see cref="ObstacleNearSegment"/>); on a pass with no stretch, the line
    /// steered walked so. Any obstacle but one driven through: the planner turns at each
    /// (<c>PlannerInputsFromApp</c>). Not on a closed track, whose laps have no U-turns, nor in a turn.
    /// Returns the obstacle's index in the inner boundaries, or -1.
    /// After Sourcery's review of fork #678 (13 Dec 2026): the pass's pieces between the points walked are looked at,
    /// not the points alone (an obstacle narrower than the step across the pass was missed), the rig's reach beside
    /// the line counts (an obstacle beside the pass the implement or the wheels run into was missed), and a pass with
    /// no stretch is walked too, along the line steered (the planner gives no line on it), or straight ahead.
    /// After its fifth review (13 Dec 2026): a stretch that ends at an obstacle is walked too, not taken as an obstacle
    /// met at its end: the planner ends a stretch where the tractor comes within the U-turn distance of an obstacle or
    /// the implement over it as over a hard one, so a low obstacle the implement passes over, or one beside the pass
    /// the rig keeps clear of, took AutoSteer off with the wheels' way clear.
    /// </summary>
    private int PlannerObstacleWithoutTurn(Boundary boundary, Models.Track.Track? track, double reach,
        double easting, double northing, double headingRad, double speedMps, ConfigurationStore config)
    {
        reach = HeldReach(reach);
        // Backing up, the tractor goes away from what is ahead of it, and what it backs towards is not this look's
        // (the heading is the way it faces): nothing looked at, as the fence guard and the hard obstacle guard look only
        // going forward (Sourcery's tenth review of fork #678: a tractor backing up was stopped for an obstacle in front).
        if (track is not { IsClosed: false } || _uTurnStep.IsExecuting || _poseStep.IsReverse
            || _uTurnStep.Planner is not { Here: { } here } || _uTurnStep.HerePlanner is not { } planner)
        {
            _plannerObstacleWaiting = false;
            return -1;
        }
        // A position that is no number can't be judged against the obstacles: AutoSteer goes off, the first obstacle
        // that counts named, rather than every obstacle passed over as clear (each box test with no number is false:
        // Sourcery's ninth review of fork #678). The same for a heading that is no number where it is looked along.
        if (!double.IsFinite(easting) || !double.IsFinite(northing)) return FirstObstacleThatCounts(boundary);
        int pass = _guidance.Working.HowManyPathsAway;
        var way = _guidance.Working.IsHeadingSameWay ? Along.WithTrack : Along.AgainstTrack;
        bool passesOverLow = config.Tool.MayPassOverLowObstacles;
        var (hardKeepOut, softKeepOut) = PlannerKeepOuts(config.ActualToolWidth, config.Tool.Offset, config.Vehicle.TrackWidth);
        // A pass with no stretch has no end for the planner to turn at (its drive tells the operator to take over, and
        // says so: OnNoStretch): the line steered is walked whatever the planner is asking. Behind PlannerSaysNoTurn,
        // a manual turn asked there and not yet answered (the drive then says ManualAsked) took the look to the wait for
        // an end, which a pass with no stretch never has, and AutoSteer stayed on into an obstacle on the line until the
        // planner answered (Sourcery's tenth review of fork #678). A turn it answers with is driven at once: no look then.
        if (here.Kind is PlaceKind.NoStretch)
        {
            _plannerObstacleWaiting = false;
            if (!double.IsFinite(headingRad)) return FirstObstacleThatCounts(boundary);
            var line = _guidance.SteeredLineNow(track, config);
            if (line is { Count: >= 2 })
                return ObstacleAlongLine(boundary, line, easting, northing, headingRad, reach, hardKeepOut, softKeepOut, passesOverLow);
            return ObstacleNearSegment(boundary, easting, northing,
                easting + reach * Math.Sin(headingRad), northing + reach * Math.Cos(headingRad),
                hardKeepOut, softKeepOut, passesOverLow);
        }
        if (!PlannerSaysNoTurn)
            return PlannerObstacleStillAsked(track, here, planner, pass, way, reach, easting, northing, speedMps, boundary,
                hardKeepOut, softKeepOut, passesOverLow);
        _plannerObstacleWaiting = false;
        // On a stretch, before one or past the last: the pass walked ahead, the rig's reach from it (the planner ends a
        // stretch where the tractor comes within the U-turn distance of an obstacle, or the implement over it as over a
        // hard one: a low obstacle the implement passes over, or one beside the pass the rig keeps clear of, ended the
        // stretch with the wheels' way clear; Sourcery's fifth review of fork #678).
        if (here.Kind is PlaceKind.OnStretch or PlaceKind.BeforeStretch or PlaceKind.PastLastStretch)
            return ObstacleOnPassAhead(boundary, planner, pass, here.S, way, easting, northing, reach,
                hardKeepOut, softKeepOut, passesOverLow);
        return -1;
    }

    /// <summary>
    /// The stretch ahead ends at an obstacle within the guard's reach and the search planner has not yet answered for
    /// that end (no turn found and none laid out; fork only): its answer is waited for (<see cref="PlannerAnswerWait"/>,
    /// twice its answer time driven), then the pass is walked ahead as with no turn (<see cref="ObstacleOnPassAhead"/>:
    /// the obstacle the rig comes within reach of, not the one the stretch ends at, Sourcery's fifth review). Waited for
    /// with no end, AutoSteer stayed on to the obstacle with a planner that never answered (Sourcery's third review of
    /// fork #678). Returns the obstacle's index once the wait is over and the rig's way meets one, else -1.
    /// After its sixth review (13 Dec 2026): the wait starts in the gap before such a stretch too (it started only on
    /// the stretch, a short stretch after a gap leaving less of the reach to stop in), and a turn laid out holds it
    /// rather than ending it.
    /// </summary>
    private int PlannerObstacleStillAsked(Models.Track.Track track, Place here, ITurnPlanner planner, int pass, Along way,
        double reach, double easting, double northing, double speedMps, Boundary boundary,
        double hardKeepOut, double softKeepOut, bool passesOverLow)
    {
        bool endNear = here is { Kind: PlaceKind.OnStretch or PlaceKind.BeforeStretch, EndAhead: EndCause.Obstacle }
            && here.ToEnd <= reach;
        if (!endNear)
        {
            _plannerObstacleWaiting = false;
            return -1;
        }
        var at = new Vec2(easting, northing);
        double endS = here.S + (int)way * here.ToEnd;
        bool turnLaidOut = _uTurnStep.TurnPath != null || _uTurnStep.Drive?.End is EndOutcome.Turn;
        bool sameWait = _plannerObstacleWaiting && ReferenceEquals(track, _plannerObstacleTrack)
            && pass == _plannerObstaclePass && way == _plannerObstacleWay;
        if (turnLaidOut)
        {
            // The planner has a turn for it: a wait under way is held at its start, what was waited for before kept
            // (PlannerAnswerWait.Hold), so a turn dropped is waited for again no longer than one answer time and the
            // waits together no longer than PlannerAnswerMostWaits (let go, the next wait started afresh, and a planner
            // that kept laying out turns and dropping them was never waited for to the obstacle: Sourcery's sixth
            // review of fork #678).
            if (sameWait)
            {
                _plannerObstacleAsked = new PlannerQuestion(planner, endS);
                _plannerObstacleWait.Hold(at);
            }
            return -1;
        }
        if (!sameWait)
        {
            _plannerObstacleWaiting = true;
            _plannerObstacleTrack = track;
            _plannerObstaclePass = pass;
            _plannerObstacleWay = way;
            _plannerObstacleAsked = new PlannerQuestion(planner, endS);
            _plannerObstacleWait.Start(at);
            return -1;
        }
        bool over;
        if (!_plannerObstacleAsked.Is(planner, endS))
        {
            // Another question (the planner made again after an edit, the stretch ending at another place): its own
            // answer time from here (Sourcery's fourth review of fork #678).
            _plannerObstacleAsked = new PlannerQuestion(planner, endS);
            over = _plannerObstacleWait.Restart(at, speedMps);
        }
        else over = _plannerObstacleWait.Step(at, speedMps);
        if (!over) return -1;
        // Its answer waited for: the obstacle the pass walked ahead comes within the rig's reach of, as with no turn
        // (still waited over until then: the next fix looks again).
        int hit = ObstacleOnPassAhead(boundary, planner, pass, here.S, way, easting, northing, reach,
            hardKeepOut, softKeepOut, passesOverLow);
        if (hit >= 0) _plannerObstacleWaiting = false;
        return hit;
    }

    /// <summary>
    /// The planner's pass walked ahead from the tractor's place on it (<paramref name="s"/>, the way it is driven) to
    /// <paramref name="reach"/>, each piece looked at by <see cref="ObstacleNearSegment"/>; the first obstacle met, or
    /// -1 (fork only). The pass's line ends where an open line stops: the rest of the reach is looked at straight on
    /// along its last heading, as the tractor goes on (Sourcery's second review of fork #678). A tractor more than
    /// <see cref="PlannerApproachFromM"/> off the pass has its way onto it looked at too, as the piece from the tractor
    /// to the pass's point <see cref="ApproachAlong"/> ahead (the steering brings it onto the pass within about that,
    /// <see cref="ObstacleAlongLine"/>'s estimate): the walk started on the pass, and an obstacle between an off-line
    /// tractor and the pass was never looked at (Sourcery's fourth review of fork #678). Nothing allocated.
    /// After its eighth review (13 Dec 2026): the pieces are looked at a run at a time, as many as lie within
    /// <see cref="PlannerRunTolerance"/> of one straight line (<see cref="RunAhead"/>), so a big obstacle's outline is
    /// walked once for a straight pass, not once for each of its 0.5 m pieces.
    /// </summary>
    internal static int ObstacleOnPassAhead(Boundary boundary, ITurnPlanner planner, int pass, double s, Along way,
        double easting, double northing, double reach, double hardKeepOut, double softKeepOut, bool passesOverLow)
    {
        int dir = (int)way;
        reach = HeldReach(reach);
        int steps = Math.Max(1, (int)Math.Ceiling(reach / PlannerObstacleStep));
        double step = reach / steps;
        var from = planner.PointOn(pass, s, way);
        // A point of the pass that is no number can't be judged against the obstacles (every box test with it is
        // false, and an obstacle on the pass was passed over as clear: Sourcery's twelfth review of fork #678):
        // AutoSteer goes off, the first obstacle that counts named, as for a place that is no number.
        if (!IsFinitePoint(from)) return FirstObstacleThatCounts(boundary);
        double off = GeometryMath.Distance(new Vec2(easting, northing), new Vec2(from.Easting, from.Northing));
        if (off > PlannerApproachFromM)
        {
            double approach = Math.Min(reach, ApproachAlong(off));
            var onto = planner.PointOn(pass, s + dir * approach, way);
            if (!IsFinitePoint(onto)) return FirstObstacleThatCounts(boundary);
            // Past the end of the pass's line the point stays at its end: on straight along its heading.
            double beyondEnd = approach - GeometryMath.Distance(new Vec2(from.Easting, from.Northing), new Vec2(onto.Easting, onto.Northing));
            double ontoE = onto.Easting, ontoN = onto.Northing;
            if (beyondEnd > PlannerObstacleStep)
            {
                if (!double.IsFinite(onto.Heading)) return FirstObstacleThatCounts(boundary);
                ontoE += beyondEnd * Math.Sin(onto.Heading);
                ontoN += beyondEnd * Math.Cos(onto.Heading);
            }
            int hitOnto = ObstacleNearSegment(boundary, easting, northing, ontoE, ontoN, hardKeepOut, softKeepOut, passesOverLow);
            if (hitOnto >= 0) return hitOnto;
        }
        // The pieces walked are looked at a run at a time: pieces that stay within PlannerRunTolerance of one straight
        // line are one segment, the keep-outs that much wider (twice: the run's chord and the pass each within it), so
        // a straight pass is one look and a big obstacle's outline is not walked again for every 0.5 m of it
        // (Sourcery's eighth review of fork #678). A run that meets an obstacle is walked piece by piece again, so
        // the obstacle named is the first along the pass, as before.
        double runHard = hardKeepOut + 2 * PlannerRunTolerance, runSoft = softKeepOut + 2 * PlannerRunTolerance;
        var run = from;
        int runK = 0;
        double uE = 0, uN = 0, runAlong = 0;
        bool runHasWay = false;
        var beforeFrom = from; // the walk's point before `from` (its point k - 2), for the way walked to the line's end
        for (int k = 1; k <= steps; k++)
        {
            var to = planner.PointOn(pass, s + dir * step * k, way);
            if (!IsFinitePoint(to)) return FirstObstacleThatCounts(boundary);
            if (GeometryMath.Distance(new Vec2(from.Easting, from.Northing), new Vec2(to.Easting, to.Northing)) <= PlannerPointStillM)
            {
                // The point did not move. Where the pass's line ends it stays at its end, as far as the walk goes: the
                // run so far, then straight on along its last heading for the rest of the reach. Anywhere else (a hairpin
                // whose chord is next to nothing) the walk goes on. A chord under half a step was taken for the end, and a
                // pass bent sharply was looked at straight on past the bend (Sourcery's thirteenth review of fork #678); a
                // sharp bend's short pieces are walked as any others.
                var furthest = planner.PointOn(pass, s + dir * reach, way);
                if (!IsFinitePoint(furthest)) return FirstObstacleThatCounts(boundary);
                if (GeometryMath.Distance(new Vec2(from.Easting, from.Northing), new Vec2(furthest.Easting, furthest.Northing)) > PlannerPointStillM)
                    continue;
                int hitRun = RunAhead(boundary, planner, pass, s, way, step, runK, k - 1, run, from,
                    hardKeepOut, softKeepOut, runHard, runSoft, passesOverLow);
                if (hitRun >= 0) return hitRun;
                if (!double.IsFinite(from.Heading)) return FirstObstacleThatCounts(boundary);
                // The way walked to the end: the whole steps before the point before it, and the piece from that point to
                // the end (the end lies within that step). Counted as k - 2 whole steps, the look went one step past the
                // reach when the end lay on a point of the walk (Sourcery's sixteenth review of fork #678). On a bend the
                // piece's chord is a little under its length, so the look is never short of the reach.
                double walked = k >= 2
                    ? step * (k - 2) + GeometryMath.Distance(new Vec2(beforeFrom.Easting, beforeFrom.Northing), new Vec2(from.Easting, from.Northing))
                    : 0;
                double left = Math.Max(0, reach - walked);
                return ObstacleNearSegment(boundary, from.Easting, from.Northing,
                    from.Easting + left * Math.Sin(from.Heading), from.Northing + left * Math.Cos(from.Heading),
                    hardKeepOut, softKeepOut, passesOverLow);
            }
            double re = to.Easting - run.Easting, rn = to.Northing - run.Northing;
            if (!runHasWay)
            {
                double len = Math.Sqrt(re * re + rn * rn);
                uE = re / len;
                uN = rn / len;
                runAlong = len;
                runHasWay = true;
            }
            else
            {
                double along = re * uE + rn * uN, across = Math.Abs(re * uN - rn * uE);
                if (across <= PlannerRunTolerance && along > runAlong) runAlong = along;
                else
                {
                    // Off the run's line: the run up to the point before is looked at, and a new run starts there.
                    int hitRun = RunAhead(boundary, planner, pass, s, way, step, runK, k - 1, run, from,
                        hardKeepOut, softKeepOut, runHard, runSoft, passesOverLow);
                    if (hitRun >= 0) return hitRun;
                    run = from;
                    runK = k - 1;
                    double ne = to.Easting - from.Easting, nn = to.Northing - from.Northing, len = Math.Sqrt(ne * ne + nn * nn);
                    uE = ne / len;
                    uN = nn / len;
                    runAlong = len;
                }
            }
            beforeFrom = from;
            from = to;
        }
        return RunAhead(boundary, planner, pass, s, way, step, runK, steps, run, from,
            hardKeepOut, softKeepOut, runHard, runSoft, passesOverLow);
    }

    /// <summary>
    /// One run of <see cref="ObstacleOnPassAhead"/>'s walk, from its point <paramref name="kFrom"/> (<paramref name="a"/>)
    /// to its point <paramref name="kTo"/> (<paramref name="b"/>), looked at as one segment with the keep-outs widened by
    /// the run's tolerance; one that meets an obstacle is walked again piece by piece with the keep-outs as given, the
    /// first obstacle met along it returned (the run's own when no piece meets one: it is within the tolerance). -1 for
    /// none. Nothing allocated.
    /// </summary>
    private static int RunAhead(Boundary boundary, ITurnPlanner planner, int pass, double s, Along way, double step,
        int kFrom, int kTo, Vec3 a, Vec3 b, double hardKeepOut, double softKeepOut, double runHard, double runSoft,
        bool passesOverLow)
    {
        if (kTo <= kFrom) return -1;
        int hit = ObstacleNearSegment(boundary, a.Easting, a.Northing, b.Easting, b.Northing, runHard, runSoft, passesOverLow);
        if (hit < 0 || kTo == kFrom + 1) return hit;
        var p = a;
        for (int k = kFrom + 1; k <= kTo; k++)
        {
            var q = planner.PointOn(pass, s + (int)way * step * k, way);
            if (!IsFinitePoint(q)) return FirstObstacleThatCounts(boundary);
            int first = ObstacleNearSegment(boundary, p.Easting, p.Northing, q.Easting, q.Northing,
                hardKeepOut, softKeepOut, passesOverLow);
            if (first >= 0) return first;
            p = q;
        }
        return hit;
    }

    /// <summary>Whether a point of the planner's pass has a place that is a number (its heading is looked at only
    /// where it is used).</summary>
    private static bool IsFinitePoint(Vec3 p) => double.IsFinite(p.Easting) && double.IsFinite(p.Northing);

    /// <summary>How far a piece of the pass may lie off the straight line of its run in
    /// <see cref="ObstacleOnPassAhead"/>'s walk and still be looked at in it, metres.</summary>
    private const double PlannerRunTolerance = 0.01;

    /// <summary>The step the pass is walked ahead in by <see cref="PlannerObstacleWithoutTurn"/>, metres: as this
    /// method's own look (<c>YouTurnCreationService.TurnObstacleAhead</c>).</summary>
    private const double PlannerObstacleStep = 0.5;

    /// <summary>
    /// The furthest the planner's obstacle guard walks ahead, metres: its reach (10 m and 2 s of travel) at 162 km/h.
    /// The walk's pieces are counted from the reach, and a speed read wrong, far over what a tractor drives, held the
    /// GPS cycle in it (Sourcery's sixth review of fork #678).
    /// </summary>
    internal const double PlannerObstacleMostReachM = 100.0;

    /// <summary>
    /// How little a point of the planner's pass may move from one step of <see cref="ObstacleOnPassAhead"/>'s walk to
    /// the next and still be standing, metres: past the end of an open pass's line the planner gives its end again,
    /// to the last digit, so only a point that does not move at all is at the end (with the walk's furthest point there
    /// too, as a hairpin can bring a point back next to where it was).
    /// </summary>
    private const double PlannerPointStillM = 1e-6;

    /// <summary>
    /// How far <see cref="PlannerObstacleWithoutTurn"/> keeps the rig from an obstacle beside the pass, metres: from one
    /// hard for the implement half the implement and its offset, or half the track and 0.3 m if wider (the bend's
    /// keep-out with no margin); from one it may go over the wheels', half the track and 0.3 m. A measure that is no
    /// number is none (Sourcery's eighth review of fork #678: a tool offset that was no number made every keep-out no
    /// number, and no obstacle was ever near).
    /// </summary>
    internal static (double Hard, double Soft) PlannerKeepOuts(double toolWidth, double toolOffset, double trackWidth)
    {
        // A width under 0 is none too: a track width under 0 made the hard keep-out less than the wheels' own room, and a
        // hard obstacle beside the pass the wheels run into was not met (Sourcery's thirteenth review of fork #678).
        double track = Math.Max(0, FiniteOrZero(trackWidth));
        return (AgOpenWeb.Services.Track.ObstacleDetour.KeepOutFor(Math.Max(0, FiniteOrZero(toolWidth)), FiniteOrZero(toolOffset), track, 0),
            track / 2 + PlannerObstacleWheelRoom);
    }

    /// <summary>A measure from the settings, or none (0) when it is no number.</summary>
    private static double FiniteOrZero(double value) => double.IsFinite(value) ? value : 0;

    /// <summary>The reach walked, held to <see cref="PlannerObstacleMostReachM"/>; a reach that is no number is the
    /// guard's least, <see cref="ObstacleStopDistance"/>.</summary>
    private static double HeldReach(double reach) =>
        double.IsNaN(reach) ? ObstacleStopDistance : Math.Clamp(reach, 0, PlannerObstacleMostReachM);

    /// <summary>The room the tractor's wheels keep from an obstacle beside them, metres, as a bend keeps
    /// (<see cref="AgOpenWeb.Services.Track.ObstacleDetour.KeepOutFor"/>): <see cref="PlannerObstacleWithoutTurn"/>'s reach from the line for an
    /// obstacle the implement may go over.</summary>
    private const double PlannerObstacleWheelRoom = 0.3;

    /// <summary>
    /// The first obstacle the lap steered meets within <paramref name="reach"/>, with what the rig keeps from it, or -1;
    /// <paramref name="seenAhead"/>, the one seen straight ahead, when there is no lap to look along. Fork only.
    /// </summary>
    private int ObstacleOnLapAhead(Boundary boundary, Models.Track.Track track, int seenAhead, double reach,
        double easting, double northing, double headingRad, ConfigurationStore config)
    {
        if (_guidance.LapNow(track, config) is not { Count: > 2 } lap) return seenAhead;
        var (hard, soft) = PlannerKeepOuts(config.ActualToolWidth, config.Tool.Offset, config.Vehicle.TrackWidth);
        return ObstacleAlongLine(boundary, lap, easting, northing, headingRad, reach, hard, soft,
            config.Tool.MayPassOverLowObstacles, closed: true);
    }

    /// <summary>
    /// The line steered walked ahead from the tractor's nearest point on it, the way the tractor faces, to
    /// <paramref name="reach"/>, each piece looked at by <see cref="ObstacleNearSegment"/>; the first obstacle met, or
    /// -1. Nothing allocated. Fork only.
    /// After Sourcery's third review of fork #678 (13 Dec 2026): a line that ends within the reach is looked at on
    /// straight along its last heading for the rest of it, as the tractor goes on (it stopped at the line's end); and a
    /// tractor more than <see cref="PlannerApproachFromM"/> off the line has its way onto it looked at too, as the
    /// piece from the tractor to the line's point <see cref="ApproachAlong"/> ahead of its nearest point (the steering
    /// brings it onto the line within about that), so an obstacle between the tractor and the line, which the line
    /// itself goes by, is met (the walk started on the line and never looked at that way).
    /// After its fourteenth and fifteenth reviews (13 Dec 2026): a line with a point that is no number anywhere, or
    /// with no piece, names the first obstacle that counts, never a clear way (looked at only ahead within the reach,
    /// a gap behind the tractor let the nearest piece be one past it). After its seventeenth: so does a line whose
    /// points are all at one place, and the way at a point of the line is to its next point at another place (a point
    /// repeated beside it gave no way, and nothing was looked at past the line's end). After its eighteenth: where the
    /// line crosses itself near the tractor, the branch it follows is the piece clearly more along its heading, hardly
    /// further than the nearest (the nearest piece, on the other branch, was walked, and an obstacle on the way the
    /// tractor goes was missed).
    /// <paramref name="closed"/>: the line is a lap, walked on across its seam and once round at most, never straight on.
    /// </summary>
    internal static int ObstacleAlongLine(Boundary boundary, List<Vec3> line, double easting, double northing,
        double headingRad, double reach, double hardKeepOut, double softKeepOut, bool passesOverLow, bool closed = false)
    {
        int nearest = -1;
        double nearestD = double.MaxValue, nearestE = 0, nearestN = 0, nearestT = 0;
        // A point of the line that is no number, anywhere: the line can't be trusted to say where the tractor is on it
        // or what lies ahead, so AutoSteer goes off, the first obstacle that counts named, as for a place that is no
        // number. Looked at only ahead within the reach (Sourcery's fourteenth review of fork #678), a gap behind the
        // tractor let the nearest piece be one past it, and what the gap hid was taken as clear (its fifteenth).
        for (int i = 0; i < line.Count; i++)
            if (!IsFinitePoint(line[i])) return FirstObstacleThatCounts(boundary);
        bool anyPiece = false;
        for (int i = 0; i + 1 < line.Count; i++)
        {
            double ax = line[i].Easting, ay = line[i].Northing, bx = line[i + 1].Easting, by = line[i + 1].Northing;
            double dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
            if (len2 > 0) anyPiece = true;
            double t = len2 > 0 ? Math.Clamp(((easting - ax) * dx + (northing - ay) * dy) / len2, 0, 1) : 0;
            double pe = ax + t * dx, pn = ay + t * dy;
            double d = (easting - pe) * (easting - pe) + (northing - pn) * (northing - pn);
            if (d < nearestD) { nearestD = d; nearest = i; nearestE = pe; nearestN = pn; nearestT = t; }
        }
        // A line with no piece can't be walked: the same. Nor can one whose points are all at one place: it has no way
        // to look along, and only that place was looked at (Sourcery's seventeenth review of fork #678).
        if (nearest < 0 || !anyPiece) return FirstObstacleThatCounts(boundary);
        reach = HeldReach(reach);
        double hE = Math.Sin(headingRad), hN = Math.Cos(headingRad);
        // A line that crosses itself near the tractor (a curve driven in a loop): at the crossing the nearest piece can
        // be on the other branch, and the walk went along it. Of the pieces hardly further than the nearest
        // (PlannerBranchTolM), one clearly more along the tractor's heading (PlannerBranchAlignGain) is the branch it
        // follows (Sourcery's eighteenth review of fork #678). Two branches as much along it (a hairpin) keep the nearest.
        double branchWithin = Math.Sqrt(nearestD) + PlannerBranchTolM;
        double alignToBeat = PieceAlong(line, nearest, hE, hN) + PlannerBranchAlignGain;
        int branch = -1;
        double branchD = double.MaxValue, branchE = 0, branchN = 0, branchT = 0;
        for (int i = 0; i + 1 < line.Count; i++)
        {
            if (i == nearest || PieceAlong(line, i, hE, hN) <= alignToBeat) continue;
            double ax = line[i].Easting, ay = line[i].Northing, dx = line[i + 1].Easting - ax, dy = line[i + 1].Northing - ay;
            double len2 = dx * dx + dy * dy;
            double t = Math.Clamp(((easting - ax) * dx + (northing - ay) * dy) / len2, 0, 1);
            double pe = ax + t * dx, pn = ay + t * dy;
            double d = (easting - pe) * (easting - pe) + (northing - pn) * (northing - pn);
            if (Math.Sqrt(d) > branchWithin || d >= branchD) continue;
            branch = i; branchD = d; branchE = pe; branchN = pn; branchT = t;
        }
        if (branch >= 0) { nearest = branch; nearestD = branchD; nearestE = branchE; nearestN = branchN; nearestT = branchT; }
        int step, next;
        double dirE, dirN;
        int vertex = nearestT >= 1 ? nearest + 1 : nearestT <= 0 ? nearest : -1;
        if (vertex >= 0)
        {
            // The tractor's nearest point is a point of the line: the way it faces from there is the piece on either
            // side more along its heading (past an end, straight on). Its nearest piece alone, at a sharp bend the piece
            // behind it, sent the walk back along the line (Sourcery's eighth review of fork #678). Each way is to the
            // next point at another place: a point repeated beside it gave no way, and the walk then looked nowhere past
            // the line's end (Sourcery's seventeenth review).
            var (fE, fN) = WayAlong(line, vertex, 1);
            if (fE == 0 && fN == 0) (fE, fN) = Opposite(WayAlong(line, vertex, -1));
            var (bE, bN) = WayAlong(line, vertex, -1);
            if (bE == 0 && bN == 0) (bE, bN) = Opposite(WayAlong(line, vertex, 1));
            bool forward = fE * hE + fN * hN >= bE * hE + bN * hN;
            step = forward ? 1 : -1;
            next = vertex + step;
            (dirE, dirN) = forward ? (fE, fN) : (bE, bN);
        }
        else
        {
            // The way along the line the tractor faces: its piece's direction against the tractor's heading.
            var (se, sn) = UnitFrom(line[nearest], line[nearest + 1]);
            step = se * hE + sn * hN >= 0 ? 1 : -1;
            next = step > 0 ? nearest + 1 : nearest;
            (dirE, dirN) = (step * se, step * sn);
        }
        double off = Math.Sqrt(nearestD);
        double approach = off > PlannerApproachFromM ? Math.Min(reach, ApproachAlong(off)) : double.NaN;
        double left = reach, fromE = nearestE, fromN = nearestN;
        int pieces = 0;
        while (left > 0)
        {
            if (closed)
            {
                // A lap goes on across its seam (its last point repeats its first: a piece of no length), once round.
                if (pieces++ > line.Count) break;
                if (next >= line.Count) next = 0;
                else if (next < 0) next = line.Count - 1;
            }
            else if (next < 0 || next >= line.Count) break;
            double toE = line[next].Easting, toN = line[next].Northing;
            double len = Math.Sqrt((toE - fromE) * (toE - fromE) + (toN - fromN) * (toN - fromN));
            if (len > 1e-9) { dirE = (toE - fromE) / len; dirN = (toN - fromN) / len; }
            if (len > left)
            {
                toE = fromE + (toE - fromE) * left / len;
                toN = fromN + (toN - fromN) * left / len;
                len = left;
            }
            // The way onto the line: from the tractor to the line's point that far ahead.
            double walked = reach - left;
            if (!double.IsNaN(approach) && walked + len >= approach)
            {
                double t = len > 1e-9 ? (approach - walked) / len : 0;
                int onto = ObstacleNearSegment(boundary, easting, northing, fromE + (toE - fromE) * t, fromN + (toN - fromN) * t,
                    hardKeepOut, softKeepOut, passesOverLow);
                if (onto >= 0) return onto;
                approach = double.NaN;
            }
            int hit = ObstacleNearSegment(boundary, fromE, fromN, toE, toN, hardKeepOut, softKeepOut, passesOverLow);
            if (hit >= 0) return hit;
            left -= len;
            fromE = toE;
            fromN = toN;
            next += step;
        }
        if (left <= 1e-9) return -1;
        if (closed) // once round with nothing met, on a lap shorter than the look: the way onto it is all that is left
            return double.IsNaN(approach) ? -1
                : ObstacleNearSegment(boundary, easting, northing, fromE, fromN, hardKeepOut, softKeepOut, passesOverLow);
        // The line ends within the reach: the rest straight on along its last heading. A tractor already past its end
        // is looked ahead of from where it is along that heading, never from the line's end behind it, and its way
        // onto the line's run-on judged from there (Sourcery's eighth review of fork #678: from the end, an obstacle
        // the tractor had passed stopped it).
        double past = (easting - fromE) * dirE + (northing - fromN) * dirN;
        if (past > 0)
        {
            fromE += dirE * past;
            fromN += dirN * past;
            double across = Math.Abs((easting - fromE) * dirN - (northing - fromN) * dirE);
            approach = across > PlannerApproachFromM ? reach - left + Math.Min(left, ApproachAlong(across)) : double.NaN;
        }
        double endE = fromE + dirE * left, endN = fromN + dirN * left;
        if (!double.IsNaN(approach))
        {
            double t = (approach - (reach - left)) / left;
            int onto = ObstacleNearSegment(boundary, easting, northing, fromE + dirE * left * t, fromN + dirN * left * t,
                hardKeepOut, softKeepOut, passesOverLow);
            if (onto >= 0) return onto;
        }
        return ObstacleNearSegment(boundary, fromE, fromN, endE, endN, hardKeepOut, softKeepOut, passesOverLow);
    }

    /// <summary>
    /// The first obstacle not driven through (by its place in the inner boundaries), or -1 with none (fork only): the
    /// one named when the tractor's place or heading is no number and no obstacle can be judged
    /// (<see cref="PlannerObstacleWithoutTurn"/>).
    /// </summary>
    internal static int FirstObstacleThatCounts(Boundary boundary)
    {
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
            if (!boundary.InnerBoundaries[i].IsDriveThrough && boundary.InnerBoundaries[i].IsValid) return i;
        return -1;
    }

    /// <summary>The unit vector from <paramref name="a"/> to <paramref name="b"/>; none (0, 0) for two points at one
    /// place.</summary>
    private static (double E, double N) UnitFrom(Vec3 a, Vec3 b)
    {
        double e = b.Easting - a.Easting, n = b.Northing - a.Northing, len = Math.Sqrt(e * e + n * n);
        return len > 0 ? (e / len, n / len) : (0, 0);
    }

    /// <summary>
    /// The unit vector from the line's point <paramref name="vertex"/> to its next point at another place the way
    /// <paramref name="step"/> goes (+1 on, -1 back); none (0, 0) when every point that way is at the same place.
    /// </summary>
    private static (double E, double N) WayAlong(List<Vec3> line, int vertex, int step)
    {
        for (int j = vertex + step; j >= 0 && j < line.Count; j += step)
        {
            var u = UnitFrom(line[vertex], line[j]);
            if (u.E != 0 || u.N != 0) return u;
        }
        return (0, 0);
    }

    private static (double E, double N) Opposite((double E, double N) u) => (-u.E, -u.N);

    /// <summary>How much a piece of the line lies along the heading (<paramref name="hE"/>, <paramref name="hN"/>), either
    /// way: 1 along it, 0 square to it or with no length (fork only).</summary>
    private static double PieceAlong(List<Vec3> line, int i, double hE, double hN)
    {
        var (uE, uN) = UnitFrom(line[i], line[i + 1]);
        return Math.Abs(uE * hE + uN * hN);
    }

    /// <summary>How much further than the nearest piece of the line another piece may be and still be the branch the
    /// tractor follows, when it lies clearly more along its heading (<see cref="ObstacleAlongLine"/>; fork only).</summary>
    private const double PlannerBranchTolM = 0.5;

    /// <summary>How much more along the tractor's heading such a piece must lie (a cosine: about 37 degrees from along
    /// it), so a bend of one branch never takes another piece of it for another branch (fork only).</summary>
    private const double PlannerBranchAlignGain = 0.2;

    /// <summary>How far off the line steered the tractor's way onto it is looked at by <see cref="ObstacleAlongLine"/>,
    /// metres: nearer, the way onto it is the line.</summary>
    private const double PlannerApproachFromM = 0.3;

    /// <summary>
    /// How far along the line steered, from the tractor's nearest point on it, the tractor is taken to be back on it,
    /// metres, for a tractor <paramref name="off"/> metres beside it: three times that and at least 4 m, about as far as
    /// the steering's goal ahead takes to bring it onto the line at a working speed. An estimate of the way, not the way.
    /// </summary>
    private static double ApproachAlong(double off) => Math.Max(4.0, 3 * off);

    /// <summary>
    /// The obstacle not driven through (by its place in the inner boundaries) that a piece of the pass, from A to B,
    /// crosses, lies in, or comes within the rig's reach of, the one met first along it of several: <paramref name="hardKeepOut"/>
    /// for one hard for the implement (half the implement and its offset, or half the track if wider: the bend's
    /// keep-out with no margin), <paramref name="softKeepOut"/> for one it may go over (the tractor's wheels). -1 for
    /// none. Two pieces that do not cross are nearest at an end of one of them. An obstacle whose bounding box is
    /// nowhere near the piece is left out before its edges are looked at (<see cref="BoundaryPolygon.BoxOverlaps"/>;
    /// Sourcery's sixth review of fork #678). An outline with a corner that is no number is met by every piece
    /// (<see cref="BoundaryPolygon.IsFinite"/>; its fourteenth review). Nothing allocated. Fork only.
    /// </summary>
    private static int ObstacleNearSegment(Boundary boundary, double ax, double ay, double bx, double by,
        double hardKeepOut, double softKeepOut, bool passesOverLow)
    {
        // Of two or more the piece meets, the one it comes within its keep-out of first, from A (the way it is walked),
        // is named: the first in the inner boundaries was, and the piece of a line steered can be metres long, so the
        // disengage reason could name an obstacle further along than the one the tractor meets first (Sourcery's ninth
        // review of fork #678). Ranked by their distance from A until its tenth: an obstacle beside A, met further on,
        // came before one across the piece just ahead.
        int best = -1;
        double bestT = double.PositiveInfinity;
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
        {
            var inner = boundary.InnerBoundaries[i];
            if (inner.IsDriveThrough || !inner.IsValid) continue;
            double keep = inner.IsHardForImplement(passesOverLow) ? hardKeepOut : softKeepOut;
            if (!(keep >= 0)) keep = 0; // no number: the piece itself (Sourcery's eighth review of fork #678)
            if (!SegmentMeets(inner, ax, ay, bx, by, keep)) continue;
            if (best < 0 && i == boundary.InnerBoundaries.Count - 1) return i;
            double t = FirstContact(inner, ax, ay, bx, by, keep);
            if (best < 0 || t < bestT)
            {
                bestT = t;
                best = i;
            }
        }
        return best;
    }

    /// <summary>Whether the piece A to B crosses <paramref name="inner"/>, lies in it or comes within
    /// <paramref name="keep"/> of it (<see cref="ObstacleNearSegment"/>).</summary>
    private static bool SegmentMeets(BoundaryPolygon inner, double ax, double ay, double bx, double by, double keep)
    {
        double minE = Math.Min(ax, bx) - keep, maxE = Math.Max(ax, bx) + keep;
        double minN = Math.Min(ay, by) - keep, maxN = Math.Max(ay, by) + keep;
        // An outline whose box is nowhere near: none of its edges looked at (Sourcery's sixth review of fork #678).
        if (!inner.BoxOverlaps(minE, maxE, minN, maxN)) return false;
        // An outline with a corner that is no number can't be judged against the piece: met, never passed over as
        // clear (Sourcery's fourteenth review of fork #678: its edges with no number were skipped).
        if (!inner.IsFinite) return true;
        if (inner.IsPointInside(ax, ay) || inner.IsPointInside(bx, by)) return true;
        var pts = inner.Points;
        WorkCounters.PolygonEdges += pts.Count;
        for (int k = 0; k < pts.Count; k++)
        {
            var p = pts[k];
            var q = pts[(k + 1) % pts.Count];
            if (Math.Max(p.Easting, q.Easting) < minE || Math.Min(p.Easting, q.Easting) > maxE
                || Math.Max(p.Northing, q.Northing) < minN || Math.Min(p.Northing, q.Northing) > maxN)
                continue;
            if (GeometryMath.SegmentsIntersect(ax, ay, bx, by, p.Easting, p.Northing, q.Easting, q.Northing)) return true;
            if (GeometryMath.PointToSegmentDistance(ax, ay, p.Easting, p.Northing, q.Easting, q.Northing) <= keep
                || GeometryMath.PointToSegmentDistance(bx, by, p.Easting, p.Northing, q.Easting, q.Northing) <= keep
                || GeometryMath.PointToSegmentDistance(p.Easting, p.Northing, ax, ay, bx, by) <= keep
                || GeometryMath.PointToSegmentDistance(q.Easting, q.Northing, ax, ay, bx, by) <= keep)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Where along the piece A to B (0 at A, 1 at B) it first comes within <paramref name="keep"/> of the outline of
    /// <paramref name="inner"/>, or into it: 0 with A inside; looked at only for an obstacle the piece meets, to name
    /// the one met first of several (<see cref="ObstacleNearSegment"/>). A piece that goes into the obstacle crosses an
    /// edge on the way, and is within any keep-out of that edge there.
    /// </summary>
    private static double FirstContact(BoundaryPolygon inner, double ax, double ay, double bx, double by, double keep)
    {
        if (!inner.IsFinite || inner.IsPointInside(ax, ay)) return 0;
        var pts = inner.Points;
        WorkCounters.PolygonEdges += pts.Count;
        double dx = bx - ax, dy = by - ay, best = double.PositiveInfinity;
        for (int k = 0; k < pts.Count; k++)
        {
            var p = pts[k];
            var q = pts[(k + 1) % pts.Count];
            best = Math.Min(best, CapsuleEntry(ax, ay, dx, dy, p.Easting, p.Northing, q.Easting, q.Northing, keep));
        }
        return best;
    }

    /// <summary>
    /// The least t from 0 to 1 at which the point A + t·d is within <paramref name="keep"/> of the edge P to Q, or
    /// infinity for none. The ground within that of an edge is a disc at each end and the band between them, so the
    /// first time in it is the first time in any of the three.
    /// </summary>
    internal static double CapsuleEntry(double ax, double ay, double dx, double dy,
        double px, double py, double qx, double qy, double keep)
    {
        double t = Math.Min(DiscEntry(ax, ay, dx, dy, px, py, keep), DiscEntry(ax, ay, dx, dy, qx, qy, keep));
        double ex = qx - px, ey = qy - py, len = Math.Sqrt(ex * ex + ey * ey);
        if (!(len > 0)) return t;
        double ux = ex / len, uy = ey / len;
        // A and d in the edge's own frame: along it from P, and across it.
        double aAlong = (ax - px) * ux + (ay - py) * uy, aAcross = (ax - px) * uy - (ay - py) * ux;
        double dAlong = dx * ux + dy * uy, dAcross = dx * uy - dy * ux;
        var (acrossFrom, acrossTo) = Within(aAcross, dAcross, -keep, keep);
        var (alongFrom, alongTo) = Within(aAlong, dAlong, 0, len);
        double from = Math.Max(0, Math.Max(acrossFrom, alongFrom)), to = Math.Min(1, Math.Min(acrossTo, alongTo));
        return from <= to ? Math.Min(t, from) : t;
    }

    /// <summary>The times at which <paramref name="a"/> + t·<paramref name="d"/> lies from <paramref name="lo"/> to
    /// <paramref name="hi"/>: all of them, none (an empty span) or one span.</summary>
    private static (double From, double To) Within(double a, double d, double lo, double hi)
    {
        if (d == 0) return a >= lo && a <= hi ? (double.NegativeInfinity, double.PositiveInfinity) : (1, 0);
        double t1 = (lo - a) / d, t2 = (hi - a) / d;
        return t1 <= t2 ? (t1, t2) : (t2, t1);
    }

    /// <summary>The least t from 0 to 1 at which A + t·d is within <paramref name="r"/> of the point C, or infinity.</summary>
    private static double DiscEntry(double ax, double ay, double dx, double dy, double cx, double cy, double r)
    {
        double fx = ax - cx, fy = ay - cy;
        double c = fx * fx + fy * fy - r * r;
        if (c <= 0) return 0;
        double a = dx * dx + dy * dy, b = 2 * (fx * dx + fy * dy);
        if (!(a > 0)) return double.PositiveInfinity;
        double disc = b * b - 4 * a * c;
        if (disc < 0) return double.PositiveInfinity;
        double t = (-b - Math.Sqrt(disc)) / (2 * a);
        return t >= 0 && t <= 1 ? t : double.PositiveInfinity;
    }

    /// <summary>The U-turn's working state, for tests that set a turn up (UTurnStep).</summary>
    internal YouTurnWorkingState YouTurnWorking => _uTurnStep.Working;
    /// <summary>The guidance step, for tests that read its working state or steering memory.</summary>
    internal GuidanceStep Guidance => _guidance;
    public double SimulatorSteerAngle => _guidance.SimulatorSteerAngle;

    // ══════════════════════════════════════════════════════════════════════
    // GPS event handler
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// When true, ProcessCycle runs synchronously on the calling thread instead
    /// of Task.Run. Eliminates async timing issues in tests: every GPS frame
    /// produces its result before the next frame is sent.
    /// Switching it on waits for a cycle already running in the background: the scenario rigs
    /// switch to it after turning off the simulator, whose last fix still had its cycle running,
    /// and the rig's first fix entered a second cycle (the ISOBUS harness, 1 Dec 2026).
    /// </summary>
    public bool SynchronousMode
    {
        get => _synchronousMode;
        set
        {
            _synchronousMode = value;
            if (value && !SpinWait.SpinUntil(() => Volatile.Read(ref _processing) == 0, TimeSpan.FromSeconds(10)))
                throw new InvalidOperationException("Synchronous mode: the GPS cycle running in the background did not finish in 10 s.");
        }
    }
    private volatile bool _synchronousMode;

    /// <summary>
    /// The search for a way through the headland at a dead end runs in the cycle, to its end, so a test
    /// sees it found in the cycle that looked (fork only). Otherwise it runs in the background in every
    /// mode: a synchronous cycle or the simulator's time-lapse waited up to its whole budget for it.
    /// </summary>
    internal bool HeadlandWayInline { get; set; }

    /// <summary>A search for a way through the headland is running in the background (the tests).</summary>
    internal bool HeadlandWaySearching => _headlandWay.Searching;

    // #169 stall diagnostics (see OnGpsDataUpdated).
    private static readonly TimeSpan StallLogThreshold = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowCycleLogThreshold = TimeSpan.FromMilliseconds(500);
    private long _lastGpsInputTicks;
    private int _droppedWhileBusy;
    private TimeSpan? _planningBudget; // this cycle's time for the U-turn search (ProcessCycle)

    /// <summary>The last cycle's time for the U-turn search (the tests): a live cycle's is
    /// <see cref="YouTurnStateMachine.LiveCyclePlanningBudget"/>, a synchronous cycle and the time-lapse have none.</summary>
    internal TimeSpan? LastCyclePlanningBudget => _planningBudget;

    private void OnGpsDataUpdated(object? sender, GpsData data)
    {
        if (SynchronousMode)
        {
            // Test mode: process inline, no back-pressure, no threading
            try { ProcessCycle(data); }
            catch (Exception ex) { _logger.LogError(ex, "GpsPipelineService.ProcessCycle failed"); }
            return;
        }

        if (_simulatorTimeLapse)
        {
            // Time-lapse (fork only): the simulator sends a few fixes per timer tick, each a
            // tenth of a second of driving after the last, and steers each step by the angle
            // the cycle before gave. So every fix is processed, in order, before the call
            // returns: none dropped as "busy", and the simulator can't run ahead of the
            // guidance (a slow cycle slows the time-lapse down instead). A cycle still in
            // flight from before the time-lapse is waited for: two cycles never overlap.
            var spin = new SpinWait();
            while (Interlocked.CompareExchange(ref _processing, 1, 0) != 0) spin.SpinOnce();
            try { ProcessCycle(data); }
            catch (Exception ex) { _logger.LogError(ex, "GpsPipelineService.ProcessCycle failed"); }
            finally { Volatile.Write(ref _processing, 0); }
            return;
        }

        // #169 stall diagnostics: a gap in GPS input (receiver, network or the UDP
        // thread) vs. a slow cycle (the pipeline itself) look the same on screen.
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long prev = Interlocked.Exchange(ref _lastGpsInputTicks, now);
        if (prev != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(prev, now) > StallLogThreshold)
            _logger.LogWarning("[Pipeline] No GPS input for {Ms:F0} ms", System.Diagnostics.Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds);

        // Production mode: Task.Run with single-cycle-in-flight back-pressure
        if (Interlocked.CompareExchange(ref _processing, 1, 0) != 0)
        {
            Interlocked.Increment(ref _droppedWhileBusy);
            return;
        }

        Task.Run(() =>
        {
            long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                ProcessCycle(data, live: true);
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(c0);
                int dropped = Interlocked.Exchange(ref _droppedWhileBusy, 0);
                if (took > SlowCycleLogThreshold)
                    _logger.LogWarning("[Pipeline] Cycle took {Ms:F0} ms ({Dropped} fixes dropped while busy)",
                        took.TotalMilliseconds, dropped);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GpsPipelineService.ProcessCycle failed");
            }
            finally
            {
                Volatile.Write(ref _processing, 0);
            }
        });
    }

    // ══════════════════════════════════════════════════════════════════════
    // Core cycle — runs on background thread
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// One GPS cycle (Plans/Completed/MAINVIEWMODEL_REFACTOR_PLAN.md item 8): the steps in their order. Each
    /// step's state is its own (PoseStep, UTurnStep, AutoSteerRules, ContourStep, GuidanceStep,
    /// HeadlandStep); what one works out reaches the next as a declared argument or result.
    /// <list type="number">
    /// <item>The host loop's changes to the cycle's state (TakeHostChanges), then the intents: a
    /// lateral move applies to the pass of a track chosen since the last cycle.</item>
    /// <item>Fix quality: labels the fix, never stops the cycle.</item>
    /// <item>The inputs, under the state lock: one consistent copy for the cycle.</item>
    /// <item>The track, the skip pattern, the turn lines (TurnLines), the U-turn's switch, the
    /// contour switch and a recorded path playing.</item>
    /// <item>The fix's pose (PoseStep): the plane, the fused heading, reversing, the roll, the
    /// pivot; reversing told to the guidance, AutoSteer and the sections.</item>
    /// <item>The pose to the estimator (PublishPose), for the control tick and the render pull.</item>
    /// <item>The U-turn (UTurnStep), before the guidance: completing a turn moves the pass, and
    /// steering the old pass for one fix put a spike in the wheels at every turn's exit.</item>
    /// <item>The tool's position, as the control tick last left it.</item>
    /// <item>The AutoSteer rules (ApplyAutoSteerRules), before the guidance: a disengage steers
    /// nothing this fix.</item>
    /// <item>The contour (ContourStep).</item>
    /// <item>The steering for a passive implement (ImplementSteerStep), before the guidance: it plans the
    /// tractor's own front wheels, and the guidance asks it for them on the line it has worked out
    /// (IImplementLineSteering), so its model must hold this fix and the implement's by then. A
    /// tool-steer step stands elsewhere: it steers the tool's own wheels, on the guidance's results.</item>
    /// <item>The guidance (GuidanceStep): the line shown, the steering, free drive. A tool-steer
    /// step would follow here, on the guidance's results and the tool's position.</item>
    /// <item>The implement steering's stop (ImplementSteerStep.StopNow), once the guidance has asked:
    /// what it can't steer takes AutoSteer off, never back to the line's own guidance.</item>
    /// <item>The headland and the lift (HeadlandStep), and the machine state, before the PGNs read it.</item>
    /// <item>The PGNs (SendPgns).</item>
    /// <item>The headland distance (HeadlandStep), and the RTK alarm, after the PGNs as before.</item>
    /// <item>The snapshot: the one way out to the host loop (CycleCompleted).</item>
    /// </list>
    /// Debug and test builds fail a cycle entered while another runs (the production path drops
    /// a fix that arrives while one runs; a test's synchronous mode does not).
    /// </summary>
    private void ProcessCycle(GpsData data, bool live = false)
    {
#if DEBUG
        if (Interlocked.Exchange(ref _cycleRunning, 1) != 0)
            throw new InvalidOperationException("A GPS cycle was entered while another was running: the cycle's state has one writer at a time.");
        try
        {
            RunCycle(data, live);
        }
        finally
        {
            Volatile.Write(ref _cycleRunning, 0);
        }
#else
        RunCycle(data, live);
#endif
    }

#if DEBUG
    private int _cycleRunning;
#endif

    private void RunCycle(GpsData data, bool live)
    {
        _cycleCounter++;
        // A live cycle (a receiver, or the simulator at 1x) is on the clock of the AutoSteer guard (#169):
        // the snake's search for a U-turn stops before it makes this cycle late and goes on in the next
        // (YouTurnStateMachine.LiveCyclePlanningBudget; fork only). The tests' synchronous cycles and the
        // time-lapse, which waits for each cycle, search to the end as before.
        _planningBudget = live ? YouTurnStateMachine.LiveCyclePlanningBudget : null;

        // PERF-05 #3: GPS pipeline cycle = one full ProcessCycle invocation
        // (background thread, fires per GPS fix). Captures everything from
        // intent drain through the CycleCompleted event raise — guidance,
        // youturn, snapshot build, etc. Marker: .perf_gps_pipeline.
        bool perfGps = AgOpenWeb.Models.Diagnostics.DiagFlags.PerfGpsPipeline;
        long perfT0 = perfGps ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        long perfA0 = perfGps ? GC.GetAllocatedBytesForCurrentThread() : 0;

        var config = _configStore;

        // The host loop's changes to the cycle's state first: a lateral move drained below
        // applies to the pass of a track chosen since the last cycle, as when they were written
        // at once.
        // ── Step 1: the host loop's changes, then the intents ────────────
        lock (_stateLock) TakeHostChanges();
        // A warning to slow down left by a cycle that failed before telling it is never told late (fork only).
        _guidance.DropUntoldSlowDown();

        // ── Step 1 (cont.): drain intents — see Plans/threading_model.svg cycle worker lane.
        // Phase C consumes ManualYouTurn + ClearYouTurn here; Phase D extends
        // with Guidance writers (snap in D4, nudge in D5). Clear runs before
        // any state-machine call this cycle so a clear + manual pair resolves
        // cleanly (clear first, then manual triggers a fresh turn from the
        // empty state). Snap applies to HowManyPathsAway before the display-
        // track computation so this cycle's visuals reflect the new pass.
        var intents = _intents.Drain();
        if (intents.ClearYouTurn)
            _uTurnStep.Clear();
        // A lateral move is not made onto a pass wholly outside a hard outer boundary (fork only).
        Models.Track.Track? snapTrack = null;
        Boundary? snapBoundary = null;
        if (intents.GuidanceSnap.HasValue) lock (_stateLock) { snapTrack = _cycleTrack; snapBoundary = _boundary; }
        _guidance.ApplyIntents(intents, _uTurnStep, snapTrack, snapBoundary);

        // ── Step 2: fix-quality status. The validator labels the fix; it does not
        // abort the cycle. Pre-Phase-B, NmeaParserService ran the same checks and
        // still fired GpsDataUpdated on rejection (with IsValid = false) so the
        // pipeline kept ticking and the UI — including latency display, PGN
        // heartbeat to modules, and fix-quality indicator — stayed live. An
        // earlier version of this gate early-returned here, which froze the
        // latency display and stopped PGN output whenever a real hardware fix
        // fell below MinFixQuality (default 4 = RTK Fixed). The rejection reason
        // propagates into the final GpsCycleResult's StatusMessage; downstream
        // consumers decide what to do with a low-quality fix by checking
        // data.IsValid or result.FixQuality.
        string? fixRejectionReason = null;
        if (!GpsFixQualityValidator.IsAcceptable(
                data.FixQuality, data.Hdop, data.DifferentialAge, out fixRejectionReason, _configStore))
        {
            data.IsValid = false;
        }

        // ── Step 3: the inputs, under the state lock ─────────────────────
        bool autoSteerEngaged;
        long engagement;
        Models.Track.Track? track;
        int passNumber;
        double nudgeOffset;
        bool youTurnEnabled;
        int uTurnSkipRows;
        bool isSkipWorkedMode;
        bool isAlternateSkipMode;
        double headlandCalculatedWidth;
        double headlandDistanceConfig;
        List<Vec3>? headlandLine;
        Boundary? boundary;
        double driftE, driftN;
        bool hasActiveField;
        bool? nextUTurnDirectionOverride;
        LocalPlane? committedLocalPlane;
        bool simulatorEnabled;
        bool headlandOn;
        bool resetSnake;

        lock (_stateLock)
        {
            autoSteerEngaged = _autoSteerEngaged;
            engagement = _engagements;
            track = _cycleTrack;
            // Stamp which track this cycle's pass number / nudge belong to, so the VM can
            // tell a mirror of the current track's values from a stale one right after a
            // track switch (SaveTracksToFile, #107).
            _guidance.Stamp(track);
            // Phase D D3: pass number / nudge offset live on _guidance.Working as
            // the single source of truth. Still read under lock here because
            // SetActiveTrack (UI-thread) writes them under the same lock.
            passNumber = _guidance.PassNumber;
            nudgeOffset = _guidance.NudgeOffset;
            youTurnEnabled = _youTurnEnabled;
            uTurnSkipRows = _uTurnSkipRows;
            isSkipWorkedMode = _isSkipWorkedMode;
            isAlternateSkipMode = _isAlternateSkipMode;
            headlandCalculatedWidth = _headlandCalculatedWidth;
            headlandDistanceConfig = _headlandDistanceConfig;
            headlandLine = _headlandLine;
            boundary = _boundary;
            driftE = _driftE;
            driftN = _driftN;
            hasActiveField = _hasActiveField;
            committedLocalPlane = _committedLocalPlane;
            simulatorEnabled = _simulatorEnabled;
            headlandOn = _headlandOn;
            resetSnake = _snakeResetPending;
            _snakeResetPending = false;
            // Snapshot the pending direction override and clear it so the UI
            // can post a new one for the *next* turn even while this cycle
            // hasn't yet armed the current one — last-wins.
            nextUTurnDirectionOverride = _nextUTurnDirectionLeftOverride;
            _nextUTurnDirectionLeftOverride = null;
        }
        // Fork Extras › Go around, low obstacles and the obstacle tools, switched off: the obstacles as official reads them.
        if (!config.ForkExtras.IsOn(ForkExtra.Obstacles)) boundary = _obstaclesAsOfficial.For(boundary);

        // ── Step 4: the track, the skip pattern, the turn lines, the switches ──
        _uTurnStep.OnTrack(track);

        if (resetSnake)
        {
            _uTurnStep.ResetSnake();
        }

        TurnLines(track, boundary, headlandOn, ref headlandLine, ref headlandCalculatedWidth,
            out bool noPassOffset, out List<Vec3>? turnLine, out List<Vec3>? workHeadland);

        // A single row (SureTrack) has no U-turn: AutoSteer goes off at its end.
        if (track is { IsRow: true })
            youTurnEnabled = false;

        _uTurnStep.Mirror(youTurnEnabled, nextUTurnDirectionOverride);
        // With the search planner and automatic U-turns on, the planner goes round an obstacle on an open pass itself,
        // and no open pass is bent (GoAroundPasses.ByThePlanner). Only while the planner can make the turn: it has its
        // inputs and is made (not still being made, or refused), and there is a turn line for its automatic turns, as
        // UTurnStep hands the cycle's turns to it. Otherwise (U-turns off, no planner yet) it makes no turn, and the Go
        // around bend steers round the obstacle as with the method before it: with neither, the tractor was steered
        // straight on into a soft obstacle (Sourcery on fork #677). A turn of the planner being driven keeps it to its
        // end. Switched on while the tractor is steered round an obstacle beside it, the bend is kept until the
        // obstacle is passed, so the line under the tractor never jumps back across it (fork only). Set here for what
        // asks before the U-turn step (the way onto a line), and again from what the step did once it has ticked
        // (UTurnStep.PlannerMakesTheTurns): its tick may start the planner again after an edit, or drop its turn, and
        // the guidance below must bend the pass when the planner made no turn this fix (Sourcery on fork #677).
        SetGoAroundByThePlanner(_uTurnStep.Drive is { Turning: true }
            || (youTurnEnabled && turnLine is { Count: >= 3 } && _uTurnStep.Planner is { HasInputs: true, Planner: not null }),
            boundary);
        bool isYouTurnTriggered = _uTurnStep.IsTriggered;
        bool isInYouTurn = _uTurnStep.IsExecuting;
        List<Vec3>? youTurnPath = _uTurnStep.TurnPath;
        bool contourOn;
        contourOn = _contourStep.IsOn;
        _guidance.SetContourMode(contourOn);
        var recordedPath = contourOn ? null : Volatile.Read(ref _recordedPath);

        var pos = data.CurrentPosition;
        bool hasTrack = track != null && track.Points.Count >= 2;

        // ── Step 5: the fix's pose (PoseStep) ────────────────────────────
        _poseStep.SimulatorEnabled = simulatorEnabled; // the RTK hold is never used with it (fork only)
        _poseStep.Locate(data, ref pos, committedLocalPlane, hasActiveField, driftE, driftN,
            out LocalPlane? firstFixLocalPlane, out LocalPlane? replacementLocalPlane, out double replacementDistanceKm,
            out FarFromFieldWarning? farFromFieldWarning, out LocalPlane? headingPlane, out string? jumpNotice,
            out double antennaE, out double antennaN,
            out double driftedEasting, out double driftedNorthing, out double headingRad);
        // RTK lost and the line held (fork only): its notice, and the RTK lost sound when the hold
        // reaches its limit.
        string? rtkHoldNotice = _poseStep.RtkHoldNotice;
        if (_poseStep.RtkHoldLimitReached && _configStore.Connections.RtkLostAlarm)
            _audioService.Play(SoundEffect.RtkLost);
        _guidance.SetReverse(_poseStep.IsReverse);
        _driven.Add(driftedEasting, driftedNorthing, headingRad, _poseStep.IsReverse); // the guards' look-ahead (fork only)
        _autoSteerService.SetReverse(_poseStep.IsReverse); // deadzone is off in reverse (#110)
        _sectionControlService.IsReversing = _poseStep.IsReverse; // Auto sections off in reverse (#173)

        // ── Step 6: the pose to the estimator ────────────────────────────
        _passiveImplementSteerService?.UpdateCycle(
            data,
            pos,
            headingPlane ?? committedLocalPlane,
            antennaE,
            antennaN,
            headingRad,
            _poseStep.Roll,
            driftE,
            driftN,
            _poseStep.IsReverse,
            autoSteerEngaged,
            isInYouTurn: isYouTurnTriggered && youTurnPath is { Count: > 0 });
        PublishPose(data, pos, driftedEasting, driftedNorthing, headingRad);

        // ── (2c) Joining a new line at the start of the pass (fork only) ──
        // AutoSteer engaged, the line moved a pass, or another track chosen, with the tractor in the
        // headland: by GuidanceConfig.LineEntryMode the way through the headland to the start of
        // the pass is driven, or offered with a sound (the nearest point is steered meanwhile).
        bool joinedNewLine = UpdateLineEntry(in intents, config, autoSteerEngaged, track, passNumber, nudgeOffset,
            headlandLine, boundary, contourOn || recordedPath != null, isSkipWorkedMode,
            driftedEasting, driftedNorthing, headingRad, turnLine, workHeadland);
        // AutoSteer may have chosen the pass to join (the nearest one still to do).
        passNumber = _guidance.Working.HowManyPathsAway;

        // ── (2d) Stepping onto a line beside a hard fence (fork only) ──
        // AutoSteer joining a line sideways with the implement near a hard fence: the way onto it
        // is an S that keeps the implement inside (SideStep). No S fits: AutoSteer off below (5b'''').
        bool sideStepNoRoom = UpdateSideStep(in intents, config, autoSteerEngaged, joinedNewLine, track, passNumber,
            nudgeOffset, boundary, headlandLine, youTurnEnabled, contourOn || recordedPath != null,
            driftedEasting, driftedNorthing, headingRad, pos.Speed);

        // ── Step 7: the U-turn (UTurnStep), before the guidance: completing a turn moves the pass ──
        var youTurnTickEffects = _uTurnStep.Tick(intents.ManualYouTurn, autoSteerEngaged, youTurnEnabled,
            pos, driftedEasting, driftedNorthing, track, boundary, turnLine, workHeadland,
            uTurnSkipRows, isSkipWorkedMode, headlandCalculatedWidth, headlandDistanceConfig,
            isAlternateSkipMode, contourOn, recordedPath, _guidance.Working,
            // Fork only: where the crop ends (the end-of-pass checks), this cycle's time for the
            // snake's search, the time-lapse, and a way onto the line being driven.
            headlandLine, _planningBudget, _simulatorTimeLapse ? SimulatorTimeLapse.Scale : 1.0,
            _lineEntryPath != null || _sideStepPath != null,
            out bool hasValidHeadlandLine, out bool hasTickableTrack, out var tickCtx);
        SetGoAroundByThePlanner(_uTurnStep.PlannerMakesTheTurns, boundary); // fork only: as the step left it

        // Refresh the locals the downstream guidance branch reads — the tick
        // (or a drained intent above) may have updated them. CompleteTurn
        // advances HowManyPathsAway to the next pass on the same tick that
        // clears IsTriggered/TurnPath, so we MUST re-read passNumber and
        // nudgeOffset here. Without the refresh, track guidance on the
        // completion tick used the *previous* pass's offset — so pivot was
        // ~one-pass-width off the wrong AB line and the algorithm produced
        // a hard-side steer for one tick (visible front-wheel spike), which
        // showed up as a leftward coverage curve at U-turn exit (worse at
        // higher speed because lateral excursion scales with velocity).
        isYouTurnTriggered = _uTurnStep.IsTriggered;
        isInYouTurn = _uTurnStep.IsExecuting;
        youTurnPath = _uTurnStep.TurnPath;
        passNumber = _guidance.PassNumber;
        nudgeOffset = _guidance.NudgeOffset;

        if (_uTurnStep.OnYouTurnSwitch(youTurnEnabled, canFinish: autoSteerEngaged && hasTickableTrack))
        {
            isYouTurnTriggered = false;
            isInYouTurn = false;
            youTurnPath = null;
        }

        // ── (7b) The way through the headland at a dead end (HeadlandWayStep, fork only) ──
        // No U-turn at the end of the pass ahead: a way on past the crop's end, through the
        // headland and into a pass still to do at its start, looked for in the background and
        // offered or driven by GuidanceConfig.DeadEndWay. Driven, it is the way onto a line.
        var headlandWay = UpdateHeadlandWay(in intents, config, autoSteerEngaged, youTurnEnabled, track, ref passNumber,
            nudgeOffset, headlandLine, boundary, contourOn || recordedPath != null, in tickCtx,
            driftedEasting, driftedNorthing, headingRad, pos.Speed);
        bool headlandWayDriven = _headlandWay.Drives(_lineEntryPath);

        // ── Step 8: the tool's position ─────────────────────────────────
        // ToolPositionService is updated by ControlLoopService at 100 Hz
        // (ControlTick). The pipeline used to call
        // Update here too, but that created a dual-writer race on Torriem
        // state — pipeline fed GPS-anchored pose at 10 Hz while the control
        // loop fed dead-reckoned pose at 100 Hz, causing the trailing-tool
        // atan2 baseline to thrash. Single writer now; we just read the
        // latest snapshot (lock-free, at most ~10 ms stale).
        // Fork: the place, the heading and whether there is one are read once, from one update
        // (IToolPositionService.Pose), and every check of the cycle goes by that read: read one after the
        // other, or again by each check, the control loop could publish between them, and the checks would
        // judge two places (Sourcery on fork #686).
        var toolPose = _toolPositionService.Pose;
        var toolPos = toolPose.Position;
        var hitchPos = _toolPositionService.HitchPosition;
        double toolHeading = toolPose.Heading;
        bool isToolReady = _toolPositionService.IsToolPositionReady;
        if (_passiveImplementSteerService != null &&
            (config.Connections.ImplementSteerEnabled || config.Tool.IsPassiveSteerEnabled) &&
            _passiveImplementSteerService.CurrentEstimatorSnapshot is { IsValid: true } implSnap)
        {
            var implCfg = _passiveImplementSteerService.ChainConfig;
            double centerE = implSnap.WorkingPointE - Math.Cos(implSnap.WorkingPointHeadingRad) * implCfg.ImplementOffset;
            double centerN = implSnap.WorkingPointN + Math.Sin(implSnap.WorkingPointHeadingRad) * implCfg.ImplementOffset;
            toolPos = new Vec3(centerE, centerN, implSnap.WorkingPointHeadingRad);
            toolHeading = implSnap.WorkingPointHeadingRad;
            var (hE, hN) = Models.ImplementSteer.ImplementJointGeometry.GetTractorHitchPosition(
                implCfg, implSnap.TractorAxleE, implSnap.TractorAxleN, implSnap.TractorHeadingRad);
            hitchPos = new Vec3(hE, hN, implSnap.TractorHeadingRad);
            isToolReady = true;
        }
        double toolWidth = config.ActualToolWidth;
        // Fork: the fence and obstacle guards look at the implement where its own GPS puts it while that receiver is
        // trusted (both receivers RTK fixed at the same instant: the sections follow it then), the model's place turned
        // about the pin by the heading the control tick places the sections by; with no trusted fix that turn is 0 and
        // the guards look at the model's place, as before (17 Dec 2026, T). Guidance, turns and saved points stay the model's.
        var guardPos = toolPos;
        double guardHeading = toolHeading;
        double guardPlaced = 0; // radians; 0 = the model's place
        if (ImplementHeading is { } implHeading && toolPose.HasPosition)
        {
            double placed = implHeading.PlacedRad;
            if (placed != 0 && double.IsFinite(placed) && double.IsFinite(hitchPos.Easting) && double.IsFinite(hitchPos.Northing))
            {
                var (ge, gn, gh) = Models.GPS.ImplementSectionPlacement.TurnAboutPin(hitchPos.Easting, hitchPos.Northing,
                    toolPos.Easting, toolPos.Northing, toolHeading, placed);
                guardPos = new Vec3(ge, gn, gh);
                guardHeading = gh;
                guardPlaced = placed;
            }
        }


        // Map positions are now sent via GpsCycleResult → ViewModel → MapRenderState.
        // The pipeline does NOT call _mapService directly.

        // ── Step 9: the AutoSteer rules, before the guidance ─────────────
        // A turn planned or driven before the rules: the fork's headland watch below counts it
        // when the rules drop it with AutoSteer off (fork only).
        bool turnBeforeRules = _uTurnStep.TurnPath != null || _uTurnStep.IsExecuting;
        ApplyAutoSteerRules(pos, boundary, turnLine, youTurnEnabled, hasValidHeadlandLine, simulatorEnabled,
            driftedEasting, driftedNorthing, ref autoSteerEngaged, out bool autoSteerDisengaged, out string? disengageReason,
            ref isYouTurnTriggered, ref isInYouTurn, ref youTurnPath);
        bool rulesDroppedTurn = turnBeforeRules && _uTurnStep.TurnPath == null && !_uTurnStep.IsExecuting; // fork only

        // (7b) An obstacle changed under the way through the headland being driven: it was kept
        // clear of the obstacles as they were, and is not planned again. AutoSteer off with the alarm.
        if (headlandWay.Action == HeadlandWayStep.Action.Stop && autoSteerEngaged)
        {
            autoSteerEngaged = false;
            autoSteerDisengaged = true;
            disengageReason = headlandWay.Reason;
            lock (_stateLock) _autoSteerEngaged = false;
            _audioService.Play(SoundEffect.UTurnTooClose);
        }

        // ── Step 9 (cont.), fork only: the fork's AutoSteer guards, after the rules as before ──
        // (5b') An obstacle chosen as U-turn ahead and no turn to take before it (lost, missed,
        // aborted, no room, or U-turn switched off): AutoSteer off with the alarm while there is
        // room to stop or steer round it by hand, 10 m plus 2 s of travel ahead of the pivot.
        // A turn planned counts as before it only with the tractor outside the obstacle's turn line.
        // Not on the way through the headland at a dead end: it keeps clear of every obstacle as a
        // turn does, and a look straight ahead of the tractor or along the pass sees obstacles it
        // goes round.
        // With the search planner making the turns and going round the obstacles (GoAroundPasses.ByThePlanner: the
        // planner can make the turn, automatic U-turns on) the look is the planner's answer
        // (PlannerObstacleWithoutTurn): the planner has no turn there (it told the operator to take over) or nothing
        // left to turn onto, and the pass ahead comes within the rig's reach of an obstacle within that reach.
        // This method's own look took the planner's turns for none and stopped its tests on Tapada da
        // Casa (7 Dec 2026); without it the tractor drove on into a soft obstacle the planner had
        // said no turn fitted before (Renato's choice, 13 Dec 2026). Otherwise (U-turns off, no planner made yet,
        // the bend kept round an obstacle beside the tractor) the planner makes no turn there, and the look is this
        // method's, as before it.
        // A turn of the search planner is stamped with the obstacles as it is planned (its path first seen, the cycle
        // the planner's answer is taken), so (5b''') judges an obstacle changed after that, also before the turn starts:
        // as the turn starts, the rest of its path is held to the obstacles as they are then
        // (YouTurnStateMachine.PlannerTurnPlanned). Stamped as it started, an obstacle edited between the two was
        // taken as part of the plan (Sourcery on fork #677; fork only). Only a path the planner's drive left
        // (UTurnStep.TurnsByTheDrive): a turn the method before it made stamps its own obstacles as it is built, and
        // was stamped again here when first seen (Sourcery's third review of fork #677).
        if (_uTurnStep.TurnsByTheDrive && _uTurnStep.Working.TurnPath is { } plannerPath
            && !ReferenceEquals(plannerPath, _plannerStampedPath))
        {
            _youTurnStateMachine.PlannerTurnPlanned(boundary);
            _plannerStampedPath = plannerPath;
        }
        else if (_uTurnStep.Working.TurnPath == null) _plannerStampedPath = null;
        if (!(autoSteerEngaged && hasTickableTrack && boundary != null && boundary.InnerBoundaries.Count > 0 && !headlandWayDriven))
            _plannerObstacleWaiting = false;
        if (autoSteerEngaged && hasTickableTrack && boundary != null && boundary.InnerBoundaries.Count > 0 && !headlandWayDriven)
        {
            double reach = ObstacleStopDistance + ObstacleStopSeconds * Math.Abs(pos.Speed);
            // A lap (a closed track) is bent round its obstacles whoever makes the turns (GoAroundPasses.For), so its
            // look is this method's, as laps always had: the planner's look walks open passes only, and on a lap nothing
            // looked (Sourcery's twelfth review of fork #678: no room either side of a lap and no turn before it, the
            // tractor drove on into the obstacle with the planner making the turns). A turn the planner lays out on
            // the lap is a turn before the obstacle for it, as this method's own is (insideOnly).
            // Backing up, this method's look is not made either: it looks along the way the tractor faces, which it is
            // going away from, as the planner's look and the fence and hard obstacle guards look only going forward
            // (Sourcery's nineteenth review of fork #678: on a lap a tractor backing away from an obstacle in front of it
            // was stopped).
            bool plannersLook = _goAround.ByThePlanner && track is { IsClosed: false };
            // On the fix one of the planner's turns ends on, the planner has no place to look from (HerePlanner is none:
            // a turn was being driven as the fix began), so this method's look is made for that fix, as it was before
            // that fix counted for the planner (Sourcery's third review of fork #679); the passes stay unbent.
            bool plannerLooks = plannersLook && _uTurnStep.HerePlanner != null;
            int inner = !plannerLooks
                ? (_poseStep.IsReverse ? -1
                    : _youTurnStateMachine.ObstacleAheadWithoutTurn(in tickCtx, _uTurnStep.Working, reach, _goAround.CurrentBlocked))
                : PlannerObstacleWithoutTurn(boundary, track, reach, driftedEasting, driftedNorthing, headingRad, pos.Speed, config);
            if (!plannersLook) _plannerObstacleWaiting = false;
            // That look is straight ahead, and a tight lap bends away from what it meets: on the last circle round a
            // pivot's pad AutoSteer went off with the pad 2 m clear of the boom, and again each time it was put on. On a
            // lap it counts only when the lap steered, or the way onto it, meets an obstacle too.
            if (inner >= 0 && !plannerLooks && track is { IsClosed: true })
                inner = ObstacleOnLapAhead(boundary, track, inner, reach, driftedEasting, driftedNorthing, headingRad, config);
            if (inner >= 0)
            {
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                // With U-turns switched off, say so: "no U-turn before it" read as no room to turn,
                // and the switch is one touch from AutoSteer (Couto da Ribeira, 20 Nov 2026). Fork only.
                disengageReason = youTurnEnabled
                    ? $"AutoSteer off: Inner {inner + 1} ahead and no U-turn before it. Steer by hand."
                    : $"AutoSteer off: Inner {inner + 1} ahead and automatic U-turns are switched off. Steer by hand.";
                lock (_stateLock) _autoSteerEngaged = false;
                _audioService.Play(SoundEffect.UTurnTooClose);
            }
            // (5b''') An obstacle changed under a turn being driven (another choice, made hard,
            // added or moved) and the rest of the turn, or the next pass's first metres, run into
            // it: a turn being driven is not planned again, so AutoSteer goes off with the alarm.
            else if ((inner = _youTurnStateMachine.ObstacleChangedUnderTurn(in tickCtx, _uTurnStep.Working, _goAround.CurrentBlocked)) >= 0)
            {
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                disengageReason = $"AutoSteer off: Inner {inner + 1} changed under the turn. Steer by hand.";
                lock (_stateLock) _autoSteerEngaged = false;
                _audioService.Play(SoundEffect.UTurnTooClose);
            }
            // (5b'') The net under going around: the bent line keeps the tractor clear of a Go
            // around obstacle by construction, so a tractor heading into one within the same
            // reach is off that line. Off it by more than the safety margin (the room the bend
            // gave the implement is spent) AutoSteer goes off with the alarm; a tractor on the
            // line, or lagging it a little on the way into the bend, drives on.
            // Not with the planner's look (fork only): the planner goes round the obstacle with a turn of its own and no
            // open pass is bent, so there is no bend for the tractor to be off. Just after one of its ways round, the
            // tractor comes back onto the pass at an angle, more than the margin off it with a Go around obstacle
            // straight ahead of where it points, and AutoSteer went off ("Inner N ahead and the tractor off the line
            // round it": the farm jobs on 13 Dec 2026, R33 R34 R43 R44, each engaged again dropped at once). An obstacle
            // the planner has no turn before is the planner's look's (PlannerObstacleWithoutTurn, above); a hard one the
            // implement heads into, the hard obstacle guard's. On the fix one of the planner's turns ends on its look has
            // no place to look from (plannerLooks, above), so the net still runs then, the off-line measured from the
            // unbent pass the turn has just handed back to (Sourcery on fork #679).
            else if (!plannerLooks && !_uTurnStep.IsExecuting && Math.Abs(_guidance.LastLineXte) > GoAroundOffLine)
            {
                int round = _goAround.ObstacleAhead(boundary, driftedEasting, driftedNorthing, headingRad, reach);
                if (round >= 0)
                {
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = $"AutoSteer off: Inner {round + 1} ahead and the tractor off the line round it. Steer by hand.";
                    lock (_stateLock) _autoSteerEngaged = false;
                    _audioService.Play(SoundEffect.UTurnTooClose);
                }
            }
        }

        // (5b'''') The end of the pass at a hard outer boundary with no U-turn planned or driven
        // there ("End of field reached", no turn that fits, U-turn off): AutoSteer off with the
        // alarm as the tractor enters the headland heading out, so the operator has the headland
        // to turn by hand. Left on, it steers on along the line and through the fence (as
        // AgOpenGPS, which only sends geoStop). Once per entry, a metre in; with automatic U-turns
        // switched off, at the turn line. Fork only.
        if (boundary?.OuterBoundary is { IsHard: true, IsValid: true } fence && hasValidHeadlandLine && hasTickableTrack)
        {
            if (_headlandStep.IsInCrop(headlandLine!, driftedEasting, driftedNorthing))
            {
                _headlandEntryArmed = true;
                _headlandEntryAt = null;
                _headlandEntryTurnSeen = false;
                _headlandEntryNoTurnCycles = 0;
            }
            else if (_headlandEntryArmed)
            {
                var at = _headlandEntryAt ??= new Vec2(driftedEasting, driftedNorthing);
                double de = driftedEasting - at.Easting, dn = driftedNorthing - at.Northing;
                // A turn planned or driven here is the end of this pass taken care of, so the end
                // is not looked at while there is one. It stays to be looked at, though: a planned
                // turn lost in the headland (the obstacles changed, U-turn switched off, a turn
                // that no longer fits) left AutoSteer steering on to the fence, the one look
                // having been spent a metre in, when the turn was still there. A turn planned
                // again at once (a nudge, the skip, the arrow) is not a turn lost.
                // The way through the headland at a dead end, driven or offered, too (fork only); an
                // offer that ended unanswered leaves the end to be looked at at once.
                bool turnHere = rulesDroppedTurn || _uTurnStep.TurnPath != null || _uTurnStep.IsExecuting
                    || headlandWayDriven || _headlandWay.Offer != null;
                if (headlandWay.Action == HeadlandWayStep.Action.OfferEnded) _headlandEntryTurnSeen = false;
                if (turnHere) { _headlandEntryTurnSeen = true; _headlandEntryNoTurnCycles = 0; }
                else _headlandEntryNoTurnCycles++;
                bool atLook = de * de + dn * dn >= HeadlandEntryCheckAfter * HeadlandEntryCheckAfter;
                // With automatic U-turns switched off the operator drives the headland on the line,
                // as far as a turn would have taken the tractor: the end is looked at as the
                // tractor, or the implement's working centre (a front implement gets there first),
                // leaves the turn line, the fence moved in by the U-turn distance. A metre into a
                // 24 m headland, AutoSteer went off with 130 m of the pass still to the fence
                // (Couto da Ribeira, 20 Nov 2026). The fence guard keeps watching the implement.
                if (atLook && !youTurnEnabled && turnLine is { Count: >= 3 })
                    atLook = !_headlandEntryTurnLineIndex.Contains(turnLine, driftedEasting, driftedNorthing)
                        || (toolPose.HasPosition && !_headlandEntryTurnLineIndex.Contains(turnLine, guardPos.Easting, guardPos.Northing));
                if (atLook && !turnHere
                    && (!_headlandEntryTurnSeen || _headlandEntryNoTurnCycles > HeadlandEntryTurnWait))
                {
                    _headlandEntryArmed = false;
                    // A line joined in the headland along it (_headlandPassWatch) crosses a sliver of
                    // crop: its end is the fence ahead, watched below, not the sliver's edge.
                    if (autoSteerEngaged && !_poseStep.IsReverse && !_headlandPassWatch && fence.IsPointInside(driftedEasting, driftedNorthing)
                        && _youTurnStateMachine.EndOfPassWithoutTurn(in tickCtx, _guidance.Working, _uTurnStep.Working,
                            _guidance.SteeredLineNow(track, config)))
                    {
                        autoSteerEngaged = false;
                        autoSteerDisengaged = true;
                        disengageReason = youTurnEnabled
                            ? "AutoSteer off: end of the pass and no U-turn here. Turn by hand."
                            : "AutoSteer off: end of the pass and automatic U-turns are switched off. Turn by hand.";
                        lock (_stateLock) _autoSteerEngaged = false;
                        _audioService.Play(SoundEffect.UTurnTooClose);
                    }
                }
            }
        }
        else
        {
            _headlandEntryArmed = false;
            _headlandEntryAt = null;
            _headlandEntryTurnSeen = false;
            _headlandEntryNoTurnCycles = 0;
        }

        // (5b'''') AutoSteer joining a line (engaged, the line moved a pass, another track) with the
        // tractor in the headland facing out of the field: the line, driven the way it faces, runs
        // to a hard fence before any crop, within FaceFieldReach, so AutoSteer would steer it there.
        // AutoSteer off with the alarm, and the operator is told to turn the tractor to the field.
        // Not when a way to the start of the pass is driven or offered (Joining a new line in the
        // headland), which turns round through the headland when it fits; looked at again when an
        // offer (Ask) is answered with "keep", cannot be planned again, or is left unanswered: the
        // nearest point is then what is steered, and facing the fence that is the way to it.
        // With the fence further ahead the line runs along the headland: AutoSteer drives it and
        // goes off before the fence (_headlandPassWatch, below). Walked to MaxWalkToFence, the look
        // refused pass 13L on Tapada da Casa (23 Nov 2026), in the headland band along the west
        // fence with the north fence 155 m ahead, and its strip stayed unsprayed. Fork only.
        // With the U-turn search planner and automatic U-turns on, the line facing out of the field takes
        // AutoSteer off only when the planner has no turn for the tractor (PlannerSaysNoTurn; while it is
        // still asking, _plannerFaceOutWatch waits for its answer), and the line along the headland is
        // stopped before the fence only then too: the planner's passes are its own stretches, not this
        // method's crop, and the look alone stopped its own tests at a stretch's start (G08, 7 Dec 2026);
        // left out, the tractor engaged facing the fence was steered on to it with the planner's "take
        // over manually", until the fence guard stopped it 3 m from the fence (Renato's choice, 13 Dec 2026).
        // Only while the planner can make the turn (GoAroundPasses.ByThePlanner, as the obstacle ahead): with no
        // planner made yet there is no turn coming, and the line facing out is this method's.
        bool plannerAsked = _goAround.ByThePlanner;
        if ((joinedNewLine || _lineEntryOfferUntaken) && autoSteerEngaged && !_poseStep.IsReverse && !_uTurnStep.IsExecuting
            && _lineEntryPath == null && _lineEntryOffer == null
            && boundary?.OuterBoundary is { IsHard: true, IsValid: true } && hasValidHeadlandLine && hasTickableTrack
            && InHeadland(boundary, headlandLine!, driftedEasting, driftedNorthing))
        {
            var steeredNow = _guidance.SteeredLineNow(track, config);
            // A watch already running for this pass of this track is kept, with its wait: the line joined again on the
            // same pass (a lateral move refused at the field's edge, the line's points replaced by an edit) started the
            // wait afresh, and joined again at every fix it was never over (Sourcery's thirteenth review of fork #678).
            bool keepFaceOut = _plannerFaceOutWatch && ReferenceEquals(track, _plannerFaceOutTrack) && passNumber == _plannerFaceOutPass;
            bool keepHeadland = _headlandPassWatch && ReferenceEquals(track, _headlandPassWatchTrack) && passNumber == _headlandPassWatchPass;
            _headlandPassWatch = false;
            _plannerFaceOutWatch = false;
            if (_youTurnStateMachine.LineAheadLeavesField(in tickCtx, _guidance.Working, steeredNow,
                    YouTurnPathingService.FaceFieldReach))
            {
                if (!plannerAsked || PlannerSaysNoTurn)
                {
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = LineAheadLeavesFieldReason;
                    lock (_stateLock) _autoSteerEngaged = false;
                    _lineEntryNotice = null; // "joining it at the nearest point" is not what happens
                    _audioService.Play(SoundEffect.UTurnTooClose);
                }
                else if (keepFaceOut) _plannerFaceOutWatch = true;
                else
                {
                    _plannerFaceOutWatch = true;
                    _plannerFaceOutTrack = track;
                    _plannerFaceOutPass = passNumber;
                    _plannerFaceOutAsked = PlannerAskedNow();
                    _plannerFaceOutWait.Start(new Vec2(driftedEasting, driftedNorthing));
                }
            }
            else if (_youTurnStateMachine.LineAheadLeavesField(in tickCtx, _guidance.Working, steeredNow))
            {
                if (keepHeadland) _headlandPassWatch = true;
                else WatchHeadlandPass(track, passNumber);
            }
        }
        else if (joinedNewLine)
        {
            _headlandPassWatch = false;
            _plannerFaceOutWatch = false;
        }

        // (5b'''') The line facing out of the field (above) with the planner still asking: AutoSteer off with
        // the alarm as soon as it says it has no turn, or when it has found none in twice its answer time
        // (_plannerFaceOutWait: the planner itself asks again from where the tractor then is, and facing the fence
        // that is nearer it). A turn it has laid out (its path) holds the wait at its start: dropped before it is
        // driven (an obstacle edited, the arrow), the turn is waited for again no longer than that, and the waits
        // together no longer than PlannerAnswerMostWaits answer times (a turn laid out and dropped again and again
        // started the wait afresh each time: Sourcery's sixth review of fork #678). A turn the planner
        // finds is laid out on the same fix (PlannedDrive.Accept sets its end and its path together, and every drop
        // clears both), so the path is what the watch reads. Before AutoSteer goes off, the line is looked at again as
        // it is then. The planner no longer making the turns
        // (U-turns switched off, its inputs changed and it is made again) takes the line back to the look of the
        // method before it, as when the line was joined: still facing out of the field, AutoSteer off; along the
        // headland, the watch below. Ended by AutoSteer off, another pass or track, reversing, a turn or a way onto
        // the line driven or offered, or the tractor out of the headland. Ended by a turn found, and by the planner
        // gone, the line went on to the fence with no guard (Sourcery on fork #678). Fork only.
        if (_plannerFaceOutWatch)
        {
            var here = new Vec2(driftedEasting, driftedNorthing);
            bool faceOutStop = false;
            if (!autoSteerEngaged || !ReferenceEquals(track, _plannerFaceOutTrack) || passNumber != _plannerFaceOutPass
                || _poseStep.IsReverse || _uTurnStep.IsExecuting
                || _lineEntryPath != null || _lineEntryOffer != null
                || boundary?.OuterBoundary is not { IsHard: true, IsValid: true } || !hasValidHeadlandLine || !hasTickableTrack
                || !InHeadland(boundary, headlandLine!, driftedEasting, driftedNorthing))
                _plannerFaceOutWatch = false;
            else if (plannerAsked && _uTurnStep.TurnPath != null)
            {
                // Held, what was waited for before kept (PlannerAnswerWait.Hold; Sourcery's sixth review of fork #678).
                _plannerFaceOutAsked = PlannerAskedNow();
                _plannerFaceOutWait.Hold(here);
            }
            else if (!plannerAsked || PlannerSaysNoTurn || FaceOutWaitOver(here, pos.Speed))
            {
                // The line looked at again as it is now (the tractor turned round on the pass, the line steered
                // moved): still facing out of the field, AutoSteer off; along the headland, the watch below; facing
                // the field, nothing (Sourcery's third review of fork #678: it stopped on a line no longer facing out).
                _plannerFaceOutWatch = false;
                var steeredNow = _guidance.SteeredLineNow(track, config);
                if (_youTurnStateMachine.LineAheadLeavesField(in tickCtx, _guidance.Working, steeredNow,
                        YouTurnPathingService.FaceFieldReach))
                    faceOutStop = true;
                else if (_youTurnStateMachine.LineAheadLeavesField(in tickCtx, _guidance.Working, steeredNow))
                    WatchHeadlandPass(track, passNumber);
            }
            if (faceOutStop)
            {
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                disengageReason = LineAheadLeavesFieldReason;
                lock (_stateLock) _autoSteerEngaged = false;
                _lineEntryNotice = null;
                _audioService.Play(SoundEffect.UTurnTooClose);
            }
        }

        // (5b'''') A line joined in the headland that runs along it, out of the field with no crop on
        // it (above): AutoSteer off with the alarm as the fence comes within HeadlandPassStopReach
        // ahead on the line, so the operator has room to turn by hand. Nothing else stops it in
        // time: the end of a pass is looked at as the tractor leaves the crop, which it never
        // enters, and the fence guard only 2 s before an end of the implement crosses the fence.
        // Not while a U-turn, a way to the start of a pass or an S onto the line is planned or
        // driven. The watch ends with AutoSteer off, another pass or track, or MinRunAfterGap in
        // the crop (the pass goes on into the field: its end is looked at as any other's). Fork only.
        if (_headlandPassWatch)
        {
            if (!autoSteerEngaged || !ReferenceEquals(track, _headlandPassWatchTrack) || passNumber != _headlandPassWatchPass
                || boundary?.OuterBoundary is not { IsHard: true, IsValid: true } || !hasValidHeadlandLine || !hasTickableTrack)
                _headlandPassWatch = false;
            else if (!InHeadland(boundary, headlandLine!, driftedEasting, driftedNorthing))
            {
                // Out of the headland the fence's wait is let go: back in it before the watch ends, the planner gets a
                // wait of its own from there (Sourcery's eighth review of fork #678: the way driven in the crop counted
                // towards the old one, and the first fix back in could end it).
                _headlandPassWaiting = false;
                if (GeometryMath.IsPointInPolygon(headlandLine!, driftedEasting, driftedNorthing))
                {
                    var from = _headlandPassCropFrom ??= new Vec2(driftedEasting, driftedNorthing);
                    double ce = driftedEasting - from.Easting, cn = driftedNorthing - from.Northing;
                    if (ce * ce + cn * cn >= YouTurnPathingService.MinRunAfterGap * YouTurnPathingService.MinRunAfterGap)
                        _headlandPassWatch = false;
                }
            }
            else
            {
                _headlandPassCropFrom = null;
                // With the planner asking (automatic U-turns on, no answer yet for the end ahead) the fence near
                // ahead waits for its answer, as the line facing out of the field does (PlannerAnswerWait), then
                // stops: waited for with no end, AutoSteer stayed on to the fence guard (Sourcery on fork #678).
                // A turn planned is the planner's, and is not stopped (TurnPath: a turn the planner finds is laid out
                // on the same fix); it holds the wait at its start, what was waited for before kept, so a turn dropped
                // before it is driven is waited for again no longer than that, and the waits together no longer than
                // PlannerAnswerMostWaits answer times (a turn laid out ended the wait, and the next started afresh, so
                // a planner that kept laying out turns and dropping them was never waited for to the fence:
                // Sourcery's sixth review of fork #678).
                var hereNow = new Vec2(driftedEasting, driftedNorthing);
                bool fenceNear = !_poseStep.IsReverse && !_uTurnStep.IsExecuting
                    && _lineEntryPath == null && _lineEntryOffer == null && _sideStepPath == null
                    && _youTurnStateMachine.LineAheadLeavesField(in tickCtx, _guidance.Working, _guidance.SteeredLineNow(track, config),
                        YouTurnPathingService.HeadlandPassStopReach);
                bool headlandStop = false;
                if (!fenceNear) _headlandPassWaiting = false;
                else if (_uTurnStep.TurnPath != null)
                {
                    if (_headlandPassWaiting)
                    {
                        _headlandPassAsked = PlannerAskedNow();
                        _headlandPassWait.Hold(hereNow);
                    }
                }
                else if (!plannerAsked || PlannerSaysNoTurn) headlandStop = true;
                else if (!_headlandPassWaiting)
                {
                    _headlandPassWaiting = true;
                    _headlandPassAsked = PlannerAskedNow();
                    _headlandPassWait.Start(hereNow);
                }
                else if (PlannerAskedNow() is var askedNow && !_headlandPassAsked.Is(askedNow.Planner, askedNow.EndS))
                {
                    // Another question (the planner made again after its inputs changed, the stretch ahead ending at
                    // another place): asked anew, its own answer time from here (PlannerQuestion; Sourcery's seventh
                    // review of fork #678: only another planner was).
                    _headlandPassAsked = askedNow;
                    headlandStop = _headlandPassWait.Restart(hereNow, pos.Speed);
                }
                else headlandStop = _headlandPassWait.Step(hereNow, pos.Speed);
                if (headlandStop)
                {
                    _headlandPassWatch = false;
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = HeadlandPassEndReason;
                    lock (_stateLock) _autoSteerEngaged = false;
                    _audioService.Play(SoundEffect.UTurnTooClose);
                }
            }
        }

        // (5b'''') AutoSteer joining a line sideways beside a hard fence, with no S onto it that keeps
        // the implement inside (SideStep): off with the alarm, the operator moves over by hand.
        // Fork only.
        if (sideStepNoRoom && autoSteerEngaged)
        {
            autoSteerEngaged = false;
            autoSteerDisengaged = true;
            disengageReason = SideStepNoRoomReason;
            lock (_stateLock) _autoSteerEngaged = false;
            _audioService.Play(SoundEffect.UTurnTooClose);
        }

        // (5b'''') A hard outer boundary and no U-turn driven (a turn keeps the implement off the
        // fence itself): an end of the implement heading out across the fence within 2 s of travel
        // takes AutoSteer off with the alarm (HardFenceGuard). Only with the tractor inside the
        // fence, going forward. Along the curve steered (the last cycle's steer angle, the one the
        // line asked for when AutoSteer has just gone on), not straight ahead, which leaves a bend;
        // a cycle with no line steered before it waits for the next. A turn planned ahead keeps the
        // implement off the fence from where it starts, so the look-ahead stops there; the pass up
        // to it is the guard's: with a turn planned at the far end the guard was off for the whole
        // pass, and the pass, driven through a stretch outside the turn line (PassEnds.Find), took
        // a 12 m boom's end 1.1 m over a spike of the fence (the beta robot on Quinta Torta,
        // simulator). Fork only.
        // The look stops there only for a turn the tractor can still join (LookToTurnToJoin): with the
        // search planner a turn driven wide (wheels slower than the turn asks) was handed back up to 17 m
        // off the next pass, or facing back the way the tractor came, and the planner laid the next turn
        // out at once; the look stopped at that turn's start, behind the tractor or far beside it, looked
        // nowhere, and the tractor was steered back towards its pass, or along it the wrong way, across the
        // fence, the implement up to 3.9 m over it before the tractor itself was outside (the beta robot on
        // 7ed828ed, the night of 13 Dec 2026: 71 cases; PlannedTurnFenceTests). Fork only.
        // The wheels turn towards that angle over the look-ahead no faster than the steering turns them,
        // from the angle that drives the curvature measured on the tractor's way now (GuardSteering):
        // taken to be at the angle asked at once, wheels still turned the other way as AutoSteer joined a
        // line read as turning the implement back in, and an 8 m front boom's end went 1.4 m over the fence
        // with AutoSteer on (the beta robot on Eucaliptal, the night of 21 Dec 2026; FenceGuardSlowWheelsTests).
        if (autoSteerEngaged && !_poseStep.IsReverse && !_uTurnStep.IsExecuting
            && _guidance.LastLineSteerAngle is double lastSteer
            && boundary?.OuterBoundary is { IsHard: true, IsValid: true } hardOuter
            && toolPose.HasPosition
            && hardOuter.IsPointInside(driftedEasting, driftedNorthing))
        {
            double lookAhead = HardFenceGuard.LookAheadSeconds * Math.Abs(pos.Speed);
            lookAhead = LookToTurnToJoin(lookAhead, driftedEasting, driftedNorthing, headingRad);
            // The implement's ends: half its width either side of its own centre, the offset (+ = right)
            // across its heading from the tool's point, as the sections are laid. Half the width plus
            // the offset either side put an end of an implement offset to one side as far out on the
            // other, where only the tractor's wheels are: with a pass driven past a tip of the fence on
            // that side (the rig fits there, PassEnds.RigSides), AutoSteer went off at the tip.
            double offset = double.IsFinite(config.Tool.Offset) ? config.Tool.Offset : 0;
            var toolCentre = new Vec3(guardPos.Easting + Math.Cos(guardHeading) * offset,
                guardPos.Northing - Math.Sin(guardHeading) * offset, guardPos.Heading);
            double reach = toolWidth / 2;
            var steering = GuardSteering(lastSteer, pos.Speed, config);
            var pivotHere = new Vec3(driftedEasting, driftedNorthing, headingRad);
            bool implementOut = HardFenceGuard.HeadingOut(hardOuter, toolCentre, guardHeading, reach, lookAhead,
                pivotHere, steering, TrailOf(config, guardPlaced)) > 0;
            // The tractor itself too, its wheels at either axle: a towed implement is 5 to 8 m behind it, and while
            // that was still inside, the tractor drove over the fence with AutoSteer on. Only while it joins a line: on
            // the line the end of the pass (its U-turn, or the stop at the turn line above) is what keeps the tractor
            // inside, and this look, a wheelbase ahead of the pivot, took AutoSteer off metres before that end.
            if (implementOut || (!_guidance.FollowsTheLine
                && TractorHeadingOut(hardOuter, pivotHere, lookAhead, steering, config)))
            {
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                disengageReason = implementOut ? ImplementAcrossFenceReason : TractorAcrossFenceReason;
                lock (_stateLock) _autoSteerEngaged = false;
                _audioService.Play(SoundEffect.UTurnTooClose);
            }
        }

        // (5b'''') While a U-turn is driven the guard above is off: the turn was planned to keep the
        // implement the U-turn distance inside a hard fence. A turn driven wide of its path (wheels
        // slower than the turn asks, a slope, a turn started off its path) had nothing to stop it: the
        // beta robot (Tapada da Casa, simulator, the night of 15 Dec 2026, an 8 m front boom) had a
        // planner turn driven wide take the boom 2.3 m over the fence with AutoSteer on, until the turn
        // was handed back and the guard above stopped it. Now a point of the implement more than
        // HardFenceGuard.Margin further over the fence than it was when the turn started takes AutoSteer
        // off with the alarm, and so does an implement whose place against the fence can't be measured
        // (FenceInTurnWatch: each point held to its own start, the start measured afresh when the fence
        // changes or AutoSteer has come on again; nothing looked at ahead, as the hard obstacle check below
        // does in a turn, Sourcery on fork #317). Not measured while reversing (the start kept). With no
        // tool position yet (before the tool's first update) nothing is measured, as by every guard here.
        // The tool's place and heading are the cycle's one read of them (toolPose, step 8): read one after
        // the other, the 100 Hz control loop could publish between them, one update's centre turned by the
        // next one's heading (Sourcery on fork #686). Fork only.
        if (autoSteerEngaged && _uTurnStep.IsExecuting
            && boundary?.OuterBoundary is { IsHard: true, IsValid: true } turnFence
            && toolPose is { HasPosition: true } turnTool)
        {
            if (!_poseStep.IsReverse)
            {
                // An offset that is not a finite number is not taken as 0 here: the centre is then not a finite number,
                // which the watch reads as a place it can't read, and AutoSteer goes off (Sourcery on fork #686).
                // The place carries no offset (ToolPositionService adds none: the section spans carry it, #446), so
                // the centre is this one offset's, read once here for the centre and the key alike, whatever offset
                // the update that worked the place out read; the stamp it publishes holds that one, so an offset
                // changed between the two gives a start measured afresh now and once more at the next update, never a
                // point placed by two offsets (Sourcery on fork #686).
                double offset = config.Tool.Offset;
                // Where the implement's own GPS is trusted the watch follows it (guardPos, guardHeading); the start is
                // then each source's own, kept while the other one is followed (FenceInTurnWatch.Look, byReceiver).
                double turnHeading = guardHeading;
                var toolCentre = new Vec3(guardPos.Easting + Math.Cos(turnHeading) * offset,
                    guardPos.Northing - Math.Sin(turnHeading) * offset, guardPos.Heading);
                // The settings the centre was worked out with key the start too: the stamp the control loop
                // published with the place, and the offset added here (an offset or a hitch changed in a turn moves
                // every point at once, and the place takes the change only at the loop's next update; Sourcery on
                // fork #686).
                var verdict = _fenceInTurn.Look(turnFence, toolCentre, turnHeading, toolWidth / 2, engagement,
                    HashCode.Combine(turnTool.Rig, offset), byReceiver: guardPlaced != 0);
                bool tractorOver = false;
                if (verdict == FenceInTurnWatch.Verdict.Fine)
                {
                    // The tractor's pivot as well: a turn keeps it inside the turn line, and a towed implement
                    // follows far behind it.
                    verdict = _tractorInTurn.Look(turnFence, new Vec3(driftedEasting, driftedNorthing, headingRad),
                        headingRad, 0, engagement);
                    tractorOver = verdict != FenceInTurnWatch.Verdict.Fine;
                }
                // A point further over is measured against the start kept for the time AutoSteer was on when the
                // cycle began (engagement). Switched off and on again since, by a screen while the cycle ran, it is
                // another time on, and the operator's new engagement is not undone: the next cycle measures it from
                // its own start (the watch forgot this one). A place that can't be read is no start's: it stops
                // whatever (Sourcery on fork #686). Asked and switched off in one step, so no off and on again can
                // come between the two. Switched off by a screen while the cycle ran and not on again, it is the
                // operator's own stop: nothing is said for it, no reason and no alarm (Sourcery on fork #686).
                bool stop = false;
                if (verdict != FenceInTurnWatch.Verdict.Fine)
                    lock (_stateLock)
                    {
                        stop = _autoSteerEngaged
                            && (verdict == FenceInTurnWatch.Verdict.Unread || _engagements == engagement);
                        if (stop) _autoSteerEngaged = false;
                    }
                if (stop)
                {
                    if (verdict == FenceInTurnWatch.Verdict.FurtherOver)
                        _logger.LogWarning("[AutoSteer] The {What} is {Over:F2} m over the hard boundary in a U-turn ({Start:F2} m at that point when it started): AutoSteer off",
                            tractorOver ? "tractor" : "implement", (tractorOver ? _tractorInTurn : _fenceInTurn).OverNow,
                            (tractorOver ? _tractorInTurn : _fenceInTurn).OverAtStart);
                    else
                        _logger.LogWarning("[AutoSteer] The implement's place against the hard boundary can't be read in a U-turn (a corner, a place, a heading or a tool offset that is not a finite number, a fence too big to copy or of more corners than one look measures, or an implement width of {Width} m): AutoSteer off",
                            toolWidth);
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = verdict != FenceInTurnWatch.Verdict.FurtherOver ? FenceInTurnUnreadReason
                        : tractorOver ? TractorFenceInTurnReason : FenceInTurnReason;
                    PlayStopAlarm(SoundEffect.UTurnTooClose);
                }
            }
        }
        else
        {
            _fenceInTurn.Forget();
            _tractorInTurn.Forget();
        }

        // (5b'''') The same for a hard obstacle while AutoSteer is bringing the tractor onto a
        // line from the side (engaged off it, a lateral move, another track): on the line the pass
        // keeps the implement out of a hard obstacle (its turn line, or the bend round it); off it
        // by more than the Go around net's distance nothing did, and AutoSteer steers the shortest
        // way over. A point of the implement heading into a hard obstacle within 2 s of travel
        // takes AutoSteer off with the alarm. The line moved a pass over beside a hard obstacle took
        // the end of a 12 m boom, 4.5 m ahead of the pivot, 1.2 m into it: the tractor crossed 50°
        // off the passes and went by the obstacle itself (the beta robot, simulator). Fork only.
        // On the line too for a hard obstacle the pass turns at (chosen as U-turn, or with no room
        // to go round on this pass): it is the turn before it that keeps the implement out, and
        // AutoSteer engaged inside the obstacle's turn line, on a pass that goes by beside it, has
        // no turn there and nothing ahead of the tractor (5b'). A 6 m implement was driven 50 m
        // with its end 2 m inside a hard obstacle a metre beside the pass (the beta robot on Quinta
        // Torta, simulator). There an implement already in the obstacle counts too, and a turn
        // planned ahead keeps the implement out from where it starts, so the look on the line stops
        // at its start, as at the fence, but only while the tractor can join that turn
        // (LookToTurnToJoin); for any other turn the whole look is taken. Fork only.
        // Off the line an implement already in a hard obstacle counts whatever was chosen at it (no
        // bend keeps it out of a Go around one there), and a tractor pulling away looks at least
        // HardFenceGuard.MinLookAhead ahead: two seconds of travel at 1 km/h are 0.56 m, under the
        // least the look-ahead looks at, so nothing was. Put by hand beside a hard Go around
        // obstacle 4.5 m off the line and engaged at 0.28 m/s, a 12 m implement was 1.2 m in it
        // with AutoSteer on for 7 s (the beta robot on Casa, simulator). Fork only.
        // An implement already in a hard obstacle counts near the line too: the bend round a Go
        // around obstacle gives the implement the safety margin, and the tractor is "off the line"
        // only GoAroundOffLine from it, so between the two nothing looked. Engaged 0.45 m off the
        // pass at 1 km/h and heading away from it, the tractor got 1.3 m off before it came back,
        // and a 12 m implement was 0.4 m in a hard Go around obstacle (margin 0.5 m) with AutoSteer
        // on (the beta robot on Olival, simulator). On the line the bend keeps it at least the
        // margin out, so this asks nothing new of a tractor that follows it. Fork only.
        // While a U-turn is driven, an implement already in a hard obstacle counts too (nothing is
        // looked at ahead: the turn was planned to keep it out). The turn keeps the implement the
        // U-turn distance off a hard obstacle as planned, and a turn driven wide of its path (slow
        // wheels, a slope) had nothing to stop it going on into one (Sourcery on fork #317). Fork only.
        bool turning = _uTurnStep.IsExecuting;
        if (autoSteerEngaged && !_poseStep.IsReverse
            && (turning || _guidance.LastLineSteerAngle is double)
            && boundary is { InnerBoundaries.Count: > 0 }
            && toolPose.HasPosition)
        {
            double steerNow = _guidance.LastLineSteerAngle ?? 0;
            bool offLine = Math.Abs(_guidance.LastLineXte) > GoAroundOffLine;
            var noRoom = _goAround.CurrentBlocked;
            double lookAhead = HardFenceGuard.LookAheadSeconds * Math.Abs(pos.Speed);
            double lookOnLine = LookToTurnToJoin(lookAhead, driftedEasting, driftedNorthing, headingRad);
            double lookOffLine = Math.Abs(pos.Speed) > HardFenceGuard.MovingSpeed
                ? Math.Max(lookAhead, HardFenceGuard.MinLookAhead) : lookAhead;
            double reach = toolWidth / 2 + Math.Abs(config.Tool.Offset);
            var steering = GuardSteering(steerNow, pos.Speed, config);
            var pivotNow = new Vec3(driftedEasting, driftedNorthing, headingRad);
            var trail = TrailOf(config, guardPlaced);
            // A low obstacle (a ditch) the implement passes over is not the implement's to keep out of; the
            // tractor's own checks still keep its wheels out (fork only).
            bool implementOverLow = config.Tool.MayPassOverLowObstacles;
            for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
            {
                var inner = boundary.InnerBoundaries[i];
                if (!inner.IsHardForImplement(implementOverLow) || inner.IsDriveThrough || !inner.IsValid) continue;
                // With the search planner and U-turns on a Go around obstacle is turned at too: the planner goes
                // round it with a turn of its own (GoAroundPasses.ByThePlanner), and with no such turn planned (too
                // late for one) the tractor is steered straight on into it; the look stops where a turn planned ahead
                // starts, as for any. Not on a closed track's lap, which is still bent round it.
                bool turnedAt = inner.AtObstacle == ObstacleAction.Turn || noRoom.Contains(i)
                    || (_goAround.ByThePlanner && track is { IsClosed: false } && inner.AtObstacle == ObstacleAction.GoRound);
                bool inIt = HardFenceGuard.In(inner, guardPos, guardHeading, reach) > HardFenceGuard.ObstacleMargin;
                if (!inIt && (turning || (!offLine && !turnedAt))) continue;
                if (!inIt && HardFenceGuard.HeadingIn(inner, guardPos, guardHeading, reach, offLine ? lookOffLine : lookOnLine,
                        pivotNow, steering, trail) <= 0) continue;
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                disengageReason = inIt ? HardObstacleInReason(i) : HardObstacleReason(i);
                lock (_stateLock) _autoSteerEngaged = false;
                _audioService.Play(SoundEffect.UTurnTooClose);
                break;
            }
        }

        // (5b'''') The tractor itself in an obstacle that is not driven through, soft, hard or low, whatever was chosen
        // at it (fork only). Every way the app steers keeps the tractor out of such an obstacle: a turn's lines, a Go
        // around bend, the planner's turns (the U-turn distance from it), the way through the headland. A tractor more
        // than HardFenceGuard.ObstacleMargin inside one has left them all, and nothing else looked at a soft one: the
        // hard obstacle guard above is the implement's, and only for a hard obstacle. With the search planner a turn
        // lost far off its path is ended by the official off-path net (more than 4 m off it), the line takes over 40 to
        // 90 degrees off, and with a turn laid out ahead nothing looks at the way back onto the pass: the beta robot
        // (Couto da Ribeira, 17 Dec 2026, 15 km/h with the wheels at 15 deg/s) drove the tractor 1.7 m into a soft Go
        // around obstacle twice with AutoSteer on, until the fence guard stopped it. The pivot is looked at, not the
        // wheels: with a U-turn distance of 0 the planner keeps only the pivot clear. A state, not a look ahead, so
        // in any state AutoSteer is on, reversing too. A place or a corner that is no number is counted as in, never as
        // clear (the planner's obstacle guard counts such an outline as met). Asked and switched off in one step, only for
        // the time AutoSteer was on when the cycle began (engagement): switched off and on again by a screen while the
        // cycle ran, the operator's new engagement is not undone here, and the next cycle finds the tractor in it again;
        // switched off and not on again, it is the operator's own stop, told nothing (as the fence in a turn, #686;
        // Sourcery on fork #696).
        if (autoSteerEngaged && boundary is { InnerBoundaries.Count: > 0 })
        {
            int tractorIn = TractorInObstacle(boundary, driftedEasting, driftedNorthing, out bool tractorUnread);
            if (tractorIn >= 0)
            {
                BeforeTractorInObstacleStop?.Invoke();
                bool stop;
                lock (_stateLock)
                {
                    stop = _autoSteerEngaged && _engagements == engagement;
                    if (stop) _autoSteerEngaged = false;
                }
                if (stop)
                {
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = tractorUnread ? TractorInObstacleUnreadReason(tractorIn) : TractorInObstacleReason(tractorIn);
                    PlayStopAlarm(SoundEffect.UTurnTooClose);
                }
            }
        }

        // (5b'''') AutoSteer on with the tractor and its implement outside a hard outer boundary
        // (engaged there, or after rolling out of the field): every guard above works inside the
        // fence, so the line steered it on along a pass lying outside the field (the beta robot on
        // Baetas, simulator: engaged just past the fence, it drove up a pass outside the field to
        // 34 m from the fence). AutoSteer off with the alarm unless the line ahead comes into the
        // field within OutsideFenceReach (engaged just outside and steered in, as the farm job
        // harness starts). The implement's centre (its offset to the side too) must be outside as
        // well: a side-shifted implement can work along the inside of the fence with the tractor
        // beyond it. Fork only.
        if (autoSteerEngaged && !_poseStep.IsReverse && hasTickableTrack
            && boundary?.OuterBoundary is { IsHard: true, IsValid: true } fenceAround
            && toolPose.HasPosition
            && HardFenceGuard.OutsideBy(fenceAround, driftedEasting, driftedNorthing) > OutsideFenceMargin
            && HardFenceGuard.OutsideBy(fenceAround,
                guardPos.Easting + Math.Cos(guardHeading) * config.Tool.Offset,
                guardPos.Northing - Math.Sin(guardHeading) * config.Tool.Offset) > OutsideFenceMargin
            && !_youTurnStateMachine.LineComesIntoFieldAhead(in tickCtx, _guidance.Working, YouTurnPathingService.OutsideFenceReach,
                boundary, _guidance.SteeredLineNow(track, config)))
        {
            autoSteerEngaged = false;
            autoSteerDisengaged = true;
            disengageReason = OutsideFenceReason;
            lock (_stateLock) _autoSteerEngaged = false;
            _audioService.Play(SoundEffect.UTurnTooClose);
        }

        // A guard that switched AutoSteer off pauses nothing and drops the turn, as the rules do
        // for theirs; and the way to the start of the pass or the S onto it, driven or offered,
        // is AutoSteer's too. Fork only.
        if (!autoSteerEngaged)
        {
            _autoSteerService.SetSteerPaused(SteerPause.None);
            if (_uTurnStep.HasTurn)
            {
                _uTurnStep.ClearAsAutoSteerGoesOff(_guidance.Working);
                isYouTurnTriggered = false;
                isInYouTurn = false;
                youTurnPath = null;
            }
            _lineEntryPath = null;
            _lineEntryOffer = null;
            _sideStepPath = null;
        }

        // ── Step 10: the contour (#110, AgOpenGPS AddContourPoints + DistanceFromContourLine) ─
        ContourSteer? contourSteer = null;
        Models.Track.Track? contourDisplay = null;
        if (hasActiveField || contourOn)
        {
            Vec3? passiveContourWp = (_passiveImplementSteerService != null &&
                (config.Connections.ImplementSteerEnabled || config.Tool.IsPassiveSteerEnabled) &&
                _passiveImplementSteerService.CurrentEstimatorSnapshot is { IsValid: true } contourSnap)
                ? new Vec3(contourSnap.WorkingPointE, contourSnap.WorkingPointN, contourSnap.WorkingPointHeadingRad)
                : null;
            contourSteer = _contourStep.ProcessContour(contourOn, hasActiveField, driftedEasting, driftedNorthing,
                headingRad, antennaE, antennaN, pos.Speed * 3.6, autoSteerEngaged, _poseStep.IsReverse, _poseStep.Roll,
                out contourDisplay, passiveContourWp);
        }

        // ── Step 11: the guidance (GuidanceStep): the line shown, the steering, free drive ──
        bool engagedBeforeGuidance = autoSteerEngaged;
        _guidance.Run(pos, track, hasTrack, noPassOffset, driftedEasting, driftedNorthing, headingRad,
            _poseStep.IsReverse, _poseStep.Roll, _cycleCounter,
            ref passNumber, nudgeOffset,
            contourOn, contourSteer, contourDisplay, recordedPath,
            ref autoSteerEngaged, ref autoSteerDisengaged, ref disengageReason, youTurnEnabled,
            isYouTurnTriggered, isInYouTurn, youTurnPath,
            boundary, ref _lineEntryPath, ref _sideStepPath, // fork only
            _uTurnStep, in tickCtx, ref youTurnTickEffects,
            out double steerAngle, out double crossTrackError, out double goalE, out double goalN,
            out bool hasGuidance, out bool hasGoal, out bool youTurnCompleted, out string? statusMessage,
            out Models.Track.Track? displayTrack, out Models.Track.Track? baseTrack,
            out IReadOnlyList<IReadOnlyList<Vec3>>? guideLines, out IReadOnlyList<Vec3>? toolPass, out int? shownLandingPass,
            out int diagPathAnchorA, out int diagPathAnchorB, out int diagTurnPathCount, out bool diagAntiTangentGuardFired);
        // The guidance switched AutoSteer off (past the end of an open curve or a recorded path):
        // the host loop's flag too, as the rules above do. Only then: written again otherwise, an
        // engage on the host loop since the rules' write would be lost.
        if (engagedBeforeGuidance && !autoSteerEngaged) lock (_stateLock) _autoSteerEngaged = false;
        if (autoSteerDisengaged && !string.IsNullOrEmpty(disengageReason))
            _logger.LogWarning("[AutoSteer] {Reason}", disengageReason);

        // Publish Claudesteer UI view & stop reports from GeminiSteer's passive implement steering engine.
        if (_implementSteerLink is { } implLink && _passiveImplementSteerService != null)
        {
            implLink.SawTractorFix(data.RollValid, data.FixQuality == 4);
            if (autoSteerDisengaged && !string.IsNullOrEmpty(disengageReason) &&
                disengageReason.StartsWith("AutoSteer disengaged - ", StringComparison.Ordinal))
            {
                implLink.ReportStop(new Implement.ImplementSteerStopReport(disengageReason, disengageReason));
            }

            bool steeringNow = autoSteerEngaged && hasGuidance && !_poseStep.IsReverse && !_configStore.Guidance.IsStanley;
            if (steeringNow && !isInYouTurn && double.IsFinite(crossTrackError))
            {
                double absErr = Math.Abs(crossTrackError);
                _implAvgAbsErrM = double.IsNaN(_implAvgAbsErrM) ? absErr : 0.98 * _implAvgAbsErrM + 0.02 * absErr;
            }
            else if (!autoSteerEngaged)
            {
                _implAvgAbsErrM = double.NaN;
            }

            double nowS = Models.Timing.Clock.Current.GetTimestamp() / (double)Models.Timing.Clock.Current.Frequency;
            if (nowS - _lastImplViewTimeS >= 0.2 || steeringNow != _lastImplSteering)
            {
                _lastImplViewTimeS = nowS;
                _lastImplSteering = steeringNow;
                PublishImplementSteerView(implLink, steeringNow, data.ImuValid || data.HasDualHeading);
            }
        }
        // ── (11b) The side a reversible plough or a centre-pivot mower conditioner works this pass (fork only) ──
        // From the pass the label names (the U-turn's landing pass while it is driven) and the way it is driven on it,
        // as the map's picture follows it: its sections, so the painted area, go there. Nothing steered changes.
        bool labelSameWay = shownLandingPass.HasValue ? !_guidance.Working.IsHeadingSameWay : _guidance.Working.IsHeadingSameWay;
        bool workLeft = _workSide.Update(track?.Name, hasTrack ? track!.Points[0].Easting : 0, hasTrack ? track!.Points[0].Northing : 0,
            hasGuidance, shownLandingPass ?? passNumber, labelSameWay, crossTrackError, driftedEasting, driftedNorthing,
            _uTurnStep.IsExecuting, nextUTurnDirectionOverride ?? _uTurnStep.Working.IsTurnLeft,
            config.ActualToolWidth, data.IsValid && Math.Abs(pos.Speed) > HardFenceGuard.MovingSpeed, committedLocalPlane);
        _sectionControlService.WorkSideShift = ImplementWorkSide.Shift(config, workLeft);

        // ── Step 12: the sections, the headland and the lift, the machine state ──
        // SectionControlService.Update is now driven by the host control
        // loop at 100 Hz (#313 commit 5c) for sub-frame edge accuracy.
        // The pipeline only reads the latest section states here for its
        // PGN-build step below.
        var sectionStates = _sectionControlService.SectionStates;
        int numSections = _sectionControlService.NumSections;

        // Hydraulic lift state (PGN 239 input).
        // Phase B completion: this used to live on the UI-thread legacy
        // path (MainViewModel.UpdateToolPositionProperties). Moved here so
        // SetMachineState's three fields (section bits, U-turn state,
        // hyd-lift state) are all written by the cycle, before the PGN
        // build in (9) reads them. Between cycles the control loop keeps the
        // section bits current itself (SetSectionBits, #311).
        // The tool in the headland raises the lift and, as in AgOpenGPS, turns the tram lights off.
        bool toolInHeadland = _headlandStep.IsToolInHeadland(guardPos, guardHeading, pos.Speed, headlandLine, headlandOn);
        byte hydLiftState = _headlandStep.HydLiftFor(toolInHeadland, pos.Speed, headlandLine, boundary, headlandOn, _poseStep.IsReverse);
        _autoSteerService.SetMachineState(
            _sectionControlService.GetSectionBits64(),
            isInYouTurn,
            hydLiftState,
            _autoSteerRules.IsOutOfBounds,
            toolInHeadland);

        // ── Step 13: the PGNs ────────────────────────────────────────────
        SendPgns(data, pos, headingPlane, driftedEasting, driftedNorthing, headingRad, hasActiveField, driftE, driftN);

        // ── Step 14: the headland distance, then the RTK alarm ───────────
        _headlandStep.Proximity(headlandLine, _toolPositionService.ToolPivotPosition, headlandOn,
            out double? headlandDist, out bool headlandWarning);

        // RTK quality sounds.
        if (_autoSteerRules.CheckRtkQualityChange(data.FixQuality) && autoSteerEngaged)
        {
            // "Alarm stops AutoSteer" (#106) — same path as the boundary kickout.
            autoSteerEngaged = false;
            autoSteerDisengaged = true;
            disengageReason = "AutoSteer disengaged - RTK fix lost";
            lock (_stateLock) _autoSteerEngaged = false;
        }

        // ── Step 15: the snapshot. The section arrays first ──────────────
        bool[]? secStatesArr = null;
        int[]? secColorCodes = null;
        if (numSections > 0)
        {
            secStatesArr = new bool[numSections];
            secColorCodes = new int[numSections];
            for (int i = 0; i < numSections; i++)
            {
                secStatesArr[i] = sectionStates[i].IsOn;
                secColorCodes[i] = sectionStates[i].ColorCode;
            }
        }

        // The immutable result: the one way out to the host loop.
        var result = new GpsCycleResult
        {
            // GPS position
            Latitude = pos.Latitude,
            Longitude = pos.Longitude,
            Altitude = pos.Altitude,
            Easting = driftedEasting,
            Northing = driftedNorthing,
            Plane = headingPlane, // the plane those metres are in (fork only)
            // chosen as the source, or a fix of its own still on its way as it is switched off
            Simulated = simulatorEnabled || double.IsFinite(data.SimulatorWheelDeg),
            Heading = pos.Heading,
            Speed = pos.Speed,
            RollDegrees = _poseStep.Roll,
            SatelliteCount = data.SatellitesInUse,
            Hdop = data.Hdop,
            DifferentialAge = data.DifferentialAge,
            FixQuality = data.FixQuality,
            GpsValid = data.IsValid,
            SentenceType = data.SentenceType,
            SentenceHeading = _poseStep.SentenceHeading,
            ImuValid = data.ImuValid,
            IsReverse = _poseStep.IsReverse,
            IsDualHeadingMissing = _poseStep.IsDualHeadingMissing,
            IsDualHeadingOffTravel = _poseStep.IsDualHeadingOffTravel,
            DualHeadingOffTravelDeg = _poseStep.DualHeadingOffTravelDeg,

            // Tool position
            ToolEasting = toolPos.Easting,
            ToolNorthing = toolPos.Northing,
            ToolHeadingRadians = toolHeading,
            ToolWidth = toolWidth,
            HitchEasting = hitchPos.Easting,
            HitchNorthing = hitchPos.Northing,
            IsToolPositionReady = isToolReady,

            // Autosteer
            IsAutoSteerEngaged = autoSteerEngaged,
            AutoSteerDisengagedThisCycle = autoSteerDisengaged,
            HydLiftState = hydLiftState,
            IsOutOfBounds = _autoSteerRules.IsOutOfBounds,
            ContourRef = _contourStep.RefShown,
            IsContourLocked = _contourStep.LockedShown,
            HasContoursToSave = _contourStep.HasPending,
            DisengageReason = disengageReason,

            // Per-cycle snapshots for UI-thread mirror via ApplyGpsCycleResult.
            // JustCompleted on the YouTurn snapshot carries the one-cycle turn
            // completion signal previously on the flat YouTurnCompleted field.
            // Guidance snapshot emits every cycle — Phase D D3 made the cycle
            // the sole writer of _guidance.Working.HowManyPathsAway, so the
            // snapshot can no longer fight an opposing UI-thread writer.
            YouTurn = _uTurnStep.Snapshot(
                justCompleted: youTurnCompleted || (youTurnTickEffects?.TurnCompleted ?? false)),
            Guidance = _guidance.Snapshot(shownLandingPass, displayTrack, baseTrack, hasGuidance,
                diagPathAnchorA, diagPathAnchorB, diagTurnPathCount, diagAntiTangentGuardFired, guideLines, toolPass),

            // Sections
            SectionStates = secStatesArr,
            SectionColorCodes = secColorCodes,

            // Headland proximity
            HeadlandProximityDistance = headlandDist,
            HeadlandProximityWarning = headlandWarning,

            // Contour: a stretch ahead that can't be driven as a lap
            ContourAhead = (byte)_contourStep.Ahead.What,
            ContourAheadM = _contourStep.Ahead.AtM,

            // Phase E: first-fix LocalPlane auto-create — non-null only on
            // the single cycle where the cycle bootstrapped the plane.
            FirstFixLocalPlane = firstFixLocalPlane,

            // Origin guard: replacement plane (silent re-anchor when no field
            // is loaded and the GPS source jumped > TempOriginReinitDistanceM)
            // or a far-from-field warning (field loaded, > FieldOriginWarnDistanceM).
            ReplacementLocalPlane = replacementLocalPlane,
            ReplacementDistanceKm = replacementDistanceKm,
            FarFromFieldWarning = farFromFieldWarning,

            // Status
            StatusMessage = jumpNotice ?? statusMessage ?? youTurnTickEffects?.StatusMessage ?? fixRejectionReason,
            ObstacleNotice = _guidance.TakeObstacleNotice(),
            // None once this cycle took AutoSteer off, nor once the operator did while it ran: the cycle's snapshot
            // is from its start, and the warning is sounded here (Sourcery on fork #508; fork only).
            SlowDownNotice = _guidance.TakeSlowDownNotice(autoSteerEngaged && IsAutoSteerEngaged),
            RtkHoldNotice = rtkHoldNotice,
            RtkHoldM = _poseStep.RtkHold.OffsetM,
            FixTimeCentiseconds = data.FixTimeCentiseconds,
            AntennaEasting = antennaE,
            AntennaNorthing = antennaN,
            RollValid = data.ImuValid || data.HasDualHeading,
            PitchDegrees = data.ImuValid ? data.ImuPitch : double.NaN,
            DriftEasting = driftE,
            DriftNorthing = driftN,
            YouTurnNotice = YouTurnNoticeOf(youTurnTickEffects, _uTurnStep.TurnPath),
            LineEntryPath = _lineEntryPath ?? _lineEntryOffer ?? _sideStepPath ?? _headlandWay.OfferDrawn,
            LineEntryOfferPass = _lineEntryPath == null && _lineEntryOffer != null ? PassName(_lineEntryOfferPass)
                : _lineEntryPath == null && _lineEntryOffer == null && _sideStepPath == null && _headlandWay.Offer is { } deadEnd
                    ? DeadEndOffer(deadEnd) : null,
            LineEntryNotice = TakeLineEntryNotice() ?? _headlandWay.TakeNotice(),
            PassNotice = _guidance.TakePassNotice(),
        };

        CycleCompleted?.Invoke(result);

        if (perfGps)
        {
            _perfGpsCycleTicks += System.Diagnostics.Stopwatch.GetTimestamp() - perfT0;
            _perfGpsCycleAllocs += GC.GetAllocatedBytesForCurrentThread() - perfA0;
            _perfGpsCycleCount++;
            var elapsed = (DateTime.UtcNow - _perfGpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0 && _perfGpsCycleCount > 0)
            {
                double ticksPerUs = System.Diagnostics.Stopwatch.Frequency / 1_000_000.0;
                Console.WriteLine(
                    $"[GpsPipeline-PERF] cycles={_perfGpsCycleCount}"
                    + $" us/cycle={(_perfGpsCycleTicks / ticksPerUs / _perfGpsCycleCount):F1}"
                    + $" alloc/cycle={(_perfGpsCycleAllocs / _perfGpsCycleCount)}B"
                    + $" total_us={(long)(_perfGpsCycleTicks / ticksPerUs)}"
                    + $" total_alloc={_perfGpsCycleAllocs}B"
                    + $" window={elapsed:F2}s");
                _perfGpsCycleTicks = 0;
                _perfGpsCycleAllocs = 0;
                _perfGpsCycleCount = 0;
                _perfGpsWindowStart = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// Step 4, the lines the cycle turns and works at: the operator's headland (or, with none,
    /// the turn line in its place), the turn line the U-turn turns at, and the headland the
    /// sections work to; and a boundary-follow curve's fixed pass.
    /// </summary>
    private void TurnLines(Models.Track.Track? track, Boundary? boundary, bool headlandOn,
        ref List<Vec3>? headlandLine, ref double headlandCalculatedWidth,
        out bool noPassOffset, out List<Vec3>? turnLine, out List<Vec3>? workHeadland)
    {
        // Boundary-follow curve (NoPassOffset): only SUPPRESS the free-drive nearest-pass snap
        // (below) so it stays where you put it — it starts on the boundary (pass 0, seeded from
        // NudgeDistance) instead of jumping to the pass nearest a parked tractor. Laterals,
        // nudges and U-turns still change the pass normally; we don't pin it here.
        noPassOffset = track != null && (track.NoPassOffset || track.IsRow);

        // No-headland workflow: substitute the outer-boundary TURN LINE for the
        // missing headland line — the AgOpen model (CTurn.BuildTurnLines): the
        // fence offset inward by just UTurnDistanceFromBoundary. This line is the
        // "in-turn-bounds" polygon the state machine gates arming on and raycasts
        // distance to; a fence-hugging boundary-follow pass (offset ~half a tool
        // inside the fence) sits INSIDE it, so it arms via the normal cultivated-
        // zone path. The turn's actual geometry is anchored on the turn boundary
        // built inside BuildCreationInput (also offset by UTurnDistanceFromBoundary)
        // and fitted by MoveTurnInsideTurnLine, so this line does not shape the arc.
        if (headlandLine == null && boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid)
        {
            var synth = _uTurnStep.GetOrComputeSyntheticHeadland(boundary);
            if (synth.Line != null && synth.Line.Count >= 3)
            {
                headlandLine = synth.Line;
                headlandCalculatedWidth = synth.Inset;
            }
        }

        // The U-turn turns at the turn line, as AgOpenGPS (CYouTurn uses bndList[].turnLine only,
        // CTurn.BuildTurnLines: the fence moved in by the U-turn distance from boundary): with a
        // headland too. The headland is for the sections, the hydraulic lift and the drawing; a
        // pass inside the headland band (a boundary curve's outer passes) turns at the turn line
        // like any other (#694, Graeme: "if I delete the headland I can make U-turns on the outer
        // passes"). The operator's headland is kept for the warning that a turn leaves its pass
        // before the headland line.
        turnLine = headlandLine;
        if (boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid)
        {
            var tl = _uTurnStep.GetOrComputeSyntheticHeadland(boundary);
            if (tl.Line != null && tl.Line.Count >= 3) turnLine = tl.Line;
        }
        workHeadland = headlandOn && _headlandLine != null && _headlandLine.Count >= 3 ? _headlandLine : null;

    }

    /// <summary>Step 6, this fix's pose to the estimator the control tick and the render pull read.</summary>
    private void PublishPose(GpsData data, Position pos, double driftedEasting, double driftedNorthing, double headingRad)
    {
        // ── (2b) Publish canonical pose to the position estimator ───────
        // The estimator is the bridge between GPS arrivals (10 Hz) and
        // the host control loop (100 Hz). Readers — control loop,
        // renderer — pull dead-reckoned pose between GPS samples.
        if (_positionEstimator is not null)
        {
            // ImuValid only says the IMU *heading* is usable; a $PAOGI fix leaves it
            // false (the antenna heading needs no fusion) but still carries the dual roll.
            bool hasAttitude = data.ImuValid || data.HasDualHeading;
            // The sentence's yaw rate field is not used: the estimator derives the rate
            // from the heading change (a zero here asks for that). What the field holds
            // depends on the firmware, a $PAOGI has no "no IMU" marker for it, and
            // AgOpenGPS only displays it. A board sending -103.8 deg/s while parked swung
            // the predicted heading 10 degrees and back at every fix.
            const double yawRateRadPerSec = 0.0;
            double rollRad = hasAttitude
                ? _poseStep.Roll * Math.PI / 180.0
                : 0.0;
            // The motion clock (real time, or the simulator's time-lapse); a fix that knows
            // the instant it stands for (the time-lapse's) brings it along (fork only).
            long ts = data.MotionTimestamp != 0 ? data.MotionTimestamp : MotionClock.GetTimestamp();
            _positionEstimator.UpdateFromGps(new PoseSnapshot(
                new Vec2(driftedEasting, driftedNorthing),
                headingRad,
                pos.Speed,
                yawRateRadPerSec,
                rollRad,
                ts,
                data.FixTimeCentiseconds));
            // Test hook: fire so a synchronous control-loop tick can advance
            // the section state machine before this cycle's GpsCycleResult
            // captures section bits. No-op in production (loop runs on its
            // own thread).
            PoseEstimatorUpdated?.Invoke(ts);
        }

    }

    /// <summary>
    /// Step 9, the rules that switch AutoSteer off or pause the steering, and the turn dropped
    /// when AutoSteer is off. Before the guidance, so a disengage steers nothing this fix; each
    /// writes the host loop's flag under the state lock.
    /// </summary>
    private void ApplyAutoSteerRules(Position pos, Boundary? boundary, List<Vec3>? turnLine, bool youTurnEnabled,
        bool hasValidHeadlandLine, bool simulatorEnabled, double driftedEasting, double driftedNorthing,
        ref bool autoSteerEngaged, out bool autoSteerDisengaged, out string? disengageReason,
        ref bool isYouTurnTriggered, ref bool isInYouTurn, ref List<Vec3>? youTurnPath)
    {
        // ── (5) Out of bounds (#494) ────────────────────────────────────
        // Leaving the field never switches autosteer off. As AgOpenGPS (Position.designer.cs,
        // "Youturn"): the boundary shows it and PGN 239 carries geoStop for the machine module.
        autoSteerDisengaged = false;
        disengageReason = null;
        _autoSteerRules.UpdateOutOfBounds(boundary, turnLine, youTurnEnabled && hasValidHeadlandLine,
            _uTurnStep.IsTriggered || _uTurnStep.IsExecuting,
            driftedEasting, driftedNorthing);

        // (5a) A dual heading across the direction of travel: its offset doesn't match how
        // the antennas are mounted (front to back set up as side by side). Guidance would
        // steer for a tractor driving across its line, and the tractor leaves the pass.
        // Also on the simulator, which takes the offset too.
        if (autoSteerEngaged && _poseStep.IsDualHeadingOffTravel)
        {
            autoSteerEngaged = false;
            autoSteerDisengaged = true;
            disengageReason = "AutoSteer disengaged - " + DualHeadingOffTravelText(_poseStep.DualHeadingOffTravelDeg);
            lock (_stateLock) _autoSteerEngaged = false;
        }

        // (5b) Steering speed limits (#106) — like AgOpenGPS, and like it not on the simulator.
        if (autoSteerEngaged && !simulatorEnabled)
        {
            var speedReason = _autoSteerRules.CheckSteerSpeedLimits(pos.Speed * 3.6);
            if (speedReason != null)
            {
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                disengageReason = speedReason;
                lock (_stateLock) _autoSteerEngaged = false;
            }
        }
        else
        {
            _autoSteerRules.NotSteering();
        }

        // (5c) Reverse (#125), like AgOpenGPS: with Steer in reverse off, steering
        // stops while reversing but AutoSteer stays engaged; it also stops while a
        // single antenna with no IMU can't yet tell a direction change. PGN 254
        // status goes to 0 for those cycles. The cause is kept, so a steer module that stops
        // steering in answer is named so (ModuleSteeringStop; fork only).
        _autoSteerService.SetSteerPaused(!autoSteerEngaged ? SteerPause.None
            : _poseStep.IsReverse && !_configStore.AutoSteer.SteerInReverse ? SteerPause.Reverse
            : _poseStep.IsChangingDirection ? SteerPause.DirectionUnsettled
            : SteerPause.None);

        // U-turn lifecycle is bound to autosteer: when autosteer is not
        // engaged (user toggled off, boundary kickout, far-from-field guard,
        // or any other disengage path), the rendered turn path must clear so
        // the operator doesn't see a stale arc on the map. The state machine
        // tick is also gated on autoSteerEngaged, so without this clear the
        // working state would freeze with IsTriggered/IsExecuting=true and
        // the snapshot would keep emitting the old TurnPath every cycle —
        // ApplyGpsCycleResult would then keep pushing it back to the map.
        // Re-engaging autosteer rebuilds the turn from scratch via the auto
        // tick or a manual trigger.
        if (!autoSteerEngaged
            && _uTurnStep.HasTurn)
        {
            _uTurnStep.ClearAsAutoSteerGoesOff(_guidance.Working);
            isYouTurnTriggered = false;
            isInYouTurn = false;
            youTurnPath = null;
        }

    }

    /// <summary>An RTK hold under this is no move of the place (fork): the implement's GPS sections go by the same.</summary>
    private const double HeldNotMovedM = 0.005;

    /// <summary>The fix checks turned the fix down for its corrections' age alone (fork): a fix with 4 satellites or
    /// more whose quality and HDOP pass them (<see cref="GpsFixQualityValidator.TurnedDownOnlyForCorrectionsAge"/>, the
    /// rule the implement's GPS takes the tractor's fix by, <c>ImplementGpsService.OnCycle</c>).</summary>
    private bool TurnedDownOnlyForCorrectionsAge(GpsData data) =>
        !data.IsValid && GpsFixQualityValidator.TurnedDownOnlyForCorrectionsAge(
            data.FixQuality, data.SatellitesInUse, data.Hdop, data.DifferentialAge, _configStore);

    // The Offset Fix and the plane the last cycle placed the pivot with (fork, Smart WAS; the cycle's thread): a change
    // of the Offset Fix moves every place by its step, and another plane (a field opened or closed, the origin moved)
    // puts it in another frame, neither of which is the tractor driving. No plane seen yet before the first fix.
    private double _pathDriftE, _pathDriftN;
    private LocalPlane? _pathPlane;
    private bool _pathPlaneSeen;

    /// <summary>Step 13, the fix's PGNs: AutoSteer's (254), the GPS data (214), the corrected position (100) and the loopback copies.</summary>
    private void SendPgns(GpsData data, Position pos, LocalPlane? headingPlane,
        double driftedEasting, double driftedNorthing, double headingRad, bool hasActiveField,
        double driftE, double driftN)
    {
        // ── (9) AutoSteer pipeline (PGN/latency) ────────────────────────
        // Whether the place can be measured by (fork, Smart WAS: Sourcery on fork #657): a fix the fix checks turned down
        // for its quality or its HDOP (the cycle goes on with it) or one the RTK hold moves is not where the receiver puts
        // the tractor, so nothing is judged straight on it; nor is the first fix after the Offset Fix changed, which moved
        // the place by its step, or after the plane changed, which put it in another frame (the plane is the one the
        // place is in, PoseStep's, which starts the heading again on a change the same way), either under the 2 m a gap
        // is otherwise taken from. A fix turned down only for its corrections' age is (9 Dec 2026): the receiver still
        // gives its fix as good as the checks ask, the app steers by it, and a path is judged over 20 m driven in a few
        // seconds, where a fix held without fresh corrections moves by millimetres. Left out, a tester's NTRIP link lost 11 s before AutoSteer went on left out every reading of the
        // next 90 s, the receiver RTK fixed and the tractor straight.
        bool driftSame = driftE == _pathDriftE && driftN == _pathDriftN;
        _pathDriftE = driftE;
        _pathDriftN = driftN;
        bool planeSame = !_pathPlaneSeen || ReferenceEquals(headingPlane, _pathPlane);
        _pathPlane = headingPlane;
        _pathPlaneSeen = true;
        // A fix that is poor itself (its quality, its HDOP, its satellites) is told apart from a place moved by the RTK
        // hold or the Offset Fix: Smart WAS counts the readings it leaves out for it as for the GPS fix (Sourcery on fork
        // #660: the others were counted so too).
        bool fixGood = data.IsValid || TurnedDownOnlyForCorrectionsAge(data);
        bool measuredBy = fixGood && Math.Abs(_poseStep.RtkHold.OffsetM) <= HeldNotMovedM && driftSame && planeSame;
        _autoSteerService.ProcessSimulatedPosition(
            pos.Latitude, pos.Longitude, pos.Altitude,
            pos.Heading, pos.Speed, data.FixQuality,
            data.SatellitesInUse, data.Hdop,
            driftedEasting, driftedNorthing, measuredBy, poorFix: !fixGood);

        // ── (9b) PGN 100 corrected position, PGN 214 GPS data ───────────
        // AgOpenGPS sends pn.fix: the antenna with antenna offset, roll and drift applied
        // but not moved back to the pivot. Undo the fore/aft step of the transform above.
        // PGN 214 is the fix as it came in, which AgIO sends after parsing each sentence;
        // GPS_Out takes speed, heading and fix quality from it (#364). AgIO only has real
        // receivers; it goes out for the simulator too, so GPS_Out works in sim.
        // Both off unless ticked on the Network IO card. PGN 214 also goes to an ISOBUS task
        // controller while one is heard, ticked or not: it tells the implements the fix
        // quality from it (DDI 514), and without it says plain GPS whatever the receiver has.
        _autoSteerService.SendGpsData(data, toLoopback: _configStore.Connections.SendCorrectedPosition);
        if (_configStore.Connections.SendCorrectedPosition && headingPlane != null && data.FixQuality > 0)
        {
            double fixE = driftedEasting + Math.Sin(headingRad) * _configStore.Vehicle.AntennaPivot;
            double fixN = driftedNorthing + Math.Cos(headingRad) * _configStore.Vehicle.AntennaPivot;
            var fix = headingPlane.ConvertGeoCoordToWgs84(new GeoCoord(fixN, fixE));
            _autoSteerService.SendCorrectedPosition(fix.Latitude, fix.Longitude,
                CorrectedPositionHeading(pos.Heading, _poseStep.IsReverse));
        }

        // ── (9c) Loopback copies of PGN 254, 239, 229 ───────────────────
        // AgOpenGPS sends every module PGN to AgIO's loopback port, where rate controllers
        // read speed and section states; once per fix, 239 and 229 only with a field open.
        _autoSteerService.SendLoopbackPgns(hasActiveField);

    }

    /// <summary>
    /// The heading PGN 100 carries: the fused heading, turned 180° while reversing. The fused
    /// heading keeps facing the tractor's nose in reverse, but GPS_Out puts it in $GPRMC and
    /// $GPVTG as the track angle, which a display reading NMEA (a John Deere 2630, with no
    /// reverse signal) takes as the way the position moves: 180° against it while backing, and
    /// the trailed implement it draws flicked to one side as the tractor drove forward again.
    /// Fork only (AgOpenGPS 6.8.6 as a tester runs it).
    /// </summary>
    internal static double CorrectedPositionHeading(double headingDegrees, bool isReverse)
    {
        if (!isReverse) return headingDegrees;
        double h = (headingDegrees + 180.0) % 360.0;
        return h < 0 ? h + 360.0 : h;
    }

    // PERF-05 #3: GPS pipeline accumulators. Gated by DiagFlags.PerfGpsPipeline.
    private long _perfGpsCycleTicks;
    private long _perfGpsCycleAllocs;
    private int _perfGpsCycleCount;
    private DateTime _perfGpsWindowStart = DateTime.UtcNow;

    /// <summary>
    /// The U-turn toast of a cycle: what the state machine must tell the operator, and the note
    /// that a turn seated back for an obstacle leaves the end of the pass to do, while that turn
    /// is still the one planned; both when a cycle has both, so neither hides the other. Fork only.
    /// </summary>
    internal static string? YouTurnNoticeOf(YouTurnEffects? effects, List<Vec3>? plannedTurn)
    {
        if (effects == null) return null;
        // Not told otherwise, the turn-speed notice (official #1069, an OperatorText wire).
        string? told = effects.TellOperator ? effects.StatusMessage : effects.OperatorNotice;
        string? passEnd = effects.PassEndNoticeFor is { } noticeFor && ReferenceEquals(noticeFor, plannedTurn)
            ? effects.PassEndNotice : null;
        if (string.IsNullOrEmpty(told)) return passEnd;
        if (string.IsNullOrEmpty(passEnd)) return told;
        // A wire is sentences joined by its mark: the note goes as one more sentence, a plain one the page
        // translates whole. Joined by ". " it would be read as part of the wire's last value.
        bool wire = told.IndexOf(OperatorText.SentenceMark) >= 0 || told.IndexOf(OperatorText.ValueMark) >= 0;
        return wire ? told + OperatorText.SentenceMark + passEnd : told + ". " + passEnd;
    }


    private static string PassName(int pass) => GuidanceStep.PassName(pass); // fork only

    /// <summary>Why AutoSteer went off at the end of an open curve (AgOpenGPS gsGuidanceStopped, gsPastEndOfCurve).</summary>
    public const string PastEndOfCurveReason = "AutoSteer disengaged - past end of curve";
    public const string RowEndReason = "AutoSteer disengaged - end of row";
    public const string RowCaptureLostReason = "AutoSteer disengaged - lost row capture";
    public const string RowReverseReason = "AutoSteer disengaged - reversing on row";
    public const string ContourEndReason = "AutoSteer disengaged - end of contour line";
    public const string RecordedPathEndReason = "AutoSteer disengaged - end of the recorded path";
    /// <summary>Why AutoSteer went off before a stretch of a closed track's pass that does not fit
    /// (<see cref="CurveProcessing.PassUnfit"/>). Fork only.</summary>
    public const string PassDoesNotFitReason = "AutoSteer off: the field ahead is too narrow for this pass. Take another pass or steer by hand.";
    /// <summary>Why AutoSteer went off on a pass with no line (the offset left nothing of it). Fork only.</summary>
    public const string NoLineReason = "AutoSteer off: this pass has no line to steer on. Take another pass or steer by hand.";

    /// <summary>
    /// The guards' look-ahead, <paramref name="look"/> metres, stopped at the start of the turn planned ahead
    /// while the tractor can still join it by driving on: going the way the turn sets off (within
    /// <see cref="JoinWithinDeg"/>: a tractor going back down the pass never joins a turn planned at the far end,
    /// and one crossing the turn's way in at a large angle drives on past it), the pivot before the start along
    /// the turn's way in and the start ahead of it (passed without being joined, the turn is not the one the
    /// tractor is driving into), and the pivot within <see cref="GoAroundOffLine"/> of the turn's way in, the line
    /// through its start the way it sets off (a turn is joined only within 1.5 m of its path, and a turn leaves its
    /// pass along it, so a start further beside the tractor is on another pass, or beside it, and is never reached
    /// by driving on), and the start within as much of the tractor's way ahead, the line along its heading (going
    /// away from the turn's way in, even within 45° of it and starting within 1.5 m of it, the tractor passes the
    /// start further off than a turn is joined; Sourcery's fifth review). The look is never stopped under
    /// <see cref="HardFenceGuard.MinLookAhead"/> while the whole look reaches it: under that the guards look at
    /// nothing, and the last metre before a turn's start was not looked at (Sourcery's fifth review; the turn takes
    /// over before then, about 1.3 m from its start). Only the turn is asked, as it
    /// is this cycle: no line kept from the last cycle, which another track, pass, nudge, way along the pass,
    /// radius or an edit can make out of date before the guards run. Only such a turn keeps the implement off a
    /// hard fence or out of a hard obstacle from where it starts; with any other the look is left whole, and so it
    /// is where the pass bends away from the turn's way in before the start (the safe side). A start further on
    /// than the look changes nothing. Fork only.
    /// </summary>
    private double LookToTurnToJoin(double look, double easting, double northing, double heading) =>
        LookToTurnToJoin(look, _uTurnStep.TurnPath, easting, northing, heading);

    /// <summary>As <see cref="LookToTurnToJoin(double, double, double, double)"/>, given the turn planned
    /// (<paramref name="turn"/>). The way the turn sets off is from its first point to the first one
    /// <see cref="TurnSetOffM"/> or more from it (points at one place give none, and a point on the way that is no
    /// number leaves the look whole). Pure; allocates nothing. Fork only.</summary>
    internal static double LookToTurnToJoin(double look, List<Vec3>? turn, double easting, double northing, double heading)
    {
        if (turn is not { Count: > 1 } path)
            return look;
        var start = path[0];
        double de = 0, dn = 0, len = 0;
        for (int i = 1; i < path.Count && !(len >= TurnSetOffM); i++)
        {
            de = path[i].Easting - start.Easting;
            dn = path[i].Northing - start.Northing;
            len = Math.Sqrt(de * de + dn * dn);
            if (!double.IsFinite(len))
                return look;
        }
        if (!(len >= TurnSetOffM))
            return look;
        de /= len;
        dn /= len;
        if (!(Math.Sin(heading) * de + Math.Cos(heading) * dn >= JoinWithinCos))
            return look;
        double before = (start.Easting - easting) * de + (start.Northing - northing) * dn;
        if (!(before >= 0))
            return look;
        double ahead = HardFenceGuard.AheadOf(start, easting, northing, heading);
        if (!(ahead >= 0) || ahead >= look)
            return look;
        double across = (easting - start.Easting) * dn - (northing - start.Northing) * de;
        double beside = (start.Easting - easting) * Math.Cos(heading) - (start.Northing - northing) * Math.Sin(heading);
        if (!(Math.Abs(across) <= GoAroundOffLine) || !(Math.Abs(beside) <= GoAroundOffLine))
            return look;
        return Math.Max(ahead, Math.Min(look, HardFenceGuard.MinLookAhead));
    }

    /// <summary>How far on from a turn's first point the way it sets off is measured from (<see
    /// cref="LookToTurnToJoin(double, List{Vec3}, double, double, double)"/>): past points at one place, short
    /// enough that a turn that bends at once is still measured along its pass (0.1 m into an arc of 4.3 m turns
    /// 0.7°). Fork only.</summary>
    internal const double TurnSetOffM = 0.1;

    /// <summary>The largest angle between the tractor's heading and the way a turn sets off at which the tractor
    /// still joins the turn by driving on (<see cref="LookToTurnToJoin(double, List{Vec3}, double, double,
    /// double)"/>): further round, its way crosses the turn's way in within the 1.5 m it may be beside it and runs
    /// on past it. A turn joined from its pass sets off along it, a degree or two off. Fork only.</summary>
    internal const double JoinWithinDeg = 45;

    private static readonly double JoinWithinCos = Math.Cos(JoinWithinDeg * Math.PI / 180.0);

    /// <summary>
    /// How the tractor steers over the guards' look-ahead (fork only): its wheels at the angle that drives the curvature
    /// measured on its own way now (<see cref="DrivenCurvature"/>), turning towards <paramref name="askedDeg"/>, the
    /// angle the line asked, no faster than the steering turns them (AutoSteer › wheel speed as Tune steering measured
    /// it, else 15°/s, as the simulator and the U-turn warning take it) at <paramref name="speed"/> (m/s; under
    /// <see cref="HardFenceGuard.MovingSpeed"/> taken as that). Before a curvature is measured (just engaged from
    /// standing, a jump), the angle asked all along, as before.
    /// </summary>
    private HardFenceGuard.Steering GuardSteering(double askedDeg, double speed, ConfigurationStore config)
    {
        double wheelbase = config.Vehicle.Wheelbase;
        double wheelSpeed = GpsSimulationService.WheelSpeed(config.AutoSteer.WheelSpeedDegS);
        double moving = double.IsFinite(speed) ? Math.Max(Math.Abs(speed), HardFenceGuard.MovingSpeed) : HardFenceGuard.MovingSpeed;
        return HardFenceGuard.Steering.Towards(_driven.WheelAngleDeg(wheelbase), askedDeg, wheelSpeed / moving,
            wheelbase, config.Vehicle.MaxSteerAngle);
    }

    /// <summary>What AutoSteer says when it goes off with the implement, or the tractor itself, about to cross a hard
    /// outer boundary.</summary>
    public const string ImplementAcrossFenceReason = "AutoSteer off: the implement is heading across the hard boundary. Steer by hand.";

    /// <inheritdoc cref="ImplementAcrossFenceReason"/>
    public const string TractorAcrossFenceReason = "AutoSteer off: the tractor is heading across the hard boundary. Steer by hand.";

    /// <summary>Whether a wheel of the tractor, half the track either side of the rear or the front axle's middle, is
    /// heading out across the fence, looked at as a fixed implement's ends are (<see cref="HardFenceGuard"/>).</summary>
    private static bool TractorHeadingOut(BoundaryPolygon fence, Vec3 pivot, double lookAhead, in HardFenceGuard.Steering steering,
        ConfigurationStore config)
    {
        double halfTrack = config.Vehicle.TrackWidth / 2, wheelbase = config.Vehicle.Wheelbase;
        var frontAxle = new Vec3(pivot.Easting + Math.Sin(pivot.Heading) * wheelbase,
            pivot.Northing + Math.Cos(pivot.Heading) * wheelbase, pivot.Heading);
        return HardFenceGuard.HeadingOut(fence, pivot, pivot.Heading, halfTrack, lookAhead, pivot, steering) > 0
            || HardFenceGuard.HeadingOut(fence, frontAxle, pivot.Heading, halfTrack, lookAhead, pivot, steering) > 0;
    }

    /// <summary>A trailed or TBT implement for the guards' look-ahead to pull along the curve steered
    /// (<see cref="HardFenceGuard.Trail"/>), with the tank's heading now and how far its own GPS finds it turned
    /// about the pin (<paramref name="slideRad"/>); null for a fixed one.</summary>
    private HardFenceGuard.Trail? TrailOf(ConfigurationStore config, double slideRad)
    {
        var geometry = Models.Tool.RigGeometry.Geometry(config.Vehicle, config.Tool, config.ActualToolWidth);
        return geometry.Mount is Models.Tool.ToolMount.Trailing or Models.Tool.ToolMount.TBT
            ? new HardFenceGuard.Trail(geometry, _toolPositionService.TankPosition.Heading, slideRad)
            : null;
    }

    /// <summary>AutoSteer joining a line from the side with a point of the implement heading into the
    /// hard obstacle <paramref name="inner"/> (0-based): <see cref="HardFenceGuard.HeadingIn"/>.</summary>
    public static string HardObstacleReason(int inner) =>
        $"AutoSteer off: the implement is heading into Inner {inner + 1}. Steer by hand.";

    /// <summary>What AutoSteer says when it goes off with the implement in a hard obstacle, whatever
    /// was chosen at it and wherever the tractor is from the line.</summary>
    public static string HardObstacleInReason(int inner) =>
        $"AutoSteer off: the implement is in Inner {inner + 1}. Steer by hand.";

    /// <summary>The first obstacle not driven through (any level, any choice) with the point (e, n) more than
    /// <see cref="HardFenceGuard.ObstacleMargin"/> inside it, or whose place against it can't be read (a point or a
    /// corner that is no number, <see cref="HardFenceGuard.PointIn"/>: <paramref name="unread"/> true; counted as met,
    /// never as clear, as the planner's obstacle guard counts such an outline), -1 with none. Fork only.</summary>
    internal static int TractorInObstacle(Boundary boundary, double easting, double northing, out bool unread)
    {
        unread = false;
        for (int i = 0; i < boundary.InnerBoundaries.Count; i++)
        {
            var inner = boundary.InnerBoundaries[i];
            if (inner.IsDriveThrough || !inner.IsValid) continue;
            double inBy = HardFenceGuard.PointIn(inner, easting, northing);
            if (double.IsNaN(inBy)) { unread = true; return i; }
            if (inBy > HardFenceGuard.ObstacleMargin) return i;
        }
        return -1;
    }

    /// <summary>What AutoSteer says when it goes off with the tractor in the obstacle <paramref name="inner"/> (0-based).</summary>
    public static string TractorInObstacleReason(int inner) =>
        $"AutoSteer off: the tractor is in Inner {inner + 1}. Steer by hand.";

    /// <summary>What AutoSteer says when it goes off with the tractor's place against the obstacle
    /// <paramref name="inner"/> (0-based) not read: a place, or a corner of the obstacle, that is not a number.</summary>
    public static string TractorInObstacleUnreadReason(int inner) =>
        $"AutoSteer off: the tractor's place against Inner {inner + 1} can't be read (a place or a corner that is not a number). Steer by hand.";

    /// <summary>A test's look between the cycle finding the tractor in an obstacle and AutoSteer going off for it: where a
    /// screen's off, or off and on again, comes during a cycle (Sourcery on fork #696).</summary>
    internal Action? BeforeTractorInObstacleStop { get; set; }

    // ══════════════════════════════════════════════════════════════════════
    // Joining a new line at the start of the pass (fork only)
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>Nearer the line than this (or half a pass, if more), heading along it, the tractor
    /// is on it already: nothing is planned, m.</summary>
    private const double LineEntryOnLineMin = 1.0;

    /// <summary>The pass is run on past both its ends this far to find where it meets the headland
    /// line, m.</summary>
    private const double LineEntryExtension = 500.0;

    /// <summary>
    /// Plans the way to the start of the pass when AutoSteer joins a new line (engaged, the line
    /// moved a pass, another track chosen) and drops a way or an offer the line no longer matches.
    /// GuidanceConfig.LineEntryMode: <see cref="LineEntryMode.PassStart"/> drives the way when it
    /// fits; <see cref="LineEntryMode.Ask"/> offers it with the approach sound and keeps steering to
    /// the nearest point until the operator takes it (planned again from where the tractor is
    /// then); no way through the headland says so once and joins at the nearest point. Only with
    /// the tractor in the headland, going forward, on an open track with a headland line. True on
    /// the cycle AutoSteer joins a new line, whatever the mode (<see cref="_lineEntryPath"/> is the
    /// way, if one is driven). With the U-turn skip mode "Ignore worked tracks"
    /// (<paramref name="skipWorked"/>), AutoSteer engaged in the headland joins the nearest pass
    /// still to do that it can drive onto straight, whatever the mode (<see cref="NearestOpenPassEntry"/>),
    /// unless the tractor is lined up on the pass shown (<see cref="LinedUpOnPass"/>).
    /// </summary>
    private bool UpdateLineEntry(in PipelineIntentBatch intents, ConfigurationStore config, bool autoSteerEngaged,
        Models.Track.Track? track, int passNumber, double nudgeOffset, List<Vec3>? headlandLine, Boundary? boundary,
        bool otherGuidance, bool skipWorked, double e, double n, double headingRad,
        IReadOnlyList<Vec3>? turnLine = null, IReadOnlyList<Vec3>? workHeadland = null)
    {
        // Fork Extras › The U-turn tab's extras, off: the nearest point of the line, as official
        // (and no nearest pass still to do joined from the headland, below).
        bool forkWays = config.ForkExtras.IsOn(ForkExtra.UTurnExtras);
        var mode = forkWays ? config.Guidance.LineEntryMode : LineEntryMode.Nearest;
        // Another track, or this one edited (Reference Line Nudge, an end trimmed: an edit replaces
        // the track's list of points): a way planned to the old line ends beside the new one.
        bool trackSwitched = !ReferenceEquals(track, _lineEntryTrack) || !ReferenceEquals(track?.Points, _lineEntryTrackPoints);
        _lineEntryTrack = track;
        _lineEntryTrackPoints = track?.Points;
        bool engagedNow = autoSteerEngaged && !_lineEntryWasEngaged;
        _lineEntryWasEngaged = autoSteerEngaged;

        bool canPlan = autoSteerEngaged && !otherGuidance
            && track != null && track.Points.Count >= 2 && !track.IsClosed && !track.IsRow // a single row is joined where the tractor is
            && headlandLine is { Count: >= 3 } && boundary?.OuterBoundary is { IsValid: true }
            && !_poseStep.IsReverse && !_uTurnStep.IsExecuting;
        bool possible = mode != LineEntryMode.Nearest && canPlan;

        // A way being driven belongs to its pass: dropped when the line or the mode changes or a
        // manual U-turn is asked for (AutoSteer then steers to the nearest point). A way to a pass
        // AutoSteer chose itself does not depend on the mode.
        if (_lineEntryPath != null && (!(_lineEntryChosen ? canPlan : possible) || trackSwitched || passNumber != _lineEntryPass
                || Math.Abs(nudgeOffset - _lineEntryNudge) > 1e-6 || intents.ManualYouTurn.HasValue))
            _lineEntryPath = null;

        // An offer runs out with its time, when the line or the mode changes, when a manual U-turn
        // is asked for (the operator's own move, made or refused), and when the tractor has left the
        // headland (it is on its way to the nearest point).
        // One left unanswered on its line, or answered with "keep" (below), leaves AutoSteer on the
        // nearest point: where that leads is looked at as when the line was joined
        // (_lineEntryOfferUntaken, step 5b'''').
        _lineEntryOfferUntaken = false;
        if (_lineEntryOffer != null)
        {
            bool gone = !possible || mode != LineEntryMode.Ask || trackSwitched
                || passNumber != _lineEntryOfferPass || Math.Abs(nudgeOffset - _lineEntryOfferNudge) > 1e-6
                || intents.ManualYouTurn.HasValue
                || !InHeadland(boundary!, headlandLine!, e, n);
            if (gone)
                _lineEntryOffer = null;
            else if (NowMs() > _lineEntryOfferUntilMs)
            {
                _lineEntryOffer = null;
                _lineEntryOfferUntaken = true;
            }
        }
        // The offer the operator saw: an answer is for this one, not for one made in this cycle
        // (the line moved a pass in the cycle of the answer makes a new offer below).
        var offerSeen = _lineEntryOffer;

        // A new line: AutoSteer engaged, the line moved a pass (the snap applied above), another track.
        bool snapped = intents.GuidanceSnap.HasValue && !_uTurnStep.IsExecuting;
        bool joined = autoSteerEngaged && (engagedNow || snapped || trackSwitched);

        // Engaged in the headland with "Ignore worked tracks": the nearest pass still to do that the
        // way through the headland reaches straight, not the pass under the tractor. Renato on Tapada
        // da Casa: "go to the nearest clean pass you can get onto the line well; if it means going in
        // very crooked, avoid that one". A lateral move or another track is the operator's own
        // choice of pass and is left alone, and so is the pass the operator has lined the tractor up
        // on (LinedUpOnPass), worked or not: the rest of this goes on as without the skip mode.
        // Fork only.
        if (forkWays && engagedNow && !snapped && skipWorked && canPlan && InHeadland(boundary!, headlandLine!, e, n)
            && !LinedUpOnPass(config, track!, passNumber, nudgeOffset, headlandLine!, e, n, headingRad))
        {
            // The snake's view of the field (its tests, on the turn line and the crop as a turn has them).
            var snakeView = new YouTurnStateMachine.TickContext(
                new Position { Easting = e, Northing = n, Heading = headingRad * 180.0 / Math.PI },
                track, boundary, turnLine ?? headlandLine, 0, IsSkipWorkedMode: true, 0, 0,
                IsPointCovered: _isPointCovered, WorkHeadlandLine: workHeadland, PassEndLine: headlandLine);
            var chosen = NearestOpenPassEntry(config, track!, passNumber, nudgeOffset, headlandLine!, boundary!,
                e, n, headingRad, in snakeView, out bool onWorkedPass);
            if (chosen is { } c)
            {
                _lineEntryOffer = null;
                if (c.Pass != passNumber)
                {
                    _guidance.Working.HowManyPathsAway = c.Pass;
                    _guidance.ForgetSteering();
                    _uTurnStep.DiscardPlanned();
                    _guidance.TellPass($"AutoSteer joins pass {PassName(c.Pass)}, the nearest one still to do");
                    _logger.LogInformation("[LineEntry] Engaged in the headland by pass {From}: joining pass {To}, the nearest still to do with a straight way in",
                        PassName(passNumber), PassName(c.Pass));
                }
                // Driven, or offered with Ask (the operator who wants to be asked is asked).
                if (c.Plan.Outcome == LineEntryOutcome.Planned)
                {
                    if (mode == LineEntryMode.Ask)
                        OfferLineEntry(c.Plan, c.Pass, nudgeOffset);
                    else
                        StartLineEntry(c.Plan, c.Pass, nudgeOffset, chosen: true);
                }
                return joined;
            }
            if (onWorkedPass)
            {
                _lineEntryNotice = $"No pass still to do near here that AutoSteer can drive onto straight - joining pass {PassName(passNumber)}";
                _logger.LogInformation("[LineEntry] Engaged in the headland on worked pass {Pass}: no pass still to do nearby with a straight way in",
                    PassName(passNumber));
            }
        }

        if (possible && joined)
        {
            _lineEntryOffer = null;
            var plan = PlanLineEntry(config, track!, passNumber, nudgeOffset, headlandLine!, boundary!, e, n, headingRad);
            if (plan.Outcome == LineEntryOutcome.Planned)
            {
                if (mode == LineEntryMode.PassStart)
                {
                    StartLineEntry(plan, passNumber, nudgeOffset);
                }
                else
                {
                    OfferLineEntry(plan, passNumber, nudgeOffset);
                }
            }
            else if (plan.Outcome == LineEntryOutcome.NoRoom)
            {
                _lineEntryNotice = $"No way through the headland to the start of pass {PassName(passNumber)} - joining it at the nearest point";
            }
        }

        // The operator's answer to the offer. The tractor has moved on towards the nearest point
        // since: the way is planned again from where it is now.
        if (intents.LineEntryAnswer is { } take && offerSeen != null && ReferenceEquals(_lineEntryOffer, offerSeen))
        {
            _lineEntryOfferUntaken = true;
            if (take && possible)
            {
                var plan = PlanLineEntry(config, track!, passNumber, nudgeOffset, headlandLine!, boundary!, e, n, headingRad);
                if (plan.Outcome == LineEntryOutcome.Planned)
                {
                    StartLineEntry(plan, passNumber, nudgeOffset);
                    _lineEntryOfferUntaken = false;
                }
                else
                    _lineEntryNotice = $"No way through the headland to the start of pass {PassName(passNumber)} from here any more - staying on the nearest point";
            }
            _lineEntryOffer = null;
        }
        return joined;
    }

    /// <summary>
    /// The operator has lined the tractor up on pass <paramref name="passNumber"/>, the one shown, to
    /// drive into the crop (<see cref="YouTurnCreationService.IsLinedUpOn"/>): within a pass width of
    /// it, heading within <see cref="YouTurnCreationService.LineEntryLinedUpDeg"/> of it, the crop
    /// ahead. Engaged in the headland with "Ignore worked tracks", AutoSteer then keeps that pass,
    /// worked or not, instead of joining the nearest one still to do (<see cref="NearestOpenPassEntry"/>).
    /// Renato on Tapada da Casa (15 Dec 2026): engaged 23 to 36 degrees off the pass he had turned
    /// onto, 6 to 10 m before the crop, no way in fitted at the U-turn radius, so AutoSteer joined a
    /// pass 1 to 6 over; he steered it back and engaged again, several times. Lined up on a pass
    /// already sown, it went to the next pass still to do too. Fork only.
    /// </summary>
    private bool LinedUpOnPass(ConfigurationStore config, Models.Track.Track track, int passNumber, double nudgeOffset,
        List<Vec3> headlandLine, double e, double n, double headingRad)
    {
        double width = config.ActualToolWidth - config.Tool.Overlap;
        double passRunOn = track.IsABLine || track.IsClosed ? 0 : LineEntryExtension;
        return _youTurnStateMachine.IsLinedUpOn(new Vec3(e, n, headingRad),
            sameWay => EntryPassLine(config, track, passNumber, nudgeOffset, sameWay),
            headlandLine, Math.Max(LineEntryOnLineMin, width), passRunOn);
    }

    /// <summary>Passes looked at either side of the one under the tractor for one still to do.</summary>
    internal const int NearestOpenPassReach = 8;

    /// <summary>At most this many ways through the headland are planned in one look (each is a few
    /// Dubins paths with their checks, all in the cycle AutoSteer is engaged).</summary>
    private const int NearestOpenPassMaxPlans = 8;

    /// <summary>
    /// The pass AutoSteer joins when engaged in the headland with "Ignore worked tracks" (fork only):
    /// the nearest pass to <paramref name="passNumber"/> (that one first, then one either side, two
    /// either side, up to <see cref="NearestOpenPassReach"/>) that is still to do (not worked: the
    /// snake's tests, <see cref="YouTurnStateMachine.IsPassToJoin"/>: worked on the whole, or its piece
    /// from the end it is entered at done, a bay cutting it), not wholly outside a hard fence,
    /// and that the way to the start of the pass reaches straight (<see cref="PlanLineEntry"/>: on the
    /// pass before the crop, at the U-turn radius, in the headland, the implement off a hard fence),
    /// or that the tractor is on already. Of two at the same distance the shorter way. A pass the way
    /// cannot reach (it would have to go in crooked) is passed over for the next. Null when none is
    /// found; <paramref name="onWorkedPass"/> says whether the pass under the tractor is worked.
    /// </summary>
    private (int Pass, LineEntryPlan Plan)? NearestOpenPassEntry(ConfigurationStore config, Models.Track.Track track,
        int passNumber, double nudgeOffset, List<Vec3> headlandLine, Boundary boundary, double e, double n,
        double headingRad, in YouTurnStateMachine.TickContext snakeView, out bool onWorkedPass)
    {
        onWorkedPass = false;
        int planned = 0;
        for (int k = 0; k <= NearestOpenPassReach; k++)
        {
            (int Pass, LineEntryPlan Plan, double Length)? best = null;
            foreach (int pass in k == 0 ? new[] { passNumber } : new[] { passNumber - k, passNumber + k })
            {
                if (_guidance.PassOutsideHardFence(track, pass, nudgeOffset, boundary)) continue;
                if (!_youTurnStateMachine.IsPassToJoin(in snakeView, track, pass, nudgeOffset))
                {
                    if (k == 0) onWorkedPass = true;
                    continue;
                }
                if (planned++ >= NearestOpenPassMaxPlans) return null;
                var plan = PlanLineEntry(config, track, pass, nudgeOffset, headlandLine, boundary, e, n, headingRad);
                double length = plan.Outcome switch
                {
                    LineEntryOutcome.NotNeeded => 0.0,
                    LineEntryOutcome.Planned => PolylineLength(plan.Path!),
                    _ => double.NaN,
                };
                _logger.LogDebug("[LineEntry] Pass {Pass} is still to do: {Outcome}{Length}", PassName(pass), plan.Outcome,
                    double.IsNaN(length) ? "" : string.Create(CultureInfo.InvariantCulture, $", way {length:F0} m"));
                if (double.IsNaN(length)) continue;
                // Still to do on the whole, but its piece from the end the way enters it at is done (a
                // bay cuts the pass): the snake's turns call it worked there too.
                var entry = plan.Outcome == LineEntryOutcome.Planned ? EntryPose(plan.Path!) : new Vec3(e, n, headingRad);
                if (!_youTurnStateMachine.IsPassToJoin(in snakeView, track, pass, nudgeOffset, entry))
                {
                    _logger.LogDebug("[LineEntry] Pass {Pass}: its piece from this end is done", PassName(pass));
                    if (k == 0) onWorkedPass = true;
                    continue;
                }
                if (best == null || length < best.Value.Length) best = (pass, plan, length);
            }
            if (best is { } b) return (b.Pass, b.Plan);
        }
        return null;
    }

    /// <summary>The last point of a way and the heading (radians) it arrives at.</summary>
    private static Vec3 EntryPose(IReadOnlyList<Vec3> path)
    {
        var last = path[^1];
        int k = path.Count - 2;
        while (k > 0 && GeometryMath.Distance(path[k], last) < 0.5) k--;
        var before = path[Math.Max(k, 0)];
        return new Vec3(last.Easting, last.Northing,
            Math.Atan2(last.Easting - before.Easting, last.Northing - before.Northing));
    }

    private static double PolylineLength(IReadOnlyList<Vec3> path)
    {
        double len = 0;
        for (int i = 1; i < path.Count; i++)
            len += GeometryMath.Distance(path[i - 1], path[i]);
        return len;
    }

    private LineEntryPlan PlanLineEntry(ConfigurationStore config, Models.Track.Track track, int passNumber, double nudgeOffset,
        List<Vec3> headlandLine, Boundary boundary, double e, double n, double headingRad)
    {
        double width = config.ActualToolWidth - config.Tool.Overlap;
        // An AB line is steered on past its points, a closed line has no ends; past the end of an
        // open curve's steered line (EntryPassLine) AutoSteer goes off, so the run-on there is not the pass.
        double passRunOn = track.IsABLine || track.IsClosed ? 0 : LineEntryExtension;
        return _youTurnStateMachine.PlanLineEntry(new Vec3(e, n, headingRad),
            sameWay => EntryPassLine(config, track, passNumber, nudgeOffset, sameWay),
            headlandLine, boundary, Math.Max(LineEntryOnLineMin, width / 2), passRunOn);
    }

    /// <summary>The pass steered for driving along the track's direction (or against it), as
    /// guidance steers it (an open curve's run on <see cref="CurveProcessing.DefaultExtension"/> past
    /// the ends it keeps, as <c>GuidanceStep</c> extends it), then run on <see cref="LineEntryExtension"/>
    /// past both ends along their end directions.</summary>
    private IReadOnlyList<Vec3>? EntryPassLine(ConfigurationStore config, Models.Track.Track track, int passNumber,
        double nudgeOffset, bool sameWay)
    {
        double width = config.ActualToolWidth - config.Tool.Overlap;
        double distAway = Models.Track.PassGeometry.Offset(track, passNumber, width, nudgeOffset,
            Models.Track.PassGeometry.ToolShift(config.Tool.Offset, sameWay));
        // Taken from the raw points, the run-on counted as not steered started where guidance still
        // steers the curve for 200 m (Sourcery on fork #668).
        bool extendCurve = track.Points.Count > 2 && !track.IsClosed;
        IReadOnlyList<Vec3> pts;
        if (Math.Abs(distAway) < 0.01)
            pts = extendCurve ? CurveProcessing.ExtendCurveEnds(track.Points) : track.Points;
        else
        {
            var made = _guidance.OffsetPasses.Get(track, distAway, config.Guidance.UTurnRadius);
            pts = extendCurve ? CurveProcessing.ExtendPass(made) : made.Points;
        }
        if (pts.Count < 2) return null;
        var line = new List<Vec3>(pts.Count + 2) { RunOn(pts, atStart: true) };
        line.AddRange(pts);
        line.Add(RunOn(pts, atStart: false));
        return line;

        // The end run on along the line's last direction there, from the nearest point not on the
        // end (points repeated at an end added no run-on, while the planner took it as there); all
        // points at one place: the end itself, and EntryLine.Build drops the line.
        static Vec3 RunOn(IReadOnlyList<Vec3> pts, bool atStart)
        {
            var end = atStart ? pts[0] : pts[^1];
            for (int k = 1; k < pts.Count; k++)
            {
                var inside = atStart ? pts[k] : pts[pts.Count - 1 - k];
                double dE = end.Easting - inside.Easting, dN = end.Northing - inside.Northing;
                double len = Math.Sqrt(dE * dE + dN * dN);
                if (len >= 1e-6)
                    return new Vec3(end.Easting + dE / len * LineEntryExtension, end.Northing + dN / len * LineEntryExtension, end.Heading);
            }
            return end;
        }
    }

    private void OfferLineEntry(LineEntryPlan plan, int passNumber, double nudgeOffset)
    {
        _lineEntryOffer = plan.Path;
        _lineEntryOfferPass = passNumber;
        _lineEntryOfferNudge = nudgeOffset;
        _lineEntryOfferUntilMs = NowMs() + LineEntryOfferMs;
        _audioService.Play(SoundEffect.YouTurnApproach);
    }

    private void StartLineEntry(LineEntryPlan plan, int passNumber, double nudgeOffset, bool chosen = false)
    {
        _lineEntryPath = plan.Path;
        _lineEntryChosen = chosen;
        _lineEntryPass = passNumber;
        _lineEntryNudge = nudgeOffset;
        _lineEntryOffer = null;
        // The pass is driven the way the path joins it: its side of the tool offset, its label.
        _guidance.Working.IsHeadingSameWay = plan.HeadingSameWay;
        _guidance.ForgetSteering();
        _uTurnStep.DiscardPlanned();
    }

    /// <summary>The offered pass's name starts with this for the way through the headland at a dead
    /// end: the web client words its offer box for it (<c>renderEntryOffer</c> in js/bars.js). Fork only.</summary>
    internal const string DeadEndOfferPrefix = "deadend|";

    /// <summary>After the pass's name when the way offered also crosses passes already worked (phase 2):
    /// the offer box says so.</summary>
    internal const string DeadEndOverWorked = "|worked";

    /// <summary>Between the pass's name and the next one's when the way offered leads onto a pass already
    /// worked, to drive back along it and turn at its far end onto the next one (phase 2b): the offer box
    /// names both.</summary>
    internal const string DeadEndBackAlong = "|then|";

    /// <summary>The offer's pass, as the web client reads it: the pass, and how the way gets there.</summary>
    internal static string DeadEndOffer(HeadlandWayFound way) => DeadEndOfferPrefix + PassName(way.Pass)
        + (way.Then is { } then ? DeadEndBackAlong + PassName(then) : way.WorkedLength > 0 ? DeadEndOverWorked : "");

    /// <summary>What a search for the way through the headland is made from, set by each cycle
    /// (<see cref="UpdateHeadlandWay"/>) and read only when a search starts (<see cref="PrepareHeadlandWay"/>).</summary>
    private readonly record struct HeadlandWayPrep(ConfigurationStore Config, Models.Track.Track? Track, int Pass,
        double Nudge, bool SameWay, Vec3 Pivot, List<Vec3>? HeadlandLine, Boundary? Boundary,
        YouTurnStateMachine.TickContext TickCtx);

    private HeadlandWayPrep _headlandWayPrep;

    /// <summary>
    /// The search's input for the end ahead (<see cref="HeadlandWayStep"/> asks for it only when a search
    /// starts, with the track, the headland line and the field there): the passes still to do, as the
    /// snake's tests and AutoSteer engaged in the headland judge them.
    /// </summary>
    private HeadlandWayInput? PrepareHeadlandWay()
    {
        var a = _headlandWayPrep;
        var snakeView = a.TickCtx with { IsSkipWorkedMode = true };
        var input = _youTurnStateMachine.PrepareHeadlandWay(a.Pivot, a.Pass, a.SameWay,
            (p, same) => EntryPassLine(a.Config, a.Track!, p, a.Nudge, same),
            (p, at) => _youTurnStateMachine.IsPassToJoin(in snakeView, a.Track!, p, a.Nudge, at),
            a.HeadlandLine!, a.Boundary!, HeadlandWayStep.SearchBudgetMs, out string why,
            _coverageMapService.DetectionBits(), // phase 2: the passes already worked, read by the search
            backAlong: !_youTurnStateMachine.OnPassDrivenBackAlong(a.Track, a.Pass)); // phase 2b, once
        if (input == null && why != YouTurnCreationService.HeadlandWayEndNotNear)
            _logger.LogDebug("[HeadlandWay] Nothing to look for at the end of pass {Pass}: {Why}", PassName(a.Pass), why);
        return input;
    }

    /// <summary>
    /// The way through the headland at a dead end (fork only, <see cref="HeadlandWayStep"/>): what the
    /// step sees this cycle, and what it does, taken on here. The way driven is the way onto a line
    /// (<see cref="_lineEntryPath"/>), for the tractor's own pass until it leaves it and then for the
    /// pass it leads to, driven the way the way enters it. Looked for only with AutoSteer on an open
    /// track with automatic U-turns, going forward, and no U-turn or other way onto a line planned,
    /// driven or offered.
    /// </summary>
    private HeadlandWayStep.Outcome UpdateHeadlandWay(in PipelineIntentBatch intents, ConfigurationStore config,
        bool autoSteerEngaged, bool youTurnEnabled, Models.Track.Track? track, ref int passNumber, double nudgeOffset,
        List<Vec3>? headlandLine, Boundary? boundary, bool otherGuidance, in YouTurnStateMachine.TickContext tickCtx,
        double e, double n, double headingRad, double speed)
    {
        var g = config.Guidance;
        // Fork Extras › The U-turn tab's extras, off: AutoSteer off at a dead end, as official.
        var mode = config.ForkExtras.IsOn(ForkExtra.UTurnExtras) ? g.DeadEndWay : DeadEndWayMode.Off;
        bool wanted = mode != DeadEndWayMode.Off && autoSteerEngaged && youTurnEnabled && !otherGuidance
            && track is { IsClosed: false } && track.Points.Count >= 2
            && headlandLine is { Count: >= 3 } && boundary?.OuterBoundary is { IsValid: true }
            && !_poseStep.IsReverse && _uTurnStep.TurnPath == null && !_uTurnStep.IsExecuting
            && _lineEntryPath == null && _lineEntryOffer == null && _sideStepPath == null;
        // What the way was found for: the rig, the turn's settings and the passes' spacing. The implement's whole
        // width too, which its ends are kept off the crop and the fence by: with the spacing alone, a width and
        // an overlap grown together left a way checked for a narrower implement driven on (Sourcery on fork #486).
        int settings = HashCode.Combine(
            Models.Tool.RigGeometry.Stamp(config.Vehicle, config.Tool), g.UTurnRadius, g.UTurnDistanceFromBoundary,
            HashCode.Combine(config.ActualToolWidth - config.Tool.Overlap, config.ActualToolWidth), g.LineEntryStraight,
            HashCode.Combine(g.GoAroundRadius, g.GoAroundMargin, config.Tool.MayPassOverLowObstacles,
                config.Vehicle.TrackWidth, config.Vehicle.Wheelbase, config.Vehicle.MinTurningRadius));
        bool sameWay = _guidance.Working.IsHeadingSameWay;
        var pivot = new Vec3(e, n, headingRad);
        var view = new HeadlandWayStep.View(mode, wanted, HeadlandWayInline, track, passNumber, nudgeOffset, sameWay,
            pivot, speed, headlandLine, boundary, settings, _lineEntryPath,
            _youTurnStateMachine.NoTurnMadeAtThisEnd, _goAround.CurrentBlocked, _isPointCovered, _coverageMapService.WorkedGeneration);

        // What the search's input is made from, if one starts (PrepareHeadlandWay): kept in a field and read
        // by a delegate made once, so the cycle allocates no closure (Sourcery on fork #412).
        _headlandWayPrep = new HeadlandWayPrep(config, track, passNumber, nudgeOffset, sameWay, pivot, headlandLine,
            boundary, tickCtx);

        // An answer counts for the offer that was on the screen (the line-entry offer is never shown with it),
        // and not with a manual U-turn asked for in the same cycle: the operator's move, as for the S onto a
        // line (Sourcery on fork #412: a manual turn refused for want of room left the answer to start the way).
        bool? answer = _headlandWay.Offer != null && !intents.ManualYouTurn.HasValue ? intents.LineEntryAnswer : null;
        var outcome = _headlandWay.Tick(in view, _prepareHeadlandWay, answer);
        switch (outcome.Action)
        {
            case HeadlandWayStep.Action.Offered:
                _audioService.Play(SoundEffect.YouTurnApproach);
                break;
            case HeadlandWayStep.Action.Start:
            {
                var way = outcome.Way!;
                _lineEntryPath = way.Path;
                _lineEntryChosen = true; // whatever the line-entry mode: the way is the dead end's
                _lineEntryPass = passNumber;
                _lineEntryNudge = nudgeOffset;
                _lineEntryOffer = null;
                _guidance.ForgetSteering();
                _uTurnStep.DiscardPlanned();
                if (mode == DeadEndWayMode.Drive)
                {
                    _audioService.Play(SoundEffect.YouTurnApproach);
                    _guidance.TellPass(way.Then is { } then
                        ? $"No U-turn at this end: AutoSteer drives through the headland and back along pass {PassName(way.Pass)}, already worked, to turn onto pass {PassName(then)} at its far end"
                        : way.WorkedLength > 0
                        ? $"No U-turn at this end: AutoSteer drives through the headland and over passes already worked to pass {PassName(way.Pass)}"
                        : $"No U-turn at this end: AutoSteer drives through the headland to pass {PassName(way.Pass)}");
                }
                break;
            }
            case HeadlandWayStep.Action.SwitchPass:
            {
                // Off the tractor's pass: the way is the next pass's way in from here, as the way to
                // the start of a pass is (its pass, the side of the tool offset, its label).
                var way = outcome.Way!;
                _lineEntryPath = way.Path; // cut behind the tractor (HeadlandWayStep.CutBehind)
                _guidance.Working.HowManyPathsAway = way.Pass;
                _guidance.Working.IsHeadingSameWay = way.SameWay;
                passNumber = way.Pass;
                _lineEntryPass = way.Pass;
                _guidance.ForgetSteering();
                _uTurnStep.DiscardPlanned();
                // Back along a pass already worked (phase 2b): the U-turn at its far end goes onto the
                // pass still to do the way was found for.
                if (way.Then is { } then) _youTurnStateMachine.DriveBackAlong(track!, way.Pass, way.SameWay, then);
                break;
            }
            case HeadlandWayStep.Action.Trim:
                _lineEntryPath = outcome.Way!.Path; // the way cut behind the tractor, as it is driven
                break;
        }
        return outcome;
    }

    /// <summary>
    /// Plans the S onto the line when AutoSteer joins one sideways beside a hard fence (fork only:
    /// <see cref="SideStep"/>) and drops an S the line no longer matches. Not while the way to the
    /// start of the pass is driven or offered, in a U-turn, reversing or on contour. True when the
    /// tractor joined a line beside the fence and no S keeps the implement inside. Switched off on the
    /// Fork Extras page (only with AutoSteer off): no S, the line is joined as anywhere else, as official.
    /// </summary>
    private bool UpdateSideStep(in PipelineIntentBatch intents, ConfigurationStore config, bool autoSteerEngaged,
        bool joined, Models.Track.Track? track, int passNumber, double nudgeOffset, Boundary? boundary,
        List<Vec3>? headlandLine, bool youTurnEnabled, bool otherGuidance, double e, double n, double headingRad,
        double speed)
    {
        bool possible = autoSteerEngaged && !otherGuidance && track != null && track.Points.Count >= 2
            && !_poseStep.IsReverse && !_uTurnStep.IsExecuting && _lineEntryPath == null && _lineEntryOffer == null
            && boundary?.OuterBoundary is { IsHard: true, IsValid: true }
            && config.ForkExtras.IsOn(ForkExtra.SideStepBesideHardFence);

        // An S belongs to its line: dropped when the line changes or a manual U-turn is asked for.
        if (_sideStepPath != null && (!possible || !ReferenceEquals(track, _sideStepTrack)
                || passNumber != _sideStepPass || Math.Abs(nudgeOffset - _sideStepNudge) > 1e-6
                || intents.ManualYouTurn.HasValue))
            _sideStepPath = null;
        // A manual U-turn asked for in the same cycle as the join is the operator's move: no S.
        if (!possible || !joined || intents.ManualYouTurn.HasValue) return false;

        _sideStepPath = null;
        var plan = PlanSideStep(config, track!, passNumber, nudgeOffset, boundary!, headlandLine, youTurnEnabled,
            e, n, headingRad, speed);
        if (plan.Outcome == SideStepOutcome.Planned)
        {
            _sideStepPath = plan.Path;
            _sideStepPass = passNumber;
            _sideStepNudge = nudgeOffset;
            _sideStepTrack = track;
            _guidance.ForgetSteering();
            _uTurnStep.DiscardPlanned();
        }
        return plan.Outcome == SideStepOutcome.NoRoom;
    }

    private SideStepPlan PlanSideStep(ConfigurationStore config, Models.Track.Track track, int passNumber,
        double nudgeOffset, Boundary boundary, List<Vec3>? headlandLine, bool youTurnEnabled,
        double e, double n, double headingRad, double speed)
    {
        bool sameWay = GuidanceStep.IsHeadingSameWayOn(track, e, n, headingRad);
        IReadOnlyList<Vec3>? pass;
        if (track.IsClosed)
        {
            double width = config.ActualToolWidth - config.Tool.Overlap;
            double distAway = Models.Track.PassGeometry.Offset(track, passNumber, width, nudgeOffset,
                Models.Track.PassGeometry.ToolShift(config.Tool.Offset, sameWay));
            pass = Math.Abs(distAway) < 0.01
                ? CurveProcessing.ReferencePass(track.Points, closed: true).Points
                : _guidance.OffsetPasses.Get(track, distAway, config.Guidance.UTurnRadius).Points;
        }
        else
        {
            pass = EntryPassLine(config, track, passNumber, nudgeOffset, sameWay);
        }
        if (pass == null || pass.Count < 2) return SideStepPlan.NotNeeded;
        IReadOnlyList<Vec3> line = sameWay ? pass : Reversed(pass);

        var tool = config.Tool;
        // Along the tractor from the rear axle (+ ahead): a fixed implement's working point, a trailed
        // implement at the drawbar pin (RigGeometry, #547).
        double along = Models.Tool.RigGeometry.AttachX(config.Vehicle, tool);
        double reach = config.ActualToolWidth / 2 + Math.Abs(tool.Offset); // as the fence guard
        var obstacles = boundary.InnerBoundaries.Where(o => o is { IsValid: true, IsDriveThrough: false }).ToList();
        // On an open pass with U-turns the turn is planned only after the S: it must end in the
        // cultivated area with room before the headland.
        var cultivated = !track.IsClosed && youTurnEnabled && headlandLine is { Count: >= 3 } ? headlandLine : null;
        double minRadius = Math.Max(config.Guidance.UTurnRadius, config.Vehicle.MinTurningRadius);

        return SideStep.Plan(new Vec3(e, n, headingRad), speed, line, track.IsClosed, boundary.OuterBoundary!,
            obstacles, new SideStepTool(along, reach), minRadius, cultivated);

        static List<Vec3> Reversed(IReadOnlyList<Vec3> pts)
        {
            var r = new List<Vec3>(pts.Count);
            for (int i = pts.Count - 1; i >= 0; i--) r.Add(pts[i]);
            return r;
        }
    }

    /// <summary>Why AutoSteer went off before the fence on a line joined along the headland.</summary>
    internal const string HeadlandPassEndReason = "AutoSteer off: the fence is near ahead on this line. Turn by hand.";

    /// <summary>The reason given when AutoSteer joins a line in the headland facing out of the field (fork only).</summary>
    internal const string LineAheadLeavesFieldReason = "AutoSteer off: the line ahead runs out of the field. Turn the tractor to face the field.";

    /// <summary>Watches a line joined in the headland that runs along it (<c>_headlandPassWatch</c>), for this pass
    /// of this track: AutoSteer off before the fence. Fork only.</summary>
    private void WatchHeadlandPass(Models.Track.Track? track, int passNumber)
    {
        _headlandPassWatch = true;
        _headlandPassWatchTrack = track;
        _headlandPassWatchPass = passNumber;
        _headlandPassCropFrom = null;
        _headlandPassWaiting = false;
    }

    private static bool InHeadland(Boundary boundary, List<Vec3> headlandLine, double e, double n) =>
        boundary.OuterBoundary is { IsValid: true } outer && outer.IsPointInside(e, n)
        && !GeometryMath.IsPointInPolygon(headlandLine, e, n);

    private string? TakeLineEntryNotice()
    {
        var notice = _lineEntryNotice;
        _lineEntryNotice = null;
        return notice;
    }

    /// <summary>The lift byte for a tool at this pose (HeadlandStep), reversing as the cycle last saw it.</summary>
    private byte ComputeHydLiftState(Vec3 toolPosition, double toolHeading, double speed, List<Vec3>? headlandLine,
        Boundary? boundary, bool headlandOn)
        => _headlandStep.ComputeHydLiftState(toolPosition, toolHeading, speed, headlandLine, boundary, headlandOn, _poseStep.IsReverse);

    // Monotonic ms clock of the steering speed limits; tests substitute it (AutoSteerRules.NowMs).
    internal Func<long> NowMs { get => _autoSteerRules.NowMs; set => _autoSteerRules.NowMs = value; }
    /// <summary>Why AutoSteer won't steer with a dual heading that runs across the direction of
    /// travel (<see cref="IGpsHeadingFusionService.IsDualHeadingOffTravel"/>), for the toast.</summary>
    public static string DualHeadingOffTravelText(double offDeg) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "the dual antenna heading is {0:F0}° off the direction of travel: check its Heading offset (GPS tab)",
            double.IsFinite(offDeg) ? offDeg : 90);

    /// <summary>What the operator is told when the RTK hold starts, ends at its limit, or lets go
    /// (fork only); null when there is nothing worth a message.</summary>
    internal static string? RtkHoldNotice(RtkLossHold.Step held, double offsetM)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        int limitMin = (int)Math.Round(RtkLossHold.HoldLimitS / 60);
        return held.What switch
        {
            RtkLossHold.Change.Held when held.StepM >= 0.05 => string.Format(inv,
                "RTK lost: the {0:0.0} m jump of the position is taken out and the line held for up to {1} min", held.StepM, limitMin),
            RtkLossHold.Change.LimitReached => string.Format(inv,
                "RTK lost for {0} min: the line now goes over to the receiver's position, slowly", limitMin),
            RtkLossHold.Change.Back when offsetM >= 0.05 => string.Format(inv,
                "RTK back: the line moves the {0:0.0} m it was held to the true position, slowly", offsetM),
            _ => null,
        };
    }

}
