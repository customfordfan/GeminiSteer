// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.YouTurn;

using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// Drives the YouTurn state machine: zone tracking, distance-to-headland, turn creation
/// gating, trigger detection, reset on overshoot, and completion. Mutates
/// <see cref="YouTurnState"/> and <see cref="GuidanceState"/> directly; returns an
/// <see cref="YouTurnEffects"/> describing the side-effects the caller must apply
/// (map updates, guidance state reset, status message).
/// </summary>
public sealed partial class YouTurnStateMachine
{
    // Turn-creation window: only consider creating a turn when the tractor is this far
    // from the headland (raycast distance to the turn line).
    //
    // Min stays a "too late to start a smooth turn" guard. Max is large so the turn is
    // plotted as soon as the upcoming turn-line crossing is ahead — i.e. right after the
    // previous turn completes and the tractor settles onto the new pass — matching current
    // AgOpenGPS (its distance-to-turn readout tracks a turn that is plotted across the whole
    // pass, not one built only near the boundary). This is safe because the turn ENTRY is the
    // track × turn-line crossing (fixed geometry; see YouTurnCreationService "find crossing"),
    // so an early plot yields the identical path. The raycast returns double.MaxValue when no
    // crossing lies ahead, so "no turn ahead" is still naturally excluded by this upper bound.
    // 2000 m comfortably exceeds any real field pass while staying below that no-hit sentinel.
    private const double MinDistanceToCreate = 10.0;
    private const double MaxDistanceToCreate = 2000.0;

    // Alignment tolerance around the AB line direction (forward or reverse) for turn gating.
    // ~20 degrees. Wider tolerances risk creating turns while mid-turn when heading swings.
    private static readonly double AlignmentTolerance = Math.PI / 9;

    // A tractor this close to the planned path, heading along it, is on the path and the
    // turn starts (#306). The entry leg is the current pass itself, so the tractor joins it
    // wherever it is when the turn is armed; an exact rendezvous with the path's first point
    // was never needed.
    private const double OnPathLateralMeters = 1.5;

    // Completion thresholds.
    // ClosestApproachThreshold: if the tractor was this close to the end
    // point and starts moving away, the turn is complete. This is more
    // robust than a fixed radius check because it works at any speed/GPS rate.
    private const double ClosestApproachThreshold = 5.0;
    private const double CompletionMinTraveledMeters = 5.0;

    private readonly YouTurnCreationService _creation;
    // U-turn sound latches (AgOpenGPS turnTooCloseTrigger / isBoundAlarming) (#110).
    // _missedSounded: a missed turn sounds once (#570). Not re-armed by a new plan, which a
    // missed turn is followed by at once: only when a turn starts or U-turn is switched off.
    // _creationFailSounded: re-armed by a turn still planned when the cycle ends (Tick), not by
    // one built and dropped within it (fork only, see Tick).
    private bool _creationFailSounded, _approachAlarmed, _missedSounded;
    /// <summary>The AB line heading last logged (rad), so its debug line is written when it changes.</summary>
    private double _loggedAbHeading = double.NaN;
    private (TractorZone Zone, bool Aligned, bool InRange)? _loggedZone; // the zone line last written
    private double _loggedZoneDistance;
    private const double ZoneLogStep = 10.0; // m
    // The way along the pass the planned turn was built for (TURNED ROUND in Tick).
    private bool? _plannedSameWay;
    private readonly YouTurnPathingService _pathing;
    private readonly PolygonIndexCache _headlandIndex = new(); // the zone test, every GPS cycle
    private readonly ILogger _logger; // holdable: see YouTurnLog
    private readonly ConfigurationStore _configStore;

    // The snake's worked-pass test samples a pass across the whole field, so each pass is
    // decided once per plan and per turn, not on every cycle: a finished field plans no turn
    // and would otherwise test every pass again on each cycle. Cleared when the snake is
    // planned again, a turn completes, or the track, nudge or cultivated area changes.
    private readonly Dictionary<int, bool> _coveredPasses = new();
    // The passes not worked that have crop to work (PassesWithCropLeft), kept with _coveredPasses.
    private readonly Dictionary<int, bool> _cropLeft = new();
    private (List<int>? Plan, Models.Track.Track? Track, double Nudge, Boundary? Boundary, IReadOnlyList<Vec3>? Headland) _coveredPassesKey;

    // Of the passes worked on the whole, the ones still to do at the end ahead
    // (YouTurnPathingService.IsPassOpenAtThisEnd), decided once per end: for the pass the tractor
    // is on and its direction, cleared with _coveredPasses. Fork only.
    private readonly Dictionary<int, bool> _openAtEnd = new();
    private (int Pass, bool SameWay) _openAtEndKey;

    // Of the passes still to do on the whole, the ones whose piece at the end ahead is done
    // (YouTurnPathingService.IsPieceDoneAtThisEnd: a bay cuts the pass), decided once per end and
    // cleared with _openAtEnd. Fork only.
    private readonly Dictionary<int, bool> _doneAtEnd = new();

    // Where the last turns driven landed (fork only): the pass, the way the tractor then went on it,
    // the turn's last point, where the unworked crop the turn reached there lay (YouTurnPathingService.
    // UnworkedPointsReached; null with nothing to judge) and how many landings there in a row found
    // that same ground still unworked and none besides it. A turn the snake builds that lands there
    // again, on ground already worked or on the same unworked ground twice over, is dropped
    // (TurnRepeatsLanding). Forgotten with the track, when its line moves, and when the field the
    // ground was judged in changes (_landingsFieldStamp: the boundary, the headland, the obstacles).
    private readonly List<Landing> _landings = new();
    private readonly record struct Landing(Models.Track.Track Track, int Pass, bool SameWay, double East, double North,
        IReadOnlyList<Vec2>? Unworked, int Fruitless);
    private const int LandingsKept = 8;
    private long _landingsFieldStamp;

    /// <summary>
    /// A point of the unworked ground a turn reaches this close to one found at the landing before
    /// is the same ground, m: the two turns are not the same path, and their points lie a step apart.
    /// </summary>
    private const double SameGroundDistance = 2.0;

    /// <summary>
    /// Landings in a row on the same unworked ground, none of it painted in between, after which the
    /// snake does not land there again (<see cref="TurnRepeatsLanding"/>): one more than once, so a
    /// piece driven with the sections off by hand is still turned onto again. Fork only.
    /// </summary>
    private const int FruitlessLandingsAllowed = 1;

    /// <summary>A turn ending this close to where one ended before lands at the same place, m.</summary>
    private const double SameLandingDistance = 30.0;

    // The passes whose turn at the end ahead would land where a turn landed before, on worked
    // ground, or on a piece of the pass that is worked as far as its next end
    // (TurnLandsOnWorkedPiece): worked at this end. Decided once per end, cleared with _openAtEnd.
    // Fork only.
    private readonly HashSet<int> _repeatAtEnd = new();

    // Which way the last turn stepped across the field (+1 to a higher pass, -1 lower) and on
    // which track (by name: a nudge or edit makes a new Track). A normal turn keeps stepping that
    // way, as AgOpenGPS does by flipping isTurnLeft after each turn, so the work goes on across
    // the field and a swapped turn (the U-turn arrow) carries on to the new side (#523).
    private int _lastStep;
    private string? _lastStepTrack;
    private int _lastStepPass; // the pass that turn landed on

    // A pass already worked driven back along from a dead end (phase 2b of the way through the
    // headland; fork only): the U-turn at its far end goes onto Then, still to do, whatever the skip
    // mode. Failed: that turn was not made there, and the skip mode's is looked for. Kept until a turn
    // is completed or the tractor is on another pass or track (DriveBackAlong).
    private readonly record struct BackAlong(Models.Track.Track Track, int Pass, bool SameWay, int Then, bool Failed);
    private BackAlong? _backAlong;

    // The obstacles as they were when the planned turn was made (ObstacleStamp). A turn is
    // planned up to 2 km ahead, so one is nearly always planned: an obstacle changed to U-turn
    // or added after that was driven through, and one changed to drive through still turned.
    private long _plannedObstacleStamp;
    // Each obstacle's own fingerprint then (ObstacleStamps), to tell the obstacles changed under the turn from the ones
    // it was made with (ObstacleChangedUnderTurn). Fork only.
    private long[] _plannedObstacles = Array.Empty<long>();

    // The steering the planned turn was made for: the U-turn radius, and the wheelbase and Max Steer Angle that
    // give the tightest turn AutoSteer steers (RadiusTighterThanSteered). A turn is planned up to 2 km ahead,
    // so one is nearly always planned: the radius set tighter, or Max Steer Angle set lower, after that left
    // the old turn planned, and it was driven. Null: a turn this machine did not plan. Fork only.
    private readonly record struct SteeringStamp(double UTurnRadius, double Wheelbase, double MaxSteerAngle);
    private SteeringStamp? _plannedSteering;
    private SteeringStamp SteeringNow() =>
        new(_configStore.Guidance.UTurnRadius, _configStore.Vehicle.Wheelbase, _configStore.Vehicle.MaxSteerAngle);
    // The steering as this cycle (or this press of the U-turn button) first read it, before its check of the
    // radius and before anything is built: the stamp of a turn taken in it. The settings are changed from another
    // thread, and a build takes up to a quarter of a second: stamped with the settings as they were once the turn
    // was built, a turn built while one changed was kept as made for the new ones. Stamped with what was read
    // first, it is behind the settings then, and is dropped at the next look (Sourcery on fork #574). Fork only.
    private SteeringStamp _cycleSteering;

    /// <summary>
    /// The turn planned was made for another steering than the settings give now: it is dropped, to be planned
    /// again or refused (<see cref="RadiusTighterThanSteered"/>). True when dropped. Fork only.
    /// </summary>
    private bool DropTurnOfAnotherSteering(YouTurnWorkingState turn, YouTurnEffects effects)
    {
        if (_plannedSteering is not { } planned) return false;
        var now = SteeringNow();
        if (planned == now) return false;
        _logger.LogInformation("[YouTurn] The U-turn radius or the steering changed since the turn was planned (radius {WasR:0.0#} -> {R:0.0#} m, wheelbase {WasW:0.0#} -> {W:0.0#} m, Max Steer Angle {WasA:0.#} -> {A:0.#}°) - planning it again",
            planned.UTurnRadius, now.UTurnRadius, planned.Wheelbase, now.Wheelbase, planned.MaxSteerAngle, now.MaxSteerAngle);
        DiscardPlannedTurn(turn);
        effects.SyncTurnPathToMap = true;
        effects.SyncNextTrackToMap = true;
        return true;
    }

    public YouTurnStateMachine(
        YouTurnCreationService creation,
        YouTurnPathingService pathing,
        ILogger<YouTurnStateMachine> logger,
        ConfigurationStore configStore)
    {
        _creation = creation;
        _pathing = pathing;
        _logger = YouTurnLog.Holdable(logger);
        _configStore = configStore;
    }

    /// <summary>The passes bent round Go around obstacles the planner plans from (<see cref="YouTurnCreationService.GoAround"/>).</summary>
    public Track.GoAroundPasses GoAround => _creation.GoAround;

    /// <summary>
    /// Per-cycle inputs for the state machine. Immutable snapshot — the state machine
    /// reads these but does not retain references beyond a single call.
    /// </summary>
    public readonly record struct TickContext(
        Position CurrentPosition,
        Models.Track.Track? SelectedTrack,
        Boundary? Boundary,
        IReadOnlyList<Vec3>? HeadlandLine,
        int UTurnSkipRows,
        bool IsSkipWorkedMode,
        double HeadlandCalculatedWidth,
        double HeadlandDistance,
        bool IsAlternateSkipMode = false, // AgOpenGPS SkipMode.Alternative (#111)
        Func<double, double, bool>? IsPointCovered = null, // the job's coverage: worked passes on the map
        // The operator's headland line, for the warning that a turn leaves its pass before it
        // ("Headland too narrow"); null with none or with it off. HeadlandLine above is the turn line.
        IReadOnlyList<Vec3>? WorkHeadlandLine = null,
        // Fork only: where the work on a pass ends, for the fork's own checks at the end of a pass
        // (the end-of-pass stop, the line facing out of the field, a pass still open at this end):
        // the headland line the pipeline arms them on, the turn line with no headland. They measure
        // from where the crop ends, not from where the turn is made: from the turn line a headland
        // more than 10 m wider than the U-turn distance never stopped AutoSteer at the end of a
        // pass, and the headland's own uncovered band made every worked pass look open. Null:
        // HeadlandLine.
        IReadOnlyList<Vec3>? PassEndLine = null,
        // Fork only: how long the snake's search for a turn may run in this cycle before it stops and
        // goes on in the next (see LiveCyclePlanningBudget); null: no limit, the whole search in one
        // call (tests, the simulator's time-lapse, the scenario harnesses).
        TimeSpan? PlanningBudget = null,
        // Fork only: how many times faster than real time the GPS cycles come (the simulator's
        // time-lapse, 10; else 1). An end where no turn was built is tried again after as many
        // cycles times this (see TriedJustNow), so as often in real time as at 1x.
        double TimeLapse = 1.0)
    {
        /// <summary>The line the fork's end-of-pass checks measure from (<see cref="PassEndLine"/>).</summary>
        public IReadOnlyList<Vec3>? WorkEndLine => PassEndLine ?? HeadlandLine;
    }

    /// <summary>
    /// Run one cycle of the state machine. Precondition: autosteer engaged, track active,
    /// YouTurn enabled, headland line has ≥3 points. The caller should gate these before
    /// invoking Tick.
    /// </summary>
    public YouTurnEffects Tick(in TickContext ctx, GuidanceWorkingState guidance, YouTurnWorkingState turn)
    {
        YouTurnEffects? effects = null;
        try
        {
            effects = TickCycle(in ctx, guidance, turn);
            return effects;
        }
        finally
        {
            YouTurnLog.HoldInto(null);
            EndRetryLog(turn, effects);
            // A turn planned when the cycle ends lets the next failure sound and be told again.
            // Not a turn built and dropped in the cycle: the snake builds a turn onto a pass and then
            // drops it when it drives across the crop, lands off it or on a worked piece, and the
            // end tried again every 1.5 s built and dropped it each time. Re-armed when it was taken
            // (TakeTurnPath), the failure sound and its toast came on every try: the mini PC on
            // Couto da Ribeira (hand test 60, 1 Dec 2026) sounded every 2.5 s for 40 s with "7
            // passes still to do, but no room on the next pass at this end" each time, the screen's
            // log writing it once in 30 s. Fork only.
            if (turn.TurnPath != null) _creationFailSounded = false;
        }
    }

    private YouTurnEffects TickCycle(in TickContext ctx, GuidanceWorkingState guidance, YouTurnWorkingState turn)
    {
        _ticks++;
        _cycleSteering = SteeringNow(); // before anything else reads the steering
        _searchBudget = null; // set by StartSearch for this cycle's search only
        var effects = new YouTurnEffects();
        var track = ctx.SelectedTrack;
        if (track == null || track.Points.Count < 2 || ctx.HeadlandLine == null)
            return effects;

        var currentPosition = ctx.CurrentPosition;
        double headingRadians = currentPosition.Heading * Math.PI / 180.0;
        bool isCurve = track.Points.Count > 2;

        // A turn moved towards the crop was measured as the app steers it at a speed: faster, Pure Pursuit starts
        // the turn earlier and the implement could reach the crop, so a turn planned and not yet started is planned
        // again once the tractor goes faster than it was driven at (Sourcery on fork #466). Planned again, it is
        // moved no nearer than that speed lets it, so it is never behind the one dropped. Too near the turn for
        // that, the turn as planned at the turn line takes its place at once: dropped there, no turn could be
        // planned again within the last 10 m (MinDistanceToCreate) and the turn was missed (Sourcery on fork #514).
        // Fork only.
        if (_nearCropPlanned is { } nearCrop && ReferenceEquals(turn.TurnPath, nearCrop.Path)
            && !turn.IsExecuting && !turn.IsTriggered && NearCropTooSlow(nearCrop, currentPosition))
        {
            _nearCropPlanned = null;
            if (FarEnoughToPlanAgain(nearCrop.Path!, currentPosition, turn.DistanceToHeadland))
            {
                _logger.LogInformation("[YouTurn] Near the crop: the turn was measured at {Kmh:F0} km/h and the tractor goes {Now:F1} km/h: planned again",
                    nearCrop.NearCropKmh, Math.Abs(currentPosition.Speed) * 3.6);
                DiscardPlannedTurn(turn);
                effects.SyncTurnPathToMap = true;
            }
            else if (nearCrop.NearCropAsPlanned is { Turn: var asPlanned } && TurnFits(in ctx, track, guidance, turn, asPlanned))
            {
                _logger.LogInformation("[YouTurn] Near the crop: the turn was measured at {Kmh:F0} km/h and the tractor goes {Now:F1} km/h, too near it to plan it again: the turn as planned at the turn line",
                    nearCrop.NearCropKmh, Math.Abs(currentPosition.Speed) * 3.6);
                bool alarmed = _approachAlarmed;
                // Built with the turn it takes the place of, for the steering then: it keeps that stamp, so a
                // setting changed since drops it too (STEERING CHANGED, below).
                var builtFor = _plannedSteering;
                TakeTurnPath(in ctx, asPlanned, headingRadians, guidance, turn, effects);
                _approachAlarmed = alarmed;
                _plannedSteering = builtFor;
            }
            else
            {
                _logger.LogInformation("[YouTurn] Near the crop: the turn was measured at {Kmh:F0} km/h and the tractor goes {Now:F1} km/h, and the turn as planned does not fit: dropped",
                    nearCrop.NearCropKmh, Math.Abs(currentPosition.Speed) * 3.6);
                DiscardPlannedTurn(turn);
                effects.SyncTurnPathToMap = true;
            }
        }

        // Local AB heading. For curves, use the heading at the nearest point;
        // for AB lines, derive from the two endpoints.
        double abHeading;
        if (isCurve)
        {
            abHeading = LocalCurveHeading(track, currentPosition);
        }
        else
        {
            var trackPointA = track.Points[0];
            var trackPointB = track.Points[1];
            double abDx = trackPointB.Easting - trackPointA.Easting;
            double abDy = trackPointB.Northing - trackPointA.Northing;
            abHeading = Math.Atan2(abDx, abDy);
            // Only when it changes: written every 30th count, it was 1273 of the 2000 lines a bug
            // report keeps (a simulator report), so the report reached back only 21 minutes.
            if (!(Math.Abs(abHeading - _loggedAbHeading) < 1e-3))
            {
                _loggedAbHeading = abHeading;
                _logger.LogDebug("[YouTurn] AB Line: abHeading={Deg:F1}°", abHeading * 180 / Math.PI);
            }
        }

        // Is the vehicle heading the same way as the AB line (forward) or reverse?
        double headingDiff = headingRadians - abHeading;
        while (headingDiff > Math.PI) headingDiff -= 2 * Math.PI;
        while (headingDiff < -Math.PI) headingDiff += 2 * Math.PI;
        bool headingSameWay = Math.Abs(headingDiff) < Math.PI / 2;
        // Held while a turn is driven, as the pipeline holds it: the turn and the old pass's
        // line were placed for the old direction, and flipping it halfway round the arc moved
        // that line by twice the tool offset (#591). The first cycle after the turn takes the new one.
        if (!turn.IsExecuting) guidance.IsHeadingSameWay = headingSameWay;

        bool alignedForward = Math.Abs(headingDiff) < AlignmentTolerance;
        bool alignedReverse = Math.Abs(headingDiff) > (Math.PI - AlignmentTolerance);
        bool isAlignedWithABLine = alignedForward || alignedReverse;

        // The distance to the end of the pass is measured only when the tractor is aligned with
        // the track; otherwise heading swings mid-turn create spurious proximity readings.
        double travelHeading = abHeading;
        if (!headingSameWay)
        {
            travelHeading += Math.PI;
            if (travelHeading >= Math.PI * 2) travelHeading -= Math.PI * 2;
        }

        // The pass is where the tool runs, so the turn is planned from the pass line: the pivot
        // moved by the tool offset (+ = right of the direction of travel), as AgOpenGPS plans from
        // the line (ABLine.rEastAB), not the pivot. On the edge pass a side-shift mower works the
        // cultivated area while the tractor runs in the headland, outside the headland line and
        // parallel to it: measured from the pivot the line was never ahead and no turn was ever
        // planned (field job J12). Without a tool offset it is the pivot. The tractor's own zone
        // (CurrentZone) stays the pivot's.
        double toolOffset = _configStore.Tool.Offset;
        var passPoint = toolOffset == 0 ? currentPosition : new Position
        {
            Easting = currentPosition.Easting + Math.Cos(travelHeading) * toolOffset,
            Northing = currentPosition.Northing - Math.Sin(travelHeading) * toolOffset,
            Heading = currentPosition.Heading,
            Speed = currentPosition.Speed,
        };

        turn.DistanceToHeadland = isAlignedWithABLine
            ? DistanceToPassEnd(in ctx, track, guidance, passPoint, headingSameWay)
            : double.MaxValue;

        turn.CurrentZone = DetermineZone(currentPosition.Easting, currentPosition.Northing, ctx.Boundary, ctx.HeadlandLine);
        var passZone = toolOffset == 0 ? turn.CurrentZone : DetermineZone(passPoint.Easting, passPoint.Northing, ctx.Boundary, ctx.HeadlandLine);

        bool isInCultivatedArea = passZone == TractorZone.InCultivatedArea;
        bool isInHeadlandZone = turn.CurrentZone == TractorZone.InHeadland;

        bool headlandInRange = turn.DistanceToHeadland > MinDistanceToCreate &&
                               turn.DistanceToHeadland < MaxDistanceToCreate;

        // When the zone, the alignment or the range changes, or every 10 m: written on every cycle, the
        // last 100 m to an end with no turn (an end of field, a turn that fits nowhere) were 450 of a bug
        // report's 2000 lines at 8 km/h. Fork only.
        if (turn.TurnPath == null && !turn.IsExecuting && turn.DistanceToHeadland < 100)
        {
            var seen = (turn.CurrentZone, isAlignedWithABLine, headlandInRange);
            if (seen != _loggedZone || !(Math.Abs(turn.DistanceToHeadland - _loggedZoneDistance) < ZoneLogStep))
            {
                _loggedZone = seen;
                _loggedZoneDistance = turn.DistanceToHeadland;
                _logger.LogDebug("[YouTurn] Zone={Zone}, dist={Dist:F1}m, aligned={Aligned}, inRange={InRange}",
                    turn.CurrentZone, turn.DistanceToHeadland, isAlignedWithABLine, headlandInRange);
            }
        }
        else
        {
            _loggedZone = null;
        }

        // ── TURN CREATION ───────────────────────────────────────────────
        bool canCreateTurn = isInCultivatedArea && headlandInRange;
        if (!canCreateTurn && ctx.IsSkipWorkedMode && isInHeadlandZone && isAlignedWithABLine
            && turn.SnakeSequence != null && turn.TurnPath == null && !turn.IsExecuting
            && _pathing.LandingLength(track, abHeading, guidance.HowManyPathsAway, ctx.Boundary, ctx.HeadlandLine,
                passPoint, !headingSameWay, 0, stopAt: 1.0) == 0)
        {
            // In the headland at the far end of a field: the tractor reached the end of the
            // current pass; the snake sequence may still have more passes to work. Heading out
            // of the field, not into it: a turn that ends in the headland (the last metres of
            // its arc are not driven) leaves the tractor there on its new pass, facing the
            // field with the headland line just ahead. Taken as the end of that pass, every pass
            // had no room "at this end" and the end of the field was said, with its sound, as
            // the turn finished (Tapada da Casa, 09:24); the turn for the far end came a cycle later.
            canCreateTurn = _pathing.GetNextSnakePath(turn, WorkedPasses(in ctx, track, guidance, turn, atEndOf: abHeading)).HasValue;
        }

        // Default: no armable trigger point — widget shows nothing meaningful.
        // Recomputed below when a precomputed turn path exists and execution hasn't started.
        turn.DistanceToTrigger = 0;

        // ── TURNED ROUND ────────────────────────────────────────────────
        // A turn planned for the end the tractor was heading to, and the tractor now goes the
        // other way along the pass (turned round by hand, or the simulator's turn-around): that
        // end is behind it and the turn was built for the old direction, so it is dropped and the
        // turn at the end ahead is planned. Kept, it read as a turn planned here: at the other end
        // the headland stop and the fence guard left AutoSteer on, and no missed turn was said, as
        // the tractor drove into the headland (Tapada da Casa, simulator). AgOpenGPS drops a
        // created turn once the pivot leaves the turn area without it (ResetCreatedYouTurn in
        // Position.designer.cs). Fork only.
        if (turn.TurnPath != null && !turn.IsExecuting && !turn.IsTriggered && isAlignedWithABLine
            && _plannedSameWay is { } plannedSameWay && plannedSameWay != headingSameWay)
        {
            _logger.LogDebug("[YouTurn] Turned round with a turn planned for the end behind - dropping it");
            DiscardPlannedTurn(turn);
            _plannedSameWay = null;
            effects.SyncTurnPathToMap = true;
            effects.SyncNextTrackToMap = true;
        }

        // ── DIRECTION-OVERRIDE RE-ARM ───────────────────────────────────
        // If the operator pressed the swap-direction button while a turn
        // was already rendered (TurnPath != null) but execution hasn't
        // begun, drop the rendered path so the CREATE branch below
        // recomputes it with the new direction this same cycle. The
        // override flag itself is cleared by TakeDirectionSwap in the
        // Handle*Creation methods — leave it set here.
        // Mid-arc flips are unsafe and stay no-op.
        if (turn.NextUTurnDirectionLeftOverride.HasValue
            && turn.TurnPath != null
            && !turn.IsExecuting)
        {
            _logger.LogDebug("[YouTurn] Direction override set with rendered path — re-arming with {Dir}",
                turn.NextUTurnDirectionLeftOverride.Value ? "LEFT" : "RIGHT");
            DiscardPlannedTurn(turn);
            effects.SyncTurnPathToMap = true;
            effects.SyncNextTrackToMap = true;
        }

        // ── OBSTACLES CHANGED ───────────────────────────────────────────
        // An obstacle added, moved or given another choice since the planned turn was made:
        // plan it again this cycle, against the obstacles as they are now. Not mid-turn.
        if (turn.TurnPath != null && !turn.IsExecuting && !turn.IsTriggered
            && YouTurnCreationService.ObstacleStamp(ctx.Boundary) != _plannedObstacleStamp)
        {
            _logger.LogDebug("[YouTurn] The obstacles changed since the turn was planned - planning it again");
            DiscardPlannedTurn(turn);
            effects.SyncTurnPathToMap = true;
            effects.SyncNextTrackToMap = true;
        }

        // ── STEERING CHANGED ────────────────────────────────────────────
        // The U-turn radius, the wheelbase or Max Steer Angle changed since the planned turn was made:
        // it is planned again this cycle, where a radius now tighter than AutoSteer steers is refused
        // (RadiusTighterThanSteered). Kept, a turn planned at 42° was driven with Max Steer Angle set
        // down to 23°, wide of its path. Not mid-turn. Fork only (Sourcery on fork #572).
        if (turn.TurnPath != null && !turn.IsExecuting && !turn.IsTriggered)
            DropTurnOfAnotherSteering(turn, effects);

        if (!ctx.IsAlternateSkipMode) turn.AltSign = 0; // pattern restarts when re-entered

        // ── BACK ALONG A PASS ALREADY WORKED ────────────────────────────
        // Off that pass or track, the plan for its far end goes; the operator's U-turn arrow chooses
        // the side, so the skip mode's turn is made then (fork only).
        if (_backAlong is { } back
            && (!ReferenceEquals(back.Track, track) || back.Pass != guidance.HowManyPathsAway
                || (!back.Failed && turn.NextUTurnDirectionLeftOverride.HasValue)))
        {
            bool samePass = ReferenceEquals(back.Track, track) && back.Pass == guidance.HowManyPathsAway;
            _logger.LogInformation("[YouTurn] Back along pass {Pass}: {Why}, the skip mode's U-turn is made",
                back.Pass, samePass ? "the U-turn arrow was pressed" : "on another pass or track");
            _backAlong = samePass ? back with { Failed = true } : null;
        }

        if (turn.TurnPath == null && !turn.IsExecuting && canCreateTurn && isAlignedWithABLine)
        {
            _failedEndIdle = 0;
            if (RadiusTighterThanSteered(_configStore.Vehicle, _configStore.Guidance.UTurnRadius) is string tooTight)
            {
                // No turn AutoSteer can't steer is planned (fork only): told once, as any turn not made.
                if (!_creationFailSounded)
                {
                    _logger.LogWarning("[YouTurn] {Why}", tooTight);
                    effects.StatusMessage = tooTight;
                }
                SoundCreationFailed(effects);
            }
            else if (_backAlong is { Failed: false } backAlong && headingSameWay == backAlong.SameWay)
            {
                if (!TriedJustNow(in ctx, track, guidance, turn, EndFieldStamp(in ctx)))
                    TurnAtEndOfBackAlong(in ctx, track, abHeading, headingRadians, guidance, turn, effects, backAlong);
            }
            else if (ctx.IsSkipWorkedMode)
                HandleSnakeCreation(in ctx, track, abHeading, currentPosition, headingRadians, guidance, turn, effects);
            else if (!TriedJustNow(in ctx, track, guidance, turn, EndFieldStamp(in ctx)))
            {
                // One build, which may run out of a live cycle's time and go on in the next (StartSearch,
                // BuildTurnPath; fork only).
                StartSearch(in ctx, track, guidance, turn, EndFieldStamp(in ctx));
                if (ctx.IsAlternateSkipMode)
                    HandleAlternateCreation(in ctx, track, abHeading, headingRadians, guidance, turn, effects);
                else
                    HandleNormalCreation(in ctx, track, abHeading, currentPosition, headingRadians, guidance, turn, effects);
                // No turn here: tried again in 1.5 s, or at once when something that can change the
                // answer does (see _failedEnd). Built again on every cycle, a turn that can't be made
                // (a tractor parked with AutoSteer on, a turn that fits nowhere) filled the 2000 lines
                // of a bug report's log in 13 s (95 builds).
                if (turn.TurnPath == null && !SearchGoesOnNextCycle)
                {
                    RememberFailedEnd(in ctx, track, guidance, turn, EndFieldStamp(in ctx));
                }
            }
        }
        else if (turn.TurnPath != null || turn.IsExecuting
                 || (_failedEnd != null && ++_failedEndIdle >= FailedEndRetryCycles))
        {
            // A turn planned or driven, or not looking for one for 1.5 s (off the line, out of the
            // creation window): an end where none built is tried again next time. A pass that crosses
            // a headland strip has another end past it. A shorter spell keeps it: the heading or the
            // distance to the end flickering at the edge of the gate (a tractor parked with AutoSteer
            // on, a single antenna's heading) built the turn again every other cycle.
            _failedEnd = null;
            _failedEndIdle = 0;
        }
        // ── NO TURN, HEADING OUT ────────────────────────────────────────
        // In the headland on the line, heading out of the field, with no turn planned or under
        // way and nothing said yet: no turn can be made from here, since the turn is laid out from
        // before the headland. AutoSteer was switched on again in the headland after a dropped
        // turn (field job T10), or the turn was never planned. AgOpenGPS can't turn there either
        // and sounds its creation failure (FailCreate, "too close"); this drove on out of the field
        // in silence. Not after an end of field or a refused turn: the operator was told then
        // (_creationFailSounded). Heading out is judged along the pass: the straight ray finding
        // no headland line ahead settles it on an AB line, but a curved pass can bend into the
        // field past where a straight line from here runs along the headland (field job J10, a
        // recorded curve, just after a turn), so the pass itself is walked ahead for cultivated
        // ground (the landing check's walk, the other way round).
        if (turn.TurnPath == null && !turn.IsExecuting && !_creationFailSounded && !_missedSounded
            && passZone == TractorZone.InHeadland && isAlignedWithABLine && turn.DistanceToHeadland == double.MaxValue
            && _pathing.LandingLength(track, abHeading, guidance.HowManyPathsAway, ctx.Boundary, ctx.HeadlandLine,
                passPoint, !headingSameWay, 0, stopAt: 1.0) == 0)
        {
            _logger.LogDebug("[YouTurn] In the headland heading out with no turn - turn missed");
            SoundMissed(effects);
            // Also for a pass that lies in the headland strip the whole way (along a side of the
            // field), where it comes mid-pass: worded for both, and it keeps "take over manually".
            effects.StatusMessage = "No U-turn can be made this close to the boundary on this pass. Take over manually at the end of the field.";
        }

        // ── TOO CLOSE TO PLAN ───────────────────────────────────────────
        // "Headland" in this method is the turn line (HeadlandLine: the fence moved in by the
        // U-turn distance from boundary), not the operator's headland. The screen doesn't draw
        // the turn line, so the messages to the operator say "boundary".
        // In the cultivated area on the line, heading for the headland, with no turn planned or
        // under way, and already closer to it than a turn is planned (MinDistanceToCreate): none
        // will be. AutoSteer switched on again a few metres before the headland after a dropped
        // turn (field job T10, 2026-11-14 nightly: 6 m), or the line joined that late. It drove on
        // through the headland and out of the field with nothing said; AgOpenGPS can't turn there
        // either and sounds "too close". Said once, before the headland. Not after an end of field
        // or a refused turn (the operator was told then). Only at the pass's last crossing: a pass
        // that cuts across a corner of the cultivated area and comes back into it further on (field
        // jobs W1 and J3 on Baetas, at the start) has its end there. The pass is walked ahead past
        // the crossing for cultivated ground. Not with skip
        // worked passes and the order planned: the end of the pass is judged in the headland,
        // heading out (above), with a turn or "End of field reached"; on a pass too short to plan
        // on (field job W1, the narrow end of Baetas) the missed turn was said first, where the
        // field was done.
        if (turn.TurnPath == null && !turn.IsExecuting && !_creationFailSounded && !_missedSounded
            && !(ctx.IsSkipWorkedMode && turn.SnakeSequence != null)
            && isInCultivatedArea && isAlignedWithABLine && turn.DistanceToHeadland <= MinDistanceToCreate
            && !_pathing.CultivatedAhead(track, abHeading, guidance.HowManyPathsAway, ctx.Boundary, ctx.HeadlandLine,
                passPoint, headingSameWay, from: turn.DistanceToHeadland + 2))
        {
            _logger.LogDebug("[YouTurn] {Dist:F1}m from the headland with no turn planned - too close, turn missed", turn.DistanceToHeadland);
            SoundMissed(effects);
            effects.StatusMessage = "U-turn missed: too close to the boundary to turn. Take over manually.";
        }

        // ── TURN TRIGGER ────────────────────────────────────────────────
        // The planned path begins with an entry leg that IS the current pass, so the tractor
        // is on the path as soon as it is on that leg and takes the turn from wherever it
        // joins (#306). The old rule, within 2 m of the path's first point, never fired when
        // the turn was armed late and the leg already began behind the tractor; the path then
        // stayed on screen while the tractor drove into the headland with no warning.
        if (turn.TurnPath != null && turn.TurnPath.Count > 2 && !turn.IsTriggered && !turn.IsExecuting)
        {
            var turnStart = turn.TurnPath[0];
            double distToTurnStart = Math.Sqrt(
                (currentPosition.Easting - turnStart.Easting) * (currentPosition.Easting - turnStart.Easting) +
                (currentPosition.Northing - turnStart.Northing) * (currentPosition.Northing - turnStart.Northing));
            var arcStart = turn.ArcStart ?? turnStart;
            double distToArcStart = Math.Sqrt(
                (currentPosition.Easting - arcStart.Easting) * (currentPosition.Easting - arcStart.Easting) +
                (currentPosition.Northing - arcStart.Northing) * (currentPosition.Northing - arcStart.Northing));

            // Publish the pivot→path-start distance for the UI countdown widget as ARC LENGTH
            // ALONG THE TRACK, not straight-line. On a curve that wraps a field end, the turn
            // start can be far to the east while the tractor drives west around the wrap toward
            // it — a Euclidean distance would COUNT UP as it drives away in a straight line, when
            // the operator expects it to COUNT DOWN as the pass is worked. Falls back to the
            // straight-line value for AB lines (2-point tracks) where the two are identical.
            turn.DistanceToTrigger = track.Points.Count > 2
                ? ArcLengthAlongTrack(track.Points, currentPosition, turnStart)
                : distToTurnStart;

            // Alarm once as the tractor comes within 20 m of the arc, where the path leaves
            // the pass. AgOpenGPS tests a 18–20 m band, which a fast approach steps straight
            // over between fixes — the alarm then sounded on roughly every other turn (#150).
            if (distToArcStart <= 20.0 && !_approachAlarmed)
            {
                _approachAlarmed = true;
                effects.ApproachAlarmSound = true;
                effects.OperatorNotice = TurnSpeed.Notice(currentPosition.Speed, _configStore.Guidance.UTurnRadius)?.Wire;
            }

            if (IsOnPath(turn.TurnPath, currentPosition, headingRadians))
            {
                // Looked at once more as the turn starts: a turn built in this very cycle can start in it, and a
                // setting changed since this cycle's look above (while it was built, from another thread) would
                // be driven, as a turn being driven is left alone. Dropped, it is planned again or refused in
                // the next cycle (Sourcery on fork #574). Fork only.
                if (!DropTurnOfAnotherSteering(turn, effects))
                {
                    turn.IsTriggered = true;
                    turn.IsExecuting = true;
                    _missedSounded = false;
                    TurnStartsOnArrowSide(turn);
                    ForgetDirectionChoice(turn);
                    effects.StatusMessage = "YouTurn triggered!";
                    _logger.LogDebug("[YouTurn] Triggered on the path, {Dist:F1}m from the arc", distToArcStart);
                }
            }
            else if (isAlignedWithABLine && IsHeadingAlong(turn.TurnPath, headingRadians)
                     && IsBehind(arcStart, currentPosition, headingRadians)
                     && IsBehindAlongTrack(track, arcStart, currentPosition, guidance.IsHeadingSameWay))
            {
                // The arc already begins behind the tractor, so this path cannot be joined.
                // Turn from here instead, the way a manual turn does; when there is no room
                // for that either, say so, because the operator has to turn by hand now.
                // Not before an obstacle: a turn from here would swing into it.
                var fromHere = turn.TurnAtObstacle ? new List<Vec3>() : _creation.CreateManualArcPath(
                    currentPosition, abHeading, turn.IsTurnLeft,
                    ctx.Boundary, guidance, ctx.UTurnSkipRows, turn.NextTrack, startedByTheApp: true);
                // Only a turn that stays in the field. The manual builder checks no more than
                // where the turn ends; started by the app itself, a turn must keep inside the
                // boundary and out of obstacles, or the operator takes over (#698's rule for the
                // fallback turn).
                if (DropTurnOfAnotherSteering(turn, effects))
                {
                    // A setting changed while the turn from here was made: none is started for another
                    // steering than the planned turn was checked for (Sourcery on fork #574). Fork only.
                }
                else if (fromHere.Count > 2 && !YouTurnCreationService.LeavesField(fromHere, ctx.Boundary))
                {
                    turn.TurnPath = fromHere;
                    StampObstacles(ctx.Boundary);
                    _plannedSteering = _cycleSteering;
                    turn.ArcStart = null;
                    turn.YouTurnCounter = 0;
                    turn.IsTriggered = true;
                    turn.IsExecuting = true;
                    _missedSounded = false;
                    TurnStartsOnArrowSide(turn);
                    ForgetDirectionChoice(turn);
                    effects.StatusMessage = "YouTurn started from here: the planned arc was already behind the tractor";
                    _logger.LogDebug("[YouTurn] Arc start {Dist:F1}m behind the tractor - turning from here ({Count} points)",
                        distToArcStart, fromHere.Count);
                }
                else
                {
                    _logger.LogDebug("[YouTurn] Arc start {Dist:F1}m behind the tractor and no room to turn from here - turn missed",
                        distToArcStart);
                    bool atObstacle = turn.TurnAtObstacle;
                    DiscardPlannedTurn(turn);
                    SoundMissed(effects);
                    effects.StatusMessage = atObstacle
                        ? "U-turn missed: too close to the obstacle to turn. Take over manually."
                        : "U-turn missed: too close to the boundary to turn. Take over manually.";
                }
                effects.SyncTurnPathToMap = true;
                effects.SyncNextTrackToMap = true;
            }
            else if (isInHeadlandZone && IsPastStart(turn.TurnPath, currentPosition))
            {
                // In the headland, past where the path begins, and never on it: the turn is
                // missed. Not while the path's first point is still ahead: the planner lays
                // the turn out from the boundary, and where the field's headland line is
                // drawn further in than that, the path begins inside the headland. The
                // tractor then enters the headland on its pass before it reaches the path.
                _logger.LogDebug("[YouTurn] In the headland past the path's start without joining it - turn missed");
                DiscardPlannedTurn(turn);
                SoundMissed(effects);
                effects.StatusMessage = "U-turn missed: near the boundary and off the turn path. Take over manually.";
                effects.SyncTurnPathToMap = true;
                effects.SyncNextTrackToMap = true;
            }
        }

        // ── TURN COMPLETION ─────────────────────────────────────────────
        // Two-stage completion:
        //   (1) Early-completion gated on remaining ARC LENGTH along the
        //       path (not Euclidean distance to endpoint). Switches
        //       guidance back to the regular track before the pure-
        //       pursuit goal can collapse to zero on the final segment.
        //   (2) Legacy closest-approach as a backstop for the case
        //       where (1) misses (e.g., a very short path where the
        //       arc-length never exceeds the lookahead).
        CheckCompletion(in ctx, guidance, turn, effects);

        return effects;
    }

    /// <summary>
    /// Run only the turn-completion checks for a turn that is already executing. The
    /// caller uses this when the full <see cref="Tick"/> is gated off (no headland line)
    /// but a manual turn is in progress — without it a manual turn in a field with no
    /// headland never completes (#163).
    /// </summary>
    public YouTurnEffects TickExecutingTurn(in TickContext ctx, GuidanceWorkingState guidance, YouTurnWorkingState turn)
    {
        var effects = new YouTurnEffects();
        if (ctx.SelectedTrack == null || ctx.SelectedTrack.Points.Count < 2) return effects;
        CheckCompletion(in ctx, guidance, turn, effects);
        return effects;
    }

    /// <summary>
    /// Complete the executing turn because U-turn guidance reached the end of the path
    /// (AgOpenGPS CYouTurn calls CompleteYouTurn from its guidance the same way). Backstop
    /// for the arc-length / closest-approach checks: guidance stops steering once it
    /// reports the path finished, so an uncompleted turn would leave the tractor with no
    /// steering at all. No-op when no turn is executing.
    /// </summary>
    public YouTurnEffects CompleteFromGuidance(in TickContext ctx, GuidanceWorkingState guidance, YouTurnWorkingState turn)
    {
        var effects = new YouTurnEffects();
        if (!turn.IsExecuting) return effects;
        if (guidance.IsReverse && _configStore.Guidance.UTurnStyle != 1) // a K-turn reverses as part of it
        {
            // Off the path while reversing: the operator backed out of the turn, so it didn't
            // happen. Stay on this pass; the turn is planned again from here (#588). AgOpenGPS
            // completes it (it changed pass when the turn started), leaving guidance on the
            // pass the turn was going to.
            _logger.LogDebug("[YouTurn] Left the turn path in reverse - turn cancelled, staying on path {Cur}",
                guidance.HowManyPathsAway);
            CancelTurn(turn, effects);
            return effects;
        }
        _logger.LogDebug("[YouTurn] Guidance reached end of turn path — completing turn");
        CompleteTurn(in ctx, guidance, turn, effects);
        return effects;
    }

    /// <summary>Drop the turn being driven without moving to another pass (#588).</summary>
    private static void CancelTurn(YouTurnWorkingState turn, YouTurnEffects effects)
    {
        DiscardPlannedTurn(turn);
        turn.IsExecuting = false;
        turn.YouTurnCounter = 0;
        effects.SyncTurnPathToMap = true;
        effects.SyncNextTrackToMap = true;
        effects.IsInYouTurnMapFlag = false;
        effects.StatusMessage = "U-turn cancelled: reversed out of the turn";
    }

    private void CheckCompletion(in TickContext ctx, GuidanceWorkingState guidance, YouTurnWorkingState turn, YouTurnEffects effects)
    {
        var currentPosition = ctx.CurrentPosition;
        if (turn.IsExecuting && turn.TurnPath != null && turn.TurnPath.Count > 2)
        {
            var startPoint = turn.TurnPath[0];
            var endPoint = turn.TurnPath[turn.TurnPath.Count - 1];

            double distToTurnStart = Math.Sqrt(
                (currentPosition.Easting - startPoint.Easting) * (currentPosition.Easting - startPoint.Easting) +
                (currentPosition.Northing - startPoint.Northing) * (currentPosition.Northing - startPoint.Northing));
            double distToTurnEnd = Math.Sqrt(
                (currentPosition.Easting - endPoint.Easting) * (currentPosition.Easting - endPoint.Easting) +
                (currentPosition.Northing - endPoint.Northing) * (currentPosition.Northing - endPoint.Northing));

            // Early-completion: ARC-LENGTH-based, NOT Euclidean. On omega
            // U-turns the path's start and end are physically close
            // (~3 m apart on the v12 production geometry), so a
            // Euclidean distToTurnEnd check fires the moment the path
            // is plotted — the v14 break. Arc-length to the end via the
            // pivot's closest path index correctly tracks actual
            // progress along the loop and only crosses the lookahead
            // threshold when the pivot really is in the last few
            // segments.
            //
            // Magic number 4.0 m matches
            // ConfigurationStore.Guidance.GoalPointLookAheadHold (the
            // pure-pursuit lookahead in YouTurnGuidanceService). Once
            // remaining arc-length falls below lookahead, the walk
            // can't satisfy the configured lookahead anyway — the goal
            // would collapse toward the path endpoint on subsequent
            // ticks. Defense-in-depth backstop: the
            // YouTurnGuidanceService collapsed-goal post-walk guard
            // (commit 61674b59) still catches the corner case if this
            // check misses.
            const double EarlyCompletionLookahead = 4.0;
            // Going forward, the path's point the tractor is at is one it drives the way the tractor
            // faces: a turn onto the pass beside can come back across its own entry leg, and the
            // nearest point there was the exit's last metres (fork only, below).
            double? facing = guidance.IsReverse ? null : currentPosition.Heading * Math.PI / 180.0;
            double remainingArc = ComputeRemainingArcLength(turn.TurnPath, currentPosition, facing);
            double totalArc = ComputeTotalArcLength(turn.TurnPath);
            double traveledArc = totalArc - remainingArc;

            // Fire when:
            //   (a) less than lookahead of arc-length remains (the goal
            //       would collapse on the final segment), AND
            //   (b) at least lookahead of arc-length has been traversed
            //       (the tractor has genuinely progressed; protects
            //       against tick-0 fire on paths shorter than 2 ×
            //       lookahead AND against fresh-path-pivot-near-end
            //       cases where creation was wrong).
            // Together these require the path itself to be longer than
            // 2 × lookahead, which is true for any production U-turn
            // path (the v12 omega is ~42 m) but false for synthetic
            // test paths (~3-5 m). Short paths fall through to the
            // legacy closest-approach detector.
            if (remainingArc < EarlyCompletionLookahead
                && traveledArc > EarlyCompletionLookahead)
            {
                _logger.LogDebug("[YouTurn] Early-completion (remaining arc {Arc:F1}m < {L:F1}m, "
                    + "traveled {Tr:F1}m): distStart={DistStart:F2}m distEnd={DistEnd:F2}m",
                    remainingArc, EarlyCompletionLookahead, traveledArc,
                    distToTurnStart, distToTurnEnd);
                CompleteTurn(in ctx, guidance, turn, effects);
                return;
            }

            // Closest-approach backstop: complete when the tractor was
            // close to end, is now moving away, and has traveled far
            // enough from the start. Speed/GPS-rate independent — a
            // fixed radius check misses the end point at high speeds
            // because discrete GPS steps jump over it.
            bool wasClose = turn.PreviousDistToTurnEnd < ClosestApproachThreshold;
            bool movingAway = distToTurnEnd > turn.PreviousDistToTurnEnd;
            bool traveledEnough = distToTurnStart > CompletionMinTraveledMeters;
            // "Close to the end" must also hold along the path. A manual turn onto a pass
            // less than 5 m away ends beside its own first metres: the tractor drives past
            // the end point, a pass width away, on its way into the turn, and that read as
            // reaching the end and leaving it, with the whole loop still to drive (#272).
            bool onFinalStretch = remainingArc < ClosestApproachThreshold;

            if (wasClose && movingAway && traveledEnough && onFinalStretch
                && distToTurnEnd < distToTurnStart)
            {
                _logger.LogDebug("[YouTurn] Closest-approach completion: distEnd={DistEnd:F1}m prevDist={Prev:F1}m distStart={DistStart:F1}m",
                    distToTurnEnd, turn.PreviousDistToTurnEnd, distToTurnStart);
                CompleteTurn(in ctx, guidance, turn, effects);
            }

            turn.PreviousDistToTurnEnd = distToTurnEnd;
        }
    }

    /// <summary>
    /// Sum of segment lengths from the closest path point to
    /// <paramref name="pivot"/> through the path's last point. Returns
    /// arc-length remaining "along the path", which is topology-aware
    /// (handles omega U-turns where the path's start and end are
    /// physically close but separated by the full loop's arc).
    /// </summary>
    internal static double ComputeRemainingArcLength(
        IReadOnlyList<Vec3> path, Position pivot, double? facingRadians = null)
    {
        if (path.Count < 2) return 0;

        // Closest path index. With the way the tractor faces (going forward), only a point whose
        // stretch of the path runs that way (within 90°) counts, and the whole path when none does.
        // A turn onto the pass beside, seated back for an obstacle, came back across its own entry
        // leg (its end 0.2 m from it): the nearest point to the tractor, a few metres into the
        // turn, was the exit's last one, and the turn was taken as done with the loop still to drive.
        // The tractor was put on the pass beside facing the way it came, 30 m from its end, where
        // no turn fitted (a tester's field, Eucaliptal, the farm job harness, 4 Dec 2026: a 3 m
        // drill's job ended at 34.5 % sown). The turn's own guidance picks its point by the
        // heading the same way (YouTurnGuidanceService, the omega fold). Fork only.
        int closestIdx = NearestPointFacing(path, pivot, facingRadians);
        if (closestIdx < 0) closestIdx = NearestPointFacing(path, pivot, null);

        // Sum segment lengths from closestIdx to end.
        double remaining = 0;
        for (int i = closestIdx; i < path.Count - 1; i++)
        {
            double dx = path[i + 1].Easting - path[i].Easting;
            double dy = path[i + 1].Northing - path[i].Northing;
            remaining += Math.Sqrt(dx * dx + dy * dy);
        }
        return remaining;
    }

    // The path's point nearest the pivot; with a heading, only among the points whose stretch of the
    // path (to the next point, the last one from the one before) runs within 90° of it (-1: none).
    private static int NearestPointFacing(IReadOnlyList<Vec3> path, Position pivot, double? facingRadians)
    {
        double fe = 0, fn = 0;
        if (facingRadians is { } h) { fe = Math.Sin(h); fn = Math.Cos(h); }
        int best = -1;
        double bestSq = double.MaxValue;
        for (int i = 0; i < path.Count; i++)
        {
            if (facingRadians.HasValue)
            {
                int a = i + 1 < path.Count ? i : i - 1;
                double te = path[a + 1].Easting - path[a].Easting, tn = path[a + 1].Northing - path[a].Northing;
                if (te * fe + tn * fn <= 0) continue;
            }
            double dx = path[i].Easting - pivot.Easting;
            double dy = path[i].Northing - pivot.Northing;
            double d2 = dx * dx + dy * dy;
            if (d2 < bestSq) { bestSq = d2; best = i; }
        }
        return best;
    }

    /// <summary>
    /// Arc length along <paramref name="track"/> between the point nearest
    /// <paramref name="pivot"/> and the point nearest <paramref name="turnStart"/>. Gives a
    /// "distance remaining as the pass is worked" that decreases as the tractor advances toward
    /// the turn, even when the turn start is straight-line far away (a curve wrapping a field
    /// end). Snaps both ends to the nearest track point, so the readout steps at roughly the
    /// track point spacing (~2 m) — fine for a distance display.
    /// </summary>
    private static double ArcLengthAlongTrack(
        IReadOnlyList<Vec3> track, Position pivot, Vec3 turnStart)
    {
        int NearestIdx(double e, double n)
        {
            int best = 0; double bestSq = double.MaxValue;
            for (int i = 0; i < track.Count; i++)
            {
                double de = track[i].Easting - e, dn = track[i].Northing - n;
                double d2 = de * de + dn * dn;
                if (d2 < bestSq) { bestSq = d2; best = i; }
            }
            return best;
        }

        int pivotIdx = NearestIdx(pivot.Easting, pivot.Northing);
        int turnIdx = NearestIdx(turnStart.Easting, turnStart.Northing);
        int lo = Math.Min(pivotIdx, turnIdx), hi = Math.Max(pivotIdx, turnIdx);

        double len = 0;
        for (int i = lo; i < hi; i++)
        {
            double de = track[i + 1].Easting - track[i].Easting;
            double dn = track[i + 1].Northing - track[i].Northing;
            len += Math.Sqrt(de * de + dn * dn);
        }
        return len;
    }

    /// <summary>
    /// Total arc length of <paramref name="path"/>, computed as the sum of
    /// pairwise distances between consecutive points. Used to gate the
    /// early-completion check against short synthetic paths.
    /// </summary>
    private static double ComputeTotalArcLength(IReadOnlyList<Vec3> path)
    {
        double total = 0;
        for (int i = 0; i < path.Count - 1; i++)
        {
            double dx = path[i + 1].Easting - path[i].Easting;
            double dy = path[i + 1].Northing - path[i].Northing;
            total += Math.Sqrt(dx * dx + dy * dy);
        }
        return total;
    }

    /// <summary>Heading of a curve track at its point nearest <paramref name="position"/>, radians.</summary>
    internal static double LocalCurveHeading(Models.Track.Track track, Position position)
    {
        double minDistSq = double.MaxValue;
        int nearestIdx = 0;
        for (int i = 0; i < track.Points.Count; i++)
        {
            double dx = track.Points[i].Easting - position.Easting;
            double dy = track.Points[i].Northing - position.Northing;
            double distSq = dx * dx + dy * dy;
            if (distSq < minDistSq) { minDistSq = distSq; nearestIdx = i; }
        }
        return track.Points[nearestIdx].Heading;
    }

    /// <summary>
    /// An obstacle chosen as U-turn ahead with no turn to take before it: no turn being driven
    /// and none planned. Every way a turn is lost near an obstacle ends here (missed, aborted,
    /// no room, AutoSteer or the track off and on again, U-turn switched off), and the caller
    /// takes AutoSteer off with the alarm, so the tractor is never steered into the obstacle.
    /// A turn planned is taken to be before the obstacle, unless the tractor is already inside the
    /// obstacle's turn line and heading at the obstacle itself: a turn keeps the tractor outside
    /// every turn line, so that turn is somewhere else (the far end of a pass the line was moved to
    /// beside the obstacle; with it planned, AutoSteer drove a tractor through a hard obstacle. Fork only).
    /// Returns the obstacle's index in the inner boundaries, or -1.
    /// </summary>
    public int ObstacleAheadWithoutTurn(in TickContext ctx, YouTurnWorkingState turn, double lookAhead,
        IReadOnlyList<int>? promoted = null)
    {
        if (turn.IsExecuting) return -1;
        var p = ctx.CurrentPosition;
        return _creation.TurnObstacleAhead(ctx.Boundary, p.Easting, p.Northing, p.Heading * Math.PI / 180.0, lookAhead, promoted,
            insideOnly: turn.TurnPath != null);
    }

    /// <summary>
    /// A turn the U-turn search planner made has been planned (fork only; the pipeline calls it the cycle its path is
    /// first seen): the obstacles as they are now are the ones it was made with, for <see cref="ObstacleChangedUnderTurn"/>,
    /// which judges an obstacle changed after that once the turn is driven, also one changed before it started. The
    /// planner's turns are not this method's and never set the stamp, so the first of them after a field opened, or
    /// after an obstacle was edited, was judged as one an obstacle had changed under, by this method's rules: with a
    /// hard obstacle on the pass, AutoSteer went off with "Inner 1 changed under the turn" as the planner's way round
    /// it began (13 Dec 2026). Stamped as it started, an obstacle edited after the turn was planned and before it
    /// started was taken as one it was made with (Sourcery on fork #677).
    /// </summary>
    public void PlannerTurnPlanned(Boundary? boundary)
    {
        if (boundary != null) StampObstacles(boundary);
    }

    // The obstacles as they are now are the ones the planned turn was made with: their fingerprint, and each one's.
    private void StampObstacles(Boundary? boundary)
    {
        _plannedObstacleStamp = YouTurnCreationService.ObstacleStamp(boundary);
        _plannedObstacles = YouTurnCreationService.ObstacleStamps(boundary);
    }

    /// <summary>
    /// An obstacle given another choice, made hard, added or moved while a turn is being driven,
    /// with the rest of the path, or the first metres of the next pass, no longer clear of the
    /// obstacles: a turn being driven is not planned again (that could whip the steering in the
    /// arc), so the caller takes AutoSteer off with the alarm. Each change is judged once.
    /// Returns the obstacle's index in the inner boundaries, or -1.
    /// Only the obstacles that changed are looked at (fork only, 16 Dec 2026), and those with no room to go round on
    /// this pass (<paramref name="promoted"/>), which an edit elsewhere can make so: the others are the ones the turn was
    /// made with. All were looked at, by this method's rules, and the search planner's way round a hard obstacle, which
    /// keeps nearer it since official #1090 (no loop, the pass worked up to it), was judged as running into the obstacle
    /// it goes round: an obstacle added anywhere under it took AutoSteer off naming that one, not the one added.
    /// </summary>
    public int ObstacleChangedUnderTurn(in TickContext ctx, YouTurnWorkingState turn, IReadOnlyList<int>? promoted = null)
    {
        if (!turn.IsExecuting || turn.TurnPath == null || ctx.Boundary == null) return -1;
        long stamp = YouTurnCreationService.ObstacleStamp(ctx.Boundary);
        if (stamp == _plannedObstacleStamp) return -1;
        var only = YouTurnCreationService.ChangedObstacles(ctx.Boundary, _plannedObstacles);
        if (promoted != null)
            foreach (int i in promoted)
                if (!only.Contains(i)) only.Add(i);
        StampObstacles(ctx.Boundary);
        if (only.Count == 0) return -1;
        return _creation.RestOfTurnBlockedBy(turn.TurnPath, ctx.CurrentPosition, ctx.Boundary, turn.TurnAtObstacleIndex, promoted, turn.ArcStart, only);
    }

    /// <summary>
    /// The way from the tractor to the start of a pass through the headland, for AutoSteer joining
    /// a new line (fork only): <see cref="YouTurnCreationService.PlanLineEntry"/>.
    /// </summary>
    public LineEntryPlan PlanLineEntry(Vec3 pivot, Func<bool, IReadOnlyList<Vec3>?> passFor,
        IReadOnlyList<Vec3> headlandLine, Boundary boundary, double onLineWithin, double passRunOn = 0) =>
        _creation.PlanLineEntry(pivot, passFor, headlandLine, boundary, onLineWithin, passRunOn);

    /// <summary>
    /// Is the tractor lined up on the pass, to drive into the cultivated area along it (fork only):
    /// <see cref="YouTurnCreationService.IsLinedUpOn"/>.
    /// </summary>
    public bool IsLinedUpOn(Vec3 pivot, Func<bool, IReadOnlyList<Vec3>?> passFor, IReadOnlyList<Vec3> headlandLine,
        double within, double passRunOn = 0) =>
        _creation.IsLinedUpOn(pivot, passFor, headlandLine, within, passRunOn);

    /// <summary>
    /// No U-turn was made at the end of the pass ahead, the last time one was tried (fork only; not
    /// <c>NoTurnAtThisEnd</c>, the planner's message in YouTurnStateMachine.Planned.cs): the
    /// way through the headland is looked for then (<see cref="YouTurnCreationService.PrepareHeadlandWay"/>).
    /// </summary>
    public bool NoTurnMadeAtThisEnd => _failedEnd != null;

    /// <summary>The search for a way through the headland at a dead end (fork only):
    /// <see cref="YouTurnCreationService.PrepareHeadlandWay"/>.</summary>
    public HeadlandWayInput? PrepareHeadlandWay(Vec3 pivot, int passNumber, bool sameWayNow,
        Func<int, bool, IReadOnlyList<Vec3>?> passFor, Func<int, Vec3, bool> stillToDo,
        IReadOnlyList<Vec3> headlandLine, Boundary boundary, double budgetMs, out string why,
        Coverage.CoverageBits? worked = null, bool backAlong = false) =>
        _creation.PrepareHeadlandWay(pivot, passNumber, sameWayNow, passFor, stillToDo, headlandLine, boundary, budgetMs, out why,
            worked, backAlong);

    /// <summary>
    /// The way through the headland led onto <paramref name="pass"/>, already worked, to drive back
    /// along it (phase 2b; fork only): the U-turn at its far end goes onto <paramref name="then"/>, still
    /// to do, whatever the skip mode (<see cref="TurnAtEndOfBackAlong"/>). No way from there drives back
    /// along another pass (<see cref="OnPassDrivenBackAlong"/>): two dead ends would send the tractor
    /// back and forth over the passes done.
    /// </summary>
    public void DriveBackAlong(Models.Track.Track track, int pass, bool sameWay, int then)
    {
        _backAlong = new BackAlong(track, pass, sameWay, then, Failed: false);
        _logger.LogInformation("[YouTurn] Driving back along pass {Pass}, already worked: the U-turn at its far end goes onto pass {Then}",
            pass, then);
    }

    /// <summary>The tractor is on a pass the way through the headland led it onto to drive back along
    /// (phase 2b), until a turn is completed: no way from its far end drives back along another.</summary>
    public bool OnPassDrivenBackAlong(Models.Track.Track? track, int pass) =>
        _backAlong is { } b && ReferenceEquals(b.Track, track) && b.Pass == pass;

    /// <summary>
    /// The U-turn at the far end of a pass driven back along (phase 2b): onto the pass the way chose,
    /// as the snake aims a turn at a pass (<see cref="CreateTurnToPath"/>), while it is still to do there
    /// (<see cref="ToDoAtThisEnd"/>). Not made, the skip mode's turn is looked for the next time, and with
    /// none the way through the headland there, never back along another pass.
    /// </summary>
    private void TurnAtEndOfBackAlong(in TickContext ctx, Models.Track.Track track, double abHeading, double headingRadians,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, YouTurnEffects effects, BackAlong back)
    {
        // The pass the way chose may have been worked since it was found (by hand, from another screen): it is
        // asked again of the job's map before each turn is built onto it, as the snake asks of a pass
        // (Sourcery on fork #463), and in every cycle a build goes on in, so a turn is taken only in a cycle
        // that found the pass still to do (Sourcery on fork #511: a build stopped by the cycle's time was taken
        // in a later cycle with no look). With no job's map nothing says it is still to do.
        if (ctx.IsPointCovered == null || !ToDoAtThisEnd(in ctx, track, abHeading, guidance, turn, back.Then))
        {
            _logger.LogInformation("[YouTurn] Pass {Then} is {Why} at the far end of pass {Pass}, driven back along: the skip mode's turn is looked for",
                back.Then, ctx.IsPointCovered == null ? "not known to be to do (no job's map)" : "no longer to do", back.Pass);
            _backAlong = back with { Failed = true };
            return;
        }
        StartSearch(in ctx, track, guidance, turn, EndFieldStamp(in ctx));
        CreateTurnToPath(in ctx, track, abHeading, headingRadians, guidance, turn, effects, back.Then, "Back along");
        if (turn.TurnPath != null || SearchGoesOnNextCycle) return;
        _logger.LogInformation("[YouTurn] No U-turn onto pass {Then} at the far end of pass {Pass}, driven back along ({Why}): the skip mode's turn is looked for",
            back.Then, back.Pass, effects.StatusMessage ?? "no turn built");
        _backAlong = back with { Failed = true };
        if (turn.NextTrack != null)
        {
            turn.NextTrack = null;
            turn.ReturnPassTargetPath = null;
            effects.SyncNextTrackToMap = true;
        }
        RememberFailedEnd(in ctx, track, guidance, turn, EndFieldStamp(in ctx));
    }

    /// <summary>A way through the headland checked again on the real outlines and the coverage map
    /// (fork only): <see cref="YouTurnCreationService.HeadlandWayFits"/>.</summary>
    public bool HeadlandWayFits(HeadlandWayFound way, IReadOnlyList<Vec3> headlandLine, Boundary boundary, out string why,
        Func<double, double, bool>? isPointCovered = null, int judgeFrom = 0) =>
        _creation.HeadlandWayFits(way, headlandLine, boundary, out why, isPointCovered, judgeFrom);

    /// <summary>
    /// The tractor, in the headland, is at the end of its pass heading out of the field (the pass
    /// leaves the outer boundary ahead, or runs where the rig does not fit beside a hard fence,
    /// with no more field on it first: not heading in, not a gap
    /// it drives on across), on the line, and no U-turn is planned or driven: none could be made
    /// at this end ("End of field reached", no turn that fits), or U-turns are off. The pipeline
    /// asks once as the tractor enters the headland and, with a hard outer boundary, takes
    /// AutoSteer off, so the operator has the headland to turn by hand.
    /// On a pass bent round Go around obstacles, <paramref name="steeredLine"/> is the bend the
    /// tractor follows: "on the line" and "the pass ahead" are that line's. A bend leaves the
    /// crop up to 45 degrees off the pass, and measured against the pass the check took the
    /// tractor for one turning by hand: on Tapada da Casa (simulator) 3R, bent round two trees in
    /// the headland, left the crop 36 degrees off and AutoSteer steered on along the bend for
    /// 40 m, until the fence guard stopped it with the boom over the fence. Fork only.
    /// </summary>
    public bool EndOfPassWithoutTurn(in TickContext ctx, GuidanceWorkingState guidance, YouTurnWorkingState turn,
        IReadOnlyList<Vec3>? steeredLine = null)
    {
        if (turn.IsExecuting || turn.TurnPath != null) return false;
        var track = ctx.SelectedTrack;
        if (track == null || track.Points.Count < 2) return false;
        var p = ctx.CurrentPosition;
        double heading = p.Heading * Math.PI / 180.0;
        double abHeading = track.Points.Count > 2
            ? LocalCurveHeading(track, p)
            : Math.Atan2(track.Points[1].Easting - track.Points[0].Easting, track.Points[1].Northing - track.Points[0].Northing);
        if (steeredLine is { Count: < 2 }) steeredLine = null;
        double lineHeading = steeredLine != null ? NearestSegmentHeading(steeredLine, p.Easting, p.Northing) : abHeading;
        double diff = Math.IEEERemainder(heading - lineHeading, 2 * Math.PI);
        // Off the line's direction (turning by hand) is not the end of a pass.
        if (Math.Abs(diff) > AlignmentTolerance && Math.PI - Math.Abs(diff) > AlignmentTolerance) return false;
        bool sameWay = Math.Abs(Math.IEEERemainder(heading - abHeading, 2 * Math.PI)) < Math.PI / 2;
        return _pathing.PassLeavesFieldAhead(track, abHeading, guidance.HowManyPathsAway, ctx.Boundary, ctx.WorkEndLine, p, sameWay,
            steeredLine, guidance.NudgeOffset, ToolShift(sameWay), rigFits: RigFitsBesideFence(in ctx, onToolLine: false));
    }

    /// <summary>The implement's side shift as the line steered has it, driven the way of <paramref name="sameWay"/>.</summary>
    private double ToolShift(bool sameWay) => Models.Track.PassGeometry.ToolShift(_configStore.Tool.Offset, sameWay);

    /// <summary>The compass heading (radians) of the segment of <paramref name="line"/> nearest (e, n).</summary>
    private static double NearestSegmentHeading(IReadOnlyList<Vec3> line, double e, double n)
    {
        double best = double.MaxValue, heading = 0;
        for (int i = 0; i < line.Count - 1; i++)
        {
            double ax = line[i].Easting, ay = line[i].Northing;
            double dx = line[i + 1].Easting - ax, dy = line[i + 1].Northing - ay;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-12) continue;
            double t = Math.Clamp(((e - ax) * dx + (n - ay) * dy) / len2, 0, 1);
            double ex = ax + dx * t - e, ey = ay + dy * t - n;
            double d = ex * ex + ey * ey;
            if (d < best) { best = d; heading = Math.Atan2(dx, dy); }
        }
        return heading;
    }

    /// <summary>
    /// The line AutoSteer has just joined, driven the way the tractor faces (AutoSteer takes the
    /// way within 90 degrees of the heading), leaves the outer boundary before it reaches the
    /// cultivated area: the tractor, in the headland, faces out of the field, and AutoSteer would
    /// steer it to the fence. Unlike <see cref="EndOfPassWithoutTurn"/> the tractor need not be on
    /// the line or along it. <paramref name="steeredLine"/> is the line steered on this pass when it
    /// is not the plain pass (bent round Go around obstacles), walked instead of it. The fence is
    /// looked for within <paramref name="reach"/> metres. Fork only.
    /// </summary>
    public bool LineAheadLeavesField(in TickContext ctx, GuidanceWorkingState guidance, IReadOnlyList<Vec3>? steeredLine = null,
        double reach = YouTurnPathingService.MaxWalkToFence)
    {
        var track = ctx.SelectedTrack;
        if (track == null || track.Points.Count < 2) return false;
        var p = ctx.CurrentPosition;
        double heading = p.Heading * Math.PI / 180.0;
        double abHeading = track.Points.Count > 2
            ? LocalCurveHeading(track, p)
            : Math.Atan2(track.Points[1].Easting - track.Points[0].Easting, track.Points[1].Northing - track.Points[0].Northing);
        bool sameWay = Math.Abs(Math.IEEERemainder(heading - abHeading, 2 * Math.PI)) < Math.PI / 2;
        return _pathing.PassLeavesFieldAhead(track, abHeading, guidance.HowManyPathsAway, ctx.Boundary, ctx.WorkEndLine, p, sameWay,
            steeredLine is { Count: >= 2 } ? steeredLine : null, guidance.NudgeOffset, ToolShift(sameWay), reach);
    }

    /// <summary>
    /// The line AutoSteer steers, driven the way the tractor faces, comes inside the outer
    /// boundary within <paramref name="reach"/> metres. Asked with the tractor and its implement
    /// outside a hard fence. <paramref name="fence"/> is the field's own boundary: the context's
    /// can be the U-turn's, which closes an open curve's opening (<see cref="CurveEndOpening"/>),
    /// so a line coming in through the opening looked as if it stayed outside.
    /// <paramref name="steeredLine"/> is the pass bent round Go around obstacles, when it is. Fork only.
    /// </summary>
    public bool LineComesIntoFieldAhead(in TickContext ctx, GuidanceWorkingState guidance, double reach,
        Boundary? fence = null, IReadOnlyList<Vec3>? steeredLine = null)
    {
        var track = ctx.SelectedTrack;
        if (track == null || track.Points.Count < 2) return true;
        var p = ctx.CurrentPosition;
        double heading = p.Heading * Math.PI / 180.0;
        double abHeading = track.Points.Count > 2
            ? LocalCurveHeading(track, p)
            : Math.Atan2(track.Points[1].Easting - track.Points[0].Easting, track.Points[1].Northing - track.Points[0].Northing);
        bool sameWay = Math.Abs(Math.IEEERemainder(heading - abHeading, 2 * Math.PI)) < Math.PI / 2;
        return _pathing.PassComesIntoFieldAhead(track, abHeading, guidance.HowManyPathsAway, fence ?? ctx.Boundary, p, sameWay, reach,
            steeredLine is { Count: >= 2 } ? steeredLine : null, guidance.NudgeOffset, ToolShift(sameWay));
    }

    /// <summary>
    /// Manually trigger a U-turn in the specified direction. Used for tracks along boundaries
    /// where automatic headland detection doesn't fire.
    /// </summary>
    public YouTurnEffects TriggerManual(
        bool turnLeft,
        bool isAutoSteerEngaged,
        in TickContext ctx,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn)
    {
        // Every way out but a started turn is a press that did nothing: the operator is told why.
        var effects = new YouTurnEffects { TellOperator = true };

        if (!isAutoSteerEngaged || ctx.SelectedTrack == null)
        {
            effects.StatusMessage = "Enable autosteer first";
            return effects;
        }

        if (turn.IsExecuting)
        {
            // Refuse to swap paths while the guidance service is actively following
            // one — doing so could whip the steering mid-arc.
            effects.StatusMessage = "U-turn already in progress";
            return effects;
        }

        // A turn tighter than AutoSteer steers this tractor is not made by hand either (fork only).
        _cycleSteering = SteeringNow(); // before the check and the build read the steering
        if (RadiusTighterThanSteered(_configStore.Vehicle, _configStore.Guidance.UTurnRadius) is string tooTight)
        {
            _logger.LogWarning("[ManualYouTurn] {Why}", tooTight);
            effects.StatusMessage = tooTight;
            // An automatic turn planned before the radius or the steering was changed is not left to be
            // driven either: with this radius no turn is planned (Sourcery on fork #572).
            if (turn.TurnPath != null)
            {
                DiscardPlannedTurn(turn);
                effects.SyncTurnPathToMap = true;
                effects.SyncNextTrackToMap = true;
            }
            return effects;
        }

        // If an auto-trigger plotted a path but it hasn't engaged yet, discard it so
        // the manual trigger's immediate arc takes over. Also drops a snake / alternate
        // target pass, so the manual turn completes by its own direction.
        if (turn.TurnPath != null) effects.SyncTurnPathToMap = true;
        DiscardPlannedTurn(turn);

        var track = ctx.SelectedTrack;
        if (track.Points.Count < 2)
        {
            effects.StatusMessage = "Invalid track";
            return effects;
        }

        var currentPosition = ctx.CurrentPosition;
        double headingRadians = currentPosition.Heading * Math.PI / 180.0;

        // The line's heading where the tractor is: the curve's local heading (AgOpenGPS
        // curve.manualUturnHeading), or A→B for an AB line. A curve's first-to-last-point
        // heading can be far off its local one, which turned the arc away from the tractor
        // and ended it short of the next pass.
        double abHeading;
        if (track.Points.Count > 2)
        {
            abHeading = LocalCurveHeading(track, currentPosition);
        }
        else
        {
            var trackPointA = track.Points[0];
            var trackPointB = track.Points[1];
            abHeading = Math.Atan2(trackPointB.Easting - trackPointA.Easting, trackPointB.Northing - trackPointA.Northing);
        }

        double headingDiff = headingRadians - abHeading;
        while (headingDiff > Math.PI) headingDiff -= 2 * Math.PI;
        while (headingDiff < -Math.PI) headingDiff += 2 * Math.PI;
        guidance.IsHeadingSameWay = Math.Abs(headingDiff) < Math.PI / 2;

        turn.IsTurnLeft = turnLeft;
        turn.WasHeadingSameWayAtTurnStart = guidance.IsHeadingSameWay;

        _logger.LogDebug("[ManualYouTurn] Triggering {Dir} turn, isHeadingSameWay={Way}",
            turnLeft ? "LEFT" : "RIGHT", guidance.IsHeadingSameWay);

        // With "Ignore worked tracks" the passes stepped over are the snake's worked ones (the map),
        // not Track.WorkedPaths, which a section on anywhere along a pass sets (fork only: the
        // automatic turns stopped reading it, official #815, and a manual turn still stepped over
        // a pass with only a short piece done).
        _pathing.ComputeNextTrack(track, abHeading, guidance, turn,
            ctx.UTurnSkipRows, ctx.IsSkipWorkedMode, ctx.SelectedTrack,
            ctx.IsSkipWorkedMode ? WorkedPasses(in ctx, track, guidance, turn, atEndOf: null) : null);
        effects.SyncNextTrackToMap = true;
        if (turn.NextTrack is { Points.Count: < 2 })
        {
            // The curve's offset removed all of that pass (#694): there is nothing to turn onto.
            DiscardPlannedTurn(turn);
            effects.StatusMessage = "No pass there: the curve is too tight";
            return effects;
        }
        effects.IsInYouTurnMapFlag = true;

        // Manual triggers skip the boundary-anchored Dubins pipeline used by auto turns.
        // The arc starts at the tractor's current position so the turn begins the instant
        // the path renders — no headland traversal, no entry/exit legs (#260).
        var path = _creation.CreateManualArcPath(
            ctx.CurrentPosition, abHeading, turnLeft,
            ctx.Boundary, guidance, ctx.UTurnSkipRows, turn.NextTrack, out bool obstacleInTheWay);

        if (path.Count > 2 && _cycleSteering != SteeringNow())
        {
            // A setting changed (from another thread) between the check of the radius and the turn made: it is
            // not started for a steering it was not checked for (Sourcery on fork #574). Fork only.
            _logger.LogWarning("[ManualYouTurn] The U-turn radius or the steering changed while the turn was made - not started");
            effects.StatusMessage = "The U-turn settings changed as the turn was made - press the U-turn button again";
        }
        else if (path.Count > 2)
        {
            turn.TurnPath = path;
            StampObstacles(ctx.Boundary);
            _plannedSteering = _cycleSteering;
            turn.YouTurnCounter = 0;
            effects.SyncTurnPathToMap = true;
            // Manual turns trigger immediately — no proximity check against the turn start.
            turn.IsTriggered = true;
            turn.IsExecuting = true;
            _missedSounded = false;
            ForgetDirectionChoice(turn);
            effects.StatusMessage = $"Manual {(turnLeft ? "left" : "right")} U-turn started";
            effects.TellOperator = false;
        }
        else if (obstacleInTheWay)
        {
            effects.StatusMessage = "No room for a U-turn here: it would cross an obstacle";
        }
        else
        {
            effects.StatusMessage = "Not enough room — turn would put the tool past the boundary";
        }

        return effects;
    }

    /// <summary>
    /// Clear all U-turn state. Called when closing a field. Safe to call at any time.
    /// </summary>
    public static void ClearState(YouTurnWorkingState turn)
    {
        turn.TurnOnArrowSide = false;
        turn.SnakeOrderWay = 0;
        ForgetDirectionChoice(turn);
        DiscardPlannedTurn(turn);
        turn.IsExecuting = false;
        turn.YouTurnCounter = 0;
        turn.CurrentZone = TractorZone.OutsideBoundary;
    }

    /// <summary>
    /// The active track changed: everything planned or driven on the old one goes (the turn,
    /// the pass it lands on, the snake order, the alternate pattern, the worked-pass cache).
    /// </summary>
    public void ForgetTrack(YouTurnWorkingState turn)
    {
        ClearState(turn);
        turn.SnakeSequence = null;
        turn.SnakeIndex = -1;
        turn.AltSign = 0;
        _coveredPasses.Clear();
        _cropLeft.Clear();
        _openAtEnd.Clear();
        _doneAtEnd.Clear();
        _repeatAtEnd.Clear();
        _landings.Clear();
        _failedEnd = null;
        _backAlong = null;
        ForgetSnakeEndsLogged();
    }

    /// <summary>
    /// The active track's line moved (same track, new points: Reference Line Nudge, an end trimmed):
    /// pass N is another strip of ground, so the snake order and everything remembered about each
    /// pass (worked on the map, open at this end, an end with no turn) go, and a turn planned but
    /// not yet driven with them: it leaves the old line and lands where the old pass was, so it is
    /// planned again. A turn being driven is left alone. Fork only.
    /// </summary>
    public void ForgetPassStatus(YouTurnWorkingState turn)
    {
        if (!turn.IsExecuting && (turn.TurnPath != null || turn.NextTrack != null)) DiscardPlannedTurn(turn);
        turn.SnakeSequence = null;
        turn.SnakeIndex = -1;
        _coveredPasses.Clear();
        _cropLeft.Clear();
        _openAtEnd.Clear();
        _doneAtEnd.Clear();
        _repeatAtEnd.Clear();
        _landings.Clear();
        _failedEnd = null;
        _backAlong = null;
        ForgetSnakeEndsLogged();
    }

    /// <summary>
    /// Is pass <paramref name="pass"/> one for AutoSteer to join when engaged in the headland with
    /// "Ignore worked tracks" (fork only)? The snake's own tests, so the pass AutoSteer joins and the
    /// passes the turns go to agree: not worked on the whole (<see cref="YouTurnPathingService.IsPassWorked"/>
    /// on the area the snake works, <see cref="SnakeArea"/>), and, given <paramref name="entry"/> (where
    /// the pass is entered and the way it is driven, heading in radians: the last point of the way
    /// through the headland, or the tractor already on the pass), its piece from that end not done
    /// (<see cref="YouTurnPathingService.IsPieceDoneAtThisEnd"/>): a bay cuts the pass and its piece on
    /// this side is worked, so joining it drives that piece again and stops at the bay (official #815,
    /// Baetas). A pass worked on the whole is not joined, even with its end here left: AutoSteer joins
    /// a clean pass (Renato), and the turns come back for such an end
    /// (<see cref="YouTurnPathingService.IsPassOpenAtThisEnd"/>).
    /// </summary>
    public bool IsPassToJoin(in TickContext ctx, Models.Track.Track track, int pass, double nudgeOffset, Vec3? entry = null)
    {
        var covered = ctx.IsPointCovered;
        if (_pathing.IsPassWorked(track, pass, nudgeOffset, ctx.Boundary, SnakeArea(in ctx), covered)) return false;
        if (covered == null || entry is not { } at || track.Points.Count < 2) return true;
        var position = new Position { Easting = at.Easting, Northing = at.Northing, Heading = at.Heading * 180.0 / Math.PI };
        double abHeading = track.Points.Count > 2
            ? LocalCurveHeading(track, position)
            : Math.Atan2(track.Points[1].Easting - track.Points[0].Easting, track.Points[1].Northing - track.Points[0].Northing);
        bool drivenSameWay = Math.Abs(Math.IEEERemainder(at.Heading - abHeading, 2 * Math.PI)) < Math.PI / 2;
        // The end tests look at the end ahead of the tractor; the end a pass is entered at lies
        // behind the way it is driven from there.
        return !_pathing.IsPieceDoneAtThisEnd(track, abHeading, pass, nudgeOffset, ctx.Boundary, ctx.WorkEndLine, position,
            headingSameWay: !drivenSameWay, headlandAhead: 0, covered);
    }

    /// <summary>
    /// Drop a planned turn that isn't being driven yet: the path, the next track and the
    /// snake / alternate target pass (#1203). The next tick plans a fresh one. Without the
    /// target reset, a later Normal or manual turn would complete onto the stale pass.
    /// </summary>
    public static void DiscardPlannedTurn(YouTurnWorkingState turn)
    {
        turn.TurnPath = null;
        turn.TurnAtObstacle = false;
        turn.TurnAtObstacleIndex = -1;
        turn.NextTrack = null;
        turn.IsTriggered = false;
        turn.ReturnPassTargetPath = null;
        turn.PlannedNextPath = null;
        // The operator's side from the U-turn arrow goes into the next plan too (#577).
        if (!turn.IsExecuting && turn.HeldDirectionLeft is { } held)
            turn.NextUTurnDirectionLeftOverride ??= held;
    }

    /// <summary>
    /// An automatic turn has started: whether it goes to the side the operator picked with the U-turn
    /// arrow, which <see cref="ForgetDirectionChoice"/> then forgets. Read when it lands
    /// (<see cref="SnakeWayAfterArrowTurn"/>). Only a turn to that side: an arrow refused (no pass
    /// with room on its side, <see cref="RefuseDirectionSwap"/>) leaves the turn on the planned side,
    /// and counted as the arrow's, a landing off the order set the next order's way by it (Sourcery on
    /// fork #474). Fork only.
    /// </summary>
    private static void TurnStartsOnArrowSide(YouTurnWorkingState turn) =>
        turn.TurnOnArrowSide = turn.HeldDirectionLeft is { } arrowLeft && arrowLeft == turn.IsTurnLeft;

    /// <summary>
    /// A snake turn that went to the side the operator picked with the U-turn arrow has landed on
    /// <paramref name="landed"/>, off the order planned (<see cref="YouTurnPathingService.AdvanceSnakeSequence"/>
    /// dropped it): the order planned again from there goes on the way the turn went
    /// (<see cref="YouTurnWorkingState.SnakeOrderWay"/>). It was planned the way with the shorter
    /// moves across the field, often back towards the side the operator had just turned away from,
    /// so the next turn went the other way and the arrow had to be pressed again (a tester's field,
    /// Eucaliptal, 3 Dec 2026: four rows skipped, the arrow sent the turn from 32L to 25L and the
    /// next turn went back towards 30L). Fork only.
    /// </summary>
    private void SnakeWayAfterArrowTurn(YouTurnWorkingState turn, bool hadOrder, int passBefore, int landed)
    {
        bool arrowSide = turn.TurnOnArrowSide;
        turn.TurnOnArrowSide = false;
        if (!hadOrder || turn.SnakeSequence != null || !arrowSide || landed == passBefore) return;
        turn.SnakeOrderWay = Math.Sign(landed - passBefore);
        _logger.LogDebug("[YouTurn] The U-turn arrow's turn left the snake order: planned again from path {Path} "
            + "going on to {Way} passes, as that turn went", landed, turn.SnakeOrderWay > 0 ? "higher" : "lower");
    }

    /// <summary>A turn has started: the arrow's side was for this turn, not the next.</summary>
    private static void ForgetDirectionChoice(YouTurnWorkingState turn)
    {
        turn.HeldDirectionLeft = null;
        turn.NextUTurnDirectionLeftOverride = null;
    }

    // ── Private helpers ─────────────────────────────────────────────────

    /// <summary>
    /// True when the tractor is on the path: within <see cref="OnPathLateralMeters"/> of its
    /// nearest segment and heading along that segment (within <see cref="AlignmentTolerance"/>).
    /// The heading test keeps the exit leg, which runs the other way on the next pass, and an
    /// omega's crossing legs from counting. No allocation; the path is a few hundred points.
    /// </summary>
    internal static bool IsOnPath(List<Vec3> path, Position position, double headingRadians)
    {
        double px = position.Easting, py = position.Northing;
        double bestD2 = double.MaxValue;
        int best = -1;
        for (int i = 0; i < path.Count - 1; i++)
        {
            double ax = path[i].Easting, ay = path[i].Northing;
            double dx = path[i + 1].Easting - ax, dy = path[i + 1].Northing - ay;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-9) continue;
            double t = ((px - ax) * dx + (py - ay) * dy) / len2;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            double ex = ax + t * dx - px, ey = ay + t * dy - py;
            double d2 = ex * ex + ey * ey;
            if (d2 < bestD2) { bestD2 = d2; best = i; }
        }
        if (best < 0 || bestD2 > OnPathLateralMeters * OnPathLateralMeters) return false;

        double segHeading = Math.Atan2(path[best + 1].Easting - path[best].Easting,
                                       path[best + 1].Northing - path[best].Northing);
        double diff = headingRadians - segHeading;
        while (diff > Math.PI) diff -= 2 * Math.PI;
        while (diff < -Math.PI) diff += 2 * Math.PI;
        return Math.Abs(diff) < AlignmentTolerance;
    }

    /// <summary>True when the tractor drives the way the path sets off (its first segment), within 90°.
    /// A tractor going back down the pass is not a candidate for a turn planned at the far end.</summary>
    internal static bool IsHeadingAlong(List<Vec3> path, double headingRadians)
    {
        double segHeading = Math.Atan2(path[1].Easting - path[0].Easting, path[1].Northing - path[0].Northing);
        double diff = headingRadians - segHeading;
        while (diff > Math.PI) diff -= 2 * Math.PI;
        while (diff < -Math.PI) diff += 2 * Math.PI;
        return Math.Abs(diff) < Math.PI / 2;
    }

    /// <summary>True when the tractor is level with or beyond the path's first point, measured
    /// along the way the path sets off. Until then the path is still ahead of it.</summary>
    internal static bool IsPastStart(List<Vec3> path, Position position)
    {
        double dx = path[1].Easting - path[0].Easting, dy = path[1].Northing - path[0].Northing;
        return (position.Easting - path[0].Easting) * dx + (position.Northing - path[0].Northing) * dy >= 0;
    }

    /// <summary>
    /// On an open curve, true when <paramref name="point"/> is not ahead of the tractor along the
    /// track (the way it drives it): the nearest point of the track to it comes no later than the
    /// tractor's. Behind the tractor in a straight line is not enough on a curve that comes back
    /// past itself: a boundary curve made the long way round leaves the opening between its ends
    /// at A on the line it comes in on at B, the same way, so a turn planned at B lies straight
    /// behind a tractor setting off from A, a whole pass ahead along the track (#694). AB lines
    /// and closed loops: true (the straight-line test decides).
    /// </summary>
    internal static bool IsBehindAlongTrack(Models.Track.Track track, Vec3 point, Position position, bool headingSameWay)
    {
        var pts = track.Points;
        if (pts.Count <= 2 || track.IsClosed) return true;
        int pointIdx = 0, tractorIdx = 0;
        double bestP = double.MaxValue, bestT = double.MaxValue;
        for (int i = 0; i < pts.Count; i++)
        {
            double pe = pts[i].Easting - point.Easting, pn = pts[i].Northing - point.Northing;
            double te = pts[i].Easting - position.Easting, tn = pts[i].Northing - position.Northing;
            double p2 = pe * pe + pn * pn, t2 = te * te + tn * tn;
            if (p2 < bestP) { bestP = p2; pointIdx = i; }
            if (t2 < bestT) { bestT = t2; tractorIdx = i; }
        }
        return headingSameWay ? pointIdx <= tractorIdx : pointIdx >= tractorIdx;
    }

    /// <summary>True when <paramref name="point"/> lies behind the tractor along its heading.</summary>
    internal static bool IsBehind(Vec3 point, Position position, double headingRadians)
    {
        double dx = point.Easting - position.Easting, dy = point.Northing - position.Northing;
        return dx * Math.Sin(headingRadians) + dy * Math.Cos(headingRadians) < 0;
    }

    private void HandleSnakeCreation(
        in TickContext ctx,
        Models.Track.Track track,
        double abHeading,
        Position currentPosition,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        // Plan the snake from the pass the tractor is on: at the first turn, and again when the
        // tractor isn't on the pass the plan has it on: the operator moved to another pass
        // midway (snap, or drove there), or a swapped turn left the order. Going on from the
        // old pass sent the turn onto a worked pass, or back onto the one the tractor was on.
        // Planned for the field as it was before the headland or the outer boundary changed (a
        // headland built again with another width): the passes in it and their order are not this
        // field's. The old order sent the turn the wrong way, onto a pass by the fence where it would
        // not build (Tapada da Casa).
        long fieldStamp = SnakeFieldStamp(ctx.Boundary, SnakeArea(in ctx));
        if (!YouTurnPathingService.IsSnakeOnPass(turn, guidance.HowManyPathsAway)
            || !ReferenceEquals(turn.SnakeSequence, _snakePlan) || fieldStamp != _snakePlanFieldStamp)
        {
            PlanSnake(in ctx, track, abHeading, guidance, turn, fieldStamp);
        }

        // This end was tried and no turn built: again every 1.5 s, silently (see _failedEnd).
        if (TriedJustNow(in ctx, track, guidance, turn, fieldStamp)) return;
        StartSearch(in ctx, track, guidance, turn, fieldStamp);

        // Never onto a worked pass: the next pass of the order that is still to do.
        var isWorked = WorkedPasses(in ctx, track, guidance, turn, atEndOf: abHeading);
        int? nextPath = _pathing.GetNextSnakePath(turn, isWorked);
        // An order planned before the headland or boundary changed can go on to a pass that is
        // no longer in the field: plan it again for the field as it is.
        if (nextPath is { } stale && !_pathing.IsPathInsideCultivated(track, abHeading, stale, ctx.Boundary, SnakeArea(in ctx)))
        {
            _logger.LogDebug("[YouTurn] Snake pass {Pass} is outside the field - planning the snake again", stale);
            PlanSnake(in ctx, track, abHeading, guidance, turn, fieldStamp);
            isWorked = WorkedPasses(in ctx, track, guidance, turn, atEndOf: abHeading);
            nextPath = _pathing.GetNextSnakePath(turn, isWorked);
        }
        if (nextPath == null)
        {
            // Every pass of the order is worked at this end, which is not every pass worked: one done
            // at this end only (its piece here worked, a turn onto it here landing on worked ground)
            // is still to do from its other end, or beyond the obstacle it is turned at. "Field
            // complete" was said with half the field left (TurnLandsOnWorkedPiece's field).
            int left = PassesWithCropLeft(in ctx, track, guidance, turn);
            bool firstAtThisEnd = FirstTimeAtThisEnd(in ctx, track, guidance, turn, fieldStamp, left);
            if (left > 0)
            {
                if (firstAtThisEnd)
                    _logger.LogDebug("[YouTurn] Snake: no pass to turn onto at this end, {Left} still to do from elsewhere", left);
                effects.StatusMessage = SnakeNoRoomMessage(left);
            }
            else
            {
                if (firstAtThisEnd) _logger.LogDebug("[YouTurn] Snake sequence complete — field done");
                effects.StatusMessage = "Field complete — all tracks worked";
            }
            SoundCreationFailed(effects);
            return;
        }

        // The operator swapped the direction: turn onto the nearest unworked pass on that side,
        // as AgOpenGPS's GetNextNotWorkedTrack does. CompleteTurn then plans the snake again
        // from that pass.
        int target = nextPath.Value;
        int operatorSide = 0; // the side the operator chose with the U-turn arrow, +1 higher passes
        // The arrow is the operator's side whichever way the order goes (TakeDirectionSwap keeps it
        // in HeldDirectionLeft): taken only when it asked for the other side, an arrow pointing the
        // order's way was forgotten, and with no turn onto the order's pass the nearest pass was
        // looked for on both sides.
        bool swappedSide = TakeDirectionSwap(turn, guidance, target);
        if (!swappedSide && turn.HeldDirectionLeft is { } arrowLeft)
            operatorSide = (arrowLeft ^ guidance.IsHeadingSameWay) ? 1 : -1; // as plannedLeft in TakeDirectionSwap
        if (swappedSide)
        {
            bool positive = target < guidance.HowManyPathsAway;
            operatorSide = positive ? 1 : -1;
            int skip = _pathing.GetNextUnworkedPathSkip(track, guidance.HowManyPathsAway, positive, ctx.UTurnSkipRows + 1, isWorked);
            int swapped = guidance.HowManyPathsAway + (positive ? skip : -skip);
            // Not onto a pass in the headland band with the sections off in it (SnakeLandable).
            if (SnakeLandable(in ctx, track, abHeading, swapped, guidance, turn))
                target = swapped;
            else
                RefuseDirectionSwap(swapped, effects);
        }

        // The order's next pass far along the headland, with passes still to do beside the tractor:
        // the nearest of those first, and the order is planned again from where the turn lands. The
        // order is fixed for the field (one pass in two, then back for the others), so with the passes
        // it had next worked before, its next one was ten passes over, an 80 m "turn" along the
        // headland, with the passes either side of the tractor still to do (Tapada da Casa, simulator:
        // 17R to 7R, with 16R and 14R open). Fork only.
        bool nearestTried = false;
        if (!swappedSide && Math.Abs(target - guidance.HowManyPathsAway) > MaxFallbackStep(ctx.UTurnSkipRows + 1))
        {
            var near = TurnOntoNearestOpenPass(in ctx, track, abHeading, headingRadians, guidance, turn, effects, isWorked, target, operatorSide,
                orderPassFar: true);
            if (near == Search.OutOfTime) GoOnNextCycle(turn, effects);
            if (near != Search.NoTurn) return;
            nearestTried = true;
        }

        // The order's next pass may be inside only at the far end (an hourglass field's other
        // lobe): a turn onto it here lands in the headland and drives out of the field.
        bool landable = SnakeLandable(in ctx, track, abHeading, target, guidance, turn);
        YouTurnCreationService.TurnPathResult? refused = null;
        if (landable)
        {
            // Tried earlier in this search, in a cycle that ran out of time: the same answer (no turn
            // built, or one across the crop: the nearest pass still to do).
            if (_searchNotBuilt.TryGetValue(target, out var notBuilt))
                refused = notBuilt;
            else if (_searchTurnsMade.TryGetValue(target, out var madeBefore) && turn.SnakeSequence is { } order)
            {
                // Built, with its checks passed, in a cycle that ran out of time before the pass beside
                // was built: as it was, and the pass beside now.
                int side = target >= guidance.HowManyPathsAway ? 1 : -1;
                if (PassBesideInstead(in ctx, track, abHeading, headingRadians, guidance, turn, effects,
                        isWorked, order, side, target, madeBefore.Result, madeBefore.Message, firstTaken: false, "Snake") == Search.OutOfTime)
                    GoOnNextCycle(turn, effects);
                return;
            }
            else if (!_searchCrossesCrop.Contains(target))
            {
                if (SearchOutOfTime())
                {
                    GoOnNextCycle(turn, effects);
                    return;
                }
                AimTurnAt(track, abHeading, guidance, turn, effects, target, "Snake");
                string? message = effects.StatusMessage;
                if (BuildForSearch(in ctx, track, headingRadians, abHeading, guidance, turn, effects) is not { } built)
                {
                    GoOnNextCycle(turn, effects); // the build goes on in the next cycle
                    return;
                }
                // Taken for its end left to do, and the turn lands short of it: worked at this end, and
                // the next pass of the order is looked for on the next cycle. One across the crop of the
                // passes between is not made: the nearest pass still to do is looked for, else the end.
                if (built.Path != null && !TurnLandsOffTheCrop(in ctx, track, abHeading, target, guidance, turn, effects, message)
                    && !TurnCrossesCrop(in ctx, track, target, guidance, turn, effects, message))
                {
                    if (!TurnMissesOpenEnd(in ctx, track, target, turn, effects, message)
                        && !TurnRepeatsLanding(in ctx, track, target, turn, effects, message)
                        && !TurnLandsOnWorkedPiece(in ctx, target, turn, effects, message)
                        && turn.SnakeSequence is { } sequence)
                    {
                        // Made before an obstacle, or seated back for one: the pass beside with the
                        // teardrop, when it leaves less to do (fork only).
                        int side = target >= guidance.HowManyPathsAway ? 1 : -1;
                        if (PassBesideInstead(in ctx, track, abHeading, headingRadians, guidance, turn, effects,
                                isWorked, sequence, side, target, built, message, firstTaken: true, "Snake") == Search.OutOfTime)
                            GoOnNextCycle(turn, effects);
                    }
                    return;
                }
                if (built.Path == null) refused = _searchNotBuilt[target] = built;
                else _searchCrossesCrop.Add(target);
            }
        }
        else
        {
            _logger.LogDebug("[YouTurn] Snake pass {Pass} is too short inside the field at this end", target);
            if (DrivesOnAcrossGap(in ctx, track, abHeading, guidance, turn, effects)) return;
        }

        // No turn onto the order's pass here: the nearest pass still to do that has room at this
        // end, and the order is planned again from where the turn lands. Only the order's pass was
        // tried, so with the far side of the field next in the order, the end of the field was said
        // with a pass three over left to do (Tapada da Casa: 31R, then 7L across the field, 28R open).
        // Ours, not AgOpenGPS's: its GetNextNotWorkedTrack starts at the skip in the turn's direction
        // and steps outward past worked tracks, checks neither room nor whether the turn builds, and
        // never looks at the other side.
        if (!nearestTried)
        {
            var near = TurnOntoNearestOpenPass(in ctx, track, abHeading, headingRadians, guidance, turn, effects, isWorked, target, operatorSide);
            if (near == Search.OutOfTime) GoOnNextCycle(turn, effects);
            if (near != Search.NoTurn) return;
        }

        if (refused is { } failed)
        {
            // Aimed at the order's pass again: the map and the message are about that one.
            AimTurnAt(track, abHeading, guidance, turn, effects, target, "Snake");
            ReportNoTurn(failed, effects);
            RememberFailedEnd(in ctx, track, guidance, turn, fieldStamp);
            return;
        }
        // No turn, and the order's pass was not one to aim at: a nearest pass tried and not built
        // is not the next pass either (it stayed drawn as the next line, with no turn to it).
        if (turn.NextTrack != null)
        {
            turn.NextTrack = null;
            turn.ReturnPassTargetPath = null;
            effects.SyncNextTrackToMap = true;
        }
        effects.StatusMessage = SnakeNoRoomMessage(PassesStillToDo(turn, guidance, isWorked));
        SoundCreationFailed(effects);
        RememberFailedEnd(in ctx, track, guidance, turn, fieldStamp);
    }

    /// <summary>
    /// The passes of the snake's order still to do, the one the tractor is on left out: told with
    /// the no-room message (<see cref="SnakeNoRoomMessage"/>).
    /// </summary>
    private static int PassesStillToDo(YouTurnWorkingState turn, GuidanceWorkingState guidance, Func<int, bool> isWorked)
    {
        if (turn.SnakeSequence is not { } seq) return 0;
        var left = new HashSet<int>();
        foreach (int pass in seq)
            if (pass != guidance.HowManyPathsAway && !isWorked(pass)) left.Add(pass);
        return left.Count;
    }

    /// <summary>
    /// The passes of the snake's order with crop still to work, whatever end they are worked from,
    /// the one the tractor is on left out: what is left when every pass counts worked at this end
    /// (<see cref="YouTurnPathingService.HasCropLeft"/>, asked once for each pass not worked and kept
    /// with <see cref="_coveredPasses"/>; nothing is asked with every pass worked).
    /// </summary>
    private int PassesWithCropLeft(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance, YouTurnWorkingState turn)
    {
        if (turn.SnakeSequence is not { } seq) return 0;
        var worked = WorkedPasses(in ctx, track, guidance, turn, atEndOf: null);
        var area = SnakeArea(in ctx);
        var left = new HashSet<int>();
        foreach (int pass in seq)
        {
            if (pass == guidance.HowManyPathsAway || worked(pass)) continue;
            if (!_cropLeft.TryGetValue(pass, out bool crop))
                _cropLeft[pass] = crop = _pathing.HasCropLeft(track, pass, guidance.NudgeOffset, ctx.Boundary, area, ctx.IsPointCovered);
            if (crop) left.Add(pass);
        }
        return left.Count;
    }

    /// <summary>
    /// No turn at this end onto any pass the snake still has to do. With passes left the message
    /// says how many: "End of field reached" was read as the field done with 23 passes left (the beta
    /// robot on Tapada da Casa: the order did the west side first, and its last pass there ended in a
    /// corner by the fence with no pass to turn onto). The operator drives over to them by hand. The
    /// words "no room on the next pass at this end" stay: the field job harness reads them as "take
    /// over here", not as the end of the field. Fork only.
    /// </summary>
    public static string SnakeNoRoomMessage(int passesLeft) => passesLeft switch
    {
        <= 0 => "End of field reached - no room on the next pass at this end",
        1 => "1 pass still to do, but no room on the next pass at this end",
        _ => string.Format(CultureInfo.InvariantCulture, "{0} passes still to do, but no room on the next pass at this end", passesLeft),
    };

    // The snake with no pass to turn onto at this end asks again on every GPS cycle while the end is
    // ahead (nothing is built, so no failed end is remembered: TriedJustNow), and its line was written
    // on every cycle: 1,289 of a bug report's 2000 lines ("no pass to turn onto"), then 1,992 ("field
    // done", parked), so each report reached back 20 to 48 s (the mini PC's simulator at 10x, Couto da
    // Ribeira, 1 Dec 2026; at 1x, 200 s). Written once for each end and passes left. Fork only.
    // The last few ends are kept, not only the last one: two ends asked in turn (the pass flickering
    // between two as the tractor drives along the line between them, turned round and back) wrote the
    // line at every change (Sourcery on fork #432).
    private readonly (EndTried End, int Left)?[] _snakeEndsLogged = new (EndTried End, int Left)?[SnakeEndsLoggedKept];
    private int _snakeEndsLoggedNext;
    private const int SnakeEndsLoggedKept = 8;

    /// <summary>
    /// Is this the first cycle the snake has no pass to turn onto at this end, with
    /// <paramref name="left"/> passes still to do? The end is <see cref="EndKey"/>'s: the pass, the
    /// direction, the order, the field and the settings; a change of any of them says it again, unless
    /// that end, with as many passes left, is one of the last <see cref="SnakeEndsLoggedKept"/> said.
    /// </summary>
    private bool FirstTimeAtThisEnd(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, long fieldStamp, int left)
    {
        var key = (EndKey(in ctx, track, guidance, turn, fieldStamp), left);
        foreach (var said in _snakeEndsLogged)
            if (said is { } s && s.Equals(key)) return false;
        _snakeEndsLogged[_snakeEndsLoggedNext] = key;
        _snakeEndsLoggedNext = (_snakeEndsLoggedNext + 1) % SnakeEndsLoggedKept;
        return true;
    }

    private void ForgetSnakeEndsLogged()
    {
        Array.Clear(_snakeEndsLogged);
        _snakeEndsLoggedNext = 0;
    }

    // An end where no turn was made onto the order's pass or the nearest open passes (a hard fence
    // the turns don't clear: each build moves the turn back 0.5 m at a time, up to 30 m), and in the
    // normal and alternative modes an end where no turn was made (TriedJustNow). Tick
    // looks for a turn on every GPS cycle while the end is ahead, and the passes tried here
    // tripled the builds of each look, so the end is remembered and tried again every 1.5 s
    // (FailedEndRetryCycles: AgOpenGPS waits that long, makeUTurnCounter, before it builds again
    // after a reset), silently: the operator was told once (_creationFailSounded), and a turn
    // that comes to fit as the tractor moves on is planned without a word. Tried at once when
    // something that can change the answer does: the pass, the direction of travel, the nudge,
    // the snake order, the field or headland (SnakeFieldStamp), the skip, the U-turn arrow or a
    // turn setting (the operator lowering the radius to make it fit). Forgotten when a turn is
    // planned or driven, when Tick has not looked for a turn for 1.5 s, the track changes or U-turn
    // is switched off.
    //
    // Fork only: tried again only once the tractor has also moved on a tenth of the way to the end
    // (2 m at least: RetryAfterMoving), and after the 15 cycles times the time-lapse, so as often in
    // real time at 10x as at 1x. Turns are looked for from 2 km before the end, and a try where no turn
    // fits near obstacles is long: on the mini PC (Couto da Ribeira, 24 Nov 2026) 0.33 s, every 15
    // cycles from 300 m before the end, so the simulator's 10x ran at 2.6x; a parked tractor tried the
    // same end every 1.5 s for nothing. What a try writes in the log is left out when it makes no turn
    // again (YouTurnLog), as the first try wrote it.
    private EndTried? _failedEnd;
    private int _failedEndCycles;
    private int _failedEndIdle; // cycles in a row not looking for a turn since one did not build
    private double _failedEndEast, _failedEndNorth; // where the tractor was at the last try
    private const int FailedEndRetryCycles = 15; // GPS cycles at 10 Hz
    private const double RetryMinMove = 2.0;      // m
    private const double RetryMoveShare = 0.1;    // of the distance to the end

    private readonly record struct EndTried(Models.Track.Track Track, int Pass, bool HeadingSameWay, double Nudge,
        List<int>? Snake, long FieldStamp, int SkipRows, bool? Arrow, int Settings);

    /// <summary>No turn was built at this end: it is not tried again until <see cref="TriedJustNow"/> says.</summary>
    private void RememberFailedEnd(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, long fieldStamp)
    {
        _failedEnd = EndKey(in ctx, track, guidance, turn, fieldStamp);
        _failedEndCycles = 0;
        _failedEndEast = ctx.CurrentPosition.Easting;
        _failedEndNorth = ctx.CurrentPosition.Northing;
    }

    /// <summary>
    /// How far the tractor goes on before an end where no turn was built is tried again: a tenth of
    /// the way to it, 2 m at least. Far from the end, moving on changes little of what a turn there
    /// meets; near it, the end is tried every 2 m. Fork only.
    /// </summary>
    internal static double RetryAfterMoving(double distanceToEnd) =>
        distanceToEnd < MaxDistanceToCreate ? Math.Max(RetryMinMove, RetryMoveShare * distanceToEnd) : RetryMinMove;

    /// <summary>
    /// This end was tried a moment ago and no turn was made, so it is not tried again this cycle
    /// (<see cref="_failedEnd"/>), in every mode: not before <see cref="FailedEndRetryCycles"/> cycles
    /// (times <see cref="TickContext.TimeLapse"/>) and the tractor <see cref="RetryAfterMoving"/> on.
    /// When it is tried, the side the operator picked
    /// with the U-turn arrow goes into the try again: the try that made no turn took the arrow
    /// (<see cref="TakeDirectionSwap"/>), so the retry 1.5 s later turned the other way. Kept in
    /// <see cref="YouTurnWorkingState.HeldDirectionLeft"/> until a turn starts, as a planned turn
    /// dropped before then gets it back (<see cref="DiscardPlannedTurn"/>, #577). As official #888.
    /// </summary>
    private bool TriedJustNow(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, long fieldStamp)
    {
        if (_failedEnd is { } failedEnd && failedEnd == EndKey(in ctx, track, guidance, turn, fieldStamp))
        {
            int cycles = ++_failedEndCycles;
            double moved = Math.Sqrt(
                (ctx.CurrentPosition.Easting - _failedEndEast) * (ctx.CurrentPosition.Easting - _failedEndEast)
                + (ctx.CurrentPosition.Northing - _failedEndNorth) * (ctx.CurrentPosition.Northing - _failedEndNorth));
            if (cycles < FailedEndRetryCycles * Math.Max(1.0, ctx.TimeLapse)
                || !(moved >= RetryAfterMoving(turn.DistanceToHeadland)))
                return true;
            HoldRetryLog(moved);
            _logger.LogDebug("[YouTurn] Trying the end again (no turn built here {Cycles} GPS cycles and {Moved:F1} m ago)",
                cycles, moved);
        }
        _failedEnd = null;
        _failedEndCycles = 0;
        if (turn.HeldDirectionLeft is { } held)
            turn.NextUTurnDirectionLeftOverride ??= held;
        return false;
    }

    // ── A try again held in the log (fork only) ─────────────────────────
    private List<YouTurnLog.Line>? _retryLines; // what this try again has written, held
    private long _retryStartedAt;               // Stopwatch timestamp
    private int _retryBuildsBefore;
    private double _retryMoved;
    private int _retryTick;                     // the Tick it started in

    /// <summary>What the try again of a failed end writes is held from here (<see cref="EndRetryLog"/>).</summary>
    private void HoldRetryLog(double moved)
    {
        if (_retryLines is { } earlier) YouTurnLog.Write(earlier); // never left unresolved; written to be safe
        _retryLines = new List<YouTurnLog.Line>();
        _retryStartedAt = Stopwatch.GetTimestamp();
        _retryBuildsBefore = _creation.TurnPathBuilds;
        _retryMoved = moved;
        _retryTick = _ticks;
        YouTurnLog.HoldInto(_retryLines);
    }

    /// <summary>
    /// At the end of a cycle with a try again held: still held while the snake's search goes on in the
    /// next cycle; written when the try made a turn (or anything but no turn at the same end again);
    /// left out when it made no turn again, with one line saying so. <paramref name="effects"/> null:
    /// the cycle failed, and what it wrote is written.
    /// </summary>
    private void EndRetryLog(YouTurnWorkingState turn, YouTurnEffects? effects)
    {
        if (_retryLines is not { } lines) return;
        if (effects != null && _searchStopped is { } stopped && stopped.Tick == _ticks) return;
        _retryLines = null;
        if (effects != null && turn.TurnPath == null && _failedEnd != null && _failedEndCycles == 0)
        {
            _logger.LogDebug(
                "[YouTurn] Tried the end again {Moved:F0} m on: still no turn ({Builds} built, {Ms:F0} ms; {Lines} lines as the first try's left out){Said}",
                _retryMoved, _creation.TurnPathBuilds - _retryBuildsBefore,
                Stopwatch.GetElapsedTime(_retryStartedAt).TotalMilliseconds, lines.Count,
                string.IsNullOrEmpty(effects.StatusMessage) ? "" : ": " + effects.StatusMessage);
            return;
        }
        YouTurnLog.Write(lines);
    }

    /// <summary>
    /// The field an end was tried on, for the normal and alternative modes: the turn line, the
    /// operator's headland (the side of the first turn), the fence made hard or soft and the obstacles
    /// (a turn at one, or blocked by one), so an edit of any of them tries the end again at once.
    /// </summary>
    private static long EndFieldStamp(in TickContext ctx) =>
        ((SnakeFieldStamp(ctx.Boundary, ctx.HeadlandLine) * 31 + SnakeFieldStamp(null, ctx.WorkHeadlandLine)) * 31
            + (ctx.Boundary?.OuterBoundary?.IsHard == true ? 1 : 0)) * 31
        + YouTurnCreationService.ObstacleStamp(ctx.Boundary);

    private EndTried EndKey(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, long fieldStamp)
    {
        var c = _configStore;
        var g = c.Guidance;
        int settings = HashCode.Combine(
            HashCode.Combine(g.UTurnRadius, g.UTurnDistanceFromBoundary, g.UTurnExtension, g.UTurnSmoothing, g.UTurnStyle,
                g.UTurnCrossGap, g.GoAroundRadius, g.GoAroundMargin),
            HashCode.Combine(c.ActualToolWidth, c.Tool.Width, c.Tool.Overlap,
                AgOpenWeb.Models.Tool.RigGeometry.Stamp(c.Vehicle, c.Tool), c.Vehicle.TrackWidth, ctx.IsSkipWorkedMode,
                c.ForkExtras.Off),
            HashCode.Combine(ctx.HeadlandCalculatedWidth, ctx.HeadlandDistance, ctx.IsAlternateSkipMode, g.UTurnForFrontTool,
                g.UTurnForTrailedTool, g.UTurnTrailedOpen, c.Tool.MayPassOverLowObstacles, g.UTurnTeardrop),
            HashCode.Combine(g.UTurnNearCrop, c.Tool.IsHeadlandSectionControl, g.LineEntryStraight,
                YouTurnCreationService.NearCropStamp(c),
                // What gives the tractor's tightest turn: a build stopped between two cycles is not gone on
                // with for another steering, and an end with no turn is tried again (Sourcery on fork #572).
                c.Vehicle.Wheelbase, c.Vehicle.MaxSteerAngle));
        return new EndTried(track, guidance.HowManyPathsAway, guidance.IsHeadingSameWay, guidance.NudgeOffset,
            turn.SnakeSequence, fieldStamp, ctx.UTurnSkipRows, turn.NextUTurnDirectionLeftOverride, settings);
    }

    /// <summary>
    /// The furthest pass the fallback turns onto: twice the skip's step (4 passes with 1 row
    /// skipped). Further, the "U-turn" runs along the headland across the field (W1 on Baetas:
    /// 80 m in two minutes, and 128 m onto a pass that took the tractor out of the field), and
    /// AgOpenGPS never goes there (GetNextNotWorkedTrack steps outward on the turn's side past
    /// worked tracks): the end of the field is said and the operator decides.
    /// </summary>
    private static int MaxFallbackStep(int skipStep) => 2 * skipStep;

    /// <summary>At most this many passes still to do are looked at on each side for one with room.</summary>
    private const int MaxOpenPassesLookedAt = 6;

    // ── The snake's search spread over GPS cycles (fork only) ───────────
    // The snake builds a turn onto each pass it tries (the order's, then the nearest still to do on
    // each side), and every build runs inside the GPS cycle, before the cycle steers. A build near
    // obstacles and a hard fence took 0.1 to 0.5 s on a tester's tablet (a Surface Pro 4), seated back
    // a few metres at a time and scanned "anywhere along the pass", and one search built up to eight:
    // cycles of 1.0 to 1.24 s, so AutoSteer went off with "no GPS/guidance update for over 1 s" (#169)
    // four times in 16 minutes, three of them within 15 s at one end, as the end is tried again every
    // 1.5 s (Couto da Ribeira, the Puma, 23 Nov 2026). In a live cycle the search now stops before its
    // next build once it has run LiveCyclePlanningBudget, and goes on in the next cycle where it
    // stopped: the passes it built onto give the same answer (_searchNotBuilt, _searchCrossesCrop),
    // the ones a turn dropped as worked at this end are worked, as before. At least one build per
    // cycle, so the search always ends; nothing is said or sounded until it has. A search that is not
    // gone on with in the very next cycle starts again from the start.
    //
    // One build is many tries too (a front implement's centre, then the pivot, each seated back a few
    // metres at a time, along the pass, the teardrop), and a single build took 1.7 s in the cloud: the
    // first turn looked for after AutoSteer went on at Couto da Ribeira's pass 28R before Inner 1, the
    // Puma's 8 m front boom planned for, the snake (1 Dec 2026; 0.9 s for the boom, 0.8 s for the
    // pivot), and AutoSteer went off with #169's message. The build now stops between two of its tries
    // once the cycle's time is up (YouTurnCreationService.TurnBuild) and goes on in the next cycle
    // (_pendingBuild), the search walking again to it as it does to a stopped build's place. At least
    // one try per cycle. The normal and alternative modes search too, with their one build. The turn is
    // built from where the tractor was when it started: a turn planned ahead is joined from the pass as
    // ever, and one whose arc is behind the tractor by then is turned from here or said missed, as any.

    /// <summary>
    /// How long the search for a turn may run in one live GPS cycle before it stops and goes on in the
    /// next (<see cref="TickContext.PlanningBudget"/>; the pipeline gives it to live cycles only). With the
    /// one try of a build it always makes, a cycle stays well under
    /// <c>AutoSteerService.GuidanceStaleLimit</c> (1 s).
    /// </summary>
    public static readonly TimeSpan LiveCyclePlanningBudget = TimeSpan.FromMilliseconds(250);

    private enum Search { Turn, NoTurn, OutOfTime }

    private int _ticks;                 // GPS cycles (Tick and CycleWithoutTick), to tell the very next one
    private long _searchStartedAt;      // Stopwatch timestamp of this cycle's search
    private TimeSpan? _searchBudget;
    private bool _searchBuilt;          // a turn was built in this cycle's search
    private EndTried _searchKey;
    private (EndTried Key, int Tick)? _searchStopped; // the search that ran out of time, and the Tick it did
    // Passes built onto in this search: no turn built (its result, for the message), or a turn that
    // drove across the crop of the passes between (TurnCrossesCrop) or landed on a piece of the pass
    // with no crop to drive to (TurnLandsOffTheCrop).
    private readonly Dictionary<int, YouTurnCreationService.TurnPathResult> _searchNotBuilt = new();
    private readonly HashSet<int> _searchCrossesCrop = new();
    // Passes the pass beside was looked for on with no room at this end, in this search (PassBesideInstead).
    private readonly HashSet<int> _searchNotLandable = new();
    // A build stopped between two of its tries when the cycle's time ran out, the turn it is for (the
    // search's end, the pass aimed at, the side, the offset) and the Tick it stopped in: gone on with in
    // the very next cycle when the search comes to the same turn, else dropped.
    private YouTurnCreationService.TurnBuild? _pendingBuild;
    // The turn taken when it was moved towards the crop (its path, the speed it was driven at in the model,
    // YouTurnCreationService.NearCropKmh, and the turn as planned at the turn line): planned again once the
    // tractor goes faster, or the turn as planned put in its place too near the turn for that. Fork only.
    private YouTurnCreationService.TurnPathResult? _nearCropPlanned;
    private (EndTried End, int? Pass, bool Left, double Offset) _pendingBuildFor;
    private int _pendingBuildTick;

    /// <summary>
    /// A GPS cycle in which <see cref="Tick"/> is not run (AutoSteer off, U-turns off, no line, a way onto
    /// the pass driven) is a cycle too: a search or a build stopped in the cycle before is not gone on
    /// with after it. Counted by Tick alone, a search stopped before AutoSteer went off went on with what
    /// it had found when it came on again, wherever the tractor had been driven since (Sourcery on fork #324).
    /// </summary>
    public void CycleWithoutTick() => _ticks++;

    /// <summary>This cycle's search stopped and goes on in the next (<see cref="GoOnNextCycle"/>).</summary>
    private bool SearchGoesOnNextCycle => _searchStopped is { } stopped && stopped.Tick == _ticks;

    /// <summary>
    /// The search at this end starts: the one stopped in the last cycle goes on with what it found
    /// (the same end: the pass, the way, the order, the field, the arrow and the settings), any other
    /// starts afresh.
    /// </summary>
    private void StartSearch(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, long fieldStamp)
    {
        _searchKey = EndKey(in ctx, track, guidance, turn, fieldStamp);
        bool goesOn = _searchStopped is { } stopped && stopped.Tick == _ticks - 1 && stopped.Key == _searchKey;
        _searchStopped = null;
        if (!goesOn)
        {
            _searchNotBuilt.Clear();
            _searchCrossesCrop.Clear();
            _searchNotLandable.Clear();
            _searchTurnsMade.Clear();
            if (_retryLines is { } unfinished && _retryTick != _ticks)
            {
                // A try again stopped in the last cycle and not gone on with (another end, or later):
                // what it wrote is written as it was, and this search writes as usual.
                _retryLines = null;
                YouTurnLog.HoldInto(null);
                YouTurnLog.Write(unfinished);
            }
        }
        else if (_retryLines != null)
        {
            YouTurnLog.HoldInto(_retryLines); // a try again of a failed end, gone on with
        }
        _searchStartedAt = Stopwatch.GetTimestamp();
        _searchBudget = ctx.PlanningBudget;
        _searchBuilt = false;
    }

    /// <summary>This cycle's search has built a turn and had its time: it stops before the next build.</summary>
    private bool SearchOutOfTime() =>
        _searchBudget is { } budget && _searchBuilt && Stopwatch.GetElapsedTime(_searchStartedAt) >= budget;

    /// <summary>The turn onto the pass aimed at (<see cref="BuildTurnPath"/>); null when its build ran out of
    /// this cycle's time and goes on in the next: the caller stops the search (<see cref="Search.OutOfTime"/>).</summary>
    private YouTurnCreationService.TurnPathResult? BuildForSearch(in TickContext ctx, Models.Track.Track track,
        double headingRadians, double abHeading, GuidanceWorkingState guidance, YouTurnWorkingState turn, YouTurnEffects effects)
    {
        var built = BuildTurnPath(in ctx, track, headingRadians, abHeading, guidance, turn, effects);
        _searchBuilt = true;
        return built;
    }

    /// <summary>
    /// The Stopwatch timestamp a build in this cycle's search stops at (between two of its tries), or
    /// null with no budget: the whole build in this call.
    /// </summary>
    private long? BuildDeadline() => _searchBudget is { } budget
        ? _searchStartedAt + (long)(budget.TotalSeconds * Stopwatch.Frequency)
        : null;

    /// <summary>
    /// The search stopped for this cycle: no turn yet, nothing said, and no pass drawn as the next line
    /// (the last one tried was aimed at). Gone on with in the next cycle.
    /// </summary>
    private void GoOnNextCycle(YouTurnWorkingState turn, YouTurnEffects effects)
    {
        _searchStopped = (_searchKey, _ticks);
        _logger.LogDebug("[YouTurn] Looking for a turn took {Ms:F0} ms this cycle - going on in the next",
            Stopwatch.GetElapsedTime(_searchStartedAt).TotalMilliseconds);
        if (turn.NextTrack != null)
        {
            turn.NextTrack = null;
            turn.ReturnPassTargetPath = null;
            effects.SyncNextTrackToMap = true;
        }
    }

    /// <summary>
    /// A turn onto the nearest pass of the snake order other than <paramref name="orderPass"/> that is
    /// still to do and has room at this end, on the side the order is going first (the passes on the
    /// other side are the ones it comes back for), then on the other side; only on the operator's
    /// side when they chose one. On each side a pass at least the skip away comes before a nearer one
    /// (a turn onto the next pass is a loop), and one turn is built: when the nearest does not fit
    /// (a hard fence on that side), the ones further that way fit no better. <see cref="Search.Turn"/>
    /// when one was built and is the planned turn; <see cref="Search.OutOfTime"/> when this cycle's
    /// time for the search ran out before the next build (<see cref="SearchOutOfTime"/>). Ours: AgOpenGPS (CYouTurn.GetNextNotWorkedTrack) only steps outward
    /// on the turn's side past worked tracks; the other side, passes nearer than the skip and the
    /// room and build checks are not in it. Passes up to <see cref="MaxFallbackStep"/> away are looked
    /// at, or with <paramref name="orderPassFar"/> (asked before the order's pass, which is further than
    /// that) every pass nearer than the order's.
    /// </summary>
    private Search TurnOntoNearestOpenPass(
        in TickContext ctx,
        Models.Track.Track track,
        double abHeading,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects,
        Func<int, bool> isWorked,
        int orderPass,
        int operatorSide,
        bool orderPassFar = false)
    {
        if (turn.SnakeSequence is not { } seq) return Search.NoTurn;
        int current = guidance.HowManyPathsAway;
        int skip = ctx.UTurnSkipRows + 1;
        int orderSide = orderPass >= current ? 1 : -1;
        int[] sides = operatorSide != 0 ? new[] { operatorSide } : new[] { orderSide, -orderSide };
        // Asked before a far order pass, any pass nearer than it is a shorter way: within twice the
        // skip only, the order's own pass further over was tried and nearer ones were not (Tapada da
        // Casa: on 21R the order's 8R was 13 passes over, 15R six over was never looked at, and the
        // turn onto 8R did not build).
        int reach = orderPassFar ? Math.Abs(orderPass - current) - 1 : MaxFallbackStep(skip);
        foreach (int side in sides)
        {
            var candidates = seq.Distinct()
                .Where(p => p != orderPass && Math.Sign(p - current) == side && Math.Abs(p - current) <= reach)
                .OrderBy(p => Math.Abs(p - current) < skip ? 1 : 0)
                .ThenBy(p => Math.Abs(p - current));
            int looked = 0;
            foreach (int pass in candidates)
            {
                if (isWorked(pass)) continue;
                if (++looked > MaxOpenPassesLookedAt) break;
                if (!SnakeLandable(in ctx, track, abHeading, pass, guidance, turn))
                    continue;
                // Tried earlier in this search, in a cycle that ran out of time: the same answer.
                if (_searchNotBuilt.TryGetValue(pass, out var notBuilt))
                {
                    // No turn onto it before an obstacle: the pass beside with the teardrop (fork only).
                    var besideOfNone = PassBesideInstead(in ctx, track, abHeading, headingRadians, guidance, turn, effects,
                        isWorked, seq, side, pass, notBuilt, null, firstTaken: false);
                    if (besideOfNone != Search.NoTurn) return besideOfNone;
                    break;
                }
                if (_searchCrossesCrop.Contains(pass)) continue;
                // Built and taken earlier in this search, the pass beside still to look at (a cycle that
                // ran out of time before it): the same turn (fork only).
                if (_searchTurnsMade.TryGetValue(pass, out var madeBefore))
                    return PassBesideInstead(in ctx, track, abHeading, headingRadians, guidance, turn, effects,
                        isWorked, seq, side, pass, madeBefore.Result, madeBefore.Message, firstTaken: false);
                if (SearchOutOfTime()) return Search.OutOfTime;
                AimTurnAt(track, abHeading, guidance, turn, effects, pass, "Snake (nearest open pass)");
                string? message = effects.StatusMessage;
                if (BuildForSearch(in ctx, track, headingRadians, abHeading, guidance, turn, effects) is not { } built)
                    return Search.OutOfTime; // the build goes on in the next cycle
                if (built.Path != null)
                {
                    // Lands on a piece of the pass with no crop to drive to: the next one.
                    if (TurnLandsOffTheCrop(in ctx, track, abHeading, pass, guidance, turn, effects, message))
                    {
                        _searchCrossesCrop.Add(pass);
                        continue;
                    }
                    // Taken for its end left to do, and the turn lands short of it: the next one.
                    if (TurnMissesOpenEnd(in ctx, track, pass, turn, effects, message)) continue;
                    // Lands where a turn landed before, on worked ground: the next one.
                    if (TurnRepeatsLanding(in ctx, track, pass, turn, effects, message)) continue;
                    // Lands on a piece of the pass worked as far as its next end: the next one.
                    if (TurnLandsOnWorkedPiece(in ctx, pass, turn, effects, message)) continue;
                    // Drives across the crop of the passes between: the next one.
                    if (TurnCrossesCrop(in ctx, track, pass, guidance, turn, effects, message))
                    {
                        _searchCrossesCrop.Add(pass);
                        continue;
                    }
                    if (orderPassFar)
                        _logger.LogDebug("[YouTurn] Snake pass {Order} is {Count} passes over - turning onto pass {Pass}, the nearest still to do",
                            orderPass, Math.Abs(orderPass - current), pass);
                    else
                        _logger.LogDebug("[YouTurn] Snake pass {Order} has no turn at this end - turning onto pass {Pass}, the nearest still to do",
                            orderPass, pass);
                    // Before an obstacle, or seated back for one: the pass beside may leave less to do (fork only).
                    return PassBesideInstead(in ctx, track, abHeading, headingRadians, guidance, turn, effects,
                        isWorked, seq, side, pass, built, message, firstTaken: true);
                }
                _searchNotBuilt[pass] = built;
                var beside = PassBesideInstead(in ctx, track, abHeading, headingRadians, guidance, turn, effects,
                    isWorked, seq, side, pass, built, null, firstTaken: false);
                if (beside != Search.NoTurn) return beside;
                break;
            }
        }
        return Search.NoTurn;
    }

    // Turns onto a pass built and taken in this search before the pass beside was looked at, with the
    // status message before each was built (PassBesideInstead).
    private readonly Dictionary<int, (YouTurnCreationService.TurnPathResult Result, string? Message)> _searchTurnsMade = new();

    /// <summary>
    /// The pass beside (fork only). <paramref name="first"/> is the turn onto <paramref name="pass"/>, the
    /// order's next pass or the nearest still to do on this side (its path null when none was built; with
    /// <paramref name="firstLabel"/> the map's name for it). Where an obstacle stops the pass the tractor
    /// is on (the turn made before it) or seated that turn back, the nearest pass still to do on this
    /// side with room at this end, nearer than <paramref name="pass"/>, is built too: with the teardrop
    /// U-turn on (<see cref="GuidanceConfig.UTurnTeardrop"/>) one within the teardrop's reach
    /// (<see cref="YouTurnCreationService.TeardropReach"/>); with it off, only when that turn was seated
    /// back for an obstacle (<see cref="YouTurnCreationService.TurnPathResult.ObstacleSetback"/>), and then
    /// any pass nearer than <paramref name="pass"/>, whatever its distance (a usual turn onto it may need no
    /// setback). With no turn onto <paramref name="pass"/> it is the turn, and with one it is taken when it leaves less of
    /// the two passes to do (<see cref="YouTurnCreationService.TurnPathResult.UnworkedAtEnds"/>, by
    /// <see cref="YouTurnCreationService.TeardropMinGain"/>), else the turn onto <paramref name="pass"/>
    /// is taken again (no build). On a tester's field (Couto da Ribeira, 27 Nov 2026, skip worked passes
    /// with two rows skipped) the snake on 28R, with no turn onto the order's 31R before Inner 1, turned
    /// onto 24R, seated back 20 m for the obstacle's tip, and never looked at 27R beside it: the passes
    /// nearer than the skip come last and one turn is built on each side. Returns
    /// <see cref="Search.Turn"/> with a turn planned, <see cref="Search.OutOfTime"/> when this cycle's
    /// time ran out before the build (nothing planned; the turn onto <paramref name="pass"/> is kept for
    /// the next cycle), <see cref="Search.NoTurn"/> with no turn onto either.
    /// </summary>
    private Search PassBesideInstead(
        in TickContext ctx,
        Models.Track.Track track,
        double abHeading,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects,
        Func<int, bool> isWorked,
        IReadOnlyList<int> seq,
        int side,
        int pass,
        YouTurnCreationService.TurnPathResult first,
        string? firstMessage,
        bool firstTaken,
        string firstLabel = "Snake (nearest open pass)")
    {
        bool made = first.Path != null;
        var at = ctx; // the local functions below can't take the `in` parameter
        Search KeepFirst()
        {
            if (!made) return Search.NoTurn;
            if (!firstTaken)
            {
                AimTurnAt(track, abHeading, guidance, turn, effects, pass, firstLabel);
                effects.StatusMessage = firstMessage;
                effects.PassEndNotice = null;
                effects.PassEndNoticeFor = null;
                TakeTurnPath(in at, first, headingRadians, guidance, turn, effects);
            }
            return Search.Turn;
        }

        // With the teardrop, the passes it reaches. Without it, a turn seated back for an obstacle
        // leaves the end of this pass to do (and lands far from the next pass's end): any pass still
        // to do nearer than the order's is looked at, as a turn onto one may need no setback. On a
        // tester's field (Casa, the farm job harness, 3 Dec 2026, an 8 m front boom, one row skipped)
        // the turn from -6 onto the order's -10 was seated back 41 m for Inner 29, 117 m of -6 left
        // to do, where the turn onto -9 is made 3.7 m back; before fork #472 the turn onto -10 was not
        // built and -9 was taken. Fork only.
        double reach = YouTurnCreationService.TeardropReach(_configStore);
        if (reach <= 0 && first.ObstacleSetback > 0) reach = double.PositiveInfinity;
        if (reach <= 0 || !(first.AtObstacle || first.ObstacleSetback > 0)) return KeepFirst();
        if (made && double.IsNaN(first.UnworkedAtEnds)) return KeepFirst();
        int current = guidance.HowManyPathsAway;
        double spacing = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        if (spacing <= 0) return KeepFirst();
        // The passes still to do on this side, nearest first, within the teardrop's reach and nearer than
        // `pass`: the first with room at this end whose turn is built and kept to the snake's rules is
        // weighed against the turn onto `pass`. One with no room is passed over (Sourcery on fork #413:
        // it stopped at the first one still to do, with room or not), and so is one whose turn was not
        // built or was dropped, in this search or in an earlier cycle of it (Sourcery on fork #468: one
        // built onto in an earlier cycle ended the look, and a pass further on in reach was never looked
        // at). At most MaxOpenPassesLookedAt of them, and the look stops when this cycle's time is up and
        // goes on in the next, the passes with no room kept (Sourcery on fork #468: with passes close
        // together the look tested every one in reach in one cycle).
        int looked = 0;
        bool aimed = false;
        for (int step = 1; step < Math.Abs(pass - current) && step * spacing < reach; step++)
        {
            int beside = current + side * step;
            if (!seq.Contains(beside) || isWorked(beside)) continue;
            if (++looked > MaxOpenPassesLookedAt) break;
            if (_searchNotBuilt.ContainsKey(beside) || _searchCrossesCrop.Contains(beside) || _searchNotLandable.Contains(beside))
                continue;
            if (SearchOutOfTime()) return GoesOnNextCycle();
            if (!SnakeLandable(in ctx, track, abHeading, beside, guidance, turn))
            {
                _searchNotLandable.Add(beside);
                continue;
            }

            AimTurnAt(track, abHeading, guidance, turn, effects, beside, "Snake (the pass beside)");
            aimed = true;
            string? message = effects.StatusMessage;
            effects.PassEndNotice = null;
            effects.PassEndNoticeFor = null;
            if (BuildForSearch(in ctx, track, headingRadians, abHeading, guidance, turn, effects) is not { } built)
                return GoesOnNextCycle(); // the build onto the pass beside goes on in the next cycle
            if (built.Path == null)
            {
                _searchNotBuilt[beside] = built;
                _logger.LogDebug("[YouTurn] Snake: no turn onto pass {Beside} beside either", beside);
                continue;
            }
            if (TurnLandsOffTheCrop(in ctx, track, abHeading, beside, guidance, turn, effects, message))
            {
                _searchCrossesCrop.Add(beside);
                continue;
            }
            if (TurnMissesOpenEnd(in ctx, track, beside, turn, effects, message)
                || TurnRepeatsLanding(in ctx, track, beside, turn, effects, message)
                || TurnLandsOnWorkedPiece(in ctx, beside, turn, effects, message))
                continue;
            if (TurnCrossesCrop(in ctx, track, beside, guidance, turn, effects, message))
            {
                _searchCrossesCrop.Add(beside);
                continue;
            }
            // A turn onto the pass beside that lands where one landed before in this job leaves the same
            // ground to do as it did then: the gain the weighing sees was not had then and is not had now.
            // It is taken only when there is no turn onto `pass`. On a tester's field (Casa, the farm job
            // harness, a 3 m drill, 5 Dec 2026) the snake went 40 -> 39 -> 40 -> 39, each turn onto the
            // pass beside landing where the one before had and leaving the same 67.5 m. Fork only.
            // A landing judged in another field is forgotten first (with no map TurnRepeatsLanding,
            // which does it, returns before; Sourcery on fork #547).
            ForgetLandingsOfAnotherField(in ctx);
            bool landedBefore = made && turn.TurnPath is { Count: > 1 } besidePath
                && LandingAt(track, beside, !turn.WasHeadingSameWayAtTurnStart, besidePath[^1]) != null;
            if (!made || (!landedBefore && built.UnworkedAtEnds < first.UnworkedAtEnds - YouTurnCreationService.TeardropMinGain))
            {
                if (made)
                    _logger.LogInformation("[YouTurn] Snake: turning onto pass {Beside} beside, {B:F1} m of the two passes left to do, rather than pass {Pass}, {F:F1} m{Shape}",
                        beside, built.UnworkedAtEnds, pass, first.UnworkedAtEnds, built.Teardrop ? " (teardrop)" : "");
                else
                    _logger.LogInformation("[YouTurn] Snake: no turn onto pass {Pass} before the obstacle - turning onto pass {Beside} beside{Shape}",
                        pass, beside, built.Teardrop ? " (teardrop)" : "");
                return Search.Turn;
            }
            _logger.LogDebug("[YouTurn] Snake: the turn onto pass {Beside} beside would leave {B:F1} m of the two passes to do, the one onto pass {Pass} {F:F1} m - pass {Pass}",
                beside, built.UnworkedAtEnds, pass, first.UnworkedAtEnds, pass);
            return KeepFirstAgain();
        }
        return aimed ? KeepFirstAgain() : KeepFirst();

        // The turn onto the pass beside is not taken: the first one again, as it was built.
        Search KeepFirstAgain()
        {
            firstTaken = false;
            if (!made)
            {
                // Aimed at the pass beside, with no turn to it: not drawn as the next line.
                if (turn.TurnPath == null && turn.NextTrack != null)
                {
                    turn.NextTrack = null;
                    turn.ReturnPassTargetPath = null;
                    effects.SyncNextTrackToMap = true;
                }
                return Search.NoTurn;
            }
            return KeepFirst();
        }

        // This cycle's time is up before the turn onto the pass beside is built or while it is: the
        // turn onto the first pass is kept for the next cycle, not planned now.
        Search GoesOnNextCycle()
        {
            if (made) _searchTurnsMade[pass] = (first, firstMessage);
            if (firstTaken)
            {
                DiscardPlannedTurn(turn);
                effects.StatusMessage = firstMessage;
                effects.PassEndNotice = null;
                effects.PassEndNoticeFor = null;
                effects.SyncTurnPathToMap = true;
            }
            return Search.OutOfTime;
        }
    }

    /// <summary>
    /// Can the snake land a turn made at this end on <paramref name="pass"/>: room on it inside the
    /// turn line (<see cref="YouTurnPathingService.IsPathLandable"/>) and, with the operator's
    /// headland on and the sections off in it, as much room in the crop, inside the headland line.
    /// The turn line is the fence moved in by the U-turn distance, so a pass lying in the headland
    /// band has room there and nothing to work: unpainted, it is still to do. On a tester's field
    /// (simulator) the snake drove 13L, with 12 m of crop at its far end, and 15L, with none, in a
    /// corner of the headland, and only then went back to 12L. Fork only.
    /// </summary>
    private bool SnakeLandable(in TickContext ctx, Models.Track.Track track, double abHeading, int pass,
        GuidanceWorkingState guidance, YouTurnWorkingState turn)
    {
        int current = guidance.HowManyPathsAway;
        if (!_pathing.IsPathLandable(track, abHeading, pass, ctx.Boundary, ctx.HeadlandLine, ctx.CurrentPosition,
                guidance.IsHeadingSameWay, turn.DistanceToHeadland, current))
            return false;
        var crop = SnakeArea(in ctx);
        if (ReferenceEquals(crop, ctx.HeadlandLine))
            return true;
        if (_pathing.IsPathLandable(track, abHeading, pass, ctx.Boundary, crop, ctx.CurrentPosition,
                guidance.IsHeadingSameWay, turn.DistanceToHeadland, current))
            return true;
        _logger.LogDebug("[YouTurn] Snake pass {Pass} has too little crop inside the headland line at this end", pass);
        return false;
    }

    /// <summary>
    /// The area the snake order and its worked-pass test are made for (fork only): with the
    /// operator's headland on and the sections off in it (<c>Tool.IsHeadlandSectionControl</c>), the
    /// crop inside the headland line; else the turn line, as the turn itself. With the sections off
    /// in the headland, the band between the turn line and the headland line is never painted until
    /// the headland is worked: a pass lying in it stayed "to do" for ever, and next in the order it
    /// hid the passes still to do beyond it, so the end of the field was said with crop left to do
    /// (a review of the snake rules: a pass 13 over left, "End of field reached"). The headland is
    /// worked by its own laps.
    /// </summary>
    private IReadOnlyList<Vec3>? SnakeArea(in TickContext ctx) =>
        ctx.WorkHeadlandLine is { Count: >= 3 } crop && _configStore.Tool.IsHeadlandSectionControl ? crop : ctx.HeadlandLine;

    /// <summary>
    /// Pass <paramref name="pass"/>, worked on the whole and taken as still to do only at this end
    /// (<see cref="YouTurnPathingService.IsPassOpenAtThisEnd"/>), and the turn just built onto it
    /// lands short of that end: the turn is dropped and the pass counts worked at this end. A turn
    /// lands abreast of where it leaves the tractor's pass, and the end of the next pass can lie
    /// beyond that (the headland line slanting out, a turn seated back from a fence or an
    /// obstacle): the end stays unworked whatever turn is made here, and the whole pass was driven
    /// again for nothing (a tester's field, simulator: the turn from 1L onto 2R at the north end,
    /// seated back from the fence and a tree, and 2R driven a second time). Fork only.
    /// </summary>
    private bool TurnMissesOpenEnd(in TickContext ctx, Models.Track.Track track, int pass, YouTurnWorkingState turn,
        YouTurnEffects effects, string? messageBefore)
    {
        if (turn.TurnPath is not { } path || !_openAtEnd.TryGetValue(pass, out bool open) || !open) return false;
        if (!(_coveredPasses.TryGetValue(pass, out bool covered) && covered)) return false;
        if (_pathing.TurnReachesUnworkedGround(path, ctx.Boundary, ctx.WorkEndLine, ctx.IsPointCovered)) return false;
        _logger.LogDebug("[YouTurn] Snake pass {Pass} is left to do only beyond where a turn here lands on it - worked at this end", pass);
        _openAtEnd[pass] = false;
        DiscardPlannedTurn(turn);
        effects.StatusMessage = messageBefore; // not "YouTurn path created"
        return true;
    }

    /// <summary>
    /// The turn just built onto <paramref name="pass"/> ends on a piece of it with no crop to drive
    /// to: driven on from where the turn ends, the pass leaves the fence before it comes into the
    /// area the snake works (<see cref="SnakeArea"/>). The turn is dropped, and the snake looks at
    /// the next pass still to do. The room on a pass is asked before its turn is built
    /// (<see cref="SnakeLandable"/>), where a turn of that step is taken to land: for a step of more
    /// than twice the turn radius, where the next pass first leaves the area ahead of the tractor
    /// (a wide turn runs along the turn line to it). A wide turn of no U-turn's shape is replaced by
    /// the omega, which lands abreast of the end of the tractor's pass, and nobody had asked there.
    /// On a tester's field (the farm job harness and the cloud, 28 Nov 2026) seven passes run on
    /// through a neck 21 m wide into a plot the headland line leaves out, where the passes beside
    /// them have a second piece cut off from their first by ground outside the fence: at the plot's
    /// end of pass 21 the snake turned onto pass 25, four over, the wide turn back to its first
    /// piece was malformed, and the omega landed on its piece in the plot, all headland band.
    /// "End of the pass and no U-turn here" on landing, and the job ended with 18 % sown (37 % with
    /// the other tractor, from pass 19 onto 23), where a turn onto a pass still to do through the
    /// neck was there to make. Fork only.
    /// </summary>
    private bool TurnLandsOffTheCrop(in TickContext ctx, Models.Track.Track track, double abHeading, int pass,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, YouTurnEffects effects, string? messageBefore)
    {
        if (turn.TurnPath is not { Count: > 1 } path) return false;
        if (ctx.Boundary?.OuterBoundary is not { IsValid: true }) return false;
        double crop = _pathing.LandingLength(track, abHeading, pass, ctx.Boundary, SnakeArea(in ctx), ctx.CurrentPosition,
            guidance.IsHeadingSameWay, turn.DistanceToHeadland, stopAt: 1.0, landsAt: path[^1]);
        if (crop > 0) return false;
        _logger.LogDebug("[YouTurn] Snake pass {Pass}: the turn there lands on a piece of it with no crop to drive to - not made", pass);
        DiscardPlannedTurn(turn);
        effects.StatusMessage = messageBefore; // not "YouTurn path created"
        return true;
    }

    /// <summary>
    /// The turn just built onto <paramref name="pass"/> at the field's edge drives over more than
    /// <see cref="YouTurnPathingService.MaxCropCrossed"/> of the crop of the passes between the two it
    /// joins (<see cref="YouTurnPathingService.CropCrossed"/>): the turn is dropped, and the snake looks
    /// at the next pass still to do, else says the end of the pass and the operator turns by hand. The
    /// omega, one shape square to the passes touching the turn line at one point, runs into the crop
    /// where the turn line bends away beside it: out of a pocket under a spike of the fence, onto a
    /// pass 13 over (the wide turn did not build there), it crossed 40-57 m of worked crop beyond the
    /// spike's tip and landed in the middle of the pass (the beta robot on a tester's field,
    /// simulator). A turn at an obstacle in the field is made in the crop and is left alone. Fork only.
    /// </summary>
    private bool TurnCrossesCrop(in TickContext ctx, Models.Track.Track track, int pass, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, YouTurnEffects effects, string? messageBefore)
    {
        if (turn.TurnPath is not { } path || turn.TurnAtObstacle) return false;
        double crossed = _pathing.CropCrossed(path, track, guidance.HowManyPathsAway, pass, guidance.NudgeOffset, ctx.WorkHeadlandLine);
        if (crossed <= YouTurnPathingService.MaxCropCrossed) return false;
        _logger.LogDebug("[YouTurn] Snake pass {Pass}: the turn there drives {Crossed:F0} m across the crop of the passes between - not made",
            pass, crossed);
        DiscardPlannedTurn(turn);
        effects.StatusMessage = messageBefore; // not "YouTurn path created"
        return true;
    }

    /// <summary>
    /// The turn just built onto pass <paramref name="pass"/> lands where a turn landed before in
    /// this job (the same pass, going the same way, its last point within
    /// <see cref="SameLandingDistance"/>) and on ground already worked
    /// (<see cref="YouTurnPathingService.TurnReachesUnworkedGround"/> finds less than
    /// <see cref="YouTurnPathingService.MinNewGround"/> of unworked crop where it ends): the turn is
    /// dropped and the pass counts worked at this end. The tractor drove that piece from there before
    /// and would drive it again to the same turn. The worked-pass tests judge a pass from its end back
    /// to the headland line and do not stop at an obstacle the pass turns at, so a pass whose piece
    /// before the obstacle was worked still looked to do, and the snake went back and forth between two
    /// passes for the rest of the job: the beta robot, in the simulator, drove 280 turns between 4R and
    /// 6R on one field and 689 between 8R and 10R on another, each pass turning at an obstacle at one
    /// end. Ground with the sections off is not worked, so a pass driven before with them off is
    /// turned onto again, but not a third time in a row on the same unworked ground
    /// (<see cref="FruitlessLandingsAllowed"/>): the turn at the far end of a short piece, made early
    /// for an obstacle, left the same 15 m of it unworked each time, a turn onto the piece always
    /// reached them, and the farm job harness's snake made 1080 turns between two passes (a
    /// tester's field, the front boom, 27 Nov 2026). False with no map. Fork only.
    /// </summary>
    private bool TurnRepeatsLanding(in TickContext ctx, Models.Track.Track track, int pass, YouTurnWorkingState turn,
        YouTurnEffects effects, string? messageBefore)
    {
        if (ctx.IsPointCovered == null || turn.TurnPath is not { Count: > 1 } path) return false;
        ForgetLandingsOfAnotherField(in ctx);
        if (_landings.Count == 0) return false;
        var end = path[^1];
        if (LandingAt(track, pass, !turn.WasHeadingSameWayAtTurnStart, end) is not { } before) return false;
        var unworkedPoints = _pathing.UnworkedPointsReached(path, ctx.Boundary, ctx.WorkEndLine, ctx.IsPointCovered);
        double unworked = unworkedPoints is { } u ? u.Count * YouTurnPathingService.GroundStep : double.PositiveInfinity;
        if (unworked >= YouTurnPathingService.MinNewGround)
        {
            if (!(before.Fruitless >= FruitlessLandingsAllowed && NoneOfItWorked(before, unworkedPoints, ctx.IsPointCovered)))
                return false;
            _logger.LogDebug("[YouTurn] Snake pass {Pass}: turns landed here {Count} times and none of its {Unworked:F0} m left was worked - worked at this end",
                pass, before.Fruitless + 1, unworked);
        }
        else
            _logger.LogDebug("[YouTurn] Snake pass {Pass}: a turn landed here before and the ground is worked - worked at this end", pass);
        _repeatAtEnd.Add(pass);
        DiscardPlannedTurn(turn);
        effects.StatusMessage = messageBefore; // not "YouTurn path created"
        return true;
    }

    /// <summary>
    /// Pass <paramref name="pass"/> is still to do on the whole, and the piece of it the turn just
    /// built lands on is worked: from where the turn ends to where the tractor would next turn on
    /// that pass (<see cref="YouTurnPathingService.PieceAheadOfTurn"/>: the fence, a U-turn
    /// obstacle's turn line, the same line round a Go around obstacle with no room to go round on
    /// that pass) at least half of the crop is covered, as on a pass worked on the whole, and so is
    /// the stretch where the turn lands (not left to do there, as
    /// <see cref="YouTurnPathingService.IsPassOpenAtThisEnd"/> asks of a pass), or the turn lands
    /// with no crop ahead but what lies before the obstacle the pass is turned at. The turn is
    /// dropped and the pass counts worked at this end: what is left of it lies beyond that
    /// obstacle, and is turned onto from there. The crop is the one the end tests judge
    /// (<see cref="TickContext.WorkEndLine"/>), not <see cref="SnakeArea"/>. It is
    /// <see cref="YouTurnPathingService.IsPieceDoneAtThisEnd"/>'s rule asked of the turn as built:
    /// that test judges a pass from its end at the headland before any turn is built and cuts it
    /// only at the obstacles chosen as U-turn, and <see cref="TurnRepeatsLanding"/> remembers the
    /// last <see cref="LandingsKept"/> landings. On a tester's field (Couto da Ribeira, the farm job
    /// harness, 28 Nov 2026, the no-till drill, 2 rows skipped) a ditch drawn as a Go around
    /// obstacle, 166 m long across the passes, leaves 40 to 60 m of crop between it and the north
    /// headland; with that piece sown, every pass through it still had its 300 m south of the ditch
    /// to do, every turn from inside it landed inside it, and going round ten passes the same
    /// landing came back after nine others: 988 turns until the time ran out, with 44.5 % of the
    /// field sown. A pass worked on the whole and turned onto for its end left to do is
    /// <see cref="TurnMissesOpenEnd"/>'s. False with no map, or with no next pass kept by the
    /// builder. Fork only.
    /// </summary>
    private bool TurnLandsOnWorkedPiece(in TickContext ctx, int pass, YouTurnWorkingState turn,
        YouTurnEffects effects, string? messageBefore)
    {
        if (ctx.IsPointCovered is not { } isPointCovered || turn.TurnPath is not { Count: > 1 } path) return false;
        if (!_coveredPasses.TryGetValue(pass, out bool workedOnTheWhole) || workedOnTheWhole) return false;
        if (_creation.LastDestinationPass is not { Count: > 1 } line) return false;
        var piece = _pathing.PieceAheadOfTurn(path, line, ctx.Boundary, ctx.WorkEndLine, isPointCovered);
        if (!piece.IsWorked || piece.IsOpenAtLanding)
        {
            if (piece.Covered * 4 >= piece.Crop && piece.Crop > 0)
                _logger.LogDebug("[YouTurn] Snake pass {Pass}: the turn there lands on a piece with {Covered} of its {Crop} m to its next end covered, {EndCovered} of its first {EndCrop} - still to do",
                    pass, piece.Covered, piece.Crop, piece.EndCovered, piece.EndCrop);
            return false;
        }
        _logger.LogDebug("[YouTurn] Snake pass {Pass}: the turn there lands on a worked piece ({Covered} of its {Crop} m to its next end covered, {EndCovered} of its first {EndCrop}; {Setback} m more before the obstacle it is turned at) - worked at this end",
            pass, piece.Covered, piece.Crop, piece.EndCovered, piece.EndCrop, piece.Setback);
        _repeatAtEnd.Add(pass);
        DiscardPlannedTurn(turn);
        effects.StatusMessage = messageBefore; // not "YouTurn path created"
        return true;
    }

    /// <summary>
    /// The last landing of this job on <paramref name="pass"/> of <paramref name="track"/>, going the
    /// same way, within <see cref="SameLandingDistance"/> of <paramref name="end"/>; null with none.
    /// </summary>
    private Landing? LandingAt(Models.Track.Track track, int pass, bool sameWay, Vec3 end)
    {
        for (int i = _landings.Count - 1; i >= 0; i--)
        {
            var landing = _landings[i];
            if (!ReferenceEquals(landing.Track, track) || landing.Pass != pass || landing.SameWay != sameWay) continue;
            double de = landing.East - end.Easting, dn = landing.North - end.Northing;
            if (de * de + dn * dn <= SameLandingDistance * SameLandingDistance) return landing;
        }
        return null;
    }

    /// <summary>
    /// Is a turn there now fruitless: the unworked ground found at <paramref name="before"/> (at least
    /// <see cref="YouTurnPathingService.MinNewGround"/> of it) is all still unworked, not a point of it
    /// covered since, and the turn reaches no other unworked ground (<paramref name="now"/>, where a
    /// turn there reaches unworked crop now: under <see cref="YouTurnPathingService.MinNewGround"/> of
    /// it further than <see cref="SameGroundDistance"/> from that ground). Judged point by point, not
    /// by how much: two landings that reach as much unworked crop in different places, or one after a
    /// few metres of it were worked, are not fruitless (Sourcery on fork #382).
    /// </summary>
    private static bool NoneOfItWorked(Landing before, IReadOnlyList<Vec2>? now, Func<double, double, bool> isPointCovered)
    {
        if (before.Unworked is not { } was || now == null
            || was.Count * YouTurnPathingService.GroundStep < YouTurnPathingService.MinNewGround) return false;
        foreach (var p in was)
            if (isPointCovered(p.Easting, p.Northing)) return false;
        int elsewhere = 0;
        foreach (var p in now)
        {
            bool same = false;
            foreach (var q in was)
            {
                double de = p.Easting - q.Easting, dn = p.Northing - q.Northing;
                if (de * de + dn * dn <= SameGroundDistance * SameGroundDistance) { same = true; break; }
            }
            if (!same) elsewhere++;
        }
        return elsewhere * YouTurnPathingService.GroundStep < YouTurnPathingService.MinNewGround;
    }

    /// <summary>
    /// The landings remembered were judged in another field: the outer boundary, the obstacles or the
    /// line where the crop ends (<see cref="TickContext.WorkEndLine"/>) changed since. Forgotten, as
    /// what a turn there reached is not what it reaches now (Sourcery on fork #382).
    /// </summary>
    private void ForgetLandingsOfAnotherField(in TickContext ctx)
    {
        long stamp = SnakeFieldStamp(ctx.Boundary, ctx.WorkEndLine) * 31 + YouTurnCreationService.ObstacleStamp(ctx.Boundary);
        if (stamp == _landingsFieldStamp) return;
        _landings.Clear();
        _landingsFieldStamp = stamp;
    }

    // The snake order this state machine planned, and the field it planned it for.
    private List<int>? _snakePlan;
    private long _snakePlanFieldStamp;

    private void PlanSnake(in TickContext ctx, Models.Track.Track track, double abHeading,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, long fieldStamp)
    {
        // The rows the operator skips, at least one (AgOpenGPS: "at least 1" in the skip modes).
        _pathing.BuildSnakeSequence(track, abHeading, guidance, turn, ctx.Boundary, SnakeArea(in ctx),
            step: Math.Max(2, ctx.UTurnSkipRows + 1));
        _snakePlan = turn.SnakeSequence;
        _snakePlanFieldStamp = fieldStamp;
    }

    /// <summary>
    /// A fingerprint of the field a snake order is planned for: every point of the headland line and
    /// every corner of the outer boundary, to the centimetre, so a headland built again (another width,
    /// edited) or a boundary changed counts. Four points of each were read before: a corner moved
    /// anywhere else, the count the same, kept the order planned for the old field (as the obstacles'
    /// stamp, which read two points, YouTurnCreationService.ObstacleStamp). The boundary's comes with
    /// its index (<see cref="BoundaryPolygon.OutlineStamp"/>); the headland line is read here, a few
    /// thousand points at most, with no allocation.
    /// </summary>
    internal static long SnakeFieldStamp(Boundary? boundary, IReadOnlyList<Vec3>? headlandLine)
    {
        long h = 17;
        if (headlandLine != null)
        {
            var line = new HashCode();
            line.Add(headlandLine.Count);
            for (int k = 0; k < headlandLine.Count; k++)
            {
                var p = headlandLine[k];
                line.Add(Cm(p.Easting));
                line.Add(Cm(p.Northing));
            }
            h = h * 31 + line.ToHashCode();
        }
        var outer = boundary?.OuterBoundary;
        if (outer?.Points != null)
            h = (h * 31 + outer.Points.Count) * 31 + outer.OutlineStamp;
        return h;
    }

    private static long Cm(double metres) => (long)Math.Round(metres * 100);

    /// <summary>
    /// The worked-pass test for the snake: covered on the job's map, else marked worked
    /// (<see cref="YouTurnPathingService.IsPassWorked"/>). The map test is remembered for the
    /// plan in hand (see <see cref="_coveredPasses"/>); the tractor's own pass, the only one
    /// being covered as it drives, is never the next pass of the plan. With
    /// <paramref name="atEndOf"/> (the track's heading, radians) for a turn at the end ahead, a
    /// pass worked on the whole but still to do at that end is not worked
    /// (<see cref="YouTurnPathingService.IsPassOpenAtThisEnd"/>), and a pass still to do on the
    /// whole whose piece at that end is done (a bay cuts it) is worked there
    /// (<see cref="YouTurnPathingService.IsPieceDoneAtThisEnd"/>; fork only).
    /// </summary>
    private Func<int, bool> WorkedPasses(in TickContext ctx, Models.Track.Track track,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, double? atEndOf)
    {
        var boundary = ctx.Boundary;
        // Worked on the whole is judged on the area the order is made for (the crop, with the
        // sections off in the headland), as the end of a pass below is.
        var headlandLine = SnakeArea(in ctx);
        var isPointCovered = ctx.IsPointCovered;
        double nudge = guidance.NudgeOffset;
        var plan = turn.SnakeSequence;
        if (!ReferenceEquals(plan, _coveredPassesKey.Plan) || !ReferenceEquals(track, _coveredPassesKey.Track)
            || nudge != _coveredPassesKey.Nudge || !ReferenceEquals(boundary, _coveredPassesKey.Boundary)
            || !ReferenceEquals(headlandLine, _coveredPassesKey.Headland))
        {
            _coveredPasses.Clear();
            _cropLeft.Clear();
            _openAtEnd.Clear();
            _doneAtEnd.Clear();
            _repeatAtEnd.Clear();
            _coveredPassesKey = (plan, track, nudge, boundary, headlandLine);
        }
        int current = guidance.HowManyPathsAway;
        bool sameWay = guidance.IsHeadingSameWay;
        if (_openAtEndKey != (current, sameWay))
        {
            _openAtEnd.Clear();
            _doneAtEnd.Clear();
            _repeatAtEnd.Clear();
            _openAtEndKey = (current, sameWay);
        }
        var position = ctx.CurrentPosition;
        double headlandAhead = turn.DistanceToHeadland;
        var workEndLine = ctx.WorkEndLine;
        return pass =>
        {
            // No map: the mark set while sections were on on the pass.
            if (isPointCovered == null) return track.IsPathWorked(pass);
            if (!_coveredPasses.TryGetValue(pass, out bool worked))
                _coveredPasses[pass] = worked = _pathing.IsPassWorked(track, pass, nudge, boundary, headlandLine, isPointCovered);
            if (atEndOf is not { } abHeading || pass == current) return worked;
            // A turn here onto it lands where one landed before, on ground already worked.
            if (_repeatAtEnd.Contains(pass)) return true;
            if (worked)
            {
                // Worked on the whole but left to do at this end: open here, so a turn can be made
                // onto it (Tapada da Casa: 27R, its last 100 m at the end ahead, was turned past).
                if (!_openAtEnd.TryGetValue(pass, out bool open))
                    _openAtEnd[pass] = open = _pathing.IsPassOpenAtThisEnd(track, abHeading, pass, nudge, boundary, workEndLine,
                        position, sameWay, headlandAhead, isPointCovered);
                return !open;
            }
            // Still to do on the whole, but its piece on this side of a bay is done: a turn onto it
            // here drives that piece again and stops at the bay (official #815, Baetas).
            if (!_doneAtEnd.TryGetValue(pass, out bool done))
                _doneAtEnd[pass] = done = _pathing.IsPieceDoneAtThisEnd(track, abHeading, pass, nudge, boundary, workEndLine,
                    position, sameWay, headlandAhead, isPointCovered);
            return done;
        };
    }

    /// <summary>
    /// Turn onto a planned pass (snake sequence or alternative skip): the target path sets
    /// the turn side and width, and CompleteTurn jumps straight to it.
    /// </summary>
    private void CreateTurnToPath(
        in TickContext ctx,
        Models.Track.Track track,
        double abHeading,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects,
        int nextPath,
        string mode)
    {
        AimTurnAt(track, abHeading, guidance, turn, effects, nextPath, mode);
        CreatePathAndSync(in ctx, track, headingRadians, abHeading, guidance, turn, effects);
    }

    /// <summary>
    /// Aim the coming turn at <paramref name="nextPath"/>: its side, its width, the next track and
    /// the pass it completes onto. Nothing is built; aimed again, the turn is aimed only at the new pass.
    /// </summary>
    private void AimTurnAt(
        Models.Track.Track track,
        double abHeading,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects,
        int nextPath,
        string mode)
    {
        var config = _configStore;
        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        // The next pass is driven the other way: the tool shift changes sign (#446).
        double toolShift = Models.Track.PassGeometry.ToolShift(config.Tool.Offset, guidance.IsHeadingSameWay);
        // With the nudge, as the exit leg and the line steered after the turn (#591).
        double nextDistAway = Models.Track.PassGeometry.Offset(track, nextPath, widthMinusOverlap, guidance.NudgeOffset, -toolShift);
        int pathDiff = nextPath - guidance.HowManyPathsAway;

        // The planned path dictates pathDiff (snake / alternative), not the regular skip logic.
        // The callers have already turned it to the operator's side if the direction was swapped.
        bool positiveOffset = pathDiff > 0;
        turn.IsTurnLeft = positiveOffset ^ guidance.IsHeadingSameWay;
        turn.WasHeadingSameWayAtTurnStart = guidance.IsHeadingSameWay;
        // Signed in the turn direction, as in YouTurnPathingService.
        turn.NextTrackTurnOffset = (pathDiff * widthMinusOverlap + 2 * toolShift) * (positiveOffset ? 1 : -1);

        var refA = track.Points[0];
        var refB = track.Points[track.Points.Count - 1];
        double perpAngle = abHeading + Math.PI / 2;

        if (track.Points.Count == 2)
        {
            double offsetE = Math.Sin(perpAngle) * nextDistAway;
            double offsetN = Math.Cos(perpAngle) * nextDistAway;
            turn.NextTrack = Models.Track.Track.FromABLine(
                $"Path {nextPath}",
                new Vec3(refA.Easting + offsetE, refA.Northing + offsetN, abHeading),
                new Vec3(refB.Easting + offsetE, refB.Northing + offsetN, abHeading));
        }
        else
        {
            // Offset then EXTEND the ends so the cyan next-track curve matches the
            // exit leg and the post-turn magenta line (no gap at the exit handoff).
            // Mirrors YouTurnPathingService.ComputeNextTrack; no-op on closed loops.
            var offsetPoints = CurveProcessing.ExtendPass(CurveProcessing.CurvePass(track.Points, nextDistAway));
            turn.NextTrack = Models.Track.Track.FromCurve($"Path {nextPath}", offsetPoints, track.IsClosed);
        }
        turn.NextTrack.IsActive = false;

        // CompleteTurn will jump directly to this path number instead of computing a skip.
        turn.ReturnPassTargetPath = nextPath;

        _logger.LogDebug("[YouTurn] {Mode}: path {Cur} -> {Next} (diff={Diff}, offset={Off:F1}m, turnLeft={Left})",
            mode, guidance.HowManyPathsAway, nextPath, pathDiff, nextDistAway, turn.IsTurnLeft);

        effects.SyncNextTrackToMap = true;
        effects.IsInYouTurnMapFlag = true;
    }

    /// <summary>
    /// Alternative skip (AgOpenGPS SkipMode.Alternative, CYouTurn.YouTurnTrigger): plan the
    /// next pass from the pattern; it advances when the turn completes (#111).
    /// </summary>
    private void HandleAlternateCreation(
        in TickContext ctx,
        Models.Track.Track track,
        double abHeading,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        int baseWidth = Math.Max(2, ctx.UTurnSkipRows + 1); // AgOpenGPS "at least 1" row skipped
        if (turn.AltSign == 0 || turn.AltBaseWidth != baseWidth)
        {
            // Start the pattern the way the turns have been going, away from the worked passes,
            // as normal turns do (#523) and AgOpenGPS's alternating isTurnLeft carries on. Left
            // to the pass number's sign it went back over worked passes (turn intervention T4).
            bool? keepPositive = _lastStep != 0 && _lastStepTrack == track.Name ? _lastStep > 0 : null;
            // Before the first turn, a tie goes to the side still to do on the job's map (fork only).
            bool? tieBreak = keepPositive ?? UnworkedSideForFirstTurn(in ctx, track, abHeading, guidance, turn, baseWidth - 1);
            var (_, positive) = _pathing.WouldNextLineBeInsideBoundary(
                track, abHeading, guidance, ctx.Boundary, ctx.HeadlandLine, baseWidth - 1, tieBreak, ctx.CurrentPosition, turn.DistanceToHeadland);
            // The first turn on the track: the way the work is (J11: the pattern started at the
            // edge pass, all of it in the 42 m headland band, inside the turn line).
            if (keepPositive is null && WorkSideForFirstTurn(in ctx, track, abHeading, guidance, baseWidth - 1, tieBreak) is { } workSide)
                positive = workSide;
            turn.AltSign = positive ? 1 : -1;
            turn.AltBaseWidth = turn.AltWidth = baseWidth;
            turn.AltTurnSkips = baseWidth * 2 - 1;
            turn.AltPrevBig = false;
        }

        int nextPath = guidance.HowManyPathsAway + turn.AltSign * turn.AltWidth;
        // The operator swapped the direction: this turn goes to the other side and the pattern
        // alternates on from there, as AgOpenGPS's flipped isTurnLeft does.
        if (TakeDirectionSwap(turn, guidance, nextPath))
        {
            int swapped = guidance.HowManyPathsAway - turn.AltSign * turn.AltWidth;
            if (_pathing.IsPathLandable(track, abHeading, swapped, ctx.Boundary, ctx.HeadlandLine, ctx.CurrentPosition, guidance.IsHeadingSameWay, turn.DistanceToHeadland, guidance.HowManyPathsAway))
            {
                turn.AltSign = -turn.AltSign;
                nextPath = swapped;
            }
            else
            {
                RefuseDirectionSwap(swapped, effects);
            }
        }
        if (!_pathing.IsPathLandable(track, abHeading, nextPath, ctx.Boundary, ctx.HeadlandLine, ctx.CurrentPosition, guidance.IsHeadingSameWay, turn.DistanceToHeadland, guidance.HowManyPathsAway))
        {
            if (DrivesOnAcrossGap(in ctx, track, abHeading, guidance, turn, effects)) return;
            effects.StatusMessage = _pathing.IsPathInsideCultivated(track, abHeading, nextPath, ctx.Boundary, ctx.HeadlandLine)
                ? _pathing.NoLandingMessage(track, abHeading, nextPath, ctx.Boundary, ctx.HeadlandLine, ctx.CurrentPosition,
                    guidance.IsHeadingSameWay, turn.DistanceToHeadland, guidance.HowManyPathsAway) ?? NoLandingFallback
                : "End of field reached";
            SoundCreationFailed(effects);
            return;
        }
        CreateTurnToPath(in ctx, track, abHeading, headingRadians, guidance, turn, effects, nextPath, "Alternative");
    }

    /// <summary>
    /// The side the first turn on a track goes: the way the work is. With a headland, the side
    /// whose next pass (<paramref name="skipRows"/> over) has at least the landing length in the
    /// area it encloses; null with no work area, or no such pass on either side. The turn line
    /// alone counts the passes in the headland band too, and the pass along the fence the operator
    /// started beside (Olival, T5: -7, all of it in the 16 m band) took the first turn there, then
    /// the end of the field. Where the work is, not whether a turn can land there from here (J8
    /// starts outside the field, the far turn line 295 m ahead, where no pass is landable yet),
    /// but a pass worth driving: the edge pass has a sliver in the work area (15 m of pass -15 on
    /// Olival, J20; J17), or lies in the headland band inside the turn line (J11, alternate skip),
    /// which made both sides count and the tie-break sent the first turn at the edge, where the
    /// end of the field would be said with the whole field undone.
    /// </summary>
    private bool? WorkSideForFirstTurn(in TickContext ctx, Models.Track.Track track, double abHeading,
        GuidanceWorkingState guidance, int skipRows, bool? tieBreak = null)
    {
        if (ctx.WorkHeadlandLine is not { Count: >= 3 } work)
        {
            _logger.LogDebug("[YouTurn] First turn: no work area given (headland off or none)");
            return null;
        }
        var (workInside, workPositive) = _pathing.WouldNextLineBeInsideBoundary(
            track, abHeading, guidance, ctx.Boundary, work, skipRows, tieBreak,
            minInside: YouTurnPathingService.MinLandingLength);
        _logger.LogDebug("[YouTurn] First turn: the work area's side {Side} (a pass of {Min:F0} m or more there: {Inside})",
            workPositive ? "+" : "-", YouTurnPathingService.MinLandingLength, workInside);
        return workInside ? workPositive : null;
    }

    /// <summary>
    /// Before the first automatic turn on a track, with passes worth turning onto on both sides,
    /// the side whose next pass (<paramref name="skipRows"/> over) is still to do at the end ahead
    /// on the job's map, when only one of the two is (<see cref="ToDoAtThisEnd"/>); null with no
    /// map, or with both the same. Before the first turn nothing says which way the work goes, and
    /// the tie went away from the reference line whatever was painted: on a tester's olive grove
    /// (Olival, 4 Dec 2026, an 8 m front boom) the turns had been made by hand with automatic
    /// U-turns off, and switched on with the tractor on pass 1 the first turn went onto pass 2,
    /// sprayed, with pass 0 still to do, at 16:18 and again at 16:35. Fork only.
    /// </summary>
    private bool? UnworkedSideForFirstTurn(in TickContext ctx, Models.Track.Track track, double abHeading,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, int skipRows)
    {
        if (ctx.IsPointCovered == null || track.Points.Count < 2) return null;
        int step = skipRows + 1, current = guidance.HowManyPathsAway;
        bool positive = ToDoAtThisEnd(in ctx, track, abHeading, guidance, turn, current + step);
        bool negative = ToDoAtThisEnd(in ctx, track, abHeading, guidance, turn, current - step);
        if (positive == negative) return null;
        _logger.LogDebug("[YouTurn] First turn: pass {Pass} is still to do at this end and pass {Other} is not - "
            + "that side if both have room", positive ? current + step : current - step, positive ? current - step : current + step);
        return positive;
    }

    /// <summary>
    /// Is pass <paramref name="pass"/> still to do at the end ahead, on the job's map: worked on the
    /// whole and left at this end (<see cref="YouTurnPathingService.IsPassOpenAtThisEnd"/>), or
    /// with crop still to do and its piece on this side of a bay not done
    /// (<see cref="YouTurnPathingService.IsPieceDoneAtThisEnd"/>), the snake's tests
    /// (<see cref="WorkedPasses"/>) without its caches: asked once per end, before the first turn.
    /// </summary>
    private bool ToDoAtThisEnd(in TickContext ctx, Models.Track.Track track, double abHeading,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, int pass)
    {
        var covered = ctx.IsPointCovered!;
        double nudge = guidance.NudgeOffset;
        var area = SnakeArea(in ctx);
        if (_pathing.IsPassWorked(track, pass, nudge, ctx.Boundary, area, covered))
            return _pathing.IsPassOpenAtThisEnd(track, abHeading, pass, nudge, ctx.Boundary, ctx.WorkEndLine,
                ctx.CurrentPosition, guidance.IsHeadingSameWay, turn.DistanceToHeadland, covered);
        return _pathing.HasCropLeft(track, pass, nudge, ctx.Boundary, area, covered)
            && !_pathing.IsPieceDoneAtThisEnd(track, abHeading, pass, nudge, ctx.Boundary, ctx.WorkEndLine,
                ctx.CurrentPosition, guidance.IsHeadingSameWay, turn.DistanceToHeadland, covered);
    }

    // After an alternative-skip turn: flip side and alternate the width, except every
    // (2W-1)th turn, which keeps the side (AgOpenGPS YouTurnTrigger).
    internal static void AdvanceAlternate(YouTurnWorkingState turn)
    {
        if (turn.AltSign == 0) return;
        if (--turn.AltTurnSkips == 0)
        {
            turn.AltTurnSkips = turn.AltBaseWidth * 2 - 1;
            return;
        }
        turn.AltSign = -turn.AltSign;
        turn.AltPrevBig = !turn.AltPrevBig;
        turn.AltWidth = turn.AltPrevBig ? turn.AltBaseWidth - 1 : turn.AltBaseWidth;
    }

    private void HandleNormalCreation(
        in TickContext ctx,
        Models.Track.Track track,
        double abHeading,
        Position currentPosition,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        bool? keepPositive = _lastStep != 0 && _lastStepTrack == track.Name ? _lastStep > 0 : null;
        // Before the first turn on this track, a tie goes to the side still to do on the job's map
        // (fork only); after it, the way the last turn stepped.
        bool? tieBreak = keepPositive ?? UnworkedSideForFirstTurn(in ctx, track, abHeading, guidance, turn, ctx.UTurnSkipRows);
        var (nextLineInside, positiveDirection) = _pathing.WouldNextLineBeInsideBoundary(
            track, abHeading, guidance, ctx.Boundary, ctx.HeadlandLine, ctx.UTurnSkipRows, tieBreak, currentPosition, turn.DistanceToHeadland);
        // The first turn on a track goes the way the work is (WorkSideForFirstTurn); with no pass
        // in the work area on either side (a boundary curve's outer passes), the turn line decides.
        if (keepPositive is null && WorkSideForFirstTurn(in ctx, track, abHeading, guidance, ctx.UTurnSkipRows, tieBreak) is { } workSide)
            (nextLineInside, positiveDirection) = (true, workSide);

        _logger.LogDebug("[YouTurn] Creating turn? nextLineInside={Inside} positiveDir={Dir}", nextLineInside, positiveDirection);
        // The turns step one way across the field (#523). When that side has no pass left, the
        // turn back lands on the pass it came from, just worked: the field is done, as AgOpenGPS
        // ends it (the next pass out of bounds: FailCreate). Before the first turn on this track
        // the inside side is the way to go, and the operator's arrow still turns either way.
        // Skipped passes are filled with the alternative or ignore-worked modes. Only on the pass
        // the last turn landed on: moved to another pass, or the field opened again, the tractor
        // may start from this edge.
        bool steppedBack = false;
        if (nextLineInside && keepPositive is { } stepping && guidance.HowManyPathsAway == _lastStepPass
            && positiveDirection != stepping && turn.NextUTurnDirectionLeftOverride is null)
        {
            nextLineInside = false;
            steppedBack = true;
        }
        if (!nextLineInside)
        {
            if (DrivesOnAcrossGap(in ctx, track, abHeading, guidance, turn, effects)) return;
            // A pass inside the field somewhere, but with no room to land on at this end (a
            // corner pass, the far lobe of an hourglass): the operator takes over here too.
            // Stepped back, that is the next pass on the way the turns go: the pass just worked
            // has room but is no pass to go to, and the next one may still run on through the
            // field (field job J3, a narrowing lobe with 40 % of the field left), which is not
            // the end of the field.
            bool roomSomewhere = steppedBack
                ? _pathing.IsPathInsideCultivated(track, abHeading,
                    guidance.HowManyPathsAway + (keepPositive == true ? 1 : -1) * (ctx.UTurnSkipRows + 1), ctx.Boundary, ctx.HeadlandLine)
                : _pathing.WouldNextLineBeInsideBoundary(
                    track, abHeading, guidance, ctx.Boundary, ctx.HeadlandLine, ctx.UTurnSkipRows, keepPositive).isInside;
            _logger.LogDebug("[YouTurn] Next line would be outside boundary{Room} - stopping U-turns (headland {Dist:F1}m ahead of ({E:F1},{N:F1}) heading {Hdg:F0}°, zone {Zone})",
                roomSomewhere ? " at this end" : "", turn.DistanceToHeadland, currentPosition.Easting, currentPosition.Northing, currentPosition.Heading, turn.CurrentZone);
            effects.StatusMessage = roomSomewhere
                ? NoLandingMessageForNextPass(in ctx, track, abHeading, currentPosition, guidance, turn, keepPositive, steppedBack)
                : "End of field reached";
            SoundCreationFailed(effects);
            return;
        }

        _logger.LogDebug("[YouTurn] Creating turn path at {Dist:F1}m from headland", turn.DistanceToHeadland);
        // IsTurnLeft depends on which direction has cultivated area and the current heading.
        // positiveDirection ^ IsHeadingSameWay gives the correct turn direction.
        turn.IsTurnLeft = positiveDirection ^ guidance.IsHeadingSameWay;
        // The operator swapped the direction (the U-turn arrow, legacy FormGPS.SwapDirection):
        // turn the other way, when the pass on that side is inside the field.
        int pathsToMove = ctx.UTurnSkipRows + 1;
        int plannedPath = guidance.HowManyPathsAway + (positiveDirection ? pathsToMove : -pathsToMove);
        if (TakeDirectionSwap(turn, guidance, plannedPath))
        {
            int swapped = guidance.HowManyPathsAway + (positiveDirection ? -pathsToMove : pathsToMove);
            if (_pathing.IsPathLandable(track, abHeading, swapped, ctx.Boundary, ctx.HeadlandLine, currentPosition, guidance.IsHeadingSameWay, turn.DistanceToHeadland, guidance.HowManyPathsAway))
            {
                turn.IsTurnLeft = !turn.IsTurnLeft;
                _logger.LogDebug("[YouTurn] Direction swapped: turnLeft={Left}", turn.IsTurnLeft);
            }
            else
            {
                RefuseDirectionSwap(swapped, effects);
            }
        }
        turn.WasHeadingSameWayAtTurnStart = guidance.IsHeadingSameWay;

        _pathing.ComputeNextTrack(
            track, abHeading, guidance, turn,
            ctx.UTurnSkipRows, ctx.IsSkipWorkedMode, ctx.SelectedTrack);
        effects.SyncNextTrackToMap = true;
        effects.IsInYouTurnMapFlag = true;

        CreatePathAndSync(in ctx, track, headingRadians, abHeading, guidance, turn, effects);
    }

    /// <summary>
    /// Take the operator's direction swap (the U-turn arrow) for a turn planned onto
    /// <paramref name="plannedPath"/>, and clear it so it never reaches a later turn. True
    /// when the operator asked for the other side; the caller then picks a pass there.
    /// </summary>
    private static bool TakeDirectionSwap(YouTurnWorkingState turn, GuidanceWorkingState guidance, int plannedPath)
    {
        if (turn.NextUTurnDirectionLeftOverride is not { } overrideLeft) return false;
        turn.NextUTurnDirectionLeftOverride = null;
        turn.HeldDirectionLeft = overrideLeft;
        // Same rule as CreateTurnToPath: a higher pass number lies right of the AB heading.
        bool plannedLeft = (plannedPath > guidance.HowManyPathsAway) ^ guidance.IsHeadingSameWay;
        return overrideLeft != plannedLeft;
    }

    /// <summary>The swapped side has no pass inside the field: keep the planned turn.</summary>
    /// <summary>The missed-turn sound, once until a turn starts or U-turn is switched off (#570).</summary>
    private void SoundMissed(YouTurnEffects effects)
    {
        if (_missedSounded) return;
        _missedSounded = true;
        effects.TurnCreationFailedSound = true;
        effects.TellOperator = true;
    }

    /// <summary>U-turn switched off: the next missed or failed turn sounds again (AgOpenGPS
    /// resets turnTooCloseTrigger on the U-turn button).</summary>
    public void OnYouTurnSwitchedOff()
    {
        _missedSounded = _creationFailSounded = false;
        _failedEnd = null;
        ForgetSnakeEndsLogged();
    }

    /// <summary>
    /// No turn can be made: the turn would not build, or there is no pass to turn onto (the end of
    /// the field, every pass worked). Sounds once until a turn is planned (still planned when the
    /// cycle ends: one built and dropped does not count, see <see cref="Tick"/>) or U-turn is switched off,
    /// as AgOpenGPS plays sndUTurnTooClose for every FailCreate, the next pass outside the field
    /// included. Before, the end of the field showed only a status line and the tractor drove into
    /// the headland in silence.
    /// </summary>
    /// <summary>
    /// No pass with room to turn onto at this end, but the pass goes on inside the field past the
    /// headland ahead, without leaving it (a corner the headland clips off the pass, a gap across
    /// it): not the end of the field. No turn; the tractor drives on across to the next piece,
    /// where a turn is planned again. Entering an olive grove at a corner the headland cut 11 m
    /// off the first pass, the end of the field was announced 12 s into the job.
    /// Never where the rig does not fit beside a hard fence on the way across (the tip of a bay
    /// by the pass): that is the end of the pass, as <see cref="PassEnds.Find"/> has it. Fork only.
    /// </summary>
    private bool DrivesOnAcrossGap(in TickContext ctx, Models.Track.Track track, double abHeading,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, YouTurnEffects effects)
    {
        double? gap = _pathing.GapAhead(track, abHeading, guidance.HowManyPathsAway, ctx.Boundary, ctx.HeadlandLine,
            ctx.CurrentPosition, guidance.IsHeadingSameWay, turn.DistanceToHeadland, RigFitsBesideFence(in ctx, onToolLine: true),
            guidance.NudgeOffset);
        if (gap is not { } metres) return false;
        _logger.LogDebug("[YouTurn] No pass with room at this headland; pass {Pass} goes on {Gap:F0}m past it - no turn, driving on",
            guidance.HowManyPathsAway, metres);
        effects.StatusMessage = "No room to turn at this headland - driving on across it";
        return true;
    }

    /// <summary>
    /// The test a stretch of a pass must pass beside a hard outer boundary to be driven along:
    /// the rig fits inside the fence (<see cref="PassEnds.RigFits"/>, as the end of a pass is
    /// found with), each side as far as the rig reaches on it from the line walked, the
    /// implement's own (<see cref="YouTurnPathingService.GapAhead"/>) or the tractor's
    /// (<see cref="YouTurnPathingService.PassLeavesFieldAhead"/>), walked the way the tractor
    /// drives (<see cref="PassEnds.RigSides"/>). Null for a soft fence or none.
    /// </summary>
    private Func<Vec3, Vec3, bool>? RigFitsBesideFence(in TickContext ctx, bool onToolLine) =>
        ctx.Boundary?.OuterBoundary is { IsHard: true, IsValid: true } fence
            ? PassEnds.RigFits(fence, PassEnds.RigSides(_configStore, onToolLine))
            : null;

    private void SoundCreationFailed(YouTurnEffects effects)
    {
        if (_creationFailSounded) return;
        _creationFailSounded = true;
        effects.TurnCreationFailedSound = true;
        effects.TellOperator = true;
    }

    /// <summary>The U-turn arrow pointed at a side with no pass to land on: the turn keeps its side.</summary>
    internal const string DirectionNotChangedMessage = "U-turn direction not changed: no pass on that side inside the field";

    private void RefuseDirectionSwap(int swappedPath, YouTurnEffects effects)
    {
        _logger.LogDebug("[YouTurn] Direction swap refused: path {Path} is outside the field", swappedPath);
        effects.StatusMessage = DirectionNotChangedMessage;
        effects.DirectionSwapRefused = true;
    }

    private void CreatePathAndSync(
        in TickContext ctx,
        Models.Track.Track track,
        double headingRadians,
        double abHeading,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        if (BuildTurnPath(in ctx, track, headingRadians, abHeading, guidance, turn, effects) is not { } result)
        {
            GoOnNextCycle(turn, effects); // the build goes on in the next cycle
            return;
        }
        if (result.Path == null) ReportNoTurn(result, effects);
    }

    /// <summary>
    /// The crop a turn at the field's edge is moved towards with the operator's setting (U-turns near the
    /// crop, <see cref="YouTurnCreationService.NearCropOn"/>): the headland line, where the work on a pass
    /// ends with the sections off in the headland. Null with the setting off or no headland: the turn is
    /// made at the turn line. Fork only.
    /// </summary>
    private IReadOnlyList<Vec3>? NearCropLine(in TickContext ctx) =>
        ctx.WorkHeadlandLine is { Count: >= 3 } crop && YouTurnCreationService.NearCropOn(_configStore) ? crop : null;

    /// <summary>
    /// Build the turn onto the pass the turn is aimed at (its side, width and next track) and,
    /// when it builds, take it as the planned turn. A turn that does not build changes nothing:
    /// <see cref="ReportNoTurn"/> tells the operator, unless the caller tries another pass first.
    /// In a live cycle's search the build stops between two of its tries when the cycle's time is up
    /// and goes on in the next cycle (fork only): null then, and nothing changed.
    /// </summary>
    private YouTurnCreationService.TurnPathResult? BuildTurnPath(
        in TickContext ctx,
        Models.Track.Track track,
        double headingRadians,
        double abHeading,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        YouTurnCreationService.TurnPathResult result;
        if (BuildDeadline() is not long deadline)
        {
            _pendingBuild = null;
            result = _creation.CreateTurnPath(
                ctx.CurrentPosition, track, headingRadians, abHeading,
                ctx.Boundary, ctx.HeadlandLine,
                guidance, turn,
                ctx.UTurnSkipRows, ctx.HeadlandCalculatedWidth, ctx.HeadlandDistance, NearCropLine(in ctx));
        }
        else
        {
            var buildFor = (_searchKey, turn.ReturnPassTargetPath, turn.IsTurnLeft, turn.NextTrackTurnOffset);
            var build = _pendingBuild is { } pending && _pendingBuildTick == _ticks - 1 && _pendingBuildFor == buildFor
                ? pending
                : _creation.StartTurnBuild(
                    ctx.CurrentPosition, track, headingRadians, abHeading,
                    ctx.Boundary, ctx.HeadlandLine,
                    guidance, turn,
                    ctx.UTurnSkipRows, ctx.HeadlandCalculatedWidth, ctx.HeadlandDistance, NearCropLine(in ctx));
            _pendingBuild = null;
            if (!build.RunUntil(deadline))
            {
                _pendingBuild = build;
                _pendingBuildFor = buildFor;
                _pendingBuildTick = _ticks;
                return null;
            }
            result = build.Result!.Value;
            if (build.Stops > 0)
                _logger.LogDebug("[YouTurn] The turn onto pass {Pass} was built over {Cycles} GPS cycles ({Ms:F0} ms building)",
                    turn.ReturnPassTargetPath, build.Stops + 1, build.RunMs);
        }
        if (result.Path == null) return result;
        // A build that went on over cycles was made from where the tractor was when it started, and a turn it moved
        // towards the crop was driven in the model at the speed then. Faster now and too near the turn to plan it
        // again, the turn as planned at the turn line is taken: taken as built, it could be started in this very
        // cycle, before the next one plans it again (Sourcery on fork #514). Fork only.
        if (NearCropTooSlow(result, ctx.CurrentPosition) && result.NearCropAsPlanned is { Turn: var asBuilt }
            && !FarEnoughToPlanAgain(result.Path, ctx.CurrentPosition, turn.DistanceToHeadland))
        {
            _logger.LogInformation("[YouTurn] Near the crop: the turn was measured at {Kmh:F0} km/h and the tractor now goes {Now:F1} km/h, too near it to plan it again: the turn as planned at the turn line",
                result.NearCropKmh, Math.Abs(ctx.CurrentPosition.Speed) * 3.6);
            result = asBuilt;
            if (result.Path == null) return result;
        }
        if (TurnLanding.PastLineEnd(result.Path, turn.NextTrack))
        {
            // The turn would hand over past the end of the line it is for: no turn (#694).
            _logger.LogDebug("[YouTurn] The turn would land past the end of pass {Next}'s line - no turn", turn.PlannedNextPath);
            return result with { Path = null, LandsPastLineEnd = true };
        }
        if (RunAfterLanding(in ctx, track, guidance, turn, result.Path) is var run && run < YouTurnPathingService.MinLandingLength)
        {
            // The pass the turn lands on ends again just after it (fork only): no turn.
            _logger.LogDebug("[YouTurn] The turn onto pass {Next} would land {Run:F1} m before that pass ends again - no turn",
                turn.PlannedNextPath, run);
            return result with { Path = null, PassEndsAfterLanding = run };
        }
        TakeTurnPath(in ctx, result, headingRadians, guidance, turn, effects);
        return result;
    }

    /// <summary>
    /// Metres the pass a built turn lands on runs from the turn's last point to where that pass ends
    /// again, the way it is driven after the turn: its end found as the tractor's own is once it is on
    /// it (<see cref="PassEnds.Find"/>: the first point outside the turn line, a stretch inside the
    /// fence driven through only where the rig fits beside a hard fence). <see cref="double.MaxValue"/>
    /// when it does not end ahead or cannot be told. A turn that lands with less than the landing
    /// length (<see cref="YouTurnPathingService.MinLandingLength"/>) before that end leaves no room
    /// for the turn at its other end: on a tester's field (Couto da Ribeira, an 8 m front boom, the
    /// normal skip mode, the farm job harness on the mini PC, 1 Dec 2026) the turn from pass 6 landed
    /// on pass 8 in a pocket 15 m long before a bump of the fence the boom does not fit beside, the
    /// next turn "would start 3.4 m behind the tractor", and AutoSteer went off 0.06 s after the turn
    /// handed over ("end of the pass and no U-turn here"): 4.6 % of the field sprayed. The landing
    /// test (<see cref="YouTurnPathingService.LandingLength"/>) reads the crop at this end, not where
    /// the pass ends after the turn. Beside a hard fence only: a soft one lets a turn land near the
    /// end of a short pass in a corner and the turn after it be made from there, as before (the wide
    /// turns of <c>WideTurnOnGraemesFieldTests</c> land 5 to 15 m before such an end). Fork only (the
    /// rig rule is the fork's).
    /// </summary>
    private double RunAfterLanding(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, List<Vec3> path)
    {
        if (turn.PlannedNextPath is not int next || path.Count < 2) return double.MaxValue;
        if (ctx.HeadlandLine is not { Count: >= 3 } turnLine) return double.MaxValue;
        if (ctx.Boundary?.OuterBoundary is not { IsValid: true, IsHard: true } fence) return double.MaxValue;
        double width = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        double offset = Models.Track.PassGeometry.Offset(track, next, width, guidance.NudgeOffset);
        var pass = YouTurnCreationService.PassForTurn(track, fence.Points, offset).Pass;
        if (pass.Count < 2) return double.MaxValue;
        // Bent round a corner of the fence it goes round, it does not end there (fork only).
        pass = GoAround.BentAtFenceCorners(track, offset, pass, ctx.Boundary, onToolLine: true);
        var end = path[^1];
        int near = PassEnds.NearestIndex(pass, end.Easting, end.Northing);
        // The way the turn ends, against the pass's own order there.
        var before = path[Math.Max(0, path.Count - 3)];
        double hE = end.Easting - before.Easting, hN = end.Northing - before.Northing;
        int a = Math.Max(0, near - 1), b = Math.Min(pass.Count - 1, near + 1);
        if (a == b) return double.MaxValue;
        bool forward = (pass[b].Easting - pass[a].Easting) * hE + (pass[b].Northing - pass[a].Northing) * hN >= 0;
        var rig = PassEnds.RigSides(_configStore, onToolLine: true);
        var passEnd = PassEnds.Find(pass, near, forward, q => _headlandIndex.Contains(turnLine, q.Easting, q.Northing), turnLine,
            q => fence.IsPointInside(q.Easting, q.Northing), rigFits: PassEnds.RigFits(fence, rig));
        if (passEnd is not { } e) return double.MaxValue;
        double run = PassEnds.DistanceAlong(pass, near, forward, end.Easting, end.Northing, e);
        return run >= 0 ? run : double.MaxValue;
    }

    /// <summary>How far ahead of the tractor a turn moved towards the crop must still start to be planned again
    /// when the tractor goes faster than it was measured at, m: a build goes over a few GPS cycles, and the turn
    /// planned again starts no earlier (it is moved no nearer the crop). Fork only.</summary>
    private const double NearCropReplanRoom = 20.0;

    /// <summary>A turn moved towards the crop (<see cref="YouTurnCreationService.TurnPathResult.NearCropGain"/>) that
    /// was driven in the model slower than the tractor goes now. Fork only.</summary>
    private static bool NearCropTooSlow(in YouTurnCreationService.TurnPathResult result, Position at) =>
        result.NearCropGain > 0 && Math.Abs(at.Speed) * 3.6 > result.NearCropKmh;

    /// <summary>
    /// The turn <paramref name="path"/> starts far enough ahead of the tractor, and the end of the pass is far
    /// enough, for a turn to be planned again before the tractor gets to it (<see cref="NearCropReplanRoom"/>
    /// beyond <see cref="MinDistanceToCreate"/>). Fork only.
    /// </summary>
    private static bool FarEnoughToPlanAgain(List<Vec3> path, Position at, double distanceToEnd)
    {
        if (path.Count == 0 || !(distanceToEnd > MinDistanceToCreate + NearCropReplanRoom)) return false;
        double h = at.Heading * Math.PI / 180.0;
        double ahead = (path[0].Easting - at.Easting) * Math.Sin(h) + (path[0].Northing - at.Northing) * Math.Cos(h);
        return ahead > NearCropReplanRoom;
    }

    /// <summary>
    /// The checks a turn built is held to before it is taken (<see cref="BuildTurnPath"/>), for one taken in the
    /// place of another: it hands over within the next pass's line, and that pass does not end again just after it.
    /// </summary>
    private bool TurnFits(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        YouTurnWorkingState turn, YouTurnCreationService.TurnPathResult result) =>
        result.Path is { Count: > 2 } path && !result.UsedFallback
        && !TurnLanding.PastLineEnd(path, turn.NextTrack)
        && RunAfterLanding(in ctx, track, guidance, turn, path) >= YouTurnPathingService.MinLandingLength;

    /// <summary>
    /// Take a turn built onto the pass the turn is aimed at as the planned turn, and tell the
    /// operator what it leaves to do (<see cref="BuildTurnPath"/>; the snake also takes again a turn
    /// it built before it looked at the pass beside, <see cref="PassBesideInstead"/>).
    /// </summary>
    private void TakeTurnPath(
        in TickContext ctx,
        YouTurnCreationService.TurnPathResult result,
        double headingRadians,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        if (result.Path == null) return;
        _approachAlarmed = false;
        _plannedSameWay = guidance.IsHeadingSameWay;

        turn.TurnPath = result.Path;
        turn.ArcStart = result.ArcStart;
        turn.TurnAtObstacle = result.AtObstacle;
        _nearCropPlanned = result.NearCropGain > 0 ? result : null;
        turn.TurnAtObstacleIndex = result.AtObstacleIndex;
        StampObstacles(ctx.Boundary);
        _plannedSteering = _cycleSteering; // as read before it was built, not as the settings are now
        turn.YouTurnCounter = 0;
        // Where the work leaves the pass: the pivot's turn-off, or a front implement's when the
        // turn is planned for it (a reach further on).
        var workLeavesAt = result.ToolLeavesPassAt ?? result.ArcStart;
        double startsInside = TurnStartInsideHeadlandLine(workLeavesAt, ctx.WorkHeadlandLine);
        // Seated back for an obstacle: the end of the pass before the turn is left to do, and the
        // operator is told how much (the crop before the headland line, or before the obstacle the
        // turn is made at when that comes first; with no headland the setback itself), not that
        // the headland is too narrow. Fork only.
        var turnedAt = ObstacleTurnedAt(ctx.Boundary, result);
        double leftToDo = result.ObstacleSetback <= 0 ? 0
            : ctx.WorkHeadlandLine is { Count: >= 3 }
                ? PassLeftAhead(workLeavesAt, headingRadians, ctx.WorkHeadlandLine, turnedAt.Outline, turnedAt.Reach)
            : result.ObstacleSetback;
        if (leftToDo > NarrowHeadlandToleranceM)
        {
            // Its own notice, not the status line: a turn planned late is triggered in the same
            // cycle, and "YouTurn triggered!" took the status line and went out as the toast.
            effects.PassEndNotice = PassEndLeftMessage(leftToDo, result.SetbackObstacleIndex);
            effects.PassEndNoticeFor = result.Path;
            _logger.LogInformation("[YouTurn] Turn seated back {S:F0} m for an obstacle: about {L:F0} m of pass {P} left to do at this end",
                result.ObstacleSetback, leftToDo, guidance.HowManyPathsAway);
        }
        // Seated back for an obstacle with next to nothing left before it: the obstacle, not the
        // headland, is where the pass ends, so no "Headland too narrow".
        else if (startsInside > NarrowHeadlandToleranceM && result.ObstacleSetback <= 0 && effects.StatusMessage == null)
            effects.StatusMessage = HeadlandTooNarrowMessage(startsInside);
        else if (!result.UsedFallback && effects.StatusMessage == null)
            effects.StatusMessage = $"YouTurn path created ({result.Path.Count} points)";
        effects.SyncTurnPathToMap = true;
    }

    /// <summary>A pass in the field but no room to land a turn on it at this end, when the reason
    /// can't be measured (it always can where a turn is refused for room).</summary>
    private const string NoLandingFallback = "No U-turn onto the next pass at this end - take over manually at the end of this pass";

    /// <summary>
    /// Why the turn at this end has no pass to land on, when there is a pass in the field (the
    /// normal mode): the next pass on the side the turns go, stepped back or not, else the side
    /// inside the field (both: the tie-break of <see cref="YouTurnPathingService.WouldNextLineBeInsideBoundary"/>),
    /// with what it lacks (<see cref="YouTurnPathingService.NoLandingMessage(Models.Track.Track, double, int, Boundary?, IReadOnlyList{Vec3}?, Position, bool, double, int?)"/>).
    /// </summary>
    private string NoLandingMessageForNextPass(in TickContext ctx, Models.Track.Track track, double abHeading, Position position,
        GuidanceWorkingState guidance, YouTurnWorkingState turn, bool? keepPositive, bool steppedBack)
    {
        int step = ctx.UTurnSkipRows + 1, here = guidance.HowManyPathsAway;
        int pass;
        if (steppedBack) pass = here + (keepPositive == true ? step : -step);
        else
        {
            bool pos = _pathing.IsPathInsideCultivated(track, abHeading, here + step, ctx.Boundary, ctx.HeadlandLine);
            bool neg = _pathing.IsPathInsideCultivated(track, abHeading, here - step, ctx.Boundary, ctx.HeadlandLine);
            bool positive = pos && neg ? keepPositive ?? here > 0 : pos;
            pass = here + (positive ? step : -step);
        }
        return _pathing.NoLandingMessage(track, abHeading, pass, ctx.Boundary, ctx.HeadlandLine, position,
            guidance.IsHeadingSameWay, turn.DistanceToHeadland, here) ?? NoLandingFallback;
    }

    /// <summary>No turn built: say why, and sound once (<see cref="SoundCreationFailed"/>).</summary>
    private void ReportNoTurn(YouTurnCreationService.TurnPathResult result, YouTurnEffects effects)
    {
        // The arrow refused in this same cycle said only that the direction was not changed, and
        // every reason below gave way to it: the failure sound came with that text, and the end is
        // tried again silently, so the operator never read that there is no turn here at all.
        if (effects.StatusMessage == DirectionNotChangedMessage) effects.StatusMessage = null;
        // A turn built (the fallback too) that would hand over past the end of the next pass's line.
        if (result.LandsPastLineEnd && effects.StatusMessage == null)
            effects.StatusMessage = "No U-turn: the next pass ends before this end - take over manually";
        // A turn built onto a piece of the next pass that ends again just after it (fork only).
        if (result.PassEndsAfterLanding is double run && effects.StatusMessage == null)
            effects.StatusMessage = PassEndsAfterLandingMessage(run);
        // A turn refused at an obstacle names the obstacle, also when the implement's clearance
        // refused it: "a hard boundary" sent the operator looking at the field's edge.
        if (result.Path == null && result.AtObstacle && effects.StatusMessage == null)
            effects.StatusMessage = "No room for a U-turn before the obstacle. Take over manually.";
        // The tractor at the turn line, or past it: too late to turn at this end, said as such, not as
        // a turn that does not fit here (fork only).
        if (result.Path == null && result.Failure == TurnFailure.TooLate && effects.StatusMessage == null)
            effects.StatusMessage = TooLateMessage;
        // Near a hard fence no turn of the right shape was built: said as such, not as the implement
        // swinging into the fence (fork only).
        if (result.Path == null && result.NoTurnBuilt && effects.StatusMessage == null)
            effects.StatusMessage = result.OutsideTurnLineBy is double outside
                ? NoTurnFitsMessage(outside, _configStore.Guidance.UTurnDistanceFromBoundary)
                : "No U-turn fits inside the boundary at this end - take over manually";
        if (result.ClearanceBlocked && effects.StatusMessage == null)
            effects.StatusMessage = "U-turn blocked: implement would swing into a hard boundary — take over manually.";
        // No real turn fits and the fallback would leave the field (#692): the pass is driven to its
        // end with no turn, so the operator is told, not only sounded at. When the planner tried
        // every start along the pass and the arc always fell outside the turn line, the geometry
        // is what refuses (a pass next to a fence that runs along it: an 8 m radius onto an 8 m
        // pass needs 2 m on the fence side, which a tractor 4 m from the fence with the U-turn
        // distance at 2 m hasn't got; AgOpenGPS can't turn there either), and the operator is told
        // by how much, so a smaller U-turn distance from boundary or a hand turn is the choice.
        if (result.Path == null && result.UsedFallback && effects.StatusMessage == null)
            effects.StatusMessage = result.OutsideTurnLineBy is double by
                ? NoTurnFitsMessage(by, _configStore.Guidance.UTurnDistanceFromBoundary)
                : "No U-turn fits inside the boundary at this end - take over manually";
        SoundCreationFailed(effects);
    }

    /// <summary>
    /// The operator's message when the U-turn radius is tighter than AutoSteer steers this tractor, or null when it
    /// is not, or when Max Steer Angle and the wheelbase give no radius (fork only, a safety check). AutoSteer never
    /// steers the wheels past Max Steer Angle (the line's and the U-turn's guidance hold the angle there), so the
    /// tightest turn it follows is the wheelbase over tan(Max Steer Angle) (<see cref="VehicleConfig.MinTurningRadius"/>),
    /// and a turn planned tighter is not driven as planned: the wheels stay at the limit and the tractor runs wide of
    /// it, towards the fence beyond it. Every turn is made no tighter than the U-turn radius at the tractor (a front
    /// implement's turn: the pivot's path; a trailed implement's whole turn: its counter-arc), so the radius is what is
    /// looked at. On a tester's Maxxum with the seed drill (Couto da Ribeira, 5 Dec 2026) the U-turn radius was 4.3 m
    /// with Max Steer Angle 23° on a 2.7 m wheelbase, 6.4 m at the tightest: the tractor ran 2.8 m wide of the turn
    /// and came to 3.0 m from a hard fence before the operator stopped it. Go around bends and the S onto a line beside
    /// a hard fence are opened to the tractor's tightest turn instead (<see cref="Track.GoAroundPasses"/>, the pipeline's side step).
    ///
    /// A Max Steer Angle of 0 or less, or one that is no number (a profile edited by hand, or one with the value
    /// left out), is no "no limit": the guidance holds the wheels within it, so they are never turned and no
    /// U-turn can be steered. It is refused with its own message (Sourcery on fork #572; it gave an infinite
    /// tightest turn, read as nothing to refuse). 90° and more is the wheels turning on the spot: nothing refused.
    /// </summary>
    internal static string? RadiusTighterThanSteered(VehicleConfig vehicle, double radius)
    {
        if (!(vehicle.MaxSteerAngle > 0))
            return string.Format(CultureInfo.InvariantCulture,
                "No U-turn: Max Steer Angle is {0:0.#}°, so AutoSteer does not turn the wheels. Set Max Steer Angle (AutoSteer settings) to the angle the wheels turn to - take over manually",
                vehicle.MaxSteerAngle);
        double tightest = vehicle.MinTurningRadius;
        if (!(tightest > 0) || double.IsInfinity(tightest) || !(radius < tightest - RadiusSlackM)) return null;
        double atLeast = Math.Ceiling(tightest * 10 - 1e-6) / 10;
        return string.Format(CultureInfo.InvariantCulture,
            "No U-turn: the U-turn radius of {0:0.0} m is tighter than AutoSteer steers this tractor (Max Steer Angle {1:0.#}° on a {2:0.0#} m wheelbase turns no tighter than {3:0.0} m). Set the U-turn radius to {3:0.0} m or more - take over manually",
            radius, vehicle.MaxSteerAngle, vehicle.Wheelbase, atLeast);
    }

    /// <summary>A radius this little under the tractor's tightest turn is taken as that turn, m.</summary>
    private const double RadiusSlackM = 0.01;

    /// <summary>No turn: the next pass ends again just after the turn would land on it (<see cref="RunAfterLanding"/>).</summary>
    public static string PassEndsAfterLandingMessage(double runM) => string.Format(CultureInfo.InvariantCulture,
        "No U-turn onto the next pass: it ends again {0:0} m after the turn, with no room for the next one - take over manually",
        Math.Max(runM, 0));

    /// <summary>No turn: the tractor is at the turn line or past it (<see cref="TurnFailure.TooLate"/>).</summary>
    public const string TooLateMessage = "Too late for a U-turn at this end - take over manually";

    /// <summary>The operator's message when no arc of this radius fits inside the turn line at
    /// this end: the geometry refuses the turn, and this says by how much.</summary>
    public static string NoTurnFitsMessage(double outsideBy, double distanceFromBoundary) => string.Format(CultureInfo.InvariantCulture,
        "No U-turn fits inside the boundary at this end: the closest would come {0:0.0} m nearer the boundary than the U-turn distance of {1:0.0} m allows - take over manually",
        Math.Max(outsideBy, 0.1), distanceFromBoundary);

    /// <summary>
    /// The operator's notice for a turn seated back because an obstacle stopped it nearer the end
    /// of the pass (a Go around tree beside the next pass, an obstacle in its legs or exit): about
    /// this much of the pass is left to do at this end, by hand. The obstacle is named when the
    /// planner knows it (<see cref="YouTurnCreationService.TurnPathResult.SetbackObstacleIndex"/>).
    /// </summary>
    public static string PassEndLeftMessage(double leftM, int obstacleIndex) => string.Format(CultureInfo.InvariantCulture,
        "U-turn made early to keep clear of {0}: about {1:0} m of this pass is left to do at this end",
        obstacleIndex >= 0 ? $"Inner {obstacleIndex + 1}" : "an obstacle", leftM);

    /// <summary>Less than this inside the headland line is the turn line's own rounding.</summary>
    private const double NarrowHeadlandToleranceM = 0.5;

    /// <summary>
    /// The operator's warning for a turn that leaves its pass before the headland line: the
    /// headland is narrower than the turn needs at this radius and pass spacing, so the turn,
    /// moved in to stay inside the turn line (as AgOpenGPS), starts in the cultivated area with
    /// the sections still on: a wedge of the pass end is left unsprayed and the other side is
    /// sprayed twice (field job scenarios: a 16 m headland, an 8 m radius on 8 m passes, the
    /// turn starting 4.6 m inside).
    /// </summary>
    public static string HeadlandTooNarrowMessage(double insideM) => string.Format(CultureInfo.InvariantCulture,
        "Headland too narrow for this U-turn: it leaves the pass {0:0.0} m before the headland line, still working. Widen the headland or reduce the U-turn radius.", insideM);

    /// <summary>
    /// How much of the pass is left between a turn's start and the headland line, measured along
    /// the way the tractor drives (the nearest edge of the headland line can be a side of the
    /// field, nearer than the pass's own end). 0 when the start is not inside the headland line;
    /// the nearest edge when the way ahead crosses none. With the outline of the obstacle the
    /// turn is made at, up to where that obstacle first comes within <paramref name="obstacleReach"/>
    /// of the line driven (across it or beside it), when that comes first: the pass ends at the
    /// obstacle's turn line, grown by that much, and the pass beyond it is reached from its other
    /// end. An obstacle that does not come that near the way ahead leaves the headland line's
    /// length. Measured to the headland line through the obstacle, a turn seated back 20 m before
    /// Inner 1 was told as "about 266 m of this pass is left to do at this end" (Couto da Ribeira,
    /// 27 Nov 2026). Fork only.
    /// </summary>
    public static double PassLeftAhead(Vec3? arcStart, double headingRadians, IReadOnlyList<Vec3>? headlandLine,
        IReadOnlyList<Vec3>? obstacle = null, double obstacleReach = 0)
    {
        if (arcStart is not { } a || headlandLine == null || headlandLine.Count < 3) return 0;
        if (!GeometryMath.IsPointInPolygon(headlandLine, a)) return 0;
        double ux = Math.Sin(headingRadians), uy = Math.Cos(headingRadians);
        double best = AlongToWithin(headlandLine, a, ux, uy, 0);
        if (best == double.MaxValue) best = TurnStartInsideHeadlandLine(arcStart, headlandLine);
        if (obstacle is { Count: >= 3 })
            best = Math.Min(best, AlongToWithin(obstacle, a, ux, uy, Math.Max(0.0, obstacleReach)));
        return best;
    }

    // How far along the way ahead (ux, uy) from `a` the ring first comes within `reach` of the
    // line driven (0: where it crosses the line); double.MaxValue when it does not ahead.
    private static double AlongToWithin(IReadOnlyList<Vec3> ring, Vec3 a, double ux, double uy, double reach)
    {
        double best = double.MaxValue;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var p = ring[j]; var q = ring[i];
            double px = p.Easting - a.Easting, py = p.Northing - a.Northing;
            double qx = q.Easting - a.Easting, qy = q.Northing - a.Northing;
            double t0 = px * ux + py * uy, t1 = qx * ux + qy * uy; // along the way
            double s0 = px * uy - py * ux, s1 = qx * uy - qy * ux; // beside it
            // The part of the edge within the band and ahead, as a share of the edge: the along
            // distance is linear on it, so its least is at one end of that part.
            double lo = 0, hi = 1;
            if (!Clip(s0, s1, -reach, reach, ref lo, ref hi) || !Clip(t0, t1, 1e-9, double.MaxValue, ref lo, ref hi)) continue;
            best = Math.Min(best, Math.Min(t0 + (t1 - t0) * lo, t0 + (t1 - t0) * hi));
        }
        return best;
    }

    // Narrows [lo, hi] to where v0 + (v1 - v0) u lies within [min, max]; false when nowhere.
    private static bool Clip(double v0, double v1, double min, double max, ref double lo, ref double hi)
    {
        double d = v1 - v0;
        if (Math.Abs(d) < 1e-12) return v0 >= min && v0 <= max && lo <= hi;
        double ua = (min - v0) / d, ub = (max - v0) / d;
        if (ua > ub) (ua, ub) = (ub, ua);
        lo = Math.Max(lo, ua);
        hi = Math.Min(hi, ub);
        return lo <= hi;
    }

    // The outline of the obstacle a turn is made at (before it), and how far its turn line stands
    // off it (the U-turn distance, and the implement's reach for one hard for the implement: not a low
    // one it passes over); no outline for a turn at the field's edge.
    private (IReadOnlyList<Vec3>? Outline, double Reach) ObstacleTurnedAt(Boundary? boundary, YouTurnCreationService.TurnPathResult result)
    {
        if (!result.AtObstacle || boundary == null || result.AtObstacleIndex < 0
            || result.AtObstacleIndex >= boundary.InnerBoundaries.Count) return (null, 0);
        var inner = boundary.InnerBoundaries[result.AtObstacleIndex];
        double reach = Math.Max(0.0, _configStore.Guidance.UTurnDistanceFromBoundary)
            + (inner.IsHardForImplement(_configStore.Tool.MayPassOverLowObstacles) ? YouTurnCreationService.HardReach(_configStore) : 0);
        return (inner.Points.Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList(), reach);
    }

    /// <summary>How far inside the headland line (in the cultivated area) the turn leaves its
    /// pass: the arc's start, before the entry leg. 0 when it starts in the headland or there
    /// is no headland line.</summary>
    public static double TurnStartInsideHeadlandLine(Vec3? arcStart, IReadOnlyList<Vec3>? headlandLine)
    {
        if (arcStart is not { } a || headlandLine == null || headlandLine.Count < 3) return 0;
        if (!GeometryMath.IsPointInPolygon(headlandLine, a)) return 0;
        double best = double.MaxValue;
        for (int i = 0, j = headlandLine.Count - 1; i < headlandLine.Count; j = i++)
        {
            var p = headlandLine[j]; var q = headlandLine[i];
            double dx = q.Easting - p.Easting, dy = q.Northing - p.Northing, l2 = dx * dx + dy * dy;
            double t = l2 < 1e-12 ? 0 : Math.Clamp(((a.Easting - p.Easting) * dx + (a.Northing - p.Northing) * dy) / l2, 0, 1);
            double ex = p.Easting + t * dx - a.Easting, ey = p.Northing + t * dy - a.Northing;
            best = Math.Min(best, ex * ex + ey * ey);
        }
        return Math.Sqrt(best);
    }

    private void CompleteTurn(
        in TickContext ctx,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        YouTurnEffects effects)
    {
        // Guard against double-call (turn completion can fire from both Tick and
        // eventual pipeline guidance completion).
        if (!turn.IsExecuting)
        {
            _logger.LogDebug("[YouTurn] CompleteTurn called but not in turn - ignoring");
            return;
        }

        var config = _configStore;
        int passBefore = guidance.HowManyPathsAway;

        if (turn.ReturnPassTargetPath.HasValue)
        {
            _logger.LogDebug("[YouTurn] Turn complete! Jumping to path {Target} (was {Cur})",
                turn.ReturnPassTargetPath.Value, guidance.HowManyPathsAway);
            guidance.HowManyPathsAway = turn.ReturnPassTargetPath.Value;
            turn.ReturnPassTargetPath = null;
            if (ctx.IsAlternateSkipMode) AdvanceAlternate(turn);
            else if (ctx.SelectedTrack != null)
            {
                // On to the pass the turn landed on. A swapped turn (the U-turn arrow) left the
                // planned order: the next turn plans the snake again from this pass, as a skip
                // change does (#410), going on the way the arrow sent the turn (fork only).
                bool hadOrder = turn.SnakeSequence != null;
                _pathing.AdvanceSnakeSequence(turn, guidance.HowManyPathsAway,
                    WorkedPasses(in ctx, ctx.SelectedTrack, guidance, turn, atEndOf: null));
                SnakeWayAfterArrowTurn(turn, hadOrder, passBefore, guidance.HowManyPathsAway);
                _coveredPasses.Clear(); // decided again for the next turn
                _cropLeft.Clear();
                _openAtEnd.Clear();
                _doneAtEnd.Clear();
                _repeatAtEnd.Clear();
            }
        }
        else if (turn.PlannedNextPath is { } planned)
        {
            // Onto the pass the turn was built to reach. The skip may have changed while the
            // turn was driven; that applies from the next turn on (#585). AgOpenGPS lands there
            // too: it moves to the next pass when the turn starts (YouTurnTrigger).
            _logger.LogDebug("[YouTurn] Turn complete! Onto the planned path {Target} (was {Cur})",
                planned, guidance.HowManyPathsAway);
            guidance.HowManyPathsAway = planned;
        }
        else
        {
            int pathsToMove = ctx.UTurnSkipRows + 1;

            // WasHeadingSameWayAtTurnStart was saved at turn creation — IsHeadingSameWay has
            // since flipped (we just finished a 180° turn), so we need the pre-turn value.
            // CreateOffsetCurve offsets RIGHT of heading (positive perpAngle in the
            // Sin/Cos coordinate system). So positive pass = right of AB heading.
            // Turn left while heading same way = next pass is LEFT of heading = negative offset.
            bool positiveOffset = turn.IsTurnLeft ^ turn.WasHeadingSameWayAtTurnStart;

            if (ctx.IsSkipWorkedMode && ctx.SelectedTrack != null)
            {
                pathsToMove = _pathing.GetNextUnworkedPathSkip(
                    ctx.SelectedTrack, guidance.HowManyPathsAway, positiveOffset, pathsToMove,
                    WorkedPasses(in ctx, ctx.SelectedTrack, guidance, turn, atEndOf: null));
            }

            int offsetChange = positiveOffset ? pathsToMove : -pathsToMove;
            guidance.HowManyPathsAway += offsetChange;

            _logger.LogDebug("[YouTurn] Turn complete! Normal: offset {Sign} by {Change}",
                positiveOffset ? "positive" : "negative", offsetChange);
        }

        _lastStep = Math.Sign(guidance.HowManyPathsAway - passBefore);
        _lastStepTrack = ctx.SelectedTrack?.Name;
        _lastStepPass = guidance.HowManyPathsAway;
        _backAlong = null; // a pass driven back along ends with its turn (fork only)

        // Where this turn landed, for the snake not to land there again on ground already worked
        // (TurnRepeatsLanding). A U-turn ends going the other way along the track.
        if (ctx.SelectedTrack is { } landedTrack && turn.TurnPath is { Count: > 1 } landedPath
            && guidance.HowManyPathsAway != passBefore)
        {
            bool landedSameWay = !turn.WasHeadingSameWayAtTurnStart;
            ForgetLandingsOfAnotherField(in ctx);
            var unworked = _pathing.UnworkedPointsReached(landedPath, ctx.Boundary, ctx.WorkEndLine, ctx.IsPointCovered);
            int fruitless = ctx.IsPointCovered is { } covered
                && LandingAt(landedTrack, guidance.HowManyPathsAway, landedSameWay, landedPath[^1]) is { } before
                && NoneOfItWorked(before, unworked, covered) ? before.Fruitless + 1 : 0;
            if (_landings.Count >= LandingsKept) _landings.RemoveAt(0);
            _landings.Add(new Landing(landedTrack, guidance.HowManyPathsAway, landedSameWay,
                landedPath[^1].Easting, landedPath[^1].Northing, unworked, fruitless));
        }

        double widthMinusOverlap = config.ActualToolWidth - config.Tool.Overlap;
        _logger.LogDebug("[YouTurn] Now on path {Path} ({Off:F1}m from reference)",
            guidance.HowManyPathsAway, widthMinusOverlap * guidance.HowManyPathsAway);

        turn.LastTurnWasLeft = turn.IsTurnLeft;
        turn.PlannedNextPath = null;
        turn.TurnOnArrowSide = false;
        ForgetDirectionChoice(turn);
        turn.HasCompletedFirstTurn = true;
        turn.IsTriggered = false;
        turn.IsExecuting = false;
        turn.TurnPath = null;
        turn.NextTrack = null;
        // Keep counter high so the next turn creation window opens immediately.
        turn.YouTurnCounter = 10;

        effects.SyncTurnPathToMap = true;
        effects.SyncNextTrackToMap = true;
        effects.IsInYouTurnMapFlag = false;
        effects.TurnCompleted = true;
        effects.StatusMessage = $"Following path {guidance.HowManyPathsAway} ({widthMinusOverlap * Math.Abs(guidance.HowManyPathsAway):F1}m offset)";
    }

    // The pass the tractor is on, as the turn builder walks it (YouTurnCreationService.PassForTurn),
    // and its end ahead (PassEnds.Find: the one definition of where a pass ends), kept until the
    // pass, the way along it, the track or the field changes; the end is searched again only once
    // the tractor is past it. A cycle then costs a nearest-point search along the pass and no
    // polygon work (the hot-path budgets). This replaced a straight ray along the heading to the
    // nearest turn-line edge, which on a curve left the field early on the outside of a bend while
    // the pass ran on (field job J10), and on an AB line found the entry crossing driven in over.
    private sealed class PassAhead
    {
        public Models.Track.Track? Track;
        public double Offset;
        public bool SameWay;
        public Boundary? Boundary;
        public IReadOnlyList<Vec3>? TurnLine;
        public long FieldStamp;
        public RigReach Rig;
        public List<Vec3> Straight = new(); // the pass as PassForTurn makes it
        public List<Vec3> Points = new();   // the pass walked: bent where it goes round a corner of the fence
        public PassEnd? End;
        public int SearchedFrom = -1;
    }
    private readonly PassAhead _passAhead = new();

    /// <summary>
    /// Metres along the pass from <paramref name="passPoint"/> to where the pass leaves the turn
    /// area ahead; <see cref="double.MaxValue"/> when it doesn't (past the last crossing).
    /// </summary>
    private double DistanceToPassEnd(in TickContext ctx, Models.Track.Track track, GuidanceWorkingState guidance,
        Position passPoint, bool headingSameWay)
    {
        var turnLine = ctx.HeadlandLine!;
        if (turnLine.Count < 3) return double.MaxValue;
        // The pass is where the tool runs (passPoint: the pivot moved by the tool offset), not the
        // line the pivot steers: on the edge pass with a side-shift mower the pivot's line runs in
        // the headland the whole way and has no end (field job J12).
        double width = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        double offset = Models.Track.PassGeometry.Offset(track, guidance.HowManyPathsAway, width, guidance.NudgeOffset);
        long stamp = SnakeFieldStamp(ctx.Boundary, turnLine);
        // The fence, for a stretch outside the turn line that is driven through; asked only at a point
        // outside the turn line, and the end is kept, so not on the cycle. Beside a hard fence the
        // rig must fit along the stretch (PassEnds.RigFits): how far it reaches either side of this
        // line, the implement's own (PassEnds.RigSides), is part of what the end was found for,
        // nothing with a soft fence.
        var fence = ctx.Boundary?.OuterBoundary is { IsValid: true } f ? f : null;
        var rig = fence is { IsHard: true } ? PassEnds.RigSides(_configStore, onToolLine: true) : default;
        var p = _passAhead;
        if (!ReferenceEquals(track, p.Track) || offset != p.Offset || headingSameWay != p.SameWay
            || !ReferenceEquals(ctx.Boundary, p.Boundary) || !ReferenceEquals(turnLine, p.TurnLine) || stamp != p.FieldStamp
            || rig != p.Rig)
        {
            p.Track = track;
            p.Offset = offset;
            p.SameWay = headingSameWay;
            p.Boundary = ctx.Boundary;
            p.TurnLine = turnLine;
            p.FieldStamp = stamp;
            p.Rig = rig;
            var outer = ctx.Boundary?.OuterBoundary;
            p.Straight = outer != null && outer.IsValid
                ? YouTurnCreationService.PassForTurn(track, outer.Points, offset).Pass
                : YouTurnCreationService.PassForTurn(track, turnLine, offset).Pass;
            p.Points = p.Straight;
            p.End = null;
            p.SearchedFrom = -1;
        }
        // A corner of a hard fence the rig does not fit past is gone round, as the pipeline steers
        // the pass and the planner walks it (GoAroundPasses.BentAtFenceCorners): the pass does not end
        // there. A bend made, changed (a Go around setting, a pin) or gone is a pass walked afresh.
        // Fork only.
        if (p.Straight.Count >= 2 && GoAround.BentAtFenceCorners(track, offset, p.Straight, ctx.Boundary, onToolLine: true) is var walked
            && !ReferenceEquals(walked, p.Points))
        {
            p.Points = walked;
            p.End = null;
            p.SearchedFrom = -1;
        }
        if (p.Points.Count < 2) return double.MaxValue;

        int near = PassEnds.NearestIndex(p.Points, passPoint.Easting, passPoint.Northing);
        int step = headingSameWay ? 1 : -1;
        Func<Vec3, bool>? insideField = fence == null ? null : q => fence.IsPointInside(q.Easting, q.Northing);
        void Search(int from)
        {
            p.End = PassEnds.Find(p.Points, from, headingSameWay, q => _headlandIndex.Contains(turnLine, q.Easting, q.Northing), turnLine, insideField,
                m => _logger.LogDebug("[YouTurn] Pass {Pass}: {What}", guidance.HowManyPathsAway, m), PassEnds.RigFits(fence, rig));
            p.SearchedFrom = from;
            if (p.End is { } e)
                _logger.LogDebug("[YouTurn] End of pass {Pass} ahead at ({E:F1},{N:F1}), point {Idx} of {Count}, from point {From}",
                    guidance.HowManyPathsAway, e.Crossing.Easting, e.Crossing.Northing, e.OutsideIndex, p.Points.Count, from);
            else
                _logger.LogDebug("[YouTurn] Pass {Pass} does not leave the turn area ahead of point {From} of {Count}",
                    guidance.HowManyPathsAway, from, p.Points.Count);
        }
        // The end found is kept while the tractor is before it; once past it (over the crossing,
        // as the straight ray then found nothing ahead), the next end on from there, if any.
        for (int tries = 0; tries < 3; tries++)
        {
            if (p.End is { } end)
            {
                if ((end.InsideIndex - near) * step >= 0)
                {
                    double d = PassEnds.DistanceAlong(p.Points, near, headingSameWay, passPoint.Easting, passPoint.Northing, end);
                    if (d >= 0) return d;
                    Search(end.OutsideIndex); // just over the crossing, nearest to the point before it
                }
                else
                    Search(near);
            }
            else
            {
                if (p.SearchedFrom >= 0 && (near - p.SearchedFrom) * step >= 0) return double.MaxValue;
                Search(near);
            }
        }
        return double.MaxValue;
    }

    private TractorZone DetermineZone(
        double easting,
        double northing,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine)
    {
        // Cultivated area (inside the headland) — most common case, check first.
        if (headlandLine != null && headlandLine.Count >= 3)
        {
            if (_headlandIndex.Contains(headlandLine, easting, northing))
                return TractorZone.InCultivatedArea;
        }

        if (boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid)
        {
            if (boundary.OuterBoundary.IsPointInside(easting, northing))
                return TractorZone.InHeadland;
        }

        return TractorZone.OutsideBoundary;
    }
}

/// <summary>
/// Side effects emitted by the <see cref="YouTurnStateMachine"/>. The caller applies
/// these after state mutation: syncs the map service, resets guidance state when a
/// turn completes, and updates the UI status message.
/// </summary>
public sealed class YouTurnEffects
{
    /// <summary>The answer to a manual U-turn asked for with no line to turn on (no track,
    /// contour, a recorded path): the pipeline's, the state machine not being asked then.</summary>
    public const string NoLineForManualTurn = "No U-turn: it needs an AB line or curve being followed";

    /// <summary>Set when a user-visible status message should be raised.</summary>
    public string? StatusMessage { get; set; }

    /// <summary>The U-turn arrow was refused in this cycle (no pass on that side inside the
    /// field); the turn keeps its side.</summary>
    public bool DirectionSwapRefused { get; set; }

    /// <summary>True when the caller should push <c>YouTurnState.TurnPath</c> to the map.</summary>
    public bool SyncTurnPathToMap { get; set; }

    /// <summary>True when the caller should push <c>YouTurnState.NextTrack</c> to the map.</summary>
    public bool SyncNextTrackToMap { get; set; }

    /// <summary>
    /// When non-null, the caller should toggle the map's "in YouTurn" flag. This is the
    /// cyan-line / dotted-current-line render flag; it's independent of
    /// <c>YouTurnState.IsExecuting</c> — the map shows it from the moment a next track
    /// is drafted, and clears on completion.
    /// </summary>
    public bool? IsInYouTurnMapFlag { get; set; }

    /// <summary>
    /// True when a turn just completed. The caller should clear its
    /// TrackGuidanceState cache and re-sync the pipeline so guidance targets
    /// the newly-offset track from the start.
    /// </summary>
    public bool TurnCompleted { get; set; }

    /// <summary>U-turn sound (AgOpenGPS isTurnSoundOn, #110): the turn couldn't be created
    /// (sndUTurnTooClose), once per failure run.</summary>
    public bool TurnCreationFailedSound { get; set; }

    /// <summary>U-turn sound: 18–20 m before the turn starts (AgOpenGPS sndBoundaryAlarm).</summary>
    public bool ApproachAlarmSound { get; set; }

    /// <summary>
    /// True when the operator must see <see cref="StatusMessage"/>: a manual U-turn that was
    /// refused, and a turn that could not be made or was missed, once, with its sound. The status
    /// message alone is not sent to the web client, so a refused press did nothing at all on the
    /// screen and a turn that failed only sounded.
    /// </summary>
    public bool TellOperator { get; set; }

    /// <summary>
    /// A turn seated back for an obstacle was planned: how much of the pass is left to do at this
    /// end (<see cref="YouTurnStateMachine.PassEndLeftMessage"/>), told once as a toast. Apart from
    /// <see cref="StatusMessage"/>, which the trigger in the same cycle overwrites. Fork only.
    /// </summary>
    public string? PassEndNotice { get; set; }

    /// <summary>The turn <see cref="PassEndNotice"/> is about: told only while it is still the
    /// planned turn at the end of the cycle (the snake may drop it and build another).</summary>
    public List<Vec3>? PassEndNoticeFor { get; set; }

    /// <summary>Something the operator is told beside the status (a toast), or null: coming to the turn faster
    /// than it is comfortable to sit through (<see cref="TurnSpeed.Notice"/>), with the approach alarm.</summary>
    public string? OperatorNotice { get; set; }
}
