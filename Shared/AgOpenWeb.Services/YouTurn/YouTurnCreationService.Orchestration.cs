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
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;

using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// High-level orchestration around <see cref="CreateTurn(YouTurnCreationInput)"/>:
/// builds the input, validates the generated path, and drops to a simple geometric
/// fallback when the primary algorithm produces a spiral or fails outright. This
/// used to live inline in MainViewModel.YouTurn.cs.
/// </summary>
public partial class YouTurnCreationService
{
    /// <summary>
    /// Result of <see cref="CreateTurnPath"/>. <see cref="Path"/> is null when preconditions
    /// aren't met (no headland line, no boundary, invalid input). <see cref="UsedFallback"/>
    /// is true when the primary Dubins-based algorithm returned a spiral or failed outright
    /// and the simple geometric fallback was substituted.
    /// </summary>
    public readonly record struct TurnPathResult(List<Vec3>? Path, bool UsedFallback)
    {
        /// <summary>
        /// True when no forward turn could keep the implement clear of a hard
        /// boundary, so <see cref="Path"/> is null and the turn must not be
        /// auto-engaged — the operator should be warned to take over.
        /// </summary>
        public bool ClearanceBlocked { get; init; }

        /// <summary>
        /// Near a hard boundary, no turn of the right shape was built (the generator found none, or
        /// the one it built was malformed): <see cref="ClearanceBlocked"/> too, but the operator is
        /// told no turn fits here (with <see cref="OutsideTurnLineBy"/> when known), not that the
        /// implement would swing into the boundary, which sent them looking at the fence. Fork only.
        /// </summary>
        public bool NoTurnBuilt { get; init; }

        /// <summary>
        /// With no <see cref="Path"/> after the generator failed: why (<see cref="YouTurnCreationOutput.Failure"/>).
        /// The tractor at the turn line or past it (<see cref="TurnFailure.TooLate"/>) is said as such,
        /// not as a turn that does not fit: <see cref="NoTurnBuilt"/> is set only for
        /// <see cref="TurnFailure.DoesNotFit"/>. Fork only.
        /// </summary>
        public TurnFailure Failure { get; init; }

        /// <summary>
        /// True when the turn built would hand over past the end of the next pass's line
        /// (<see cref="TurnLanding.PastLineEnd"/>), so it was not taken: <see cref="Path"/> is null.
        /// </summary>
        public bool LandsPastLineEnd { get; init; }

        /// <summary>
        /// Metres the pass the turn built lands on runs before it ends again, when that is under the
        /// landing length, so the turn was not taken (<see cref="YouTurnStateMachine"/>'s
        /// <c>RunAfterLanding</c>): <see cref="Path"/> is null. Fork only.
        /// </summary>
        public double? PassEndsAfterLanding { get; init; }

        /// <summary>Where the path leaves the current pass (see <see cref="YouTurnCreationOutput.ArcStart"/>);
        /// null for a fallback path, which has no entry leg.</summary>
        public Vec3? ArcStart { get; init; }

        /// <summary>
        /// For a turn that lands before a Go around bend of the next pass, its exit leg following the
        /// bent pass (<c>LandsOnBend</c>): the point of <see cref="Path"/> where the arc lands. Up to it
        /// the path keeps a turn's room from the obstacles, after it the bend's. Null otherwise. Fork only.
        /// </summary>
        public Vec3? ExitOnBendFrom { get; init; }

        /// <summary>
        /// With a turn planned for a front implement's centre (<see cref="FrontToolPlan"/>): where the
        /// implement leaves the current pass, a reach ahead of <see cref="ArcStart"/>, where the pivot
        /// does. What is left of the pass before the turn is measured from here. Null otherwise.
        /// </summary>
        public Vec3? ToolLeavesPassAt { get; init; }

        /// <summary>
        /// With a trailed implement and the operator's choice (<see cref="GuidanceConfig.UTurnForTrailedTool"/>):
        /// the exit of <see cref="Path"/> was swung wide so the implement is square on the next pass
        /// when the tractor is, and this is what was done. Null for a turn as planned for the tractor.
        /// </summary>
        public TrailedExitSwing.Result? ExitSwing { get; init; }

        /// <summary>
        /// With a turn sized for a trailed implement (<see cref="GuidanceConfig.UTurnTrailedOpen"/>):
        /// the radius the tractor's arcs were made at, above the U-turn radius; 0 otherwise.
        /// </summary>
        public double OpenRadius { get; init; }

        /// <summary>With such a turn made as one shape: the shape. Null for the wide turn (its exit is
        /// <see cref="ExitSwing"/>) and for any other turn.</summary>
        public TrailedOpenTurn.Shape? OpenShape { get; init; }

        /// <summary>
        /// The pass runs into an obstacle whose choice is a U-turn before it reaches the outer
        /// turn line: the turn is made there. With no <see cref="Path"/>, no turn fits before the
        /// obstacle and none is planned elsewhere; the operator has to take over.
        /// </summary>
        public bool AtObstacle { get; init; }

        /// <summary>With <see cref="AtObstacle"/> and a path, the obstacle's index in the inner boundaries; else -1.</summary>
        public int AtObstacleIndex { get; init; } = -1;

        /// <summary>
        /// No turn: no arc of this radius fitted inside the turn line anywhere along the pass, and
        /// this is how far the best try fell outside it (<see cref="YouTurnCreationOutput.OutsideTurnLineBy"/>).
        /// The geometry refuses the turn, not the planner: the operator can lower the U-turn
        /// distance from boundary by this much, or turn by hand.
        /// </summary>
        public double? OutsideTurnLineBy { get; init; }

        /// <summary>
        /// With a <see cref="Path"/>: how far the turn was seated back because an obstacle stopped it
        /// nearer the end (it landed on a bend round a Go around obstacle, or its legs or exit met an
        /// obstacle); 0 when none did. The end of the pass before the turn is left to do, and the
        /// operator is told. Fork only.
        /// </summary>
        public double ObstacleSetback { get; init; }

        /// <summary>With <see cref="ObstacleSetback"/>: the inner boundary whose crossing seated the
        /// turn back last, or -1 (a bend of the next pass, whose obstacle is not known here).</summary>
        public int SetbackObstacleIndex { get; init; } = -1;

        /// <summary>The turn is the teardrop (<see cref="GuidanceConfig.UTurnTeardrop"/>,
        /// <see cref="TeardropTurnGeometry"/>). Fork only.</summary>
        public bool Teardrop { get; init; }

        /// <summary>
        /// With a <see cref="Path"/>: how much of the two passes the turn
        /// leaves to do at this end, m: of this pass from where the work leaves it, and of the next
        /// pass from where the work joins it, each to where the pass leaves the turn area (the turn
        /// lines where they are), each looked at up to <see cref="TeardropUnworkedReach"/>. How the
        /// teardrop is weighed against the turn the planner made (<see cref="TeardropInstead"/>), and
        /// the snake's turn onto the pass beside against its turn onto another. NaN otherwise. Fork only.
        /// </summary>
        public double UnworkedAtEnds { get; init; } = double.NaN;

        /// <summary>
        /// With the setting <see cref="GuidanceConfig.UTurnNearCrop"/> and a <see cref="Path"/> moved towards the
        /// crop (<see cref="NearCropInstead"/>): how much earlier it leaves its pass than the turn planned, m; 0
        /// otherwise. Fork only.
        /// </summary>
        public double NearCropGain { get; init; }

        /// <summary>
        /// With <see cref="NearCropGain"/>: the speed the turn was driven at in the model, km/h. The state machine
        /// plans it again when the tractor goes faster (Sourcery on fork #466). Fork only.
        /// </summary>
        public double NearCropKmh { get; init; }

        /// <summary>
        /// With <see cref="NearCropGain"/>: the turn as it was planned before it was moved towards the crop, at the
        /// turn line. The state machine takes it in the moved turn's place when the tractor goes faster than
        /// <see cref="NearCropKmh"/> too near the turn to plan it again (Sourcery on fork #514). Fork only.
        /// </summary>
        public TurnAsPlanned? NearCropAsPlanned { get; init; }
    }

    /// <summary>A turn as planned, kept with the turn moved towards the crop (<see cref="TurnPathResult.NearCropAsPlanned"/>).</summary>
    public sealed record TurnAsPlanned(TurnPathResult Turn);

    /// <summary>
    /// Maps the persisted <see cref="GuidanceConfig.UTurnStyle"/> integer onto the
    /// creation <see cref="YouTurnType"/>. 0 = Sagitta (default), 1 = K-style, 2 = Keyhole.
    /// Unknown values — including the retired Albin/Dubins style and any old
    /// numbering — fall back to Sagitta.
    /// </summary>
    private static YouTurnType MapTurnStyle(int uTurnStyle) => uTurnStyle switch
    {
        (int)YouTurnType.KStyle => YouTurnType.KStyle,
        (int)YouTurnType.KeyholeStyle => YouTurnType.KeyholeStyle,
        _ => YouTurnType.SagittaStyle,
    };

    /// <summary>How far a turn may be seated back from the end of its pass to keep the implement off a
    /// hard fence, m (an obstacle may seat it further back).</summary>
    private const double MaxExtraSetback = 30.0;

    /// <summary>How many turn builds were started (<see cref="CreateTurnPath"/>, <see cref="StartTurnBuild"/>):
    /// the tests that hold how often a turn is built.</summary>
    internal int TurnPathBuilds { get; private set; }

    /// <summary>
    /// Build a complete U-turn path for the current vehicle state, all its tries in this call
    /// (<see cref="StartTurnBuild"/> runs them a few at a time).
    /// The turn is smoothed as AgOpenGPS (<see cref="TurnPathSmoothing.SmoothYouTurn"/>, 6 points,
    /// not a K-turn); <see cref="GuidanceConfig.UTurnSmoothing"/> smooths only the simple fallback.
    /// </summary>
    public TurnPathResult CreateTurnPath(
        Position currentPosition,
        Models.Track.Track selectedTrack,
        double headingRadians,
        double abHeading,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        double headlandDistance,
        IReadOnlyList<Vec3>? cropLine = null) =>
        StartTurnBuild(currentPosition, selectedTrack, headingRadians, abHeading, boundary, headlandLine,
            guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance, cropLine).RunToEnd();

    /// <summary>
    /// <see cref="CreateTurnPath"/>'s tries, one step each (null), then its result: planned for a
    /// front implement's centre, sized for a trailed implement or for the pivot (<see cref="CreatePlannedTurnPath"/>),
    /// then, at the field's edge with the sections off in the headland, moved towards the crop
    /// (<paramref name="cropLine"/>, <see cref="NearCropInstead"/>), and where an obstacle stops the pass,
    /// the teardrop when it leaves less to do (fork only).
    /// </summary>
    private IEnumerable<TurnPathResult?> CreateTurnPathSteps(
        Position currentPosition,
        Models.Track.Track selectedTrack,
        double headingRadians,
        double abHeading,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        double headlandDistance,
        IReadOnlyList<Vec3>? cropLine)
    {
        TurnPathResult made = default;
        foreach (var step in CreatePlannedTurnPath(currentPosition, selectedTrack, headingRadians, abHeading, boundary,
            headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance))
        {
            if (step is { } result) made = result;
            else yield return null;
        }
        foreach (var step in NearCropInstead(made, cropLine, currentPosition, selectedTrack, headingRadians, abHeading,
            boundary, headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance))
        {
            if (step is { } result) made = result;
            else yield return null;
        }
        foreach (var step in TeardropInstead(made, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
            headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance))
        {
            if (step is { } result) made = result;
            else yield return null;
        }
        yield return made;
    }

    /// <summary><see cref="CreateTurnPath"/> without the teardrop: for a front implement's centre, sized
    /// for a trailed implement, or for the pivot, as the operator chose. Its tries one step each (null),
    /// then its result.</summary>
    private IEnumerable<TurnPathResult?> CreatePlannedTurnPath(
        Position currentPosition,
        Models.Track.Track selectedTrack,
        double headingRadians,
        double abHeading,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        double headlandDistance)
    {
        // For a front implement's centre when the operator chose that (FrontToolPlan); where no
        // such turn is made (it does not fit, an obstacle or a hard fence stops it, the tractor
        // could not drive it), for the pivot, as without the choice. Fork only.
        var plan = FrontToolPlanFor(_configStore, MapTurnStyle(_configStore.Guidance.UTurnStyle) == YouTurnType.KStyle);
        if (plan.On)
        {
            long started = BuildClock();
            TurnPathResult forTool = default;
            foreach (var step in CreateTurnPathFor(plan, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
                headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance))
            {
                if (step is { } result) forTool = result;
                else yield return null;
            }
            if (forTool.Path != null && !forTool.UsedFallback)
            {
                _logger.LogDebug("[YouTurn] Planned for the front implement's centre ({Ms:F0} ms): the implement leaves the pass {D:F1} m after the tractor",
                    BuildMsSince(started),
                    forTool.ToolLeavesPassAt is { } tool && forTool.ArcStart is { } pivot ? GeometryMath.Distance(tool, pivot) : 0.0);
                yield return forTool;
                yield break;
            }
            if (headlandLine != null)
                _logger.LogDebug("[YouTurn] No turn planned for the front implement's centre here ({Ms:F0} ms); planning for the pivot",
                    BuildMsSince(started));
            yield return null;
        }
        // Sized for a trailed implement when the operator chose that (TrailedOpenPlan); where no
        // such turn is made, as without that choice: for the tractor, its exit swung. Fork only.
        var open = TrailedOpenPlanFor(_configStore, PlannedTurnOffset(_configStore, turn.NextTrackTurnOffset, uTurnSkipRows),
            MapTurnStyle(_configStore.Guidance.UTurnStyle) == YouTurnType.KStyle);
        if (open.On && headlandLine != null)
        {
            long started = BuildClock();
            TurnPathResult opened = default;
            foreach (var step in CreateTurnPathFor(default, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
                headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance, open))
            {
                if (step is { } result) opened = result;
                else yield return null;
            }
            double ms = BuildMsSince(started);
            if (opened.Path != null && !opened.UsedFallback)
            {
                LogOpenTurn(opened, open, ms);
                yield return opened;
                yield break;
            }
            _logger.LogDebug("[YouTurn] No turn sized for the trailed implement here ({Ms:F0} ms); planning for the tractor, the exit swung", ms);
            yield return null;
        }
        foreach (var step in CreateTurnPathFor(default, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
            headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance))
            yield return step;
    }

    /// <summary><see cref="CreateTurnPath"/> for the pivot, for a front implement's centre
    /// (<paramref name="plan"/>), or sized for a trailed implement (<paramref name="open"/>; with no
    /// such turn the result has no path, and the caller plans without it). Its tries one step each
    /// (null), then its result.</summary>
    private IEnumerable<TurnPathResult?> CreateTurnPathFor(
        FrontToolPlan plan,
        Position currentPosition,
        Models.Track.Track selectedTrack,
        double headingRadians,
        double abHeading,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        double headlandDistance,
        TrailedOpenPlan open = default,
        bool teardrop = false)
    {
        _slidTry = null;
        TurnPathResult made = default;
        foreach (var step in CreateTurnPathFor(plan, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
            headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance, open, resume: null, teardrop))
        {
            if (step is { } result) made = result;
            else yield return null;
        }
        if (_slidTry is not { } slid || (made.Path != null && !made.UsedFallback))
        {
            yield return made;
            yield break;
        }
        // Seated along the pass for a turn walked far back (below) and no turn there: the turn
        // with the turn lines moved in, as before, from the try that was walked back (the tries
        // before it are not made again). Never no turn where there was one.
        _logger.LogDebug("[YouTurn] No turn seated along the pass; the turn with the turn lines moved in {S:F1} m", slid.ExtraSetback);
        yield return null;
        TurnPathResult resumed = default;
        foreach (var step in CreateTurnPathFor(plan, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
            headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance, open, resume: slid, teardrop))
        {
            if (step is { } result) resumed = result;
            else yield return null;
        }
        yield return AfterResume(made, resumed);
    }

    /// <summary>
    /// What a turn walked far back gives (<see cref="SlidTry"/>): the turn with the turn lines moved
    /// in (<paramref name="resumed"/>), unless it has no path and the try along the pass gave the
    /// simple fallback (<paramref name="alongPass"/>), which is then kept: thrown away, there was no
    /// turn where there was one (Sourcery on fork #393, 2 Dec 2026). Fork only.
    /// </summary>
    internal static TurnPathResult AfterResume(TurnPathResult alongPass, TurnPathResult resumed) =>
        resumed.Path == null && alongPass.Path != null ? alongPass : resumed;

    /// <summary>
    /// Whether a try that makes no turn ends on the simple fallback: only the pivot's own plan. The
    /// fallback is a semicircle laid out for the pivot, and a turn planned for a front implement's
    /// centre or sized for a trailed implement that is not made is planned for the pivot next
    /// (<see cref="CreatePlannedTurnPath"/>), which makes the fallback where it may. Made for the
    /// implement, it was thrown away there; kept, it would have stood in for a pivot's turn refused on
    /// purpose (an obstacle in its way, the implement's distance from a hard fence), where no fallback
    /// is made, and checked only to stay in the field. The malformed turn planned for the front
    /// implement made it, the generator's failure did not (Sourcery on fork #449, 4 Dec 2026). Fork only.
    /// </summary>
    internal static bool MakesSimpleFallback(FrontToolPlan plan, TrailedOpenPlan open) => !plan.On && !open.On;

    /// <summary>
    /// A try with the turn lines moved in that was walked far back along the pass, where the turn
    /// was seated along the pass instead (CreateTurnPathFor): the loop's state at that
    /// try, to go on from it with the lines moved in when no turn is seated along the pass. Fork only.
    /// With <c>AlongPass</c>, a turn seated along the pass from the first try (a turn moved towards the
    /// crop, <see cref="NearCropInstead"/>): the tries are its, and what they refuse is detail, not a warning.
    /// </summary>
    private readonly record struct SlidTry(
        double ExtraSetback, bool ObstacleSetback, int SetbackObstacle, int TurnLineEnd, bool OmegaOnly,
        List<Vec3> FirstPass, int FirstLocation, int ObstacleAtEnd, double WallIntrusion, double FirstArcBack,
        Func<Vec3, int>? TurnAreaAsItIs, bool AlongPass = false);

    // Set when a try with the turn lines moved in was walked far back and the turn was seated along
    // the pass instead. Fork only.
    private SlidTry? _slidTry;

    /// <summary>The tries of one turn (the turn lines moved in, seated back, along the pass), one step each
    /// (null), then the result.</summary>
    private IEnumerable<TurnPathResult?> CreateTurnPathFor(
        FrontToolPlan plan,
        Position currentPosition,
        Models.Track.Track selectedTrack,
        double headingRadians,
        double abHeading,
        Boundary? boundary,
        IReadOnlyList<Vec3>? headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        double headlandDistance,
        TrailedOpenPlan open,
        SlidTry? resume,
        bool teardrop = false)
    {
        if (headlandLine == null)
        {
            yield return new TurnPathResult(null, false);
            yield break;
        }

        bool turnLeft = turn.IsTurnLeft;
        // A turn sized for a trailed implement that is not made is planned again without that (the
        // caller): why it was not made is for the log's detail, not a warning of no turn.
        // The teardrop is tried beside a turn already planned (YouTurnCreationService.Teardrop.cs): the same.
        // A turn moved towards the crop is tried beside a turn already planned (YouTurnCreationService.NearCrop.cs): the same.
        var refused = open.On || teardrop || resume?.AlongPass == true ? LogLevel.Debug : LogLevel.Warning;
        _madeEnd = null;

        _logger.LogDebug("[YouTurn] Creating turn: direction={Dir}, sameWay={SameWay}, pathsAway={Away}",
            turnLeft ? "LEFT" : "RIGHT", guidance.IsHeadingSameWay, guidance.HowManyPathsAway);

        var config = _configStore;

        // Hard outer boundary: the implement's swept path (including a long
        // mounted tool's rear corners) must stay clear of the fence/obstacle
        // edge. When set, we shift the turn inward and regenerate until the
        // implement clears, or give up and refuse to auto-engage. A hard obstacle
        // the turn is made at gets the same check, from its outside.
        bool hardOuter = boundary?.OuterBoundary?.IsHard == true && boundary.OuterBoundary.IsValid;
        var outerPolygon = hardOuter
            ? boundary!.OuterBoundary!.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList()
            : null;
        double clearanceMargin = Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary);

        // Diagnostic: one line per turn build to see whether the clearance path is
        // armed at runtime and with what geometry (note actualWidth vs storedWidth).
        _logger.LogDebug(
            "[YouTurn][HardBoundary] hardOuter={Hard} isHard={IsHard} validOuter={Valid} actualWidth={AW:F1} storedWidth={W:F1} mount={Mount} length={L:F1} margin={M:F1}",
            hardOuter, boundary?.OuterBoundary?.IsHard, boundary?.OuterBoundary?.IsValid,
            config.ActualToolWidth, config.Tool.Width, RigGeometry.Mount(config.Tool),
            config.Tool.Length, clearanceMargin);

        const double SetbackStep = 0.5;
        // A turn seated back to clear a hard boundary must still start this far ahead of the tractor.
        const double MinArcStartAhead = 2.0;
        // The step a turn is seated further back by when it lands on a bend of the next pass or
        // its legs or exit meet an obstacle (a coarser step than the implement's: a bend is metres long,
        // and the plan is tried again every cycle until a turn is found).
        const double ObstacleSetbackStep = 4.0;
        // How far back a turn an obstacle stops may be seated (it lands on a bend round a Go around
        // obstacle, or its legs or exit meet an obstacle). A Go around tree 47 m from a hard fence
        // stopped every turn on the passes beside it within 30 m, and with no turn there the job
        // stopped (a tester's field, the farm job harness: 9.5 % sprayed). Seated back that far the
        // end of the pass is left to do, and the operator is
        // told (TurnPathResult.ObstacleSetback). The hard fence's own clearance keeps 30 m unless an
        // obstacle already seated the turn back. Fork only.
        const double MaxObstacleSetback = 60.0;
        double extraSetback = 0.0;
        // An obstacle seated the turn back (MaxObstacleSetback), the last one known by its index.
        bool obstacleSetback = false;
        int setbackObstacle = -1;
        // Where the pass leaves the turn area on the first try: a try with the turn lines moved in
        // seats the turn back from there (YouTurnCreationInput.TurnLineEndIndex).
        int? turnLineEnd = null;
        // The second try after a wide turn of no U-turn's shape: the omega turn (see below).
        bool omegaOnly = false;
        // The turn area of the first try, the turn lines where they are: a try with them moved in
        // moves the other end of the next pass in too, which is not where that pass ends
        // (FrontToolPlan.NextTurnRoom).
        Func<Vec3, int>? turnAreaAsItIs = null;
        // Seated back along the pass (PassSeatWall), the turn lines where they are: once a try with
        // the turn lines moved in built no turn. The lines moved in are the side fences' too, and a
        // pass nearer a side fence than the setback has no end left to turn at: it read "Too late for
        // a U-turn at this end" 40 m before the end. The first try's pass, and where the tractor is
        // on it. Fork only.
        bool alongPass = false;
        List<Vec3>? firstPass = null;
        int firstLocation = -1;
        int passStep = guidance.IsHeadingSameWay ? 1 : -1;
        // The obstacle the pass runs into (the turn is made at it) on the first try: behind the wall
        // it is not met, and the turn is still the one before it.
        int obstacleAtEnd = -1;
        // How far the implement was over a hard fence's margin on the last try along the pass.
        double wallIntrusion = double.PositiveInfinity;
        // How far back along the pass from the end it found the first try's turn leaves the pass (m).
        double firstArcBack = double.NaN;
        var tractor = new Vec3(currentPosition.Easting, currentPosition.Northing, headingRadians);
        // A turn walked far back with the turn lines moved in is seated along the pass instead (below),
        // except when going on from such a try after no turn was seated along the pass (the caller).
        bool seatAlongWhenSlid = resume == null;
        if (resume is { } slid)
        {
            extraSetback = slid.ExtraSetback;
            obstacleSetback = slid.ObstacleSetback;
            setbackObstacle = slid.SetbackObstacle;
            turnLineEnd = slid.TurnLineEnd;
            omegaOnly = slid.OmegaOnly;
            firstPass = slid.FirstPass;
            firstLocation = slid.FirstLocation;
            obstacleAtEnd = slid.ObstacleAtEnd;
            wallIntrusion = slid.WallIntrusion;
            firstArcBack = slid.FirstArcBack;
            turnAreaAsItIs = slid.TurnAreaAsItIs;
            alongPass = slid.AlongPass;
        }

        var obstacles = EmptyObstacles;
        // No turn where it was seated back to: told by what seated it back, an obstacle (a bend round
        // one, an obstacle in the turn's legs or exit) or the implement's clearance from a hard fence.
        TurnPathResult RefusedSeatedBack(string why)
        {
            if (obstacleSetback || obstacleAtEnd >= 0)
            {
                _logger.Log(refused, "[YouTurn] Seated back {S:F1} m along the pass for an obstacle, no turn is built ({Reason}); no turn.", extraSetback, why);
                return new TurnPathResult(null, UsedFallback: false) { AtObstacle = true };
            }
            _logger.Log(refused, "[YouTurn] Seated back {S:F1} m along the pass to keep the implement clear of the hard boundary, no turn is built ({Reason}); not engaging.",
                extraSetback, why);
            if (hardOuter && TryBuildFenceSafeSTurnForHardOuter(currentPosition, headingRadians, turnLeft, boundary, outerPolygon, headlandLine, config, turn, uTurnSkipRows, clearanceMargin) is { } sTurn)
                return sTurn;
            return new TurnPathResult(null, UsedFallback: false) { ClearanceBlocked = true };
        }

        bool firstTry = true;
        while (true)
        {
            // Between two tries the build may stop for this GPS cycle and go on in the next
            // (StartTurnBuild; fork only): each try is a turn built and checked.
            if (!firstTry) yield return null;
            firstTry = false;
            _straightDestination = _bentDestination = _destinationWithRunOn = null;
            PassSeatWall.Wall? wall = alongPass
                ? PassSeatWall.At(firstPass!, turnLineEnd!.Value, passStep, firstLocation, extraSetback, tractor, MinArcStartAhead)
                : null;
            // The pass outside the turn line where the wall would stand: asked of the first try's turn
            // area (the turn lines where they are, as the wall's are) before anything is built there.
            bool wallOffTheArea = false;
            if (wall is { } seatAt && turnAreaAsItIs != null)
            {
                var seatProbe = PassSeatWall.Probe(seatAt);
                wallOffTheArea = turnAreaAsItIs(new Vec3(seatProbe.Easting, seatProbe.Northing, 0)) < 0;
            }
            var input = alongPass && (wall == null || wallOffTheArea) ? null : BuildCreationInput(
                currentPosition, selectedTrack, headingRadians, abHeading, turnLeft,
                boundary, headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth,
                out obstacles, extraSetback, plan, wall, obstacleAtEnd);

            if (input == null)
            {
                if (alongPass)
                {
                    // The pass outside the turn line where the wall would stand (a stretch of it that
                    // is driven through): a little further back.
                    if (wall != null && (extraSetback += SetbackStep) <= (obstacleSetback ? MaxObstacleSetback : MaxExtraSetback))
                        continue;
                    // Or no wall this far back: it would stand at the tractor or behind it.
                    yield return RefusedSeatedBack(wall == null ? "the turn would start at the tractor or behind it" : "the pass is outside the turn line there");
                    yield break;
                }
                _logger.Log(refused, "[YouTurn] Failed to build creation input - no boundary available?");
                yield return new TurnPathResult(null, false);
                yield break;
            }
            if (extraSetback > 0) input.TurnLineEndIndex = turnLineEnd;
            input.NoWideTurn = omegaOnly;
            input.Teardrop = teardrop;
            turnAreaAsItIs ??= input.IsPointInsideTurnArea;
            if (open.On) ApplyOpenPlan(input, open);

            var output = CreateTurn(input);
            // Sized for a trailed implement and the wide turn was not built: the omega the generator
            // made in its place at the open radius is not the turn asked for.
            if (open.Wide && output.Success && !output.IsWideTurn)
            {
                _logger.LogDebug("[YouTurn] The wide turn at the open radius was not built");
                yield return new TurnPathResult(null, UsedFallback: false);
                yield break;
            }
            if (turnLineEnd == null && output.Success && output.TurnLineEndIndex >= 0)
            {
                turnLineEnd = output.TurnLineEndIndex;
                firstPass = input.GuidancePoints;
                firstLocation = input.CurrentLocationIndex;
                firstArcBack = ArcBackFromEnd(input.GuidancePoints, output, turnLineEnd.Value) ?? double.NaN;
            }
            // With the turn lines moved in, every obstacle's line moves out as far: one beside the
            // next pass takes in a long stretch of it, and the turn, walked back along the pass until
            // it fits, was made far back from the end, where it then met another obstacle moved out,
            // and so on. A turn seated far further back than the setback asks is not the turn at this
            // end: the same setback along the pass instead (PassSeatWall), the lines where they are.
            // Only for a turn an obstacle seated back: seated back for the implement's clearance
            // alone, the fence beside the pass is as near along it, and the tries there were turns
            // built for nothing. Fork only.
            else if (seatAlongWhenSlid && obstacleSetback && !alongPass && output.Success && turnLineEnd != null && firstPass != null
                && ArcBackFromEnd(input.GuidancePoints, output, turnLineEnd.Value) is double arcBack && !double.IsNaN(firstArcBack)
                && arcBack - firstArcBack > extraSetback + SlidAllowance(input.TurnRadius)
                && PassSeatWall.At(firstPass, turnLineEnd.Value, passStep, firstLocation, extraSetback, tractor, MinArcStartAhead) != null)
            {
                _logger.LogDebug("[YouTurn] With the turn lines moved in {S:F1} m the turn would be made {B:F0} m back from the end of the pass; seating it back along the pass instead",
                    extraSetback, arcBack);
                _slidTry = new SlidTry(extraSetback, obstacleSetback, setbackObstacle, turnLineEnd.Value, omegaOnly,
                    firstPass, firstLocation, obstacleAtEnd, wallIntrusion, firstArcBack, turnAreaAsItIs);
                alongPass = true;
                continue;
            }

            // A pass that runs into an obstacle turns before it. When no turn fits there, the
            // fallback (laid out from the outer boundary) would drive the tractor into the
            // obstacle, so there is no turn and the operator is told.
            // Seated back, the obstacle is the one the first try met: along the pass the wall stands
            // before it, and with the turn lines moved in it is the one whose line moved (fork only).
            var obstacle = alongPass || extraSetback > 0
                ? (obstacleAtEnd >= 0 ? obstacles.Find(o => o.InnerIndex == obstacleAtEnd) : null)
                : ObstacleAhead(input, obstacles);
            if (extraSetback <= 0) obstacleAtEnd = obstacle?.InnerIndex ?? -1;
            bool atObstacle = obstacle != null;
            bool hardObstacle = obstacle?.IsHard == true;

            if (output.Success && output.TurnPath != null && output.TurnPath.Count > 10)
            {
                var path = output.TurnPath;

                // Smooth FIRST, then validate: the spiral/pretzel guard judges the path that is
                // driven. The smoothing is AgOpenGPS's (SmoothYouTurn with 6 points, one pass, a
                // U turn only): a wider or repeated average pulls a tight arc inward, so the turn
                // ended a metre short of the turn line and bent tighter than the set radius at a
                // 5 m radius. The legs meet the arc without a fold (WalkLegByDistance), so there
                // is nothing for a heavier smoothing to hide.
                if (input.TurnType != YouTurnType.KStyle)
                    TurnPathSmoothing.SmoothYouTurn(path, 6);

                // A turn lands on a straight stretch of the next pass. Where that pass bends round
                // a Go around obstacle at the landing, the generator joins the bend's slope (a net
                // turn of 150°, loops of 500°), the tractor comes out of the arc metres off the
                // bent line, and a trailed implement sweeps through the tree (a 10 m sprayer by
                // 1.7 m, hay rakes by 0.5 m, on two real fields): the turn is seated further back
                // until it lands before the bend, else there is no turn. Asked before the turn's
                // shape is judged: such a turn is also 30° or more off a U-turn, and near a hard
                // fence that refused it at once, without the try further back (a drill on a
                // tester's field, the farm job harness). Judged where the arc lands, not where the
                // exit leg ends: landed beside the bend, the exit leg follows the bent pass round
                // the obstacle, as the line is steered after the turn (fork only).
                if (LandsOnBend(path, output.Landing, input.TurnRadius, out double offStraight, out double endDeviation, out bool exitOnBend))
                {
                    extraSetback += ObstacleSetbackStep;
                    obstacleSetback = true;
                    setbackObstacle = -1;   // a bend, not an obstacle crossed: named by the last cause
                    if (extraSetback <= MaxObstacleSetback)
                    {
                        _logger.LogDebug("[YouTurn] The turn lands {D:F1} m off the straight next pass, on a bend; seating it further back (setback {S:F1} m)",
                            offStraight, extraSetback);
                        continue;
                    }
                    _logger.Log(refused, "[YouTurn] No turn within {S:F0} m lands on a straight stretch of the next pass; no turn.", MaxObstacleSetback);
                    yield return new TurnPathResult(null, UsedFallback: false) { AtObstacle = true };
                    yield break;
                }

                // Measure turning from SEGMENT DIRECTIONS (positions), not the stored per-point
                // headings — smoothing only moves positions (it preserves the stale headings),
                // and the generator's recomputed headings are exactly what's noisy.
                //   - Primary check: net start→end direction change should be ~π (180°).
                //   - Secondary safety: cumulative |Δdir| capped at 400° (an omega turn is 360°) to
                //     catch loops and spirals the tractor would not follow.
                var dirs = new List<double>(path.Count);
                var dirAt = new List<int>(path.Count);
                for (int i = 1; i < path.Count; i++)
                {
                    double de = path[i].Easting - path[i - 1].Easting;
                    double dn = path[i].Northing - path[i - 1].Northing;
                    if ((de * de + dn * dn) < 1e-4) continue; // skip near-duplicate points
                    dirs.Add(Math.Atan2(de, dn));
                    dirAt.Add(i);
                }

                // A turn that starts on a Go around bend of the pass (the entry leg on the bend, the
                // arc from its heading: ArcFromBend) turns 180° less that bend's angle to the pass,
                // and the bend's own turning is the pass's, not the turn's. One whose exit leg ends
                // on a bend of the next pass (LandsOnBend) turns that bend's angle more. Fork only.
                double startDeviation = 0;
                int arcFrom = 0;
                if (input.StraightGuidancePoints != null && dirs.Count >= 2)
                {
                    startDeviation = DeviationFromStraight(input.StraightGuidancePoints, path[0], dirs[0]);
                    if (output.ArcStart is { } arcAt)
                    {
                        int m = PassEnds.NearestIndex(path, arcAt.Easting, arcAt.Northing);
                        arcFrom = Math.Max(0, dirAt.FindIndex(i => i >= m));
                    }
                }

                double netHeadingChange = 0, totalHeadingChange = 0;
                if (dirs.Count >= 2)
                {
                    netHeadingChange = dirs[^1] - dirs[0];
                    while (netHeadingChange > Math.PI) netHeadingChange -= 2 * Math.PI;
                    while (netHeadingChange < -Math.PI) netHeadingChange += 2 * Math.PI;

                    // From the entry leg's last stretch into the arc on: dirs[arcFrom] is that last
                    // stretch, so the bend's own turning before it is left out. Landed before a bend of
                    // the next pass, up to where the arc lands: the exit leg after it is that pass as it is
                    // steered round its Go around obstacle, whose turning is the pass's, not the turn's
                    // (Sourcery on fork #472; the net turn takes the bend's angle at the end, endDeviation).
                    int landIndex = exitOnBend && output.Landing is { } landing
                        ? PassEnds.NearestIndex(path, landing.Easting, landing.Northing) : int.MaxValue;
                    for (int i = arcFrom > 0 ? arcFrom + 1 : 1; i < dirs.Count && dirAt[i] <= landIndex; i++)
                    {
                        double delta = dirs[i] - dirs[i - 1];
                        while (delta > Math.PI) delta -= 2 * Math.PI;
                        while (delta < -Math.PI) delta += 2 * Math.PI;
                        totalHeadingChange += Math.Abs(delta);
                    }
                }

                // ~π expected for a U-turn; tolerate ±30° slack to account for approach angle.
                // A K-turn's path is AgOpenGPS's KStyleTurn: an arc of 2.2 rad and a straight tail,
                // the rest of the turn made backing up, so its net turn is 2.2 rad (126°), not π.
                // From a bend, π less the bend's angle to the pass, the way the arc turns.
                bool netIsUTurnLike;
                if (input.TurnType == YouTurnType.KStyle)
                    netIsUTurnLike = Math.Abs(Math.Abs(netHeadingChange) - 2.2) < Math.PI / 6.0;
                else
                {
                    double expected = (input.ArcTurnLeft ? -Math.PI : Math.PI) - startDeviation + endDeviation;
                    double off = netHeadingChange - expected;
                    while (off > Math.PI) off -= 2 * Math.PI;
                    while (off < -Math.PI) off += 2 * Math.PI;
                    netIsUTurnLike = Math.Abs(off) < Math.PI / 6.0;
                }
                // 400°: an omega turn is 360°; more is a loop the tractor does not follow (a 12.5 m
                // rake came out of a 500° loop along a wall's turn line 8 m off its line, pointing at
                // the wall 5 m away; a 4 m rake out of a 518° loop in the headland 1.3 m off, into a tree).
                // The teardrop turns half a turn and twice its angle (TeardropTurnGeometry.TotalTurn, up
                // to 450°), and 40° more is a loop (fork only).
                bool cumulativeRunaway = totalHeadingChange > (teardrop
                    ? _teardropTotalTurn + Math.PI * 2.0 / 9.0
                    : Math.PI * 20.0 / 9.0);

                if (!netIsUTurnLike || cumulativeRunaway)
                {
                    if (open.On)
                    {
                        _logger.LogDebug("[YouTurn] The turn sized for the trailed implement was malformed (net={Net:F0}° cumulative={Cum:F0}°)",
                            netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI);
                        yield return new TurnPathResult(null, UsedFallback: false);
                        yield break;
                    }
                    // A wide turn runs along the turn line from the end of this pass to the end
                    // of the next. Where the next pass runs on far past this one's end (this pass
                    // ends at a bump of the fence, the next one 150 m on round a corner of the
                    // field) that is no U-turn, and it was refused with a turn onto the next pass
                    // abreast of the tractor there to be made: the omega turn, one shape square to
                    // the track, is tried first, seated from the start. Fork only.
                    if (output.IsWideTurn && !omegaOnly)
                    {
                        _logger.LogDebug("[YouTurn] Wide turn malformed (net={Net:F0}° cumulative={Cum:F0}°); trying the omega turn",
                            netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI);
                        omegaOnly = true;
                        extraSetback = 0.0;
                        obstacleSetback = false;
                        setbackObstacle = -1;
                        alongPass = false;
                        wallIntrusion = double.PositiveInfinity;
                        continue;
                    }
                    if (atObstacle)
                    {
                        _logger.Log(refused, "[YouTurn] Turn before obstacle {I} was malformed (net={Net:F0}° cumulative={Cum:F0}°); no turn.",
                            obstacle!.InnerIndex + 1, netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI);
                        yield return new TurnPathResult(null, UsedFallback: false) { AtObstacle = true };
                        yield break;
                    }
                    // On a pass bent round Go around obstacles a turn seated on a bend can loop (a
                    // counter-arc onto a pass the bend took nearer); seated further back it starts
                    // on the straight. Fork only.
                    if (input.StraightGuidancePoints != null && extraSetback + ObstacleSetbackStep <= MaxObstacleSetback)
                    {
                        extraSetback += ObstacleSetbackStep;
                        obstacleSetback = true;
                        setbackObstacle = -1;
                        _logger.LogDebug("[YouTurn] Turn malformed (net={Net:F0}° cumulative={Cum:F0}°) on a pass bent round an obstacle; seating it further back (setback {S:F1} m)",
                            netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI, extraSetback);
                        continue;
                    }
                    if (hardOuter)
                    {
                        _logger.Log(refused, "[YouTurn] Turn near hard boundary was malformed (net={Net:F0}° cumulative={Cum:F0}°); not engaging.",
                            netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI);
                        yield return new TurnPathResult(null, UsedFallback: false) { ClearanceBlocked = true, NoTurnBuilt = true };
                        yield break;
                    }
                    // Planned for a front implement's centre: no fallback, the pivot's plan is next.
                    if (!MakesSimpleFallback(plan, open))
                    {
                        _logger.LogDebug("[YouTurn] The turn planned for the front implement's centre was malformed (net={Net:F0}° cumulative={Cum:F0}°); planning for the pivot",
                            netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI);
                        yield return new TurnPathResult(null, UsedFallback: false);
                        yield break;
                    }
                    _logger.Log(refused, "[YouTurn] Service path rejected: net={Net:F0}° cumulative={Cum:F0}° - using simple fallback",
                        netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI);
                    var fallback = SimpleFallback(currentPosition, abHeading, turnLeft, boundary,
                        guidance, turn, uTurnSkipRows, headlandDistance, selectedTrack);
                    yield return FallbackResult(fallback, boundary, config, input, turnAreaAsItIs);
                    yield break;
                }

                // Planned for a front implement's centre: so far the path is the implement's. From
                // here on it is the pivot's, the one that takes the implement along it, a point for
                // a point: the path steered, checked below and kept as the turn's. Where the pivot
                // leaves the pass is a reach before where the implement does. Fork only.
                Vec3? leavesPass = output.ArcStart, toolLeavesPass = null;
                // The path the work follows (the implement's when the turn is planned for it), for
                // what the turn leaves to do (TurnPathResult.UnworkedAtEnds).
                var workPath = path;
                // Where the arc lands on the path kept, for the exit on a bend of the next pass (below).
                Vec3? landedAt = output.Landing;
                if (plan.On)
                {
                    var pivotPath = PivotPathFor(path, plan);
                    if (pivotPath == null) { yield return new TurnPathResult(null, UsedFallback: false); yield break; }
                    // The turn at the other end of the next pass must still have its room
                    // (FrontToolPlan.NextTurnRoom): on a short pass, for the pivot.
                    double passLeft = PassLeftAfter(pivotPath, _bentDestination, p => turnAreaAsItIs(p) == 0, plan.NextTurnRoom);
                    if (passLeft < plan.NextTurnRoom)
                    {
                        _logger.LogDebug("[YouTurn] Planned for the front implement, the turn would end with {L:F1} m of the next pass left ({N:F1} m needed for the turn at its other end); planning for the pivot",
                            passLeft, plan.NextTurnRoom);
                        yield return new TurnPathResult(null, UsedFallback: false);
                        yield break;
                    }
                    if (output.ArcStart is { } toolArc)
                    {
                        toolLeavesPass = toolArc;
                        leavesPass = PivotWhenToolIsAt(path, pivotPath, toolArc);
                    }
                    // The landing too is the implement's: the pivot's path is metres from it, and found
                    // on it by the nearest point the split below took the wrong part of the path for the
                    // turn's (Sourcery on fork #472).
                    if (landedAt is { } toolLanding) landedAt = PivotWhenToolIsAt(path, pivotPath, toolLanding);
                    path = pivotPath;
                }

                // Implement clearance against the hard outer boundary and a hard obstacle the
                // turn is made at, checked on the final (smoothed) path that will actually be driven.
                if (hardOuter || hardObstacle)
                {
                    var swept = ImplementSweptPath.Compute(path, BuildToolGeometry(config));
                    var clearance = new TurnClearance.ClearanceResult(true, double.NegativeInfinity);
                    if (hardOuter)
                        clearance = TurnClearance.Evaluate(swept, outerPolygon!, TurnClearance.KeepSide.Inside, clearanceMargin);
                    if (hardObstacle)
                    {
                        var round = TurnClearance.Evaluate(swept, obstacle!.Fence, TurnClearance.KeepSide.Outside, clearanceMargin);
                        if (round.MaxIntrusion > clearance.MaxIntrusion) clearance = round;
                    }

                    if (!clearance.IsClear)
                    {
                        // Seated back along the pass, a fence beside the pass stays as near the
                        // implement: when a try further back brought it no nearer to clear, none
                        // will, and each try is a turn built.
                        // Going on after a try that came no nearer was measured (the farm job harness on
                        // the tester's fields, 20 jobs, 28 Nov 2026: two more tries allowed wherever this
                        // stopped them): no turn was found at any of those ends, the implement as far
                        // inside the margin on every try (1.5, 3.8, 8 m) or further in.
                        if (alongPass && clearance.MaxIntrusion > wallIntrusion - 0.01)
                        {
                            _logger.Log(refused, "[YouTurn] Seated back {S:F1} m along the pass the implement is still {I:F2} m inside the hard boundary's margin (a fence beside the pass); not engaging.",
                                extraSetback, clearance.MaxIntrusion);
                            if (hardOuter && TryBuildFenceSafeSTurnForHardOuter(currentPosition, headingRadians, turnLeft, boundary, outerPolygon, headlandLine, config, turn, uTurnSkipRows, clearanceMargin) is { } sTurn)
                            {
                                yield return sTurn;
                                yield break;
                            }
                            yield return new TurnPathResult(null, UsedFallback: false) { ClearanceBlocked = true, AtObstacle = atObstacle };
                            yield break;
                        }
                        if (alongPass) wallIntrusion = clearance.MaxIntrusion;
                        extraSetback += Math.Max(SetbackStep, clearance.MaxIntrusion);
                        if (extraSetback <= (obstacleSetback ? MaxObstacleSetback : MaxExtraSetback))
                        {
                            _logger.LogDebug("[YouTurn] Implement intrudes hard boundary by {I:F2}m; shifting turn away (setback {S:F2}m) and retrying",
                                clearance.MaxIntrusion, extraSetback);
                            continue;
                        }

                        _logger.Log(refused, "[YouTurn] No forward turn keeps the implement clear of the hard boundary (intrusion {I:F2}m); not engaging.",
                            clearance.MaxIntrusion);
                        if (hardOuter && TryBuildFenceSafeSTurnForHardOuter(currentPosition, headingRadians, turnLeft, boundary, outerPolygon, headlandLine, config, turn, uTurnSkipRows, clearanceMargin) is { } sTurnEnd)
                        {
                            yield return sTurnEnd;
                            yield break;
                        }
                        yield return new TurnPathResult(null, UsedFallback: false) { ClearanceBlocked = true, AtObstacle = atObstacle };
                        yield break;
                    }

                    // Cleared. MaxIntrusion <= 0; the worst implement point sits
                    // (margin - MaxIntrusion) m clear of the fence — log the achieved gap.
                    _logger.LogDebug("[YouTurn][HardBoundary] CLEARED: nearest implement point {C:F2}m from the fence (margin {M:F2}m, setback {S:F2}m)",
                        clearanceMargin - clearance.MaxIntrusion, clearanceMargin, extraSetback);

                    // Seated back under or behind the tractor, the turn would start at once, not
                    // at the headland (built from a crossing behind the tractor at a field's
                    // entry, it turned the tractor round there and out of the field): not engaging.
                    // At an obstacle the result says so, and the operator is told it is the
                    // obstacle, not the field's edge.
                    if (leavesPass is { } arcStart)
                    {
                        double arcAhead = (arcStart.Easting - currentPosition.Easting) * Math.Sin(headingRadians)
                                        + (arcStart.Northing - currentPosition.Northing) * Math.Cos(headingRadians);
                        if (arcAhead < MinArcStartAhead)
                        {
                            if (atObstacle)
                                _logger.Log(refused, "[YouTurn] The turn before obstacle {I}, seated back {S:F1}m, would start {D:F1}m behind the tractor; no turn.",
                                    obstacle!.InnerIndex + 1, extraSetback, MinArcStartAhead - arcAhead);
                            else if (obstacleSetback)
                                _logger.Log(refused, "[YouTurn] The turn seated back {S:F1}m for an obstacle would start {D:F1}m behind the tractor; no turn.",
                                    extraSetback, MinArcStartAhead - arcAhead);
                            else
                                _logger.Log(refused, "[YouTurn] The turn seated back {S:F1}m to clear the hard boundary would start {D:F1}m behind the tractor; not engaging.",
                                    extraSetback, MinArcStartAhead - arcAhead);
                            // An obstacle seated it back: the operator is told it is the obstacle, as
                            // with a soft fence (below), not that the implement would swing into the fence.
                            if (hardOuter && !atObstacle && !obstacleSetback &&
                                TryBuildFenceSafeSTurnForHardOuter(currentPosition, headingRadians, turnLeft, boundary, outerPolygon, headlandLine, config, turn, uTurnSkipRows, clearanceMargin) is { } sTurnAhead)
                            {
                                yield return sTurnAhead;
                                yield break;
                            }
                            yield return new TurnPathResult(null, UsedFallback: false) { ClearanceBlocked = true, AtObstacle = atObstacle || obstacleSetback };
                            yield break;
                        }
                    }
                }

                // The whole path, and the first metres of the next pass after it, against every
                // obstacle chosen as U-turn. The generator keeps the arc outside the turn line it
                // turns at, not the legs outside the others: at a lone tree the path crossed the
                // next tree's turn line 8 m away, and a turn whose exit landed just before another
                // obstacle ended in the AutoSteer-off alarm with no room. No such turn is made;
                // the operator is told and takes over before the obstacle.
                int arcIndex = leavesPass is { } seated ? PassEnds.NearestIndex(path, seated.Easting, seated.Northing) : 0;
                // Planned for the implement, the path goes on along the next pass further than the
                // pivot's turn would: its arc ends that much further back, and its exit leg is longer.
                double extension = Math.Max(0.0, config.Guidance.UTurnExtension);
                double exitReach = ExitReachFor(plan,
                    plan.Radius - plan.PivotRadius + Math.Max(plan.MinExitLeg, extension) - plan.Reach - extension);
                // Landed before a bend of the next pass (LandsOnBend), the exit leg is that pass as it is
                // steered, round its Go around obstacle: from the landing on it is held to what the exit
                // is held to, not to a turn's room (fork only).
                var turnPart = path;
                Vec3? exitOnBendFrom = null;
                if (exitOnBend && landedAt is { } landedOnPath)
                {
                    int landIndex = PassEnds.NearestIndex(path, landedOnPath.Easting, landedOnPath.Northing);
                    if (landIndex > arcIndex && landIndex < path.Count - 1)
                    {
                        for (int i = landIndex; i < path.Count - 1; i++) exitReach += GeometryMath.Distance(path[i], path[i + 1]);
                        turnPart = path.GetRange(0, landIndex + 1);
                        exitOnBendFrom = path[landIndex];
                    }
                }
                if (boundary != null && !ClearsTurnObstacles(turnPart, boundary, config, out int crossed, exitReach, obstacle?.InnerIndex ?? -1,
                        obstacles, arcFrom: arcIndex, exitAlong: ExitLineFor(path)))
                {
                    // Seated further back the legs may clear the obstacle, or the exit land with
                    // room before it; then there is no turn.
                    extraSetback += ObstacleSetbackStep;
                    obstacleSetback = true;
                    setbackObstacle = crossed;
                    if (extraSetback <= MaxObstacleSetback)
                    {
                        _logger.LogDebug("[YouTurn] The turn would cross obstacle {I}, or end right before it; seating it further back (setback {S:F1} m)",
                            crossed + 1, extraSetback);
                        continue;
                    }
                    _logger.Log(refused, "[YouTurn] The turn would cross obstacle {I}, or end right before it; no turn.", crossed + 1);
                    yield return new TurnPathResult(null, UsedFallback: false) { AtObstacle = true };
                    yield break;
                }

                // Seated back further than the fence's clearance ever seats a turn, it must still
                // start ahead of the tractor, a soft fence too (the hard one is checked above).
                if (obstacleSetback && extraSetback > MaxExtraSetback && leavesPass is { } farStart)
                {
                    double ahead = (farStart.Easting - currentPosition.Easting) * Math.Sin(headingRadians)
                                 + (farStart.Northing - currentPosition.Northing) * Math.Cos(headingRadians);
                    if (ahead < MinArcStartAhead)
                    {
                        _logger.Log(refused, "[YouTurn] The turn seated back {S:F1} m for an obstacle would start {D:F1} m behind the tractor; no turn.",
                            extraSetback, MinArcStartAhead - ahead);
                        yield return new TurnPathResult(null, UsedFallback: false) { AtObstacle = true };
                        yield break;
                    }
                }

                // The turn is made. With a trailed implement and the operator's choice, its exit is
                // swung wide so the implement is square on the next pass when the tractor is
                // (TrailedExitSwing); where the swung exit breaks a rule the turn is held to, the
                // turn stays as it is. Fork only.
                // A turn made as the one open shape has its swing in the shape; the wide turn at the
                // open radius gets its exit swung from that radius, back onto the pass at the U-turn
                // radius, and without that swing it is not the turn asked for.
                TrailedExitSwing.Result? swing = null;
                if (open.Shape != null)
                {
                    if (TurnLanding.PastLineEnd(path, turn.NextTrack))
                    {
                        _logger.LogDebug("[YouTurn] The turn sized for the trailed implement would hand over past the end of the next pass's line");
                        yield return new TurnPathResult(null, UsedFallback: false);
                        yield break;
                    }
                }
                else if (!plan.On && !teardrop && SwingsExitForTrailedTool(config, input.TurnType == YouTurnType.KStyle))
                {
                    swing = ExitSwingFor(path, input, boundary, config, obstacles, obstacle, hardOuter ? outerPolygon : null,
                        clearanceMargin, arcIndex, turn.NextTrack, open.On ? open.Radius : 0);
                    if (swing != null) { path = swing.Path; exitOnBendFrom = null; }
                    else if (open.On) { yield return new TurnPathResult(null, UsedFallback: false); yield break; }
                }
                if (open.On && OpenTurnBendsTooTight(path, config.Guidance.UTurnRadius))
                {
                    yield return new TurnPathResult(null, UsedFallback: false);
                    yield break;
                }

                _logger.LogDebug("[YouTurn] Path created with {Count} points, net={Net:F0}° cumulative={Cum:F0}° (setback {S:F2}m){At}",
                    path.Count, netHeadingChange * 180 / Math.PI, totalHeadingChange * 180 / Math.PI, extraSetback,
                    atObstacle ? $", before obstacle {obstacle!.InnerIndex + 1}" : "");
                if (!plan.On) workPath = path;
                // Where this turn found the end of its pass, for the turn moved towards the crop (NearCropInstead).
                if (turnLineEnd != null && firstPass != null && turnAreaAsItIs != null)
                    _madeEnd = new MadeEnd(plan, open, firstPass, turnLineEnd.Value, firstLocation, turnAreaAsItIs, omegaOnly);
                yield return new TurnPathResult(path, UsedFallback: false)
                {
                    ExitSwing = swing, OpenRadius = open.On ? open.Radius : 0, OpenShape = open.Shape,
                    ArcStart = leavesPass, ToolLeavesPassAt = toolLeavesPass, ExitOnBendFrom = exitOnBendFrom,
                    AtObstacle = atObstacle, AtObstacleIndex = atObstacle ? obstacle!.InnerIndex : -1,
                    ObstacleSetback = obstacleSetback ? extraSetback : 0, SetbackObstacleIndex = obstacleSetback ? setbackObstacle : -1,
                    Teardrop = teardrop,
                    // Whatever the teardrop setting: the snake weighs a turn seated back for an obstacle
                    // against one onto a pass nearer than the order's (YouTurnStateMachine.PassBesideInstead).
                    UnworkedAtEnds = UnworkedAtEnds(workPath, toolLeavesPass ?? leavesPass, input.GuidancePoints, _bentDestination, turnAreaAsItIs),
                };
                yield break;
            }

            // Creation failed outright. On a try with the turn lines moved in, the lines beside the
            // pass moved in too: the same setback along the pass instead (PassSeatWall), where that
            // is still ahead of the tractor. Fork only.
            if (extraSetback > 0 && !alongPass && turnLineEnd != null && firstPass != null
                && PassSeatWall.At(firstPass, turnLineEnd.Value, passStep, firstLocation, extraSetback, tractor, MinArcStartAhead) != null)
            {
                _logger.LogDebug("[YouTurn] With the turn lines moved in {S:F1} m no turn is built ({Reason}); seating it back along the pass instead",
                    extraSetback, output.FailureReason ?? "unknown");
                alongPass = true;
                continue;
            }
            if (atObstacle)
            {
                _logger.Log(refused, "[YouTurn] No turn fits before obstacle {I} ({Reason}); no turn.",
                    obstacle!.InnerIndex + 1, output.FailureReason ?? "unknown");
                yield return new TurnPathResult(null, UsedFallback: false) { AtObstacle = true };
                yield break;
            }
            // Seated back along the pass and no turn is built there: the reason is what seated it back.
            if (alongPass) { yield return RefusedSeatedBack(output.FailureReason ?? "unknown"); yield break; }
            if (hardOuter)
            {
                if (TryBuildFenceSafeSTurnForHardOuter(currentPosition, headingRadians, turnLeft, boundary, outerPolygon, headlandLine, config, turn, uTurnSkipRows, clearanceMargin) is { } sTurnFail)
                {
                    yield return sTurnFail;
                    yield break;
                }
                _logger.Log(refused, "[YouTurn] Turn creation failed near a hard boundary ({Reason}); not engaging.",
                    output.FailureReason ?? "unknown");
                yield return new TurnPathResult(null, UsedFallback: false)
                {
                    ClearanceBlocked = true, NoTurnBuilt = output.Failure == TurnFailure.DoesNotFit,
                    Failure = output.Failure, OutsideTurnLineBy = output.OutsideTurnLineBy,
                };
                yield break;
            }

            // The simple fallback is laid out for the pivot: with none made for the implement,
            // the turn is planned for the pivot first (CreateTurnPath).
            if (!MakesSimpleFallback(plan, open)) { yield return new TurnPathResult(null, UsedFallback: false) { Failure = output.Failure }; yield break; }

            _logger.Log(refused, "[YouTurn] Service failed: {Reason} - using simple fallback",
                output.FailureReason ?? "unknown");
            var fallbackPath = SimpleFallback(currentPosition, abHeading, turnLeft, boundary,
                guidance, turn, uTurnSkipRows, headlandDistance, selectedTrack);
            if (fallbackPath.Count <= 10)
            {
                yield return new TurnPathResult(null, UsedFallback: true)
                {
                    OutsideTurnLineBy = output.OutsideTurnLineBy,
                    Failure = output.Failure,
                };
                yield break;
            }
            yield return FallbackResult(fallbackPath, boundary, config, input, turnAreaAsItIs);
            yield break;
        }
    }

    /// <summary>
    /// Tries a fence-safe two-arc S-turn when a passive-steer turn near a hard outer boundary
    /// would otherwise be blocked by Sagitta/Keyhole outward kick into a fence beside the pass.
    /// </summary>
    private TurnPathResult? TryBuildFenceSafeSTurnForHardOuter(
        Position currentPosition,
        double headingRadians,
        bool turnLeft,
        Boundary? boundary,
        List<Vec2>? outerPolygon,
        IReadOnlyList<Vec3>? headlandLine,
        ConfigurationStore config,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double clearanceMargin)
    {
        if (outerPolygon == null || outerPolygon.Count < 3 || headlandLine == null || headlandLine.Count < 3)
            return null;
        if (!config.Connections.ImplementSteerEnabled && !config.Tool.IsPassiveSteerEnabled)
            return null;

        double radius = config.Guidance.UTurnRadius;
        double lateral = Math.Abs(PlannedTurnOffset(config, turn.NextTrackTurnOffset, uTurnSkipRows));
        if (radius <= 0.1 || lateral <= 0.1 || lateral >= 2.0 * radius)
            return null;

        double sinH = Math.Sin(headingRadians);
        double cosH = Math.Cos(headingRadians);
        double tHead = double.PositiveInfinity;
        for (int i = 0; i < headlandLine.Count; i++)
        {
            var a = headlandLine[i];
            var b = headlandLine[(i + 1) % headlandLine.Count];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double denom = sinH * dy - cosH * dx;
            if (Math.Abs(denom) < 1e-9) continue;
            double ox = a.Easting - currentPosition.Easting;
            double oy = a.Northing - currentPosition.Northing;
            double t = (ox * dy - oy * dx) / denom;
            double u = (ox * cosH - oy * sinH) / denom;
            if (t > 0.0 && u >= -1e-6 && u <= 1.0 + 1e-6 && t < tHead)
                tHead = t;
        }
        if (!double.IsFinite(tHead))
            return null;

        List<IReadOnlyList<Vec2>>? innerObstaclePolygons = null;
        if (boundary?.InnerBoundaries is { Count: > 0 } inners)
        {
            foreach (var inner in inners)
            {
                if (!inner.IsDriveThrough && inner.IsValid)
                {
                    innerObstaclePolygons ??= new List<IReadOnlyList<Vec2>>();
                    innerObstaclePolygons.Add(inner.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList());
                }
            }
        }

        var toolGeom = BuildToolGeometry(config);
        bool isTurningRight = !turnLeft;
        double maxStartT = tHead - radius;
        const double MinStartAhead = 2.0;
        const double Step = 0.5;
        const double LegStep = 0.5;
        const double EntryLen = 10.0;
        const double ExitLen = 12.0;

        for (double setback = 0.0; setback <= MaxExtraSetback; setback += Step)
        {
            double tStart = maxStartT - setback;
            if (tStart < MinStartAhead) break;

            var arcStart = new Vec3(
                currentPosition.Easting + sinH * tStart,
                currentPosition.Northing + cosH * tStart,
                headingRadians);
            var arc = SagittaTurnGeometry.BuildFenceSafeSTurn(arcStart, headingRadians, isTurningRight, radius, lateral);
            if (arc.Count < 2) return null;

            double entryDist = Math.Min(EntryLen, tStart);
            int nEntry = Math.Max(1, (int)Math.Round(entryDist / LegStep));
            int nExit = Math.Max(1, (int)Math.Round(ExitLen / LegStep));
            var candidate = new List<Vec3>(nEntry + arc.Count + nExit);
            for (int i = nEntry; i >= 1; i--)
            {
                double d = (entryDist * i) / nEntry;
                candidate.Add(new Vec3(arcStart.Easting - sinH * d, arcStart.Northing - cosH * d, headingRadians));
            }
            candidate.AddRange(arc);
            var arcEnd = arc[^1];
            double exitHeading = headingRadians + Math.PI;
            for (int i = 1; i <= nExit; i++)
            {
                double d = (ExitLen * i) / nExit;
                candidate.Add(new Vec3(arcEnd.Easting - sinH * d, arcEnd.Northing - cosH * d, exitHeading));
            }

            var clearance = ImplementTurnClearance.Evaluate(
                candidate,
                toolGeom,
                config.Vehicle.TrackWidth,
                config.Vehicle.Wheelbase,
                passiveSteerEnabled: true,
                outerPolygon,
                innerObstaclePolygons,
                clearanceMargin);
            if (clearance.IsClear)
            {
                _logger.LogDebug("[YouTurn][HardBoundary] Rescued with fence-safe S-turn (setback {S:F1} m)", setback);
                return new TurnPathResult(candidate, UsedFallback: false) { ArcStart = arcStart };
            }
        }

        return null;
    }

    /// <summary>
    /// The simple fallback, held to the obstacles chosen as U-turn as the generator's path is
    /// (<see cref="ClearsTurnObstacles"/>, with the exit, <see cref="ExitReach"/>): it is laid out
    /// from the tractor and <see cref="LeavesField"/> keeps it out of the obstacles themselves only,
    /// so it could run through an obstacle's turn line beside the pass, swing the implement into a
    /// hard one, or end just before one, where the AutoSteer-off alarm then leaves no room to stop.
    /// No such turn is made; the operator is told ("No room for a U-turn before the obstacle").
    /// As official #613 (Sourcery's review, 16 Nov 2026).
    /// A fallback made is measured as every turn built (<see cref="TurnPathResult.UnworkedAtEnds"/>: from
    /// where it leaves the pass of <paramref name="input"/>, onto the next pass, in the turn area
    /// <paramref name="turnArea"/>), so the snake weighs it as any turn (Sourcery on fork #483). Fork only.
    /// </summary>
    internal TurnPathResult FallbackResult(List<Vec3> fallback, Boundary? boundary, ConfigurationStore config,
        YouTurnCreationInput? input = null, Func<Vec3, int>? turnArea = null)
    {
        if (fallback.Count <= 10) return new TurnPathResult(null, UsedFallback: true);
        if (boundary != null && !ClearsTurnObstacles(fallback, boundary, config, out int crossed, ExitReach,
                promoted: _goAround.CurrentBlocked))
        {
            _logger.LogWarning("[YouTurn] The fallback turn would cross obstacle {I}, or end right before it; no turn.", crossed + 1);
            return new TurnPathResult(null, UsedFallback: true) { AtObstacle = true };
        }
        return new TurnPathResult(fallback, UsedFallback: true)
        {
            UnworkedAtEnds = input == null || turnArea == null ? double.NaN
                : UnworkedAtEnds(fallback, LeavesPassAt(fallback, input.GuidancePoints), input.GuidancePoints, NextPassFor(input), turnArea),
        };
    }

    /// <summary>
    /// The next pass of <paramref name="input"/>, bent round its Go around obstacles as it is steered: the one
    /// the last build made, or made here when the generator stopped before it (a fallback after a turn that
    /// fitted nowhere). Made here, the build's own (<see cref="LastDestinationPass"/>) is left as it was.
    /// </summary>
    private List<Vec3>? NextPassFor(YouTurnCreationInput input)
    {
        if (_bentDestination != null) return _bentDestination;
        var kept = (_straightDestination, _bentDestination, _destinationEnds, _destinationWithRunOn);
        BuildNewOffsetCurveList(input, NextPassDistAway(input));
        var next = _bentDestination;
        (_straightDestination, _bentDestination, _destinationEnds, _destinationWithRunOn) = kept;
        return next;
    }

    /// <summary>
    /// Maps the runtime tool/vehicle config onto the pure <see cref="ToolGeometry"/>
    /// used by the implement swept-path clearance check.
    /// </summary>
    // Real implement width comes from the active sections (ActualToolWidth), not Tool.Width:
    // the latter is a stored fallback (often the 6 m default).
    internal static ToolGeometry BuildToolGeometry(ConfigurationStore config) =>
        RigGeometry.Geometry(config.Vehicle, config.Tool, config.ActualToolWidth);

    /// <summary>
    /// True when the implement swept along <paramref name="path"/> stays clear of a
    /// hard outer boundary by the configured margin — or when there is no hard
    /// boundary (in which case it is always "clear"). <paramref name="intrusion"/>
    /// is how far the worst implement point pushes past the margin (&gt; 0 = violated).
    /// </summary>
    private static bool ImplementClearsHardBoundary(
        IReadOnlyList<Vec3> path, Boundary? boundary, ConfigurationStore config, out double intrusion)
    {
        intrusion = 0.0;
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid
            || !boundary.OuterBoundary.IsHard || path == null || path.Count < 2)
            return true;

        var outerPolygon = boundary.OuterBoundary.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
        var swept = ImplementSweptPath.Compute(path, BuildToolGeometry(config));
        double margin = Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary);
        var clearance = TurnClearance.Evaluate(swept, outerPolygon, TurnClearance.KeepSide.Inside, margin);
        intrusion = clearance.MaxIntrusion;
        return clearance.IsClear;
    }

    /// <summary>
    /// The hard-boundary check for a turn the operator asks for where the tractor is. The implement
    /// keeps the U-turn distance from the fence along the whole turn, as in an automatic turn,
    /// unless it is already nearer than that at the press (the pass along a fence, a pass that
    /// meets the fence at a shallow angle): that distance is gone before the turn starts, so the
    /// turn only has to keep the implement inside the fence, and an implement already across it
    /// no further across. Judged against the full distance, such a turn was refused for where the
    /// implement already stood, also when it turned away from the fence: an 8 m front boom
    /// 1.5 m from the fence on its right could not turn left, and nothing but driving on into the
    /// corner was left. <paramref name="intrusion"/> is how far the worst implement point is
    /// inside the U-turn distance (over the distance itself: across the fence).
    /// <paramref name="keep"/>: the distance kept in place of the U-turn distance (a way back along a pass
    /// done nearer the fence than that, <see cref="HeadlandWayFits"/>); never under 0.
    /// </summary>
    private static bool ManualTurnClearsHardBoundary(
        IReadOnlyList<Vec3> path, Boundary? boundary, ConfigurationStore config, out double intrusion, double? keep = null)
    {
        intrusion = 0.0;
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid
            || !boundary.OuterBoundary.IsHard || path == null || path.Count < 2)
            return true;

        var outerPolygon = boundary.OuterBoundary.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList();
        var swept = ImplementSweptPath.Compute(path, BuildToolGeometry(config));
        double margin = Math.Max(0.0, keep ?? config.Guidance.UTurnDistanceFromBoundary);
        var clearance = TurnClearance.Evaluate(swept, outerPolygon, TurnClearance.KeepSide.Inside, margin);
        intrusion = clearance.MaxIntrusion;
        if (clearance.IsClear) return true;

        return SweepKeepsToFence(swept, outerPolygon, margin);
    }

    /// <summary>
    /// The second half of <see cref="ManualTurnClearsHardBoundary"/>, for an implement that does
    /// not keep <paramref name="margin"/> from the fence along the whole turn. Refused when it has
    /// the distance at the press (the turn would take it). Else each corner is held to its own
    /// place at the press: one inside the fence stays inside it, one across it goes no further
    /// across. Judged by the worst corner alone, a corner 0.5 m across at the press let another
    /// one, inside then, cross by as much during the turn.
    /// </summary>
    internal static bool SweepKeepsToFence(ImplementSweptPathResult swept, IReadOnlyList<Vec2> outerPolygon, double margin)
    {
        var corners = new[] { swept.FrontLeft, swept.FrontRight, swept.RearLeft, swept.RearRight };
        // Where the implement is at the press: the path's first point is the tractor.
        var atPress = new double[corners.Length];
        bool clearAtPress = true;
        for (int i = 0; i < corners.Length; i++)
        {
            if (corners[i].Count == 0) { atPress[i] = double.NegativeInfinity; continue; }
            atPress[i] = TurnClearance.Evaluate(new[] { corners[i][0] }, outerPolygon, TurnClearance.KeepSide.Inside, margin).MaxIntrusion;
            if (atPress[i] > 0.0) clearAtPress = false;
        }
        if (clearAtPress) return false; // it has the distance now and the turn would take it

        // Inside the distance already: up to the fence. Across it already: no further.
        for (int i = 0; i < corners.Length; i++)
        {
            double along = TurnClearance.Evaluate(corners[i], outerPolygon, TurnClearance.KeepSide.Inside, margin).MaxIntrusion;
            if (along > Math.Max(margin, atPress[i] + ManualTurnFenceSlack)) return false;
        }
        return true;
    }

    /// <summary>What an implement already across a hard fence at the press may move in a manual
    /// turn before it counts as going further across (m): the turn's first point is the press itself.</summary>
    private const double ManualTurnFenceSlack = 0.01;

    // ── Input builder ───────────────────────────────────────────────────

    /// <summary>
    /// How far back along <paramref name="pass"/> from <paramref name="end"/> (the end of the pass the
    /// first try found) a turn built leaves the pass (its <see cref="YouTurnCreationOutput.ArcStart"/>),
    /// in metres. Null when the turn has no such point. Fork only.
    /// </summary>
    private static double? ArcBackFromEnd(IReadOnlyList<Vec3> pass, YouTurnCreationOutput output, int end) =>
        output.ArcStart is { } arc ? AlongPassTo(pass, arc.Easting, arc.Northing, end) : null;

    /// <summary>
    /// Metres along <paramref name="pass"/> from the point of it nearest (<paramref name="e"/>,
    /// <paramref name="n"/>), on a stretch between two of its points, to its point
    /// <paramref name="end"/>. Null when <paramref name="end"/> is not a point of the pass. Taken at the
    /// nearest point of the pass itself, it was out by up to half a stretch, 10 m on a curve drawn with
    /// taps 200 m apart (Sourcery on fork #393, 2 Dec 2026). Fork only.
    /// </summary>
    internal static double? AlongPassTo(IReadOnlyList<Vec3> pass, double e, double n, int end)
    {
        if (end < 0 || end >= pass.Count) return null;
        if (pass.Count == 1) return 0.0;
        double best = double.MaxValue, at = 0, from = 0;
        for (int i = 0; i + 1 < pass.Count; i++)
        {
            var a = pass[i];
            var b = pass[i + 1];
            double de = b.Easting - a.Easting, dn = b.Northing - a.Northing;
            double len2 = de * de + dn * dn;
            double t = len2 < 1e-12 ? 0 : Math.Clamp(((e - a.Easting) * de + (n - a.Northing) * dn) / len2, 0, 1);
            double pe = a.Easting + t * de - e, pn = a.Northing + t * dn - n;
            double d = pe * pe + pn * pn;
            double len = Math.Sqrt(len2);
            if (d < best) { best = d; at = from + t * len; }
            from += len;
        }
        double toEnd = 0;
        for (int i = 0; i < end; i++) toEnd += Distance(pass[i], pass[i + 1]);
        return Math.Abs(at - toEnd);
    }

    /// <summary>
    /// How much further back than the first try, past the setback, a try with the turn lines moved
    /// in may leave the pass: the arc and its lead-in (two radii) and a step of the obstacle setback.
    /// More is a turn walked back along the pass until it fits, not the turn at this end. Fork only.
    /// </summary>
    private static double SlidAllowance(double turnRadius) => 2.0 * Math.Max(0.0, turnRadius) + 4.0;

    private YouTurnCreationInput? BuildCreationInput(
        Position currentPosition,
        Models.Track.Track track,
        double headingRadians,
        double abHeading,
        bool turnLeft,
        Boundary? boundary,
        IReadOnlyList<Vec3> headlandLine,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandCalculatedWidth,
        out List<TurnObstacle> obstacles,
        double extraInwardSetback = 0.0,
        FrontToolPlan plan = default,
        PassSeatWall.Wall? wall = null,
        int turnedAt = -1)
    {
        obstacles = EmptyObstacles;
        if (boundary?.OuterBoundary == null || !boundary.OuterBoundary.IsValid)
        {
            _logger.LogDebug("[YouTurn] No valid outer boundary available");
            return null;
        }

        var config = _configStore;
        double toolWidth = config.ActualToolWidth;
        double totalHeadlandWidth = headlandCalculatedWidth;

        var outerPoints = boundary.OuterBoundary.Points
            .Select(p => new Vec2(p.Easting, p.Northing))
            .ToList();

        // Turn boundary controls where the outermost point of the turn can reach.
        //  > 0: turn stays that far inside the field
        //  = 0: turn may touch the outer boundary
        //  < 0: turn may extend past the outer boundary
        // Base setback, plus any extra the clearance loop asked for to pull the
        // turn further inside a hard boundary. Seated back along the pass (wall), the turn lines stay
        // where they are and the turn area ends at the wall, the extra setback before the pass's end.
        double distanceFromBoundary = config.Guidance.UTurnDistanceFromBoundary + (wall == null ? extraInwardSetback : 0.0);
        List<Vec2>? turnBoundaryVec2;
        if (distanceFromBoundary > 0.1)
            turnBoundaryVec2 = _polygonOffsetService.CreateInwardOffset(outerPoints, distanceFromBoundary);
        else if (distanceFromBoundary < -0.1)
            turnBoundaryVec2 = _polygonOffsetService.CreateOutwardOffset(outerPoints, -distanceFromBoundary);
        else
            turnBoundaryVec2 = outerPoints;

        if (turnBoundaryVec2 == null || turnBoundaryVec2.Count < 3)
        {
            _logger.LogDebug("[YouTurn] Offset failed, using outer boundary directly");
            turnBoundaryVec2 = outerPoints;
        }
        if (wall is { } cutAt)
        {
            var cut = PassSeatWall.Cut(turnBoundaryVec2, cutAt);
            if (cut == null)
            {
                _logger.LogDebug("[YouTurn] The pass is not inside the turn line {S:F1} m before its end; no turn seated there", extraInwardSetback);
                return null;
            }
            turnBoundaryVec2 = cut;
        }
        var turnBoundaryVec3 = _polygonOffsetService.CalculatePointHeadings(turnBoundaryVec2);
        if (wall is { } along) PassSeatWall.HeadingsAlongWall(turnBoundaryVec3, along);

        var headlandBoundaryVec2 = _polygonOffsetService.CreateInwardOffset(outerPoints, totalHeadlandWidth);
        if (headlandBoundaryVec2 == null || headlandBoundaryVec2.Count < 3)
        {
            _logger.LogDebug("[YouTurn] Failed to create headland boundary");
            return null;
        }
        var headlandBoundaryVec3 = _polygonOffsetService.CalculatePointHeadings(headlandBoundaryVec2);

        var boundaryTurnLines = new List<BoundaryTurnLine>
        {
            new BoundaryTurnLine { Points = turnBoundaryVec3, BoundaryIndex = 0 }
        };
        // The current pass as the pipeline steers it: offset, then bent round the Go around
        // obstacles it runs into. The ones it has no room to go round get a U-turn before them
        // on this pass (promoted), with the obstacles chosen as U-turn.
        List<Vec3> basePoints = track.Points.Count > 2
            ? new List<Vec3>(track.Points)
            : DensifyAbLine(AbLineAcrossField(track.Points, outerPoints));

        double widthMinusOverlap = toolWidth - config.Tool.Overlap;
        double offsetDistance = Models.Track.PassGeometry.Offset(track, guidance.HowManyPathsAway, widthMinusOverlap, guidance.NudgeOffset,
            Models.Track.PassGeometry.ToolShift(config.Tool.Offset, guidance.IsHeadingSameWay));
        // The pass as the shared routine builds it (CurveProcessing.CurvePass / ExtendPass), with
        // the U-turn's own geometry: no turn-radius limit, the loop not joined at its seam.
        var pass = CurveProcessing.CurvePass(basePoints, offsetDistance);
        if (pass.Points.Count < 2)
        {
            // No pass here: the offset removed all of it (#694); nothing to turn from.
            _logger.LogDebug("[YouTurn] Pass {Path} has no line (curve too tight)", guidance.HowManyPathsAway);
            return null;
        }
        List<Vec3> offsetCurve = pass.Points;
        var bend = _goAround.For(track, offsetDistance, offsetCurve, boundary);
        if (bend != null && bend.GoneRound.Count > 0) offsetCurve = bend.Points;
        IReadOnlyList<int> promoted = bend?.Blocked ?? Array.Empty<int>();

        // The obstacles a U-turn is made at, turn lines 1..n after the outer one. The extra setback
        // the clearance loop asks for moves them out from the obstacle the same way, but for one whose
        // line moved out takes in the tractor: an obstacle beside the pass. Its line moved out over
        // the pass, it was met first and named as the obstacle the turn is made at, the obstacle the
        // pass runs into was held to its whole turn area (a turn laid along its line is let off by the
        // arc's tolerance), and the turn was seated back 4 m more on every try, each moving that line
        // out again: made 40 m back for a bend that asked 12 m, or refused as starting behind the
        // tractor (Quinta Torta, the obstacle test field, the farm job harness, 29 Nov 2026). The
        // obstacle the turn is made at (`turnedAt`, the first try's) always moves. Fork only.
        double grownBy = distanceFromBoundary - config.Guidance.UTurnDistanceFromBoundary;
        obstacles = TurnObstacles(boundary, config.Guidance.UTurnDistanceFromBoundary, promoted, HardReach(config), grownBy);
        if (grownBy > 0)
        {
            var besideThePass = obstacles
                .Where(o => o.InnerIndex != turnedAt && o.Area.Contains(currentPosition.Easting, currentPosition.Northing))
                .Select(o => o.InnerIndex).ToList();
            if (besideThePass.Count > 0)
                obstacles = TurnObstacles(boundary, config.Guidance.UTurnDistanceFromBoundary, promoted, HardReach(config), grownBy, besideThePass);
        }
        foreach (var o in obstacles)
            boundaryTurnLines.Add(new BoundaryTurnLine { Points = o.TurnLine, BoundaryIndex = o.InnerIndex + 1 });

        double headlandWidthForTurn = Math.Max(totalHeadlandWidth - toolWidth, toolWidth);

        // Asked for every candidate path point: the turn line's strip index, built once per plan.
        var turnArea = PolygonSlabIndex.Build(turnBoundaryVec3);
        Func<Vec3, int> isPointInsideTurnArea = TurnAreaTest(turnArea, obstacles);

        // A turn keeps out of the room round every Go around obstacle too (ClearsTurnObstacles
        // holds the path to it), so the generator seats its arcs and slides them to the turn
        // line by that test as well: at a U-turn obstacle just past a tree the pass goes round,
        // the arc then stops before the tree, where it was seated inside the bend and slid along
        // the bend's heading, away from the pass.
        var keepOut = boundary != null ? RoundObstacles(boundary, GoAroundRoom(config)) : EmptyRound;
        Func<Vec3, bool>? blockedForTurn = keepOut.Count == 0 ? null : p =>
        {
            if (isPointInsideTurnArea(p) != 0) return true;
            foreach (var r in keepOut)
                if (r.Clear.Contains(p.Easting, p.Northing)) return true;
            return false;
        };

        // The strip a pass may be driven across with the sections off instead of turned at
        // (GuidanceConfig.UTurnCrossGap): inside the field, outside the headland line and outside
        // every obstacle that is not driven through. Built once per plan, asked per sample.
        var headlandArea = PolygonSlabIndex.Build(headlandLine);
        var stripObstacles = boundary.InnerBoundaries.Where(b => b.IsValid && !b.IsDriveThrough).ToList();
        var outerBoundary = boundary.OuterBoundary;
        Func<Vec3, bool> isPointInHeadlandStrip = point =>
            outerBoundary.IsPointInside(point.Easting, point.Northing)
            && !(headlandArea?.Contains(point.Easting, point.Northing) ?? false)
            && stripObstacles.All(b => !b.IsPointInside(point.Easting, point.Northing));

        var pivotPosition = new Vec3(currentPosition.Easting, currentPosition.Northing, headingRadians);
        // What the turn is planned for: the pivot, or the front implement's centre ahead of it
        // (FrontToolPlan). The end of the pass is found from the pivot either way, as the state
        // machine finds it.
        var planPosition = plan.On ? RigGeometry.AlongTractor(pivotPosition, headingRadians, plan.Reach) : pivotPosition;

        // ONE turn generator. "An AB line is just a curve with 2 points": a 2-point AB
        // line is densified into a straight poly-curve so it flows through the SAME
        // curve-aware generator as recorded curves — there is no separate analytic AB path.
        //
        // CRITICAL: offset FIRST, then extend the OFFSET RESULT. The in-field portion of the
        // U-turn's current pass must be byte-for-byte identical to the guidance line the
        // tractor steers to (GpsPipelineService offsets the NON-extended track), so the
        // track→turn handoff has zero lateral step. Extending the base BEFORE offsetting
        // shifts the in-field offset points by up to ~1 m (different point set → different
        // pruning/spacing) — that step is what made the tractor "get lost" entering the turn.
        // The tangent extension is added on TOP only so FindCurveTurnPoint can see the curve
        // cross the boundary (a bare offset curve stops at the field edge → generator fails →
        // straight fallback). The offset pass (bent round its Go around obstacles) is built
        // above, before the turn lines; it runs on only past the ends the offset kept (#694).
        List<Vec3> currentCurvePoints = CurveProcessing.ExtendPassForTurn((offsetCurve, pass.PercentRemoved, pass.StartKept, pass.EndKept, pass.StartIsEnd, pass.EndIsEnd));

        int currentLocationIndex = PassEnds.NearestIndex(currentCurvePoints, pivotPosition.Easting, pivotPosition.Northing);
        // The end of the pass, found the one way (PassEnds): the turn builder starts its arc from
        // this point, and the state machine measured its distance to the turn to the same end.
        // A stretch outside the turn line that stays inside the fence is driven through, but never
        // one into the turn area of a U-turn obstacle (in the field or in the headland): a point
        // there is an end, as at the fence, and the turn is made before the obstacle, as the gap
        // crossing (GapCrossingEnd) never crosses one. Fork only (the obstacles' turn lines are).
        var obstacleAreas = obstacles;
        Func<Vec3, bool> isPointDrivenThrough = p => !obstacleAreas.Exists(o => o.Area.Contains(p.Easting, p.Northing))
            && boundary.OuterBoundary.IsPointInside(p.Easting, p.Northing);
        // Beside a hard fence the stretch is driven through only where the rig fits (the implement's
        // ends and the wheels inside the fence), as the state machine finds the same end. This pass
        // is the tractor's line, walked the way it is driven; the next pass is walked from abreast
        // of the tractor towards this end, against the way it will be driven, so its sides change
        // places.
        var rig = PassEnds.RigSides(config, onToolLine: false);
        var rigFits = PassEnds.RigFits(boundary.OuterBoundary, rig);
        var passEnd = PassEnds.Find(currentCurvePoints, currentLocationIndex, guidance.IsHeadingSameWay,
            p => isPointInsideTurnArea(p) == 0, turnBoundaryVec3,
            isPointDrivenThrough,
            m => _logger.LogDebug("[YouTurn] Pass {Path}: {What}", guidance.HowManyPathsAway, m), rigFits);
        if (passEnd is { } end)
            _logger.LogDebug("[YouTurn] End of pass {Path} ahead at ({E:F1},{N:F1}), point {Idx} of {Count}",
                guidance.HowManyPathsAway, end.Crossing.Easting, end.Crossing.Northing, end.OutsideIndex, currentCurvePoints.Count);
        else
            _logger.LogDebug("[YouTurn] Pass {Path} does not leave the turn area ahead of the tractor", guidance.HowManyPathsAway);

        var input = new YouTurnCreationInput
        {
            TurnType = MapTurnStyle(config.Guidance.UTurnStyle),
            IsTurnLeft = turnLeft,
            // Always the unified curve generator (AB lines are densified 2-point curves).
            GuidanceType = GuidanceLineType.Curve,
            BoundaryTurnLines = boundaryTurnLines,
            IsPointInsideTurnArea = isPointInsideTurnArea,
            IsPointBlockedForTurn = blockedForTurn,
            // Fork Extras › The U-turn tab's extras, off: turned at the first crossing, as official.
            MaxGapCrossing = config.ForkExtras.IsOn(ForkExtra.UTurnExtras) ? config.Guidance.UTurnCrossGap : 0,
            IsPointInHeadlandStrip = isPointInHeadlandStrip,
            IsPointDrivenThrough = isPointDrivenThrough,
            RigFitsBetween = PassEnds.RigFits(boundary.OuterBoundary, rig.Mirrored),

            // The single generator walks these points (the current offset pass).
            GuidancePoints = currentCurvePoints,
            CurrentLocationIndex = currentLocationIndex,
            // Where the pass leaves the turn area ahead: the end the turn is made at. A try with
            // the turn lines moved in gets the first try's end instead (CreateTurnPath).
            TurnLineEndIndex = passEnd?.OutsideIndex,
            // Non-extended base; the destination (exit) curve is offset+extended from this in
            // BuildNewOffsetCurveList so its in-field portion matches the next guidance line,
            // bent round the Go around obstacles as that line is.
            ReferenceCurvePoints = basePoints,
            BendPass = (distAway, pass) => _goAround.Bent(track, distAway, pass, boundary),
            StraightGuidancePoints = ReferenceEquals(offsetCurve, pass.Points) ? null
                : CurveProcessing.ExtendPassForTurn((pass.Points, pass.PercentRemoved, pass.StartKept, pass.EndKept, pass.StartIsEnd, pass.EndIsEnd)),

            // Diagnostics; the curve generator anchors on GuidancePoints, not these.
            ABHeading = passEnd?.Heading ?? abHeading,
            ABReferencePoint = passEnd?.Crossing ?? new Vec2(pivotPosition.Easting, pivotPosition.Northing),
            IsHeadingSameWay = guidance.IsHeadingSameWay,

            PivotPosition = planPosition,
            ToolWidth = toolWidth,
            ToolOverlap = config.Tool.Overlap,
            ToolOffset = config.Tool.Offset,
            TurnRadius = plan.On ? plan.Radius : config.Guidance.UTurnRadius,

            // Matches the cyan next-track line exactly.
            TurnOffset = turn.NextTrackTurnOffset,
            RowSkipsWidth = uTurnSkipRows,
            TurnStartOffset = 0,
            HowManyPathsAway = guidance.HowManyPathsAway,
            // Carry the nudge so the destination offset curve (exit leg) lands on the
            // nudged next pass, matching the current pass built above (and AgOpen, whose
            // BuildNewOffsetList distAway includes track.nudgeDistance).
            NudgeDistance = guidance.NudgeOffset,
            PassEdgeOffset = Models.Track.PassGeometry.EdgeOffset(track, toolWidth - config.Tool.Overlap),
            TrackMode = 0,

            MakeUTurnCounter = turn.YouTurnCounter + 10,

            LegLength = config.Guidance.UTurnExtension,
            MinExitLegLength = plan.On ? plan.MinExitLeg : 0,
            YouTurnLegExtensionMultiplier = 2.5,
            HeadlandWidth = headlandWidthForTurn,
        };

        _logger.LogDebug("[YouTurn] Input built: toolWidth={W:F1}m, totalHeadland={TH:F1}m, headlandWidthForTurn={HWT:F1}m, turnBoundaryPts={TB}, headlandPts={HP}",
            toolWidth, totalHeadlandWidth, headlandWidthForTurn, turnBoundaryVec3.Count, headlandBoundaryVec3.Count);

        return input;
    }

    /// <summary>
    /// Densifies a 2-point AB line into an evenly-spaced poly-curve (heading = A→B) so it
    /// can flow through the unified curve turn generator. Without dense points,
    /// FindCurveTurnPoint (which tests boundary crossing per point) could step over the
    /// turn boundary in one long segment.
    /// </summary>
    /// <summary>
    /// An AB line's A and B moved out along the line to past the whole field: the line is
    /// endless (guidance steers to it anywhere), but its two points can sit anywhere in the
    /// field. An A+ or Lat/Lon line has B 100 m from A, and the turn generator follows the
    /// densified points plus 200 m of extension, so in a field longer than that the pass never
    /// reached the turn line at the far end: no turn could be built there, and after #698 not
    /// even the fallback (the olive grove in the field job harness: every turn at its south end).
    /// The line itself is unchanged: same heading, same points on it.
    /// </summary>
    internal static IReadOnlyList<Vec3> AbLineAcrossField<T>(IReadOnlyList<Vec3> ab, IReadOnlyList<T> outer) where T : IPlanarPoint
    {
        if (ab.Count != 2 || outer.Count < 3) return ab;
        var a = ab[0];
        var b = ab[1];
        double dE = b.Easting - a.Easting, dN = b.Northing - a.Northing;
        double len = Math.Sqrt(dE * dE + dN * dN);
        if (len < 0.01) return ab;
        double uE = dE / len, uN = dN / len;
        // The field's extent along the line, from A.
        double tMin = 0, tMax = len;
        foreach (var p in outer)
        {
            double t = (p.Easting - a.Easting) * uE + (p.Northing - a.Northing) * uN;
            if (t < tMin) tMin = t;
            if (t > tMax) tMax = t;
        }
        const double Margin = 10.0;
        tMin -= Margin;
        tMax += Margin;
        return new List<Vec3>
        {
            new(a.Easting + uE * tMin, a.Northing + uN * tMin, a.Heading),
            new(a.Easting + uE * tMax, a.Northing + uN * tMax, b.Heading),
        };
    }

    private static List<Vec3> DensifyAbLine(IReadOnlyList<Vec3> ab)
    {
        var a = ab[0];
        var b = ab[1];
        double dE = b.Easting - a.Easting;
        double dN = b.Northing - a.Northing;
        double len = Math.Sqrt(dE * dE + dN * dN);
        if (len < 0.01)
            return new List<Vec3> { a, b };

        double head = Math.Atan2(dE, dN);
        if (head < 0) head += Math.PI * 2;

        int n = Math.Max(2, (int)(len / 2.0)); // ~2 m spacing
        var pts = new List<Vec3>(n + 1);
        for (int i = 0; i <= n; i++)
        {
            double t = (double)i / n;
            pts.Add(new Vec3(a.Easting + dE * t, a.Northing + dN * t, head));
        }
        return pts;
    }

    // ── The pass and its end ─────────────────────────────────────────────

    /// <summary>
    /// The pass the turn is planned on, as the turn generator walks it: the track (an AB line
    /// first run across the whole field, <see cref="AbLineAcrossField{T}"/>, and densified: "an AB
    /// line is just a curve with 2 points") offset by <paramref name="offsetDistance"/> and then
    /// extended past its ends (<see cref="CurveProcessing.ExtendPassForTurn"/>). Offset first, then
    /// extend the offset result: the in-field part must be the guidance line the tractor steers to
    /// (the pipeline offsets the non-extended track), so the track→turn handoff has no lateral
    /// step; the extension is on top, so the pass is seen to cross the turn line. The U-turn's own
    /// geometry: no turn-radius limit, a loop not joined at its seam. The base points (not
    /// extended) come back too: the exit pass is offset and extended from them. The pass has no
    /// points when the offset removed all of it (#694).
    /// </summary>
    internal static (List<Vec3> Base, List<Vec3> Pass) PassForTurn<T>(Models.Track.Track track, IReadOnlyList<T> outer, double offsetDistance)
        where T : IPlanarPoint
    {
        List<Vec3> basePoints = track.Points.Count > 2
            ? new List<Vec3>(track.Points)
            : DensifyAbLine(AbLineAcrossField(track.Points, outer));
        var offsetCurve = CurveProcessing.CurvePass(basePoints, offsetDistance);
        if (offsetCurve.Points.Count < 2) return (basePoints, new List<Vec3>());
        return (basePoints, CurveProcessing.ExtendPassForTurn(offsetCurve));
    }

    /// <summary>
    /// The end of the track's pass <paramref name="offsetDistance"/> over, ahead of
    /// <paramref name="vehiclePos"/> (<see cref="PassEnds.Find"/> on <see cref="PassForTurn{T}"/>,
    /// the pass run across the turn line's extent). Null past the last crossing.
    /// </summary>
    internal static PassEnd? PassEndAhead(Models.Track.Track track, Vec3 vehiclePos, IReadOnlyList<Vec3> turnLine,
        bool headingSameWay, double offsetDistance = 0, IReadOnlyList<Vec3>? fence = null)
    {
        if (turnLine.Count < 3 || track.Points.Count < 2) return null;
        var (_, pass) = PassForTurn(track, fence ?? turnLine, offsetDistance);
        if (pass.Count < 2) return null;
        int near = PassEnds.NearestIndex(pass, vehiclePos.Easting, vehiclePos.Northing);
        return PassEnds.Find(pass, near, headingSameWay, p => GeometryMath.IsPointInPolygon(turnLine, p.Easting, p.Northing), turnLine,
            fence == null ? null : p => GeometryMath.IsPointInPolygon(fence, p.Easting, p.Northing));
    }

    // ── Simple geometric fallback ───────────────────────────────────────

    /// <summary>
    /// The fallback builds the whole turn from one anchor point. Using the tractor's raw
    /// position carried its cross-track error into the path — a turn created right after
    /// engaging, before the tractor had converged, came out shifted by that error (#174:
    /// 2 m). Move the anchor sideways onto the pass being followed (the offset
    /// <c>PassGeometry.Offset</c>, positive right of the AB heading, as
    /// guidance uses). AB lines only: the fallback's geometry is straight along abHeading.
    /// </summary>
    internal Position OntoPassLine(Position pos, Models.Track.Track? track, double abHeading, GuidanceWorkingState guidance)
    {
        if (track == null || track.Points.Count != 2) return pos;
        var a = track.Points[0];
        double width = _configStore.ActualToolWidth - _configStore.Tool.Overlap;
        double passOffset = Models.Track.PassGeometry.Offset(track, guidance.HowManyPathsAway, width, guidance.NudgeOffset,
            Models.Track.PassGeometry.ToolShift(_configStore.Tool.Offset, guidance.IsHeadingSameWay));
        double rightE = Math.Cos(abHeading), rightN = -Math.Sin(abHeading);
        double perp = (pos.Easting - a.Easting) * rightE + (pos.Northing - a.Northing) * rightN;
        double shift = passOffset - perp;
        return pos with { Easting = pos.Easting + shift * rightE, Northing = pos.Northing + shift * rightN };
    }

    /// <summary>
    /// Straight-in, semicircle, straight-out U-turn. Used when the primary Dubins-based creation
    /// returns a spiral or fails entirely.
    /// </summary>
    internal List<Vec3> SimpleFallback(
        Position currentPosition,
        double abHeading,
        bool turnLeft,
        Boundary? boundary,
        GuidanceWorkingState guidance,
        YouTurnWorkingState turn,
        int uTurnSkipRows,
        double headlandDistance,
        Models.Track.Track? selectedTrack = null)
    {
        var path = new List<Vec3>();
        var config = _configStore;

        currentPosition = OntoPassLine(currentPosition, selectedTrack, abHeading, guidance);

        const double pointSpacing = 0.5;
        // Signed in the turn direction: negative, the arc goes round the other way.
        double turnOffset = Math.Abs(turn.NextTrackTurnOffset);
        if (turn.NextTrackTurnOffset < 0) turnLeft = !turnLeft;

        if (turnOffset < 0.1)
        {
            double trackWidth = config.ActualToolWidth - config.Tool.Overlap;
            turnOffset = trackWidth * (uTurnSkipRows + 1);
            _logger.LogDebug("[YouTurn] Using fallback turnOffset calculation: {Off:F2}m", turnOffset);
        }

        double turnRadius = config.Guidance.UTurnRadius;
        double geometricMinRadius = turnOffset / 2.0;
        if (turnRadius < geometricMinRadius) turnRadius = geometricMinRadius;
        const double minTurnRadius = 4.0;
        if (turnRadius < minTurnRadius) turnRadius = minTurnRadius;

        double travelHeading = abHeading;
        if (!guidance.IsHeadingSameWay)
        {
            travelHeading += Math.PI;
            if (travelHeading >= Math.PI * 2) travelHeading -= Math.PI * 2;
        }

        double exitHeading = travelHeading + Math.PI;
        if (exitHeading >= Math.PI * 2) exitHeading -= Math.PI * 2;

        double perpAngle = turnLeft ? (travelHeading - Math.PI / 2) : (travelHeading + Math.PI / 2);

        double distToHeadland = turn.DistanceToHeadland;
        double headlandBoundaryEasting = currentPosition.Easting + Math.Sin(travelHeading) * distToHeadland;
        double headlandBoundaryNorthing = currentPosition.Northing + Math.Cos(travelHeading) * distToHeadland;

        double distanceFromBoundary = config.Guidance.UTurnDistanceFromBoundary;

        // #289 F4: Compute the actual distance from the headland crossing to the outer
        // boundary along the travel heading, instead of assuming headlandDistance (the
        // scalar headland-zone width). On non-rectangular fields the available forward
        // room varies along the headland — near a corner it's tighter than the zone
        // width, along a long straight edge it's closer to the zone width. The previous
        // formula `headlandLegLength = headlandDistance - turnRadius - distanceFromBoundary`
        // produced a tight arc when used as a fallback for a turn that the Dubins service
        // would have placed deeper. Using the actual ray distance makes the fallback's
        // apex placement match the service's intent regardless of field shape.
        double rayToOuter = double.MaxValue;
        if (boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid)
        {
            rayToOuter = RaycastDistanceToPolygon(
                headlandBoundaryEasting, headlandBoundaryNorthing,
                travelHeading, boundary.OuterBoundary.Points);
        }
        double availableHeadlandSpan = rayToOuter < double.MaxValue
            ? rayToOuter
            : headlandDistance; // fallback to legacy scalar when raycast fails

        double headlandLegLength = availableHeadlandSpan - turnRadius - distanceFromBoundary;
        if (headlandLegLength < 0) headlandLegLength = 0;
        double fieldLegLength = config.Guidance.UTurnExtension;

        _logger.LogDebug("[YouTurn] Simple path: turnOffset={Off:F1}m, turnRadius={Rad:F1}m", turnOffset, turnRadius);
        _logger.LogDebug("[YouTurn] headlandDist(scalar)={HD:F1}m rayToOuter={RO:F1}m, headlandLegLength={HLL:F1}m",
            headlandDistance, rayToOuter, headlandLegLength);

        // The whole arc and the leg back from it are checked against the fence, not only the
        // ray ahead and the exit end: on a slanted boundary the arc's far side crossed it (the
        // tractor 12 m out of a field with a 21 m cultivator, 11 m with an 8 m sprayer). The
        // arc is seated further back along the pass until the path keeps the set distance from
        // the fence: back from where the ray put it (143 m past the headland crossing along an
        // edge the ray ran beside), to the crossing, and up to 30 m into the field past it when
        // the headland has no room at all; further in there is no turn. The exit leg's end is
        // part of the check (it used to be the only point checked, where the ray put it). An
        // arc seated to start behind the tractor is no turn either: the tractor would join it
        // mid-way and cut across.
        var outerPolygon = boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid
            ? boundary.OuterBoundary.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList()
            : null;
        const double SetbackStep = 0.5;
        const double MaxIntoField = 30.0;
        const double MinLeg = 2.0;
        const double MinArcAhead = 2.0;
        double maxSetback = Math.Min(headlandLegLength + MaxIntoField, distToHeadland + headlandLegLength - MinArcAhead);
        // Seated back only on a straight pass. The path runs straight from the tractor along the
        // pass's heading where the tractor is; on a curve that line leaves the pass the further
        // ahead the turn is. Seated to fit while the tractor was still far off (190 m on a
        // boundary curve's inner pass once U-turns turn at the turn line, official #816), the
        // turn was never joined: the tractor passed beside its start and the turn was made "from
        // here", onto a pass whose line had already ended. On a curve the fallback is the
        // official one: built where the ray puts it, used only if it stays in the field (below),
        // and built again as the tractor comes closer.
        bool seatBack = selectedTrack == null || selectedTrack.Points.Count <= 2;
        double setback = 0;
        while (true)
        {
            path.Clear();
            int arcFrom = BuildSimplePath(path, setback);
            // Smoothed before it is checked, so the path checked is the path driven: smoothing
            // pulls the arc in towards its centre (0.2 m at the default 14 passes on an 8 m
            // radius, 0.4 m on a 4 m one, more with more passes), which is nearer a fence that
            // lies inside the bend (the tip of a bay between the two passes). It moves no point
            // along the list, so the arc still starts at arcFrom.
            TurnPathSmoothing.Smooth(path, config.Guidance.UTurnSmoothing);
            if (outerPolygon == null || !seatBack) break;

            var clearance = TurnClearance.Evaluate(path.Skip(arcFrom), outerPolygon, TurnClearance.KeepSide.Inside, distanceFromBoundary);
            if (clearance.IsClear)
            {
                if (setback > 0)
                    _logger.LogDebug("[YouTurn] Simple path seated {S:F1}m further back to keep {M:F1}m from the boundary", setback, distanceFromBoundary);
                break;
            }
            double next = setback + Math.Max(SetbackStep, clearance.MaxIntrusion);
            // The last step stops at the limit itself: a turn that fits only with its arc seated
            // within that step of the limit was refused untried.
            if (next > maxSetback && setback < maxSetback - 1e-9) next = maxSetback;
            if (next > maxSetback)
            {
                _logger.LogWarning("[YouTurn] No simple turn seated up to {S:F0}m back (up to {F:F0}m into the field, starting ahead of the tractor) keeps the tractor {M:F1}m inside the boundary (intrusion {I:F1}m); no turn",
                    maxSetback, MaxIntoField, distanceFromBoundary, clearance.MaxIntrusion);
                path.Clear();
                return path;
            }
            setback = next;
        }

        _logger.LogDebug("[YouTurn] Simple fallback path has {Count} points", path.Count);

        // A last check, after the seating above (which keeps clear of the outer boundary only):
        // no point outside the field or in an obstacle a turn may not drive through (#692).
        // AgOpenGPS has no fallback; it makes no turn and sounds the failure.
        if (LeavesField(path, boundary))
        {
            _logger.LogDebug("[YouTurn] Simple fallback leaves the field - not creating U-turn");
            path.Clear();
        }

        return path;

        // The path with its arc seated `back` m before where the ray put it: the entry leg, the
        // arc, the connector back to the exit leg's start, the exit leg. Seated back past the
        // entry start, the legs keep MinLeg m of straight. Returns the index of the first arc point.
        int BuildSimplePath(List<Vec3> into, double back)
        {
            double legLength = headlandLegLength - back;   // negative: the arc before the headland crossing
            double arcStartE = headlandBoundaryEasting + Math.Sin(travelHeading) * legLength;
            double arcStartN = headlandBoundaryNorthing + Math.Cos(travelHeading) * legLength;
            double totalEntryLength = Math.Max(fieldLegLength + legLength, MinLeg);
            double startE = arcStartE - Math.Sin(travelHeading) * totalEntryLength;
            double startN = arcStartN - Math.Cos(travelHeading) * totalEntryLength;
            int totalEntryPoints = (int)(totalEntryLength / pointSpacing);

            for (int i = 0; i <= totalEntryPoints; i++)
            {
                double dist = i * pointSpacing;
                into.Add(new Vec3
                {
                    Easting = startE + Math.Sin(travelHeading) * dist,
                    Northing = startN + Math.Cos(travelHeading) * dist,
                    Heading = travelHeading,
                });
            }
            int arcIndex = into.Count;

            double arcCenterE = arcStartE + Math.Sin(perpAngle) * turnRadius;
            double arcCenterN = arcStartN + Math.Cos(perpAngle) * turnRadius;

            int arcPoints = Math.Max((int)(Math.PI * turnRadius / pointSpacing), 20);
            double startAngle = Math.Atan2(arcStartE - arcCenterE, arcStartN - arcCenterN);

            for (int i = 1; i <= arcPoints; i++)
            {
                double t = (double)i / arcPoints;
                double sweepAngle = turnLeft ? (-Math.PI * t) : (Math.PI * t);
                double currentAngle = startAngle + sweepAngle;

                double tangentHeading = currentAngle + (turnLeft ? -Math.PI / 2 : Math.PI / 2);
                if (tangentHeading < 0) tangentHeading += Math.PI * 2;
                if (tangentHeading >= Math.PI * 2) tangentHeading -= Math.PI * 2;

                into.Add(new Vec3
                {
                    Easting = arcCenterE + Math.Sin(currentAngle) * turnRadius,
                    Northing = arcCenterN + Math.Cos(currentAngle) * turnRadius,
                    Heading = tangentHeading,
                });
            }

            // Connect the arc exit to the start of the outbound straight leg, then build the leg itself.
            var lastArcPoint = into[into.Count - 1];
            double actualArcEndE = lastArcPoint.Easting;
            double actualArcEndN = lastArcPoint.Northing;

            double exitStartE = arcStartE + Math.Sin(perpAngle) * turnOffset;
            double exitStartN = arcStartN + Math.Cos(perpAngle) * turnOffset;

            double arcToExitDist = Math.Sqrt(
                (exitStartE - actualArcEndE) * (exitStartE - actualArcEndE) +
                (exitStartN - actualArcEndN) * (exitStartN - actualArcEndN));
            if (arcToExitDist > pointSpacing)
            {
                int connectPoints = (int)(arcToExitDist / pointSpacing);
                for (int i = 1; i <= connectPoints; i++)
                {
                    double t = (double)i / (connectPoints + 1);
                    into.Add(new Vec3
                    {
                        Easting = actualArcEndE + (exitStartE - actualArcEndE) * t,
                        Northing = actualArcEndN + (exitStartN - actualArcEndN) * t,
                        Heading = exitHeading,
                    });
                }
            }

            int totalExitPoints = (int)(totalEntryLength / pointSpacing);
            for (int i = 1; i <= totalExitPoints; i++)
            {
                double dist = i * pointSpacing;
                into.Add(new Vec3
                {
                    Easting = exitStartE + Math.Sin(exitHeading) * dist,
                    Northing = exitStartN + Math.Cos(exitHeading) * dist,
                    Heading = exitHeading,
                });
            }
            return arcIndex;
        }
    }

    /// <summary>
    /// True when a point of <paramref name="path"/> is outside the outer boundary or inside an
    /// inner boundary a turn may not drive through.
    /// </summary>
    internal static bool LeavesField(IReadOnlyList<Vec3> path, Boundary? boundary)
    {
        var outer = boundary?.OuterBoundary;
        if (outer == null || !outer.IsValid) return false;
        foreach (var p in path)
        {
            if (!outer.IsPointInside(p.Easting, p.Northing)) return true;
            foreach (var inner in boundary!.InnerBoundaries)
                if (!inner.IsDriveThrough && inner.IsValid && inner.IsPointInside(p.Easting, p.Northing)) return true;
        }
        return false;
    }

    /// <summary>
    /// Build an immediate U-turn path from the tractor's current position to the target
    /// pass — no headland traversal, no boundary-anchored entry/exit legs (#260). Like
    /// AgOpenGPS <c>BuildManualYouTurn</c>: a Dubins path at the configured
    /// <c>Guidance.UTurnRadius</c> from a start 4 m ahead of the tractor along the track to
    /// the point abreast of it on the target pass, heading reversed. With a radius larger
    /// than half the pass offset that is an omega (bulb) turn; smaller, an arc-straight-arc.
    ///
    /// The radius used to be fixed at offset / 2 so a plain semicircle landed on the next
    /// pass, ignoring the configured radius. With a 6 m tool that is a 3 m radius, which no
    /// tractor can drive: it fell more than 4 m outside the arc and the turn was abandoned
    /// halfway, heading square to the next pass (#156).
    /// </summary>
    public List<Vec3> CreateManualArcPath(
        Position currentPosition,
        double abHeading,
        bool turnLeft,
        Boundary? boundary,
        GuidanceWorkingState guidance,
        int uTurnSkipRows,
        Models.Track.Track? targetPass = null,
        bool startedByTheApp = false) =>
        CreateManualArcPath(currentPosition, abHeading, turnLeft, boundary, guidance, uTurnSkipRows,
            targetPass, out _, startedByTheApp);

    /// <param name="obstacleInTheWay">True when the turn was refused because it would cross an
    /// obstacle chosen as U-turn.</param>
    /// <param name="startedByTheApp">True for a turn the app starts by itself from where the tractor
    /// is (a planned arc already behind it): the implement keeps the whole U-turn distance from a
    /// hard boundary. A turn the operator asks for is judged from where the implement is at the
    /// press (<see cref="ManualTurnClearsHardBoundary"/>).</param>
    public List<Vec3> CreateManualArcPath(
        Position currentPosition,
        double abHeading,
        bool turnLeft,
        Boundary? boundary,
        GuidanceWorkingState guidance,
        int uTurnSkipRows,
        Models.Track.Track? targetPass,
        out bool obstacleInTheWay,
        bool startedByTheApp = false)
    {
        // For a front implement's centre when the operator chose that (FrontToolPlan); where no
        // such turn is made from here, for the pivot, as without the choice. Fork only.
        var plan = FrontToolPlanFor(_configStore);
        if (plan.On)
        {
            var forTool = ManualArcPathFor(plan, currentPosition, abHeading, turnLeft, boundary, guidance,
                uTurnSkipRows, targetPass, out _, startedByTheApp);
            if (forTool.Count > 0)
            {
                obstacleInTheWay = false;
                return forTool;
            }
            _logger.LogDebug("[ManualYouTurn] No turn planned for the front implement's centre from here; planning for the pivot");
        }
        return ManualArcPathFor(default, currentPosition, abHeading, turnLeft, boundary, guidance,
            uTurnSkipRows, targetPass, out obstacleInTheWay, startedByTheApp);
    }

    /// <summary>
    /// <see cref="CreateManualArcPath(Position, double, bool, Boundary?, GuidanceWorkingState, int, Models.Track.Track?, out bool, bool)"/>
    /// for the pivot, or for a front implement's centre (<paramref name="plan"/>): the Dubins path
    /// is then the implement's, at the radius of its circle, from where the tractor's would start
    /// (or half a metre ahead of the implement, if that is further on) to the next pass, and on
    /// along that pass while the tractor comes onto it; the path returned is the pivot's
    /// (<see cref="PivotPathFor"/>), which every check below reads.
    /// </summary>
    private List<Vec3> ManualArcPathFor(
        FrontToolPlan plan,
        Position currentPosition,
        double abHeading,
        bool turnLeft,
        Boundary? boundary,
        GuidanceWorkingState guidance,
        int uTurnSkipRows,
        Models.Track.Track? targetPass,
        out bool obstacleInTheWay,
        bool startedByTheApp)
    {
        obstacleInTheWay = false;
        var path = new List<Vec3>();
        var config = _configStore;
        // A turn not made for the implement is planned for the pivot next: its refusal is no warning.
        var refused = plan.On ? LogLevel.Debug : LogLevel.Warning;

        double trackWidth = config.ActualToolWidth - config.Tool.Overlap;
        // From the line steered now to the one steered on the next pass: the passes apart, and
        // with a tool offset twice the offset more or less, since the next pass is driven the
        // other way (AgOpenGPS BuildManualYouTurn: rowSkipsWidth ± tool.offset * 2).
        int side = (turnLeft ^ guidance.IsHeadingSameWay) ? 1 : -1;
        double toolShift = Models.Track.PassGeometry.ToolShift(config.Tool.Offset, guidance.IsHeadingSameWay);
        // A tool offset over half the pass makes it negative turning away from the tool: the line
        // steered on the next pass is on the other side of the tractor, and the turn loops back
        // across to it, as in AgOpenGPS (J8: a 3 m mower 2.5 m to one side).
        double nearestPassOffset = trackWidth + 2 * toolShift * side;
        double turnOffset = trackWidth * uTurnSkipRows + nearestPassOffset;
        if (trackWidth < 0.1)
        {
            _logger.LogWarning("[ManualYouTurn] Tool width is zero — cannot compute offset");
            return path;
        }

        double turnRadius = plan.On ? plan.Radius : Math.Max(config.Guidance.UTurnRadius, MinManualTurnRadius);
        double reach = plan.On ? plan.Reach : 0.0;
        double startLead = plan.On ? Math.Max(ManualTurnStartLead, reach + ManualToolLead) : ManualTurnStartLead;

        // Travel direction as the tractor is currently heading along the track.
        double lineHeading = abHeading;
        if (!guidance.IsHeadingSameWay) lineHeading += Math.PI;
        lineHeading = NormalizeHeading(lineHeading);

        // The start heading is rotated by 0.01 rad like AgOpenGPS, so start and goal are
        // never exactly antiparallel: Dubins degenerates into loops when the two turning
        // circles coincide (offset = 2R).
        double travelHeading = NormalizeHeading(lineHeading - ManualTurnHeadingTweak);

        // The curve starts ahead of the tractor: the steering needs the lead to reach lock,
        // and the arc must not begin behind the pivot by the time it renders (AgOpenGPS: 4 m).
        var start = new Vec3
        {
            Easting = currentPosition.Easting + Math.Sin(lineHeading) * startLead,
            Northing = currentPosition.Northing + Math.Cos(lineHeading) * startLead,
            Heading = travelHeading,
        };

        // The goal is on the target pass abreast of the start, so the turn ends on the pass
        // even when the tractor is off its own line at the press (AgOpenGPS anchors on the
        // line, not the tractor). Seen on #156: 0.9 m off at the press, the turn ended 0.9 m
        // beside the next pass. The planned pass decides where the turn ends: a skip-worked,
        // snake or alternative plan can be another number of passes over than the skip, and
        // the turn completes onto it. Without a usable target pass, go one offset over.
        double perpAngle = turnLeft ? (lineHeading - Math.PI / 2) : (lineHeading + Math.PI / 2);
        var goal = new Vec3
        {
            Easting = start.Easting + Math.Sin(perpAngle) * turnOffset,
            Northing = start.Northing + Math.Cos(perpAngle) * turnOffset,
            Heading = NormalizeHeading(lineHeading + Math.PI),
        };
        if (TryProjectOntoPass(targetPass, start, out double passE, out double passN))
        {
            double across = (passE - start.Easting) * Math.Sin(perpAngle) + (passN - start.Northing) * Math.Cos(perpAngle);
            // Only a pass on the turn side: at least the nearest pass there, less half a pass (with
            // no tool offset, half a pass over; the pass the tractor is on never qualifies).
            if (across >= nearestPassOffset - trackWidth / 2)
            {
                goal.Easting = passE;
                goal.Northing = passN;
            }
        }

        // Refuse to plot a turn whose endpoint lands outside the field.
        if (boundary?.OuterBoundary != null && boundary.OuterBoundary.IsValid
            && !boundary.OuterBoundary.IsPointInside(goal.Easting, goal.Northing))
        {
            _logger.LogDebug("[ManualYouTurn] Turn end ({E:F1},{N:F1}) outside boundary — refusing",
                goal.Easting, goal.Northing);
            return path;
        }

        _dubinsService.TurningRadius = turnRadius;
        path = _dubinsService.GeneratePath(start, goal);
        if (path.Count < 3)
        {
            _logger.Log(refused, "[ManualYouTurn] Dubins found no path: radius={Rad:F1}m, offset={Off:F1}m",
                turnRadius, turnOffset);
            path.Clear();
            return path;
        }

        // The path begins at the tractor with a straight lead into the Dubins start, so
        // guidance has its t=0 sample at the pivot: it abandons a turn whose nearest path
        // point is over 4 m away, which the lead alone would be the moment it renders.
        // (Planned for the implement: at the implement, which puts the pivot's path at the tractor.)
        path.Insert(0, new Vec3
        {
            Easting = currentPosition.Easting + Math.Sin(lineHeading) * reach,
            Northing = currentPosition.Northing + Math.Cos(lineHeading) * reach,
            Heading = lineHeading,
        });
        // The implement is on the next pass at the goal, the tractor still at an angle to it:
        // on along the pass until the tractor is on it too.
        if (plan.On) RunOnAlongPass(path, targetPass, plan.SettleLeg);

        TurnPathSmoothing.Smooth(path, config.Guidance.UTurnSmoothing);

        if (plan.On)
        {
            var inField = boundary?.OuterBoundary;
            if (inField != null && inField.IsValid && inField.IsPointInside(currentPosition.Easting, currentPosition.Northing)
                && LeavesField(path, boundary))
            {
                _logger.LogDebug("[ManualYouTurn] The front implement's centre would leave the field");
                path.Clear();
                return path;
            }
            var pivotPath = PivotPathFor(path, plan);
            if (pivotPath == null)
            {
                path.Clear();
                return path;
            }
            // As the automatic turn: the turn at the other end of the next pass must still have
            // its room (FrontToolPlan.NextTurnRoom), here from the fence and the obstacles a turn
            // may not drive through, the turn line being the U-turn distance inside them.
            if (inField != null && inField.IsValid)
            {
                double room = plan.NextTurnRoom + Math.Max(0.0, config.Guidance.UTurnDistanceFromBoundary);
                double passLeft = PassLeftAfter(pivotPath, targetPass?.Points,
                    p => inField.IsPointInside(p.Easting, p.Northing)
                        && !boundary!.InnerBoundaries.Any(b => b.IsValid && !b.IsDriveThrough && b.IsPointInside(p.Easting, p.Northing)),
                    room);
                if (passLeft < room)
                {
                    _logger.LogDebug("[ManualYouTurn] Planned for the front implement, the turn would end with {L:F1} m of the next pass left before the fence or an obstacle ({N:F1} m needed for the turn at its other end)",
                        passLeft, room);
                    path.Clear();
                    return path;
                }
            }
            path = pivotPath;
        }

        // Hard boundary: a manual turn is anchored at the tractor, so it can't be
        // shifted inward — if the implement would swing into the fence, refuse it.
        double intrusion;
        bool clear = startedByTheApp
            ? ImplementClearsHardBoundary(path, boundary, config, out intrusion)
            : ManualTurnClearsHardBoundary(path, boundary, config, out intrusion);
        if (!clear)
        {
            _logger.Log(refused, "[ManualYouTurn] Implement would swing into hard boundary (intrusion {I:F2}m) — refusing",
                intrusion);
            path.Clear();
            return path;
        }

        // Obstacles chosen as U-turn: a manual turn is anchored at the tractor, so one that
        // crosses an obstacle's turn line, or swings the implement into a hard obstacle, is
        // refused, as the automatic turn keeps out of them. Its exit too, as the automatic
        // turn's (ExitReach): one that lands just before an obstacle ends in the AutoSteer-off
        // alarm once the turn is driven, with no room left to stop (official #613, Sourcery).
        if (boundary != null && !ClearsTurnObstacles(path, boundary, config, out int inner,
                ExitReachFor(plan, plan.SettleLeg - plan.Reach), promoted: _goAround.CurrentBlocked))
        {
            _logger.Log(refused, "[ManualYouTurn] The turn would cross obstacle {I} - refusing", inner + 1);
            obstacleInTheWay = true;
            path.Clear();
            return path;
        }

        // A manual turn that would take the tractor out of the field (past the outer boundary,
        // or into an obstacle a turn may not drive through) is refused, as an automatic one is
        // (#698): tapped at the headland line with a headland narrower than the turn, it went up
        // to 7 m out of the field (Turn intervention scenarios T11, TURN-OUTSIDE-BOUNDARY).
        // AgOpenGPS's manual turn has no such check. Judged only with the tractor inside the field:
        // from outside, every path starts outside.
        var outer = boundary?.OuterBoundary;
        if (outer != null && outer.IsValid && outer.IsPointInside(currentPosition.Easting, currentPosition.Northing)
            && LeavesField(path, boundary))
        {
            _logger.LogDebug("[ManualYouTurn] The turn would leave the field — refusing");
            path.Clear();
            return path;
        }

        _logger.LogDebug("[ManualYouTurn] Dubins path: {Count} points, radius={Rad:F1}m, offset={Off:F1}m, turnLeft={Left}{For}",
            path.Count, turnRadius, turnOffset, turnLeft, plan.On ? ", planned for the front implement's centre" : "");

        return path;
    }

    /// <summary>Manual turn starts this far ahead of the tractor (AgOpenGPS: 4 m).</summary>
    private const double ManualTurnStartLead = 4.0;

    /// <summary>A turn planned for a front implement's centre starts at least this far ahead of the
    /// implement: a straight stretch first, so the pivot's path starts at the tractor, m.</summary>
    private const double ManualToolLead = 0.5;

    /// <summary>Heading rotation that keeps a manual turn's start and goal from being
    /// exactly abreast (AgOpenGPS: 0.01 rad).</summary>
    private const double ManualTurnHeadingTweak = 0.01;

    /// <summary>Floor for a nonsense configured U-turn radius (0 or negative).</summary>
    private const double MinManualTurnRadius = 1.0;

    /// <summary>
    /// Closest point on <paramref name="pass"/> to <paramref name="point"/>: on the infinite
    /// line for an AB pass (two points), on the polyline for a curve.
    /// </summary>
    private static bool TryProjectOntoPass(Models.Track.Track? pass, Vec3 point, out double e, out double n)
    {
        e = n = 0;
        if (pass == null || pass.Points.Count < 2) return false;
        bool infinite = pass.Points.Count == 2;
        double best = double.MaxValue;
        for (int i = 0; i < pass.Points.Count - 1; i++)
        {
            var a = pass.Points[i];
            var b = pass.Points[i + 1];
            double dx = b.Easting - a.Easting, dy = b.Northing - a.Northing;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-9) continue;
            double t = ((point.Easting - a.Easting) * dx + (point.Northing - a.Northing) * dy) / len2;
            if (!infinite) t = Math.Clamp(t, 0, 1);
            double pe = a.Easting + t * dx, pn = a.Northing + t * dy;
            double d2 = (pe - point.Easting) * (pe - point.Easting) + (pn - point.Northing) * (pn - point.Northing);
            if (d2 < best) { best = d2; e = pe; n = pn; }
        }
        return best < double.MaxValue;
    }

    private static double NormalizeHeading(double heading)
    {
        heading %= Math.PI * 2;
        return heading < 0 ? heading + Math.PI * 2 : heading;
    }

    /// <summary>
    /// Distance from (startE, startN) along direction `heading` to the first intersection
    /// with a closed polygon. Returns double.MaxValue if the ray never hits. Used by
    /// SimpleFallback to measure the actual forward distance from the headland crossing to
    /// the outer boundary on non-rectangular fields (#289 F4).
    /// </summary>
    private static double RaycastDistanceToPolygon(
        double startE, double startN, double heading, IReadOnlyList<BoundaryPoint> polygon)
    {
        if (polygon.Count < 3) return double.MaxValue;

        double dirE = Math.Sin(heading);
        double dirN = Math.Cos(heading);
        double minDist = double.MaxValue;
        int n = polygon.Count;

        for (int i = 0; i < n; i++)
        {
            var p1 = polygon[i];
            var p2 = polygon[(i + 1) % n];

            double edgeE = p2.Easting - p1.Easting;
            double edgeN = p2.Northing - p1.Northing;
            double toP1E = p1.Easting - startE;
            double toP1N = p1.Northing - startN;

            double cross = dirE * edgeN - dirN * edgeE;
            if (Math.Abs(cross) < 1e-10) continue;

            double t = (toP1E * edgeN - toP1N * edgeE) / cross;
            double u = (toP1E * dirN - toP1N * dirE) / cross;

            if (t > 0 && u >= 0 && u <= 1 && t < minDist)
                minDist = t;
        }

        return minDist;
    }
}
