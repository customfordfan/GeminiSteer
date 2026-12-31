// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.Timing;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Contour;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>What <see cref="GuidanceStep"/> asks of the implement steering on a line.</summary>
public interface IImplementLineSteering
{
    /// <summary>This cycle the line is steered for the implement (the setting on, AutoSteer on, set up): the guidance
    /// leaves the line as it is (no front-implement move) and asks <see cref="TrySteer"/>.</summary>
    bool Wants { get; }

    /// <summary>The angle that keeps the implement on <paramref name="line"/> (the line steered this cycle, in the
    /// cycle's drifted plane, driven in its points' order when <paramref name="sameWay"/>). False: none.</summary>
    bool TrySteer(IReadOnlyList<Vec3> line, bool closed, bool sameWay, out double steerDeg);

    /// <summary>This cycle the wheels are the app's own steering's, <paramref name="steerDeg"/>: on a path planned for the
    /// tractor (a U-turn, a way onto a pass), or on a line <see cref="TrySteer"/> left to it while the tractor comes onto
    /// it.</summary>
    void DrivenByTheApp(double steerDeg);
}

/// <summary>
/// The GPS cycle's guidance: the line shown (the pass, the tool's band, the guidelines), the
/// steering along the track, a U-turn, the contour or a recorded path, and in free drive the
/// nearest pass and where the steering would aim. One of the cycle's steps (Plans/
/// Completed/MAINVIEWMODEL_REFACTOR_PLAN.md item 8). Its state is its own: the guidance working state (the
/// pass, the nudge, the way along the track, this fix's results), the steering's memory between
/// fixes (nearest point, integral, last cross-track error), the simulator's steer angle and the
/// caches of the lines shown.
///
/// <para><b>Thread.</b> The GPS cycle's worker. <see cref="SimulatorSteerAngle"/> is read by the
/// host loop's simulator (a single double, Volatile). The host loop's track choice and AutoSteer
/// off reach it through the cycle's start (<see cref="TrackChosen"/>, <see cref="ForgetSteering"/>).</para>
///
/// <para><b>Shared with the U-turn, declared:</b> the U-turn's state machine reads and writes
/// <see cref="Working"/> (the way along the track, the pass, the nudge); the cycle hands it over
/// in its order, the U-turn's tick before <see cref="Run"/>. <see cref="Run"/> asks the U-turn
/// (an argument) for the pass a turn lands on and completes a turn it ran off the end of.</para>
///
/// <para><b>Reads from the cycle:</b> the fix and pivot, the track and pass, the contour's steer,
/// a recorded path, AutoSteer engaged, the U-turn's state, reversing, the roll and the cycle count,
/// as arguments. Tells the AutoSteer service the steer angle and cross-track error.</para>
/// </summary>
internal sealed class GuidanceStep
{
    private readonly ConfigurationStore _configStore;
    private readonly ITrackGuidanceService _trackGuidanceService;
    private readonly YouTurnGuidanceService _youTurnGuidanceService;
    private readonly IAutoSteerService _autoSteerService;
    private readonly ILogger _logger;
    // Fork only: the alarms the guidance sounds (AutoSteer off on a pass with no line or one that
    // does not fit ahead, slow down before a Go around bend), and the bent passes and pins shared
    // with the U-turn planner and the cycle's guards.
    private readonly IAudioService _audioService;
    private readonly Track.GoAroundPasses _goAround;
    private readonly IPassiveImplementSteerService? _passiveImplementSteerService;

    public GuidanceStep(ConfigurationStore configStore, ITrackGuidanceService trackGuidanceService,
        YouTurnGuidanceService youTurnGuidanceService, IAutoSteerService autoSteerService, ILogger logger,
        IAudioService audioService, Track.GoAroundPasses goAround,
        IPassiveImplementSteerService? passiveImplementSteerService = null)
    {
        _configStore = configStore;
        _trackGuidanceService = trackGuidanceService;
        _youTurnGuidanceService = youTurnGuidanceService;
        _autoSteerService = autoSteerService;
        _logger = logger;
        _audioService = audioService;
        _goAround = goAround;
        _passiveImplementSteerService = passiveImplementSteerService;
    }

    private bool IsPassiveSteerEnabled =>
        (_configStore.Connections.ImplementSteerEnabled || _configStore.Tool.IsPassiveSteerEnabled)
        && _passiveImplementSteerService != null;

    // POCO mirroring the subset of State.Guidance the cycle works out. Single-writer contract:
    // only mutated on the cycle worker thread, here and by the U-turn's state machine it is handed
    // to. ApplyGpsCycleResult mirrors it back to the observable State.Guidance on the UI thread.
    private readonly GuidanceWorkingState _guidanceWorking = new();
    private double _lastCrossTrackError; // last cycle's XTE, for the look-ahead (#110)
    // ── Pipeline-owned guidance state (only touched on background thread) ─
    private Models.Track.TrackGuidanceState? _trackGuidanceState;
    // Previous along-track travel direction; a change forces a global nearest
    // re-acquire so a stranded local index can recover (#422).
    private bool _lastHeadingSameWay = true;
    private double _simulatorSteerAngle;

    // Cached offset-display-track. UpdateDisplayTrack used to allocate a fresh
    // Models.Track.Track every GPS cycle while shifted off pass 0; the
    // ReferenceEquals gate in MainViewModel.ApplyResults then fired on every
    // cycle, defeating the VBO-rebuild gate downstream and re-uploading
    // boundary/track buffers at GPS rate. PERF-05 #403 sub-finding #5.
    // Cache key: (source track ref, its points list and count, distAway, turn radius). All must
    // match to reuse: a track whose points were replaced (extend A/B, Ref Nudge) keeps its object.
    private Models.Track.Track? _cachedOffsetTrack;
    private Models.Track.Track? _cachedOffsetSourceTrack;
    private List<Vec3>? _cachedOffsetSourcePoints;
    private int _cachedOffsetSourceCount;
    private double _cachedOffsetDistAway;
    private double _cachedOffsetTurnRadius;
    private readonly OffsetPassCache _offsetPasses = new();

    // ── Curve limit warning throttling ──────────────────────────────────
    private DateTime _lastCurveLimitWarning = DateTime.MinValue;
    private int _lastWarnedPathsAway = int.MinValue;

    // ── Going round obstacles chosen as Go around (fork only) ───────────
    // The pass bent round them (GoAroundPasses, shared with the U-turn planner), for the line
    // steered and the line shown. The bend steered last cycle (a new one re-finds the nearest
    // point), the bend shown with its track (kept so the display gate sees the same object), and
    // the obstacles last reported as having no room.
    private List<Vec3>? _lastSteerBend;

    // The line AutoSteer steered last cycle when it was not the plain pass (bent round Go around
    // obstacles, moved for a front implement), with the pass it was made for: the guards that walk
    // the line ahead run before this cycle's guidance, and walk it only for the same pass
    // (SteeredLineNow).
    private (Models.Track.Track? Track, List<Vec3>? TrackPoints, double DistAway, List<Vec3>? Points) _lastSteered;
    private List<Vec3>? _shownBendPoints;
    private Models.Track.Track? _shownBendTrack;
    private bool _shownBendWholeLap;
    private string? _blockedNoticeKey;
    private string? _obstacleNotice;
    // The warnings to slow down before a Go around bend and before a U-turn, and what they said this cycle.
    private readonly GoAroundSpeedWarning _goAroundSpeed = new();
    private readonly UTurnSpeedWarning _uTurnSpeed = new();
    // The cycle's warnings to slow down (a bend, a U-turn) and their log lines, held to the cycle's end: told only
    // when the cycle leaves AutoSteer on (TakeSlowDownNotice).
    private string? _slowDownNotice;
    private readonly List<string> _slowDownLog = new(2);
    // The two warnings, for their tests: what each told is forgotten here (TakeSlowDownNotice, DropUntoldSlowDown).
    internal GoAroundSpeedWarning GoAroundSpeedWarning => _goAroundSpeed;
    internal UTurnSpeedWarning UTurnSpeedWarning => _uTurnSpeed;
    // The pivot's distance from the line last cycle: the line steered with AutoSteer on, else the line shown.
    private double _lastLineXte;

    /// <summary>The pivot's distance from the line last cycle (the line steered with AutoSteer on,
    /// else the line shown, bent round Go around obstacles): the cycle's Go around net reads it. Fork only.</summary>
    public double LastLineXte => _lastLineXte;

    // The tractor's heading off the line steered last cycle, either way along it, degrees; not a number with none steered.
    private double _lastLineHeadingOffDeg = double.NaN;
    private const double FollowsWithinM = 0.5, FollowsWithinDeg = 10;

    /// <summary>Whether the tractor followed the line steered last cycle: within half a metre of it and 10° of its
    /// heading, not still joining it. The fence guard's look at the tractor's wheels reads it. Fork only.</summary>
    public bool FollowsTheLine => Math.Abs(_lastLineXte) <= FollowsWithinM && _lastLineHeadingOffDeg <= FollowsWithinDeg;

    /// <summary>The operator's note of a Go around obstacle with no room on this pass, once. Fork only.</summary>
    public string? TakeObstacleNotice() => Interlocked.Exchange(ref _obstacleNotice, null);

    /// <summary>
    /// The warning to slow down before a Go around bend or a U-turn found this cycle, once, with its sound and log
    /// line. None with AutoSteer off at the cycle's end (the cycle took it off after finding the warning: the end of
    /// a curve, a pass that does not fit ahead, a guard further on; or the operator did while it ran): nothing is
    /// said or sounded, and both warnings forget what they told, so the bend or the turn is told again if AutoSteer
    /// goes on before it (Sourcery on fork #462). They forget it in every cycle with AutoSteer off, a warning found
    /// or not: a bend told, AutoSteer off and on again before it, was not told again (Sourcery on fork #508). Fork only.
    /// </summary>
    public string? TakeSlowDownNotice(bool autoSteerOn)
    {
        string? notice = Interlocked.Exchange(ref _slowDownNotice, null);
        if (!autoSteerOn)
        {
            ForgetSlowDownsTold();
            return null;
        }
        if (notice == null) return null;
        foreach (var line in _slowDownLog) _logger.LogInformation("{Line}", line);
        _slowDownLog.Clear();
        _audioService.Play(SoundEffect.GoAroundSlowDown);
        return notice;
    }

    /// <summary>
    /// A warning to slow down left by a cycle that failed between <see cref="AddSlowDown"/> and
    /// <see cref="TakeSlowDownNotice"/> (an exception: the pipeline logs it and goes on with the next fix) is
    /// dropped at the next cycle's start, never told late, and both warnings forget it, so it is told again if it
    /// still holds (Sourcery on fork #508). Fork only.
    /// </summary>
    public void DropUntoldSlowDown()
    {
        if (Interlocked.Exchange(ref _slowDownNotice, null) != null) ForgetSlowDownsTold();
    }

    // Nothing staged is said, and the two warnings forget what they told. Only the told state: the Go around
    // warning keeps its line analysed and its cuts (worked out once per line), as it is looked at every cycle.
    private void ForgetSlowDownsTold()
    {
        _slowDownLog.Clear();
        _goAroundSpeed.ForgetTold();
        _uTurnSpeed.Forget();
    }

    /// <summary>A warning to slow down found this cycle, told at its end (<see cref="TakeSlowDownNotice"/>).</summary>
    internal void AddSlowDown(string notice, string logLine)
    {
        _slowDownNotice = JoinNotices(_slowDownNotice, notice);
        _slowDownLog.Add(logLine);
    }

    /// <summary>A slow-down notice added to one given earlier in the cycle (a bend and a U-turn both ahead): both told.</summary>
    internal static string JoinNotices(string? earlier, string notice) => earlier == null ? notice : earlier + ". " + notice;

    // ── A line tuning run's gains (fork only) ───────────────────────────
    // A tuning run's gains (Steer Response, Stanley); null = the settings'. One reference,
    // swapped whole by the host loop: no lock on the cycle.
    private volatile Models.Pipeline.GuidanceGainsOverride? _gainsOverride;
    // The one this cycle steers by: taken once where the cycle's guidance starts (Run), so the way of steering and
    // every gain are one run's. Read one by one from the field above, a run swapping it part way through a cycle
    // (another value, the other way, the run stopped) gave the way of one and the gains of another, and a goal
    // marker for the way that did not steer (Sourcery on fork #541). The cycle's thread only.
    private Models.Pipeline.GuidanceGainsOverride? _cycleGains;

    /// <summary>A line tuning run's gains in place of the settings' (null: the settings'), set by the host loop.</summary>
    public void SetGainsOverride(Models.Pipeline.GuidanceGainsOverride? gains) => _gainsOverride = gains;

    // Read by the line's guidance only. A turn, the way onto a pass and contour steer with the
    // operator's own values: the run ends when one starts, but it hears of it a cycle later.
    private double LookAheadHold => _cycleGains?.LookAheadHold ?? _configStore.Guidance.GoalPointLookAheadHold;
    private double StanleyDistanceGain => _cycleGains?.StanleyDistanceGain ?? _configStore.Guidance.StanleyDistanceErrorGain;
    private double StanleyHeadingGain => _cycleGains?.StanleyHeadingGain ?? _configStore.Guidance.StanleyHeadingErrorGain;
    /// <summary>The line is steered by Stanley (else Pure Pursuit): a tuning run's way while it tries the other
    /// one, else the operator's (fork only).</summary>
    private bool LineStanley => _cycleGains?.Stanley ?? _configStore.Guidance.IsStanley;
    // The way the line was steered last cycle: the integral is one number for both, in each one's own units,
    // so it starts again from 0 when the way changes (a tuning run trying the other one, the setting changed).
    private bool _lastLineStanley;

    /// <summary>The working state, handed to the U-turn's state machine (declared above) and read by tests.</summary>
    public GuidanceWorkingState Working => _guidanceWorking;
    /// <summary>The pass this cycle works on (the U-turn may have moved it).</summary>
    public int PassNumber => _guidanceWorking.HowManyPathsAway;
    public double NudgeOffset => _guidanceWorking.NudgeOffset;
    /// <summary>The steer angle the simulator follows, read by the host loop.</summary>
    public double SimulatorSteerAngle => Volatile.Read(ref _simulatorSteerAngle);
    /// <summary>The steering's memory, for tests: null means the next engage searches the line afresh.</summary>
    public Models.Track.TrackGuidanceState? SteeringMemory => _trackGuidanceState;
    /// <summary>The last cross-track error the look-ahead uses, for tests.</summary>
    public double LastCrossTrackError { get => _lastCrossTrackError; set => _lastCrossTrackError = value; }

    /// <summary>A track chosen on the host loop, taken at the cycle's start: its pass and nudge, and the steering starts afresh.</summary>
    /// <param name="chosenName">The track's name when it was chosen anew (a field opened, another line picked), null when
    /// the same track was pushed again: then the log says what it opens with and the operator is told a nudge kept on it
    /// (fork only; a tester's line opened 1 m off for a whole day with nothing on the screen to say so, 3 Dec 2026).</param>
    public void TrackChosen(int passNumber, double nudgeOffset, string? chosenName = null)
    {
        _guidanceWorking.HowManyPathsAway = passNumber;
        _guidanceWorking.NudgeOffset = nudgeOffset;
        // Reset guidance state when track changes so we do a global search
        _trackGuidanceState = null;
        _lastCrossTrackError = 0; // a new line has no previous XTE for the look-ahead (#110)
        if (chosenName == null) return;
        _logger.LogInformation("[Guidance] Line '{Name}' chosen: pass {Pass}, nudge {Nudge} m (+ right of A to B)",
            chosenName, PassName(passNumber), Metres(nudgeOffset));
        // Worded when it is told (TakePassNotice), from the way this cycle finds the new line driven.
        _chosenNudge = NudgeShown(nudgeOffset) ? (chosenName, nudgeOffset) : null;
    }

    // A line chosen with a nudge on it, told with this cycle's pass notices.
    private (string Name, double Nudge)? _chosenNudge;

    /// <summary>
    /// A nudge (m, + right of A to B) as the pass label shows it: from the driver's seat ("20 cm&gt;" to the right,
    /// "&lt;20 cm" to the left, the side changed when the line is driven B to A) and in inches when the display is
    /// imperial, rounded as the page rounds. After Sourcery's review of fork #479 (6 Dec 2026): the notice said cm and
    /// the side of A to B while the label beside it said inches, or the other side.
    /// </summary>
    internal string NudgeText(double nudgeM)
    {
        double seat = _guidanceWorking.IsHeadingSameWay ? nudgeM : -nudgeM;
        return seat < 0 ? $"<{NudgeAmount(seat)}" : $"{NudgeAmount(seat)}>";
    }

    // "20 cm", or "8 in" with the display imperial, as the page rounds the nudge it is sent: a float on the wire, a half
    // rounded away from 0 (JavaScript's Math.round on a length). Rounded here half to even and as a double, a nudge the
    // label showed as none could be told as "0 cm" (Sourcery on fork #479).
    private string NudgeAmount(double m) => _configStore.IsMetric ? $"{NudgeUnits(m)} cm" : $"{NudgeUnits(m)} in";
    private long NudgeUnits(double m) =>
        (long)Math.Round(Math.Abs((double)(float)m) * (_configStore.IsMetric ? 100 : 39.3701), MidpointRounding.AwayFromZero);

    /// <summary>Whether the pass label shows a nudge: one that rounds to nothing in its units shows as none.</summary>
    private bool NudgeShown(double m) => NudgeUnits(m) > 0;

    private static string Metres(double m) => m.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);

    // Every nudge is logged and told (fork only): the line moves under the tractor, and a tap or a key is easy to
    // miss. A tester's line ran 1 m right all day, and the dump's log had nothing to say whether it had been nudged.
    private void TellNudge(double askedM, double wasM, double nowM)
    {
        string side = askedM > 0 ? "right" : "left";
        TellPassNotice(!NudgeShown(nowM)
            ? $"Line nudged {NudgeAmount(askedM)} {side}: back on its passes"
            : $"Line nudged {NudgeAmount(askedM)} {side}: now {NudgeText(nowM)}");
        _logger.LogInformation("[Guidance] Nudge {Side} {Cm} cm: {Was} -> {Now} m (+ right of A to B), pass {Pass}",
            side, (long)Math.Round(Math.Abs(askedM) * 100, MidpointRounding.AwayFromZero), Metres(wasM), Metres(nowM),
            PassName(_guidanceWorking.HowManyPathsAway));
    }

    /// <summary>AutoSteer switched off on the host loop, taken at the cycle's start: the next engage searches the line afresh.</summary>
    public void ForgetSteering() => _trackGuidanceState = null;

    /// <summary>The track this cycle's pass and nudge belong to (#107), and this cycle's contour and reversing.</summary>
    public void Stamp(Models.Track.Track? track) => _guidanceWorking.ActiveTrack = track;
    public void SetContourMode(bool contourOn) => _guidanceWorking.IsContourMode = contourOn;
    public void SetReverse(bool isReverse) => _guidanceWorking.IsReverse = isReverse;

    /// <summary>
    /// The operator's lateral moves and nudges drained this cycle: they move the pass or the line,
    /// and drop a planned turn (the U-turn, an argument) built for the old one.
    /// </summary>
    /// <para>Fork only: a lateral move is not made onto a pass wholly outside the hard outer boundary
    /// of <paramref name="snapBoundary"/> (<paramref name="snapTrack"/>'s passes, HardFencePasses), and
    /// the operator is told where the line went (<see cref="TakePassNotice"/>).</para>
    public void ApplyIntents(PipelineIntentBatch intents, UTurnStep uTurn,
        Models.Track.Track? snapTrack = null, Boundary? snapBoundary = null)
    {
        // A single row (SureTrack) has no passes beside it and no nudge.
        if (_guidanceWorking.ActiveTrack is { IsRow: true })
        {
            _guidanceWorking.HowManyPathsAway = 0;
            _guidanceWorking.NudgeOffset = 0;
            return;
        }

        // #50. A snap mid-turn is IGNORED entirely: applying it would shift the
        // displayed track (HowManyPathsAway) while the tractor is committed to the
        // executing arc's already-computed target — so it lands on the OLD pass and
        // then laterally seeks across to the just-snapped one (operator-confirmed as
        // the confusing behavior). The arc can't be safely re-planned mid-swing, so
        // we drop the snap outright; the client also hints "finish the turn first".
        // The armed-but-not-executing case still re-plans cleanly below (#408).
        if (intents.GuidanceSnap.HasValue && !uTurn.IsExecuting)
        {
            // Phase D D4. IsHeadingSameWay is the cycle's view of whether the
            // tractor is aligned with the track direction. Snap "left" from
            // the driver's perspective means "decrement pass number when
            // aligned, increment when reversed" — matches AgOpenGPS.
            int delta = intents.GuidanceSnap.Value
                ? (_guidanceWorking.IsHeadingSameWay ? -1 : 1)
                : (_guidanceWorking.IsHeadingSameWay ? 1 : -1);
            // Not onto a pass wholly outside a hard outer boundary (HardFencePasses; fork only).
            int from = _guidanceWorking.HowManyPathsAway, to = from + delta;
            string side = intents.GuidanceSnap.Value ? "left" : "right";
            if (snapTrack != null && PassOutsideHardFence(snapTrack, to, _guidanceWorking.NudgeOffset, snapBoundary))
            {
                TellPassNotice($"Pass {PassName(to)} is outside the hard boundary: the line stays on pass {PassName(from)}");
                _logger.LogInformation("[Guidance] Lateral move {Side} refused: pass {To} is outside the hard boundary, staying on pass {From}",
                    side, PassName(to), PassName(from));
            }
            else
            {
                _guidanceWorking.HowManyPathsAway = to;
                // Told and logged (fork only): the line moves a whole pass with no turn, and a tap on
                // the lateral button is easy to miss. A report of the line jumping to the next pass
                // with the tractor standing still had nothing in its log to show what moved it.
                TellPassNotice($"Line moved one pass {side}: now on pass {PassName(to)}");
                _logger.LogInformation("[Guidance] Lateral move {Side}: pass {From} -> {To}", side, PassName(from), PassName(to));
            }
            // The nudge stays: a lateral move is a pass, not a reset (AgOpenGPS BuildManualYouLateral).
            _trackGuidanceState = null;

            // #408. If a u-turn is plotted but not yet executing, drop it
            // so the state machine re-arms for the new pass direction on
            // the next tick. Without this the tractor enters the already-
            // armed arc and lands on the *old* NextTrack (the original
            // exit pass) instead of replanning for the just-snapped pass.
            // Mirrors the direction-override re-arm in YouTurnStateMachine.
            uTurn.DiscardPlanned();
        }
        else if (intents.GuidanceSnap.HasValue)
        {
            TellPassNotice("Finish the U-turn first: the line does not move a pass during a turn");
            _logger.LogInformation("[Guidance] Lateral move {Side} ignored: a U-turn is being driven",
                intents.GuidanceSnap.Value ? "left" : "right");
        }
        // Phase D D5. Nudge accumulates (multiple clicks between drains sum).
        // Heading-same-way flips the sign so "left" always means left from the
        // driver's seat regardless of track direction. Reset wins if both
        // arrive in the same tick. A planned turn was built for the old line, so it is
        // dropped and re-planned (AgOpenGPS RebuildAfterNudge, #1173); like a snap (#50),
        // a turn already being driven is left alone.
        if (intents.GuidanceNudgeMeters != 0)
        {
            double adjusted = _guidanceWorking.IsHeadingSameWay
                ? intents.GuidanceNudgeMeters
                : -intents.GuidanceNudgeMeters;
            double was = _guidanceWorking.NudgeOffset;
            _guidanceWorking.NudgeOffset += adjusted;
            _trackGuidanceState = null;
            if (!uTurn.IsExecuting) uTurn.DiscardPlanned();
            TellNudge(intents.GuidanceNudgeMeters, was, _guidanceWorking.NudgeOffset);
        }
        if (intents.GuidanceResetNudge)
        {
            double was = _guidanceWorking.NudgeOffset;
            _guidanceWorking.NudgeOffset = 0;
            _trackGuidanceState = null;
            if (!uTurn.IsExecuting) uTurn.DiscardPlanned();
            TellPassNotice(!NudgeShown(was)
                ? "Nudge reset: the line was not nudged"
                : $"Nudge reset: the line is back on its passes (it was {NudgeText(was)})");
            _logger.LogInformation("[Guidance] Nudge reset: {Was} -> 0 m (+ right of A to B), pass {Pass}",
                Metres(was), PassName(_guidanceWorking.HowManyPathsAway));
        }
    }

    /// <summary>
    /// This fix's guidance, in its three parts and their order: the line shown, the steering (the
    /// contour, a recorded path, a U-turn or the track), and in free drive the nearest pass. Before
    /// the headland and the PGNs; after the U-turn's tick and the AutoSteer rules.
    /// </summary>
    public void Run(Position pos, Models.Track.Track? track, bool hasTrack, bool noPassOffset,
        double driftedEasting, double driftedNorthing, double headingRad, bool isReverse, double roll, int cycleCounter,
        ref int passNumber, double nudgeOffset,
        bool contourOn, ContourSteer? contourSteer, Models.Track.Track? contourDisplay, PathPlanning.RecordedRouteGuide? recordedPath,
        ref bool autoSteerEngaged, ref bool autoSteerDisengaged, ref string? disengageReason, bool youTurnEnabled,
        bool isYouTurnTriggered, bool isInYouTurn, List<Vec3>? youTurnPath,
        // Fork only: the field (Go around bends, passes outside a hard fence, the end of a closed
        // pass that fits), and the ways onto the line the cycle planned (to the start of the pass,
        // an S beside a hard fence), followed here and dropped at their end.
        Boundary? boundary, ref List<Vec3>? lineEntryPath, ref List<Vec3>? sideStepPath,
        UTurnStep uTurn, in YouTurnStateMachine.TickContext tickCtx, ref YouTurnEffects? youTurnTickEffects,
        out double steerAngle, out double crossTrackError, out double goalE, out double goalN,
        out bool hasGuidance, out bool hasGoal, out bool youTurnCompleted, out string? statusMessage,
        out Models.Track.Track? displayTrack, out Models.Track.Track? baseTrack,
        out IReadOnlyList<IReadOnlyList<Vec3>>? guideLines, out IReadOnlyList<Vec3>? toolPass, out int? shownLandingPass,
        out int diagPathAnchorA, out int diagPathAnchorB, out int diagTurnPathCount, out bool diagAntiTangentGuardFired)
    {
        // ── (6) Guidance calculation ────────────────────────────────────
        // A tuning run's gains for this cycle, taken once (see _cycleGains).
        _cycleGains = _gainsOverride;
        steerAngle = 0;
        crossTrackError = 0;
        goalE = 0; goalN = 0;
        hasGuidance = false;
        _xteToPass = false;
        bool hasDisplaySteer = false; // AutoSteer off: the steer angle the line would ask for (fork only)
        hasGoal = false;
        youTurnCompleted = false;
        statusMessage = null;
        displayTrack = null;
        baseTrack = null;
        guideLines = null;
        _tramPasses = null;
        (double Width, double Shift, bool Extend, int Count)? guideArgs = null;
        toolPass = null;
        (double Width, bool Extend)? toolPassArgs = null;
        double tramShift = 0; // the tool's shift the tram passes were drawn with, for the pass nearest (fork only)
        shownLandingPass = null; // the pass a U-turn being driven lands on, while it is the one shown

        // Always compute the display track when we have a track (for map visualization)
        if (hasTrack)
        {
            if (track!.IsRow)
            {
                // A single row (SureTrack): no pass beside it, no nudge.
                passNumber = 0;
                nudgeOffset = 0;
                _guidanceWorking.HowManyPathsAway = 0;
                _guidanceWorking.NudgeOffset = 0;
            }
            var config2 = _configStore;
            // Which way along the track we drive decides which side of the pass the tractor
            // steers with a tool offset (#446), so it is known before any line is placed. Held
            // through a U-turn: the turn was planned for the old direction, and the next cycle
            // after it completes takes the new one.
            // Held on the way to the start of the pass too: it was planned for the way the pass is
            // driven from there, and the tractor crosses the headland on it.
            if (!isInYouTurn && lineEntryPath == null)
                _guidanceWorking.IsHeadingSameWay = IsHeadingSameWayOn(track!, driftedEasting, driftedNorthing, headingRad);
            double toolShift = Models.Track.PassGeometry.ToolShift(config2.Tool.Offset, _guidanceWorking.IsHeadingSameWay);
            double widthMinusOverlap = config2.ActualToolWidth - config2.Tool.Overlap;
            // While a U-turn is driven, the pass shown is the one it lands on, as AgOpenGPS, which
            // moves to the next pass when the turn starts (CYouTurn.YouTurnTrigger): the line, the
            // tool's band, the guidelines and the pass label. The pass worked (HowManyPathsAway)
            // moves on when the turn completes, so a turn backed out of keeps its pass (#588).
            // The landing pass is driven the other way: its tool shift has the other sign (#446).
            int shownPass = passNumber;
            double shownShift = toolShift;
            if (isInYouTurn && uTurn.TurnTargetPass() is { } landing)
            {
                shownPass = landing;
                shownShift = -toolShift;
                shownLandingPass = landing;
            }
            double distAway = Models.Track.PassGeometry.Offset(track, shownPass, widthMinusOverlap, nudgeOffset, shownShift);

            // Curve tracks: extend the displayed (magenta) line straight to the U-turn so
            // there's no visible gap between the guidance line and the turn (the line the
            // tractor follows, CalculateTrackGuidance, is extended the same way). No-op for
            // closed loops.
            bool extendDisp = track!.Points.Count > 2 && !track.IsClosed && !track.IsRow;

            if (Math.Abs(distAway) < 0.01)
            {
                if (extendDisp)
                {
                    // Pass 0: extended curve IS the reference line — leave baseTrack null so
                    // it isn't drawn twice at the same position.
                    displayTrack = new Models.Track.Track
                    {
                        Name = $"{track.Name} (path {shownPass})",
                        Points = CurveProcessing.ExtendCurveEnds(track.Points),
                        Type = track.Type, IsVisible = true, IsActive = true, IsClosed = track.IsClosed
                    };
                }
                else
                {
                    displayTrack = track;
                }
            }
            else
            {
                // A pass the offset removed altogether has no points: nothing is drawn (#694).
                var pass = _offsetPasses.Get(track, distAway, _configStore.Guidance.UTurnRadius);
                var offsetPoints = extendDisp ? CurveProcessing.ExtendPass(pass) : new List<Vec3>(pass.Points);
                displayTrack = new Models.Track.Track
                {
                    Name = $"{track.Name} (path {shownPass})",
                    Points = offsetPoints,
                    Type = track.Type,
                    IsVisible = true,
                    IsActive = true
                };
                // A closed track's pass is shown only where it fits (CurveProcessing.PassUnfit).
                if (track.IsClosed)
                    displayTrack = FitPieceShown(track, distAway, displayTrack, driftedEasting, driftedNorthing);
                baseTrack = track;
            }

            // The line shown is the line steered: bent round the Go around obstacles. A lap shown
            // whole is bent as the lap steered; the piece of one that fits, as an open line.
            var lapShown = LapShown(track, distAway, displayTrack);
            if (GoRoundLine(track, distAway, displayTrack.Points, boundary, lapShown) is { } bentShown)
            {
                displayTrack = BendTrack(bentShown, displayTrack.Name, track, lapShown == Track.GoAroundPasses.Lap.Whole);
                baseTrack = track;
            }

            toolPassArgs = (widthMinusOverlap, extendDisp);
            toolPass = ToolPass(track, shownPass, widthMinusOverlap, nudgeOffset, extendDisp, driftedEasting, driftedNorthing);

            if (config2.Display.ExtraGuidelines)
            {
                guideArgs = (widthMinusOverlap, toolShift, extendDisp, config2.Display.ExtraGuidelinesCount);
                guideLines = GuideLines(track, shownPass, widthMinusOverlap, nudgeOffset, toolShift, extendDisp,
                    config2.Display.ExtraGuidelinesCount, uTurn.TurnTargetPass());
            }
            tramShift = toolShift;
            _tramPasses = TramPasses(track, shownPass, widthMinusOverlap, nudgeOffset, toolShift, extendDisp, uTurn.TurnTargetPass());
        }

        diagPathAnchorA = 0;
        diagPathAnchorB = 0;
        diagTurnPathCount = 0;
        diagAntiTangentGuardFired = false;

        if (contourOn)
        {
            // Contour replaces the track: its line is the one shown and followed.
            displayTrack = contourDisplay;
            baseTrack = null;
            if (IsPassiveSteerEnabled && autoSteerEngaged)
            {
                var cOutcome = _passiveImplementSteerService!.SolveContourGuidance(contourDisplay?.Points, -1, -1, contourLineSameWay: null, isReverse: isReverse);
                crossTrackError = cOutcome.WorkingPointCrossTrackM;
                hasGoal = false;
                if (cOutcome.ShouldDisengage)
                {
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = cOutcome.DisengageReason;
                    _audioService.Play(SoundEffect.UTurnTooClose);
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
                else if (cOutcome.HasGuidance)
                {
                    steerAngle = cOutcome.SteerAngleDeg;
                    hasGuidance = true;
                    statusMessage = cOutcome.StatusMessage;
                    Volatile.Write(ref _simulatorSteerAngle, steerAngle);
                    _autoSteerService.UpdateGuidanceResults(steerAngle, crossTrackError);
                }
            }
            else if (IsPassiveSteerEnabled && !autoSteerEngaged)
            {
                if (_passiveImplementSteerService!.UpdateContourFreeDrivePreview(contourDisplay?.Points, -1, -1, null, out double wpContourXte))
                    crossTrackError = wpContourXte;
            }
            else if (contourSteer is { } cs)
            {
                crossTrackError = cs.CrossTrackError;
                goalE = cs.GoalPoint.Easting;
                goalN = cs.GoalPoint.Northing;
                hasGoal = !_configStore.Guidance.IsStanley;
                if (autoSteerEngaged)
                {
                    steerAngle = cs.SteerAngle;
                    // the implement held on the contour pass, as on a line
                    if (contourDisplay is { Points.Count: >= 2 } cline)
                        SteerForImplement(cline.Points,
                            IsHeadingSameWayOn(cline, driftedEasting, driftedNorthing, headingRad), isReverse, ref steerAngle);
                    hasGuidance = true;
                    Volatile.Write(ref _simulatorSteerAngle, steerAngle);
                    _autoSteerService.UpdateGuidanceResults(steerAngle, crossTrackError);
                }
            }
        }
        else if (recordedPath != null)
        {
            if (IsPassiveSteerEnabled && autoSteerEngaged)
            {
                var rpOutcome = _passiveImplementSteerService!.SolveRecordedPathGuidance(recordedPath, isReverse);
                crossTrackError = rpOutcome.WorkingPointCrossTrackM;
                hasGoal = false;
                if (rpOutcome.ShouldDisengage)
                {
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = rpOutcome.DisengageReason;
                    _audioService.Play(SoundEffect.UTurnTooClose);
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
                else if (rpOutcome.HasGuidance)
                {
                    steerAngle = rpOutcome.SteerAngleDeg;
                    hasGuidance = true;
                    statusMessage = rpOutcome.StatusMessage;
                    Volatile.Write(ref _simulatorSteerAngle, steerAngle);
                    _autoSteerService.UpdateGuidanceResults(steerAngle, crossTrackError);
                }
            }
            else if (IsPassiveSteerEnabled && !autoSteerEngaged)
            {
                if (_passiveImplementSteerService!.UpdateRecordedPathFreeDrivePreview(recordedPath, out double wpRpXte))
                    crossTrackError = wpRpXte;
            }
            else
            {
                // A recorded route playing replaces the track, as contour does: AutoSteer steers
                // along it (AgOpenGPS steers the module along it; here the operator engages AutoSteer).
                var cfgRp = _configStore.Vehicle;
                if (recordedPath.Follow(driftedEasting, driftedNorthing, headingRad, cfgRp.Wheelbase, cfgRp.MaxSteerAngle) is { } rp)
                {
                    crossTrackError = rp.CrossTrackError;
                    goalE = rp.GoalE;
                    goalN = rp.GoalN;
                    hasGoal = !_configStore.Guidance.IsStanley;
                    if (autoSteerEngaged)
                    {
                        steerAngle = rp.SteerAngleDegrees;
                        // the implement on the recorded path, as on a line; the way to it is the tractor's
                        if (recordedPath.OnApproach) ImplementSteer?.DrivenByTheApp(steerAngle);
                        else SteerForImplement(recordedPath.CurrentPath, sameWay: true, isReverse, ref steerAngle);
                        hasGuidance = true;
                        Volatile.Write(ref _simulatorSteerAngle, steerAngle);
                        _autoSteerService.UpdateGuidanceResults(steerAngle, crossTrackError);
                    }
                }
                else if (autoSteerEngaged)
                {
                    // The end of the route: nothing left ahead to steer to. AutoSteer off with the
                    // reason, as past the end of an open curve (AgOpenGPS stops playback there).
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = GpsPipelineService.RecordedPathEndReason;
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
            }
        }
        else if (autoSteerEngaged && hasTrack)
        {
            // steered for the implement, the line takes over as soon as the tractor is on the way's last straight: that
            // is the pass itself, and the implement is brought onto it before the crop
            if (lineEntryPath != null && SteersForImplement(isReverse)
                && OnLastStraight(lineEntryPath, driftedEasting, driftedNorthing, headingRad))
                lineEntryPath = null;
            if (lineEntryPath != null && FollowWay(ref lineEntryPath, pos with { Easting = driftedEasting, Northing = driftedNorthing },
                    isReverse, out var entrySteer))
            {
                // On the way to the start of the pass (fork only); the line takes over at its end.
                steerAngle = entrySteer.steerAngle;
                ImplementSteer?.DrivenByTheApp(steerAngle);
                crossTrackError = entrySteer.xte;
                goalE = entrySteer.goalE;
                goalN = entrySteer.goalN;
                hasGuidance = true;
            }
            else if (sideStepPath != null && FollowWay(ref sideStepPath, pos with { Easting = driftedEasting, Northing = driftedNorthing },
                    isReverse, out var stepSteer))
            {
                // On the S onto a line beside a hard fence (fork only); the line takes over at its end.
                steerAngle = stepSteer.steerAngle;
                // planned for the implement already (its ends kept inside the fence); the pass after it is steered for it
                ImplementSteer?.DrivenByTheApp(steerAngle);
                crossTrackError = stepSteer.xte;
                goalE = stepSteer.goalE;
                goalN = stepSteer.goalN;
                hasGuidance = true;
            }
            else if (isYouTurnTriggered && youTurnPath != null && youTurnPath.Count > 0)
            {
                if (IsPassiveSteerEnabled)
                {
                    var turnOutcome = _passiveImplementSteerService!.SolveTurnGuidance(youTurnPath, isReverse, out youTurnCompleted);
                    diagTurnPathCount = youTurnPath.Count;
                    if (turnOutcome.ShouldDisengage)
                    {
                        autoSteerEngaged = false;
                        autoSteerDisengaged = true;
                        disengageReason = turnOutcome.DisengageReason;
                        _audioService.Play(SoundEffect.UTurnTooClose);
                        _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                    }
                    else if (turnOutcome.HasGuidance)
                    {
                        steerAngle = turnOutcome.SteerAngleDeg;
                        crossTrackError = turnOutcome.WorkingPointCrossTrackM;
                        hasGuidance = !youTurnCompleted;
                        statusMessage = turnOutcome.StatusMessage;
                    }
                    if (youTurnCompleted && uTurn.IsExecuting)
                    {
                        var completion = uTurn.CompleteFromGuidance(in tickCtx, _guidanceWorking);
                        if (youTurnTickEffects == null) youTurnTickEffects = completion;
                        else youTurnTickEffects.TurnCompleted |= completion.TurnCompleted;
                    }
                }
                else
                {
                    // YouTurn guidance — steer along turn path
                    // Use drifted local coordinates (not pos which has raw E=0,N=0)
                    var ytPos = pos with { Easting = driftedEasting, Northing = driftedNorthing };
                    var ytResult = CalculateYouTurnGuidance(ytPos, youTurnPath, isReverse, uTurn.PlannerTurning);
                    if (ytResult != null)
                    {
                        steerAngle = ytResult.Value.steerAngle;
                        crossTrackError = ytResult.Value.xte;
                        goalE = ytResult.Value.goalE;
                        goalN = ytResult.Value.goalN;
                        youTurnCompleted = ytResult.Value.turnComplete;
                        hasGuidance = !youTurnCompleted;
                        if (hasGuidance) ImplementSteer?.DrivenByTheApp(steerAngle);
                        if (youTurnCompleted && uTurn.IsExecuting)
                        {
                            // Guidance ran off the end of the path before the state machine's
                            // own checks fired. Complete the turn here (AgOpenGPS does the same
                            // from its U-turn guidance) so the next cycle follows the new pass
                            // instead of sitting in a turn with no steering (#163).
                            var completion = uTurn.CompleteFromGuidance(in tickCtx, _guidanceWorking);
                            if (youTurnTickEffects == null) youTurnTickEffects = completion;
                            else youTurnTickEffects.TurnCompleted |= completion.TurnCompleted;
                        }
                        diagPathAnchorA = ytResult.Value.pointA;
                        diagPathAnchorB = ytResult.Value.pointB;
                        diagTurnPathCount = ytResult.Value.pathPointCount;
                        diagAntiTangentGuardFired = ytResult.Value.antiTangentGuardFired;
                    }
                }
            }
            else if (IsPassiveSteerEnabled)
            {
                _turnFollowed = null;
                bool youTurnArmedWithPath = youTurnEnabled && youTurnPath is { Count: > 0 };
                var implOutcome = _passiveImplementSteerService!.SolveLineGuidance(
                    track!, passNumber, nudgeOffset, _guidanceWorking.IsHeadingSameWay, isReverse, youTurnArmedWithPath);
                if (implOutcome.ShouldDisengage)
                {
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = implOutcome.DisengageReason;
                    _trackGuidanceState = null;
                    _audioService.Play(SoundEffect.UTurnTooClose);
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
                else if (implOutcome.HasGuidance)
                {
                    steerAngle = implOutcome.SteerAngleDeg;
                    crossTrackError = implOutcome.WorkingPointCrossTrackM;
                    _xteToPass = true;
                    hasGuidance = true;
                    statusMessage = implOutcome.StatusMessage;
                }
                else
                {
                    statusMessage = implOutcome.StatusMessage;
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
            }
            else
            {
                // No turn followed: the next one is followed from its start.
                _turnFollowed = null;
                // Normal track guidance
                var guidanceResult = track!.IsRow && isReverse && autoSteerEngaged
                    ? null
                    : CalculateTrackGuidance(
                    pos, track!, passNumber, nudgeOffset, driftedEasting, driftedNorthing, headingRad,
                    isYouTurnTriggered, isReverse, roll, cycleCounter, boundary);
                if (track!.IsRow && isReverse && autoSteerEngaged)
                {
                    // A single row (AutoSteer from SureTrack) is not steered in reverse: AutoSteer off.
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = GpsPipelineService.RowReverseReason;
                    _trackGuidanceState = null;
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
                else if (guidanceResult is { hasLine: false } noLine)
                {
                    // No pass where the tractor is (#694): tell the module there is no line (PGN
                    // 254's no-line distance), as AgOpenGPS does. With AutoSteer on, it goes off
                    // with the alarm: left on, it held the wheels straight with nothing said, and
                    // the fence guard, which needs a line, never fired (the beta robot on Couto da
                    // Ribeira: an AB line from AgOpenGPS with no passes, the tractor driven
                    // straight through the hard fence, 24 times). Fork only.
                    statusMessage = noLine.statusMessage;
                    if (autoSteerEngaged)
                    {
                        autoSteerEngaged = false;
                        autoSteerDisengaged = true;
                        disengageReason = GpsPipelineService.NoLineReason;
                        // As SetAutoSteerEngaged(false): the next engage searches the line afresh
                        // (a setting that gives the pass a line again keeps the pass and nudge).
                        // The host loop's flag is written by the cycle after Run.
                        _trackGuidanceState = null;
                        _audioService.Play(SoundEffect.UTurnTooClose);
                    }
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
                else if (guidanceResult is { atEnd: true } && !(youTurnEnabled && youTurnPath is { Count: > 0 }))
                {
                    // Past the end of an open curve, and no U-turn there to take over: AutoSteer
                    // off, as AgOpenGPS ("Guidance Stopped" / "Past end of curve"), rather than
                    // steering on into what the line leaves out (#694).
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = track!.IsRow
                        ? GpsPipelineService.RowEndReason
                        : GpsPipelineService.PastEndOfCurveReason;
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                }
                else if (guidanceResult is { unfitAhead: true })
                {
                    // A closed track's pass that does not fit ahead: AutoSteer off with the alarm
                    // before it, so the operator takes another pass or steers by hand (the host
                    // loop's flag is written by the cycle after Run). Fork only.
                    autoSteerEngaged = false;
                    autoSteerDisengaged = true;
                    disengageReason = GpsPipelineService.PassDoesNotFitReason;
                    _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
                    _audioService.Play(SoundEffect.UTurnTooClose);
                }
                else if (guidanceResult != null)
                {
                    steerAngle = guidanceResult.Value.steerAngle;
                    crossTrackError = guidanceResult.Value.xte;
                    _xteToPass = true;
                    goalE = guidanceResult.Value.goalE;
                    goalN = guidanceResult.Value.goalN;
                    hasGuidance = true;
                    statusMessage = guidanceResult.Value.statusMessage;
                }
            }

            if (hasGuidance)
            {
                Volatile.Write(ref _simulatorSteerAngle, steerAngle);
                _autoSteerService.UpdateGuidanceResults(steerAngle, crossTrackError);
                _lastCrossTrackError = crossTrackError;
            }

            // An automatic U-turn planned ahead and the tractor too fast to drive it well: the speed
            // to slow down to, with a sound (only a warning: nothing steers or slows). A manual turn
            // starts at once. Not once this cycle took AutoSteer off (no line, a pass that does not fit).
            // Fork only; switched off on the Fork Extras page, as official.
            if (autoSteerEngaged && youTurnEnabled && !isYouTurnTriggered && youTurnPath is { Count: > 2 } && !isReverse
                && _configStore.ForkExtras.IsOn(Models.ForkExtra.UTurnSlowDownWarning))
                CheckUTurnSpeed(track!, passNumber, youTurnPath, Math.Abs(pos.Speed) * 3.6, driftedEasting, driftedNorthing, headingRad,
                    plannerTurn: uTurn.Planner != null);
            else
                _uTurnSpeed.Reset();
            // Stanley and Passive Implement MPC have no single Pure Pursuit look-ahead target (#99).
            hasGoal = hasGuidance && !LineStanley && !IsPassiveSteerEnabled;
        }
        else if (autoSteerEngaged && !hasTrack && IsPassiveSteerEnabled)
        {
            if (_passiveImplementSteerService!.TryCheckEngagedSafetyFault(out string implFault))
            {
                autoSteerEngaged = false;
                autoSteerDisengaged = true;
                disengageReason = implFault;
                _audioService.Play(SoundEffect.UTurnTooClose);
                _autoSteerService.UpdateGuidanceResults(0, NoLineDistance);
            }
        }
        if (!contourOn && recordedPath == null && !autoSteerEngaged && hasTrack && !noPassOffset)
        {
            // Display-only: auto-detect nearest pass and update visualization.
            // Phase D D3: write the detected pass directly into the cycle's
            // working state. Previously this was emitted as
            // GpsCycleResult.NearestPassNumber and the UI thread wrote it back
            // through SyncGuidanceStateToPipeline — two writers fighting each
            // other and causing a per-cycle oscillation (see commit 57920e0).
            // One writer now — the cycle.
            //
            // #261: match AgOpen — project a *lookahead* point (pivot + heading * lookDist)
            // onto the reference line instead of the raw pivot. Produces the "track jumps
            // ahead of the tractor" behavior operators expect in free-drive.
            double lookDist = Math.Max(
                _configStore.ActualToolWidth * 0.5,
                pos.Speed * _configStore.AutoSteer.NextGuidanceTime); // AgOpenGPS guidanceLookAheadTime (#110)
            double hRad = pos.Heading * Math.PI / 180.0;
            double lookE = driftedEasting + Math.Sin(hRad) * lookDist;
            double lookN = driftedNorthing + Math.Cos(hRad) * lookDist;
            var (nearestPass, nearestDisplayTrack, displayXte, onReference) = UpdateDisplayTrack(
                pos, track!, passNumber, nudgeOffset,
                driftedEasting, driftedNorthing,
                lookE, lookN, boundary);
            // The light bar shows the distance to the line in free-drive too, as AgOpenGPS
            // does (it computes the line's distance whether or not AutoSteer is on).
            crossTrackError = displayXte;
            _xteToPass = true;
            if (nearestDisplayTrack != null)
            {
                displayTrack = nearestDisplayTrack;
                // Explicitly clear baseTrack when returning to pass 0 — otherwise a
                // stale baseTrack set by the earlier block (when incoming passNumber
                // was non-zero) stays pointing at the reference track, and the UI
                // renders baseTrack + displayTrack at the same position (overlap).
                baseTrack = onReference ? null : track;
                // The guidelines go either side of the pass shown.
                if (guideArgs is { } ga)
                    guideLines = GuideLines(track!, nearestPass, ga.Width, nudgeOffset, ga.Shift, ga.Extend, ga.Count, uTurn.TurnTargetPass());
                if (toolPassArgs is { } tp)
                    _tramPasses = TramPasses(track!, nearestPass, tp.Width, nudgeOffset, tramShift, tp.Extend, uTurn.TurnTargetPass());
                if (toolPassArgs is { } ta)
                    toolPass = ToolPass(track!, nearestPass, ta.Width, nudgeOffset, ta.Extend, driftedEasting, driftedNorthing);

                if (IsPassiveSteerEnabled)
                {
                    if (_passiveImplementSteerService!.UpdateFreeDrivePreview(
                        track!, nearestPass, nudgeOffset, out double wpFreeXte))
                    {
                        crossTrackError = wpFreeXte;
                    }
                }
                else
                {
                    // #95: show where Pure Pursuit would aim if engaged now, so the operator
                    // can see the target (field vs. ditch) before engaging. The steer angle it
                    // would command feeds the steer bar, as AgOpenGPS computes it whether or not
                    // AutoSteer is on (#479); nothing steers from it here.
                    var display = CalculateDisplayGuidance(
                        pos, nearestDisplayTrack, driftedEasting, driftedNorthing, headingRad);
                    if (display is { } dg)
                    {
                        steerAngle = dg.SteerAngle;
                        hasDisplaySteer = true;
                        if (dg.Goal is { } goal)
                        {
                            goalE = goal.Easting;
                            goalN = goal.Northing;
                            hasGoal = true;
                        }
                    }
                }
            }
            _guidanceWorking.HowManyPathsAway = nearestPass;
            passNumber = nearestPass;
        }
        else if (!contourOn && recordedPath == null && !autoSteerEngaged && noPassOffset && hasTrack
            && displayTrack is { Points.Count: >= 2 })
        {
            // A line with no passes beside it (a SureTrack row or pass, a boundary-follow line): the light bar shows
            // the distance to it with AutoSteer off too, as to any other line (fork only). No pass is picked.
            double xte = CalculatePerpendicularDistance(displayTrack, driftedEasting, driftedNorthing);
            if (!_guidanceWorking.IsHeadingSameWay) xte = -xte;
            crossTrackError = xte;
            _xteToPass = true;
            _lastLineXte = xte;
            _lastLineHeadingOffDeg = double.NaN;
            _autoSteerService.UpdateGuidanceResults(0, xte);
            if (IsPassiveSteerEnabled && _passiveImplementSteerService!.UpdateFreeDrivePreview(
                track!, passNumber, nudgeOffset, out double wpFreeXte))
            {
                crossTrackError = wpFreeXte;
            }
        }

        // Phase D D2: write cycle-local guidance outputs into _guidanceWorking
        // so BuildGuidanceSnapshot can read them uniformly. D3 will make the
        // working state the authoritative source (today the flat GpsCycleResult
        // fields are still populated from locals and consumed by ApplyResults).
        _guidanceWorking.SteerAngle = steerAngle;
        _lastLineSteerAngle = hasGuidance || hasDisplaySteer ? steerAngle : null;
        _guidanceWorking.CrossTrackError = crossTrackError;
        _guidanceWorking.GoalPoint = new Vec2(goalE, goalN);
        _guidanceWorking.HasGoalPoint = hasGoal;

    }

    /// <summary>The guidance for the cycle's snapshot: the working state with the pass label, and this fix's lines.</summary>
    public GuidanceSnapshot Snapshot(int? shownLandingPass, Models.Track.Track? displayTrack, Models.Track.Track? baseTrack,
        bool hasGuidance, int diagPathAnchorA, int diagPathAnchorB, int diagTurnPathCount, bool diagAntiTangentGuardFired,
        IReadOnlyList<IReadOnlyList<Vec3>>? guideLines, IReadOnlyList<Vec3>? toolPass) =>
        BuildGuidanceSnapshot(
            WithLineLabel(_guidanceWorking, shownLandingPass), displayTrack, baseTrack, hasGuidance,
            diagPathAnchorA, diagPathAnchorB, diagTurnPathCount, diagAntiTangentGuardFired)
            with { GuideLines = guideLines, ToolPass = toolPass, XteToPass = _xteToPass, TramPasses = _tramPasses };

    // This cycle's cross-track error is to the pass (GuidanceSnapshot.XteToPass); set by Run, read by Snapshot.
    private bool _xteToPass;

    // The pass label, as AgOpenGPS's DrawTrackInfo: an arrow for the way you drive (up = A→B, its
    // font's '{'; down = B→A, its '}') and the pass counted from the reference line, which is the
    // edge between passes: pass 0 is 1R, pass −1 is 1L. The map adds the nudge in its own units.
    // The label names the pass shown: during a U-turn the pass it lands on, driven the other way.
    private static GuidanceWorkingState WithLineLabel(GuidanceWorkingState g, int? landingPass = null)
    {
        int pass = landingPass ?? g.HowManyPathsAway;
        bool sameWay = landingPass.HasValue ? !g.IsHeadingSameWay : g.IsHeadingSameWay;
        g.CurrentLineLabel = (sameWay ? "↑" : "↓") + PassName(pass);
        return g;
    }

    /// <summary>The pass as its label names it: pass 0 is 1R, pass −1 is 1L.</summary>
    internal static string PassName(int pass) => pass >= 0 ? $"{pass + 1}R" : $"{-pass}L";

    private static GuidanceSnapshot BuildGuidanceSnapshot(
        GuidanceWorkingState src,
        Models.Track.Track? displayTrack,
        Models.Track.Track? baseTrack,
        bool hasGuidance,
        int pathAnchorA,
        int pathAnchorB,
        int turnPathPointCount,
        bool antiTangentGuardFired) => new()
    {
        // GuidanceState-mirrored fields (all populated from the cycle's
        // working state — Phase D D2 writes them there at end-of-branch).
        ActiveTrack = src.ActiveTrack,
        IsGuidanceActive = src.IsGuidanceActive,
        CrossTrackError = src.CrossTrackError,
        HeadingError = src.HeadingError,
        SteerAngle = src.SteerAngle,
        SteerAngleRaw = src.SteerAngleRaw,
        DistanceOffRaw = src.DistanceOffRaw,
        PpIntegral = src.PpIntegral,
        PpPivotDistanceError = src.PpPivotDistanceError,
        PpPivotDistanceErrorLast = src.PpPivotDistanceErrorLast,
        PpCounter = src.PpCounter,
        GoalPoint = src.GoalPoint,
        HasGoalPoint = src.HasGoalPoint,
        RadiusPoint = src.RadiusPoint,
        PurePursuitRadius = src.PurePursuitRadius,
        IsHeadingSameWay = src.IsHeadingSameWay,
        IsReverse = src.IsReverse,
        HowManyPathsAway = src.HowManyPathsAway,
        NudgeOffset = src.NudgeOffset,
        CurrentLineLabel = src.CurrentLineLabel,
        IsContourMode = src.IsContourMode,

        // Cycle-only fields (not mirrored on GuidanceState) — passed in
        // from ProcessCycle's local computations.
        HasGuidance = hasGuidance,
        DisplayTrack = displayTrack,
        BaseTrack = baseTrack,
        PathAnchorA = pathAnchorA,
        PathAnchorB = pathAnchorB,
        TurnPathPointCount = turnPathPointCount,
        AntiTangentGuardFired = antiTangentGuardFired,
    };

    // ══════════════════════════════════════════════════════════════════════
    // Guidance helpers (run on background thread, no Avalonia types)
    // ══════════════════════════════════════════════════════════════════════

    // The cross-track error that tells the steer module there is no line (TrackGuidanceService's,
    // AgOpenGPS's 32000; PgnBuilder sends it as such).
    private const double NoLineDistance = 32000;

    /// <summary>
    /// The line AutoSteer steers on the pass it is on now, when that is not the plain pass (bent
    /// round Go around obstacles, moved for a front implement): last cycle's, and only when it was
    /// made for this track, its points and this pass (the nudge and the implement's side shift
    /// with it). Null otherwise, and the guards walk the pass. A bend kept for another pass let the
    /// outside-fence guard walk a line the tractor was no longer on. Fork only.
    /// </summary>
    public List<Vec3>? SteeredLineNow(Models.Track.Track? track, ConfigurationStore config)
    {
        var last = _lastSteered;
        if (track == null || last.Points == null || !ReferenceEquals(track, last.Track)
            || !ReferenceEquals(track.Points, last.TrackPoints))
            return null;
        double distAway = Models.Track.PassGeometry.Offset(track, _guidanceWorking.HowManyPathsAway,
            config.ActualToolWidth - config.Tool.Overlap, _guidanceWorking.NudgeOffset,
            Models.Track.PassGeometry.ToolShift(config.Tool.Offset, _guidanceWorking.IsHeadingSameWay));
        return Math.Abs(distAway - last.DistAway) < 1e-6 ? last.Points : null;
    }

    /// <summary>
    /// The lap of a closed track AutoSteer is on: <see cref="SteeredLineNow"/>, or the plain lap when that is what is
    /// steered. Null with no lap there. The kept pass, nothing allocated once it is made. Fork only.
    /// </summary>
    public List<Vec3>? LapNow(Models.Track.Track track, ConfigurationStore config)
    {
        if (SteeredLineNow(track, config) is { } steered) return steered;
        double distAway = Models.Track.PassGeometry.Offset(track, _guidanceWorking.HowManyPathsAway,
            config.ActualToolWidth - config.Tool.Overlap, _guidanceWorking.NudgeOffset,
            Models.Track.PassGeometry.ToolShift(config.Tool.Offset, _guidanceWorking.IsHeadingSameWay));
        var made = Math.Abs(distAway) < 0.01 ? CurveProcessing.ReferencePass(track.Points, track.IsClosed)
            : _offsetPasses.Get(track, distAway, config.Guidance.UTurnRadius);
        return made.Points.Count > 2 ? made.Points : null;
    }

    // The line a front-mounted implement's pivot steers (FrontToolLine), for the pass, bend and
    // implement it was made for. Cycle-owned. Fork only.
    private (Models.Track.Track? Track, List<Vec3>? TrackPoints, double DistAway, List<Vec3>? Bent, int Count,
        bool Closed, double Reach, double MinRadius, double PassRadius, bool Forward) _frontLineKey;
    private List<Vec3>? _frontLine;

    /// <summary>A front implement's line is followed by <see cref="Track.FrontToolFollower"/> near it
    /// (true, the default); false leaves it to Pure Pursuit, as before, for tests that compare the two.
    /// Fork only.</summary>
    public bool FrontToolFollowerEnabled { get; set; } = true;

    /// <summary>Steering the tractor so a trailed or mounted implement with its own GPS stays on the line (passive
    /// implement steering, phase 8): given the line steered, it answers the wheels' angle. Null: not in this app.
    /// Not with Stanley, reversing or in a U-turn: the line's own guidance then. Fork only.</summary>
    public IImplementLineSteering? ImplementSteer { get; set; }

    private List<Vec3>? FrontToolSteered(Models.Track.Track track, double distAway, List<Vec3>? bent,
        Models.Track.Track steered, bool forward)
    {
        var config = _configStore;
        // The working point ahead of the rear axle: the vehicle's front hitch plus the tool's distance from it (#547).
        double reach = Math.Abs(Models.Tool.RigGeometry.AttachX(config.Vehicle, config.Tool));
        double minRadius = config.Vehicle.MinTurningRadius;
        double passRadius = config.Guidance.UTurnRadius; // the passes' bends are opened to it
        // An open pass's line depends on the way it is driven (FrontToolLine.TowedShifts), and so
        // does a lap bent round Go around obstacles, moved by the pull as a loop (fork only).
        bool towedLap = steered.IsClosed && bent != null;
        if (steered.IsClosed && !towedLap) forward = true;
        var key = (track, track.Points, distAway, bent, steered.Points.Count, steered.IsClosed, reach, minRadius, passRadius, forward);
        if (!ReferenceEquals(key.track, _frontLineKey.Track) || !ReferenceEquals(key.Points, _frontLineKey.TrackPoints)
            || key.distAway != _frontLineKey.DistAway || !ReferenceEquals(bent, _frontLineKey.Bent)
            || key.Count != _frontLineKey.Count || key.IsClosed != _frontLineKey.Closed
            || reach != _frontLineKey.Reach || minRadius != _frontLineKey.MinRadius
            || passRadius != _frontLineKey.PassRadius || forward != _frontLineKey.Forward)
        {
            // The line first, then the key with it: a line that failed is not taken for this pass's.
            var line = Track.FrontToolLine.Steered(steered.Points, steered.IsClosed, reach, minRadius, forward, towedLap);
            _frontLine = line;
            _frontLineKey = key;
        }
        return _frontLine;
    }


    private (double steerAngle, double xte, double goalE, double goalN, string? statusMessage, bool hasLine, bool atEnd, bool unfitAhead)?
        CalculateTrackGuidance(
            Position currentPosition, Models.Track.Track track, int passNumber, double nudgeOffset,
            double driftedEasting, double driftedNorthing, double headingRad,
            bool isYouTurnTriggered, bool isReverse, double roll, int cycleCounter, Boundary? boundary)
    {
        var config = _configStore;

        double speedKmh = currentPosition.Speed * 3.6;
        double lookAhead = GoalLookAhead(speedKmh);

        // Steer axle position
        double steerE = driftedEasting + Math.Sin(headingRad) * config.Vehicle.Wheelbase;
        double steerN = driftedNorthing + Math.Cos(headingRad) * config.Vehicle.Wheelbase;

        // Calculate parallel offset: the line that puts the tool on the pass (#446)
        bool isHeadingSameWay = _guidanceWorking.IsHeadingSameWay;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        double distAway = Models.Track.PassGeometry.Offset(track, passNumber, widthMinusOverlap, nudgeOffset,
            Models.Track.PassGeometry.ToolShift(config.Tool.Offset, isHeadingSameWay));

        if (cycleCounter % 50 == 0)
        {
            Console.WriteLine($"[Guidance] pass={passNumber} distAway={distAway:F1} pivot=({driftedEasting:F1},{driftedNorthing:F1}) h={headingRad*180/Math.PI:F1}");
        }

        Models.Track.Track currentTrack;
        string? statusMessage = null;

        // Curve tracks are extended along their (smoothed) end tangents so the STEERING
        // line is the SAME extended curve the U-turn is built from. Otherwise the offset
        // guidance line stops at the recorded curve's end and the tractor approaches at the
        // curve's local heading, while the U-turn entry leg sits on the straight tangent
        // extension — a heading step at the algorithm handoff (the entry "hunt"). Extending
        // the steering line lets the tractor commit to the extension direction during the
        // (smooth) approach instead. No-op for closed loops.
        bool extendCurve = track.Points.Count > 2 && !track.IsClosed && !track.IsRow;

        if (Math.Abs(distAway) < 0.01)
        {
            currentTrack = extendCurve
                ? new Models.Track.Track
                {
                    Name = $"{track.Name} (path {passNumber})",
                    Points = CurveProcessing.ExtendCurveEnds(track.Points),
                    Type = track.Type, IsVisible = true, IsActive = true, IsClosed = track.IsClosed
                }
                : track;
        }
        else
        {
            var cached = _offsetPasses.Get(track, distAway, _configStore.Guidance.UTurnRadius);
            double percentRemoved = cached.PercentRemoved;
            var offsetPoints = extendCurve ? CurveProcessing.ExtendPass(cached) : new List<Vec3>(cached.Points);

            // Warn on tight curves
            if (percentRemoved > 10 && passNumber != _lastWarnedPathsAway)
            {
                if ((DateTime.Now - _lastCurveLimitWarning).TotalSeconds > 10)
                {
                    _lastCurveLimitWarning = DateTime.Now;
                    _lastWarnedPathsAway = passNumber;

                    double minRadius = CurveProcessing.CalculateMinRadiusOfCurvature(track.Points);
                    int maxPasses = CurveProcessing.CalculateMaxInwardPasses(track.Points, widthMinusOverlap);
                    statusMessage = $"Curve too tight! {percentRemoved:F0}% removed. Max ~{maxPasses} inward passes (min radius: {minRadius:F1}m)";
                }
            }

            currentTrack = new Models.Track.Track
            {
                Name = $"{track.Name} (path {passNumber})",
                Points = offsetPoints,
                Type = track.Type,
                IsVisible = true,
                IsActive = true,
                // Preserve closed-loop flag so guidance wraps at the seam rather
                // than treating an offset boundary loop as an open polyline (#422).
                IsClosed = track.IsClosed
            };

            // No pass here: the offset removed all of it (#694). Nothing to steer to, as in
            // AgOpenGPS, whose empty pass sends the module its no-line distance (32000).
            if (offsetPoints.Count < 2)
                return (0, 0, 0, 0, statusMessage, false, false, false);
        }

        // Round the Go around obstacles on this pass, tractor and implement kept out of them. The
        // bend steered is the one the planner and the display use (GoAroundPasses.Current), and
        // it pins the side of each obstacle the tractor is beside. A closed track's lap is bent as
        // a loop and steered as one (fork only).
        var lapPoints = currentTrack.Points; // the pass before the bend: a lap's neck test reads it
        // The pins of obstacles left behind are let go before the bend is asked for: the first bend
        // on another pass is made without them, as the planner's is.
        // Backing up nothing is passed: what trails then is the tractor's front and a front implement.
        double? travelHeading = isReverse ? null : headingRad;
        _goAround.LetGo(track, distAway, driftedEasting, driftedNorthing, travelHeading);
        var bend = GoRoundBend(track, distAway, currentTrack.Points, boundary, report: true, Track.GoAroundPasses.Lap.Whole);
        var bent = bend != null && bend.GoneRound.Count > 0 ? bend.Points : null;
        if (bent != null)
            currentTrack = new Models.Track.Track
            {
                Name = currentTrack.Name, Points = bent, Type = track.Type, IsVisible = true, IsActive = true,
                IsClosed = track.IsClosed
            };
        _goAround.Steered(track, distAway, bend, driftedEasting, driftedNorthing, travelHeading);
        // A line bent or straightened has other points: find the nearest one afresh.
        bool lineChanged = !ReferenceEquals(bent, _lastSteerBend);
        _lastSteerBend = bent;

        // A front-mounted implement runs outside the pivot's line round a bend: the pivot steers
        // inside it, so the implement runs on the pass (FrontToolLine). The same points, moved.
        // Fork only; switched off on the Fork Extras page (only with AutoSteer off), the pivot
        // steers the pass itself and the follower below is not used, as official.
        bool frontMoved = false;
        // Steered for the implement, the line is the implement's own: not moved for a front implement's reach.
        bool forImplement = ImplementSteer is { Wants: true } && !LineStanley && !isReverse && !isYouTurnTriggered;
        if (!forImplement && Models.Tool.RigGeometry.Mount(config.Tool) == Models.Tool.ToolMount.FrontFixed && currentTrack.Points.Count > 2
            && config.ForkExtras.IsOn(Models.ForkExtra.FrontImplementBends)
            && FrontToolSteered(track, distAway, bent, currentTrack, isHeadingSameWay) is { } frontLine)
        {
            currentTrack = new Models.Track.Track
            {
                Name = currentTrack.Name, Points = frontLine, Type = currentTrack.Type,
                IsVisible = true, IsActive = true, IsClosed = currentTrack.IsClosed
            };
            frontMoved = true;
        }
        _lastSteered = (track, track.Points, distAway, bent != null || frontMoved ? currentTrack.Points : null);

        if (cycleCounter % 50 == 0 && currentTrack.Points.Count >= 2)
        {
            var p0 = currentTrack.Points[0];
            var pN = currentTrack.Points[^1];
            Console.WriteLine($"[Guidance] track: ({p0.Easting:F1},{p0.Northing:F1})->({pN.Easting:F1},{pN.Northing:F1})");
        }


        // The way the line is steered this cycle (the cycle's one copy of a tuning run's gains).
        bool lineStanley = LineStanley;
        if (lineStanley != _lastLineStanley && _trackGuidanceState != null)
            _trackGuidanceState.Integral = 0;
        _lastLineStanley = lineStanley;

        // Build guidance input
        var input = new Models.Track.TrackGuidanceInput
        {
            Track = currentTrack,
            PivotPosition = new Vec3(driftedEasting, driftedNorthing, headingRad),
            SteerPosition = new Vec3(steerE, steerN, headingRad),
            UseStanley = lineStanley,
            StanleyHeadingErrorGain = StanleyHeadingGain,
            StanleyDistanceErrorGain = StanleyDistanceGain,
            StanleyIntegralGain = config.Guidance.StanleyIntegralGainAB,
            IsHeadingSameWay = isHeadingSameWay,
            Wheelbase = config.Vehicle.Wheelbase,
            MaxSteerAngle = config.Vehicle.MaxSteerAngle,
            GoalPointDistance = lookAhead,
            // Side-hill compensation (AgOpenGPS gyd.sideHillCompFactor): steer += roll × −factor.
            SideHillCompFactor = config.AutoSteer.SideHillCompensation,
            PurePursuitIntegralGain = config.Guidance.PurePursuitIntegralGain,
            FixHeading = headingRad,
            AvgSpeed = speedKmh,
            IsReverse = isReverse,
            IsAutoSteerOn = true,
            IsYouTurnTriggered = isYouTurnTriggered,
            ImuRoll = roll, // 0 with no roll source → no side-hill term (#110)
            PreviousState = _trackGuidanceState,
            // Re-acquire the nearest segment globally on engage AND whenever the
            // travel direction along the track flips — otherwise a stranded local
            // index can't recover and the vehicle keeps steering off the wrong
            // part of the loop (#422). Steady-state stays local.
            FindGlobalNearest = _trackGuidanceState == null || isHeadingSameWay != _lastHeadingSameWay || lineChanged,
            CurrentLocationIndex = _trackGuidanceState?.CurrentLocationIndex ?? 0
        };
        _lastHeadingSameWay = isHeadingSameWay;

        var output = _trackGuidanceService.CalculateGuidance(input);

        // Steered for the implement: the wheels are the planner's, which follows the implement's measured place and
        // holds it on this line (the line's own Pure Pursuit, with the operator's tuning, drives the planner's model).
        // The cross-track error shown is still the tractor's. No answer this cycle (the tractor still coming onto the
        // line, no fix yet, a line that can't be read): the line's own guidance; for a line that can't be steered the supervisor stops AutoSteer when that lasts.
        bool implementSteered = false;
        if (forImplement && ImplementSteer!.TrySteer(currentTrack.Points, currentTrack.IsClosed, isHeadingSameWay, out double implementDeg))
        {
            output.SteerAngle = Math.Clamp(implementDeg, -config.Vehicle.MaxSteerAngle, config.Vehicle.MaxSteerAngle);
            output.GuidanceLineSteerAngle = (short)(output.SteerAngle * 100);
            implementSteered = true;
        }
        else if (forImplement) ImplementSteer!.DrivenByTheApp(output.SteerAngle);

        // On a front implement's line, near it, Pure Pursuit's early turn into a bend and out of it
        // is swung out by the implement's reach: the wheels follow the line's own bend there instead
        // (FrontToolFollower), blended in from Pure Pursuit as the tractor comes onto the line. Not
        // with Stanley, reversing or in a U-turn. Fork only.
        if (frontMoved && !implementSteered && FrontToolFollowerEnabled && !lineStanley && !isReverse && !isYouTurnTriggered
            && output.State != null
            && Track.FrontToolFollower.Steer(currentTrack.Points, currentTrack.IsClosed, output.CurrentLocationIndex,
                output.State.IsHeadingSameWay, driftedEasting, driftedNorthing, headingRad,
                GoalLookAheadFor(speedKmh, 0), Math.Abs(currentPosition.Speed), config.Vehicle.Wheelbase) is { Weight: > 0 } follow)
        {
            double sideHill = roll != 88888 ? roll * -config.AutoSteer.SideHillCompensation : 0;
            double steer = follow.Weight * (follow.SteerDeg + sideHill) + (1 - follow.Weight) * output.SteerAngle;
            output.SteerAngle = Math.Clamp(steer, -config.Vehicle.MaxSteerAngle, config.Vehicle.MaxSteerAngle);
            output.GuidanceLineSteerAngle = (short)(output.SteerAngle * 100);
        }

        // Store state for next iteration
        _trackGuidanceState = output.State;
        if (_trackGuidanceState != null)
            _trackGuidanceState.CurrentLocationIndex = output.CurrentLocationIndex;

        _lastLineXte = output.CrossTrackError; // from the bent line: the Go around net (5b'') reads it
        _lastLineHeadingOffDeg = Math.Abs(output.HeadingErrorDegrees);

        // A bend round a Go around obstacle a few seconds ahead and the tractor too fast for it: the
        // speed to slow down to, with a sound (only a warning: nothing steers or slows). Pure Pursuit
        // only: the cut is worked out with its look-ahead. Fork only; switched off on the Fork Extras page, as official.
        if (bent != null && bend != null && !isReverse && !lineStanley
            && config.ForkExtras.IsOn(Models.ForkExtra.GoAroundSlowDownWarning))
        {
            var follower = new Track.GoAroundSpeed.Follower(config.Vehicle.Wheelbase, config.Vehicle.MaxSteerAngle,
                LookAheadHold, config.Guidance.GoalPointLookAheadMult, config.Guidance.MinLookAheadDistance,
                config.Guidance.GoalPointAcquireFactor);
            if (_goAroundSpeed.Check(track, distAway, bend, currentTrack.Points, driftedEasting, driftedNorthing, headingRad,
                    speedKmh, follower, _goAround.SafetyMargin) is { } slow)
                AddSlowDown(slow.Notice, "[Go around] " + slow.LogLine);
        }
        else if (bent == null)
            _goAroundSpeed.Reset();

        // A closed track's pass that does not fit ahead (a neck of the field narrower than twice
        // the pass's offset, where the offset joins across it along the fence): AutoSteer goes off
        // 10 m plus 2 s of travel before it, as before a U-turn obstacle with no turn. Only passes
        // with such a stretch get a look, and the stretch is found once per pass. Fork only.
        // A lap bent round Go around obstacles is looked at on the lap as offset, which the marks
        // are for: the bend only moves the line away from the obstacles.
        bool unfitAhead = false;
        if (track.IsClosed && Math.Abs(distAway) >= 0.01
            && PassUnfit(track, distAway) is { } unfit
            && unfit.Length == lapPoints.Count)
        {
            int at = bent == null && output.CurrentLocationIndex >= 0 && output.CurrentLocationIndex < unfit.Length
                ? output.CurrentLocationIndex
                : CurveProcessing.NearestIndex(lapPoints, driftedEasting, driftedNorthing);
            double travel = isReverse ? headingRad + Math.PI : headingRad;
            double reach = GpsPipelineService.ObstacleStopDistance + GpsPipelineService.ObstacleStopSeconds * Math.Abs(currentPosition.Speed);
            unfitAhead = CurveProcessing.UnfitAhead(lapPoints, unfit, at, travel, reach);
        }
        // An implement shifted to one side runs on the pass's centre, the tool offset beside the
        // line steered: across a neck the tractor's line can fit where the implement's does not
        // (shifted away from the fence the laps follow, it is that much nearer the fence across
        // the neck). Where the implement's own line does not fit ahead counts too.
        if (!unfitAhead && track.IsClosed && Math.Abs(config.Tool.Offset) >= 0.01)
        {
            double toolDist = Models.Track.PassGeometry.Offset(track, passNumber, widthMinusOverlap, nudgeOffset);
            if (Math.Abs(toolDist) >= 0.01 && PassUnfit(track, toolDist) is { } toolUnfit)
            {
                var toolPass = _offsetPasses.Get(track, toolDist, config.Guidance.UTurnRadius).Points;
                if (toolUnfit.Length == toolPass.Count)
                {
                    double travel = isReverse ? headingRad + Math.PI : headingRad;
                    double reach = GpsPipelineService.ObstacleStopDistance + GpsPipelineService.ObstacleStopSeconds * Math.Abs(currentPosition.Speed);
                    unfitAhead = CurveProcessing.UnfitAhead(toolPass, toolUnfit,
                        CurveProcessing.NearestIndex(toolPass, driftedEasting, driftedNorthing), travel, reach);
                }
            }
        }

        return (output.SteerAngle, output.CrossTrackError, output.GoalPoint.Easting, output.GoalPoint.Northing,
                statusMessage, true, output.IsAtEndOfTrack, unfitAhead);
    }

    /// <summary>
    /// Pure Pursuit look-ahead distance (m), AgOpenGPS CVehicle.UpdateGoalPointDistance:
    /// speed × 0.05 × mult × H + H, where H is the hold look-ahead on the line
    /// (|XTE| ≤ 0.1 m), hold × acquire factor off it (≥ 0.4 m), blended in between;
    /// at least the min look-ahead (AgOpenGPS 2 m). XTE is last cycle's (#110).
    /// </summary>
    public double GoalLookAhead(double speedKmh) => GoalLookAheadFor(speedKmh, _lastCrossTrackError);

    // tuned: with a line tuning run's look-ahead hold (LookAheadHold); false: the operator's own. Fork only.
    private double GoalLookAheadFor(double speedKmh, double lastXte, bool tuned = true)
        => GoalLookAheadDistance.For(_configStore, speedKmh, lastXte, tuned ? LookAheadHold : null);

    /// <summary>
    /// Display-only guidance for free-drive: the steer angle the steering would command if
    /// engaged right now (the steer bar, #479) and the Pure Pursuit goal point it would chase
    /// (#95), on the pass the display line shows. Stateless — no PreviousState and a fresh
    /// global nearest search — so the integrals and the nearest-segment memory the engaged
    /// path keeps in _trackGuidanceState are untouched. Returns null when the track is
    /// degenerate; Goal is null under Stanley, which has no look-ahead target (#99).
    /// </summary>
    private (double SteerAngle, Vec2? Goal)? CalculateDisplayGuidance(
        Position pos, Models.Track.Track displayTrack,
        double pivotEasting, double pivotNorthing, double headingRad)
    {
        var config = _configStore;
        bool stanley = config.Guidance.IsStanley;
        double speedKmh = pos.Speed * 3.6;
        var output = _trackGuidanceService.CalculateGuidance(new Models.Track.TrackGuidanceInput
        {
            Track = displayTrack,
            PivotPosition = new Vec3(pivotEasting, pivotNorthing, headingRad),
            SteerPosition = new Vec3(
                pivotEasting + Math.Sin(headingRad) * config.Vehicle.Wheelbase,
                pivotNorthing + Math.Cos(headingRad) * config.Vehicle.Wheelbase,
                headingRad),
            UseStanley = stanley,
            StanleyHeadingErrorGain = StanleyHeadingGain,
            StanleyDistanceErrorGain = StanleyDistanceGain,
            Wheelbase = config.Vehicle.Wheelbase,
            MaxSteerAngle = config.Vehicle.MaxSteerAngle,
            GoalPointDistance = GoalLookAhead(speedKmh),
            FixHeading = headingRad,
            AvgSpeed = speedKmh,
            IsAutoSteerOn = false,
            ImuRoll = 88888,
            PreviousState = null,
            FindGlobalNearest = true,
        });
        // CalculateGuidance flags an unusable track/segment with a 32000 m distance.
        if (output.DistanceFromLinePivot >= 32000) return null;
        return (output.SteerAngle, stanley ? null : output.GoalPoint);
    }

    /// <summary>
    /// Display-only track update: finds nearest pass and updates map, without steering.
    /// Returns the detected nearest pass number, the offset display track and the pivot's
    /// cross-track error to it (m, the engaged guidance's sign) for the light bar.
    /// </summary>
    private (Models.Track.Track Track, List<Vec3> Points, int Pass, double Width, double Nudge, bool Extend, double Radius, int Piece, bool[]? Unfit) _toolPassKey;
    private IReadOnlyList<Vec3>? _toolPass;

    /// <summary>
    /// Where the tool runs on the pass shown: the pass's centre, without the tool shift the
    /// tractor's line has (PassGeometry). The map draws the tool's width along it, as AgOpenGPS's
    /// shadow on the current AB line shows where the tool will land; on a curve it follows the
    /// pass, its corners rounded as the tractor will drive them. The same list until the pass
    /// changes. On a closed track, only the stretch of the pass that fits nearest the tractor
    /// (<see cref="CurveProcessing.PassUnfit"/>): another list when the tractor comes nearer
    /// another stretch of the same pass.
    /// </summary>
    private IReadOnlyList<Vec3> ToolPass(Models.Track.Track track, int pass, double widthMinusOverlap, double nudge, bool extend,
        double easting, double northing)
    {
        double radius = _configStore.Guidance.UTurnRadius;
        double dist = Models.Track.PassGeometry.Offset(track, pass, widthMinusOverlap, nudge);
        // A closed track's pass that does not fit everywhere: the stretch that fits nearest the
        // tractor (found each cycle only on such a pass).
        bool[]? unfit = track.IsClosed && Math.Abs(dist) >= 0.01 ? PassUnfit(track, dist) : null;
        int piece = unfit != null ? CurveProcessing.FitPieceStart(_offsetPasses.Get(track, dist, radius).Points, unfit, easting, northing) : 0;
        // The track's own list and the unfit marks too: an edit replaces the list (the same length
        // or not), and the marks are made again with the turn radius and the tolerance.
        var key = (track, track.Points, pass, widthMinusOverlap, nudge, extend, radius, piece, unfit);
        if (_toolPass != null && ReferenceEquals(_toolPassKey.Track, track) && ReferenceEquals(_toolPassKey.Points, track.Points)
            && ReferenceEquals(_toolPassKey.Unfit, unfit)
            && _toolPassKey.Pass == pass && _toolPassKey.Width == widthMinusOverlap && _toolPassKey.Nudge == nudge
            && _toolPassKey.Extend == extend && _toolPassKey.Radius == radius && _toolPassKey.Piece == piece) return _toolPass;
        IReadOnlyList<Vec3> line;
        if (track.Points.Count == 2)
        {
            var a = track.Points[0];
            var b = track.Points[1];
            double right = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) + Math.PI / 2;
            double de = Math.Sin(right) * dist, dn = Math.Cos(right) * dist;
            line = new List<Vec3> { new(a.Easting + de, a.Northing + dn, a.Heading), new(b.Easting + de, b.Northing + dn, b.Heading) };
        }
        else
        {
            var made = Math.Abs(dist) < 0.01 ? CurveProcessing.ReferencePass(track.Points, track.IsClosed) : _offsetPasses.Get(track, dist, radius);
            line = unfit != null && unfit.Length == made.Points.Count ? CurveProcessing.FitPieceFrom(made.Points, unfit, piece)
                : extend ? CurveProcessing.ExtendPass(made) : made.Points;
        }
        _toolPassKey = key;
        return _toolPass = line;
    }

    private (Models.Track.Track Track, List<Vec3> Points, int Pass, double Width, double Nudge, double Shift, bool Extend, int Count, int? Target) _guideKey;
    private IReadOnlyList<IReadOnlyList<Vec3>>? _guideLines;

    /// <summary>
    /// Where a closed track's pass does not fit (<see cref="CurveProcessing.PassUnfit"/>): nearer
    /// the reference than its offset by more than half a pass (never under 0.5 m), so there it runs
    /// nearer the next pass out than its own. Across a neck of the field narrower than twice the
    /// pass's offset the offset joins the pass along the fence (a tester's field: 0.1 m from it with
    /// an 8 m boom); a passage only a little narrower leaves the pass a metre or two in, which
    /// AutoSteer drives. Fork only.
    /// </summary>
    private bool[]? PassUnfit(Models.Track.Track track, double distAway)
    {
        double half = (_configStore.ActualToolWidth - _configStore.Tool.Overlap) / 2;
        return _offsetPasses.Unfit(track, distAway, _configStore.Guidance.UTurnRadius, Math.Max(0.5, half));
    }

    // The pass's own list and its unfit marks are made again when the track's points, the turn
    // radius or the tolerance change (OffsetPassCache), so they stand for all of those.
    private (List<Vec3> Pass, bool[] Unfit, int Start) _fitPieceKey;
    private Models.Track.Track? _fitPiece;

    /// <summary>
    /// The pass shown on a closed track: where part of it does not fit (a neck of the field
    /// narrower than twice its offset, <see cref="CurveProcessing.PassUnfit"/>), only the stretch
    /// that fits nearest the tractor, so the line across the neck along the fence is not shown as
    /// one to follow. The whole pass otherwise. Kept while the stretch is the same. Fork only.
    /// </summary>
    private Models.Track.Track FitPieceShown(Models.Track.Track track, double distAway, Models.Track.Track shown,
        double easting, double northing)
    {
        var unfit = PassUnfit(track, distAway);
        if (unfit == null || unfit.Length != shown.Points.Count) return shown;
        int start = CurveProcessing.FitPieceStart(shown.Points, unfit, easting, northing);
        var key = (shown.Points, unfit, start);
        if (_fitPiece != null && ReferenceEquals(_fitPieceKey.Pass, key.Points) && ReferenceEquals(_fitPieceKey.Unfit, unfit)
            && _fitPieceKey.Start == start) return _fitPiece;
        _fitPieceKey = key;
        return _fitPiece = new Models.Track.Track
        {
            Name = shown.Name,
            Points = CurveProcessing.FitPieceFrom(shown.Points, unfit, start),
            Type = shown.Type,
            IsVisible = true,
            IsActive = true
        };
    }

    /// <summary>
    /// The extra guidelines of a track: <paramref name="count"/> passes each side of
    /// <paramref name="pass"/>, offset from the reference with the collision test like the pass
    /// itself, so they round off at corners instead of pinching into spikes or folding over on a
    /// tight bend (#450). Adjacent passes are driven the other way, so the tool offset moves to
    /// the other side on every other one, as in AgOpenGPS (CABCurve.BuildCurveGuidelines). The
    /// same list is returned until the pass or the setting changes. With skip rows the pass a
    /// turn lands on can be driven either way, so while a turn is planned the alternation starts
    /// from its <paramref name="turnTarget"/>, driven the other way: the turn ends on a line (#591).
    /// A water pivot has none: AgOpenGPS builds side guidelines only for tracks that aren't a
    /// pivot (CABCurve.BuildCurveCurrentList), and rings round the centre were drawn (#590).
    /// </summary>
    private IReadOnlyList<IReadOnlyList<Vec3>> GuideLines(Models.Track.Track track, int pass, double widthMinusOverlap,
        double nudge, double toolShift, bool extend, int count, int? turnTarget)
    {
        if (track.IsPivot || track.IsRow) return Array.Empty<IReadOnlyList<Vec3>>();
        var key = (track, track.Points, pass, widthMinusOverlap, nudge, toolShift, extend, count, turnTarget);
        if (_guideLines != null && _guideKey.Equals(key)) return _guideLines;

        var lines = new List<IReadOnlyList<Vec3>>(2 * count);
        for (int k = 1; k <= count; k++)
            foreach (int side in new[] { -1, 1 })
                AddPassLines(lines, track, pass + side * k, pass, widthMinusOverlap, nudge, toolShift, extend, turnTarget);
        _guideKey = key;
        return _guideLines = lines;
    }

    /// <summary>
    /// The line of pass <paramref name="q"/> as the map draws a pass beside the one shown (<paramref name="pass"/>),
    /// added to <paramref name="lines"/>: an AB line's two points moved across, a curve's pass offset from the
    /// reference with the collision test, a closed track's only where it fits. The extra guidelines and the tram passes
    /// highlighted are drawn by it.
    /// </summary>
    private void AddPassLines(List<IReadOnlyList<Vec3>> lines, Models.Track.Track track, int q, int pass,
        double widthMinusOverlap, double nudge, double toolShift, bool extend, int? turnTarget)
    {
        double shift = Models.Track.PassGeometry.IsDrivenOtherWay(q, pass, turnTarget) ? -toolShift : toolShift;
        double dist = Models.Track.PassGeometry.Offset(track, q, widthMinusOverlap, nudge, shift);
        if (track.Points.Count == 2)
        {
            // An AB line: A and B moved sideways; the map draws it across the field.
            var a = track.Points[0];
            var b = track.Points[1];
            double right = Math.Atan2(b.Easting - a.Easting, b.Northing - a.Northing) + Math.PI / 2;
            double de = Math.Sin(right) * dist, dn = Math.Cos(right) * dist;
            lines.Add(new List<Vec3> { new(a.Easting + de, a.Northing + dn, a.Heading), new(b.Easting + de, b.Northing + dn, b.Heading) });
            return;
        }
        var made = Math.Abs(dist) < 0.01 ? CurveProcessing.ReferencePass(track.Points, track.IsClosed) : _offsetPasses.Get(track, dist, _configStore.Guidance.UTurnRadius);
        if (made.Points.Count < 2) return; // no pass there (#694)
        // A closed track's pass is drawn only where it fits (CurveProcessing.PassUnfit).
        if (track.IsClosed && PassUnfit(track, dist) is { } unfit
            && unfit.Length == made.Points.Count)
        {
            lines.AddRange(CurveProcessing.FitPieces(made.Points, unfit));
            return;
        }
        lines.Add(extend ? CurveProcessing.ExtendPass(made) : made.Points);
    }

    private (Models.Track.Track Track, List<Vec3> Points, int Pass, double Width, double Nudge, double Shift, bool Extend,
        int? Target, int First, int Every) _tramKey;
    private TramPassLines? _tramLines;
    private readonly List<int> _tramNear = new();

    // This cycle's tram passes highlighted (TramPasses): set by Run, read by Snapshot. Null when none.
    private TramPassLines? _tramPasses;

    /// <summary>
    /// The tram passes the map highlights near the pass shown (fork only; Tool › Tram › <i>Highlight tram passes</i>,
    /// <see cref="TramPassRule"/>): one pass in every tram width over the pass width, counted from the first highlighted
    /// pass, within <see cref="TramPassRule.Reach"/> tram widths either side, drawn as the extra guidelines are
    /// (<see cref="AddPassLines"/>), whether or not those are shown. Null with the setting off, no whole number of passes
    /// of 2 or more in the tram width, or a water pivot (no passes beside its line). The same object until the pass or a
    /// setting changes. Drawing only.
    /// </summary>
    private TramPassLines? TramPasses(Models.Track.Track track, int pass, double widthMinusOverlap, double nudge,
        double toolShift, bool extend, int? turnTarget)
    {
        var tram = _configStore.Tram;
        if (!tram.HighlightPasses || track.IsPivot) return null;
        int every = TramPassRule.Every(tram.TramWidth, widthMinusOverlap);
        if (every == 0) return null;
        int first = tram.HighlightFirstPass;
        var key = (track, track.Points, pass, widthMinusOverlap, nudge, toolShift, extend, turnTarget, first, every);
        if (_tramLines != null && _tramKey.Equals(key)) return _tramLines;

        TramPassRule.Near(pass, first, every, _tramNear);
        var lines = new List<IReadOnlyList<Vec3>>(_tramNear.Count);
        foreach (int q in _tramNear)
            AddPassLines(lines, track, q, pass, widthMinusOverlap, nudge, toolShift, extend, turnTarget);
        _tramKey = key;
        return _tramLines = new TramPassLines(lines, TramPassRule.IsTramPass(pass, first, every), every);
    }

    // Passes of the active track wholly outside the hard outer boundary (HardFencePasses), worked out
    // once each and kept until the track, its points, the fence, the width or the nudge change.
    // Cycle-owned. Fork only.
    private readonly Dictionary<int, bool> _outsidePasses = new();
    private Models.Track.Track? _outsideTrack;
    private object? _outsidePoints;
    private int _outsideCount;
    private BoundaryPolygon? _outsideFence;
    private double _outsideWidth, _outsideNudge;
    private string? _passNotice;

    /// <summary>Whether pass <paramref name="pass"/> of <paramref name="track"/> lies wholly outside the
    /// hard outer boundary of <paramref name="boundary"/> (none, or a soft one: never).</summary>
    internal bool PassOutsideHardFence(Models.Track.Track track, int pass, double nudge, Boundary? boundary)
    {
        if (boundary?.OuterBoundary is not { IsHard: true, IsValid: true } fence) return false;
        double width = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        if (width < 0.1) width = 1.0;
        if (!ReferenceEquals(track, _outsideTrack) || !ReferenceEquals(track.Points, _outsidePoints)
            || track.Points.Count != _outsideCount || !ReferenceEquals(fence, _outsideFence)
            || width != _outsideWidth || nudge != _outsideNudge)
        {
            _outsidePasses.Clear();
            _outsideTrack = track;
            _outsidePoints = track.Points;
            _outsideCount = track.Points.Count;
            _outsideFence = fence;
            _outsideWidth = width;
            _outsideNudge = nudge;
        }
        if (_outsidePasses.TryGetValue(pass, out bool outside)) return outside;
        outside = HardFencePasses.WhollyOutside(track, Models.Track.PassGeometry.Offset(track, pass, width, nudge), fence);
        if (_outsidePasses.Count > 4 * HardFencePasses.MaxSearch) _outsidePasses.Clear();
        _outsidePasses[pass] = outside;
        return outside;
    }

    /// <summary>A note about the pass for the operator (the cycle's way onto a pass chose it). Fork only.</summary>
    public void TellPass(string notice) => TellPassNotice(notice);

    // Every note of a cycle is told, in the order it came: one slot kept the last, and a nudge and a reset, or a line
    // chosen nudged and a lateral move, drained in one cycle told only the second (Sourcery on fork #479).
    private void TellPassNotice(string notice) => _passNotice = JoinNotices(_passNotice, notice);

    /// <summary>The notes about the pass for the operator, once (a lateral move made or refused). Fork only.</summary>
    public string? TakePassNotice()
    {
        string? notice = _chosenNudge is { } c
            ? $"Line {c.Name} is nudged {NudgeText(c.Nudge)}, as it was left: tap the nudge in the AB line options to reset it"
            : null;
        if (_passNotice != null) notice = JoinNotices(notice, _passNotice);
        _passNotice = null;
        _chosenNudge = null;
        return notice;
    }

    /// <summary>The last cycle's steer angle (°, + = right) when a line was steered or shown, else
    /// null: the curve the fence guard looks along (<see cref="HardFenceGuard"/>).</summary>
    private double? _lastLineSteerAngle;
    public double? LastLineSteerAngle => _lastLineSteerAngle;

    /// <summary>The passes as offset, cached (the cycle's way onto a pass reads them too). Fork only.</summary>
    internal OffsetPassCache OffsetPasses => _offsetPasses;

    private const double PassPickIntervalSeconds = 0.66;
    private Models.Track.Track? _passPickTrack;
    private long _lastPassPick;

    private (int nearestPass, Models.Track.Track? displayTrack, double xte, bool onReference) UpdateDisplayTrack(
        Position pos, Models.Track.Track track, int passNumber, double nudgeOffset,
        double pivotEasting, double pivotNorthing,
        double sampleEasting, double sampleNorthing, Boundary? boundary)
    {
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        if (widthMinusOverlap < 0.1) widthMinusOverlap = 1.0;

        // Nearest-pass selection uses the *lookahead* sample (hysteresis: line jumps
        // ahead of the tractor in free-drive). XTE display uses the *pivot* (actual
        // cross-track error from the tractor position). See #261.
        double sampleDist = CalculatePerpendicularDistance(track, sampleEasting, sampleNorthing);

        // Match AgOpen CABLine.BuildCurrentABLineList — subtract the accumulated nudge (and
        // the half width between the reference line and pass 0) before rounding to the
        // nearest pass. Without the nudge, nudging the line perpendicular can cause the
        // auto-select to fight the nudge each cycle.
        // With a tool offset the pass is the one nearest the tool, and the line shown is the one
        // the tractor steers to put the tool on it (#446).
        double toolShift = Models.Track.PassGeometry.ToolShift(config.Tool.Offset, _guidanceWorking.IsHeadingSameWay);
        int nearestPass = Models.Track.PassGeometry.Nearest(track, sampleDist, widthMinusOverlap, nudgeOffset, toolShift);
        // The pass is picked again at most every 0.66 s, as AgOpenGPS (CABLine / CABCurve
        // BuildCurrentLine): between picks the line stays put, so it doesn't flick between two
        // passes when the tractor is halfway. A new track is picked at once.
        long now = Clock.Current.GetTimestamp();
        if (!ReferenceEquals(track, _passPickTrack) || Clock.Current.ElapsedSeconds(_lastPassPick, now) >= PassPickIntervalSeconds)
        {
            _passPickTrack = track;
            _lastPassPick = now;
            // Not a pass wholly outside a hard outer boundary: the nearest one that isn't (fork only).
            if (boundary?.OuterBoundary is { IsHard: true, IsValid: true })
                nearestPass = HardFencePasses.NearestInside(nearestPass, sampleDist,
                    p => PassOutsideHardFence(track, p, nudgeOffset, boundary),
                    p => Models.Track.PassGeometry.Offset(track, p, widthMinusOverlap, nudgeOffset, toolShift));
        }
        else nearestPass = passNumber;
        double distAway = Models.Track.PassGeometry.Offset(track, nearestPass, widthMinusOverlap, nudgeOffset, toolShift);

        // An open curve's pass is extended straight past A and B like the line the tractor steers,
        // the guidelines and the line shown while guiding, whether AutoSteer is engaged or not (#492).
        bool extend = track.Points.Count > 2 && !track.IsClosed;
        bool onReference = Math.Abs(distAway) < 0.01;
        double turnRadius = _configStore.Guidance.UTurnRadius;

        Models.Track.Track resultTrack;
        if (onReference && !extend)
        {
            // On the base track — show reference directly
            resultTrack = track;
        }
        else if (ReferenceEquals(_cachedOffsetSourceTrack, track)
                 && ReferenceEquals(_cachedOffsetSourcePoints, track.Points)
                 && _cachedOffsetSourceCount == track.Points.Count
                 && _cachedOffsetDistAway == distAway
                 && _cachedOffsetTurnRadius == turnRadius
                 && _cachedOffsetTrack != null)
        {
            // Inputs unchanged — reuse last offset track so the downstream
            // ReferenceEquals gate in ApplyResults can actually skip rebuild.
            resultTrack = _cachedOffsetTrack;
        }
        else
        {
            // The extended reference is the line itself: the caller leaves baseTrack out so it
            // isn't drawn twice at the same position.
            // A pass the offset removed altogether has no points: nothing is drawn (#694).
            var pass = onReference ? CurveProcessing.ReferencePass(track.Points, track.IsClosed) : _offsetPasses.Get(track, distAway, turnRadius);
            var offsetPoints = extend ? CurveProcessing.ExtendPass(pass) : new List<Vec3>(pass.Points);
            resultTrack = new Models.Track.Track
            {
                Name = $"{track.Name} (pass {nearestPass})",
                Points = offsetPoints,
                Type = track.Type,
                IsVisible = true,
                IsActive = true
            };
            _cachedOffsetSourceTrack = track;
            _cachedOffsetSourcePoints = track.Points;
            _cachedOffsetSourceCount = track.Points.Count;
            _cachedOffsetDistAway = distAway;
            _cachedOffsetTurnRadius = turnRadius;
            _cachedOffsetTrack = resultTrack;
        }

        // A closed track's pass is shown only where it fits (CurveProcessing.PassUnfit), the
        // stretch nearest the tractor.
        if (track.IsClosed && !onReference)
            resultTrack = FitPieceShown(track, distAway, resultTrack, pivotEasting, pivotNorthing);

        // The pass bent round its Go around obstacles is the line shown, and the light bar
        // shows the distance to it: driving by hand, the operator follows the bend. A closed
        // track's lap too, shown whole or the piece of it that fits (fork only).
        var lapShown = LapShown(track, distAway, resultTrack);
        var bent = GoRoundLine(track, distAway, resultTrack.Points, boundary, lapShown);
        if (bent != null)
        {
            resultTrack = BendTrack(bent, resultTrack.Name, track, lapShown == Track.GoAroundPasses.Lap.Whole);
            onReference = false;
        }

        // Update XTE display — actual pivot distance to the selected pass line.
        double xte = bent != null
            ? CalculatePerpendicularDistance(resultTrack, pivotEasting, pivotNorthing)
            : CalculatePerpendicularDistance(track, pivotEasting, pivotNorthing) - distAway;
        if (!_guidanceWorking.IsHeadingSameWay) xte = -xte; // set for this cycle before any line (#172, #446)
        _lastLineXte = xte;
        _lastLineHeadingOffDeg = double.NaN;

        _autoSteerService.UpdateGuidanceResults(0, xte);
        return (nearestPass, resultTrack, xte, onReference);
    }

    /// <summary>The turn path being followed and how far along it the tractor has come (the index of its nearest
    /// point): the follower looks for the tractor from there on, as a path that comes back over itself needs.
    /// The cycle's, as the rest of this step's state.</summary>
    private List<Vec3>? _turnFollowed;
    private int _turnProgress;

    /// <summary>
    /// Calculate YouTurn path-following guidance. Returns null if no path.
    /// Tuple includes diagnostic fields (anchor indices, anti-tangent guard
    /// firings) that surface on the GuidanceSnapshot so the debug recorder
    /// can correlate steering anomalies with the path-anchor advancement
    /// pattern.
    /// </summary>
    /// <summary>
    /// On a recorded path or the contour pass, the wheels the implement steering asks for, in the place of the path's own
    /// guidance's <paramref name="steerAngle"/>, while it steers (<see cref="SteersForImplement"/>). While the tractor is
    /// still coming onto the path its own angle stays. Never a fall back: with no answer once on it the supervisor turns
    /// AutoSteer off when that lasts (StopNow). The path's own guidance still says where the path ends and what the guards
    /// read. Fork only.
    /// </summary>
    private void SteerForImplement(IReadOnlyList<Vec3> path, bool sameWay, bool isReverse, ref double steerAngle)
    {
        if (!SteersForImplement(isReverse) || path.Count < 2) return;
        if (!ImplementSteer!.TrySteer(path, closed: false, sameWay, out double deg))
        {
            ImplementSteer.DrivenByTheApp(steerAngle);
            return;
        }
        double most = _configStore.Vehicle.MaxSteerAngle;
        steerAngle = Math.Clamp(deg, -most, most);
    }

    /// <summary>The setting on, AutoSteer on, going forward, Pure Pursuit (Stanley is not steered for the
    /// implement).</summary>
    private bool SteersForImplement(bool isReverse) =>
        ImplementSteer is { Wants: true } && !isReverse && !_configStore.Guidance.IsStanley;

    /// <summary>The tractor is on the way's last straight (its points within 3 cm of the direction it ends in), as near it
    /// as the implement steering takes a line over.</summary>
    private static bool OnLastStraight(List<Vec3> way, double e, double n, double headingRad)
    {
        int last = way.Count - 1;
        if (last < 1) return false;
        var end = way[last];
        double de = end.Easting - way[last - 1].Easting, dn = end.Northing - way[last - 1].Northing;
        double length = Math.Sqrt(de * de + dn * dn);
        if (length < 1e-6) return false;
        de /= length; dn /= length;
        double straight = 0;
        for (int i = last - 1; i >= 0; i--)
        {
            double x = end.Easting - way[i].Easting, y = end.Northing - way[i].Northing;
            if (Math.Abs(x * dn - y * de) > 0.03) break;
            straight = x * de + y * dn;
        }
        double toE = end.Easting - e, toN = end.Northing - n;
        return toE * de + toN * dn <= straight
            && Math.Abs(toE * dn - toN * de) <= 0.6
            && Math.Abs(Math.IEEERemainder(headingRad - Math.Atan2(de, dn), 2 * Math.PI)) <= 15.0 * Math.PI / 180;
    }

    /// <summary>The steer along a way onto the line (to the start of the pass, an S beside a hard
    /// fence); false, and the way dropped, at its end, where the line takes over in the same cycle.
    /// Fork only.</summary>
    private bool FollowWay(ref List<Vec3>? way, Position pivot, bool isReverse,
        out (double steerAngle, double xte, double goalE, double goalN) steer)
    {
        steer = default;
        // Not a planner turn: a way is dropped when the tractor reverses, so the style's K-turn end never acts on it.
        if (way is { } path && CalculateYouTurnGuidance(pivot, path, isReverse, plannerTurn: false) is { turnComplete: false } g)
        {
            steer = (g.steerAngle, g.xte, g.goalE, g.goalN);
            return true;
        }
        way = null;
        return false;
    }

    // The U-turn planned ahead driven in a model at the tractor's speed (UTurnSpeedWarning): too fast,
    // the operator is told the speed to slow down to. The steering as the U-turn's own
    // (CalculateYouTurnGuidance): the operator's look-ahead and gains, not a tuning run's, and no style for a turn
    // the search planner made (the automatic turns, with a planner). Fork only.
    private void CheckUTurnSpeed(Models.Track.Track track, int pass, List<Vec3> path, double kmh,
        double e, double n, double headingRad, bool plannerTurn)
    {
        var c = _configStore;
        var tractor = UTurnSpeed.TractorOf(c, plannerTurn);
        if (_uTurnSpeed.Check(track, pass, _guidanceWorking.IsHeadingSameWay, path, e, n, headingRad, kmh, tractor,
                c.Guidance.UTurnDistanceFromBoundary) is { } slow)
            AddSlowDown(slow.Notice, "[U-turn] " + slow.LogLine);
    }

    private (double steerAngle, double xte, double goalE, double goalN, bool turnComplete,
             int pointA, int pointB, int pathPointCount, bool antiTangentGuardFired)?
        CalculateYouTurnGuidance(Position currentPosition, List<Vec3> turnPath, bool isReverse, bool plannerTurn)
    {
        if (turnPath.Count == 0) return null;
        // Another turn's path: followed from its start.
        if (!ReferenceEquals(turnPath, _turnFollowed)) { _turnFollowed = turnPath; _turnProgress = 0; }

        var config = _configStore;
        double headingRad = currentPosition.Heading * Math.PI / 180.0;
        double speedKmh = currentPosition.Speed * 3.6;

        // Use the SAME speed-scaled look-ahead as track guidance (CalculateTrackGuidance).
        // A fixed hold value here is smaller than the track follower's dynamic look-ahead
        // while moving, so the goal point jumped CLOSER at the track→turn handoff — a sudden
        // sharper steer that made the tractor hunt for ~½ s on entry (exit was gentler
        // because the goal jumped farther). Matching them makes the handoff seamless.
        // The operator's own values, never a tuning run's (LookAheadHold).
        double lookAhead = GoalLookAheadFor(speedKmh, _lastCrossTrackError, tuned: false); // same as track guidance (AgOpenGPS UpdateGoalPointDistance)

        var input = new YouTurnGuidanceInput
        {
            TurnPath = turnPath,
            PivotPosition = new Vec3(currentPosition.Easting, currentPosition.Northing, headingRad),
            // Front (steer) axle — Stanley measures its error there; Pure Pursuit ignores it.
            SteerPosition = new Vec3(
                currentPosition.Easting + Math.Sin(headingRad) * config.Vehicle.Wheelbase,
                currentPosition.Northing + Math.Cos(headingRad) * config.Vehicle.Wheelbase,
                headingRad),
            Wheelbase = config.Vehicle.Wheelbase,
            MaxSteerAngle = config.Vehicle.MaxSteerAngle,
            UseStanley = config.Guidance.IsStanley,
            StanleyHeadingErrorGain = config.Guidance.StanleyHeadingErrorGain,
            StanleyDistanceErrorGain = config.Guidance.StanleyDistanceErrorGain,
            GoalPointDistance = lookAhead,
            UTurnCompensation = config.Guidance.UTurnCompensation,
            FixHeading = headingRad,
            AvgSpeed = speedKmh,
            IsReverse = isReverse,
            // The style is the present method's: a planner turn has none (a K-turn ends when the tractor reverses),
            // whatever the profile still holds.
            UTurnStyle = plannerTurn ? 0 : config.Guidance.UTurnStyle,
            Progress = _turnProgress
        };

        var output = _youTurnGuidanceService.CalculateGuidance(input);
        _turnProgress = output.Progress;

        if (output.IsTurnComplete)
            return (0, 0, 0, 0, true, 0, 0, 0, false);

        return (output.SteerAngle, output.DistanceFromCurrentLine,
            output.GoalPoint.Easting, output.GoalPoint.Northing, false,
            output.PointA, output.PointB, turnPath.Count, output.AntiTangentGuardFired);
    }

    // ══════════════════════════════════════════════════════════════════════
    // Geometry helpers (pure math, no UI)
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>Driving along the track's own direction (A→B) where the tractor is? An AB line by
    /// its A→B heading, a curve by its nearest segment.</summary>
    internal static bool IsHeadingSameWayOn(Models.Track.Track track, double easting, double northing, double headingRad)
    {
        var pts = track.Points;
        if (pts.Count < 2) return true;
        double trackHeading = pts.Count == 2
            ? Math.Atan2(pts[1].Easting - pts[0].Easting, pts[1].Northing - pts[0].Northing)
            : FindNearestSegmentHeading(pts, easting, northing);
        double diff = headingRad - trackHeading;
        while (diff > Math.PI) diff -= 2 * Math.PI;
        while (diff < -Math.PI) diff += 2 * Math.PI;
        return Math.Abs(diff) < Math.PI / 2;
    }

    private static double FindNearestSegmentHeading(List<Vec3> points, double easting, double northing)
    {
        if (points.Count < 2) return 0;
        if (points.Count == 2) return points[0].Heading;

        double minDist = double.MaxValue;
        int nearestIdx = 0;

        for (int i = 0; i < points.Count - 1; i++)
        {
            var p1 = points[i];
            var p2 = points[i + 1];

            double segDx = p2.Easting - p1.Easting;
            double segDy = p2.Northing - p1.Northing;
            double segLenSq = segDx * segDx + segDy * segDy;

            double dist;
            if (segLenSq < 0.0001)
            {
                dist = Math.Sqrt((easting - p1.Easting) * (easting - p1.Easting) +
                                 (northing - p1.Northing) * (northing - p1.Northing));
            }
            else
            {
                double t = Math.Clamp(
                    ((easting - p1.Easting) * segDx + (northing - p1.Northing) * segDy) / segLenSq,
                    0, 1);
                double projE = p1.Easting + t * segDx;
                double projN = p1.Northing + t * segDy;
                dist = Math.Sqrt((easting - projE) * (easting - projE) +
                                 (northing - projN) * (northing - projN));
            }

            if (dist < minDist)
            {
                minDist = dist;
                nearestIdx = i;
            }
        }

        return points[nearestIdx].Heading;
    }

    /// <summary>
    /// The pass bent round the obstacles chosen as Go around that it runs into (null when it runs
    /// into none, or has room round none), from <see cref="Track.GoAroundPasses"/>. With
    /// <paramref name="report"/>, obstacles with no room either side are told to the operator,
    /// once for each pass: the U-turn planner makes a turn before them on this pass.
    /// </summary>
    private Track.ObstacleDetour.Bend? GoRoundBend(Models.Track.Track track, double distAway, IReadOnlyList<Vec3> pass,
        Boundary? boundary, bool report, Track.GoAroundPasses.Lap lap)
    {
        var bend = _goAround.For(track, distAway, pass, boundary, lap);
        if (bend == null) return null;
        if (report && bend.Blocked.Count > 0)
        {
            string key = $"{track.GetHashCode()}|{distAway:F2}|{string.Join(",", bend.Blocked)}";
            if (key != _blockedNoticeKey)
            {
                _blockedNoticeKey = key;
                var names = string.Join(", ", bend.Blocked.Select(i => $"Inner {i + 1}"));
                // A closed track's lap has no U-turn before it: AutoSteer goes off before it
                // (ObstacleAheadWithoutTurn, the obstacle taken as a U-turn one on this lap).
                _obstacleNotice = track.IsClosed
                    ? $"No room to go around {names} on this lap: steer round by hand"
                    : bend.Blocked.Count == 1
                        ? $"No room to go around {names} on this pass: U-turn before it"
                        : $"No room to go around {names} on this pass: U-turn before them";
                _logger.LogInformation("[Obstacles] {Notice}", _obstacleNotice);
            }
        }
        return bend;
    }

    /// <summary>The bent pass's points, or null when the pass goes round nothing.</summary>
    private List<Vec3>? GoRoundLine(Models.Track.Track track, double distAway, IReadOnlyList<Vec3> pass, Boundary? boundary,
        Track.GoAroundPasses.Lap lap)
    {
        var bend = GoRoundBend(track, distAway, pass, boundary, report: false, lap);
        return bend != null && bend.GoneRound.Count > 0 ? bend.Points : null;
    }

    /// <summary>
    /// What the line shown is of a closed track's lap: the whole lap, or the piece of it that fits
    /// (<see cref="FitPieceShown"/> made another track). Open tracks: not read.
    /// </summary>
    private Track.GoAroundPasses.Lap LapShown(Models.Track.Track track, double distAway, Models.Track.Track shown)
    {
        if (!track.IsClosed) return Track.GoAroundPasses.Lap.None;
        return ReferenceEquals(shown, _fitPiece) && Math.Abs(distAway) >= 0.01
            ? Track.GoAroundPasses.Lap.Piece
            : Track.GoAroundPasses.Lap.Whole;
    }

    // The track drawn for a bent pass, kept while the bend is the same. A whole lap bent round
    // obstacles ends where it starts (the bend gives a loop's points once each), so the line drawn
    // is joined at its seam.
    private Models.Track.Track BendTrack(List<Vec3> points, string name, Models.Track.Track track, bool wholeLap = false)
    {
        if (!ReferenceEquals(points, _shownBendPoints) || _shownBendTrack == null || _shownBendWholeLap != wholeLap)
        {
            _shownBendPoints = points;
            _shownBendWholeLap = wholeLap;
            _shownBendTrack = new Models.Track.Track
            {
                Name = name, Points = wholeLap && points.Count > 2 ? new List<Vec3>(points) { points[0] } : points,
                Type = track.Type, IsVisible = true, IsActive = true
            };
        }
        return _shownBendTrack;
    }

    private static double CalculatePerpendicularDistance(Models.Track.Track track, double easting, double northing)
    {
        if (track.Points.Count == 2)
        {
            var a = track.Points[0];
            var b = track.Points[1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.01) return 0;
            return ((easting - a.Easting) * dy - (northing - a.Northing) * dx) / len;
        }
        else
        {
            double minDist = double.MaxValue;
            double signedDist = 0;
            for (int i = 0; i < track.Points.Count - 1; i++)
            {
                var a = track.Points[i];
                var b = track.Points[i + 1];
                double dx = b.Easting - a.Easting;
                double dy = b.Northing - a.Northing;
                double segLen = Math.Sqrt(dx * dx + dy * dy);
                if (segLen < 0.01) continue;
                double t = Math.Clamp(
                    ((easting - a.Easting) * dx + (northing - a.Northing) * dy) / (segLen * segLen),
                    0, 1);
                double projE = a.Easting + t * dx;
                double projN = a.Northing + t * dy;
                double dist = Math.Sqrt((easting - projE) * (easting - projE) + (northing - projN) * (northing - projN));
                if (dist < minDist)
                {
                    minDist = dist;
                    signedDist = ((easting - a.Easting) * dy - (northing - a.Northing) * dx) / segLen;
                }
            }
            return signedDist;
        }
    }

}
