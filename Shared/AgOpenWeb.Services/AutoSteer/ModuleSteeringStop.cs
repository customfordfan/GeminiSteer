// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Configuration;

namespace AgOpenWeb.Services.AutoSteer;

/// <summary>Why the app itself asks the steer module not to steer with AutoSteer on (PGN 254
/// status 0), as the GPS cycle decides it (<c>GpsPipelineService.ApplyAutoSteerRules</c>, #125).</summary>
public enum SteerPause : byte
{
    /// <summary>The app asks the module to steer, or AutoSteer is off.</summary>
    None,
    /// <summary>Reversing with Steer in reverse off.</summary>
    Reverse,
    /// <summary>A single antenna with no IMU can't yet tell the new direction of travel.</summary>
    DirectionUnsettled,
}

/// <summary>
/// Why the steer module stopped steering, as far as the app can tell: the reason for the log and
/// the notice for the operator. The module says it in one PGN 253 bit, which its switch, its button
/// and its own kickouts all clear. With its steer switch set to Button or None the module also
/// clears it when the app stops asking it to steer (status 0), as the app does while reversing with
/// Steer in reverse off: the firmware takes that for the screen's button (AgOpenGPS's AIO v4 and the
/// AiO_WEB firmware alike). A stop within <see cref="PauseAnswerSeconds"/> of the app's own pause is
/// the module's answer to it and is named so. Told as "steer module stopped steering (kickout,
/// switch or button)", it sent a tester looking at his hands and his button, with the pressure at
/// 12 % and the AiO's own log putting both stops down to the program (an olive grove, 4 Dec 2026).
/// With the switch type Switch the module reads its switch, not the status, so a stop is its own.
/// With the kickout sensor at its trip point the stop is the module's own too, whatever the app
/// asked a moment before: the kickout is a cause known, the pause only a likely one, and named as
/// the pause it was said with no sound on a module with no switch (Sourcery on fork #504).
/// Pure: the caller gives the settings, the sensor reading and the pause. Fork only.
/// </summary>
public static class ModuleSteeringStop
{
    /// <summary>How long after the app last paused the steering a stop of the module is taken for
    /// its answer to the pause: the module answers on its next PGN 253, within a tenth of a second.</summary>
    public const double PauseAnswerSeconds = 1.0;

    /// <summary>The notice when nothing tells the app why the module stopped.</summary>
    public const string ModuleStoppedNotice = "Steer module stopped steering (kickout, switch or button)";

    /// <summary>
    /// The reason for the log (with the kickout sensor's reading when one is in use) and the notice
    /// for the operator. The notice is null when the stop was the app's own pause and AutoSteer stays
    /// on (switch type None): the module steers again once the app asks it to, nothing went wrong.
    /// </summary>
    public static (string Reason, string? Notice) Why(AutoSteerConfig a, double sensorPercent, SteerPause pause)
    {
        // Switch type Switch: the module follows its own switch, never the app's status. A kickout
        // sensor at its trip point: the module's own kickout, pause or no pause.
        if (a.ExternalEnable == 1 || SensorTripped(a, sensorPercent)) pause = SteerPause.None;

        string reason = pause switch
        {
            SteerPause.Reverse =>
                "reversing (Steer in reverse is off): the app paused the steering and the steer module stopped with it",
            SteerPause.DirectionUnsettled =>
                "the direction of travel was changing: the app paused the steering and the steer module stopped with it",
            _ => "steer module stopped steering (switch, button or kickout)",
        };
        if (a.PressureSensorEnabled)
            reason += FormattableString.Invariant($", pressure sensor {sensorPercent:F0}% (trip point {a.PressureTripPoint}%)");
        else if (a.CurrentSensorEnabled)
            reason += FormattableString.Invariant($", current sensor {sensorPercent:F0}% (trip point {a.CurrentTripPoint}%)");

        string? notice = pause switch
        {
            SteerPause.None => ModuleStoppedNotice,
            _ when a.ExternalEnable == 0 => null,
            SteerPause.Reverse => "AutoSteer off: reversing (Steer in reverse is off)",
            _ => "AutoSteer off: the direction of travel was changing",
        };
        return (reason, notice);
    }

    /// <summary>
    /// Whether the kickout sensor in use reads at or over its trip point: the rule the app's own
    /// kickout goes by (<c>AutoSteerService.ProcessSensorData</c>; a trip point of 0 is no kickout).
    /// </summary>
    public static bool SensorTripped(AutoSteerConfig a, double sensorPercent) =>
        a.PressureSensorEnabled && a.PressureTripPoint > 0 ? sensorPercent >= a.PressureTripPoint
        : a.CurrentSensorEnabled && a.CurrentTripPoint > 0 && sensorPercent >= a.CurrentTripPoint;
}
