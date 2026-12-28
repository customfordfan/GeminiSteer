// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.YouTurn;

namespace AgOpenWeb.Services.YouTurn;

/// <summary>
/// How a planned U-turn would be driven at a given speed, and the fastest speed it is driven well at.
/// The turn is driven in a small model: the app's own U-turn steering (<see cref="YouTurnGuidanceService"/>,
/// asked ten times a second as on the tractor, with its look-ahead at that speed, the U-turn compensation and
/// Pure Pursuit or Stanley), the wheels answering <see cref="SteerDelayS"/> late and turning no faster than the
/// tractor's own wheel speed (<c>AutoSteerConfig.WheelSpeedDegS</c>, measured by Tune steering), and the tractor
/// as a bicycle of its wheelbase. Fork only.
/// <para>
/// On the closed-loop obstacle rig (23 Nov 2026) the U-turn steering, with the speed-scaled look-ahead, cut a turn
/// inward with wheels at 25°/s whatever the speed; with wheels at 15°/s, 0.3 s late (a tester's Puma before its
/// relief valve was set), the tractor went wide toward the fence above 10 km/h (0.4 m at 10, 1.3 to 1.6 m at
/// 14 km/h past the turn) and a 4.5 m radius at 14 km/h missed the next pass by 3.9 m.
/// </para>
/// </summary>
public static class UTurnSpeed
{
    /// <summary>The wheel speed taken when the tractor's was never measured, °/s: the slow end of the Steer Wizard's choices.</summary>
    public const double UnmeasuredWheelSpeedDegS = 15;

    /// <summary>How late the model's wheels answer, seconds: the steering the Steer Wizard measured on a tractor (0.16 to 0.19 s).</summary>
    public const double SteerDelayS = 0.2;

    /// <summary>The model's time step, seconds.</summary>
    public const double StepS = 0.05;

    /// <summary>How often the model asks the steering for an angle, seconds: the GPS's 10 Hz.</summary>
    public const double GuidanceS = 0.1;

    /// <summary>The margin left for what the model leaves out (the position's noise, slack in the steering), metres.</summary>
    public const double Reserve = 0.1;

    /// <summary>The least the tractor may go past the turn's far end, metres, whatever the U-turn distance from boundary.</summary>
    public const double MinRoom = 0.05;

    /// <summary>How far from the next pass the tractor may hand the turn back to the line, metres.</summary>
    public const double LandTolerance = 1.0;

    /// <summary>The turn is handed back to the line this far before its end, as the state machine (EarlyCompletionLookahead).</summary>
    public const double HandBackM = 4.0;

    /// <summary>
    /// The slowest speed a turn is driven at in the model, km/h: the safe speed is looked for down to it, and the
    /// warning looks at no tractor slower. The model's time grows as the speed falls (a turn is given three times
    /// its time to be handed back), so slower would make a long cycle out of nothing to warn about.
    /// </summary>
    public const int LowestKmh = 2;

    /// <summary>The spacing of the points of a drive kept for a caller (<see cref="Run"/>'s <c>driven</c>), metres.</summary>
    public const double DrivenSpacing = 0.2;

    /// <summary>The look-ahead's settings (<c>GuidanceConfig</c>): the look-ahead the model is steered with is
    /// worked out from them, so a drive is made again when one changes.</summary>
    public readonly record struct LookAheadSettings(double Hold, double AcquireFactor, double Mult, double Min)
    {
        /// <summary>The steering's look-ahead at <paramref name="speedKmh"/> with the last distance from the line
        /// <paramref name="lastXte"/>, metres: the guidance's own (<c>GoalLookAheadDistance</c>) from these settings.</summary>
        public double At(double speedKmh, double lastXte) =>
            Pipeline.GoalLookAheadDistance.Of(Hold, AcquireFactor, Mult, Min, speedKmh, lastXte);
    }

    /// <summary>The model's tractor: its wheelbase and steering, and how the U-turn steering is set.</summary>
    /// <param name="Wheelbase">Metres.</param>
    /// <param name="MaxSteerDeg">The steering's limit, degrees.</param>
    /// <param name="WheelSpeedDegS">How fast the wheels turn, °/s; 0 or less: <see cref="UnmeasuredWheelSpeedDegS"/>.</param>
    /// <param name="Stanley">Stanley, else Pure Pursuit.</param>
    /// <param name="StanleyHeadingGain">Stanley's heading gain.</param>
    /// <param name="StanleyDistanceGain">Stanley's distance gain.</param>
    /// <param name="UTurnCompensation">The U-turn compensation (a multiplier of the steer angle).</param>
    /// <param name="UTurnStyle">The U-turn style (1: K-turn, which the model does not drive: it backs up).</param>
    /// <param name="LookAhead">The look-ahead's settings, which the steering's look-ahead is worked out from. Given
    /// always: left out, the drives were steered with a look-ahead of nothing (Sourcery on fork #508).</param>
    public readonly record struct Tractor(double Wheelbase, double MaxSteerDeg, double WheelSpeedDegS, bool Stanley,
        double StanleyHeadingGain, double StanleyDistanceGain, double UTurnCompensation, int UTurnStyle,
        LookAheadSettings LookAhead)
    {
        /// <summary>A K-turn, which backs up in the middle: the model drives forward only, so it is not looked at.</summary>
        public bool IsKTurn => UTurnStyle == (int)YouTurnType.KStyle;

        /// <summary>The wheel speed the model turns the wheels at, °/s.</summary>
        public double WheelSpeed => WheelSpeedDegS > 0 ? WheelSpeedDegS : UnmeasuredWheelSpeedDegS;

        /// <summary>Whether the wheel speed was measured (or typed), not taken.</summary>
        public bool WheelSpeedKnown => WheelSpeedDegS > 0;
    }

    /// <summary>
    /// The model's tractor as the configuration has it: the vehicle, its wheel speed and the U-turn steering's own
    /// settings (the operator's look-ahead and gains, not a tuning run's). A turn the search planner made has no
    /// style, whatever the profile still holds, as it is steered (<c>GuidanceStep.CalculateYouTurnGuidance</c>): with
    /// a K-turn kept in the profile, a planner turn was never looked at (Sourcery on fork #675).
    /// </summary>
    public static Tractor TractorOf(ConfigurationStore c, bool plannerTurn = false)
    {
        var g = c.Guidance;
        return new Tractor(c.Vehicle.Wheelbase, c.Vehicle.MaxSteerAngle, c.AutoSteer.WheelSpeedDegS,
            g.IsStanley, g.StanleyHeadingErrorGain, g.StanleyDistanceErrorGain, g.UTurnCompensation,
            plannerTurn ? 0 : g.UTurnStyle,
            new LookAheadSettings(g.GoalPointLookAheadHold, g.GoalPointAcquireFactor, g.GoalPointLookAheadMult,
                g.MinLookAheadDistance));
    }

    /// <summary>How the turn was driven in the model.</summary>
    /// <param name="Wide">How far the tractor went past the turn's far end, along the pass it leaves, beyond the turn
    /// itself, metres; 0 or less: no further than the turn.</param>
    /// <param name="LandOff">How far from the next pass the turn was handed back to the line, metres.</param>
    /// <param name="OffPath">The furthest the tractor was from the turn's path, metres.</param>
    /// <param name="Lost">The steering gave the turn up (the tractor more than 4 m off it), or the turn was not
    /// finished in the time it should take.</param>
    public readonly record struct Drive(double Wide, double LandOff, double OffPath, bool Lost)
    {
        /// <summary>Driven well: not lost, no further past the turn than <paramref name="room"/>, and landed within <see cref="LandTolerance"/>.</summary>
        public bool Fine(double room) => !Lost && Wide <= room && LandOff <= LandTolerance;
    }

    /// <summary>
    /// How far the tractor may go past the turn's far end: the U-turn distance from boundary (the turn keeps that
    /// from the fence) less <see cref="Reserve"/>, never under <see cref="MinRoom"/>.
    /// </summary>
    public static double Room(double uTurnDistanceFromBoundary) => Math.Max(MinRoom, uTurnDistanceFromBoundary - Reserve);

    /// <summary>
    /// Drives <paramref name="path"/> (a planned U-turn, from its start on the pass to its end on the next pass)
    /// at <paramref name="kmh"/>, from its start on its heading with the wheels straight, until the turn is handed
    /// back to the line. <paramref name="lookAhead"/> is the steering's look-ahead at a speed (km/h) and the last
    /// distance from the line; <paramref name="guidance"/> and <paramref name="scratch"/> are the steering and an
    /// input it is asked with, reused; <paramref name="stations"/> the path's <see cref="Stations"/>, worked out
    /// once per path by a caller that drives it at several speeds. Driven forward only: not a K-turn.
    /// <paramref name="driven"/>, when given, is cleared and gets the pivot's track as driven, a point every
    /// <see cref="DrivenSpacing"/> (and where the drive ends), heading as the rest of the guidance code.
    /// </summary>
    public static Drive Run(List<Vec3> path, double kmh, Tractor t, Func<double, double, double> lookAhead,
        YouTurnGuidanceService guidance, YouTurnGuidanceInput scratch, double[]? stations = null, List<Vec3>? driven = null)
    {
        driven?.Clear();
        if (path.Count < 3 || kmh <= 0 || t.Wheelbase <= 0) return new Drive(0, 0, 0, false);
        double v = kmh / 3.6;
        stations ??= Stations(path);
        double total = stations[^1];

        // The pass it leaves: the path's first stretch.
        var p0 = path[0];
        int k1 = 1;
        while (k1 < path.Count - 1 && stations[k1] < 0.5) k1++;
        double h0 = Math.Atan2(path[k1].Easting - p0.Easting, path[k1].Northing - p0.Northing);
        double ux = Math.Sin(h0), uy = Math.Cos(h0);
        double pathFar = double.NegativeInfinity;
        foreach (var p in path) pathFar = Math.Max(pathFar, (p.Easting - p0.Easting) * ux + (p.Northing - p0.Northing) * uy);

        // The next pass: the path's last stretch.
        var pe = path[^1];
        int kn = path.Count - 2;
        while (kn > 0 && total - stations[kn] < 0.5) kn--;
        double he = Math.Atan2(pe.Easting - path[kn].Easting, pe.Northing - path[kn].Northing);

        double e = p0.Easting, n = p0.Northing, h = h0, steer = 0, asked = 0, lastXte = 0;
        double maxSteer = t.MaxSteerDeg > 0 ? t.MaxSteerDeg : 45;
        double rate = t.WheelSpeed * StepS;
        int delaySteps = (int)Math.Round(SteerDelayS / StepS);
        int askEvery = Math.Max(1, (int)Math.Round(GuidanceS / StepS));
        // The angles asked, the wheels answering delaySteps later (a ring: the one written delaySteps ago is read).
        Span<double> late = stackalloc double[delaySteps + 1];
        double simFar = double.NegativeInfinity, offPath = 0;
        // Three times the time the path takes, and 20 s more: a turn not handed back by then is lost.
        int steps = (int)Math.Ceiling((3 * total / v + 20) / StepS);
        scratch.TurnPath = path;
        scratch.Wheelbase = t.Wheelbase;
        scratch.MaxSteerAngle = maxSteer;
        scratch.UseStanley = t.Stanley;
        scratch.StanleyHeadingErrorGain = t.StanleyHeadingGain;
        scratch.StanleyDistanceErrorGain = t.StanleyDistanceGain;
        scratch.UTurnCompensation = t.UTurnCompensation;
        scratch.UTurnStyle = t.UTurnStyle;
        scratch.IsReverse = false;
        scratch.AvgSpeed = kmh;

        double keptE = double.NaN, keptN = double.NaN;
        for (int k = 0; k < steps; k++)
        {
            if (driven != null && !(Math.Abs(e - keptE) + Math.Abs(n - keptN) < DrivenSpacing))
            {
                driven.Add(new Vec3(e, n, h));
                keptE = e;
                keptN = n;
            }
            simFar = Math.Max(simFar, (e - p0.Easting) * ux + (n - p0.Northing) * uy);
            var (nearest, dist) = Nearest(path, e, n);
            offPath = Math.Max(offPath, dist);
            double remaining = total - stations[nearest];
            if (remaining < HandBackM && total - remaining > HandBackM)
            {
                // Handed back to the line: how far from the next pass.
                double landOff = Math.Abs((e - pe.Easting) * Math.Cos(he) - (n - pe.Northing) * Math.Sin(he));
                if (driven != null && (e != keptE || n != keptN)) driven.Add(new Vec3(e, n, h));
                return new Drive(simFar - pathFar, landOff, offPath, false);
            }

            if (k % askEvery == 0)
            {
                scratch.PivotPosition = new Vec3(e, n, h);
                scratch.SteerPosition = new Vec3(e + Math.Sin(h) * t.Wheelbase, n + Math.Cos(h) * t.Wheelbase, h);
                scratch.FixHeading = h;
                scratch.GoalPointDistance = lookAhead(kmh, lastXte);
                var o = guidance.CalculateGuidance(scratch);
                if (o.IsTurnComplete) return new Drive(simFar - pathFar, double.PositiveInfinity, Math.Max(offPath, 4), true);
                asked = Math.Clamp(o.SteerAngle, -maxSteer, maxSteer);
                lastXte = o.DistanceFromCurrentLine;
            }
            late[k % late.Length] = asked;
            double now = k >= delaySteps ? late[(k - delaySteps) % late.Length] : 0;
            steer += Math.Clamp(now - steer, -rate, rate);

            h += v / t.Wheelbase * Math.Tan(steer * Math.PI / 180) * StepS;
            e += Math.Sin(h) * v * StepS;
            n += Math.Cos(h) * v * StepS;
        }
        return new Drive(simFar - pathFar, double.PositiveInfinity, offPath, true);
    }

    /// <summary>
    /// The fastest speed, in whole km/h from <paramref name="belowKmh"/> down to <paramref name="lowestKmh"/>, the turn
    /// is driven well at (<paramref name="fine"/>); 0 when none is.
    /// </summary>
    public static int SafeKmh(Func<double, bool> fine, double belowKmh, int lowestKmh = LowestKmh)
    {
        for (int kmh = (int)Math.Floor(belowKmh); kmh >= lowestKmh; kmh--)
            if (fine(kmh)) return kmh;
        return 0;
    }

    // The path's point nearest (e, n), the whole path searched as the state machine does
    // (YouTurnStateMachine.ComputeRemainingArcLength), and its distance.
    private static (int Index, double Dist) Nearest(List<Vec3> path, double e, double n)
    {
        int best = 0;
        double bestD = double.MaxValue;
        for (int i = 0; i < path.Count; i++)
        {
            double de = path[i].Easting - e, dn = path[i].Northing - n, d = de * de + dn * dn;
            if (d < bestD) { bestD = d; best = i; }
        }
        // The distance to the path itself: the nearer of the two segments at that point.
        double seg = Math.Sqrt(bestD);
        if (best > 0) seg = Math.Min(seg, SegmentDistance(path[best - 1], path[best], e, n));
        if (best + 1 < path.Count) seg = Math.Min(seg, SegmentDistance(path[best], path[best + 1], e, n));
        return (best, seg);
    }

    private static double SegmentDistance(Vec3 a, Vec3 b, double e, double n)
    {
        double dx = b.Easting - a.Easting, dy = b.Northing - a.Northing, len2 = dx * dx + dy * dy;
        double t = len2 > 0 ? Math.Clamp(((e - a.Easting) * dx + (n - a.Northing) * dy) / len2, 0, 1) : 0;
        double px = a.Easting + t * dx - e, py = a.Northing + t * dy - n;
        return Math.Sqrt(px * px + py * py);
    }

    /// <summary>The distance along <paramref name="path"/> to each of its points, metres.</summary>
    public static double[] Stations(List<Vec3> path)
    {
        var s = new double[path.Count];
        for (int i = 1; i < path.Count; i++)
        {
            double de = path[i].Easting - path[i - 1].Easting, dn = path[i].Northing - path[i - 1].Northing;
            s[i] = s[i - 1] + Math.Sqrt(de * de + dn * dn);
        }
        return s;
    }
}
