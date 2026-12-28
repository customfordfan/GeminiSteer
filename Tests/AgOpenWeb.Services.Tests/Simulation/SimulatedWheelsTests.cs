// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Services.Simulation;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Simulation;

/// <summary>The simulated tractor's wheels reach the GPS cycle only while the simulator is the GPS source.</summary>
[TestFixture]
public class SimulatedWheelsTests
{
    [Test]
    public void The_simulators_wheels_are_read_only_while_the_simulator_is_the_GPS_source()
    {
        var fix = new GpsData { SimulatorWheelDeg = 7.5 };
        Assert.That(SimulatedWheels.TryRead(fix, simulatorIsSource: true, out double deg), Is.True);
        Assert.That(deg, Is.EqualTo(7.5));
        Assert.That(SimulatedWheels.TryRead(fix, simulatorIsSource: false, out _), Is.False,
            "a real tractor is never steered by the simulator's wheels");
        Assert.That(SimulatedWheels.TryRead(new GpsData(), simulatorIsSource: true, out _), Is.False, "a fix with none");
    }
}
