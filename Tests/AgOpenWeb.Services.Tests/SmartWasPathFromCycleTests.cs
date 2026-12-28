// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Pipeline;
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

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Smart WAS judges each sample by the pivot's path 10 m before and after it (fork): every fix the GPS cycle hands to
/// AutoSteerService gives Smart WAS its place in the field's plane.
/// </summary>
[TestFixture]
[NonParallelizable]
public class SmartWasPathFromCycleTests
{
    [Test]
    public void Every_fix_of_the_cycle_gives_Smart_WAS_the_pivots_place()
    {
        var config = new ConfigurationStore();
        ConfigurationStore.SetInstance(config);
        var gps = new GpsService();
        var svc = new AutoSteerService(new TrackGuidanceService(), Substitute.For<IUdpCommunicationService>(), gps, config);
        var smartWas = Substitute.For<ISmartWasCalibrationService>();
        svc.SetSmartWasService(smartWas);
        svc.Start();
        try
        {
            svc.ProcessSimulatedPosition(39.5, -8.1, 100, 67, 1.9, 4, 20, 0.6, easting: 123.4, northing: -56.7, measuredBy: true);
            svc.ProcessSimulatedPosition(39.5, -8.1, 100, 67, 1.9, 4, 20, 0.6, easting: 123.6, northing: -56.6, measuredBy: true);

            Received.InOrder(() =>
            {
                smartWas.AddPosition(123.4, -56.7, true);
                smartWas.AddPosition(123.6, -56.6, true);
            });
        }
        finally
        {
            svc.Stop();
            gps.Stop();
        }
    }

    // Sourcery on fork #657: the place a fix it may not measure by gives reaches Smart WAS as such.
    [Test]
    public void A_fix_it_may_not_measure_by_reaches_Smart_WAS_as_one()
    {
        var config = new ConfigurationStore();
        ConfigurationStore.SetInstance(config);
        var gps = new GpsService();
        var svc = new AutoSteerService(new TrackGuidanceService(), Substitute.For<IUdpCommunicationService>(), gps, config);
        var smartWas = Substitute.For<ISmartWasCalibrationService>();
        svc.SetSmartWasService(smartWas);
        svc.Start();
        try
        {
            svc.ProcessSimulatedPosition(39.5, -8.1, 100, 67, 1.9, 5, 20, 0.6, easting: 123.4, northing: -56.7, measuredBy: false);

            smartWas.Received(1).AddPosition(123.4, -56.7, false, false);

            // a fix turned down itself is said so (Sourcery on fork #660)
            svc.ProcessSimulatedPosition(39.5, -8.1, 100, 67, 1.9, 1, 3, 0.6, easting: 123.6, northing: -56.6,
                measuredBy: false, poorFix: true);
            smartWas.Received(1).AddPosition(123.6, -56.6, false, true);
        }
        finally
        {
            svc.Stop();
            gps.Stop();
        }
    }

    // The real GPS cycle (Sourcery on fork #657): it goes on with a fix its fix checks turned down, and steers by it, and
    // with one the RTK hold moves; neither is a place Smart WAS may measure by.
    private sealed class Cycle : IDisposable
    {
        public readonly ConfigurationStore Config;
        public readonly ISmartWasCalibrationService SmartWas = Substitute.For<ISmartWasCalibrationService>();
        private readonly GpsService _gps = new();
        private readonly AutoSteerService _autoSteer;
        private readonly GpsPipelineService _pipeline;
        private double _north;

        public Cycle()
        {
            Config = new ConfigurationStore();
            ConfigurationStore.SetInstance(Config);
            Config.Vehicle.AntennaPivot = 0;
            Config.Vehicle.AntennaOffset = 0;
            Config.Vehicle.AntennaHeight = 0;
            _gps.Start();
            var toolPosition = new ToolPositionService(Config);
            var coverage = new CoverageMapService(Config);
            var sectionControl = new SectionControlService(toolPosition, coverage, Config);
            _autoSteer = new AutoSteerService(new TrackGuidanceService(), Substitute.For<IUdpCommunicationService>(), _gps, Config);
            _autoSteer.SetSmartWasService(SmartWas);
            _autoSteer.Start();
            var headingFusion = Substitute.For<IGpsHeadingFusionService>();
            headingFusion.FuseHeading(Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>(),
                    Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<bool>())
                .Returns(ci => ci.ArgAt<double>(0));
            _pipeline = new GpsPipelineService(
                _gps, toolPosition, new TrackGuidanceService(),
                sectionControl, coverage, _autoSteer,
                new YouTurnGuidanceService(),
                new YouTurnStateMachine(
                    new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance,
                        Substitute.For<AgOpenWeb.Services.Geometry.IPolygonOffsetService>(), Config),
                    new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Config),
                    NullLogger<YouTurnStateMachine>.Instance, Config),
                Substitute.For<IAudioService>(),
                new PipelineIntents(),
                headingFusion,
                NullLogger<GpsPipelineService>.Instance,
                Config,
                new PositionEstimator());
            _pipeline.SetLocalPlane(new LocalPlane(new Wgs84(43.7128, -74.006), new SharedFieldProperties()));
            _pipeline.SynchronousMode = true;
            _pipeline.Start();
        }

        // A fix 0.2 m further north, and eastMetres to the side of the line it drives on.
        public void Fix(int quality, double differentialAge = 0, double eastMetres = 0, double hdop = 0.6, int satellites = 20)
        {
            _north += 0.2;
            _gps.UpdateGpsData(new GpsData
            {
                CurrentPosition = new Position
                {
                    Latitude = 43.7128 + _north / 111_132.0,
                    Longitude = -74.006 + eastMetres / (111_320.0 * Math.Cos(43.7128 * Math.PI / 180)),
                    Heading = 0,
                    Speed = 2,
                },
                FixQuality = quality,
                SatellitesInUse = satellites,
                Hdop = hdop,
                DifferentialAge = differentialAge,
            });
        }

        // The Offset Fix, as its panel sets it.
        public void Drift(double east, double north) => _pipeline.SetDriftCompensation(east, north);

        // Another plane, its origin this far north of the first one's (a field opened or closed).
        public void Plane(double northMetres) => _pipeline.SetLocalPlane(
            new LocalPlane(new Wgs84(43.7128 + northMetres / 111_132.0, -74.006), new SharedFieldProperties()));

        public bool[] MeasuredBy() => Argument(2);

        // The fix itself turned down (Sourcery on fork #660): Smart WAS says those readings apart.
        public bool[] PoorFix() => Argument(3);

        private bool[] Argument(int i) => SmartWas.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ISmartWasCalibrationService.AddPosition))
            .Select(c => (bool)c.GetArguments()[i]!)
            .ToArray();

        public void Dispose()
        {
            _pipeline.Stop();
            _autoSteer.Stop();
            _gps.Stop();
        }
    }

    [Test]
    public void A_fix_the_fix_checks_turn_down_for_its_quality_or_HDOP_is_no_place_to_measure_by()
    {
        using var cycle = new Cycle();
        cycle.Config.Connections.MinFixQuality = 4;
        cycle.Config.Connections.MaxHdop = 2;
        cycle.Config.Connections.MaxDifferentialAge = 10;
        cycle.Config.Connections.RtkHold = false; // the fix checks alone

        cycle.Fix(4);
        cycle.Fix(2);                         // DGPS, under the quality asked
        cycle.Fix(4, hdop: 3);                // an HDOP over the most allowed
        cycle.Fix(4, differentialAge: 2);

        Assert.That(cycle.MeasuredBy(), Is.EqualTo(new[] { true, false, false, true }));
        Assert.That(cycle.PoorFix(), Is.EqualTo(new[] { false, true, true, false }));
    }

    // A tester's tablet lost the internet 11 s before AutoSteer went on (9 Dec 2026): every fix of the 90 s that
    // followed was RTK fixed on corrections 13 to 103 s old, over Max differential age (5 s), and every reading
    // was left out. The receiver keeps RTK fixed for a while on old corrections and the app steers by such a fix,
    // so it is measured by; old corrections beside a poor quality or HDOP are not.
    [Test]
    public void A_fix_turned_down_only_for_its_corrections_age_is_measured_by()
    {
        using var cycle = new Cycle();
        cycle.Config.Connections.MinFixQuality = 4;
        cycle.Config.Connections.MaxHdop = 2;
        cycle.Config.Connections.MaxDifferentialAge = 5;
        cycle.Config.Connections.RtkHold = false;

        cycle.Fix(4, differentialAge: 30);         // RTK fixed on corrections older than allowed
        cycle.Fix(4, differentialAge: 103);
        cycle.Fix(2, differentialAge: 30);         // DGPS on old corrections
        cycle.Fix(4, hdop: 3, differentialAge: 30); // an HDOP over the most allowed, on old corrections
        cycle.Fix(4, differentialAge: 30);
        cycle.Fix(4, differentialAge: 30, satellites: 3); // 3 satellites: no fix by GpsData's own rule (Sourcery on #660)

        Assert.That(cycle.MeasuredBy(), Is.EqualTo(new[] { true, true, false, false, true, false }));
        Assert.That(cycle.PoorFix(), Is.EqualTo(new[] { false, false, true, true, false, true }));
    }

    [Test]
    public void A_fix_the_RTK_hold_moves_is_no_place_to_measure_by()
    {
        using var cycle = new Cycle();
        cycle.Config.Connections.MinFixQuality = 1; // RTK float passes the fix checks
        cycle.Config.Connections.RtkHold = true;

        cycle.Fix(4);
        cycle.Fix(4);
        cycle.Fix(4);
        cycle.Fix(5, eastMetres: 0.5); // RTK lost: the receiver's step of half a metre is held out
        cycle.Fix(5, eastMetres: 0.5);

        Assert.That(cycle.MeasuredBy(), Is.EqualTo(new[] { true, true, true, false, false }));
        Assert.That(cycle.PoorFix(), Is.All.False, "held off the receiver's place, not a poor fix");
    }

    // Sourcery on fork #657: a change of the Offset Fix moves every place by its step, under the 2 m a gap is taken
    // from; it is not the tractor driving, so the path is not judged across it.
    [Test]
    public void A_change_of_the_offset_fix_is_no_place_to_measure_by()
    {
        using var cycle = new Cycle();
        cycle.Config.Connections.MinFixQuality = 1;
        cycle.Config.Connections.RtkHold = false;

        cycle.Fix(4);
        cycle.Fix(4);
        cycle.Drift(0.05, 0);   // moved 5 cm east
        cycle.Fix(4);
        cycle.Fix(4);
        cycle.Drift(0.05, 0);   // set again to what it is: nothing moved
        cycle.Fix(4);
        cycle.Drift(0.05, -0.02);
        cycle.Fix(4);

        Assert.That(cycle.MeasuredBy(), Is.EqualTo(new[] { true, true, false, true, true, false }));
        Assert.That(cycle.PoorFix(), Is.All.False, "moved by the Offset Fix, not a poor fix");
    }

    // Another plane puts every place in another frame, which may be under the 1 m a gap is taken from (a field opened
    // with its origin near the last one); it is not the tractor driving, so the path is not judged across it.
    [Test]
    public void A_change_of_the_plane_is_no_place_to_measure_by()
    {
        using var cycle = new Cycle();
        cycle.Config.Connections.MinFixQuality = 1;

        cycle.Fix(4);
        cycle.Fix(4);
        cycle.Plane(0.3);   // the origin 30 cm north
        cycle.Fix(4);
        cycle.Fix(4);

        Assert.That(cycle.MeasuredBy(), Is.EqualTo(new[] { true, true, false, true }));
    }
}
