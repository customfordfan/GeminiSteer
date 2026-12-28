// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>How the implement rides on the tractor: the plan's linkages, as the chain model sees them.</summary>
public enum ChainKind : byte
{
    /// <summary>On the rear 3-point linkage, rigid: no joint.</summary>
    RearMounted,
    /// <summary>On the front linkage, rigid: no joint.</summary>
    FrontMounted,
    /// <summary>Trailed from a pin (the drawbar, or the lower links of a semi-mounted one): one joint.</summary>
    Trailed,
    /// <summary>A tank trailed from the drawbar and the tool trailed from the tank: two joints.</summary>
    TowBetween,
}

/// <summary>An antenna on a body: <paramref name="Behind"/> its pin (a mounted implement's: behind the tractor's rear
/// axle, negative ahead of it), <paramref name="Right"/> of the centre line, <paramref name="Height"/> over the ground.
/// Metres.</summary>
public readonly record struct AntennaPlace(double Behind, double Right, double Height);

/// <summary>The tractor and its implement as the chain model needs them, from the vehicle and tool profiles. Metres,
/// lengths along the bodies' centre lines.</summary>
public sealed record ChainGeometry
{
    public double Wheelbase { get; init; } = 3.0;
    /// <summary>The tractor's antenna ahead of the rear axle, right of the centre line, and its height.</summary>
    public double AntennaAhead { get; init; }
    public double AntennaRight { get; init; }
    public double AntennaHeight { get; init; }

    public ChainKind Kind { get; init; } = ChainKind.Trailed;
    /// <summary>The rear axle to the pin the first trailed body turns about (+ behind).</summary>
    public double PinBehind { get; init; } = 1.3;
    /// <summary>A mounted implement: the rear axle to its working centre, + ahead (a front one), − behind.</summary>
    public double MountedAlong { get; init; }
    /// <summary>A tow-between's tank: its pin to its axle and to its rear hitch.</summary>
    public double TankToAxle { get; init; }
    public double TankToRearHitch { get; init; }
    /// <summary>The tool's pin (a tow-between's: the tank's rear hitch) to its axle and to its working centre.</summary>
    public double ToolToAxle { get; init; } = 5.0;
    public double ToolToWork { get; init; } = 4.0;
    /// <summary>The receiver on the implement; null with none fitted.</summary>
    public AntennaPlace? ImplementAntenna { get; init; }

    /// <summary>The trailed bodies: 0 mounted, 1 trailed, 2 a tow-between (the tank first).</summary>
    public int Bodies => Kind switch { ChainKind.Trailed => 1, ChainKind.TowBetween => 2, _ => 0 };
}

/// <summary>
/// A body's slip (its axle's travel against its heading, radians, + right) from the ground and the motion: the plan's
/// β ≈ k_g sin γ_cross − k_c v² κ + k_p sin γ_grade sin γ_cross, with one term more, k_r ψ̇ / v, and the live bias added
/// by the estimator. The cross slope is the body's roll (+ right side down, so the ground falls right and the body slides
/// right), κ the tractor's curvature (+ turning right), the push term the body's weight pushing its pin going downhill
/// (pitch + nose up, so downhill is negative). The rate term is the body's own turn: its openers (or a tractor's front
/// axle) are not at its axle, so a body turning drags its axle sideways; it acts as a longer or shorter body (the model
/// solves for it, <see cref="ChainModel"/>). Found missing in the slide simulator's transients: with it the fit of the
/// slips on its courses falls from 0.3 to 0.2° rms and the push term, which stood in for it on the terrace, to nearly
/// nothing.
/// </summary>
/// <param name="Gravity">k_g: radians of slip per unit of sin(cross slope).</param>
/// <param name="Curve">k_c: radians of slip per m/s² of the pull in a curve (v² κ).</param>
/// <param name="Push">k_p: radians of slip per unit of sin(downhill grade) × sin(cross slope).</param>
/// <param name="Rate">k_r: metres; slip per unit of the body's yaw rate over its speed (1/m).</param>
/// <param name="Memory">How much of the ground's memory (phase 7, <see cref="SlipMemory"/>: the tractor's extra slip
/// where the body is) the body slides: 1 as much as the tractor's rear axle did there. Learned on the job
/// (<see cref="MemoryGainLearner"/>).</param>
/// <param name="PullGrade">k_d: radians of slip per unit of sin(downhill grade) times the sine of the angle the body behind
/// stands at to this one: it pulls the hitch at that angle and drags the axle ahead of it into the curve, going downhill
/// less (or it pushes), uphill more (<see cref="UphillShare"/>). What it pulls on the level is in the curve's own
/// term.</param>
public readonly record struct ChainSlipCoefficients(double Gravity, double Curve, double Push, double Rate = 0, double Memory = 1,
    double PullGrade = 0)
{
    /// <summary>A trailed implement on typical tyres with its openers in the ground. Simulator-only values: a least
    /// squares fit of the slide simulator's drawbar planter, semi-mounted drill and tow-between seeder's tool on 5 and 8°
    /// side hills, a terrace curve, an S-curve and sand at 5 to 12 mph (EstimatorGateTests.FitSlip); learned on the job
    /// in phase 7.</summary>
    public static readonly ChainSlipCoefficients Implement = new(0.17, 0.005, 0, -0.4);

    /// <summary>A tow-between's tank, pushed sideways at its rear hitch by the tool. Simulator-only values (the same
    /// fit, the air seeder's tank).</summary>
    public static readonly ChainSlipCoefficients Tank = new(0.26, 0.016, 0.09, 0.85);

    /// <summary>The tractor's rear axle (its crab on a side hill, and the front axle's pull in a turn). Simulator-only
    /// values (the same fit, the row-crop tractor with each implement).</summary>
    public static readonly ChainSlipCoefficients Tractor = new(0.14, 0.015, 0, 0.6);

    /// <summary>How much of <see cref="PullGrade"/> counts uphill. Simulator-only value: with all of it the tow-between at
    /// 12 mph was 1 cm further off its line up a 14 % curve, with none its worst moments there gained nothing.</summary>
    public const double UphillShare = 0.4;

    /// <summary>The slip a grade gives by the pull of the body behind, <paramref name="joint"/> the angle from its heading to this
    /// body's (radians), on ground pitched <paramref name="pitchDeg"/> (degrees, + nose up).</summary>
    public double PullSlip(double joint, double pitchDeg)
    {
        if (PullGrade == 0) return 0;
        double down = double.IsFinite(pitchDeg) ? -Math.Sin(pitchDeg * Math.PI / 180) : 0;
        if (down < 0) down *= UphillShare;
        return PullGrade * down * Math.Sin(joint);
    }

    /// <summary>None: the live bias alone.</summary>
    public static readonly ChainSlipCoefficients None = new(0, 0, 0);

    /// <summary>The slip the ground and the curve give, radians (the rate term apart).</summary>
    public double Slip(double rollDeg, double pitchDeg, double speed, double curvature)
    {
        double cross = double.IsFinite(rollDeg) ? Math.Sin(rollDeg * Math.PI / 180) : 0;
        double down = double.IsFinite(pitchDeg) ? -Math.Sin(pitchDeg * Math.PI / 180) : 0;
        double pull = double.IsFinite(speed) && double.IsFinite(curvature) ? speed * speed * curvature : 0;
        return Gravity * cross - Curve * pull + Push * Math.Max(0, down) * cross;
    }
}

/// <summary>The slip physics of each body of the chain: the tractor's rear axle, a tow-between's tank, the implement.</summary>
public sealed record ChainSlips(ChainSlipCoefficients Tractor, ChainSlipCoefficients Tank, ChainSlipCoefficients Implement)
{
    /// <summary>The simulator-only values of <see cref="ChainSlipCoefficients"/>.</summary>
    public static readonly ChainSlips Default = new(ChainSlipCoefficients.Tractor, ChainSlipCoefficients.Tank, ChainSlipCoefficients.Implement);

    /// <summary>The values for a rig: <see cref="Default"/>, and for a tow-between how a grade changes the load's pull on the
    /// axles ahead of it (<see cref="ChainSlipCoefficients.PullGrade"/>). Simulator-only values: a least squares fit of the slide
    /// simulator's rigs held on circles of 25 to 60 m on grades of 0 to 14 % (tractor -0.43, tank -0.3), then the tractor's
    /// nearly whole and the tank's at two fifths: with it whole, a tow-between at 6 mph diving into a curve was 2 cm further
    /// off at its worst moments. One body behind the tractor pulls it far less (-0.17), and counted it steered no better: a
    /// drawbar planter in a curve down a 14 % grade gained 1 mm, and a drill coming onto a pass from the headland was up to
    /// 3 cm further off at its worst moments. A mounted implement pulls at no angle.</summary>
    public static ChainSlips For(ChainGeometry g) => g.Kind == ChainKind.TowBetween
        ? Default with { Tractor = Default.Tractor with { PullGrade = -0.40 }, Tank = Default.Tank with { PullGrade = -0.12 } }
        : Default;
}

/// <summary>
/// One state of the chain: the tractor's rear axle and heading, each trailed body's heading, the slips, and the inputs
/// that drive it. Angles in radians (headings 0 north, clockwise; slips + right), the wheel angle in degrees (+ right).
/// A value, copied freely: a prediction runs on its own copy.
/// </summary>
public struct ChainState
{
    public double E, N, Heading;
    /// <summary>The first trailed body's heading (a tow-between's tank) and the second's (its tool).</summary>
    public double Psi1, Psi2;
    /// <summary>The tractor's turn the wheels do not explain (1/m, + right): on a side hill the front axle crabs downhill
    /// more or less than the rear, so the wheels hold a straight line turned a little uphill; a live bias, learned from
    /// the yaw rate and the heading.</summary>
    public double CurveBias;
    /// <summary>The tractor's rear slip, a tow-between tank's and the implement's: physics plus these live biases.</summary>
    public double RearBias, TankBias, ImplementBias;
    /// <summary>Inputs: speed (m/s), the wheel angle (degrees), the steering slip η (1: the tractor turns as its wheels
    /// say), a yaw rate (rad/s) used instead of the wheels when no wheel angle is known.</summary>
    public double Speed, WheelDeg, Eta, YawRateIn;
    /// <summary>The ground: the tractor's roll and pitch, the implement's roll (degrees).</summary>
    public double TractorRoll, Pitch, ImplementRoll;
    /// <summary>The ground's memory under the tractor's rear axle, a tow-between's tank and the implement (phase 7,
    /// <see cref="SlipMemory"/>): how much more than physics the tractor slid there (radians, + right of the body; 0
    /// where it is not known). Ground the tractor found soft is ground the implement comes to.</summary>
    public double TractorMemory, TankMemory, ImplementMemory;
    /// <summary>A tow-between tank's roll against the mean of the tractor's and the implement's, degrees (0: the mean, as
    /// the estimator has it). The map preview (phase 6) sets it where the tank's own ground ahead is known: with the
    /// tractor coming onto another slope, the tank is still on the old one.</summary>
    public double TankRollShift;
}

/// <summary>
/// The kinematic tractor-and-implement chain with slip angles (Cariou et al. 2010), the plan's model:
/// θ̇ = v (η tan δ / L + κ_b), and for each trailed body ψ̇ = (w − u tan β) / b, where u and w are its pin's velocity along and
/// across its heading and b its pin-to-axle length (so its axle travels at β to its heading). A mounted implement moves
/// with the tractor. Pure; nothing allocated.
/// </summary>
public static class ChainModel
{
    /// <summary>The most the ground's memory moves a body's slip, radians (3°): the trust gate's bound (phase 7). What
    /// is learned can shift the model this far and no further.</summary>
    public const double MaxMemorySlip = 0.052;

    /// <summary>A body's slip from the ground's memory: its gain times the memory, held to <see cref="MaxMemorySlip"/>.</summary>
    public static double MemorySlip(double gain, double memory) => Math.Clamp(gain * memory, -MaxMemorySlip, MaxMemorySlip);

    /// <summary>Under this speed nothing slips: the kinematic bicycle (the slide simulator's walking pace).</summary>
    public const double SlipSpeed = 0.3;

    /// <summary>The longest step taken at once inside <see cref="Step"/>, seconds.</summary>
    public const double MaxStep = 0.02;

    private static (double E, double N) Fwd(double h) => (Math.Sin(h), Math.Cos(h));
    private static (double E, double N) Rgt(double h) => (Math.Cos(h), -Math.Sin(h));

    /// <summary>The tractor's yaw rate: from its wheels and η, or the yaw rate given when no wheel angle is known.</summary>
    public static double YawRate(in ChainState s, ChainGeometry g)
    {
        if (double.IsFinite(s.WheelDeg))
            return s.Speed * (s.Eta * Math.Tan(s.WheelDeg * Math.PI / 180) / g.Wheelbase + s.CurveBias);
        return double.IsFinite(s.YawRateIn) ? s.YawRateIn : 0;
    }

    /// <summary>The tractor's curvature, + turning right (1/m).</summary>
    public static double Curvature(in ChainState s, ChainGeometry g) =>
        Math.Abs(s.Speed) < 0.1 ? 0 : YawRate(s, g) / s.Speed;

    public static double RearSlip(in ChainState s, ChainGeometry g, ChainSlipCoefficients k)
    {
        if (Math.Abs(s.Speed) < SlipSpeed) return 0;
        double kappa = Curvature(s, g);
        return k.Slip(s.TractorRoll, s.Pitch, s.Speed, kappa) + k.Rate * kappa + (g.Bodies > 0 ? k.PullSlip(s.Heading - s.Psi1, s.Pitch) : 0)
            + MemorySlip(k.Memory, s.TractorMemory) + s.RearBias;
    }

    public static double ImplementSlip(in ChainState s, ChainGeometry g, ChainSlipCoefficients k) =>
        Math.Abs(s.Speed) < SlipSpeed ? 0
        : k.Slip(s.ImplementRoll, s.Pitch, s.Speed, Curvature(s, g)) + MemorySlip(k.Memory, s.ImplementMemory) + s.ImplementBias;

    /// <summary>A tow-between tank's slip (it rides on the ground between the tractor's and the implement's: their mean
    /// roll).</summary>
    public static double TankSlip(in ChainState s, ChainGeometry g, ChainSlipCoefficients k) =>
        Math.Abs(s.Speed) < SlipSpeed ? 0
        : k.Slip(0.5 * (s.TractorRoll + s.ImplementRoll) + s.TankRollShift, s.Pitch, s.Speed, Curvature(s, g))
          + k.PullSlip(s.Psi1 - s.Psi2, s.Pitch) + MemorySlip(k.Memory, s.TankMemory) + s.TankBias;

    /// <summary>Move the chain on by <paramref name="dt"/> seconds with its inputs held, in steps of at most
    /// <see cref="MaxStep"/>.</summary>
    public static void Step(ref ChainState s, ChainGeometry g, ChainSlips k, double dt) => Step(ref s, g, k, dt, MaxStep);

    /// <summary>The same in steps of at most <paramref name="maxStep"/> seconds (the planner's rollouts take 0.05 s: the
    /// bodies' turn in a step, v·h/b, stays under a tenth).</summary>
    public static void Step(ref ChainState s, ChainGeometry g, ChainSlips k, double dt, double maxStep)
    {
        if (!(dt > 0)) return;
        int n = Math.Max(1, (int)Math.Ceiling(dt / Math.Max(1e-4, maxStep)));
        double h = dt / n;
        for (int i = 0; i < n; i++) StepOnce(ref s, g, k, h);
    }

    private static void StepOnce(ref ChainState s, ChainGeometry g, ChainSlips k, double h)
    {
        double v = s.Speed;
        double w = YawRate(s, g);
        double beta = RearSlip(s, g, k.Tractor);
        var f = Fwd(s.Heading); var r = Rgt(s.Heading);
        // the rear axle's velocity, as the simulator's: speed along the heading and speed × slip across it
        double ve = v * (f.E + r.E * beta), vn = v * (f.N + r.N * beta);

        int bodies = g.Bodies;
        if (bodies > 0)
        {
            // the pin's velocity: the axle's, and the turn swinging a point behind it sideways
            double pe = ve - r.E * g.PinBehind * w, pn = vn - r.N * g.PinBehind * w;
            double betaI = ImplementSlip(s, g, k.Implement);
            if (bodies == 1)
            {
                s.Psi1 += h * BodyRate(s.Psi1, pe, pn, g.ToolToAxle, betaI, k.Implement.Rate);
            }
            else
            {
                double betaTank = TankSlip(s, g, k.Tank);
                double w1 = BodyRate(s.Psi1, pe, pn, g.TankToAxle, betaTank, k.Tank.Rate);
                var r1 = Rgt(s.Psi1);
                double he = pe - r1.E * g.TankToRearHitch * w1, hn = pn - r1.N * g.TankToRearHitch * w1;
                double w2 = BodyRate(s.Psi2, he, hn, g.ToolToAxle, betaI, k.Implement.Rate);
                s.Psi1 += h * w1;
                s.Psi2 += h * w2;
            }
        }
        s.E += ve * h;
        s.N += vn * h;
        s.Heading += w * h;
    }

    /// <summary>A trailed body's yaw rate from its pin's velocity: its axle (b behind the pin) travels at β + k_r ψ̇ / u
    /// to its heading, β the slip without the rate term. With tan(β + x) ≈ tan β + x (1 + tan² β) that is
    /// ψ̇ = (w − u tan β) / (b + k_r (1 + tan² β)): the rate term as a longer or shorter body (never under a fifth of
    /// it).</summary>
    public static double BodyRate(double psi, double pinVe, double pinVn, double b, double beta, double rate)
    {
        if (!(b > 0.1)) return 0;
        var f = Fwd(psi); var r = Rgt(psi);
        double u = pinVe * f.E + pinVn * f.N;
        double lat = pinVe * r.E + pinVn * r.N;
        double tb = Math.Tan(beta);
        double length = Math.Abs(u) < SlipSpeed ? b : Math.Max(0.2 * b, b + rate * (1 + tb * tb));
        return (lat - u * tb) / length;
    }

    /// <summary>The pin the first trailed body turns about.</summary>
    public static (double E, double N) Pin(in ChainState s, ChainGeometry g)
    {
        var f = Fwd(s.Heading);
        return (s.E - f.E * g.PinBehind, s.N - f.N * g.PinBehind);
    }

    /// <summary>The pin the tool turns about (a tow-between's: the tank's rear hitch) and the tool's heading.</summary>
    public static (double E, double N, double Heading) ToolPin(in ChainState s, ChainGeometry g)
    {
        var (pe, pn) = Pin(s, g);
        if (g.Kind != ChainKind.TowBetween) return (pe, pn, g.Kind == ChainKind.Trailed ? s.Psi1 : s.Heading);
        var f1 = Fwd(s.Psi1);
        return (pe - f1.E * g.TankToRearHitch, pn - f1.N * g.TankToRearHitch, s.Psi2);
    }

    /// <summary>The working line's centre and its heading.</summary>
    public static (double E, double N, double Heading) WorkingPoint(in ChainState s, ChainGeometry g)
    {
        if (g.Bodies == 0)
        {
            var f = Fwd(s.Heading);
            return (s.E + f.E * g.MountedAlong, s.N + f.N * g.MountedAlong, s.Heading);
        }
        var (te, tn, th) = ToolPin(s, g);
        var ft = Fwd(th);
        return (te - ft.E * g.ToolToWork, tn - ft.N * g.ToolToWork, th);
    }

    /// <summary>The tractor's antenna's place on the ground (the point under it on the body plane).</summary>
    public static (double E, double N) TractorAntennaGround(in ChainState s, ChainGeometry g)
    {
        var f = Fwd(s.Heading); var r = Rgt(s.Heading);
        return (s.E + f.E * g.AntennaAhead + r.E * g.AntennaRight, s.N + f.N * g.AntennaAhead + r.N * g.AntennaRight);
    }

    /// <summary>The implement antenna's place on the ground, and the heading of the body it is on (NaN with none).</summary>
    public static (double E, double N, double Heading) ImplementAntennaGround(in ChainState s, ChainGeometry g)
    {
        if (g.ImplementAntenna is not { } a) return (double.NaN, double.NaN, double.NaN);
        if (g.Bodies == 0)
        {
            var f = Fwd(s.Heading); var r = Rgt(s.Heading);
            return (s.E - f.E * a.Behind + r.E * a.Right, s.N - f.N * a.Behind + r.N * a.Right, s.Heading);
        }
        var (te, tn, th) = ToolPin(s, g);
        var ft = Fwd(th); var rt = Rgt(th);
        return (te - ft.E * a.Behind + rt.E * a.Right, tn - ft.N * a.Behind + rt.N * a.Right, th);
    }

    /// <summary>An angle brought into (−π, π].</summary>
    public static double Wrap(double a)
    {
        a %= 2 * Math.PI;
        if (a > Math.PI) a -= 2 * Math.PI;
        else if (a <= -Math.PI) a += 2 * Math.PI;
        return a;
    }
}
