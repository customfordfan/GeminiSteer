// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Telemetry record from one simulation step.
/// </summary>
public readonly record struct SimulationStepTrace(
    double TimeSec,
    double TractorE,
    double TractorN,
    double TractorHeadingDeg,
    double SteerAngleDeg,
    double ImplementAxleE,
    double ImplementAxleN,
    double ImplementHeadingDeg,
    double WorkingPointE,
    double WorkingPointN,
    double WorkingPointErrorM,
    double ImplementSlipDeg,
    double TractorRearSlipDeg,
    double SteeringEfficiencyEta,
    double TractorRollDeg,
    double ImplementRollDeg,
    double AntennaLeanErrorM);

/// <summary>
/// Aggregated metrics from a completed simulation run.
/// </summary>
public sealed record SimulationRunMetrics(
    double SimulatedDurationSec,
    double ElapsedWallClockSec,
    double RealtimeSpeedMultiplier,
    int TotalSteps,
    double MeanWorkingPointErrorM,
    double P95WorkingPointErrorM,
    double MaxWorkingPointErrorM,
    double MeanImplementSlipDeg,
    double MaxImplementSlipDeg,
    double MeanTractorRearSlipDeg,
    double MaxTractorRearSlipDeg,
    double MaxAntennaLeanErrorM);

/// <summary>
/// High-speed standalone simulation engine capable of running > 100x faster than real-time,
/// executing closed-loop or open-loop driving scenarios across varied terrain and implement types.
/// </summary>
public sealed class SlidingSimulationLoop
{
    private readonly SlidingKinematicChain _chain;
    private readonly ITerrainSurface _terrain;
    private readonly MultiRateReceiverSimulator _receiverSim;

    public SlidingSimulationLoop(
        SlidingKinematicChain chain,
        ITerrainSurface terrain,
        MultiRateReceiverSimulator receiverSim)
    {
        _chain = chain ?? throw new ArgumentNullException(nameof(chain));
        _terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));
        _receiverSim = receiverSim ?? throw new ArgumentNullException(nameof(receiverSim));
    }

    public SlidingKinematicChain Chain => _chain;
    public ITerrainSurface Terrain => _terrain;
    public MultiRateReceiverSimulator ReceiverSim => _receiverSim;

    /// <summary>
    /// Executes a simulation run for the specified duration using the provided steering controller
    /// and reference path/line evaluator.
    /// </summary>
    /// <param name="durationSec">Simulated time duration in seconds.</param>
    /// <param name="speedMs">Forward ground speed in m/s.</param>
    /// <param name="steerController">Controller callback providing commanded steer angle (deg) given time and state.</param>
    /// <param name="referencePathDistance">Callback returning cross-track error (m) from target line for given (E, N).</param>
    /// <param name="collectTrace">Whether to record full fix-by-fix telemetry trace.</param>
    /// <returns>Completed run metrics and optional trace.</returns>
    public (SimulationRunMetrics Metrics, IReadOnlyList<SimulationStepTrace>? Trace) Run(
        double durationSec,
        double speedMs,
        Func<double, KinematicChainState, double> steerController,
        Func<double, double, double>? referencePathDistance = null,
        bool collectTrace = true)
    {
        double dt = _receiverSim.DeltaTimeSec;
        int totalSteps = (int)Math.Ceiling(durationSec / dt);

        var traceList = collectTrace ? new List<SimulationStepTrace>(totalSteps) : null;
        var errors = new List<double>(totalSteps);

        double sumSlipImpl = 0.0, maxSlipImpl = 0.0;
        double sumSlipTractor = 0.0, maxSlipTractor = 0.0;
        double maxAntennaLeanErr = 0.0;

        var stopwatch = Stopwatch.StartNew();

        double simTime = 0.0;
        for (int step = 0; step < totalSteps; step++)
        {
            simTime = step * dt;

            // 1. Controller computes commanded steer angle
            double cmdSteer = steerController(simTime, _chain.State);

            // 2. Query ground slopes from terrain
            var tSlope = _terrain.GetSlopeAt(_chain.State.TractorE, _chain.State.TractorN, _chain.State.TractorHeadingRad);
            var iSlope = _terrain.GetSlopeAt(_chain.State.ImplementAxleE, _chain.State.ImplementAxleN, _chain.State.ImplementHeadingRad);
            GroundSlope? tankSlope = null;
            if (_chain.State.TankAxleE != 0.0 || _chain.State.TankAxleN != 0.0)
            {
                tankSlope = _terrain.GetSlopeAt(_chain.State.TankAxleE, _chain.State.TankAxleN, _chain.State.TankHeadingRad);
            }

            // 3. Advance kinematic chain with slip physics
            _chain.Step(dt, cmdSteer, speedMs, tSlope, iSlope, tankSlope);

            // 4. Generate multi-rate GNSS receiver fixes
            var (tFix, iFix) = _receiverSim.GenerateFixes(_chain, _terrain);

            // 5. Evaluate working point cross-track error
            double err = 0.0;
            if (referencePathDistance != null)
            {
                err = referencePathDistance(_chain.State.WorkingPointE, _chain.State.WorkingPointN);
            }
            errors.Add(Math.Abs(err));

            double implSlipDeg = Math.Abs(_chain.State.ImplementSlipRad * (180.0 / Math.PI));
            double tractorSlipDeg = Math.Abs(_chain.State.TractorRearSlipRad * (180.0 / Math.PI));
            sumSlipImpl += implSlipDeg;
            if (implSlipDeg > maxSlipImpl) maxSlipImpl = implSlipDeg;
            sumSlipTractor += tractorSlipDeg;
            if (tractorSlipDeg > maxSlipTractor) maxSlipTractor = tractorSlipDeg;

            double antLeanErr = iFix?.AntennaLeanErrorM ?? 0.0;
            if (antLeanErr > maxAntennaLeanErr) maxAntennaLeanErr = antLeanErr;

            if (collectTrace)
            {
                traceList!.Add(new SimulationStepTrace(
                    simTime,
                    _chain.State.TractorE,
                    _chain.State.TractorN,
                    _chain.State.TractorHeadingRad * (180.0 / Math.PI),
                    _chain.State.SteerAngleDeg,
                    _chain.State.ImplementAxleE,
                    _chain.State.ImplementAxleN,
                    _chain.State.ImplementHeadingRad * (180.0 / Math.PI),
                    _chain.State.WorkingPointE,
                    _chain.State.WorkingPointN,
                    err,
                    _chain.State.ImplementSlipRad * (180.0 / Math.PI),
                    _chain.State.TractorRearSlipRad * (180.0 / Math.PI),
                    _chain.State.SteeringEfficiencyEta,
                    tSlope.RollDeg,
                    iSlope.RollDeg,
                    antLeanErr));
            }
        }

        stopwatch.Stop();
        double wallSec = Math.Max(1e-6, stopwatch.Elapsed.TotalSeconds);
        double multiplier = durationSec / wallSec;

        // Statistics
        double meanErr = errors.Count > 0 ? errors.Average() : 0.0;
        double maxErr = errors.Count > 0 ? errors.Max() : 0.0;
        double p95Err = 0.0;
        if (errors.Count > 0)
        {
            var sorted = errors.OrderBy(e => e).ToList();
            int idx95 = (int)Math.Min(sorted.Count - 1, Math.Floor(sorted.Count * 0.95));
            p95Err = sorted[idx95];
        }

        var metrics = new SimulationRunMetrics(
            durationSec,
            wallSec,
            multiplier,
            totalSteps,
            meanErr,
            p95Err,
            maxErr,
            totalSteps > 0 ? (sumSlipImpl / totalSteps) : 0.0,
            maxSlipImpl,
            totalSteps > 0 ? (sumSlipTractor / totalSteps) : 0.0,
            maxSlipTractor,
            maxAntennaLeanErr);

        return (metrics, traceList);
    }
}
