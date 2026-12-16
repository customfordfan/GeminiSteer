// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 5 ("MPC on lines") End-to-End Verification &amp; Gate Suite:
/// - Gate 1: Every MPC solve completes in &lt; 2.0 ms with zero heap allocations.
/// - Gate 2: Beats tractor-only Pure Pursuit guidance on implement working-point accuracy across
///           every scenario (flat, 8 deg side hills, 4% downhill grades, R = 40 m terrace curves,
///           loose sandy ground with steering washout) and every fix rate (10, 20, 50 Hz) and
///           all 4 implement linkage types.
/// - Proposed Targets:
///   * 8 deg side hill, straight, 12 mph: working-point P95 error &lt;= 5.0 cm.
///   * Terrace curve R = 40 m, 8 deg side hill, 4% downhill, 12 mph: P95 &lt;= 10.0 cm,
///     worst curve entry/exit error &lt;= 15.0 cm.
/// </summary>
[TestFixture]
public class Phase5MpcScenarioTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double Speed12MphMs = 5.36448; // 12.0 mph

    private sealed record ComparisonOutcome(
        double MpcP95ErrorM,
        double MpcMaxErrorM,
        double MpcMeanErrorM,
        double BaselineP95ErrorM,
        double BaselineMaxErrorM,
        double BaselineMeanErrorM,
        double MaxTractorOffsetM,
        double MaxSolveTimeMs,
        double MeanSolveTimeMs,
        double MpcEntryExitWorstErrorM);

    // =========================================================================
    // 1. SOLVE TIME (< 2 ms) & ZERO-ALLOCATION GATE
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void Gate_SolveTimeAndAllocations_50HzOnCurvedTerrace_Under2MsAndZeroHeapAllocations(
        ImplementLinkageType linkageType)
    {
        var config = CreateStandardConfig(linkageType);
        var path = BuildStraightCurveStraightTerracePath(straightLeadM: 35.0, radiusM: 40.0, arcAngleDeg: 90.0, straightExitM: 35.0);
        var terrain = new SouthwestIowaTerraceField();

        var chain = new SlidingKinematicChain(config);
        var startSample = path.SampleAtTravelStation(2.0);
        chain.Reset(startSample.Easting, startSample.Northing, startSample.HeadingRad);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 50);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });
        var mpc = new ImplementLineMpcController(config);

        const int warmupSteps = 40;
        const int timedSteps = 600; // 12 seconds at 50 Hz
        double cmdSteer = 0.0;

        for (int i = 0; i < warmupSteps; i++)
        {
            StepRig(chain, terrain, sim, estimator, 0.02, Speed12MphMs, cmdSteer, linkageType, out var snap);
            cmdSteer = mpc.Solve(snap, path, 0.02, estimator.TrackMemory).CommandedSteerAngleDeg;
        }

        // Pre-record snapshots to measure pure MPC Solve allocations and latency in isolation
        var snapshots = new ImplementEstimatorSnapshot[timedSteps];
        for (int i = 0; i < timedSteps; i++)
        {
            StepRig(chain, terrain, sim, estimator, 0.02, Speed12MphMs, cmdSteer, linkageType, out var snap);
            snapshots[i] = snap;
            cmdSteer = mpc.Solve(snap, path, 0.02, estimator.TrackMemory).CommandedSteerAngleDeg;
        }

        mpc.Reset();
        // Warm up past .NET Dynamic PGO Tier-1 compilation threshold (60+ calls) so JIT compilation is not timed
        for (int i = 0; i < 80; i++)
        {
            mpc.Solve(snapshots[i], path, 0.02, estimator.TrackMemory);
        }

        var solveTimesMs = new double[timedSteps - 80];
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 80; i < timedSteps; i++)
        {
            var res = mpc.Solve(snapshots[i], path, 0.02, estimator.TrackMemory);
            solveTimesMs[i - 80] = res.SolveTimeMs;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        long allocatedBytes = allocAfter - allocBefore;
        double meanMs = solveTimesMs.Average();
        double p99Ms = Percentile(solveTimesMs, 0.99);
        double maxMs = solveTimesMs.Max();

        Assert.That(allocatedBytes, Is.EqualTo(0),
            $"[{linkageType}] Expected 0 heap bytes allocated in MPC Solve(), got {allocatedBytes} B");
        Assert.That(meanMs, Is.LessThan(2.0),
            $"[{linkageType}] Mean solve time {meanMs:F3} ms exceeded 2.0 ms gate");
        Assert.That(p99Ms, Is.LessThan(2.0),
            $"[{linkageType}] P99 solve time {p99Ms:F3} ms exceeded 2.0 ms gate");
        Assert.That(maxMs, Is.LessThan(2.0),
            $"[{linkageType}] Max solve time {maxMs:F3} ms exceeded 2.0 ms gate");
    }

    // =========================================================================
    // 2. STRAIGHT 8° SIDE HILL + 4% DOWNHILL AT 12 MPH (ALL 4 TYPES x 10/20/50 HZ)
    //    Target: P95 <= 5.0 cm AND beats tractor-only guidance in every run
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 10)]
    [TestCase(ImplementLinkageType.FrontMounted, 20)]
    [TestCase(ImplementLinkageType.FrontMounted, 50)]
    [TestCase(ImplementLinkageType.RearMounted, 10)]
    [TestCase(ImplementLinkageType.RearMounted, 20)]
    [TestCase(ImplementLinkageType.RearMounted, 50)]
    [TestCase(ImplementLinkageType.Trailing, 10)]
    [TestCase(ImplementLinkageType.Trailing, 20)]
    [TestCase(ImplementLinkageType.Trailing, 50)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 10)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50)]
    public void Straight8DegSideHill4PercentDownhillAt12Mph_AllTypesAndRates_Within5CmAndBeatsTractorOnly(
        ImplementLinkageType linkageType,
        int rateHz)
    {
        var config = CreateStandardConfig(linkageType);
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, headingRad: 0.0);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04, // -0.04 so traveling North (heading 0) descends 4% downhill!
            RidgeHeightM = 0.0
        };

        var outcome = RunSideBySideScenario(
            config,
            path,
            terrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 22.0,
            settleSec: 6.0);

        Assert.That(outcome.MpcP95ErrorM, Is.LessThanOrEqualTo(0.050),
            $"[{linkageType} @ {rateHz} Hz] MPC P95 error ({outcome.MpcP95ErrorM * 100:F2} cm) exceeded 5.0 cm target");
        Assert.That(outcome.MpcP95ErrorM, Is.LessThan(outcome.BaselineP95ErrorM),
            $"[{linkageType} @ {rateHz} Hz] MPC P95 ({outcome.MpcP95ErrorM * 100:F2} cm) did not beat tractor-only ({outcome.BaselineP95ErrorM * 100:F2} cm)");
        Assert.That(outcome.MeanSolveTimeMs, Is.LessThan(2.0));
    }

    // =========================================================================
    // 3. TERRACE CURVE R = 40 m, 8° SIDE HILL, 4% DOWNHILL AT 12 MPH
    //    Targets: P95 <= 10 cm, Entry/Exit Worst <= 15 cm, Beats Tractor-Only
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 10)]
    [TestCase(ImplementLinkageType.FrontMounted, 20)]
    [TestCase(ImplementLinkageType.FrontMounted, 50)]
    [TestCase(ImplementLinkageType.RearMounted, 10)]
    [TestCase(ImplementLinkageType.RearMounted, 20)]
    [TestCase(ImplementLinkageType.RearMounted, 50)]
    [TestCase(ImplementLinkageType.Trailing, 10)]
    [TestCase(ImplementLinkageType.Trailing, 20)]
    [TestCase(ImplementLinkageType.Trailing, 50)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 10)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50)]
    public void TerraceCurveR40m_8DegSideHill4PercentDownhillAt12Mph_MeetsCurveAndEntryExitTargetsAndBeatsBaseline(
        ImplementLinkageType linkageType,
        int rateHz)
    {
        var config = CreateStandardConfig(linkageType);
        const double leadM = 45.0;
        const double radiusM = 40.0;
        const double arcDeg = 75.0; // ~52.4 m curve arc
        const double exitM = 45.0;
        double arcLenM = radiusM * (arcDeg * DegToRad);

        var path = BuildStraightCurveStraightTerracePath(leadM, radiusM, arcDeg, exitM);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var outcome = RunSideBySideScenario(
            config,
            path,
            terrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 25.0,
            settleSec: 5.5,
            curveEntryStationM: leadM,
            curveExitStationM: leadM + arcLenM);

        Assert.That(outcome.MpcP95ErrorM, Is.LessThanOrEqualTo(0.100),
            $"[{linkageType} @ {rateHz} Hz] Terrace curve P95 error ({outcome.MpcP95ErrorM * 100:F2} cm) exceeded 10.0 cm target");
        Assert.That(outcome.MpcEntryExitWorstErrorM, Is.LessThanOrEqualTo(0.150),
            $"[{linkageType} @ {rateHz} Hz] Worst curve entry/exit error ({outcome.MpcEntryExitWorstErrorM * 100:F2} cm) exceeded 15.0 cm target");
        Assert.That(outcome.MpcP95ErrorM, Is.LessThan(outcome.BaselineP95ErrorM),
            $"[{linkageType} @ {rateHz} Hz] MPC P95 ({outcome.MpcP95ErrorM * 100:F2} cm) must beat tractor-only ({outcome.BaselineP95ErrorM * 100:F2} cm)");
    }

    // =========================================================================
    // 4. FLAT GROUND CURVES (ALL 4 TYPES x 10/20/50 HZ)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 10)]
    [TestCase(ImplementLinkageType.FrontMounted, 20)]
    [TestCase(ImplementLinkageType.FrontMounted, 50)]
    [TestCase(ImplementLinkageType.RearMounted, 10)]
    [TestCase(ImplementLinkageType.RearMounted, 20)]
    [TestCase(ImplementLinkageType.RearMounted, 50)]
    [TestCase(ImplementLinkageType.Trailing, 10)]
    [TestCase(ImplementLinkageType.Trailing, 20)]
    [TestCase(ImplementLinkageType.Trailing, 50)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 10)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50)]
    public void FlatGroundR40mCurve_AllTypesAndRates_BeatsTractorOnlyGuidance(
        ImplementLinkageType linkageType,
        int rateHz)
    {
        var config = CreateStandardConfig(linkageType);
        var path = BuildStraightCurveStraightTerracePath(40.0, 40.0, 75.0, 40.0);
        var flatTerrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 0.0,
            DownhillGradeRatio = 0.0,
            RidgeHeightM = 0.0
        };

        var outcome = RunSideBySideScenario(
            config,
            path,
            flatTerrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 24.0,
            settleSec: 4.5);

        double flatCurveTargetM = linkageType == ImplementLinkageType.TowBetweenTractor ? 0.095 : 0.060;
        Assert.That(outcome.MpcP95ErrorM, Is.LessThan(outcome.BaselineP95ErrorM),
            $"[{linkageType} @ {rateHz} Hz Flat Curve] MPC P95 ({outcome.MpcP95ErrorM * 100:F2} cm) must beat tractor-only ({outcome.BaselineP95ErrorM * 100:F2} cm)");
        Assert.That(outcome.MpcP95ErrorM, Is.LessThanOrEqualTo(flatCurveTargetM),
            $"[{linkageType} @ {rateHz} Hz Flat Curve] Expected P95 <= {flatCurveTargetM * 100:F1} cm, got {outcome.MpcP95ErrorM * 100:F2} cm");
    }

    // =========================================================================
    // 5. LOOSE SANDY GROUND + FRONT TIRE WASHOUT (eta = 0.76) + SOIL BIAS + NOISE
    //    (ALL 4 TYPES x 10/20/50 HZ)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted, 10)]
    [TestCase(ImplementLinkageType.FrontMounted, 20)]
    [TestCase(ImplementLinkageType.FrontMounted, 50)]
    [TestCase(ImplementLinkageType.RearMounted, 10)]
    [TestCase(ImplementLinkageType.RearMounted, 20)]
    [TestCase(ImplementLinkageType.RearMounted, 50)]
    [TestCase(ImplementLinkageType.Trailing, 10)]
    [TestCase(ImplementLinkageType.Trailing, 20)]
    [TestCase(ImplementLinkageType.Trailing, 50)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 10)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 20)]
    [TestCase(ImplementLinkageType.TowBetweenTractor, 50)]
    public void LooseSandyGroundWithFrontWashoutAndSoilBias_AllTypesAndRates_BeatsTractorOnlyGuidance(
        ImplementLinkageType linkageType,
        int rateHz)
    {
        var config = CreateStandardConfig(linkageType);
        var path = BuildStraightCurveStraightTerracePath(45.0, 45.0, 60.0, 40.0);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var sandyTractor = SlipParameters.SandyGround with { Kg = 0.28, Kc = 0.014, Kp = 0.28, SoilBias = 0.015 };
        var sandyTool = SlipParameters.SandyGround with { SoilBias = 0.025 };

        var outcome = RunSideBySideScenario(
            config,
            path,
            terrain,
            rateHz: rateHz,
            speedMs: 4.5, // ~10 mph in heavy loose sand
            durationSec: 28.0,
            settleSec: 7.0,
            trueSteeringEta: 0.76,
            trueTractorSlip: sandyTractor,
            trueTankSlip: sandyTool,
            trueImplementSlip: sandyTool,
            injectRtkNoise: true);

        Assert.That(outcome.MpcP95ErrorM, Is.LessThan(outcome.BaselineP95ErrorM),
            $"[{linkageType} @ {rateHz} Hz Loose Sand] MPC P95 ({outcome.MpcP95ErrorM * 100:F2} cm) must beat tractor-only ({outcome.BaselineP95ErrorM * 100:F2} cm)");
    }

    // =========================================================================
    // 6. UNCONSTRAINED TRACTOR UPHILL CRABBING ON STEEP SANDY SIDE HILL & CURVE
    // =========================================================================

    [TestCase(10)]
    [TestCase(20)]
    [TestCase(50)]
    public void UnconstrainedTractorCrab_SteepSandySideHillAndCurve_FreelyStepsUphillToHoldImplementOnLine(
        int rateHz)
    {
        var config = CreateStandardConfig(ImplementLinkageType.Trailing);
        var path = BuildStraightCurveStraightTerracePath(40.0, 40.0, 60.0, 35.0);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var sandyTractor = SlipParameters.SandyGround with { Kg = 0.26 };
        var outcome = RunSideBySideScenario(
            config,
            path,
            terrain,
            rateHz: rateHz,
            speedMs: 4.8,
            durationSec: 24.0,
            settleSec: 5.0,
            trueSteeringEta: 0.82,
            trueTractorSlip: sandyTractor,
            trueImplementSlip: SlipParameters.SandyGround,
            controllerTractorSlip: sandyTractor,
            controllerImplementSlip: SlipParameters.SandyGround);

        Assert.That(outcome.MaxTractorOffsetM, Is.GreaterThan(0.45),
            $"[{rateHz} Hz] Without an off-line wall, tractor should freely step > 0.45 m uphill/outside curve (got {outcome.MaxTractorOffsetM:F3} m)");
        Assert.That(outcome.MpcP95ErrorM, Is.LessThanOrEqualTo(0.080),
            $"[{rateHz} Hz] Unconstrained MPC P95 ({outcome.MpcP95ErrorM * 100:F2} cm) should keep implement closely on line");
        Assert.That(outcome.MpcP95ErrorM, Is.LessThan(outcome.BaselineP95ErrorM * 0.25),
            $"[{rateHz} Hz] Unconstrained MPC must dramatically beat tractor-only guidance");
    }

    // =========================================================================
    // 7. TRACTOR-TRACK WHEEL SLOPE PREVIEW VERIFICATION ON TERRACE RIDGES
    // =========================================================================

    [Test]
    public void WheelTrackSlopePreview_CrossingRollingSouthwestIowaTerraces_UsesTrackMemoryAndImprovesAccuracy()
    {
        var config = CreateStandardConfig(ImplementLinkageType.Trailing) with
        {
            ImplementHitchLength = 4.50,
            ToolToPivot = 0.80
        };
        var path = GuidanceLinePreview.FromABLine(0.0, 0.0, headingRad: 0.0);

        // Steep rolling terrace berms crossing oblique to travel so cross-slope swings rapidly every 22 m
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 7.0,
            DownhillGradeRatio = -0.03,
            RidgeHeightM = 0.95,
            TerraceSpacingM = 28.0,
            TerraceCenterE = 25.0,
            TerraceCenterN = 40.0
        };

        // Run WITH tractor-track slope preview (Phase 5 standard)
        var withTrackPreview = RunSingleController(
            config, path, terrain, rateHz: 20, speedMs: 5.0, durationSec: 24.0, settleSec: 4.0,
            useMpc: true, passTrackMemoryToMpc: true,
            trueSteeringEta: 1.0, null, null, null, injectRtkNoise: false,
            null, null, out bool usedTrackMem);

        // Run WITHOUT tractor-track slope preview (passing null trackMemory)
        var withoutTrackPreview = RunSingleController(
            config, path, terrain, rateHz: 20, speedMs: 5.0, durationSec: 24.0, settleSec: 4.0,
            useMpc: true, passTrackMemoryToMpc: false,
            trueSteeringEta: 1.0, null, null, null, injectRtkNoise: false,
            null, null, out bool usedWhenDisabled);

        var baseline = RunSingleController(
            config, path, terrain, rateHz: 20, speedMs: 5.0, durationSec: 24.0, settleSec: 4.0,
            useMpc: false, passTrackMemoryToMpc: false,
            trueSteeringEta: 1.0, null, null, null, injectRtkNoise: false,
            null, null, out _);

        Assert.That(usedTrackMem, Is.True, "MPC must actively query tractor wheel-track memory ahead of implement");
        Assert.That(usedWhenDisabled, Is.False);
        Assert.That(withTrackPreview.P95ErrorM, Is.LessThan(withoutTrackPreview.P95ErrorM),
            $"Wheel-track slope preview P95 ({withTrackPreview.P95ErrorM * 100:F2} cm) should beat blind-implement slope ({withoutTrackPreview.P95ErrorM * 100:F2} cm)");
        Assert.That(withTrackPreview.P95ErrorM, Is.LessThan(baseline.P95ErrorM * 0.35),
            "MPC with wheel-track preview must dramatically beat tractor-only guidance on rolling terraces");
    }

    [Test]
    public void BorrowedRollWithoutImplementImu_OnSideHillCurve_StillBeatsTractorOnlyGuidance()
    {
        var config = CreateStandardConfig(ImplementLinkageType.Trailing);
        var path = BuildStraightCurveStraightTerracePath(40.0, 45.0, 60.0, 40.0);
        var terrain = new SouthwestIowaTerraceField();

        var chainMpc = new SlidingKinematicChain(config);
        var start = path.SampleAtTravelStation(2.0);
        chainMpc.Reset(start.Easting, start.Northing, start.HeadingRad);

        var simMpc = new MultiRateReceiverSimulator(config, updateRateHz: 20)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };
        var estMpc = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = false
        });
        var mpc = new ImplementLineMpcController(config);

        double dt = simMpc.DeltaTimeSec;
        int totalSteps = 20 * 24;
        int settleSteps = 20 * 5;
        double cmd = 0.0;
        var mpcErrors = new List<double>();

        for (int s = 0; s < totalSteps; s++)
        {
            var tSlope = terrain.GetSlopeAt(chainMpc.State.TractorE, chainMpc.State.TractorN, chainMpc.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chainMpc.State.ImplementAxleE, chainMpc.State.ImplementAxleN, chainMpc.State.ImplementHeadingRad);
            chainMpc.Step(dt, cmd, 4.5, tSlope, iSlope);

            var (tFix, iFix) = simMpc.GenerateFixes(chainMpc, terrain);
            var (trueAntE, trueAntN) = chainMpc.GetImplementAntennaPosition(iSlope.CrossSlopeRad);
            var unrolledImplFix = iFix!.Value with
            {
                Easting = trueAntE,
                Northing = trueAntN,
                HeadingRad = 0.0,
                RollRad = 0.0,
                PitchRad = 0.0,
                RollSource = ImplementRollSource.None
            };

            var snap = estMpc.Update(tFix, unrolledImplFix, commandedSteerAngleDeg: cmd);
            var res = mpc.Solve(snap, path, dt, estMpc.TrackMemory);
            cmd = res.CommandedSteerAngleDeg;

            if (s >= settleSteps)
            {
                var wpProj = path.Project(chainMpc.State.WorkingPointE, chainMpc.State.WorkingPointN);
                mpcErrors.Add(Math.Abs(wpProj.SignedCrossTrackM));
            }
        }

        var baseline = RunSingleController(
            config, path, terrain, rateHz: 20, speedMs: 4.5, durationSec: 24.0, settleSec: 5.0,
            useMpc: false, passTrackMemoryToMpc: false,
            1.0, null, null, null, false, null, null, out _);

        double mpcP95 = Percentile(mpcErrors, 0.95);
        Assert.That(mpcP95, Is.LessThan(baseline.P95ErrorM * 0.45),
            $"Borrowed-roll MPC P95 ({mpcP95 * 100:F2} cm) must beat tractor-only ({baseline.P95ErrorM * 100:F2} cm)");
    }

    // =========================================================================
    // SIMULATION HARNESS HELPERS
    // =========================================================================

    private static KinematicChainConfig CreateStandardConfig(ImplementLinkageType linkageType)
    {
        return new KinematicChainConfig
        {
            LinkageType = linkageType,
            Wheelbase = 2.88,
            TractorHitchLength = 1.10,
            FrontHitchLength = 2.50,
            TankHitchLength = 2.50,
            TankRearHitch = 1.20,
            ImplementHitchLength = 3.50,
            ToolToPivot = 0.50,
            ImplementOffset = linkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
                ? 0.0
                : 0.0,
            MaxSteerAngleDeg = 40.0,
            SteerRateLimitDegS = 45.0,
            SteerLagSeconds = 0.10
        };
    }

    private static GuidanceLinePreview BuildStraightCurveStraightTerracePath(
        double straightLeadM,
        double radiusM,
        double arcAngleDeg,
        double straightExitM)
    {
        const double stepM = 1.0;
        var pts = new List<Vec3>();

        // 1. Straight Northbound lead from (0, 0) to (0, straightLeadM)
        int leadSteps = Math.Max(2, (int)Math.Round(straightLeadM / stepM));
        for (int i = 0; i <= leadSteps; i++)
        {
            double n = straightLeadM * i / leadSteps;
            pts.Add(new Vec3(0.0, n, 0.0));
        }

        // 2. Clockwise right turn of radiusM centered at (radiusM, straightLeadM)
        double totalArcRad = arcAngleDeg * DegToRad;
        double arcLenM = radiusM * totalArcRad;
        int arcSteps = Math.Max(4, (int)Math.Round(arcLenM / stepM));
        for (int i = 1; i <= arcSteps; i++)
        {
            double phi = totalArcRad * i / arcSteps;
            double e = radiusM * (1.0 - Math.Cos(phi));
            double n = straightLeadM + radiusM * Math.Sin(phi);
            pts.Add(new Vec3(e, n, phi));
        }

        // 3. Tangent straight exit along heading totalArcRad
        double endArcE = pts[^1].Easting;
        double endArcN = pts[^1].Northing;
        double sinEnd = Math.Sin(totalArcRad);
        double cosEnd = Math.Cos(totalArcRad);
        int exitSteps = Math.Max(2, (int)Math.Round(straightExitM / stepM));
        for (int i = 1; i <= exitSteps; i++)
        {
            double s = straightExitM * i / exitSteps;
            pts.Add(new Vec3(endArcE + s * sinEnd, endArcN + s * cosEnd, totalArcRad));
        }

        return GuidanceLinePreview.FromCurve(pts, isClosed: false);
    }

    private static ComparisonOutcome RunSideBySideScenario(
        KinematicChainConfig config,
        GuidanceLinePreview path,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double durationSec,
        double settleSec,
        double trueSteeringEta = 1.0,
        SlipParameters? trueTractorSlip = null,
        SlipParameters? trueTankSlip = null,
        SlipParameters? trueImplementSlip = null,
        bool injectRtkNoise = false,
        double? curveEntryStationM = null,
        double? curveExitStationM = null,
        SlipParameters? controllerTractorSlip = null,
        SlipParameters? controllerImplementSlip = null)
    {
        var mpcRun = RunSingleController(
            config, path, terrain, rateHz, speedMs, durationSec, settleSec,
            useMpc: true, passTrackMemoryToMpc: true,
            trueSteeringEta, trueTractorSlip, trueTankSlip, trueImplementSlip, injectRtkNoise,
            curveEntryStationM, curveExitStationM, out _,
            controllerTractorSlip, controllerImplementSlip);

        var ppRun = RunSingleController(
            config, path, terrain, rateHz, speedMs, durationSec, settleSec,
            useMpc: false, passTrackMemoryToMpc: false,
            trueSteeringEta, trueTractorSlip, trueTankSlip, trueImplementSlip, injectRtkNoise,
            curveEntryStationM, curveExitStationM, out _,
            controllerTractorSlip, controllerImplementSlip);

        return new ComparisonOutcome(
            mpcRun.P95ErrorM,
            mpcRun.MaxErrorM,
            mpcRun.MeanErrorM,
            ppRun.P95ErrorM,
            ppRun.MaxErrorM,
            ppRun.MeanErrorM,
            mpcRun.MaxTractorOffsetM,
            mpcRun.MaxSolveMs,
            mpcRun.MeanSolveMs,
            mpcRun.EntryExitWorstM);
    }

    private static (
        double P95ErrorM,
        double MaxErrorM,
        double MeanErrorM,
        double MaxTractorOffsetM,
        double MaxSolveMs,
        double MeanSolveMs,
        double EntryExitWorstM) RunSingleController(
        KinematicChainConfig config,
        GuidanceLinePreview sharedPath,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double durationSec,
        double settleSec,
        bool useMpc,
        bool passTrackMemoryToMpc,
        double trueSteeringEta,
        SlipParameters? trueTractorSlip,
        SlipParameters? trueTankSlip,
        SlipParameters? trueImplementSlip,
        bool injectRtkNoise,
        double? curveEntryStationM,
        double? curveExitStationM,
        out bool everUsedTrackMemory,
        SlipParameters? controllerTractorSlip = null,
        SlipParameters? controllerImplementSlip = null)
    {
        everUsedTrackMemory = false;
        sharedPath.UnlockTravelDirection();
        sharedPath.SetTravelDirection(forward: true);

        var startSample = sharedPath.SampleAtTravelStation(10.0);
        var chain = new SlidingKinematicChain(config)
        {
            SteeringEfficiencyEta = trueSteeringEta,
            TractorSlipParams = trueTractorSlip ?? SlipParameters.NominalTractorRear,
            TankSlipParams = trueTankSlip ?? SlipParameters.NominalTrailingTool,
            ImplementSlipParams = trueImplementSlip ?? SlipParameters.NominalTrailingTool
        };
        chain.Reset(startSample.Easting, startSample.Northing, startSample.HeadingRad);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            TractorSlipParams = controllerTractorSlip ?? SlipParameters.NominalTractorRear,
            ImplementSlipParams = controllerImplementSlip ?? SlipParameters.NominalTrailingTool
        });

        var mpc = new ImplementLineMpcController(config, new ImplementMpcOptions
        {
            TractorSlipParams = controllerTractorSlip ?? SlipParameters.NominalTractorRear,
            ImplementSlipParams = controllerImplementSlip ?? SlipParameters.NominalTrailingTool
        });
        var purePursuit = new PurePursuitLineModel(config);

        double dt = sim.DeltaTimeSec;
        int totalSteps = (int)Math.Ceiling(durationSec / dt);
        int settleSteps = (int)Math.Ceiling(settleSec / dt);

        var rng = new Random(5050 + rateHz + (int)config.LinkageType * 100);
        var errors = new List<double>(totalSteps);
        var solveTimes = new List<double>(totalSteps);
        double maxTractorAbs = 0.0;
        double worstEntryExitErr = 0.0;
        double cmdSteerDeg = 0.0;

        for (int step = 0; step < totalSteps; step++)
        {
            StepRig(
                chain, terrain, sim, estimator, dt, speedMs, cmdSteerDeg, config.LinkageType,
                out var snap, injectRtkNoise ? rng : null);

            if (useMpc)
            {
                var res = mpc.Solve(
                    snap,
                    sharedPath,
                    dt,
                    passTrackMemoryToMpc ? estimator.TrackMemory : null);
                cmdSteerDeg = res.CommandedSteerAngleDeg;
                solveTimes.Add(res.SolveTimeMs);
                if (res.UsedTractorTrackSlopePreview) everUsedTrackMemory = true;
            }
            else
            {
                var ppRes = purePursuit.Compute(snap, sharedPath, dt);
                cmdSteerDeg = ppRes.CommandedSteerAngleDeg;
            }

            var trueTractorProj = sharedPath.Project(chain.State.TractorE, chain.State.TractorN);
            var trueWpProj = sharedPath.Project(chain.State.WorkingPointE, chain.State.WorkingPointN);

            double absTractor = Math.Abs(trueTractorProj.SignedCrossTrackM);
            if (absTractor > maxTractorAbs) maxTractorAbs = absTractor;

            if (step >= settleSteps)
            {
                double absWp = Math.Abs(trueWpProj.SignedCrossTrackM);
                errors.Add(absWp);

                if (curveEntryStationM.HasValue && Math.Abs(trueWpProj.StationM - curveEntryStationM.Value) <= 8.0)
                {
                    if (absWp > worstEntryExitErr) worstEntryExitErr = absWp;
                }

                if (curveExitStationM.HasValue && Math.Abs(trueWpProj.StationM - curveExitStationM.Value) <= 8.0)
                {
                    if (absWp > worstEntryExitErr) worstEntryExitErr = absWp;
                }
            }
        }

        double p95 = Percentile(errors, 0.95);
        double maxE = errors.Max();
        double meanE = errors.Average();
        double maxSolve = solveTimes.Count > 0 ? solveTimes.Max() : 0.0;
        double meanSolve = solveTimes.Count > 0 ? solveTimes.Average() : 0.0;

        return (p95, maxE, meanE, maxTractorAbs, maxSolve, meanSolve, worstEntryExitErr);
    }

    private static void StepRig(
        SlidingKinematicChain chain,
        ITerrainSurface terrain,
        MultiRateReceiverSimulator sim,
        ImplementStateEstimator estimator,
        double dt,
        double speedMs,
        double cmdSteerDeg,
        ImplementLinkageType linkageType,
        out ImplementEstimatorSnapshot snapshot,
        Random? noiseRng = null)
    {
        var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
        var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
        GroundSlope? tankSlope = linkageType == ImplementLinkageType.TowBetweenTractor
            ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
            : null;

        chain.Step(dt, cmdSteerDeg, speedMs, tSlope, iSlope, tankSlope);
        var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

        double? wasDeg = chain.State.SteerAngleDeg;
        if (noiseRng is not null)
        {
            tFix = tFix with
            {
                Easting = tFix.Easting + NextGaussian(noiseRng, 0.010),
                Northing = tFix.Northing + NextGaussian(noiseRng, 0.010),
                HeadingRad = ImplementJointGeometry.NormalizeAngle(tFix.HeadingRad + NextGaussian(noiseRng, 0.08 * DegToRad)),
                RollRad = tFix.RollRad + NextGaussian(noiseRng, 0.08 * DegToRad),
                SpeedMs = tFix.SpeedMs + NextGaussian(noiseRng, 0.015)
            };
            wasDeg = chain.State.SteerAngleDeg + NextGaussian(noiseRng, 0.10);
        }

        SimulatedReceiverFix? fedImplFix = null;
        if (linkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
        {
            var val = iFix!.Value with { HeadingRad = 0.0 };
            if (noiseRng is not null)
            {
                val = val with
                {
                    Easting = val.Easting + NextGaussian(noiseRng, 0.010),
                    Northing = val.Northing + NextGaussian(noiseRng, 0.010),
                    RollRad = val.RollRad + NextGaussian(noiseRng, 0.08 * DegToRad)
                };
            }
            fedImplFix = val;
        }

        snapshot = estimator.Update(
            tFix,
            fedImplFix,
            commandedSteerAngleDeg: cmdSteerDeg,
            wheelAngleSensorDeg: wasDeg);
    }

    private static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        int idx = (int)Math.Min(sorted.Length - 1, Math.Floor(sorted.Length * percentile));
        return sorted[idx];
    }

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2) * stdDev;
    }
}
