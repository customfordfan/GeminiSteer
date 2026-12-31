// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;

namespace AgOpenWeb.Models.GPS
{
    /// <summary>
    /// Complete GPS data package produced by the GPS simulator.
    /// Contains all fields that would normally come from a real GPS unit.
    /// </summary>
    public class SimulatedGpsData
    {
        /// <summary>
        /// Current WGS84 position (latitude/longitude)
        /// </summary>
        public Wgs84 Position { get; set; }

        /// <summary>
        /// Current position in local plane coordinates (northing/easting)
        /// </summary>
        public GeoCoord LocalPosition { get; set; }

        /// <summary>
        /// True heading in radians (0 = North, increases clockwise)
        /// </summary>
        public double HeadingRadians { get; set; }

        /// <summary>
        /// True heading in degrees (0 = North, increases clockwise)
        /// </summary>
        public double HeadingDegrees { get; set; }

        /// <summary>
        /// Speed in km/h
        /// </summary>
        public double SpeedKmh { get; set; }

        /// <summary>
        /// Current steer angle in degrees (smoothed/averaged)
        /// </summary>
        public double SteerAngleDegrees { get; set; }

        /// <summary>
        /// The simulator's own clock at this fix, 1/100 s of its day: the time it has driven, so the implement's fix of
        /// the same step is put beside this one (<see cref="GpsData.SimulatorTimeCentiseconds"/>). Fork only.
        /// </summary>
        public int TimeCentiseconds { get; set; } = -1;

        /// <summary>
        /// Horizontal dilution of precision (simulated)
        /// </summary>
        public double Hdop { get; set; }

        /// <summary>
        /// Altitude in meters (simulated based on lat/lon)
        /// </summary>
        public double Altitude { get; set; }

        /// <summary>
        /// Number of satellites tracked (simulated)
        /// </summary>
        public int SatellitesTracked { get; set; }

        /// <summary>
        /// Instantaneous step distance used for this update (meters)
        /// </summary>
        public double StepDistance { get; set; }

        public SimulatedGpsData()
        {
            Position = new Wgs84();
            LocalPosition = new GeoCoord();
        }

        /// <summary>The tractor's roll, degrees, + right side down: 0 but with the sim bar's realistic roll, pitch and
        /// side draft on (phase 7b; fork only).</summary>
        public double RollDegrees { get; set; }

        /// <summary>The tractor's yaw rate, degrees a second, + turning right (clockwise): what an IMU on it reads. Fork
        /// only: given so the steering for the implement knows the simulated tractor turns, as a real IMU tells it.</summary>
        public double YawRateDegS { get; set; }

        /// <summary>The tractor's pitch, degrees, + nose up: 0 but with realistic roll, pitch and side draft on.</summary>
        public double PitchDegrees { get; set; }
    }
}
