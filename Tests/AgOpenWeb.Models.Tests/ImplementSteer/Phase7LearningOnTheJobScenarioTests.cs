// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.ImplementSteer;

namespace AgOpenWeb.Models.Tests.ImplementSteer;

/// <summary>
/// Phase 7 ("Learning on the job") End-to-End Verification &amp; Gate Suite:
/// - Gate 1: Online linear model closes most of the gap between unlearned nominal physics and
///           hidden ground truth within one simulated field across all 4 linkage types and 10/20/50 Hz.
/// - Gate 2: Badly steering tractor (hunting oscillations, WAS bias, sluggish actuator, severe
///           front washout) leaves the implement slip model uncorrupted.
/// - Gate 3: Swapping rigs loads the matching persisted (tractor, implement) pairing profile cleanly
///           and falls back to out-of-the-box physics on undriven combinations.
/// - Gate 4: Full 50 Hz closed-loop learning + estimation + MPC solve runs in &lt; 2.0 ms with 0 heap bytes allocated.
/// </summary>
[TestFixture]
public class Phase7LearningOnTheJobScenarioTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double Speed12MphMs = 5.36448;

    public enum TractorFaultMode
    {
        ViolentSteeringHunting = 0,
        ConstantWasBias = 1,
        SluggishActuator = 2,
        SevereFrontWashout = 3
    }

    private sealed record RunMetrics(
        double P95ErrorM,
        double RmsErrorM,
        double MeanSolveMs,
        double MaxSolveMs);

    // =========================================================================
    // GATE 1: CLOSES MOST OF GAP TO HIDDEN TRUTH IN ONE SIMULATED FIELD
    //         (ALL 4 LINKAGE TYPES x 10 / 20 / 50 HZ)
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
    public void Gate1_UnknownSandyTerraceFieldWithBiasAndWashout_ClosesMostOfGapToHiddenTruthInOneField(
        ImplementLinkageType linkageType,
        int rateHz)
    {
        var config = CreateStandardConfig(linkageType);
        var pathPass1 = BuildSmoothRollingContourCurvePath(radiusM: 40.0, totalLengthM: 170.0);
        var pathPass2 = BuildSmoothRollingContourCurvePath(radiusM: 40.0, totalLengthM: 170.0);

        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.75,
            TerraceSpacingM = 34.0,
            TerraceCenterE = 55.0,
            TerraceCenterN = -35.0
        };

        var trueTractorSlip = SlipParameters.SandyGround with
        {
            Kg = 0.36,
            Kc = 0.020,
            Kp = 0.40,
            SoilBias = 0.016,
            SoilStiffness = 0.72
        };
        var trueToolSlip = SlipParameters.SandyGround with
        {
            Kg = 0.56,
            Kc = 0.026,
            Kp = 0.60,
            SoilBias = 0.025,
            SoilStiffness = 0.68
        };
        const double trueEta = 0.78;

        // 1. Nominal unlearned physics baseline on Pass 2
        var nominal = RunEvaluationPass(
            config, pathPass2, terrain, rateHz, Speed12MphMs,
            trueEta, trueTractorSlip, trueToolSlip,
            learner: null, oracleInit: false, seed: 7100 + rateHz);

        // 2. Hidden-truth oracle on Pass 2
        var oracle = RunEvaluationPass(
            config, pathPass2, terrain, rateHz, Speed12MphMs,
            trueEta, trueTractorSlip, trueToolSlip,
            learner: null, oracleInit: true, seed: 7100 + rateHz);

        // 3. Phase 7 Learning on the job: starts from nominal physics on Pass 1 of the field,
        //    learns across Pass 1, and carries learned model seamlessly into Pass 2!
        var learner = new RigSlipLearner(config);
        RunLearningPass(
            config, pathPass1, terrain, rateHz, Speed12MphMs,
            trueEta, trueTractorSlip, trueToolSlip,
            learner, seed: 7050 + rateHz);

        Assert.That(learner.AcceptedWindows, Is.GreaterThan(15),
            $"[{linkageType} @ {rateHz} Hz] Learner should accept steady windows on Pass 1");
        Assert.That(learner.TractorRearModel.TrustWeight, Is.GreaterThan(0.85));
        if (linkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
        {
            Assert.That(learner.ImplementModel.TrustWeight, Is.GreaterThan(0.85));
        }

        var learned = RunEvaluationPass(
            config, pathPass2, terrain, rateHz, Speed12MphMs,
            trueEta, trueTractorSlip, trueToolSlip,
            learner: learner, oracleInit: false, seed: 7100 + rateHz);

        Assert.That(learned.RmsErrorM, Is.LessThan(nominal.RmsErrorM),
            $"[{linkageType} @ {rateHz} Hz] Learned RMS ({learned.RmsErrorM * 100:F2} cm) must beat nominal ({nominal.RmsErrorM * 100:F2} cm)");
        Assert.That(learned.P95ErrorM, Is.LessThan(nominal.P95ErrorM),
            $"[{linkageType} @ {rateHz} Hz] Learned P95 ({learned.P95ErrorM * 100:F2} cm) must beat nominal ({nominal.P95ErrorM * 100:F2} cm)");

        double gapRms = nominal.RmsErrorM - oracle.RmsErrorM;
        if (gapRms > 0.004)
        {
            double closedFraction = (nominal.RmsErrorM - learned.RmsErrorM) / gapRms;
            Assert.That(closedFraction, Is.GreaterThanOrEqualTo(0.60),
                $"[{linkageType} @ {rateHz} Hz] Expected Phase 7 to close >= 60% of RMS gap to oracle " +
                $"(nom={nominal.RmsErrorM * 100:F2} cm, learned={learned.RmsErrorM * 100:F2} cm, oracle={oracle.RmsErrorM * 100:F2} cm, closed={closedFraction:P0})");
        }
    }

    // =========================================================================
    // GATE 2: BADLY STEERING TRACTOR LEAVES IMPLEMENT MODEL UNCHANGED
    // =========================================================================

    [TestCase(TractorFaultMode.ViolentSteeringHunting)]
    [TestCase(TractorFaultMode.ConstantWasBias)]
    [TestCase(TractorFaultMode.SluggishActuator)]
    [TestCase(TractorFaultMode.SevereFrontWashout)]
    public void Gate2_BadlySteeringTractor_LeavesImplementSlipModelUncorrupted(TractorFaultMode faultMode)
    {
        var config = CreateStandardConfig(ImplementLinkageType.Trailing);
        if (faultMode == TractorFaultMode.SluggishActuator)
        {
            config = config with { SteerLagSeconds = 0.45, SteerRateLimitDegS = 12.0 };
        }

        var path = BuildSmoothRollingContourCurvePath(radiusM: 45.0, totalLengthM: 160.0);
        path.SetTravelDirection(true);
        var start = path.SampleAtTravelStation(6.0);

        var trueToolSlip = new SlipParameters
        {
            Kg = 0.50,
            Kc = 0.022,
            Kp = 0.48,
            SoilBias = 0.015,
            SoilStiffness = 0.80
        };
        var trueToolCoeffs = SlipCoefficients.FromParameters(trueToolSlip);

        var chain = new SlidingKinematicChain(config)
        {
            SteeringEfficiencyEta = faultMode == TractorFaultMode.SevereFrontWashout ? 0.55 : 1.0,
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = trueToolSlip
        };
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);

        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 20);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true
        });
        var mpc = new ImplementLineMpcController(config);
        var learner = new RigSlipLearner(config);

        double dt = sim.DeltaTimeSec;
        int totalSteps = 20 * 24;
        var rng = new Random(7200 + (int)faultMode);

        for (int step = 0; step < totalSteps; step++)
        {
            double t = step * dt;
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);

            double trueSteerCmdDeg;
            double? reportedWasDeg;
            double reportedCmdDeg;

            switch (faultMode)
            {
                case TractorFaultMode.ViolentSteeringHunting:
                    // Violent bang-bang hunting reversals (+/- 22 deg every 0.35 s)
                    trueSteerCmdDeg = Math.Sin(t * 2.0 * Math.PI / 0.70) >= 0.0 ? 22.0 : -22.0;
                    reportedCmdDeg = trueSteerCmdDeg;
                    reportedWasDeg = chain.State.SteerAngleDeg;
                    break;

                case TractorFaultMode.ConstantWasBias:
                    // Uncalibrated +7 deg WAS offset causes tractor to drift badly off-path
                    var projBias = path.Project(chain.State.TractorE, chain.State.TractorN);
                    double nominalSteer = Math.Clamp(-projBias.SignedCrossTrackM * 4.0 + 7.0, -22.0, 22.0);
                    trueSteerCmdDeg = nominalSteer;
                    reportedCmdDeg = nominalSteer - 7.0;
                    reportedWasDeg = chain.State.SteerAngleDeg - 7.0;
                    break;

                case TractorFaultMode.SluggishActuator:
                    var projSlug = path.Project(chain.State.TractorE, chain.State.TractorN);
                    double slugCmd = Math.Clamp(-projSlug.SignedCrossTrackM * 6.0, -25.0, 25.0);
                    trueSteerCmdDeg = slugCmd;
                    reportedCmdDeg = slugCmd;
                    reportedWasDeg = chain.State.SteerAngleDeg;
                    break;

                case TractorFaultMode.SevereFrontWashout:
                default:
                    var snapCur = estimator.Current;
                    double washCmd = snapCur.IsValid
                        ? mpc.Solve(snapCur, path, dt, estimator.TrackMemory).CommandedSteerAngleDeg
                        : 0.0;
                    trueSteerCmdDeg = washCmd;
                    reportedCmdDeg = washCmd;
                    reportedWasDeg = chain.State.SteerAngleDeg;
                    break;
            }

            chain.Step(dt, trueSteerCmdDeg, Speed12MphMs, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            tf = tf with
            {
                Easting = tf.Easting + NextGaussian(rng, 0.008),
                Northing = tf.Northing + NextGaussian(rng, 0.008),
                HeadingRad = ImplementJointGeometry.NormalizeAngle(tf.HeadingRad + NextGaussian(rng, 0.06 * DegToRad))
            };
            var implClean = imf!.Value with
            {
                Easting = imf.Value.Easting + NextGaussian(rng, 0.008),
                Northing = imf.Value.Northing + NextGaussian(rng, 0.008),
                HeadingRad = 0.0
            };

            var snap = estimator.Update(tf, implClean, reportedCmdDeg, reportedWasDeg);
            learner.Observe(in snap, estimator, mpc);
        }

        if (faultMode == TractorFaultMode.ViolentSteeringHunting)
        {
            Assert.That(learner.RejectedWindows, Is.GreaterThan(0),
                "Violent steering hunting must trigger Trust Gate rejection");
            Assert.That(learner.ImplementModel.Effective.Kg, Is.EqualTo(learner.ImplementModel.Prior.Kg).Within(1e-6),
                "Violent tractor steering hunting must leave implement slip model completely untouched at prior");
            Assert.That(learner.ImplementModel.Effective.SoilBias, Is.EqualTo(learner.ImplementModel.Prior.SoilBias).Within(1e-6));
        }
        else
        {
            // Even when tractor wanders due to WAS bias / sluggish valve / washout, decoupled hitch kinematics
            // must learn true implement slip without cross-contaminating implement model with tractor errors!
            var evalPhi = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, Speed12MphMs, 1.0 / 45.0);
            double predSlip = learner.ImplementModel.Predict(in evalPhi);
            double trueSlip = ImplementSlipPhysics.CalculateSlipAngle(in trueToolCoeffs, 8.0 * DegToRad, -0.04, Speed12MphMs, 1.0 / 45.0);
            Assert.That(Math.Abs(predSlip - trueSlip), Is.LessThan(0.010),
                $"[{faultMode}] Tractor steering fault must not corrupt implement slip prediction (err={(predSlip - trueSlip) * 180 / Math.PI:F2} deg)");
        }
    }

    // =========================================================================
    // GATE 3: SWAPPING RIGS LOADS MATCHING PROFILE CLEANLY & OUT-OF-THE-BOX
    // =========================================================================

    [Test]
    public void Gate3_SwappingTractorsAndImplements_LoadsMatchingProfileCleanlyAndWorksOutOfTheBox()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "aow-p7-swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

            var cfgPlanter = CreateStandardConfig(ImplementLinkageType.Trailing);
            var cfgToolbar = CreateStandardConfig(ImplementLinkageType.RearMounted);

            var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.60 };
            var path = BuildSmoothRollingContourCurvePath(40.0, 160.0);

            var sandyTractor = SlipParameters.SandyGround with { Kg = 0.34, Kc = 0.018, SoilBias = 0.015 };
            var sandyPlanter = SlipParameters.SandyGround with { Kg = 0.56, Kc = 0.025, SoilBias = 0.026 };

            // 1. Train TractorA + PlanterSandy and persist pairing profile under deterministic pairing key
            var learnerAPlanter = new RigSlipLearner(cfgPlanter);
            RunLearningPass(cfgPlanter, path, terrain, 20, Speed12MphMs, 0.78, sandyTractor, sandyPlanter, learnerAPlanter, seed: 7301);
            var savedAPlanter = learnerAPlanter.SaveToProfile("TractorA", "PlanterSandy");
            string fileAPlanter = Path.Combine(tempDir, ImplementPairingKey.BuildFileName("TractorA", "PlanterSandy"));
            File.WriteAllText(fileAPlanter, JsonSerializer.Serialize(savedAPlanter, jsonOptions));

            double trainedKg = learnerAPlanter.ImplementModel.Effective.Kg;
            double trainedEta = learnerAPlanter.LearnedSteeringEta;
            Assert.That(trainedKg, Is.GreaterThan(0.55));
            Assert.That(trainedEta, Is.EqualTo(0.78).Within(0.05));

            // 2. Swap to TractorA + ToolbarFirm (undriven pair -> clean nominal physics out of the box!)
            string fileAToolbar = Path.Combine(tempDir, ImplementPairingKey.BuildFileName("TractorA", "ToolbarFirm"));
            Assert.That(File.Exists(fileAToolbar), Is.False);
            var profileAToolbar = ImplementPairingProfile.CreateDefault("TractorA", "ToolbarFirm", cfgToolbar.LinkageType);
            var learnerAToolbar = new RigSlipLearner(cfgToolbar);
            var estAToolbar = new ImplementStateEstimator(cfgToolbar);
            var mpcAToolbar = new ImplementLineMpcController(cfgToolbar);
            learnerAToolbar.LoadFromProfile(profileAToolbar, estAToolbar, mpcAToolbar);
            Assert.That(estAToolbar.ActiveImplementSlip, Is.EqualTo(SlipCoefficients.NominalTrailingTool));
            Assert.That(estAToolbar.ActiveTractorSlip, Is.EqualTo(SlipCoefficients.NominalTractorRear));
            Assert.That(estAToolbar.SteeringSlip.Eta, Is.EqualTo(1.0));

            // 3. Swap to TractorB + PlanterSandy (different tractor -> uncontaminated by TractorA!)
            string fileBPlanter = Path.Combine(tempDir, ImplementPairingKey.BuildFileName("TractorB", "PlanterSandy"));
            Assert.That(File.Exists(fileBPlanter), Is.False);
            var profileBPlanter = ImplementPairingProfile.CreateDefault("TractorB", "PlanterSandy", cfgPlanter.LinkageType);
            var learnerBPlanter = new RigSlipLearner(cfgPlanter);
            var estBPlanter = new ImplementStateEstimator(cfgPlanter);
            learnerBPlanter.LoadFromProfile(profileBPlanter, estBPlanter);
            Assert.That(estBPlanter.ActiveImplementSlip, Is.EqualTo(SlipCoefficients.NominalTrailingTool));
            Assert.That(estBPlanter.SteeringSlip.Eta, Is.EqualTo(1.0));

            // 4. Swap back to TractorA + PlanterSandy -> reloads trained profile immediately!
            var reloadedProfile = JsonSerializer.Deserialize<ImplementPairingProfile>(
                File.ReadAllText(fileAPlanter), jsonOptions);
            var learnerReloaded = new RigSlipLearner(cfgPlanter);
            var estReloaded = new ImplementStateEstimator(cfgPlanter, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
            var mpcReloaded = new ImplementLineMpcController(cfgPlanter);
            Assert.That(learnerReloaded.LoadFromProfile(reloadedProfile, estReloaded, mpcReloaded), Is.True);

            Assert.That(estReloaded.ActiveImplementSlip.Kg, Is.EqualTo(trainedKg).Within(1e-6));
            Assert.That(mpcReloaded.ActiveImplementSlip.Kg, Is.EqualTo(trainedKg).Within(1e-6));
            Assert.That(estReloaded.SteeringSlip.Eta, Is.EqualTo(trainedEta).Within(0.02));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // GATE 4: < 2.0 MS & ZERO HEAP ALLOCATIONS AT 50 HZ (ALL 4 TYPES)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void Gate4_FullClosedLoopLearningAt50Hz_Under2MsAndZeroHeapAllocations(ImplementLinkageType linkageType)
    {
        var config = CreateStandardConfig(linkageType);
        var path = BuildSmoothRollingContourCurvePath(radiusM: 40.0, totalLengthM: 170.0);
        path.SetTravelDirection(true);
        var start = path.SampleAtTravelStation(6.0);

        var chain = new SlidingKinematicChain(config)
        {
            SteeringEfficiencyEta = 0.80,
            TractorSlipParams = SlipParameters.SandyGround with { Kg = 0.30 },
            ImplementSlipParams = SlipParameters.SandyGround
        };
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);

        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.65 };
        var sim = new MultiRateReceiverSimulator(config, updateRateHz: 50);

        const int totalFixes = 600; // 12 s at 50 Hz
        var tFixes = new SimulatedReceiverFix[totalFixes];
        var iFixes = new SimulatedReceiverFix?[totalFixes];
        var wasDeg = new double[totalFixes];

        var prepEst = new ImplementStateEstimator(config, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
        var prepMpc = new ImplementLineMpcController(config);
        var prepLearner = new RigSlipLearner(config);

        double cmd = 0.0;
        for (int i = 0; i < totalFixes; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tkS = linkageType == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;
            chain.Step(0.02, cmd, Speed12MphMs, ts, islp, tkS);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            tFixes[i] = tf;
            iFixes[i] = linkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor
                ? imf!.Value with { HeadingRad = 0.0 }
                : null;
            wasDeg[i] = chain.State.SteerAngleDeg;

            var snap = prepEst.Update(tFixes[i], iFixes[i], cmd, wasDeg[i]);
            prepLearner.Observe(in snap, prepEst, prepMpc);
            cmd = prepMpc.Solve(snap, path, 0.02, prepEst.TrackMemory).CommandedSteerAngleDeg;
        }

        // Isolate Estimator + Learner + MPC hot-path allocations using NoOpTrackMemory
        var est = new ImplementStateEstimator(
            config,
            new ImplementEstimatorOptions { HasDedicatedImplementRoll = true },
            trackMemory: NoOpTrackMemory.Instance);
        var mpc = new ImplementLineMpcController(config);
        var learner = new RigSlipLearner(config);

        // JIT Dynamic PGO Tier-1 warmup
        cmd = 0.0;
        for (int i = 0; i < 100; i++)
        {
            var snap = est.Update(tFixes[i], iFixes[i], cmd, wasDeg[i]);
            learner.Observe(in snap, est, mpc);
            cmd = mpc.Solve(snap, path, 0.02, NoOpTrackMemory.Instance).CommandedSteerAngleDeg;
        }

        var solveTimesMs = new double[totalFixes - 100];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 100; i < totalFixes; i++)
        {
            var snap = est.Update(tFixes[i], iFixes[i], cmd, wasDeg[i]);
            learner.Observe(in snap, est, mpc);
            var res = mpc.Solve(snap, path, 0.02, NoOpTrackMemory.Instance);
            cmd = res.CommandedSteerAngleDeg;
            solveTimesMs[i - 100] = res.SolveTimeMs;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(allocAfter - allocBefore, Is.EqualTo(0),
            $"[{linkageType}] Full 50 Hz Estimator + RigSlipLearner + MPC loop must allocate 0 heap bytes (got {allocAfter - allocBefore} B)");
        Assert.That(learner.AcceptedWindows, Is.GreaterThan(5));
        Assert.That(solveTimesMs.Average(), Is.LessThan(2.0));
        Assert.That(Percentile(solveTimesMs, 0.99), Is.LessThan(2.0));
        Assert.That(solveTimesMs.Max(), Is.LessThan(2.0));
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static void RunLearningPass(
        KinematicChainConfig config,
        GuidanceLinePreview path,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double trueEta,
        SlipParameters trueTractorSlip,
        SlipParameters trueToolSlip,
        RigSlipLearner learner,
        int seed)
    {
        path.UnlockTravelDirection();
        path.SetTravelDirection(true);
        var start = path.SampleAtTravelStation(4.0);

        var chain = new SlidingKinematicChain(config)
        {
            SteeringEfficiencyEta = trueEta,
            TractorSlipParams = trueTractorSlip,
            TankSlipParams = trueToolSlip,
            ImplementSlipParams = trueToolSlip
        };
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estimator = new ImplementStateEstimator(config, new ImplementEstimatorOptions { HasDedicatedImplementRoll = true });
        var mpc = new ImplementLineMpcController(config);
        learner.LoadFromProfile(learner.SaveToProfile("V", "T"), estimator, mpc);
        learner.ResetWindow();

        double dt = sim.DeltaTimeSec;
        int steps = (int)Math.Ceiling(26.0 / dt);
        double cmd = 0.0;
        var rng = new Random(seed);

        for (int s = 0; s < steps; s++)
        {
            StepRig(chain, terrain, sim, estimator, dt, speedMs, cmd, config.LinkageType, rng, out var snap);
            learner.Observe(in snap, estimator, mpc);
            cmd = mpc.Solve(snap, path, dt, estimator.TrackMemory).CommandedSteerAngleDeg;
        }
    }

    private static RunMetrics RunEvaluationPass(
        KinematicChainConfig config,
        GuidanceLinePreview path,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double trueEta,
        SlipParameters trueTractorSlip,
        SlipParameters trueToolSlip,
        RigSlipLearner? learner,
        bool oracleInit,
        int seed)
    {
        path.UnlockTravelDirection();
        path.SetTravelDirection(true);
        var start = path.SampleAtTravelStation(4.0);

        var chain = new SlidingKinematicChain(config)
        {
            SteeringEfficiencyEta = trueEta,
            TractorSlipParams = trueTractorSlip,
            TankSlipParams = trueToolSlip,
            ImplementSlipParams = trueToolSlip
        };
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);

        var sim = new MultiRateReceiverSimulator(config, updateRateHz: rateHz);
        var estOpts = new ImplementEstimatorOptions
        {
            HasDedicatedImplementRoll = true,
            TractorSlipParams = oracleInit ? trueTractorSlip : SlipParameters.NominalTractorRear,
            TankSlipParams = oracleInit ? trueToolSlip : SlipParameters.NominalTrailingTool,
            ImplementSlipParams = oracleInit ? trueToolSlip : SlipParameters.NominalTrailingTool
        };
        var mpcOpts = new ImplementMpcOptions
        {
            TractorSlipParams = oracleInit ? trueTractorSlip : SlipParameters.NominalTractorRear,
            TankSlipParams = oracleInit ? trueToolSlip : SlipParameters.NominalTrailingTool,
            ImplementSlipParams = oracleInit ? trueToolSlip : SlipParameters.NominalTrailingTool
        };

        var estimator = new ImplementStateEstimator(config, estOpts);
        var mpc = new ImplementLineMpcController(config, mpcOpts);

        if (oracleInit)
        {
            estimator.SteeringSlip.SetLearnedBaseline(trueEta, 1.0);
        }
        else if (learner is not null)
        {
            learner.SyncTargets(estimator, mpc);
            learner.ResetWindow();
        }

        double dt = sim.DeltaTimeSec;
        int totalSteps = (int)Math.Ceiling(25.0 / dt);
        int settleSteps = (int)Math.Ceiling(4.5 / dt);
        double cmd = 0.0;
        var rng = new Random(seed);
        var errs = new List<double>(totalSteps);
        var solveTimes = new List<double>(totalSteps);

        for (int s = 0; s < totalSteps; s++)
        {
            StepRig(chain, terrain, sim, estimator, dt, speedMs, cmd, config.LinkageType, rng, out var snap);
            if (learner is not null)
            {
                learner.Observe(in snap, estimator, mpc);
            }
            var res = mpc.Solve(snap, path, dt, estimator.TrackMemory);
            cmd = res.CommandedSteerAngleDeg;
            solveTimes.Add(res.SolveTimeMs);

            if (s >= settleSteps)
            {
                errs.Add(Math.Abs(path.Project(chain.State.WorkingPointE, chain.State.WorkingPointN).SignedCrossTrackM));
            }
        }

        double p95 = Percentile(errs, 0.95);
        double rms = Math.Sqrt(errs.Average(e => e * e));
        return new RunMetrics(p95, rms, solveTimes.Average(), solveTimes.Max());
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
        Random rng,
        out ImplementEstimatorSnapshot snapshot)
    {
        var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
        var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
        GroundSlope? tankSlope = linkageType == ImplementLinkageType.TowBetweenTractor
            ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
            : null;

        chain.Step(dt, cmdSteerDeg, speedMs, tSlope, iSlope, tankSlope);
        var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

        tFix = tFix with
        {
            Easting = tFix.Easting + NextGaussian(rng, 0.008),
            Northing = tFix.Northing + NextGaussian(rng, 0.008),
            HeadingRad = ImplementJointGeometry.NormalizeAngle(tFix.HeadingRad + NextGaussian(rng, 0.07 * DegToRad)),
            RollRad = tFix.RollRad + NextGaussian(rng, 0.07 * DegToRad),
            SpeedMs = tFix.SpeedMs + NextGaussian(rng, 0.012)
        };
        double was = chain.State.SteerAngleDeg + NextGaussian(rng, 0.08);

        SimulatedReceiverFix? fedImpl = null;
        if (linkageType is ImplementLinkageType.Trailing or ImplementLinkageType.TowBetweenTractor)
        {
            fedImpl = iFix!.Value with
            {
                Easting = iFix.Value.Easting + NextGaussian(rng, 0.008),
                Northing = iFix.Value.Northing + NextGaussian(rng, 0.008),
                HeadingRad = 0.0,
                RollRad = iFix.Value.RollRad + NextGaussian(rng, 0.07 * DegToRad)
            };
        }

        snapshot = estimator.Update(tFix, fedImpl, cmdSteerDeg, was);
    }

    private static KinematicChainConfig CreateStandardConfig(ImplementLinkageType linkageType) => new()
    {
        LinkageType = linkageType,
        Wheelbase = 2.88,
        TractorHitchLength = 1.10,
        FrontHitchLength = 2.50,
        TankHitchLength = 2.50,
        TankRearHitch = 1.20,
        ImplementHitchLength = 3.50,
        ToolToPivot = 0.50,
        ImplementOffset = 0.0,
        MaxSteerAngleDeg = 40.0,
        SteerRateLimitDegS = 45.0,
        SteerLagSeconds = 0.10
    };

    private static GuidanceLinePreview BuildSmoothRollingContourCurvePath(double radiusM, double totalLengthM)
    {
        const double stepM = 1.0;
        int steps = Math.Max(10, (int)Math.Round(totalLengthM / stepM));
        var pts = new List<Vec3>(steps + 1);
        double e = 0.0, n = 0.0, heading = 0.0;
        double peakKappa = 1.0 / Math.Max(10.0, radiusM);

        pts.Add(new Vec3(e, n, heading));
        for (int i = 1; i <= steps; i++)
        {
            double s = i * stepM;
            double kappa = peakKappa * Math.Sin((2.0 * Math.PI * s) / 130.0);
            double headingMid = heading + 0.5 * kappa * stepM;
            e += stepM * Math.Sin(headingMid);
            n += stepM * Math.Cos(headingMid);
            heading = ImplementJointGeometry.NormalizeAngle(heading + kappa * stepM);
            pts.Add(new Vec3(e, n, heading));
        }
        return GuidanceLinePreview.FromCurve(pts, isClosed: false);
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
