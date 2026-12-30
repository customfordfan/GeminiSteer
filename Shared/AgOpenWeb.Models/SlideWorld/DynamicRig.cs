// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.SlideSimulator;

/// <summary>
/// What the second world (<see cref="DynamicRig"/>) has that the first does not, and how far its machine is from the one
/// the planner was set up for. Every value is an estimate for a test world, simulator-only.
/// </summary>
/// <param name="Friction">The tyres' peak side force, a share of the load on them (farm tyres on soil, 0.6 to 0.8).</param>
/// <param name="Shape">The tyre curve's shape (the magic formula's C): 1.3 a side force that saturates and holds.</param>
/// <param name="LoadSensitivity">A tyre's cornering stiffness grows with its load to this power (1 linear): a heavier
/// wheel grips less per newton of load, so load moved across an axle on a slope or in a turn takes grip off the axle.</param>
/// <param name="CgHeight">The tractor's centre of mass over the ground, metres: the load moved across and along.</param>
/// <param name="DrawbarHeight">The drawbar pin over the ground, metres: the pull's load taken off the front axle.</param>
/// <param name="YawRadius">The tractor's radius of gyration about its centre of mass, a share of the wheelbase.</param>
/// <param name="BodyYawRadius">A trailed body's radius of gyration about its centre of mass, a share of its pin to axle.</param>
/// <param name="HitchPlay">The drawbar pin's free play across, metres each side (a worn pin and clevis).</param>
/// <param name="HitchStiffness">The hitch's stiffness across once the play is taken up, newtons a metre.</param>
/// <param name="OpenerGripAngleDeg">An opener's side force saturates past this slip, degrees.</param>
/// <param name="Ruts">Old wheel tracks the implement's wheels drop into: null none.</param>
/// <param name="GripWander">The soil's grip wanders over the field by this share either way (0 none), from <paramref name="Seed"/>.</param>
/// <param name="Seed">One seed, one field's soil.</param>
/// <param name="SteerBacklashDeg">Free play in the steering linkage, degrees: the wheels stay put until the actuator
/// takes it up.</param>
public sealed record DynamicWorld(double Friction = 0.7, double Shape = 1.3, double LoadSensitivity = 0.85,
    double CgHeight = 1.15, double DrawbarHeight = 0.5, double YawRadius = 0.42, double BodyYawRadius = 0.35,
    double HitchPlay = 0.01, double HitchStiffness = 5e6, double OpenerGripAngleDeg = 6, RutField? Ruts = null,
    double GripWander = 0.15, int Seed = 11, double SteerBacklashDeg = 0.15)
{
    /// <summary>The defaults: a worn but sound machine on ordinary soil.</summary>
    public static readonly DynamicWorld Default = new();
}

/// <summary>
/// Old wheel tracks laid along a path: lines <paramref name="Spacing"/> apart across it, the first <paramref name="Offset"/>
/// right of it. A wheel within a rut's <paramref name="HalfWidth"/> is pulled to its middle, at most
/// <paramref name="Pull"/> of the wheel's load. <paramref name="Path"/> null: the course's own (the slide simulator's <c>Sim.On</c>).
/// </summary>
public sealed record RutField(double Spacing = 1.52, double Offset = 0.3, double HalfWidth = 0.12, double Pull = 0.04,
    GuidePath? Path = null)
{
    /// <summary>The side force on a wheel at (e, n), a share of its load, + towards the path's right.</summary>
    public double PullAt(double e, double n)
    {
        if (Path is null) return 0;
        var p = Path.Project(e, n);
        double d = p.Lateral - Offset;
        d -= Math.Round(d / Spacing) * Spacing;
        double x = d / HalfWidth;
        // a rut's walls: pulled to its middle, strongest at its edge, little outside it
        return -Pull * 1.6487 * x * Math.Exp(-0.5 * x * x);
    }
}

/// <summary>
/// The second simulated world (phase 5b): written apart from the planner's equations, from rigid-body dynamics, so the
/// planner is graded on a machine that is not its own model.
///
/// <para><b>The tractor</b> has its mass and its yaw inertia (the mounted implement's added): its lateral velocity and
/// yaw rate are states, driven by the axles' side forces, gravity across the slope, the soil's hidden pull, and a
/// mounted implement's openers. Each axle's side force is the magic formula on its slip angle, per wheel, with
/// the wheel's own load: the load moves across the axle with the slope and the turn, and along the tractor with the
/// grade, and a tyre's stiffness grows less than its load, so a loaded axle grips less per newton. The slip
/// angles build up over the tyres' relaxation length. The steering has dead time, lag, a rate limit and backlash.</para>
///
/// <para><b>A trailed body</b> follows the tractor's hitch one-way without pushing or steering the tractor. It has its
/// mass and yaw inertia about its pin, which rides the hitch with free play across (a spring past it, falling back to
/// rigid-pin/kinematic motion at sharp hitch angles or low axial speed so the spring never blows up or freezes): its yaw
/// rate and the pin's place in the play are states, the hitch's acceleration acts on it, and its wheels and openers
/// saturate as the tractor's do. Its wheels drop into old ruts when there are any. <see cref="DrawbarPull"/> is still
/// reported for telemetry, and a tow-between tool's pull is passed forward to its tank.</para>
///
/// <para>Nothing here was fitted to the planner, nor the planner to it. Geometry (lengths, antennas) is the specs'; how
/// the machine slides is not the planner's. One thread; nothing allocated per step.</para>
/// </summary>
public sealed class DynamicRig : IRig
{
    public const double G = 9.81;

    public TractorSpec Tractor { get; }
    public ImplementSpec Implement { get; }
    public ITerrain Terrain { get; }
    public DynamicWorld World { get; }
    public double StepSeconds { get; }

    public double E { get; private set; }
    public double N { get; private set; }
    public double Heading { get; private set; }
    public double WheelDeg { get; private set; }
    public double RearSlip { get; private set; }
    public double YawRate { get; private set; }
    public double Speed { get; set; }
    public bool InWork { get; set; } = true;
    public double DrawbarPull { get; private set; }

    private double _vRear;                      // the rear axle's lateral velocity, + right
    private double _alphaF, _alphaR;            // the axles' slip angles as built up (relaxation)
    private double _actuator;                   // the steering actuator's angle (before the backlash)
    private readonly double[] _delay;
    private int _delayAt;

    private readonly TrailedSpec[] _specs;
    private readonly double[] _psi, _omega, _q, _qDot, _alphaB;
    private readonly double[] _hitchVE, _hitchVN;       // last hitch velocity, for its acceleration
    private readonly double[] _nextSideE, _nextSideN;   // force the next body puts on each body's rear hitch
    private bool _started;

    // the tractor and its mounted implement as one rigid body
    private readonly double _mass, _xCg, _iz;

    public DynamicRig(TractorSpec tractor, ImplementSpec implement, ITerrain terrain, DynamicWorld? world = null,
        double stepSeconds = 0.002)
    {
        Tractor = tractor; Implement = implement; Terrain = terrain;
        World = world ?? DynamicWorld.Default;
        StepSeconds = stepSeconds;
        _specs = implement.Linkage switch
        {
            Linkage.TowBetween => new[] { implement.Tank ?? throw new ArgumentException("A tow-between needs its tank"), implement.Tool },
            Linkage.Drawbar or Linkage.SemiMounted => new[] { implement.Tool },
            _ => Array.Empty<TrailedSpec>(),
        };
        int b = _specs.Length;
        _psi = new double[b]; _omega = new double[b]; _q = new double[b]; _qDot = new double[b]; _alphaB = new double[b];
        _hitchVE = new double[b]; _hitchVN = new double[b]; _nextSideE = new double[b]; _nextSideN = new double[b];
        _delay = new double[Math.Max(1, (int)Math.Round(tractor.Steering.DelayS / stepSeconds))];

        double mT = tractor.Mass, xT = tractor.CgAhead;
        double mM = 0, xM = 0;
        if (implement.Linkage == Linkage.RearMounted) { mM = implement.MountedMass; xM = MountedX; }
        else if (implement.Linkage == Linkage.FrontMounted) { mM = implement.MountedMass; xM = MountedX; }
        _mass = mT + mM;
        _xCg = (mT * xT + mM * xM) / _mass;
        double k = World.YawRadius * tractor.Wheelbase;
        _iz = mT * (k * k + (xT - _xCg) * (xT - _xCg)) + mM * (xM - _xCg) * (xM - _xCg);
    }

    private double MountedX => Implement.Linkage == Linkage.FrontMounted
        ? Tractor.Wheelbase + Tractor.FrontHitchAhead + Implement.MountedReach
        : -(Tractor.ThreePointBehind + Implement.MountedReach);

    public int TrailedBodies => _specs.Length;
    public double BodyHeading(int i) => _psi[i];
    public double PinBehind => Implement.Linkage == Linkage.SemiMounted ? Tractor.ThreePointBehind : Tractor.DrawbarBehind;

    private static (double E, double N) Fwd(double h) => (Math.Sin(h), Math.Cos(h));
    private static (double E, double N) Rgt(double h) => (Math.Cos(h), -Math.Sin(h));

    public void Place(double e, double n, double headingDeg, double speed)
    {
        E = e; N = n; Heading = headingDeg * Math.PI / 180; Speed = speed;
        WheelDeg = 0; _actuator = 0; RearSlip = 0; YawRate = 0; _vRear = 0; _alphaF = _alphaR = 0;
        Array.Clear(_delay);
        for (int i = 0; i < _psi.Length; i++)
        {
            _psi[i] = Heading; _omega[i] = 0; _q[i] = 0; _qDot[i] = 0; _alphaB[i] = 0; _nextSideE[i] = _nextSideN[i] = 0;
        }
        _started = false;
    }

    public (double E, double N) Pin
    {
        get { var f = Fwd(Heading); return (E - f.E * PinBehind, N - f.N * PinBehind); }
    }

    /// <summary>The hitch body <paramref name="i"/> hangs from (before the play).</summary>
    private (double E, double N) Hitch(int i)
    {
        if (i == 0) return Pin;
        var (pe, pn) = BodyPin(i - 1);
        var f = Fwd(_psi[i - 1]);
        double back = _specs[i - 1].ToRearHitch;
        return (pe - f.E * back, pn - f.N * back);
    }

    private double AheadHeading(int i) => i == 0 ? Heading : _psi[i - 1];

    /// <summary>The pin body <paramref name="i"/> turns about: its hitch, moved across by the play taken.</summary>
    public (double E, double N) BodyPin(int i)
    {
        var (he, hn) = Hitch(i);
        var r = Rgt(AheadHeading(i));
        return (he + r.E * _q[i], hn + r.N * _q[i]);
    }

    private (double E, double N) RearVelocity
    {
        get { var f = Fwd(Heading); var r = Rgt(Heading); return (f.E * Speed + r.E * _vRear, f.N * Speed + r.N * _vRear); }
    }

    private (double E, double N) HitchVelocity(int i)
    {
        if (i == 0)
        {
            var (ve, vn) = RearVelocity;
            var r = Rgt(Heading);
            return (ve - r.E * PinBehind * YawRate, vn - r.N * PinBehind * YawRate);
        }
        var (pe, pn) = BodyPinVelocity(i - 1);
        var rr = Rgt(_psi[i - 1]);
        double back = _specs[i - 1].ToRearHitch;
        return (pe - rr.E * back * _omega[i - 1], pn - rr.N * back * _omega[i - 1]);
    }

    public (double E, double N) BodyPinVelocity(int i)
    {
        var (he, hn) = HitchVelocity(i);
        var r = Rgt(AheadHeading(i));
        return (he + r.E * _qDot[i], hn + r.N * _qDot[i]);
    }

    public (double Roll, double Pitch) TractorAttitude
    {
        get
        {
            var f = Fwd(Heading); var r = Rgt(Heading);
            double half = Tractor.Track / 2;
            double zl = Terrain.Height(E - r.E * half, N - r.N * half);
            double zr = Terrain.Height(E + r.E * half, N + r.N * half);
            double zf = Terrain.Height(E + f.E * Tractor.Wheelbase, N + f.N * Tractor.Wheelbase);
            double roll = Math.Asin(Math.Clamp((zl - zr) / Tractor.Track, -1, 1)) * 180 / Math.PI;
            double pitch = Math.Atan2(zf - (zl + zr) / 2, Tractor.Wheelbase) * 180 / Math.PI;
            return (roll, pitch);
        }
    }

    public (double Roll, double Pitch) BodyAttitude(int i)
    {
        var (pe, pn) = BodyPin(i);
        var s = _specs[i];
        var f = Fwd(_psi[i]); var r = Rgt(_psi[i]);
        double ae = pe - f.E * s.ToAxle, an = pn - f.N * s.ToAxle;
        double half = s.WheelTrack / 2;
        double zl = Terrain.Height(ae - r.E * half, an - r.N * half);
        double zr = Terrain.Height(ae + r.E * half, an + r.N * half);
        double zp = Terrain.Height(pe, pn);
        double roll = Math.Asin(Math.Clamp((zl - zr) / s.WheelTrack, -1, 1)) * 180 / Math.PI;
        double pitch = Math.Atan2(zp - (zl + zr) / 2, s.ToAxle) * 180 / Math.PI;
        return (roll, pitch);
    }

    public double GroundUnderTractor(double ahead, double right)
    {
        var f = Fwd(Heading); var r = Rgt(Heading);
        double half = Tractor.Track / 2;
        double zl = Terrain.Height(E - r.E * half, N - r.N * half);
        double zr = Terrain.Height(E + r.E * half, N + r.N * half);
        double zf = Terrain.Height(E + f.E * Tractor.Wheelbase, N + f.N * Tractor.Wheelbase);
        double zc = (zl + zr) / 2;
        return zc + (zf - zc) * ahead / Tractor.Wheelbase + (zr - zl) * right / Tractor.Track;
    }

    public (double E, double N, double Up) TractorAntenna
    {
        get
        {
            var f = Fwd(Heading); var r = Rgt(Heading);
            double be = E + f.E * Tractor.AntennaAhead + r.E * Tractor.AntennaRight;
            double bn = N + f.N * Tractor.AntennaAhead + r.N * Tractor.AntennaRight;
            var (roll, pitch) = TractorAttitude;
            double bz = GroundUnderTractor(Tractor.AntennaAhead, Tractor.AntennaRight);
            var (de, dn, du) = GroundPoint.FromAntenna(Heading, roll, pitch, Tractor.AntennaHeight);
            return (be - de, bn - dn, bz - du);
        }
    }

    public (double E, double N, double Up, double Roll, double Pitch, double Heading)? ImplementAntenna
    {
        get
        {
            var a = Implement.Antenna;
            if (a is null) return null;
            double h, be, bn, roll, pitch;
            if (_specs.Length > 0)
            {
                int last = _specs.Length - 1;
                var (pe, pn) = BodyPin(last);
                h = _psi[last];
                var f = Fwd(h); var r = Rgt(h);
                be = pe - f.E * a.Behind + r.E * a.Right;
                bn = pn - f.N * a.Behind + r.N * a.Right;
                (roll, pitch) = BodyAttitude(last);
            }
            else
            {
                h = Heading;
                var f = Fwd(h); var r = Rgt(h);
                double along = Implement.Linkage == Linkage.FrontMounted
                    ? Tractor.Wheelbase + Tractor.FrontHitchAhead + a.Behind
                    : -(Tractor.ThreePointBehind + a.Behind);
                be = E + f.E * along + r.E * a.Right;
                bn = N + f.N * along + r.N * a.Right;
                (roll, pitch) = TractorAttitude;
            }
            double bz = Terrain.Height(be, bn);
            var (de, dn, du) = GroundPoint.FromAntenna(h, roll, pitch, a.Height);
            return (be - de, bn - dn, bz - du, roll, pitch, h);
        }
    }

    public (double E, double N, double Heading) WorkingPoint
    {
        get
        {
            var f = Fwd(Heading);
            switch (Implement.Linkage)
            {
                case Linkage.RearMounted:
                case Linkage.FrontMounted:
                {
                    double x = MountedX;
                    return (E + f.E * x, N + f.N * x, Heading);
                }
                default:
                {
                    int last = _specs.Length - 1;
                    var (pe, pn) = BodyPin(last);
                    var tf = Fwd(_psi[last]);
                    return (pe - tf.E * Implement.ToWork, pn - tf.N * Implement.ToWork, _psi[last]);
                }
            }
        }
    }

    public double SteeringSlip
    {
        get
        {
            double kin = Speed * Math.Tan(WheelDeg * Math.PI / 180) / Tractor.Wheelbase;
            return Math.Abs(kin) < 0.005 ? double.NaN : YawRate / kin;
        }
    }

    public double BodySlip(int i)
    {
        var (ve, vn) = BodyPinVelocity(i);
        var f = Fwd(_psi[i]); var r = Rgt(_psi[i]);
        double u = ve * f.E + vn * f.N;
        double v = ve * r.E + vn * r.N - _specs[i].ToAxle * _omega[i];
        return Math.Abs(u) < 0.1 ? 0 : Math.Atan2(v, u);
    }

    /// <summary>A tyre's side force, newtons, + right of its wheel, at slip angle <paramref name="alpha"/> (+ the wheel
    /// points right of where it goes) with <paramref name="load"/> newtons on it and cornering stiffness
    /// <paramref name="cornering"/> (a share of the nominal load per radian) at <paramref name="nominal"/>.</summary>
    private double Tyre(double alpha, double load, double nominal, double cornering, double grip)
    {
        if (!(load > 0)) return 0;
        double peak = World.Friction * grip * load;
        // stiffness grows with the load to the sensitivity's power, from the nominal wheel load
        double stiff = cornering * grip * nominal * Math.Pow(load / nominal, World.LoadSensitivity);
        double c = World.Shape;
        double bcd = stiff;
        double b = bcd / (c * peak);
        return peak * Math.Sin(c * Math.Atan(b * alpha));
    }

    public void Step(double commandDeg)
    {
        double h = StepSeconds;
        var t = Tractor;
        // the steering: dead time, lag, rate, then the linkage's backlash
        _delay[_delayAt] = Math.Clamp(commandDeg, -t.MaxSteerDeg, t.MaxSteerDeg);
        _delayAt = (_delayAt + 1) % _delay.Length;
        double target = _delay[_delayAt] * t.Steering.Reach;
        double want = _actuator + (target - _actuator) * Math.Min(1, h / Math.Max(1e-6, t.Steering.LagS));
        double maxStep = t.Steering.RateDegS * h;
        _actuator += Math.Clamp(want - _actuator, -maxStep, maxStep);
        double bl = World.SteerBacklashDeg / 2;
        if (_actuator - WheelDeg > bl) WheelDeg = _actuator - bl;
        else if (WheelDeg - _actuator > bl) WheelDeg = _actuator + bl;

        StepTractor(h);
        StepTrailed(h);
        _started = true;
    }

    private void StepTractor(double h)
    {
        var t = Tractor;
        double u = Speed;
        var f = Fwd(Heading); var r = Rgt(Heading);
        double L = t.Wheelbase;

        if (u < 0.3)
        {
            _vRear = 0; RearSlip = 0;
            YawRate = u * Math.Tan(WheelDeg * Math.PI / 180) / L;
            _alphaF = _alphaR = 0;
        }
        else
        {
            var (roll, pitch) = TractorAttitude;
            double sinRoll = Math.Sin(roll * Math.PI / 180), cosRoll = Math.Cos(roll * Math.PI / 180);
            var soilR = SoilAt(E, N);
            var soilF = SoilAt(E + f.E * L, N + f.N * L);

            // loads: static with the tongue weight and the grade between the axles, across each axle with the slope
            // and the turn (no dynamic drawbar pull or lateral pin reaction fed back into the tractor)
            double tongue = _specs.Length > 0 ? (1 - _specs[0].WheelShare) * _specs[0].Mass * G : 0;
            double xPin = -PinBehind;
            double w = _mass * G * cosRoll;
            // going downhill the tractor's weight leans on its front wheels and off its rear ones
            double front = (w * _xCg + tongue * xPin) / L
                - _mass * G * Math.Sin(pitch * Math.PI / 180) * World.CgHeight / L;
            double total = w + tongue;
            front = Math.Clamp(front, 0.08 * total, 0.92 * total);
            double rear = total - front;
            double ay = u * YawRate;
            double across = _mass * (G * sinRoll + ay) * World.CgHeight / t.Track; // load moved to the right wheels
            double shareF = front / total, shareR = rear / total;
            double nomF = Math.Max(1, (_mass * G * _xCg / L + tongue * xPin / L) / 2);
            double nomR = Math.Max(1, (_mass * G - 2 * nomF + tongue) / 2);

            // slip angles where the axles go (built up over the relaxation length)
            double delta = WheelDeg * Math.PI / 180;
            double vFront = _vRear + L * YawRate;
            double aF = delta - Math.Atan2(vFront, u);
            double aR = -Math.Atan2(_vRear, u);
            double k = Math.Min(1, u * h / t.RelaxationLength);
            _alphaF += (aF - _alphaF) * k;
            _alphaR += (aR - _alphaR) * k;

            double fF = Tyre(_alphaF, front / 2 - across * shareF / 2, nomF, t.FrontCornering, soilF.Grip)
                + Tyre(_alphaF, front / 2 + across * shareF / 2, nomF, t.FrontCornering, soilF.Grip);
            // loose ground: the steered wheels plough sideways and lose turn as well as grip
            fF *= 1 - SlidingRig.FrontPlough * (1 - soilF.Grip);
            double fR = Tyre(_alphaR, rear / 2 - across * shareR / 2, nomR, t.RearCornering, soilR.Grip)
                + Tyre(_alphaR, rear / 2 + across * shareR / 2, nomR, t.RearCornering, soilR.Grip);

            // the mounted implement's openers (saturating), at its place
            double fM = 0, xM = 0;
            if (Implement.MountedMass > 0 && InWork && Implement.Linkage is Linkage.RearMounted or Linkage.FrontMounted)
            {
                xM = MountedX;
                double vM = _vRear + xM * YawRate;
                double aM = -Math.Atan2(vM, u);
                double c = Implement.MountedOpenerStiffness * soilR.Grip;
                double most = c * World.OpenerGripAngleDeg * Math.PI / 180;
                fM = most > 0 ? most * Math.Tanh(c * aM / most) : 0;
                fM += Implement.MountedOpenerSidePull;
            }

            double bias = soilR.BiasEast * r.E + soilR.BiasNorth * r.N;
            double fGrav = _mass * G * (sinRoll + bias);

            double fy = fF * Math.Cos(delta) + fR + fM + fGrav;
            double mz = fF * Math.Cos(delta) * (L - _xCg) - fR * _xCg + fM * (xM - _xCg);

            // m (v̇_cg + u r) = Σ F, Iz ṙ = Σ M, with v_cg = v_rear + x_cg r
            double rDot = mz / _iz;
            double vCgDot = fy / _mass - u * YawRate;
            YawRate += rDot * h;
            _vRear += (vCgDot - _xCg * rDot) * h;
            RearSlip = Math.Atan2(_vRear, u);
        }

        var (ve, vn) = RearVelocity;
        E += ve * h; N += vn * h;
        Heading += YawRate * h;
        Heading = (Heading % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
    }

    private Soil SoilAt(double e, double n)
    {
        var s = Terrain.SoilAt(e, n);
        if (World.GripWander > 0)
        {
            double w = Math.Sin(0.031 * e + 0.017 * n + World.Seed) * 0.6 + Math.Sin(0.011 * e - 0.043 * n + 2 * World.Seed) * 0.4;
            s = s with { Grip = Math.Max(0.1, s.Grip * (1 + World.GripWander * w)) };
        }
        return s;
    }

    private void StepTrailed(double h)
    {
        for (int i = _specs.Length - 1; i >= 0; i--)
        {
            var s = _specs[i];
            var (pe, pn) = BodyPin(i);
            var (hve, hvn) = HitchVelocity(i);
            double ahe = _started ? (hve - _hitchVE[i]) / h : 0, ahn = _started ? (hvn - _hitchVN[i]) / h : 0;
            _hitchVE[i] = hve; _hitchVN[i] = hvn;

            var ra = Rgt(AheadHeading(i));
            var (vpe, vpn) = BodyPinVelocity(i);
            var f = Fwd(_psi[i]); var r = Rgt(_psi[i]);
            double u = vpe * f.E + vpn * f.N;
            double v = vpe * r.E + vpn * r.N;
            double cab = ra.E * r.E + ra.N * r.N;                  // the play's axis on this body's right
            double aHitchLat = ahe * r.E + ahn * r.N;

            var (roll, pitch) = BodyAttitude(i);
            double ae = pe - f.E * s.ToAxle, an = pn - f.N * s.ToAxle;
            var soil = SoilAt(ae, an);
            double weight = s.Mass * G;
            double wheelLoad = weight * s.WheelShare;
            bool inWork = InWork && s.OpenerStiffness + Math.Abs(s.OpenerSidePull) + s.Draft > 0;
            double b = s.ToAxle, o = s.ToOpeners, c = s.ToCg, hr = s.ToRearHitch;

            double fAxle = 0, fOpen = 0, fRut = 0;
            if (u > 0.3)
            {
                double aB = -Math.Atan2(v - b * _omega[i], u);
                _alphaB[i] += (aB - _alphaB[i]) * Math.Min(1, u * h / 0.8);
                double across = weight * Math.Sin(roll * Math.PI / 180) * 0.9 / s.WheelTrack; // its wheels' share of the load moved
                fAxle = Tyre(_alphaB[i], wheelLoad / 2 - across, wheelLoad / 2, s.Cornering, soil.Grip)
                    + Tyre(_alphaB[i], wheelLoad / 2 + across, wheelLoad / 2, s.Cornering, soil.Grip);
                if (inWork && s.OpenerStiffness > 0)
                {
                    double aO = -Math.Atan2(v - o * _omega[i], u);
                    double co = s.OpenerStiffness * soil.Grip;
                    double most = co * World.OpenerGripAngleDeg * Math.PI / 180;
                    fOpen = most * Math.Tanh(co * aO / most);
                }
                if (World.Ruts is { } ruts)
                {
                    double half = s.WheelTrack / 2;
                    fRut = (ruts.PullAt(ae - r.E * half, an - r.N * half) + ruts.PullAt(ae + r.E * half, an + r.N * half))
                        * wheelLoad / 2 * soil.Grip;
                }
            }
            double sidePull = inWork ? s.OpenerSidePull : 0;
            double fGrav = weight * (Math.Sin(roll * Math.PI / 180) + soil.BiasEast * r.E + soil.BiasNorth * r.N);
            double nextLat = _nextSideE[i] * r.E + _nextSideN[i] * r.N;
            double nextAlong = _nextSideE[i] * f.E + _nextSideN[i] * f.N;

            // moments about the pin (+ clockwise): forces right of the body behind the pin turn its nose left
            // (the pin's own turn and travel act through the hitch's acceleration, below)
            double mExt = -b * (fAxle + fRut) - o * (fOpen + sidePull) - c * fGrav - hr * nextLat;
            double sumF = fAxle + fRut + fOpen + sidePull + fGrav + nextLat;
            double kg = World.BodyYawRadius * s.ToAxle;
            double iCg = s.Mass * kg * kg;
            double iPin = iCg + s.Mass * c * c;

            // the hitch's play: a spring past it, damped, only while axial speed and cab are healthy.
            // At low axial speed (reversing, creeping, or angle near/past 90°) use kinematic yaw from pin velocity so
            // the implement swings smoothly back out instead of stalling or freezing play. At sharp angles (cab < 0.3,
            // > ~72.5°) fall back to rigid-pin dynamics so the play spring never amplifies like 1/cab or flips unstable.
            double fs;
            if (u <= 0.3)
            {
                double pinSpeedSq = vpe * vpe + vpn * vpn;
                _omega[i] = pinSpeedSq > 1e-4 ? v / b : 0;
                _q[i] = 0;
                _qDot[i] = 0;
                fs = 0;
            }
            else if (cab < 0.3)
            {
                _q[i] *= Math.Exp(-h / 0.05);
                _qDot[i] = 0;
                double omegaDot = (mExt + c * s.Mass * aHitchLat) / iPin;
                _omega[i] += omegaDot * h;
                fs = 0;
            }
            else
            {
                double excess = Math.Abs(_q[i]) > World.HitchPlay ? _q[i] - Math.Sign(_q[i]) * World.HitchPlay : 0;
                double mEff = s.Mass * iCg / iPin;
                double damp = 2 * 0.7 * Math.Sqrt(World.HitchStiffness * mEff);
                fs = -World.HitchStiffness * excess - (excess != 0 ? damp * _qDot[i] : 0.02 * damp * _qDot[i]);
                // a_pl (m − m²c²/I) = f_s·cab + ΣF + m c M / I; then ω̇, q̈
                double aPl = (fs * cab + sumF + s.Mass * c * mExt / iPin) / (s.Mass - s.Mass * s.Mass * c * c / iPin);
                double omegaDot = (mExt + c * s.Mass * aPl) / iPin;
                double qDdot = (aPl - aHitchLat) / cab;
                _omega[i] += omegaDot * h;
                _qDot[i] += qDdot * h;
                _q[i] += _qDot[i] * h;
                double maxQ = World.HitchPlay + 0.05;
                if (Math.Abs(_q[i]) > maxQ)
                {
                    _q[i] = Math.Sign(_q[i]) * maxQ;
                    _qDot[i] = 0;
                }
            }

            double tension = (inWork ? s.Draft : 0) + s.RollingResistance * wheelLoad
                + weight * Math.Sin(pitch * Math.PI / 180) - nextAlong;
            // DrawbarPull stays reported for telemetry; trailed bodies never push or steer the tractor.
            // Between trailed bodies (e.g., TBT tool on tank), keep passing the reaction forward.
            if (i == 0) DrawbarPull = tension;
            else { _nextSideE[i - 1] = -(tension * f.E) - fs * ra.E; _nextSideN[i - 1] = -(tension * f.N) - fs * ra.N; }
        }

        for (int i = 0; i < _specs.Length; i++)
        {
            _psi[i] += _omega[i] * StepSeconds;
            double ahead = AheadHeading(i);
            double max = _specs[i].MaxAngleDeg * Math.PI / 180;
            double rel = GuidePath.Wrap(_psi[i] - ahead);
            if (Math.Abs(rel) > max) { _psi[i] = ahead + Math.Sign(rel) * max; _omega[i] = 0; }
            _psi[i] = (_psi[i] % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
        }
    }
}
