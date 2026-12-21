// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// A simulated GNSS fix emitted by either vehicle or implement receiver.
/// </summary>
public readonly record struct SimulatedReceiverFix(
    long UtcEpochMs,
    double Easting,
    double Northing,
    double AltitudeM,
    double GroundElevationM,
    double HeadingRad,
    double RollRad,
    double PitchRad,
    double SpeedMs,
    bool IsRtkFixed,
    ImplementRollSource RollSource,
    double AntennaLeanErrorM = 0.0,
    bool HasDualHeading = false)
{
    public double RollDeg => RollRad * (180.0 / Math.PI);
    public double PitchDeg => PitchRad * (180.0 / Math.PI);
    public double HeadingDeg => HeadingRad * (180.0 / Math.PI);
}

/// <summary>
/// Simulates multi-rate dual receivers (tractor and implement) at 10, 20, or 50 Hz,
/// handling antenna roll projection, sensor vs borrowed implement roll, and fix loss bridging.
/// </summary>
public sealed class MultiRateReceiverSimulator
{
    private readonly KinematicChainConfig _config;
    private readonly TractorTrackBuffer _trackBuffer;

    public int UpdateRateHz { get; init; } = 10;
    public ImplementRollSource ImplementRollMode { get; set; } = ImplementRollSource.Sensor;
    public bool TractorRtkFixed { get; set; } = true;
    public bool ImplementRtkFixed { get; set; } = true;

    /// <summary>Simulated duration of implement receiver outage in seconds.</summary>
    public double SimulatedImplementFixDropSec { get; set; } = 0.0;

    private double _elapsedDropSec = 0.0;
    private long _currentEpochMs = 1770000000000L;

    public MultiRateReceiverSimulator(KinematicChainConfig config, int updateRateHz = 10)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        UpdateRateHz = updateRateHz;
        _trackBuffer = new TractorTrackBuffer();
    }

    public TractorTrackBuffer TrackBuffer => _trackBuffer;
    public double DeltaTimeSec => 1.0 / UpdateRateHz;

    public void Reset(long startEpochMs = 1770000000000L)
    {
        _currentEpochMs = startEpochMs;
        _trackBuffer.Reset();
        _elapsedDropSec = 0.0;
    }

    /// <summary>
    /// Generates a pair of tractor and implement GNSS receiver fixes from current kinematic chain state and terrain.
    /// </summary>
    public (SimulatedReceiverFix TractorFix, SimulatedReceiverFix? ImplementFix) GenerateFixes(
        SlidingKinematicChain chain,
        ITerrainSurface terrain)
    {
        long dtMs = (long)Math.Round(DeltaTimeSec * 1000.0);
        _currentEpochMs += dtMs;

        // 1. Tractor ground slopes and attitude
        var tractorSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
        double tractorRoll = tractorSlope.RollDeg * (Math.PI / 180.0);
        double tractorPitch = tractorSlope.PitchDeg * (Math.PI / 180.0);
        double tractorGroundElev = tractorSlope.ElevationM;

        // Record tractor pass in spatial buffer for borrowed roll lookup
        _trackBuffer.AddFix(
            chain.State.TractorE,
            chain.State.TractorN,
            tractorRoll,
            tractorPitch,
            tractorGroundElev,
            _currentEpochMs);

        // Compute tractor antenna position with 3D attitude lean
        var (tAntE, tAntN) = chain.GetTractorAntennaPosition(tractorRoll);
        double tAntElev = tractorGroundElev + _config.TractorAntennaHeight * Math.Cos(tractorRoll) * Math.Cos(tractorPitch);

        var tractorFix = new SimulatedReceiverFix(
            _currentEpochMs,
            tAntE,
            tAntN,
            tAntElev,
            tractorGroundElev,
            chain.State.TractorHeadingRad,
            tractorRoll,
            tractorPitch,
            chain.State.GroundSpeedMs,
            TractorRtkFixed,
            ImplementRollSource.Sensor);

        // 2. Implement receiver fix
        SimulatedReceiverFix? implementFix = null;

        if (SimulatedImplementFixDropSec > 0.0)
        {
            _elapsedDropSec += DeltaTimeSec;
            if (_elapsedDropSec <= SimulatedImplementFixDropSec + 1e-5)
            {
                // Implement fix is currently dropped/lost
                return (tractorFix, null);
            }
            else
            {
                // Reset drop after simulated period ends
                SimulatedImplementFixDropSec = 0.0;
                _elapsedDropSec = 0.0;
            }
        }

        // True implement ground slope and attitude
        var implementSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
        double trueImplRoll = implementSlope.RollDeg * (Math.PI / 180.0);
        double trueImplPitch = implementSlope.PitchDeg * (Math.PI / 180.0);
        double implGroundElev = implementSlope.ElevationM;

        double appliedImplRoll = 0.0;
        double antennaLeanErrorM = 0.0;
        var rollSource = ImplementRollMode;

        switch (ImplementRollMode)
        {
            case ImplementRollSource.Sensor:
                appliedImplRoll = trueImplRoll;
                antennaLeanErrorM = 0.0;
                break;

            case ImplementRollSource.BorrowedFromTractor:
                if (_trackBuffer.TryGetNearestPoint(chain.State.ImplementAxleE, chain.State.ImplementAxleN, out var nearest, out _))
                {
                    appliedImplRoll = nearest.RollRad;
                    // Error is antenna height * sin(|trueRoll - borrowedRoll|)
                    double rollDiff = Math.Abs(trueImplRoll - appliedImplRoll);
                    antennaLeanErrorM = _config.ImplementAntennaHeight * Math.Sin(rollDiff);
                }
                else
                {
                    appliedImplRoll = 0.0;
                    antennaLeanErrorM = _config.ImplementAntennaHeight * Math.Sin(Math.Abs(trueImplRoll));
                }
                break;

            case ImplementRollSource.None:
                appliedImplRoll = 0.0;
                antennaLeanErrorM = _config.ImplementAntennaHeight * Math.Sin(Math.Abs(trueImplRoll));
                break;
        }

        var (iAntE, iAntN) = chain.GetImplementAntennaPosition(appliedImplRoll);
        double iAntElev = implGroundElev + _config.ImplementAntennaHeight * Math.Cos(appliedImplRoll) * Math.Cos(trueImplPitch);

        implementFix = new SimulatedReceiverFix(
            _currentEpochMs,
            iAntE,
            iAntN,
            iAntElev,
            implGroundElev,
            chain.State.ImplementHeadingRad,
            appliedImplRoll,
            trueImplPitch,
            chain.State.GroundSpeedMs,
            ImplementRtkFixed,
            rollSource,
            antennaLeanErrorM);

        return (tractorFix, implementFix);
    }
}
