// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.YouTurn;
using AgOpenWeb.Services.YouTurn.Planner;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.Pipeline;

/// <summary>
/// The GPS cycle's U-turn: the turn planned, triggered and driven (<see cref="YouTurnStateMachine"/>
/// on the working state it keeps), the turn line it turns at, and the field a curve's opening
/// gives it. One of the cycle's steps (Plans/Completed/MAINVIEWMODEL_REFACTOR_PLAN.md item 8); its working
/// state is its own, changed only through the methods here.
///
/// <para><b>Thread.</b> The GPS cycle's worker only.</para>
///
/// <para><b>Shared with the guidance, declared:</b> the state machine reads and writes the
/// guidance's working state (<see cref="GuidanceWorkingState"/>: the way along the track, the pass
/// and the nudge; a completed turn moves the pass). It gets it as an argument from the cycle, in
/// the cycle's order: <see cref="Tick"/> after the intents and before the guidance, and
/// <see cref="CompleteFromGuidance"/> from the guidance when it runs off the end of the turn.</para>
///
/// <para><b>Reads from the cycle:</b> the pivot, the track, the boundary, turn line and headland,
/// the skip settings, AutoSteer engaged, U-turns on, a manual turn asked for, contour and a
/// recorded path playing, as arguments; the coverage, for the skip-worked mode.</para>
/// </summary>
internal sealed class UTurnStep
{
    private readonly YouTurnStateMachine _youTurnStateMachine;
    private readonly IAudioService _audioService;
    private readonly ConfigurationStore _configStore;
    private readonly Func<double, double, bool> _isPointCovered;
    private readonly ILogger _logger;
    private readonly UTurnPlannerLink? _planner;
    // The drive with the search planner, in place of the state machine's automatic turn; null with the planner off.
    private readonly PlannedDrive? _drive;

    public UTurnStep(YouTurnStateMachine youTurnStateMachine, IAudioService audioService,
        ConfigurationStore configStore, Func<double, double, bool> isPointCovered, ILogger logger,
        UTurnPlannerLink? planner = null)
    {
        _planner = planner;
        _drive = planner is null ? null : new PlannedDrive(configStore, logger);
        _youTurnStateMachine = youTurnStateMachine;
        _audioService = audioService;
        _configStore = configStore;
        _isPointCovered = isPointCovered;
        _logger = logger;
    }

    // POCO mirroring State.YouTurn. Single-writer contract — only mutated on the cycle worker
    // thread, here. ApplyGpsCycleResult mirrors it back to the observable State.YouTurn on the UI
    // thread, from the snapshot.
    private readonly YouTurnWorkingState _youTurn = new();
    // The side the operator picked with the U-turn arrow for a turn planned and not started when
    // AutoSteer went off, with the end it was for: the track, the pass and the way along it
    // (ClearAsAutoSteerGoesOff). Fork only.
    private (bool Left, Models.Track.Track? Track, int Pass, bool SameWay)? _arrowKept;
    private Models.Track.Track? _youTurnTrack; // the track _youTurn was planned on
    private List<Vec3>? _youTurnTrackPoints; // its points then: a moved line is a new set of passes
    private double _youTurnPassSpacing;      // width less overlap then: another spacing is a new set too
    private double _youTurnToolReach;        // the implement's reach to the side then (YouTurnCreationService.HardReach)
    private double _youTurnFrontReach;       // what turns were planned for then: a front implement's reach, 0 the pivot (FrontToolPlanFor)
    private int _youTurnTrailedSwing;        // and whether their exit was swung wide for a trailed implement, and for which (TrailedSwingStamp)
    private bool _youTurnPassesOverLow;      // and whether the implement passed over low obstacles (ToolConfig.MayPassOverLowObstacles)
    private double _youTurnNearCrop = -1;    // and whether turns were moved towards the crop, and for what settings (YouTurnCreationService.NearCropStamp)
    private bool _youTurnTeardrop;           // and whether a teardrop could take a turn's place at an obstacle (YouTurnCreationService.TeardropOn)
    // Cycle-thread copy of the toggle from the previous cycle, to clear a turn
    // only on the on→off edge.
    private bool _youTurnWasEnabled;

    // Synthetic headland for the no-headland-but-has-boundary workflow.
    // Computed once per (boundary, UTurnRadius, UTurnDistanceFromBoundary)
    // tuple by insetting the outer boundary so an auto-uturn arc's apex
    // sits inside the outer boundary. Only consulted by ProcessCycle (worker
    // thread) so no lock is needed on the cache itself.
    private readonly PolygonOffsetService _syntheticHeadlandOffset = new();
    private List<Vec3>? _syntheticHeadlandLine;
    private Boundary? _syntheticHeadlandSourceBoundary;
    private double _syntheticHeadlandConfigKey;
    private double _syntheticHeadlandInsetUsed;

    /// <summary>The search planner's link, with the planner switched on (Plans/UTURN_PLANNER_BUILD_PLAN.md,
    /// Phase 2); null with it off, as by default.</summary>
    public UTurnPlannerLink? Planner => _planner;

    /// <summary>
    /// The planner the link's <see cref="UTurnPlannerLink.Here"/> was found with this fix, or null when it found no place
    /// or its service published another planner while it looked (fork only). The planner is made on its service's worker,
    /// so <see cref="UTurnPlannerLink.Planner"/> read after <c>Follow</c> can be a newer one than the place was found
    /// with; the fork's guards walk the pass with this one, so the planner and its place are one snapshot (Sourcery's
    /// sixteenth review of fork #678: a newer planner's pass was walked from the older planner's place).
    /// </summary>
    public ITurnPlanner? HerePlanner { get; private set; }

    // Fork only: the planner whose place was found on the fix one of the drive's turns started on, kept while that turn
    // is driven: the turn was the planner's, so the fix it ends on is too (PlannerMakesTheTurns; Sourcery on fork #679).
    private ITurnPlanner? _turnStartedBy;

    /// <summary>The working state itself, for tests that set a turn up.</summary>
    public YouTurnWorkingState Working => _youTurn;

    public bool IsTriggered => _youTurn.IsTriggered;
    public bool IsExecuting => _youTurn.IsExecuting;
    public List<Vec3>? TurnPath => _youTurn.TurnPath;
    /// <summary>A turn planned, triggered or driven: something to clear.</summary>
    public bool HasTurn => _youTurn.IsTriggered || _youTurn.IsExecuting || _youTurn.TurnPath != null;

    /// <summary>Drop the turn, whatever it was doing.</summary>
    public void Clear()
    {
        _arrowKept = null;
        YouTurnStateMachine.ClearState(_youTurn);
        _drive?.TurnDropped(_youTurn);
    }

    /// <summary>
    /// AutoSteer went off: drop the turn, as <see cref="Clear"/>, but keep the side the operator
    /// picked with the U-turn arrow for a turn not yet started, for the same end: when AutoSteer
    /// plans a turn again on the same track, the same pass and the same way along it, the
    /// arrow's side goes into it (<see cref="Tick"/>). Anywhere else it is forgotten: turned round
    /// or moved to another pass by hand, the left or right it said is another side of the field.
    /// The arrow was forgotten with the turn, so a turn the operator had sent off the painted
    /// side went back onto it once AutoSteer was on again (a tester's olive grove, 4 Dec 2026: the
    /// pressure sensor took AutoSteer off as he pressed the arrow, and engaged again 10 s later the
    /// turn went back onto the pass already sprayed). Fork only.
    /// </summary>
    public void ClearAsAutoSteerGoesOff(GuidanceWorkingState guidance)
    {
        bool? arrow = _youTurn.IsExecuting ? null : _youTurn.NextUTurnDirectionLeftOverride ?? _youTurn.HeldDirectionLeft;
        YouTurnStateMachine.ClearState(_youTurn);
        _drive?.TurnDropped(_youTurn);
        _arrowKept = arrow is { } left ? (left, _youTurnTrack, guidance.HowManyPathsAway, guidance.IsHeadingSameWay) : null;
        if (arrow is { } kept)
            _logger.LogDebug("[YouTurn] AutoSteer off with the U-turn arrow set {Side}: kept for pass {Pass} going the same way",
                kept ? "left" : "right", guidance.HowManyPathsAway);
    }

    /// <summary>Drop a planned turn so the next tick plans again.</summary>
    public void DiscardPlanned()
    {
        YouTurnStateMachine.DiscardPlannedTurn(_youTurn);
        _drive?.TurnDropped(_youTurn);
    }

    /// <summary>The track of this cycle: a different one drops what was planned on the old.</summary>
    public void OnTrack(Models.Track.Track? track)
    {
        // Another track (or none: the field closed). The turn, the pass it lands on and the snake
        // order were the old track's; kept, they started a turn mid-field on the new one and
        // landed on the old pass number. AgOpenGPS resets the U-turn on a track change
        // (FormBuildTracks: yt.ResetYouTurn).
        double passSpacing = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        double toolReach = YouTurnCreationService.HardReach(_configStore);
        double frontReach = YouTurnCreationService.FrontToolPlanFor(_configStore).Reach;
        int trailedSwing = YouTurnCreationService.TrailedSwingStamp(_configStore);
        bool passesOverLow = _configStore.Tool.MayPassOverLowObstacles;
        double nearCrop = YouTurnCreationService.NearCropStamp(_configStore);
        bool teardrop = YouTurnCreationService.TeardropOn(_configStore);
        if (!ReferenceEquals(track, _youTurnTrack))
        {
            _youTurnTrack = track;
            _youTurnTrackPoints = track?.Points;
            _youTurnPassSpacing = passSpacing;
            _youTurnToolReach = toolReach;
            _youTurnFrontReach = frontReach;
            _youTurnTrailedSwing = trailedSwing;
            _youTurnPassesOverLow = passesOverLow;
            _youTurnNearCrop = nearCrop;
            _youTurnTeardrop = teardrop;
            _arrowKept = null;
            _youTurnStateMachine.ForgetTrack(_youTurn);
            _drive?.Forget(_youTurn);
        }
        else if (track != null
            && (!ReferenceEquals(track.Points, _youTurnTrackPoints) || Math.Abs(passSpacing - _youTurnPassSpacing) > 1e-6))
        {
            // (With no track there are no passes to forget: the spacing is first noted with a track.)
            // The same track with its line moved (Reference Line Nudge, a trimmed end), or with
            // its passes laid at another spacing (the implement's width or the overlap changed):
            // pass N is another strip of ground now, so what was found out about each pass (worked,
            // open at this end, an end with no turn) and the snake order go, and a turn planned but
            // not yet driven is planned again. Kept, the snake turned past the clean passes of the
            // moved line (Tapada da Casa). Fork only.
            _arrowKept = null;
            _youTurnTrackPoints = track?.Points;
            _youTurnPassSpacing = passSpacing;
            _youTurnToolReach = toolReach;
            _youTurnFrontReach = frontReach;
            _youTurnTrailedSwing = trailedSwing;
            _youTurnPassesOverLow = passesOverLow;
            _youTurnNearCrop = nearCrop;
            _youTurnTeardrop = teardrop;
            _youTurnStateMachine.ForgetPassStatus(_youTurn);
        }
        else if (track != null && (Math.Abs(toolReach - _youTurnToolReach) > 1e-6 || Math.Abs(frontReach - _youTurnFrontReach) > 1e-6
            || trailedSwing != _youTurnTrailedSwing || passesOverLow != _youTurnPassesOverLow || Math.Abs(nearCrop - _youTurnNearCrop) > 1e-6
            || teardrop != _youTurnTeardrop))
        {
            // The passes are where they were (the same spacing), but the implement reaches
            // further to one side or less far: its offset changed, or its width and the overlap
            // by the same amount. A turn planned but not yet driven was kept clear of a hard
            // fence or a hard obstacle by the old reach, so it is planned again; the order and
            // what was found about each pass still hold. The same when turns are planned for
            // another point of the rig: the pivot, or a front implement's centre (its reach ahead
            // changed, or the operator's choice), and when their exit is swung wide for a trailed
            // implement or no longer, or for one of other lengths. And when the implement passes over
            // low obstacles (a ditch) or no longer: the turn kept it off them, or did not. And when turns
            // are moved towards the crop or no longer (U-turns near the crop), or the implement is to be
            // straight on the next pass for another distance before the crop (the line entry's straight:
            // the turn was moved as near as the old one let it), or the turn is steered otherwise (the
            // steering's settings, the tractor's, the implement's place: Sourcery on fork #466). And when a teardrop may take a turn's place
            // at an obstacle or no longer (Teardrop U-turn at obstacles, or Fork Extras' U-turn tab; Sourcery
            // on fork #413: a teardrop planned stayed after the setting went off). Fork only.
            _youTurnToolReach = toolReach;
            _youTurnFrontReach = frontReach;
            _youTurnTrailedSwing = trailedSwing;
            _youTurnPassesOverLow = passesOverLow;
            _youTurnNearCrop = nearCrop;
            _youTurnTeardrop = teardrop;
            if (!_youTurn.IsExecuting) YouTurnStateMachine.DiscardPlannedTurn(_youTurn);
        }
    }

    /// <summary>The skip pattern changed (the host loop, taken at the cycle's start).</summary>
    public void ResetSnake()
    {
            // Rebuilt by the state machine on the next turn (HandleSnakeCreation).
            _youTurn.SnakeSequence = null;
            _youTurn.SnakeIndex = -1;
            // A planned turn aims at the pass the old skip chose: drop it so the next tick
            // plans for the new one (AgOpenGPS cboxpRowWidth: ResetCreatedYouTurn unless
            // triggered, #410). A turn already being driven is left alone.
            if (!_youTurn.IsExecuting) DiscardPlanned();
    }

    /// <summary>The U-turn switch and a direction asked for, into the working state.</summary>
    public void Mirror(bool youTurnEnabled, bool? nextUTurnDirectionOverride)
    {
        // YouTurn working state is cycle-owned — no cross-thread writers.
        // TriggerManual (manual U-turn) and ClearState (field close / track
        // deselect) run on the cycle thread via intents drained above.
        // Mirror the user's YouTurn-enabled toggle into the cycle-owned working
        // state so the YouTurnSnapshot.IsEnabled flag (and therefore
        // State.YouTurn.IsEnabled, used by the distance-to-trigger widget's
        // visibility predicate) tracks the toggle. Without this the snapshot
        // always reports IsEnabled=false because nothing else writes the
        // working-state flag, hiding the distance widget on every cycle.
        _youTurn.IsEnabled = youTurnEnabled;

        // Mirror the UI's direction override (one-shot) into the cycle's
        // working state. Only overwrite when the UI posted a new value —
        // otherwise an unconsumed override (set on a prior cycle, not yet
        // consumed because the tractor isn't in turn-creation range) survives.
        if (nextUTurnDirectionOverride.HasValue)
            _youTurn.NextUTurnDirectionLeftOverride = nextUTurnDirectionOverride;
    }

    /// <summary>
    /// This fix's U-turn: a manual turn asked for, the automatic tick, or the checks of a turn
    /// being driven, and their sounds. Before the guidance: completing a turn moves the pass the
    /// guidance steers to.
    /// <para>Fork only: <paramref name="cropEndLine"/> is where the crop ends (the headland line), the
    /// line the fork's end-of-pass checks measure from; <paramref name="planningBudget"/> this cycle's
    /// time for the snake's search; <paramref name="timeLapse"/> the simulator's time-lapse (an end
    /// with no turn is not tried again ten times as often); <paramref name="onWayOntoLine"/> a way
    /// onto the line (to the start of the pass, an S beside a hard fence) being driven: no automatic
    /// turn is planned meanwhile.</para>
    /// </summary>
    public YouTurnEffects? Tick(bool? manualYouTurn, bool autoSteerEngaged, bool youTurnEnabled,
        Position pos, double driftedEasting, double driftedNorthing,
        Models.Track.Track? track, Boundary? boundary, List<Vec3>? turnLine, List<Vec3>? workHeadland,
        int uTurnSkipRows, bool isSkipWorkedMode, double headlandCalculatedWidth, double headlandDistanceConfig,
        bool isAlternateSkipMode, bool contourOn, PathPlanning.RecordedRouteGuide? recordedPath,
        GuidanceWorkingState guidance,
        List<Vec3>? cropEndLine, TimeSpan? planningBudget, double timeLapse, bool onWayOntoLine,
        out bool hasValidHeadlandLine, out bool hasTickableTrack, out YouTurnStateMachine.TickContext tickCtx)
    {
        // ── Phase C C4/C6: YouTurn state machine on the cycle worker ───
        // Two entry points, both running here on the background thread
        // against the cycle-owned _youTurn / _guidanceWorking POCOs:
        //   • Manual trigger via intent (C6 — drained above).
        //   • Auto tick, gated on autosteer + track + youturn-enabled +
        //     valid headland (matches pre-C4 MVM guards).
        // Snapshots built later in the cycle; the VM mirrors them back
        // via ApplyGpsCycleResult on the UI thread.
        YouTurnEffects? youTurnTickEffects = null;
        hasValidHeadlandLine = turnLine != null && turnLine.Count >= 3;
        // No U-turns in contour mode (AgOpenGPS DisableYouTurnButtons).
        hasTickableTrack = track != null && track.Points.Count >= 2 && !contourOn && recordedPath == null;

        // The search planner, switched on: its inputs kept this fix's, and the tractor on its stretch.
        // Fork only: the planner read on either side of Follow; the same object both times is the one Follow found the
        // place with (a planner is never published again once replaced), else the place may be an older planner's and
        // none is kept for this fix (HerePlanner).
        var plannerBeforeFollow = _planner?.Planner;
        _planner?.Follow(boundary, track, workHeadland, guidance, driftedEasting, driftedNorthing,
            locate: hasTickableTrack && !_youTurn.IsExecuting, working: autoSteerEngaged);
        HerePlanner = _planner is { Here: not null } && ReferenceEquals(plannerBeforeFollow, _planner.Planner)
            ? plannerBeforeFollow
            : null;

        var tickPosition = pos with { Easting = driftedEasting, Northing = driftedNorthing };
        // An open curve whose ends face each other turns at the opening between them as at a
        // headland: the U-turn gets the field with that opening as a virtual boundary (#694).
        var turnField = hasTickableTrack && hasValidHeadlandLine
            ? CurveEndTurnField(track!, boundary, turnLine, OpeningTurnRoom())
            : null;
        tickCtx = new YouTurnStateMachine.TickContext(
            tickPosition,
            track,
            turnField?.Boundary ?? boundary,
            turnField?.HeadlandLine ?? turnLine,
            uTurnSkipRows,
            isSkipWorkedMode,
            headlandCalculatedWidth,
            headlandDistanceConfig,
            isAlternateSkipMode,
            _isPointCovered,
            workHeadland,
            // Fork only: the fork's end-of-pass checks measure from where the crop ends.
            turnField?.HeadlandLine ?? cropEndLine,
            PlanningBudget: planningBudget,
            // Fork only: the time-lapse's cycles come ten times as fast; an end with no turn is not
            // tried again ten times as often.
            TimeLapse: timeLapse);

        // With the search planner switched on and a field and a track to plan in, the drive is the planner's
        // (PlannedDrive), every fix: the automatic turn, the button's, and what the operator is told. Never both: a
        // turn the present method started (the button with nothing to plan in) is the present method's to its end,
        // and a turn of the drive's is the drive's to its end.
        // Whether the planner is made, read once before the drive ticks (fork only: PlannerMakesTheTurns below): by the
        // place Follow found the tractor at with it, not by the planner itself. The planner is made on its service's
        // worker, so one made between Follow and here had no place for this fix, and the guards then took the planner's
        // look with nothing to look from: neither guard looked for an obstacle that fix (Sourcery's fifteenth review of
        // fork #678). Follow locates the tractor whenever it is given a track to steer on and no turn is being driven.
        // A planner replaced while Follow looked leaves none for this fix (HerePlanner, the sixteenth review).
        bool plannerMade = HerePlanner != null;
        // Fork only: whether one of the drive's own turns was being driven as this fix began. Follow found no place for
        // the fix that turn ends on (a turn was being driven), so HerePlanner is none then, and the planner that made the
        // turn still makes the next one (PlannerMakesTheTurns below).
        bool driveWasTurning = _drive is { Turning: true };
        bool toTheDrive = _drive != null && (_drive.Turning || (_planner!.HasInputs && !_youTurn.IsExecuting));
        if (toTheDrive)
        {
            youTurnTickEffects = _drive.Tick(in tickCtx, manualYouTurn, autoSteerEngaged, hasTickableTrack,
                youTurnEnabled && hasValidHeadlandLine, guidance, _youTurn, _planner);
        }
        else
        {
            // Manual trigger — runs even when the auto gate would fail (e.g., YouTurn
            // toggle off). TriggerManual enforces its own preconditions (autosteer +
            // track + no turn already in progress) and sets a status message otherwise.
            if (manualYouTurn.HasValue && hasTickableTrack)
            {
                // IsHeadingSameWay is computed fresh by the state machine each tick;
                // HowManyPathsAway and NudgeOffset are already authoritative on
                // _guidanceWorking (D3 — SetActiveTrack writes directly).
                youTurnTickEffects = _youTurnStateMachine.TriggerManual(manualYouTurn.Value, autoSteerEngaged, in tickCtx, guidance, _youTurn);
            }
            else if (manualYouTurn.HasValue)
            {
                // No line to turn on (no track, contour, a recorded path): the press is answered too. Fork only.
                youTurnTickEffects = new YouTurnEffects { StatusMessage = YouTurnEffects.NoLineForManualTurn, TellOperator = true };
            }

            // The arrow's side kept when AutoSteer went off, for the end it was for (fork only).
            if (autoSteerEngaged && _arrowKept is { } kept)
            {
                _arrowKept = null;
                if (ReferenceEquals(kept.Track, track) && kept.Pass == guidance.HowManyPathsAway
                    && kept.SameWay == guidance.IsHeadingSameWay && !_youTurn.IsExecuting)
                {
                    _youTurn.NextUTurnDirectionLeftOverride ??= kept.Left;
                    _logger.LogDebug("[YouTurn] AutoSteer on again on pass {Pass}: the U-turn arrow's side ({Side}) goes into the turn",
                        kept.Pass, kept.Left ? "left" : "right");
                }
            }

            // Not while the way to the start of the pass is driven: the tractor crosses the headland
            // along it, and a turn would be planned for where it heads now (fork only).
            bool autoTick = _drive == null && autoSteerEngaged && hasTickableTrack
                && youTurnEnabled && hasValidHeadlandLine && !onWayOntoLine;
            // A cycle without the automatic tick still counts: a search or a build stopped for the cycle's
            // time goes on only in the very next GPS cycle, not after AutoSteer was off for a while with the
            // tractor driven on (Sourcery on fork #324; fork only).
            if (!autoTick)
                _youTurnStateMachine.CycleWithoutTick();
            if (autoTick)
            {
                _youTurn.YouTurnCounter++;

                var autoEffects = _youTurnStateMachine.Tick(in tickCtx, guidance, _youTurn);
                // If a manual trigger already set effects this cycle, keep those —
                // state-machine branches make the auto tick a no-op mid-turn anyway.
                youTurnTickEffects ??= autoEffects;
            }
            else if (autoSteerEngaged && hasTickableTrack && _youTurn.IsExecuting)
            {
                // A manual turn is executing but the auto tick is gated off (no headland —
                // manual turns don't need one — or the YouTurn toggle off). Still run the
                // completion checks, or the turn never completes and the tractor is left
                // without steering (#163).
                youTurnTickEffects ??= _youTurnStateMachine.TickExecutingTurn(in tickCtx, guidance, _youTurn);
            }
        }

        TurnsByTheDrive = toTheDrive;
        // The fix one of the drive's turns ends on is still the planner's (fork only): with no place found for it,
        // it counted as none, the pass was bent round the Go around obstacles beside the tractor for that fix, and the
        // bend's pin kept it bent until the obstacle was passed (GpsPipelineService.SetGoAroundByThePlanner): the
        // tractor was steered along the bend while the planner turned at the end of its stretch, its next turn was
        // passed without being joined ("past the end of this pass, at an obstacle"), and the net under the bend took
        // AutoSteer off just after a way round (the farm jobs on 13 Dec 2026, R11 to R44). Only a turn the planner
        // started from a place it found (_turnStartedBy), and only with a planner made now, which makes the next turn: a
        // planner made again under the turn keeps that fix the planner's (Sourcery's second review of fork #679: one bent
        // fix sets a pin that keeps the passes bent until its obstacle is passed), and one still being made leaves it
        // bent, as any fix with no planner made. No planner's place is taken for that fix either way (HerePlanner is
        // none), so neither its look nor the replaced one's walks the pass then, and the off-line net runs (Sourcery's
        // first review: the replacement was taken for the planner of the turn).
        bool turnEndedHere = driveWasTurning && _drive is { Turning: false } && _turnStartedBy != null
            && _planner!.Planner != null;
        if (_drive is { Turning: true }) { if (!driveWasTurning) _turnStartedBy = HerePlanner; }
        else _turnStartedBy = null;
        PlannerMakesTheTurns = _drive is { Turning: true }
            || (toTheDrive && (plannerMade || turnEndedHere) && youTurnEnabled && hasValidHeadlandLine && hasTickableTrack);

        // U-turn sounds (#110); the audio service gates them on the U-turn sound setting.
        if (youTurnTickEffects?.TurnCreationFailedSound == true) _audioService.Play(SoundEffect.UTurnTooClose);
        if (youTurnTickEffects?.ApproachAlarmSound == true) _audioService.Play(SoundEffect.YouTurnApproach);

        return youTurnTickEffects;
    }

    /// <summary>
    /// The U-turn switch, this fix: switched off, a turn planned ahead is dropped, the one being driven left to finish
    /// (#1147). True when one was dropped.
    /// </summary>
    /// <param name="canFinish">A turn being driven can go on: AutoSteer engaged, on a line that takes turns (with contour
    /// on, or a recorded path played, nothing drives it: dropped).</param>
    public bool OnYouTurnSwitch(bool youTurnEnabled, bool canFinish)
    {
        bool cleared = false;
        // Switching automatic U-turns off stops the planning of further turns. A turn planned
        // ahead is dropped, so it does not linger on the map. The turn being driven is left
        // alone: it finishes and lands on its pass, as a manual turn does with the switch off
        // (PlannedDrive.Tick, TickExecutingTurn above), and AutoSteer stays on. Dropped, the
        // line went back to the pass the turn left and AutoSteer steered the tractor to it
        // across the headland, 125 m with a turn 19 passes over (#1147). Many operators drive
        // with the switch off and turn with the buttons: it is a mode, not a stop; a turn is
        // stopped with AutoSteer off or the wheel. AgOpenGPS (btnAutoYouTurn, ResetYouTurn)
        // drops the turn too, and steers onto the next pass: a short move with its turns one
        // pass over. Only on the on→off edge: clearing every cycle while off killed manual
        // turns the moment they were made.
        // Fork only: a turn being driven that nothing can finish (canFinish: contour on, a recorded
        // path played, AutoSteer off) is dropped, or it would stay on the map.
        if (!youTurnEnabled && _youTurnWasEnabled)
        {
            _youTurnStateMachine.OnYouTurnSwitchedOff();
            _drive?.SwitchedOff();
        }
        if (!youTurnEnabled && _youTurnWasEnabled && _youTurn.IsExecuting && canFinish)
        {
            _logger.LogInformation("[YouTurn] Automatic U-turns switched off: the turn being driven is finished first"); // fork only
        }
        else if (!youTurnEnabled && _youTurnWasEnabled
            && (_youTurn.IsTriggered || _youTurn.IsExecuting || _youTurn.TurnPath != null))
        {
            _logger.LogInformation("[YouTurn] Automatic U-turns switched off: the turn {What} is dropped",
                _youTurn.IsExecuting ? "being driven" : "planned"); // fork only
            YouTurnStateMachine.ClearState(_youTurn);
            _drive?.TurnDropped(_youTurn);
            cleared = true;
        }
        _youTurnWasEnabled = youTurnEnabled;

        return cleared;
    }

    /// <summary>The turn being driven is the planner's.</summary>
    public bool PlannerTurning => _drive is { Turning: true };

    /// <summary>
    /// Whether this fix's turns were the search planner's to make, as the last <see cref="Tick"/> left them: one of
    /// its turns driven, or the tick handed to it with the planner made (not still being made after an edit, nor
    /// refused), automatic U-turns on, a turn line and a track it turns on. The planner counts once the tick has found
    /// the tractor's place with it (its link's <c>Here</c>, before the drive ticks), so one its worker makes after that
    /// counts from the next tick, as the drive takes it then (Sourcery's fifteenth review of fork #678). The fix one
    /// of its turns ends on, with no place found for it, still counts for the planner that made the turn. What
    /// <c>GoAroundPasses.ByThePlanner</c> follows (fork only).
    /// </summary>
    public bool PlannerMakesTheTurns { get; private set; }

    /// <summary>
    /// The last <see cref="Tick"/> handed this fix's turns to the search planner's drive, so a turn path it left is the
    /// planner's, not the method's before it (a turn that method started is its own to its end). Fork only: the
    /// pipeline stamps the planner's turns with the obstacles (Sourcery's third review of fork #677).
    /// </summary>
    public bool TurnsByTheDrive { get; private set; }

    /// <summary>The guidance ran off the end of the turn before the state machine's checks completed it.</summary>
    public YouTurnEffects CompleteFromGuidance(in YouTurnStateMachine.TickContext tickCtx, GuidanceWorkingState guidance) =>
        _drive is { Turning: true }
            ? _drive.CompleteFromGuidance(in tickCtx, guidance, _youTurn)
            : _youTurnStateMachine.CompleteFromGuidance(in tickCtx, guidance, _youTurn);

    /// <summary>The drive with the search planner (its state, for tests); null with the planner off.</summary>
    public PlannedDrive? Drive => _drive;

    /// <summary>The turn for the cycle's snapshot.</summary>
    public YouTurnSnapshot Snapshot(bool justCompleted) => BuildYouTurnSnapshot(_youTurn, justCompleted);

    private static YouTurnSnapshot BuildYouTurnSnapshot(YouTurnWorkingState src, bool justCompleted) => new()
    {
        IsEnabled = src.IsEnabled,
        IsTriggered = src.IsTriggered,
        IsExecuting = src.IsExecuting,
        TurnPath = src.TurnPath,
        PathIndex = src.PathIndex,
        ArcStart = src.ArcStart,
        TurnAtObstacle = src.TurnAtObstacle,
        TurnAtObstacleIndex = src.TurnAtObstacleIndex,
        IsTurnLeft = src.IsTurnLeft,
        LastTurnWasLeft = src.LastTurnWasLeft,
        DistanceToHeadland = src.DistanceToHeadland,
        DistanceToTrigger = src.DistanceToTrigger,
        NextTrack = src.NextTrack,
        LastCompletionPosition = src.LastCompletionPosition,
        HasCompletedFirstTurn = src.HasCompletedFirstTurn,
        YouTurnCounter = src.YouTurnCounter,
        WasHeadingSameWayAtTurnStart = src.WasHeadingSameWayAtTurnStart,
        NextTrackTurnOffset = src.NextTrackTurnOffset,
        ReturnPassTargetPath = src.ReturnPassTargetPath,
        SnakeSequence = src.SnakeSequence,
        SnakeIndex = src.SnakeIndex,
        AltSign = src.AltSign,
        AltBaseWidth = src.AltBaseWidth,
        AltWidth = src.AltWidth,
        AltTurnSkips = src.AltTurnSkips,
        AltPrevBig = src.AltPrevBig,
        CurrentZone = src.CurrentZone,
        NextUTurnDirectionLeftOverride = src.NextUTurnDirectionLeftOverride,
        JustCompleted = justCompleted,
    };

    // How deep a strip past A and B the U-turn has in a curve's opening (CurveEndOpening): room for
    // the turn itself, twice its radius, and the distance from boundary it keeps from that virtual
    // fence; not the headland's width, since the turn is made at the turn line whatever the headland
    // (with none, the strip was the 4 m U-turn distance and no turn fitted there).
    private double OpeningTurnRoom()
    {
        var g = _configStore.Guidance;
        return 2 * YouTurnCreationService.PlannedTurnRadius(_configStore) + Math.Max(0, g.UTurnDistanceFromBoundary);
    }

    // The U-turn's field for a curve whose ends face each other, kept until the track, its
    // points, the boundary, the headland or its width change (CurveEndOpening, #694).
    private (Models.Track.Track? Track, List<Vec3>? Points, int Count, Boundary? Boundary, List<Vec3>? Headland, double Width) _turnFieldKey;
    private CurveEndOpening.TurnField? _turnField;

    private CurveEndOpening.TurnField? CurveEndTurnField(Models.Track.Track track, Boundary? boundary,
        List<Vec3>? headlandLine, double headlandWidth)
    {
        var key = (track, track.Points, track.Points.Count, boundary, headlandLine, headlandWidth);
        if (!ReferenceEquals(key.track, _turnFieldKey.Track) || !ReferenceEquals(key.Points, _turnFieldKey.Points)
            || key.Count != _turnFieldKey.Count || !ReferenceEquals(boundary, _turnFieldKey.Boundary)
            || !ReferenceEquals(headlandLine, _turnFieldKey.Headland) || headlandWidth != _turnFieldKey.Width)
        {
            _turnFieldKey = key;
            _turnField = track.Points.Count > 2 && !track.IsClosed && !track.IsPivot
                ? CurveEndOpening.Build(track.Points, boundary, headlandLine, headlandWidth)
                : null;
        }
        return _turnField;
    }

    /// <summary>The pass a planned or driven U-turn lands on, if one is planned.</summary>
    public int? TurnTargetPass() =>
        _youTurn.TurnPath is { Count: > 0 } ? _youTurn.ReturnPassTargetPath ?? _youTurn.PlannedNextPath : null;

    // Returns the synthetic headland line (inset of the outer boundary) plus
    // the inset distance, recomputing only when the boundary reference or the
    // relevant config values change. Called only from the cycle worker thread.
    public (List<Vec3>? Line, double Inset) GetOrComputeSyntheticHeadland(Boundary boundary)
    {
        var guidanceConfig = _configStore.Guidance;
        // AgOpen CTurn.BuildTurnLines: turn line = fence inset by uturnDistanceFromBoundary
        // ONLY (no turn-radius inset). A deeper inset would push a fence-hugging boundary
        // pass outside the "in-turn-bounds" polygon and it would never arm; the turn radius
        // is accounted for by MoveTurnInsideTurnLine fitting the arc, not by pre-insetting
        // this line.
        double inset = guidanceConfig.UTurnDistanceFromBoundary;
        double configKey = inset;

        if (ReferenceEquals(boundary, _syntheticHeadlandSourceBoundary)
            && Math.Abs(configKey - _syntheticHeadlandConfigKey) < 1e-9)
        {
            return (_syntheticHeadlandLine, _syntheticHeadlandInsetUsed);
        }

        var outerPoints = boundary.OuterBoundary!.Points
            .Select(p => new Vec2(p.Easting, p.Northing))
            .ToList();
        var inwardOffset = _syntheticHeadlandOffset.CreateInwardOffset(outerPoints, inset);
        _syntheticHeadlandLine = (inwardOffset != null && inwardOffset.Count >= 3)
            ? _syntheticHeadlandOffset.CalculatePointHeadings(inwardOffset)
            : null;
        _syntheticHeadlandSourceBoundary = boundary;
        _syntheticHeadlandConfigKey = configKey;
        _syntheticHeadlandInsetUsed = inset;
        _logger.LogDebug("[YouTurn] Synthesized turn line (no user headland): inset={I:F1}m (uturnDistanceFromBoundary), pts={P}",
            inset, _syntheticHeadlandLine?.Count ?? 0);
        return (_syntheticHeadlandLine, _syntheticHeadlandInsetUsed);
    }

}
