// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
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

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>
/// A live GPS cycle (a receiver's fix, run in the background) gives the U-turn search its time
/// (<see cref="YouTurnStateMachine.LiveCyclePlanningBudget"/>), so a search that takes longer goes on in the
/// next cycle and the cycle stays under the AutoSteer guard (#169). A test's synchronous cycle and the
/// simulator's time-lapse, which wait for each cycle, search to the end. The tests of the search
/// (<c>SnakeSearchOverCyclesTests</c>) give it the time themselves; this holds the cycle to giving it
/// (Sourcery on fork #324). Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton.
public class LiveCyclePlanningBudgetTests
{
    private GpsService _gpsService = null!;
    private GpsPipelineService _pipeline = null!;
    private readonly ManualResetEventSlim _cycleDone = new(false);

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var config = ConfigurationStore.Instance;

        _gpsService = new GpsService();
        _gpsService.Start();

        var toolPosition = new ToolPositionService(config);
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
                    Substitute.For<AgOpenWeb.Services.Geometry.IPolygonOffsetService>(), config),
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, config),
                NullLogger<YouTurnStateMachine>.Instance, config),
            Substitute.For<IAudioService>(),
            new PipelineIntents(),
            headingFusion,
            NullLogger<GpsPipelineService>.Instance,
            config,
            new PositionEstimator());
        _pipeline.SetLocalPlane(new LocalPlane(new Wgs84(43.7128, -74.006), new SharedFieldProperties()));
        _pipeline.Start();
        _pipeline.CycleCompleted += _ => _cycleDone.Set();
    }

    [TearDown]
    public void TearDown()
    {
        _pipeline.SynchronousMode = true; // waits for a cycle still running
        _pipeline.Stop();
        _gpsService.Stop();
    }

    private void OneCycle()
    {
        _cycleDone.Reset();
        _gpsService.UpdateGpsData(new GpsData
        {
            CurrentPosition = new Position { Latitude = 43.7128, Longitude = -74.006 },
            FixQuality = 4,
            IsValid = true,
        });
        Assert.That(_cycleDone.Wait(TimeSpan.FromSeconds(10)), Is.True, "the cycle ran");
    }

    [Test]
    public void A_live_cycle_gives_the_U_turn_search_its_time_and_a_cycle_that_waits_gives_none()
    {
        _pipeline.SynchronousMode = false;
        OneCycle();
        var live = _pipeline.LastCyclePlanningBudget;

        _pipeline.SynchronousMode = true;
        OneCycle();
        var synchronous = _pipeline.LastCyclePlanningBudget;

        _pipeline.SynchronousMode = false;
        _pipeline.SetSimulatorTimeLapse(true);
        OneCycle();
        var timeLapse = _pipeline.LastCyclePlanningBudget;

        Assert.Multiple(() =>
        {
            Assert.That(live, Is.EqualTo(YouTurnStateMachine.LiveCyclePlanningBudget), "a receiver's fix");
            Assert.That(synchronous, Is.Null, "a test's synchronous cycle");
            Assert.That(timeLapse, Is.Null, "the simulator's time-lapse");
        });
    }
}
