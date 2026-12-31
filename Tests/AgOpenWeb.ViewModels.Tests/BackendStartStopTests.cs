// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Configuration;
using AgOpenWeb.RemoteWiring;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// The order the backend starts the services in (the one the view model's constructor had: the
/// battery reader, AutoSteer, the GPS pipeline, the control loop, chart collection, then the UDP port with the view
/// model's own start), and that it stops them in reverse. The fork's two are started after the map's pose pull (the
/// low obstacles' notice, then the implement's GPS) and stopped first of the services, in reverse.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class BackendStartStopTests
{
    private readonly IBatteryService _battery = Substitute.For<IBatteryService>();
    private readonly IAutoSteerService _autoSteer = Substitute.For<IAutoSteerService>();
    private readonly IGpsPipelineService _pipeline = Substitute.For<IGpsPipelineService>();
    private readonly ISteerMachineLoopService _controlLoop = Substitute.For<ISteerMachineLoopService>();
    private readonly IUdpCommunicationService _udp = Substitute.For<IUdpCommunicationService>();
    private readonly IChartDataService _charts = Substitute.For<IChartDataService>();
    private readonly IUiTimer _renderTimer = Substitute.For<IUiTimer>();
    private readonly IUiTimer _lowObstaclesTimer = Substitute.For<IUiTimer>();
    private readonly IUiTimer _implementTimer = Substitute.For<IUiTimer>();

    private RenderPose RenderPose()
    {
        var timers = Substitute.For<IUiTimerFactory>();
        timers.Create().Returns(_renderTimer);
        return new RenderPose(Substitute.For<IToolPositionService>(), Substitute.For<IMapService>(),
            new AgOpenWeb.Models.State.ApplicationState(), ConfigurationStore.Instance,
            Substitute.For<IUiDispatcher>(), timers, Substitute.For<IPositionEstimator>());
    }

    private AgOpenWeb.Services.Fields.LowObstacleService LowObstacles(AgOpenWeb.Models.State.FieldState? field = null)
    {
        var timers = Substitute.For<IUiTimerFactory>();
        timers.Create().Returns(_lowObstaclesTimer);
        return new(field ?? new AgOpenWeb.Models.State.FieldState(), ConfigurationStore.Instance,
            new AgOpenWeb.Services.Threading.InlineUiDispatcher(), timers,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgOpenWeb.Services.Fields.LowObstacleService>.Instance);
    }

    // The implement's GPS (fork only), the real service on a timer the test can see. Its port stays closed: the
    // setting is off, and only the stop's own test fires the timer.
    private static AgOpenWeb.Services.Implement.ImplementGpsService ImplementGps(IUiTimer timer)
    {
        var timers = Substitute.For<IUiTimerFactory>();
        timers.Create().Returns(timer);
        return new AgOpenWeb.Services.Implement.ImplementGpsService(ConfigurationStore.Instance,
            new AgOpenWeb.Services.Threading.InlineUiDispatcher(), timers,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgOpenWeb.Services.Implement.ImplementGpsService>.Instance);
    }

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        // the substitutes are the fixture's, shared by its tests: each test sees only its own calls
        foreach (var s in new object[] { _battery, _autoSteer, _pipeline, _controlLoop, _udp, _charts, _renderTimer, _lowObstaclesTimer, _implementTimer })
            s.ClearReceivedCalls();
    }
    [TearDown] public void TearDown() => ConfigurationStore.SetInstance(new ConfigurationStore());

    private IServiceProvider Services(IUiTimer? implementTimer = null, AgOpenWeb.Models.State.FieldState? field = null,
        Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(_battery).AddSingleton(_autoSteer).AddSingleton(_pipeline)
            .AddSingleton(_controlLoop).AddSingleton(_udp).AddSingleton(_charts).AddSingleton(RenderPose())
            .AddSingleton(LowObstacles(field))
            .AddSingleton(ImplementGps(implementTimer ?? _implementTimer));
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Test]
    public void The_services_start_in_the_constructor_s_old_order_and_the_UDP_port_last()
    {
        WebBackend.StartServices(Services(), new MainViewModelBuilder().Build());
        Received.InOrder(() =>
        {
            _battery.Start();
            _autoSteer.Start();
            _pipeline.Start();
            _controlLoop.Start();
            _charts.Start();
            _renderTimer.Start(); // the map's pose pull, which the view model's start began with
            _lowObstaclesTimer.Start(); // what the operator is told about low obstacles (fork only)
            _implementTimer.Start(); // the implement's GPS: its 5 Hz look at its setting (fork only)
            _udp.StartAsync();
        });
    }

    [Test]
    public void They_stop_in_reverse()
    {
        WebBackend.StopServices(Services(), new MainViewModelBuilder().Build());
        Received.InOrder(() =>
        {
            _lowObstaclesTimer.Stop();
            _charts.Stop();
            _controlLoop.Stop();
            _pipeline.Stop();
            _autoSteer.Stop();
            _battery.Stop();
        });
    }

    [Test]
    public void The_low_obstacles_tick_tells_the_operator_until_the_backend_stops()
    {
        // A front boom whose tool profile passes over low obstacles, and a field with a ditch made low (fork only): the
        // service's own timer, started by the backend, tells the view model's toast; after the stop it tells nothing.
        var tool = ConfigurationStore.Instance.Tool;
        tool.IsToolRearFixed = false;
        tool.IsToolFrontFixed = true;
        tool.PassesOverLowObstacles = true;
        var field = new AgOpenWeb.Models.State.FieldState();
        var sp = Services(field: field);
        var vm = new MainViewModelBuilder().Build();
        var told = new List<string>();
        vm.FailureReported += told.Add;
        WebBackend.StartServices(sp, vm);

        var boundary = new AgOpenWeb.Models.Boundary { OuterBoundary = Square(0, 0, 200) };
        boundary.AddNewObstacle(Square(50, 50, 30));
        boundary.InnerBoundaries[0].Level = AgOpenWeb.Models.ObstacleLevel.Low;
        field.CurrentBoundary = boundary;
        _lowObstaclesTimer.Tick += Raise.Event();
        Assert.That(told, Is.EqualTo(new[] { "This implement passes over the low obstacle Inner 1: the tractor keeps out of it" })
            .AsCollection);

        WebBackend.StopServices(sp, vm);
        tool.PassesOverLowObstacles = false; // the drill's profile: "keeps out" would be told
        _lowObstaclesTimer.Tick += Raise.Event(); // a tick that was already on its way
        Assert.That(told, Has.Count.EqualTo(1), "the stopped backend's view model is told nothing more");
    }

    private static AgOpenWeb.Models.BoundaryPolygon Square(double e0, double n0, double side)
    {
        var p = new AgOpenWeb.Models.BoundaryPolygon();
        foreach (var (e, n) in new[] { (e0, n0), (e0 + side, n0), (e0 + side, n0 + side), (e0, n0 + side) })
            p.Points.Add(new AgOpenWeb.Models.BoundaryPoint(e, n, 0));
        p.UpdateBounds();
        return p;
    }

    [Test]
    public void The_simulator_always_drives_with_realistic_roll_pitch_and_side_draft()
    {
        // T, 26 Dec 2026: "Realistic roll should always be used". It was a tick box on the simulator bar, off at every start.
        var sim = new AgOpenWeb.Services.GpsSimulationService(ConfigurationStore.Instance);
        var state = new AgOpenWeb.Models.State.ApplicationState();
        var sp = Services(more: s => s.AddSingleton<AgOpenWeb.Services.Interfaces.IGpsSimulationService>(sim).AddSingleton(state));

        WebBackend.StartServices(sp, new MainViewModelBuilder().Build());

        Assert.Multiple(() =>
        {
            Assert.That(sim.IsRealistic, Is.True);
            Assert.That(state.Simulator.IsRealistic, Is.True, "what the screens are sent");
        });
        WebBackend.StopServices(sp, new MainViewModelBuilder().Build());
    }

    [Test]
    public void The_radios_corrections_are_listened_for_from_the_start_to_the_stop()
    {
        var timer = Substitute.For<IUiTimer>();
        var timers = Substitute.For<IUiTimerFactory>();
        timers.Create().Returns(timer);
        using var radio = new AgOpenWeb.Services.Gps.RadioCorrectionsService(_udp, new AgOpenWeb.Services.Threading.InlineUiDispatcher(),
            timers, Microsoft.Extensions.Logging.Abstractions.NullLogger<AgOpenWeb.Services.Gps.RadioCorrectionsService>.Instance);
        var sp = Services(more: s => s.AddSingleton(radio));

        WebBackend.StartServices(sp, new MainViewModelBuilder().Build());
        timer.Received(1).Start();
        WebBackend.StopServices(sp, new MainViewModelBuilder().Build());
        timer.Received(1).Stop();
    }

    [Test]
    public void The_stop_reaches_the_implements_GPS()
    {
        // the real service, on a timer of this test's own: its stop is seen at its next look, which stops its timer
        // instead of looking on
        var timer = Substitute.For<IUiTimer>();
        WebBackend.StopServices(Services(timer), new MainViewModelBuilder().Build());
        timer.DidNotReceive().Stop();
        timer.Tick += Raise.Event();
        timer.Received(1).Stop();
    }
}
