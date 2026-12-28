// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// The operator's own Pure Pursuit, as the planner predicts it: the look-ahead from the four settings of the AutoSteer
/// page (AgOpenGPS's <c>CVehicle.UpdateGoalPointDistance</c>, the same formula as the guidance's
/// <c>GoalLookAheadDistance.Of</c> calls <see cref="LookAheadKmh"/>), the steer angle to the goal point, and an integral of the distance off the path
/// followed. The planner never retunes it: the path it plans is followed with these values.
/// </summary>
/// <param name="Hold">The look-ahead hold on the line, metres (AgOpenGPS 3).</param>
/// <param name="AcquireFactor">The hold's share off the line (more than 0.4 m off).</param>
/// <param name="Mult">The look-ahead's speed multiplier (AgOpenGPS 1.5).</param>
/// <param name="Min">The least look-ahead, metres.</param>
/// <param name="IntegralDegPerMetreSecond">Degrees of steering for each metre-second off the path (0 none). The
/// simulator's form of the integral; the app's own (<c>TrackGuidanceService</c>, a share of the heading by fix) is
/// mapped to it when the planner is wired into the GPS cycle (phase 8).</param>
public readonly record struct PurePursuitTuning(double Hold, double AcquireFactor, double Mult, double Min,
    double IntegralDegPerMetreSecond = 0)
{
    /// <summary>The app's defaults for a new vehicle profile: hold 3 m, acquire factor 0.9, multiplier 1.5, at least 2 m, no
    /// integral.</summary>
    public static readonly PurePursuitTuning AppDefault = new(3.0, 0.9, 1.5, 2.0);

    /// <summary>The look-ahead, metres, at <paramref name="speedMs"/> with the last distance off the path
    /// <paramref name="lastOffPathM"/>: the hold on the path (within 0.1 m), hold × acquire factor off it (0.4 m or
    /// more), blended between; speed × 0.05 × multiplier × that + that, at least <see cref="Min"/>.</summary>
    public double LookAhead(double speedMs, double lastOffPathM) => LookAheadKmh(speedMs * 3.6, lastOffPathM);

    /// <summary>The same at <paramref name="speedKmh"/> km/h (the guidance's own look-ahead calls this).</summary>
    public double LookAheadKmh(double speedKmh, double lastOffPathM)
    {
        double acquire = Hold * AcquireFactor;
        double xte = Math.Abs(lastOffPathM);
        double h = xte <= 0.1 ? Hold
                 : xte >= 0.4 ? acquire
                 : acquire + (1 - (xte - 0.1) / 0.3) * (Hold - acquire);
        double d = Math.Abs(speedKmh) * 0.05 * Mult * h + h;
        return Math.Max(Min, d);
    }
}

/// <summary>The integral of a Pure Pursuit follower: carried from one step to the next, a value.</summary>
public struct PurePursuitMemory
{
    /// <summary>Metre-seconds off the path (+ right), held within what the gain turns into ±5°.</summary>
    public double Integral;
    /// <summary>The distance off the path at the last step, metres (the look-ahead's blend reads it).</summary>
    public double LastOffPath;
}

/// <summary>Pure Pursuit's steer angle to a goal point. Pure; nothing allocated.</summary>
public static class PurePursuitModel
{
    /// <summary>The integral counts only within this of the path, and only above <see cref="IntegralSpeed"/>.</summary>
    public const double IntegralReach = 0.5;
    public const double IntegralSpeed = 1.0;
    /// <summary>The most the integral steers, degrees.</summary>
    public const double IntegralMaxDeg = 5.0;

    /// <summary>
    /// The angle asked (degrees, + right) to drive the rear axle at (<paramref name="pivotE"/>, <paramref name="pivotN"/>)
    /// heading <paramref name="headingRad"/> to the goal: atan(2 L sin α / distance), less the integral's share, within
    /// <paramref name="maxSteerDeg"/>. The integral moves on by <paramref name="dt"/> seconds with the distance off the
    /// path <paramref name="offPath"/> (+ right).
    /// </summary>
    public static double Steer(double pivotE, double pivotN, double headingRad, double goalE, double goalN,
        double wheelbase, double maxSteerDeg, double speedMs, double offPath, double dt, in PurePursuitTuning tuning,
        ref PurePursuitMemory memory)
    {
        double de = goalE - pivotE, dn = goalN - pivotN;
        double dist = Math.Sqrt(de * de + dn * dn);
        double alpha = ChainModel.Wrap(Math.Atan2(de, dn) - headingRad);
        double steer = Math.Atan(2 * wheelbase * Math.Sin(alpha) / Math.Max(0.5, dist)) * 180 / Math.PI;
        double k = tuning.IntegralDegPerMetreSecond;
        if (k > 0)
        {
            if (dt > 0 && Math.Abs(offPath) < IntegralReach && speedMs > IntegralSpeed)
                memory.Integral = Math.Clamp(memory.Integral + offPath * dt, -IntegralMaxDeg / k, IntegralMaxDeg / k);
            steer -= k * memory.Integral;
        }
        memory.LastOffPath = offPath;
        return Math.Clamp(steer, -maxSteerDeg, maxSteerDeg);
    }
}
