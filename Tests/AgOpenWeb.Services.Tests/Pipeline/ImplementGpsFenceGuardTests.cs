// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Guidance;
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
/// The hard fence and hard obstacle stops with both parts of their look at work (fork only): the implement where its own
/// GPS puts it while that receiver is trusted (the model's place turned about the pin,
/// <see cref="ImplementSectionHeading.PlacedRad"/>), and the wheels turned from where they are towards the angle asked no
/// faster than the steering turns them (<see cref="DrivenCurvature"/>, <see cref="FenceGuardSlowWheelsTests"/>). The two
/// came from two branches; each of the first three tests fails when the join drops one of them. The look also holds the
/// implement at the slide its GPS finds, and watches the tractor itself.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class ImplementGpsFenceGuardTests
{
    private const double Wheelbase = 2.9;
    private const double Width = 6;
    private const double WheelSpeedDegS = 15;

    private readonly Wgs84 _origin = new(43.7128, -74.006);
    private LocalPlane _plane = null!;
    private GpsService _gpsService = null!;
    private ToolPositionService _toolPosition = null!;
    private GpsPipelineService _pipeline = null!;
    private ImplementSectionHeading _implementGps = null!;
    private List<GpsCycleResult> _results = null!;

    private void Start(bool trailed)
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        config.Vehicle.AntennaPivot = 0;
        config.Vehicle.AntennaOffset = 0;
        config.Vehicle.AntennaHeight = 0;
        config.Vehicle.Wheelbase = Wheelbase;
        config.Vehicle.MaxSteerAngle = 35;
        config.Vehicle.FrontHitchLength = 4.5;
        config.Vehicle.HitchLength = 1.7;
        config.Tool.Width = Width;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, Width * 100);
        config.Tool.Overlap = 0;
        config.Tool.IsToolFrontFixed = !trailed;
        config.Tool.IsToolRearFixed = false;
        config.Tool.IsToolTrailing = trailed;
        config.Tool.IsToolTBT = false;
        config.Tool.TrailingHitchLength = 5;
        config.Tool.TrailingToolToPivotLength = 0;
        config.Tool.WorkingPointFromHitch = 0;
        config.Guidance.UTurnRadius = 8;

        _gpsService = new GpsService();
        _gpsService.Start();
        _toolPosition = new ToolPositionService(config);
        var coverage = new CoverageMapService(config);
        var sectionControl = new SectionControlService(_toolPosition, coverage, config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gpsService, config);
        var headingFusion = Substitute.For<IGpsHeadingFusionService>();
        headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
            .Returns(ci => ci.ArgAt<double>(0));
        _pipeline = new GpsPipelineService(
            _gpsService, _toolPosition, new TrackGuidanceService(),
            sectionControl, coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    new Geometry.PolygonOffsetService(), config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
                NullLogger<YouTurnStateMachine>.Instance, config),
            Substitute.For<IAudioService>(),
            new PipelineIntents(),
            headingFusion,
            NullLogger<GpsPipelineService>.Instance,
            config,
            new PositionEstimator());

        _plane = new LocalPlane(_origin, new SharedFieldProperties());
        _pipeline.SetLocalPlane(_plane);
        _implementGps = new ImplementSectionHeading();
        _pipeline.ImplementHeading = _implementGps;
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

    [Test]
    public void A_drill_its_GPS_finds_slid_towards_the_fence_stops_before_it_crosses()
    {
        // The drill slides 10° towards the fence on E 5.6, coming onto the line from 1 m beside it. Where the model has
        // the drill it stays inside until it is too late.
        var byModel = Drive(trailed: true, fenceE: 5.6, east: 1, headingDeg: 25, wheelsDeg: 10, slidDeg: -10, gpsTrusted: false);
        TearDown();
        var byGps = Drive(trailed: true, fenceE: 5.6, east: 1, headingDeg: 25, wheelsDeg: 10, slidDeg: -10, gpsTrusted: true);

        Assert.Multiple(() =>
        {
            Assert.That(byModel.FenceOver, Is.GreaterThan(2 * HardFenceGuard.Margin), "by the model alone the drill goes far over");
            Assert.That(byGps.Why ?? "", Does.Contain("heading across the hard boundary"));
            Assert.That(byGps.FenceOver, Is.LessThan(HardFenceGuard.Margin), "stopped with the drill still inside the margin");
        });
    }

    [Test]
    public void With_no_trusted_implement_GPS_wheels_still_turned_the_wrong_way_are_seen()
    {
        // A front boom, the implement's GPS not trusted (the sections' turn 0): the model's place, and the wheels 30°
        // right while the line asks left.
        var open = Drive(trailed: false, fenceE: 900, east: 1, headingDeg: 10, wheelsDeg: 30, slidDeg: 0, gpsTrusted: false);
        TearDown();
        var d = Drive(trailed: false, fenceE: open.FurthestE - 1.3, east: 1, headingDeg: 10, wheelsDeg: 30, slidDeg: 0, gpsTrusted: false);

        Assert.Multiple(() =>
        {
            Assert.That(open.Why, Is.Null, "nothing stops it with the fence far away");
            Assert.That(d.Why ?? "", Does.Contain("heading across the hard boundary"));
            Assert.That(d.FenceOver, Is.LessThan(HardFenceGuard.Margin));
        });
    }

    [Test]
    public void A_drill_its_GPS_finds_in_a_hard_obstacle_beside_the_line_takes_AutoSteer_off()
    {
        // Straight on the line, the drill's end is on E 3.0 by the model and E 3.8 slid 10°: the obstacle starts on E 3.2.
        // By the model the only stop is the tractor's own (a U-turn obstacle with no turn before it).
        var byModel = Drive(trailed: true, fenceE: 900, east: 0, headingDeg: 0, wheelsDeg: 0, slidDeg: -10, gpsTrusted: false, obstacleE: 3.2);
        TearDown();
        var byGps = Drive(trailed: true, fenceE: 900, east: 0, headingDeg: 0, wheelsDeg: 0, slidDeg: -10, gpsTrusted: true, obstacleE: 3.2);

        Assert.Multiple(() =>
        {
            Assert.That(byModel.Why ?? "", Does.Not.Contain("the implement"), "the model has the drill clear of it");
            Assert.That(byGps.Why, Is.EqualTo(GpsPipelineService.HardObstacleReason(0)).Or.EqualTo(GpsPipelineService.HardObstacleInReason(0)));
        });
    }

    [Test]
    public void A_drill_held_slid_towards_the_fence_is_not_taken_to_swing_back_in_line()
    {
        // Slid 10° and staying so, at 14 km/h: pulled back in line behind the pin over the look-ahead, as the tool position
        // pulls it, the drill was taken to come clear of the fence, and AutoSteer drove it 1.3 m over. (A narrow tractor, so
        // that its own wheels are not what stops it.)
        var open = Drive(trailed: true, fenceE: 900, east: 1, headingDeg: 10, wheelsDeg: -10, slidDeg: -10, gpsTrusted: true, kmh: 14, wheelSpeed: 30, sideStep: false, track: 0.4);
        TearDown();
        var d = Drive(trailed: true, fenceE: open.FurthestE - 1.3, east: 1, headingDeg: 10, wheelsDeg: -10, slidDeg: -10, gpsTrusted: true, kmh: 14, wheelSpeed: 30, sideStep: false, track: 0.4);

        Assert.Multiple(() =>
        {
            Assert.That(open.Why, Is.Null, "nothing stops it with the fence far away");
            Assert.That(d.Why, Is.EqualTo(GpsPipelineService.ImplementAcrossFenceReason));
            Assert.That(d.FenceOver, Is.LessThan(HardFenceGuard.Margin));
        });
    }

    [Test]
    public void A_tractor_about_to_cross_the_fence_ahead_of_its_towed_implement_takes_AutoSteer_off()
    {
        // The drill's line is 6.7 m behind the rear axle: its end is still inside as the tractor's front wheel crosses.
        var open = Drive(trailed: true, fenceE: 900, east: 1, headingDeg: 40, wheelsDeg: 10, slidDeg: 0, gpsTrusted: false, sideStep: false);
        TearDown();
        var d = Drive(trailed: true, fenceE: open.TractorE - 1.3, east: 1, headingDeg: 40, wheelsDeg: 10, slidDeg: 0, gpsTrusted: false, sideStep: false);

        Assert.Multiple(() =>
        {
            Assert.That(open.Why, Is.Null, "nothing stops it with the fence far away");
            Assert.That(d.Why, Is.EqualTo(GpsPipelineService.TractorAcrossFenceReason));
            Assert.That(d.TractorE - (open.TractorE - 1.3), Is.LessThan(HardFenceGuard.Margin), "no wheel past the margin");
        });
    }

    /// <summary>
    /// AutoSteer put on at N 0, <paramref name="east"/> m right of the AB line on E 0, at <paramref name="kmh"/> with wheels
    /// turning <paramref name="wheelSpeed"/> °/s from <paramref name="wheelsDeg"/>, for 7 s or until it goes off. The drill is really turned
    /// <paramref name="slidDeg"/> about its pin from the model; the app knows it only with <paramref name="gpsTrusted"/>.
    /// <paramref name="sideStep"/> false: no S onto the line beside the fence, so the fence stop is alone.
    /// </summary>
    private (string? Why, double FenceOver, double FurthestE, double TractorE) Drive(bool trailed, double fenceE, double east, double headingDeg,
        double wheelsDeg, double slidDeg, bool gpsTrusted, double? obstacleE = null, double kmh = 10, double wheelSpeed = WheelSpeedDegS, bool sideStep = true, double track = 1.9)
    {
        Start(trailed);
        ConfigurationStore.Instance.AutoSteer.WheelSpeedDegS = wheelSpeed;
        ConfigurationStore.Instance.Vehicle.TrackWidth = track;
        if (!sideStep) ConfigurationStore.Instance.ForkExtras.Off = ForkExtra.SideStepBesideHardFence;
        var boundary = new Boundary { OuterBoundary = Box(-200, fenceE, -200, 400) };
        if (obstacleE is double o)
        {
            var obstacle = Box(o, o + 10, -20, 40);
            obstacle.AtObstacle = ObstacleAction.Turn;
            boundary.InnerBoundaries.Add(obstacle);
        }
        _pipeline.SetBoundary(boundary);
        _pipeline.SetActiveTrack(new Models.Track.Track
        {
            Name = "AB",
            Points = new List<Vec3> { new(0, -150, 0), new(0, 350, 0) },
            Type = Models.Track.TrackType.ABLine,
        }, 0, 0);
        _pipeline.SetHasActiveField(true);
        _pipeline.SetAutoSteerEngaged(true);

        const double dt = 0.1;
        double speed = kmh / 3.6, halfTrack = ConfigurationStore.Instance.Vehicle.TrackWidth / 2;
        double e = east, n = 0, h = headingDeg * Math.PI / 180, wheels = wheelsDeg, slid = slidDeg * Math.PI / 180;
        double over = 0, furthest = double.MinValue, tractor = double.MinValue;
        // The implement already in line behind the way driven before (the tool position holds it rigid for its first 50 updates).
        for (int i = 120; i > 0; i--)
            _toolPosition.Update(new Vec3(e - Math.Sin(h) * i * 0.2, n - Math.Cos(h) * i * 0.2, h), h);
        for (int i = 0; i < 70; i++)
        {
            _toolPosition.Update(new Vec3(e, n, h), h);
            var pose = _toolPosition.Pose;
            var pin = _toolPosition.HitchPosition;
            // As the control tick does with the implement's trusted fixes.
            if (gpsTrusted) _implementGps.Set(slid, Environment.TickCount64);
            _implementGps.Place(pin, pose.Position, pose.Heading, speed, Environment.TickCount64);
            var (re, _, rh) = Models.GPS.ImplementSectionPlacement.TurnAboutPin(pin.Easting, pin.Northing,
                pose.Position.Easting, pose.Position.Northing, pose.Heading, slid);
            double end = re + Math.Abs(Math.Cos(rh)) * Width / 2;
            furthest = Math.Max(furthest, end);
            over = Math.Max(over, end - fenceE);
            // The tractor's outermost wheel, at the rear or the front axle.
            tractor = Math.Max(tractor, e + Math.Max(0, Math.Sin(h) * Wheelbase) + Math.Abs(Math.Cos(h)) * halfTrack);

            var w = _plane.ConvertGeoCoordToWgs84(new GeoCoord(n, e));
            _gpsService.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                {
                    Latitude = w.Latitude,
                    Longitude = w.Longitude,
                    Heading = (h * 180 / Math.PI + 360) % 360,
                    Speed = speed,
                },
                FixQuality = 4,
                IsValid = true,
            });
            var r = _results[^1];
            if (r.AutoSteerDisengagedThisCycle) return (r.DisengageReason, over, furthest, tractor);
            wheels += Math.Clamp(r.Guidance!.SteerAngle - wheels, -wheelSpeed * dt, wheelSpeed * dt);
            h += speed * dt / Wheelbase * Math.Tan(wheels * Math.PI / 180);
            e += Math.Sin(h) * speed * dt;
            n += Math.Cos(h) * speed * dt;
        }
        return (null, over, furthest, tractor);
    }

    private static BoundaryPolygon Box(double west, double east, double south, double north) => new()
    {
        Points = new List<BoundaryPoint> { new(west, south, 0), new(east, south, 0), new(east, north, 0), new(west, north, 0) },
        IsHard = true,
    };
}
