// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.Guidance;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Coverage;
using AgOpenWeb.Services.Geometry;
using AgOpenWeb.Services.Gps;
using AgOpenWeb.Services.ImplementSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.PathPlanning;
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
/// Phase 9c ("Everywhere else — Recorded paths") full-pipeline integration, safety-stop,
/// guard-parity, free-drive preview, and 50 Hz zero-allocation verification suite.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase9cRecordedPathIntegrationTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed12MphMs = 5.36448;

    private sealed class SpyTrackGuidanceService : ITrackGuidanceService
    {
        private readonly TrackGuidanceService _inner = new();
        public int CallCount { get; private set; }
        public void ResetCount() => CallCount = 0;

        public TrackGuidanceOutput CalculateGuidance(TrackGuidanceInput input)
        {
            CallCount++;
            return _inner.CalculateGuidance(input);
        }
    }

    private sealed class CapturingUdpService
    {
        public IUdpCommunicationService Mock { get; }
        public byte[]? LastAutoSteerPgn { get; private set; }
        public byte[]? LastMachinePgn { get; private set; }

        public CapturingUdpService()
        {
            Mock = Substitute.For<IUdpCommunicationService>();
            Mock.IsConnected.Returns(true);
            Mock.LocalIPAddress.Returns("127.0.0.1");
            Mock.GetLocalIpAddresses().Returns(new[] { "127.0.0.1" });
            Mock.When(x => x.SendToModules(Arg.Any<byte[]>())).Do(ci => Capture(ci.ArgAt<byte[]>(0)));
            Mock.When(x => x.SendToLoopback(Arg.Any<byte[]>())).Do(ci => Capture(ci.ArgAt<byte[]>(0)));
        }

        private void Capture(byte[] data)
        {
            if (data is { Length: >= 8 } && data[0] == 0x80 && data[1] == 0x81)
            {
                if (data[3] == PgnNumbers.AUTOSTEER_DATA2)
                {
                    LastAutoSteerPgn = (byte[])data.Clone();
                }
                else if (data[3] == PgnNumbers.MACHINE_DATA)
                {
                    LastMachinePgn = (byte[])data.Clone();
                }
            }
        }
    }

    private sealed class FullPipelineRig : IDisposable
    {
        public string TempRoot { get; }
        public ConfigurationStore Store { get; }
        public ConfigurationService ConfigService { get; }
        public FieldService FieldService { get; }
        public GpsService GpsService { get; }
        public CapturingUdpService Udp { get; }
        public SpyTrackGuidanceService SpyTrackGuidance { get; }
        public AutoSteerService AutoSteerService { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public LocalPlane Plane { get; }
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];

        public FullPipelineRig(
            ImplementLinkageType linkage,
            bool passiveSteerEnabled = true,
            bool dedicatedImplementRoll = true,
            ImplementReceiverSourceMode receiverSource = ImplementReceiverSourceMode.Gps2Port,
            int rateHz = 20)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase9cTests_" + Guid.NewGuid().ToString("N"));
            string vehiclesDir = Path.Combine(TempRoot, "Vehicles");
            string toolsDir = Path.Combine(TempRoot, "Tools");
            string pairingsDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            Directory.CreateDirectory(vehiclesDir);
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(pairingsDir);

            Store = new ConfigurationStore();
            ConfigurationStore.SetInstance(Store);
            ConfigureRigGeometry(Store, linkage, passiveSteerEnabled, dedicatedImplementRoll, receiverSource, rateHz);

            var vehicleProfiles = new TestVehicleProfileService(vehiclesDir);
            var toolProfiles = new TestToolProfileService(toolsDir);
            var pairingProfiles = new ImplementPairingProfileService(pairingsDir);
            var settingsSvc = Substitute.For<ISettingsService>();
            settingsSvc.Settings.Returns(new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)receiverSource,
                ImplementGpsUpdateRate = rateHz,
                GpsUpdateRate = rateHz
            });
            settingsSvc.GetSettingsFilePath().Returns(Path.Combine(TempRoot, "appsettings.json"));

            ConfigService = new ConfigurationService(vehicleProfiles, toolProfiles, settingsSvc, Store, pairingProfiles);
            FieldService = new FieldService();
            GpsService = new GpsService();
            GpsService.Start();

            Udp = new CapturingUdpService();
            SpyTrackGuidance = new SpyTrackGuidanceService();
            var toolPosition = new ToolPositionService(Store);
            var coverage = new CoverageMapService(Store);
            var sectionControl = new SectionControlService(toolPosition, coverage, Store);

            AutoSteerService = new AutoSteerService(SpyTrackGuidance, Udp.Mock, GpsService, Store);
            AutoSteerService.SetToolPositionService(toolPosition);
            AutoSteerService.Start();

            ImplementReceiver = new ImplementReceiverService(Store, NullLogger<ImplementReceiverService>.Instance);
            PassiveSteer = new PassiveImplementSteerService(
                Store,
                ConfigService,
                FieldService,
                ImplementReceiver,
                AutoSteerService,
                NullLogger<PassiveImplementSteerService>.Instance);
            PassiveSteer.Start();

            var headingFusion = new GpsHeadingFusionService(Store);
            var audio = Substitute.For<IAudioService>();
            var youTurnCreation = new YouTurnCreationService(NullLogger<YouTurnCreationService>.Instance, new PolygonOffsetService(), Store);
            var youTurnStateMachine = new YouTurnStateMachine(
                youTurnCreation,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Store),
                NullLogger<YouTurnStateMachine>.Instance,
                Store);

            Pipeline = new GpsPipelineService(
                GpsService,
                toolPosition,
                SpyTrackGuidance,
                sectionControl,
                coverage,
                AutoSteerService,
                new YouTurnGuidanceService(),
                youTurnStateMachine,
                audio,
                new PipelineIntents(),
                headingFusion,
                NullLogger<GpsPipelineService>.Instance,
                Store,
                new PositionEstimator(),
                turnPlanner: null,
                passiveImplementSteerService: PassiveSteer);

            Plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetSimulatorEnabled(true);
            Pipeline.SynchronousMode = true;
            Pipeline.CycleCompleted += r => Results.Add(r);
            Pipeline.Start();
        }

        private static void ConfigureRigGeometry(
            ConfigurationStore store,
            ImplementLinkageType linkage,
            bool passiveSteerEnabled,
            bool dedicatedImplementRoll,
            ImplementReceiverSourceMode receiverSource,
            int rateHz)
        {
            store.ActiveVehicleProfileName = "Tractor8R";
            store.ActiveToolProfileName = linkage switch
            {
                ImplementLinkageType.FrontMounted => "FrontCultivator",
                ImplementLinkageType.RearMounted => "RearPlanter",
                ImplementLinkageType.TowBetweenTractor => "AirSeederTBT",
                _ => "TrailingPlanter"
            };

            store.Vehicle.Wheelbase = 2.90;
            store.Vehicle.MaxSteerAngle = 38.0;
            store.Vehicle.AntennaPivot = 1.00;
            store.Vehicle.AntennaOffset = 0.0;
            store.Vehicle.AntennaHeight = 3.10;
            store.Vehicle.HitchLength = 1.10;
            store.Vehicle.ThreePointHitchLength = 1.15;
            store.Vehicle.FrontHitchLength = 2.40;

            store.Connections.IsDualGps = true;
            store.Connections.GpsUpdateRate = rateHz;
            store.Connections.ImplementGpsUpdateRate = rateHz;
            store.Connections.ImplementReceiverSource = (int)receiverSource;
            store.Connections.MinFixQuality = 4;

            store.Tool.Width = 8.0;
            store.NumSections = 1;
            store.Tool.SetSectionWidth(0, 800.0);
            store.Tool.Overlap = 0.0;
            store.Tool.Offset = 0.0;
            store.Tool.IsPassiveSteerEnabled = passiveSteerEnabled;
            store.Tool.HasDedicatedImplementRoll = dedicatedImplementRoll;
            store.Tool.ImplementAntennaHeight = 2.00;
            store.Tool.ImplementAntennaBehindAxle = 0.0;
            store.Tool.ImplementAntennaOffset = 0.0;
            store.Tool.MaxWorkingPointErrorM = 1.50;
            store.Tool.MaxArticulationAngleDeg = 55.0;

            switch (linkage)
            {
                case ImplementLinkageType.FrontMounted:
                    store.Tool.SetToolType("front");
                    store.Tool.WorkingPointFromHitch = 0.40;
                    break;
                case ImplementLinkageType.RearMounted:
                    store.Tool.SetToolType("rear");
                    store.Tool.WorkingPointFromHitch = 0.65;
                    break;
                case ImplementLinkageType.TowBetweenTractor:
                    store.Tool.SetToolType("tbt");
                    store.Tool.TankTrailingHitchLength = 2.60;
                    store.Tool.TankRearHitchLength = 1.10;
                    store.Tool.TrailingHitchLength = 3.20;
                    store.Tool.TrailingToolToPivotLength = 0.50;
                    break;
                default:
                    store.Tool.SetToolType("trailing");
                    store.Tool.TrailingHitchLength = 3.60;
                    store.Tool.TrailingToolToPivotLength = 0.50;
                    break;
            }
        }

        public void EngageOnRecordedRoute(IReadOnlyList<Vec3>? approach, IReadOnlyList<Vec3> route, int routeStartIndex = 0)
        {
            Pipeline.SetRecordedPathGuidance(approach, route, routeStartIndex);
            AutoSteerService.Engage();
            Pipeline.SetAutoSteerEngaged(true);
        }

        public void Dispose()
        {
            Pipeline.Stop();
            PassiveSteer.Dispose();
            ImplementReceiver.Dispose();
            AutoSteerService.Stop();
            GpsService.Stop();
            try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. Gate A: Straight Recorded Route, 8° Side Hill + 4% Downhill, 12 mph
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
    public void GateA_StraightRecordedRoute_8DegSideHill4PercentDownhillAt12Mph_Meets5CmP95AndBeatsTractorOnly(
        ImplementLinkageType linkage,
        int rateHz)
    {
        var route = BuildStraightRoute(lengthM: 220.0, spacingM: 1.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var mpc = DriveRecordedRouteScenario(linkage, route, terrain, rateHz, Speed12MphMs, durationSec: 22.0, settleSec: 6.0, passiveSteerEnabled: true);
        var tractorOnly = DriveRecordedRouteScenario(linkage, route, terrain, rateHz, Speed12MphMs, durationSec: 22.0, settleSec: 6.0, passiveSteerEnabled: false);

        Assert.That(mpc.Disengaged, Is.False, $"[{linkage} @ {rateHz} Hz] Unexpected disengage: {mpc.DisengageReason}");
        Assert.That(mpc.RecordedFollowCalls, Is.EqualTo(0));
        Assert.That(mpc.SpyTrackGuidanceCalls, Is.EqualTo(0));
        Assert.That(mpc.P95WpErrorM, Is.LessThanOrEqualTo(0.050),
            $"[{linkage} @ {rateHz} Hz] Straight recorded route P95 ({mpc.P95WpErrorM * 100:F2} cm) > 5.0 cm");
        Assert.That(mpc.P95WpErrorM, Is.LessThan(tractorOnly.P95WpErrorM));
    }

    // =========================================================================
    // 2. Gate B: R = 40 m Terrace Curve Recorded Route, 8° Side Hill + 4% Downhill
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
    public void GateB_CurvedRecordedRouteR40m_8DegSideHill4PercentDownhillAt12Mph_Meets10CmP95And15CmEntryExitPeak(
        ImplementLinkageType linkage,
        int rateHz)
    {
        const double leadM = 45.0;
        const double radiusM = 40.0;
        const double arcDeg = 75.0;
        const double exitM = 65.0;
        double arcLenM = radiusM * arcDeg * DegToRad;

        var route = BuildTerraceCurveRoute(leadM, radiusM, arcDeg, exitM, spacingM: 1.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };

        var mpc = DriveRecordedRouteScenario(linkage, route, terrain, rateHz, Speed12MphMs, durationSec: 25.0, settleSec: 5.5, passiveSteerEnabled: true,
            curveEntryStationM: leadM, curveExitStationM: leadM + arcLenM);
        var tractorOnly = DriveRecordedRouteScenario(linkage, route, terrain, rateHz, Speed12MphMs, durationSec: 25.0, settleSec: 5.5, passiveSteerEnabled: false,
            curveEntryStationM: leadM, curveExitStationM: leadM + arcLenM);

        Assert.That(mpc.Disengaged, Is.False, $"[{linkage} @ {rateHz} Hz] Unexpected disengage: {mpc.DisengageReason}");
        Assert.That(mpc.RecordedFollowCalls, Is.EqualTo(0));
        Assert.That(mpc.SpyTrackGuidanceCalls, Is.EqualTo(0));
        Assert.That(mpc.P95WpErrorM, Is.LessThanOrEqualTo(0.100),
            $"[{linkage} @ {rateHz} Hz] Curved recorded route P95 ({mpc.P95WpErrorM * 100:F2} cm) > 10.0 cm");
        Assert.That(mpc.EntryExitPeakM, Is.LessThanOrEqualTo(0.150),
            $"[{linkage} @ {rateHz} Hz] Curved recorded route entry/exit peak ({mpc.EntryExitPeakM * 100:F2} cm) > 15.0 cm");
        Assert.That(mpc.P95WpErrorM, Is.LessThan(tractorOnly.P95WpErrorM));
    }

    // =========================================================================
    // 3. Dubins Approach, Off-Line Capture & Mid-Route Resume
    // =========================================================================

    [Test]
    public void DubinsApproachHandover_FromLateralOffset_TracksSmoothlyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 20);
        var route = BuildStraightRoute(lengthM: 180.0, spacingM: 0.5);
        var dubins = new DubinsPathService(0.5) { TurningRadius = 14.0 };
        var start = new Vec3(-6.0, -24.0, 0.0);
        var goal = route[0];
        var approach = dubins.GeneratePath(start, goal);
        Assert.That(approach, Is.Not.Null.And.Count.GreaterThan(5));

        rig.EngageOnRecordedRoute(approach, route, routeStartIndex: 0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = 0.0, RidgeHeightM = 0.0 };
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(-6.0, -24.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        double cmdSteer = 0.0;
        var settledErrors = new List<double>();
        for (int step = 0; step < 500; step++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, 4.0, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Disengaged at step {step}: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
            if (chain.State.WorkingPointN > 25.0)
            {
                settledErrors.Add(Math.Abs(chain.State.WorkingPointE));
            }
        }

        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
        Assert.That(settledErrors.Count, Is.GreaterThan(100));
        Assert.That(Percentile(settledErrors, 0.95), Is.LessThanOrEqualTo(0.050));
    }

    [Test]
    public void OffLineCapture2m_AndMidRouteResume_SettlesWithin5CmWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 20);
        var route = BuildStraightRoute(lengthM: 220.0, spacingM: 1.0);
        rig.EngageOnRecordedRoute(approach: null, route, routeStartIndex: 40);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(2.0, 40.0, 0.0); // +2.0 m lateral offset at resume point N = 40 m
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        double cmdSteer = 0.0;
        bool sawAcquiring = false;
        for (int step = 0; step < 320; step++)
        {
            chain.Step(0.05, cmdSteer, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Disengaged at step {step}: {rig.LastResult.DisengageReason}");
            if (rig.PassiveSteer.GetTelemetrySnapshot().AcquisitionPhase == PassAcquisitionPhase.Acquiring) sawAcquiring = true;
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        Assert.That(sawAcquiring, Is.True);
        Assert.That(Math.Abs(chain.State.WorkingPointE), Is.LessThanOrEqualTo(0.050));
        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    // =========================================================================
    // 4. Clean Route-End Disengage & Closed-Loop Perimeter
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void RouteEnd_AllLinkages_DisengagesCleanlyWithRecordedPathEndReason(ImplementLinkageType linkage)
    {
        var rxMode = linkage is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
            ? ImplementReceiverSourceMode.Disabled
            : ImplementReceiverSourceMode.Gps2Port;

        using var rig = new FullPipelineRig(linkage, receiverSource: rxMode, rateHz: 20);
        var route = BuildStraightRoute(lengthM: 40.0, spacingM: 1.0);
        rig.EngageOnRecordedRoute(approach: null, route, routeStartIndex: 0);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 2.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        double cmdSteer = 0.0;
        bool disengaged = false;
        for (int step = 0; step < 300; step++)
        {
            chain.Step(0.05, cmdSteer, 5.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            if (imf.HasValue && rxMode != ImplementReceiverSourceMode.Disabled) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            if (rig.LastResult.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                break;
            }
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        Assert.That(disengaged, Is.True, $"[{linkage}] Expected clean disengage at route end");
        AssertImmediateDisengageWithZeroFallback(rig, GpsPipelineService.RecordedPathEndReason);
    }

    [Test]
    public void RouteStartAlreadyAtEnd_DisengagesImmediatelyWithRecordedPathEndReason()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.RearMounted, receiverSource: ImplementReceiverSourceMode.Disabled, rateHz: 20);
        var route = BuildStraightRoute(lengthM: 20.0, spacingM: 1.0);
        rig.EngageOnRecordedRoute(approach: null, route, routeStartIndex: route.Count - 1);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        chain.Step(0.05, 0.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        PushTractorFix(rig, tf);

        Assert.That(rig.LastResult.AutoSteerDisengagedThisCycle, Is.True);
        AssertImmediateDisengageWithZeroFallback(rig, GpsPipelineService.RecordedPathEndReason);
    }

    [Test]
    public void ClosedLoopRecordedPath_DrivesFullPerimeterWithoutEarlyStop()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.RearMounted, receiverSource: ImplementReceiverSourceMode.Disabled, rateHz: 20);
        var loop = BuildRoundedLapRoute(straightLenM: 45.0, cornerRadiusM: 16.0, spacingM: 1.0);
        rig.EngageOnRecordedRoute(approach: null, loop, routeStartIndex: 0);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 1.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        double cmdSteer = 0.0;
        double maxTraveledM = 0.0;
        double prevE = chain.State.TractorE, prevN = chain.State.TractorN;
        bool ended = false;

        for (int step = 0; step < 2600; step++)
        {
            chain.Step(0.05, cmdSteer, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            maxTraveledM += Math.Sqrt(Math.Pow(chain.State.TractorE - prevE, 2) + Math.Pow(chain.State.TractorN - prevN, 2));
            prevE = chain.State.TractorE; prevN = chain.State.TractorN;
            var (tf, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            PushTractorFix(rig, tf);
            if (rig.LastResult.AutoSteerDisengagedThisCycle)
            {
                ended = true;
                break;
            }
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        Assert.That(ended, Is.True);
        Assert.That(maxTraveledM, Is.GreaterThan(260.0), $"Expected full closed-loop traversal, traveled {maxTraveledM:F1} m");
        AssertImmediateDisengageWithZeroFallback(rig, GpsPipelineService.RecordedPathEndReason);
    }

    // =========================================================================
    // 5. All Safety Stops & Borrowed-Roll Warning (Zero Fallback)
    // =========================================================================

    [Test]
    public void SafetyStop_MissingImplementReceiver_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, receiverSource: ImplementReceiverSourceMode.Disabled, rateHz: 10);
        rig.EngageOnRecordedRoute(null, BuildStraightRoute(100.0, 1.0));
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 2.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);
        var (tf, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        PushTractorFix(rig, tf);

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.MissingImplementReceiverReason);
    }

    [Test]
    public void SafetyStop_LostImplementFixOver300Ms_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        bool disengaged = false;
        for (int i = 0; i < 8; i++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            PushTractorFix(rig, tf);
            if (rig.LastResult.AutoSteerDisengagedThisCycle) { disengaged = true; break; }
        }

        Assert.That(disengaged, Is.True);
        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.LostImplementFixReason);
    }

    [Test]
    public void SafetyStop_MissingTractorRtk_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
        PushTractorFix(rig, tf with { IsRtkFixed = false }, fixQuality: 2);

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.MissingTractorRtkReason);
    }

    [Test]
    public void SafetyStop_LostTractorRoll_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
        PushTractorFix(rig, tf with { RollSource = ImplementRollSource.None });

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.LostTractorRollReason);
    }

    [Test]
    public void SafetyStop_LostDedicatedImplementRoll_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, dedicatedImplementRoll: true, rateHz: 10);
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf!.Value with { RollSource = ImplementRollSource.None });
        PushTractorFix(rig, tf);

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.LostDedicatedImplementRollReason);
    }

    [Test]
    public void SafetyStop_TongueGeometryResidualExceeded_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf!.Value with { Northing = imf.Value.Northing - 2.0 });
        PushTractorFix(rig, tf);

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.TongueGeometryMismatchReason);
    }

    [Test]
    public void SafetyStop_ExcessiveHitchArticulation_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        rig.Store.Tool.MaxArticulationAngleDeg = 45.0;
        rig.EngageOnRecordedRoute(null, BuildStraightRoute(120.0, 1.0));

        var cfg = rig.PassiveSteer.ChainConfig;
        double trE = 0.0, trN = 10.0, trH = 0.0;
        double hitchE = trE, hitchN = trN - cfg.TractorHitchLength;
        double implH = -60.0 * DegToRad;
        double implE = hitchE - Math.Sin(implH) * cfg.ImplementHitchLength;
        double implN = hitchN - Math.Cos(implH) * cfg.ImplementHitchLength;

        var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, trE, trN, trH, 0.0);
        var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, implE, implN, implH, 0.0);

        rig.ImplementReceiver.PushSimulatedFix(new SimulatedReceiverFix(1000, iAntE, iAntN, 102.0, 100.0, implH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor));
        PushTractorFix(rig, new SimulatedReceiverFix(1000, tAntE, tAntN, 103.1, 100.0, trH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor));

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.ExcessiveArticulationReason);
    }

    [Test]
    public void SafetyStop_RunawayWorkingPointError_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        rig.Store.Tool.MaxWorkingPointErrorM = 1.0;
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        // Sudden 2.5 m lateral jump exceeds MaxWorkingPointErrorM
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imf!.Value with { Easting = imf.Value.Easting + 2.5 });
        PushTractorFix(rig, tf with { Easting = tf.Easting + 2.5 });

        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.RunawayWorkingPointErrorReason);
    }

    [Test]
    public void SafetyStop_ReverseTravel_DisengagesWithZeroFallback()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        SeedHealthyRecordedRoute(rig, out var chain, out var sim);

        bool disengaged = false;
        for (int i = 0; i < 20; i++)
        {
            chain.Step(0.10, 0.0, -1.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);
            if (rig.LastResult.AutoSteerDisengagedThisCycle) { disengaged = true; break; }
        }

        Assert.That(disengaged, Is.True);
        AssertImmediateDisengageWithZeroFallback(rig, PassiveImplementSteerService.ReverseNotSupportedReason);
    }

    [Test]
    public void BorrowedRollWarning_JointedWithoutDedicatedRoll_SurfacesWarningAndTelemetry()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, dedicatedImplementRoll: false, rateHz: 10);
        rig.EngageOnRecordedRoute(null, BuildStraightRoute(120.0, 1.0));

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 2.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);
        bool sawWarning = false;

        for (int i = 0; i < 5; i++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value with { RollSource = ImplementRollSource.None });
            PushTractorFix(rig, tf);
            if (rig.LastResult.StatusMessage == PassiveImplementSteerService.BorrowedRollWarningMessage) sawWarning = true;
        }

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
        Assert.That(sawWarning, Is.True);
        Assert.That(rig.PassiveSteer.GetTelemetrySnapshot().BorrowedRollWarningActive, Is.True);
        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
    }

    // =========================================================================
    // 6. Existing Guards, Passive-Disabled Parity & Free-Drive Preview
    // =========================================================================

    [Test]
    public void ExistingGuards_InnerObstacleGeoStop_MaxSpeed_AndHeadlandLift_RemainActive()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10);
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint> { new(-50, -10, 0), new(50, -10, 0), new(50, 90, 0), new(-50, 90, 0) }
            },
            InnerBoundaries = new List<BoundaryPolygon>
            {
                new()
                {
                    IsDriveThrough = false,
                    Points = new List<BoundaryPoint> { new(-10, 15, 0), new(10, 15, 0), new(10, 35, 0), new(-10, 35, 0) }
                }
            }
        };
        rig.Pipeline.SetBoundary(boundary);
        rig.Pipeline.SetHasActiveField(true);
        rig.Pipeline.SetHeadlandOn(true);
        rig.Pipeline.SetHeadlandLine(new List<Vec3>
        {
            new(-40, 0, 0), new(40, 0, 0), new(40, 70, 0), new(-40, 70, 0)
        });
        rig.Store.Machine.HydraulicLiftEnabled = true;

        SeedHealthyRecordedRoute(rig, out var chain, out var sim);
        bool sawGeoStop = false;
        for (int i = 0; i < 60; i++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);
            if (rig.LastResult.IsOutOfBounds) { sawGeoStop = true; break; }
        }
        Assert.That(sawGeoStop, Is.True);
        Assert.That(rig.Udp.LastMachinePgn![9], Is.EqualTo(1));

        // Headland hydraulic lift UP (2) when implement enters north headland zone (N = 70..90 inside outer boundary)
        using (var hlRig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 10))
        {
            hlRig.Pipeline.SetBoundary(boundary);
            hlRig.Pipeline.SetHasActiveField(true);
            hlRig.Pipeline.SetHeadlandOn(true);
            hlRig.Pipeline.SetHeadlandLine(new List<Vec3>
            {
                new(-40, 0, 0), new(40, 0, 0), new(40, 70, 0), new(-40, 70, 0)
            });
            hlRig.Store.Machine.HydraulicLiftEnabled = true;
            hlRig.EngageOnRecordedRoute(null, BuildStraightRoute(120.0, 1.0));
            var hlChain = new SlidingKinematicChain(hlRig.PassiveSteer.ChainConfig);
            hlChain.Reset(0.0, 78.0, 0.0);
            var hlSim = new MultiRateReceiverSimulator(hlRig.PassiveSteer.ChainConfig, updateRateHz: 10);
            for (int i = 0; i < 12; i++)
            {
                hlChain.Step(0.10, 0.0, 3.5, GroundSlope.Flat, GroundSlope.Flat);
                var (tfHl, imfHl) = hlSim.GenerateFixes(hlChain, FlatTerrainSurface.Instance);
                hlRig.ImplementReceiver.PushSimulatedFix(imfHl!.Value);
                PushTractorFix(hlRig, tfHl);
            }
            Assert.That(hlRig.LastResult.IsAutoSteerEngaged, Is.True);
            Assert.That(hlRig.LastResult.HydLiftState, Is.EqualTo(2), "Expected headland hydraulic lift raise (byte 2) while tool is in headland");
            Assert.That(hlRig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
        }

        // Max steer speed limit while actively engaged on the recorded route
        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
        rig.Pipeline.SetSimulatorEnabled(false);
        rig.Store.AutoSteer.MaxSteerSpeed = 20.0;
        chain.Step(0.10, 0.0, 8.0, GroundSlope.Flat, GroundSlope.Flat); // 28.8 km/h
        var (tfFast, imfFast) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(imfFast!.Value);
        PushTractorFix(rig, tfFast);
        Assert.That(rig.LastResult.AutoSteerDisengagedThisCycle, Is.True);
        Assert.That(rig.LastResult.DisengageReason, Does.Contain("maximum steering speed"));
        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
    }

    [Test]
    public void PassiveSteerDisabled_UsesTractorOnlyRecordedRouteGuide()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, passiveSteerEnabled: false, rateHz: 10);
        rig.EngageOnRecordedRoute(null, BuildStraightRoute(100.0, 1.0));
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.5, 5.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tf, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        PushTractorFix(rig, tf);

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.GreaterThan(0));
    }

    [Test]
    public void FreeDrivePreview_WhileRecordedRoutePlays_ReportsWorkingPointXteWithoutGoalOrBackgroundTrackOverwrite()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.Trailing, rateHz: 20);
        // Background selected track far away (x = 30 m) must NOT overwrite recorded-route XTE (x = 0 m)
        var bgTrack = TrackModel.FromABLine("FarAB", new Vec3(30.0, 0.0, 0.0), new Vec3(30.0, 200.0, 0.0));
        rig.Pipeline.SetActiveTrack(bgTrack, passNumber: 0, nudgeOffset: 0.0);
        rig.Pipeline.SetRecordedPathGuidance(null, BuildStraightRoute(150.0, 1.0), 0);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.45, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        for (int i = 0; i < 4; i++)
        {
            chain.Step(0.05, 0.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);
        }

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(rig.LastResult.Guidance.HasGoalPoint, Is.False);
        Assert.That(rig.LastResult.Guidance.CrossTrackError, Is.EqualTo(0.45).Within(0.08));
        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
    }

    // =========================================================================
    // 7. 50 Hz Zero-Allocation Hot-Path Gate
    // =========================================================================

    [Test]
    [Category("HotPath")]
    public void SteadyState50Hz_DuringRecordedPathPlayback_AllocatesZeroHeapBytes()
    {
        using var rig = new FullPipelineRig(ImplementLinkageType.TowBetweenTractor, rateHz: 50);
        var route = BuildTerraceCurveRoute(40.0, 40.0, 75.0, 60.0, spacingM: 1.0);
        var guide = new RecordedRouteGuide(null, route, 0);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 4.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);

        const int totalFixes = 120;
        var tFixes = new SimulatedReceiverFix[totalFixes];
        var iFixes = new SimulatedReceiverFix[totalFixes];
        var positions = new Position[totalFixes];
        for (int i = 0; i < totalFixes; i++)
        {
            chain.Step(0.02, 0.0, 4.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            tFixes[i] = tf;
            iFixes[i] = imf!.Value;
            positions[i] = new Position
            {
                Easting = tf.Easting,
                Northing = tf.Northing,
                Altitude = tf.AltitudeM,
                Heading = tf.HeadingRad * RadToDeg,
                Speed = tf.SpeedMs
            };
        }

        var reusableGps = new GpsData { IsValid = true, FixQuality = 4, RollValid = true, ImuValid = true };
        for (int i = 0; i < 40; i++)
        {
            reusableGps.UtcEpochMs = tFixes[i].UtcEpochMs;
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            rig.PassiveSteer.UpdateCycle(reusableGps, positions[i], rig.Plane, tFixes[i].Easting, tFixes[i].Northing, tFixes[i].HeadingRad, 0.0, 0.0, 0.0, false, true);
            rig.PassiveSteer.SolveRecordedPathGuidance(guide, false);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 40; i < 90; i++)
        {
            reusableGps.UtcEpochMs = tFixes[i].UtcEpochMs;
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            rig.PassiveSteer.UpdateCycle(reusableGps, positions[i], rig.Plane, tFixes[i].Easting, tFixes[i].Northing, tFixes[i].HeadingRad, 0.0, 0.0, 0.0, false, true);
            rig.PassiveSteer.SolveRecordedPathGuidance(guide, false);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(after - before, Is.EqualTo(0),
            $"UpdateCycle + SolveRecordedPathGuidance must allocate 0 B in steady state, got {after - before} B");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private sealed record RecordedScenarioOutcome(
        double P95WpErrorM,
        double EntryExitPeakM,
        bool Disengaged,
        string? DisengageReason,
        int RecordedFollowCalls,
        int SpyTrackGuidanceCalls);

    private static RecordedScenarioOutcome DriveRecordedRouteScenario(
        ImplementLinkageType linkage,
        List<Vec3> route,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double durationSec,
        double settleSec,
        bool passiveSteerEnabled,
        double? curveEntryStationM = null,
        double? curveExitStationM = null)
    {
        var rxMode = linkage is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
            ? ImplementReceiverSourceMode.Disabled
            : ImplementReceiverSourceMode.Gps2Port;

        using var rig = new FullPipelineRig(linkage, passiveSteerEnabled, dedicatedImplementRoll: true, receiverSource: rxMode, rateHz: rateHz);
        rig.EngageOnRecordedRoute(null, route, routeStartIndex: 0);
        rig.SpyTrackGuidance.ResetCount();

        var adapter = RecordedRoutePreviewAdapter.TryCreate(null, route, 0)!;
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var start = adapter.Preview.SampleAtTravelStation(2.0);
        chain.Reset(start.Easting, start.Northing, start.HeadingRad);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: rateHz);

        double dt = 1.0 / rateHz;
        int totalSteps = (int)Math.Round(durationSec * rateHz);
        int settleSteps = (int)Math.Round(settleSec * rateHz);
        var errors = new List<double>(totalSteps);
        double entryExitPeak = 0.0;
        double cmdSteer = 0.0;
        bool disengaged = false;
        string? reason = null;
        int segHint = 0;

        for (int step = 0; step < totalSteps; step++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tankSlope = linkage == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;
            chain.Step(dt, cmdSteer, speedMs, ts, islp, tankSlope);

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            if (imf.HasValue && rxMode != ImplementReceiverSourceMode.Disabled)
            {
                rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            }
            PushTractorFix(rig, tf);

            if (rig.LastResult.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                reason = rig.LastResult.DisengageReason;
                break;
            }

            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
            var wpProj = adapter.Preview.ProjectMonotonicByDistance(
                chain.State.WorkingPointE, chain.State.WorkingPointN, segHint,
                backMeters: 16.0, forwardMeters: 16.0, referenceHeadingRad: chain.State.WorkingPointHeadingRad);
            segHint = wpProj.SegmentIndex;

            if (step >= settleSteps)
            {
                double absErr = Math.Abs(wpProj.SignedCrossTrackM);
                errors.Add(absErr);
                if (curveEntryStationM.HasValue && Math.Abs(wpProj.StationM - curveEntryStationM.Value) <= 10.0)
                    entryExitPeak = Math.Max(entryExitPeak, absErr);
                if (curveExitStationM.HasValue && Math.Abs(wpProj.StationM - curveExitStationM.Value) <= 10.0)
                    entryExitPeak = Math.Max(entryExitPeak, absErr);
            }
        }

        return new RecordedScenarioOutcome(
            errors.Count > 0 ? Percentile(errors, 0.95) : double.NaN,
            entryExitPeak,
            disengaged,
            reason,
            rig.Pipeline.ActiveRecordedPath?.FollowCallCount ?? 0,
            rig.SpyTrackGuidance.CallCount);
    }

    private static void SeedHealthyRecordedRoute(
        FullPipelineRig rig,
        out SlidingKinematicChain chain,
        out MultiRateReceiverSimulator sim)
    {
        rig.EngageOnRecordedRoute(null, BuildStraightRoute(120.0, 1.0));
        chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 4.0, 0.0);
        sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);
        for (int i = 0; i < 4; i++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
        }
    }

    private static void AssertImmediateDisengageWithZeroFallback(FullPipelineRig rig, string expectedReason)
    {
        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(rig.LastResult.DisengageReason, Is.EqualTo(expectedReason));
        Assert.That(rig.LastResult.Guidance.SteerAngle, Is.EqualTo(0.0));
        Assert.That(rig.Udp.LastAutoSteerPgn, Is.Not.Null);
        Assert.That(rig.Udp.LastAutoSteerPgn![7] & 0x01, Is.EqualTo(0));
        Assert.That(rig.Pipeline.ActiveRecordedPath!.FollowCallCount, Is.EqualTo(0));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    private static void PushTractorFix(FullPipelineRig rig, SimulatedReceiverFix fix, int fixQuality = 4)
    {
        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(fix.Northing, fix.Easting));
        var data = new GpsData
        {
            UtcEpochMs = fix.UtcEpochMs,
            SentenceType = GpsSentenceType.Paogi,
            FixQuality = fix.IsRtkFixed ? fixQuality : Math.Min(fixQuality, 1),
            SatellitesInUse = 18,
            Hdop = 0.7,
            DifferentialAge = 0.4,
            RollValid = fix.RollSource == ImplementRollSource.Sensor,
            ImuValid = false,
            HasDualHeading = true,
            ImuRoll = fix.RollRad * RadToDeg,
            ImuPitch = fix.PitchRad * RadToDeg,
            CurrentPosition = new Position
            {
                Latitude = wgs.Latitude,
                Longitude = wgs.Longitude,
                Altitude = fix.AltitudeM,
                Easting = fix.Easting,
                Northing = fix.Northing,
                Heading = ImplementJointGeometry.NormalizeAngle(fix.HeadingRad) * RadToDeg,
                Speed = fix.SpeedMs
            }
        };
        rig.GpsService.UpdateGpsData(data);
    }

    private static List<Vec3> BuildStraightRoute(double lengthM, double spacingM)
    {
        var pts = new List<Vec3>();
        for (double y = 0.0; y <= lengthM + 1e-6; y += spacingM) pts.Add(new Vec3(0.0, y, 0.0));
        return pts;
    }

    private static List<Vec3> BuildTerraceCurveRoute(double leadM, double radiusM, double arcDeg, double exitM, double spacingM)
    {
        var pts = new List<Vec3>();
        for (double y = 0.0; y < leadM; y += spacingM) pts.Add(new Vec3(0.0, y, 0.0));
        double arcRad = arcDeg * DegToRad;
        for (double a = 0.0; a < arcRad; a += spacingM / radiusM)
            pts.Add(new Vec3(radiusM - radiusM * Math.Cos(a), leadM + radiusM * Math.Sin(a), a));
        double endE = radiusM - radiusM * Math.Cos(arcRad);
        double endN = leadM + radiusM * Math.Sin(arcRad);
        for (double d = 0.0; d <= exitM; d += spacingM)
            pts.Add(new Vec3(endE + d * Math.Sin(arcRad), endN + d * Math.Cos(arcRad), arcRad));
        return pts;
    }

    private static List<Vec3> BuildRoundedLapRoute(double straightLenM, double cornerRadiusM, double spacingM)
    {
        var pts = new List<Vec3>();
        double x = 0.0, y = 0.0, h = 0.0;
        void AddLine(double len)
        {
            int steps = Math.Max(1, (int)Math.Round(len / spacingM));
            for (int i = 0; i < steps; i++)
            {
                pts.Add(new Vec3(x, y, h));
                x += (len / steps) * Math.Sin(h);
                y += (len / steps) * Math.Cos(h);
            }
        }
        void AddRightTurn()
        {
            double cx = x + cornerRadiusM * Math.Cos(h);
            double cy = y - cornerRadiusM * Math.Sin(h);
            double startPhi = Math.Atan2(x - cx, y - cy);
            int steps = Math.Max(4, (int)Math.Round((cornerRadiusM * Math.PI * 0.5) / spacingM));
            for (int i = 0; i < steps; i++)
            {
                double frac = (double)i / steps;
                double phi = startPhi + frac * Math.PI * 0.5;
                pts.Add(new Vec3(cx + cornerRadiusM * Math.Sin(phi), cy + cornerRadiusM * Math.Cos(phi), h + frac * Math.PI * 0.5));
            }
            h += Math.PI * 0.5;
            double endPhi = startPhi + Math.PI * 0.5;
            x = cx + cornerRadiusM * Math.Sin(endPhi);
            y = cy + cornerRadiusM * Math.Cos(endPhi);
        }

        AddLine(straightLenM); AddRightTurn();
        AddLine(straightLenM); AddRightTurn();
        AddLine(straightLenM); AddRightTurn();
        AddLine(straightLenM); AddRightTurn();
        pts.Add(new Vec3(0.0, 0.0, 0.0));
        return pts;
    }

    private static double Percentile(List<double> values, double q)
    {
        values.Sort();
        int idx = Math.Clamp((int)Math.Ceiling(q * values.Count) - 1, 0, values.Count - 1);
        return values[idx];
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir) : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir) : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
