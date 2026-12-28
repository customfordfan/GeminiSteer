// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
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
/// The side picked with the U-turn arrow is kept when AutoSteer goes off before the turn starts,
/// for the same end: the same track, the same pass and the same way along it (fork only). It was
/// dropped with the turn, so the turn planned once AutoSteer was on again went back to the side
/// the arrow had sent it away from (a tester's olive grove, 4 Dec 2026: the pressure sensor took
/// AutoSteer off as he pressed the arrow, and engaged again 10 s later the turn went back onto the
/// pass already sprayed). On another pass, or turned round, left and right are another side of the
/// field, and the arrow is forgotten.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class UTurnArrowKeptPipelineTests
{
    private const double Wheelbase = 2.9;
    private const double SpeedKmh = 8;
    private const double Width = 6;
    private static double PassX(int n) => n * Width + Width / 2;

    private readonly Wgs84 _origin = new(43.7128, -74.006);
    private LocalPlane _plane = null!;
    private GpsService _gpsService = null!;
    private ToolPositionService _toolPosition = null!;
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
        config.Tool.IsToolFrontFixed = false;
        config.Tool.IsToolRearFixed = true;
        config.Tool.IsToolTrailing = false;
        config.Tool.IsToolTBT = false;
        config.Vehicle.ThreePointHitchLength = 1.0;
        config.Vehicle.TrackWidth = 1.9;
        config.Tool.WorkingPointFromHitch = 0;
        config.Guidance.UTurnRadius = 6;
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
        _pipeline = new GpsPipelineService(
            _gpsService, toolPosition, new TrackGuidanceService(),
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
        _pipeline.SynchronousMode = true;
        _pipeline.Start();
        _results = new List<GpsCycleResult>();
        _pipeline.CycleCompleted += r => _results.Add(r);

        // A field 120 m wide and 300 m long, a soft fence; the AB line north along x = 0.
        _pipeline.SetHasActiveField(true);
        _pipeline.SetBoundary(new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-60, -150, 0), new(60, -150, 0), new(60, 150, 0), new(-60, 150, 0) },
            },
        });
        _pipeline.SetActiveTrack(Models.Track.Track.FromABLine("AB", new Vec3(0, -150, 0), new Vec3(0, 150, 0)), 0, 0);
        _pipeline.SetYouTurnConfig(uTurnSkipRows: 0, isSkipWorkedMode: false,
            headlandCalculatedWidth: 10, headlandDistance: 10, isAlternateSkipMode: false);
        _pipeline.SetYouTurnEnabled(true);
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.Stop();
        _gpsService.Stop();
    }

    private GpsCycleResult Cycle(double e, double n, double headingDeg = 0)
    {
        double heading = headingDeg * Math.PI / 180;
        _toolPosition.Update(new Vec3(e, n, heading), heading);
        var w = _plane.ConvertGeoCoordToWgs84(new GeoCoord(n, e));
        _gpsService.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position
            {
                Latitude = w.Latitude, Longitude = w.Longitude,
                Heading = headingDeg, Speed = SpeedKmh / 3.6,
            },
            FixQuality = 4,
            IsValid = true,
        });
        return _results[^1];
    }

    // Drives north on the pass at x = e from y until a turn is planned at the far end, at most to y 120.
    private (GpsCycleResult Planned, double N) DriveUntilPlanned(double e, double n)
    {
        for (; n < 120; n += SpeedKmh / 3.6 * 0.1)
        {
            var r = Cycle(e, n);
            Assert.That(r.AutoSteerDisengagedThisCycle, Is.False, r.DisengageReason);
            if (r.YouTurn?.TurnPath != null) return (r, n);
        }
        Assert.Fail("no turn planned at the far end");
        return default;
    }

    // Drives south on the pass at x = e from y until a turn is planned at the near end, at most to y -120.
    private GpsCycleResult DriveSouthUntilPlanned(double e, double n)
    {
        for (; n > -120; n -= SpeedKmh / 3.6 * 0.1)
        {
            var r = Cycle(e, n, 180);
            Assert.That(r.AutoSteerDisengagedThisCycle, Is.False, r.DisengageReason);
            if (r.YouTurn?.TurnPath != null) return r;
        }
        Assert.Fail("no turn planned at the near end");
        return default!;
    }

    // From pass 0 the turn goes left by itself; the arrow sends it right. AutoSteer goes off and
    // comes back on further along the same pass: the turn planned again still goes right.
    [Test]
    public void The_arrow_s_side_holds_when_AutoSteer_comes_back_on_on_the_same_pass()
    {
        _pipeline.SetAutoSteerEngaged(true);
        var (planned, n) = DriveUntilPlanned(PassX(0), 0);
        Assert.That(planned.YouTurn!.IsTurnLeft, Is.True, "the scenario: from pass 0 the turn goes left by itself");

        _pipeline.SetNextUTurnDirectionLeftOverride(false);
        var swapped = Cycle(PassX(0), n += 0.2);
        Assert.That(swapped.YouTurn!.IsTurnLeft, Is.False, "the arrow sends it right");
        Assert.That(swapped.YouTurn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(1)).Within(0.01));

        _pipeline.SetAutoSteerEngaged(false);
        for (int i = 0; i < 20; i++) Cycle(PassX(0), n += 0.2);
        Assert.That(_results[^1].YouTurn?.TurnPath, Is.Null, "AutoSteer off drops the turn");

        _pipeline.SetAutoSteerEngaged(true);
        var (again, _) = DriveUntilPlanned(PassX(0), n + 0.2);
        Assert.Multiple(() =>
        {
            Assert.That(again.YouTurn!.IsTurnLeft, Is.False, "still the arrow's side");
            Assert.That(again.YouTurn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(1)).Within(0.01), "onto pass 1");
        });
    }

    // Moved to pass -1 with AutoSteer off, the arrow's right is not kept: there the turn goes left
    // by itself, as with no arrow pressed.
    [Test]
    public void The_arrow_is_forgotten_when_AutoSteer_comes_back_on_on_another_pass()
    {
        _pipeline.SetAutoSteerEngaged(true);
        var (_, n) = DriveUntilPlanned(PassX(0), 0);
        _pipeline.SetNextUTurnDirectionLeftOverride(false);
        Assert.That(Cycle(PassX(0), n += 0.2).YouTurn!.IsTurnLeft, Is.False, "the arrow sends it right");

        _pipeline.SetAutoSteerEngaged(false);
        for (int i = 0; i < 20; i++) Cycle(PassX(-1), n += 0.2);

        _pipeline.SetAutoSteerEngaged(true);
        var (again, _) = DriveUntilPlanned(PassX(-1), n + 0.2);
        Assert.Multiple(() =>
        {
            Assert.That(again.YouTurn!.IsTurnLeft, Is.True, "left by itself, the arrow forgotten");
            Assert.That(again.YouTurn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(-2)).Within(0.01), "onto pass -2");
        });
    }

    // Turned round on the same pass with AutoSteer off, the arrow's left is the other side of the
    // field. The way along the pass is found again in every cycle, AutoSteer on or off
    // (GuidanceStep), so the first cycle with AutoSteer on again already has the new way and the
    // arrow is forgotten: heading south from pass 0 the turn goes right by itself, onto pass -1,
    // where a kept "left" would send it onto pass 1 (Sourcery on fork #497).
    [Test]
    public void The_arrow_is_forgotten_when_the_tractor_is_turned_round_with_AutoSteer_off()
    {
        _pipeline.SetAutoSteerEngaged(true);
        var (_, n) = DriveUntilPlanned(PassX(0), 0);
        _pipeline.SetNextUTurnDirectionLeftOverride(true);
        Assert.That(Cycle(PassX(0), n += 0.2).YouTurn!.IsTurnLeft, Is.True, "the arrow asks for the side it had: left");

        _pipeline.SetAutoSteerEngaged(false);
        for (int i = 0; i < 20; i++) Cycle(PassX(0), n -= 0.2, 180);

        _pipeline.SetAutoSteerEngaged(true);
        var again = DriveSouthUntilPlanned(PassX(0), n - 0.2);
        Assert.Multiple(() =>
        {
            Assert.That(again.YouTurn!.IsTurnLeft, Is.False, "right by itself, the arrow forgotten");
            Assert.That(again.YouTurn.NextTrack!.Points[0].Easting, Is.EqualTo(PassX(-1)).Within(0.01), "onto pass -1");
        });
    }
}
