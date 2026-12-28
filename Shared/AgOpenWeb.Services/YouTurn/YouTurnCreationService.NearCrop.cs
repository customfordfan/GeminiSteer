// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Pipeline;
using Microsoft.Extensions.Logging;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// U-turns near the crop (U-turn tab › <i>U-turns near the crop</i>, <see cref="GuidanceConfig.UTurnNearCrop"/>,
/// off by default; fork only). A turn at the field's edge is made at the turn line, the fence moved in by the
/// U-turn distance from boundary. With the sections off in the headland (<see cref="Models.Configuration.ToolConfig.IsHeadlandSectionControl"/>)
/// the headland is not worked on the passes, so the drive from the headland line to the turn line and back is
/// time spent for nothing; Renato asked for the turn as near the crop as can be, "as long as it goes into the
/// area to paint straight" (Couto da Ribeira, 1 Dec 2026). The turn planned (<see cref="CreatePlannedTurnPath"/>)
/// is moved back along the pass towards the crop (<see cref="PassSeatWall"/>: the turn area cut square to the
/// pass, every turn line where it is), as far as the implement stays off the crop wherever it is not straight
/// on a pass and is straight on the next pass the line entry's straight (<see cref="GuidanceConfig.LineEntryStraight"/>)
/// before it comes onto the crop again (<see cref="CropEdgeRoom"/>), with <see cref="NearCropMargin"/> to spare.
/// That room is measured on the path planned and on the path as steered (<see cref="UTurnSpeed.Run"/>: the app's
/// own U-turn steering in a model of the tractor, at its speed and at least <see cref="NearCropDriveKmh"/>), and the
/// smaller is taken: Pure Pursuit aims ahead, so it starts the turn early, and in the simulator a front boom turned
/// a metre or two before the plan and its end was 0.8 m over the crop (Sourcery on fork #431).
/// The turn moved is held to every check a turn is held to, built the way the turn planned was (for a front
/// implement's centre, sized for a trailed implement, or for the pivot), and taken only when it leaves its pass
/// <see cref="NearCropMinGain"/> or more earlier. Never no turn where there was one: with none moved, the turn
/// planned stays. Not at an obstacle, nor for a turn an obstacle seated back, the teardrop, a K-turn or the
/// simple fallback.
/// Thread: as the rest of the planner, called inside the GPS cycle on the pipeline's worker thread (the U-turn
/// step's state machine); <c>_madeEnd</c> is written by a build and read by the same build on that thread, put
/// aside with the build when it stops (<see cref="Scratch"/>), and the setting is read from the configuration
/// store as each build starts. <c>_nearCropSteering</c>, <c>_nearCropInput</c> and <c>_nearCropDriven</c> are
/// the model's steering and its working lists, used within one try (no build runs between the drive and its
/// measure) on that thread.
/// </summary>
public partial class YouTurnCreationService
{
    /// <summary>The room kept between the implement and the crop, m, beyond what <see cref="CropEdgeRoom"/> asks.</summary>
    public const double NearCropMargin = 0.5;

    /// <summary>How much earlier a turn moved towards the crop must leave its pass to be taken, m.</summary>
    public const double NearCropMinGain = 1.0;

    /// <summary>The most turns built to find how far the turn can be moved.</summary>
    private const int NearCropMaxTries = 5;

    /// <summary>
    /// The least speed the turn is driven at in the model, km/h: a turn planned while the tractor stands or creeps
    /// is driven at work (a sprayer's speed). The faster, the earlier Pure Pursuit starts the turn.
    /// </summary>
    public const double NearCropDriveKmh = 8.0;

    /// <summary>
    /// The turn is driven in the model this much faster than the tractor goes, km/h, and planned again once the
    /// tractor goes faster than it was driven (the state machine; Sourcery on fork #466): faster, Pure Pursuit
    /// starts the turn earlier. The headroom keeps a receiver's speed, a few tenths either way, from planning the
    /// turn again and again.
    /// </summary>
    public const double NearCropSpeedHeadroomKmh = 1.0;

    /// <summary>How far the pivot's track as steered is taken to have been on the pass before the turn, m: the
    /// pass's heading for <see cref="CropEdgeRoom"/>, and a trailed implement in line behind.</summary>
    private const double NearCropLeadIn = 3.0;

    private readonly YouTurnGuidanceService _nearCropSteering = new();
    private readonly YouTurnGuidanceInput _nearCropInput = new();
    private readonly List<Vec3> _nearCropDriven = new();

    /// <summary>
    /// Where the turn just built found the end of its pass, and how it was built: the turn moved towards the
    /// crop is built the same way from the same end. Set by the build that made a turn, null otherwise.
    /// </summary>
    private readonly record struct MadeEnd(
        FrontToolPlan Plan, TrailedOpenPlan Open, List<Vec3> FirstPass, int TurnLineEnd, int FirstLocation,
        Func<Vec3, int> TurnAreaAsItIs, bool OmegaOnly);

    private MadeEnd? _madeEnd;

    /// <summary>
    /// The operator's setting in force: only with the sections off in the headland, and with Fork Extras ›
    /// The U-turn tab's extras off there is none, as official.
    /// </summary>
    internal static bool NearCropOn(ConfigurationStore config) =>
        config.Guidance.UTurnNearCrop && config.Tool.IsHeadlandSectionControl
        && config.ForkExtras.IsOn(ForkExtra.UTurnExtras);

    /// <summary>
    /// What a turn planned near the crop was made for: -1 when it is not on (<see cref="NearCropOn"/>), else a stamp
    /// of every setting the room is measured with: the straight asked on the next pass
    /// (<see cref="GuidanceConfig.LineEntryStraight"/>), the tractor and its U-turn steering as the model drives the
    /// turn (<see cref="UTurnSpeed.TractorOf"/>: the wheelbase, the steering's limit and speed, Pure Pursuit or
    /// Stanley and their gains, the look-ahead's settings) and the implement (<see cref="RigGeometry.Stamp"/>, its
    /// width). A turn planned and not yet driven is planned again when it changes (the U-turn step), and a build
    /// stopped between two tries is not gone on with (the state machine's end key holds it; Sourcery on fork #466:
    /// only the straight was in it). The tractor's speed is the state machine's (<see cref="NearCropSpeedHeadroomKmh"/>).
    /// </summary>
    internal static double NearCropStamp(ConfigurationStore config) =>
        NearCropOn(config)
            ? (uint)HashCode.Combine(Math.Max(0.0, config.Guidance.LineEntryStraight), UTurnSpeed.TractorOf(config),
                RigGeometry.Stamp(config.Vehicle, config.Tool), config.ActualToolWidth)
            : -1.0;

    /// <summary>
    /// <paramref name="made"/> moved back along its pass towards the crop (<paramref name="crop"/>, the
    /// headland line), as far as the implement allows (<see cref="CropEdgeRoom"/>); else <paramref name="made"/>.
    /// Its tries one step each (null), then the result.
    /// </summary>
    private IEnumerable<TurnPathResult?> NearCropInstead(
        TurnPathResult made,
        IReadOnlyList<Vec3>? crop,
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
        var config = _configStore;
        var end = _madeEnd;
        if (!NearCropOn(config) || crop is not { Count: >= 3 } || headlandLine == null || end is not { } e
            || made.Path is not { Count: >= 3 } madePath || made.UsedFallback || made.AtObstacle || made.ObstacleSetback > 0
            || made.Teardrop || MapTurnStyle(config.Guidance.UTurnStyle) == YouTurnType.KStyle)
        {
            yield return made;
            yield break;
        }

        long started = BuildClock();
        var ring = new List<Vec2>(crop.Count);
        foreach (var p in crop) ring.Add(new Vec2(p.Easting, p.Northing));
        var geometry = BuildToolGeometry(config);
        double lateral = PlannedTurnOffset(config, turn.NextTrackTurnOffset, uTurnSkipRows);
        double straight = Math.Max(0.0, config.Guidance.LineEntryStraight);
        var tractor = UTurnSpeed.TractorOf(config);
        double kmh = Math.Max(Math.Abs(currentPosition.Speed) * 3.6 + NearCropSpeedHeadroomKmh, NearCropDriveKmh);
        Func<double, double, double> lookAhead = (v, xte) => GoalLookAheadDistance.For(config, v, xte);
        // The room on the path planned and on the path as steered, the smaller; none when the model loses the turn.
        CropEdgeRoom.Result planned = default, asSteered = default;
        double Spare(List<Vec3> path)
        {
            planned = CropEdgeRoom.Measure(path, geometry, ring, lateral, straight);
            var drive = UTurnSpeed.Run(path, kmh, tractor, lookAhead, _nearCropSteering, _nearCropInput, driven: _nearCropDriven);
            if (drive.Lost || _nearCropDriven.Count < 3)
            {
                asSteered = new CropEdgeRoom.Result(double.NegativeInfinity, double.NegativeInfinity, false);
                return double.NegativeInfinity;
            }
            asSteered = CropEdgeRoom.Measure(SteeredTrack(_nearCropDriven), geometry, ring, lateral, straight);
            return Math.Min(planned.Room, asSteered.Room) - NearCropMargin;
        }

        double spare = Spare(madePath);
        if (!(spare >= NearCropMinGain))
        {
            _logger.LogDebug("[YouTurn] Near the crop: the turn planned has {R:F1} m to spare ({Rooms}); the turn as planned",
                spare, RoomsText(planned, asSteered, kmh));
            yield return made;
            yield break;
        }

        // How far back from the end of the pass (where it leaves the turn line) the turn planned turns:
        // the turn moved is seated that much and the room further back (PassSeatWall), then by what
        // the turn built there has to spare, either way, until it is within half a metre.
        double h = PassHeading(madePath);
        double ue = Math.Sin(h), un = Math.Cos(h);
        var origin = madePath[0];
        double Along(Vec3 p) => (p.Easting - origin.Easting) * ue + (p.Northing - origin.Northing) * un;
        double madeTop = Top(madePath, 0.0, ue, un, origin);
        double seatedBack = Along(e.FirstPass[e.TurnLineEnd]) - Top(madePath, e.Plan.On ? e.Plan.Reach : 0.0, ue, un, origin);
        double lo = seatedBack, hi = double.PositiveInfinity;
        double s = seatedBack + spare;
        TurnPathResult? best = null;
        double bestSpare = spare;
        for (int k = 0; k < NearCropMaxTries && s > lo + 0.25 && s < hi - 0.25; k++)
        {
            yield return null;
            TurnPathResult moved = default;
            var at = new SlidTry(s, ObstacleSetback: false, SetbackObstacle: -1, e.TurnLineEnd, e.OmegaOnly,
                e.FirstPass, e.FirstLocation, ObstacleAtEnd: -1, WallIntrusion: double.PositiveInfinity,
                FirstArcBack: double.NaN, e.TurnAreaAsItIs, AlongPass: true);
            foreach (var step in CreateTurnPathFor(e.Plan, currentPosition, selectedTrack, headingRadians, abHeading, boundary,
                headlandLine, guidance, turn, uTurnSkipRows, headlandCalculatedWidth, headlandDistance, e.Open, resume: at))
            {
                if (step is { } result) moved = result;
                else yield return null;
            }
            if (moved.Path is not { Count: >= 3 } movedPath || moved.UsedFallback || moved.AtObstacle || moved.ObstacleSetback > 0)
            {
                _logger.LogDebug("[YouTurn] Near the crop: no turn {S:F1} m back from the end of the pass", s);
                hi = s;
                s = (lo + hi) / 2;
                continue;
            }
            double r = Spare(movedPath);
            _logger.LogDebug("[YouTurn] Near the crop: the turn {S:F1} m back from the end of the pass has {R:F1} m to spare ({Rooms})",
                s, r, RoomsText(planned, asSteered, kmh));
            if (r >= 0)
            {
                best = moved;
                bestSpare = r;
                lo = s;
                s += r;
            }
            else
            {
                hi = s;
                s = Math.Max(lo + 0.5, s + r - 0.25);
            }
        }

        double gain = best is { Path: { } bestPath } ? madeTop - Top(bestPath, 0.0, ue, un, origin) : 0.0;
        if (best == null || !(gain >= NearCropMinGain))
        {
            _logger.LogDebug("[YouTurn] Near the crop: no turn leaves the pass {G:F1} m earlier or more ({Ms:F0} ms); the turn as planned",
                NearCropMinGain, BuildMsSince(started));
            yield return made;
            yield break;
        }
        _logger.LogInformation("[YouTurn] Near the crop: the turn leaves the pass {G:F1} m earlier, the implement {R:F1} m off the crop to spare ({Ms:F0} ms)",
            gain, bestSpare + NearCropMargin, BuildMsSince(started));
        yield return best.Value with { NearCropGain = gain, NearCropKmh = kmh, NearCropAsPlanned = new TurnAsPlanned(made) };
    }

    /// <summary>The rooms measured, for the log: in the turn and on the next pass, as planned and as steered.</summary>
    private static string RoomsText(CropEdgeRoom.Result planned, CropEdgeRoom.Result steered, double kmh) =>
        FormattableString.Invariant(
            $"planned: {Text(planned)}; as steered at {kmh:F0} km/h: {Text(steered)}");

    private static string Text(CropEdgeRoom.Result r) => r.Settled
        ? FormattableString.Invariant($"turning {r.TurnRoom:F1} m, onto the next pass {r.EnterRoom:F1} m")
        : "never straight on the next pass";

    /// <summary>
    /// The pivot's track as steered (<paramref name="driven"/>, from the turn's start), with the
    /// <see cref="NearCropLeadIn"/> before it on the pass: the tractor was on its line there.
    /// </summary>
    private static List<Vec3> SteeredTrack(List<Vec3> driven)
    {
        var start = driven[0];
        double ue = Math.Sin(start.Heading), un = Math.Cos(start.Heading);
        var track = new List<Vec3>(driven.Count + 8);
        for (double back = NearCropLeadIn; back > 1e-9; back -= 0.5)
            track.Add(new Vec3(start.Easting - ue * back, start.Northing - un * back, start.Heading));
        track.AddRange(driven);
        return track;
    }

    /// <summary>The heading of the path's first leg (its first 2 m).</summary>
    private static double PassHeading(IReadOnlyList<Vec3> path)
    {
        var a = path[0];
        for (int i = 1; i < path.Count; i++)
        {
            double de = path[i].Easting - a.Easting, dn = path[i].Northing - a.Northing;
            if (de * de + dn * dn >= 4.0 || i == path.Count - 1) return Math.Atan2(de, dn);
        }
        return a.Heading;
    }

    /// <summary>How far along the pass (<paramref name="ue"/>, <paramref name="un"/>) from <paramref name="origin"/>
    /// the path reaches, or the point <paramref name="ahead"/> m ahead of it on its heading (a front implement's
    /// centre, which the turn planned for it is seated by).</summary>
    private static double Top(IReadOnlyList<Vec3> path, double ahead, double ue, double un, Vec3 origin)
    {
        double top = double.NegativeInfinity;
        for (int i = 0; i < path.Count; i++)
        {
            int a = i, b = i + 1;
            if (b >= path.Count) { a = i - 1; b = i; }
            double de = path[b].Easting - path[a].Easting, dn = path[b].Northing - path[a].Northing;
            double len = Math.Sqrt(de * de + dn * dn);
            double pe = path[i].Easting, pn = path[i].Northing;
            if (ahead > 0 && len > 1e-9) { pe += de / len * ahead; pn += dn / len * ahead; }
            top = Math.Max(top, (pe - origin.Easting) * ue + (pn - origin.Northing) * un);
        }
        return top;
    }
}
