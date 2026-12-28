// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace AgOpenWeb.ViewModels.Wizards.SteerWizard;

/// <summary>How the wheels answered one step of the set point (<see cref="SteerTuneMath.StepResponse"/>).</summary>
/// <param name="OvershootDeg">How far past the target the wheels went (0 when they stopped short).</param>
/// <param name="Crossings">Times the wheels crossed the target (1 = went past once; 3 or more = swinging).</param>
/// <param name="SettleSeconds">From the step until the wheels stayed at their final angle.</param>
/// <param name="FinalErrorDeg">Target minus where the wheels came to rest (+ = short of it).</param>
/// <param name="Reached">The wheels covered at least 80 % of the step.</param>
internal readonly record struct StepResponse(double OvershootDeg, int Crossings, double SettleSeconds,
    double FinalErrorDeg, bool Reached);

/// <summary>The arithmetic of the wheel tuning step, kept apart from the wizard so it can be tested on its own.</summary>
internal static class SteerTuneMath
{
    /// <summary>A wheel angle counts as past the target only this far beyond it (sensor noise is not a crossing).</summary>
    internal const double CrossBandDeg = 0.25;
    /// <summary>The wheels have settled once they stay this close to their final angle.</summary>
    internal const double SettleBandDeg = 0.3;

    /// <summary>
    /// The PWM the module's own loop asks for this far from the target (the firmware's rule:
    /// gain × error plus Minimum To Move, never over Max Limit and, within
    /// <paramref name="lowHighDeg"/> of the target, never over a share of it rising from 1.2 ×
    /// Minimum To Move).
    /// </summary>
    internal static double ModulePwm(double errDeg, int kp, int min, int max, double lowHighDeg)
    {
        double e = Math.Abs(errDeg);
        double low = Math.Floor(min * 1.2);
        double cap = e < lowHighDeg ? Math.Floor(e * (max - low) / lowHighDeg + low) : max;
        return e <= 0 ? 0 : Math.Min(Math.Floor(kp * e) + min, cap);
    }

    // ------------------------------------------------------------ the left / right balance (fork)

    /// <summary>
    /// The Minimum To Move of one side as the AiO_WEB firmware takes PGN 251 byte 11
    /// (AutosteerPID.ino steerSideMin): the setting, plus the extra when it is that side's.
    /// </summary>
    internal static int SideMin(int min, int extra, bool toRight)
    {
        int e = toRight ? extra : -extra;
        return Math.Min(255, min + Math.Max(0, e));
    }

    /// <summary>The share (%) of the drive above its Minimum To Move one side gets (PGN 251 byte 10, steerSidePct).</summary>
    internal static int SidePct(int balance, bool toRight)
    {
        int b = toRight ? balance : -balance;
        return b > 0 ? 100 - b : 100;
    }

    /// <summary>
    /// <see cref="ModulePwm(double,int,int,int,double)"/> with the left / right balance, as the AiO_WEB
    /// firmware drives (<paramref name="errDeg"/>: target minus wheels, + = to the right): that side's
    /// Minimum To Move, then the drive above it cut to that side's share.
    /// </summary>
    internal static double ModulePwm(double errDeg, int kp, int min, int max, double lowHighDeg, int balance, int extra)
    {
        bool toRight = errDeg > 0;
        int sideMin = SideMin(min, extra, toRight);
        double pwm = ModulePwm(errDeg, kp, sideMin, max, lowHighDeg);
        int pct = SidePct(balance, toRight);
        return pct < 100 && pwm > sideMin ? sideMin + Math.Round((pwm - sideMin) * pct / 100.0) : pwm;
    }

    /// <summary>
    /// The left / right balance from the Max Limit levels (the wheels' speed each way at each PWM;
    /// <paramref name="rightMoves"/> and <paramref name="leftMoves"/> the PWM that starts each side):
    /// how much faster one side turns for each PWM above its own first movement, the median of the
    /// levels. Within <paramref name="threshold"/> (0.10: 10 %) it is 0; otherwise the share that
    /// slows the faster side to the other's (+ the right, - the left), at most
    /// <see cref="Models.Configuration.AutoSteerConfig.SideLimit"/>. Also the ratio itself (1: none measured).
    /// </summary>
    internal static (int Balance, double Ratio) Balance(IReadOnlyList<(int Pwm, double Right, double Left)> levels,
        int rightMoves, int leftMoves, double threshold)
    {
        var q = new List<double>();
        foreach (var (p, r, l) in levels)
        {
            if (r < 1 || l < 1 || p <= rightMoves || p <= leftMoves) continue;
            q.Add(r / (p - rightMoves) / (l / (p - leftMoves)));
        }
        if (q.Count == 0) return (0, 1);
        double m = Median(q);
        int limit = Models.Configuration.AutoSteerConfig.SideLimit;
        if (m >= 1 + threshold) return (Math.Min(limit, (int)Math.Round(100 * (1 - 1 / m))), m);
        if (m <= 1 / (1 + threshold)) return (-Math.Min(limit, (int)Math.Round(100 * (1 - m))), m);
        return (0, m);
    }

    /// <summary>
    /// How many times as fast as the other the faster side still turns at the Max Limit
    /// <paramref name="pwm"/> with the left / right values set (Sourcery on fork #464): each side's
    /// PWM there as the module drives it (its own Minimum To Move, its share of the drive above it),
    /// and each side's speed at that PWM read from the levels measured with neither value
    /// (<paramref name="rightMoves"/> and <paramref name="leftMoves"/> the PWM that starts each side).
    /// <see cref="Balance"/>'s ratio is a speed for each PWM above each side's own first movement,
    /// so scaled by the balance it is out when the sides start moving at different PWMs. 0 when a
    /// side's speed can't be read there: the result then says so (Sourcery on fork #513).
    /// </summary>
    internal static double FasterAtPwm(IReadOnlyList<(int Pwm, double Right, double Left)> levels,
        int rightMoves, int leftMoves, int pwm, int min, int balance, int extra)
    {
        double SpeedOf(bool toRight)
        {
            int sideMin = SideMin(min, extra, toRight);
            int pct = SidePct(balance, toRight);
            int drive = pct < 100 && pwm > sideMin ? sideMin + (int)Math.Round((pwm - sideMin) * pct / 100.0) : pwm;
            var side = levels.Select(l => (l.Pwm, toRight ? l.Right : l.Left)).ToList();
            return SpeedAtPwm(side, drive, toRight ? rightMoves : leftMoves);
        }
        double right = SpeedOf(true), left = SpeedOf(false);
        if (right < 0.5 || left < 0.5) return 0;
        return Math.Max(right / left, left / right);
    }

    /// <summary>
    /// The PWM the module drove at through a run (PGN 253's display, one value for each reading the module
    /// sent): the highest it reported in at least two readings. The run starts with the set point well
    /// ahead of the wheels, so the module drives at its limit (the balance's share of it on the faster
    /// side) before the wheels get going, and that limit is the highest PWM of the run; the readings before
    /// it had the set point, the ones as the wheels caught up (a valve that answers late lets them catch up
    /// more on the faster side) and the ones as it was let go are lower, and a lone reading higher than the
    /// rest (a packet from another moment, come late) is left out. -1 when no value is read twice, so a
    /// side the module reported at 0 (read twice: not driven) is told from a side not read. Used by the
    /// left / right check: the balance lowers the faster side's drive. The upper quartile was taken before
    /// (Sourcery on fork #652): it falls under the limit when the wheels catch up with the set point for
    /// more than a quarter of the run.
    /// </summary>
    internal static int DrivenPwm(IReadOnlyList<int> pwms)
    {
        int best = -1;
        var seen = new HashSet<int>();
        foreach (int v in pwms)
            if (!seen.Add(v) && v > best)
                best = v;
        return best;
    }

    /// <summary>
    /// The Minimum To Move the module drove with, from samples of the error (set point minus wheels, +
    /// towards the side checked) and its PWM read beside it: the firmware's PWM is the whole part of
    /// gain × error plus that side's Minimum To Move (AutosteerPID.ino calcSteeringPID), so that is
    /// what is left when gain × error is taken off. Only samples where the module drives that way
    /// (gain × error at least 1: below it the firmware asks nothing) and the error no more than
    /// <paramref name="maxErrDeg"/> (near the set point the firmware's cap is above the PWM asked); the
    /// median of them. Null with fewer than 3 such samples. At a low gain an error read a little off
    /// (sensor noise, the wheels moved on between the module's loop and the read) changes nothing.
    /// </summary>
    internal static int? MinToMoveSeen(IReadOnlyList<(double ErrDeg, int Pwm)> samples, int kp, double maxErrDeg)
    {
        var left = new List<int>();
        foreach (var (err, pwm) in samples)
        {
            if (pwm <= 0 || kp * err < 1 || err > maxErrDeg) continue;
            left.Add(pwm - (int)Math.Floor(kp * err));
        }
        return left.Count >= 3 ? Median(left) : null;
    }

    /// <summary>A left / right value as the page and the log say it: "right 12", "left 8" or "0".</summary>
    internal static string Side(int value) =>
        value > 0 ? "right " + value.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : value < 0 ? "left " + (-value).ToString(System.Globalization.CultureInfo.InvariantCulture)
        : "0";

    internal static int Median(IReadOnlyList<int> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (int)Math.Round((sorted[mid - 1] + sorted[mid]) / 2.0, MidpointRounding.AwayFromZero);
    }

    internal static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    /// <summary>Least-squares slope of y over x (0 with fewer than two different x).</summary>
    internal static double Slope(IReadOnlyList<(double X, double Y)> points)
    {
        int n = points.Count;
        if (n < 2) return 0;
        double mx = 0, my = 0;
        foreach (var (x, y) in points) { mx += x; my += y; }
        mx /= n; my /= n;
        double sxx = 0, sxy = 0;
        foreach (var (x, y) in points) { sxx += (x - mx) * (x - mx); sxy += (x - mx) * (y - my); }
        return sxx < 1e-12 ? 0 : sxy / sxx;
    }

    /// <summary>
    /// The fastest stretch of <paramref name="windowSeconds"/> in a run (x seconds, y degrees
    /// moved), as a slope: the wheels' speed once they are up to it, whatever the run's start
    /// and end looked like. A run shorter than that: its whole slope.
    /// </summary>
    internal static double TopSpeed(IReadOnlyList<(double X, double Y)> run, double windowSeconds)
    {
        double top = 0;
        bool any = false;
        var window = new List<(double X, double Y)>();
        for (int i = 0; i < run.Count; i++)
        {
            window.Clear();
            for (int j = i; j < run.Count; j++)
            {
                window.Add(run[j]);
                if (run[j].X - run[i].X >= windowSeconds) break;
            }
            if (window.Count < 3 || window[^1].X - window[0].X < windowSeconds) continue;
            any = true;
            top = Math.Max(top, Slope(window));
        }
        return any ? top : Math.Max(0, Slope(run));
    }

    /// <summary>
    /// What a step of <paramref name="stepDeg"/> degrees looked like. <paramref name="samples"/> are
    /// seconds since the step and degrees moved toward the target (0 = where the wheels started).
    /// </summary>
    internal static StepResponse StepResponse(IReadOnlyList<(double T, double Moved)> samples, double stepDeg)
    {
        if (samples.Count == 0) return new StepResponse(0, 0, 0, stepDeg, false);
        double peak = samples.Max(s => s.Moved);
        int crossings = Crossings(samples, stepDeg);
        int tail = Math.Min(4, samples.Count);
        double final = samples.Skip(samples.Count - tail).Average(s => s.Moved);
        double settle = 0;
        for (int i = samples.Count - 1; i >= 0; i--)
        {
            if (Math.Abs(samples[i].Moved - final) > SettleBandDeg)
            {
                settle = i + 1 < samples.Count ? samples[i + 1].T : samples[i].T;
                break;
            }
        }
        return new StepResponse(Math.Max(0, peak - stepDeg), crossings, settle, stepDeg - final, peak >= 0.8 * stepDeg);
    }

    /// <summary>Times the wheels went from one side of the target to the other, <see cref="CrossBandDeg"/> clear of it.</summary>
    internal static int Crossings(IReadOnlyList<(double T, double Moved)> samples, double stepDeg)
    {
        int crossings = 0;
        bool above = false;
        foreach (var (_, moved) in samples)
        {
            if (!above && moved > stepDeg + CrossBandDeg) { above = true; crossings++; }
            else if (above && moved < stepDeg - CrossBandDeg) { above = false; crossings++; }
        }
        return crossings;
    }

    /// <summary>
    /// The Max Limit that gives the wanted wheel speed, from the levels measured (PWM, degrees per
    /// second; rising PWM): between the two levels either side of it, or, when the first level is
    /// already fast enough, on the line from the PWM that starts the wheels moving to that level.
    /// </summary>
    internal static int PwmForSpeed(IReadOnlyList<(int Pwm, double Speed)> levels, double wantedSpeed, int startsMovingPwm)
    {
        if (levels.Count == 0) return 255;
        var (p1, s1) = levels[^1];
        if (levels.Count == 1 || s1 < wantedSpeed)
        {
            if (s1 <= 0 || s1 < wantedSpeed) return p1;
            double p = startsMovingPwm + (p1 - startsMovingPwm) * wantedSpeed / s1;
            return (int)Math.Ceiling(Math.Min(p, p1));
        }
        var (p0, s0) = levels[^2];
        if (s1 - s0 < 1e-6) return p1;
        double between = p0 + (wantedSpeed - s0) / (s1 - s0) * (p1 - p0);
        return (int)Math.Ceiling(Math.Clamp(between, p0, p1));
    }

    /// <summary>
    /// The knee of the speed curve: the lowest PWM at which the wheels turn <paramref name="share"/>
    /// of the fastest speed measured (levels in rising PWM, the wheels still at
    /// <paramref name="startsMovingPwm"/>), on the line between the two points either side of it.
    /// Returns that PWM, the speed there and the fastest speed.
    /// </summary>
    internal static (int Pwm, double Speed, double Top) Knee(IReadOnlyList<(int Pwm, double Speed)> levels, double share, int startsMovingPwm)
    {
        if (levels.Count == 0) return (255, 0, 0);
        double top = 0;
        foreach (var (_, sp) in levels) top = Math.Max(top, sp);
        double target = share * top;
        double p0 = startsMovingPwm, s0 = 0;
        foreach (var (p1, s1) in levels)
        {
            if (p1 > p0 && s1 >= target)
            {
                double at = s1 - s0 < 1e-6 ? p1 : p0 + (target - s0) / (s1 - s0) * (p1 - p0);
                int pwm = (int)Math.Ceiling(Math.Clamp(at, p0, p1));
                return (pwm, SpeedAtPwm(levels, pwm, startsMovingPwm), top);
            }
            if (p1 > p0) { p0 = p1; s0 = s1; }
        }
        var (last, lastSpeed) = levels[^1];
        return (last, lastSpeed, top);
    }

    /// <summary>
    /// The wheel speed (degrees per second) at <paramref name="pwm"/>, from the levels measured
    /// (rising PWM) and the PWM that starts the wheels moving (speed 0 there): on the line between
    /// the two points either side of it; the last level's speed above the last level, 0 below the start.
    /// </summary>
    internal static double SpeedAtPwm(IReadOnlyList<(int Pwm, double Speed)> levels, int pwm, int startsMovingPwm)
    {
        double p0 = startsMovingPwm, s0 = 0;
        if (pwm <= p0) return 0;
        foreach (var (p1, s1) in levels)
        {
            if (p1 <= p0) { s0 = s1; continue; }
            if (pwm <= p1) return s0 + (s1 - s0) * (pwm - p0) / (p1 - p0);
            p0 = p1;
            s0 = s1;
        }
        return s0;
    }
}
