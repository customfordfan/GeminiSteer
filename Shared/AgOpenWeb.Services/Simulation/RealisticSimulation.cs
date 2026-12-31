// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.SlideSimulator;

namespace AgOpenWeb.Services.Simulation;

/// <summary>
/// The app's simulator with realistic roll, pitch and side draft (phase 7b of the plan for steering a passive implement;
/// always on in the app, nothing to set: T, 26 Dec 2026). The tractor and its implement are phase 5b's second world
/// (<see cref="DynamicRig"/>: masses, tyres that saturate, load transfer, hitch play, openers that pull to one side), the
/// same physics the planner is tested on, on an ordinary field (<see cref="AverageField"/>: average side hills, small
/// bumps, soil that pulls a little here and there), so what is seen on the screen is what was tested.
///
/// <para>The machine is the one in the profiles: the vehicle's wheelbase, track, antenna, hitches, lock and wheel speed, the
/// tool's type, width and lengths. What the profiles do not say (masses, tyres, how hard the implement's openers hold and
/// pull) is an ordinary machine's, scaled by the implement's width: estimates, simulator-only.</para>
///
/// <para>The rig works on a plane put on the earth at the hundredth of a degree nearest where it started, and the ground's
/// seed is that place's (<see cref="AverageField.SeedAt"/>): the same field has the same ground every time it is driven.
/// Its physics run at 2 ms steps, whatever the step it is given (the simulator's 1/30 s, or the time-lapse's).</para>
///
/// <para>Thread: the simulator's (the host loop, which ticks it). Nothing allocated per step but the implement's sentence,
/// one string at 10 Hz of the simulated time.</para>
/// </summary>
public sealed class RealisticSimulation
{
    /// <summary>The physics' step, seconds: phase 5b's.</summary>
    public const double PhysicsStep = 0.002;
    /// <summary>The most physics steps one tick runs (a tick longer than 4 s, a host held up, is cut there).</summary>
    public const int MaxStepsPerTick = 2000;
    /// <summary>A plane further than this from where the tractor is (metres) is put down again where it is.</summary>
    public const double ReanchorM = 3000;
    /// <summary>The implement's receiver sends this often, simulated seconds (10 Hz, as the board).</summary>
    public const double ImplementPeriodS = 0.1;

    private readonly ConfigurationStore _config;
    private LocalPlane? _plane;
    private AverageField? _ground;
    private DynamicRig? _rig;
    private long _rigStamp;
    private bool _placed;
    private double _sinceImplementS;
    private double _owedS;                  // simulated time not yet stepped, seconds
    private readonly StringBuilder _sentence = new(128);

    public RealisticSimulation(ConfigurationStore config) => _config = config;

    /// <summary>The rig as it is now (null before the first step): for the tests that read the truth.</summary>
    public DynamicRig? Rig => _rig;
    public AverageField? Ground => _ground;
    public LocalPlane? Plane => _plane;

    /// <summary>The tractor's rear axle centre after the last step.</summary>
    public Wgs84 Pivot { get; private set; }
    /// <summary>The tractor's antenna after the last step: the fix sent.</summary>
    public Wgs84 Antenna { get; private set; }
    /// <summary>The antenna's height over the plane's datum, metres.</summary>
    public double AntennaUp { get; private set; }
    public double HeadingRadians { get; private set; }
    public double WheelDeg { get; private set; }
    /// <summary>The tractor's yaw rate after the last step, degrees a second, + turning right: what its IMU reads.</summary>
    public double YawRateDegS { get; private set; }
    /// <summary>The tractor's roll, degrees, + right side down (as <c>AntennaToPivotTransform</c> takes it).</summary>
    public double RollDeg { get; private set; }
    /// <summary>The tractor's pitch, degrees, + nose up.</summary>
    public double PitchDeg { get; private set; }

    /// <summary>The next step starts from the simulator's own place and heading (moved by hand, reset, turned round,
    /// or the box just ticked).</summary>
    public void Unplace() => _placed = false;

    /// <summary>
    /// <paramref name="dtSeconds"/> of driving from where the last step left the tractor (or from
    /// <paramref name="pivot"/> and <paramref name="headingRadians"/> when it is to be placed), the wheels asked to
    /// <paramref name="steerCommandDeg"/>, at <paramref name="speedMs"/> (negative in reverse). Returns the implement
    /// board's sentence when one is due (an implement with a receiver), else null; one due with
    /// <paramref name="maySend"/> false waits for the next step that may send.
    /// </summary>
    public string? Step(Wgs84 pivot, double headingRadians, double steerCommandDeg, double speedMs, double dtSeconds,
        bool maySend = true)
    {
        if (!double.IsFinite(speedMs)) speedMs = 0;
        if (!double.IsFinite(steerCommandDeg)) steerCommandDeg = 0;
        long stamp = MachineStamp();
        if (_rig == null || stamp != _rigStamp)
        {
            // another machine in the profiles: built again where the tractor is now
            if (_rig != null && _placed) { pivot = Pivot; headingRadians = HeadingRadians; }
            Anchor(pivot);
            _rig = new DynamicRig(Tractor(_config), Implement(_config), _ground!, DynamicWorld.Default with { Seed = _ground!.Seed });
            _rigStamp = stamp;
            _placed = false;
        }
        if (!_placed || Far(pivot))
        {
            Anchor(pivot);
            var p = _plane!.ConvertWgs84ToGeoCoord(pivot);
            double hdg = double.IsFinite(headingRadians) ? headingRadians : 0;
            _rig.Place(p.Easting, p.Northing, hdg * 180 / Math.PI, speedMs);
            _placed = true;
            _sinceImplementS = 0;
            _owedS = 0;
        }

        // whole physics steps, the rest of the time carried to the next tick (1/30 s is 16.7 steps)
        if (double.IsFinite(dtSeconds) && dtSeconds > 0) _owedS += dtSeconds;
        int steps = (int)Math.Min(MaxStepsPerTick, Math.Floor(_owedS / PhysicsStep + 1e-9));
        _owedS = steps == MaxStepsPerTick ? 0 : Math.Max(0, _owedS - steps * PhysicsStep);
        _rig.Speed = speedMs;
        _rig.InWork = speedMs > 0;
        for (int i = 0; i < steps; i++) _rig.Step(steerCommandDeg);

        Pivot = _plane!.ConvertGeoCoordToWgs84(new GeoCoord(_rig.N, _rig.E));
        var a = _rig.TractorAntenna;
        Antenna = _plane.ConvertGeoCoordToWgs84(new GeoCoord(a.N, a.E));
        AntennaUp = a.Up;
        HeadingRadians = _rig.Heading;
        WheelDeg = _rig.WheelDeg;
        YawRateDegS = _rig.YawRate * 180 / Math.PI;
        (RollDeg, PitchDeg) = _rig.TractorAttitude;

        if (steps == 0) return null;
        _sinceImplementS += steps * PhysicsStep;
        if (_sinceImplementS + 1e-9 < ImplementPeriodS || !maySend) return null;
        _sinceImplementS %= ImplementPeriodS;
        return ImplementSentence();
    }

    private bool Far(Wgs84 pivot)
    {
        if (_plane == null) return true;
        if (!_placed) return false;
        return Math.Abs(_rig!.E) > ReanchorM || Math.Abs(_rig.N) > ReanchorM;
    }

    /// <summary>The plane and the ground for where <paramref name="at"/> is: kept while it is the same place.</summary>
    private void Anchor(Wgs84 at)
    {
        double lat = Math.Round(at.Latitude, 2), lon = Math.Round(at.Longitude, 2);
        if (_plane != null && _plane.Origin.Latitude == lat && _plane.Origin.Longitude == lon) return;
        _plane = new LocalPlane(new Wgs84(lat, lon), new SharedFieldProperties());
        _ground = new AverageField(AverageField.SeedAt(lat, lon));
        if (_rig != null) _rig = new DynamicRig(_rig.Tractor, _rig.Implement, _ground, DynamicWorld.Default with { Seed = _ground.Seed });
    }

    /// <summary>The implement board's <c>$PANDA</c> (no time: the simulator's fixes have none, and the app pairs such a
    /// fix with the tractor's latest; a board with an IMU: the implement's heading and its roll, with the operator's roll
    /// settings undone, so the app's roll used is the implement's own; W1 in work). Null for an implement with no receiver
    /// (a mounted one). It sent heading 65535 (no IMU) with the roll, and the app, reading a PANDA's roll only with an IMU
    /// heading, took no roll from it: the steering borrowed the tractor's, and the roll gauge had no implement bar
    /// (T, 11 Dec 2026).</summary>
    private string? ImplementSentence()
    {
        if (_rig?.ImplementAntenna is not { } x) return null;
        var ll = _plane!.ConvertGeoCoordToWgs84(new GeoCoord(x.N, x.E));
        return SimulatedImplementGps.Panda(_sentence, ll, x.Up, _rig.Speed, x.Roll, _rig.InWork, _config.Connections,
            x.Heading * 180 / Math.PI);
    }

    /// <summary>What the rig is built from in the profiles, as one number: another machine builds it again.</summary>
    private long MachineStamp()
    {
        var v = _config.Vehicle; var t = _config.Tool; var c = _config.Connections;
        unchecked
        {
            long h = 17;
            void Add(double d) => h = h * 31 + BitConverter.DoubleToInt64Bits(d);
            Add(v.Wheelbase); Add(v.TrackWidth); Add(v.AntennaPivot); Add(v.AntennaOffset); Add(v.AntennaHeight);
            Add(v.HitchLength); Add(v.ThreePointHitchLength); Add(v.FrontHitchLength); Add(v.MaxSteerAngle);
            Add(_config.AutoSteer.WheelSpeedDegS);
            Add(Width(_config)); Add(t.WorkingPointFromHitch); Add(t.TrailingHitchLength); Add(t.TankTrailingHitchLength);
            Add(t.TrailingToolToPivotLength); Add(t.TrailingMaxAngle);
            Add(t.IsToolTrailing ? 1 : 0); Add(t.IsToolTBT ? 1 : 0); Add(t.IsToolRearFixed ? 1 : 0); Add(t.IsToolFrontFixed ? 1 : 0);
            Add(c.ImplementGpsAntennaHeight); Add(c.ImplementGpsAntennaRight); Add(c.ImplementGpsAntennaBehindHitch);
            Add(c.ImplementGpsEnabled ? 1 : 0);
            return h;
        }
    }

    private static double Width(ConfigurationStore config)
    {
        double w = config.ActualToolWidth;
        if (!(w > 0)) w = config.Tool.Width;
        return double.IsFinite(w) && w > 0 ? Math.Clamp(w, 1, 40) : 6;
    }

    private static double Positive(double value, double fallback, double min, double max) =>
        double.IsFinite(value) && value > 0 ? Math.Clamp(value, min, max) : fallback;

    /// <summary>The vehicle profile's tractor, an ordinary row-crop tractor's mass and tyres.</summary>
    public static TractorSpec Tractor(ConfigurationStore config)
    {
        var v = config.Vehicle;
        double wheelbase = GpsSimulationService.Wheelbase(v.Wheelbase);
        double front = double.IsFinite(v.FrontHitchLength) ? Math.Abs(v.FrontHitchLength) : 0;
        return TractorSpec.RowCrop with
        {
            Wheelbase = wheelbase,
            Track = Positive(v.TrackWidth, 1.9, 1, 4),
            CgAhead = 0.42 * wheelbase,
            Mass = Math.Clamp(3500 * wheelbase, 3000, 16000),
            AntennaAhead = double.IsFinite(v.AntennaPivot) ? v.AntennaPivot : 0,
            AntennaRight = double.IsFinite(v.AntennaOffset) ? v.AntennaOffset : 0,
            AntennaHeight = double.IsFinite(v.AntennaHeight) ? Math.Clamp(v.AntennaHeight, 0, 6) : 0,
            DrawbarBehind = Positive(Math.Abs(v.HitchLength), 1.3, 0.2, 5),
            ThreePointBehind = Positive(Math.Abs(v.ThreePointHitchLength), 1.05, 0.2, 5),
            FrontHitchAhead = Math.Max(0, front - wheelbase),
            MaxSteerDeg = GpsSimulationService.SteerLimit(v.MaxSteerAngle),
            Steering = new SteeringSpec(RateDegS: GpsSimulationService.WheelSpeed(config.AutoSteer.WheelSpeedDegS)),
        };
    }

    /// <summary>The tool profile's implement: its type, width and lengths; an ordinary machine of that width's masses, tyres
    /// and openers. A trailed one carries a receiver where Network IO › Implement GPS says it is, a mounted one only with
    /// Implement GPS on.</summary>
    public static ImplementSpec Implement(ConfigurationStore config)
    {
        var t = config.Tool; var c = config.Connections;
        double w = Width(config);
        double height = double.IsFinite(c.ImplementGpsAntennaHeight) ? Math.Clamp(c.ImplementGpsAntennaHeight, 0, 6) : 0;
        double right = double.IsFinite(c.ImplementGpsAntennaRight) ? Math.Clamp(c.ImplementGpsAntennaRight, -20, 20) : 0;
        if (t.IsToolTrailing || t.IsToolTBT)
        {
            double toAxle = Positive(Math.Abs(t.TrailingHitchLength), 2.5, 0.5, 20);
            double toWork = Math.Max(0.3, toAxle + (double.IsFinite(t.TrailingToolToPivotLength) ? t.TrailingToolToPivotLength : 0));
            double maxAngle = t.TrailingMaxAngle > 0 && double.IsFinite(t.TrailingMaxAngle) ? t.TrailingMaxAngle : 80;
            var tool = new TrailedSpec
            {
                Mass = Math.Clamp(600 * w, 1200, 15000), ToAxle = toAxle, ToCg = 0.9 * toAxle,
                WheelShare = 0.8, WheelTrack = Math.Clamp(0.3 * w, 1.8, 6), Cornering = 4.5,
                ToOpeners = toWork, OpenerStiffness = 7500 * w, OpenerSidePull = 25 * w, Draft = 1800 * w,
                MaxAngleDeg = maxAngle,
            };
            if (t.IsToolTBT)
            {
                double cart = Positive(Math.Abs(t.TankTrailingHitchLength), 3, 0.5, 20);
                double behind = AntennaBehind(c, toAxle);
                return new ImplementSpec
                {
                    Name = "tow-between", Linkage = Linkage.TowBetween, Width = w, ToWork = toWork, Tool = tool,
                    Tank = new TrailedSpec
                    {
                        Mass = Math.Clamp(500 * w, 2000, 12000), ToAxle = cart, ToCg = 0.9 * cart, WheelShare = 0.9,
                        WheelTrack = 3.0, Cornering = 5.0, ToRearHitch = cart, ToOpeners = cart, MaxAngleDeg = maxAngle,
                    },
                    Antenna = new AntennaSpec(behind, right, height),
                };
            }
            return new ImplementSpec
            {
                Name = "trailed", Linkage = Linkage.Drawbar, Width = w, ToWork = toWork, Tool = tool,
                Antenna = new AntennaSpec(AntennaBehind(c, toAxle), right, height),
            };
        }
        double reach = double.IsFinite(t.WorkingPointFromHitch) ? t.WorkingPointFromHitch : 0;
        if (t.IsToolFrontFixed)
            return new ImplementSpec
            {
                Name = "front", Linkage = Linkage.FrontMounted, Width = w, MountedReach = reach,
                MountedMass = Math.Clamp(120 * w, 300, 3000), Antenna = MountedAntenna(c, right, height),
            };
        return new ImplementSpec
        {
            Name = "rear", Linkage = Linkage.RearMounted, Width = w, MountedReach = reach,
            MountedMass = Math.Clamp(300 * w, 300, 4000), MountedOpenerStiffness = 15000 * w, MountedOpenerSidePull = 20 * w,
            Antenna = MountedAntenna(c, right, height),
        };
    }

    /// <summary>A trailed implement's antenna behind its hitch: where Network IO › Implement GPS says it is (the app steers
    /// by that measure; put at the implement's axle, the simulator's fixes were off by the difference), the axle when it is
    /// not measured.</summary>
    private static double AntennaBehind(ConnectionConfig c, double toAxle) =>
        c.ImplementGpsAntennaBehindHitch > 0 && double.IsFinite(c.ImplementGpsAntennaBehindHitch) ? c.ImplementGpsAntennaBehindHitch : toAxle;

    /// <summary>A mounted implement carries a receiver only with Network IO › Implement GPS on, where it says (its distance
    /// on from the hitch, as the app's chain takes it).</summary>
    private static AntennaSpec? MountedAntenna(ConnectionConfig c, double right, double height) =>
        c.ImplementGpsEnabled
            ? new AntennaSpec(double.IsFinite(c.ImplementGpsAntennaBehindHitch) ? Math.Max(0, c.ImplementGpsAntennaBehindHitch) : 0, right, height)
            : null;
}
