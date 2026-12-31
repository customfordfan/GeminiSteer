// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models;

/// <summary>
/// Represents GPS data received from receiver
/// </summary>
public class GpsData
{
    public Position CurrentPosition { get; set; } = new();

    /// <summary>
    /// GPS fix quality (0=invalid, 1=GPS fix, 2=DGPS fix, 4=RTK fixed, 5=RTK float)
    /// </summary>
    public int FixQuality { get; set; }

    /// <summary>
    /// Number of satellites in use
    /// </summary>
    public int SatellitesInUse { get; set; }

    /// <summary>
    /// Horizontal dilution of precision
    /// </summary>
    public double Hdop { get; set; }

    /// <summary>
    /// Age of differential corrections in seconds
    /// </summary>
    public double DifferentialAge { get; set; }

    /// <summary>IMU roll angle in degrees (from $PANDA field 13)</summary>
    public double ImuRoll { get; set; }

    /// <summary>
    /// <see cref="ImuRoll"/> was read (the sentence's own roll, or a fresh one from the steer module's or an IMU
    /// module's IMU), so it is calibrated (Invert roll, Roll zero); false when it is the 0 a fix with none carries.
    /// Fork only: the tractor's roll zero by turning round takes no fix without one.
    /// </summary>
    public bool RollRead { get; set; }

    /// <summary>
    /// <see cref="ImuRoll"/> as the receiver or the IMU sent it, before Invert roll and Roll zero; NaN when
    /// <see cref="RollRead"/> is false. Fork only: Zero Roll takes the zero from it, so a roll calibrated with the
    /// settings before a change is never added to the zero again, and the roll zero by turning round takes its rolls
    /// from it, whatever settings the fix was calibrated with.
    /// </summary>
    public double RollSent { get; set; } = double.NaN;

    /// <summary>
    /// How old <see cref="RollSent"/> was when the fix was published (ms): 0 for the sentence's own roll, the time since
    /// it came for a steer module's or an IMU module's roll, which is carried by every fix until it is
    /// <c>AutoSteerService.ImuRollStaleMs</c> old. Fork only: Zero Roll's last second goes by when the roll was measured,
    /// not by when the fix that carried it came (Sourcery on fork #674).
    /// </summary>
    public long RollSentAgeMs { get; set; }

    /// <summary>IMU pitch angle in degrees (from $PANDA field 14)</summary>
    public double ImuPitch { get; set; }

    /// <summary>IMU yaw rate in degrees/second (field 15 of $PANDA and $PAOGI)</summary>
    public double ImuYawRate { get; set; }

    /// <summary>
    /// IMU heading in degrees (0-360), separate from <see cref="Position.Heading"/>.
    /// Only populated for PANDA sentences with a valid IMU. PAOGI sets this to 0
    /// and <see cref="ImuValid"/> to false because dual-antenna heading is ground
    /// truth and doesn't need fusion. Consumed by <c>GpsHeadingFusionService</c>
    /// to blend with fix-to-fix using <c>HeadingFusionWeight</c>.
    /// </summary>
    public double ImuHeading { get; set; }

    /// <summary>
    /// True when the IMU block in the most recent NMEA sentence is valid
    /// (PANDA field 12 != 65535 sentinel). Gates use of <see cref="ImuHeading"/>
    /// and <see cref="ImuRoll"/>.
    /// </summary>
    public bool ImuValid { get; set; }

    /// <summary>
    /// True when <see cref="Position.Heading"/> is a dual-antenna heading ($PAOGI, or
    /// the simulator). False for $PANDA, whose heading field is the IMU heading, so
    /// "Dual GPS" must not use it as the antenna heading (#157; AgIO routes PANDA's
    /// heading to imuHeading only).
    /// </summary>
    public bool HasDualHeading { get; set; }

    /// <summary>Sentence this fix came from (#157), shown in the GPS detail card.</summary>
    public GpsSentenceType SentenceType { get; set; }

    /// <summary>
    /// Timestamp when data was received
    /// </summary>
    public DateTime Timestamp { get; set; } = DateTime.Now;

    /// <summary>
    /// The instant this fix stands for on the <see cref="Timing.MotionClock"/>, when the
    /// source knows it; 0 = when the GPS cycle gets it. The simulator's time-lapse sets it:
    /// its fixes are a tenth of a second of driving apart but reach the cycle together.
    /// Fork only.
    /// </summary>
    public long MotionTimestamp { get; set; }

    /// <summary>
    /// The receiver's own time of day on the position sentence this fix came from, in 1/100 s;
    /// under 0 = none (the simulator, a sentence with no time). The pose estimator takes the time
    /// between two fixes from it: two fixes that reach the app together (a Wi-Fi link) are still a
    /// tenth of a second of driving apart. Fork only.
    /// </summary>
    public int FixTimeCentiseconds { get; set; } = -1;

    /// <summary>
    /// The simulator's own clock on its own fixes, 1/100 s; under 0 = not the simulator's. It only puts the simulated
    /// implement's fix beside the tractor's of the same step: apart from <see cref="FixTimeCentiseconds"/>, as the pose
    /// and the steering time the simulator by the motion clock. Fork only.
    /// </summary>
    public int SimulatorTimeCentiseconds { get; set; } = -1;

    /// <summary>
    /// The app's simulator's front wheels, degrees (+ right), on its own fixes only; not a number otherwise. The
    /// simulated tractor's wheels are not the steer module's: with the simulator on, the module (if one answers)
    /// reads a parked tractor's wheels, and with none there is no wheel angle at all. The steering for the implement
    /// takes this one in their place, as it takes the module's on a tractor. Fork only.
    /// </summary>
    public double SimulatorWheelDeg { get; set; } = double.NaN;

    /// <summary>
    /// Optional explicit UTC epoch timestamp in milliseconds for inter-fix timing (0 = fall back to <see cref="Timestamp"/>).
    /// Used by passive implement steering estimator and replay tests.
    /// </summary>
    public long UtcEpochMs { get; set; }

    /// <summary>UTC time of day in milliseconds (-1 = absent), used for midnight-rollover alignment.</summary>
    public int UtcTimeOfDayMs { get; set; } = -1;

    /// <summary>
    /// True when the sentence carries a valid roll angle (defaults to <see cref="RollRead"/>, <see cref="ImuValid"/>, or <see cref="HasDualHeading"/> unless explicitly set).
    /// </summary>
    private bool? _rollValidOverride;
    public bool RollValid
    {
        get => _rollValidOverride ?? (RollRead || ImuValid || HasDualHeading);
        set => _rollValidOverride = value;
    }

    /// <summary>
    /// Whether GPS data is currently valid (can be overridden by parser for quality filtering)
    /// </summary>
    private bool? _isValidOverride;
    public bool IsValid
    {
        get => _isValidOverride ?? (FixQuality > 0 && SatellitesInUse >= 4);
        set => _isValidOverride = value;
    }
}