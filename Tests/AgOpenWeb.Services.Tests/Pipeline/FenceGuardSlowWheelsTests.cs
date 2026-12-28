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
/// The fence guard with wheels that turn slower than the line asks (fork only). The beta robot (Eucaliptal, simulator,
/// the night of 21 Dec 2026) engaged AutoSteer 45° off a line near a hard fence and sped the tractor up to 15.5 km/h
/// before it was on the line; with its wheels turning 15°/s they were still right when the line asked hard left, the
/// tractor ran on past the line towards the fence, and the guard, looking along the angle asked, saw the 8 m front boom
/// turn back in: its end went 1.4 m over the fence with AutoSteer on. The guard now looks from where the wheels are
/// (the curvature the tractor drives) towards the angle asked, at the steering's wheel speed.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class FenceGuardSlowWheelsTests
{
    private const double Wheelbase = 2.9;
    private const double Hitch = 4.5;
    private const double Reach = 4;
    private const double WheelSpeedDegS = 15;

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
        config.Vehicle.MaxSteerAngle = 35;
        config.Tool.Width = 8;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 800);
        config.Tool.Overlap = 0;
        config.Tool.IsToolFrontFixed = true;
        config.Tool.IsToolRearFixed = false;
        config.Tool.IsToolTrailing = false;
        config.Tool.IsToolTBT = false;
        config.Vehicle.ThreePointHitchLength = config.Vehicle.FrontHitchLength = Hitch;
        config.Tool.WorkingPointFromHitch = 0;
        config.Guidance.UTurnRadius = 8;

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
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.Stop();
        _gpsService.Stop();
    }

    // A hard fence east of an AB line due north at E = 0 (pass 0), far on every other side.
    private void Open(double fenceEast)
    {
        _pipeline.SetBoundary(new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new[] { (-200.0, -200.0), (fenceEast, -200.0), (fenceEast, 400.0), (-200.0, 400.0) }
                    .Select(p => new BoundaryPoint(p.Item1, p.Item2, 0)).ToList(),
                IsHard = true,
            },
        });
        _pipeline.SetActiveTrack(new Models.Track.Track
        {
            Name = "AB",
            Points = new List<Vec3> { new(0, -150, 0), new(0, 150, 0) },
            Type = Models.Track.TrackType.ABLine,
        }, passNumber: 0, nudgeOffset: 0);
        _pipeline.SetHasActiveField(true);
        _pipeline.SetAutoSteerEngaged(true);
    }

    private GpsCycleResult Cycle(double e, double n, double headingRad, double speedKmh)
    {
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

    private sealed record Run(bool Stopped, double Seconds, double WorstOverOn, string Reason);

    /// <summary>
    /// A join at 10 Hz: the tractor <paramref name="rightOfLine"/> m right (east) of the line heading
    /// <paramref name="headingDeg"/>, its wheels <paramref name="wheelsDeg"/> right and turning towards the angle the
    /// line asks at <paramref name="wheelSpeedDegS"/> (infinity: at once), driven at <paramref name="speedKmh"/>. How far
    /// the boom's further end got over the fence while AutoSteer was on, and when it went off.
    /// </summary>
    private Run Join(double fenceEast, double rightOfLine, double headingDeg, double wheelsDeg, double speedKmh,
        double wheelSpeedDegS = WheelSpeedDegS, double seconds = 8)
    {
        Open(fenceEast);
        double e = rightOfLine, n = 0, h = headingDeg * Math.PI / 180, wheels = wheelsDeg;
        double step = speedKmh / 3.6 * 0.1, worstOn = 0, most = wheelSpeedDegS * 0.1;
        for (int i = 0; i < seconds * 10; i++)
        {
            worstOn = Math.Max(worstOn, Over(fenceEast, e, n, h));
            var r = Cycle(e, n, h, speedKmh);
            if (r.AutoSteerDisengagedThisCycle) return new Run(true, i / 10.0, worstOn, r.DisengageReason ?? "");
            double asked = r.Guidance!.SteerAngle;
            wheels += double.IsPositiveInfinity(most) ? asked - wheels : Math.Clamp(asked - wheels, -most, most);
            h += step / Wheelbase * Math.Tan(wheels * Math.PI / 180);
            e += Math.Sin(h) * step;
            n += Math.Cos(h) * step;
        }
        return new Run(false, seconds, worstOn, "");
    }

    // How far the further end of the boom (Hitch ahead of the pivot, Reach either side) is east of the fence.
    private static double Over(double fenceEast, double e, double n, double h)
    {
        double ce = e + Math.Sin(h) * Hitch;
        return Math.Max(0, ce + Math.Abs(Math.Cos(h)) * Reach - fenceEast);
    }

    // On the line, heading 10° right of it at 14 km/h with the wheels still 30° right (they were turning onto it):
    // the line asks left at once, the wheels take 2 s to get there, and the tractor swings 50° right of the line
    // before it comes back. The fence 12.7 m east of the line: the boom's end would go 1.3 m over it.
    private const double FenceEast = 12.7;

    [Test]
    public void Wheels_still_turned_away_from_the_line_count_until_they_are_back()
    {
        var run = Join(FenceEast, 0, 10, 30, 14);
        TestContext.Out.WriteLine($"stopped {run.Stopped} after {run.Seconds:F1} s, the boom at most {run.WorstOverOn:F2} m over: {run.Reason}");
        Assert.Multiple(() =>
        {
            Assert.That(run.Stopped, Is.True, "AutoSteer goes off");
            Assert.That(run.Reason, Does.Contain("heading across the hard boundary"));
            Assert.That(run.WorstOverOn, Is.LessThan(HardFenceGuard.Margin), "before the boom is over the fence");
        });
    }

    [Test]
    public void Wheels_that_turn_as_the_line_asks_drive_the_same_join_on()
    {
        // The same join with wheels that go where the line asks at once: the tractor comes back onto the line and the
        // boom stays well inside the fence, so nothing stops it (the look-ahead from the curvature driven is the angle
        // asked then, as before).
        var run = Join(FenceEast, 0, 10, 30, 14, wheelSpeedDegS: double.PositiveInfinity);
        Assert.That(run.Stopped, Is.False, run.Reason);
    }

    [Test, Explicit("prints joins with the fence 1.3 m inside where the boom would go; compare with the look-ahead along the angle asked")]
    public void Scan()
    {
        foreach (double h0 in new[] { 10.0, 20.0, 30.0, 40.0 })
        foreach (double w0 in new[] { 10.0, 20.0, 30.0, 35.0 })
        foreach (double v in new[] { 8.0, 11.0, 14.0 })
        foreach (double off in new[] { -2.0, 0.0, 1.0, 3.0 })
        {
            double reach = FurthestEast(off, h0, w0, v);
            TearDown(); SetUp();
            var run = Join(reach - 1.3, off, h0, w0, v);
            TestContext.Out.WriteLine($"h0 {h0,3} w0 {w0,3} v {v,3} off {off,3} fence {reach - 1.3,6:F2}: " +
                $"stopped {run.Stopped} at {run.Seconds:F1} s, over while on {run.WorstOverOn:F2} m");
        }
    }

    // How far east the boom's further end gets on the same join with no fence near.
    private double FurthestEast(double off, double h0, double w0, double v)
    {
        TearDown(); SetUp();
        Open(1000);
        double e = off, n = 0, h = h0 * Math.PI / 180, wheels = w0, step = v / 3.6 * 0.1, most = WheelSpeedDegS * 0.1, far = double.MinValue;
        for (int i = 0; i < 80; i++)
        {
            far = Math.Max(far, e + Math.Sin(h) * Hitch + Math.Abs(Math.Cos(h)) * Reach);
            var r = Cycle(e, n, h, v);
            if (r.AutoSteerDisengagedThisCycle) break;
            wheels += Math.Clamp(r.Guidance!.SteerAngle - wheels, -most, most);
            h += step / Wheelbase * Math.Tan(wheels * Math.PI / 180);
            e += Math.Sin(h) * step;
            n += Math.Cos(h) * step;
        }
        return far;
    }
}
