// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

[TestFixture]
public class SimulatorTests
{
    [Test]
    public void IsSimulatorEnabled_CanBeToggled()
    {
        var vm = new MainViewModelBuilder().Build();

        vm.IsSimulatorEnabled = true;
        Assert.That(vm.IsSimulatorEnabled, Is.True);

        vm.IsSimulatorEnabled = false;
        Assert.That(vm.IsSimulatorEnabled, Is.False);
    }

    [Test]
    public void ToggleSimulatorPanelCommand_TogglesPanelVisibility()
    {
        var vm = new MainViewModelBuilder().Build();

        bool initialVisible = vm.IsSimulatorPanelVisible;

        vm.ToggleSimulatorPanelCommand!.Execute(null);

        Assert.That(vm.IsSimulatorPanelVisible, Is.Not.EqualTo(initialVisible));
    }

    // The map draws the simulated tractor's front wheels from the angle the last step drove them at. Turned on
    // again, the simulator starts with its wheels straight; the angle kept from the last run was drawn until the
    // first step (fork only; Sourcery on fork #573).
    [Test]
    public void Turned_on_again_the_wheels_shown_start_straight_not_where_the_last_run_left_them()
    {
        var b = new MainViewModelBuilder();
        var vm = b.Build();
        vm.IsSimulatorEnabled = true;
        b.SimulatorService.GpsDataUpdated += Raise.EventWith(new object(), new GpsSimulationEventArgs(
            new SimulatedGpsData { Position = new Wgs84(39.5, -8.2), SteerAngleDegrees = 20 }));
        Assert.That(vm.State.Simulator.WheelAngle, Is.EqualTo(20), "the wheels as the last step drove them");

        vm.IsSimulatorEnabled = false;
        vm.IsSimulatorEnabled = true;

        Assert.That(vm.State.Simulator.WheelAngle, Is.EqualTo(0));
    }

    // The simulator's clock goes with its fix, to put the simulated implement's fix beside it (fork only).
    [Test]
    public void The_simulators_fix_keeps_its_clock_and_has_no_receivers_time()
    {
        var b = new MainViewModelBuilder();
        var vm = b.Build();
        vm.IsSimulatorEnabled = true;
        b.SimulatorService.GpsDataUpdated += Raise.EventWith(new object(), new GpsSimulationEventArgs(
            new SimulatedGpsData { Position = new Wgs84(39.5, -8.2), TimeCentiseconds = 730 }));
        b.GpsService.Received().UpdateGpsData(Arg.Is<GpsData>(d => d.SimulatorTimeCentiseconds == 730 && d.FixTimeCentiseconds < 0));
    }

    [Test]
    public void SimulatorSpeedKph_CanBeSet()
    {
        var vm = new MainViewModelBuilder().Build();

        vm.SimulatorSpeedKph = 15.0;
        Assert.That(vm.SimulatorSpeedKph, Is.EqualTo(15.0));
    }
}
