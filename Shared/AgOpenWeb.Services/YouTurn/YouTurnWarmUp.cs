// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.YouTurn;
using AgOpenWeb.Services.Geometry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// The U-turn planner run once when the app starts, on a field of its own, so that the first turn looked
/// for in a real field is as quick as the ones after it (fork only). The first time the program runs a
/// piece of code, .NET compiles it, and compiles it again, faster, once it is used a lot: on a tester's
/// field (Couto da Ribeira, 28R before Inner 1, the Puma's 8 m front boom planned for, the snake;
/// 1 Dec 2026, in the cloud) the first turn onto pass 30 took 1.88 s to build and the same turn again,
/// in the same app, 0.36 s. One try in it, the omega turn looked for along the pass, took 0.48 s the
/// first time and 0.14 s the next. A build stops between its tries when a GPS cycle's time is up
/// (<see cref="YouTurnCreationService.TurnBuild"/>), but not inside a try: on a slower tablet the first
/// slow try alone could reach the 1 s guard (#169).
/// </summary>
/// <remarks>
/// Thread: a background thread of its own, below normal priority, started once per process
/// (<see cref="Start"/>; the backend starts it, and on Android and iOS the process outlives the
/// backend). It builds its own configuration store, services, track and field: nothing it touches is
/// the app's, but the trailed open turn's shapes (<c>YouTurnCreationService.OpenShapes</c>, locked).
/// The planner's own log goes nowhere; the app's log gets one line when it ends (how many turns, how
/// long) and one for each turn that threw. A turn that throws is left out and the next one is planned,
/// and a thread that cannot be made is a line in the log: it changes nothing the app does
/// (Sourcery on fork #415). Nothing can leave its thread (<see cref="RunGuarded"/>: an exception left on a
/// thread of its own ends the process), a rig that cannot be set up is left out as a turn that throws is,
/// the app's log is written to best-effort (a log that throws is not asked again for that line), and a
/// thread that could not be started is tried again at the next backend start (Sourcery on fork #470).
/// </remarks>
public static class YouTurnWarmUp
{
    private static int _started;

    /// <summary>Run it, on a thread of its own, once per process; later calls do nothing. Never throws:
    /// the backend's start goes on whatever happens to it.</summary>
    public static void Start(ILogger? log = null) => Start(log, body => new Thread(body));

    /// <summary><see cref="Start(ILogger?)"/> with the thread made by <paramref name="newThread"/> (tests).</summary>
    internal static void Start(ILogger? log, Func<ThreadStart, Thread> newThread)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            var thread = newThread(() => RunGuarded(log, () => Run(rounds: 2, log, out _)));
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.BelowNormal;
            thread.Name = "U-turn warm-up";
            thread.Start();
        }
        catch (Exception ex)
        {
            // Not started, so not run: the next backend start in this process (Android and iOS outlive the
            // backend) tries again, or its first turn would be cold (Sourcery on fork #470).
            Interlocked.Exchange(ref _started, 0);
            Say(log, l => l.LogWarning("[YouTurn] Warm-up not started: {Error}", ex.Message));
        }
    }

    /// <summary>The warm-up thread's whole body: <paramref name="body"/> (the warm-up, or a test's own). Never
    /// throws: an exception left on a thread of its own ends the process, and this is only a warm-up (Sourcery
    /// on fork #470). The body is given so a test can throw past <see cref="Run"/>, which catches every failure
    /// it knows of itself (Sourcery on fork #517).</summary>
    internal static void RunGuarded(ILogger? log, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Say(log, l => l.LogWarning("[YouTurn] Warm-up stopped: {Error}", ex.Message));
        }
    }

    // A line in the app's log, best-effort: a log that throws leaves the warm-up nothing to say it with.
    private static void Say(ILogger? log, Action<ILogger> line)
    {
        if (log == null) return;
        try { line(log); }
        catch { /* the log itself failed: nothing left to say it with */ }
    }

    // The styles and plans it plans turns with: the Sagitta turn (the default) for the front boom's centre and
    // for the pivot, the K-turn (planned for the pivot) and the keyhole (for the boom), so the turn of the style
    // chosen is not the first of its kind (Sourcery on fork #415). With two rows skipped every style but the K-turn
    // makes the wide turn, and the boom's plan is refused there: only the turn onto the pass beside builds the
    // keyhole's own shape and a turn planned for the boom (Sourcery on fork #470).
    private static readonly (YouTurnType Style, bool ForTheBoom)[] Rigs =
    {
        (YouTurnType.SagittaStyle, true),
        (YouTurnType.SagittaStyle, false),
        (YouTurnType.KStyle, false),
        (YouTurnType.KeyholeStyle, true),
    };

    /// <summary>The turns it plans, <paramref name="rounds"/> times; how many turns were made (tests). A turn
    /// that throws, or a rig that cannot be set up, is counted in <paramref name="failed"/> and the others are
    /// still planned. <paramref name="madeTurn"/> is given each turn made, by its name (tests).</summary>
    internal static int Run(int rounds, ILogger? log, out int failed, Func<string, bool>? throwIn = null,
        Action<string, IReadOnlyList<Vec3>>? madeTurn = null)
    {
        var watch = Stopwatch.StartNew();
        int made = 0, threw = 0;
        void Plan(string what, Func<IReadOnlyList<Vec3>?> turn)
        {
            try
            {
                if (throwIn?.Invoke(what) == true) throw new InvalidOperationException("a test's failure");
                var path = turn();
                if (path == null) return;
                made++;
                madeTurn?.Invoke(what, path);
            }
            catch (Exception ex)
            {
                // Only a warm-up: the real planner runs as it would have without it. Said, as a turn that throws
                // here is a fault the real planner can meet too.
                threw++;
                Say(log, l => l.LogWarning("[YouTurn] Warm-up: the turn {What} threw: {Error}", what, ex.Message));
            }
        }

        for (int round = 0; round < rounds; round++)
        {
            foreach (var (style, forTheBoom) in Rigs)
            {
                string rig = $"{style}{(forTheBoom ? " for the boom" : "")}";
                RigSet set;
                try
                {
                    if (throwIn?.Invoke($"{rig}: setting up") == true) throw new InvalidOperationException("a test's failure");
                    set = new RigSet(style, forTheBoom);
                }
                catch (Exception ex)
                {
                    // Its turns are not planned; the other rigs' still are (Sourcery on fork #470).
                    threw++;
                    Say(log, l => l.LogWarning("[YouTurn] Warm-up: {Rig} could not be set up: {Error}", rig, ex.Message));
                    continue;
                }

                // The snake and the normal mode beside a side fence, before an obstacle by the next pass (two rows
                // skipped: a wide turn), and onto the pass beside at a fence across the passes only (the style's own
                // shape: rows nearer than twice the radius; a Sagitta's bulb goes out on the other side too).
                foreach (var (snake, skip, name) in new[] { (true, 2, "the snake by a side fence"), (false, 2, "the normal mode by a side fence"),
                             (false, 0, "onto the pass beside") })
                    Plan($"{rig}, {name}", () =>
                    {
                        var fenceField = skip == 0 ? OpenField() : FenceField();
                        var machine = new YouTurnStateMachine(set.Creation, set.Pathing, NullLogger<YouTurnStateMachine>.Instance, set.Config);
                        var turn = new YouTurnWorkingState { IsEnabled = true };
                        machine.Tick(new YouTurnStateMachine.TickContext(
                                new Position { Easting = 4, Northing = -120, Heading = 0, Speed = 2.78 },
                                set.Track, fenceField, TurnLine(set.Offset, fenceField), UTurnSkipRows: skip, IsSkipWorkedMode: snake,
                                HeadlandCalculatedWidth: 12, HeadlandDistance: 12),
                            new GuidanceWorkingState { HowManyPathsAway = 0, IsHeadingSameWay = true }, turn);
                        return turn.TurnPath;
                    });

                // An obstacle across the pass, a tree on the next pass gone round, an obstacle beside it.
                Plan($"{rig}, before an obstacle", () =>
                {
                    var obstacleField = ObstacleField();
                    var built = set.Creation.CreateTurnPath(new Position { Easting = 4, Northing = -120, Heading = 0 }, set.Track,
                        headingRadians: 0, abHeading: 0, obstacleField, TurnLine(set.Offset, obstacleField),
                        new GuidanceWorkingState { IsHeadingSameWay = true, HowManyPathsAway = 0 },
                        new YouTurnWorkingState { IsTurnLeft = true, DistanceToHeadland = 218 },
                        uTurnSkipRows: 2, headlandCalculatedWidth: 12, headlandDistance: 218);
                    return built.Path;
                });
            }
        }
        failed = threw;
        Say(log, l => l.LogInformation("[YouTurn] Warm-up: {Made} turns planned{Threw} in {Seconds:F1} s", made,
            threw > 0 ? $", {threw} threw" : "", watch.Elapsed.TotalSeconds));
        return made;
    }

    // One rig's own configuration store, services and track: nothing of the app's.
    private sealed class RigSet
    {
        public readonly ConfigurationStore Config;
        public readonly PolygonOffsetService Offset = new();
        public readonly YouTurnCreationService Creation;
        public readonly YouTurnPathingService Pathing;
        public readonly Models.Track.Track Track = Models.Track.Track.FromABLine("AB", new Vec3(0, -200, 0), new Vec3(0, 200, 0));

        public RigSet(YouTurnType style, bool forTheBoom)
        {
            Config = Rig(forTheBoom, style);
            Creation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, Offset, Config);
            Pathing = new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Config);
        }
    }

    // A tractor with an 8 m front boom 4.5 m ahead, an 8 m radius, the teardrop on: most of the planner's ways.
    private static ConfigurationStore Rig(bool forTheBoom, YouTurnType style)
    {
        var c = new ConfigurationStore();
        const double width = 8;
        c.Vehicle.Wheelbase = 2.9;
        c.Vehicle.TrackWidth = 2.0;
        c.Vehicle.ThreePointHitchLength = c.Vehicle.FrontHitchLength = 4.5;
        c.Tool.Width = width;
        c.Tool.Overlap = 0;
        c.Tool.Offset = 0;
        c.Tool.WorkingPointFromHitch = 0;
        c.Tool.IsToolFrontFixed = true;
        c.Tool.IsToolRearFixed = false;
        c.Tool.IsToolTrailing = false;
        c.Tool.IsToolTBT = false;
        c.NumSections = 1;
        c.Tool.SetSectionWidth(0, (int)(width * 100));
        c.Guidance.UTurnDistanceFromBoundary = 2.0;
        c.Guidance.UTurnRadius = 8.0;
        c.Guidance.UTurnExtension = 20.0;
        c.Guidance.UTurnStyle = (int)style;
        c.Guidance.UTurnForFrontTool = forTheBoom;
        c.Guidance.UTurnTeardrop = true;
        return c;
    }

    private static BoundaryPolygon Ring(IEnumerable<(double E, double N)> points, ObstacleAction at = ObstacleAction.Turn, bool hard = true)
    {
        var p = new BoundaryPolygon
        {
            Points = points.Select(q => new BoundaryPoint(q.E, q.N, 0)).ToList(),
            AtObstacle = at,
            IsHard = hard,
        };
        p.UpdateBounds();
        return p;
    }

    private static IEnumerable<(double, double)> Circle(double e, double n, double r) =>
        Enumerable.Range(0, 24).Select(i => 2 * Math.PI * i / 24).Select(a => (e + r * Math.Cos(a), n + r * Math.Sin(a)));

    // A hard fence 7 m east of the pass driven, and a hard obstacle beside the pass the turn lands on.
    private static Boundary FenceField()
    {
        var field = new Boundary { OuterBoundary = Ring(new[] { (-100.0, -150.0), (11.0, -150.0), (11.0, 100.0), (-100.0, 100.0) }) };
        field.InnerBoundaries.Add(Ring(Circle(-24, 70, 3)));
        return field;
    }

    // The fences far from the pass but at its end.
    private static Boundary OpenField() =>
        new() { OuterBoundary = Ring(new[] { (-100.0, -150.0), (100.0, -150.0), (100.0, 100.0), (-100.0, 100.0) }) };

    private static Boundary ObstacleField()
    {
        var field = new Boundary { OuterBoundary = Ring(new[] { (-100.0, -150.0), (100.0, -150.0), (100.0, 100.0), (-100.0, 100.0) }) };
        field.InnerBoundaries.Add(Ring(new[] { (-12.0, 38.0), (12.0, 38.0), (12.0, 42.0), (-12.0, 42.0) }));
        field.InnerBoundaries.Add(Ring(Circle(-17, 8, 1.5), ObstacleAction.GoRound, hard: false));
        field.InnerBoundaries.Add(Ring(Circle(-33, -5, 2)));
        return field;
    }

    private static List<Vec3> TurnLine(PolygonOffsetService offset, Boundary field) =>
        offset.CreateInwardOffset(field.OuterBoundary!.Points.Select(p => new Vec2(p.Easting, p.Northing)).ToList(), 2.0)!
            .Select(p => new Vec3(p.Easting, p.Northing, 0)).ToList();
}
