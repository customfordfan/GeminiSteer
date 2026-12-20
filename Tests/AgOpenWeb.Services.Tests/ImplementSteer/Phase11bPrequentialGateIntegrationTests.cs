// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Pipeline;
using AgOpenWeb.Services.Profile;
using AgOpenWeb.Services.Section;
using AgOpenWeb.Services.Storage;
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.ImplementSteer;

/// <summary>
/// Phase 11b end-to-end integration tests verifying:
/// - Noisy linear side-hill keeps GP prequential gate closed and never degrades.
/// - Nonlinear speed-dependent side-hill opens the gate, improves closed-loop WP error vs linear-only,
///   keeps MPC &lt; 2.0 ms with zero fallback, and reports Sparse GP status in PassiveImplementSteerReport.
/// - Full pairing-profile persistence round-trip (Save -> Dispose -> Reload onto fresh service),
///   v1 JSON backward compatibility, corrupt backup recovery, and tool-swap isolation.
/// - HotPath gate: 50 Hz steady-state with ACTIVE gated sparse GP allocates 0 B and solves MPC in &lt; 2.0 ms.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase11bPrequentialGateIntegrationTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed10MphMs = 4.4704;

    private sealed class SpyTrackGuidanceService : ITrackGuidanceService
    {
        private readonly TrackGuidanceService _inner = new();
        public int CallCount { get; private set; }

        public TrackGuidanceOutput CalculateGuidance(TrackGuidanceInput input)
        {
            CallCount++;
            return _inner.CalculateGuidance(input);
        }
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir) : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir) : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }

    private sealed class PipelineRig : IDisposable
    {
        public string TempRoot { get; }
        public string PairingsDir { get; }
        public bool OwnTempRoot { get; }
        public ConfigurationStore Store { get; }
        public ImplementPairingProfileService PairingProfiles { get; }
        public GpsService GpsService { get; }
        public SpyTrackGuidanceService SpyGuidance { get; }
        public AutoSteerService AutoSteer { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public LocalPlane Plane { get; }
        public KinematicChainConfig ChainConfig { get; }

        public PipelineRig(int rateHz, string? sharedTempRoot = null, string toolName = "TrailingPlanter")
        {
            OwnTempRoot = sharedTempRoot is null;
            TempRoot = sharedTempRoot ?? Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase11b_" + Guid.NewGuid().ToString("N"));
            string vehDir = Path.Combine(TempRoot, "Vehicles");
            string toolDir = Path.Combine(TempRoot, "Tools");
            PairingsDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehDir);
            Directory.CreateDirectory(toolDir);
            Directory.CreateDirectory(PairingsDir);

            Store = new ConfigurationStore();
            Store.ActiveVehicleProfileName = "Tractor8R";
            Store.ActiveToolProfileName = toolName;
            Store.Vehicle.Wheelbase = 2.90;
            Store.Vehicle.MaxSteerAngle = 38.0;
            Store.Vehicle.AntennaPivot = 1.00;
            Store.Vehicle.AntennaOffset = 0.0;
            Store.Vehicle.AntennaHeight = 3.10;
            Store.Vehicle.HitchLength = 1.10;
            Store.Vehicle.ThreePointHitchLength = 1.15;
            Store.Vehicle.FrontHitchLength = 2.40;
            Store.Connections.IsDualGps = true;
            Store.Connections.GpsUpdateRate = rateHz;
            Store.Connections.ImplementGpsUpdateRate = rateHz;
            Store.Connections.ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port;
            Store.Connections.MinFixQuality = 4;
            Store.Tool.Width = 8.0;
            Store.NumSections = 1;
            Store.Tool.SetSectionWidth(0, 800.0);
            Store.Tool.Overlap = 0.0;
            Store.Tool.Offset = 0.0;
            Store.Tool.SetToolType("trailing");
            Store.Tool.TrailingHitchLength = 3.50;
            Store.Tool.TrailingToolToPivotLength = 0.0;
            Store.Tool.IsPassiveSteerEnabled = true;
            Store.Tool.HasDedicatedImplementRoll = true;
            Store.Tool.ImplementAntennaHeight = 2.00;
            Store.Tool.ImplementAntennaBehindAxle = 0.0;
            Store.Tool.ImplementAntennaOffset = 0.0;
            Store.Tool.MaxWorkingPointErrorM = 1.50;
            Store.Tool.MaxArticulationAngleDeg = 55.0;

            var settings = Substitute.For<ISettingsService>();
            settings.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)ImplementReceiverSourceMode.Gps2Port,
                ImplementGpsUpdateRate = rateHz,
                GpsUpdateRate = rateHz
            });
            settings.GetSettingsFilePath().Returns(Path.Combine(TempRoot, "appsettings.json"));

            PairingProfiles = new ImplementPairingProfileService(PairingsDir);
            var cfgService = new ConfigurationService(
                new TestVehicleProfileService(vehDir),
                new TestToolProfileService(toolDir),
                settings,
                Store,
                PairingProfiles);

            GpsService = new GpsService();
            GpsService.Start();

            var udpMock = Substitute.For<IUdpCommunicationService>();
            udpMock.IsConnected.Returns(true);
            udpMock.LocalIPAddress.Returns("127.0.0.1");
            udpMock.GetLocalIpAddresses().Returns(new[] { "127.0.0.1" });

            SpyGuidance = new SpyTrackGuidanceService();
            var toolPos = new ToolPositionService(Store);
            var cov = new CoverageMapService(Store);
            var sec = new SectionControlService(toolPos, cov, Store);
            AutoSteer = new AutoSteerService(SpyGuidance, udpMock, GpsService, Store);
            AutoSteer.SetToolPositionService(toolPos);
            AutoSteer.Start();

            ImplementReceiver = new ImplementReceiverService(Store, NullLogger<ImplementReceiverService>.Instance);
            PassiveSteer = new PassiveImplementSteerService(
                Store, cfgService, new FieldService(), ImplementReceiver, AutoSteer, NullLogger<PassiveImplementSteerService>.Instance);
            PassiveSteer.Start();

            var ytCreate = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), Store);
            var ytSm = new YouTurnStateMachine(
                ytCreate,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Store),
                NullLogger<YouTurnStateMachine>.Instance,
                Store);

            Pipeline = new GpsPipelineService(
                GpsService, toolPos, SpyGuidance, sec, cov, AutoSteer,
                new YouTurnGuidanceService(), ytSm, Substitute.For<IAudioService>(),
                new PipelineIntents(), new GpsHeadingFusionService(Store),
                NullLogger<GpsPipelineService>.Instance, Store, new PositionEstimator(),
                turnPlanner: null, passiveImplementSteerService: PassiveSteer);

            Plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetSimulatorEnabled(true);
            Pipeline.SynchronousMode = true;
            Pipeline.Start();

            ChainConfig = PassiveSteer.ChainConfig;
        }

        public void Dispose()
        {
            Pipeline.Stop();
            PassiveSteer.Dispose();
            ImplementReceiver.Dispose();
            AutoSteer.Stop();
            GpsService.Stop();
            if (OwnTempRoot)
            {
                try
                {
                    if (Directory.Exists(TempRoot))
                    {
                        Directory.Delete(TempRoot, recursive: true);
                    }
                }
                catch { }
            }
        }
    }

    [Test]
    public void FullPipeline_NoisyLinearSideHill_GateStaysClosedAndNeverDegrades()
    {
        const int rateHz = 20;
        double dt = 1.0 / rateHz;

        using var rig = new PipelineRig(rateHz);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var track = BuildStraightAbLine(0.0, 0.0, 400.0);
        rig.Pipeline.SetActiveTrack(track, 0, 0.0);
        rig.AutoSteer.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);

        var chain = new SlidingKinematicChain(rig.ChainConfig)
        {
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = SlipParameters.NominalTrailingTool
        };
        chain.Reset(0.0, 10.0, 0.0);

        var rng = new Random(1180);
        var baseEpoch = DateTimeOffset.UnixEpoch.AddSeconds(1_735_000_000);
        double steerCmdDeg = 0.0;
        var absErrs = new List<double>();

        for (int step = 0; step < rateHz * 26; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(dt, steerCmdDeg, Speed10MphMs, tSlope, iSlope);

            var utc = baseEpoch.AddMilliseconds(step * (1000.0 / rateHz));
            double noiseE = NextGaussian(rng, 0.008);
            FeedImplementPaogi(rig, utc, chain.State, iSlope, Speed10MphMs, eastNoiseM: noiseE);
            FeedTractorPaogi(rig, utc, chain.State, tSlope, Speed10MphMs);

            steerCmdDeg = rig.PassiveSteer.LastMpcResult.CommandedSteerAngleDeg;
            if (step >= rateHz * 8)
            {
                absErrs.Add(Math.Abs(chain.State.WorkingPointE));
            }
        }

        Assert.That(rig.PassiveSteer.WaitForBackgroundGpIdle(5000), Is.True);
        absErrs.Sort();
        double p95Cm = absErrs[(int)(absErrs.Count * 0.95)] * 100.0;
        var learner = rig.PassiveSteer.SlipLearnerForTesting;

        TestContext.Out.WriteLine($"Noisy linear 8deg side-hill: P95={p95Cm:F2} cm, implGpActive={learner.ImplementGpCandidate.HasAnyActiveRegime}");
        Assert.That(learner.ImplementGpCandidate.HasAnyActiveRegime, Is.False);
        Assert.That(p95Cm, Is.LessThanOrEqualTo(5.0));
        Assert.That(rig.SpyGuidance.CallCount, Is.EqualTo(0));
    }

    [Test]
    public void FullPipeline_NonlinearSpeedDependentSideHill_GateActivatesAndBeatsLinearOnly()
    {
        static double SpeedBreakaway(double crossRad, double gradeRad, double speedMs, double kappa) =>
            0.045 * (1.0 / (1.0 + Math.Exp(-(speedMs - 3.6) * 2.5))) * Math.Sign(crossRad) * Math.Min(1.0, Math.Abs(crossRad) / 0.08);

        var (linRmsCm, linP95Cm, _, _, _) = RunSpeedModulatedSideHill(enableGpActivation: false, SpeedBreakaway);
        var (gpRmsCm, gpP95Cm, gpActive, maxSolveMs, report) = RunSpeedModulatedSideHill(enableGpActivation: true, SpeedBreakaway);

        TestContext.Out.WriteLine($"Nonlinear speed-dependent side-hill: linear RMS={linRmsCm:F2} cm (P95={linP95Cm:F2}), gated GP RMS={gpRmsCm:F2} cm (P95={gpP95Cm:F2}), active={gpActive}, maxSolve={maxSolveMs:F3} ms");
        Assert.That(gpActive, Is.True, "Sparse GP gate must activate on speed-dependent nonlinear residual");
        Assert.That(gpRmsCm, Is.LessThan(linRmsCm), "Gated GP must beat linear-only RMS");
        Assert.That(gpP95Cm, Is.LessThan(linP95Cm), "Gated GP must beat linear-only P95");
        Assert.That(maxSolveMs, Is.LessThan(2.0));
        Assert.That(report, Does.Contain("Sparse GP:"));
    }

    private static (double RmsCm, double P95Cm, bool GpActive, double MaxSolveMs, string Report) RunSpeedModulatedSideHill(
        bool enableGpActivation,
        Func<double, double, double, double, double> nonlinearFn)
    {
        const int rateHz = 20;
        double dt = 1.0 / rateHz;

        using var rig = new PipelineRig(rateHz);
        rig.PassiveSteer.ConfigureLearnerOptionsForTesting(new RigSlipLearnerOptions
        {
            EnableSparseGpCandidate = true,
            EnableSparseGpActivation = enableGpActivation,
            ImplementGpOptions = new SparseGpOptions
            {
                Bounds = SlipParameterBounds.DefaultImplement,
                MinTrainingSamples = 8,
                WarmupSamples = 16,
                MinPrequentialSamplesToActivate = 4.0,
                FullPrequentialSamples = 8.0,
                MinSkillToActivate = 0.12,
                FullActivationSkill = 0.35,
                SignalStdRad = 0.05,
                NoiseStdRad = 0.006
            }
        });

        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var track = BuildStraightAbLine(0.0, 0.0, 800.0);
        rig.Pipeline.SetActiveTrack(track, 0, 0.0);
        rig.AutoSteer.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);

        var chain = new SlidingKinematicChain(rig.ChainConfig)
        {
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = SlipParameters.NominalTrailingTool,
            ImplementNonlinearSlipResidualRad = nonlinearFn
        };
        chain.Reset(0.0, 10.0, 0.0);

        var baseEpoch = DateTimeOffset.UnixEpoch.AddSeconds(1_735_000_000);
        double steerCmdDeg = 0.0;
        double sumSq = 0.0;
        var absErrs = new List<double>();
        double maxSolveMs = 0.0;

        // 80 s cycling speed gently between 2.3 m/s (~5 mph) and 5.4 m/s (~12 mph)
        int totalSteps = rateHz * 80;
        for (int step = 0; step < totalSteps; step++)
        {
            double t = step * dt;
            double speed = 3.85 + 1.55 * Math.Sin(t * (2.0 * Math.PI / 18.0));
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);

            chain.Step(dt, steerCmdDeg, speed, tSlope, iSlope);
            var utc = baseEpoch.AddMilliseconds(step * (1000.0 / rateHz));

            FeedImplementPaogi(rig, utc, chain.State, iSlope, speed);
            FeedTractorPaogi(rig, utc, chain.State, tSlope, speed);

            var mpcRes = rig.PassiveSteer.LastMpcResult;
            steerCmdDeg = mpcRes.CommandedSteerAngleDeg;
            if (step % 40 == 0)
            {
                rig.PassiveSteer.WaitForBackgroundGpIdle(1000);
            }

            if (step >= rateHz * 40)
            {
                double e = Math.Abs(chain.State.WorkingPointE);
                absErrs.Add(e);
                sumSq += e * e;
                if (mpcRes.SolveTimeMs > maxSolveMs) maxSolveMs = mpcRes.SolveTimeMs;
            }
        }

        Assert.That(rig.PassiveSteer.WaitForBackgroundGpIdle(5000), Is.True);
        Assert.That(rig.SpyGuidance.CallCount, Is.EqualTo(0));
        absErrs.Sort();
        double rmsCm = Math.Sqrt(sumSq / absErrs.Count) * 100.0;
        double p95Cm = absErrs[(int)(absErrs.Count * 0.95)] * 100.0;
        bool gpActive = rig.PassiveSteer.SlipLearnerForTesting.ImplementGpCandidate.HasAnyActiveRegime;
        string report = PassiveImplementSteerReport.Build(rig.PassiveSteer) ?? string.Empty;
        return (rmsCm, p95Cm, gpActive, maxSolveMs, report);
    }

    [Test]
    public void PairingProfilePersistence_RoundTripV1CompatCorruptRecoveryAndSwapIsolation()
    {
        string sharedRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase11bPersist_" + Guid.NewGuid().ToString("N"));
        try
        {
            const int rateHz = 20;
            // 1. Train & persist Tractor8R + TrailingPlanter GP state
            using (var rig1 = new PipelineRig(rateHz, sharedRoot, "TrailingPlanter"))
            {
                var learner = rig1.PassiveSteer.SlipLearnerForTesting;
                var basis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, 4.5, 0.0);
                var feat = GpSlipFeatures.FromBasis(in basis, 4.5);
                var baseline = SlipCoefficients.NominalTrailingTool;
                double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in basis);

                // Seed accepted window count via model update + Save
                var snap = CreateDummyEstimatorSnapshot(1_000_000, 0.0, 10.0, 4.5, 8.0 * DegToRad);
                for (int i = 0; i < 40; i++)
                {
                    learner.ImplementGpCandidate.EnqueueObservation(in feat, in basis, lin + 0.045, in baseline);
                    if ((i + 1) % 8 == 0) learner.ProcessPendingGpTraining();
                }
                learner.ProcessPendingGpTraining(forceRefit: true);
                for (int i = 0; i < 20; i++)
                {
                    learner.ImplementGpCandidate.ScorePrequential(in feat, in basis, lin, lin + 0.045);
                }
                Assert.That(learner.ImplementGpCandidate.HasAnyActiveRegime, Is.True);

                var profile = learner.SaveToProfile("Tractor8R", "TrailingPlanter");
                profile.TrustedSampleCount = 20;
                rig1.PairingProfiles.Save(profile);
                // Save a second time so .bak exists for backup recovery check later
                rig1.PairingProfiles.Save(profile);
            }

            // 2. Reload onto fresh rig -> GP is immediately ready & active on Pass 1
            using (var rig2 = new PipelineRig(rateHz, sharedRoot, "TrailingPlanter"))
            {
                var reloadedGp = rig2.PassiveSteer.SlipLearnerForTesting.ImplementGpCandidate;
                Assert.That(reloadedGp.IsReady, Is.True);
                Assert.That(reloadedGp.HasAnyActiveRegime, Is.True);
                Assert.That(reloadedGp.IsGateEligibleFast, Is.True);
            }

            // 3. Swapping to another tool isolates GP models cleanly
            using (var rigOtherTool = new PipelineRig(rateHz, sharedRoot, "OtherPlanter"))
            {
                var otherGp = rigOtherTool.PassiveSteer.SlipLearnerForTesting.ImplementGpCandidate;
                Assert.That(otherGp.IsReady, Is.False);
                Assert.That(otherGp.HasAnyActiveRegime, Is.False);
            }

            // 4. v1 JSON without GP fields still loads cleanly
            string v1Json = "{\"formatVersion\":1,\"vehicleProfileName\":\"Tractor8R\",\"toolProfileName\":\"V1Tool\",\"linkageType\":2,\"trustedSampleCount\":5,\"totalLearnedDistanceM\":25.0}";
            string v1Path = Path.Combine(sharedRoot, "ImplementSteerPairings", ImplementPairingKey.BuildFileName("Tractor8R", "V1Tool"));
            File.WriteAllText(v1Path, v1Json);
            var pairingSvc = new ImplementPairingProfileService(Path.Combine(sharedRoot, "ImplementSteerPairings"));
            var v1Loaded = pairingSvc.TryLoad("Tractor8R", "V1Tool", ImplementLinkageType.Trailing);
            Assert.That(v1Loaded, Is.Not.Null);
            Assert.That(v1Loaded!.ImplementSparseGpModel, Is.Null);
            Assert.That(v1Loaded.TrustedSampleCount, Is.EqualTo(5));

            // 5. Corrupt primary GP JSON recovers cleanly from .bak
            string primaryPath = Path.Combine(sharedRoot, "ImplementSteerPairings", ImplementPairingKey.BuildFileName("Tractor8R", "TrailingPlanter"));
            Assert.That(File.Exists(primaryPath + AtomicJsonFile.BackupSuffix), Is.True);
            File.WriteAllText(primaryPath, "{\"formatVersion\":2,\"vehicleProfileName\":\"Tractor8R\",\"toolProfileName\":\"TrailingPlanter\",\"linkageType\":2,\"implementSparseGpModel\":{\"sampleCount\":-5}}");
            var recovered = pairingSvc.TryLoad("Tractor8R", "TrailingPlanter", ImplementLinkageType.Trailing);
            Assert.That(recovered, Is.Not.Null);
            Assert.That(recovered!.ImplementSparseGpModel, Is.Not.Null);
            Assert.That(recovered.ImplementSparseGpModel!.SampleCount, Is.GreaterThan(0));
        }
        finally
        {
            try
            {
                if (Directory.Exists(sharedRoot))
                {
                    Directory.Delete(sharedRoot, recursive: true);
                }
            }
            catch { }
        }
    }

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_WithActiveGatedSparseGp_ZeroHotPathAllocationsAndUnder2MsMpc()
    {
        const int rateHz = 50;
        double dt = 1.0 / rateHz;

        using var rig = new PipelineRig(rateHz);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };
        rig.PassiveSteer.SetTerrainSurface(terrain);

        var track = BuildStraightAbLine(0.0, 0.0, 800.0);
        rig.Pipeline.SetActiveTrack(track, 0, 0.0);
        rig.AutoSteer.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);

        // Pre-train and activate the implement sparse GP around the steady-state 8 deg / 10 mph point
        var learner = rig.PassiveSteer.SlipLearnerForTesting;
        var qBasis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, Speed10MphMs, 0.0);
        var qFeat = GpSlipFeatures.FromBasis(in qBasis, Speed10MphMs);
        var baseline = learner.ImplementModel.Effective;
        double lin = ImplementSlipPhysics.EvaluateUnclamped(in baseline, in qBasis);
        for (int i = 0; i < 40; i++)
        {
            learner.ImplementGpCandidate.EnqueueObservation(in qFeat, in qBasis, lin + 0.042, in baseline);
            if ((i + 1) % 8 == 0) learner.ProcessPendingGpTraining();
        }
        learner.ProcessPendingGpTraining(forceRefit: true);
        for (int i = 0; i < 20; i++)
        {
            learner.ImplementGpCandidate.ScorePrequential(in qFeat, in qBasis, lin, lin + 0.042);
        }
        Assert.That(learner.ImplementGpCandidate.HasAnyActiveRegime, Is.True);
        Assert.That(learner.ImplementGpCandidate.LastGateWeight, Is.GreaterThan(0.5));

        var cfg = rig.ChainConfig;
        double rollDeg = 8.0;
        double rollRad = rollDeg * DegToRad;
        double stepN = Speed10MphMs * dt;
        long baseEpochMs = 1_735_001_000_000L;

        var reusablePos = new Position { Altitude = 301.0, Heading = 0.0, Speed = Speed10MphMs };
        var reusableGpsData = new GpsData
        {
            FixQuality = 4,
            SatellitesInUse = 18,
            Hdop = 0.7,
            DifferentialAge = 0.4,
            ImuRoll = rollDeg,
            ImuPitch = 0.0,
            ImuValid = true,
            HasDualHeading = true,
            RollValid = true,
            IsValid = true,
            SentenceType = GpsSentenceType.Paogi,
            CurrentPosition = reusablePos
        };

        bool anyDisengaged = false;
        double maxSolveMs = 0.0;
        void StepDirect(int i)
        {
            double axleN = 20.0 + i * stepN;
            long epochMs = baseEpochMs + i * 20L;
            var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, 0.0, axleN, 0.0, rollRad);
            double iN = axleN - (cfg.TractorHitchLength + cfg.ImplementHitchLength);
            var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, 0.0, iN, 0.0, rollRad);
            rig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(
                epochMs, iAntE, iAntN, 300.0, 298.0, 0.0, rollRad, 0.0, Speed10MphMs, IsRtkFixed: true, RollSource: ImplementRollSource.Sensor));
            reusableGpsData.UtcEpochMs = epochMs;
            reusableGpsData.UtcTimeOfDayMs = (50_400_000 + i * 20) % 86_400_000;
            rig.PassiveSteer.UpdateCycle(
                reusableGpsData, reusablePos, activePlane: null,
                tAntE, tAntN, 0.0, rollDeg, 0.0, 0.0, isReverse: false, autoSteerEngaged: true, isInYouTurn: false);
            var outcome = rig.PassiveSteer.SolveLineGuidance(track, 0, 0.0, true, false, false);
            if (outcome.ShouldDisengage) anyDisengaged = true;
            double ms = rig.PassiveSteer.LastMpcResult.SolveTimeMs;
            if (ms > maxSolveMs) maxSolveMs = ms;
        }

        // Warm up 10 seconds first to JIT every hot-path branch
        for (int i = 0; i < 500; i++) StepDirect(i);
        Assert.That(rig.PassiveSteer.WaitForBackgroundGpIdle(3000), Is.True);

        // Refresh the pre-trained nonlinear GP snapshot & open its prequential gate right before
        // measuring so the 50 Hz steady-state loop runs with the GP gate genuinely active.
        var freshBaseline = learner.ImplementModel.Effective;
        double freshLin = ImplementSlipPhysics.EvaluateUnclamped(in freshBaseline, in qBasis);
        learner.ImplementGpCandidate.Reset();
        for (int i = 0; i < 40; i++)
        {
            learner.ImplementGpCandidate.EnqueueObservation(in qFeat, in qBasis, freshLin + 0.042, in freshBaseline);
            if ((i + 1) % 8 == 0) learner.ProcessPendingGpTraining();
        }
        learner.ProcessPendingGpTraining(forceRefit: true);
        for (int i = 0; i < 20; i++)
        {
            learner.ImplementGpCandidate.ScorePrequential(in qFeat, in qBasis, freshLin, freshLin + 0.042);
        }
        bool gpActiveBeforeMeasure = learner.ImplementGpCandidate.HasAnyActiveRegime &&
                                     learner.ImplementGpCandidate.LastGateWeight > 0.5;
        maxSolveMs = 0.0;

        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 500; i < 750; i++) StepDirect(i);
        long bytesAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(gpActiveBeforeMeasure, Is.True, "GP gate must be active (> 0.5) before HotPath measurement");
        Assert.That(anyDisengaged, Is.False);
        Assert.That(maxSolveMs, Is.LessThan(2.0), $"Expected MPC solve < 2.0 ms with active GP, got {maxSolveMs:F3} ms");
        Assert.That(bytesAfter - bytesBefore, Is.EqualTo(0),
            "50 Hz steady-state passive steer + active gated Sparse GP must allocate 0 heap bytes");
    }

    private static TrackModel BuildStraightAbLine(double startE, double startN, double lengthM) => new()
    {
        Name = "Phase11bNorthAB",
        Type = TrackType.ABLine,
        NoPassOffset = true,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3>
        {
            new(startE, startN, 0.0),
            new(startE, startN + lengthM, 0.0)
        }
    };

    private static ImplementEstimatorSnapshot CreateDummyEstimatorSnapshot(
        long epochMs, double east, double north, double speedMs, double rollRad) =>
        new(epochMs, EstimatorHealthStatus.Healthy, true, false, false, string.Empty,
            east, north, 0.0, speedMs, 0.0, 0.0, rollRad, -0.04, 0.03, 0.0, 1.0, default,
            east, north, 0.0, 0.0, east, north - 4.6, 0.0, 0.0, 0.05, 0.0, 0.0, 0.0, 0.0,
            east, north - 4.6, 0.0, ImplementRollSource.Sensor, rollRad, -0.04, 0.0, 0.0, default);

    private static void FeedTractorPaogi(PipelineRig rig, DateTimeOffset utc, KinematicChainState state, GroundSlope slope, double speedMs)
    {
        double rollRad = slope.CrossSlopeRad;
        double pitchRad = slope.GradeRad;
        double vertAntH = rig.ChainConfig.TractorAntennaHeight * Math.Cos(rollRad) * Math.Cos(pitchRad);
        double latOffset = rig.ChainConfig.TractorAntennaHeight * Math.Sin(rollRad);
        double antE = state.TractorE + Math.Sin(state.TractorHeadingRad) * rig.ChainConfig.TractorAntennaPivot + Math.Cos(state.TractorHeadingRad) * latOffset;
        double antN = state.TractorN + Math.Cos(state.TractorHeadingRad) * rig.ChainConfig.TractorAntennaPivot - Math.Sin(state.TractorHeadingRad) * latOffset;
        double alt = slope.ElevationM + vertAntH;

        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(antN, antE));
        string sentence = BuildPaogiSentence(utc, wgs.Latitude, wgs.Longitude, alt, speedMs, state.TractorHeadingRad * RadToDeg, rollRad * RadToDeg, pitchRad * RadToDeg, 4);
        rig.AutoSteer.ProcessGpsDatagram(Encoding.ASCII.GetBytes(sentence + "\r\n"), GpsSource.ModulePort);
    }

    private static void FeedImplementPaogi(PipelineRig rig, DateTimeOffset utc, KinematicChainState state, GroundSlope slope, double speedMs, double eastNoiseM = 0.0)
    {
        double rollRad = slope.CrossSlopeRad;
        double pitchRad = slope.GradeRad;
        double vertAntH = rig.ChainConfig.ImplementAntennaHeight * Math.Cos(rollRad) * Math.Cos(pitchRad);
        double latOffset = rig.ChainConfig.ImplementAntennaHeight * Math.Sin(rollRad);
        double antE = state.ImplementAxleE + Math.Cos(state.ImplementHeadingRad) * latOffset + eastNoiseM;
        double antN = state.ImplementAxleN - Math.Sin(state.ImplementHeadingRad) * latOffset;
        double alt = slope.ElevationM + vertAntH;

        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(antN, antE));
        string sentence = BuildPaogiSentence(utc, wgs.Latitude, wgs.Longitude, alt, speedMs, state.ImplementHeadingRad * RadToDeg, rollRad * RadToDeg, pitchRad * RadToDeg, 4);
        rig.ImplementReceiver.ProcessGpsDatagram(Encoding.ASCII.GetBytes(sentence + "\r\n"), GpsSource.Gps2);
    }

    private static string BuildPaogiSentence(
        DateTimeOffset utc, double latDeg, double lonDeg, double altM,
        double speedMs, double headingDeg, double rollDeg, double pitchDeg, int fixQuality)
    {
        string timeStr = utc.ToString("HHmmss.fff", CultureInfo.InvariantCulture);
        double absLat = Math.Abs(latDeg);
        int latD = (int)absLat;
        double latM = (absLat - latD) * 60.0;
        string latStr = $"{latD:00}{latM.ToString("00.0000000", CultureInfo.InvariantCulture)}";
        char latHemi = latDeg >= 0 ? 'N' : 'S';

        double absLon = Math.Abs(lonDeg);
        int lonD = (int)absLon;
        double lonM = (absLon - lonD) * 60.0;
        string lonStr = $"{lonD:000}{lonM.ToString("00.0000000", CultureInfo.InvariantCulture)}";
        char lonHemi = lonDeg >= 0 ? 'E' : 'W';

        double knots = speedMs / 0.514444;
        double normHdg = ((headingDeg % 360.0) + 360.0) % 360.0;
        string body = string.Create(
            CultureInfo.InvariantCulture,
            $"PAOGI,{timeStr},{latStr},{latHemi},{lonStr},{lonHemi},{fixQuality},18,0.6,{altM:F3},0.05,{knots:F3},{normHdg:F3},{rollDeg:F3},{pitchDeg:F3},0.0");

        int checksum = 0;
        foreach (char c in body) checksum ^= c;
        return $"${body}*{checksum:X2}";
    }

    private static double NextGaussian(Random rng, double stdDev)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2) * stdDev;
    }
}
