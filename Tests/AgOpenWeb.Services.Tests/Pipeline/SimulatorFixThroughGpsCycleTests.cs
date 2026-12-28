// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// The simulator sends the fix of the antenna (Vehicle &gt; Antenna: ahead of the rear axle, right of the middle)
/// and the GPS cycle takes it back to the rear axle. <c>GpsSimulationProfileTests</c> held that with the cycle's
/// own sum (<c>AntennaToPivotTransform</c>) worked in the test; here the simulator's fixes go through the real
/// GPS cycle, as the app gives them to it, and the cycle's place for the tractor is the rear axle the simulator
/// drove, straight and in a turn at the wheels' stop (fork only; Sourcery on fork #573).
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class SimulatorFixThroughGpsCycleTests
{
    private static readonly Wgs84 Start = new(39.5, -8.2);

    private GpsService _gps = null!;
    private GpsPipelineService _pipeline = null!;
    private List<GpsCycleResult> _results = null!;
    private LocalPlane _plane = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;
        config.Vehicle.Wheelbase = 2.7;         // the Maxxum
        config.Vehicle.MaxSteerAngle = 23;
        config.Vehicle.AntennaPivot = 0.87;
        config.Vehicle.AntennaOffset = 0.75;
        config.Vehicle.AntennaHeight = 3.0;     // plays no part: the simulated tractor never rolls
        config.AutoSteer.WheelSpeedDegS = 24;
        config.Tool.Width = 6;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 600);
        config.Connections.IsDualGps = true;    // the simulator's heading is the tractor's own
        config.Connections.DualHeadingOffset = 0;

        _gps = new GpsService();
        _gps.Start();
        var toolPosition = new ToolPositionService(config);
        var coverage = new CoverageMapService(config);
        var sectionControl = new SectionControlService(toolPosition, coverage, config);
        var autoSteer = new AutoSteerService(new TrackGuidanceService(),
            Substitute.For<IUdpCommunicationService>(), _gps, config);

        _pipeline = new GpsPipelineService(
            _gps, toolPosition, new TrackGuidanceService(),
            sectionControl, coverage, autoSteer,
            new YouTurnGuidanceService(),
            new YouTurnStateMachine(
                new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                    Substitute.For<AgOpenWeb.Services.Geometry.IPolygonOffsetService>(), config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
                NullLogger<YouTurnStateMachine>.Instance, config),
            Substitute.For<IAudioService>(),
            new PipelineIntents(),
            new GpsHeadingFusionService(config),
            NullLogger<GpsPipelineService>.Instance,
            config,
            new PositionEstimator());
        _plane = new LocalPlane(Start, new SharedFieldProperties());
        _pipeline.SetLocalPlane(_plane);
        _pipeline.SetSimulatorEnabled(true);
        _pipeline.SynchronousMode = true;
        _pipeline.Start();
        _results = new List<GpsCycleResult>();
        _pipeline.CycleCompleted += r => _results.Add(r);
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.Stop();
        _gps.Stop();
    }

    // The simulator's fix as the app gives it to the GPS service (MainViewModel.OnSimulatorGpsDataUpdated).
    private void Feed(SimulatedGpsData fix) => _gps.UpdateGpsData(new GpsData
    {
        CurrentPosition = new Position
        {
            Latitude = fix.Position.Latitude,
            Longitude = fix.Position.Longitude,
            Altitude = fix.Altitude,
            Heading = fix.HeadingDegrees,
            Speed = fix.SpeedKmh / 3.6,
        },
        FixQuality = 4,
        SatellitesInUse = fix.SatellitesTracked,
        Hdop = fix.Hdop,
        HasDualHeading = true,
        ImuHeading = fix.HeadingDegrees,
        ImuValid = true,
        SentenceType = GpsSentenceType.Simulator,
        IsValid = true,
    });

    [Test]
    public void A_cycle_says_whether_its_fix_is_the_simulators_whatever_the_fix_is_named()
    {
        var sim = new GpsSimulationService(ConfigurationStore.Instance);
        sim.Initialize(Start);
        sim.StepDistance = 0.15;
        SimulatedGpsData? fix = null;
        sim.GpsDataUpdated += (_, e) => fix = e.Data;
        sim.Tick(0);
        Feed(fix!);
        Assert.That(_results[^1].Simulated, Is.True, "the simulator is the source");
        _pipeline.SetSimulatorEnabled(false);
        Feed(fix!);   // a receiver's fix, as the scenario rigs feed theirs
        Assert.That(_results[^1].Simulated, Is.False, "the simulator is off");
    }

    [Test]
    public void The_GPS_cycle_puts_the_tractor_on_the_rear_axle_the_simulator_drove()
    {
        var sim = new GpsSimulationService(ConfigurationStore.Instance);
        sim.Initialize(Start);
        sim.SetHeading(0.6);
        sim.StepDistance = 6.0 / 40.0; // 6 km/h
        double worst = 0, furthestFromFix = 0;
        int fixes = 0;
        sim.GpsDataUpdated += (_, e) =>
        {
            int before = _results.Count;
            Feed(e.Data);
            Assert.That(_results.Count, Is.EqualTo(before + 1), "every fix is a cycle");
            var cycle = _results[^1];
            var axle = _plane.ConvertWgs84ToGeoCoord(sim.CurrentPosition);
            var antenna = _plane.ConvertWgs84ToGeoCoord(e.Data.Position);
            worst = Math.Max(worst, Math.Sqrt(Sq(cycle.Easting - axle.Easting) + Sq(cycle.Northing - axle.Northing)));
            furthestFromFix = Math.Max(furthestFromFix,
                Math.Sqrt(Sq(cycle.Easting - antenna.Easting) + Sq(cycle.Northing - antenna.Northing)));
            fixes++;
        };

        // Ten fixes a second: 5 s straight, 15 s at the right stop (most of a circle), 15 s at the left one.
        for (int i = 0; i < 50; i++) sim.Tick(0, 0.1);
        for (int i = 0; i < 150; i++) sim.Tick(23, 0.1);
        for (int i = 0; i < 150; i++) sim.Tick(-23, 0.1);

        Assert.That(fixes, Is.EqualTo(350));
        // The simulator moves on a sphere and the field's plane is the ellipsoid's: up to 3 mm a metre apart.
        Assert.That(worst, Is.LessThan(0.01), "the cycle's place is the rear axle, to the centimetre");
        Assert.That(furthestFromFix, Is.EqualTo(Math.Sqrt(0.87 * 0.87 + 0.75 * 0.75)).Within(0.01),
            "and not the fix: the antenna is 1.15 m from the axle");
    }

    private static double Sq(double v) => v * v;
}
