// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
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
/// Phase 8 ("Integration on lines") Full-Rig End-to-End Integration &amp; Safety Gate Suite.
/// Drives the real <see cref="GpsPipelineService"/>, <see cref="AutoSteerService"/>,
/// <see cref="ImplementReceiverService"/>, <see cref="PassiveImplementSteerService"/>,
/// <see cref="ConfigurationService"/>, and <see cref="FieldService"/> across AB lines,
/// R = 40 m terrace curves, 8° side hills, 4% downhill grades, real NMEA datagrams,
/// lifecycle persistence, zero-allocation steady-state checks, and every safety stop.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase8LineIntegrationTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed12MphMs = 5.36448; // 12.0 mph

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
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase8Tests_" + Guid.NewGuid().ToString("N"));
            string vehiclesDir = Path.Combine(TempRoot, "Vehicles");
            string toolsDir = Path.Combine(TempRoot, "Tools");
            string pairingsDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            string settingsPath = Path.Combine(TempRoot, "appsettings.json");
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
            var appSettings = new AppSettings
            {
                FieldsDirectory = Path.Combine(TempRoot, "Fields"),
                ImplementReceiverSource = (int)receiverSource,
                ImplementGpsUpdateRate = rateHz,
                GpsUpdateRate = rateHz
            };
            settingsSvc.Settings.Returns(appSettings);
            settingsSvc.GetSettingsFilePath().Returns(settingsPath);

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
            var youTurnCreation = new YouTurnCreationService(
                NullLogger<YouTurnCreationService>.Instance,
                new PolygonOffsetService(),
                Store);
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
            Pipeline.SetSimulatorEnabled(true); // avoid real-tractor min-speed kickout during low-speed fault tests unless testing speed limits
            Pipeline.SynchronousMode = true;
            Pipeline.CycleCompleted += r => Results.Add(r);
            Pipeline.Start();
        }

        public static void ConfigureRigGeometry(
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

        public void EngageOnTrack(TrackModel track, int passNumber = 0, double nudgeOffset = 0.0)
        {
            Pipeline.SetActiveTrack(track, passNumber, nudgeOffset);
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
            try
            {
                if (Directory.Exists(TempRoot))
                {
                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup contention on Windows
            }
        }
    }

    // =========================================================================
    // 1. PHASE 8 PROPOSED ACCURACY GATE A:
    //    8° Side Hill + 4% Downhill Straight AB Line at 12 mph (P95 <= 5.0 cm)
    //    Through REAL GpsPipelineService + ImplementReceiverService + NMEA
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
    public void GateA_Straight8DegSideHill4PercentDownhillAt12Mph_RealPipelineAndNmea_WorkingPointP95Within5CmAndBeatsTractorOnly(
        ImplementLinkageType linkage,
        int rateHz)
    {
        var abTrack = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var mpcOutcome = DriveRealPipelineScenario(
            linkage,
            abTrack,
            terrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 22.0,
            settleSec: 6.0,
            passiveSteerEnabled: true,
            useRealNmeaDatagrams: true);

        var tractorOnlyOutcome = DriveRealPipelineScenario(
            linkage,
            abTrack,
            terrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 22.0,
            settleSec: 6.0,
            passiveSteerEnabled: false,
            useRealNmeaDatagrams: true);

        Assert.That(mpcOutcome.Disengaged, Is.False,
            $"[{linkage} @ {rateHz} Hz] Unexpected AutoSteer disengage: {mpcOutcome.DisengageReason}");
        Assert.That(mpcOutcome.SpyTrackGuidanceCalls, Is.EqualTo(0),
            "Passive implement steering must never invoke tractor-only TrackGuidanceService");
        Assert.That(mpcOutcome.P95WorkingPointErrorM, Is.LessThanOrEqualTo(0.050),
            $"[{linkage} @ {rateHz} Hz] Real-pipeline straight 8° side-hill P95 ({mpcOutcome.P95WorkingPointErrorM * 100:F2} cm) exceeded 5.0 cm gate");
        Assert.That(mpcOutcome.P95WorkingPointErrorM, Is.LessThan(tractorOnlyOutcome.P95WorkingPointErrorM),
            $"[{linkage} @ {rateHz} Hz] Passive implement steer P95 ({mpcOutcome.P95WorkingPointErrorM * 100:F2} cm) must beat tractor-only ({tractorOnlyOutcome.P95WorkingPointErrorM * 100:F2} cm)");
    }

    // =========================================================================
    // 2. PHASE 8 PROPOSED ACCURACY GATE B:
    //    R = 40 m Terrace Curve, 8° Side Hill, 4% Downhill at 12 mph
    //    (P95 <= 10.0 cm, Curve Entry/Exit Peak <= 15.0 cm)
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
    public void GateB_TerraceCurveR40m_8DegSideHill4PercentDownhillAt12Mph_RealPipeline_Meets10CmP95And15CmEntryExitGate(
        ImplementLinkageType linkage,
        int rateHz)
    {
        const double leadM = 45.0;
        const double radiusM = 40.0;
        const double arcDeg = 75.0;
        const double exitM = 45.0;
        double arcLenM = radiusM * (arcDeg * DegToRad);

        var (curveTrack, referencePreview) = BuildTerraceCurveTrack(leadM, radiusM, arcDeg, exitM);
        var terrain = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var mpcOutcome = DriveRealPipelineScenario(
            linkage,
            curveTrack,
            terrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 25.0,
            settleSec: 5.5,
            passiveSteerEnabled: true,
            useRealNmeaDatagrams: false,
            referencePreview: referencePreview,
            curveEntryStationM: leadM,
            curveExitStationM: leadM + arcLenM);

        var tractorOnlyOutcome = DriveRealPipelineScenario(
            linkage,
            curveTrack,
            terrain,
            rateHz: rateHz,
            speedMs: Speed12MphMs,
            durationSec: 25.0,
            settleSec: 5.5,
            passiveSteerEnabled: false,
            useRealNmeaDatagrams: false,
            referencePreview: referencePreview,
            curveEntryStationM: leadM,
            curveExitStationM: leadM + arcLenM);

        Assert.That(mpcOutcome.Disengaged, Is.False,
            $"[{linkage} @ {rateHz} Hz] Unexpected AutoSteer disengage on terrace curve: {mpcOutcome.DisengageReason}");
        Assert.That(mpcOutcome.SpyTrackGuidanceCalls, Is.EqualTo(0));
        Assert.That(mpcOutcome.P95WorkingPointErrorM, Is.LessThanOrEqualTo(0.100),
            $"[{linkage} @ {rateHz} Hz] Real-pipeline terrace curve P95 ({mpcOutcome.P95WorkingPointErrorM * 100:F2} cm) exceeded 10.0 cm gate");
        Assert.That(mpcOutcome.EntryExitPeakErrorM, Is.LessThanOrEqualTo(0.150),
            $"[{linkage} @ {rateHz} Hz] Real-pipeline terrace curve entry/exit peak ({mpcOutcome.EntryExitPeakErrorM * 100:F2} cm) exceeded 15.0 cm gate");
        Assert.That(mpcOutcome.P95WorkingPointErrorM, Is.LessThan(tractorOnlyOutcome.P95WorkingPointErrorM),
            $"[{linkage} @ {rateHz} Hz] Passive implement steer P95 ({mpcOutcome.P95WorkingPointErrorM * 100:F2} cm) must beat tractor-only ({tractorOnlyOutcome.P95WorkingPointErrorM * 100:F2} cm)");
    }

    // =========================================================================
    // 3. MULTI-RATE ASYNCHRONOUS REAL NMEA & CUSTOM UDP SOCKET INGESTION
    // =========================================================================

    [Test]
    public void MultiRateAsyncNmea_50HzTractorAnd10HzImplementOverGps2Port_IsolatesStreamsAndMeets5CmGate()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 50);

        Assert.That(rig.ImplementReceiver.ShouldInterceptUdpSource(GpsSource.Gps2), Is.True);
        Assert.That(rig.ImplementReceiver.ShouldInterceptUdpSource(GpsSource.ModulePort), Is.False);

        var abTrack = BuildNorthAbTrack();
        rig.EngageOnTrack(abTrack);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = -0.04, RidgeHeightM = 0.0 };
        var sim50 = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);

        double cmdSteer = 0.0;
        var settledErrors = new List<double>();
        const int totalSteps = 900; // 18 s at 50 Hz
        const int settleSteps = 300; // 6 s settle

        for (int step = 0; step < totalSteps; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, cmdSteer, Speed12MphMs, tSlope, iSlope);

            var (tFix, iFix) = sim50.GenerateFixes(chain, terrain);
            int todMs = (int)(36_000_000 + step * 20); // 10:00:00.000 UTC + 20 ms/step

            // Implement receiver arrives only every 5th tick (10 Hz = 100 ms) as a real $PAOGI NMEA datagram on GPS2
            if (step % 5 == 0 && iFix.HasValue)
            {
                byte[] implPaogi = BuildPaogiDatagram(rig.Plane, iFix.Value, todMs, includeRoll: true);
                rig.ImplementReceiver.ProcessGpsDatagram(implPaogi, GpsSource.Gps2);
            }

            // Tractor receiver arrives every tick (50 Hz = 20 ms) as a real $PAOGI NMEA datagram on ModulePort
            byte[] tractorPaogi = BuildPaogiDatagram(rig.Plane, tFix, todMs, includeRoll: true);
            rig.AutoSteerService.ProcessGpsDatagram(tractorPaogi, GpsSource.ModulePort);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Disengaged at step {step}: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;

            if (step >= settleSteps)
            {
                settledErrors.Add(Math.Abs(chain.State.WorkingPointE));
            }
        }

        double p95 = Percentile(settledErrors, 0.95);
        Assert.That(p95, Is.LessThanOrEqualTo(0.050),
            $"Async 50 Hz tractor / 10 Hz implement real-NMEA P95 ({p95 * 100:F2} cm) exceeded 5.0 cm gate");
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    [Test]
    public void CustomUdpPortSocket_RealUdpDatagramOverLoopback_IngestsKsxtAndPaogiFixesCleanly()
    {
        // Pick an ephemeral free UDP port
        int freePort;
        using (var probe = new UdpClient(0))
        {
            freePort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.CustomUdpPort,
            rateHz: 10);

        rig.Store.Connections.ImplementReceiverPort = freePort;
        Assert.That(rig.ImplementReceiver.ActiveSourceMode, Is.EqualTo(ImplementReceiverSourceMode.CustomUdpPort));
        Assert.That(rig.ImplementReceiver.ActivePort, Is.EqualTo(freePort));

        var fix = new SimulatedReceiverFix(
            UtcEpochMs: 10_000,
            Easting: 12.5,
            Northing: 48.2,
            AltitudeM: 310.0,
            GroundElevationM: 308.0,
            HeadingRad: 0.15,
            RollRad: 4.5 * DegToRad,
            PitchRad: -1.0 * DegToRad,
            SpeedMs: 4.2,
            IsRtkFixed: true,
            RollSource: ImplementRollSource.Sensor);

        byte[] paogi = BuildPaogiDatagram(rig.Plane, fix, 43_200_000, includeRoll: true);
        using var sender = new UdpClient();
        sender.Send(paogi, paogi.Length, new IPEndPoint(IPAddress.Loopback, freePort));

        ImplementGpsPacket received = default;
        bool gotPacket = SpinWait.SpinUntil(() => rig.ImplementReceiver.TryGetLatestPacket(out received), TimeSpan.FromSeconds(2));

        Assert.That(gotPacket, Is.True, "Expected custom UDP socket on ImplementReceiverService to receive $PAOGI packet");
        Assert.That(received.FixQuality, Is.EqualTo(4));
        Assert.That(received.RollValid, Is.True);
        Assert.That(received.RollDeg, Is.EqualTo(4.5).Within(0.05));
        Assert.That(rig.ImplementReceiver.IsConnected, Is.True);
    }

    // =========================================================================
    // 4. MOUNTED OPTIONAL RECEIVER, BORROWED-ROLL WARNING, OFFSET PASS, 0-ALLOC
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    public void MountedImplements_WorkWithImplementReceiverDisabled_AndWithOptionalImplementReceiverEnabled(
        ImplementLinkageType linkage)
    {
        var abTrack = BuildNorthAbTrack();
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = 0.0, RidgeHeightM = 0.0 };

        // 1. No implement receiver configured (Disabled) -> computed from tractor pose + hitch config
        var withoutRx = DriveRealPipelineScenario(
            linkage,
            abTrack,
            terrain,
            rateHz: 20,
            speedMs: Speed12MphMs,
            durationSec: 16.0,
            settleSec: 5.0,
            passiveSteerEnabled: true,
            useRealNmeaDatagrams: false,
            receiverSourceOverride: ImplementReceiverSourceMode.Disabled);

        Assert.That(withoutRx.Disengaged, Is.False);
        Assert.That(withoutRx.P95WorkingPointErrorM, Is.LessThanOrEqualTo(0.050));

        // 2. Optional implement receiver enabled (Gps2Port) -> fused cleanly
        var withRx = DriveRealPipelineScenario(
            linkage,
            abTrack,
            terrain,
            rateHz: 20,
            speedMs: Speed12MphMs,
            durationSec: 16.0,
            settleSec: 5.0,
            passiveSteerEnabled: true,
            useRealNmeaDatagrams: false,
            receiverSourceOverride: ImplementReceiverSourceMode.Gps2Port);

        Assert.That(withRx.Disengaged, Is.False,
            $"[{linkage} withRx] Unexpected disengage: {withRx.DisengageReason}");
        Assert.That(withRx.P95WorkingPointErrorM, Is.LessThanOrEqualTo(0.050));
    }

    [Test]
    public void JointedImplementOnBorrowedRoll_RaisesExplicitOperatorWarning_AndTracks8DegSideHillAccurately()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: false,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 20);

        var abTrack = BuildNorthAbTrack();
        rig.EngageOnTrack(abTrack);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = 0.0, RidgeHeightM = 0.0 };
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };

        double cmdSteer = 0.0;
        var settledErrors = new List<double>();

        for (int step = 0; step < 360; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, Speed12MphMs, tSlope, iSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            // Physical implement antenna leans with true terrain roll, but receiver reports NO roll (RollSource = None)
            var (leanAntE, leanAntN) = chain.GetImplementAntennaPosition(iSlope.CrossSlopeRad);
            var unrolledImplFix = iFix!.Value with
            {
                Easting = leanAntE,
                Northing = leanAntN,
                HeadingRad = 0.0,
                RollRad = 0.0,
                PitchRad = 0.0,
                RollSource = ImplementRollSource.None
            };

            rig.ImplementReceiver.PushSimulatedFix(unrolledImplFix);
            PushTractorSimulatedFix(rig, tFix);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Unexpected disengage at step {step}: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
            if (step >= 120)
            {
                settledErrors.Add(Math.Abs(chain.State.WorkingPointE));
            }
        }

        var tel = rig.PassiveSteer.GetTelemetrySnapshot();
        Assert.That(tel.BorrowedRollWarningActive, Is.True,
            "Running a jointed implement without a dedicated implement roll sensor MUST surface an explicit operator accuracy warning");
        Assert.That(tel.ActiveRollSource, Is.EqualTo(ImplementRollSource.BorrowedFromTractor));
        Assert.That(Percentile(settledErrors, 0.95), Is.LessThanOrEqualTo(0.055));
    }

    [Test]
    public void ParallelPassWithLateralToolOffset_GuidesWorkingPointToExactPassCenterlineWithoutDoubleCountingOffset()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 20);

        // Pass 1 (8.0 m East of reference AB line) with a +0.75 m right-offset implement
        rig.Store.Tool.Offset = 0.75;
        var abTrack = BuildNorthAbTrack();
        rig.EngageOnTrack(abTrack, passNumber: 1, nudgeOffset: 0.25);
        const double expectedPassEasting = 8.25; // 1 * 8.0m + 0.25m nudge

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        // Tractor starts near expectedPassEasting - 0.75m so working point starts near 8.25m
        chain.Reset(expectedPassEasting - 0.75, 0.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        double cmdSteer = 0.0;
        var settledWpErrors = new List<double>();
        for (int step = 0; step < 240; step++)
        {
            chain.Step(0.05, cmdSteer, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Unexpected disengage at step {step}: {rig.LastResult.DisengageReason}");
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
            if (step >= 100)
            {
                settledWpErrors.Add(Math.Abs(chain.State.WorkingPointE - expectedPassEasting));
            }
        }

        Assert.That(Percentile(settledWpErrors, 0.95), Is.LessThan(0.025),
            "Working point with lateral Tool.Offset must land directly on the offset+nudged pass centerline");
    }

    [Test]
    public void SteadyStateHotPath_50HzSupervisorUpdateAndSolve_AllocatesZeroHeapBytes()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 50);

        // Replace default spatial track memory with NoOpTrackMemory or pre-warmed ring capacity to verify steady-state 0-alloc
        var abTrack = BuildNorthAbTrack();
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 6.0, DownhillGradeRatio = -0.02, RidgeHeightM = 0.0 };
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);

        var reusableGpsData = new GpsData
        {
            FixQuality = 4,
            SatellitesInUse = 18,
            Hdop = 0.7,
            DifferentialAge = 0.4,
            ImuValid = true,
            RollValid = true,
            HasDualHeading = true,
            CurrentPosition = new Position()
        };

        // Pre-fill TractorTrackSpatialMemory past its steady-state ring capacity (2048 samples) + JIT Tier-1 warmup
        double cmdSteer = 0.0;
        for (int i = 0; i < 2200; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, cmdSteer, 4.5, ts, islp);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);

            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PopulateReusableGpsData(reusableGpsData, tFix);
            rig.PassiveSteer.UpdateCycle(
                reusableGpsData,
                reusableGpsData.CurrentPosition,
                rig.Plane,
                tFix.Easting,
                tFix.Northing,
                tFix.HeadingRad,
                tFix.RollRad * RadToDeg,
                driftE: 0.0,
                driftN: 0.0,
                isReverse: false,
                autoSteerEngaged: true);

            var outcome = rig.PassiveSteer.SolveLineGuidance(
                abTrack,
                passNumber: 0,
                nudgeOffset: 0.0,
                isHeadingSameWay: true,
                isReverse: false,
                youTurnArmedWithPath: false);
            cmdSteer = outcome.SteerAngleDeg;
        }

        // Pre-generate 350 continuous steady-state fixes (300 warmup + 50 measured)
        // so simulator fixture calls and backwards cell crossings are outside the measured block.
        const int warmupFixCount = 300;
        const int measuredFixCount = 50;
        const int totalFixCount = warmupFixCount + measuredFixCount;
        var tFixes = new SimulatedReceiverFix[totalFixCount];
        var iFixes = new SimulatedReceiverFix[totalFixCount];
        var positions = new Position[totalFixCount];
        for (int i = 0; i < totalFixCount; i++)
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.02, 0.0, 4.5, ts, islp);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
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

        // Warm up on passNumber=1 so the offset preview cache and JIT Tier-1 paths are already populated
        for (int i = 0; i < warmupFixCount; i++)
        {
            var tf = tFixes[i];
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            reusableGpsData.UtcEpochMs = tf.UtcEpochMs;
            reusableGpsData.ImuRoll = tf.RollRad * RadToDeg;
            reusableGpsData.ImuPitch = tf.PitchRad * RadToDeg;

            rig.PassiveSteer.UpdateCycle(
                reusableGpsData,
                positions[i],
                rig.Plane,
                tf.Easting,
                tf.Northing,
                tf.HeadingRad,
                tf.RollRad * RadToDeg,
                driftE: 0.0,
                driftN: 0.0,
                isReverse: false,
                autoSteerEngaged: true);

            var outcome = rig.PassiveSteer.SolveLineGuidance(
                abTrack,
                passNumber: 1,
                nudgeOffset: 0.15,
                isHeadingSameWay: true,
                isReverse: false,
                youTurnArmedWithPath: false);
            _ = outcome.SteerAngleDeg;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = warmupFixCount; i < totalFixCount; i++)
        {
            var tf = tFixes[i];
            rig.ImplementReceiver.PushSimulatedFix(iFixes[i]);
            reusableGpsData.UtcEpochMs = tf.UtcEpochMs;
            reusableGpsData.ImuRoll = tf.RollRad * RadToDeg;
            reusableGpsData.ImuPitch = tf.PitchRad * RadToDeg;

            rig.PassiveSteer.UpdateCycle(
                reusableGpsData,
                positions[i],
                rig.Plane,
                tf.Easting,
                tf.Northing,
                tf.HeadingRad,
                tf.RollRad * RadToDeg,
                0.0,
                0.0,
                isReverse: false,
                autoSteerEngaged: true);

            var outcome = rig.PassiveSteer.SolveLineGuidance(
                abTrack,
                passNumber: 1,
                nudgeOffset: 0.15,
                isHeadingSameWay: true,
                isReverse: false,
                youTurnArmedWithPath: false);
            _ = outcome.SteerAngleDeg;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(allocAfter - allocBefore, Is.EqualTo(0),
            $"Expected 0 steady-state heap bytes allocated across PushSimulatedFix + UpdateCycle + SolveLineGuidance, got {allocAfter - allocBefore} B");
    }

    // =========================================================================
    // 5. EVERY SAFETY STOP & NON-NEGOTIABLE ZERO-FALLBACK GATE TESTS
    // =========================================================================

    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void SafetyStop_MissingRequiredImplementReceiverOnJointedImplement_DisengagesImmediatelyWithZeroFallback(
        ImplementLinkageType linkage)
    {
        using var rig = new FullPipelineRig(
            linkage,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: false,
            receiverSource: ImplementReceiverSourceMode.Disabled,
            rateHz: 10);

        rig.EngageOnTrack(BuildNorthAbTrack());

        var tFix = new SimulatedReceiverFix(1000, 0.0, 5.0, 103.0, 100.0, 0.0, 0.0, 0.0, 4.0, IsRtkFixed: true, ImplementRollSource.Sensor);
        PushTractorSimulatedFix(rig, tFix);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.MissingImplementReceiverReason);
    }

    [Test]
    public void SafetyStop_JointedImplementWaitingForFirstImplementFix_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        rig.EngageOnTrack(BuildNorthAbTrack());

        // Receiver source is configured, but no implement packet has arrived yet
        var tFix = new SimulatedReceiverFix(1000, 0.0, 5.0, 103.0, 100.0, 0.0, 0.0, 0.0, 4.0, IsRtkFixed: true, ImplementRollSource.Sensor);
        PushTractorSimulatedFix(rig, tFix);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.WaitingForImplementFixReason);
    }

    [Test]
    public void SafetyStop_LostImplementFix_BridgesUpTo300Ms_AndDisengagesPast300MsWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        rig.EngageOnTrack(BuildNorthAbTrack());
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 0.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10); // 100 ms / step

        // Seed 15 healthy 10 Hz fixes
        for (int i = 0; i < 15; i++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Unexpected disengage at step {i}: {rig.LastResult.DisengageReason}");
        }

        // Drop 3 implement fixes (100 ms, 200 ms, 300 ms): must bridge safely without disengaging!
        for (int drop = 1; drop <= 3; drop++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            PushTractorSimulatedFix(rig, tFix);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True, $"Should bridge at {drop * 100} ms dropout");
            Assert.That(rig.LastResult.AutoSteerDisengagedThisCycle, Is.False);
        }

        // 4th dropped fix (400 ms > 300 ms limit): MUST disengage immediately with zero fallback!
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tFixLost, _) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        PushTractorSimulatedFix(rig, tFixLost);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.LostImplementFixReason);
    }

    [TestCase(5)] // RTK Float
    [TestCase(2)] // DGPS
    [TestCase(0)] // No fix
    public void SafetyStop_MissingOrLostTractorRtk_DisengagesImmediatelyEvenWhenRtkAlarmActionIsWarnOnly(
        int degradedFixQuality)
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        // Even if global RTK alarm action is set to 0 (Warn only), passive implement steering MUST disengage!
        rig.Store.Connections.RtkLostAlarm = false;
        rig.Store.Connections.RtkLostAction = 0;

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
        PushTractorSimulatedFix(rig, tFix, fixQualityOverride: degradedFixQuality);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.MissingTractorRtkReason);
    }

    [Test]
    public void SafetyStop_LostTractorRollCorrection_RealPandaNoImuSentinel65535_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);

        // Send a real $PANDA sentence with field 12 = 65535 ("no IMU" sentinel -> RollValid = false!)
        byte[] pandaNoImu = BuildPandaDatagram(rig.Plane, tFix, 45_000_000, imuDisconnectedSentinel: true);
        rig.Store.Connections.IsDualGps = false;
        rig.AutoSteerService.ProcessGpsDatagram(pandaNoImu, GpsSource.ModulePort);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.LostTractorRollReason);
    }

    [Test]
    public void SafetyStop_LostDedicatedImplementRollSensor_NeverMasksWithBorrowedRoll_DisengagesImmediately()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true, // operator configured a dedicated implement roll sensor!
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        // Dedicated implement roll sensor drops out (empty roll field in $PAOGI -> RollValid = false)
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        byte[] implNoRollPaogi = BuildPaogiDatagram(rig.Plane, iFix!.Value, 46_000_000, includeRoll: false);
        rig.ImplementReceiver.ProcessGpsDatagram(implNoRollPaogi, GpsSource.Gps2);
        byte[] tractorPaogi = BuildPaogiDatagram(rig.Plane, tFix, 46_000_000, includeRoll: true);
        rig.AutoSteerService.ProcessGpsDatagram(tractorPaogi, GpsSource.ModulePort);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.LostDedicatedImplementRollReason);
    }

    [Test]
    public void SafetyStop_ImplausibleTongueLengthResidual_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        // Implement fix jumps 4.5 m behind physical tongue length (corrupted receiver / wrong hitch config)
        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        var badGeometryImplFix = iFix!.Value with { Northing = iFix.Value.Northing - 4.5 };
        rig.ImplementReceiver.PushSimulatedFix(badGeometryImplFix);
        PushTractorSimulatedFix(rig, tFix);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.TongueGeometryMismatchReason);
    }

    [Test]
    public void SafetyStop_ExcessiveHitchArticulationJackknife_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        rig.Store.Tool.MaxArticulationAngleDeg = 45.0;
        rig.EngageOnTrack(BuildNorthAbTrack());

        // Construct a geometrically valid tongue distance at 62 deg articulation (> 45 deg limit!)
        var cfg = rig.PassiveSteer.ChainConfig;
        double tractorE = 0.0, tractorN = 10.0, tractorH = 0.0;
        double hitchE = tractorE;
        double hitchN = tractorN - cfg.TractorHitchLength;
        double implHeading = -62.0 * DegToRad; // 62 deg joint articulation!
        double implAxleE = hitchE - Math.Sin(implHeading) * cfg.ImplementHitchLength;
        double implAxleN = hitchN - Math.Cos(implHeading) * cfg.ImplementHitchLength;

        var (tAntE, tAntN) = ImplementJointGeometry.ProjectTractorAxleToAntenna(cfg, tractorE, tractorN, tractorH, 0.0);
        var (iAntE, iAntN) = ImplementJointGeometry.ProjectImplementAxleToAntenna(cfg, implAxleE, implAxleN, implHeading, 0.0);

        var tFix = new SimulatedReceiverFix(1000, tAntE, tAntN, 103.1, 100.0, tractorH, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor);
        var iFix = new SimulatedReceiverFix(1000, iAntE, iAntN, 102.0, 100.0, implHeading, 0.0, 0.0, 3.0, true, ImplementRollSource.Sensor);

        rig.ImplementReceiver.PushSimulatedFix(iFix);
        PushTractorSimulatedFix(rig, tFix);

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.ExcessiveArticulationReason);
    }

    [Test]
    public void SafetyStop_RunawayWorkingPointCrossTrackError_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        rig.Store.Tool.MaxWorkingPointErrorM = 1.20;
        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        // Inject a sudden 2.4 m runaway working-point excursion off the active AB line (> 1.20 m MaxWorkingPointErrorM)
        chain.Step(0.10, 0.0, 3.5, GroundSlope.Flat, GroundSlope.Flat);
        var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(iFix!.Value with { Easting = iFix.Value.Easting + 2.40 });
        PushTractorSimulatedFix(rig, tFix with { Easting = tFix.Easting + 2.40 });

        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.RunawayWorkingPointErrorReason);
    }

    [Test]
    public void ExistingGuards_BoundaryGeoStop_SpeedLimit_AndHeadlandLift_RemainActiveWithPassiveImplementSteer()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        // Configure a 100m x 100m field boundary (-50..50 E, -10..90 N) and inner headland (-40..40 E, 0..70 N)
        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint>
                {
                    new(-50, -10, 0), new(50, -10, 0), new(50, 90, 0), new(-50, 90, 0)
                }
            }
        };
        var headland = new List<Vec3>
        {
            new(-40, 0, 0), new(40, 0, 0), new(40, 70, 0), new(-40, 70, 0)
        };
        rig.Store.Machine.HydraulicLiftEnabled = true;
        rig.Pipeline.SetBoundary(boundary);
        rig.Pipeline.SetHeadlandLine(headland);
        rig.Pipeline.SetHeadlandOn(true);
        rig.Pipeline.SetHasActiveField(true);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        // 1. Drive into headland zone (N = 78..82 m is inside outer boundary -10..90, outside headland 0..70)
        //    Feed several fixes after entering so the EKF tracks the implement working point past N = 70.
        chain.Reset(0.0, 82.0, 0.0);
        for (int i = 0; i < 12; i++)
        {
            chain.Step(0.10, 0.0, 3.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFixHl, iFixHl) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFixHl!.Value);
            PushTractorSimulatedFix(rig, tFixHl);
        }

        Assert.That(rig.LastResult.HydLiftState, Is.EqualTo(2), "Implement in headland must command hydraulic lift UP (2)");

        // 2. Drive outside outer boundary (N = 105 m > 90 m fence) -> IsOutOfBounds + GeoStop in PGN 239!
        chain.Reset(0.0, 105.0, 0.0);
        chain.Step(0.10, 0.0, 3.5, GroundSlope.Flat, GroundSlope.Flat);
        var (tFixOob, iFixOob) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(iFixOob!.Value);
        PushTractorSimulatedFix(rig, tFixOob);

        Assert.That(rig.LastResult.IsOutOfBounds, Is.True, "Fence out-of-bounds GeoStop guard must stay active");
        Assert.That(rig.Udp.LastMachinePgn, Is.Not.Null);
        Assert.That(rig.Udp.LastMachinePgn![9], Is.EqualTo(1), "PGN 239 byte 9 GeoStop must be 1 when out of bounds");

        // 3. Real-hardware max steer speed limit kickout (fresh engaged rig so step 2's boundary jump cannot pre-disengage)
        using var speedRig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);
        SeedHealthyEngagedTrailingRig(speedRig, out var speedChain, out var speedSim);
        speedRig.Pipeline.SetSimulatorEnabled(false);
        speedRig.Store.AutoSteer.MaxSteerSpeed = 25.0; // 25 km/h max
        speedChain.Step(0.10, 0.0, 10.0, GroundSlope.Flat, GroundSlope.Flat); // 36 km/h > 25 km/h
        var (tFixFast, iFixFast) = speedSim.GenerateFixes(speedChain, FlatTerrainSurface.Instance);
        speedRig.ImplementReceiver.PushSimulatedFix(iFixFast!.Value);
        PushTractorSimulatedFix(speedRig, tFixFast);

        Assert.That(speedRig.LastResult.AutoSteerDisengagedThisCycle, Is.True,
            $"Expected speed-limit disengage; IsEngaged={speedRig.LastResult.IsAutoSteerEngaged}, reason={speedRig.LastResult.DisengageReason}");
        Assert.That(speedRig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(speedRig.LastResult.DisengageReason, Does.Contain("maximum steering speed"));
    }

    [Test]
    public void SafetyStop_ReverseWhileEngaged_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        // Drive backwards (South: N decreasing while dual-antenna heading stays 0° North)
        // so GpsHeadingFusionService latches IsReverse = true.
        bool disengaged = false;
        for (int step = 0; step < 20; step++)
        {
            chain.Step(0.10, 0.0, -1.5, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);

            if (rig.LastResult.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                break;
            }
        }

        Assert.That(disengaged, Is.True, "Reversing while engaged must disengage passive implement steering");
        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            PassiveImplementSteerService.ReverseNotSupportedReason);
    }

    [Test]
    public void SafetyStop_PastEndOfFiniteCurveWithoutYouTurn_DisengagesImmediatelyWithZeroFallback()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        // Build a short open curve (IsClosed = false, IsRow = false) with no U-turn enabled.
        // Note: PassiveImplementSteerService extends open curves by CurveProcessing.DefaultExtension (200 m),
        // so we drive straight past the 200 m tangent extension into the end of the line.
        var (curveTrack, _) = BuildTerraceCurveTrack(straightLeadM: 10.0, radiusM: 50.0, arcAngleDeg: 10.0, straightExitM: 10.0);
        rig.EngageOnTrack(curveTrack);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 2.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);

        double cmdSteer = 0.0;
        bool disengaged = false;
        // Total curve length ~29 m + 200 m extension = ~229 m; at 5.36 m/s that's ~43 s (430 steps @ 10 Hz).
        for (int step = 0; step < 520; step++)
        {
            chain.Step(0.10, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);

            if (rig.LastResult.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                break;
            }
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        Assert.That(disengaged, Is.True, "Driving past the end of a finite open curve without a U-turn must disengage");
        AssertImmediateSafetyDisengageWithZeroFallback(
            rig,
            GpsPipelineService.PastEndOfCurveReason);
    }

    [Test]
    public void ExistingGuards_InnerBoundaryObstacle_TriggersOutOfBoundsAndGeoStop()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        var boundary = new Boundary
        {
            OuterBoundary = new BoundaryPolygon
            {
                Points = new List<BoundaryPoint>
                {
                    new(-50, -10, 0), new(50, -10, 0), new(50, 90, 0), new(-50, 90, 0)
                }
            },
            InnerBoundaries = new List<BoundaryPolygon>
            {
                new()
                {
                    IsDriveThrough = false,
                    Points = new List<BoundaryPoint>
                    {
                        new(-10, 15, 0), new(10, 15, 0), new(10, 35, 0), new(-10, 35, 0)
                    }
                }
            }
        };
        rig.Pipeline.SetBoundary(boundary);
        rig.Pipeline.SetHasActiveField(true);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);
        Assert.That(rig.LastResult.IsOutOfBounds, Is.False);

        // Drive smoothly from N ≈ 4 m into the inner obstacle polygon (N = 15..35 m)
        double cmdSteer = 0.0;
        bool enteredObstacle = false;
        for (int step = 0; step < 60; step++)
        {
            chain.Step(0.10, cmdSteer, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);

            if (rig.LastResult.IsOutOfBounds)
            {
                enteredObstacle = true;
                break;
            }
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        Assert.That(enteredObstacle, Is.True, "Entering a non-drive-through inner boundary obstacle must flag IsOutOfBounds");
        Assert.That(rig.Udp.LastMachinePgn, Is.Not.Null);
        Assert.That(rig.Udp.LastMachinePgn![9], Is.EqualTo(1), "PGN 239 byte 9 GeoStop must be 1 inside an inner boundary obstacle");
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0),
            "Passive implement steering must never fall back to tractor-only TrackGuidanceService");
    }

    [Test]
    public void ExistingGuards_DeadmanControlLoss_DisengagesCleanlyAndResetsMpc()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 10);

        SeedHealthyEngagedTrailingRig(rig, out var chain, out var sim);

        // Simulate deadman / operator disengage
        rig.Pipeline.SetAutoSteerEngaged(false);
        rig.AutoSteerService.Disengage();

        chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
        var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
        rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
        PushTractorSimulatedFix(rig, tFix);

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False);
        Assert.That(rig.AutoSteerService.IsEngaged, Is.False);
        Assert.That(rig.Udp.LastAutoSteerPgn, Is.Not.Null);
        Assert.That(rig.Udp.LastAutoSteerPgn![7] & 0x01, Is.EqualTo(0),
            "PGN 254 engage bit 0 must be 0 after deadman / control-loss disengage");
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));

        // Verify clean MPC reset and re-engagement
        rig.EngageOnTrack(BuildNorthAbTrack());
        double cmdSteer = 0.0;
        for (int i = 0; i < 5; i++)
        {
            chain.Step(0.10, cmdSteer, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix2, iFix2) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix2!.Value);
            PushTractorSimulatedFix(rig, tFix2);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Expected clean re-engagement after deadman reset (step {i}): {rig.LastResult.DisengageReason}");
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    // =========================================================================
    // 6. LIFECYCLE PERSISTENCE: FIELD TERRAIN HEALING & PAIRING PROFILE SWAPS
    // =========================================================================

    [Test]
    public void Lifecycle_FieldOpenLoadsElevationCsv_HealsSustainedEarthwork_AndPersistsUpdatedTerrainOnFieldClose()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 20);

        string fieldDir = Path.Combine(rig.TempRoot, "Fields", "TerraceNorth");
        Directory.CreateDirectory(fieldDir);

        // Prior season mapped flat ground (0 deg slope, 100.0 m elevation) across E=[-12..12], N=[-10..80]
        var oldSamples = new List<TerrainElevationSample>();
        for (double e = -12.0; e <= 12.0; e += 2.0)
        {
            for (double n = -10.0; n <= 80.0; n += 2.0)
            {
                oldSamples.Add(TerrainElevationSample.FromGroundPoseDeg(e, n, 100.0, 0.0, 0.0, 0.0));
            }
        }
        var priorGrid = FieldTerrainGrid.FromPoints(oldSamples);
        priorGrid.SaveToFieldDirectory(fieldDir, 41.2565, -95.4123);

        // Open the field -> PassiveImplementSteerService automatically loads FieldTerrainGrid from elevation.csv!
        var field = new Field
        {
            Name = "TerraceNorth",
            DirectoryPath = fieldDir,
            Origin = new Position { Latitude = 41.2565, Longitude = -95.4123 }
        };
        rig.FieldService.SetActiveField(field);

        var telAfterOpen = rig.PassiveSteer.GetTelemetrySnapshot();
        Assert.That(telAfterOpen.TerrainCoveredCells, Is.GreaterThan(100),
            "Supervisor must load FieldTerrainGrid when field opens");

        // Now drive across a newly built 8° side-hill terrace over the previously flat field!
        var newEarthwork = new OffsetSlopeSurface(8.0, fallDirectionDeg: 90.0, baseElevationM: 100.45);
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 0.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        rig.EngageOnTrack(BuildNorthAbTrack());
        double cmdSteer = 0.0;
        for (int step = 0; step < 260; step++) // 13 s (~45 m)
        {
            var ts = newEarthwork.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = newEarthwork.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, 3.5, ts, islp);
            var (tFix, iFix) = sim.GenerateFixes(chain, newEarthwork);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        // Close the field -> flushes TerrainMapHealer and atomically saves updated elevation.csv!
        rig.FieldService.SetActiveField(null);

        var reloadedGrid = FieldTerrainGrid.LoadFromFieldDirectory(fieldDir);
        Assert.That(reloadedGrid.TryGetSlopeAt(0.0, 22.0, 0.0, out var healedSlope), Is.True);
        Assert.That(Math.Abs(healedSlope.RollDeg), Is.GreaterThan(3.5),
            $"Persisted elevation.csv should reflect healed terrace side-slope (~8 deg), got {healedSlope.RollDeg:F2} deg");
    }

    [Test]
    public void Lifecycle_ProfileSwapPersistsAndRestoresLearnedSlipPerVehicleToolPair_AndResetClearsModel()
    {
        using var rig = new FullPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: ImplementReceiverSourceMode.Gps2Port,
            rateHz: 20);

        // Save two distinct tool profiles: PlanterA (trailing) and CultivatorB (trailing)
        rig.ConfigService.SaveProfilesAs("Tractor8R", "PlanterA");
        rig.ConfigService.SaveProfilesAs("Tractor8R", "CultivatorB");
        rig.ConfigService.LoadProfiles("Tractor8R", "PlanterA");

        // Drive PlanterA on 8° side hill with hidden draft bias so RigSlipLearner learns trusted windows
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig)
        {
            ImplementSlipParams = new SlipParameters { Kg = 0.55, Kc = 0.02, Kp = 0.5, SoilStiffness = 0.75, SoilBias = 0.030 }
        };
        chain.Reset(0.0, 0.0, 0.0);
        var terrain = new SouthwestIowaTerraceField { BaseSideHillDeg = 8.0, DownhillGradeRatio = 0.0, RidgeHeightM = 0.0 };
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        rig.EngageOnTrack(BuildNorthAbTrack());
        double cmdSteer = 0.0;
        for (int step = 0; step < 240; step++) // 12 seconds steady pass
        {
            var ts = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var islp = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, cmdSteer, 4.0, ts, islp);
            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);
            cmdSteer = rig.Pipeline.SimulatorSteerAngle;
        }

        int planterLearnedWindows = rig.PassiveSteer.GetTelemetrySnapshot().LearnedWindows;
        Assert.That(planterLearnedWindows, Is.GreaterThan(10), "Expected RigSlipLearner to accept steady hillside windows");

        // Swap to CultivatorB -> flushes PlanterA pairing to disk and loads clean CultivatorB (0 windows)
        Assert.That(rig.ConfigService.LoadProfiles("Tractor8R", "CultivatorB"), Is.True);
        var cultivatorTel = rig.PassiveSteer.GetTelemetrySnapshot();
        Assert.That(cultivatorTel.LearnedWindows, Is.EqualTo(0),
            "Swapping to an unlearned tool profile must load a clean pairing model");

        // Swap back to PlanterA -> restores PlanterA's persisted learned windows!
        Assert.That(rig.ConfigService.LoadProfiles("Tractor8R", "PlanterA"), Is.True);
        var restoredTel = rig.PassiveSteer.GetTelemetrySnapshot();
        Assert.That(restoredTel.LearnedWindows, Is.EqualTo(planterLearnedWindows),
            "Swapping back to (Tractor8R, PlanterA) must restore its persisted learned pairing profile");
        Assert.That(rig.ConfigService.PairingProfiles.Exists("Tractor8R", "PlanterA"), Is.True);

        // ResetLearnedModel() -> clears learned windows to 0 and deletes persisted pairing file
        rig.PassiveSteer.ResetLearnedModel();
        var afterResetTel = rig.PassiveSteer.GetTelemetrySnapshot();
        Assert.That(afterResetTel.LearnedWindows, Is.EqualTo(0));
        Assert.That(rig.ConfigService.PairingProfiles.Exists("Tractor8R", "PlanterA"), Is.False);
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private sealed record PipelineScenarioOutcome(
        double P95WorkingPointErrorM,
        double MaxWorkingPointErrorM,
        double EntryExitPeakErrorM,
        bool Disengaged,
        string? DisengageReason,
        int SpyTrackGuidanceCalls);

    private static PipelineScenarioOutcome DriveRealPipelineScenario(
        ImplementLinkageType linkage,
        TrackModel track,
        ITerrainSurface terrain,
        int rateHz,
        double speedMs,
        double durationSec,
        double settleSec,
        bool passiveSteerEnabled,
        bool useRealNmeaDatagrams,
        ImplementReceiverSourceMode? receiverSourceOverride = null,
        GuidanceLinePreview? referencePreview = null,
        double? curveEntryStationM = null,
        double? curveExitStationM = null)
    {
        var rxMode = receiverSourceOverride ??
                     (linkage is ImplementLinkageType.FrontMounted or ImplementLinkageType.RearMounted
                         ? ImplementReceiverSourceMode.Disabled
                         : ImplementReceiverSourceMode.Gps2Port);

        using var rig = new FullPipelineRig(
            linkage,
            passiveSteerEnabled: passiveSteerEnabled,
            dedicatedImplementRoll: true,
            receiverSource: rxMode,
            rateHz: rateHz);

        rig.EngageOnTrack(track);
        rig.SpyTrackGuidance.ResetCount();

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var preview = referencePreview ?? GuidanceLinePreview.FromTrack(track);
        var startSample = preview.SampleAtTravelStation(2.0);
        chain.Reset(startSample.Easting, startSample.Northing, startSample.HeadingRad);

        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: rateHz);
        double dt = 1.0 / rateHz;
        int totalSteps = (int)Math.Round(durationSec * rateHz);
        int settleSteps = (int)Math.Round(settleSec * rateHz);
        int stepMs = Math.Max(1, (int)Math.Round(1000.0 / rateHz));

        var errors = new List<double>(totalSteps);
        double entryExitPeak = 0.0;
        double cmdSteer = 0.0;
        bool disengaged = false;
        string? disengageReason = null;

        for (int step = 0; step < totalSteps; step++)
        {
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tankSlope = linkage == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;
            chain.Step(dt, cmdSteer, speedMs, tSlope, iSlope, tankSlope);

            var (tFix, iFix) = sim.GenerateFixes(chain, terrain);
            int todMs = 36_000_000 + step * stepMs;

            if (rxMode != ImplementReceiverSourceMode.Disabled && iFix.HasValue)
            {
                if (useRealNmeaDatagrams)
                {
                    byte[] implDatagram = BuildPaogiDatagram(rig.Plane, iFix.Value, todMs, includeRoll: true);
                    rig.ImplementReceiver.ProcessGpsDatagram(implDatagram, GpsSource.Gps2);
                }
                else
                {
                    rig.ImplementReceiver.PushSimulatedFix(iFix.Value);
                }
            }

            if (useRealNmeaDatagrams)
            {
                byte[] tracDatagram = BuildPaogiDatagram(rig.Plane, tFix, todMs, includeRoll: true);
                rig.AutoSteerService.ProcessGpsDatagram(tracDatagram, GpsSource.ModulePort);
            }
            else
            {
                PushTractorSimulatedFix(rig, tFix);
            }

            var res = rig.LastResult;
            if (!res.IsAutoSteerEngaged || res.AutoSteerDisengagedThisCycle)
            {
                disengaged = true;
                disengageReason = $"{res.DisengageReason} [step={step}, wpErr={rig.PassiveSteer.GetTelemetrySnapshot().WorkingPointErrorM:F3}, trErr={rig.PassiveSteer.GetTelemetrySnapshot().TractorCrossTrackM:F3}, hJ={rig.PassiveSteer.GetTelemetrySnapshot().HitchJointAngleDeg:F1}, cmd={cmdSteer:F1}, trueWp=({chain.State.WorkingPointE:F2},{chain.State.WorkingPointN:F2}), trueTr=({chain.State.TractorE:F2},{chain.State.TractorN:F2})]";
                break;
            }

            cmdSteer = rig.Pipeline.SimulatorSteerAngle;

            var proj = preview.Project(chain.State.WorkingPointE, chain.State.WorkingPointN);
            double absErr = Math.Abs(proj.SignedCrossTrackM);

            if (step >= settleSteps)
            {
                errors.Add(absErr);
                if (curveEntryStationM.HasValue && Math.Abs(proj.StationM - curveEntryStationM.Value) <= 10.0)
                {
                    entryExitPeak = Math.Max(entryExitPeak, absErr);
                }
                if (curveExitStationM.HasValue && Math.Abs(proj.StationM - curveExitStationM.Value) <= 10.0)
                {
                    entryExitPeak = Math.Max(entryExitPeak, absErr);
                }
            }
        }

        double p95 = errors.Count > 0 ? Percentile(errors, 0.95) : double.PositiveInfinity;
        double max = errors.Count > 0 ? errors.Max() : double.PositiveInfinity;
        return new PipelineScenarioOutcome(
            p95,
            max,
            entryExitPeak,
            disengaged,
            disengageReason,
            rig.SpyTrackGuidance.CallCount);
    }

    private static void SeedHealthyEngagedTrailingRig(
        FullPipelineRig rig,
        out SlidingKinematicChain chain,
        out MultiRateReceiverSimulator sim)
    {
        rig.EngageOnTrack(BuildNorthAbTrack());
        chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(0.0, 0.0, 0.0);
        sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 10);

        for (int i = 0; i < 10; i++)
        {
            chain.Step(0.10, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tFix, iFix) = sim.GenerateFixes(chain, FlatTerrainSurface.Instance);
            rig.ImplementReceiver.PushSimulatedFix(iFix!.Value);
            PushTractorSimulatedFix(rig, tFix);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Unexpected disengage at step {i}: {rig.LastResult.DisengageReason}");
        }
        rig.SpyTrackGuidance.ResetCount();
    }

    private static void AssertImmediateSafetyDisengageWithZeroFallback(
        FullPipelineRig rig,
        string expectedReasonSubstring)
    {
        var last = rig.LastResult;
        Assert.That(last.AutoSteerDisengagedThisCycle, Is.True, "Safety stop must mark AutoSteerDisengagedThisCycle = true");
        Assert.That(last.IsAutoSteerEngaged, Is.False, "Safety stop must disengage AutoSteer in GpsCycleResult");
        Assert.That(rig.Pipeline.IsAutoSteerEngaged, Is.False, "Pipeline IsAutoSteerEngaged must be false");
        Assert.That(rig.AutoSteerService.IsEngaged, Is.False, "AutoSteerService.IsEngaged must be false immediately");
        Assert.That(last.DisengageReason, Is.Not.Null.And.Not.Empty, "Operator-visible DisengageReason is required");
        Assert.That(last.DisengageReason, Does.Contain(expectedReasonSubstring));
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0),
            "NON-NEGOTIABLE: Must NEVER fall back to tractor-only Pure Pursuit / Stanley on implement steer failure!");

        // Verify PGN 254 sent to hardware module has engage status bit = 0
        Assert.That(rig.Udp.LastAutoSteerPgn, Is.Not.Null);
        Assert.That(rig.Udp.LastAutoSteerPgn![7] & 0x01, Is.EqualTo(0),
            "PGN 254 status byte bit 0 must be 0 (disengaged) immediately upon safety stop");
    }

    private static void PushTractorSimulatedFix(
        FullPipelineRig rig,
        SimulatedReceiverFix tFix,
        int fixQualityOverride = -1,
        bool? rollValidOverride = null)
    {
        var wgs = rig.Plane.ConvertGeoCoordToWgs84(new GeoCoord(tFix.Northing, tFix.Easting));
        int quality = fixQualityOverride >= 0 ? fixQualityOverride : (tFix.IsRtkFixed ? 4 : 1);
        bool rollValid = rollValidOverride ?? (tFix.RollSource == ImplementRollSource.Sensor);

        var data = new GpsData
        {
            UtcEpochMs = tFix.UtcEpochMs,
            FixQuality = quality,
            SatellitesInUse = 18,
            Hdop = 0.7,
            DifferentialAge = 0.4,
            ImuRoll = rollValid ? tFix.RollRad * RadToDeg : 0.0,
            ImuPitch = rollValid ? tFix.PitchRad * RadToDeg : 0.0,
            // Match real DecodePaogi: dual-antenna $PAOGI leaves ImuValid = false (ImuHeading/ImuYawRate unused)
            ImuValid = false,
            HasDualHeading = true,
            RollValid = rollValid,
            SentenceType = GpsSentenceType.Paogi,
            CurrentPosition = new Position
            {
                Latitude = wgs.Latitude,
                Longitude = wgs.Longitude,
                Altitude = tFix.AltitudeM,
                Heading = tFix.HeadingRad * RadToDeg,
                Speed = tFix.SpeedMs
            }
        };
        rig.GpsService.UpdateGpsData(data);
    }

    private static void PopulateReusableGpsData(GpsData target, SimulatedReceiverFix tFix)
    {
        target.UtcEpochMs = tFix.UtcEpochMs;
        target.FixQuality = tFix.IsRtkFixed ? 4 : 1;
        target.ImuRoll = tFix.RollRad * RadToDeg;
        target.ImuPitch = tFix.PitchRad * RadToDeg;
        target.CurrentPosition = new Position
        {
            Easting = tFix.Easting,
            Northing = tFix.Northing,
            Altitude = tFix.AltitudeM,
            Heading = tFix.HeadingRad * RadToDeg,
            Speed = tFix.SpeedMs
        };
    }

    private static TrackModel BuildNorthAbTrack() => new()
    {
        Name = "AB North",
        Type = TrackType.ABLine,
        NoPassOffset = true,
        IsActive = true,
        IsVisible = true,
        Points = new List<Vec3>
        {
            new(0.0, -50.0, 0.0),
            new(0.0, 500.0, 0.0)
        }
    };

    private static (TrackModel Track, GuidanceLinePreview Preview) BuildTerraceCurveTrack(
        double straightLeadM,
        double radiusM,
        double arcAngleDeg,
        double straightExitM)
    {
        var pts = new List<Vec3>();
        const double stepM = 1.0;

        int leadSteps = (int)Math.Round(straightLeadM / stepM);
        for (int i = 0; i < leadSteps; i++)
        {
            pts.Add(new Vec3(0.0, i * stepM, 0.0));
        }

        double centerE = radiusM;
        double centerN = straightLeadM;
        double totalArcRad = arcAngleDeg * DegToRad;
        int arcSteps = Math.Max(10, (int)Math.Round((radiusM * totalArcRad) / stepM));

        for (int i = 0; i <= arcSteps; i++)
        {
            double phi = totalArcRad * i / arcSteps;
            double e = centerE - radiusM * Math.Cos(phi);
            double n = centerN + radiusM * Math.Sin(phi);
            pts.Add(new Vec3(e, n, phi));
        }

        double endE = centerE - radiusM * Math.Cos(totalArcRad);
        double endN = centerN + radiusM * Math.Sin(totalArcRad);
        double sinEnd = Math.Sin(totalArcRad);
        double cosEnd = Math.Cos(totalArcRad);
        int exitSteps = (int)Math.Round(straightExitM / stepM);
        for (int i = 1; i <= exitSteps; i++)
        {
            double d = i * stepM;
            pts.Add(new Vec3(endE + sinEnd * d, endN + cosEnd * d, totalArcRad));
        }

        var track = new TrackModel
        {
            Name = "Terrace Curve R40",
            Type = TrackType.Curve,
            NoPassOffset = true,
            IsActive = true,
            IsVisible = true,
            IsClosed = false,
            Points = pts
        };
        return (track, GuidanceLinePreview.FromTrack(track));
    }

    private static byte[] BuildPaogiDatagram(
        LocalPlane plane,
        SimulatedReceiverFix fix,
        int timeOfDayMs,
        bool includeRoll)
    {
        var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(fix.Northing, fix.Easting));
        string timeStr = FormatNmeaTime(timeOfDayMs);
        var (latStr, latDir) = FormatNmeaLat(wgs.Latitude);
        var (lonStr, lonDir) = FormatNmeaLon(wgs.Longitude);
        int qual = fix.IsRtkFixed ? 4 : 1;
        double knots = fix.SpeedMs / 0.514444;
        double headingDeg = ImplementJointGeometry.NormalizeAngle(fix.HeadingRad) * RadToDeg;
        string rollField = includeRoll
            ? (fix.RollRad * RadToDeg).ToString("F2", CultureInfo.InvariantCulture)
            : string.Empty;
        string pitchField = includeRoll
            ? (fix.PitchRad * RadToDeg).ToString("F2", CultureInfo.InvariantCulture)
            : string.Empty;

        string body = string.Format(
            CultureInfo.InvariantCulture,
            "PAOGI,{0},{1},{2},{3},{4},{5},18,0.7,{6:F3},0.4,{7:F3},{8:F2},{9},{10},0.0",
            timeStr, latStr, latDir, lonStr, lonDir, qual, fix.AltitudeM, knots, headingDeg, rollField, pitchField);
        return WrapNmeaSentence(body);
    }

    private static byte[] BuildPandaDatagram(
        LocalPlane plane,
        SimulatedReceiverFix fix,
        int timeOfDayMs,
        bool imuDisconnectedSentinel)
    {
        var wgs = plane.ConvertGeoCoordToWgs84(new GeoCoord(fix.Northing, fix.Easting));
        string timeStr = FormatNmeaTime(timeOfDayMs);
        var (latStr, latDir) = FormatNmeaLat(wgs.Latitude);
        var (lonStr, lonDir) = FormatNmeaLon(wgs.Longitude);
        int qual = fix.IsRtkFixed ? 4 : 1;
        double knots = fix.SpeedMs / 0.514444;
        int rawHeading = imuDisconnectedSentinel
            ? 65535
            : (int)Math.Round(ImplementJointGeometry.NormalizeAngle(fix.HeadingRad) * RadToDeg * 10.0);
        int rawRoll = imuDisconnectedSentinel
            ? 0
            : (int)Math.Round(fix.RollRad * RadToDeg * 10.0);

        string body = string.Format(
            CultureInfo.InvariantCulture,
            "PANDA,{0},{1},{2},{3},{4},{5},18,0.7,{6:F3},0.4,{7:F3},{8},{9},0,0",
            timeStr, latStr, latDir, lonStr, lonDir, qual, fix.AltitudeM, knots, rawHeading, rawRoll);
        return WrapNmeaSentence(body);
    }

    private static byte[] WrapNmeaSentence(string bodyWithoutDollarOrAsterisk)
    {
        byte xor = 0;
        foreach (char c in bodyWithoutDollarOrAsterisk)
        {
            xor ^= (byte)c;
        }
        string full = $"${bodyWithoutDollarOrAsterisk}*{xor:X2}\r\n";
        return Encoding.ASCII.GetBytes(full);
    }

    private static string FormatNmeaTime(int todMs)
    {
        todMs = ((todMs % 86_400_000) + 86_400_000) % 86_400_000;
        int hours = todMs / 3_600_000;
        int rem = todMs % 3_600_000;
        int mins = rem / 60_000;
        double secs = (rem % 60_000) / 1000.0;
        return string.Format(CultureInfo.InvariantCulture, "{0:D2}{1:D2}{2:00.000}", hours, mins, secs);
    }

    private static (string Val, string Dir) FormatNmeaLat(double lat)
    {
        string dir = lat < 0 ? "S" : "N";
        double a = Math.Abs(lat);
        int deg = (int)Math.Floor(a);
        double min = (a - deg) * 60.0;
        return (string.Format(CultureInfo.InvariantCulture, "{0:D2}{1:00.0000000}", deg, min), dir);
    }

    private static (string Val, string Dir) FormatNmeaLon(double lon)
    {
        string dir = lon < 0 ? "W" : "E";
        double a = Math.Abs(lon);
        int deg = (int)Math.Floor(a);
        double min = (a - deg) * 60.0;
        return (string.Format(CultureInfo.InvariantCulture, "{0:D3}{1:00.0000000}", deg, min), dir);
    }

    private static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToArray();
        double idx = Math.Clamp(p, 0.0, 1.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        double frac = idx - lo;
        return sorted[lo] * (1.0 - frac) + sorted[hi] * frac;
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir)
            : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }

    private sealed class OffsetSlopeSurface : ITerrainSurface
    {
        private readonly UniformSlopeSurface _inner;
        private readonly double _baseElevationM;

        public OffsetSlopeSurface(double slopeAngleDeg, double fallDirectionDeg = 90.0, double baseElevationM = 0.0)
        {
            _inner = new UniformSlopeSurface(slopeAngleDeg, fallDirectionDeg);
            _baseElevationM = baseElevationM;
        }

        public double GetElevation(double easting, double northing) =>
            _baseElevationM + _inner.GetElevation(easting, northing);

        public GroundSlope GetSlopeAt(double easting, double northing, double headingRad)
        {
            var s = _inner.GetSlopeAt(easting, northing, headingRad);
            return s with { ElevationM = _baseElevationM + s.ElevationM };
        }
    }
}
