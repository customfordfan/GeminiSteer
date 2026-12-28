// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

[TestFixture]
public class GuidanceTests
{
    [Test]
    public void SelectingTrack_SetsHasActiveTrack()
    {
        var builder = new MainViewModelBuilder();
        var vm = builder.Build();

        var track = new Track
        {
            Name = "AB1",
            Points = new List<Vec3>
            {
                new(0, 0, 0),
                new(0, 100, 0)
            }
        };

        vm.SelectedTrack = track;

        Assert.That(vm.HasActiveTrack, Is.True);
    }

    [Test]
    public void SelectingTrack_UpdatesActiveTrackOnState()
    {
        var builder = new MainViewModelBuilder();
        var vm = builder.Build();

        var track = new Track
        {
            Name = "AB1",
            Points = new List<Vec3>
            {
                new(0, 0, 0),
                new(0, 100, 0)
            }
        };

        vm.SelectedTrack = track;

        Assert.That(vm.State.Field.ActiveTrack, Is.SameAs(track));
    }

    // The simulated wheels stop at the tractor's lock (Vehicle > Max Steer Angle; fork only): the slider, the
    // L / R keys and the number the sim bar shows.
    [Test]
    public void SimulatorSteerAngle_IsHeldToTheTractorsLock()
    {
        var config = AgOpenWeb.Models.Configuration.ConfigurationStore.Instance;
        double before = config.Vehicle.MaxSteerAngle;
        try
        {
            config.Vehicle.MaxSteerAngle = 24;
            var vm = new MainViewModelBuilder().Build();

            vm.SimulatorSteerAngle = -40; // the sim bar's slider at its old end
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-24));
            Assert.That(vm.State.Simulator.SteerAngle, Is.EqualTo(-24), "the angle the sim bar shows");

            vm.SimulatorSteerLeftCommand!.Execute(null); // the L key at the lock
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-24));
            vm.SimulatorSteerRightCommand!.Execute(null);
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-23.5));

            vm.SimulatorSteerAngle = 31;
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(24));
        }
        finally { config.Vehicle.MaxSteerAngle = before; }
    }

    [Test]
    public void SimulatorSteerAngle_SetLowerByTheLock_StaysThereWhenTheLockGoesBackUp()
    {
        var config = AgOpenWeb.Models.Configuration.ConfigurationStore.Instance;
        double before = config.Vehicle.MaxSteerAngle;
        try
        {
            config.Vehicle.MaxSteerAngle = 40;
            var vm = new MainViewModelBuilder().Build();
            vm.SimulatorSteerAngle = -35; // the sim bar's slider

            config.Vehicle.MaxSteerAngle = 20; // the setting lowered, another profile loaded
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-20));
            Assert.That(vm.State.Simulator.SteerAngle, Is.EqualTo(-20), "the angle the sim bar shows");

            config.Vehicle.MaxSteerAngle = 40; // raised again: the wheels do not swing back to -35 by themselves
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-20));
        }
        finally { config.Vehicle.MaxSteerAngle = before; }
    }

    [Test]
    public void SimulatorSteerAngle_SetWhenAutoSteerEngaged()
    {
        var builder = new MainViewModelBuilder();
        var vm = builder.Build();

        // Set up a track so guidance can run
        var track = new Track
        {
            Name = "AB1",
            Points = new List<Vec3>
            {
                new(0, 0, 0),
                new(0, 100, 0)
            }
        };
        vm.SelectedTrack = track;

        // Engage autosteer
        vm.IsAutoSteerEngaged = true;

        // Set a known steer angle on the VM (simulating what guidance would do)
        vm.SimulatorSteerAngle = 12.5;

        Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(12.5));
    }

    // #411 / AgOpenGPS timerSim_Tick: the sim steers by guidance only while autosteer is
    // engaged on a line, and goes back to the operator's steer when that stops.
    private static GpsCycleResult Cycle(bool hasGuidance, double steer) =>
        new() { Guidance = new AgOpenWeb.Models.Pipeline.GuidanceSnapshot { HasGuidance = hasGuidance, SteerAngle = steer } };

    [Test]
    public void Sim_FollowsGuidance_OnlyWhileEngaged_ThenGoesBackToTheOperatorsSteer()
    {
        var vm = new MainViewModelBuilder().Build();
        vm.SimulatorSteerAngle = -0.7; // the operator's L/R slider

        vm.ApplyGpsCycleResult(Cycle(true, 20));
        Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-0.7), "autosteer off: guidance doesn't steer the sim");

        vm.IsAutoSteerEngaged = true;
        vm.ApplyGpsCycleResult(Cycle(true, 20));
        Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(20));

        vm.IsAutoSteerEngaged = false;
        vm.ApplyGpsCycleResult(Cycle(true, 25));
        Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-0.7), "disengaged: back to the slider, not the last guidance angle");
    }

    // The lock set lower while guidance steers the sim holds the operator's own angle too: raised again before AutoSteer
    // goes off, the wheels go back to the angle the lock left them, not to the one asked before (Sourcery on fork #490).
    [Test]
    public void Sim_LockSetLowerWhileGuidanceSteers_HoldsTheOperatorsSteerTo_ItAfterTheLockGoesBackUp()
    {
        var config = AgOpenWeb.Models.Configuration.ConfigurationStore.Instance;
        double before = config.Vehicle.MaxSteerAngle;
        try
        {
            config.Vehicle.MaxSteerAngle = 40;
            var vm = new MainViewModelBuilder().Build();
            vm.SimulatorSteerAngle = -35; // the operator's L/R slider

            vm.IsAutoSteerEngaged = true;
            vm.ApplyGpsCycleResult(Cycle(true, 10));
            Assume.That(vm.SimulatorSteerAngle, Is.EqualTo(10), "guidance steers the sim");

            config.Vehicle.MaxSteerAngle = 20; // lowered under the operator's -35, guidance still steering
            config.Vehicle.MaxSteerAngle = 40; // and raised again
            vm.ApplyGpsCycleResult(Cycle(true, 10));

            vm.IsAutoSteerEngaged = false;
            vm.ApplyGpsCycleResult(Cycle(true, 10));
            Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(-20), "the operator's steer as the lock left it, not -35");
            Assert.That(vm.State.Simulator.SteerAngle, Is.EqualTo(-20), "the angle the sim bar shows");
        }
        finally { config.Vehicle.MaxSteerAngle = before; }
    }

    [Test]
    public void Sim_LosingGuidanceWhileEngaged_GoesBackToTheOperatorsSteer()
    {
        var vm = new MainViewModelBuilder().Build();
        vm.SimulatorSteerAngle = 0;
        vm.IsAutoSteerEngaged = true;
        vm.ApplyGpsCycleResult(Cycle(true, 30));
        vm.ApplyGpsCycleResult(Cycle(false, 0));
        Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(0));
    }

    [Test]
    public void Sim_OperatorSteer_IsNotOverwritten_WithoutGuidance()
    {
        var vm = new MainViewModelBuilder().Build();
        vm.SimulatorSteerAngle = 5;
        vm.ApplyGpsCycleResult(Cycle(false, 0));
        Assert.That(vm.SimulatorSteerAngle, Is.EqualTo(5));
    }
}
