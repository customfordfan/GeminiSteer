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
using AgOpenWeb.Services.Tool;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.YouTurn;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.ImplementSteer;

/// <summary>
/// Phase 11a end-to-end integration tests verifying that <see cref="PassiveImplementSteerService"/>
/// trains both tractor-rear and implement <see cref="SparseGpSlipModel"/> candidates asynchronously
/// on <see cref="SparseGpBackgroundWorker"/> with zero hot-path allocations at 50 Hz, &lt; 0.1 ms lookup,
/// strict physics safety bounds, and clean <c>ResetLearnedModel()</c> isolation.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase11aBackgroundSparseGpIntegrationTests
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
        public ConfigurationStore Store { get; }
        public GpsService GpsService { get; }
        public SpyTrackGuidanceService SpyGuidance { get; }
        public AutoSteerService AutoSteer { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public LocalPlane Plane { get; }
        public KinematicChainConfig ChainConfig { get; }

        public PipelineRig(int rateHz)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase11a_" + Guid.NewGuid().ToString("N"));
            string vehDir = Path.Combine(TempRoot, "Vehicles");
            string toolDir = Path.Combine(TempRoot, "Tools");
            string pairDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehDir);
            Directory.CreateDirectory(toolDir);
            Directory.CreateDirectory(pairDir);

            Store = new ConfigurationStore();
            Store.ActiveVehicleProfileName = "Tractor8R";
            Store.ActiveToolProfileName = "TrailingPlanter";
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

            var cfgService = new ConfigurationService(
                new TestVehicleProfileService(vehDir),
                new TestToolProfileService(toolDir),
                settings,
                Store,
                new ImplementPairingProfileService(pairDir));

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

    [Test]
    public void FullPipeline_SideHillTerraceCurve_TrainsBothSparseGpCandidatesOffHotPath_AndResetsCleanly()
    {
        int mainThreadId = Environment.CurrentManagedThreadId;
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

        var track = BuildStraightAbLine(startE: 0.0, startN: 0.0, lengthM: 400.0);
        rig.Pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.0);
        rig.AutoSteer.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);

        var chain = new SlidingKinematicChain(rig.ChainConfig)
        {
            TractorSlipParams = SlipParameters.NominalTractorRear,
            ImplementSlipParams = SlipParameters.SandyGround with { SoilBias = 0.020 }
        };
        chain.Reset(0.0, 10.0, 0.0);

        var baseEpoch = DateTimeOffset.UnixEpoch.AddSeconds(1_735_000_000);
        double steerCmdDeg = 0.0;

        for (int step = 0; step < rateHz * 26; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);

            chain.Step(dt, steerCmdDeg, Speed10MphMs, tSlope, iSlope);
            var utc = baseEpoch.AddMilliseconds(step * (1000.0 / rateHz));

            FeedImplementPaogi(rig, utc, chain.State, iSlope);
            FeedTractorPaogi(rig, utc, chain.State, tSlope);

            steerCmdDeg = rig.PassiveSteer.LastMpcResult.CommandedSteerAngleDeg;
        }

        Assert.That(rig.PassiveSteer.WaitForBackgroundGpIdle(5000), Is.True, "Background GP worker should finish draining");

        var learner = rig.PassiveSteer.SlipLearnerForTesting;
        Assert.That(learner.AcceptedWindows, Is.GreaterThanOrEqualTo(15));

        var trDiag = learner.TractorRearGpCandidate.GetDiagnostics();
        var imDiag = learner.ImplementGpCandidate.GetDiagnostics();
        Assert.That(trDiag.IsReady, Is.True, "Tractor rear sparse GP candidate should be ready");
        Assert.That(imDiag.IsReady, Is.True, "Implement sparse GP candidate should be ready");
        Assert.That(trDiag.FitCount, Is.GreaterThan(0));
        Assert.That(imDiag.FitCount, Is.GreaterThan(0));
        Assert.That(trDiag.InducingPointCount, Is.GreaterThan(0));
        Assert.That(imDiag.InducingPointCount, Is.GreaterThan(0));
        Assert.That(rig.PassiveSteer.BackgroundGpWorkerThreadId, Is.Not.EqualTo(0));
        Assert.That(rig.PassiveSteer.BackgroundGpWorkerThreadId, Is.Not.EqualTo(mainThreadId));
        Assert.That(rig.SpyGuidance.CallCount, Is.EqualTo(0), "No tractor-only fallback allowed");

        // Verify lookup latency < 0.1 ms and strict physics safety envelope compliance
        var basis = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * DegToRad, -0.04, Speed10MphMs, 0.0);
        var feat = GpSlipFeatures.FromBasis(in basis, Speed10MphMs);
        var implBaseline = learner.ImplementModel.Effective;
        double linPred = ImplementSlipPhysics.EvaluateUnclamped(in implBaseline, in basis);
        SlipParameterBounds.DefaultImplement.ComputeSlipEnvelope(in basis, out double envMin, out double envMax);

        // Warm up JIT
        for (int i = 0; i < 100; i++) _ = learner.ImplementGpCandidate.Predict(in feat, in basis, linPred);

        long t0 = Stopwatch.GetTimestamp();
        SparseGpPrediction pred = default;
        for (int i = 0; i < 500; i++)
        {
            pred = learner.ImplementGpCandidate.Predict(in feat, in basis, linPred);
        }
        double meanLookupMs = (Stopwatch.GetTimestamp() - t0) * (1000.0 / Stopwatch.Frequency) / 500.0;
        Assert.That(meanLookupMs, Is.LessThan(0.1), $"Expected GP lookup < 0.1 ms, got {meanLookupMs:F4} ms");
        Assert.That(pred.BoundedTotalSlipRad, Is.InRange(envMin - 1e-12, envMax + 1e-12));

        // ResetLearnedModel clears both GP candidates cleanly
        rig.PassiveSteer.ResetLearnedModel();
        Assert.That(learner.TractorRearGpCandidate.IsReady, Is.False);
        Assert.That(learner.ImplementGpCandidate.IsReady, Is.False);
    }

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_WithBackgroundSparseGpActive_ZeroHotPathAllocations()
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

        var track = BuildStraightAbLine(startE: 0.0, startN: 0.0, lengthM: 600.0);
        rig.Pipeline.SetActiveTrack(track, passNumber: 0, nudgeOffset: 0.0);
        rig.AutoSteer.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);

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
        }

        // Warm up 10 seconds so GP candidate has already trained in the background
        for (int i = 0; i < 500; i++) StepDirect(i);
        Assert.That(rig.PassiveSteer.WaitForBackgroundGpIdle(3000), Is.True);

        // Measure 250 steady-state 50 Hz UpdateCycle + SolveLineGuidance cycles
        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 500; i < 750; i++) StepDirect(i);
        long bytesAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(anyDisengaged, Is.False, "Passive steer must stay engaged during steady-state 50 Hz hot-path test");
        Assert.That(rig.PassiveSteer.LastMpcResult.SolveTimeMs, Is.LessThan(2.0));
        Assert.That(bytesAfter - bytesBefore, Is.EqualTo(0),
            "50 Hz steady-state passive steer + Sparse GP enqueue/notify must allocate 0 heap bytes");
    }

    private static TrackModel BuildStraightAbLine(double startE, double startN, double lengthM) => new()
    {
        Name = "Phase11aNorthAB",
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

    private static void FeedTractorPaogi(PipelineRig rig, DateTimeOffset utc, KinematicChainState state, GroundSlope slope)
    {
        var rollRad = slope.CrossSlopeRad;
        var pitchRad = slope.GradeRad;
        double vertAntH = rig.ChainConfig.TractorAntennaHeight * Math.Cos(rollRad) * Math.Cos(pitchRad);
        double latOffset = rig.ChainConfig.TractorAntennaHeight * Math.Sin(rollRad);
        double antE = state.TractorE + Math.Sin(state.TractorHeadingRad) * rig.ChainConfig.TractorAntennaPivot + Math.Cos(state.TractorHeadingRad) * latOffset;
        double antN = state.TractorN + Math.Cos(state.TractorHeadingRad) * rig.ChainConfig.TractorAntennaPivot - Math.Sin(state.TractorHeadingRad) * latOffset;
        double alt = slope.ElevationM + vertAntH;

        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(antN, antE));
        string sentence = BuildPaogiSentence(utc, wgs.Latitude, wgs.Longitude, alt, Speed10MphMs, state.TractorHeadingRad * RadToDeg, rollRad * RadToDeg, pitchRad * RadToDeg, 4);
        rig.AutoSteer.ProcessGpsDatagram(Encoding.ASCII.GetBytes(sentence + "\r\n"), GpsSource.ModulePort);
    }

    private static void FeedImplementPaogi(PipelineRig rig, DateTimeOffset utc, KinematicChainState state, GroundSlope slope)
    {
        var rollRad = slope.CrossSlopeRad;
        var pitchRad = slope.GradeRad;
        double vertAntH = rig.ChainConfig.ImplementAntennaHeight * Math.Cos(rollRad) * Math.Cos(pitchRad);
        double latOffset = rig.ChainConfig.ImplementAntennaHeight * Math.Sin(rollRad);
        double antE = state.ImplementAxleE + Math.Cos(state.ImplementHeadingRad) * latOffset;
        double antN = state.ImplementAxleN - Math.Sin(state.ImplementHeadingRad) * latOffset;
        double alt = slope.ElevationM + vertAntH;

        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(antN, antE));
        string sentence = BuildPaogiSentence(utc, wgs.Latitude, wgs.Longitude, alt, Speed10MphMs, state.ImplementHeadingRad * RadToDeg, rollRad * RadToDeg, pitchRad * RadToDeg, 4);
        rig.ImplementReceiver.ProcessGpsDatagram(Encoding.ASCII.GetBytes(sentence + "\r\n"), GpsSource.Gps2);
    }

    private static string BuildPaogiSentence(
        DateTimeOffset utc,
        double latDeg,
        double lonDeg,
        double altM,
        double speedMs,
        double headingDeg,
        double rollDeg,
        double pitchDeg,
        int fixQuality)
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
}
