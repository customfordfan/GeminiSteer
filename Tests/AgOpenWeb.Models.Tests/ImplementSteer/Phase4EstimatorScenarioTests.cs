// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 4 ("Estimator") Gate Verification Scenarios:
/// - Gate 1: Implement position 1.0 s ahead within 3.0 cm on straight passes across all linkage types,
///           update rates (10, 20, 50 Hz), side hills, loose ground / soil bias, and RTK sensor noise.
/// - Gate 2: Steering slip ratio eta within 5% of actual simulated sliding in loose dirt and sand.
/// </summary>
[TestFixture]
public class Phase4EstimatorScenarioTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double Gate1MaxErrorM = 0.030; // 3.0 cm
    private const double Gate2MaxEtaError = 0.050; // 5.0%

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
    public void Gate1_StraightPassAt12MphOn8DegSideHill4PercentGrade_OneSecondLookaheadWithin3Cm(
        ImplementLinkageType linkageType,
        int rateHz)
    {
        const double speedMs = 5.36448; // 12.0 mph field speed!
        var config = new KinematicChainConfig
        {
            LinkageType = linkageType,
            TractorHitchLength = 1.10,
            FrontHitchLength = 2.50,
            TankHitchLength = 2.50,
            TankRearHitch = 1.20,
            ImplementHitchLength = 3.50,
            ToolToPivot = 0.50
        };

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        // Planar 8 deg side hill + 4% downhill grade
        var terrain = new SouthwestIowaTerraceField
        {
            RidgeHeightM = 0.0,
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = 0.04
        };

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        double dt = sim.DeltaTimeSec;
        int lookaheadSteps = rateHz; // exact number of steps in 1.0 second
        int totalSteps = rateHz * 14; // 14 seconds (~75 m pass)

        var predictions = new ImplementLookaheadPose[totalSteps];
        var actualWorkingE = new double[totalSteps];
        var actualWorkingN = new double[totalSteps];

        for (int step = 0; step < totalSteps; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tankSlope = linkageType == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;

            chain.Step(dt, commandedSteerAngleDeg: 0.0, speedMs, tSlope, iSlope, tankSlope);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            SimulatedReceiverFix? fedImplFix = linkageType is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
                ? null // verify mounted implements meet 3 cm gate even WITHOUT an implement receiver!
                : iFix!.Value with { HeadingRad = 0.0 }; // position-only single receiver on jointed implement

            var snap = estimator.Update(tFix, fedImplFix, commandedSteerAngleDeg: 0.0);
            predictions[step] = snap.Lookahead1s;
            actualWorkingE[step] = chain.State.WorkingPointE;
            actualWorkingN[step] = chain.State.WorkingPointN;
        }

        // Compare prediction made at step k against true simulated working point at step (k + lookaheadSteps),
        // starting after 2.5 s initial settling onto the side hill
        int evalStartStep = (int)(2.5 * rateHz);
        int evalEndStep = totalSteps - lookaheadSteps;
        var lookaheadErrorsM = new List<double>(evalEndStep - evalStartStep);

        for (int k = evalStartStep; k < evalEndStep; k++)
        {
            int futureIdx = k + lookaheadSteps;
            double dE = predictions[k].WorkingPointE - actualWorkingE[futureIdx];
            double dN = predictions[k].WorkingPointN - actualWorkingN[futureIdx];
            lookaheadErrorsM.Add(Math.Sqrt(dE * dE + dN * dN));
        }

        double maxErrM = lookaheadErrorsM.Max();
        double p95ErrM = Percentile(lookaheadErrorsM, 0.95);

        Assert.That(p95ErrM, Is.LessThanOrEqualTo(Gate1MaxErrorM),
            $"[{linkageType} @ {rateHz} Hz] 95th-percentile 1s lookahead error ({p95ErrM * 100:F2} cm) exceeded 3.0 cm gate");
        Assert.That(maxErrM, Is.LessThanOrEqualTo(Gate1MaxErrorM),
            $"[{linkageType} @ {rateHz} Hz] Max 1s lookahead error ({maxErrM * 100:F2} cm) exceeded 3.0 cm gate");
    }

    [TestCase(10)]
    [TestCase(20)]
    [TestCase(50)]
    public void Gate1_StraightPassWithUnknownSandySoilBiasAndRtkNoise_OneSecondLookaheadWithin3Cm(int rateHz)
    {
        const double speedMs = 4.5; // ~10 mph
        var rng = new Random(8800 + rateHz);
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            TractorHitchLength = 1.15,
            ImplementHitchLength = 3.60,
            ToolToPivot = 0.50
        };

        // Unknown sandy ground + hidden soil draft bias (estimator only has nominal loam defaults!)
        var chain = new SlidingKinematicChain(config)
        {
            TractorSlipParams = new SlipParameters { Kg = 0.28, Kc = 0.012, Kp = 0.28, SoilBias = 0.015 },
            ImplementSlipParams = new SlipParameters
            {
                Kg = 0.52,
                Kc = 0.022,
                Kp = 0.55,
                SoilStiffness = 0.72,
                SoilBias = 0.028
            }
        };
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        double dt = sim.DeltaTimeSec;
        int lookaheadSteps = rateHz;
        int totalSteps = rateHz * 18; // 18 seconds

        var predictions = new ImplementLookaheadPose[totalSteps];
        var actualWorkingE = new double[totalSteps];
        var actualWorkingN = new double[totalSteps];

        for (int step = 0; step < totalSteps; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);

            chain.Step(dt, commandedSteerAngleDeg: 0.0, speedMs, tSlope, iSlope);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            // Inject realistic RTK horizontal noise (1.0 cm 1-sigma), heading noise (0.08 deg), and IMU roll noise (0.08 deg)
            var noisyTractorFix = tFix with
            {
                Easting = tFix.Easting + NextGaussian(rng, 0.010),
                Northing = tFix.Northing + NextGaussian(rng, 0.010),
                HeadingRad = ImplementJointGeometry.NormalizeAngle(tFix.HeadingRad + NextGaussian(rng, 0.08 * DegToRad)),
                RollRad = tFix.RollRad + NextGaussian(rng, 0.08 * DegToRad),
                SpeedMs = tFix.SpeedMs + NextGaussian(rng, 0.015)
            };

            var noisyImplFix = iFix!.Value with
            {
                Easting = iFix.Value.Easting + NextGaussian(rng, 0.010),
                Northing = iFix.Value.Northing + NextGaussian(rng, 0.010),
                HeadingRad = 0.0,
                RollRad = iFix.Value.RollRad + NextGaussian(rng, 0.08 * DegToRad)
            };

            var snap = estimator.Update(noisyTractorFix, noisyImplFix, commandedSteerAngleDeg: 0.0);
            predictions[step] = snap.Lookahead1s;
            actualWorkingE[step] = chain.State.WorkingPointE;
            actualWorkingN[step] = chain.State.WorkingPointN;
        }

        // Evaluate after 4.0 seconds of slip-learning settle time
        int evalStart = 4 * rateHz;
        int evalEnd = totalSteps - lookaheadSteps;
        var errors = new List<double>(evalEnd - evalStart);

        for (int k = evalStart; k < evalEnd; k++)
        {
            int futureIdx = k + lookaheadSteps;
            double dE = predictions[k].WorkingPointE - actualWorkingE[futureIdx];
            double dN = predictions[k].WorkingPointN - actualWorkingN[futureIdx];
            errors.Add(Math.Sqrt(dE * dE + dN * dN));
        }

        double p95ErrM = Percentile(errors, 0.95);
        double meanErrM = errors.Average();

        Assert.That(p95ErrM, Is.LessThanOrEqualTo(Gate1MaxErrorM),
            $"[Noisy Unknown Sand @ {rateHz} Hz] P95 1s lookahead error ({p95ErrM * 100:F2} cm, mean={meanErrM * 100:F2} cm) exceeded 3.0 cm gate");
    }

    [Test]
    public void Gate1_ClosedLoopLineHoldingOnSideHill_OneSecondLookaheadWithin3Cm()
    {
        const int rateHz = 20;
        const double speedMs = 5.0;
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new UniformSlopeSurface(8.0, fallDirectionDeg: 90.0);
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        double dt = sim.DeltaTimeSec;
        int lookaheadSteps = rateHz;
        int totalSteps = rateHz * 16;

        var predictions = new ImplementLookaheadPose[totalSteps];
        var actualWorkingE = new double[totalSteps];
        var actualWorkingN = new double[totalSteps];

        for (int step = 0; step < totalSteps; step++)
        {
            // Closed-loop steering controller holding working point onto AB line E = 0 on 8 deg side hill
            double wpCrossTrackE = chain.State.WorkingPointE;
            double headingErr = ImplementJointGeometry.WrapPi(chain.State.TractorHeadingRad);
            double cmdSteer = Math.Clamp((-wpCrossTrackE * 8.0 - headingErr * 28.0), -25.0, 25.0);

            var s = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            chain.Step(dt, cmdSteer, speedMs, s, s);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            var snap = estimator.Update(tFix, iFix!.Value with { HeadingRad = 0.0 }, commandedSteerAngleDeg: cmdSteer);
            predictions[step] = snap.Lookahead1s;
            actualWorkingE[step] = chain.State.WorkingPointE;
            actualWorkingN[step] = chain.State.WorkingPointN;
        }

        // Evaluate once line acquisition settles onto straight line (t >= 6.0 s)
        int evalStart = 6 * rateHz;
        int evalEnd = totalSteps - lookaheadSteps;
        var errors = new List<double>();
        for (int k = evalStart; k < evalEnd; k++)
        {
            int f = k + lookaheadSteps;
            double dE = predictions[k].WorkingPointE - actualWorkingE[f];
            double dN = predictions[k].WorkingPointN - actualWorkingN[f];
            errors.Add(Math.Sqrt(dE * dE + dN * dN));
        }

        double p95ErrM = Percentile(errors, 0.95);
        Assert.That(p95ErrM, Is.LessThanOrEqualTo(Gate1MaxErrorM),
            $"Closed-loop side-hill straight pass 1s lookahead P95 error ({p95ErrM * 100:F2} cm) exceeded 3.0 cm gate");
    }

    [TestCase(10, 0.70)]
    [TestCase(20, 0.70)]
    [TestCase(50, 0.70)]
    [TestCase(10, 0.78)]
    [TestCase(20, 0.78)]
    [TestCase(50, 0.78)]
    [TestCase(20, 0.86)]
    public void Gate2_SouthwestIowaTerraceInLooseSandWithNoise_EstimatesSteeringSlipEtaWithin5Percent(
        int rateHz,
        double trueSandyEta)
    {
        var rng = new Random(2026 + rateHz + (int)(trueSandyEta * 100));
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            Wheelbase = 2.88
        };

        var chain = new SlidingKinematicChain(config)
        {
            SteeringEfficiencyEta = trueSandyEta,
            TractorSlipParams = SlipParameters.SandyGround,
            ImplementSlipParams = SlipParameters.SandyGround
        };
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new SouthwestIowaTerraceField();
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });

        double dt = sim.DeltaTimeSec;
        int totalSteps = rateHz * 10; // 10 seconds driving curved terrace pass in loose sand

        for (int step = 0; step < totalSteps; step++)
        {
            double t = step * dt;
            // Drive an S-curve / terrace contour curve with realistic steering angles (8 to 14 deg)
            double cmdSteer = t < 5.0 ? 11.0 : -11.0;

            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, cmdSteer, speedMs: 4.0, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            var noisyTractorFix = tFix with
            {
                Easting = tFix.Easting + NextGaussian(rng, 0.012),
                Northing = tFix.Northing + NextGaussian(rng, 0.012),
                HeadingRad = ImplementJointGeometry.NormalizeAngle(tFix.HeadingRad + NextGaussian(rng, 0.10 * DegToRad)),
                RollRad = tFix.RollRad + NextGaussian(rng, 0.10 * DegToRad)
            };
            var noisyImplFix = iFix!.Value with
            {
                Easting = iFix.Value.Easting + NextGaussian(rng, 0.012),
                Northing = iFix.Value.Northing + NextGaussian(rng, 0.012),
                HeadingRad = 0.0
            };

            double noisyWas = chain.State.SteerAngleDeg + NextGaussian(rng, 0.12);
            estimator.Update(
                noisyTractorFix,
                noisyImplFix,
                commandedSteerAngleDeg: cmdSteer,
                wheelAngleSensorDeg: noisyWas);
        }

        double estEta = estimator.Current.SteeringEfficiencyEta;
        double absEtaErr = Math.Abs(estEta - trueSandyEta);
        double relEtaErr = absEtaErr / trueSandyEta;

        Assert.That(absEtaErr, Is.LessThanOrEqualTo(Gate2MaxEtaError),
            $"[{rateHz} Hz, trueEta={trueSandyEta:F2}] Abs eta error ({absEtaErr:P2}) exceeded 5% gate (got {estEta:F4})");
        Assert.That(relEtaErr, Is.LessThanOrEqualTo(Gate2MaxEtaError),
            $"[{rateHz} Hz, trueEta={trueSandyEta:F2}] Relative eta error ({relEtaErr:P2}) exceeded 5% gate (got {estEta:F4})");
        Assert.That(estimator.Current.SteeringSlip.IsLooseGroundDetected, Is.True);
    }

    [Test]
    public void FullPhase3Integration_BorrowedRollAndTerrainMap_AccurateTrackingOnTerraces()
    {
        var terrain = new SouthwestIowaTerraceField();
        var config = new KinematicChainConfig
        {
            LinkageType = ImplementLinkageType.Trailing,
            ImplementAntennaHeight = 2.00
        };

        // Build mapped FieldTerrainGrid from prior field passes
        var samples = new List<TerrainElevationSample>();
        for (double e = -16.0; e <= 32.0; e += 8.0)
        {
            for (double n = -10.0; n <= 90.0; n += 2.9)
            {
                var s = terrain.GetSlopeAt(e, n, 0.0);
                samples.Add(TerrainElevationSample.FromGroundPoseRad(e, n, s.ElevationM, 0.0, s.CrossSlopeRad, s.GradeRad));
            }
        }
        var terrainGrid = FieldTerrainGrid.FromPoints(samples);

        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 20)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };

        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = false
        });

        for (int step = 0; step < 300; step++) // 15 seconds at 3.5 m/s (~52.5 m)
        {
            double cmdSteer = 2.0 * Math.Sin(step * 0.05 * 0.25);
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);

            chain.Step(0.05, cmdSteer, 3.5, tSlope, iSlope);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            // Simulate raw implement receiver without a roll sensor (antenna physically leans with true terrain roll!)
            var (trueLeanAntE, trueLeanAntN) = chain.GetImplementAntennaPosition(iSlope.CrossSlopeRad);
            var rawUnrolledImplFix = iFix!.Value with
            {
                Easting = trueLeanAntE,
                Northing = trueLeanAntN,
                HeadingRad = 0.0,
                RollRad = 0.0,
                PitchRad = 0.0,
                RollSource = ImplementRollSource.None
            };

            estimator.Update(tFix, rawUnrolledImplFix, commandedSteerAngleDeg: cmdSteer, terrainMap: terrainGrid);
        }

        var snap = estimator.Current;
        Assert.That(snap.IsValid, Is.True);
        Assert.That(snap.ShouldDisengageAutoSteer, Is.False);
        Assert.That(snap.ActiveRollSource, Is.EqualTo(ImplementRollSource.BorrowedFromTractor));
        Assert.That(snap.OperatorWarningRequired, Is.True, "Borrowed roll must warn operator of reduced accuracy");
        Assert.That(estimator.MapCheckService.CurrentStatus, Is.EqualTo(MapHealthStatus.Healthy));

        double wpErr = Math.Sqrt(
            Math.Pow(snap.WorkingPointE - chain.State.WorkingPointE, 2) +
            Math.Pow(snap.WorkingPointN - chain.State.WorkingPointN, 2));
        Assert.That(wpErr, Is.LessThan(0.03),
            $"Borrowed-roll + terrain-grid working point error ({wpErr * 100:F2} cm) should beat 3 cm vs ~28 cm uncompensated");
    }

    [Test]
    public void Benchmark_50HzEstimatorAndLookahead_RunsWellOver100xRealTimeWithZeroFilterAllocations()
    {
        var config = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var chain = new SlidingKinematicChain(config);
        chain.Reset(0.0, 0.0, 0.0);

        var terrain = new SouthwestIowaTerraceField();
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 50);

        // Pre-generate 3,000 fixes (60 simulated seconds at 50 Hz) to time estimator + 1s lookahead purely
        const int totalSteps = 3000;
        var tractorFixes = new SimulatedReceiverFix[totalSteps];
        var implFixes = new SimulatedReceiverFix[totalSteps];
        var steers = new double[totalSteps];

        for (int i = 0; i < totalSteps; i++)
        {
            double cmd = 3.0 * Math.Sin(i * 0.02 * 0.2);
            steers[i] = cmd;
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, cmd, 4.0, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            tractorFixes[i] = tf;
            implFixes[i] = imf!.Value with { HeadingRad = 0.0 };
        }

        // Use NoOpTrackMemory to isolate pure EKF + SteeringSlipEstimator + Lookahead1s heap allocations
        var pureEstimator = new ImplementStateEstimator(
            config,
            new ImplementEstimatorOptions { HasDedicatedImplementRoll = true },
            trackMemory: NoOpTrackMemory.Instance);

        // Warm up JIT across both straight and excited-turn code paths
        for (int i = 0; i < 60; i++)
        {
            pureEstimator.Update(tractorFixes[i], implFixes[i], steers[i]);
        }

        var sw = Stopwatch.StartNew();
        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 60; i < totalSteps; i++)
        {
            pureEstimator.Update(tractorFixes[i], implFixes[i], steers[i]);
        }
        long bytesAfter = GC.GetAllocatedBytesForCurrentThread();
        sw.Stop();

        long allocatedBytes = bytesAfter - bytesBefore;
        double simDurationSec = (totalSteps - 60) * 0.02;
        double speedMultiplier = simDurationSec / Math.Max(1e-6, sw.Elapsed.TotalSeconds);

        Assert.That(allocatedBytes, Is.EqualTo(0),
            $"Expected zero heap allocations across {totalSteps - 60} EKF+Lookahead updates, allocated {allocatedBytes} B");
        Assert.That(speedMultiplier, Is.GreaterThanOrEqualTo(200.0),
            $"Expected estimator speed >= 200x real-time at 50 Hz, got {speedMultiplier:F1}x");
    }

    private sealed class NoOpTrackMemory : ITractorTrackMemory
    {
        public static readonly NoOpTrackMemory Instance = new();
        public int Count => 0;
        public int CurrentPassIndex => 0;
        public double TotalDistanceM => 0.0;
        public void Reset() { }
        public void StartNewPass() { }
        public void RecordPose(double easting, double northing, double headingRad, double rollRad, double pitchRad, double elevationM, long timestampMs, bool attitudeValid = true) { }
        public bool TryQueryAt(double easting, double northing, double queryHeadingRad, double maxSearchRadiusM, out TrackMemoryQueryResult result, double? maxTrailDistanceM = null, bool currentPassOnly = false)
        {
            result = default;
            return false;
        }
    }

    private static double Percentile(List<double> values, double percentile)
    {
        var sorted = values.OrderBy(v => v).ToList();
        int idx = (int)Math.Min(sorted.Count - 1, Math.Floor(sorted.Count * percentile));
        return sorted[idx];
    }

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2) * stdDev;
    }
}
