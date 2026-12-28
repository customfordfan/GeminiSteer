// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Services.Tests;

/// <summary>The simulated tractor's wheels stop at its lock, Vehicle › Max Steer Angle (fork only): the sim bar
/// let them go to 40 degrees whatever the tractor's own lock, so the simulator turned tighter than the tractor
/// can and a trailed implement folded against it (a tester's seed drill, 1 Dec 2026).</summary>
[TestFixture]
public class GpsSimulationSteerLimitTests
{
    [TestCase(10, 24, 10)]      // inside the lock: as asked
    [TestCase(40, 24, 24)]      // past it: the lock
    [TestCase(-40, 24, -24)]    // either way
    [TestCase(-24, 24, -24)]
    [TestCase(40, 42, 40)]      // a tractor that turns further than the old slider went
    [TestCase(60, 42, 42)]
    [TestCase(89, 90, 80)]      // the setting's slider goes to 90: never where the tangent has no end
    [TestCase(40, 0, 40)]       // no usable setting: the sim bar's range before
    [TestCase(55, double.NaN, 40)]
    [TestCase(-55, -5, -40)]
    [TestCase(double.NaN, 35, 0)]
    [TestCase(double.PositiveInfinity, 35, 0)]
    public void An_angle_asked_of_the_simulator_is_held_to_the_lock(double asked, double maxSteerAngle, double expected)
    {
        Assert.That(GpsSimulationService.LimitSteerAngle(asked, maxSteerAngle), Is.EqualTo(expected));
    }

    [Test]
    public void Told_to_steer_past_the_lock_the_simulator_turns_as_at_the_lock()
    {
        var config = new ConfigurationStore();
        config.Vehicle.MaxSteerAngle = 24;

        var (pastLock, wheelsPast) = Drive(new GpsSimulationService(config), steer: 40);
        var (atLock, wheelsAt) = Drive(new GpsSimulationService(config), steer: 24);
        var (unlimited, _) = Drive(new GpsSimulationService(), steer: 40);

        Assert.That(wheelsPast, Is.EqualTo(24.0), "the wheel angle it reports is the lock");
        Assert.That(wheelsAt, Is.EqualTo(24.0));
        Assert.That(pastLock, Is.EqualTo(atLock).Within(1e-12), "the same turn as at the lock");
        Assert.That(unlimited, Is.GreaterThan(atLock * 1.5), "a simulator given no configuration is not limited, as before");
    }

    [Test]
    public void The_lock_follows_the_profile_while_the_simulator_runs()
    {
        var config = new ConfigurationStore();
        config.Vehicle.MaxSteerAngle = 40;
        config.AutoSteer.WheelSpeedDegS = 30; // the wheels get to 40 within the two seconds below
        var sim = new GpsSimulationService(config);
        sim.Initialize(new Wgs84(40.7128, -74.006));
        sim.StepDistance = 5.0 / 40.0;

        double wheels = 0;
        sim.GpsDataUpdated += (_, e) => wheels = e.Data.SteerAngleDegrees;
        for (int i = 0; i < 60; i++) sim.Tick(40, 1.0 / 30.0);
        Assert.That(wheels, Is.EqualTo(40.0));

        config.Vehicle.MaxSteerAngle = 20; // another tractor's profile loaded, or the setting changed
        sim.Tick(40, 1.0 / 30.0);
        Assert.That(wheels, Is.EqualTo(20.0), "at the new lock from the next step, not 6 degrees a step down to it");
        for (int i = 0; i < 60; i++) sim.Tick(40, 1.0 / 30.0);
        Assert.That(wheels, Is.EqualTo(20.0));
    }

    [Test]
    public void A_lock_set_lower_under_a_turn_turns_no_tighter_than_it_from_the_next_step()
    {
        var config = new ConfigurationStore();
        config.Vehicle.MaxSteerAngle = 40;
        var lowered = new GpsSimulationService(config);
        var atLock = new GpsSimulationService(new ConfigurationStore { Vehicle = { MaxSteerAngle = 20 } });
        foreach (var sim in new[] { lowered, atLock })
        {
            sim.Initialize(new Wgs84(40.7128, -74.006));
            sim.StepDistance = 5.0 / 40.0;
            for (int i = 0; i < 60; i++) sim.Tick(40, 1.0 / 30.0); // both wheels at their lock
        }

        config.Vehicle.MaxSteerAngle = 20;
        double before = lowered.HeadingRadians, beforeAtLock = atLock.HeadingRadians;
        for (int i = 0; i < 5; i++) { lowered.Tick(40, 1.0 / 30.0); atLock.Tick(40, 1.0 / 30.0); }

        double turned = Turned(before, lowered.HeadingRadians), turnedAtLock = Turned(beforeAtLock, atLock.HeadingRadians);
        // the tractor whose lock was 20 all along does turn (some 2 degrees in those five steps), so two simulators that
        // did not turn at all can't pass for the same turn (Sourcery on fork #490)
        Assert.That(Math.Abs(turnedAtLock), Is.GreaterThan(1.0 * Math.PI / 180), "the tractor at its lock turns");
        Assert.That(turned, Is.EqualTo(turnedAtLock).Within(1e-12), "the same turn as a tractor whose lock was 20 all along");
    }

    // how far the heading turned from one step to another, across north too (radians, -pi to pi)
    private static double Turned(double from, double to) => Math.IEEERemainder(to - from, 2 * Math.PI);

    /// <summary>Ten seconds at 5 km/h with the wheels asked to <paramref name="steer"/>: how far the heading
    /// turned (radians) and the wheel angle the simulator reports at the end.</summary>
    private static (double Turned, double Wheels) Drive(GpsSimulationService sim, double steer)
    {
        sim.Initialize(new Wgs84(40.7128, -74.006));
        sim.StepDistance = 5.0 / 40.0;
        double wheels = 0;
        sim.GpsDataUpdated += (_, e) => wheels = e.Data.SteerAngleDegrees;
        for (int i = 0; i < 300; i++) sim.Tick(steer, 1.0 / 30.0);
        return (sim.HeadingRadians, wheels);
    }
}
