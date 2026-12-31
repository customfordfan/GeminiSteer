// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Models.State;

/// <summary>
/// Simulator-panel mirror for the web-UI projector (Phase 6). These values are owned
/// by the MainViewModel (the IsSimulatorEnabled / SimulatorSteerAngle / SimulatorSpeedKph
/// / IsSimulatorSpeed10x setters); they are mirrored here in lockstep so the View-free
/// projector can read the simulator readouts without reaching into the ViewModel.
/// (Projection pattern: the VM pushes, state mirrors, the projector reads.)
/// </summary>
public sealed class SimulatorState
{
    /// <summary>Simulator is the active GPS source.</summary>
    public bool IsEnabled { get; set; }

    /// <summary>Steering angle in degrees (slider value, −40..40, 0.5° steps).</summary>
    public double SteerAngle { get; set; }

    /// <summary>The simulated wheels' angle as driven (degrees; fork only): they turn towards <see cref="SteerAngle"/>
    /// no faster than the tractor's wheel speed (<c>GpsSimulationService</c>). NaN until the simulator has made a
    /// step. Written by the host loop, read by the projector: a double, so never read half written.</summary>
    public double WheelAngle { get; set; } = double.NaN;

    /// <summary>RAW speed in kph (the slider value, BEFORE the 10× multiplier).
    /// The client applies the multiplier + unit formatting for display.</summary>
    public double SpeedKph { get; set; }

    /// <summary>10× speed multiplier toggle (for testing large fields).</summary>
    public bool Is10x { get; set; }

    /// <summary>The operator's bench test: the simulator moves the real steering
    /// (MainViewModel.IsSimulatorDrivingSteering). Off, the steer module is not asked to steer
    /// and the wheels that follow AutoSteer are the simulator's.</summary>
    public bool SteersModule { get; set; }

    /// <summary>The simulator drives with realistic roll, pitch and side draft (phase 7b; fork only): a copy of
    /// <c>IGpsSimulationService.IsRealistic</c> for the screens, set as the backend starts.</summary>
    public bool IsRealistic { get; set; }
}
