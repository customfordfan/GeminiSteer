// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// AutoSteer beside a hard obstacle chosen as U-turn, through the whole cycle (fork only). On the
/// pass the U-turn before the obstacle keeps the implement out of it; two ways round that turn:
/// <para>The line moved one pass over beside the obstacle. AutoSteer steers the shortest way across,
/// about 50° off the passes, and a front boom swings ahead of the pivot: the beta robot (simulator)
/// took the end of a 12 m boom, 4.5 m ahead, 1.2 m into the obstacle with AutoSteer on. The tractor
/// itself went by the obstacle, so nothing was ahead of it.</para>
/// <para>AutoSteer engaged on the pass inside the obstacle's turn line, the obstacle straight ahead.
/// The planner had a turn at the far end of the pass, and with a turn planned the obstacle ahead
/// was not looked at: AutoSteer drove the tractor through it.</para>
/// <para>AutoSteer engaged inside the turn line on a pass that goes by beside the obstacle, the
/// implement reaching into it. No turn is before it there and nothing is ahead of the tractor: the
/// beta robot (Quinta Torta, simulator) had a 6 m implement driven 50 m with its end 2 m inside a
/// hard obstacle a metre beside the pass.</para>
/// All three now take AutoSteer off with the alarm before the implement is in the obstacle.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class HardObstacleGuardPipelineTests
{
    private const double Wheelbase = 2.5;
    private const double SpeedKmh = 8;
    private const double Hitch = 4.5;
    private const double Width = 12;
    private const double Reach = Width / 2;

    private readonly Wgs84 _origin = new(43.7128, -74.006);
    private LocalPlane _plane = null!;
    private IAudioService _audio = null!;
    private GpsService _gpsService = null!;
    private PipelineIntents _intents = null!;
    private ToolPositionService _toolPosition = null!;
    private HookedToolPosition _hooked = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        config.Vehicle.AntennaPivot = 0;
        config.Vehicle.AntennaOffset = 0;
        config.Vehicle.AntennaHeight = 0;
        config.Vehicle.Wheelbase = Wheelbase;
        config.Tool.Width = Width;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, (int)(Width * 100));
        config.Tool.Overlap = 0;
        config.Tool.IsToolFrontFixed = true;
        config.Tool.IsToolRearFixed = false;
        config.Tool.IsToolTrailing = false;
        config.Tool.IsToolTBT = false;
        // A fixed tool's working point Hitch m from the rear axle: the tractor's hitch there, the tool on it (#547).
        config.Vehicle.ThreePointHitchLength = config.Vehicle.FrontHitchLength = System.Math.Abs(Hitch);
        config.Tool.WorkingPointFromHitch = 0;
        config.Guidance.UTurnRadius = 8;
        config.Guidance.UTurnExtension = 3; // the shortest the setting takes (official #1099)
        config.Guidance.UTurnDistanceFromBoundary = 2;

        _gpsService = new GpsService();
        _gpsService.Start();
        var toolPosition = _toolPosition = new ToolPositionService(config);
        var coverage = new CoverageMapService(config);
        var sectionControl = new SectionControlService(toolPosition, coverage, config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gpsService, config);
        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));
        _audio = Substitute.For<IAudioService>();
        _intents = new PipelineIntents();
        _hooked = new HookedToolPosition(toolPosition);
        _pipeline = new GpsPipelineService(
            _gpsService, _hooked, new TrackGuidanceService(),
            sectionControl, coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    new Geometry.PolygonOffsetService(), config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
                NullLogger<YouTurnStateMachine>.Instance, config),
            _audio,
            _intents,
            headingFusion,
            NullLogger<GpsPipelineService>.Instance,
            config,
            new PositionEstimator());

        _plane = new LocalPlane(_origin, new SharedFieldProperties());
        _pipeline.SetLocalPlane(_plane);
        _pipeline.SynchronousMode = true;
        _pipeline.Start();
        _results = new List<GpsCycleResult>();
        _pipeline.CycleCompleted += r => _results.Add(r);
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.Stop();
        _gpsService.Stop();
    }

    // A 4 m square, U-turn before it, on pass 2 (E -20): the passes are 12 m apart from the AB line
    // on E -50, so pass 3 (E -8) goes by 10 m from its edge, outside its turn line (8 m: the U-turn
    // distance and half the boom).
    private static readonly (double E, double N)[] Square = { (-22, -60), (-18, -60), (-18, -56), (-22, -56) };

    private void Open(int pass, bool hard = true, (double E, double N)[]? obstacle = null, ObstacleAction at = ObstacleAction.Turn,
        bool low = false, bool boomPassesOverLow = false, (double E, double N)[]? extra = null, bool hardFence = false,
        double nudge = 0)
    {
        _obstacle = obstacle ?? Square;
        ConfigurationStore.Instance.Tool.PassesOverLowObstacles = boomPassesOverLow;
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new[] { (-50.0, -200.0), (-50.0, 200.0), (50.0, 200.0), (50.0, -200.0) }
                    .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
                IsHard = hardFence,
            },
        };
        boundary.InnerBoundaries.Add(new BoundaryPolygon
        {
            Points = _obstacle.Select(p => new BoundaryPoint(p.E, p.N, 0)).ToList(),
            Level = low ? ObstacleLevel.Low : hard ? ObstacleLevel.Hard : ObstacleLevel.Soft,
            AtObstacle = at,
        });
        if (extra != null)
            boundary.InnerBoundaries.Add(new BoundaryPolygon
            {
                Points = extra.Select(p => new BoundaryPoint(p.E, p.N, 0)).ToList(),
                Level = ObstacleLevel.Hard,
                AtObstacle = ObstacleAction.GoRound,
            });
        _pipeline.SetBoundary(boundary);
        _pipeline.SetActiveTrack(new Models.Track.Track
        {
            Name = "AB",
            Points = new List<Vec3> { new(-50, -150, 0), new(-50, 150, 0) },
            Type = Models.Track.TrackType.ABLine,
        }, passNumber: pass, nudgeOffset: nudge);
        _pipeline.SetHasActiveField(true);
        _pipeline.SetYouTurnConfig(uTurnSkipRows: 0, isSkipWorkedMode: false, headlandCalculatedWidth: 0, headlandDistance: 0, isAlternateSkipMode: false);
        _pipeline.SetYouTurnEnabled(true);
        _pipeline.SetAutoSteerEngaged(true);
    }

    private GpsCycleResult Cycle(double e, double n, double headingRad, double speedKmh = SpeedKmh)
    {
        // The control loop keeps the tool's position; here the test does.
        _toolPosition.Update(new Vec3(e, n, headingRad), headingRad);
        var w = _plane.ConvertGeoCoordToWgs84(new GeoCoord(n, e));
        _gpsService.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position
            {
                Latitude = w.Latitude, Longitude = w.Longitude,
                Heading = headingRad * 180.0 / Math.PI, Speed = speedKmh / 3.6, // m/s
            },
            FixQuality = 4,
            IsValid = true,
        });
        return _results[^1];
    }

    private sealed class Drive
    {
        public double E, N, H;
        public double WorstIn; // the deepest a point of the boom got into the square, m
        public double TractorIn; // the deepest a wheel of the tractor got into it, m
        public double FenceOver; // the furthest a point of the boom got over the outer fence, m
        public double FenceOverInTurn; // the same while a U-turn was driven, m
        public double MinE = double.MaxValue, MaxE = double.MinValue; // where the pivot went across the passes
        public GpsCycleResult Last = null!;
        public double? OffAtN;
        public readonly List<double> Steers = new(); // the steer angle of every cycle, degrees
    }

    private (double E, double N)[] _obstacle = Square;

    // The drive under way (DriveNorth), for a step taken before a cycle that looks at how far it has got.
    private Drive? _driving;

    // How far inside the obstacle (a box square to the passes) a point is, 0 outside.
    private double InSquare(double e, double n, (double E, double N)[]? box = null)
    {
        box ??= _obstacle;
        double e0 = box.Min(p => p.E), e1 = box.Max(p => p.E), n0 = box.Min(p => p.N), n1 = box.Max(p => p.N);
        double d = Math.Min(Math.Min(e - e0, e1 - e), Math.Min(n - n0, n1 - n));
        return Math.Max(0, d);
    }

    // How far outside the field's outer boundary (E -50 to 50, N -200 to 200) a point is, 0 inside.
    private static double OutsideField(double e, double n)
    {
        double de = Math.Max(0, Math.Max(-50 - e, e - 50)), dn = Math.Max(0, Math.Max(-200 - n, n - 200));
        return Math.Sqrt(de * de + dn * dn);
    }

    /// <summary>Drive a bicycle north on the cycle's steer angle, <paramref name="cycles"/> tenths of a
    /// second, until AutoSteer goes off; <paramref name="before"/> runs ahead of each cycle. While a
    /// U-turn is driven the wheels turn <paramref name="turnSteerShare"/> of the angle asked (wheels
    /// too slow for the turn); <paramref name="measure"/> is the box the boom is measured in, else the
    /// obstacle opened.</summary>
    private Drive DriveNorth(double e, double n, int cycles, Action<int>? before = null, double speedKmh = SpeedKmh,
        double turnSteerShare = 1, (double E, double N)[]? measure = null)
    {
        var d = new Drive { E = e, N = n };
        _driving = d;
        double step = speedKmh / 3.6 * 0.1;
        for (int i = 0; i < cycles; i++)
        {
            before?.Invoke(i);
            var r = Cycle(d.E, d.N, d.H, speedKmh);
            d.Last = r;
            // The front boom: Hitch ahead of the pivot, Reach either side, a point every 0.25 m.
            for (double a = -Reach; a <= Reach; a += 0.25)
                d.WorstIn = Math.Max(d.WorstIn, InSquare(
                    d.E + Math.Sin(d.H) * Hitch + Math.Cos(d.H) * a,
                    d.N + Math.Cos(d.H) * Hitch - Math.Sin(d.H) * a, measure));
            for (double a = -Reach; a <= Reach; a += 0.25)
            {
                double over = OutsideField(d.E + Math.Sin(d.H) * Hitch + Math.Cos(d.H) * a,
                    d.N + Math.Cos(d.H) * Hitch - Math.Sin(d.H) * a);
                d.FenceOver = Math.Max(d.FenceOver, over);
                if (r.YouTurn is { IsExecuting: true }) d.FenceOverInTurn = Math.Max(d.FenceOverInTurn, over);
            }
            // The tractor's four wheels: the rear ones beside the pivot, the front ones a wheelbase ahead, half the track out.
            double halfTrack = ConfigurationStore.Instance.Vehicle.TrackWidth / 2;
            foreach (double ahead in new[] { 0.0, Wheelbase })
                foreach (double side in new[] { -halfTrack, halfTrack })
                    d.TractorIn = Math.Max(d.TractorIn, InSquare(
                        d.E + Math.Sin(d.H) * ahead + Math.Cos(d.H) * side,
                        d.N + Math.Cos(d.H) * ahead - Math.Sin(d.H) * side));
            d.MinE = Math.Min(d.MinE, d.E);
            d.MaxE = Math.Max(d.MaxE, d.E);
            if (r.AutoSteerDisengagedThisCycle) { d.OffAtN = d.N; return d; }
            d.Steers.Add(r.Guidance!.SteerAngle);
            double steer = r.Guidance!.SteerAngle * Math.PI / 180.0;
            if (r.YouTurn is { IsExecuting: true }) steer *= turnSteerShare;
            d.H += step / Wheelbase * Math.Tan(steer);
            d.E += Math.Sin(d.H) * step;
            d.N += Math.Cos(d.H) * step;
        }
        return d;
    }

    // Cycle 245 of a drive north from N -120: the pivot 5.6 m short of the square, the boom 1 m short.
    private const int BesideTheObstacle = 245;
    private const double StartN = -120;

    private Drive MoveLeftFromPass3(int atCycle)
        => DriveNorth(-8, StartN, 500, i => { if (i == atCycle) _intents.RequestGuidanceSnap(left: true); });

    [Test]
    public void TheLineMovedOverBesideAHardObstacle_AutoSteerGoesOffBeforeTheBoomIsInIt()
    {
        Open(pass: 3);
        var d = MoveLeftFromPass3(BesideTheObstacle);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleReason(0)));
            Assert.That(d.WorstIn, Is.EqualTo(0), "no point of the boom in the obstacle (1.9 m in before)");
            Assert.That(d.N, Is.LessThan(-60), "while the tractor is still short of it");
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void TheLineMovedOverPastTheObstacle_AutoSteerStaysOn()
    {
        Open(pass: 3);
        // Cycle 300: the pivot at N -53, the boom past the square's north edge.
        var d = MoveLeftFromPass3(300);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.E, Is.EqualTo(-20).Within(0.2), "on the pass it was moved to");
            Assert.That(d.WorstIn, Is.EqualTo(0));
        });
    }

    [Test]
    public void AnObstacleThatIsNotHard_IsLeftToTheTractorsOwnNet()
    {
        // Only the tractor keeps out of a soft obstacle: the boom goes over it, and AutoSteer goes
        // off when the tractor itself heads into its turn line with no turn before it, as before.
        Open(pass: 3, hard: false);
        var d = MoveLeftFromPass3(BesideTheObstacle);

        Assert.Multiple(() =>
        {
            Assert.That(d.WorstIn, Is.GreaterThan(0.5), "the boom was over it with AutoSteer on");
            // The tractor's own net still stops it (Sourcery on fork #291: the test passed without it).
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer stayed on");
            Assert.That(d.Last.DisengageReason, Is.EqualTo("AutoSteer off: Inner 1 ahead and no U-turn before it. Steer by hand."));
        });
    }

    // A low obstacle (a ditch, fork only): hard for the tractor; for the implement too, unless its tool profile
    // says it passes over low obstacles (a mounted sprayer's boom, high above the ground).

    [Test]
    public void ALowObstacleTheBoomPassesOver_IsLeftToTheTractorsOwnNet()
    {
        // As a soft obstacle for the boom: it goes over the ditch with AutoSteer on.
        Open(pass: 3, low: true, boomPassesOverLow: true);
        var d = MoveLeftFromPass3(BesideTheObstacle);

        Assert.Multiple(() =>
        {
            Assert.That(d.WorstIn, Is.GreaterThan(0.5), "the boom was over it with AutoSteer on");
            Assert.That(d.Last.DisengageReason, Is.Not.EqualTo(GpsPipelineService.HardObstacleReason(0)));
        });
    }

    [Test]
    public void ALowObstacle_KeepsTheBoomOutWhenItsProfileDoesNotPassOverIt()
    {
        // The drill's profile (or the sprayer's with the mark off): as a hard obstacle.
        Open(pass: 3, low: true, boomPassesOverLow: false);
        var d = MoveLeftFromPass3(BesideTheObstacle);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleReason(0)));
            Assert.That(d.WorstIn, Is.EqualTo(0));
        });
    }

    // A towed implement in place of the front boom: its pin 1.5 m behind the rear axle, its line 3 m behind the pin.
    private void Towed(double width)
    {
        var config = ConfigurationStore.Instance;
        config.Tool.IsToolFrontFixed = false;
        config.Tool.IsToolTrailing = true;
        config.Vehicle.HitchLength = 1.5;
        config.Tool.TrailingHitchLength = 3;
        config.Tool.SetSectionWidth(0, width * 100);
        config.Tool.Width = width;
        config.Tool.Overlap = width - Width; // the passes 12 m apart, as with the boom
    }

    [Test]
    public void A_U_turn_driven_wide_takes_AutoSteer_off_for_the_tractor_ahead_of_a_towed_implement()
    {
        Towed(width: 3);
        Open(pass: 4, hardFence: true);
        double over = 0; // the furthest the pivot got over the fence, m
        var d = DriveNorth(4, 120, 900, _ => over = Math.Max(over, OutsideField(_driving!.E, _driving.N)), turnSteerShare: 0.45);
        over = Math.Max(over, OutsideField(d.E, d.N));

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer stayed on with the tractor over the fence");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.TractorFenceInTurnReason));
            Assert.That(over, Is.GreaterThan(HardFenceGuard.Margin).And.LessThan(0.8), "half a metre over, a cycle's travel more at most");
        });
    }

    [Test]
    public void A_U_turn_driven_wide_is_stopped_as_soon_with_the_implements_GPS_coming_and_going([Values(0, 1, 2, 3)] int everyCycles)
    {
        // A towed implement 12 m wide, its end outside the tractor in the turn. Its GPS, 1° from the model, is trusted
        // for some cycles and not for as many: each change measured the turn's start afresh.
        Towed(width: 12);
        var gps = new ImplementSectionHeading();
        _pipeline.ImplementHeading = gps;
        Open(pass: 4, hardFence: true);
        double over = 0; // the furthest a point of the implement got over the fence by the model, m
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (!_toolPosition.HasPosition) return;
            var p = _toolPosition.ToolPosition;
            double h = _toolPosition.ToolHeading;
            for (double a = -Reach; a <= Reach; a += 0.25)
                over = Math.Max(over, OutsideField(p.Easting + Math.Cos(h) * a, p.Northing - Math.Sin(h) * a));
            bool trusted = everyCycles > 0 && i / everyCycles % 2 == 1;
            gps.Set(trusted ? Math.PI / 180 : 0, Environment.TickCount64);
            gps.Place(_toolPosition.HitchPosition, p, h, SpeedKmh / 3.6, Environment.TickCount64);
        }, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer stayed on with the implement over the fence");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(over, Is.LessThan(0.8), "half a metre over, a cycle's travel and the 1° more at most");
        });
    }

    [Test]
    public void ALowObstacle_KeepsATrailedImplementOutWhateverItsProfileSays()
    {
        // A trailed implement's wheels run on the ground: its profile marked to pass over low obstacles changes
        // nothing. Driven past a low strip 4 m beside the pass, its end 2 m over it: the guard takes AutoSteer off
        // before any of it is in the strip, as for a hard obstacle. Driven, not only read from MayPassOverLowObstacles:
        // a guard that read the profile's own mark let it in (Sourcery on fork #396).
        var config = ConfigurationStore.Instance;
        config.Tool.IsToolFrontFixed = false;
        config.Tool.IsToolTrailing = true;
        config.Vehicle.HitchLength = 1.5;     // the drawbar pin behind the rear axle
        config.Tool.TrailingHitchLength = 3;  // the implement's working line behind the pin
        Open(pass: 3, obstacle: StripBesidePass3(gap: 4), low: true, boomPassesOverLow: true);
        Assert.That(config.Tool.MayPassOverLowObstacles, Is.False);

        double implementIn = 0; // the deepest a point of the implement got into the strip, m
        void Measure()
        {
            var p = _toolPosition.ToolPosition;
            double h = _toolPosition.ToolHeading;
            for (double a = -Reach; a <= Reach; a += 0.25)
                implementIn = Math.Max(implementIn, InSquare(p.Easting + Math.Cos(h) * a, p.Northing - Math.Sin(h) * a));
        }
        var d = DriveNorth(-8, -60, 400, _ => { if (_toolPosition.HasPosition) Measure(); });
        Measure();

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleReason(0)));
            Assert.That(implementIn, Is.EqualTo(0), "no point of the implement in the strip");
            Assert.That(d.TractorIn, Is.EqualTo(0));
        });
    }

    [Test]
    public void ALowObstacleBesideThePass_TheBoomPassesOverItWhenItsProfileSaysSo()
    {
        // The strip a ditch along the pass, the boom's end 2 m over it for 40 m: AutoSteer stays on.
        Open(pass: 3, obstacle: StripBesidePass3(gap: 4), low: true, boomPassesOverLow: true);
        var d = DriveNorth(-8, -66, 400);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.WorstIn, Is.GreaterThan(1.5), "the boom was over it with AutoSteer on");
        });
    }

    [Test]
    public void ALowObstacleAhead_TheTractorStillKeepsOutOfIt()
    {
        // On the ditch's pass 1.5 m short of it, inside its turn line (the U-turn distance, 2 m, with no
        // implement's reach for a boom that passes over): the tractor's own check takes AutoSteer off.
        Open(pass: 2, low: true, boomPassesOverLow: true);
        var d = DriveNorth(-20, -61.5, 200);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null.And.LessThan(-60.5), "AutoSteer went off within a metre");
            Assert.That(d.Last.DisengageReason, Does.Contain("Inner 1 ahead and no U-turn before it"));
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    // The U-turn before the obstacle on its own pass (pass 2), driven from far off: how near the
    // tractor's path comes to the obstacle's south edge (N -60), m.
    private double TurnBeforeTheObstacleComesTo()
    {
        var d = DriveNorth(-20, StartN, 400);
        var turn = _results.First(r => r.YouTurn is { TurnAtObstacle: true, TurnPath: { Count: > 0 } }).YouTurn!;
        Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
        return -60 - turn.TurnPath!.Max(p => p.Northing);
    }

    [Test]
    public void TheUTurnBeforeAHardObstacle_KeepsTheBoomsReachFromIt()
    {
        Open(pass: 2);
        Assert.That(TurnBeforeTheObstacleComesTo(), Is.GreaterThan(7.9), "its turn line: the U-turn distance and half the boom");
    }

    [Test]
    public void TheUTurnBeforeALowObstacleTheBoomPassesOver_KeepsOnlyTheUTurnDistance()
    {
        Open(pass: 2, low: true, boomPassesOverLow: true);
        double gap = TurnBeforeTheObstacleComesTo();
        // The smoothed arc's top 1.86 m from it (the smoothing pulls an arc a little in), 8 m and more for a hard one.
        Assert.That(gap, Is.GreaterThan(1.5).And.LessThan(4), "its turn line: the U-turn distance alone (2 m), the tractor kept out");
    }

    [Test]
    public void TheUTurnBeforeALowObstacle_KeepsTheBoomsReachWhenItsProfileDoesNotPassOverIt()
    {
        Open(pass: 2, low: true);
        Assert.That(TurnBeforeTheObstacleComesTo(), Is.GreaterThan(7.9));
    }

    [Test]
    public void EngagedInsideTheTurnLineWithTheObstacleAhead_AutoSteerGoesOffThoughATurnIsPlanned()
    {
        // On the obstacle's pass 6.7 m short of it, inside its turn line (8 m): the turn planned
        // is the one at the north fence, 240 m on. AutoSteer drove through the obstacle.
        Open(pass: 2);
        var d = DriveNorth(-20, -66.7, 200);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null.And.LessThan(-65.5), "AutoSteer went off within a metre");
            Assert.That(d.Last.DisengageReason, Does.Contain("Inner 1 ahead and no U-turn before it"));
            Assert.That(d.WorstIn, Is.EqualTo(0));
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void EngagedInsideTheTurnLinePastTheObstacle_AutoSteerStaysOn()
    {
        // Still inside the turn line, the obstacle behind: nothing ahead but the pass.
        Open(pass: 2);
        var d = DriveNorth(-20, -54, 200);

        Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
    }

    // A hard strip 40 m long beside pass 3 (E -8), its east edge `gap` m left of the pass: a wall or a
    // ditch along the passes. Its turn line is 8 m out (the U-turn distance and half the boom), so
    // pass 3 runs inside it; the boom reaches 6 m.
    private static (double E, double N)[] StripBesidePass3(double gap)
        => new[] { (-8 - gap - 5, -60.0), (-8 - gap, -60.0), (-8 - gap, -20.0), (-8 - gap - 5, -20.0) };

    [Test]
    public void EngagedInsideTheTurnLineOnAPassBesideTheObstacle_AutoSteerGoesOffBeforeTheBoomIsInIt()
    {
        // The pivot 6 m short of the strip and 4 m beside its edge line: inside the turn line, so no
        // turn is before it, and nothing is straight ahead of the tractor. The boom's end would run
        // 2 m inside the strip for all its 40 m.
        Open(pass: 3, obstacle: StripBesidePass3(gap: 4));
        var d = DriveNorth(-8, -66, 400);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleReason(0)));
            Assert.That(d.WorstIn, Is.EqualTo(0), "no point of the boom in the obstacle (2 m in for 40 m before)");
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void EngagedWithTheBoomAlreadyInTheObstacle_AutoSteerGoesOffAtOnce()
    {
        // Half way along the strip, the boom's end 2 m in it and going along it, no deeper: nothing
        // is heading in, and AutoSteer stayed on to the strip's end.
        Open(pass: 3, obstacle: StripBesidePass3(gap: 4));
        var d = DriveNorth(-8, -45, 400);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null.And.LessThan(-44), "AutoSteer went off within a metre");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleInReason(0)));
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void EngagedInsideTheTurnLineOnAPassThatClearsTheObstacle_AutoSteerStaysOn()
    {
        // The strip's edge 7 m from the pass, the boom's end a metre clear of it; engaged 2 m short
        // of the strip, 7.3 m from its corner: inside the turn line (8 m).
        Open(pass: 3, obstacle: StripBesidePass3(gap: 7));
        var d = DriveNorth(-8, -62, 400);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.WorstIn, Is.EqualTo(0));
            Assert.That(d.N, Is.GreaterThan(-20), "driven past the strip");
        });
    }

    [Test]
    public void ASoftObstacleBesideThePass_IsLeftAlone()
    {
        // Not hard: the implement may pass over it, as before.
        Open(pass: 3, hard: false, obstacle: StripBesidePass3(gap: 4));
        var d = DriveNorth(-8, -66, 400);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.WorstIn, Is.GreaterThan(1.5), "the boom was over it with AutoSteer on");
        });
    }

    [Test]
    public void OnTheObstaclesOwnPass_TheTurnBeforeItIsNotStoppedByTheGuard()
    {
        // From far off on the obstacle's pass: the U-turn before it is planned and driven, and the
        // guard's look-ahead stops where that turn starts.
        Open(pass: 2);
        var d = DriveNorth(-20, StartN, 400);

        Assert.Multiple(() =>
        {
            Assert.That(_results.Any(r => r.YouTurn is { IsExecuting: true }), Is.True, "the turn before the obstacle was driven");
            Assert.That(_results.Select(r => r.DisengageReason), Has.None.EqualTo(GpsPipelineService.HardObstacleReason(0))
                .And.None.EqualTo(GpsPipelineService.HardObstacleInReason(0)));
            Assert.That(d.WorstIn, Is.EqualTo(0));
        });
    }

    // A hard obstacle chosen as Go around, just north-east of the U-turn before the square on pass 2:
    // the turn as planned keeps the boom clear of it.
    private static readonly (double E, double N)[] BesideTheTurn = { (-18, -64), (-14, -64), (-14, -62), (-18, -62) };

    [Test]
    public void A_U_turn_driven_wide_into_a_hard_obstacle_takes_AutoSteer_off_with_the_boom_in_it()
    {
        // The turn before the square keeps the boom clear of the obstacle beside it. With the wheels
        // turning 45 % of the angle asked (too slow for the turn) the turn goes wide and the boom into
        // that obstacle, the turn still being driven: AutoSteer stayed on with the boom 0.97 m in,
        // nothing looked at the implement in a turn (Sourcery on fork #317).
        Open(pass: 2, extra: BesideTheTurn);
        var asPlanned = DriveNorth(-20, StartN, 600, measure: BesideTheTurn);
        Assert.That(asPlanned.WorstIn, Is.EqualTo(0), "driven as planned, the boom is clear of it");

        TearDown(); SetUp();
        Open(pass: 2, extra: BesideTheTurn);
        var d = DriveNorth(-20, StartN, 600, turnSteerShare: 0.45, measure: BesideTheTurn);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer stayed on with the boom in the obstacle");
            Assert.That(_results[^2].YouTurn is { IsExecuting: true }, Is.True, "the turn was being driven the cycle before");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleInReason(1)));
            Assert.That(d.WorstIn, Is.LessThan(0.6), "off as the boom is 0.3 m in, a cycle's travel more at most");
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    // Pass 4 (E 4) in the middle of the field, its U-turn at the north fence (N 200). As planned the
    // turn keeps the boom inside the fence; with the wheels turning 45 % of the angle asked it goes
    // wide and takes the boom 1.74 m over the fence. The fence guard is off while a U-turn is driven
    // (the turn was planned to keep the implement inside), so AutoSteer stayed on: the beta robot
    // (Tapada da Casa, simulator, the night of 15 Dec 2026) had a planner turn driven wide take an 8 m
    // front boom 2.3 m over a hard fence with AutoSteer on.

    [Test]
    public void A_U_turn_driven_wide_over_a_hard_fence_takes_AutoSteer_off_with_the_boom_half_a_metre_over()
    {
        Open(pass: 4, hardFence: true);
        var asPlanned = DriveNorth(4, 120, 900);
        Assert.Multiple(() =>
        {
            Assert.That(_results.Any(r => r.YouTurn is { IsExecuting: true }), Is.True, "the turn at the fence was driven");
            Assert.That(asPlanned.OffAtN, Is.Null, asPlanned.Last.DisengageReason);
            Assert.That(asPlanned.FenceOver, Is.EqualTo(0), "driven as planned, the boom stays inside the fence");
        });

        TearDown(); SetUp();
        Open(pass: 4, hardFence: true);
        var d = DriveNorth(4, 120, 900, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer stayed on with the boom over the fence");
            Assert.That(_results[^2].YouTurn is { IsExecuting: true }, Is.True, "the turn was being driven the cycle before");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(HardFenceGuard.Margin).And.LessThan(0.8),
                "off as the boom is half a metre over, a cycle's travel more at most");
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    [TestCase(double.NegativeInfinity)]
    public void A_tool_offset_that_is_not_a_finite_number_is_refused_and_the_turn_is_driven_as_planned(double offset)
    {
        // The tool offset is always a number: one that was not, put in the turn, made every cycle throw where the
        // line is offset (CurveProcessing: NaN), or held it in the hard obstacle check across an endless reach (an
        // infinity, with a hard obstacle in the field: this one), and before the in-turn watch read the offset as
        // unknown and took AutoSteer off (Sourcery on fork #686). The store refuses it now and keeps the offset it
        // had (official #1099; fork #688 read it as 0), and the turn driven as planned keeps the boom inside the
        // fence with AutoSteer on. The watch still reads a centre that is not a finite number as unknown
        // (FenceInTurnWatchTests).
        Open(pass: 4, hardFence: true);
        var store = ConfigurationStore.Instance;
        double before = store.Tool.Offset;
        bool set = false;
        double read = double.NaN;
        int refused = 0;
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (!set && _results.Count > 0 && _results[^1].YouTurn is { IsExecuting: true })
            {
                set = true;
                using var sent = SettingSource.Command(store, "test");
                store.Tool.Offset = offset;
                read = store.Tool.Offset;
                refused = sent.Refused.Count;
            }
        });
        Assert.Multiple(() =>
        {
            Assert.That(set, Is.True, "the offset was set in the turn");
            Assert.That(read, Is.EqualTo(before), "an offset that is not a number is refused, the one before kept");
            Assert.That(refused, Is.EqualTo(1));
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.FenceOver, Is.EqualTo(0), "driven as planned, the boom stays inside the fence");
        });
    }

    [Test]
    public void An_alarm_that_cannot_be_played_does_not_keep_the_stop_in_a_turn_from_the_screens()
    {
        // The stop is told whatever the sound does: a sound that threw left the cycle without its result, so
        // AutoSteer was off in the pipeline and still on on every screen (Sourcery on fork #686). The alarm is still
        // tried, once, for the stop: the drive ends at the cycle AutoSteer goes off.
        int alarms = 0;
        _audio.When(a => a.Play(SoundEffect.UTurnTooClose)).Do(_ =>
        {
            alarms++;
            throw new InvalidOperationException("no sound");
        });
        Open(pass: 4, hardFence: true);
        var d = DriveNorth(4, 120, 900, turnSteerShare: 0.45);
        Assert.Multiple(() =>
        {
            Assert.That(alarms, Is.EqualTo(1), "the alarm tried for the stop");
            Assert.That(d.OffAtN, Is.Not.Null, "the stop never reached the screens");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(HardFenceGuard.Margin).And.LessThan(0.8));
        });
    }

    [Test]
    public void A_setting_that_places_the_implement_changed_in_the_turn_is_not_taken_as_the_turns_move()
    {
        // An offset or a hitch changed in a turn moves every point of the implement at once (Sourcery on fork #686).
        // Here the place the cycle reads moves 1 m north from the change on, and the setting changed is the drawbar's
        // largest angle, which a front boom does not use, so nothing else moves: the turn is measured from where the
        // new settings put the boom and stops half a metre further over than then, not at once.
        Open(pass: 4, hardFence: true);
        double overWhenChanged = double.NaN;
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (double.IsNaN(overWhenChanged) && _driving!.FenceOverInTurn >= 0.3)
            {
                overWhenChanged = _driving.FenceOverInTurn;
                ConfigurationStore.Instance.Tool.TrailingMaxAngle = 60;
                _hooked.OnPose = pose => pose with
                {
                    Position = new Vec3(pose.Position.Easting, pose.Position.Northing + 1, pose.Position.Heading),
                };
            }
        }, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(overWhenChanged, Is.Not.NaN, "the setting was changed in the turn");
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off later");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(overWhenChanged + HardFenceGuard.Margin).And.LessThan(overWhenChanged + 1.0),
                "half a metre further over than where the new settings put it, a cycle or two of travel more at most");
        });
    }

    [Test]
    public void A_setting_changed_in_the_turn_is_measured_from_the_first_place_the_control_loop_works_out_with_it()
    {
        // The place the cycle reads is the 100 Hz control loop's, worked out with the settings it read then, so for a
        // while after a change the cycle may still read the place the old settings gave (Sourcery on fork #686: measured
        // afresh at the change and the look after, a loop later than that moved every point at once as the turn's).
        // Here the loop is three cycles late: the place keeps the old settings' stamp and does not move, then it moves
        // 1 m north with the new settings' stamp. The turn is measured from that place and stops half a metre further
        // over than then, not at once. At 4 km/h, so that the boom is not yet half a metre over when the loop catches up.
        Open(pass: 4, hardFence: true);
        double overWhenCaughtUp = double.NaN;
        int late = -1;
        int oldRig = 0;
        var d = DriveNorth(4, 120, 1800, i =>
        {
            if (late < 0 && _driving!.FenceOverInTurn > 0)
            {
                oldRig = _hooked.Pose.Rig;
                ConfigurationStore.Instance.Tool.TrailingMaxAngle = 60;
                late = 3;
                _hooked.OnPose = pose => late > 0
                    ? pose with { Rig = oldRig }
                    : pose with { Position = new Vec3(pose.Position.Easting, pose.Position.Northing + 1, pose.Position.Heading) };
            }
            else if (late > 0 && --late == 0)
                overWhenCaughtUp = _driving!.FenceOverInTurn;
        }, speedKmh: 4, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(overWhenCaughtUp, Is.Not.NaN, "the setting was changed in the turn and the place caught up");
            Assert.That(oldRig, Is.Not.EqualTo(0), "the place carries the stamp of the settings it was worked out with");
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off later");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(overWhenCaughtUp + HardFenceGuard.Margin).And.LessThan(overWhenCaughtUp + 1.0),
                "half a metre further over than where the place with the new settings put it, a cycle or two of travel more at most");
        });
    }

    [Test]
    public void AutoSteer_off_and_on_again_between_two_cycles_in_the_turn_measures_the_turn_from_then()
    {
        // Switched off and on again between two cycles (the cycle never sees it off), the turn is measured from where
        // the boom is when AutoSteer came on again, as when a cycle sees it off (Sourcery on fork #686): kept, the
        // start of the turn stopped it at once, and an off seen by no cycle must not count less than one seen.
        Open(pass: 4, hardFence: true);
        double overWhenSwitched = double.NaN;
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (double.IsNaN(overWhenSwitched) && _driving!.FenceOverInTurn >= 0.3)
            {
                overWhenSwitched = _driving.FenceOverInTurn;
                _pipeline.SetAutoSteerEngaged(false);
                _pipeline.SetAutoSteerEngaged(true);
            }
        }, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(overWhenSwitched, Is.Not.NaN, "AutoSteer was switched off and on in the turn");
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off later");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(overWhenSwitched + HardFenceGuard.Margin).And.LessThan(overWhenSwitched + 0.8),
                "half a metre further over than when AutoSteer came on again, a cycle's travel more at most");
        });
    }

    [Test]
    public void AutoSteer_off_by_a_guard_of_the_cycle_and_on_again_before_the_next_measures_the_turn_from_then()
    {
        // A guard of the cycle switches AutoSteer off by writing the pipeline's own field (no reset pending for the
        // next cycle), and a screen switches it on again before the next cycle: the in-turn check saw it on in both
        // cycles, but AutoSteer came on again, and the turn is measured from there (Sourcery on fork #686: kept, the
        // turn's first start stopped it at once). Pushed again while on (the view model's sync does it with every
        // command), it has not come on again: still measured from there, so it still stops.
        var engaged = typeof(GpsPipelineService).GetField("_autoSteerEngaged",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.That(engaged, Is.Not.Null, "the pipeline's AutoSteer field was renamed: this test writes it as a guard does");
        Open(pass: 4, hardFence: true);
        double overWhenSwitched = double.NaN;
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (double.IsNaN(overWhenSwitched) && _driving!.FenceOverInTurn >= 0.3)
            {
                overWhenSwitched = _driving.FenceOverInTurn;
                engaged!.SetValue(_pipeline, false);   // as a guard of the cycle switches it off
                _pipeline.SetAutoSteerEngaged(true);
            }
            else if (!double.IsNaN(overWhenSwitched))
                _pipeline.SetAutoSteerEngaged(true);   // the same state pushed again
        }, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(overWhenSwitched, Is.Not.NaN, "AutoSteer was switched off and on in the turn");
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off later");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(overWhenSwitched + HardFenceGuard.Margin).And.LessThan(overWhenSwitched + 0.8),
                "half a metre further over than when AutoSteer came on again, a cycle's travel more at most");
        });
    }

    [Test]
    public void AutoSteer_off_and_on_again_while_the_cycle_runs_is_measured_from_then_not_switched_off()
    {
        // A screen switches AutoSteer off and on again after the cycle took its state and before the in-turn check
        // switches it off: the check measured the boom against the start of the time AutoSteer was on before, and
        // switched off the operator's new engagement (Sourcery on fork #686). Here the check reads the boom of that
        // cycle a metre further north, over the fence, so the old start stops it at once; the new engagement is
        // measured from its own start by the next cycle, and goes off only half a metre further over than then.
        Open(pass: 4, hardFence: true);
        bool switched = false, hookRan = false;
        double overWhenOnAgain = double.NaN;
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (hookRan && double.IsNaN(overWhenOnAgain))
                overWhenOnAgain = _driving!.FenceOver;   // the cycle that measures the new engagement's start comes next
            if (!switched && _driving!.FenceOverInTurn >= 0.3)
            {
                switched = true;
                _hooked.OnPose = pose =>
                {
                    _hooked.OnPose = null;
                    hookRan = true;
                    _pipeline.SetAutoSteerEngaged(false);
                    _pipeline.SetAutoSteerEngaged(true);
                    return pose with { Position = new Vec3(pose.Position.Easting, pose.Position.Northing + 1, pose.Position.Heading) };
                };
            }
        }, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(hookRan, Is.True, "AutoSteer was switched off and on as the in-turn check read the boom");
            Assert.That(overWhenOnAgain, Is.Not.NaN, "AutoSteer on again was switched off in the cycle it came on again");
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off later");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOver, Is.GreaterThan(overWhenOnAgain + HardFenceGuard.Margin).And.LessThan(overWhenOnAgain + 0.8),
                "half a metre further over than when the new engagement was first measured, a cycle's travel more at most");
        });
    }

    [Test]
    public void AutoSteer_switched_off_by_a_screen_while_the_cycle_runs_is_the_operators_stop_not_the_fences()
    {
        // A screen switches AutoSteer off after the cycle took its state and before the in-turn check switches it off,
        // and not on again: the count of the times it came on is the same, and the check said its own stop for it, the
        // fence's reason and alarm for a stop the operator made (Sourcery on fork #686). Here the check reads the boom
        // of that cycle a metre further north, over the fence by more than the margin: nothing is said for it.
        Open(pass: 4, hardFence: true);
        bool switched = false, hookRan = false;
        var d = DriveNorth(4, 120, 900, i =>
        {
            if (!switched && _driving!.FenceOverInTurn >= 0.3)
            {
                switched = true;
                _hooked.OnPose = pose =>
                {
                    _hooked.OnPose = null;
                    hookRan = true;
                    _pipeline.SetAutoSteerEngaged(false);
                    return pose with { Position = new Vec3(pose.Position.Easting, pose.Position.Northing + 1, pose.Position.Heading) };
                };
            }
        }, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(hookRan, Is.True, "AutoSteer was switched off as the in-turn check read the boom");
            Assert.That(_results.Select(r => r.DisengageReason), Has.None.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(_results.Select(r => r.DisengageReason), Has.None.EqualTo(GpsPipelineService.FenceInTurnUnreadReason));
            Assert.That(_pipeline.IsAutoSteerEngaged, Is.False, "off, as the operator switched it");
        });
        _audio.DidNotReceive().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void A_U_turn_driven_wide_over_a_soft_fence_is_left_alone()
    {
        // A soft fence keeps nothing out: the same turn driven wide goes on over it, as before.
        Open(pass: 4, hardFence: false);
        var d = DriveNorth(4, 120, 900, turnSteerShare: 0.45);

        Assert.Multiple(() =>
        {
            Assert.That(_results.Select(r => r.DisengageReason), Has.None.EqualTo(GpsPipelineService.FenceInTurnReason));
            Assert.That(d.FenceOverInTurn, Is.GreaterThan(1.0), "the turn driven wide took the boom over the soft fence");
        });
    }

    // A hard obstacle chosen as Go around, 9 m right of pass 3 (E -8): too far for the pass to bend
    // round it (half the boom and the margin are 7 m), so on the pass the boom's end goes by 3 m
    // clear of it. Off the pass nothing kept the boom out of it but the look-ahead.
    private static (double E, double N)[] GoAroundRightOfPass3(double south, double north)
        => new[] { (1.0, south), (5.0, south), (5.0, north), (1.0, north) };

    [Test]
    public void EngagedAtACrawlOffTheLineBesideAHardObstacle_AutoSteerGoesOffBeforeTheBoomIsInIt()
    {
        // 4.5 m right of the pass, pulling away at 1 km/h, the boom 0.6 m short of the obstacle and its
        // right end 1.5 m inside the obstacle's width: AutoSteer steers left for the line and the right
        // end swings forward into it. Two seconds of travel at 1 km/h are 0.56 m, less than the least
        // the look-ahead looked at, so nothing was looked at (the beta robot on Casa, simulator: put
        // by hand beside a hard Go around obstacle, 4.5 m off the line, engaged at 0.28 m/s, a 12 m
        // implement 1.2 m in it with AutoSteer on for 7 s).
        Open(pass: 3, obstacle: GoAroundRightOfPass3(south: -64.9, north: -60.9), at: ObstacleAction.GoRound);
        var d = DriveNorth(-3.5, -70, 300, speedKmh: 1);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null, "AutoSteer went off");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleReason(0)));
            Assert.That(d.WorstIn, Is.EqualTo(0), "no point of the boom in the obstacle");
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void EngagedOffTheLineWithTheBoomAlreadyInAHardGoAroundObstacle_AutoSteerGoesOffAtOnce()
    {
        // 4.5 m right of the pass beside a hard strip, the boom's right end 1.5 m in it. AutoSteer
        // steers left, out of it: nothing is heading in, and only an obstacle the pass turns at was
        // asked whether the boom is in it. Off the line no bend keeps the boom out of this one either.
        Open(pass: 3, obstacle: GoAroundRightOfPass3(south: -80, north: -20), at: ObstacleAction.GoRound);
        var d = DriveNorth(-3.5, -50, 100);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null.And.LessThan(-49), "AutoSteer went off within a metre");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleInReason(0)));
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void StandingStillOffTheLineBesideAHardObstacle_NothingIsLookedAt()
    {
        // Not moving, the boom 0.6 m short of the obstacle: a parked tractor is not heading anywhere.
        Open(pass: 3, obstacle: GoAroundRightOfPass3(south: -64.9, north: -60.9), at: ObstacleAction.GoRound);
        var d = DriveNorth(-3.5, -70, 30, speedKmh: 0);

        Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
    }

    [Test]
    public void OnThePassBesideAHardGoAroundObstacleItClears_AutoSteerStaysOn()
    {
        // On pass 3 the boom's right end goes by 3 m from the strip, at a crawl and at speed.
        Open(pass: 3, obstacle: GoAroundRightOfPass3(south: -80, north: -20), at: ObstacleAction.GoRound);
        // The crawl from 3 m short of the strip to 4 m along it: from N -90 its 100 cycles ended
        // 7 m short of it and looked at nothing beside it (Sourcery on fork #315).
        var slow = DriveNorth(-8, -83, 260, speedKmh: 1);
        var fast = DriveNorth(-8, -90, 400);

        Assert.Multiple(() =>
        {
            Assert.That(slow.OffAtN, Is.Null, slow.Last.DisengageReason);
            Assert.That(slow.N, Is.GreaterThan(-77), "crawled along the strip");
            Assert.That(fast.OffAtN, Is.Null, fast.Last.DisengageReason);
            Assert.That(fast.WorstIn, Is.EqualTo(0));
            Assert.That(fast.N, Is.GreaterThan(-20), "driven past the strip");
        });
    }

    // A hard strip chosen as Go around, 6.6 m right of pass 3 (E -8), with a safety margin of 0.5 m:
    // the pass is not bent (half the boom and the margin are 6.5 m) and on it the boom's right end
    // goes by 0.6 m from the strip.
    private static (double E, double N)[] GoAroundCloseRightOfPass3(double south, double north)
        => new[] { (-1.4, south), (3.0, south), (3.0, north), (-1.4, north) };

    [Test]
    public void EngagedNearTheLineWithTheBoomInAHardGoAroundObstacle_AutoSteerGoesOffAtOnce()
    {
        // 1.3 m right of the pass, under the 1.5 m that count as off the line, the boom's right end
        // 0.7 m in the strip. Near the line a Go around obstacle was not looked at at all: the bend
        // keeps the boom the margin out of it, and a tractor more than the margin off the pass had
        // spent that (the beta robot on Olival, simulator: engaged 0.45 m off the pass at 1 km/h,
        // heading away from it, 1.3 m off before it came back, a 12 m implement 0.4 m in a hard Go
        // around obstacle with AutoSteer on).
        ConfigurationStore.Instance.Guidance.GoAroundMargin = 0.5;
        Open(pass: 3, obstacle: GoAroundCloseRightOfPass3(south: -80, north: -20), at: ObstacleAction.GoRound);
        var d = DriveNorth(-6.7, -50, 100);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Not.Null.And.LessThan(-49), "AutoSteer went off within a metre");
            Assert.That(d.Last.DisengageReason, Is.EqualTo(GpsPipelineService.HardObstacleInReason(0)));
        });
        _audio.Received().Play(SoundEffect.UTurnTooClose);
    }

    [Test]
    public void NearTheLineWithTheBoomShortOfAHardGoAroundObstacle_AutoSteerStaysOn()
    {
        // 0.3 m right of the pass the boom's right end is 0.3 m short of the strip: AutoSteer steers
        // back to the line and nothing is in the obstacle.
        ConfigurationStore.Instance.Guidance.GoAroundMargin = 0.5;
        Open(pass: 3, obstacle: GoAroundCloseRightOfPass3(south: -80, north: -20), at: ObstacleAction.GoRound);
        var d = DriveNorth(-7.7, -50, 300);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.WorstIn, Is.EqualTo(0), "no point of the boom in the strip");
            Assert.That(d.N, Is.GreaterThan(-20), "driven past the strip");
        });
    }

    [Test]
    public void OnThePassBentRoundAHardGoAroundObstacle_AutoSteerStaysOn()
    {
        // A hard box 5 m right of pass 3: the pass bends 2 m left round it, and the boom follows the
        // bend the margin clear of the box, at a crawl and at speed.
        var box = new[] { (-3.0, -62.0), (1.0, -62.0), (1.0, -58.0), (-3.0, -58.0) };
        Open(pass: 3, obstacle: box, at: ObstacleAction.GoRound);
        var fast = DriveNorth(-8, StartN, 600);

        Assert.Multiple(() =>
        {
            Assert.That(fast.OffAtN, Is.Null, fast.Last.DisengageReason);
            Assert.That(fast.WorstIn, Is.EqualTo(0), "no point of the boom in the box");
            Assert.That(fast.N, Is.GreaterThan(-40), "driven past the box");
        });
    }

    // A low Go around obstacle (a ditch) the boom passes over (fork only): the pass keeps the tractor's room from it
    // alone (half its track, 0.3 m, its pivot inside the bend of a front implement's line and the margin: about
    // 4.2 m here), where any other obstacle keeps half the boom and the margin (7 m).

    [Test]
    public void BesideALowGoAroundObstacleTheBoomPassesOver_ThePassIsNotBentWhenTheTractorHasRoom()
    {
        // The box 5 m right of pass 3, a ditch: the tractor has its room, so the pass runs on straight and the boom
        // goes 1 m over the ditch. A hard box bends the pass 2 m left (the test above).
        var box = new[] { (-3.0, -62.0), (1.0, -62.0), (1.0, -58.0), (-3.0, -58.0) };
        Open(pass: 3, obstacle: box, at: ObstacleAction.GoRound, low: true, boomPassesOverLow: true);
        var d = DriveNorth(-8, StartN, 600);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.MinE, Is.GreaterThan(-8.3), "the pass not bent");
            Assert.That(d.WorstIn, Is.GreaterThan(0.5), "the boom over the ditch");
            Assert.That(d.TractorIn, Is.EqualTo(0), "no wheel in it");
            Assert.That(d.N, Is.GreaterThan(-40), "driven past the box");
        });
    }

    [Test]
    public void BesideALowGoAroundObstacle_ThePassBendsForTheBoomWhenItsProfileDoesNotPassOver()
    {
        var box = new[] { (-3.0, -62.0), (1.0, -62.0), (1.0, -58.0), (-3.0, -58.0) };
        Open(pass: 3, obstacle: box, at: ObstacleAction.GoRound, low: true);
        var d = DriveNorth(-8, StartN, 600);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.MinE, Is.LessThan(-9.5), "bent about 2 m left, as round a hard one");
            Assert.That(d.WorstIn, Is.EqualTo(0), "no point of the boom in the box");
        });
    }

    [TestCase(true, Description = "a ditch the boom passes over")]
    [TestCase(false, Description = "hard")]
    public void AGoAroundObstacleAcrossThePass_TheTractorAlwaysGoesRoundIt(bool lowPassedOver)
    {
        // A box 4 m wide across pass 3: the pass bends round it. Round a hard one by half the boom and the margin
        // (7 m from its edge: 9 m off the pass), round a ditch the boom passes over by the tractor's room alone
        // (about 4.2 m: 6.2 m off the pass). Neither puts a wheel in it.
        var box = new[] { (-10.0, -62.0), (-6.0, -62.0), (-6.0, -58.0), (-10.0, -58.0) };
        Open(pass: 3, obstacle: box, at: ObstacleAction.GoRound, low: lowPassedOver, boomPassesOverLow: lowPassedOver);
        var d = DriveNorth(-8, StartN, 700);
        double off = Math.Max(-8 - d.MinE, d.MaxE + 8);

        Assert.Multiple(() =>
        {
            Assert.That(d.OffAtN, Is.Null, d.Last.DisengageReason);
            Assert.That(d.TractorIn, Is.EqualTo(0), "no wheel in it");
            Assert.That(d.N, Is.GreaterThan(-40), "driven past the box");
            if (lowPassedOver)
            {
                Assert.That(off, Is.GreaterThan(5.5).And.LessThan(7.5), "the tractor's room alone");
                Assert.That(d.WorstIn, Is.GreaterThan(0.5), "the boom over the ditch");
            }
            else
            {
                Assert.That(off, Is.GreaterThan(8.5), "half the boom and the margin");
                Assert.That(d.WorstIn, Is.EqualTo(0), "no point of the boom in the box");
            }
        });
    }

    // Fork Extras › Go around, low obstacles and the obstacle tools, switched off (fork only): the official app reads the
    // fork's file by isDriveThrough and isHard, so a Go around obstacle has a U-turn before it and a low one is hard.
    // The drive with the extra off is, cycle by cycle, the drive with the obstacle chosen so.

    private Drive DriveWith(ObstacleAction at, bool low, bool extraOff, (double E, double N)[] box)
    {
        TearDown();
        SetUp();
        if (extraOff) ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.Obstacles;
        Open(pass: 3, obstacle: box, at: at, low: low, boomPassesOverLow: low);
        return DriveNorth(-8, StartN, 700);
    }

    [Test]
    public void Switched_off_on_the_Fork_Extras_page_a_Go_around_obstacle_across_the_pass_gets_a_U_turn_as_official()
    {
        var box = new[] { (-10.0, -62.0), (-6.0, -62.0), (-6.0, -58.0), (-10.0, -58.0) };
        var on = DriveWith(ObstacleAction.GoRound, low: false, extraOff: false, box);
        var off = DriveWith(ObstacleAction.GoRound, low: false, extraOff: true, box);
        var turn = DriveWith(ObstacleAction.Turn, low: false, extraOff: false, box);

        Assert.Multiple(() =>
        {
            Assert.That(Math.Max(-8 - on.MinE, on.MaxE + 8), Is.GreaterThan(8.5), "on: the pass bends round it");
            Assert.That(off.Steers, Is.EqualTo(turn.Steers).Within(1e-9), "off: steered as a U-turn obstacle");
            Assert.That(off.OffAtN, Is.EqualTo(turn.OffAtN));
            Assert.That(off.Last.DisengageReason, Is.EqualTo(turn.Last.DisengageReason));
            Assert.That(off.Steers, Is.Not.EqualTo(on.Steers), "off: not the bend round it (a U-turn before it, onto the next pass)");
        });
    }

    [Test]
    public void Switched_off_on_the_Fork_Extras_page_a_low_obstacle_the_boom_passes_over_is_hard_as_official()
    {
        // The ditch 5 m right of pass 3 (a Go around obstacle the boom passes over: on, the pass runs straight and the
        // boom goes 1 m over it). Off, it is a hard U-turn obstacle: the drive of a hard U-turn box there.
        var box = new[] { (-3.0, -62.0), (1.0, -62.0), (1.0, -58.0), (-3.0, -58.0) };
        var on = DriveWith(ObstacleAction.GoRound, low: true, extraOff: false, box);
        var off = DriveWith(ObstacleAction.GoRound, low: true, extraOff: true, box);
        var hard = DriveWith(ObstacleAction.Turn, low: false, extraOff: false, box);

        Assert.Multiple(() =>
        {
            Assert.That(on.WorstIn, Is.GreaterThan(0.5), "on: the boom over the ditch");
            Assert.That(off.Steers, Is.EqualTo(hard.Steers).Within(1e-9), "off: steered as beside a hard U-turn obstacle");
            Assert.That(off.OffAtN, Is.EqualTo(hard.OffAtN));
            Assert.That(off.Last.DisengageReason, Is.EqualTo(hard.Last.DisengageReason));
            Assert.That(off.WorstIn, Is.EqualTo(hard.WorstIn), "off: kept out of it as from a hard one");
        });
    }

    /// <summary>The tool's position as the pipeline reads it, with a step run as the cycle reads the pose, once a cycle
    /// (<see cref="OnPose"/>, which may give another pose): a screen's command arriving while the cycle runs, or a
    /// control loop late with a change of the settings.</summary>
    private sealed class HookedToolPosition : IToolPositionService
    {
        private readonly IToolPositionService _inner;
        public Func<ToolPose, ToolPose>? OnPose;

        public HookedToolPosition(IToolPositionService inner) => _inner = inner;

        public ToolPose Pose
        {
            get
            {
                var pose = _inner.Pose;
                var hook = OnPose;
                return hook == null ? pose : hook(pose);
            }
        }

        public Vec3 ToolPosition => _inner.ToolPosition;
        public Vec3 ToolPivotPosition => _inner.ToolPivotPosition;
        public double ToolHeading => _inner.ToolHeading;
        public bool HasPosition => _inner.HasPosition;
        public Vec3 TankPosition => _inner.TankPosition;
        public Vec3 HitchPosition => _inner.HitchPosition;
        public bool IsToolPositionReady => _inner.IsToolPositionReady;
        public void Update(Vec3 vehiclePivot, double vehicleHeading) => _inner.Update(vehiclePivot, vehicleHeading);
        public (Vec3 left, Vec3 right) GetToolEdgePositions() => _inner.GetToolEdgePositions();
        public Vec3 GetSectionPosition(int sectionIndex, double sectionLeft, double sectionRight)
            => _inner.GetSectionPosition(sectionIndex, sectionLeft, sectionRight);
        public (Vec3 left, Vec3 right) GetSectionEdgePositions(double sectionLeft, double sectionRight)
            => _inner.GetSectionEdgePositions(sectionLeft, sectionRight);
        public void ResetTrailingState(Vec3 vehiclePivot, double vehicleHeading) => _inner.ResetTrailingState(vehiclePivot, vehicleHeading);
    }
}
