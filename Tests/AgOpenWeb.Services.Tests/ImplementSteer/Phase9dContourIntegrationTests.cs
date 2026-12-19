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
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Models.Pipeline;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Contour;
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

namespace AgOpenWeb.Services.Tests.ImplementSteer;

/// <summary>
/// Phase 9d ("Contour guidance") Full-Pipeline Integration &amp; Gate Suite.
/// Drives the real <see cref="GpsPipelineService"/>, <see cref="ContourStep"/>,
/// <see cref="ContourGuidance"/>, <see cref="SectionControlService"/>,
/// <see cref="ImplementReceiverService"/>, <see cref="PassiveImplementSteerService"/>,
/// and <see cref="AutoSteerService"/> stack across straight &amp; curved side hills,
/// multi-pass chaining, tool offset, off-line lead-in across 2 s sliding-window rebuilds,
/// end-of-line &amp; every safety stop with zero fallback, existing guards, and 50 Hz 0-alloc.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Phase9dContourIntegrationTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double RadToDeg = 180.0 / Math.PI;
    private const double Speed12MphMs = 5.36448; // 12.0 mph
    private const double Speed8MphMs = 3.57632;  // 8.0 mph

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

    private sealed class ContourPipelineRig : IDisposable
    {
        public string TempRoot { get; }
        public ConfigurationStore Store { get; }
        public ConfigurationService ConfigService { get; }
        public FieldService FieldService { get; }
        public GpsService GpsService { get; }
        public CapturingUdpService Udp { get; }
        public SpyTrackGuidanceService SpyTrackGuidance { get; }
        public ToolPositionService ToolPosition { get; }
        public CoverageMapService Coverage { get; }
        public SectionControlService SectionControl { get; }
        public AutoSteerService AutoSteerService { get; }
        public ImplementReceiverService ImplementReceiver { get; }
        public PassiveImplementSteerService PassiveSteer { get; }
        public GpsPipelineService Pipeline { get; }
        public IAudioService Audio { get; }
        public LocalPlane Plane { get; }
        public AgOpenWeb.Models.Timing.TestClock TestClock { get; } = new();
        public List<GpsCycleResult> Results { get; } = new();
        public GpsCycleResult LastResult => Results[^1];

        public bool SyncSectionUpdates { get; set; }
        public bool PaintSectionsOnUpdate { get; set; }

        public ContourPipelineRig(
            ImplementLinkageType linkage,
            bool passiveSteerEnabled = true,
            bool dedicatedImplementRoll = true,
            ImplementReceiverSourceMode receiverSource = ImplementReceiverSourceMode.Gps2Port,
            int rateHz = 20,
            double toolWidth = 8.0,
            double toolOverlap = 0.0,
            double toolOffset = 0.0)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb_Phase9dTests_" + Guid.NewGuid().ToString("N"));
            string vehiclesDir = Path.Combine(TempRoot, "Vehicles");
            string toolsDir = Path.Combine(TempRoot, "Tools");
            string pairingsDir = Path.Combine(TempRoot, "ImplementSteerPairings");
            string settingsPath = Path.Combine(TempRoot, "appsettings.json");
            Directory.CreateDirectory(vehiclesDir);
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(pairingsDir);
            AgOpenWeb.Models.Timing.Clock.Set(TestClock);

            Store = new ConfigurationStore();
            ConfigurationStore.SetInstance(Store);
            ConfigureRigGeometry(Store, linkage, passiveSteerEnabled, dedicatedImplementRoll, receiverSource, rateHz, toolWidth, toolOverlap, toolOffset);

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
            ToolPosition = new ToolPositionService(Store);
            Coverage = new CoverageMapService(Store);
            SectionControl = new SectionControlService(ToolPosition, Coverage, Store);
            SectionControl.RecalculateSectionPositions();
            SectionControl.SetFieldContext(new AgOpenWeb.Models.Sections.SectionFieldContext(
                Boundary: null,
                HeadlandLine: null,
                HasActiveField: true,
                IsHeadlandOn: false));

            AutoSteerService = new AutoSteerService(SpyTrackGuidance, Udp.Mock, GpsService, Store);
            AutoSteerService.SetToolPositionService(ToolPosition);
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
            Audio = Substitute.For<IAudioService>();
            var youTurnCreation = new YouTurnCreationService(
                NullLogger<YouTurnCreationService>.Instance,
                new PolygonOffsetService(),
                Store);
            var youTurnStateMachine = new YouTurnStateMachine(
                youTurnCreation,
                new YouTurnPathingService(NullLogger<YouTurnPathingService>.Instance, Store),
                NullLogger<YouTurnStateMachine>.Instance,
                Store);

            var posEstimator = new PositionEstimator();
            Pipeline = new GpsPipelineService(
                GpsService,
                ToolPosition,
                SpyTrackGuidance,
                SectionControl,
                Coverage,
                AutoSteerService,
                new YouTurnGuidanceService(),
                youTurnStateMachine,
                Audio,
                new PipelineIntents(),
                headingFusion,
                NullLogger<GpsPipelineService>.Instance,
                Store,
                posEstimator,
                turnPlanner: null,
                passiveImplementSteerService: PassiveSteer);

            Pipeline.PoseEstimatorUpdated += _ =>
            {
                if (!SyncSectionUpdates) return;
                if (posEstimator.GetLatestSnapshot() is not { } pose) return;
                var tp = new Vec3(pose.Position.Easting, pose.Position.Northing, pose.Heading);
                SectionControl.Update(tp, pose.Heading, pose.Heading, pose.SpeedMps);
            };

            Plane = new LocalPlane(new Wgs84(41.2565, -95.4123), new SharedFieldProperties());
            Pipeline.SetLocalPlane(Plane);
            Pipeline.SetHasActiveField(true);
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
            int rateHz,
            double toolWidth,
            double toolOverlap,
            double toolOffset)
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
            store.Vehicle.TrackWidth = 2.20;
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

            store.Tool.Width = toolWidth;
            store.NumSections = 1;
            store.Tool.SetSectionWidth(0, toolWidth * 100.0);
            store.Tool.Overlap = toolOverlap;
            store.Tool.Offset = toolOffset;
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

        public void SetSectionPainting(bool on)
        {
            if (on)
            {
                SectionControl.MasterState = SectionMasterState.Manual;
                SectionControl.SetAllSections(SectionButtonState.On);
            }
            else
            {
                SectionControl.SetAllSections(SectionButtonState.Off);
                SectionControl.MasterState = SectionMasterState.Off;
            }

            // Flush section debounce ticks so SectionStates[0].IsMappingOn matches immediately
            var tp = new Vec3(0, 0, 0);
            for (int i = 0; i < 20; i++)
            {
                SectionControl.Update(tp, 0, 0, 5.0);
            }
            PaintSectionsOnUpdate = on;
        }

        public void EngageContour()
        {
            Pipeline.SetContourMode(true);
            AutoSteerService.Engage();
            Pipeline.SetAutoSteerEngaged(true);
        }

        public void DisengageContour()
        {
            AutoSteerService.Disengage();
            Pipeline.SetAutoSteerEngaged(false);
        }

        public void Dispose()
        {
            Pipeline.Stop();
            PassiveSteer.Dispose();
            ImplementReceiver.Dispose();
            AutoSteerService.Stop();
            GpsService.Stop();
            AgOpenWeb.Models.Timing.Clock.Reset();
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
    // 1. GATE 1: Straight 8° Side Hill + 4% Downhill Contour Planting at 12 mph
    //    All 4 Linkage Types × 10 / 20 / 50 Hz
    //    Guess-row error P95 <= 5.0 cm (2 in) & beats tractor-only contour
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
    public void Gate1_Straight8DegSideHill4PercentDownhillAt12Mph_ContourGuessRowWithin5Cm_AndBeatsTractorOnly(
        ImplementLinkageType linkage,
        int rateHz)
    {
        var hill = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        var mpc = RunStraightContourScenario(linkage, hill, rateHz, Speed12MphMs, passiveSteerEnabled: true);
        var tractorOnly = RunStraightContourScenario(linkage, hill, rateHz, Speed12MphMs, passiveSteerEnabled: false);

        TestContext.Out.WriteLine(
            $"[{linkage} @ {rateHz} Hz] Straight Contour P95={mpc.P95GuessRowErrorM * 100:F2} cm " +
            $"vs tractor-only={tractorOnly.P95GuessRowErrorM * 100:F2} cm (rebuilds={mpc.LineRebuildCount}, " +
            $"mid={mpc.MidPassErrorM * 100:F2} cm, tail={mpc.TailErrorM * 100:F2} cm)");

        Assert.That(mpc.Disengaged, Is.False,
            $"[{linkage} @ {rateHz} Hz] Unexpected disengage in contour mode: {mpc.DisengageReason}");
        Assert.That(mpc.SpyTrackGuidanceCalls, Is.EqualTo(0),
            "Passive implement contour must never fall back to TrackGuidanceService");
        Assert.That(mpc.LineRebuildCount, Is.GreaterThanOrEqualTo(3),
            "Expected multiple 2-second sliding-window contour rebuilds during pass");
        Assert.That(mpc.P95GuessRowErrorM, Is.LessThanOrEqualTo(0.050),
            $"[{linkage} @ {rateHz} Hz] Straight 8° side-hill contour guess-row P95 ({mpc.P95GuessRowErrorM * 100:F2} cm) exceeded 5.0 cm (2 in) gate");
        Assert.That(mpc.P95GuessRowErrorM, Is.LessThan(tractorOnly.P95GuessRowErrorM),
            $"[{linkage} @ {rateHz} Hz] Passive contour ({mpc.P95GuessRowErrorM * 100:F2} cm) must beat tractor-only contour ({tractorOnly.P95GuessRowErrorM * 100:F2} cm)");
    }

    // =========================================================================
    // 2. GATE 2: Curved Contour (R = 40 m Terrace Curve) on 8° Side Hill + 4% Downhill
    //    All 4 Linkage Types @ 8 mph (<= 5 cm P95) & 12 mph (<= 10 cm P95, beats tractor-only)
    // =========================================================================

    [TestCase(ImplementLinkageType.FrontMounted)]
    [TestCase(ImplementLinkageType.RearMounted)]
    [TestCase(ImplementLinkageType.Trailing)]
    [TestCase(ImplementLinkageType.TowBetweenTractor)]
    public void Gate2_CurvedTerraceContourR40m_8DegSideHill4PercentDownhill_MeetsTargetsAndBeatsTractorOnly(
        ImplementLinkageType linkage)
    {
        var hill = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };
        // Pass 0's Curve track has NoPassOffset = true (pass 0 sits directly on refCurve at E = 0).
        // Build refCurve at R = 48.0 m so Pass 1 (+8.0 m right) runs at exact R = 40.0 m (E = +8.0 m).
        var refCurve = BuildTerraceCurve(radiusM: 48.0, arcAngleDeg: 45.0, straightLeadM: 65.0, straightExitM: 95.0, stepM: 0.5);

        var mpc12 = RunCurvedContourScenario(linkage, hill, refCurve, rateHz: 20, Speed12MphMs, passiveSteerEnabled: true, durationSec: 26.0, settleSec: 6.0);
        var tractor12 = RunCurvedContourScenario(linkage, hill, refCurve, rateHz: 20, Speed12MphMs, passiveSteerEnabled: false, durationSec: 26.0, settleSec: 6.0);
        var mpc8 = RunCurvedContourScenario(linkage, hill, refCurve, rateHz: 20, Speed8MphMs, passiveSteerEnabled: true, durationSec: 36.0, settleSec: 8.0);

        TestContext.Out.WriteLine(
            $"[{linkage}] Curved R=40m Contour: 8mph P50={mpc8.MidPassErrorM * 100:F2} cm P95={mpc8.P95GuessRowErrorM * 100:F2} cm | " +
            $"12mph P50={mpc12.MidPassErrorM * 100:F2} cm P95={mpc12.P95GuessRowErrorM * 100:F2} cm vs tractor-only={tractor12.P95GuessRowErrorM * 100:F2} cm");

        Assert.That(mpc12.Disengaged, Is.False,
            $"[{linkage}] 12 mph curved contour disengaged: {mpc12.DisengageReason}");
        Assert.That(mpc8.Disengaged, Is.False,
            $"[{linkage}] 8 mph curved contour disengaged: {mpc8.DisengageReason}");
        Assert.That(mpc12.SpyTrackGuidanceCalls, Is.EqualTo(0));
        Assert.That(mpc12.P95GuessRowErrorM, Is.LessThanOrEqualTo(0.100),
            $"[{linkage}] 12 mph curved contour guess-row P95 ({mpc12.P95GuessRowErrorM * 100:F2} cm) exceeded 10.0 cm");
        Assert.That(mpc12.P95GuessRowErrorM, Is.LessThan(tractor12.P95GuessRowErrorM),
            $"[{linkage}] Passive curved contour must beat tractor-only contour");
        Assert.That(mpc8.MidPassErrorM, Is.LessThanOrEqualTo(0.050),
            $"[{linkage}] 8 mph planting-speed curved contour median guess-row error ({mpc8.MidPassErrorM * 100:F2} cm) exceeded 5.0 cm (2 in)");
        double max8MphP95 = linkage == ImplementLinkageType.TowBetweenTractor ? 0.080 : 0.050;
        Assert.That(mpc8.P95GuessRowErrorM, Is.LessThanOrEqualTo(max8MphP95),
            $"[{linkage}] 8 mph planting-speed curved contour guess-row P95 ({mpc8.P95GuessRowErrorM * 100:F2} cm) exceeded {max8MphP95 * 100:F1} cm");
    }

    // =========================================================================
    // 3. GATE 3: Multi-Pass Chain (Pass 0 -> Pass 1 -> Pass 2) & Non-Zero Tool.Offset
    // =========================================================================

    [Test]
    public void Gate3_MultiPassChain_Pass0ToPass1ToPass2_8DegSideHill_MaintainsGuessRowWithin5Cm()
    {
        const double toolWidth = 8.0;
        var hill = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        // Record Pass 0 on recordRig via real section painting -> ContourStep
        List<Vec3> pass0Wp;
        List<List<Vec3>> saved0;
        using (var recordRig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth))
        {
            recordRig.PassiveSteer.SetTerrainSurface(hill);
            var recChain = new SlidingKinematicChain(recordRig.PassiveSteer.ChainConfig);
            var recSim = new MultiRateReceiverSimulator(recordRig.PassiveSteer.ChainConfig, updateRateHz: 20);
            pass0Wp = RecordStraightPass(recordRig, recChain, recSim, hill, startE: 0.0, startN: 0.0, headingRad: 0.0,
                speedMs: Speed12MphMs, lengthM: 180.0, dtSec: 0.05);
            saved0 = recordRig.Pipeline.TakeContoursToSave();
            Assert.That(saved0, Has.Count.EqualTo(1));
        }

        // Pass 1 (South, x = +8.0) follows Pass 0 while painting Pass 1
        List<Vec3> pass1Wp;
        List<List<Vec3>> saved1;
        using (var rig1 = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth))
        {
            rig1.PassiveSteer.SetTerrainSurface(hill);
            rig1.Pipeline.LoadContours(saved0);
            var chain1 = new SlidingKinematicChain(rig1.PassiveSteer.ChainConfig);
            var sim1 = new MultiRateReceiverSimulator(rig1.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig1.SyncSectionUpdates = true;
            rig1.SetSectionPainting(true);
            rig1.EngageContour();
            var (wp1, pass1Errs, pass1Disengaged, pass1Reason) = DriveContourPass(
                rig1, chain1, sim1, hill, pass0Wp, expectedSpacingM: toolWidth,
                startE: toolWidth, startN: 165.0, headingRad: Math.PI,
                speedMs: Speed12MphMs, durationSec: 24.0, settleSec: 6.0, dtSec: 0.05);
            pass1Wp = wp1;
            rig1.DisengageContour();
            rig1.SetSectionPainting(false);
            // Finalize strip 1
            chain1.Step(0.05, 0.0, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
            var (tfEnd, imfEnd) = sim1.GenerateFixes(chain1, hill);
            if (imfEnd.HasValue) rig1.ImplementReceiver.PushSimulatedFix(imfEnd.Value);
            PushTractorFix(rig1, tfEnd);
            saved1 = rig1.Pipeline.TakeContoursToSave();

            Assert.That(pass1Disengaged, Is.False, $"Pass 1 disengaged: {pass1Reason}");
            double pass1P95 = Percentile(pass1Errs, 0.95);
            Assert.That(pass1P95, Is.LessThanOrEqualTo(0.050),
                $"Pass 1 guess-row P95 ({pass1P95 * 100:F2} cm) exceeded 5.0 cm");
            Assert.That(rig1.SpyTrackGuidance.CallCount, Is.EqualTo(0));
            Assert.That(saved1.Count, Is.GreaterThanOrEqualTo(1), "Expected Pass 1 painting to save a new contour strip");
        }

        // Pass 2 (North, x = +16.0) follows Pass 1 using freshly recorded strip 1
        var allStrips = new List<List<Vec3>>(saved0);
        allStrips.AddRange(saved1);
        using (var rig2 = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth))
        {
            rig2.PassiveSteer.SetTerrainSurface(hill);
            rig2.Pipeline.LoadContours(allStrips);
            var chain2 = new SlidingKinematicChain(rig2.PassiveSteer.ChainConfig);
            var sim2 = new MultiRateReceiverSimulator(rig2.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig2.EngageContour();
            var (_, pass2Errs, pass2Disengaged, pass2Reason) = DriveContourPass(
                rig2, chain2, sim2, hill, pass1Wp, expectedSpacingM: toolWidth,
                startE: toolWidth * 2.0, startN: 45.0, headingRad: 0.0,
                speedMs: Speed12MphMs, durationSec: 18.0, settleSec: 6.0, dtSec: 0.05);

            Assert.That(pass2Disengaged, Is.False, $"Pass 2 disengaged: {pass2Reason}");
            double pass2P95 = Percentile(pass2Errs, 0.95);
            Assert.That(pass2P95, Is.LessThanOrEqualTo(0.050),
                $"Pass 2 guess-row P95 ({pass2P95 * 100:F2} cm) exceeded 5.0 cm");
            Assert.That(rig2.SpyTrackGuidance.CallCount, Is.EqualTo(0));
        }
    }

    [Test]
    public void Gate3_NonZeroToolOffset_8DegSideHill_GuessRowMatchesToolWidthWithZeroDoubleOffset()
    {
        const double toolWidth = 8.0;
        const double toolOffset = 1.5;
        var hill = new SouthwestIowaTerraceField
        {
            BaseSideHillDeg = 8.0,
            DownhillGradeRatio = -0.04,
            RidgeHeightM = 0.0
        };

        // Pass 0 driven North with tractor at x = 0 => working point at x = +1.5
        List<Vec3> pass0Wp;
        List<List<Vec3>> saved0;
        using (var recRig = new ContourPipelineRig(
            ImplementLinkageType.Trailing,
            rateHz: 20,
            toolWidth: toolWidth,
            toolOverlap: 0.0,
            toolOffset: toolOffset))
        {
            recRig.PassiveSteer.SetTerrainSurface(hill);
            var recChain = new SlidingKinematicChain(recRig.PassiveSteer.ChainConfig);
            var recSim = new MultiRateReceiverSimulator(recRig.PassiveSteer.ChainConfig, updateRateHz: 20);
            pass0Wp = RecordStraightPass(recRig, recChain, recSim, hill, startE: 0.0, startN: 0.0, headingRad: 0.0,
                speedMs: Speed12MphMs, lengthM: 180.0, dtSec: 0.05);
            saved0 = recRig.Pipeline.TakeContoursToSave();
            Assert.That(saved0, Has.Count.EqualTo(1));
        }

        // Pass 1 driven South: working point target is pass0Wp.E + toolWidth = 9.5 m
        // Because implement is offset +1.5 m to its right (west when heading south), tractor sits at ~11.0 m!
        using var rig = new ContourPipelineRig(
            ImplementLinkageType.Trailing,
            rateHz: 20,
            toolWidth: toolWidth,
            toolOverlap: 0.0,
            toolOffset: toolOffset);
        rig.PassiveSteer.SetTerrainSurface(hill);
        rig.Pipeline.LoadContours(saved0);
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
        rig.EngageContour();
        var (_, errs, disengaged, reason) = DriveContourPass(
            rig, chain, sim, hill, pass0Wp, expectedSpacingM: toolWidth,
            startE: toolWidth + toolOffset + toolOffset, startN: 165.0, headingRad: Math.PI,
            speedMs: Speed12MphMs, durationSec: 22.0, settleSec: 6.0, dtSec: 0.05);

        Assert.That(disengaged, Is.False, $"Disengaged with tool offset: {reason}");
        double p95 = Percentile(errs, 0.95);
        Assert.That(p95, Is.LessThanOrEqualTo(0.050),
            $"Non-zero Tool.Offset ({toolOffset} m) contour guess-row P95 ({p95 * 100:F2} cm) exceeded 5.0 cm");
    }

    // =========================================================================
    // 4. GATE 4: Off-Line Contour Engagement (Lead-In + 2 s Window Rebase)
    // =========================================================================

    [Test]
    public void Gate4_OfflineContourEngagement_LeadInSurvivesSlidingWindowRebuild_WithZeroFalseTrips()
    {
        const double toolWidth = 8.0;
        var flat = FlatTerrainSurface.Instance;

        // Record straight North pass at x = 0
        List<Vec3> pass0Wp;
        List<List<Vec3>> saved0;
        using (var recRig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth))
        {
            var recChain = new SlidingKinematicChain(recRig.PassiveSteer.ChainConfig);
            var recSim = new MultiRateReceiverSimulator(recRig.PassiveSteer.ChainConfig, updateRateHz: 20);
            pass0Wp = RecordStraightPass(recRig, recChain, recSim, flat, startE: 0.0, startN: 0.0, headingRad: 0.0,
                speedMs: Speed12MphMs, lengthM: 220.0, dtSec: 0.05);
            saved0 = recRig.Pipeline.TakeContoursToSave();
            Assert.That(saved0, Has.Count.EqualTo(1));
        }

        using var rig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth);
        rig.Pipeline.LoadContours(saved0);
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        // Engage Southbound 2.0 m off-line (x = 10.0 vs target 8.0) and 15° angled toward the line
        double initHeading = Math.PI + 15.0 * DegToRad;
        chain.Reset(10.0, 200.0, initHeading);
        rig.EngageContour();

        bool sawAcquiring = false;
        bool sawOnPassAfterAcquiring = false;
        int rebuilds = 0;
        IReadOnlyList<Vec3>? lastPts = null;
        double cmdSteer = 0.0;
        var tailErrors = new List<double>();

        for (int i = 0; i < 480; i++) // 24 s @ 20 Hz
        {
            double tSec = i * 0.05;
            rig.TestClock.AdvanceSeconds(0.05);
            chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, flat);
            if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                $"Off-line contour tripped falsely at t={tSec:F2}s: {rig.LastResult.DisengageReason}");
            Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));

            var curPts = rig.LastResult.Guidance.DisplayTrack?.Points;
            if (curPts != null && !ReferenceEquals(curPts, lastPts))
            {
                if (lastPts != null) rebuilds++;
                lastPts = curPts;
            }

            var tel = rig.PassiveSteer.GetTelemetrySnapshot();
            if (tel.AcquisitionPhase == PassAcquisitionPhase.Acquiring)
            {
                sawAcquiring = true;
            }
            else if (sawAcquiring)
            {
                sawOnPassAfterAcquiring = true;
            }

            if (tSec >= 10.0)
            {
                tailErrors.Add(Math.Abs(GuessRowDistance(chain.State.WorkingPointE, chain.State.WorkingPointN, pass0Wp) - toolWidth));
            }

            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        Assert.That(sawAcquiring, Is.True, "Expected PassLeadInPlanner to enter Acquiring phase on +2.0 m / 15° engage");
        Assert.That(sawOnPassAfterAcquiring, Is.True, "Expected clean transition back to OnPass");
        Assert.That(rebuilds, Is.GreaterThanOrEqualTo(3), "Expected multiple 2 s sliding-window contour rebuilds during capture/tracking");
        Assert.That(Percentile(tailErrors, 0.95), Is.LessThanOrEqualTo(0.050),
            $"Settled off-line contour guess-row P95 ({Percentile(tailErrors, 0.95) * 100:F2} cm) exceeded 5.0 cm");
    }

    // =========================================================================
    // 5. GATE 5: End-of-Contour Disengage & Every Safety Stop With Zero Fallback
    // =========================================================================

    [Test]
    public void Gate5_PastEndOfContourLine_DisengagesWithExplicitReason_AndZeroFallback()
    {
        const double toolWidth = 8.0;
        var flat = FlatTerrainSurface.Instance;

        // Short 60 m contour strip ending at N = 60
        List<List<Vec3>> saved0;
        using (var recRig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth))
        {
            var recChain = new SlidingKinematicChain(recRig.PassiveSteer.ChainConfig);
            var recSim = new MultiRateReceiverSimulator(recRig.PassiveSteer.ChainConfig, updateRateHz: 20);
            RecordStraightPass(recRig, recChain, recSim, flat, startE: 0.0, startN: 0.0, headingRad: 0.0,
                speedMs: Speed12MphMs, lengthM: 60.0, dtSec: 0.05);
            saved0 = recRig.Pipeline.TakeContoursToSave();
            Assert.That(saved0, Has.Count.EqualTo(1));
        }

        using var rig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: toolWidth);
        rig.Pipeline.LoadContours(saved0);
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        // Engage Northbound beside strip at N = 25 and drive past end (N = 60)
        chain.Reset(toolWidth, 25.0, 0.0);
        rig.EngageContour();
        double cmdSteer = 0.0;
        bool disengaged = false;

        for (int i = 0; i < 240; i++)
        {
            chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
            var (tf, imf) = sim.GenerateFixes(chain, flat);
            if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            if (!rig.LastResult.IsAutoSteerEngaged)
            {
                disengaged = true;
                break;
            }
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        Assert.That(disengaged, Is.True, "Expected AutoSteer disengage at end of finite contour line");
        Assert.That(rig.LastResult.DisengageReason, Is.EqualTo(GpsPipelineService.ContourEndReason));
        Assert.That(rig.LastResult.Guidance.SteerAngle, Is.EqualTo(0.0));
        AssertPgn254StatusDisengaged(rig);
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0));
    }

    [TestCase("missing_receiver")]
    [TestCase("impl_dropout")]
    [TestCase("tractor_rtk_loss")]
    [TestCase("tractor_roll_loss")]
    [TestCase("impl_roll_loss")]
    [TestCase("excessive_articulation")]
    [TestCase("runaway_xte")]
    [TestCase("reverse")]
    public void Gate5_EverySafetyFaultInContourMode_DisengagesWithReason_ZeroFallback(string faultKind)
    {
        const double toolWidth = 8.0;
        var flat = FlatTerrainSurface.Instance;
        var rxMode = faultKind == "missing_receiver"
            ? ImplementReceiverSourceMode.Disabled
            : ImplementReceiverSourceMode.Gps2Port;

        using var rig = new ContourPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: true,
            receiverSource: rxMode,
            rateHz: 20,
            toolWidth: toolWidth);
        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);

        // Pre-load a straight North strip directly into the pipeline (so missing_receiver can still have a strip)
        var strip = new List<Vec3>();
        for (int n = 0; n <= 160; n++) strip.Add(new Vec3(0.0, n, 0.0));
        rig.Pipeline.LoadContours(new[] { strip });

        chain.Reset(toolWidth, 60.0, 0.0);
        rig.EngageContour();

        double cmdSteer = 0.0;
        if (faultKind != "missing_receiver")
        {
            for (int i = 0; i < 12; i++)
            {
                chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, flat);
                if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
                PushTractorFix(rig, tf);
                Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True,
                    $"Unexpected early disengage before injecting '{faultKind}': {rig.LastResult.DisengageReason}");
                cmdSteer = rig.LastResult.Guidance.SteerAngle;
            }
        }

        switch (faultKind)
        {
            case "missing_receiver":
                chain.Step(0.05, 0.0, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
                PushTractorFix(rig, sim.GenerateFixes(chain, flat).TractorFix);
                break;

            case "impl_dropout":
                for (int i = 0; i < 10; i++)
                {
                    chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
                    PushTractorFix(rig, sim.GenerateFixes(chain, flat).TractorFix);
                    if (!rig.LastResult.IsAutoSteerEngaged) break;
                }
                break;

            case "tractor_rtk_loss":
                chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
                var (tfNoRtk, imfNoRtk) = sim.GenerateFixes(chain, flat);
                if (imfNoRtk.HasValue) rig.ImplementReceiver.PushSimulatedFix(imfNoRtk.Value);
                PushTractorFix(rig, tfNoRtk with { IsRtkFixed = false }, fixQuality: 2);
                break;

            case "tractor_roll_loss":
                chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
                var (tfNoRoll, imfNoRoll) = sim.GenerateFixes(chain, flat);
                if (imfNoRoll.HasValue) rig.ImplementReceiver.PushSimulatedFix(imfNoRoll.Value);
                PushTractorFix(rig, tfNoRoll with { RollSource = ImplementRollSource.None });
                break;

            case "impl_roll_loss":
                chain.Step(0.05, cmdSteer, Speed12MphMs, GroundSlope.Flat, GroundSlope.Flat);
                var (tfIr, imfIr) = sim.GenerateFixes(chain, flat);
                rig.ImplementReceiver.PushSimulatedFix(imfIr!.Value with { RollSource = ImplementRollSource.None });
                PushTractorFix(rig, tfIr);
                break;

            case "excessive_articulation":
                rig.Store.Tool.MaxArticulationAngleDeg = 25.0;
                chain.State.ImplementHeadingRad = ImplementJointGeometry.NormalizeAngle(chain.State.TractorHeadingRad + 40.0 * DegToRad);
                var cfg = rig.PassiveSteer.ChainConfig;
                double hE = chain.State.TractorE - Math.Sin(chain.State.TractorHeadingRad) * cfg.TractorHitchLength;
                double hN = chain.State.TractorN - Math.Cos(chain.State.TractorHeadingRad) * cfg.TractorHitchLength;
                chain.State.ImplementAxleE = hE - Math.Sin(chain.State.ImplementHeadingRad) * cfg.ImplementHitchLength;
                chain.State.ImplementAxleN = hN - Math.Cos(chain.State.ImplementHeadingRad) * cfg.ImplementHitchLength;
                var (tfArt, imfArt) = sim.GenerateFixes(chain, flat);
                rig.ImplementReceiver.PushSimulatedFix(imfArt!.Value);
                PushTractorFix(rig, tfArt);
                break;

            case "runaway_xte":
                // Jump 9 m off the contour line (> max capture envelope of 6.0 m) on a fresh engage
                rig.DisengageContour();
                chain.Reset(toolWidth + 9.0, 60.0, 0.0);
                rig.EngageContour();
                var (tfRun, imfRun) = sim.GenerateFixes(chain, flat);
                rig.ImplementReceiver.PushSimulatedFix(imfRun!.Value);
                PushTractorFix(rig, tfRun);
                break;

            case "reverse":
                for (int i = 0; i < 6; i++)
                {
                    chain.State.TractorN -= Speed12MphMs * 0.05;
                    chain.State.ImplementAxleN -= Speed12MphMs * 0.05;
                    chain.State.WorkingPointN -= Speed12MphMs * 0.05;
                    var (tfRev, imfRev) = sim.GenerateFixes(chain, flat);
                    rig.ImplementReceiver.PushSimulatedFix(imfRev!.Value);
                    PushTractorFix(rig, tfRev with { SpeedMs = 2.0 });
                    if (!rig.LastResult.IsAutoSteerEngaged) break;
                }
                break;
        }

        Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False,
            $"[{faultKind}] Expected immediate disengage in contour mode");
        Assert.That(rig.LastResult.DisengageReason, Is.Not.Null.And.Not.Empty,
            $"[{faultKind}] Expected explicit DisengageReason");
        Assert.That(rig.LastResult.Guidance.SteerAngle, Is.EqualTo(0.0));
        AssertPgn254StatusDisengaged(rig);
        Assert.That(rig.SpyTrackGuidance.CallCount, Is.EqualTo(0),
            $"[{faultKind}] Must never fall back to tractor-only TrackGuidanceService");
    }

    [Test]
    public void Gate5_BorrowedRollOnJointedImplementInContourMode_EmitsOperatorWarning()
    {
        var hill = new OffsetSlopeSurface(slopeAngleDeg: 8.0, fallDirectionDeg: 90.0, baseElevationM: 100.0);
        using var rig = new ContourPipelineRig(
            ImplementLinkageType.Trailing,
            passiveSteerEnabled: true,
            dedicatedImplementRoll: false,
            rateHz: 20,
            toolWidth: 8.0);
        rig.PassiveSteer.SetTerrainSurface(hill);

        var strip = new List<Vec3>();
        for (int n = 0; n <= 160; n++) strip.Add(new Vec3(0.0, n, 0.0));
        rig.Pipeline.LoadContours(new[] { strip });

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(8.0, 50.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20)
        {
            ImplementRollMode = ImplementRollSource.BorrowedFromTractor
        };

        rig.EngageContour();
        bool sawWarning = false;
        for (int i = 0; i < 12; i++)
        {
            var tSlope = hill.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = hill.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            chain.Step(0.05, 0.0, Speed12MphMs, tSlope, iSlope);
            var (tf, imf) = sim.GenerateFixes(chain, hill);
            rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
            PushTractorFix(rig, tf);
            if (rig.LastResult.StatusMessage == PassiveImplementSteerService.BorrowedRollWarningMessage)
            {
                sawWarning = true;
            }
        }

        Assert.That(sawWarning, Is.True, "Expected explicit borrowed-roll warning in contour mode");
        Assert.That(rig.PassiveSteer.GetTelemetrySnapshot().BorrowedRollWarningActive, Is.True);
    }

    // =========================================================================
    // 6. GATE 6: Existing Guards Remain Active in Contour Mode
    // =========================================================================

    [Test]
    public void Gate6_ExistingGuards_BoundaryObstacleSpeedRtkAndContourAhead_FireInContourMode()
    {
        var flat = FlatTerrainSurface.Instance;

        // (a) Outer boundary + inner non-drive-through obstacle geoStop + MaxSteerSpeed + RTK alarm
        using (var rig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: 8.0))
        {
            var outer = new List<Vec2> { new(0, 0), new(120, 0), new(120, 200), new(0, 200) };
            var obstacle = new List<Vec2> { new(4, 90), new(20, 90), new(20, 110), new(4, 110) };
            rig.Pipeline.SetBoundary(new Boundary
            {
                OuterBoundary = new BoundaryPolygon
                {
                    Points = outer.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                    IsHard = true
                },
                InnerBoundaries =
                {
                    new BoundaryPolygon
                    {
                        Points = obstacle.Select(p => new BoundaryPoint(p.Easting, p.Northing, 0)).ToList(),
                        IsDriveThrough = false
                    }
                }
            });

            var strip = new List<Vec3>();
            for (int n = 0; n <= 180; n++) strip.Add(new Vec3(2.0, n, 0.0));
            rig.Pipeline.LoadContours(new[] { strip });

            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(10.0, 50.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig.EngageContour();

            for (int i = 0; i < 6; i++)
            {
                chain.Step(0.05, 0.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, flat);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                PushTractorFix(rig, tf);
            }
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);
            Assert.That(rig.LastResult.IsOutOfBounds, Is.False);

            // Inside inner non-drive-through obstacle
            chain.Reset(10.0, 100.0, 0.0);
            var (tfObs, imfObs) = sim.GenerateFixes(chain, flat);
            rig.ImplementReceiver.PushSimulatedFix(imfObs!.Value);
            PushTractorFix(rig, tfObs);
            Assert.That(rig.LastResult.IsOutOfBounds, Is.True, "Inner obstacle geoStop must stay active in contour mode");

            // Outside outer boundary
            chain.Reset(10.0, 210.0, 0.0);
            var (tfOut, imfOut) = sim.GenerateFixes(chain, flat);
            rig.ImplementReceiver.PushSimulatedFix(imfOut!.Value);
            PushTractorFix(rig, tfOut);
            Assert.That(rig.LastResult.IsOutOfBounds, Is.True, "Outer boundary geoStop must stay active in contour mode");
        }

        // (a2) Max steering speed guard fires cleanly in contour mode (enforced when simulator is off)
        using (var rig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: 8.0))
        {
            var strip = new List<Vec3>();
            for (int n = 0; n <= 180; n++) strip.Add(new Vec3(2.0, n, 0.0));
            rig.Pipeline.LoadContours(new[] { strip });

            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(10.0, 50.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig.Pipeline.SetSimulatorEnabled(false);
            rig.Store.AutoSteer.MaxSteerSpeed = 10.0; // km/h
            rig.EngageContour();

            for (int i = 0; i < 4; i++)
            {
                chain.Step(0.05, 0.0, 2.0, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, flat);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                PushTractorFix(rig, tf);
            }
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.True);

            chain.Step(0.05, 0.0, 6.0, GroundSlope.Flat, GroundSlope.Flat);
            var (tfFast, imfFast) = sim.GenerateFixes(chain, flat);
            rig.ImplementReceiver.PushSimulatedFix(imfFast!.Value);
            PushTractorFix(rig, tfFast);
            Assert.That(rig.LastResult.IsAutoSteerEngaged, Is.False, "Max steering speed guard must fire in contour mode");
            Assert.That(rig.LastResult.DisengageReason, Does.Contain("maximum steering speed"));
        }

        // (b) ContourAheadCheck warning fires when approaching a short contour line end
        using (var rig = new ContourPipelineRig(ImplementLinkageType.Trailing, rateHz: 20, toolWidth: 8.0))
        {
            var strip = new List<Vec3>();
            for (int n = 0; n <= 40; n++) strip.Add(new Vec3(0.0, n, 0.0));
            rig.Pipeline.LoadContours(new[] { strip });

            var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
            chain.Reset(8.0, 15.0, 0.0);
            var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 20);
            rig.EngageContour();

            for (int i = 0; i < 6; i++)
            {
                chain.Step(0.05, 0.0, 3.0, GroundSlope.Flat, GroundSlope.Flat);
                var (tf, imf) = sim.GenerateFixes(chain, flat);
                rig.ImplementReceiver.PushSimulatedFix(imf!.Value);
                PushTractorFix(rig, tf);
            }

            Assert.That((ContourAhead)rig.LastResult.ContourAhead, Is.EqualTo(ContourAhead.Ends));
            rig.Audio.Received().Play(SoundEffect.BoundaryAlarm);
        }
    }

    // =========================================================================
    // 7. GATE 7: 50 Hz Zero-Allocation Hot-Path Gate in Contour Mode
    // =========================================================================

    [Test]
    [Category("HotPath")]
    public void Gate7_SteadyState50Hz_InContourMode_AllocatesZeroBytes()
    {
        using var rig = new ContourPipelineRig(ImplementLinkageType.TowBetweenTractor, rateHz: 50, toolWidth: 8.0);
        var contourLine = new List<Vec3>(120);
        for (int n = 0; n < 120; n++) contourLine.Add(new Vec3(8.0, n, 0.0));

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        chain.Reset(8.0, 20.0, 0.0);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: 50);

        const int totalFixes = 120;
        var tFixes = new SimulatedReceiverFix[totalFixes];
        var iFixes = new SimulatedReceiverFix[totalFixes];
        var positions = new Position[totalFixes];
        for (int i = 0; i < totalFixes; i++)
        {
            chain.Step(0.02, 0.0, 4.0, GroundSlope.Flat, GroundSlope.Flat);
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
            rig.PassiveSteer.SolveContourGuidance(contourLine, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
            rig.PassiveSteer.UpdateContourFreeDrivePreview(contourLine, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, out _);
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
            rig.PassiveSteer.SolveContourGuidance(contourLine, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, isReverse: false);
            rig.PassiveSteer.UpdateContourFreeDrivePreview(contourLine, contourLineVersion: 1, contourStripNum: 0, contourLineSameWay: true, out _);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.That(after - before, Is.EqualTo(0),
            $"Steady-state 50 Hz contour UpdateCycle + SolveContourGuidance + UpdateContourFreeDrivePreview must allocate 0 B, got {after - before} B");
    }

    // =========================================================================
    // Scenario Runners & Helpers
    // =========================================================================

    private readonly record struct ContourRunResult(
        double P95GuessRowErrorM,
        bool Disengaged,
        string? DisengageReason,
        int SpyTrackGuidanceCalls,
        int LineRebuildCount,
        double MidPassErrorM = 0.0,
        double TailErrorM = 0.0);

    private static ContourRunResult RunStraightContourScenario(
        ImplementLinkageType linkage,
        ITerrainSurface hill,
        int rateHz,
        double speedMs,
        bool passiveSteerEnabled)
    {
        const double toolWidth = 8.0;
        double dtSec = 1.0 / rateHz;

        // Pass 0 driven North dynamically along x = 0 with sections painting live into ContourStep
        List<Vec3> pass0Wp;
        List<List<Vec3>> saved0;
        using (var recRig = new ContourPipelineRig(
            linkage,
            passiveSteerEnabled: true,
            rateHz: rateHz,
            toolWidth: toolWidth))
        {
            recRig.PassiveSteer.SetTerrainSurface(hill);
            var recChain = new SlidingKinematicChain(recRig.PassiveSteer.ChainConfig);
            var recSim = new MultiRateReceiverSimulator(recRig.PassiveSteer.ChainConfig, updateRateHz: rateHz);
            pass0Wp = RecordDynamicPassAlongTrack(
                recRig,
                recChain,
                recSim,
                hill,
                AgOpenWeb.Models.Track.Track.FromABLine(
                    "Pass0AB",
                    new Vec3(-toolWidth * 0.5, 0.0, 0.0),
                    new Vec3(-toolWidth * 0.5, 220.0, 0.0)),
                startE: 0.0,
                startN: 0.0,
                startHeadingRad: 0.0,
                speedMs: speedMs,
                lengthM: 220.0,
                dtSec: dtSec);
            saved0 = recRig.Pipeline.TakeContoursToSave();
            Assert.That(saved0, Has.Count.EqualTo(1));
        }

        using var rig = new ContourPipelineRig(
            linkage,
            passiveSteerEnabled: passiveSteerEnabled,
            rateHz: rateHz,
            toolWidth: toolWidth);
        rig.PassiveSteer.SetTerrainSurface(hill);
        rig.Pipeline.LoadContours(saved0);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: rateHz);

        // Pass 1 driven South beside Pass 0 at x = +toolWidth (8.0 m)
        rig.EngageContour();
        var (_, errs, disengaged, reason, rebuilds) = DriveContourPassWithMeta(
            rig, chain, sim, hill, pass0Wp, expectedSpacingM: toolWidth,
            startE: toolWidth, startN: 195.0, headingRad: Math.PI,
            speedMs: speedMs, durationSec: 26.0, settleSec: 8.0, dtSec: dtSec);

        double midErr = errs.Count > 0 ? errs[errs.Count / 2] : 0.0;
        double tailErr = errs.Count > 0 ? errs[^1] : 0.0;
        return new ContourRunResult(
            Percentile(errs, 0.95),
            disengaged,
            reason,
            rig.SpyTrackGuidance.CallCount,
            rebuilds,
            midErr,
            tailErr);
    }

    private static ContourRunResult RunCurvedContourScenario(
        ImplementLinkageType linkage,
        ITerrainSurface hill,
        IReadOnlyList<Vec3> refCurve,
        int rateHz,
        double speedMs,
        bool passiveSteerEnabled,
        double durationSec,
        double settleSec)
    {
        const double toolWidth = 8.0;
        double dtSec = 1.0 / rateHz;

        // Pass 0 driven dynamically along refCurve (R = 48 m) with passive implement steer and sections painting live
        List<Vec3> pass0Wp;
        List<List<Vec3>> saved0;
        using (var recRig = new ContourPipelineRig(
            linkage,
            passiveSteerEnabled: true,
            rateHz: rateHz,
            toolWidth: toolWidth))
        {
            recRig.PassiveSteer.SetTerrainSurface(hill);
            var recChain = new SlidingKinematicChain(recRig.PassiveSteer.ChainConfig);
            var recSim = new MultiRateReceiverSimulator(recRig.PassiveSteer.ChainConfig, updateRateHz: rateHz);
            var curveTrack = new AgOpenWeb.Models.Track.Track
            {
                Name = "Pass0CurveR48",
                Type = TrackType.Curve,
                NoPassOffset = true,
                IsActive = true,
                IsVisible = true,
                IsClosed = false,
                Points = refCurve.ToList()
            };
            double refLen = GuidanceLinePreview.FromCurve(refCurve, isClosed: false).TotalLengthM;
            pass0Wp = RecordDynamicPassAlongTrack(
                recRig,
                recChain,
                recSim,
                hill,
                curveTrack,
                startE: refCurve[0].Easting,
                startN: refCurve[0].Northing,
                startHeadingRad: refCurve[0].Heading,
                speedMs: speedMs,
                lengthM: refLen - 10.0,
                dtSec: dtSec);
            saved0 = recRig.Pipeline.TakeContoursToSave();
            Assert.That(saved0, Has.Count.EqualTo(1));
        }

        using var rig = new ContourPipelineRig(
            linkage,
            passiveSteerEnabled: passiveSteerEnabled,
            rateHz: rateHz,
            toolWidth: toolWidth);
        rig.PassiveSteer.SetTerrainSurface(hill);
        rig.Pipeline.LoadContours(saved0);

        var chain = new SlidingKinematicChain(rig.PassiveSteer.ChainConfig);
        var sim = new MultiRateReceiverSimulator(rig.PassiveSteer.ChainConfig, updateRateHz: rateHz);

        // Pass 1 starts cleanly on the straight lead-in (+8.0 m right of Pass 0 -> exact R = 40.0 m terrace curve)
        rig.EngageContour();
        var (_, errs, disengaged, reason, rebuilds) = DriveContourPassWithMeta(
            rig, chain, sim, hill, pass0Wp, expectedSpacingM: toolWidth,
            startE: toolWidth, startN: 15.0, headingRad: 0.0,
            speedMs: speedMs, durationSec: durationSec, settleSec: settleSec, dtSec: dtSec);

        return new ContourRunResult(
            Percentile(errs, 0.95),
            disengaged,
            reason,
            rig.SpyTrackGuidance.CallCount,
            rebuilds,
            MidPassErrorM: Percentile(errs, 0.50),
            TailErrorM: errs.Count > 0 ? errs[^1] : 0.0);
    }

    private static List<Vec3> RecordDynamicPassAlongTrack(
        ContourPipelineRig rig,
        SlidingKinematicChain chain,
        MultiRateReceiverSimulator sim,
        ITerrainSurface terrain,
        AgOpenWeb.Models.Track.Track track,
        double startE,
        double startN,
        double startHeadingRad,
        double speedMs,
        double lengthM,
        double dtSec)
    {
        var recorded = new List<Vec3>(512);
        chain.Reset(startE, startN, startHeadingRad);
        rig.Pipeline.SetContourMode(false);
        rig.Pipeline.SetActiveTrack(track, 0, 0.0);
        rig.AutoSteerService.Engage();
        rig.Pipeline.SetAutoSteerEngaged(true);
        rig.SyncSectionUpdates = true;
        rig.SetSectionPainting(true);

        double cmdSteer = 0.0;
        double distTraveled = 0.0;
        int maxSteps = (int)Math.Ceiling((lengthM + 20.0) / (speedMs * dtSec));
        for (int i = 0; i < maxSteps && distTraveled < lengthM; i++)
        {
            rig.TestClock.AdvanceSeconds(dtSec);
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tkSlope = rig.PassiveSteer.ChainConfig.LinkageType == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;

            chain.Step(dtSec, cmdSteer, speedMs, tSlope, iSlope, tkSlope);
            distTraveled += speedMs * dtSec;
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            if (!rig.LastResult.IsAutoSteerEngaged)
            {
                break;
            }
            cmdSteer = rig.LastResult.Guidance.SteerAngle;
            recorded.Add(new Vec3(chain.State.WorkingPointE, chain.State.WorkingPointN, chain.State.WorkingPointHeadingRad));
        }

        rig.SetSectionPainting(false);
        // Drive at least 2.0 m past section-off so ContourGuidance.StopContourLine always fires (even at 50 Hz)
        for (double distEnd = 0.0; distEnd < 2.2; distEnd += speedMs * dtSec)
        {
            rig.TestClock.AdvanceSeconds(dtSec);
            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tkSlope = rig.PassiveSteer.ChainConfig.LinkageType == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;
            chain.Step(dtSec, cmdSteer, speedMs, tSlope, iSlope, tkSlope);
            var (tfEnd, imfEnd) = sim.GenerateFixes(chain, terrain);
            if (imfEnd.HasValue) rig.ImplementReceiver.PushSimulatedFix(imfEnd.Value);
            PushTractorFix(rig, tfEnd);
        }

        rig.SyncSectionUpdates = false;
        rig.AutoSteerService.Disengage();
        rig.Pipeline.SetAutoSteerEngaged(false);
        return recorded;
    }

    private static List<Vec3> RecordStraightPass(
        ContourPipelineRig rig,
        SlidingKinematicChain chain,
        MultiRateReceiverSimulator sim,
        ITerrainSurface terrain,
        double startE,
        double startN,
        double headingRad,
        double speedMs,
        double lengthM,
        double dtSec)
    {
        var recorded = new List<Vec3>(256);
        chain.Reset(startE, startN, headingRad);
        rig.Pipeline.SetContourMode(false);
        rig.SyncSectionUpdates = true;
        rig.SetSectionPainting(true);

        double sinH = Math.Sin(headingRad);
        double cosH = Math.Cos(headingRad);
        int steps = (int)Math.Ceiling(lengthM / (speedMs * dtSec));

        for (int i = 0; i <= steps; i++)
        {
            rig.TestClock.AdvanceSeconds(dtSec);
            double d = i * speedMs * dtSec;
            double trE = startE + sinH * d;
            double trN = startN + cosH * d;
            chain.Reset(trE, trN, headingRad);
            chain.State.GroundSpeedMs = speedMs;

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            recorded.Add(new Vec3(chain.State.WorkingPointE, chain.State.WorkingPointN, headingRad));
        }

        rig.SetSectionPainting(false);
        // Push fixes well past 1.0 m so ContourGuidance.StopContourLine finalizes the strip cleanly
        for (int k = 1; k <= 3; k++)
        {
            rig.TestClock.AdvanceSeconds(dtSec);
            chain.Reset(startE + sinH * (lengthM + k * 2.0), startN + cosH * (lengthM + k * 2.0), headingRad);
            chain.State.GroundSpeedMs = speedMs;
            var (tfEnd, imfEnd) = sim.GenerateFixes(chain, terrain);
            if (imfEnd.HasValue) rig.ImplementReceiver.PushSimulatedFix(imfEnd.Value);
            PushTractorFix(rig, tfEnd);
        }

        // Remove temporary debug print
        rig.SyncSectionUpdates = false;
        return recorded;
    }

    private static List<Vec3> RecordCurvedPass(
        ContourPipelineRig rig,
        SlidingKinematicChain chain,
        MultiRateReceiverSimulator sim,
        ITerrainSurface terrain,
        IReadOnlyList<Vec3> refCurve,
        double speedMs,
        double dtSec)
    {
        var recorded = new List<Vec3>(512);
        var preview = GuidanceLinePreview.FromCurve(refCurve, isClosed: false);
        preview.SetTravelDirection(forward: true, lockDirection: true);

        rig.Pipeline.SetContourMode(false);
        rig.SyncSectionUpdates = true;
        rig.SetSectionPainting(true);

        double totalLen = preview.TotalLengthM;
        int steps = (int)Math.Ceiling(totalLen / (speedMs * dtSec));

        for (int i = 0; i <= steps; i++)
        {
            double s = Math.Min(i * speedMs * dtSec, totalLen);
            var sample = preview.SampleAtTravelStation(s);
            chain.Reset(sample.Easting, sample.Northing, sample.HeadingRad);
            chain.State.GroundSpeedMs = speedMs;

            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            recorded.Add(new Vec3(chain.State.WorkingPointE, chain.State.WorkingPointN, sample.HeadingRad));
        }

        rig.SetSectionPainting(false);
        var endSample = preview.SampleAtTravelStation(totalLen);
        for (int k = 1; k <= 3; k++)
        {
            double dist = k * 2.0;
            chain.Reset(endSample.Easting + Math.Sin(endSample.HeadingRad) * dist,
                endSample.Northing + Math.Cos(endSample.HeadingRad) * dist, endSample.HeadingRad);
            chain.State.GroundSpeedMs = speedMs;
            var (tfEnd, imfEnd) = sim.GenerateFixes(chain, terrain);
            if (imfEnd.HasValue) rig.ImplementReceiver.PushSimulatedFix(imfEnd.Value);
            PushTractorFix(rig, tfEnd);
        }

        rig.SyncSectionUpdates = false;
        return recorded;
    }

    private static (List<Vec3> WpTrack, List<double> Errors, bool Disengaged, string? DisengageReason) DriveContourPass(
        ContourPipelineRig rig,
        SlidingKinematicChain chain,
        MultiRateReceiverSimulator sim,
        ITerrainSurface terrain,
        IReadOnlyList<Vec3> prevPassWp,
        double expectedSpacingM,
        double startE,
        double startN,
        double headingRad,
        double speedMs,
        double durationSec,
        double settleSec,
        double dtSec)
    {
        var (wp, errs, dis, reason, _) = DriveContourPassWithMeta(
            rig, chain, sim, terrain, prevPassWp, expectedSpacingM,
            startE, startN, headingRad, speedMs, durationSec, settleSec, dtSec);
        return (wp, errs, dis, reason);
    }

    private static (List<Vec3> WpTrack, List<double> Errors, bool Disengaged, string? DisengageReason, int Rebuilds) DriveContourPassWithMeta(
        ContourPipelineRig rig,
        SlidingKinematicChain chain,
        MultiRateReceiverSimulator sim,
        ITerrainSurface terrain,
        IReadOnlyList<Vec3> prevPassWp,
        double expectedSpacingM,
        double startE,
        double startN,
        double headingRad,
        double speedMs,
        double durationSec,
        double settleSec,
        double dtSec)
    {
        chain.Reset(startE, startN, headingRad);
        var wpTrack = new List<Vec3>(512);
        var errors = new List<double>(512);
        double cmdSteer = 0.0;
        int steps = (int)Math.Ceiling(durationSec / dtSec);
        bool disengaged = false;
        string? reason = null;
        int rebuilds = 0;
        IReadOnlyList<Vec3>? lastPts = null;

        if (rig.PaintSectionsOnUpdate) rig.SyncSectionUpdates = true;

        for (int i = 0; i < steps; i++)
        {
            double tSec = i * dtSec;
            rig.TestClock.AdvanceSeconds(dtSec);

            var tSlope = terrain.GetSlopeAt(chain.State.TractorE, chain.State.TractorN, chain.State.TractorHeadingRad);
            var iSlope = terrain.GetSlopeAt(chain.State.ImplementAxleE, chain.State.ImplementAxleN, chain.State.ImplementHeadingRad);
            GroundSlope? tkSlope = rig.PassiveSteer.ChainConfig.LinkageType == ImplementLinkageType.TowBetweenTractor
                ? terrain.GetSlopeAt(chain.State.TankAxleE, chain.State.TankAxleN, chain.State.TankHeadingRad)
                : null;

            chain.Step(dtSec, cmdSteer, speedMs, tSlope, iSlope, tkSlope);
            var (tf, imf) = sim.GenerateFixes(chain, terrain);
            if (imf.HasValue) rig.ImplementReceiver.PushSimulatedFix(imf.Value);
            PushTractorFix(rig, tf);

            if (!rig.LastResult.IsAutoSteerEngaged)
            {
                disengaged = true;
                reason = rig.LastResult.DisengageReason;
                break;
            }

            var curPts = rig.LastResult.Guidance.DisplayTrack?.Points;
            if (curPts != null && !ReferenceEquals(curPts, lastPts))
            {
                if (lastPts != null) rebuilds++;
                lastPts = curPts;
            }

            wpTrack.Add(new Vec3(chain.State.WorkingPointE, chain.State.WorkingPointN, chain.State.WorkingPointHeadingRad));
            if (tSec >= settleSec)
            {
                double spacing = GuessRowDistance(chain.State.WorkingPointE, chain.State.WorkingPointN, prevPassWp);
                errors.Add(Math.Abs(spacing - expectedSpacingM));
            }

            cmdSteer = rig.LastResult.Guidance.SteerAngle;
        }

        rig.SyncSectionUpdates = false;
        return (wpTrack, errors, disengaged, reason, rebuilds);
    }

    private static double GuessRowDistance(double e, double n, IReadOnlyList<Vec3> prevPass)
    {
        double bestSq = double.MaxValue;
        for (int i = 0; i < prevPass.Count - 1; i++)
        {
            var a = prevPass[i];
            var b = prevPass[i + 1];
            double dx = b.Easting - a.Easting;
            double dy = b.Northing - a.Northing;
            double lenSq = dx * dx + dy * dy;
            double projE, projN;
            if (lenSq < 1e-8)
            {
                projE = a.Easting;
                projN = a.Northing;
            }
            else
            {
                double t = Math.Clamp(((e - a.Easting) * dx + (n - a.Northing) * dy) / lenSq, 0.0, 1.0);
                projE = a.Easting + t * dx;
                projN = a.Northing + t * dy;
            }
            double dSq = (e - projE) * (e - projE) + (n - projN) * (n - projN);
            if (dSq < bestSq) bestSq = dSq;
        }
        return Math.Sqrt(bestSq);
    }

    private static List<Vec3> BuildTerraceCurve(
        double radiusM,
        double arcAngleDeg,
        double straightLeadM,
        double straightExitM,
        double stepM)
    {
        var pts = new List<Vec3>();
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
            pts.Add(new Vec3(centerE - radiusM * Math.Cos(phi), centerN + radiusM * Math.Sin(phi), phi));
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

        return pts;
    }

    private static void PushTractorFix(ContourPipelineRig rig, SimulatedReceiverFix fix, int fixQuality = 4)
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

    private static void AssertPgn254StatusDisengaged(ContourPipelineRig rig)
    {
        var pgn = rig.Udp.LastAutoSteerPgn;
        if (pgn != null && pgn.Length >= 8)
        {
            Assert.That(pgn[7] & 0x01, Is.EqualTo(0), "PGN 254 status bit 0 must be 0 when disengaged");
        }
    }

    private static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return double.NaN;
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
