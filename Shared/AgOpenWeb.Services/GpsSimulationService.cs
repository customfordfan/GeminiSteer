// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Simulation;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services
{
    /// <summary>
    /// Core GPS simulation service.
    /// Simulates GPS position updates based on steering input and vehicle movement.
    /// <para>Its wheels stop at the tractor's lock (Vehicle &gt; Max Steer Angle, <see cref="LimitSteerAngle"/>;
    /// fork only): the sim bar let them go to 40 degrees, and the L / R keys further, whatever the tractor's
    /// own lock, so the simulated tractor turned tighter than the real one can, and a trailed implement folded
    /// against it. Given no configuration (a test's own simulator) nothing is limited, as before.</para>
    /// <para>It drives the tractor the profile describes (fork only; Renato, 5 Dec 2026: "the simulator must use
    /// the values entered, not arbitrary ones"). AgOpenGPS's CSim turned every tractor as one of a 2 m wheelbase,
    /// with its degrees 5 % short (0.0165 for pi/180), its wheels moving up to 6 degrees a step (180 degrees a
    /// second), and the point it moved was the GPS fix itself, driven as if it were the rear axle. A Maxxum (2.7 m,
    /// 23 degrees) turned on 5.0 m in the simulator and needs 6.4 m: a U-turn of 4.3 m looked right there, and
    /// the tractor ran 2.8 m wide of it in the field. With the configuration, the point simulated is the rear
    /// axle (the pivot) and it turns on Vehicle &gt; Wheelbase (<see cref="Wheelbase"/>) at the true angle, the
    /// wheels turn no faster than AutoSteer &gt; wheel speed (<see cref="WheelSpeed"/>: measured by Tune steering,
    /// else the 15 degrees a second the U-turn warning assumes), and the fix it sends is where Vehicle &gt; Antenna
    /// puts the antenna on that tractor (<see cref="AntennaAt"/>), which the GPS cycle takes back to the pivot.
    /// Without one, everything is CSim's, as before (the tests that compare the steering with AgOpenGPS's).</para>
    /// </summary>
    public class GpsSimulationService : IGpsSimulationService
    {
        /// <summary>The furthest the simulated wheels turn whatever the profile says (degrees): the turn goes
        /// with the angle's tangent, which has no end at 90 (the setting's slider goes that far).</summary>
        public const double SteerLimitMaxDegrees = 80.0;

        /// <summary>The limit with no usable Max Steer Angle (degrees): the sim bar's range before.</summary>
        public const double SteerLimitDefaultDegrees = 40.0;

        /// <summary>How far the simulated wheels turn either way for a tractor with this Max Steer Angle.</summary>
        public static double SteerLimit(double maxSteerAngle) =>
            double.IsFinite(maxSteerAngle) && maxSteerAngle >= 1.0
                ? Math.Min(maxSteerAngle, SteerLimitMaxDegrees)
                : SteerLimitDefaultDegrees;

        /// <summary>A steer angle asked of the simulator, held to the tractor's lock; one that is no number
        /// is straight ahead.</summary>
        public static double LimitSteerAngle(double degrees, double maxSteerAngle)
        {
            if (!double.IsFinite(degrees)) return 0;
            double limit = SteerLimit(maxSteerAngle);
            return Math.Clamp(degrees, -limit, limit);
        }

        private readonly ConfigurationStore? _config; // null: a simulator of its own, AgOpenGPS's CSim

        public GpsSimulationService(ConfigurationStore? config = null) => _config = config;

        /// <summary>AgOpenGPS's CSim: the wheelbase every tractor turned as (metres), used with no configuration
        /// or no usable Vehicle &gt; Wheelbase.</summary>
        public const double CsimWheelbase = 2.0;

        /// <summary>The wheelbase the simulated tractor turns on: Vehicle &gt; Wheelbase, or CSim's 2 m when it is
        /// no length. Held to the setting's own range (0.5 to 20 m): the turn of a step is the step over the
        /// wheelbase, and a profile file with a wheelbase of next to nothing turned the tractor thousands of
        /// times round in one step (Sourcery on fork #573).</summary>
        public static double Wheelbase(double wheelbase) =>
            double.IsFinite(wheelbase) && wheelbase > 0
                ? (SettingRules.ByKey("vehicle.wheelbase") is { } rule ? Math.Clamp(wheelbase, rule.Min, rule.Max) : wheelbase)
                : CsimWheelbase;

        /// <summary>A heading in [0, 2π), by the remainder: taking 2π off in a loop never ended for a heading far
        /// out of range (one step on a wheelbase of next to nothing; an infinite one). A heading that is no
        /// number is north.</summary>
        public static double NormalizeHeading(double radians)
        {
            if (!double.IsFinite(radians)) return 0;
            double heading = radians % TwoPI;
            if (heading < 0) heading += TwoPI;
            return heading < TwoPI ? heading : 0; // a hair under 0 plus 2π rounds to 2π itself
        }

        /// <summary>How fast the simulated wheels turn (degrees a second): AutoSteer &gt; wheel speed as Tune steering
        /// measured it, else the speed the U-turn warning assumes for a steering not measured.</summary>
        public static double WheelSpeed(double wheelSpeedDegS) =>
            double.IsFinite(wheelSpeedDegS) && wheelSpeedDegS > 0 ? wheelSpeedDegS : YouTurn.UTurnSpeed.UnmeasuredWheelSpeedDegS;

        /// <summary>Where the antenna is on a tractor whose rear axle centre is at <paramref name="pivot"/>, facing
        /// <paramref name="headingRadians"/> (clockwise from north): Vehicle &gt; Antenna's pivot distance ahead (+)
        /// and offset to the right (+), as <c>AntennaToPivotTransform</c> takes them back. The height plays no part:
        /// the simulated tractor never rolls.</summary>
        public static Wgs84 AntennaAt(Wgs84 pivot, double headingRadians, double ahead, double right)
        {
            if (!double.IsFinite(ahead)) ahead = 0;
            if (!double.IsFinite(right)) right = 0;
            double distance = Math.Sqrt(ahead * ahead + right * right);
            if (distance < 1e-6) return pivot;
            return pivot.CalculateNewPostionFromBearingDistance(headingRadians + Math.Atan2(right, ahead), distance);
        }

        private Wgs84 _currentPosition;
        private double _headingRadians;
        private double _steerAngle;
        private double _steerAngleAverage;
        private double _stepDistance;
        // Monotonic timestamp of the previous Tick (0 = none yet). Used to scale the
        // per-tick advance by REAL elapsed time so motion is independent of tick
        // cadence — see the dt-scaling note in Tick.
        private long _lastTickTimestamp;
        private bool _isAcceleratingForward;
        private bool _isAcceleratingBackward;
        private Wgs84 _initialPosition;

        // Constants from original code
        private const double DegreesToRadians = 0.0165329252; // π/180
        private const double TwoPI = Math.PI * 2.0;
        private const double SimulatedHdop = 0.7;
        private const int SimulatedSatellites = 12;

        public event EventHandler<GpsSimulationEventArgs>? GpsDataUpdated;

        /// <inheritdoc/>
        public event Action<string, int>? ImplementSentence;

        /// <inheritdoc/>
        public bool IsBetweenFixes { get; set; }

        // The simulator's own clock, seconds driven: the tractor's fix and the implement's of one step carry the same time.
        private double _clockSeconds;
        private const int DayCentiseconds = 8_640_000;
        private int ClockCentiseconds => (int)((long)Math.Round(_clockSeconds * 100) % DayCentiseconds);

        /// <inheritdoc/>
        public long TimeLapseInstant { get; set; }

        // Realistic roll, pitch and side draft (phase 7b; fork only): the tractor driven by phase 5b's physics.
        private RealisticSimulation? _realistic;
        private bool _isRealistic;
        // The implement's GPS with the realistic simulation off (a test rig's): the profiles' implement followed behind CSim's tractor (fork only).
        private SimulatedImplementGps? _implementGps;

        /// <inheritdoc/>
        /// <remarks>Only with a configuration (the app's simulator): a simulator built without one, a test's own, stays
        /// CSim's. Switched on or off, the next step starts from where the tractor is.</remarks>
        public bool IsRealistic
        {
            get => _isRealistic;
            set
            {
                bool on = value && _config != null;
                if (on == _isRealistic) return;
                _isRealistic = on;
                _realistic?.Unplace();
                _implementGps?.Unplace();
            }
        }

        /// <summary>The implement's GPS with the realistic simulation off (a test rig's) (null until it first steps): for the tests that read its truth.</summary>
        public SimulatedImplementGps? ImplementGps => _implementGps;

        /// <summary>The realistic simulation (null until it first steps): for the tests that read its truth.</summary>
        public RealisticSimulation? Realistic => _realistic;

        /// <summary>The point simulated: the rear axle's centre with a configuration (the fix sent is the antenna),
        /// the fix itself without one. <see cref="Initialize"/> places this point.</summary>
        public Wgs84 CurrentPosition => _currentPosition;
        public double HeadingRadians => _headingRadians;

        public double StepDistance
        {
            get => _stepDistance;
            set => _stepDistance = value;
        }

        public double SteerAngle
        {
            get => _steerAngle;
            set => _steerAngle = value;
        }

        public double SteerAngleAverage => _steerAngleAverage;

        public bool IsAcceleratingForward
        {
            get => _isAcceleratingForward;
            set => _isAcceleratingForward = value;
        }

        public bool IsAcceleratingBackward
        {
            get => _isAcceleratingBackward;
            set => _isAcceleratingBackward = value;
        }

        public GpsSimulationService()
        {
            _currentPosition = new Wgs84();
            _initialPosition = new Wgs84();
            _headingRadians = 0;
            _steerAngle = 0;
            _steerAngleAverage = 0;
            _stepDistance = 0;
            _lastTickTimestamp = 0;
            _isAcceleratingForward = false;
            _isAcceleratingBackward = false;
        }

        public void Initialize(Wgs84 startPosition)
        {
            _realistic?.Unplace();
            _implementGps?.Unplace();
            _currentPosition = startPosition;
            _initialPosition = startPosition;
            _headingRadians = 0;
            _steerAngle = 0;
            _steerAngleAverage = 0;
            _stepDistance = 0;
            _lastTickTimestamp = 0;
            _isAcceleratingForward = false;
            _isAcceleratingBackward = false;
        }

        /// <summary>
        /// Seconds of travel in one <see cref="StepDistance"/>: AgOpenGPS's CSim moves a step
        /// per tick of its 93 ms simulator timer and reports 4 * stepDistance * 10 km/h, which
        /// is one step every 0.09 s.
        /// </summary>
        public const double StepSeconds = 3.6 / 40.0;

        private const double TimerSeconds = 1.0 / 30.0; // _simulatorTimer interval (33 ms)

        public void Tick(double steerAngleDegrees)
        {
            // Advance by wall-clock time, not by tick count. The timer ticks every 33 ms (and
            // unevenly under the headless host's threading timer), so a step per tick, or a
            // step per 33 ms, covers ground 2.7 times faster than the reported speed (#328).
            // The interval is clamped to absorb the first tick after start and any long pause
            // without a position jump.
            double dtSeconds = TimerSeconds;
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastTickTimestamp != 0)
            {
                dtSeconds = (nowTs - _lastTickTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
                dtSeconds = Math.Clamp(dtSeconds, TimerSeconds * 0.25, TimerSeconds * 4.0);
            }
            _lastTickTimestamp = nowTs;
            Tick(steerAngleDegrees, dtSeconds);
        }

        /// <summary>Advance the simulation by <paramref name="dtSeconds"/> at the reported speed.</summary>
        public void Tick(double steerAngleDegrees, double dtSeconds)
        {
            // A time that is no number, or runs backwards, is no time passed: the tractor stands, and its fix is
            // still sent. As it was, the wheels took it for no time and the tractor's place for all of it: one
            // such step left a position that is no number, and every fix after it (Sourcery on fork #573).
            if (!double.IsFinite(dtSeconds) || dtSeconds < 0) dtSeconds = 0;
            _clockSeconds += dtSeconds;

            // The wheels stop at the tractor's lock, whoever asks (the sim bar, a key, guidance, a harness).
            _steerAngle = _config == null
                ? steerAngleDegrees
                : LimitSteerAngle(steerAngleDegrees, _config.Vehicle.MaxSteerAngle);

            if (_isRealistic && _config != null)
            {
                TickRealistic(dtSeconds);
                return;
            }

            if (_config == null)
            {
                // Smooth the steer angle (original algorithm from CSim.DoSimTick)
                SmoothSteerAngle();
            }
            else
            {
                // The wheels turn towards the angle asked no faster than the tractor's own (fork only).
                TurnWheelsTowards(_steerAngle, WheelSpeed(_config.AutoSteer.WheelSpeedDegS) * dtSeconds);
                // The wheels too: with the lock set lower under a turn they came down step by step, and the
                // simulator turned past the new lock for those steps (Sourcery on fork #434).
                _steerAngleAverage = LimitSteerAngle(_steerAngleAverage, _config.Vehicle.MaxSteerAngle);
            }

            double scale = dtSeconds / StepSeconds;
            double effectiveStep = _stepDistance * scale;
            if (!double.IsFinite(effectiveStep)) effectiveStep = 0; // a speed that is no number moves nothing

            // Heading change of a bicycle model: step * tan(wheel angle) / wheelbase. CSim's: a 2 m wheelbase and its
            // own degree (DegreesToRadians); with a configuration the tractor's wheelbase and the true degree.
            double headingChange = _config == null
                ? effectiveStep * Math.Tan(_steerAngleAverage * DegreesToRadians) / CsimWheelbase
                : effectiveStep * Math.Tan(_steerAngleAverage * Math.PI / 180.0) / Wheelbase(_config.Vehicle.Wheelbase);
            // A turn that is no number (CSim's wheels asked an angle that is none) is no turn.
            if (double.IsFinite(headingChange))
                _headingRadians = NormalizeHeading(_headingRadians + headingChange);
            // what an IMU on the tractor reads: the turn over the step's time
            double yawRateDegS = dtSeconds > 0 && double.IsFinite(headingChange) ? headingChange / dtSeconds * 180.0 / Math.PI : 0;

            // Calculate speed (km/h) from step distance (the speed SETTING, not the
            // time-scaled step — reported speed stays steady for the dead-reckoner).
            // Original: Math.Abs(Math.Round(4 * stepDistance * 10, 2))
            double speedKmh = Math.Round(4.0 * _stepDistance * 10.0, 2);

            // Calculate next position using WGS84 bearing/distance
            _currentPosition = _currentPosition.CalculateNewPostionFromBearingDistance(_headingRadians, effectiveStep);

            // Simulate altitude
            double altitude = SimulateAltitude(_currentPosition);

            // Handle acceleration
            UpdateAcceleration();

            // Build simulated GPS data package
            // NOTE: LocalPosition conversion is NOT done here - WinForms wrapper handles it
            // because LocalPlane initialization is a UI concern
            // The fix is the antenna's: where Vehicle > Antenna puts it on the tractor (fork only).
            Wgs84 fix = _config == null
                ? _currentPosition
                : AntennaAt(_currentPosition, _headingRadians, _config.Vehicle.AntennaPivot, _config.Vehicle.AntennaOffset);

            var data = new SimulatedGpsData
            {
                Position = fix,
                LocalPosition = new GeoCoord(),  // Will be filled by WinForms wrapper
                HeadingRadians = _headingRadians,
                HeadingDegrees = ToDegrees(_headingRadians),
                SpeedKmh = speedKmh,
                SteerAngleDegrees = _steerAngleAverage,
                YawRateDegS = yawRateDegS,
                TimeCentiseconds = ClockCentiseconds,
                Hdop = SimulatedHdop,
                Altitude = altitude,
                SatellitesTracked = SimulatedSatellites,
                StepDistance = _stepDistance
            };

            // Raise event
            GpsDataUpdated?.Invoke(this, new GpsSimulationEventArgs(data));

            // and the implement's board, with Network IO › Implement GPS on (as the realistic simulation sends it)
            if (_config != null)
            {
                _implementGps ??= new SimulatedImplementGps(_config);
                double speedMs = effectiveStep / Math.Max(1e-6, dtSeconds);
                string? implement = _implementGps.Step(_currentPosition, _headingRadians, dtSeconds > 0 ? speedMs : 0,
                    _steerAngleAverage, dtSeconds, altitude, !IsBetweenFixes);
                if (implement != null) ImplementSentence?.Invoke(implement, ClockCentiseconds);
            }
        }

        /// <summary>A step of the realistic simulation (phase 7b): the wheels, the tractor's travel and its attitude are the
        /// rig's; the speed asked and the fix sent as without it.</summary>
        private void TickRealistic(double dtSeconds)
        {
            _realistic ??= new RealisticSimulation(_config!);
            double speedMs = _stepDistance / StepSeconds;
            string? implement = _realistic.Step(_currentPosition, _headingRadians, _steerAngle, speedMs, dtSeconds, !IsBetweenFixes);
            _currentPosition = _realistic.Pivot;
            _headingRadians = NormalizeHeading(_realistic.HeadingRadians);
            _steerAngleAverage = _realistic.WheelDeg;
            double speedKmh = Math.Round(4.0 * _stepDistance * 10.0, 2);
            UpdateAcceleration();

            var data = new SimulatedGpsData
            {
                Position = _realistic.Antenna,
                LocalPosition = new GeoCoord(),
                HeadingRadians = _headingRadians,
                HeadingDegrees = ToDegrees(_headingRadians),
                SpeedKmh = speedKmh,
                SteerAngleDegrees = _steerAngleAverage,
                YawRateDegS = _realistic.YawRateDegS,
                TimeCentiseconds = ClockCentiseconds,
                Hdop = SimulatedHdop,
                Altitude = RealisticAltitudeBase + _realistic.AntennaUp,
                SatellitesTracked = SimulatedSatellites,
                StepDistance = _stepDistance,
                RollDegrees = _realistic.RollDeg,
                PitchDegrees = _realistic.PitchDeg,
            };
            GpsDataUpdated?.Invoke(this, new GpsSimulationEventArgs(data));
            if (implement != null) ImplementSentence?.Invoke(implement, ClockCentiseconds);
        }

        /// <summary>The fix's height over the sea where the realistic field's datum is, metres (its ground is about 100 m
        /// over the datum: a field 300 m up).</summary>
        public const double RealisticAltitudeBase = 200;

        public void Reset()
        {
            _realistic?.Unplace();
            _implementGps?.Unplace();
            _currentPosition = _initialPosition;
            _headingRadians = 0;
            _steerAngle = 0;
            _steerAngleAverage = 0;
            _stepDistance = 0;
            _lastTickTimestamp = 0;
            _isAcceleratingForward = false;
            _isAcceleratingBackward = false;
        }

        public void SetHeading(double headingRadians)
        {
            // A heading that is no number is not taken: the tractor keeps facing the way it does.
            if (double.IsFinite(headingRadians))
            {
                _headingRadians = NormalizeHeading(headingRadians);
                _realistic?.Unplace();
                _implementGps?.Unplace();
            }
        }

        /// <summary>The wheels moved towards <paramref name="target"/> by at most <paramref name="maxDegrees"/>.</summary>
        private void TurnWheelsTowards(double target, double maxDegrees)
        {
            double diff = target - _steerAngleAverage;
            _steerAngleAverage = Math.Abs(diff) <= maxDegrees ? target : _steerAngleAverage + Math.Sign(diff) * maxDegrees;
        }

        /// <summary>
        /// Smooth steer angle using original CSim algorithm
        /// </summary>
        private void SmoothSteerAngle()
        {
            double diff = Math.Abs(_steerAngle - _steerAngleAverage);

            if (diff > 11)
            {
                if (_steerAngleAverage >= _steerAngle)
                {
                    _steerAngleAverage -= 6.0;
                }
                else
                {
                    _steerAngleAverage += 6.0;
                }
            }
            else if (diff > 5)
            {
                if (_steerAngleAverage >= _steerAngle)
                {
                    _steerAngleAverage -= 2.0;
                }
                else
                {
                    _steerAngleAverage += 2.0;
                }
            }
            else if (diff > 1)
            {
                if (_steerAngleAverage >= _steerAngle)
                {
                    _steerAngleAverage -= 0.5;
                }
                else
                {
                    _steerAngleAverage += 0.5;
                }
            }
            else
            {
                _steerAngleAverage = _steerAngle;
            }
        }

        /// <summary>
        /// Update step distance based on acceleration state
        /// Speed range: -10 to +25 kph
        /// stepDistance = speedKph / 40, so:
        ///   +25 kph = 0.625 stepDistance
        ///   -10 kph = -0.25 stepDistance
        /// </summary>
        private void UpdateAcceleration()
        {
            const double MaxForwardStep = 0.625;   // 25 kph
            const double MaxReverseStep = -0.25;   // -10 kph
            const double AccelStep = 0.03;         // Faster acceleration
            const double DecelStep = 0.02;         // Slightly slower deceleration

            if (_isAcceleratingForward)
            {
                _isAcceleratingBackward = false;
                _stepDistance += AccelStep;
                if (_stepDistance > MaxForwardStep)
                {
                    _stepDistance = MaxForwardStep;
                    _isAcceleratingForward = false;
                }
            }

            if (_isAcceleratingBackward)
            {
                _isAcceleratingForward = false;
                _stepDistance -= DecelStep;
                if (_stepDistance < MaxReverseStep)
                {
                    _stepDistance = MaxReverseStep;
                    _isAcceleratingBackward = false;
                }
            }
        }

        /// <summary>
        /// Simulate altitude based on latitude/longitude.
        /// Original algorithm from CSim.SimulateAltitude.
        /// </summary>
        private double SimulateAltitude(Wgs84 position)
        {
            double temp = Math.Abs(position.Latitude * 100);
            temp -= (int)temp;
            temp *= 100;
            double altitude = temp + 200;

            temp = Math.Abs(position.Longitude * 100);
            temp -= (int)temp;
            temp *= 100;
            altitude += temp;

            return altitude;
        }

        /// <summary>
        /// Convert radians to degrees
        /// </summary>
        private double ToDegrees(double radians)
        {
            return radians * (180.0 / Math.PI);
        }
    }
}
