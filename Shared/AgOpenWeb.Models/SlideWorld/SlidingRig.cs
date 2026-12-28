// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.SlideSimulator;

/// <summary>
/// The tractor and its implement as they really move on the ground: the truth the later phases are tested against.
///
/// <para><b>The model.</b> Each body is a rigid body in the field's plane whose tyres (and, in work, openers) hold it
/// sideways with a force proportional to their slip angle (the angle between where a wheel points and where it goes:
/// cornering stiffness × slip), against the side forces on it: gravity's share across a sloping body (its weight ×
/// sin roll), the pull outward in a curve (mass × speed × yaw rate), a side pull of angled openers, a hidden pull of the
/// soil, and what the next body does to its hitch. No mass moment of inertia: the forces balance at every step
/// (quasi-static), and the tyres' relaxation length makes a change of slip take a metre or so to build up.</para>
///
/// <para><b>The tractor</b> is a single-track model with its front wheels steered: two unknowns, the rear axle's slip
/// and the yaw rate, from the side forces and their moments about the rear axle (a mounted implement's mass and
/// openers in their place on it, a trailed one's pull at the drawbar pin). On firm flat ground it turns as the wheels say
/// (the kinematic bicycle); on a side hill its rear axle crabs downhill; in loose ground (a lower grip) it turns less than
/// its wheels say (steering slip). Its wheels follow the angle asked late, no faster than the steering can, and only
/// as far as the steering reaches.</para>
///
/// <para><b>A trailed body</b> turns about its pin: one unknown, its yaw rate, from the moments about the pin. Its
/// pull on the body ahead (draft in work, rolling resistance, its weight up or down the grade, and its side load) is
/// passed forward; going down a grade with little draft its weight pushes the pin, and the tractor's rear is pushed
/// sideways by the push through an angled drawbar (the downhill push). A tow-between is two of them.</para>
///
/// <para>Each body's roll is the ground's under its own wheels: a wide implement on a terrace ridge rolls differently from
/// the tractor beside it. Lengths are horizontal; heights are the terrain's. One thread; nothing allocated per step.</para>
/// </summary>
public sealed class SlidingRig : IRig
{
    public const double G = 9.81;

    public TractorSpec Tractor { get; }
    public ImplementSpec Implement { get; }
    public ITerrain Terrain { get; }

    // tractor state: the rear axle's centre, heading (rad, 0 north, clockwise), wheel angle (deg), rear slip (rad, + its
    // travel right of its heading), yaw rate (rad/s, + turning right), speed (m/s)
    public double E { get; private set; }
    public double N { get; private set; }
    public double Heading { get; private set; }
    public double WheelDeg { get; private set; }
    public double RearSlip { get; private set; }
    public double YawRate { get; private set; }
    public double Speed { get; set; }
    /// <summary>The implement's openers are in the ground (draft, opener grip and side pull).</summary>
    public bool InWork { get; set; } = true;

    private readonly TrailedSpec[] _specs;           // tank first on a tow-between
    private readonly double[] _psi, _omega;          // each trailed body's heading and yaw rate
    private readonly double[] _sideFromNextE, _sideFromNextN; // force the next body puts on each body's rear hitch (world)
    private double _pinForceE, _pinForceN;           // the first trailed body's force on the tractor's pin (world)
    private double _sway;                            // a mounted implement's sideways sway, + right

    // the steering's dead time: the angles asked, one per step, in a ring
    private readonly double[] _delay;
    private int _delayAt;
    private double _wheelTarget;

    public double StepSeconds { get; }

    /// <summary>How much of the grip lost in loose ground the steered wheels lose of their turn as well.</summary>
    public const double FrontPlough = 0.5;

    /// <summary>The first trailed body's pull on the pin along its centre line, newtons (+ pulls, − pushes: lifted
    /// and going down a grade).</summary>
    public double DrawbarPull { get; private set; }

    public SlidingRig(TractorSpec tractor, ImplementSpec implement, ITerrain terrain, double stepSeconds = 0.002)
    {
        Tractor = tractor; Implement = implement; Terrain = terrain;
        StepSeconds = stepSeconds;
        _specs = implement.Linkage switch
        {
            Linkage.TowBetween => new[] { implement.Tank ?? throw new ArgumentException("A tow-between needs its tank"), implement.Tool },
            Linkage.Drawbar or Linkage.SemiMounted => new[] { implement.Tool },
            _ => Array.Empty<TrailedSpec>(),
        };
        _psi = new double[_specs.Length];
        _omega = new double[_specs.Length];
        _sideFromNextE = new double[_specs.Length];
        _sideFromNextN = new double[_specs.Length];
        _delay = new double[Math.Max(1, (int)Math.Round(tractor.Steering.DelayS / stepSeconds))];
    }

    public int TrailedBodies => _specs.Length;
    public double BodyHeading(int i) => _psi[i];
    public double BodyYawRate(int i) => _omega[i];

    /// <summary>Put the rig at (e, n), heading <paramref name="headingDeg"/>, everything straight behind, at rest.</summary>
    public void Place(double e, double n, double headingDeg, double speed)
    {
        E = e; N = n; Heading = headingDeg * Math.PI / 180;
        Speed = speed;
        WheelDeg = 0; RearSlip = 0; YawRate = 0; _sway = 0; _wheelTarget = 0;
        Array.Clear(_delay);
        for (int i = 0; i < _psi.Length; i++) { _psi[i] = Heading; _omega[i] = 0; _sideFromNextE[i] = _sideFromNextN[i] = 0; }
        _pinForceE = _pinForceN = 0;
    }

    private static (double E, double N) Fwd(double h) => (Math.Sin(h), Math.Cos(h));
    private static (double E, double N) Rgt(double h) => (Math.Cos(h), -Math.Sin(h));

    /// <summary>The point the trailed chain hangs from: the drawbar pin, or the lower links of a semi-mounted one.</summary>
    public double PinBehind => Implement.Linkage == Linkage.SemiMounted ? Tractor.ThreePointBehind : Tractor.DrawbarBehind;

    public (double E, double N) Pin
    {
        get { var f = Fwd(Heading); return (E - f.E * PinBehind, N - f.N * PinBehind); }
    }

    /// <summary>The tractor's roll (+ right side down) and pitch (+ nose up), degrees, from the ground under its wheels
    /// (the front axle pivots, so the rear wheels set the roll).</summary>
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

    /// <summary>A trailed body's roll and pitch, degrees, from the ground under its own wheels and its pin.</summary>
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

    /// <summary>The pin body <paramref name="i"/> turns about.</summary>
    public (double E, double N) BodyPin(int i)
    {
        if (i == 0) return Pin;
        var (pe, pn) = BodyPin(i - 1);
        var f = Fwd(_psi[i - 1]);
        double back = _specs[i - 1].ToRearHitch;
        return (pe - f.E * back, pn - f.N * back);
    }

    /// <summary>The centre of the implement's working line, and its heading (radians).</summary>
    public (double E, double N, double Heading) WorkingPoint
    {
        get
        {
            var f = Fwd(Heading); var r = Rgt(Heading);
            switch (Implement.Linkage)
            {
                case Linkage.RearMounted:
                {
                    double back = Tractor.ThreePointBehind + Implement.MountedReach;
                    return (E - f.E * back + r.E * _sway, N - f.N * back + r.N * _sway, Heading);
                }
                case Linkage.FrontMounted:
                {
                    double ahead = Tractor.Wheelbase + Tractor.FrontHitchAhead + Implement.MountedReach;
                    return (E + f.E * ahead + r.E * _sway, N + f.N * ahead + r.N * _sway, Heading);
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

    /// <summary>The tractor's antenna, east, north and up: on the body plane over the ground, its height up the tractor's
    /// own up axis (tilted with the roll and the pitch, as <see cref="GroundPoint"/> takes it back).</summary>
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

    /// <summary>The height of the tractor's body plane (through its wheels' contact points) at a point on it.</summary>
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

    /// <summary>The implement's antenna (null with none fitted), east, north, up, with the attitude it stands at.</summary>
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
                be = E + f.E * along + r.E * (a.Right + _sway);
                bn = N + f.N * along + r.N * (a.Right + _sway);
                (roll, pitch) = TractorAttitude;
            }
            double bz = Terrain.Height(be, bn);
            var (de, dn, du) = GroundPoint.FromAntenna(h, roll, pitch, a.Height);
            return (be - de, bn - dn, bz - du, roll, pitch, h);
        }
    }

    /// <summary>How much the tractor turns against what its wheels say (1 as they say, 0.8 a fifth less); NaN going
    /// straight or slow.</summary>
    public double SteeringSlip
    {
        get
        {
            double kin = Speed * Math.Tan(WheelDeg * Math.PI / 180) / Tractor.Wheelbase;
            return Math.Abs(kin) < 0.005 ? double.NaN : YawRate / kin;
        }
    }

    /// <summary>Body <paramref name="i"/>'s slip at its axle: its axle's travel against its heading, radians, + right.</summary>
    public double BodySlip(int i)
    {
        var (pe, pn) = BodyPin(i);
        var (ve, vn) = BodyPinVelocity(i);
        var f = Fwd(_psi[i]); var r = Rgt(_psi[i]);
        double u = ve * f.E + vn * f.N;
        double v = ve * r.E + vn * r.N - _specs[i].ToAxle * _omega[i];
        _ = pe; _ = pn;
        return Math.Abs(u) < 0.1 ? 0 : Math.Atan2(v, u);
    }

    private (double E, double N) RearVelocity
    {
        get
        {
            var f = Fwd(Heading); var r = Rgt(Heading);
            return (Speed * (f.E + r.E * RearSlip), Speed * (f.N + r.N * RearSlip));
        }
    }

    /// <summary>The velocity of the pin body <paramref name="i"/> turns about.</summary>
    public (double E, double N) BodyPinVelocity(int i)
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

    /// <summary>Advance one step with the steering asked at <paramref name="commandDeg"/>.</summary>
    public void Step(double commandDeg)
    {
        double h = StepSeconds;
        double u = Speed;

        // the steering: dead time, then lag and rate limit, as far as it reaches
        _delay[_delayAt] = Math.Clamp(commandDeg, -Tractor.MaxSteerDeg, Tractor.MaxSteerDeg);
        _delayAt = (_delayAt + 1) % _delay.Length;
        _wheelTarget = _delay[_delayAt] * Tractor.Steering.Reach;
        double want = WheelDeg + (_wheelTarget - WheelDeg) * Math.Min(1, h / Math.Max(1e-6, Tractor.Steering.LagS));
        double maxStep = Tractor.Steering.RateDegS * h;
        WheelDeg += Math.Clamp(want - WheelDeg, -maxStep, maxStep);

        StepTractor(h, u);
        StepTrailed(h);
    }

    private void StepTractor(double h, double u)
    {
        var t = Tractor;
        var f = Fwd(Heading); var r = Rgt(Heading);
        var (roll, _) = TractorAttitude;
        double sinRoll = Math.Sin(roll * Math.PI / 180);
        double tanD = Math.Tan(WheelDeg * Math.PI / 180);
        double L = t.Wheelbase;

        if (u < 0.3)
        {
            // walking pace and below: no slip worth the name, the kinematic bicycle
            RearSlip = 0;
            YawRate = u * tanD / L;
        }
        else
        {
            var soilR = Terrain.SoilAt(E, N);
            var soilF = Terrain.SoilAt(E + f.E * L, N + f.N * L);

            // the loads on the axles, the mounted implement and the trailed one's tongue weight included
            double mT = t.Mass, xCg = t.CgAhead;
            double mM = 0, xM = 0, cM = 0, bM = 0;
            if (Implement.Linkage == Linkage.RearMounted)
            {
                mM = Implement.MountedMass; xM = -(t.ThreePointBehind + Implement.MountedReach);
            }
            else if (Implement.Linkage == Linkage.FrontMounted)
            {
                mM = Implement.MountedMass; xM = L + t.FrontHitchAhead + Implement.MountedReach;
            }
            if (mM > 0 && InWork)
            {
                cM = Implement.MountedOpenerStiffness * soilR.Grip;
                bM = Implement.MountedOpenerSidePull;
            }
            double xPin = -PinBehind;
            double tongue = _specs.Length > 0 ? (1 - _specs[0].WheelShare) * _specs[0].Mass * G : 0;
            double wT = mT * G, wM = mM * G;
            double total = wT + wM + tongue;
            double front = (wT * xCg + wM * xM + tongue * xPin) / L;
            front = Math.Clamp(front, 0.1 * total, 0.9 * total);
            double rear = total - front;
            double cF = t.FrontCornering * front * soilF.Grip;
            // in loose ground the steered tyres also plough sideways through it: the tractor turns by less of its
            // wheel angle whatever the speed (a grip of 0.6 takes a fifth off), the plan's steering slip
            tanD *= 1 - FrontPlough * (1 - soilF.Grip);
            double cR = t.RearCornering * rear * soilR.Grip;

            // the side forces and their moments about the rear axle (+ right, x + ahead)
            double biasT = soilR.BiasEast * r.E + soilR.BiasNorth * r.N;
            double fT = mT * G * (sinRoll + biasT);
            double fM = mM * G * (sinRoll + biasT) + bM;
            double fPin = _pinForceE * r.E + _pinForceN * r.N;
            double fExt = fT + fM + fPin;
            double mExt = fT * xCg + fM * xM + fPin * xPin;

            // unknowns y (rear slip) and w (yaw rate): side forces balance, moments balance
            double a11 = -(cR + cF + cM);
            double a12 = -(cF * L / u + cM * xM / u + (mT + mM) * u);
            double b1 = -cF * tanD - fExt;
            double a21 = -(cF * L + cM * xM);
            double a22 = -(cF * L * L / u + cM * xM * xM / u + mT * u * xCg + mM * u * xM);
            double b2 = -cF * L * tanD - mExt;
            double det = a11 * a22 - a12 * a21;
            double y = (b1 * a22 - a12 * b2) / det;
            double w = (a11 * b2 - b1 * a21) / det;

            double k = Math.Min(1, u * h / t.RelaxationLength);
            RearSlip += (y - RearSlip) * k;
            YawRate += (w - YawRate) * k;

            // a mounted implement sways within its play, towards the side force on it
            if (Implement.SwayPlay > 0 && mM > 0)
            {
                double target = Implement.SwayPlay * Math.Tanh(fM / Math.Max(1, 0.05 * wM));
                _sway += (target - _sway) * Math.Min(1, h / 0.5);
            }
        }

        var (ve, vn) = RearVelocity;
        E += ve * h;
        N += vn * h;
        Heading += YawRate * h;
        Heading = (Heading % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
    }

    private void StepTrailed(double h)
    {
        // from the last body forward: each one's pull on the body ahead is the next one's input this step
        for (int i = _specs.Length - 1; i >= 0; i--)
        {
            var s = _specs[i];
            var (pe, pn) = BodyPin(i);
            var (vpe, vpn) = BodyPinVelocity(i);
            var f = Fwd(_psi[i]); var r = Rgt(_psi[i]);
            double u = vpe * f.E + vpn * f.N;
            double v = vpe * r.E + vpn * r.N;
            var (roll, pitch) = BodyAttitude(i);
            double ae = pe - f.E * s.ToAxle, an = pn - f.N * s.ToAxle;
            var soil = Terrain.SoilAt(ae, an);
            double weight = s.Mass * G;
            double wheelLoad = weight * s.WheelShare;
            bool inWork = InWork && s.OpenerStiffness + Math.Abs(s.OpenerSidePull) + s.Draft > 0;
            double cT = s.Cornering * wheelLoad * soil.Grip;
            double cO = inWork ? s.OpenerStiffness * soil.Grip : 0;
            double sidePull = inWork ? s.OpenerSidePull : 0;
            double b = s.ToAxle, o = s.ToOpeners, c = s.ToCg, hr = s.ToRearHitch;
            double fExt = weight * (Math.Sin(roll * Math.PI / 180) + soil.BiasEast * r.E + soil.BiasNorth * r.N);
            double sideE = _sideFromNextE[i], sideN = _sideFromNextN[i];
            double rSide = sideE * r.E + sideN * r.N;
            double rAlong = sideE * f.E + sideN * f.N;

            // the yaw rate that balances the moments about the pin; the body turns towards it over a tyre's
            // relaxation length, and the pin carries the side load of that balance (from the balance itself, not
            // from a stiff tyre force on a lagging slip, which would kick the tractor at every step)
            double target, pLat;
            if (u < 0.3)
            {
                target = u > 0.01 ? v / b : 0;
                pLat = 0;
            }
            else
            {
                double stiff = (b * b * cT + o * o * cO) / u;
                double den = Math.Max(stiff - c * s.Mass * u, 0.25 * stiff);
                target = ((b * cT + o * cO) * v / u - c * fExt - o * sidePull - hr * rSide) / den;
                double alphaB = (v - b * target) / u, alphaO = (v - o * target) / u;
                pLat = cT * alphaB + cO * alphaO - fExt + s.Mass * u * target - sidePull - rSide;
            }
            _omega[i] = u < 0.3 ? target : _omega[i] + (target - _omega[i]) * Math.Min(1, u * h / 0.8);

            // the force on the pin: that side load, and the pull from draft, rolling and the grade
            double tension = (inWork ? s.Draft : 0) + s.RollingResistance * wheelLoad
                + weight * Math.Sin(pitch * Math.PI / 180) - rAlong;
            double onAheadE = -(tension * f.E + pLat * r.E);
            double onAheadN = -(tension * f.N + pLat * r.N);
            if (i == 0) { _pinForceE = onAheadE; _pinForceN = onAheadN; DrawbarPull = tension; }
            else { _sideFromNextE[i - 1] = onAheadE; _sideFromNextN[i - 1] = onAheadN; }
        }

        // turn each body, held to its largest angle to the one ahead
        for (int i = 0; i < _specs.Length; i++)
        {
            _psi[i] += _omega[i] * h;
            double ahead = i == 0 ? Heading : _psi[i - 1];
            double max = _specs[i].MaxAngleDeg * Math.PI / 180;
            double rel = GuidePath.Wrap(_psi[i] - ahead);
            if (Math.Abs(rel) > max) _psi[i] = ahead + Math.Sign(rel) * max;
            _psi[i] = (_psi[i] % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
        }
    }
}
