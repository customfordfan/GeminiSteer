// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.Calibration;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>The steering as the prediction runs it: the wheels follow the angle asked after a dead time, late (first
/// order), and no faster than the measured wheel speed. The values are the vehicle's calibrations (the Steer Wizard's
/// wheel speed and reaction).</summary>
/// <param name="RateDegS">The fastest the wheels turn, degrees a second.</param>
/// <param name="LagS">The wheels' lag behind the angle asked, seconds.</param>
/// <param name="DelayS">The dead time before they start, seconds.</param>
public readonly record struct SteeringResponse(double RateDegS, double LagS, double DelayS)
{
    /// <summary>Wheels turning at 15°/s (the app's value when not measured), 0.15 s late, 0.05 s dead time.</summary>
    public static readonly SteeringResponse Default = new(15, 0.15, 0.05);
}

/// <summary>
/// The machine the implement steering plans for, from the operator's own settings (phase 8): the chain from the
/// vehicle and tool profiles and Network IO's implement antenna, the steering from the AutoSteer page and the Steer
/// Wizard's Tune steering, Pure Pursuit from the AutoSteer page's look-ahead. Nothing here is guessed in the field: a
/// measure the chain needs and does not have is a reason not to steer (<see cref="WhyNot"/>).
/// </summary>
public sealed record ProfileChain(ChainGeometry Geometry, SteeringResponse Steering, PurePursuitTuning Tuning,
    double MaxSteerDeg, double MaxJointDeg)
{
    /// <summary>The joint limit used for a trailed body when the tool profile has none (Largest angle 0).</summary>
    public const double DefaultMaxJointDeg = 80;
    /// <summary>The wheels' turning speed when Tune steering has not measured it (as the U-turn warning takes it).</summary>
    public const double DefaultWheelSpeedDegS = 15;
    /// <summary>The most the steering's reaction from Tune steering is taken as its dead time, seconds.</summary>
    public const double MaxDelayS = 0.4;

    /// <summary>Why the implement steering can't plan for these settings, in the operator's words; null: it can.</summary>
    public static string? WhyNot(VehicleConfig vehicle, ToolConfig tool, ConnectionConfig connections, GuidanceConfig guidance)
    {
        if (!connections.ImplementGpsEnabled)
            return "Implement GPS is off (Network IO)";
        if (guidance.IsStanley)
            return "Steering for the implement follows Pure Pursuit: Stanley is chosen on the AutoSteer page";
        if (!(vehicle.Wheelbase > 0.5))
            return "The tractor's wheelbase is not set (Vehicle)";
        var mount = RigGeometry.Mount(tool);
        if (mount is ToolMount.Trailing or ToolMount.TBT)
        {
            if (!(connections.ImplementGpsAntennaBehindHitch > 0.2))
                return "Measure how far the implement's antenna is behind its hitch (Network IO > Implement GPS)";
            if (!(Math.Abs(tool.TrailingHitchLength) > 0.3))
                return "The implement's hitch to its wheels is not set (Tool > Hitch)";
            if (!(Math.Abs(vehicle.HitchLength) > 0.1))
                return "The drawbar pin's distance behind the rear axle is not set (Vehicle > Hitch)";
            if (mount == ToolMount.TBT && !(Math.Abs(tool.TankTrailingHitchLength) > 0.3))
                return "The cart's hitch to its axle is not set (Tool > Hitch)";
        }
        return null;
    }

    /// <summary>The chain for these settings (call <see cref="WhyNot"/> first). <paramref name="calibrations"/>: the
    /// vehicle's calibration history, for the steering's reaction measured by Tune steering (null: the default).</summary>
    public static ProfileChain From(VehicleConfig vehicle, ToolConfig tool, ConnectionConfig connections,
        GuidanceConfig guidance, AutoSteerConfig autoSteer, CalibrationLog? calibrations = null)
    {
        var g = new ChainGeometry
        {
            Wheelbase = vehicle.Wheelbase,
            AntennaAhead = vehicle.AntennaPivot,
            AntennaRight = vehicle.AntennaOffset,
            AntennaHeight = vehicle.AntennaHeight,
        };
        double behind = connections.ImplementGpsAntennaBehindHitch;
        var antenna = new AntennaPlace(behind, connections.ImplementGpsAntennaRight, connections.ImplementGpsAntennaHeight);
        var mount = RigGeometry.Mount(tool);
        double jointDeg = tool.TrailingMaxAngle > 0 ? Math.Min(tool.TrailingMaxAngle, DefaultMaxJointDeg + 20) : DefaultMaxJointDeg;
        g = mount switch
        {
            ToolMount.RearFixed => g with
            {
                Kind = ChainKind.RearMounted,
                MountedAlong = RigGeometry.AttachX(vehicle, tool),
                ImplementAntenna = antenna with { Behind = Math.Abs(vehicle.ThreePointHitchLength) + behind },
            },
            ToolMount.FrontFixed => g with
            {
                Kind = ChainKind.FrontMounted,
                MountedAlong = RigGeometry.AttachX(vehicle, tool),
                ImplementAntenna = antenna with { Behind = -(Math.Abs(vehicle.FrontHitchLength) + behind) },
            },
            ToolMount.TBT => g with
            {
                Kind = ChainKind.TowBetween,
                PinBehind = Math.Abs(vehicle.HitchLength),
                TankToAxle = Math.Abs(tool.TankTrailingHitchLength),
                TankToRearHitch = Math.Abs(tool.TankTrailingHitchLength),
                ToolToAxle = Math.Abs(tool.TrailingHitchLength),
                ToolToWork = RigGeometry.ToolBehindPivot(tool),
                ImplementAntenna = antenna,
            },
            _ => g with
            {
                Kind = ChainKind.Trailed,
                PinBehind = Math.Abs(vehicle.HitchLength),
                ToolToAxle = Math.Abs(tool.TrailingHitchLength),
                ToolToWork = RigGeometry.ToolBehindPivot(tool),
                ImplementAntenna = antenna,
            },
        };
        double rate = autoSteer.WheelSpeedDegS > 0 ? autoSteer.WheelSpeedDegS : DefaultWheelSpeedDegS;
        double delay = SteeringResponse.Default.DelayS;
        if (calibrations?.Latest(CalibrationKinds.TuneSteering)?.Get("reactionS") is double r && double.IsFinite(r) && r > 0)
            delay = Math.Min(r, MaxDelayS);
        var steering = new SteeringResponse(rate, SteeringResponse.Default.LagS, delay);
        var tuning = new PurePursuitTuning(guidance.GoalPointLookAheadHold, guidance.GoalPointAcquireFactor,
            guidance.GoalPointLookAheadMult, guidance.MinLookAheadDistance);
        return new ProfileChain(g, steering, tuning, vehicle.MaxSteerAngle, jointDeg);
    }

    /// <summary>A number that changes when anything the chain is built from changes (the step builds it again).</summary>
    public static int Stamp(VehicleConfig vehicle, ToolConfig tool, ConnectionConfig c, GuidanceConfig guidance,
        AutoSteerConfig autoSteer, CalibrationLog? calibrations)
    {
        var h = new HashCode();
        h.Add(RigGeometry.Stamp(vehicle, tool));
        h.Add(vehicle.Wheelbase); h.Add(vehicle.AntennaPivot); h.Add(vehicle.AntennaOffset); h.Add(vehicle.AntennaHeight);
        h.Add(vehicle.MaxSteerAngle); h.Add(vehicle.HitchLength); h.Add(vehicle.ThreePointHitchLength); h.Add(vehicle.FrontHitchLength);
        h.Add(tool.TrailingHitchLength); h.Add(tool.TankTrailingHitchLength); h.Add(tool.TrailingToolToPivotLength);
        h.Add(tool.TrailingMaxAngle); h.Add(tool.WorkingPointFromHitch); h.Add(RigGeometry.Mount(tool));
        h.Add(c.ImplementGpsAntennaBehindHitch); h.Add(c.ImplementGpsAntennaRight); h.Add(c.ImplementGpsAntennaHeight);
        h.Add(guidance.GoalPointLookAheadHold); h.Add(guidance.GoalPointAcquireFactor); h.Add(guidance.GoalPointLookAheadMult);
        h.Add(guidance.MinLookAheadDistance); h.Add(autoSteer.WheelSpeedDegS);
        h.Add(calibrations?.Latest(CalibrationKinds.TuneSteering)?.Get("reactionS"));
        return h.ToHashCode();
    }
}
