// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;

namespace AgOpenWeb.Services.Simulation;

/// <summary>
/// The one place the GPS cycle gets the simulated tractor's front wheels from (<see cref="GpsData.SimulatorWheelDeg"/>,
/// in place of the steer module's, which reads a parked tractor's while the simulator drives). Only while the simulator
/// is the chosen GPS source: a fix that still carries them once a receiver has taken over steers nothing.
/// <para><b>Thread.</b> No state: any thread.</para>
/// </summary>
public static class SimulatedWheels
{
    /// <summary>The simulated wheels' angle on this fix, degrees; false when the simulator is not the GPS source or the
    /// fix carries none.</summary>
    public static bool TryRead(GpsData fix, bool simulatorIsSource, out double wheelDeg)
    {
        wheelDeg = fix.SimulatorWheelDeg;
        return simulatorIsSource && double.IsFinite(wheelDeg);
    }
}
