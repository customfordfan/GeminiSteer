// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.PathPlanning;
using AgOpenWeb.Services.Track;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AgOpenWeb.Services.YouTurn
{
    /// <summary>
    /// Service for creating U-turn paths.
    /// Generates turn geometry based on guidance lines, boundaries, and vehicle configuration.
    /// </summary>
    public partial class YouTurnCreationService
    {
        private const double TWO_PI = Math.PI * 2.0;
        private const double PI_BY_2 = Math.PI / 2.0;

        // Reusable service for Dubins path generation (radius updated per turn)
        private readonly DubinsPathService _dubinsService = new DubinsPathService(1.0);
        private readonly ILogger _logger; // holdable: see YouTurnLog
        private readonly IPolygonOffsetService _polygonOffsetService;
        private readonly AgOpenWeb.Models.Configuration.ConfigurationStore _configStore;
        // The passes bent round Go around obstacles, the same object the pipeline steers by.
        private readonly Track.GoAroundPasses _goAround;

        public YouTurnCreationService(
            ILogger<YouTurnCreationService> logger,
            IPolygonOffsetService polygonOffsetService,
            AgOpenWeb.Models.Configuration.ConfigurationStore configStore,
            Track.GoAroundPasses? goAround = null)
        {
            _logger = YouTurnLog.Holdable(logger);
            _polygonOffsetService = polygonOffsetService;
            _configStore = configStore;
            _goAround = goAround ?? new Track.GoAroundPasses(configStore, polygonOffsetService);
        }

        /// <summary>
        /// The passes bent round Go around obstacles this planner plans from. The pipeline steers
        /// by the same object: the one the host gave both, or this one when it gave none.
        /// </summary>
        public Track.GoAroundPasses GoAround => _goAround;

        // Current input being processed (for helper methods)
        private YouTurnCreationInput _currentInput;

        // Working variables during turn creation
        private List<Vec3> ytList = new List<Vec3>();
        private List<Vec3> ytList2 = new List<Vec3>();
        private List<Vec3> nextCurve = new List<Vec3>();
        private TurnClosePoint closestTurnPt = new TurnClosePoint();
        private TurnClosePoint inClosestTurnPt = new TurnClosePoint();
        private TurnClosePoint outClosestTurnPt = new TurnClosePoint();
        private TurnClosePoint startOfTurnPt = new TurnClosePoint();
        private List<TurnClosePoint> turnClosestList = new List<TurnClosePoint>();

        private double pointSpacing;
        private double iE, iN; // Line intersection results
        private int semiCircleIndex = -1;
        private int gapResumeIndex = -1; // the pass's first point inside again after the last gap crossed
        private int turnLineEndIndex = -1; // the pass's first point outside the turn area at the end turned at
        private bool isOutOfBounds = false;
        private bool isOutSameCurve = false;
        private bool isWideTurn = false;
        private Vec3? arcStart;
        private Vec3? landing; // the arc's last point, where the exit leg starts
        private int youTurnPhase = 0;

        /// <summary>
        /// Create a U-turn path.
        /// </summary>
        public YouTurnCreationOutput CreateTurn(YouTurnCreationInput input)
        {
            var output = new YouTurnCreationOutput();

            // Store input for helper methods
            _currentInput = input;
            gapResumeIndex = -1;
            turnLineEndIndex = -1;
            _failReason = null;
            _failKind = TurnFailure.DoesNotFit;
            _outsideBy = double.MaxValue;
            _neverFitted = false;

            // Validate input
            if (input.MakeUTurnCounter < 4)
            {
                output.Success = false;
                output.FailureReason = "Turn creation throttled - wait 1.5 seconds between turns";
                youTurnPhase = 0;
                return output;
            }

            // Initialize working state
            ytList.Clear();
            ytList2.Clear();
            nextCurve.Clear();
            turnClosestList.Clear();
            youTurnPhase = 0;
            isOutOfBounds = false;
            isOutSameCurve = false;
            isWideTurn = false;
            arcStart = null;
            landing = null;

            // Lateral span of the arc = from the line steered now to the next one. Steering
            // puts the tool, not the tractor, on the pass (#446), as AgOpenGPS does, so with a
            // tool offset that is the pass spacing ± 2*ToolOffset: TurnOffset carries it.
            double turnOffset;
            // TurnOffset is signed (AgOpenGPS turnOffset): negative when the tractor's next line
            // lies against the turn direction, a tool offset over half the pass spacing; the arc
            // then goes round the other way (ArcTurnLeft) and its width is the size.
            if (input.TurnOffset != 0)
            {
                // Use the pre-calculated offset (matches cyan next-track line exactly)
                turnOffset = Math.Abs(input.TurnOffset);
                _logger.LogDebug("Using pre-calculated TurnOffset: {TurnOffset}m", turnOffset);
            }
            else
            {
                // Fallback: calculate from RowSkipsWidth (skip=0 means 1 width, skip=1 means 2 widths, etc.)
                turnOffset = (input.ToolWidth - input.ToolOverlap) * (input.RowSkipsWidth + 1);
                _logger.LogDebug("Fallback turnOffset={TurnOffset}m from RowSkipsWidth={RowSkipsWidth}", turnOffset, input.RowSkipsWidth);
            }
            pointSpacing = input.TurnRadius * 0.1;

            // ONE turn generator for every track. AB lines arrive here as densified 2-point
            // curves (see BuildCreationInput), so there is no separate AB turn path.
            bool success = CreateCurveTurn(input, turnOffset);

            // Package output
            if (success && ytList.Count > 0)
            {
                output.Success = true;
                output.TurnPath = new List<Vec3>(ytList);
                output.IsOutSameCurve = isOutSameCurve;
                output.IsWideTurn = isWideTurn;
                output.IsGoingStraightThrough = IsGoingStraightThrough();
                output.IsOutOfBounds = isOutOfBounds;
                output.DistancePivotToTurnLine = Distance(ytList[0], input.PivotPosition);
                output.InClosestTurnPoint = inClosestTurnPt.ClosePt;
                output.OutClosestTurnPoint = outClosestTurnPt.ClosePt;
                output.ArcStart = arcStart;
                output.Landing = landing;
                // Not after a gap of the turn area crossed: a try again searches for the gaps itself.
                output.TurnLineEndIndex = gapResumeIndex >= 0 ? -1 : turnLineEndIndex;
            }
            else
            {
                output.Success = false;
                output.FailureReason = _failReason ?? "Turn creation failed - path invalid or out of bounds";
                output.Failure = _failReason != null ? _failKind : TurnFailure.DoesNotFit;
                if (_neverFitted && _outsideBy < double.MaxValue) output.OutsideTurnLineBy = _outsideBy;
                output.IsOutOfBounds = true;
            }

            return output;
        }

        #region Curve Turn Creation

        private bool CreateCurveTurn(YouTurnCreationInput input, double turnOffset)
        {
            if (input.TurnType == YouTurnType.KStyle)
            {
                return CreateKStyleTurnCurve(input, turnOffset);
            }

            // SagittaStyle (default, and the fallback for any retired/unknown style).
            // The sagitta arc itself only spans rows up to 2× the turn radius; wider
            // rows are handled inside CreateCurveSagittaTurn, which delegates to the
            // Dubins omega (CreateCurveOmegaTurn) for the straight-connector case.
            // Dubins is kept ONLY as that internal wide-turn fallback — it is no longer
            // a selectable style, because its shortest-path solution loops on close rows.
            return CreateCurveSagittaTurn(input, turnOffset, keyhole: input.TurnType == YouTurnType.KeyholeStyle);
        }

        private bool CreateCurveOmegaTurn(YouTurnCreationInput input, double turnOffset)
        {
            // Keep from making turns constantly - wait 1.5 seconds
            if (input.MakeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            // Check for valid track mode
            if (input.TrackMode == 64 || input.TrackMode == 32) // waterPivot or bndCurve
            {
                youTurnPhase = 11; // Ignore
                return false;
            }

            switch (youTurnPhase)
            {
                case 0: // Find the crossing points
                    if (!FindCurveTurnPoint(input, false))
                    {
                        FailCreate("no crossing of the turn line ahead", NoCrossingFailure(input));
                        return false;
                    }

                    // Save a copy
                    inClosestTurnPt = new TurnClosePoint(closestTurnPt);
                    ytList?.Clear();

                    int count = input.IsHeadingSameWay ? -1 : 1;
                    int curveIndex = inClosestTurnPt.CurveIndex;

                    isOutOfBounds = true;
                    int stopIfWayOut = 0;
                    double head = 0;

                    while (isOutOfBounds)
                    {
                        stopIfWayOut++;
                        isOutOfBounds = false;

                        // Creates half a circle starting at the crossing point
                        ytList.Clear();
                        curveIndex += count;

                        Vec3 currentPos = input.GuidancePoints[curveIndex];

                        if (!input.IsHeadingSameWay) currentPos.Heading += Math.PI;
                        if (currentPos.Heading >= TWO_PI) currentPos.Heading -= TWO_PI;
                        head = currentPos.Heading;

                        _dubinsService.TurningRadius = input.TurnRadius;

                        // Now we go the other way to turn round
                        double invertHead = currentPos.Heading - Math.PI;
                        if (invertHead <= -Math.PI) invertHead += TWO_PI;
                        if (invertHead >= Math.PI) invertHead -= TWO_PI;

                        Vec3 goal = new Vec3();

                        // Neat trick to not have to add pi/2
                        if (input.ArcTurnLeft)
                        {
                            goal.Easting = input.GuidancePoints[curveIndex - count].Easting + (Math.Cos(-invertHead) * turnOffset);
                            goal.Northing = input.GuidancePoints[curveIndex - count].Northing + (Math.Sin(-invertHead) * turnOffset);
                        }
                        else
                        {
                            goal.Easting = input.GuidancePoints[curveIndex - count].Easting - (Math.Cos(-invertHead) * turnOffset);
                            goal.Northing = input.GuidancePoints[curveIndex - count].Northing - (Math.Sin(-invertHead) * turnOffset);
                        }

                        goal.Heading = invertHead;

                        // Generate the turn points
                        ytList = _dubinsService.GeneratePath(currentPos, goal);
                        if (ytList.Count == 0)
                        {
                            FailCreate("Dubins made no path");
                            return false;
                        }

                        if (stopIfWayOut == 300 || curveIndex < 1 || curveIndex > (input.GuidancePoints.Count - 2))
                        {
                            // Nowhere along the pass: the geometry refuses this turn, and the operator is
                            // told by how much (OutsideTurnLineBy).
                            _neverFitted = true;
                            FailCreate(string.Format(CultureInfo.InvariantCulture,
                                "no arc of this radius fitted inside the turn line anywhere along the pass; the best try fell {0:0.00} m outside it", _outsideBy));
                            return false;
                        }

                        // How far outside the turn line it falls (told to the operator when nothing fits), then the
                        // room kept round Go around obstacles.
                        isOutOfBounds = OutsideTurnLineBy(input, ytList) > 0 || ytList.Exists(p => Blocked(input, p));
                        if (isOutOfBounds) continue;

                        // Move the turn to exact at the turnline; one that slides off without touching
                        // it (seated inside a Go around bend) is seated further back.
                        var snapped = MoveTurnInsideTurnLine(input, ytList, head, false, false, SlideBound(ytList, inClosestTurnPt));
                        if (snapped.Count == 0) { isOutOfBounds = true; continue; }
                        ytList = snapped;
                    }
                    inClosestTurnPt.CurveIndex = curveIndex;

                    // Too many points from Dubins - so cut
                    double distance;
                    int cnt = ytList.Count;
                    for (int i = 1; i < cnt - 2; i++)
                    {
                        distance = DistanceSquared(ytList[i], ytList[i + 1]);
                        if (distance < pointSpacing)
                        {
                            ytList.RemoveAt(i + 1);
                            i--;
                            cnt = ytList.Count;
                        }
                    }

                    // CreateTurn is single-call (youTurnPhase resets to 0 each call), so the
                    // arc-plus-legs must finish in one pass — add the curve-following entry/exit
                    // legs inline here rather than relying on a second call into a (dead) case 1.
                    return CompleteCurveTurn(input);
            }
            return true;
        }

        /// <summary>
        /// Finishes a curve turn whose arc is already snapped to the turn line: builds the
        /// destination offset curve, splices on the curve-following entry/exit legs, fills
        /// gaps and recomputes smoothed headings. Shared by the omega and sagitta curve
        /// turns so both produce extension legs that follow the actual curved passes
        /// (instead of overrunning the boundary with no legs).
        /// </summary>
        private bool CompleteCurveTurn(YouTurnCreationInput input)
        {
            // Where the track crosses the turn boundary — the "too late to turn?" reference.
            // Captured BEFORE the re-anchor below overwrites inClosestTurnPt.ClosePt. The
            // vehicle being within a few metres of THIS point means it has reached the
            // headland and can't start the turn. (Measuring against the arc start or the
            // entry-leg start instead spuriously rejects valid turns: in tight geometry the
            // big arc must start deep in the field near the still-approaching vehicle, and
            // the entry leg extends a UTurnExtension lead-in back toward it.)
            Vec3 turnLineCrossing = inClosestTurnPt.ClosePt;

            Vec3 arcStartPoint = ytList.Count > 0 ? ytList[0] : input.PivotPosition;

            // Re-anchor the entry leg to where the arc was actually seated. The omega/sagitta
            // arc is generated from a curve index walked INWARD until it fits the turn area,
            // then MoveTurnInsideTurnLine shifts it back out to the turn line — so the stored
            // inClosestTurnPt.CurveIndex now lags the real arc start, which would leave a
            // corner-cut gap between the track and the turn. Snap it to the curve point
            // nearest the seated arc start so the entry leg meets the arc cleanly.
            if (ytList.Count > 0 && input.GuidancePoints.Count > 1)
            {
                double bestSq = double.MaxValue;
                int bestIdx = inClosestTurnPt.CurveIndex;
                for (int i = 0; i < input.GuidancePoints.Count; i++)
                {
                    double dSq = DistanceSquared(input.GuidancePoints[i], arcStartPoint);
                    if (dSq < bestSq) { bestSq = dSq; bestIdx = i; }
                }
                inClosestTurnPt.CurveIndex = bestIdx;
            }

            // Build the destination curve (the cyan next-track line) the exit leg follows, by
            // the one pass formula (NextPassDistAway). No per-turn measurement: measuring
            // SignedPerpDistanceToCurve(base, arcEnd) projected the arc end onto the nearest raw
            // base point's stored heading, and when the recorded curve ended before the headland
            // the arc seated on the tangent extension and a noisy end-point heading skewed the
            // offset by metres, plotting the exit leg off the next pass the tractor drives.
            nextCurve = BuildNewOffsetCurveList(input, NextPassDistAway(input));

            // Get the index of the last yt point
            double dis = double.MaxValue;
            if (nextCurve.Count > 1)
            {
                for (int i = 1; i < nextCurve.Count; i++)
                {
                    double newdis = Distance(nextCurve[i], ytList[ytList.Count - 1]);
                    if (newdis < dis)
                    {
                        dis = newdis;
                        if (input.IsHeadingSameWay) outClosestTurnPt.CurveIndex = i - 1;
                        else outClosestTurnPt.CurveIndex = i;
                    }
                }

                if (outClosestTurnPt.CurveIndex >= 0)
                {
                    var outPt = outClosestTurnPt;
                    outPt.ClosePt = nextCurve[outClosestTurnPt.CurveIndex];
                    outClosestTurnPt = outPt;

                    var inPt = inClosestTurnPt;
                    inPt.ClosePt = input.GuidancePoints[inClosestTurnPt.CurveIndex];
                    inClosestTurnPt = inPt;

                    if (!AddCurveSequenceLines(input)) return false;
                }
            }

            // Fill in the gaps
            double distanc;
            int cnt4 = ytList.Count;
            for (int i = 1; i < cnt4 - 2; i++)
            {
                int j = i + 1;
                if (j == cnt4 - 1) continue;
                distanc = DistanceSquared(ytList[i], ytList[j]);
                if (distanc > 1)
                {
                    Vec3 pointB = new Vec3((ytList[i].Easting + ytList[j].Easting) / 2.0,
                        (ytList[i].Northing + ytList[j].Northing) / 2.0, ytList[i].Heading);

                    ytList.Insert(j, pointB);
                    cnt4 = ytList.Count;
                    i--;
                }
            }

            // Calculate the new points headings based on fore and aft of point - smoother turns
            cnt4 = ytList.Count;
            Vec3[] arr = new Vec3[cnt4];
            cnt4 -= 2;
            ytList.CopyTo(arr);
            ytList.Clear();

            for (int i = 2; i < cnt4; i++)
            {
                Vec3 pt3 = arr[i];
                pt3.Heading = Math.Atan2(arr[i + 1].Easting - arr[i - 1].Easting,
                    arr[i + 1].Northing - arr[i - 1].Northing);
                if (pt3.Heading < 0) pt3.Heading += TWO_PI;
                ytList.Add(pt3);
            }

            // Too late to turn? Vehicle within a few metres of the turn-line crossing means
            // it has reached the headland and can't start the turn (matches the analytic AB
            // path's pivot-to-turn-line check, NOT pivot-to-path-start).
            if (ytList.Count == 0 || Distance(turnLineCrossing, input.PivotPosition) < 3)
            {
                FailCreate("the turn line crossing is within 3 m of the tractor (too late)", TurnFailure.TooLate);
                return false;
            }

            isOutOfBounds = false;
            youTurnPhase = 10;
            return true;
        }

        /// <summary>
        /// Sagitta-style curve turn (Brian Tischler's AOG dev-fork geometry).
        /// Mirrors the omega curve turn's single-call behaviour (find crossing,
        /// build an arc that lands inside the boundary, snap to the turn line),
        /// but replaces the Dubins constant-radius arc with a sagitta offset arc
        /// (<see cref="GetOffsetSemicirclePoints"/>) so the path meets the row
        /// tangentially instead of stepping curvature from 0 to 1/R.
        /// </summary>
        // keyhole: the counter-arc mirrored at the end too (YouTurnType.KeyholeStyle).
        private bool CreateCurveSagittaTurn(YouTurnCreationInput input, double turnOffset, bool keyhole = false)
        {
            // Keep from making turns constantly - wait 1.5 seconds
            if (input.MakeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            // Check for valid track mode
            if (input.TrackMode == 64 || input.TrackMode == 32) // waterPivot or bndCurve
            {
                youTurnPhase = 11; // Ignore
                return false;
            }

            // A single sagitta semicircle of radius R reaches at most 2R sideways. Wider rows
            // get AgOpenGPS's wide turn, which follows the turn line between the passes; the
            // omega turn (one shape, square to the track) is the fallback (#544). An open turn for
            // a trailed implement (YouTurnCreationInput.OpenShape) is one shape whatever its width.
            var open = input.OpenShape;
            // The teardrop (fork only) is for a pass nearer than twice the radius; it has no other
            // shape to fall back on: the planner keeps the turn it had (YouTurnCreationService.Teardrop.cs).
            bool teardrop = input.Teardrop && open == null;
            if (teardrop && Math.Abs(turnOffset) >= input.TurnRadius * 2.0)
            {
                FailCreate("no teardrop onto a pass twice the radius away or further");
                return false;
            }
            if (open == null && Math.Abs(turnOffset) > input.TurnRadius * 2.0)
            {
                return CreateWideOrOmegaTurn(input, turnOffset);
            }

            // Find the crossing point
            if (!FindCurveTurnPoint(input, false))
            {
                FailCreate("no crossing of the turn line ahead", NoCrossingFailure(input));
                return false;
            }

            inClosestTurnPt = new TurnClosePoint(closestTurnPt);
            ytList?.Clear();

            int count = input.IsHeadingSameWay ? -1 : 1;
            int curveIndex = inClosestTurnPt.CurveIndex;

            // Pull the arc back from a full 2R semicircle so it lands exactly on the
            // next row: landing lateral = 2R - pullback, hence pullback = 2R - turnOffset.
            double sagittaPullback = input.TurnRadius * 2.0 - Math.Abs(turnOffset);
            bool isTurningRight = !input.ArcTurnLeft;

            // The teardrop (fork only) seats a few shapes along the pass and keeps the one that leaves
            // least of the two passes to do (YouTurnCreationService.Teardrop.cs).
            if (teardrop && !SeatTeardrop(input, turnOffset, isTurningRight, count, ref curveIndex)) return false;
            isOutOfBounds = !teardrop;
            int stopIfWayOut = 0;
            double head = 0;
            List<Vec3>? bendNextPass = null; // the next pass, for arcs seated on a Go around bend

            // Walk the start index inward until the generated arc sits inside the turn area
            while (isOutOfBounds)
            {
                stopIfWayOut++;
                isOutOfBounds = false;

                ytList.Clear();
                curveIndex += count;

                if (stopIfWayOut == 300 || curveIndex < 1 || curveIndex > (input.GuidancePoints.Count - 2))
                {
                    // The open turn for a trailed implement has no other shape to fall back on here:
                    // the planner plans the turn again without it (YouTurnCreationService.TrailedOpen.cs).
                    if (open != null)
                    {
                        FailCreate("the open turn for the trailed implement fits nowhere along the pass");
                        return false;
                    }
                    // Nowhere along the pass. The sagitta's lead-in swings to the outside of the turn
                    // first, 4 m at this radius onto a pass one radius over (R(1 - cos 60°)), which a
                    // pass along a fence hasn't got: the fence runs with it, so no start fits. AgOpenGPS's
                    // omega turn needs half that room, so it is tried before giving up, as the wide turn
                    // falls back to it. The tractor on the field's edge pass turning in is every field.
                    _logger.LogDebug("[YouTurn] The sagitta arc fitted nowhere along the pass (at best {By:F2} m outside the turn line); the omega turn instead", _outsideBy);
                    ytList.Clear();
                    ytList2.Clear();
                    nextCurve.Clear();
                    youTurnPhase = 0;
                    isOutOfBounds = false;
                    isOutSameCurve = false;
                    arcStart = null;
                    landing = null;
                    return CreateCurveOmegaTurn(input, turnOffset);
                }

                Vec3 currentPos = input.GuidancePoints[curveIndex];
                if (!input.IsHeadingSameWay) currentPos.Heading += Math.PI;
                if (currentPos.Heading >= TWO_PI) currentPos.Heading -= TWO_PI;
                head = currentPos.Heading;
                if (stopIfWayOut == 1)
                    _logger.LogDebug("[YouTurn] Arc from index {Idx} ({E:F1},{N:F1}) heading {Deg:F0}°, {Side}",
                        curveIndex, currentPos.Easting, currentPos.Northing, head * 180 / Math.PI, isTurningRight ? "right" : "left");

                // On a Go around bend of the pass the arc starts at the bend's heading, up to 45° off
                // the pass, and lands on the next pass at its own (fork only).
                if (OnGoAroundBend(input, curveIndex, count, out var bendSeat))
                {
                    if (open != null)
                    {
                        FailCreate("the open turn for the trailed implement would start on a bend round an obstacle");
                        return false;
                    }
                    bendNextPass ??= BendNextPass(input);
                    var fromBend = ArcFromBend(input, bendNextPass, bendSeat, isTurningRight);
                    isOutOfBounds = fromBend.Count == 0 || OutsideTurnLineBy(input, fromBend) > 0 || fromBend.Exists(p => Blocked(input, p));
                    if (isOutOfBounds) continue;
                    ytList = SeatForwardOnBend(input, bendNextPass, curveIndex, count, isTurningRight, fromBend, SlideBound(fromBend, inClosestTurnPt));
                    break;
                }

                ytList = open != null
                    ? Models.Tool.TrailedOpenTurn.Build(currentPos, head, isTurningRight, open, pointSpacing)
                    : keyhole
                    ? SagittaTurnGeometry.BuildKeyhole(currentPos, head, isTurningRight, input.TurnRadius, Math.Abs(turnOffset))
                    : SagittaTurnGeometry.BuildOffsetArc(currentPos, head, isTurningRight, input.TurnRadius, sagittaPullback, Math.PI);
                if (ytList.Count == 0)
                {
                    FailCreate("the sagitta arc has no points");
                    return false;
                }

                // How far outside the turn line it falls (told to the operator when nothing fits), then the
                // room kept round Go around obstacles.
                isOutOfBounds = OutsideTurnLineBy(input, ytList) > 0 || ytList.Exists(p => Blocked(input, p));
                if (isOutOfBounds) continue;

                // Snap the turn to the turn line. An arc that slides off without touching it was
                // seated where the pass does not keep its heading (inside a Go around bend): seat
                // it further back.
                var snapped = MoveTurnInsideTurnLine(input, ytList, head, false, false, SlideBound(ytList, inClosestTurnPt));
                if (snapped.Count == 0) { isOutOfBounds = true; continue; }
                ytList = snapped;
            }
            inClosestTurnPt.CurveIndex = curveIndex;

            // Remove closely spaced points
            int cnt = ytList.Count;
            for (int i = 1; i < cnt - 2; i++)
            {
                if (DistanceSquared(ytList[i], ytList[i + 1]) < pointSpacing)
                {
                    ytList.RemoveAt(i + 1);
                    i--;
                    cnt = ytList.Count;
                }
            }

            // Add the curve-following entry/exit legs (single-call: see CompleteCurveTurn).
            return CompleteCurveTurn(input);
        }

        /// <summary>
        /// Rows wider than twice the turn radius (#544): AgOpenGPS's wide turn, built in its
        /// three phases here in one call (<see cref="CreateTurn"/> starts every plan at phase 0),
        /// and the omega turn when the wide one can't be built (a corner, a boundary the arcs
        /// don't fit in). The wide turn is a quarter circle out of the current pass, tangent to
        /// the turn line, the turn line itself, and a quarter circle into the next pass, so the
        /// distance from the boundary holds along the whole turn whatever the headland's angle;
        /// the omega is one shape square to the track, pushed out until it touches the turn
        /// line at one point, which on an angled headland starts too late on one side and too
        /// early on the other.
        /// </summary>
        private bool CreateWideOrOmegaTurn(YouTurnCreationInput input, double turnOffset)
        {
            youTurnPhase = 0;
            isWideTurn = false;
            for (int phase = 0; phase < 3 && youTurnPhase == phase && !input.NoWideTurn; phase++)
            {
                if (!CreateCurveWideTurn(input, turnOffset)) break;
            }
            if (youTurnPhase == 10 && ytList.Count > 0)
            {
                isWideTurn = true;
                return true;
            }

            if (input.NoWideTurn)
                _logger.LogDebug("[YouTurn] The wide turn was no U-turn; the omega turn instead");
            else
                _logger.LogDebug("[YouTurn] Wide turn not built (phase {Phase}); the omega turn instead", youTurnPhase);
            ytList.Clear();
            ytList2.Clear();
            nextCurve.Clear();
            youTurnPhase = 0;
            isOutOfBounds = false;
            isOutSameCurve = false;
            arcStart = null;
            landing = null;
            return CreateCurveOmegaTurn(input, turnOffset);
        }

        private bool CreateCurveWideTurn(YouTurnCreationInput input, double turnOffset)
        {
            // Keep from making turns constantly
            if (input.MakeUTurnCounter < 4)
            {
                youTurnPhase = 0;
                return true;
            }

            // Check for valid track mode
            if (input.TrackMode == 64 || input.TrackMode == 32) // waterPivot or bndCurve
            {
                youTurnPhase = 11; // Ignore
                return false;
            }

            double head = 0;
            int count = input.IsHeadingSameWay ? -1 : 1;

            switch (youTurnPhase)
            {
                case 0:
                    // Create first semicircle
                    if (!FindCurveTurnPoint(input, false))
                    {
                        if (input.TrackMode == 32 || input.TrackMode == 64) // waterPivot or bndCurve
                            youTurnPhase = 11; // Ignore
                        else
                            FailCreate("wide turn: no crossing of the turn line ahead", NoCrossingFailure(input));
                        return false;
                    }

                    inClosestTurnPt = new TurnClosePoint(closestTurnPt);
                    startOfTurnPt = new TurnClosePoint(inClosestTurnPt);

                    int stopIfWayOut = 0;
                    isOutOfBounds = true;

                    while (isOutOfBounds)
                    {
                        isOutOfBounds = false;
                        stopIfWayOut++;

                        Vec3 currentPos = input.GuidancePoints[inClosestTurnPt.CurveIndex];

                        head = currentPos.Heading;
                        if (!input.IsHeadingSameWay) head += Math.PI;
                        if (head > TWO_PI) head -= TWO_PI;
                        currentPos.Heading = head;

                        // Creates half a circle starting at the crossing point
                        Vec3 seat = currentPos;
                        ytList.Clear();
                        ytList.Add(currentPos);

                        // Taken from Dubins
                        while (Math.Abs(head - currentPos.Heading) < Math.PI)
                        {
                            // Update the position
                            currentPos.Easting += pointSpacing * Math.Sin(currentPos.Heading);
                            currentPos.Northing += pointSpacing * Math.Cos(currentPos.Heading);

                            // Which way are we turning?
                            double turnParameter = input.ArcTurnLeft ? -1.0 : 1.0;

                            // Update the heading
                            currentPos.Heading += (pointSpacing / input.TurnRadius) * turnParameter;

                            // Add the new coordinate
                            ytList.Add(currentPos);
                        }

                        int cnt4 = ytList.Count;
                        if (cnt4 == 0)
                        {
                            FailCreate("wide turn: the entry arc has no points");
                            return false;
                        }

                        // Are we out of bounds?
                        for (int j = 0; j < cnt4; j += 2)
                        {
                            if (Blocked(input, ytList[j]))
                            {
                                isOutOfBounds = true;
                                break;
                            }
                        }

                        // First check if not out of bounds
                        if (!isOutOfBounds)
                        {
                            var snapped = MoveTurnInsideTurnLine(input, ytList, head, true, false, SlideBound(ytList, inClosestTurnPt));
                            if (snapped.Count > 0)
                            {
                                ytList = snapped;
                                youTurnPhase = 1;
                                return true;
                            }
                            // Slid off without touching the turn line, or its own first point was the
                            // first to touch it: seat it further infield. The slide emptied ytList.
                            isOutOfBounds = true;
                        }

                        if (stopIfWayOut == 300 || inClosestTurnPt.CurveIndex < 1 || inClosestTurnPt.CurveIndex > (input.GuidancePoints.Count - 2))
                        {
                            FailCreate("wide turn: the entry arc never fitted inside the turn line");
                            return false;
                        }

                        // Keep moving infield till pattern is all inside
                        inClosestTurnPt.CurveIndex = inClosestTurnPt.CurveIndex + count;
                        var closePt = inClosestTurnPt.ClosePt;
                        closePt = input.GuidancePoints[inClosestTurnPt.CurveIndex];
                        inClosestTurnPt.ClosePt = closePt;

                        // Set the flag to Critical stop machine. The seat, not ytList[0]: a slide
                        // that kept nothing of the arc left the list empty, and reading it threw in
                        // every GPS cycle until AutoSteer went off for no guidance update.
                        if (Distance(seat, input.PivotPosition) < 3)
                        {
                            FailCreate("wide turn: the entry arc starts within 3 m of the tractor (too late)", TurnFailure.TooLate);
                            return false;
                        }
                    }

                    return false;

                case 1:
                    // Build the next line: the pass the turn lands on, by the one formula every
                    // pass uses (the same as the omega's CompleteCurveTurn).
                    nextCurve = BuildNewOffsetCurveList(input, NextPassDistAway(input));

                    // Going with or against boundary?
                    bool isTurnLineSameWay = true;
                    double headingDifference = Math.Abs(inClosestTurnPt.TurnLineHeading - ytList[ytList.Count - 1].Heading);
                    if (headingDifference > PI_BY_2 && headingDifference < 3 * PI_BY_2) isTurnLineSameWay = false;

                    if (!FindCurveOutTurnPoint(nextCurve, startOfTurnPt, isTurnLineSameWay))
                    {
                        FailCreate("wide turn: the next pass does not cross the turn line");
                        return false;
                    }
                    outClosestTurnPt = new TurnClosePoint(closestTurnPt);

                    // Move the turn inside of turnline
                    isOutOfBounds = true;
                    while (isOutOfBounds)
                    {
                        isOutOfBounds = false;
                        Vec3 currentPos = nextCurve[outClosestTurnPt.CurveIndex];

                        head = currentPos.Heading;
                        if ((!input.IsHeadingSameWay && !isOutSameCurve) || (input.IsHeadingSameWay && isOutSameCurve)) head += Math.PI;
                        if (head > TWO_PI) head -= TWO_PI;
                        currentPos.Heading = head;

                        ytList2.Clear();
                        ytList2.Add(currentPos);

                        while (Math.Abs(head - currentPos.Heading) < Math.PI)
                        {
                            currentPos.Easting += pointSpacing * Math.Sin(currentPos.Heading);
                            currentPos.Northing += pointSpacing * Math.Cos(currentPos.Heading);
                            double turnParameter = input.ArcTurnLeft ? 1.0 : -1.0;
                            currentPos.Heading += (pointSpacing / input.TurnRadius) * turnParameter;
                            ytList2.Add(currentPos);
                        }

                        int cnt3 = ytList2.Count;
                        if (cnt3 == 0)
                        {
                            FailCreate("wide turn: the exit arc has no points");
                            return false;
                        }

                        for (int j = 0; j < cnt3; j += 2)
                        {
                            if (Blocked(input, ytList2[j]))
                            {
                                isOutOfBounds = true;
                                break;
                            }
                        }

                        if (!isOutOfBounds)
                        {
                            ytList2 = MoveTurnInsideTurnLine(input, ytList2, head, true, true, SlideBound(ytList2, outClosestTurnPt));
                            if (ytList2.Count == 0)
                            {
                                FailCreate("wide turn: the exit arc could not be moved inside the turn line");
                                return false;
                            }
                            youTurnPhase = 2;
                            return true;
                        }

                        if (outClosestTurnPt.CurveIndex < 1 || outClosestTurnPt.CurveIndex > (nextCurve.Count - 2))
                        {
                            FailCreate("wide turn: the exit arc never fitted inside the turn line");
                            return false;
                        }

                        if (!isOutSameCurve) outClosestTurnPt.CurveIndex = outClosestTurnPt.CurveIndex + count;
                        else outClosestTurnPt.CurveIndex = outClosestTurnPt.CurveIndex - count;

                        var outPt = outClosestTurnPt.ClosePt;
                        outPt = nextCurve[outClosestTurnPt.CurveIndex];
                        outClosestTurnPt.ClosePt = outPt;
                    }
                    return false;

                case 2:
                    // Bind the two turns together
                    int cnt1 = ytList.Count;
                    int cnt2 = ytList2.Count;

                    bool isFirstTurnLineSameWay = true;
                    double firstHeadingDifference = Math.Abs(inClosestTurnPt.TurnLineHeading - ytList[ytList.Count - 1].Heading);
                    if (firstHeadingDifference > PI_BY_2 && firstHeadingDifference < 3 * PI_BY_2) isFirstTurnLineSameWay = false;

                    // The turn line is walked with its outside corners rounded to the turn radius
                    // (WalkedTurnLine): walked corner to corner, a tip of the field turned the path
                    // 135° in 2 m, which no tractor follows (the farm job harness, 30 Nov 2026).
                    var walked = WalkedTurnLine(input, ytList[cnt1 - 1], ytList[0].Heading, inClosestTurnPt,
                        ytList2[cnt2 - 1], ytList2[0].Heading + Math.PI, outClosestTurnPt, isFirstTurnLineSameWay,
                        out bool acrossANeck);
                    FindInnerTurnPoints(ytList[cnt1 - 1], ytList[0].Heading, inClosestTurnPt, isFirstTurnLineSameWay, walked);
                    TurnClosePoint startClosestTurnPt = new TurnClosePoint(closestTurnPt);

                    FindInnerTurnPoints(ytList2[cnt2 - 1], ytList2[0].Heading + Math.PI, outClosestTurnPt, !isFirstTurnLineSameWay, walked);
                    TurnClosePoint goalClosestTurnPt = new TurnClosePoint(closestTurnPt);
                    if (walked != null && (startClosestTurnPt.TurnLineIndex < 0 || goalClosestTurnPt.TurnLineIndex < 0
                        || startClosestTurnPt.TurnLineNum != goalClosestTurnPt.TurnLineNum))
                    {
                        // An arc's end the rounded line is not across from: the turn line as it is.
                        walked = null;
                        FindInnerTurnPoints(ytList[cnt1 - 1], ytList[0].Heading, inClosestTurnPt, isFirstTurnLineSameWay);
                        startClosestTurnPt = new TurnClosePoint(closestTurnPt);
                        FindInnerTurnPoints(ytList2[cnt2 - 1], ytList2[0].Heading + Math.PI, outClosestTurnPt, !isFirstTurnLineSameWay);
                        goalClosestTurnPt = new TurnClosePoint(closestTurnPt);
                    }

                    if (startClosestTurnPt.TurnLineNum != goalClosestTurnPt.TurnLineNum)
                    {
                        FailCreate("wide turn: the two arcs are on different turn lines");
                        return false;
                    }

                    // Where the walk along the turn line leaves the first arc and joins the second (the
                    // arc's last point and the other arc's first), measured once the legs are on.
                    int joinFrom = -1, joinTo = -1;
                    if (startClosestTurnPt.TurnLineIndex == goalClosestTurnPt.TurnLineIndex)
                    {
                        // No walk: the second arc follows the first straight away. Where they meet is
                        // a join like any other and is measured with them below (Sourcery on fork #455:
                        // left unmeasured, a sharp arc-to-arc join was taken as a wide turn).
                        joinFrom = cnt1 - 1;
                        joinTo = ytList.Count;
                        for (int a = 0; a < cnt2; cnt2--)
                        {
                            ytList.Add(ytList2[cnt2 - 1]);
                        }
                    }
                    else
                    {
                        Vec3 tPoint = new Vec3();
                        var walkLine = walked ?? input.BoundaryTurnLines[startClosestTurnPt.TurnLineNum].Points;
                        int turnCount = walkLine.Count;

                        // The turn line is walked the shorter way from the first arc to the second
                        // (ours). AgOpenGPS takes the way from the turn line's heading where the PASS
                        // crosses it, against the first arc's end (CYouTurn.cs:703-705), and the count
                        // of points the shorter way (CYouTurn.cs:737-749).
                        // Where the field ends in an acute corner the first arc, seated back from
                        // the end of the pass, meets the side's turn line, not the end's: the way
                        // read at the end's led into the corner, and the path came straight back
                        // out of it (a tester's field, 25 Nov 2026: 27 m into the tip and back).
                        bool walkForward = WalkTurnLineForward(walkLine, startClosestTurnPt, goalClosestTurnPt, out int loops);

                        if (walkForward)
                        {
                            for (int i = 0; i < loops; i++)
                            {
                                if ((startClosestTurnPt.TurnLineIndex + 1) >= turnCount) startClosestTurnPt.TurnLineIndex = -1;
                                tPoint = walkLine[startClosestTurnPt.TurnLineIndex + 1];
                                startClosestTurnPt.TurnLineIndex++;
                                if (startClosestTurnPt.TurnLineIndex >= turnCount)
                                    startClosestTurnPt.TurnLineIndex = 0;
                                ytList.Add(tPoint);
                            }
                        }
                        else
                        {
                            for (int i = 0; i < loops; i++)
                            {
                                tPoint = walkLine[startClosestTurnPt.TurnLineIndex];
                                startClosestTurnPt.TurnLineIndex--;
                                if (startClosestTurnPt.TurnLineIndex == -1)
                                    startClosestTurnPt.TurnLineIndex = turnCount - 1;
                                ytList.Add(tPoint);
                            }
                        }

                        int walkedTo = ytList.Count;
                        for (int a = 0; a < cnt2; cnt2--)
                        {
                            ytList.Add(ytList2[cnt2 - 1]);
                        }

                        // The walk along the outer turn line, with an arc's last and first point each
                        // side, bending tighter than the radius: no wide turn (the omega is tried
                        // instead). The rounding keeps the walk itself from bending tighter, but the
                        // arcs are seated against the turn line as it is, and an arc that reaches into a
                        // corner the rounding cuts off (its end outside the rounded line) is walked
                        // from on the line as it is, round that corner (Sourcery on fork #399: a 90°
                        // tip, a 4 m radius, the arc into the tip and the walk on round it bent at 2 m
                        // once smoothed). So are two arcs across from two pieces of the rounded line,
                        // a neck narrower than twice the radius between them (Sourcery on fork #417).
                        // That slice leaves the joins themselves out (their 2 m chords run off it), and
                        // a walk under 4 m long has no point measured in it at all: the joins are
                        // measured too, once the legs are on (below).
                        // Measured as it is and as it will be driven: the path is smoothed once it is made
                        // (SmoothYouTurn, 6 points), which pulls a bend a little inward (round the tip of
                        // WideTurnRoundTipTests the walk read 0.97 of the radius as built and 0.92 once
                        // smoothed), so a walk let through just above the limit was driven under it
                        // (Sourcery on fork #450).
                        // An obstacle's turn line is walked as it is, not rounded, and as built its corners
                        // read tighter than they are driven (0.84 to 0.9 of the radius in the tests, 1.3 and
                        // more once smoothed): it is held to the walk as it will be driven only (Sourcery on
                        // fork #507: an obstacle's walk was not measured at all, only its joins).
                        {
                            int from = Math.Max(0, cnt1 - 2), to = Math.Min(ytList.Count, walkedTo + 2);
                            double smoothed = TightestBendOnceSmoothed(ytList, from, to);
                            double bend = startClosestTurnPt.TurnLineNum == 0
                                ? Math.Min(FrontToolLine.TightestBend(ytList.GetRange(from, to - from)), smoothed)
                                : smoothed;
                            if (bend < FrontToolLine.TightestBendShare * input.TurnRadius)
                            {
                                FailCreate(acrossANeck
                                    ? $"wide turn: walked through a neck narrower than twice the radius, it bends at {bend:F1} m"
                                    : $"wide turn: the walk along the turn line from the arcs bends at {bend:F1} m, tighter than the radius");
                                return false;
                            }
                        }
                        joinFrom = cnt1 - 1;
                        joinTo = walkedTo;
                    }

                    // Too late to turn? The tractor within a few metres of where the pass crosses
                    // the turn line has reached the headland (as CompleteCurveTurn; the legs added
                    // next reach back towards it, so the path's first point is no measure).
                    if (Distance(startOfTurnPt.ClosePt, input.PivotPosition) < 3)
                    {
                        FailCreate("wide turn: the turn starts within 3 m of the tractor (too late)", TurnFailure.TooLate);
                        return false;
                    }

                    // The legs start where the arcs really are: the crossing indexes were walked
                    // inward until the arcs fit and the arcs then moved back out to the turn line.
                    inClosestTurnPt.CurveIndex = NearestIndex(input.GuidancePoints, ytList[0]);
                    outClosestTurnPt.CurveIndex = NearestIndex(nextCurve, ytList[ytList.Count - 1]);
                    if (!AddCurveSequenceLines(input)) return false;

                    // The joins of the walk to the arcs, on any turn line (an obstacle's too, walked as
                    // it is: Sourcery on fork #455), with the arcs and the legs along the two passes round
                    // them for the 2 m chords (FrontToolLine.TightestBendAt): an arc slid short has the
                    // chord in the leg, on a curve's bend too (Sourcery on fork #455), and a leg that
                    // ran off its pass's end is carried on straight. A join that can't be measured (NaN)
                    // or bends tighter than JoinBendShare of the radius makes no wide turn (Sourcery on
                    // fork #454). Not 0.9 there: the generator's raw joins of an arc to the line read
                    // 0.71 to 0.84 of the radius in turns the smoothing then drives at the radius (an
                    // obstacle's 0.76 to 1.06); the walks refused read 0.26 to 0.4.
                    if (joinFrom >= 0)
                    {
                        int shift = _entryLegPoints + 1;
                        double atJoins = FrontToolLine.TightestBendAt(WithStraightEnds(ytList, 3), joinFrom + shift, joinTo + shift);
                        if (!(atJoins >= JoinBendShare * input.TurnRadius))
                        {
                            FailCreate(double.IsNaN(atJoins)
                                ? "wide turn: the walk along the turn line is too short to measure where it joins the arcs"
                                : $"wide turn: the walk along the turn line joins the arcs bending at {atJoins:F1} m, tighter than the radius");
                            return false;
                        }

                        // And as they will be driven: smoothed, a join that reads over JoinBendShare as built
                        // can be driven tighter (Sourcery on fork #507: two arcs that meet with no walk had
                        // only the raw check). Over the arcs a few metres either side, so the 2 m chords reach
                        // across it. Held to the same share, not 0.9: the arcs themselves read 0.85 to 0.88 of
                        // the radius smoothed, and 0.9 refused every wide turn whose arcs meet.
                        foreach (int join in joinTo - joinFrom <= 1 ? new[] { joinFrom } : new[] { joinFrom, joinTo })
                        {
                            var (aroundFrom, aroundTo) = AroundJoin(ytList, join + shift - 1, JoinSmoothedReach);
                            double smoothedJoin = TightestBendOnceSmoothed(ytList, aroundFrom, aroundTo);
                            if (smoothedJoin < JoinBendShare * input.TurnRadius)
                            {
                                FailCreate($"wide turn: the walk along the turn line joins the arcs bending at {smoothedJoin:F1} m once smoothed, tighter than the radius");
                                return false;
                            }
                        }
                    }

                    double distance;
                    int cnt = ytList.Count;
                    for (int i = 1; i < cnt - 2; i++)
                    {
                        int j = i + 1;
                        if (j == cnt - 1) continue;
                        distance = DistanceSquared(ytList[i], ytList[j]);
                        if (distance > 1)
                        {
                            Vec3 pointB = new Vec3((ytList[i].Easting + ytList[j].Easting) / 2.0,
                                (ytList[i].Northing + ytList[j].Northing) / 2.0, ytList[i].Heading);
                            ytList.Insert(j, pointB);
                            cnt = ytList.Count;
                            i--;
                        }
                    }

                    cnt = ytList.Count;
                    Vec3[] arr = new Vec3[cnt];
                    cnt -= 2;
                    ytList.CopyTo(arr);
                    ytList.Clear();

                    for (int i = 2; i < cnt; i++)
                    {
                        Vec3 pt3 = arr[i];
                        pt3.Heading = Math.Atan2(arr[i + 1].Easting - arr[i - 1].Easting,
                            arr[i + 1].Northing - arr[i - 1].Northing);
                        if (pt3.Heading < 0) pt3.Heading += TWO_PI;
                        ytList.Add(pt3);
                    }

                    isOutOfBounds = false;
                    youTurnPhase = 10;
                    ytList2.Clear();
                    return true;
            }

            return true;
        }

        /// <summary>The index of the point in <paramref name="points"/> nearest to <paramref name="p"/>.</summary>
        private static int NearestIndex(List<Vec3> points, Vec3 p)
        {
            int best = 0;
            double bestSq = double.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                double dSq = DistanceSquared(points[i], p);
                if (dSq < bestSq) { bestSq = dSq; best = i; }
            }
            return best;
        }

        /// <summary>
        /// The offset from the base reference to the pass the turn lands on. The one formula every
        /// consumer of a pass uses: widthMinusOverlap × pathsAway + edge offset + nudge + the tool
        /// shift (PassGeometry), so the exit leg is byte-aligned with the cyan line and the line the
        /// tractor steers after the turn. The pass count comes from the planned turn's width
        /// (TurnOffset), not the skip setting: snake, alternative and skip-worked turns pick their
        /// own target pass, and skip-and-fill forces the skip to at least 1 (#411). With a tool
        /// offset the tractor steers beside the pass, on the other side after the turn (#446):
        /// TurnOffset is the tractor's sideways move, the passes apart plus twice the tool shift,
        /// signed in the turn direction (IsTurnLeft): negative when the tool offset carries the
        /// tractor's line to the other side.
        /// </summary>
        private static double NextPassDistAway(YouTurnCreationInput input)
        {
            double widthMinusOverlap = input.ToolWidth - input.ToolOverlap;
            double toolShift = input.IsHeadingSameWay ? input.ToolOffset : -input.ToolOffset;
            int side = (input.IsTurnLeft ^ input.IsHeadingSameWay) ? 1 : -1;
            int passes = input.TurnOffset != 0 && widthMinusOverlap > 0
                ? Math.Max(1, (int)Math.Round((input.TurnOffset - 2 * toolShift * side) / widthMinusOverlap))
                : input.RowSkipsWidth + 1;
            int passDelta = side * passes;
            return widthMinusOverlap * (input.HowManyPathsAway + passDelta) + input.PassEdgeOffset + input.NudgeDistance + toolShift;
        }

        private bool CreateKStyleTurnCurve(YouTurnCreationInput input, double turnOffset)
        {
            double pointSpacing = input.TurnRadius * 0.1;

            int turnIndex = input.IsPointInsideTurnArea(input.PivotPosition);
            if (input.MakeUTurnCounter < 4 || turnIndex != 0)
            {
                youTurnPhase = 0;
                return true;
            }

            if (!FindCurveTurnPoint(input, true))
            {
                FailCreate("K turn: no crossing of the turn line ahead", NoCrossingFailure(input));
                return false;
            }

            // Save a copy
            inClosestTurnPt = new TurnClosePoint(closestTurnPt);

            ytList.Clear();

            int count = input.IsHeadingSameWay ? -1 : 1;
            int curveIndex = inClosestTurnPt.CurveIndex + count;

            bool pointOutOfBnd = true;
            int stopIfWayOut = 0;

            double head = 0;

            while (pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;

                // Creates half a circle starting at the crossing point
                ytList.Clear();
                if (curveIndex >= input.GuidancePoints.Count || curveIndex < 0)
                {
                    FailCreate("K turn: the start index is off the pass");
                    return false;
                }
                Vec3 currentPos = input.GuidancePoints[curveIndex];

                curveIndex += count;

                if (!input.IsHeadingSameWay) currentPos.Heading += Math.PI;
                if (currentPos.Heading >= TWO_PI) currentPos.Heading -= TWO_PI;

                ytList.Add(currentPos);

                while (Math.Abs(ytList[0].Heading - currentPos.Heading) < 2.2)
                {
                    // Update the position of the car
                    currentPos.Easting += pointSpacing * Math.Sin(currentPos.Heading);
                    currentPos.Northing += pointSpacing * Math.Cos(currentPos.Heading);

                    // Which way are we turning?
                    double turnParameter = input.ArcTurnLeft ? -1.0 : 1.0;

                    // Update the heading
                    currentPos.Heading += (pointSpacing / input.TurnRadius) * turnParameter;

                    // Add the new coordinate to the path
                    ytList.Add(currentPos);
                }

                for (int i = 0; i < ytList.Count; i++)
                {
                    if (Blocked(input, ytList[i]))
                    {
                        pointOutOfBnd = true;
                        break;
                    }
                }
            }

            // Move out
            head = ytList[0].Heading;
            double cosHead = Math.Cos(head) * 0.1;
            double sinHead = Math.Sin(head) * 0.1;
            Vec3[] arr2 = new Vec3[ytList.Count];
            ytList.CopyTo(arr2);
            ytList.Clear();

            // Step 2 move the turn inside with steps of 0.1 meter
            int j = 0;
            pointOutOfBnd = false;

            while (!pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;

                for (int i = 0; i < arr2.Length; i++)
                {
                    arr2[i].Easting += sinHead;
                    arr2[i].Northing += cosHead;
                }

                for (j = 0; j < arr2.Length; j++)
                {
                    if (Blocked(input, arr2[j]))
                    {
                        pointOutOfBnd = true;
                        break;
                    }
                }

                if (stopIfWayOut == 300 || Distance(arr2[0], input.PivotPosition) < 6)
                {
                    // For some reason it doesn't go inside boundary, return empty list
                    return false;
                }
            }

            ytList.AddRange(arr2);

            // Add start extension from curve points
            curveIndex -= count;

            // Now we go the other way to turn round
            head = ytList[0].Heading;
            head -= Math.PI;
            if (head < -Math.PI) head += TWO_PI;
            if (head > Math.PI) head -= TWO_PI;

            if (head >= TWO_PI) head -= TWO_PI;
            else if (head < 0) head += TWO_PI;

            // Add the tail to first turn
            head = ytList[ytList.Count - 1].Heading;

            Vec3 pt = new Vec3();
            for (int i = 1; i <= (int)(3 * turnOffset); i++)
            {
                pt.Easting = ytList[ytList.Count - 1].Easting + (Math.Sin(head) * 0.5);
                pt.Northing = ytList[ytList.Count - 1].Northing + (Math.Cos(head) * 0.5);
                pt.Heading = 0;
                ytList.Add(pt);
            }

            // Leading in line of turn
            for (int i = 0; i < 4; i++)
            {
                ytList.Insert(0, input.GuidancePoints[curveIndex + i * count]);
            }

            // Fill in the gaps
            double distance;

            int cnt = ytList.Count;
            for (int i = 1; i < cnt - 2; i++)
            {
                j = i + 1;
                if (j == cnt - 1) continue;
                distance = DistanceSquared(ytList[i], ytList[j]);
                if (distance > 1)
                {
                    Vec3 pointB = new Vec3((ytList[i].Easting + ytList[j].Easting) / 2.0,
                        (ytList[i].Northing + ytList[j].Northing) / 2.0, ytList[i].Heading);

                    ytList.Insert(j, pointB);
                    cnt = ytList.Count;
                    i--;
                }
            }

            // Calculate line headings
            Vec3[] arr = new Vec3[ytList.Count];
            ytList.CopyTo(arr);
            ytList.Clear();

            for (int i = 0; i < arr.Length - 1; i++)
            {
                arr[i].Heading = Math.Atan2(arr[i + 1].Easting - arr[i].Easting, arr[i + 1].Northing - arr[i].Northing);
                if (arr[i].Heading < 0) arr[i].Heading += TWO_PI;
                ytList.Add(arr[i]);
            }

            isOutOfBounds = false;
            youTurnPhase = 10;

            return true;
        }

        #endregion


        #region Helper Methods - Turn Point Finding

        private bool FindCurveTurnPoint(YouTurnCreationInput input, bool useAlternateHeading)
        {
            // Find closest AB Curve point that will cross and go out of bounds
            int count = input.IsHeadingSameWay ? 1 : -1;
            int turnNum = 99;
            int j;

            closestTurnPt = new TurnClosePoint();

            bool loop = input.TrackMode == 32 || input.TrackMode == 64; // bndCurve or waterPivot

            // The end of the pass as the input found it (PassEnds.Find, the same end the state
            // machine measured its distance to); tried again with the turn lines moved in, seated
            // back from the end the first try found, at the moved line's crossing nearest to it
            // (see TurnLineEndIndex). The walk below is for an input without it.
            if (TurnLineEndOnRetry(input, count) is int end)
            {
                closestTurnPt.CurveIndex = end - count;
                closestTurnPt.TurnLineNum = turnNum = Math.Clamp(input.IsPointInsideTurnArea(input.GuidancePoints[end]),
                    0, input.BoundaryTurnLines.Count - 1);
                turnLineEndIndex = end;
                j = -1; // no search
            }
            else
                j = input.CurrentLocationIndex;

            // The end of the pass is the first point outside after the pass has been inside: the
            // tractor driving in over the turn line (the start of a job) is outside at first, and
            // the point under it is where the pass begins, not where it ends.
            bool seenInside = false;

            for (; j > 0 && j < input.GuidancePoints.Count; j += count)
            {
                if (j < 0)
                {
                    if (loop)
                    {
                        loop = false;
                        j = input.GuidancePoints.Count;
                        continue;
                    }
                    break;
                }
                else if (j >= input.GuidancePoints.Count)
                {
                    if (loop)
                    {
                        loop = false;
                        j = -1;
                        continue;
                    }
                    break;
                }

                int turnIndex = input.IsPointInsideTurnArea(input.GuidancePoints[j]);
                if (turnIndex == 0) seenInside = true;
                else if (seenInside)
                {
                    // A gap of the turn area the pass is driven across: the turn is beyond it.
                    int back = GapCrossingEnd(input.GuidancePoints, j, count);
                    if (back >= 0)
                    {
                        gapResumeIndex = back;
                        j = back;
                        continue;
                    }

                    // IsPointInsideTurnArea returns AgOpenGPS's values: 0 workable, -1 outside the
                    // outer turn line (turn line 0), k inside obstacle turn line k. The turn line to
                    // intersect is the one the curve crossed. Clamped into BoundaryTurnLines all the
                    // same, so any other non-zero flag means the outer one (a raw 1 with one turn
                    // line threw IndexOutOfRange).
                    int boundaryIndex = Math.Min(turnIndex, input.BoundaryTurnLines.Count - 1);
                    if (boundaryIndex < 0) boundaryIndex = 0;
                    closestTurnPt.CurveIndex = j - count;
                    closestTurnPt.TurnLineNum = boundaryIndex;
                    turnNum = boundaryIndex;
                    turnLineEndIndex = j;
                    break;
                }
            }

            if (turnNum < 0)
            {
                closestTurnPt.TurnLineNum = 0;
                turnNum = 0;
            }
            else if (turnNum == 99)
            {
                // Curve does not cross a boundary
                return false;
            }

            if (closestTurnPt.CurveIndex == -1)
            {
                return false;
            }

            // Find exact intersection with turn line (including closing segment)
            var turnLinePoints = input.BoundaryTurnLines[turnNum].Points;
            for (int i = 0; i < turnLinePoints.Count; i++)
            {
                int nextI = (i + 1) % turnLinePoints.Count;  // Wrap around for closing segment
                int res = GetLineIntersection(
                        turnLinePoints[i].Easting,
                        turnLinePoints[i].Northing,
                        turnLinePoints[nextI].Easting,
                        turnLinePoints[nextI].Northing,

                        input.GuidancePoints[closestTurnPt.CurveIndex].Easting,
                        input.GuidancePoints[closestTurnPt.CurveIndex].Northing,
                        input.GuidancePoints[closestTurnPt.CurveIndex + count].Easting,
                        input.GuidancePoints[closestTurnPt.CurveIndex + count].Northing,

                         ref iE, ref iN);

                if (res == 1)
                {
                    var closePt = closestTurnPt.ClosePt;
                    closePt.Easting = iE;
                    closePt.Northing = iN;

                    if (useAlternateHeading)
                    {
                        double hed = Math.Atan2(turnLinePoints[nextI].Easting - turnLinePoints[i].Easting,
                            turnLinePoints[nextI].Northing - turnLinePoints[i].Northing);
                        if (hed < 0) hed += TWO_PI;
                        closePt.Heading = hed;
                        closestTurnPt.ClosePt = closePt;
                        closestTurnPt.TurnLineIndex = i;
                    }
                    else
                    {
                        closePt.Heading = input.GuidancePoints[closestTurnPt.CurveIndex].Heading;
                        closestTurnPt.ClosePt = closePt;
                        closestTurnPt.TurnLineIndex = i;
                        closestTurnPt.TurnLineNum = turnNum;
                        closestTurnPt.TurnLineHeading = turnLinePoints[i].Heading;
                        if (!input.IsHeadingSameWay && closestTurnPt.CurveIndex > 0) closestTurnPt.CurveIndex--;
                    }
                    break;
                }
            }

            return closestTurnPt.TurnLineIndex != -1 && closestTurnPt.CurveIndex != -1;
        }

        /// <summary>
        /// The end of the pass from <see cref="YouTurnCreationInput.TurnLineEndIndex"/>: on a first
        /// try the end itself (its point outside, the one before it inside); on a try with the turn
        /// lines moved in, walking back from the end the first try found towards the tractor, the
        /// first point of the run of points outside the moved turn area that reaches that end. Null
        /// without the index, or when that end is not ahead on this pass or not outside the turn area.
        /// The moved line only seats the turn further back. Where the fence comes in beside the pass
        /// (a narrowing of the field the pass runs past, inside the turn line all the way), the line
        /// moved in crosses the pass there, and the first crossing ahead was that one: a field with an
        /// 8 m boom near a hard fence at the far end had its turn line moved in 5 m, and the turn was
        /// made 260 m before the end, beside the narrowing, landing on the next pass 16 m after its
        /// edge entered the crop, which was never worked.
        /// </summary>
        private static int? TurnLineEndOnRetry(YouTurnCreationInput input, int count)
        {
            if (input.TurnLineEndIndex is not int end) return null;
            var pts = input.GuidancePoints;
            int from = input.CurrentLocationIndex;
            if (end <= 0 || end >= pts.Count || (end - from) * count <= 0) return null;
            if (input.IsPointInsideTurnArea(pts[end]) == 0) return null;
            int j = end;
            while (j != from && j - count > 0 && j - count < pts.Count && input.IsPointInsideTurnArea(pts[j - count]) != 0)
                j -= count;
            return j;
        }

        /// <summary>
        /// A point of a turn being laid out that a turn may not have: inside a turn line, or
        /// in the room kept round a Go around obstacle (<see cref="YouTurnCreationInput.IsPointBlockedForTurn"/>).
        /// </summary>
        /// <summary>The slide allowed to <see cref="MoveTurnInsideTurnLine"/>: from the seated arc back
        /// to the crossing the arc was walked in from, plus a guidance step or two.</summary>
        private static double SlideBound(List<Vec3> seated, TurnClosePoint crossing) =>
            seated.Count == 0 ? 0 : Distance(seated[0], crossing.ClosePt) + 3.0;

        private static bool Blocked(YouTurnCreationInput input, Vec3 point) =>
            input.IsPointBlockedForTurn?.Invoke(point) ?? (input.IsPointInsideTurnArea(point) != 0);

        /// <summary>
        /// The tightest bend of <paramref name="path"/>'s points <paramref name="from"/> to
        /// <paramref name="to"/> (not included) as the turn is driven: with a point at least every
        /// metre, as the generator leaves the path once it is checked (the halving below), but on a
        /// stretch longer than <see cref="DenseUpTo"/> only over its first and last
        /// <see cref="DenseEnds"/> m (its middle is a straight line, which the smoothing keeps one), and
        /// smoothed (<see cref="TurnPathSmoothing.SmoothYouTurn"/> with 6 points, which drops the
        /// first point), measured as <see cref="FrontToolLine.TightestBend"/> does over that stretch.
        /// Smoothed with the points as sparse as built, a rounded corner of the turn line (a point
        /// every 2 to 3 m) read far tighter than it is driven.
        /// </summary>
        internal static double TightestBendOnceSmoothed(List<Vec3> path, int from, int to)
        {
            var dense = new List<Vec3>(path.Count * 2);
            int denseFrom = 0, denseTo = -1;
            for (int i = 0; i < path.Count; i++)
            {
                if (i == from) denseFrom = dense.Count;
                if (i == to) denseTo = dense.Count;
                dense.Add(path[i]);
                if (i + 1 == path.Count) break;
                double length = Distance(path[i], path[i + 1]);
                if (length > DenseUpTo)
                {
                    // A long straight: a point every metre over its first and last DenseEnds only. Its
                    // middle is a line, which the smoothing leaves a line (a moving average of points in
                    // order along a line stays in order on it), so nothing is measured there; points all
                    // along it made a field with a long edge (a shared field's outline is any finite
                    // coordinates) ask for millions of them (Sourcery on fork #507).
                    for (int k = 1; k <= DenseEnds; k++) dense.Add(Along(path[i], path[i + 1], k / length));
                    for (int k = DenseEnds; k >= 1; k--) dense.Add(Along(path[i], path[i + 1], 1 - k / length));
                    continue;
                }
                int parts = 1;
                while (length / parts > 1) parts *= 2;
                for (int k = 1; k < parts; k++) dense.Add(Along(path[i], path[i + 1], (double)k / parts));
            }
            if (denseTo < 0) denseTo = dense.Count;
            int count = dense.Count;
            TurnPathSmoothing.SmoothYouTurn(dense, 6);
            if (dense.Count == count) return FrontToolLine.TightestBend(dense.GetRange(denseFrom, denseTo - denseFrom)); // too short to smooth
            int a = Math.Max(0, denseFrom - 1), b = Math.Min(dense.Count, denseTo - 1);
            return b - a < 3 ? double.PositiveInfinity : FrontToolLine.TightestBend(dense.GetRange(a, b - a));
        }

        /// <summary>The longest stretch <see cref="TightestBendOnceSmoothed"/> lays a point every metre or
        /// less all along, m; a longer one gets them over its first and last <see cref="DenseEnds"/> m only.</summary>
        internal const double DenseUpTo = 64;

        /// <summary>How far along the arcs either side of a join of two arcs is measured, m: the 2 m chords
        /// of <see cref="FrontToolLine.TightestBend"/> and the smoothing's few points reach across it.</summary>
        private const double JoinSmoothedReach = 4.0;

        /// <summary>The points of <paramref name="path"/> from <paramref name="metres"/> before its point
        /// <paramref name="join"/> to <paramref name="metres"/> after it (the end not included).</summary>
        private static (int From, int To) AroundJoin(List<Vec3> path, int join, double metres)
        {
            int from = join, to = join;
            for (double d = 0; from > 0 && d < metres; from--) d += Distance(path[from - 1], path[from]);
            for (double d = 0; to < path.Count - 1 && d < metres; to++) d += Distance(path[to], path[to + 1]);
            return (from, to + 1);
        }

        private const int DenseEnds = 8;

        private static Vec3 Along(Vec3 a, Vec3 b, double t) =>
            new(a.Easting + (b.Easting - a.Easting) * t, a.Northing + (b.Northing - a.Northing) * t, a.Heading);

        /// <summary>
        /// <paramref name="path"/> with a point <paramref name="metres"/> on straight past each end, the
        /// way the path runs there: a wide turn's leg that ran off its pass's end before a chord's length
        /// (the chords of <see cref="FrontToolLine.TightestBendAt"/> reach into the legs) is carried on
        /// straight. An end with no second point apart from it is repeated, so the path's points are
        /// always one further on.
        /// </summary>
        private static List<Vec3> WithStraightEnds(List<Vec3> path, double metres)
        {
            var result = new List<Vec3>(path.Count + 2);
            if (path.Count == 0) return result;
            result.Add(Away(path, 0, 1) ?? path[0]);
            result.AddRange(path);
            result.Add(Away(path, path.Count - 1, -1) ?? path[^1]);
            return result;

            Vec3? Away(List<Vec3> line, int end, int step)
            {
                var e = line[end];
                for (int i = end + step; i >= 0 && i < line.Count; i += step)
                {
                    double dE = e.Easting - line[i].Easting, dN = e.Northing - line[i].Northing, d = Math.Sqrt(dE * dE + dN * dN);
                    if (d > 0.01) return new Vec3(e.Easting + dE / d * metres, e.Northing + dN / d * metres, e.Heading);
                }
                return null;
            }
        }

        /// <summary>
        /// The tightest bend, as a share of the turn radius, a wide turn's raw path may make where the
        /// walk along the turn line joins its arcs (before the smoothing; <see cref="FrontToolLine.TightestBendAt"/>).
        /// </summary>
        internal const double JoinBendShare = 0.5;

        /// <param name="maxSlide">How far (m) the turn may be slid forward to touch the turn line. The
        /// arc was seated at most a guidance step short of a place where it was blocked, so the slide
        /// is short; one that goes on is sliding along a heading the pass does not keep (an arc seated
        /// inside a Go around bend, slid along the bend's heading for 127 m until it met the field's
        /// edge, planned a turn in the next field). Over the bound the turn is given up (an empty list).</param>
        private List<Vec3> MoveTurnInsideTurnLine(YouTurnCreationInput input, List<Vec3> uTurnList, double head, bool deleteSecondHalf, bool invertHeading,
            double maxSlide = double.PositiveInfinity)
        {
            // Step 1 make array out of the list so that we can modify the position
            double cosHead = Math.Cos(head);
            double sinHead = Math.Sin(head);
            int cnt = uTurnList.Count;
            Vec3[] arr2 = new Vec3[cnt];
            uTurnList.CopyTo(arr2);
            uTurnList.Clear();

            semiCircleIndex = -1;
            // Step 2 move the turn inside with steps of 1 meter
            bool pointOutOfBnd = isOutOfBounds;
            int j = 0;
            int stopIfWayOut = 0;
            while (pointOutOfBnd)
            {
                stopIfWayOut++;
                pointOutOfBnd = false;

                for (int i = 0; i < cnt; i++)
                {
                    arr2[i].Easting -= sinHead;
                    arr2[i].Northing -= cosHead;
                }

                for (; j < cnt; j += 1)
                {
                    if (Blocked(input, arr2[j]))
                    {
                        pointOutOfBnd = true;
                        if (j > 0) j--;
                        break;
                    }
                }

                double distToVehicle = Distance(arr2[0], input.PivotPosition);
                if (stopIfWayOut == 1000 || distToVehicle < 3)
                {
                    // For some reason it doesn't go inside boundary, return empty list
                    return uTurnList;
                }
            }

            // Step 3, we are now inside turnline, move the turn forward until it hits the turnfence in steps of 0.1 meters
            double slid = 0;
            while (!pointOutOfBnd)
            {
                slid += 0.1;
                if (slid > maxSlide)
                {
                    _logger.LogDebug("[YouTurn] The turn slid {S:F1} m without touching the turn line; no turn there.", slid);
                    return uTurnList;
                }
                for (int i = 0; i < cnt; i++)
                {
                    arr2[i].Easting += (sinHead * 0.1);
                    arr2[i].Northing += (cosHead * 0.1);
                }

                for (int a = 0; a < cnt; a++)
                {
                    if (Blocked(input, arr2[a]))
                    {
                        semiCircleIndex = a;
                        pointOutOfBnd = true;
                        break;
                    }
                }
            }

            // Step 4, Should we delete the points after the one that is outside? and where the points made in the wrong direction?
            for (int i = 0; i < cnt; i++)
            {
                if (i == semiCircleIndex && deleteSecondHalf)
                    break;
                if (invertHeading) arr2[i].Heading += Math.PI;
                if (arr2[i].Heading >= TWO_PI) arr2[i].Heading -= TWO_PI;
                else if (arr2[i].Heading < 0) arr2[i].Heading += TWO_PI;
                uTurnList.Add(arr2[i]);
            }

            // We have successfully moved the turn inside
            isOutOfBounds = false;

            return uTurnList;
        }

        // How many points the entry leg put before the first arc in the last AddCurveSequenceLines.
        private int _entryLegPoints;

        private bool AddCurveSequenceLines(YouTurnCreationInput input)
        {
            // Leg length in METRES (user's UTurnExtension, or a headland-derived default).
            double legLength;
            if (input.LegLength > 0)
            {
                legLength = input.LegLength;
            }
            else
            {
                legLength = input.HeadlandWidth * input.YouTurnLegExtensionMultiplier;
                double minLegLength = input.TurnRadius * 2.0;
                if (legLength < minLegLength) legLength = minLegLength;
            }

            bool sameWay = input.IsHeadingSameWay;

            // Entry leg: walk the current pass inward from the arc start for legLength METRES.
            arcStart = ytList[0];
            int before = ytList.Count;
            WalkLegByDistance(input.GuidancePoints, ytList[0], inClosestTurnPt.CurveIndex,
                sameWay ? -1 : 1, legLength, insertFront: true);
            _entryLegPoints = ytList.Count - before;

            // Exit leg: walk the destination pass outward from the arc end for legLength METRES.
            // An open turn for a trailed implement ends further along the next pass than a turn
            // planned for the tractor (Shape.RunsOn), so its leg is shorter by that much, never under
            // the straight the line needs to take over on: the path ends where the planned turn's
            // does, with the operator's extension or with the leg worked out above (extension 0).
            landing = ytList[ytList.Count - 1];
            bool outSameWay = isOutSameCurve ? !sameWay : sameWay;
            double exitLeg = input.OpenShape is { } openShape
                ? Math.Max(Models.Tool.TrailedExitSwing.LegAfter, legLength - openShape.RunsOn)
                : Math.Max(legLength, input.MinExitLegLength);
            WalkLegByDistance(nextCurve, ytList[ytList.Count - 1], outClosestTurnPt.CurveIndex,
                outSameWay ? -1 : 1, exitLeg, insertFront: false);

            return true;
        }

        /// <summary>
        /// Appends/prepends points along <paramref name="points"/> starting at
        /// <paramref name="start"/>/<paramref name="idx"/> until <paramref name="length"/>
        /// METRES have been covered (interpolating the final point), then stops. Mirrors
        /// AgOpen/Twol AddCurveSequenceLines: walks by accumulated DISTANCE, not a fixed point
        /// count — so the leg is the right length regardless of curve point spacing (a 2 m
        /// densified AB line and a 1 m curve both yield a legLength-metre leg). Stops cleanly
        /// if it runs off the end rather than failing the whole turn.
        /// </summary>
        private void WalkLegByDistance(List<Vec3> points, Vec3 start, int idx, int step,
            double length, bool insertFront)
        {
            if (points == null || points.Count == 0) return;
            // The arc was seated by MoveTurnInsideTurnLine after the curve index was taken, so
            // the nearest curve point can lie beyond the seated arc start (or end): a leg
            // beginning there doubled back up to a metre into the arc, a fold the path kept.
            // Skip the points that lie behind the start, against the direction the leg walks.
            while (idx >= 0 && idx < points.Count && idx + step >= 0 && idx + step < points.Count)
            {
                double walkE = points[idx + step].Easting - points[idx].Easting;
                double walkN = points[idx + step].Northing - points[idx].Northing;
                double toE = points[idx].Easting - start.Easting;
                double toN = points[idx].Northing - start.Northing;
                if (toE * walkE + toN * walkN >= 0) break;
                idx += step;
            }
            double distSoFar = 0;
            Vec3 point = start;
            while (true)
            {
                if (idx < 0 || idx >= points.Count) return; // ran off the end — stop the leg
                double dE = point.Easting - points[idx].Easting;
                double dN = point.Northing - points[idx].Northing;
                double seg = Math.Sqrt(dE * dE + dN * dN);

                if (distSoFar + seg > length)
                {
                    double f = (length - distSoFar) / seg;
                    var p = new Vec3(point.Easting - dE * f, point.Northing - dN * f, point.Heading);
                    if (insertFront) ytList.Insert(0, p); else ytList.Add(p);
                    return;
                }

                distSoFar += seg;
                var q = new Vec3(points[idx].Easting, points[idx].Northing, points[idx].Heading);
                if (insertFront) ytList.Insert(0, q); else ytList.Add(q);
                point = points[idx];
                idx += step;
            }
        }

        private List<Vec3> BuildNewOffsetCurveList(YouTurnCreationInput input, double distAway)
        {
            // The destination pass for the exit leg. Mirrors AgOpen CABCurve.BuildNewOffsetList:
            // always offset the BASE reference curve by distAway (which already folds in
            // HowManyPathsAway/row-skips), NOT the current pass — offsetting the current pass
            // would double-count the path-away offset.
            var reference = input.ReferenceCurvePoints != null && input.ReferenceCurvePoints.Count > 1
                ? input.ReferenceCurvePoints
                : input.GuidancePoints;

            if (reference == null || reference.Count < 2)
                return new List<Vec3>();

            // Offset the NON-extended base, then extend the result — same order as the current
            // pass, so the exit leg's in-field portion matches the next guidance line exactly
            // (seamless turn→track handoff) while the tangent extension lets the curve reach
            // the arc end near the boundary. The shared pass routine (CurveProcessing.CurvePass /
            // ExtendPass): empty where the offset removes the whole pass, no tail at an end it
            // removed (#694). Bent round its Go around obstacles as the pipeline will steer it, so
            // the exit leg lands on the line that is driven.
            var made = CurveProcessing.CurvePass(reference, distAway);
            var pass = made.Points;
            _straightDestination = pass;
            if (input.BendPass != null) pass = input.BendPass(distAway, pass);
            _bentDestination = pass;
            _destinationEnds = (made.PercentRemoved, made.StartKept, made.EndKept, made.StartIsEnd, made.EndIsEnd);
            _destinationWithRunOn = null;
            return CurveProcessing.ExtendPassForTurn((pass, made.PercentRemoved, made.StartKept, made.EndKept, made.StartIsEnd, made.EndIsEnd));
        }

        // The destination pass of the last build, straight and bent round its Go around obstacles
        // (the same list when nothing bends it), for LandsOnBend.
        private List<Vec3>? _straightDestination, _bentDestination;

        // What CurvePass said of the destination pass's ends, and the pass with its run-on past them,
        // made when it is asked for (LastDestinationPass).
        private (double PercentRemoved, bool StartKept, bool EndKept, bool StartIsEnd, bool EndIsEnd) _destinationEnds;
        private List<Vec3>? _destinationWithRunOn;

        /// <summary>
        /// The pass the turn last built lands on, as it is steered after the turn: bent round its Go
        /// around obstacles, straight through one it has no room to go round, which is turned at,
        /// and with the run-on past each end the turn was built on (a turn may end on it, and a
        /// curve that stops in the field is driven on along it). A list of its own, made when first
        /// asked for. Null when the last build made no next pass. Fork only.
        /// </summary>
        public IReadOnlyList<Vec3>? LastDestinationPass =>
            _bentDestination == null
                ? null
                : _destinationWithRunOn ??= CurveProcessing.ExtendPassForTurn((_bentDestination, _destinationEnds.PercentRemoved,
                    _destinationEnds.StartKept, _destinationEnds.EndKept, _destinationEnds.StartIsEnd, _destinationEnds.EndIsEnd));

        /// <summary>
        /// Whether a created path lands on a bend of the next pass, that pass having been bent round
        /// a Go around obstacle: its last point is more than half a metre off the straight next pass,
        /// and the arc does not land where the bend has not yet taken the bent pass off the straight
        /// one (<see cref="LandsBeforeBend"/>). Landed there, the exit leg follows the bent pass round
        /// the obstacle, as the line is steered after the turn, and its end lies on the bend
        /// (<paramref name="exitOnBend"/>, also for an end less than half a metre off the straight
        /// pass: from the landing on, the path is held to what the exit is held to, the bend's margin
        /// and not a turn's room); <paramref name="endDeviation"/> is the bent pass's angle to the
        /// straight one there, radians, signed as <see cref="DeviationFromStraight"/>.
        /// </summary>
        private bool LandsOnBend(IReadOnlyList<Vec3> path, Vec3? landing, double turnRadius, out double offStraight,
            out double endDeviation, out bool exitOnBend)
        {
            offStraight = 0;
            endDeviation = 0;
            exitOnBend = false;
            var line = _straightDestination;
            var bent = _bentDestination;
            if (path.Count == 0 || line == null || line.Count < 2 || bent == null || bent.Count < 2 || ReferenceEquals(line, bent))
                return false;
            Vec3 end = path[^1];
            offStraight = DistanceToLine(line, end, out _);
            // Ended on the straight pass with no bend just past the end: as without a bend.
            if (offStraight <= BendOffPass && !BendJustPast(path, line, bent)) return false;
            // The exit leg walks the bent pass: its end is on it, at an angle to the straight pass that
            // the turn's shape is judged against.
            if (landing is { } at && LandsBeforeBend(path, line, bent, at, turnRadius)
                && DistanceToLine(bent, end, out double bentHeading) <= LandingOffLine)
            {
                endDeviation = DeviationFromStraight(line, end, bentHeading);
                exitOnBend = true;
                return false;
            }
            return offStraight > LandingOffLine;
        }

        /// <summary>
        /// Whether the bent next pass leaves the straight one within <see cref="ExitReach"/> past the
        /// end of <paramref name="path"/>, which ends on the straight stretch before the bend: the exit
        /// the turn is held to runs onto the bend.
        /// </summary>
        private static bool BendJustPast(IReadOnlyList<Vec3> path, List<Vec3> line, List<Vec3> bent)
        {
            if (path.Count < 2) return false;
            Vec3 a = path[^2], b = path[^1];
            double de = b.Easting - a.Easting, dn = b.Northing - a.Northing, len = Math.Sqrt(de * de + dn * dn);
            if (len < 1e-6) return false;
            foreach (var p in OnAlong(bent, b, de / len, dn / len, ExitReach))
                if (DistanceToLine(line, p, out _) > BendOffPass) return true;
            return false;
        }

        /// <summary>
        /// The next pass as it is steered after the turn, bent round its Go around obstacles, when the
        /// path ends on it: the exit past the path's end is looked at along it (<see cref="ClearsTurnObstacles"/>),
        /// not straight on, since a bend that starts just past the end takes the tractor round the
        /// obstacle. Looked at straight on, a turn ending a few metres before such a bend ran into the
        /// obstacle and was seated back until its end was on the bend. Null when the next pass has no
        /// bend or the path does not end on it. Fork only.
        /// </summary>
        private List<Vec3>? ExitLineFor(IReadOnlyList<Vec3> path)
        {
            var bent = _bentDestination;
            if (path.Count == 0 || bent == null || bent.Count < 2 || ReferenceEquals(bent, _straightDestination)) return null;
            return DistanceToLine(bent, path[^1], out _) <= LandingOffLine ? bent : null;
        }

        // How far a turn's end may be off the line it lands on (m), and how far off the bent next pass
        // a turn may land and be landed before its bend (LandsBeforeBend), m.
        private const double LandingOffLine = 0.5;
        private const double LandingOffBend = 0.3;

        // How far either side of where it lands the path's bend is measured (LandsBeforeBend), m.
        private const double LandingBendReach = 4.0;

        /// <summary>
        /// Whether the arc lands on the next pass where its Go around bend has not yet taken it off the
        /// straight pass (within <see cref="LandingOffBend"/> of both the bent pass and the straight one
        /// at <paramref name="at"/>: landed on the bend's slope, already off the straight pass, it is a
        /// turn onto the bend, Sourcery on fork #472), and the path, smoothed, joins the bent pass there
        /// no tighter than the wide turn's joins (<see cref="JoinBendShare"/> of the turn radius, over
        /// <see cref="LandingBendReach"/> either side of the landing): the arc lands square to the
        /// straight pass, and the bend leaving it there turns the exit leg a little at once. On the
        /// bend's slope the arc lands metres beside the bent pass, and the exit leg joined it at an angle
        /// (P12 of the Go around plan). Judged by where the path ended, a tree on the next pass 20 m
        /// before the turn line seated the turn onto it 8.5 m back and left 20 m of the pass to do,
        /// though the turn landed where the bend round the tree only starts (a tester's field,
        /// Eucaliptal, 3 Dec 2026: a 3 m trailed drill, four rows skipped). Fork only.
        /// </summary>
        private static bool LandsBeforeBend(IReadOnlyList<Vec3> path, List<Vec3> line, List<Vec3> bent, Vec3 at, double turnRadius)
        {
            if (DistanceToLine(bent, at, out _) > LandingOffBend || DistanceToLine(line, at, out _) > LandingOffBend) return false;
            int k = PassEnds.NearestIndex(path, at.Easting, at.Northing);
            int from = k, to = k;
            for (double back = 0; from > 0 && back < LandingBendReach; from--) back += Distance(path[from - 1], path[from]);
            for (double on = 0; to < path.Count - 1 && on < LandingBendReach; to++) on += Distance(path[to], path[to + 1]);
            double joins = FrontToolLine.TightestBendAt(path, from, to);
            return joins >= JoinBendShare * turnRadius;
        }

        // The distance from a point to a polyline, and the heading of the segment nearest it.
        private static double DistanceToLine(IReadOnlyList<Vec3> line, Vec3 p, out double heading)
        {
            double best = double.MaxValue;
            heading = 0;
            for (int i = 1; i < line.Count; i++)
            {
                double d = GeometryMath.PointToSegmentDistance(p.Easting, p.Northing,
                    line[i - 1].Easting, line[i - 1].Northing, line[i].Easting, line[i].Northing);
                if (d >= best) continue;
                best = d;
                heading = Math.Atan2(line[i].Easting - line[i - 1].Easting, line[i].Northing - line[i - 1].Northing);
            }
            return best;
        }

        private void FindInnerTurnPoints(Vec3 fromPt, double heading, TurnClosePoint turnPt, bool isSameWay, List<Vec3>? line = null)
        {
            double sin = Math.Sin(heading);
            double cos = Math.Cos(heading);
            closestTurnPt = new TurnClosePoint();

            int bndNum = turnPt.TurnLineNum;
            if (bndNum < 0 || bndNum >= _currentInput.BoundaryTurnLines.Count) return;

            var turnLine = line ?? _currentInput.BoundaryTurnLines[bndNum].Points;

            // The crossing nearest the arc's end. AgOpenGPS takes the first segment in the turn
            // line's order, which is the only one for a ray across the outer turn line of a field
            // without bays; a ray across an obstacle's turn line meets it twice, on the near side
            // and on the far one, and the far side's crossing walked the turn round the obstacle.
            double best = double.MaxValue;
            for (int i = 0; i < turnLine.Count; i++)
            {
                int nextI = (i + 1) % turnLine.Count;  // Wrap around for closing segment
                int res = GetLineIntersection(
                    fromPt.Easting, fromPt.Northing,
                    fromPt.Easting + (sin * 1000), fromPt.Northing + (cos * 1000),
                    turnLine[i].Easting, turnLine[i].Northing,
                    turnLine[nextI].Easting, turnLine[nextI].Northing,
                    ref iE, ref iN);
                if (res != 1) continue;

                double d = (iE - fromPt.Easting) * (iE - fromPt.Easting) + (iN - fromPt.Northing) * (iN - fromPt.Northing);
                if (d >= best) continue;
                best = d;
                var closePt = closestTurnPt.ClosePt;
                closePt.Easting = iE;
                closePt.Northing = iN;
                closestTurnPt.ClosePt = closePt;
                closestTurnPt.TurnLineNum = bndNum;
                // A segment is named by its first point in the line's order, whichever way the
                // turn then walks the line (isSameWay), as AgOpenGPS names it both ways.
                closestTurnPt.TurnLineIndex = i;
            }
        }

        /// <summary>
        /// The outer turn line as the wide turn walks it between its two arcs: its outside corners
        /// rounded to the turn radius (<see cref="IPolygonOffsetService.RoundOutsideCorners"/>), so
        /// the walk bends no tighter than a turn of that radius, and it only ever moves inward, into
        /// the turn area. Null for an obstacle's turn line (walked as it is: its corners are the
        /// area's inside corners). Where a part of the turn area narrower than twice the radius (a
        /// neck) cuts the rounding in pieces, the piece both arcs are across from, the nearest to
        /// them; when no piece is across from both, null with <paramref name="acrossANeck"/> set: the
        /// turn line as it is is walked through the neck, and the caller makes no wide turn where that
        /// walk bends tighter than the radius (Sourcery on fork #417). Taken as
        /// null for any neck, the whole field was walked corner to corner: a tester's field with a
        /// neck somewhere had the turn round its tip at 135° in 3 m as before the rounding (the farm
        /// job harness, R36, night of 30 Nov 2026). The pieces are kept for the line and the radius
        /// they were made for: a turn is built many times over in one plan.
        /// </summary>
        private List<Vec3>? WalkedTurnLine(YouTurnCreationInput input, Vec3 firstArcEnd, double firstHeading,
            TurnClosePoint inPt, Vec3 secondArcEnd, double secondHeading, TurnClosePoint outPt, bool firstSameWay,
            out bool acrossANeck)
        {
            acrossANeck = false;
            int turnLineNum = inPt.TurnLineNum;
            if (turnLineNum != 0 || input.BoundaryTurnLines.Count == 0) return null;
            var line = input.BoundaryTurnLines[0].Points;
            if (line.Count < 3 || input.TurnRadius < 0.5) return null;
            if (!ReferenceEquals(line, _walkedFor) || _walkedCount != line.Count || _walkedRadius != input.TurnRadius)
            {
                // Built aside and kept with its key only once whole: a throw part way leaves the last
                // line's pieces under the last line's key, never a part of them under this one's.
                var pieces = new List<List<Vec3>>();
                foreach (var piece in _polygonOffsetService.RoundOutsideCorners(
                    line.Select(p => new Vec2(p.Easting, p.Northing)).ToList(), input.TurnRadius))
                {
                    if (piece.Count >= 3) pieces.Add(_polygonOffsetService.CalculatePointHeadings(piece));
                }
                _walked = pieces;
                _walkedFor = line;
                _walkedCount = line.Count;
                _walkedRadius = input.TurnRadius;
                if (_walked.Count != 1)
                    _logger.LogDebug("[YouTurn] The turn line rounded to {R:F1} m is {N} pieces (a neck narrower than twice the radius)",
                        input.TurnRadius, _walked.Count);
            }
            if (_walked.Count == 1) return _walked[0];

            List<Vec3>? best = null;
            double nearest = double.PositiveInfinity;
            foreach (var piece in _walked)
            {
                FindInnerTurnPoints(firstArcEnd, firstHeading, inPt, firstSameWay, piece);
                if (closestTurnPt.TurnLineIndex < 0) continue;
                double d = Distance(firstArcEnd, closestTurnPt.ClosePt);
                FindInnerTurnPoints(secondArcEnd, secondHeading, outPt, !firstSameWay, piece);
                if (closestTurnPt.TurnLineIndex < 0) continue;
                d += Distance(secondArcEnd, closestTurnPt.ClosePt);
                if (d < nearest) { nearest = d; best = piece; }
            }
            acrossANeck = best == null && _walked.Count > 1;
            return best;
        }

        private List<Vec3>? _walkedFor;
        private int _walkedCount;
        private double _walkedRadius;
        private List<List<Vec3>> _walked = new();

        /// <summary>
        /// Which way to walk a closed turn line from <paramref name="from"/> to <paramref name="to"/>
        /// (each on the segment that starts at its <see cref="TurnClosePoint.TurnLineIndex"/>): the
        /// way that is shorter along the line. <paramref name="points"/> is how many of the line's
        /// points the walk passes: forward from <c>from</c>'s index + 1 to <c>to</c>'s index, back
        /// from <c>from</c>'s index to <c>to</c>'s index + 1.
        /// </summary>
        private static bool WalkTurnLineForward(IReadOnlyList<Vec3> line, TurnClosePoint from, TurnClosePoint to, out int points)
        {
            int n = line.Count, a = from.TurnLineIndex, b = to.TurnLineIndex;
            int forwardPoints = ((b - a) % n + n) % n;
            int backPoints = ((a - b) % n + n) % n;

            double forward = 0, back = 0;
            Vec3 at = from.ClosePt;
            for (int k = 1; k <= forwardPoints; k++)
            {
                var p = line[(a + k) % n];
                forward += GeometryMath.Distance(at, p);
                at = p;
            }
            forward += GeometryMath.Distance(at, to.ClosePt);
            at = from.ClosePt;
            for (int k = 0; k < backPoints; k++)
            {
                var p = line[((a - k) % n + n) % n];
                back += GeometryMath.Distance(at, p);
                at = p;
            }
            back += GeometryMath.Distance(at, to.ClosePt);

            bool walkForward = forward <= back;
            points = walkForward ? forwardPoints : backPoints;
            return walkForward;
        }

        private bool FindCurveOutTurnPoint(List<Vec3> nextCurve, TurnClosePoint startPt, bool isTurnLineSameWay)
        {
            int count = _currentInput.IsHeadingSameWay ? 1 : -1;
            int turnNum = 99;

            closestTurnPt = new TurnClosePoint();

            // Abreast of the tractor the next pass can be outside the field: rows skipped, a field
            // narrowing toward this end (#544). Walk on to where it comes in; the crossing is
            // where it leaves again. Without this the first point counted as the crossing, no
            // turn-line segment met it, and the omega was built instead.
            // With more rows skipped the next pass can end before the tractor's place, where the
            // field narrows toward this end (#577): nothing ahead is inside, so walk back to its
            // nearest part inside and take the crossing from there. AgOpenGPS starts at the
            // tractor's index too; its omega fallback then began the turn behind the tractor.
            // Past a gap the current pass is driven across, the next pass is taken from abreast
            // of the gap's end, not of the tractor: between the two it can be outside the field.
            int here = gapResumeIndex >= 0 ? gapResumeIndex : _currentInput.CurrentLocationIndex;
            int start = here;
            while (start > 0 && start < nextCurve.Count && _currentInput.IsPointInsideTurnArea(nextCurve[start]) != 0)
                start += count;
            if (start <= 0 || start >= nextCurve.Count)
            {
                start = here;
                while (start > 0 && start < nextCurve.Count && _currentInput.IsPointInsideTurnArea(nextCurve[start]) != 0)
                    start -= count;
            }

            for (int j = start; j > 0 && j < nextCurve.Count; j += count)
            {
                if (j < 0 || j >= nextCurve.Count) break;

                int turnIndex = _currentInput.IsPointInsideTurnArea(nextCurve[j]);
                if (turnIndex != 0)
                {
                    // A gap the next pass is driven across is not where it leaves the field either.
                    int back = GapCrossingEnd(nextCurve, j, count);
                    if (back >= 0)
                    {
                        j = back;
                        continue;
                    }

                    // Nor is a stretch outside the turn line that stays inside the fence, the pass
                    // back inside the turn line after it: the pass is driven through it when it is
                    // the tractor's own (PassEnds.Find), so its end at this end is beyond. Taken
                    // as the end, the next pass "ended" where it runs past a bulge of the fence
                    // nearer than the U-turn distance, and the wide turn followed the turn line
                    // there: 300 m round a corner of a tester's field, refused as malformed, with
                    // the next pass's real end 16 m from the turn's start. Beside a hard fence only
                    // where the rig fits along the stretch, as on the tractor's own pass.
                    if (_currentInput.IsPointDrivenThrough is { } drivenThrough
                        && PassEnds.IsDrivenThrough(nextCurve, j, count, p => _currentInput.IsPointInsideTurnArea(p) == 0, drivenThrough, out int on,
                            _currentInput.RigFitsBetween))
                    {
                        _logger.LogDebug("[YouTurn] The next pass runs outside the turn line from point {J} to {On}, inside the fence: driven through, its end is beyond",
                            j, on);
                        j = on;
                        continue;
                    }

                    // As in FindCurveTurnPoint: -1 is the outer turn line, k obstacle turn line k.
                    int boundaryIndex = Math.Min(turnIndex, _currentInput.BoundaryTurnLines.Count - 1);
                    if (boundaryIndex < 0) boundaryIndex = 0;
                    closestTurnPt.CurveIndex = j - count;
                    closestTurnPt.TurnLineNum = boundaryIndex;
                    turnNum = boundaryIndex;
                    break;
                }
            }

            if (turnNum == 99)
            {
                return false;
            }

            if (closestTurnPt.CurveIndex == -1 || turnNum >= _currentInput.BoundaryTurnLines.Count)
            {
                return false;
            }

            // Find exact intersection (including closing segment)
            var turnLinePoints = _currentInput.BoundaryTurnLines[turnNum].Points;
            for (int i = 0; i < turnLinePoints.Count; i++)
            {
                int nextI = (i + 1) % turnLinePoints.Count;  // Wrap around for closing segment
                int res = GetLineIntersection(
                    turnLinePoints[i].Easting,
                    turnLinePoints[i].Northing,
                    turnLinePoints[nextI].Easting,
                    turnLinePoints[nextI].Northing,
                    nextCurve[closestTurnPt.CurveIndex].Easting,
                    nextCurve[closestTurnPt.CurveIndex].Northing,
                    nextCurve[closestTurnPt.CurveIndex + count].Easting,
                    nextCurve[closestTurnPt.CurveIndex + count].Northing,
                    ref iE, ref iN);

                if (res == 1)
                {
                    var closePt = closestTurnPt.ClosePt;
                    closePt.Easting = iE;
                    closePt.Northing = iN;
                    closePt.Heading = nextCurve[closestTurnPt.CurveIndex].Heading;
                    closestTurnPt.ClosePt = closePt;
                    closestTurnPt.TurnLineIndex = i;
                    closestTurnPt.TurnLineNum = turnNum;
                    closestTurnPt.TurnLineHeading = turnLinePoints[i].Heading;

                    // The next pass crosses the turn line, so the turn leaves on it: not
                    // isOutSameCurve. In AgOpenGPS that flag means the next pass never reaches
                    // the turn line and the turn comes back onto the current curve where it
                    // crosses again, a case not built here. The port set it whenever the two
                    // crossings were on nearby turn-line segments, which is every ordinary turn
                    // on a straight headland, and that reversed the second arc's heading.
                    break;
                }
            }

            return closestTurnPt.TurnLineIndex != -1 && closestTurnPt.CurveIndex != -1;
        }

        #endregion

        #region Helper Methods - Utilities

        /// <summary>
        /// Calculate line intersection between two line segments.
        /// Returns 1 if lines intersect, 0 otherwise.
        /// </summary>
        private int GetLineIntersection(double p0x, double p0y, double p1x, double p1y,
                double p2x, double p2y, double p3x, double p3y, ref double iEast, ref double iNorth)
        {
            double s1x = p1x - p0x;
            double s1y = p1y - p0y;

            double s2x = p3x - p2x;
            double s2y = p3y - p2y;

            double s = (-s1y * (p0x - p2x) + s1x * (p0y - p2y)) / (-s2x * s1y + s1x * s2y);

            if (s >= 0 && s <= 1)
            {
                // Check other side
                double t = (s2x * (p0y - p2y) - s2y * (p0x - p2x)) / (-s2x * s1y + s1x * s2y);
                if (t >= 0 && t <= 1)
                {
                    // Collision detected
                    iEast = p0x + (t * s1x);
                    iNorth = p0y + (t * s1y);
                    return 1;
                }
            }

            return 0; // No collision
        }

        private static double Distance(Vec3 a, Vec3 b)
        {
            double dx = a.Easting - b.Easting;
            double dz = a.Northing - b.Northing;
            return Math.Sqrt((dx * dx) + (dz * dz));
        }

        private static double DistanceSquared(Vec3 a, Vec3 b)
        {
            double dx = a.Easting - b.Easting;
            double dz = a.Northing - b.Northing;
            return (dx * dx) + (dz * dz);
        }

        private bool IsGoingStraightThrough()
        {
            if (ytList.Count < 3) return false;
            return Math.PI - Math.Abs(Math.Abs(ytList[ytList.Count - 2].Heading - ytList[1].Heading) - Math.PI) < PI_BY_2;
        }

        /// <summary>The turn can't be built; <paramref name="reason"/> says why, for the log and the
        /// caller (<see cref="YouTurnCreationOutput.FailureReason"/>): every failure used to read the
        /// same "path invalid or out of bounds", and the fallback's refusal then blamed the boundary.</summary>
        private void FailCreate(string reason, TurnFailure kind = TurnFailure.DoesNotFit)
        {
            isOutOfBounds = true;
            youTurnPhase = 11;
            _failReason = reason;
            _failKind = kind;
            _logger.LogDebug("[YouTurn] Turn not built: {Reason}", reason);
        }

        private string? _failReason;

        /// <summary>How far ahead of the tractor the turn line counts as reached, m: as the generator's
        /// "within 3 m of the tractor (too late)".</summary>
        private const double TooLateWithin = 3.0;

        /// <summary>
        /// Why a pass has no crossing of the turn line ahead: <see cref="TurnFailure.TooLate"/> when the
        /// tractor is at the turn line (its point of the pass, or one within <see cref="TooLateWithin"/>
        /// ahead, outside the workable area), else <see cref="TurnFailure.DoesNotFit"/>, the pass's
        /// geometry giving no crossing to plan from (fork only).
        /// </summary>
        private static TurnFailure NoCrossingFailure(YouTurnCreationInput input)
        {
            var points = input.GuidancePoints;
            int step = input.IsHeadingSameWay ? 1 : -1;
            int i = input.CurrentLocationIndex;
            if (points == null || input.IsPointInsideTurnArea == null || i < 0 || i >= points.Count) return TurnFailure.DoesNotFit;
            double along = 0;
            for (int j = i; j >= 0 && j < points.Count; j += step)
            {
                if (j != i) along += Distance(points[j - step], points[j]);
                if (along > TooLateWithin) break;
                if (input.IsPointInsideTurnArea(points[j]) != 0) return TurnFailure.TooLate;
            }
            return TurnFailure.DoesNotFit;
        }

        /// <summary>The kind of the last failure (<see cref="FailCreate"/>), for <see cref="YouTurnCreationOutput.Failure"/>.</summary>
        private TurnFailure _failKind = TurnFailure.DoesNotFit;

        /// <summary>The least, over every arc start tried, of how far the arc fell outside the turn
        /// line; MaxValue until a try fell outside. With <see cref="_neverFitted"/> it is what the
        /// best try lacked, told to the operator (<see cref="YouTurnCreationOutput.OutsideTurnLineBy"/>).</summary>
        private double _outsideBy = double.MaxValue;
        private bool _neverFitted;

        /// <summary>
        /// How far <paramref name="arc"/> falls outside the turn line: the farthest of its points
        /// outside it, 0 with all of them inside. Keeps the least over the tries (<see cref="_outsideBy"/>).
        /// </summary>
        private double OutsideTurnLineBy(YouTurnCreationInput input, List<Vec3> arc)
        {
            double worst = 0;
            IReadOnlyList<Vec3>? line = null;
            for (int i = 0; i < arc.Count; i++)
            {
                if (input.IsPointInsideTurnArea(arc[i]) == 0) continue;
                line ??= input.BoundaryTurnLines[Math.Clamp(closestTurnPt.TurnLineNum, 0, input.BoundaryTurnLines.Count - 1)].Points;
                double d = DistanceToRing(arc[i], line);
                // On the line itself (its own rounding) still counts as outside for the fit.
                if (d < 0.001) d = 0.001;
                if (d > worst) worst = d;
            }
            if (worst > 0 && worst < _outsideBy) _outsideBy = worst;
            return worst;
        }

        private static double DistanceToRing(Vec3 p, IReadOnlyList<Vec3> ring)
        {
            double best = double.MaxValue;
            for (int i = 0; i < ring.Count; i++)
            {
                var a = ring[i];
                var b = ring[(i + 1) % ring.Count];
                double d = GeometryMath.PointToSegmentDistance(p.Easting, p.Northing, a.Easting, a.Northing, b.Easting, b.Northing);
                if (d < best) best = d;
            }
            return best;
        }

        #endregion

        #region Helper Classes

        /// <summary>
        /// Represents a close point on a turn line.
        /// </summary>
        /// <summary>At least this much of the pass must be inside the turn area again beyond a
        /// gap for the gap to be crossed; a shorter stretch is turned at the gap, as before.</summary>
        private const double MinPassAfterGap = 10.0;

        /// <summary>Spacing of the samples along a pass tested against the field and its obstacles.</summary>
        private const double GapSampleSpacing = 1.0;

        /// <summary>
        /// A pass that leaves the turn area at <paramref name="j"/> and comes back within
        /// <see cref="YouTurnCreationInput.MaxGapCrossing"/> metres, across the headland strip only
        /// (inside the field, outside the headland line and every obstacle), is driven on through the
        /// gap with the sections off instead of turned at it: a narrow tip of the field, a notch in
        /// its edge, where a U-turn on every pass would waste the field beyond. Returns the index of
        /// the first point inside again, with <see cref="MinPassAfterGap"/> of pass inside after it,
        /// or -1 when the pass is to be turned at <paramref name="j"/>: a gap longer than the
        /// setting, one leaving the strip, or the turn area of an obstacle (U-turn or Go around),
        /// which is turned at, or gone round, as without the setting.
        /// </summary>
        private int GapCrossingEnd(List<Vec3> pts, int j, int count)
        {
            var input = _currentInput;
            double max = input.MaxGapCrossing;
            var strip = input.IsPointInHeadlandStrip;
            if (max <= 0 || strip == null) return -1;
            if (j - count < 0 || j - count >= pts.Count) return -1;

            double length = 0;
            for (int k = j; k >= 0 && k < pts.Count; k += count)
            {
                var a = pts[k - count];
                var b = pts[k];
                double seg = GeometryMath.Distance(a, b);
                length += seg;
                if (length > max) return -1;

                // Every metre of the pass outside the turn area is in the headland strip; the
                // segment is sampled so that a corner of the boundary between two points is seen.
                int n = Math.Max(1, (int)Math.Ceiling(seg / GapSampleSpacing));
                for (int s = 1; s <= n; s++)
                {
                    double t = (double)s / n;
                    var p = new Vec3(a.Easting + (b.Easting - a.Easting) * t, a.Northing + (b.Northing - a.Northing) * t, 0);
                    // -1 is the headland (outside the outer turn line), k > 0 an obstacle's turn
                    // area in the field; an obstacle's turn area in the headland is asked by itself,
                    // as the outer test says -1 there. Neither is driven across, whatever strip it
                    // lies in: the implement would sweep the obstacle.
                    int area = input.IsPointInsideTurnArea(p);
                    if (area > 0 || (area != 0 && !strip(p)) || InObstacleTurnArea(input, p)) return -1;
                }
                if (input.IsPointInsideTurnArea(b) != 0) continue;

                // Inside again: worth crossing only with a stretch of pass to work beyond the gap.
                double inside = 0;
                for (int m = k; m + count >= 0 && m + count < pts.Count && inside < MinPassAfterGap; m += count)
                {
                    if (input.IsPointInsideTurnArea(pts[m + count]) != 0) break;
                    inside += GeometryMath.Distance(pts[m], pts[m + count]);
                }
                if (inside < MinPassAfterGap) return -1;

                _logger.LogDebug("[YouTurn] A {Len:F0} m gap of the turn area at point {J} is driven across; the turn is planned beyond it",
                    length, j);
                return k;
            }
            return -1;
        }

        /// <summary>Whether <paramref name="p"/> is inside the turn line of an obstacle (turn lines
        /// 1..n: the obstacle and the room the implement needs round it).</summary>
        private static bool InObstacleTurnArea(YouTurnCreationInput input, Vec3 p)
        {
            for (int k = 1; k < input.BoundaryTurnLines.Count; k++)
                if (GeometryMath.IsPointInPolygon(input.BoundaryTurnLines[k].Points, p)) return true;
            return false;
        }

        private class TurnClosePoint
        {
            public Vec3 ClosePt { get; set; } = new Vec3();
            public int TurnLineNum { get; set; } = -1;
            public int TurnLineIndex { get; set; } = -1;
            public double TurnLineHeading { get; set; } = -1;
            public int CurveIndex { get; set; } = -1;

            public TurnClosePoint() { }

            public TurnClosePoint(TurnClosePoint other)
            {
                ClosePt = other.ClosePt;
                TurnLineNum = other.TurnLineNum;
                TurnLineIndex = other.TurnLineIndex;
                TurnLineHeading = other.TurnLineHeading;
                CurveIndex = other.CurveIndex;
            }
        }

        #endregion
    }
}
