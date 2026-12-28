// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The simulator's wheels stop at the tractor's lock (Vehicle › Max Steer Angle; fork only), and the screens are
/// sent the angle as it is driven: the front wheels drawn here, and the sim bar's number by the same helper
/// (<c>SceneProjector.SimulatorWheels</c>). The lock can be set under an angle already steered (the setting
/// changed, another tractor's profile loaded): the simulator turns no further from its next step, and the screens
/// must not go on showing the old angle.
/// </summary>
[TestFixture]
public class SimulatorWheelsOnScreenTests
{
    private static (SceneProjector Projector, ApplicationState State, ConfigurationStore Config) Make(double sensor = 3.0)
    {
        var state = new ApplicationState();
        var config = new ConfigurationStore();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(sensor, 0, 0, false, false, false, false, 0));
        var projector = new SceneProjector(state, Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), Substitute.For<IPersistentStateService>());
        return (projector, state, config);
    }

    [Test]
    public void The_lock_set_under_an_angle_already_steered_is_what_the_screens_show()
    {
        var (projector, state, config) = Make();
        state.Simulator.IsEnabled = true;
        config.Vehicle.MaxSteerAngle = 42;
        state.Simulator.SteerAngle = -42;            // the wheels at this tractor's lock

        Assert.That(projector.BuildTick(1).VehicleSteerAngle, Is.EqualTo(-42));

        config.Vehicle.MaxSteerAngle = 24;           // another tractor's profile: the simulator turns to 24 from now

        Assert.That(projector.BuildTick(1).VehicleSteerAngle, Is.EqualTo(-24), "the front wheels drawn");
    }

    [Test]
    public void The_wheels_drawn_are_the_simulated_wheels_as_turned_and_the_sim_bar_the_angle_asked()
    {
        // The simulated wheels turn at the tractor's wheel speed (GpsSimulationService), so they lag the angle asked:
        // the front wheels drawn and the steer bar show them, as a real tractor's wheel angle sensor does.
        var (projector, state, config) = Make();
        state.Simulator.IsEnabled = true;
        config.Vehicle.MaxSteerAngle = 35;
        state.Simulator.SteerAngle = 20;             // asked
        state.Simulator.WheelAngle = 5;              // turned so far
        state.Guidance.SteerAngle = 20;

        var tick = projector.BuildTick(1);
        Assert.That(tick.VehicleSteerAngle, Is.EqualTo(5), "the front wheels drawn");
        Assert.That(tick.SteerAngleError, Is.EqualTo(-15), "the steer bar: the wheels minus the angle asked");

        state.Simulator.WheelAngle = double.NaN;     // no step made yet
        Assert.That(projector.BuildTick(1).VehicleSteerAngle, Is.EqualTo(20));
    }

    [Test]
    public void Without_the_simulator_the_wheels_drawn_are_the_modules_sensor()
    {
        var (projector, state, config) = Make(sensor: 15.0);
        config.Vehicle.MaxSteerAngle = 10;           // the lock is the simulator's: a sensor reading is shown as read
        state.Simulator.SteerAngle = -40;

        Assert.That(projector.BuildTick(1).VehicleSteerAngle, Is.EqualTo(15.0));
    }
}
